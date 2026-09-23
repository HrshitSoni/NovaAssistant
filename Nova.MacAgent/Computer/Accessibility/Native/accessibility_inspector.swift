import Cocoa
import ApplicationServices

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

func inspect(
    _ element: AXUIElement,
    depth: Int = 0,
    maxDepth: Int = 5
) {
    if depth > maxDepth {
        return
    }

    let role =
        stringAttribute(
            element,
            kAXRoleAttribute as CFString
        )

    let subRole =
        stringAttribute(
            element,
            kAXSubroleAttribute as CFString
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

    let focused =
        boolAttribute(
            element,
            kAXFocusedAttribute as CFString
        )

    let selected =
        boolAttribute(
            element,
            kAXSelectedAttribute as CFString
        )

    // Skip completely empty structural groups.
    let elementActions =
        actions(element)

    let useful =
        !role.isEmpty ||
        !subRole.isEmpty ||
        !title.isEmpty ||
        !description.isEmpty ||
        !value.isEmpty ||
        !elementActions.isEmpty ||
        focused ||
        selected

    if useful {
        let payload: [String: Any] = [
            "depth": depth,
            "role": role,
            "subRole": subRole,
            "title": title,
            "description": description,
            "value": value,
            "enabled": enabled,
            "focused": focused,
            "selected": selected,
            "actions": elementActions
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
    }

    for child in children(element) {
        inspect(
            child,
            depth: depth + 1,
            maxDepth: maxDepth
        )
    }
}

guard
    let frontmost =
        NSWorkspace.shared.frontmostApplication
else {
    exit(1)
}

let appElement =
    AXUIElementCreateApplication(
        frontmost.processIdentifier
    )

inspect(appElement)
