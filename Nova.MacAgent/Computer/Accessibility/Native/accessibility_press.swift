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

func elementsAttribute(_ element: AXUIElement, _ attribute: CFString) -> [AXUIElement] {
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
    elementsAttribute(element, kAXChildrenAttribute as CFString)
}

func contains(_ actual: String, _ expected: String) -> Bool {
    expected.isEmpty || actual.range(of: expected, options: [.caseInsensitive, .diacriticInsensitive]) != nil
}

func equalsIfProvided(_ actual: String, _ expected: String) -> Bool {
    expected.isEmpty || actual.compare(expected, options: [.caseInsensitive, .diacriticInsensitive]) == .orderedSame
}

func containsTitle(_ actual: String, _ expected: String) -> Bool {
    if expected.isEmpty { return true }
    guard let range = actual.range(of: expected, options: [.caseInsensitive, .diacriticInsensitive]) else {
        return false
    }
    // Single-word selectors should match a word, not a substring inside another word (Find in Finder).
    if expected.unicodeScalars.allSatisfy({ CharacterSet.alphanumerics.contains($0) }) {
        let beforeIsWord: Bool
        if range.lowerBound > actual.startIndex {
            beforeIsWord = actual[actual.index(before: range.lowerBound)].unicodeScalars.allSatisfy {
                CharacterSet.alphanumerics.contains($0)
            }
        } else {
            beforeIsWord = false
        }
        let afterIsWord: Bool
        if range.upperBound < actual.endIndex {
            afterIsWord = actual[range.upperBound].unicodeScalars.allSatisfy {
                CharacterSet.alphanumerics.contains($0)
            }
        } else {
            afterIsWord = false
        }
        if beforeIsWord || afterIsWord { return false }
    }
    return true
}

let appName = argument("app")
let role = argument("role")
let titleEquals = argument("titleEquals")
let titleContains = argument("titleContains")
let nameContains = argument("nameContains")
let descriptionContains = argument("descriptionContains")
let valueContains = argument("valueContains")
let action = argument("action").isEmpty ? "AXPress" : argument("action")
let maxDepth = min(max(Int(argument("maxDepth")) ?? 12, 0), 40)
let allowClickFallback = argument("allowClickFallback").lowercased() == "true"

func elementBounds(_ element: AXUIElement) -> CGRect? {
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

func groundedClick(_ element: AXUIElement, role: String, title: String, description: String, value: String) -> Bool {
    if actions(element).contains("AXScrollToVisible") {
        _ = AXUIElementPerformAction(element, "AXScrollToVisible" as CFString)
        usleep(120_000)
    }
    guard let rect = elementBounds(element) else { return false }
    let center = CGPoint(x: rect.midX, y: rect.midY)
    guard let move = CGEvent(mouseEventSource: nil, mouseType: .mouseMoved, mouseCursorPosition: center, mouseButton: .left),
          let down = CGEvent(mouseEventSource: nil, mouseType: .leftMouseDown, mouseCursorPosition: center, mouseButton: .left),
          let up = CGEvent(mouseEventSource: nil, mouseType: .leftMouseUp, mouseCursorPosition: center, mouseButton: .left) else {
        return false
    }
    move.post(tap: .cghidEventTap)
    usleep(40_000)
    down.post(tap: .cghidEventTap)
    usleep(40_000)
    up.post(tap: .cghidEventTap)

    let payload: [String: Any] = [
        "success": true, "role": role,
        "title": title, "description": description, "value": value,
        "action": "grounded_click", "error": "success",
        "x": Int(center.x.rounded()), "y": Int(center.y.rounded())
    ]
    if let data = try? JSONSerialization.data(withJSONObject: payload),
       let json = String(data: data, encoding: .utf8) { print(json) }
    return true
}

func findAndPress(_ element: AXUIElement, depth: Int = 0) -> Bool {
    if depth > maxDepth { return false }
    let elementRole = stringAttribute(element, kAXRoleAttribute as CFString)
    let title = stringAttribute(element, kAXTitleAttribute as CFString)
    let description = stringAttribute(element, kAXDescriptionAttribute as CFString)
    let value = stringAttribute(element, kAXValueAttribute as CFString)
    let enabled = boolAttribute(element, kAXEnabledAttribute as CFString)
    let elementActions = actions(element)
    // Many apps (Notes, Mail, ...) put the visible label in AXDescription or AXValue
    // instead of AXTitle. Match a name against all three so a single selector works
    // everywhere without per-app patches.
    let combinedName = [title, description, value]
        .filter { !$0.isEmpty }
        .joined(separator: " ")

    let textMatches = equalsIfProvided(elementRole, role) &&
        equalsIfProvided(title, titleEquals) && containsTitle(title, titleContains) &&
        contains(description, descriptionContains) && contains(value, valueContains) &&
        containsTitle(combinedName, nameContains) &&
        enabled

    if textMatches && elementActions.contains(action) {
        let result = AXUIElementPerformAction(element, action as CFString)
        if result == .success {
            let payload: [String: Any] = [
                "success": true, "role": elementRole,
                "title": title, "description": description, "value": value,
                "action": action, "error": String(describing: result)
            ]
            if let data = try? JSONSerialization.data(withJSONObject: payload),
               let json = String(data: data, encoding: .utf8) { print(json) }
            return true
        }
        // Some web/Electron controls list AXPress but reject it (cannotComplete);
        // fall back to a grounded click on this exact element's screen bounds.
        if groundedClick(element, role: elementRole, title: title, description: description, value: value) {
            return true
        }
        let payload: [String: Any] = [
            "success": false, "role": elementRole,
            "title": title, "description": description, "value": value,
            "action": action, "error": String(describing: result)
        ]
        if let data = try? JSONSerialization.data(withJSONObject: payload),
           let json = String(data: data, encoding: .utf8) { print(json) }
        return false
    }
    if textMatches && allowClickFallback &&
        groundedClick(element, role: elementRole, title: title, description: description, value: value) {
        return true
    }
    for child in children(element) {
        if findAndPress(child, depth: depth + 1) { return true }
    }
    return false
}

guard let application = resolveApplication(appName) else {
    let message = appName.isEmpty
        ? "No frontmost application."
        : "Application '\(appName)' is not running; refusing to press in a different app."
    let payload: [String: Any] = ["success": false, "error": message]
    if let data = try? JSONSerialization.data(withJSONObject: payload),
       let json = String(data: data, encoding: .utf8) {
        print(json)
    }
    exit(1)
}
let appElement = AXUIElementCreateApplication(application.processIdentifier)
_ = AXUIElementSetMessagingTimeout(appElement, 0.5)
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
        for w in elementsAttribute(axProc, kAXWindowsAttribute as CFString) {
            if let rect = elementBounds(w), rect.width >= 60, rect.height >= 40 {
                appendUnique(&overlayRoots, [w])
            }
        }
    }
    return overlayRoots
}

// Search popups, sheets, dialogs, and macOS Open/Save/Alert overlays BEFORE main app windows.
let reportedWindows = elementsAttribute(appElement, kAXWindowsAttribute as CFString)
let focusedWindows = elementsAttribute(appElement, kAXFocusedWindowAttribute as CFString)
let mainWindows = elementsAttribute(appElement, kAXMainWindowAttribute as CFString)
let allCandidateWindows = focusedWindows + mainWindows + reportedWindows

var roots: [AXUIElement] = []
appendUnique(&roots, systemOverlayPopupRoots())
for w in allCandidateWindows {
    appendUnique(&roots, elementsAttribute(w, "AXSheets" as CFString))
    appendUnique(&roots, children(w).filter { popupRoles.contains(stringAttribute($0, kAXRoleAttribute as CFString)) })
}
appendUnique(&roots, allCandidateWindows.filter { isPopupWindow($0) })
appendUnique(&roots, focusedWindows.filter { stringAttribute($0, kAXRoleAttribute as CFString) == "AXWindow" })
appendUnique(&roots, mainWindows.filter { stringAttribute($0, kAXRoleAttribute as CFString) == "AXWindow" })
appendUnique(&roots, reportedWindows.filter { stringAttribute($0, kAXRoleAttribute as CFString) == "AXWindow" })
if roots.isEmpty { roots = reportedWindows }
if roots.isEmpty { roots = [appElement] }
roots += elementsAttribute(appElement, kAXMenuBarAttribute as CFString)
for root in roots where findAndPress(root) { exit(0) }
print("{\"success\":false,\"error\":\"No matching accessibility element was pressed.\"}")
exit(2)
