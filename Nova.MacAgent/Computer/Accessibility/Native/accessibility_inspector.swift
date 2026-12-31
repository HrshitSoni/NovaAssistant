import Cocoa
import ApplicationServices

func argument(_ name: String) -> String {
    let prefix = name + "="
    for item in CommandLine.arguments.dropFirst() where item.hasPrefix(prefix) {
        return String(item.dropFirst(prefix.count))
    }
    return ""
}

func resolveApplication(_ requested: String) -> NSRunningApplication? {
    if requested.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
        return NSWorkspace.shared.frontmostApplication
    }
    let target = (requested as NSString).lastPathComponent
        .replacingOccurrences(of: ".app", with: "", options: .caseInsensitive)
    return NSWorkspace.shared.runningApplications.first { app in
        guard !app.isTerminated else { return false }
        let localizedName = app.localizedName ?? ""
        let bundleID = app.bundleIdentifier ?? ""
        let bundleName = app.bundleURL?.deletingPathExtension().lastPathComponent ?? ""
        return localizedName.compare(target, options: .caseInsensitive) == .orderedSame ||
            bundleID.compare(target, options: .caseInsensitive) == .orderedSame ||
            bundleName.compare(target, options: .caseInsensitive) == .orderedSame
    }
}

func stringAttribute(_ element: AXUIElement, _ attribute: CFString) -> String {
    var value: CFTypeRef?
    guard AXUIElementCopyAttributeValue(element, attribute, &value) == .success,
          let value else { return "" }
    return String(describing: value)
}

func boolAttribute(_ element: AXUIElement, _ attribute: CFString) -> Bool {
    var value: CFTypeRef?
    guard AXUIElementCopyAttributeValue(element, attribute, &value) == .success,
          let value else { return false }
    return (value as? Bool) ?? false
}

func actions(_ element: AXUIElement) -> [String] {
    var names: CFArray?
    guard AXUIElementCopyActionNames(element, &names) == .success,
          let names = names as? [String] else { return [] }
    return names
}

func bounds(_ element: AXUIElement) -> CGRect? {
    var posRef: CFTypeRef?
    var sizeRef: CFTypeRef?
    guard AXUIElementCopyAttributeValue(element, kAXPositionAttribute as CFString, &posRef) == .success,
          AXUIElementCopyAttributeValue(element, kAXSizeAttribute as CFString, &sizeRef) == .success,
          let posVal = posRef, let sizeVal = sizeRef,
          CFGetTypeID(posVal) == AXValueGetTypeID(),
          CFGetTypeID(sizeVal) == AXValueGetTypeID() else { return nil }
    var point = CGPoint.zero
    var size = CGSize.zero
    guard AXValueGetValue(posVal as! AXValue, .cgPoint, &point),
          AXValueGetValue(sizeVal as! AXValue, .cgSize, &size),
          size.width > 0, size.height > 0 else { return nil }
    return CGRect(origin: point, size: size)
}

func elementsAttribute(_ element: AXUIElement, _ attribute: CFString) -> [AXUIElement] {
    _ = AXUIElementSetMessagingTimeout(element, 0.5)
    var value: CFTypeRef?
    guard AXUIElementCopyAttributeValue(element, attribute, &value) == .success,
          let value else { return [] }
    if CFGetTypeID(value) == CFArrayGetTypeID(),
       let array = value as? [AXUIElement] {
        return array
    }
    if CFGetTypeID(value) == AXUIElementGetTypeID() {
        return [unsafeBitCast(value, to: AXUIElement.self)]
    }
    return []
}

func children(_ element: AXUIElement) -> [AXUIElement] {
    return elementsAttribute(element, kAXChildrenAttribute as CFString)
}

let requestedApp = argument("app")
let maxDepth = min(max(Int(argument("maxDepth")) ?? 12, 0), 40)
// The C# callers clamp to 5000 (and recipes ask for 2000); a hard cap of 250 here silently
// truncated those queries. The 15 s process timeout in MacAccessibilityInspector still bounds the work.
let maxElements = min(max(Int(argument("maxElements")) ?? 250, 1), 5000)
let maxVisited = min(maxElements * 8, 20000)

guard let application = resolveApplication(requestedApp) else {
    let message = requestedApp.isEmpty
        ? "No frontmost application."
        : "Application '\(requestedApp)' is not running; refusing to inspect a different app."
    fputs(message + "\n", stderr)
    exit(2)
}

let appElement = AXUIElementCreateApplication(application.processIdentifier)
_ = AXUIElementSetMessagingTimeout(appElement, 0.5)
// Tell Chromium/WebKit/Electron apps to populate their AXWebArea accessibility tree.
_ = AXUIElementSetAttributeValue(appElement, "AXEnhancedUserInterface" as CFString, kCFBooleanTrue)

let popupRoles: Set<String> = [
    "AXSheet", "AXPopover", "AXDialog", "AXSystemDialog", "AXAlert", "AXDrawer"
]
let popupSubroles: Set<String> = [
    "AXDialog", "AXSystemDialog", "AXFloatingWindow", "AXSystemFloatingWindow", "AXSheet", "AXPopover", "AXUnknown"
]

func isPopupWindow(_ el: AXUIElement) -> Bool {
    let r = stringAttribute(el, kAXRoleAttribute as CFString)
    let sr = stringAttribute(el, kAXSubroleAttribute as CFString)
    return popupRoles.contains(r) || (r == "AXWindow" && popupSubroles.contains(sr))
}

func appendUnique(_ list: inout [AXUIElement], _ candidates: [AXUIElement]) {
    for c in candidates {
        if !list.contains(where: { CFEqual($0, c) }) {
            list.append(c)
        }
    }
}

func enclosingPopupOrWindow(_ element: AXUIElement) -> AXUIElement? {
    var current: AXUIElement? = element
    for _ in 0..<12 {
        guard let cur = current else { break }
        let r = stringAttribute(cur, kAXRoleAttribute as CFString)
        if popupRoles.contains(r) || r == "AXWindow" { return cur }
        var parentRef: CFTypeRef?
        guard AXUIElementCopyAttributeValue(cur, kAXParentAttribute as CFString, &parentRef) == .success,
              let pVal = parentRef,
              CFGetTypeID(pVal) == AXUIElementGetTypeID() else { break }
        current = unsafeBitCast(pVal, to: AXUIElement.self)
    }
    return nil
}

// Collect active system/XPC overlay popups (Open/Save file panels, Download/Open-with alerts,
// Gatekeeper/permission dialogs) that macOS renders from helper processes over the active app.
func systemOverlayPopupRoots() -> [AXUIElement] {
    let overlayBundleIds: Set<String> = [
        "com.apple.appkit.xpc.openAndSavePanelService",
        "com.apple.coreservices.uiagent",
        "com.apple.UserNotificationCenter",
        "com.apple.SecurityAgent",
        "com.apple.universalaccessAuthWarn"
    ]
    var overlayRoots: [AXUIElement] = []
    for proc in NSWorkspace.shared.runningApplications where !proc.isTerminated {
        let bid = proc.bundleIdentifier ?? ""
        let isOverlay = overlayBundleIds.contains(bid) ||
            bid.localizedCaseInsensitiveContains("openAndSavePanelService")
        guard isOverlay else { continue }
        let axProc = AXUIElementCreateApplication(proc.processIdentifier)
        _ = AXUIElementSetMessagingTimeout(axProc, 0.35)
        let wins = elementsAttribute(axProc, kAXWindowsAttribute as CFString)
        for w in wins {
            if let rect = bounds(w), rect.width >= 60, rect.height >= 40 {
                appendUnique(&overlayRoots, [w])
            }
        }
    }
    return overlayRoots
}

let reportedWindows = elementsAttribute(appElement, kAXWindowsAttribute as CFString)
let focusedWindows = elementsAttribute(appElement, kAXFocusedWindowAttribute as CFString)
let mainWindows = elementsAttribute(appElement, kAXMainWindowAttribute as CFString)
let allCandidateWindows = focusedWindows + mainWindows + reportedWindows

// Priority 1: Active sheets, popovers, dialogs, floating popups (e.g. Download bubbles, Open/Save sheets),
// and macOS system/XPC modal dialogs hovering over the application so they are NEVER starved by main window content.
var roots: [AXUIElement] = []
appendUnique(&roots, systemOverlayPopupRoots())

for w in allCandidateWindows {
    appendUnique(&roots, elementsAttribute(w, "AXSheets" as CFString))
    let directPopups = children(w).filter { popupRoles.contains(stringAttribute($0, kAXRoleAttribute as CFString)) }
    appendUnique(&roots, directPopups)
}

for focusedEl in elementsAttribute(appElement, kAXFocusedUIElementAttribute as CFString) {
    if let container = enclosingPopupOrWindow(focusedEl), isPopupWindow(container) {
        appendUnique(&roots, [container])
    }
}

appendUnique(&roots, allCandidateWindows.filter { isPopupWindow($0) })

// Priority 2: Focused & main standard AXWindow roots.
appendUnique(&roots, focusedWindows.filter { stringAttribute($0, kAXRoleAttribute as CFString) == "AXWindow" })
appendUnique(&roots, mainWindows.filter { stringAttribute($0, kAXRoleAttribute as CFString) == "AXWindow" })
appendUnique(&roots, reportedWindows.filter { stringAttribute($0, kAXRoleAttribute as CFString) == "AXWindow" })

// Fall back to non-window roots only if macOS exposes no actual app window.
if roots.isEmpty { roots = reportedWindows }
if roots.isEmpty { roots = [appElement] }

// Keep the menu bar after window/popup roots so a bounded traversal reaches dialogs and controls first.
roots += elementsAttribute(appElement, kAXMenuBarAttribute as CFString)

let structuralContainerRoles: Set<String> = [
    "AXGroup", "AXGeneric", "AXScrollArea", "AXSplitGroup", "AXLayoutArea", "AXList"
]

var emitted = 0
var visited = 0
func inspect(_ element: AXUIElement, depth: Int = 0) {
    guard depth <= maxDepth, emitted < maxElements, visited < maxVisited else { return }
    visited += 1
    _ = AXUIElementSetMessagingTimeout(element, 0.5)

    let role = stringAttribute(element, kAXRoleAttribute as CFString)
    let subRole = stringAttribute(element, kAXSubroleAttribute as CFString)
    let title = stringAttribute(element, kAXTitleAttribute as CFString)
    let description = stringAttribute(element, kAXDescriptionAttribute as CFString)
    let value = stringAttribute(element, kAXValueAttribute as CFString)
    let enabled = boolAttribute(element, kAXEnabledAttribute as CFString)
    let focused = boolAttribute(element, kAXFocusedAttribute as CFString)
    let selected = boolAttribute(element, kAXSelectedAttribute as CFString)
    let elementActions = actions(element)

    // Skip empty layout wrappers (very common in browser DOMs / AXWebArea) so they do not
    // consume the emitted element budget before reaching actual interactive controls.
    let hasLabelOrAction = !title.isEmpty || !description.isEmpty || !value.isEmpty ||
        !elementActions.isEmpty || focused || selected || popupRoles.contains(role)
    let isEmptyContainer = structuralContainerRoles.contains(role) && !hasLabelOrAction
    let useful = !isEmptyContainer && (!role.isEmpty || !subRole.isEmpty || hasLabelOrAction)
    if useful {
        var payload: [String: Any] = [
            "depth": depth, "role": role, "subRole": subRole,
            "title": title, "description": description, "value": value,
            "enabled": enabled, "focused": focused, "selected": selected,
            "actions": elementActions
        ]
        if let rect = bounds(element) {
            payload["x"] = Int(rect.origin.x.rounded())
            payload["y"] = Int(rect.origin.y.rounded())
            payload["width"] = Int(rect.size.width.rounded())
            payload["height"] = Int(rect.size.height.rounded())
        }
        if let data = try? JSONSerialization.data(withJSONObject: payload),
           let json = String(data: data, encoding: .utf8) {
            print(json)
            emitted += 1
        }
    }

    let kids = children(element)
    // Always traverse popup/sheet/dialog overlays FIRST, then AXWebArea, then surrounding chrome.
    let popupKids = kids.filter { popupRoles.contains(stringAttribute($0, kAXRoleAttribute as CFString)) }
    let webKids = kids.filter { stringAttribute($0, kAXRoleAttribute as CFString) == "AXWebArea" }
    let otherKids = (popupKids.isEmpty && webKids.isEmpty)
        ? kids
        : kids.filter {
            let r = stringAttribute($0, kAXRoleAttribute as CFString)
            return !popupRoles.contains(r) && r != "AXWebArea"
        }
    for child in popupKids + webKids + otherKids {
        if emitted >= maxElements || visited >= maxVisited { break }
        if stringAttribute(child, kAXRoleAttribute as CFString) == "AXMenuBar" { continue }
        inspect(child, depth: depth + 1)
    }
}

for root in roots {
    if emitted >= maxElements { break }
    inspect(root)
}
