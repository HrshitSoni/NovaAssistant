import Carbon
import Cocoa
import CoreGraphics
import ApplicationServices

func argument(_ name: String) -> String {
    let prefix = name + "="
    for item in CommandLine.arguments.dropFirst() where item.hasPrefix(prefix) {
        return String(item.dropFirst(prefix.count))
    }
    return ""
}

func emit(_ state: String, _ message: String) -> Never {
    let payload: [String: Any] = ["state": state, "message": message]
    if let data = try? JSONSerialization.data(withJSONObject: payload),
       let json = String(data: data, encoding: .utf8) {
        print(json)
    }
    exit(state == "allowed" ? 0 : 1)
}

func automationState(_ bundleID: String, ask: Bool) -> (String, String) {
    var target = AEAddressDesc()
    let data = Array(bundleID.utf8)
    let createStatus = data.withUnsafeBytes { raw in
        AECreateDesc(DescType(typeApplicationBundleID), raw.baseAddress, data.count, &target)
    }
    guard createStatus == noErr else {
        return ("unknown", "could not build Apple Event target (\(createStatus))")
    }
    defer { AEDisposeDesc(&target) }

    let result = AEDeterminePermissionToAutomateTarget(
        &target,
        AEEventClass(typeWildCard),
        AEEventID(typeWildCard),
        ask)

    switch result {
    case 0: return ("allowed", "automation allowed for \(bundleID)")
    case -1743: return ("denied", "automation denied for \(bundleID)")
    case -1744: return ("needsConsent", "macOS can ask for automation permission for \(bundleID)")
    case -600: return ("unknown", "\(bundleID) is not running")
    default: return ("unknown", "automation check returned \(result) for \(bundleID)")
    }
}

func screenRecordingState(ask: Bool) -> (String, String) {
    if CGPreflightScreenCaptureAccess() {
        return ("allowed", "screen recording allowed")
    }
    if ask {
        _ = CGRequestScreenCaptureAccess()
        if CGPreflightScreenCaptureAccess() {
            return ("allowed", "screen recording allowed")
        }
    }
    return ("denied", "screen recording is not granted")
}

func accessibilityState(ask: Bool) -> (String, String) {
    let options = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: ask] as CFDictionary
    if AXIsProcessTrustedWithOptions(options) {
        return ("allowed", "accessibility allowed")
    }
    return ("denied", "accessibility is not granted")
}

let kind = argument("kind").lowercased()
let target = argument("target")
let ask = argument("ask") == "true"

switch kind {
case "automation":
    guard !target.isEmpty else { emit("unknown", "automation needs target=<bundle id>") }
    let (state, message) = automationState(target, ask: ask)
    emit(state, message)
case "screen-recording", "screen":
    let (state, message) = screenRecordingState(ask: ask)
    emit(state, message)
case "accessibility", "ax":
    let (state, message) = accessibilityState(ask: ask)
    emit(state, message)
default:
    emit("unknown", "unknown permission kind '\(kind)'")
}
