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

func descendants(_ node: AXUIElement, depth: Int = 0) -> [AXUIElement] {
    guard depth < 12 else { return [node] }
    return [node] + elements(node, kAXChildrenAttribute).flatMap { descendants($0, depth: depth + 1) }
}

let deadline = ProcessInfo.processInfo.systemUptime + 2.6

func waitFor<T>(_ description: String, _ predicate: () -> T?) throws -> T {
    repeat {
        if let result = predicate() { return result }
        Thread.sleep(forTimeInterval: 0.05)
    } while ProcessInfo.processInfo.systemUptime < deadline
    throw SettingsError("Could not find " + description)
}

func postKey(_ code: CGKeyCode, _ pid: pid_t, flags: CGEventFlags = []) throws {
    for down in [true, false] {
        guard let event = CGEvent(keyboardEventSource: nil, virtualKey: code, keyDown: down) else {
            throw SettingsError("Could not create Settings key event")
        }
        event.flags = flags
        event.postToPid(pid)
    }
}

func press(_ node: AXUIElement, _ description: String) throws {
    guard AXUIElementPerformAction(node, kAXPressAction as CFString) == .success else {
        throw SettingsError("Could not press " + description)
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
    do {
        let terminal = try waitFor("the Terminal settings page") {
            descendants(settings).first {
                labels($0).contains("Terminal") && (attribute($0, kAXRoleAttribute) as? String) != kAXStaticTextRole
            }
        }
        trace("found Terminal page")
        try press(terminal, "Terminal page")
        trace("selected Terminal page")
        let picker = try waitFor("the Font family selector") {
            descendants(settings).first { labels($0).contains("Font family") && (attribute($0, kAXRoleAttribute) as? String) != kAXStaticTextRole }
        }
        trace("found picker")
        try press(picker, "Font family selector")
        trace("opened picker")
        let item = try waitFor("the installed font " + family) {
            windows().flatMap { descendants($0) }.first {
                labels($0).contains(family) && (attribute($0, kAXRoleAttribute) as? String) != kAXStaticTextRole
            }
        }
        trace("found family")
        try press(item, family)
        trace("selected family")
        let save = try waitFor("the Settings Save button") {
            descendants(settings).first { labels($0).contains("Save") && (attribute($0, kAXRoleAttribute) as? String) == kAXButtonRole }
        }
        trace("found Save")
        try press(save, "Save")
        _ = try waitFor("Settings to close") { settingsWindow() == nil ? true : nil }
    } catch {
        let summary = descendants(settings).prefix(45).compactMap { node -> String? in
            let names = labels(node)
            guard !names.isEmpty else { return nil }
            return "\(attribute(node, kAXRoleAttribute) as? String ?? "?")=\(names.joined(separator: "/"))"
        }.prefix(30).joined(separator: ", ")
        try? postKey(53, pid)
        throw SettingsError("\(error). Owned Settings accessibility labels: \(summary)")
    }
}

do {
    let arguments = CommandLine.arguments
    guard arguments.count == 3, let pid = pid_t(arguments[1]), pid > 1,
          ["JetBrains Mono NL", "Menlo"].contains(arguments[2]) else {
        throw SettingsError("Expected the owned App PID and a declared font family")
    }
    try chooseFont(pid: pid, family: arguments[2])
    print(arguments[2])
} catch {
    FileHandle.standardError.write(Data("\(error)\n".utf8))
    exit(1)
}
