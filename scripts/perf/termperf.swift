// termperf: the GUI side of scripts/perf/run_leaders.py (macOS only).
//
// Build: swiftc -O scripts/perf/termperf.swift -o <dir>/termperf
// Needs Accessibility (window placement, key events) and Screen Recording (ScreenCaptureKit) for the calling process.
//
//   termperf fit <pid> <tty> <cols> <rows> <x> <y>        place the app's main window and size it to an exact pty grid
//   termperf key <pid> <spec>                            e.g. cmd+t, ctrl+shift+t; only while <pid> is the active app
//   termperf terminate <pid>                             ask that one app to quit (NSRunningApplication.terminate)
//   termperf latency <pid> <samples> <out.json> <x,y,w,h>            typometer-style key-to-screen latency
//   termperf frames <pid> <seconds> <go-file> <out.json> <x,y,w,h>   composited frame times of the window while output runs
//     (<x,y,w,h> is the frame `fit` reported: both act on that window only)
//   termperf coldstart <out.json> <timeout-s> <exe> [args...]   launch exe, time until the magenta marker is on screen
//
// Timing source: SCStreamFrameInfo.displayTime (mach absolute time of the composited frame) against
// mach_absolute_time() taken immediately before the key event is posted or the process is spawned. Every
// measurement therefore stops at the WindowServer's composited frame, not at the panel ("glass"): the
// panel scan-out adds the same time for every app, so the comparison between apps is unaffected.
//
// Key events go through the HID event tap, which delivers to the active app, and each is posted only after a check
// made immediately before it that the target is the active app; if the user brings another app forward, injection
// waits (bounded) and then aborts, so no keystroke is sent while another application has focus. (CGEvent.postToPid
// was tried first: it does not trigger menu shortcuts such as Cmd+T.)
import AppKit
import ApplicationServices
import CoreMedia
import Foundation
import ScreenCaptureKit

var timebase = mach_timebase_info_data_t()
mach_timebase_info(&timebase)
func machMs(_ ticks: Int64) -> Double { Double(ticks) * Double(timebase.numer) / Double(timebase.denom) / 1e6 }
func now() -> UInt64 { mach_absolute_time() }
func fail(_ message: String) -> Never { FileHandle.standardError.write((message + "\n").data(using: .utf8)!); exit(1) }
func sleepMs(_ ms: Double) { usleep(useconds_t(ms * 1000)) }

func writeJSON(_ object: Any, _ path: String) {
    let data = try! JSONSerialization.data(withJSONObject: object, options: [.prettyPrinted, .sortedKeys])
    try! data.write(to: URL(fileURLWithPath: path))
}

/// Appends one line to the lease's launched-pids file ($PERF_LAUNCHED_PIDS_FILE), when there is one.
func appendToPidsFile(_ line: String) {
    guard let path = ProcessInfo.processInfo.environment["PERF_LAUNCHED_PIDS_FILE"] else { return }
    if !FileManager.default.fileExists(atPath: path) { FileManager.default.createFile(atPath: path, contents: nil) }
    guard let h = FileHandle(forWritingAtPath: path) else { fail("cannot append to \(path)") }
    h.seekToEndOfFile()
    h.write((line + "\n").data(using: .utf8)!)
    h.closeFile()
}

/// Under the lease (PERF_DESKTOP_LEASE set), stop as soon as the harness that started this tool is gone (re-parented to
/// launchd): a tool outliving its harness must neither launch an app nor keep typing.
func requireHarness() {
    if ProcessInfo.processInfo.environment["PERF_DESKTOP_LEASE"] != nil && getppid() == 1 { fail("the harness is gone; stopping") }
}

// MARK: - Windows (AX for placement, NSWorkspace for the active-app check)

func axMainWindow(_ pid: pid_t) -> AXUIElement? {
    let app = AXUIElementCreateApplication(pid)
    var value: CFTypeRef?
    if AXUIElementCopyAttributeValue(app, kAXMainWindowAttribute as CFString, &value) == .success, let v = value {
        return (v as! AXUIElement)
    }
    if AXUIElementCopyAttributeValue(app, kAXWindowsAttribute as CFString, &value) == .success, let list = value as? [AXUIElement] {
        return list.first
    }
    return nil
}

func axFrame(_ window: AXUIElement) -> CGRect {
    var pos: CFTypeRef?, size: CFTypeRef?
    AXUIElementCopyAttributeValue(window, kAXPositionAttribute as CFString, &pos)
    AXUIElementCopyAttributeValue(window, kAXSizeAttribute as CFString, &size)
    var p = CGPoint.zero, s = CGSize.zero
    if let pos { AXValueGetValue(pos as! AXValue, .cgPoint, &p) }
    if let size { AXValueGetValue(size as! AXValue, .cgSize, &s) }
    return CGRect(origin: p, size: s)
}

func axSetFrame(_ window: AXUIElement, origin: CGPoint?, size: CGSize?) {
    if var o = origin { AXUIElementSetAttributeValue(window, kAXPositionAttribute as CFString, AXValueCreate(.cgPoint, &o)!) }
    if var s = size { AXUIElementSetAttributeValue(window, kAXSizeAttribute as CFString, AXValueCreate(.cgSize, &s)!) }
}

func bringToFront(_ pid: pid_t) {
    // AX kAXFrontmost is refused by cooperative activation for apps launched in the background; System Events
    // (Accessibility) is not, and works for an app without a bundle id (the Ntilde build output).
    let osa = Process()
    osa.executableURL = URL(fileURLWithPath: "/usr/bin/osascript")
    osa.arguments = ["-e", "tell application \"System Events\" to set frontmost of (first process whose unix id is \(pid)) to true"]
    osa.standardOutput = FileHandle.nullDevice
    osa.standardError = FileHandle.nullDevice
    try? osa.run()
    osa.waitUntilExit()
    if let w = axMainWindow(pid) { AXUIElementPerformAction(w, kAXRaiseAction as CFString) }
}

/// Pid of the active (keyboard-receiving) application. NSWorkspace updates it from run-loop notifications, so the
/// main run loop is spun briefly first; this process does its waiting on the main thread.
func frontmostWindowPid() -> pid_t? {
    RunLoop.main.run(until: Date().addingTimeInterval(0.01))
    return NSWorkspace.shared.frontmostApplication?.processIdentifier
}

/// Whether another app's window is in front of the target's window and overlaps `region` (CG global coordinates).
/// ScreenCaptureKit captures the display region, so such a window would be measured instead of the terminal. The
/// WindowServer's own overlays (menu bar, cursor-sized items) and the Dock's display-sized layer are system chrome
/// that the window placement keeps clear of, and are not counted. True when the target has no on-screen window.
func occluded(_ pid: pid_t, _ region: CGRect, window: CGRect) -> Bool {
    guard let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else { return true }
    for w in list { // front to back
        let owner = w[kCGWindowOwnerPID as String] as? pid_t ?? -1
        let layer = w[kCGWindowLayer as String] as? Int ?? 0
        guard let b = w[kCGWindowBounds as String], let rect = CGRect(dictionaryRepresentation: b as! CFDictionary) else { continue }
        // The measured window is the target's normal-layer window with the fitted bounds; any other window in front of
        // it, the same app's other windows included, covers the region if it overlaps it.
        if owner == pid && layer == 0 && sameFrame(rect, window) { return false }
        let ownerName = w[kCGWindowOwnerName as String] as? String ?? ""
        if owner != pid && (ownerName == "Window Server" || ownerName == "Dock") { continue }
        if (w[kCGWindowAlpha as String] as? Double ?? 1) == 0 { continue }
        if rect.intersects(region) { return true }
    }
    return true
}

func sameFrame(_ a: CGRect, _ b: CGRect) -> Bool {
    abs(a.minX - b.minX) <= 2 && abs(a.minY - b.minY) <= 2 && abs(a.width - b.width) <= 2 && abs(a.height - b.height) <= 2
}

/// The window `fit` sized, found by the frame it reported ("x,y,w,h"), never "whichever window is main now": a second
/// window of the same app that became main since would otherwise be measured and typed into. Fails if it is gone.
func fittedWindow(_ pid: pid_t, _ spec: String) -> AXUIElement {
    let parts = spec.split(separator: ",").compactMap { Double($0) }
    guard parts.count == 4 else { fail("bad fitted frame \(spec)") }
    let expected = CGRect(x: parts[0], y: parts[1], width: parts[2], height: parts[3])
    var value: CFTypeRef?
    guard AXUIElementCopyAttributeValue(AXUIElementCreateApplication(pid), kAXWindowsAttribute as CFString, &value) == .success,
          let windows = value as? [AXUIElement], let window = windows.first(where: { sameFrame(axFrame($0), expected) })
    else { fail("the fitted window (\(spec)) is gone or moved") }
    return window
}

/// Whether the app's focused window is `window` (the one fitted and measured), still at `frame`: keys typed for a
/// sample must reach that window's shell, not another window of the same app.
func measuredWindowFocused(_ pid: pid_t, _ window: AXUIElement, _ frame: CGRect) -> Bool {
    var value: CFTypeRef?
    guard AXUIElementCopyAttributeValue(AXUIElementCreateApplication(pid), kAXFocusedWindowAttribute as CFString, &value) == .success,
          let value, CFEqual(value, window) else { return false }
    return sameFrame(axFrame(window), frame)
}

/// On-screen, normal-layer window bounds of `pid` (CG global coordinates).
func windowRects(_ pid: pid_t) -> [CGRect] {
    guard let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else { return [] }
    return list.compactMap { w in
        guard (w[kCGWindowOwnerPID as String] as? pid_t) == pid, (w[kCGWindowLayer as String] as? Int ?? 0) == 0,
              let b = w[kCGWindowBounds as String] else { return nil }
        return CGRect(dictionaryRepresentation: b as! CFDictionary)
    }
}

/// Asks `pid` to quit through its own application object (an Apple Event to that process only, never a keystroke
/// that whichever app has focus would receive). Returns whether the request was sent.
func terminateApp(_ pid: pid_t) -> Bool {
    guard let app = NSRunningApplication(processIdentifier: pid) else { return false }
    return app.terminate()
}

func ptySize(_ ttyPath: String) -> (cols: Int, rows: Int) {
    let fd = open(ttyPath, O_RDONLY | O_NOCTTY | O_NONBLOCK)
    if fd < 0 { fail("cannot open \(ttyPath)") }
    defer { close(fd) }
    var ws = winsize()
    if ioctl(fd, TIOCGWINSZ, &ws) != 0 { fail("TIOCGWINSZ failed") }
    return (Int(ws.ws_col), Int(ws.ws_row))
}

func fit(pid: pid_t, tty: String, cols: Int, rows: Int, origin: CGPoint) {
    guard let window = axMainWindow(pid) else { fail("no window for pid \(pid)") }
    axSetFrame(window, origin: origin, size: nil)
    sleepMs(300)
    var frame = axFrame(window)
    var grid = ptySize(tty)
    // Probe the cell size with a large step, then converge on the exact grid.
    axSetFrame(window, origin: nil, size: CGSize(width: frame.width + 240, height: frame.height + 240))
    sleepMs(400)
    let probeFrame = axFrame(window), probe = ptySize(tty)
    let cellW = probe.cols != grid.cols ? (probeFrame.width - frame.width) / CGFloat(probe.cols - grid.cols) : 7
    let cellH = probe.rows != grid.rows ? (probeFrame.height - frame.height) / CGFloat(probe.rows - grid.rows) : 15
    frame = probeFrame; grid = probe
    for _ in 0..<12 {
        if grid.cols == cols && grid.rows == rows { break }
        let w = frame.width + CGFloat(cols - grid.cols) * cellW + (grid.cols == cols ? 0 : cellW * 0.4)
        let h = frame.height + CGFloat(rows - grid.rows) * cellH + (grid.rows == rows ? 0 : cellH * 0.4)
        axSetFrame(window, origin: nil, size: CGSize(width: w.rounded(), height: h.rounded()))
        sleepMs(400)
        frame = axFrame(window); grid = ptySize(tty)
    }
    axSetFrame(window, origin: origin, size: nil)
    sleepMs(200)
    let final = axFrame(window), finalGrid = ptySize(tty)
    print("{\"cols\":\(finalGrid.cols),\"rows\":\(finalGrid.rows),\"x\":\(final.minX),\"y\":\(final.minY),\"w\":\(final.width),\"h\":\(final.height),\"cellW\":\(cellW),\"cellH\":\(cellH)}")
    if finalGrid.cols != cols || finalGrid.rows != rows { exit(3) }
}

// MARK: - Keys

let keyCodes: [String: CGKeyCode] = ["a": 0, "s": 1, "d": 2, "f": 3, "x": 7, "t": 17, "return": 36, "w": 13, "q": 12]

/// Posts one key press (modifiers as their own key events) and returns the mach time taken immediately before the
/// first event was posted, after the focus check: the origin for latency measurement.
@discardableResult
func post(pid: pid_t, key: CGKeyCode, flags: CGEventFlags) -> UInt64 {
    let source = CGEventSource(stateID: .hidSystemState)
    // Modifiers are pressed as their own key events (a flag on the key event alone does not reach menu shortcuts).
    let modifiers: [(CGEventFlags, CGKeyCode)] = [(.maskCommand, 55), (.maskShift, 56), (.maskControl, 59), (.maskAlternate, 58)]
    let pressed = modifiers.filter { flags.contains($0.0) }
    var held: CGEventFlags = []
    var keyIsDown = false
    var firstPost: UInt64 = 0
    func send(_ code: CGKeyCode, down: Bool) {
        let e = CGEvent(keyboardEventSource: source, virtualKey: code, keyDown: down)!
        e.flags = held
        if firstPost == 0 { firstPost = now() }
        e.post(tap: .cghidEventTap)
        usleep(2000)
    }
    // Re-check immediately before every event: the HID tap delivers to the active app, so this is the guard that keeps
    // keystrokes out of whatever the user may have switched to. If focus moved mid-sequence, release what is already
    // down (a key-up reaching another app is harmless; a stuck modifier or auto-repeating key is not) and stop.
    func ensureFront() {
        guard frontmostWindowPid() != pid else { return }
        if keyIsDown { send(key, down: false) }
        for (flag, code) in pressed.reversed() where held.contains(flag) { held.remove(flag); send(code, down: false) }
        fail("target pid \(pid) lost focus; refusing to type")
    }
    for (flag, code) in pressed { ensureFront(); held.insert(flag); send(code, down: true) }
    ensureFront(); send(key, down: true); keyIsDown = true
    ensureFront(); send(key, down: false); keyIsDown = false
    for (flag, code) in pressed.reversed() { ensureFront(); held.remove(flag); send(code, down: false) }
    return firstPost
}

/// Waits (bounded) until the target is the active app; never types otherwise.
func requireFront(_ pid: pid_t, waitMs: Double = 20000) {
    let deadline = Date().addingTimeInterval(waitMs / 1000)
    while frontmostWindowPid() != pid {
        if Date() > deadline { fail("target pid \(pid) is not frontmost (front: \(frontmostWindowPid() ?? -1)); refusing to type") }
        sleepMs(50)
    }
}

func keySpec(_ spec: String) -> (CGKeyCode, CGEventFlags) {
    var flags: CGEventFlags = []
    var key: CGKeyCode?
    for part in spec.lowercased().split(separator: "+") {
        switch part {
        case "cmd": flags.insert(.maskCommand)
        case "ctrl": flags.insert(.maskControl)
        case "shift": flags.insert(.maskShift)
        case "alt", "opt": flags.insert(.maskAlternate)
        default: key = keyCodes[String(part)]
        }
    }
    guard let key else { fail("unknown key spec \(spec)") }
    return (key, flags)
}

// MARK: - Capture

final class FrameSink: NSObject, SCStreamOutput {
    struct Frame { let displayTime: UInt64; let arrival: UInt64; let hash: UInt64; let magenta: Int; let magentaRect: CGRect? }
    let lock = NSLock()
    var frames: [Frame] = []
    var countMagenta = false
    var missingDisplayTime = 0
    /// Where the captured image sits in CG global coordinates, and its pixels per point, to place magenta pixels.
    var origin = CGPoint.zero
    var scale: CGFloat = 1

    func stream(_ stream: SCStream, didOutputSampleBuffer sample: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .screen,
              let infos = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[SCStreamFrameInfo: Any]],
              let info = infos.first, let raw = info[.status] as? Int, SCFrameStatus(rawValue: raw) == .complete,
              let buffer = CMSampleBufferGetImageBuffer(sample) else { return }
        let arrival = now()
        // Every metric here is display time; a frame without a valid one is counted and left out, never timed by
        // its callback arrival instead.
        guard let displayTime = info[.displayTime] as? UInt64, displayTime > 0 else {
            lock.lock(); missingDisplayTime += 1; lock.unlock()
            return
        }
        CVPixelBufferLockBaseAddress(buffer, .readOnly)
        defer { CVPixelBufferUnlockBaseAddress(buffer, .readOnly) }
        let base = CVPixelBufferGetBaseAddress(buffer)!
        let bytesPerRow = CVPixelBufferGetBytesPerRow(buffer), height = CVPixelBufferGetHeight(buffer), width = CVPixelBufferGetWidth(buffer)
        var hash: UInt64 = 1469598103934665603
        var magenta = 0
        var minX = Int.max, minY = Int.max, maxX = -1, maxY = -1
        for y in 0..<height {
            let row = base.advanced(by: y * bytesPerRow)
            let words = row.assumingMemoryBound(to: UInt64.self)
            for i in 0..<(width * 4 / 8) { hash = (hash ^ words[i]) &* 1099511628211 }
            if countMagenta && y % 2 == 0 {
                let px = row.assumingMemoryBound(to: UInt8.self)
                var x = 0
                while x < width { // BGRA
                    let b = px[x * 4], g = px[x * 4 + 1], r = px[x * 4 + 2]
                    if r > 200 && b > 200 && g < 70 {
                        magenta += 1
                        minX = min(minX, x); maxX = max(maxX, x); minY = min(minY, y); maxY = max(maxY, y)
                    }
                    x += 2
                }
            }
        }
        let rect = maxX < 0 ? nil : CGRect(x: origin.x + CGFloat(minX) / scale, y: origin.y + CGFloat(minY) / scale,
                                           width: CGFloat(maxX - minX + 1) / scale, height: CGFloat(maxY - minY + 1) / scale)
        lock.lock(); frames.append(Frame(displayTime: displayTime, arrival: arrival, hash: hash, magenta: magenta, magentaRect: rect)); lock.unlock()
    }

    func snapshot() -> [Frame] { lock.lock(); defer { lock.unlock() }; return frames }
}

/// Records a capture stream that stops on its own. A stopped recorder sees no changes, which would otherwise read as
/// a frozen terminal or as missed keys: every measurement checks this and fails the session instead.
final class StreamWatch: NSObject, SCStreamDelegate {
    let lock = NSLock()
    var error: String?
    func stream(_ stream: SCStream, didStopWithError error: Error) { lock.lock(); self.error = "\(error)"; lock.unlock() }
    func check() { lock.lock(); let e = error; lock.unlock(); if let e { fail("the capture stream stopped: \(e)") } }
}
let streamWatch = StreamWatch()

func shareable() -> SCShareableContent {
    let sem = DispatchSemaphore(value: 0)
    var result: SCShareableContent?
    SCShareableContent.getExcludingDesktopWindows(false, onScreenWindowsOnly: true) { content, error in
        result = content
        if let error { FileHandle.standardError.write("shareable: \(error)\n".data(using: .utf8)!) }
        sem.signal()
    }
    sem.wait()
    guard let result else { fail("ScreenCaptureKit content unavailable (Screen Recording permission?)") }
    return result
}

/// Capture `globalRect` (CG global coordinates, points) at native pixel density.
func startStream(globalRect: CGRect?, display: SCDisplay, sink: FrameSink, scale: CGFloat, fps: Int32 = 240) -> SCStream {
    let config = SCStreamConfiguration()
    let bounds = CGDisplayBounds(display.displayID)
    let local = globalRect.map { CGRect(x: $0.minX - bounds.minX, y: $0.minY - bounds.minY, width: $0.width, height: $0.height) }
        ?? CGRect(origin: .zero, size: bounds.size)
    config.sourceRect = local
    config.width = Int(local.width * scale)
    config.height = Int(local.height * scale)
    config.minimumFrameInterval = CMTime(value: 1, timescale: fps)
    config.queueDepth = 8
    config.showsCursor = false
    config.pixelFormat = kCVPixelFormatType_32BGRA
    let stream = SCStream(filter: SCContentFilter(display: display, excludingWindows: []), configuration: config, delegate: streamWatch)
    try! stream.addStreamOutput(sink, type: .screen, sampleHandlerQueue: DispatchQueue(label: "frames-\(display.displayID)"))
    let sem = DispatchSemaphore(value: 0)
    var startError: Error?
    stream.startCapture { error in startError = error; sem.signal() }
    sem.wait()
    if let startError { fail("startCapture: \(startError)") }
    return stream
}

func stopStream(_ stream: SCStream) {
    let sem = DispatchSemaphore(value: 0)
    stream.stopCapture { _ in sem.signal() }
    sem.wait()
}

func displayContaining(_ rect: CGRect, in content: SCShareableContent) -> SCDisplay {
    let center = CGPoint(x: rect.midX, y: rect.midY)
    return content.displays.first { CGDisplayBounds($0.displayID).contains(center) } ?? content.displays[0]
}

/// The display's maximum refresh rate (NSScreen.maximumFramesPerSecond), a capability: an adaptive panel can run slower
/// during a capture, so results label it as the display's maximum, not its measured rate.
func refreshHz(_ displayID: CGDirectDisplayID) -> Double {
    for screen in NSScreen.screens where (screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber)?.uint32Value == displayID {
        return Double(screen.maximumFramesPerSecond)
    }
    return 0
}

// MARK: - Commands

func latency(pid: pid_t, samples: Int, out: String, fitted: String) {
    let window = fittedWindow(pid, fitted)
    bringToFront(pid)
    AXUIElementPerformAction(window, kAXRaiseAction as CFString)
    sleepMs(500)
    requireFront(pid)
    let frame = axFrame(window)
    // Only the terminal content: drop the title bar band.
    let region = CGRect(x: frame.minX, y: frame.minY + 40, width: frame.width, height: frame.height - 40)
    let content = shareable()
    let display = displayContaining(frame, in: content)
    let sink = FrameSink()
    let stream = startStream(globalRect: region, display: display, sink: sink, scale: 2)
    sleepMs(800)
    // A baseline frame is required: an empty capture would read as a stable screen, and the first frame to arrive
    // after a key-down would then count as its echo even if it showed the unchanged terminal.
    let waitStart = now()
    while sink.snapshot().isEmpty {
        if machMs(Int64(now() - waitStart)) > 5000 { stopStream(stream); fail("no captured frame of the window within 5 s") }
        sleepMs(20)
    }
    var results: [[String: Any]] = []
    var missed = 0
    var column = 0
    var attempts = 0 // measured key presses only: the unmeasured line resets do not use up a sample
    var discarded = 0 // keystrokes whose region another window covered before or after: typed, not counted
    var occludedSince: UInt64?
    while attempts < samples {
        // Quiet: no changed frame (by content hash, so a re-delivered identical frame does not count) for 100 ms.
        // Bounded: a window that never settles in 5 s (an animation, a blinking cursor) aborts the run rather than
        // waiting forever or measuring against a moving screen.
        let quietStart = now()
        var stableSince = now(), lastHash = sink.snapshot().last?.hash ?? 0
        while machMs(Int64(now() - stableSince)) < 100 {
            if machMs(Int64(now() - quietStart)) > 5000 { stopStream(stream); fail("screen never went quiet for 100 ms within 5 s") }
            sleepMs(5)
            let h = sink.snapshot().last?.hash ?? 0
            if h != lastHash { lastHash = h; stableSince = now() }
        }
        requireHarness()
        streamWatch.check()
        requireFront(pid)
        if !measuredWindowFocused(pid, window, frame) { stopStream(stream); fail("the measured window lost focus or moved") }
        if occluded(pid, region, window: frame) {
            if occludedSince == nil { occludedSince = now() }
            if machMs(Int64(now() - occludedSince!)) > 20000 { stopStream(stream); fail("another window covers the measured region") }
            sleepMs(200)
            continue
        }
        occludedSince = nil
        let before = sink.snapshot()
        let refHash = before.last?.hash ?? 0
        if column >= 60 {
            post(pid: pid, key: 36, flags: []) // Return, unmeasured; then wait for quiet again next loop
            column = 0
            sleepMs(150)
            continue
        }
        let i = attempts
        attempts += 1
        // The origin is taken inside post, after its focus check and right before the key-down is posted, so neither
        // the check's run-loop spin nor a frame drawn during it counts toward the latency.
        // tOld is where the first harness version took its origin: before post and its focus check. It is kept only
        // to compare the two origins on the same keystroke ("oldMs", "checkMs", "framesInCheck").
        let tOld = now()
        let t0 = post(pid: pid, key: 7, flags: []) // 'x'
        column += 1
        var found: FrameSink.Frame?
        let deadline = t0 + UInt64(1_000_000_000.0 * Double(timebase.denom) / Double(timebase.numer))
        // The baseline for the echo is the last frame shown before the key-down (t0), not the one before the focus check:
        // if the screen changed during the check, a post-key frame that only repeats that change is not the echo.
        // refHash (pre-check) is kept only for the first harness's "oldMs".
        var baseline = refHash
        while found == nil && now() < deadline {
            sleepMs(1)
            let frames = sink.snapshot()
            baseline = frames.last(where: { $0.displayTime < t0 })?.hash ?? refHash
            // Both times at or after the key-down: a frame already received during the check, even one scheduled for display
            // after t0, cannot be the key's echo (and would make arrival - t0 negative).
            found = frames.dropFirst(before.count).first { $0.displayTime >= t0 && $0.arrival >= t0 && $0.hash != baseline }
        }
        streamWatch.check() // a recorder that stopped would turn the key into a "miss"
        if occluded(pid, region, window: frame) { discarded += 1; attempts -= 1; continue } // covered after the keystroke: not a sample
        if let f = found {
            let after = sink.snapshot().dropFirst(before.count)
            let inCheck = after.filter { $0.displayTime >= tOld && $0.displayTime < t0 && $0.hash != refHash }
            let oldMatch = after.first { $0.displayTime >= tOld && $0.hash != refHash }
            var sample: [String: Any] = ["i": i, "ms": machMs(Int64(f.displayTime - t0)), "arrivalMs": machMs(Int64(f.arrival - t0)),
                                         "checkMs": machMs(Int64(t0 - tOld)), "framesInCheck": inCheck.count,
                                         "baselineMoved": baseline != refHash]
            if let o = oldMatch { sample["oldMs"] = machMs(Int64(o.displayTime - tOld)) }
            results.append(sample)
        } else { missed += 1 }
        sleepMs(Double.random(in: 40...140))
    }
    stopStream(stream)
    writeJSON(["samples": results, "missed": missed, "discardedOccluded": discarded, "framesWithoutDisplayTime": sink.missingDisplayTime,
               "refreshHz": refreshHz(display.displayID),
               "region": ["x": region.minX, "y": region.minY, "w": region.width, "h": region.height]], out)
}

func frames(pid: pid_t, seconds: Double, go: String, out: String, fitted: String) {
    let window = fittedWindow(pid, fitted)
    AXUIElementPerformAction(window, kAXRaiseAction as CFString)
    let frame = axFrame(window)
    let region = CGRect(x: frame.minX, y: frame.minY + 40, width: frame.width, height: frame.height - 40)
    bringToFront(pid)
    requireFront(pid)
    if occluded(pid, region, window: frame) { fail("another window covers the measured region") }
    let content = shareable()
    let display = displayContaining(frame, in: content)
    let sink = FrameSink()
    let stream = startStream(globalRect: region, display: display, sink: sink, scale: 2)
    sleepMs(500)
    // A display-stamped baseline frame first: without one, a stream that delivers nothing would read as a terminal
    // that never updated. Its hash starts the change detection, so a repeat of the baseline is not an update.
    let waitStart = now()
    while sink.snapshot().isEmpty {
        if machMs(Int64(now() - waitStart)) > 5000 { stopStream(stream); fail("no captured frame of the window within 5 s") }
        sleepMs(20)
    }
    let baselineHash = sink.snapshot().last!.hash
    let start = now()
    FileManager.default.createFile(atPath: go, contents: Data())
    // Coverage is checked throughout, not only at the ends: a notification that comes and goes mid-capture would
    // otherwise count its own animation as terminal updates.
    while machMs(Int64(now() - start)) < seconds * 1000 {
        sleepMs(100)
        if occluded(pid, region, window: frame) { stopStream(stream); fail("another window covered the measured region during the capture") }
        streamWatch.check()
    }
    let captureMs = machMs(Int64(now() - start)) // analyze.py reads only the part of the payload the capture covered
    stopStream(stream)
    if occluded(pid, region, window: frame) { fail("another window covered the measured region during the capture") }
    let list = sink.snapshot().filter { $0.displayTime >= start }
    var changed: [Double] = []
    var lastHash = baselineHash
    for f in list where f.hash != lastHash { changed.append(machMs(Int64(f.displayTime - start))); lastHash = f.hash }
    writeJSON(["changedFrameMs": changed, "captureMs": captureMs, "framesWithoutDisplayTime": sink.missingDisplayTime,
               "refreshHz": refreshHz(display.displayID)], out)
}

func coldstart(out: String, timeout: Double, exe: String, args: [String]) {
    let content = shareable()
    var streams: [SCStream] = []
    var sinks: [FrameSink] = []
    for display in content.displays {
        let sink = FrameSink(); sink.countMagenta = true
        sink.origin = CGDisplayBounds(display.displayID).origin; sink.scale = 0.5
        sinks.append(sink)
        streams.append(startStream(globalRect: nil, display: display, sink: sink, scale: 0.5, fps: 120))
    }
    sleepMs(700)
    // A display-stamped baseline from every display first: a display whose stream delivers nothing would turn a capture
    // failure into an ordinary "marker never seen".
    let waitStart = now()
    while sinks.contains(where: { $0.snapshot().isEmpty }) {
        if machMs(Int64(now() - waitStart)) > 5000 { for s in streams { stopStream(s) }; fail("a display delivered no captured frame within 5 s") }
        sleepMs(20)
    }
    if sinks.contains(where: { $0.snapshot().contains { $0.magenta > 50 } }) { fail("magenta already on screen before launch") }
    let process = Process()
    process.executableURL = URL(fileURLWithPath: exe)
    process.arguments = args
    process.standardOutput = FileHandle.nullDevice
    process.standardError = FileHandle.nullDevice
    let wall0 = Date().timeIntervalSince1970
    let t0 = now()
    requireHarness()
    appendToPidsFile("launch \(exe)")
    try! process.run()
    // Record the pid for the desktop lease at once, so a crash or timeout of this tool cannot leave an unrecorded app.
    appendToPidsFile("\(process.processIdentifier) \(Int(wall0))") // start token: lets cleanup tell a reused pid apart
    // The marker counts only inside the launched app's own window: magenta elsewhere (a notification, another app)
    // is not the terminal drawing. A candidate waits until the app's window is listed, then is accepted or dropped.
    var hit: UInt64?
    var seen = Array(repeating: 0, count: sinks.count)
    var pending: [FrameSink.Frame] = []
    while hit == nil && machMs(Int64(now() - t0)) < timeout * 1000 {
        sleepMs(2)
        streamWatch.check()
        for (i, sink) in sinks.enumerated() {
            let frames = sink.snapshot()
            pending += frames[seen[i]...].filter { $0.magenta > 300 && $0.displayTime >= t0 && $0.magentaRect != nil }
            seen[i] = frames.count
        }
        if pending.isEmpty { continue }
        let windows = windowRects(process.processIdentifier)
        if windows.isEmpty { continue }
        pending.sort { $0.displayTime < $1.displayTime }
        // Inside one of the app's windows, and no other window in front of that window over the marker: the capture
        // takes the whole display, so pixels inside the bounds could still come from an overlay.
        if let f = pending.first(where: { f in windows.contains { w in
            w.insetBy(dx: -4, dy: -4).contains(f.magentaRect!) && !occluded(process.processIdentifier, f.magentaRect!, window: w) } }) {
            hit = f.displayTime
        }
        pending.removeAll()
    }
    for s in streams { stopStream(s) }
    var result: [String: Any] = ["pid": process.processIdentifier, "launchWall": wall0]
    if let hit { result["markerMs"] = machMs(Int64(hit - t0)) }
    writeJSON(result, out)
    print(process.processIdentifier)
}

let args = CommandLine.arguments
guard args.count >= 2 else { fail("usage: termperf fit|key|latency|frames|coldstart ...") }
switch args[1] {
case "fit" where args.count == 8:
    fit(pid: pid_t(args[2])!, tty: args[3], cols: Int(args[4])!, rows: Int(args[5])!, origin: CGPoint(x: Double(args[6])!, y: Double(args[7])!))
case "key" where args.count == 4:
    let pid = pid_t(args[2])!
    bringToFront(pid)
    requireFront(pid)
    let (key, flags) = keySpec(args[3])
    post(pid: pid, key: key, flags: flags)
case "terminate" where args.count == 3:
    exit(terminateApp(pid_t(args[2])!) ? 0 : 4)
case "latency" where args.count == 6:
    latency(pid: pid_t(args[2])!, samples: Int(args[3])!, out: args[4], fitted: args[5])
case "frames" where args.count == 7:
    frames(pid: pid_t(args[2])!, seconds: Double(args[3])!, go: args[4], out: args[5], fitted: args[6])
case "coldstart" where args.count >= 5:
    coldstart(out: args[2], timeout: Double(args[3])!, exe: args[4], args: Array(args.dropFirst(5)))
default:
    fail("bad arguments")
}
exit(0)
