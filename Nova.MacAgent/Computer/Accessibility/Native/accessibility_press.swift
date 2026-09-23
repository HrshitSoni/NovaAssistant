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

func actions(
    _ element: AXUIElement
) -> [String] {
    var names: CFArray?

    let result =
        AXUIElementCopyActionNames(
            element,
            &names
        )

    guard result == .success,
          let names = names as? [String] else {
        return []
    }

    return names
}

func children(
    _ element: AXUIElement
) -> [AXUIElement] {
    var value: CFTypeRef?

    let result =
        AXUIElementCopyAttributeValue(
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
let titleContains = argument("titleContains")
let descriptionContains = argument("descriptionContains")
let valueContains = argument("valueContains")
let action = argument("action").isEmpty ? "AXPress" : argument("action")
let maxDepth = Int(argument("maxDepth")) ?? 8

func findAndPress(
    _ element: AXUIElement,
    depth: Int = 0
) -> Bool {
    if depth > maxDepth {
        return false
    }

    let elementRole =
        stringAttribute(
            element,
            kAXRoleAttribute as CFString
        )

    let title =
        stringAttribute(
            element,
            kAXTitleAttribute as CFString
        )

    let description =
        stringAttribute(
            element,
            kAXDescriptionAttribute as CFString
        )

    let value =
        stringAttribute(
            element,
            kAXValueAttribute as CFString
        )

    let enabled =
        boolAttribute(
            element,
            kAXEnabledAttribute as CFString
        )

    let elementActions =
        actions(element)

    let matches =
        equalsIfProvided(elementRole, role) &&
        contains(title, titleContains) &&
        contains(description, descriptionContains) &&
        contains(value, valueContains) &&
        elementActions.contains(action) &&
        enabled

    if matches {
        let result =
            AXUIElementPerformAction(
                element,
                action as CFString
            )

        let payload: [String: Any] = [
            "success": result == .success,
            "role": elementRole,
            "title": title,
            "description": description,
            "value": value,
            "action": action,
            "error": String(describing: result)
        ]

        if let data =
            try? JSONSerialization.data(
                withJSONObject: payload
            ),
            let json =
            String(
                data: data,
                encoding: .utf8) {
            print(json)
        }

        return result == .success
    }

    for child in children(element) {
        if findAndPress(
            child,
            depth: depth + 1
        ) {
            return true
        }
    }

    return false
}

guard
    let frontmost =
        NSWorkspace.shared.frontmostApplication
else {
    print("{\"success\":false,\"error\":\"No frontmost application.\"}")
    exit(1)
}

let appElement =
    AXUIElementCreateApplication(
        frontmost.processIdentifier
    )

if !findAndPress(appElement) {
    print("{\"success\":false,\"error\":\"No matching accessibility element was pressed.\"}")
    exit(2)
}
