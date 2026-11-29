import CoreGraphics
import CoreMedia
import Foundation
import ImageIO
import ScreenCaptureKit
import UniformTypeIdentifiers

private struct CaptureFailure: LocalizedError {
    let errorDescription: String?
    init(_ message: String) { errorDescription = message }
}

private let timebase: mach_timebase_info_data_t = {
    var info = mach_timebase_info_data_t()
    mach_timebase_info(&info)
    return info
}()

private func milliseconds(_ ticks: UInt64) -> Double {
    Double(ticks) * Double(timebase.numer) / Double(timebase.denom) / 1_000_000
}

private func census(_ pid: pid_t) throws -> [Int] {
    let windows = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID)
        as? [[String: Any]] ?? []
    let owned = windows.filter {
        $0[kCGWindowOwnerPID as String] as? Int == Int(pid) && $0[kCGWindowLayer as String] as? Int == 0
    }
    guard owned.count == 1, let window = owned.first, let id = window[kCGWindowNumber as String] as? Int,
          let bounds = window[kCGWindowBounds as String] as? [String: Int],
          let x = bounds["X"], let y = bounds["Y"], let width = bounds["Width"], let height = bounds["Height"],
          width > 0, height > 0 else {
        throw CaptureFailure("Expected exactly one on-screen owned terminal window")
    }
    return [id, Int(pid), x, y, width, height]
}

private func encodeFrame(_ buffer: CVPixelBuffer, at path: URL, width: Int) throws {
    CVPixelBufferLockBaseAddress(buffer, .readOnly)
    defer { CVPixelBufferUnlockBaseAddress(buffer, .readOnly) }
    let height = CVPixelBufferGetHeight(buffer)
    let stride = CVPixelBufferGetBytesPerRow(buffer)
    guard let pixels = CVPixelBufferGetBaseAddress(buffer),
          CVPixelBufferGetPixelFormatType(buffer) == kCVPixelFormatType_32BGRA,
          let color = CGColorSpace(name: CGColorSpace.sRGB),
          let view = CGContext(data: pixels, width: width, height: height, bitsPerComponent: 8,
                               bytesPerRow: stride, space: color,
                               bitmapInfo: CGBitmapInfo.byteOrder32Little.rawValue | CGImageAlphaInfo.noneSkipFirst.rawValue),
          let image = view.makeImage(),
          let destination = CGImageDestinationCreateWithURL(path as CFURL, UTType.png.identifier as CFString, 1, nil) else {
        throw CaptureFailure("Could not store the owned presentation frame")
    }
    CGImageDestinationAddImage(destination, image, nil)
    guard CGImageDestinationFinalize(destination) else { throw CaptureFailure("Could not finish the presentation PNG") }
}

private final class Observer: NSObject, SCStreamOutput, SCStreamDelegate, @unchecked Sendable {
    let queue = DispatchQueue(label: "dev.ntilde.qa.decsscls.frames")
    let directory: URL
    let journal: FileHandle
    private(set) var failure: String?
    private(set) var callbacks = 0
    private(set) var frames = 0

    init(_ directory: URL) throws {
        self.directory = directory
        let path = directory.appendingPathComponent("native-frames.jsonl")
        guard FileManager.default.createFile(atPath: path.path, contents: nil, attributes: [.posixPermissions: 0o600]) else {
            throw CaptureFailure("Could not create presentation journal")
        }
        journal = try FileHandle(forWritingTo: path)
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        queue.async { self.failure = error.localizedDescription }
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sample: CMSampleBuffer, of type: SCStreamOutputType) {
        let callbackMs = milliseconds(mach_absolute_time())
        guard type == .screen, failure == nil else { return }
        do {
            guard callbacks < 1800, frames < 400,
                  let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false)
                    as? [[SCStreamFrameInfo: Any]], let info = attachments.first,
                  let status = info[.status] as? Int else {
                throw CaptureFailure("Missing ScreenCaptureKit frame metadata or capture budget exhausted")
            }
            var record: [String: Any] = ["index": callbacks, "status": status, "callbackMs": callbackMs]
            if status == SCFrameStatus.complete.rawValue {
                guard let clock = info[.displayTime] as? UInt64, let buffer = sample.imageBuffer,
                      let scale = info[.scaleFactor] as? Double,
                      let rect = info[.contentRect] as? [String: Double],
                      let x = rect["X"], let y = rect["Y"], let width = rect["Width"], let height = rect["Height"] else {
                    throw CaptureFailure("Incomplete native frame geometry or display time")
                }
                let file = String(format: "frame-%04d.png", frames)
                let size = [CVPixelBufferGetWidth(buffer), CVPixelBufferGetHeight(buffer)]
                let cropWidth = min(512, size[0])
                try encodeFrame(buffer, at: directory.appendingPathComponent(file), width: cropWidth)
                record["file"] = file
                record["displayMs"] = milliseconds(clock)
                record["size"] = size
                record["content"] = [x, y, width, height]
                record["scale"] = scale
                frames += 1
            }
            var bytes = try JSONSerialization.data(withJSONObject: record, options: [.sortedKeys])
            bytes.append(10)
            try journal.write(contentsOf: bytes)
            callbacks += 1
        } catch { failure = error.localizedDescription }
    }
}

private func emit(_ record: [String: Any]) throws {
    var bytes = try JSONSerialization.data(withJSONObject: record, options: [.sortedKeys])
    bytes.append(10)
    try FileHandle.standardOutput.write(contentsOf: bytes)
}

@main
struct WindowCapture {
    static func main() async {
        do {
            let args = CommandLine.arguments
            guard args.count == 4, let pid = pid_t(args[1]), pid > 1,
                  args[3].hasPrefix("--ntilde-terminfo-worker=") else {
                throw CaptureFailure("Expected owned App PID, frame directory and run marker")
            }
            try await capture(pid, URL(fileURLWithPath: args[2], isDirectory: true))
        } catch {
            FileHandle.standardError.write(Data((error.localizedDescription + "\n").utf8))
            exit(1)
        }
    }

    private static func capture(_ pid: pid_t, _ directory: URL) async throws {
        guard CGPreflightScreenCaptureAccess() else { throw CaptureFailure("Screen Recording permission is unavailable") }
        let initial = try census(pid)
        let content = try await SCShareableContent.excludingDesktopWindows(true, onScreenWindowsOnly: true)
        guard let window = content.windows.first(where: { Int($0.windowID) == initial[0] && $0.owningApplication?.processID == pid }) else {
            throw CaptureFailure("ScreenCaptureKit did not list the owned terminal window")
        }
        let filter = SCContentFilter(desktopIndependentWindow: window)
        let config = SCStreamConfiguration()
        config.width = Int(filter.contentRect.width * CGFloat(filter.pointPixelScale))
        config.height = Int(filter.contentRect.height * CGFloat(filter.pointPixelScale))
        config.minimumFrameInterval = CMTime(value: 1, timescale: 120)
        config.queueDepth = 5
        config.showsCursor = false
        config.ignoreShadowsSingleWindow = true
        config.pixelFormat = kCVPixelFormatType_32BGRA
        config.colorSpaceName = CGColorSpace.sRGB
        let observer = try Observer(directory)
        let stream = SCStream(filter: filter, configuration: config, delegate: observer)
        try stream.addStreamOutput(observer, type: .screen, sampleHandlerQueue: observer.queue)
        try await stream.startCapture()
        try emit(["stage": "ready", "window": initial, "nowMs": milliseconds(mach_absolute_time()),
                  "configuredSize": [config.width, config.height]])
        _ = readLine()
        try await stream.stopCapture()
        let end = try census(pid)
        try observer.queue.sync {
            try observer.journal.close()
            if let failure = observer.failure { throw CaptureFailure(failure) }
            try emit(["stage": "stopped", "window": end, "nowMs": milliseconds(mach_absolute_time()),
                      "callbacks": observer.callbacks, "frames": observer.frames])
        }
    }
}
