import Cocoa
import ApplicationServices

func argument(_ name: String) -> String {
    let prefix = name + "="

    for argument in CommandLine.arguments.dropFirst() {
        if argument.hasPrefix(prefix) {
            return String(argument.dropFirst(prefix.count))
        }
    }

    return ""
}

func hasArgument(_ name: String) -> Bool {
    let prefix = name + "="

    return CommandLine.arguments.dropFirst().contains {
        $0.hasPrefix(prefix)
    }
}

func stringAttribute(
    _ element: AXUIElement,
    _ attribute: CFString
) -> String {
    var value: CFTypeRef?

    let result = AXUIElementCopyAttributeValue(
        element,
        attribute,
        &value
    )

    guard result == .success,
          let value = value else {
        return ""
    }

    return String(describing: value)
}

func boolAttribute(
    _ element: AXUIElement,
    _ attribute: CFString
) -> Bool {
    var value: CFTypeRef?

    let result = AXUIElementCopyAttributeValue(
        element,
        attribute,
        &value
    )

    guard result == .success,
          let value = value else {
        return false
    }

    return (value as? Bool) ?? false
}

func children(
    _ element: AXUIElement
) -> [AXUIElement] {
    var value: CFTypeRef?

    let result = AXUIElementCopyAttributeValue(
        element,
        kAXChildrenAttribute as CFString,
        &value
    )

    guard result == .success,
          let value = value as? [AXUIElement] else {
        return []
    }

    return value
}

func contains(
    _ actual: String,
    _ expected: String
) -> Bool {
    if expected.isEmpty {
        return true
    }

    return actual.range(
        of: expected,
        options: [.caseInsensitive, .diacriticInsensitive]
    ) != nil
}

func equalsIfProvided(
    _ actual: String,
    _ expected: String
) -> Bool {
    if expected.isEmpty {
        return true
    }

    return actual.compare(
        expected,
        options: [.caseInsensitive, .diacriticInsensitive]
    ) == .orderedSame
}

let role = argument("role")
let titleEquals = argument("titleEquals")
let titleContains = argument("titleContains")
let descriptionContains = argument("descriptionContains")
let valueContains = argument("valueContains")
let targetValue = hasArgument("text")
    ? argument("text")
    : argument("value")
let mode = argument("mode").isEmpty
    ? "replace"
    : argument("mode").lowercased()
let maxDepth = Int(argument("maxDepth")) ?? 8

enum ValueUpdateOutcome {
    case notFound
    case succeeded
    case failed
}

func printPayload(
    success: Bool,
    applied: Bool,
    role: String,
    title: String,
    description: String,
    error: String
) {
    let payload: [String: Any] = [
        "success": success,
        "applied": applied,
        "role": role,
        "title": title,
        "description": description,
        "mode": mode,
        "error": error
    ]

    if let data = try? JSONSerialization.data(
        withJSONObject: payload
    ),
       let json = String(data: data, encoding: .utf8) {
        print(json)
    }
}

func findAndSetValue(
    _ element: AXUIElement,
    depth: Int = 0
) -> ValueUpdateOutcome {
    if depth > maxDepth {
        return .notFound
    }

    let elementRole = stringAttribute(
        element,
        kAXRoleAttribute as CFString
    )

    let title = stringAttribute(
        element,
        kAXTitleAttribute as CFString
    )

    let description = stringAttribute(
        element,
        kAXDescriptionAttribute as CFString
    )

    let value = stringAttribute(
        element,
        kAXValueAttribute as CFString
    )

    let enabled = boolAttribute(
        element,
        kAXEnabledAttribute as CFString
    )

    var settable = DarwinBoolean(false)
    let settableResult = AXUIElementIsAttributeSettable(
        element,
        kAXValueAttribute as CFString,
        &settable
    )

    let matches =
        equalsIfProvided(elementRole, role) &&
        equalsIfProvided(title, titleEquals) &&
        contains(title, titleContains) &&
        contains(description, descriptionContains) &&
        contains(value, valueContains) &&
        enabled &&
        settableResult == .success &&
        settable.boolValue

    if matches {
        if mode == "only_if_empty" && !value.isEmpty {
            printPayload(
                success: true,
                applied: false,
                role: elementRole,
                title: title,
                description: description,
                error: "Skipped because the field is not empty."
            )
            return .succeeded
        }

        if mode == "stop_if_non_empty" && !value.isEmpty {
            printPayload(
                success: false,
                applied: false,
                role: elementRole,
                title: title,
                description: description,
                error: "Stopped because the field is not empty."
            )
            return .failed
        }

        let newValue = mode == "append"
            ? value + targetValue
            : targetValue

        var result: AXError

        if mode == "clear_then_type" {
            result = AXUIElementSetAttributeValue(
                element,
                kAXValueAttribute as CFString,
                "" as CFTypeRef
            )

            if result == .success {
                result = AXUIElementSetAttributeValue(
                    element,
                    kAXValueAttribute as CFString,
                    newValue as CFTypeRef
                )
            }
        } else {
            result = AXUIElementSetAttributeValue(
                element,
                kAXValueAttribute as CFString,
                newValue as CFTypeRef
            )
        }

        printPayload(
            success: result == .success,
            applied: result == .success,
            role: elementRole,
            title: title,
            description: description,
            error: String(describing: result)
        )

        return result == .success ? .succeeded : .failed
    }

    for child in children(element) {
        let outcome = findAndSetValue(child, depth: depth + 1)

        if outcome != .notFound {
            return outcome
        }
    }

    return .notFound
}

let validModes = [
    "replace",
    "append",
    "clear_then_type",
    "only_if_empty",
    "stop_if_non_empty"
]

if !validModes.contains(mode) {
    print("{\"success\":false,\"error\":\"Unsupported edit mode.\"}")
    exit(1)
}

let requestedApp = argument("app").trimmingCharacters(in: .whitespacesAndNewlines)
let application: NSRunningApplication?
if requestedApp.isEmpty {
    application = NSWorkspace.shared.frontmostApplication
} else {
    let target = (requestedApp as NSString).lastPathComponent
        .replacingOccurrences(of: ".app", with: "", options: .caseInsensitive)
    application = NSWorkspace.shared.runningApplications.first { app in
        guard !app.isTerminated else { return false }
        let localizedName = app.localizedName ?? ""
        let bundleID = app.bundleIdentifier ?? ""
        let bundleName = app.bundleURL?.deletingPathExtension().lastPathComponent ?? ""
        return localizedName.compare(target, options: .caseInsensitive) == .orderedSame ||
            bundleID.compare(target, options: .caseInsensitive) == .orderedSame ||
            bundleName.compare(target, options: .caseInsensitive) == .orderedSame
    }
}

guard let application else {
    let message = requestedApp.isEmpty
        ? "No frontmost application."
        : "Application '\(requestedApp)' is not running; refusing to inspect a different app."
    let escaped = message.replacingOccurrences(of: "\\", with: "\\\\")
        .replacingOccurrences(of: "\"", with: "\\\"")
    print("{\"success\":false,\"error\":\"\(escaped)\"}")
    exit(1)
}

let appElement = AXUIElementCreateApplication(application.processIdentifier)
_ = AXUIElementSetMessagingTimeout(appElement, 0.5)

// Prefer real app windows over desktop/menu-bar roots. Finder can expose the
// desktop AXScrollArea before its Recents AXWindow, which does not contain the search field.
func setValueElementsAttribute(_ element: AXUIElement, _ attribute: CFString) -> [AXUIElement] {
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

func isActualWindow(_ element: AXUIElement) -> Bool {
    stringAttribute(element, kAXRoleAttribute as CFString) == "AXWindow"
}

let popupRoles: Set<String> = ["AXSheet", "AXPopover", "AXDialog", "AXSystemDialog", "AXAlert", "AXDrawer"]
let popupSubroles: Set<String> = ["AXDialog", "AXSystemDialog", "AXFloatingWindow", "AXSystemFloatingWindow", "AXSheet", "AXPopover", "AXUnknown"]

func appendUniqueRoot(_ list: inout [AXUIElement], _ items: [AXUIElement]) {
    for item in items {
        if !list.contains(where: { CFEqual($0, item) }) {
            list.append(item)
        }
    }
}

var roots: [AXUIElement] = []
// Include active macOS Open/Save XPC panel windows first so Save-As / Open filename inputs work seamlessly.
for proc in NSWorkspace.shared.runningApplications where !proc.isTerminated {
    let bid = proc.bundleIdentifier ?? ""
    if bid == "com.apple.appkit.xpc.openAndSavePanelService" ||
       bid.localizedCaseInsensitiveContains("openAndSavePanelService") {
        let axProc = AXUIElementCreateApplication(proc.processIdentifier)
        _ = AXUIElementSetMessagingTimeout(axProc, 0.35)
        appendUniqueRoot(&roots, setValueElementsAttribute(axProc, kAXWindowsAttribute as CFString))
    }
}

let focusedWins = setValueElementsAttribute(appElement, kAXFocusedWindowAttribute as CFString)
let mainWins = setValueElementsAttribute(appElement, kAXMainWindowAttribute as CFString)
let allWins = setValueElementsAttribute(appElement, kAXWindowsAttribute as CFString)
let candidates = focusedWins + mainWins + allWins

for w in candidates {
    appendUniqueRoot(&roots, setValueElementsAttribute(w, "AXSheets" as CFString))
    appendUniqueRoot(&roots, children(w).filter { popupRoles.contains(stringAttribute($0, kAXRoleAttribute as CFString)) })
}
appendUniqueRoot(&roots, candidates.filter {
    let r = stringAttribute($0, kAXRoleAttribute as CFString)
    let sr = stringAttribute($0, kAXSubroleAttribute as CFString)
    return popupRoles.contains(r) || (r == "AXWindow" && popupSubroles.contains(sr))
})
appendUniqueRoot(&roots, focusedWins.filter { isActualWindow($0) })
appendUniqueRoot(&roots, mainWins.filter { isActualWindow($0) })
appendUniqueRoot(&roots, allWins.filter { isActualWindow($0) })
if roots.isEmpty {
    roots = [appElement]
}

var setValueSucceeded = false
var setValueFailed = false
for rootElement in roots {
    switch findAndSetValue(rootElement) {
    case .notFound:
        continue
    case .failed:
        setValueFailed = true
    case .succeeded:
        setValueSucceeded = true
    }
    if setValueSucceeded { break }
}
if !setValueSucceeded {
    if setValueFailed { exit(3) }
    print("{\"success\":false,\"error\":\"No matching editable accessibility element was found.\"}")
    exit(2)
}
