import AppKit
import ApplicationServices
import Foundation

struct SettingsError: Error, CustomStringConvertible {
    let description: String

    init(_ description: String) {
        self.description = description
    }
}

func attribute(_ node: AXUIElement, _ name: String) -> CFTypeRef? {
    var value: CFTypeRef?
    return AXUIElementCopyAttributeValue(node, name as CFString, &value) == .success ? value : nil
}

func elements(_ node: AXUIElement, _ name: String) -> [AXUIElement] {
    attribute(node, name) as? [AXUIElement] ?? []
}

func labels(_ node: AXUIElement) -> [String] {
    [kAXTitleAttribute, kAXDescriptionAttribute, kAXValueAttribute].compactMap {
        attribute(node, $0) as? String
    }
}

let deadline = ProcessInfo.processInfo.systemUptime + 2.6

func waitFor<T>(_ description: String, _ predicate: () -> T?) throws -> T {
    repeat {
        if let result = predicate() { return result }
        Thread.sleep(forTimeInterval: 0.05)
    } while ProcessInfo.processInfo.systemUptime < deadline
    throw SettingsError("Could not find " + description)
}

func postKey(_ code: CGKeyCode, _ pid: pid_t, flags: CGEventFlags = [], text: String? = nil) throws {
    for down in [true, false] {
        guard let event = CGEvent(keyboardEventSource: nil, virtualKey: code, keyDown: down) else {
            throw SettingsError("Could not create Settings key event")
        }
        event.flags = flags
        if let text {
            let chars = Array(text.utf16)
            event.keyboardSetUnicodeString(stringLength: chars.count, unicodeString: chars)
        }
        event.postToPid(pid)
    }
}

func trace(_ stage: String) {
    FileHandle.standardError.write(Data((stage + "\n").utf8))
}

func chooseFont(pid: pid_t, family: String) throws {
    guard AXIsProcessTrusted(), NSWorkspace.shared.frontmostApplication?.processIdentifier == pid else {
        throw SettingsError("The owned App must be foreground and Accessibility must be available")
    }
    let app = AXUIElementCreateApplication(pid)
    AXUIElementSetMessagingTimeout(app, 0.15)
    trace("owned application")
    let windows = { elements(app, kAXWindowsAttribute) }
    let settingsWindow = { windows().first { labels($0).contains("Settings") } }
    if settingsWindow() == nil {
        guard windows().count == 1 else {
            throw SettingsError("Expected only the owned terminal window before opening Settings")
        }
        try postKey(43, pid, flags: .maskCommand)
    }
    let settings = try waitFor("the owned Settings window", settingsWindow)
    trace("opened Settings")
    func focused() -> AXUIElement? {
        let value = attribute(app, kAXFocusedUIElementAttribute) ?? attribute(settings, kAXFocusedUIElementAttribute)
        guard let value, CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
        return unsafeBitCast(value, to: AXUIElement.self)
    }
    do {
        try postKey(3, pid, flags: .maskCommand) // Cmd+F
        _ = try waitFor("Search settings focus") {
            focused().flatMap { labels($0).contains("Search settings") ? $0 : nil }
        }
        try postKey(0, pid, text: "font family")
        try postKey(36, pid) // Enter opens the result and focuses its control.
        let picker = try waitFor("Font family focus") {
            focused().flatMap { labels($0).contains("Font family") ? $0 : nil }
        }
        let value = { attribute(picker, kAXValueAttribute) as? String }
        let initial = try waitFor("the selected font family", value)
        var current = initial
        var visited = [current]
        for _ in 0..<16 where current != family {
            let previous = current
            let down = current.compare(family, options: .caseInsensitive) == .orderedAscending
            try postKey(down ? 125 : 126, pid)
            current = try waitFor("a new selection after " + previous) {
                value().flatMap { $0 != previous ? $0 : nil }
            }
            visited.append(current)
            trace("selected " + current)
        }
        guard current == family else { throw SettingsError("Font picker did not select " + family) }
        try postKey(1, pid, flags: .maskCommand) // Cmd+S
        _ = try waitFor("Settings to close") { settingsWindow() == nil ? true : nil }
        let witness = try JSONEncoder().encode(visited)
        print(String(decoding: witness, as: UTF8.self))
    } catch {
        trace("focus: " + (focused().map { labels($0).joined(separator: "/") } ?? "unavailable"))
        if let button = attribute(settings, kAXCloseButtonAttribute), CFGetTypeID(button) == AXUIElementGetTypeID() {
            AXUIElementPerformAction(unsafeBitCast(button, to: AXUIElement.self), kAXPressAction as CFString)
        }
        throw error
    }
}

do {
    let arguments = CommandLine.arguments
    guard arguments.count == 3, let pid = pid_t(arguments[1]), pid > 1,
          ["Menlo", "Monaco"].contains(arguments[2]) else {
        throw SettingsError("Expected the owned App PID and a declared font family")
    }
    try chooseFont(pid: pid, family: arguments[2])
} catch {
    FileHandle.standardError.write(Data("\(error)\n".utf8))
    exit(1)
}
