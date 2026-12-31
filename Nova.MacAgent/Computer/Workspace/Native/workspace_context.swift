import AppKit
import ApplicationServices
import CoreGraphics
import Foundation

// Read-only snapshot of macOS desktop activity: frontmost app, regular running apps,
// and window titles (both on-screen and off-screen/covered normal windows, with AX fallback).
// Makes zero mutations and opens no apps.

struct WindowInfo: Codable {
    let app: String
    let title: String
    let onScreen: Bool
}

struct AppInfo: Codable {
    let name: String
    let bundleId: String
    let active: Bool
}

struct WorkspaceSnapshot: Codable {
    let success: Bool
    let frontmostApp: String
    let frontmostBundleId: String
    let runningApps: [AppInfo]
    let visibleWindows: [WindowInfo]
}

let ws = NSWorkspace.shared
let front = ws.frontmostApplication
let frontName = front?.localizedName ?? ""
let frontBundle = front?.bundleIdentifier ?? ""

let apps: [AppInfo] = ws.runningApplications
    .filter { $0.activationPolicy == .regular }
    .compactMap { app -> AppInfo? in
        guard let name = app.localizedName, !name.isEmpty else { return nil }
        return AppInfo(
            name: name,
            bundleId: app.bundleIdentifier ?? "",
            active: app.isActive
        )
    }
    .sorted { a, b in
        if a.active != b.active { return a.active }
        return a.name.localizedCaseInsensitiveCompare(b.name) == .orderedAscending
    }

var windows: [WindowInfo] = []
var seen = Set<String>()

func addWindow(app: String, title: String, onScreen: Bool) {
    let cleanApp = app.trimmingCharacters(in: .whitespacesAndNewlines)
    let cleanTitle = title.trimmingCharacters(in: .whitespacesAndNewlines)
    if cleanApp.isEmpty || cleanTitle.isEmpty { return }
    let key = "\(cleanApp)|\(cleanTitle)"
    if seen.contains(key) { return }
    seen.insert(key)
    windows.append(WindowInfo(app: cleanApp, title: String(cleanTitle.prefix(200)), onScreen: onScreen))
}

// 1. On-screen normal windows first (front-to-back order).
if let onScreenList = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] {
    for item in onScreenList {
        let layer = (item[kCGWindowLayer as String] as? Int) ?? -1
        if layer != 0 { continue }
        let owner = (item[kCGWindowOwnerName as String] as? String) ?? ""
        let title = (item[kCGWindowName as String] as? String) ?? ""
        addWindow(app: owner, title: title, onScreen: true)
        if windows.count >= 35 { break }
    }
}

// 2. Also include off-screen / minimized / other-Space windows so covered apps remain visible.
if windows.count < 35,
   let allList = CGWindowListCopyWindowInfo([.optionAll, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] {
    for item in allList {
        let layer = (item[kCGWindowLayer as String] as? Int) ?? -1
        if layer != 0 { continue }
        let owner = (item[kCGWindowOwnerName as String] as? String) ?? ""
        let title = (item[kCGWindowName as String] as? String) ?? ""
        addWindow(app: owner, title: title, onScreen: false)
        if windows.count >= 35 { break }
    }
}

// 3. Merge AX window titles for any regular app whose windows were missed by CGWindowList.
if windows.count < 35 {
    for app in ws.runningApplications where app.activationPolicy == .regular {
        guard let owner = app.localizedName, !owner.isEmpty else { continue }
        let axApp = AXUIElementCreateApplication(app.processIdentifier)
        var winRef: CFTypeRef?
        if AXUIElementCopyAttributeValue(axApp, kAXWindowsAttribute as CFString, &winRef) == .success,
           let axWindows = winRef as? [AXUIElement] {
            for win in axWindows {
                var titleRef: CFTypeRef?
                if AXUIElementCopyAttributeValue(win, kAXTitleAttribute as CFString, &titleRef) == .success,
                   let rawTitle = titleRef as? String {
                    addWindow(app: owner, title: rawTitle, onScreen: app.isActive)
                    if windows.count >= 35 { break }
                }
            }
        }
        if windows.count >= 35 { break }
    }
}

let snapshot = WorkspaceSnapshot(
    success: true,
    frontmostApp: frontName,
    frontmostBundleId: frontBundle,
    runningApps: Array(apps.prefix(25)),
    visibleWindows: windows
)

let encoder = JSONEncoder()
if let data = try? encoder.encode(snapshot), let json = String(data: data, encoding: .utf8) {
    print(json)
} else {
    print("{\"success\":false,\"error\":\"Failed to encode workspace snapshot.\"}")
    exit(1)
}
