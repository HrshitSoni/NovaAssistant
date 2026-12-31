import Foundation

struct NovaPingResponse {
    let ok: Bool
    let assistantName: String
    let macAgentConnected: Bool
}

struct NovaAgentResponse {
    let sessionId: String?
    let assistantName: String?
    let status: String
    let message: String
    let prompt: String?
    let confirmMode: String
}

/// Lightweight HTTP client talking to Nova.Server (local Mac LAN today, hosted HTTPS URL later).
final class NovaApiClient {
    private let session: URLSession

    init() {
        let cfg = URLSessionConfiguration.default
        cfg.waitsForConnectivity = false
        cfg.timeoutIntervalForRequest = 30
        self.session = URLSession(configuration: cfg)
    }

    static func normalizedBaseUrl(_ raw: String) -> String {
        var trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        while trimmed.hasSuffix("/") {
            trimmed.removeLast()
        }
        if !trimmed.isEmpty && !trimmed.contains("://") {
            trimmed = "http://\(trimmed)"
        }
        return trimmed
    }

    func ping(baseUrl: String) async -> NovaPingResponse? {
        guard let url = URL(string: "\(Self.normalizedBaseUrl(baseUrl))/ping") else { return nil }
        var req = URLRequest(url: url)
        req.timeoutInterval = 4
        do {
            let (data, resp) = try await session.data(for: req)
            guard let http = resp as? HTTPURLResponse, http.statusCode == 200,
                  let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
                return nil
            }
            return NovaPingResponse(
                ok: (obj["ok"] as? Bool) ?? true,
                assistantName: (obj["assistantName"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? "Nova",
                macAgentConnected: (obj["macAgentConnected"] as? Bool) ?? false
            )
        } catch {
            return nil
        }
    }

    func sendGoal(
        baseUrl: String,
        goal: String,
        sessionId: String,
        confirm: Bool = false,
        inputChannel: String
    ) async throws -> NovaAgentResponse {
        guard let url = URL(string: "\(Self.normalizedBaseUrl(baseUrl))/agent") else {
            throw URLError(.badURL)
        }
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.timeoutInterval = 1800
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        let payload: [String: Any] = [
            "goal": goal,
            "confirm": confirm,
            "sessionId": sessionId,
            "inputChannel": inputChannel
        ]
        req.httpBody = try JSONSerialization.data(withJSONObject: payload)

        let (data, _) = try await session.data(for: req)
        guard let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            let fallbackText = String(data: data, encoding: .utf8) ?? "Couldn't read server response."
            return NovaAgentResponse(sessionId: nil, assistantName: nil, status: "Error", message: fallbackText, prompt: nil, confirmMode: inputChannel)
        }

        let message = (obj["message"] as? String) ?? (obj["summary"] as? String) ?? (obj["error"] as? String) ?? ""
        return NovaAgentResponse(
            sessionId: obj["sessionId"] as? String,
            assistantName: (obj["assistantName"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines),
            status: (obj["status"] as? String) ?? "Completed",
            message: message,
            prompt: obj["prompt"] as? String,
            confirmMode: (obj["confirmMode"] as? String) ?? inputChannel
        )
    }

    func stopExecution(baseUrl: String) async {
        guard let url = URL(string: "\(Self.normalizedBaseUrl(baseUrl))/agent/stop") else { return }
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.timeoutInterval = 5
        _ = try? await session.data(for: req)
    }

    func transcribeWav(baseUrl: String, wavData: Data) async -> String? {
        guard let url = URL(string: "\(Self.normalizedBaseUrl(baseUrl))/voice/transcribe") else { return nil }
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.timeoutInterval = 25
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        let payload: [String: Any] = [
            "audioBase64": wavData.base64EncodedString(),
            "format": "wav"
        ]
        req.httpBody = try? JSONSerialization.data(withJSONObject: payload)
        do {
            let (data, resp) = try await session.data(for: req)
            guard let http = resp as? HTTPURLResponse, http.statusCode == 200,
                  let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any],
                  (obj["success"] as? Bool) == true,
                  let text = obj["text"] as? String else {
                return nil
            }
            let cleaned = text.trimmingCharacters(in: .whitespacesAndNewlines)
            return cleaned.isEmpty ? nil : cleaned
        } catch {
            return nil
        }
    }

    func synthesizeSpeechMp3(baseUrl: String, text: String) async -> Data? {
        guard let url = URL(string: "\(Self.normalizedBaseUrl(baseUrl))/voice/speak") else { return nil }
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.timeoutInterval = 12
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        let payload: [String: Any] = ["text": text]
        req.httpBody = try? JSONSerialization.data(withJSONObject: payload)
        do {
            let (data, resp) = try await session.data(for: req)
            guard let http = resp as? HTTPURLResponse, http.statusCode == 200, data.count >= 128 else {
                return nil
            }
            return data
        } catch {
            return nil
        }
    }
}
