import Contacts
import Foundation

struct ContactDTO: Codable {
    let name: String
    let nickname: String
    let phones: [String]
    let emails: [String]
    let source: String
}

struct OutputDTO: Codable {
    let success: Bool
    let error: String?
    let contacts: [ContactDTO]
}

func printJson(_ payload: OutputDTO) {
    let encoder = JSONEncoder()
    if let data = try? encoder.encode(payload),
       let text = String(data: data, encoding: .utf8) {
        print(text)
    }
}

let store = CNContactStore()
let semaphore = DispatchSemaphore(value: 0)
var granted = false
var authError: Error?

store.requestAccess(for: .contacts) { ok, err in
    granted = ok
    authError = err
    semaphore.signal()
}
semaphore.wait()

guard granted else {
    let msg = authError?.localizedDescription
        ?? "Contacts permission denied. Grant Contacts access in System Settings > Privacy & Security > Contacts."
    printJson(OutputDTO(success: false, error: msg, contacts: []))
    exit(0)
}

let keys: [CNKeyDescriptor] = [
    CNContactFormatter.descriptorForRequiredKeys(for: .fullName),
    CNContactGivenNameKey as CNKeyDescriptor,
    CNContactMiddleNameKey as CNKeyDescriptor,
    CNContactFamilyNameKey as CNKeyDescriptor,
    CNContactNicknameKey as CNKeyDescriptor,
    CNContactOrganizationNameKey as CNKeyDescriptor,
    CNContactPhoneNumbersKey as CNKeyDescriptor,
    CNContactEmailAddressesKey as CNKeyDescriptor
]

let request = CNContactFetchRequest(keysToFetch: keys)
var results: [ContactDTO] = []

do {
    try store.enumerateContacts(with: request) { contact, _ in
        let formatted = (CNContactFormatter.string(from: contact, style: .fullName) ?? "")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        let fallbackParts = [contact.givenName, contact.middleName, contact.familyName]
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
        let name = !formatted.isEmpty
            ? formatted
            : (!fallbackParts.isEmpty
                ? fallbackParts.joined(separator: " ")
                : contact.organizationName.trimmingCharacters(in: .whitespacesAndNewlines))
        let nickname = contact.nickname.trimmingCharacters(in: .whitespacesAndNewlines)
        let phones = contact.phoneNumbers
            .map { $0.value.stringValue.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
        let emails = contact.emailAddresses
            .map { ($0.value as String).trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }

        if !name.isEmpty || !nickname.isEmpty {
            results.append(ContactDTO(
                name: name.isEmpty ? nickname : name,
                nickname: nickname,
                phones: phones,
                emails: emails,
                source: "macos-contacts"
            ))
        }
    }
    printJson(OutputDTO(success: true, error: nil, contacts: results))
} catch {
    printJson(OutputDTO(success: false, error: "Failed to read macOS Contacts: \(error.localizedDescription)", contacts: []))
}
