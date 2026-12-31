import Foundation
import IOBluetooth

// Generic Bluetooth control for the Mac agent. It talks to the paired-device list
// directly, so connecting an accessory does not depend on the System Settings UI,
// which exposes device rows as non-pressable text plus several anonymous buttons.
//
// Usage:
//   swift bluetooth_control.swift action=status name="JBL Flip"
//   swift bluetooth_control.swift action=connect name="JBL essential flip 3 SE"
//   swift bluetooth_control.swift action=disconnect address=9c-51-87-86-84-9c
//   swift bluetooth_control.swift action=power_on
//
// Output is one JSON object. Exit code 0 means the requested state is true.

func argument(_ name: String) -> String {
    let prefix = name + "="
    for item in CommandLine.arguments.dropFirst() where item.hasPrefix(prefix) {
        return String(item.dropFirst(prefix.count))
    }
    return ""
}

func emit(_ payload: [String: Any], exitCode: Int32 = 0) -> Never {
    if let data = try? JSONSerialization.data(withJSONObject: payload, options: [.sortedKeys]),
       let text = String(data: data, encoding: .utf8) {
        print(text)
    } else {
        print("{\"success\":false,\"error\":\"could not encode result\"}")
    }
    exit(exitCode)
}

func normalized(_ value: String) -> String {
    value
        .folding(options: [.diacriticInsensitive, .caseInsensitive], locale: .current)
        .trimmingCharacters(in: .whitespacesAndNewlines)
}

func tokens(_ value: String) -> [String] {
    normalized(value)
        .components(separatedBy: CharacterSet.alphanumerics.inverted)
        .filter { !$0.isEmpty }
}

/// Scores how well a paired device name answers the user's words.
/// Word order and punctuation do not matter: a speaker named
/// "JBL Flip Essential 3 SE" must answer "JBL essential flip 3 SE".
func score(deviceName: String, query: String) -> Int {
    let device = normalized(deviceName)
    let asked = normalized(query)
    if asked.isEmpty || device.isEmpty { return 0 }
    if device == asked { return 10_000 }

    let deviceTokens = tokens(deviceName)
    let queryTokens = tokens(query)
    if queryTokens.isEmpty { return 0 }

    let deviceSet = Set(deviceTokens)
    let querySet = Set(queryTokens)
    if querySet == deviceSet { return 9_000 + queryTokens.count }
    if querySet.isSubset(of: deviceSet) { return 7_000 + queryTokens.count }
    if device.contains(asked) { return 5_000 + asked.count }

    let everyWordAppears = queryTokens.allSatisfy { word in
        deviceTokens.contains { $0.contains(word) }
    }
    return everyWordAppears ? 4_000 + queryTokens.count : 0
}

struct DeviceMatch {
    let device: IOBluetoothDevice
    let name: String
    let address: String
    let score: Int
}

func pairedDevices() -> [IOBluetoothDevice] {
    (IOBluetoothDevice.pairedDevices() as? [IOBluetoothDevice]) ?? []
}

func allMatches(name: String = "", address: String = "") -> [DeviceMatch] {
    let wantedAddress = normalized(address).replacingOccurrences(of: ":", with: "-")
    return pairedDevices().compactMap { device in
        let deviceName = device.nameOrAddress ?? ""
        let deviceAddress = device.addressString ?? ""
        if !wantedAddress.isEmpty {
            let normalizedAddress = normalized(deviceAddress).replacingOccurrences(of: ":", with: "-")
            return normalizedAddress == wantedAddress
                ? DeviceMatch(device: device, name: deviceName, address: deviceAddress, score: 10_000)
                : nil
        }
        let rank = score(deviceName: deviceName, query: name)
        return rank > 0
            ? DeviceMatch(device: device, name: deviceName, address: deviceAddress, score: rank)
            : nil
    }
}

func resolve(name: String = "", address: String = "") -> (match: DeviceMatch?, error: String?, candidates: [String]) {
    let matches = allMatches(name: name, address: address)
    guard !matches.isEmpty else {
        return (
            nil,
            "No paired Bluetooth device matches '\(name.isEmpty ? address : name)'.",
            pairedDevices().compactMap { $0.nameOrAddress }
        )
    }

    let best = matches.map(\.score).max() ?? 0
    let winners = matches.filter { $0.score == best }
    if winners.count > 1 {
        let names = winners.map { "\($0.name) [\($0.address)]" }
        return (nil, "More than one paired device matches; be more specific.", names)
    }

    return (winners[0], nil, matches.map { "\($0.name) [\($0.address)]" })
}

// IOBluetooth's controller power accessors are exported by the framework but not
// declared in the public Swift module. Calling them through dlsym keeps the helper
// independent of `blueutil` and of any third-party install.
let ioBluetoothPath = "/System/Library/Frameworks/IOBluetooth.framework/IOBluetooth"
typealias GetPower = @convention(c) () -> Int32
typealias SetPower = @convention(c) (Int32) -> Void

func powerFunctions() -> (get: GetPower?, set: SetPower?) {
    guard let handle = dlopen(ioBluetoothPath, RTLD_NOW) else { return (nil, nil) }
    let getter = dlsym(handle, "IOBluetoothPreferenceGetControllerPowerState")
        .map { unsafeBitCast($0, to: GetPower.self) }
    let setter = dlsym(handle, "IOBluetoothPreferenceSetControllerPowerState")
        .map { unsafeBitCast($0, to: SetPower.self) }
    return (getter, setter)
}

func powerIsOn() -> Bool {
    guard let getter = powerFunctions().get else { return false }
    return getter() != 0
}

@discardableResult
func setPower(_ on: Bool, timeout: TimeInterval = 8) -> Bool {
    let functions = powerFunctions()
    guard let getter = functions.get, let setter = functions.set else {
        emit([
            "success": false,
            "error": "This macOS build does not expose Bluetooth power control."
        ], exitCode: 3)
    }

    if (getter() != 0) == on { return true }
    setter(on ? 1 : 0)

    let deadline = Date().addingTimeInterval(timeout)
    while Date() < deadline {
        if (getter() != 0) == on { return true }
        Thread.sleep(forTimeInterval: 0.2)
    }
    return (getter() != 0) == on
}

func waitForConnection(_ device: IOBluetoothDevice, wanted: Bool, timeout: TimeInterval) -> Bool {
    let deadline = Date().addingTimeInterval(timeout)
    repeat {
        if device.isConnected() == wanted { return true }
        Thread.sleep(forTimeInterval: 0.25)
    } while Date() < deadline
    return device.isConnected() == wanted
}

let action = argument("action").isEmpty ? "status" : normalized(argument("action"))
let name = argument("name")
let address = argument("address")
let power = powerIsOn()

func denialHint(_ text: String) -> String {
    "\(text) If Bluetooth is off or access is denied, allow Bluetooth for the app running Nova in " +
    "System Settings > Privacy & Security > Bluetooth."
}

switch action {
case "power_on", "on":
    let ok = setPower(true)
    emit([
        "success": ok,
        "power": powerIsOn(),
        "message": ok ? "Bluetooth is on." : "Bluetooth did not turn on."
    ], exitCode: ok ? 0 : 2)

case "power_off", "off":
    let ok = setPower(false)
    emit([
        "success": ok,
        "power": powerIsOn(),
        "message": ok ? "Bluetooth is off." : "Bluetooth did not turn off."
    ], exitCode: ok ? 0 : 2)

case "status":
    if name.isEmpty && address.isEmpty {
        emit(["success": true, "power": power, "connected": false, "message": "Bluetooth power is \(power ? "on" : "off")."])
    }
    let resolved = resolve(name: name, address: address)
    guard let match = resolved.match else {
        emit([
            "success": false,
            "power": power,
            "connected": false,
            "error": denialHint(resolved.error ?? "No device matched."),
            "candidates": resolved.candidates
        ], exitCode: 4)
    }
    emit([
        "success": true,
        "power": power,
        "connected": match.device.isConnected(),
        "name": match.name,
        "address": match.address,
        "message": "\(match.name) is \(match.device.isConnected() ? "connected" : "not connected")."
    ])

case "connect":
    guard !name.isEmpty || !address.isEmpty else {
        emit(["success": false, "error": "connect requires a device name or address."], exitCode: 2)
    }
    guard setPower(true) else {
        emit(["success": false, "power": powerIsOn(), "error": denialHint("Bluetooth could not be turned on.")], exitCode: 2)
    }
    let resolved = resolve(name: name, address: address)
    guard let match = resolved.match else {
        emit([
            "success": false,
            "power": true,
            "connected": false,
            "error": denialHint(resolved.error ?? "No device matched."),
            "candidates": resolved.candidates
        ], exitCode: 4)
    }
    if match.device.isConnected() {
        emit([
            "success": true,
            "power": true,
            "connected": true,
            "name": match.name,
            "address": match.address,
            "message": "\(match.name) is already connected."
        ])
    }

    let result = match.device.openConnection()
    let connected = waitForConnection(match.device, wanted: true, timeout: 20)
    emit([
        "success": connected,
        "power": powerIsOn(),
        "connected": connected,
        "name": match.name,
        "address": match.address,
        "result": Int(result),
        "message": connected
            ? "Connected to \(match.name)."
            : denialHint("macOS accepted the request but \(match.name) did not connect.")
    ], exitCode: connected ? 0 : 2)

case "disconnect":
    guard !name.isEmpty || !address.isEmpty else {
        emit(["success": false, "error": "disconnect requires a device name or address."], exitCode: 2)
    }
    let resolved = resolve(name: name, address: address)
    guard let match = resolved.match else {
        emit([
            "success": false,
            "connected": false,
            "error": denialHint(resolved.error ?? "No device matched."),
            "candidates": resolved.candidates
        ], exitCode: 4)
    }
    if !match.device.isConnected() {
        emit([
            "success": true,
            "power": powerIsOn(),
            "connected": false,
            "name": match.name,
            "address": match.address,
            "message": "\(match.name) is already disconnected."
        ])
    }
    match.device.closeConnection()
    let disconnected = waitForConnection(match.device, wanted: false, timeout: 10)
    emit([
        "success": disconnected,
        "power": powerIsOn(),
        "connected": !disconnected,
        "name": match.name,
        "address": match.address,
        "message": disconnected
            ? "Disconnected from \(match.name)."
            : "\(match.name) is still connected."
    ], exitCode: disconnected ? 0 : 2)

case "list":
    let devices = pairedDevices().map { device -> [String: Any] in
        [
            "name": device.nameOrAddress ?? "",
            "address": device.addressString ?? "",
            "connected": device.isConnected()
        ]
    }
    emit(["success": true, "power": power, "devices": devices])

default:
    emit(["success": false, "error": "unknown action '\(action)'"], exitCode: 2)
}
