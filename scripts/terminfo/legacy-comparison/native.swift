import AppKit
import ApplicationServices

enum ObservationError: Error { case invalidArguments, unsafeWindow, inaccessibleWindow, eventUnavailable }
let args = Array(CommandLine.arguments.dropFirst())

struct Window: Codable, Equatable {
    let id: Int
    let pid: Int
    let x: Double
    let y: Double
    let width: Double
    let height: Double
    let active: Bool

    var point: CGPoint { CGPoint(x: x + width / 2, y: y + height / 2) }

    init?(_ item: [String: Any]) {
        guard let id = item[kCGWindowNumber as String] as? Int,
              let pid = item[kCGWindowOwnerPID as String] as? Int,
              let bounds = item[kCGWindowBounds as String] as? NSDictionary,
              let rect = CGRect(dictionaryRepresentation: bounds) else { return nil }
        self.id = id
        self.pid = pid
        x = rect.minX
        y = rect.minY
        width = rect.width
        height = rect.height
        active = NSWorkspace.shared.frontmostApplication?.processIdentifier == Int32(pid)
    }
}

func windows() -> [Window] {
    let options: CGWindowListOption = [.optionOnScreenOnly, .excludeDesktopElements]
    let items = CGWindowListCopyWindowInfo(options, kCGNullWindowID) as? [[String: Any]] ?? []
    return items.filter { ($0[kCGWindowLayer as String] as? Int) == 0 }.compactMap(Window.init)
}

func emit<T: Encodable>(_ value: T) throws {
    let encoder = JSONEncoder()
    encoder.outputFormatting = [.sortedKeys]
    print(String(decoding: try encoder.encode(value), as: UTF8.self))
}

func singleAXWindow(_ application: AXUIElement) throws -> AXUIElement {
    var value: CFTypeRef?
    guard AXUIElementCopyAttributeValue(application, kAXWindowsAttribute as CFString, &value) == .success,
          let elements = value as? [AXUIElement], elements.count == 1,
          let element = elements.first else { throw ObservationError.inaccessibleWindow }
    return element
}

func focus(_ window: Window) throws {
    let application = AXUIElementCreateApplication(Int32(window.pid))
    let element = try singleAXWindow(application)
    guard AXUIElementSetAttributeValue(application, kAXFrontmostAttribute as CFString, kCFBooleanTrue) == .success,
          AXUIElementPerformAction(element, kAXRaiseAction as CFString) == .success else {
        throw ObservationError.inaccessibleWindow
    }
}

func resize(_ window: Window, width: Double, height: Double) throws {
    let element = try singleAXWindow(AXUIElementCreateApplication(Int32(window.pid)))
    var size = CGSize(width: width, height: height)
    guard let axSize = AXValueCreate(.cgSize, &size),
          AXUIElementSetAttributeValue(element, kAXSizeAttribute as CFString, axSize) == .success else {
        throw ObservationError.inaccessibleWindow
    }
}

func wheel(_ window: Window, delta: Int32) throws {
    guard windows().first(where: {
        CGRect(x: $0.x, y: $0.y, width: $0.width, height: $0.height).contains(window.point)
    })?.id == window.id else { throw ObservationError.unsafeWindow }
    guard let event = CGEvent(scrollWheelEvent2Source: nil, units: .line, wheelCount: 1,
                              wheel1: delta, wheel2: 0, wheel3: 0) else {
        throw ObservationError.eventUnavailable
    }
    event.location = window.point
    event.post(tap: .cghidEventTap)
}

switch args.first {
case "preflight":
    try emit(["screenCapture": CGPreflightScreenCaptureAccess(), "accessibility": AXIsProcessTrusted()])
case "windows":
    guard args.count == 2, let pid = Int(args[1]) else { throw ObservationError.invalidArguments }
    try emit(windows().filter { $0.pid == pid })
case "focus":
    guard args.count == 3, let pid = Int(args[1]), let id = Int(args[2]) else {
        throw ObservationError.invalidArguments
    }
    let owned = windows().filter { $0.pid == pid }
    guard owned.count == 1, let window = owned.first, window.id == id else { throw ObservationError.unsafeWindow }
    try focus(window)
case "wheel", "resize":
    guard args.count >= 4, let pid = Int(args[1]), let id = Int(args[2]),
          let window = windows().first(where: { $0.pid == pid && $0.id == id && $0.active }) else {
        throw ObservationError.unsafeWindow
    }
    if args[0] == "wheel" {
        guard args.count == 4, let delta = Int32(args[3]) else { throw ObservationError.invalidArguments }
        try wheel(window, delta: delta)
    } else {
        guard args.count == 5, let width = Double(args[3]), let height = Double(args[4]) else {
            throw ObservationError.invalidArguments
        }
        try resize(window, width: width, height: height)
    }
default:
    throw ObservationError.invalidArguments
}
