import AVFoundation
import Foundation
import Speech

/// Thread-safe 16 kHz mono PCM ring buffer (1.2s pre-roll) + adaptive noise floor tracker
/// + boosted speech tap forwarding for iOS foreground & background voice capture.
final class MobileAudioBuffer: @unchecked Sendable {
    private let lock = NSLock()
    private let preRollMaxSamples = Int(16000 * 0.65)
    private let captureMaxSamples = Int(16000 * 25.0)
    private var preRoll: [Int16] = []
    private var captured: [Int16] = []
    private var isCapturing: Bool = false
    private var latestRawRms: Float = 0.0
    private var noiseFloorRms: Float = 0.0025
    private var activeSpeechRequest: SFSpeechAudioBufferRecognitionRequest?

    func setSpeechRequest(_ req: SFSpeechAudioBufferRecognitionRequest?) {
        lock.lock()
        activeSpeechRequest = req
        lock.unlock()
    }

    func beginCapture(includePreRoll: Bool) {
        lock.lock()
        captured.removeAll(keepingCapacity: true)
        if includePreRoll && !preRoll.isEmpty {
            captured.append(contentsOf: preRoll)
        }
        isCapturing = true
        lock.unlock()
    }

    func finishCaptureWav() -> Data? {
        lock.lock()
        isCapturing = false
        var samples = captured
        captured.removeAll(keepingCapacity: false)
        lock.unlock()

        guard samples.count >= 1600 else { return nil }
        let threshold: Int16 = 220
        let pad = 1600
        if let first = samples.firstIndex(where: { abs(Int32($0)) >= Int32(threshold) }),
           let last = samples.lastIndex(where: { abs(Int32($0)) >= Int32(threshold) }) {
            let start = max(0, first - pad)
            let end = min(samples.count - 1, last + pad)
            if end > start + 1600 {
                samples = Array(samples[start...end])
            }
        }
        return Self.encodeWav(samples: samples, sampleRate: 16000)
    }

    func cancelCapture() {
        lock.lock()
        isCapturing = false
        captured.removeAll(keepingCapacity: false)
        lock.unlock()
    }

    func resetAll() {
        lock.lock()
        isCapturing = false
        preRoll.removeAll(keepingCapacity: false)
        captured.removeAll(keepingCapacity: false)
        latestRawRms = 0.0
        noiseFloorRms = 0.0025
        activeSpeechRequest = nil
        lock.unlock()
    }

    func audioMetrics() -> (rawRms: Float, noiseFloor: Float) {
        lock.lock()
        let out = (latestRawRms, noiseFloorRms)
        lock.unlock()
        return out
    }

    func append(buffer: AVAudioPCMBuffer) {
        guard let channelData = buffer.floatChannelData else { return }
        let frameCount = Int(buffer.frameLength)
        guard frameCount > 0 else { return }
        let src = channelData[0]

        var sumSq: Float = 0.0
        var peak: Float = 0.0
        for i in 0..<frameCount {
            let v = src[i]
            sumSq += v * v
            let av = abs(v)
            if av > peak { peak = av }
        }
        let rawRms = sqrt(sumSq / Float(frameCount))

        lock.lock()
        let speechReq = activeSpeechRequest
        let capturing = isCapturing
        latestRawRms = rawRms
        if rawRms < noiseFloorRms {
            noiseFloorRms = noiseFloorRms * 0.85 + rawRms * 0.15
        } else if rawRms < noiseFloorRms * 1.9 {
            noiseFloorRms = noiseFloorRms * 0.985 + rawRms * 0.015
        }
        noiseFloorRms = max(0.0005, min(noiseFloorRms, 0.025))
        let floorSnapshot = noiseFloorRms
        lock.unlock()

        let peakGate: Float = capturing ? max(0.005, floorSnapshot * 2.2) : 0.0012
        let boost: Float = (peak > peakGate && peak < 0.30) ? min(2.6, 0.30 / peak) : 1.0

        if let speechReq {
            if boost > 1.05, let boosted = Self.copyBoosted(buffer, gain: boost) {
                speechReq.append(boosted)
            } else {
                speechReq.append(buffer)
            }
        }

        let inRate = buffer.format.sampleRate
        guard inRate > 0 else { return }
        let ratio = inRate / 16000.0
        let outCount = max(1, Int(Double(frameCount) / ratio))
        var chunk = [Int16](repeating: 0, count: outCount)
        for j in 0..<outCount {
            let idx = min(frameCount - 1, Int(Double(j) * ratio))
            let clamped = max(-1.0, min(1.0, src[idx] * boost))
            chunk[j] = Int16(clamped * 32767.0)
        }

        lock.lock()
        preRoll.append(contentsOf: chunk)
        if preRoll.count > preRollMaxSamples {
            preRoll.removeFirst(preRoll.count - preRollMaxSamples)
        }
        if isCapturing {
            captured.append(contentsOf: chunk)
            if captured.count > captureMaxSamples {
                captured.removeFirst(captured.count - captureMaxSamples)
            }
        }
        lock.unlock()
    }

    private static func copyBoosted(_ buffer: AVAudioPCMBuffer, gain: Float) -> AVAudioPCMBuffer? {
        guard let copy = AVAudioPCMBuffer(pcmFormat: buffer.format, frameCapacity: buffer.frameLength),
              let srcData = buffer.floatChannelData,
              let dstData = copy.floatChannelData else { return nil }
        copy.frameLength = buffer.frameLength
        let frames = Int(buffer.frameLength)
        let channels = Int(buffer.format.channelCount)
        for ch in 0..<channels {
            let src = srcData[ch]
            let dst = dstData[ch]
            for i in 0..<frames {
                dst[i] = max(-1.0, min(1.0, src[i] * gain))
            }
        }
        return copy
    }

    private static func encodeWav(samples: [Int16], sampleRate: UInt32) -> Data {
        let numChannels: UInt16 = 1
        let bitsPerSample: UInt16 = 16
        let byteRate = sampleRate * UInt32(numChannels) * UInt32(bitsPerSample / 8)
        let blockAlign = numChannels * (bitsPerSample / 8)
        let dataSize = UInt32(samples.count * MemoryLayout<Int16>.size)
        let riffSize = 36 + dataSize

        var data = Data(capacity: Int(44 + dataSize))
        func appendU16(_ v: UInt16) { var le = v.littleEndian; withUnsafeBytes(of: &le) { data.append(contentsOf: $0) } }
        func appendU32(_ v: UInt32) { var le = v.littleEndian; withUnsafeBytes(of: &le) { data.append(contentsOf: $0) } }

        data.append("RIFF".data(using: .ascii)!)
        appendU32(riffSize)
        data.append("WAVE".data(using: .ascii)!)
        data.append("fmt ".data(using: .ascii)!)
        appendU32(16)
        appendU16(1)
        appendU16(numChannels)
        appendU32(sampleRate)
        appendU32(byteRate)
        appendU16(blockAlign)
        appendU16(bitsPerSample)
        data.append("data".data(using: .ascii)!)
        appendU32(dataSize)
        samples.withUnsafeBufferPointer { ptr in
            if let base = ptr.baseAddress {
                data.append(UnsafeBufferPointer(start: UnsafeRawPointer(base).assumingMemoryBound(to: UInt8.self), count: Int(dataSize)))
            }
        }
        return data
    }
}

/// Plays Nova's neural MP3 reply from Nova.Server via AVAudioPlayer (with live metering),
/// automatically falling back to iOS AVSpeechSynthesizer if offline or synthesis fails.
final class MobileSpeechPlayer: NSObject, AVAudioPlayerDelegate, AVSpeechSynthesizerDelegate, @unchecked Sendable {
    private let synthesizer = AVSpeechSynthesizer()
    private var audioPlayer: AVAudioPlayer?
    private var fetchTask: Task<Void, Never>?
    private var activeToken = UUID()
    private let api: NovaApiClient
    var onDidFinish: (@MainActor () -> Void)?

    init(api: NovaApiClient) {
        self.api = api
        super.init()
        synthesizer.delegate = self
    }

    var isSpeaking: Bool {
        synthesizer.isSpeaking || (audioPlayer?.isPlaying == true) || fetchTask != nil
    }

    var currentPlaybackLevel: Double? {
        guard let player = audioPlayer, player.isPlaying else { return nil }
        player.updateMeters()
        let db = Double(player.averagePower(forChannel: 0))
        return max(0.08, min(0.95, (db + 46.0) / 40.0))
    }

    func speak(_ rawText: String, baseUrl: String, preloadedMp3: Data? = nil) {
        stop()
        let cleaned = Self.cleanForSpeech(rawText)
        guard !cleaned.isEmpty else {
            if let cb = onDidFinish { Task { @MainActor in cb() } }
            return
        }

        if let mp3 = preloadedMp3, mp3.count >= 128 {
            Task { @MainActor [weak self] in
                guard let self else { return }
                if !self.playMp3(mp3) {
                    self.speakLocalFallback(cleaned)
                }
            }
            return
        }

        let token = UUID()
        activeToken = token
        fetchTask = Task { [weak self] in
            guard let self else { return }
            let mp3 = await self.api.synthesizeSpeechMp3(baseUrl: baseUrl, text: cleaned)
            await MainActor.run {
                guard self.activeToken == token, !Task.isCancelled else { return }
                self.fetchTask = nil
                if let mp3, self.playMp3(mp3) {
                    return
                }
                self.speakLocalFallback(cleaned)
            }
        }
    }

    @MainActor
    private func playMp3(_ data: Data) -> Bool {
        do {
            let player = try AVAudioPlayer(data: data)
            player.delegate = self
            player.isMeteringEnabled = true
            player.prepareToPlay()
            audioPlayer = player
            return player.play()
        } catch {
            audioPlayer = nil
            return false
        }
    }

    private func speakLocalFallback(_ text: String) {
        let utterance = AVSpeechUtterance(string: text)
        utterance.rate = 0.50
        utterance.voice = AVSpeechSynthesisVoice(language: "en-IN") ?? AVSpeechSynthesisVoice(language: "en-US")
        synthesizer.speak(utterance)
    }

    func stop() {
        activeToken = UUID()
        fetchTask?.cancel()
        fetchTask = nil
        if let player = audioPlayer {
            player.delegate = nil
            player.stop()
            audioPlayer = nil
        }
        if synthesizer.isSpeaking {
            synthesizer.stopSpeaking(at: .immediate)
        }
    }

    func audioPlayerDidFinishPlaying(_ player: AVAudioPlayer, successfully flag: Bool) {
        audioPlayer = nil
        if let cb = onDidFinish { Task { @MainActor in cb() } }
    }

    func audioPlayerDecodeErrorDidOccur(_ player: AVAudioPlayer, error: Error?) {
        audioPlayer = nil
        if let cb = onDidFinish { Task { @MainActor in cb() } }
    }

    func speechSynthesizer(_ synthesizer: AVSpeechSynthesizer, didFinish utterance: AVSpeechUtterance) {
        if let cb = onDidFinish { Task { @MainActor in cb() } }
    }

    func speechSynthesizer(_ synthesizer: AVSpeechSynthesizer, didCancel utterance: AVSpeechUtterance) {
        if let cb = onDidFinish { Task { @MainActor in cb() } }
    }

    static func cleanForDisplay(_ raw: String) -> String {
        var s = raw
        if let linkRegex = try? NSRegularExpression(pattern: "\\[([^\\]]+)\\]\\((?:https?://|mailto:)[^)]+\\)", options: []) {
            s = linkRegex.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "$1")
        }
        if !s.contains("```") {
            if let h = try? NSRegularExpression(pattern: "(?m)^\\s*#{1,6}\\s+", options: []) {
                s = h.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "")
            }
            if let b = try? NSRegularExpression(pattern: "(?m)^\\s*[\\*•]\\s+", options: []) {
                s = b.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "")
            }
            if let it = try? NSRegularExpression(pattern: "(?<!\\d)\\*([^*\\n]+?)\\*(?!\\d)", options: []) {
                s = it.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "$1")
            }
            for ch in ["**", "__", "~~", "`", "\\(", "\\)", "\\[", "\\]"] {
                s = s.replacingOccurrences(of: ch, with: "")
            }
        }
        return s.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    static func cleanForSpeech(_ raw: String) -> String {
        var s = raw
        if let code = try? NSRegularExpression(pattern: "```[\\s\\S]*?```", options: []) {
            s = code.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "code snippet omitted.")
        }
        if let link = try? NSRegularExpression(pattern: "\\[([^\\]]+)\\]\\((?:https?://|mailto:)[^)]+\\)", options: []) {
            s = link.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "$1")
        }
        if let url = try? NSRegularExpression(pattern: "https?://\\S+", options: []) {
            s = url.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "")
        }
        if let mult = try? NSRegularExpression(pattern: "(\\d)\\s*\\*\\s*(\\d)", options: []) {
            s = mult.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "$1 times $2")
        }
        for ch in ["***", "**", "__", "~~", "`", "*", "#", "|", "•", "\\(", "\\)", "\\[", "\\]"] {
            s = s.replacingOccurrences(of: ch, with: "")
        }
        if let nl = try? NSRegularExpression(pattern: "([^\\.\\!\\?।,:;\\s])[ \\t]*\\n+\\s*", options: []) {
            s = nl.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "$1. ")
        }
        s = s.replacingOccurrences(of: "\\s+", with: " ", options: .regularExpression)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        if s.count > 650 {
            let idx = s.index(s.startIndex, offsetBy: 650)
            s = String(s[..<idx]).trimmingCharacters(in: .whitespacesAndNewlines) + "."
        }
        return s
    }
}
