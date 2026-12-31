import AppKit
import AVFoundation
import Carbon
@preconcurrency import Contacts
import Foundation
import Speech
import SwiftUI

// MARK: - Thread-safe 16kHz Mono PCM Recorder + Pre-Roll Ring Buffer (No Audio Files on Disk)

final class AudioBufferRecorder: @unchecked Sendable {
    private let lock = NSLock()
    private let targetRate: Double = 16000.0
    private let preRollMaxSamples = Int(16000 * 1.2) // 1.2s pre-roll keeps "Hey Nova <cmd>" without sending dead air
    private let captureMaxSamples = 16000 * 28       // 28 seconds hard cap per voice command

    private var preRoll: [Int16] = []
    private var capture: [Int16] = []
    private var isCapturing = false
    private var latestRawRms: Float = 0.0
    private var noiseFloorRms: Float = 0.003
    private weak var activeSpeechRequest: SFSpeechAudioBufferRecognitionRequest?

    func setSpeechRequest(_ req: SFSpeechAudioBufferRecognitionRequest?) {
        lock.lock()
        activeSpeechRequest = req
        lock.unlock()
    }

    func resetAll() {
        lock.lock()
        preRoll.removeAll(keepingCapacity: true)
        capture.removeAll(keepingCapacity: true)
        isCapturing = false
        latestRawRms = 0.0
        activeSpeechRequest = nil
        lock.unlock()
    }

    func beginCapture(includePreRoll: Bool) {
        lock.lock()
        capture.removeAll(keepingCapacity: true)
        if includePreRoll && !preRoll.isEmpty {
            capture.append(contentsOf: preRoll)
        }
        preRoll.removeAll(keepingCapacity: true)
        isCapturing = true
        lock.unlock()
    }

    func finishCaptureWav() -> Data? {
        lock.lock()
        isCapturing = false
        let samples = capture
        let floor = noiseFloorRms
        capture.removeAll(keepingCapacity: true)
        lock.unlock()
        guard samples.count >= 2400 else { return nil } // >= 0.15s of audio

        // Trim leading and trailing silence so Gemini receives tight, compact speech audio (~2-4x smaller & faster).
        let trimmed = Self.trimSilence(samples: samples, noiseFloorRms: floor, sampleRate: Int(targetRate))
        guard trimmed.count >= 2400 else { return nil }
        return Self.encodeWav(samples: trimmed, sampleRate: Int(targetRate))
    }

    func audioMetrics() -> (rawRms: Float, noiseFloor: Float) {
        lock.lock()
        let r = latestRawRms
        let f = noiseFloorRms
        lock.unlock()
        return (r, f)
    }

    /// Appends hardware PCM buffer from CoreAudio's real-time thread, resampling cleanly to 16kHz Int16 mono.
    func append(buffer: AVAudioPCMBuffer) {
        guard let floatData = buffer.floatChannelData else { return }
        let frameCount = Int(buffer.frameLength)
        guard frameCount > 0 else { return }
        let channel0 = floatData[0]
        let srcRate = buffer.format.sampleRate
        guard srcRate > 0 else { return }

        var sumSq: Float = 0
        var peak: Float = 0
        for i in 0..<frameCount {
            let s = channel0[i]
            sumSq += s * s
            let a = abs(s)
            if a > peak { peak = a }
        }
        let rms = sqrtf(sumSq / Float(frameCount))

        lock.lock()
        latestRawRms = rms
        if !isCapturing {
            // Adapt ambient noise floor smoothly when audio is near baseline (ignore speech bursts).
            if rms < max(0.025, noiseFloorRms * 2.3) {
                noiseFloorRms = max(0.0012, min(0.030, noiseFloorRms * 0.94 + rms * 0.06))
            }
        } else if rms < noiseFloorRms {
            noiseFloorRms = max(0.0012, noiseFloorRms * 0.97 + rms * 0.03)
        }
        let currentFloor = noiseFloorRms
        let speechReq = activeSpeechRequest
        lock.unlock()

        // Boost quiet/distant speech fed to Apple Speech and WAV capture (up to 2.8x, soft-clamped so loud voice never clips).
        // Note: latestRawRms stays completely UNBOOSTED above so silence detection never stalls on room hum!
        let speechPeakGate: Float = isCapturing ? max(0.005, currentFloor * 2.2) : 0.0012
        let gain: Float = (peak > speechPeakGate && peak < 0.32) ? min(2.8, 0.32 / peak) : 1.0

        let outCount = max(1, Int((Double(frameCount) * targetRate / srcRate).rounded()))
        let ratio = srcRate / targetRate
        var resampled = [Int16](repeating: 0, count: outCount)
        for i in 0..<outCount {
            let srcPos = Double(i) * ratio
            let idx = Int(srcPos)
            let frac = Float(srcPos - Double(idx))
            let s0 = idx < frameCount ? channel0[idx] : 0
            let s1 = (idx + 1) < frameCount ? channel0[idx + 1] : s0
            let sample = max(-0.98, min(0.98, (s0 + (s1 - s0) * frac) * gain))
            resampled[i] = Int16(sample * 32767.0)
        }

        lock.lock()
        if isCapturing {
            let room = captureMaxSamples - capture.count
            if room > 0 {
                capture.append(contentsOf: resampled.prefix(room))
            }
        } else {
            preRoll.append(contentsOf: resampled)
            if preRoll.count > preRollMaxSamples {
                preRoll.removeFirst(preRoll.count - preRollMaxSamples)
            }
        }
        lock.unlock()

        // Feed boosted audio synchronously to Apple Speech so distant/soft "Hey Nova" triggers reliably.
        if let speechReq {
            if gain > 1.05, let boosted = AVAudioPCMBuffer(pcmFormat: buffer.format, frameCapacity: buffer.frameLength) {
                boosted.frameLength = buffer.frameLength
                let chCount = Int(buffer.format.channelCount)
                if let dstData = boosted.floatChannelData {
                    for ch in 0..<chCount {
                        let src = floatData[ch]
                        let dst = dstData[ch]
                        for i in 0..<frameCount {
                            dst[i] = max(-0.98, min(0.98, src[i] * gain))
                        }
                    }
                    speechReq.append(boosted)
                } else {
                    speechReq.append(buffer)
                }
            } else {
                speechReq.append(buffer)
            }
        }
    }

    private static func trimSilence(samples: [Int16], noiseFloorRms: Float, sampleRate: Int) -> [Int16] {
        // Compute frame-level RMS in 20ms windows so single-sample clicks don't defeat trimming.
        let window = max(1, sampleRate / 50) // 320 samples = 20ms
        let threshold = max(Float(0.0085), noiseFloorRms * 2.1)
        let frameCount = samples.count / window
        guard frameCount > 0 else { return samples }

        var firstActiveFrame: Int? = nil
        var lastActiveFrame: Int? = nil
        for f in 0..<frameCount {
            let start = f * window
            let end = start + window
            var sumSq: Float = 0
            for i in start..<end {
                let s = Float(samples[i]) / 32767.0
                sumSq += s * s
            }
            let rms = sqrtf(sumSq / Float(window))
            if rms >= threshold {
                if firstActiveFrame == nil { firstActiveFrame = f }
                lastActiveFrame = f
            }
        }

        guard let firstF = firstActiveFrame, let lastF = lastActiveFrame else {
            // Very soft whisper below RMS gate: keep at most the last 4 seconds so we don't drop it.
            let maxTail = sampleRate * 4
            return samples.count > maxTail ? Array(samples.suffix(maxTail)) : samples
        }

        let padSamples = Int(Double(sampleRate) * 0.16) // 160ms padding on both sides for crisp consonants
        let startIdx = max(0, firstF * window - padSamples)
        let endIdx = min(samples.count, (lastF + 1) * window + padSamples)
        guard endIdx > startIdx else { return samples }
        return Array(samples[startIdx..<endIdx])
    }

    private static func encodeWav(samples: [Int16], sampleRate: Int) -> Data {
        let dataBytes = samples.count * 2
        let byteRate = sampleRate * 2
        var data = Data(capacity: 44 + dataBytes)

        func putASCII(_ s: String) { data.append(contentsOf: s.utf8) }
        func putUInt32(_ v: UInt32) {
            var le = v.littleEndian
            withUnsafeBytes(of: &le) { data.append(contentsOf: $0) }
        }
        func putUInt16(_ v: UInt16) {
            var le = v.littleEndian
            withUnsafeBytes(of: &le) { data.append(contentsOf: $0) }
        }

        putASCII("RIFF")
        putUInt32(UInt32(36 + dataBytes))
        putASCII("WAVE")
        putASCII("fmt ")
        putUInt32(16)                 // PCM chunk size
        putUInt16(1)                  // AudioFormat = PCM
        putUInt16(1)                  // NumChannels = Mono
        putUInt32(UInt32(sampleRate))
        putUInt32(UInt32(byteRate))
        putUInt16(2)                  // BlockAlign
        putUInt16(16)                 // BitsPerSample
        putASCII("data")
        putUInt32(UInt32(dataBytes))

        samples.withUnsafeBytes { raw in
            data.append(contentsOf: raw)
        }
        return data
    }
}

// MARK: - Global Carbon Hotkey Manager (Option + Space from any app, swallows keystroke cleanly)

final class GlobalHotKeyManager {
    private var hotKeyRef: EventHotKeyRef?
    private var handlerRef: EventHandlerRef?
    private let onTrigger: @MainActor () -> Void

    init(onTrigger: @escaping @MainActor () -> Void) {
        self.onTrigger = onTrigger
    }

    func registerOptionSpace() {
        var eventSpec = EventTypeSpec(
            eventClass: OSType(kEventClassKeyboard),
            eventKind: UInt32(kEventHotKeyPressed)
        )
        let selfPtr = Unmanaged.passUnretained(self).toOpaque()
        InstallEventHandler(
            GetApplicationEventTarget(),
            { _, _, userData in
                guard let userData else { return noErr }
                let mgr = Unmanaged<GlobalHotKeyManager>.fromOpaque(userData).takeUnretainedValue()
                Task { @MainActor in mgr.onTrigger() }
                return noErr
            },
            1,
            &eventSpec,
            selfPtr,
            &handlerRef
        )

        let hotKeyId = EventHotKeyID(signature: OSType(0x4E4F5641), id: 1) // 'NOVA'
        RegisterEventHotKey(
            UInt32(kVK_Space),
            UInt32(optionKey),
            hotKeyId,
            GetApplicationEventTarget(),
            0,
            &hotKeyRef
        )
    }

    deinit {
        if let hotKeyRef { UnregisterEventHotKey(hotKeyRef) }
        if let handlerRef { RemoveEventHandler(handlerRef) }
    }
}

// MARK: - Natural Female Speech Output Controller

struct VoiceOption: Identifiable, Hashable {
    let id: String
    let displayName: String
}

final class SpeechOutputController: NSObject, AVSpeechSynthesizerDelegate, AVAudioPlayerDelegate, @unchecked Sendable {
    private let synthesizer = AVSpeechSynthesizer()
    private var audioPlayer: AVAudioPlayer?
    private var speakTask: Task<Void, Never>?
    private var activeSpeakToken = UUID()
    var baseUrl: String = "http://localhost:5059"
    var onDidFinish: (@MainActor () -> Void)?

    static let defaultNeuralVoiceId = "neural:en-IN-NeerjaNeural@-10Hz"

    static let neuralVoiceOptions: [VoiceOption] = [
        VoiceOption(id: "neural:en-IN-NeerjaNeural@-10Hz",           displayName: "Neerja Calm Deep (Indian Girl · Free) ★"),
        VoiceOption(id: "neural:en-IN-NeerjaExpressiveNeural@-10Hz", displayName: "Neerja Expressive Deep (Indian Girl · Free)"),
        VoiceOption(id: "neural:hi-IN-SwaraNeural@-8Hz",             displayName: "Swara Deep (Hindi/Hinglish · Free)"),
        VoiceOption(id: "neural:en-US-AvaMultilingualNeural@-8Hz",   displayName: "Ava Multilingual Deep (Free)"),
        VoiceOption(id: "neural:en-US-MichelleNeural@-6Hz",          displayName: "Michelle Deep (US · Free)"),
        VoiceOption(id: "neural:en-US-AriaNeural@-8Hz",              displayName: "Aria Deep (US · Free)"),
        VoiceOption(id: "neural:en-CA-ClaraNeural@-8Hz",             displayName: "Clara Deep (CA · Free)"),
        VoiceOption(id: "neural:en-IN-NeerjaExpressiveNeural",       displayName: "Neerja Expressive (Standard Pitch · Free)")
    ]

    private static let preferredFemaleNames = [
        "isha", "sangeeta", "veena", "lekha", "kiyara", "ava", "zoe", "samantha", "allison", "nicky",
        "karen", "serena", "tessa", "moira", "kate", "victoria", "fiona", "susan", "shelley", "sandy", "flo"
    ]
    private static let excludedNoveltyNames: Set<String> = [
        "bells", "boing", "bubbles", "cellos", "good news", "bad news",
        "jester", "organ", "superstar", "trinoids", "whisper", "wobble", "zarvox", "albert", "bahh"
    ]

    override init() {
        super.init()
        synthesizer.delegate = self
    }

    var isSpeaking: Bool {
        synthesizer.isSpeaking || (audioPlayer?.isPlaying == true) || speakTask != nil
    }

    /// Real-time vocal amplitude (0.0...1.0) when playing neural MP3 audio; nil while fetching or using macOS TTS.
    var currentPlaybackLevel: Double? {
        guard let player = audioPlayer, player.isPlaying else { return nil }
        player.updateMeters()
        let db = Double(player.averagePower(forChannel: 0)) // typically -50 dB (quiet) to -4 dB (loud)
        let normalized = max(0.08, min(0.96, (db + 46.0) / 40.0))
        return normalized
    }

    static func femaleLocalVoices() -> [AVSpeechSynthesisVoice] {
        let all = AVSpeechSynthesisVoice.speechVoices().filter { v in
            let lang = v.language.lowercased()
            guard lang.hasPrefix("en") || lang.hasPrefix("hi") else { return false }
            let lowerName = v.name.lowercased()
            if excludedNoveltyNames.contains(lowerName) { return false }
            if v.gender == .female { return true }
            return preferredFemaleNames.contains(where: { lowerName.contains($0) })
        }

        func rank(_ v: AVSpeechSynthesisVoice) -> (Int, Int, String) {
            let qualityScore: Int
            switch v.quality {
            case .premium: qualityScore = 0
            case .enhanced: qualityScore = 1
            default: qualityScore = 2
            }
            let lowerName = v.name.lowercased()
            let nameIdx = preferredFemaleNames.firstIndex(where: { lowerName.contains($0) }) ?? 99
            return (qualityScore, nameIdx, v.name)
        }

        return all.sorted { rank($0) < rank($1) }
    }

    static func voiceOptions() -> [VoiceOption] {
        var seen = Set<String>()
        var options: [VoiceOption] = []
        for n in neuralVoiceOptions {
            if seen.insert(n.id).inserted {
                options.append(n)
            }
        }
        for v in femaleLocalVoices() {
            guard seen.insert(v.identifier).inserted else { continue }
            let qualTag = v.quality == .premium ? " ★" : (v.quality == .enhanced ? " +" : "")
            options.append(VoiceOption(id: v.identifier, displayName: "\(v.name) (\(v.language))\(qualTag)"))
        }
        return options
    }

    static func defaultFemaleVoiceIdentifier() -> String {
        defaultNeuralVoiceId
    }

    func speak(_ text: String, voiceIdentifier: String?) {
        stop()
        let cleaned = Self.cleanForSpeech(text)
        guard !cleaned.isEmpty else {
            if let cb = onDidFinish { Task { @MainActor in cb() } }
            return
        }

        let chosenId = (voiceIdentifier ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if chosenId.hasPrefix("neural:") {
            let neuralVoice = String(chosenId.dropFirst("neural:".count))
            let token = UUID()
            activeSpeakToken = token
            let endpointStr = "\(baseUrl)/voice/speak"
            speakTask = Task { [weak self] in
                guard let self else { return }
                let mp3 = await self.fetchNeuralMp3(endpoint: endpointStr, text: cleaned, voice: neuralVoice)
                await MainActor.run {
                    guard self.activeSpeakToken == token, !Task.isCancelled else { return }
                    self.speakTask = nil
                    if let mp3, !mp3.isEmpty, self.playMp3Data(mp3) {
                        return
                    }
                    // Automatic offline/error fallback to macOS speech so replies are never dropped.
                    self.speakWithMacOs(cleaned, voiceIdentifier: nil)
                }
            }
            return
        }

        speakWithMacOs(cleaned, voiceIdentifier: chosenId.isEmpty ? nil : chosenId)
    }

    private func fetchNeuralMp3(endpoint: String, text: String, voice: String) async -> Data? {
        guard let url = URL(string: endpoint) else { return nil }
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.timeoutInterval = 12
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        let payload: [String: Any] = ["text": text, "voice": voice]
        req.httpBody = try? JSONSerialization.data(withJSONObject: payload)

        do {
            let (data, resp) = try await URLSession.shared.data(for: req)
            guard let http = resp as? HTTPURLResponse, http.statusCode == 200, data.count >= 128 else {
                return nil
            }
            return data
        } catch {
            return nil
        }
    }

    @MainActor
    private func playMp3Data(_ data: Data) -> Bool {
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

    private func speakWithMacOs(_ cleaned: String, voiceIdentifier: String?) {
        let utterance = AVSpeechUtterance(string: cleaned)
        utterance.rate = 0.50
        utterance.pitchMultiplier = 1.03

        if let id = voiceIdentifier, !id.isEmpty, let chosen = AVSpeechSynthesisVoice(identifier: id) {
            utterance.voice = chosen
        } else if Self.containsDevanagari(cleaned),
                  let hiVoice = Self.femaleLocalVoices().first(where: { $0.language.lowercased().hasPrefix("hi") }) {
            utterance.voice = hiVoice
        } else if let best = Self.femaleLocalVoices().first(where: { $0.language.lowercased().hasPrefix("en") }) ?? Self.femaleLocalVoices().first {
            utterance.voice = best
        } else {
            utterance.voice = AVSpeechSynthesisVoice(language: "en-US")
        }
        synthesizer.speak(utterance)
    }

    func stop() {
        activeSpeakToken = UUID()
        speakTask?.cancel()
        speakTask = nil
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
        if let cb = onDidFinish {
            Task { @MainActor in cb() }
        }
    }

    func audioPlayerDecodeErrorDidOccur(_ player: AVAudioPlayer, error: Error?) {
        audioPlayer = nil
        if let cb = onDidFinish {
            Task { @MainActor in cb() }
        }
    }

    func speechSynthesizer(_ synthesizer: AVSpeechSynthesizer, didFinish utterance: AVSpeechUtterance) {
        if let cb = onDidFinish {
            Task { @MainActor in cb() }
        }
    }

    func speechSynthesizer(_ synthesizer: AVSpeechSynthesizer, didCancel utterance: AVSpeechUtterance) {
        if let cb = onDidFinish {
            Task { @MainActor in cb() }
        }
    }

    private static func containsDevanagari(_ s: String) -> Bool {
        s.unicodeScalars.contains { $0.value >= 0x0900 && $0.value <= 0x097F }
    }

    static func cleanForDisplay(_ raw: String) -> String {
        var s = raw
        // Keep readable text from markdown links [Label](url) -> Label
        if let linkRegex = try? NSRegularExpression(pattern: "\\[([^\\]]+)\\]\\((?:https?://|mailto:)[^)]+\\)", options: []) {
            s = linkRegex.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "$1")
        }
        // Strip markdown headings, bullet asterisks, and emphasis outside code blocks
        if !s.contains("```") {
            if let headingRegex = try? NSRegularExpression(pattern: "(?m)^\\s*#{1,6}\\s+", options: []) {
                s = headingRegex.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "")
            }
            if let bulletRegex = try? NSRegularExpression(pattern: "(?m)^\\s*[\\*•]\\s+", options: []) {
                s = bulletRegex.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "")
            }
            if let italicRegex = try? NSRegularExpression(pattern: "(?<!\\d)\\*([^*\\n]+?)\\*(?!\\d)", options: []) {
                s = italicRegex.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "$1")
            }
            for ch in ["**", "__", "~~", "`", "\\(", "\\)", "\\[", "\\]"] {
                s = s.replacingOccurrences(of: ch, with: "")
            }
            if let strayStar = try? NSRegularExpression(pattern: "(?<!\\d)\\*(?!\\d)", options: []) {
                s = strayStar.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "")
            }
        }
        return s.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private static func cleanForSpeech(_ raw: String) -> String {
        var s = raw
        if let regex = try? NSRegularExpression(pattern: "```[\\s\\S]*?```", options: []) {
            s = regex.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "code snippet omitted.")
        }
        if let linkRegex = try? NSRegularExpression(pattern: "\\[([^\\]]+)\\]\\((?:https?://|mailto:)[^)]+\\)", options: []) {
            s = linkRegex.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "$1")
        }
        if let urlRegex = try? NSRegularExpression(pattern: "https?://\\S+", options: []) {
            s = urlRegex.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "")
        }
        if let multRegex = try? NSRegularExpression(pattern: "(\\d)\\s*\\*\\s*(\\d)", options: []) {
            s = multRegex.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "$1 times $2")
        }
        if let headingRegex = try? NSRegularExpression(pattern: "(?m)^\\s*#{1,6}\\s+", options: []) {
            s = headingRegex.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "")
        }
        if let ruleRegex = try? NSRegularExpression(pattern: "(?m)^\\s*[-*_]{3,}\\s*$", options: []) {
            s = ruleRegex.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "")
        }
        if let bulletRegex = try? NSRegularExpression(pattern: "(?m)^\\s*[\\*\\-•]\\s+", options: []) {
            s = bulletRegex.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "")
        }
        if let quoteRegex = try? NSRegularExpression(pattern: "(?m)^\\s*>\\s?", options: []) {
            s = quoteRegex.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "")
        }
        for ch in ["***", "**", "__", "~~", "`", "*", "#", "|", "•", "\\(", "\\)", "\\[", "\\]"] {
            s = s.replacingOccurrences(of: ch, with: "")
        }
        if let nlRegex = try? NSRegularExpression(pattern: "([^\\.\\!\\?।,:;\\s])[ \\t]*\\n+\\s*", options: []) {
            s = nlRegex.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "$1. ")
        }
        s = s.replacingOccurrences(of: "\\s+", with: " ", options: .regularExpression)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        if s.count > 650 {
            let idx = s.index(s.startIndex, offsetBy: 650)
            let cut = String(s[..<idx])
            if let lastEnd = cut.lastIndex(where: { $0 == "." || $0 == "!" || $0 == "?" || $0 == "।" }),
               cut.distance(from: cut.startIndex, to: lastEnd) > 325 {
                s = String(cut[...lastEnd]).trimmingCharacters(in: .whitespacesAndNewlines)
            } else {
                s = cut.trimmingCharacters(in: .whitespacesAndNewlines) + "."
            }
        }
        return s
    }
}

// MARK: - Voice Mode & Main ViewModel

enum VoiceState: Equatable {
    case idle
    case wakeListening
    case capturingCommand
    case transcribing
    case running
    case speaking
}

@MainActor
final class NovaClientViewModel: ObservableObject {
    @Published var goal: String = ""
    @Published var output: String = "Ready. Say \"Nova\", \"Hey Nova\", \"Hi Nova\", or press ⌥Space."
    @Published var hudCaption: String = ""
    @Published var statusLine: String = "Checking Nova server..."
    @Published var sttBadge: String = "Gemini 3.5 Flash STT"
    @Published var isConnected: Bool = false
    @Published var voiceState: VoiceState = .idle
    @Published var pendingStatus: String? = nil
    @Published var sessionId: String = ""
    @Published var isGuiding: Bool = false
    @Published var guideStepNumber: Int = 0
    @Published var lastWakeHeard: String = ""
    @Published var wakeStatus: String = "Starting wake listener..."
    @Published var isMidRunListening: Bool = false
    @Published var assistantName: String = "Nova" {
        didSet {
            let trimmed = assistantName.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !trimmed.isEmpty, trimmed != oldValue else { return }
            UserDefaults.standard.set(trimmed, forKey: "nova.assistantName")
            notifyStateChanged()
            if voiceState == .wakeListening && wakeWordEnabled {
                startWakeListeningLoop()
            }
        }
    }

    // Live reactive animation state (0.0 ... 1.0 audio amplitude + smooth wave phase)
    @Published var audioLevel: Double = 0.0
    @Published var wavePhase: Double = 0.0

    let femaleVoices: [VoiceOption]
    @Published var selectedVoiceId: String {
        didSet {
            UserDefaults.standard.set(selectedVoiceId, forKey: "nova.selectedVoiceId")
        }
    }

    @Published var wakeWordEnabled: Bool = true {
        didSet {
            UserDefaults.standard.set(wakeWordEnabled, forKey: "nova.wakeWordEnabled")
            if wakeWordEnabled {
                ensurePermissionsAndStartWake()
            } else if voiceState == .wakeListening {
                teardownAudioEngine()
                voiceState = .idle
                notifyStateChanged()
            }
        }
    }
    @Published var speakRepliesEnabled: Bool = true {
        didSet {
            UserDefaults.standard.set(speakRepliesEnabled, forKey: "nova.speakRepliesEnabled")
            if !speakRepliesEnabled {
                stopSpeaking()
            }
        }
    }

    var onStateChange: (() -> Void)?
    var onRequestShowPopover: (() -> Void)?

    var isRunning: Bool { voiceState == .running || voiceState == .transcribing }
    var isListening: Bool { voiceState == .capturingCommand }
    var isSpeaking: Bool { voiceState == .speaking }
    var shouldShowHud: Bool {
        if isGuiding { return true }
        switch voiceState {
        case .capturingCommand, .transcribing, .running, .speaking:
            return true
        case .idle, .wakeListening:
            return pendingStatus != nil
        }
    }

    private let baseUrl: String
    private let recorder = AudioBufferRecorder()
    private let speaker = SpeechOutputController()
    private var speechRecognizer: SFSpeechRecognizer?

    private var audioEngine: AVAudioEngine?
    private var recognitionRequest: SFSpeechAudioBufferRecognitionRequest?
    private var recognitionTask: SFSpeechRecognitionTask?
    private var uiTimer: Timer?
    private var wakeRecycleTimer: Timer?
    private var guidePollTimer: Timer?
    private var guideSessionId: String = ""
    private var guideGoal: String = ""
    private var guideVoiceMode: Bool = true
    private var guidePollInFlight: Bool = false

    private var captureStartedAt: Date = Date()
    private var lastSpeechActivityAt: Date = Date()
    private var detectedSpeechInCapture: Bool = false
    private var consecutiveSpeechTicks: Int = 0
    private var lastPartialTranscript: String = ""
    private var autoListenAfterSpeech: Bool = false
    private var activeNoSpeechTimeoutSeconds: TimeInterval = 6.0
    private var activeAgentTask: Task<Void, Never>?
    private var transcribeTask: Task<Void, Never>?
    private var activeRunToken: UUID = UUID()
    private var activeTranscribeToken: UUID = UUID()
    private var runningGoalText: String = ""
    private var deferredAgentObj: [String: Any]? = nil
    private var deferredAgentChannel: String = "voice"
    private var lastConfirmChannel: String = "voice"
    private var wakeTaskStartedAt: Date = Date()
    private var activeWakeTaskToken: UUID = UUID()
    private var useOnDeviceForWake: Bool = true
    private var wakeConsecutiveFastErrors: Int = 0
    private var wakeReceivedAnyResultInTask: Bool = false
    private var wakeAvailabilityRetries: Int = 0
    private var wakeAudioRetries: Int = 0
    private var audioRecoveryTask: Task<Void, Never>?
    private var audioConfigObserver: NSObjectProtocol?

    private let silenceCutoffSeconds: TimeInterval = 0.80
    private let quickConfirmSilenceSeconds: TimeInterval = 0.45
    private let defaultNoSpeechTimeoutSeconds: TimeInterval = 6.0
    private let confirmationNoSpeechTimeoutSeconds: TimeInterval = 12.0
    private let maxCommandSeconds: TimeInterval = 25.0
    private let echoIgnoreSeconds: TimeInterval = 0.25

    private static func pickBestSpeechRecognizer() -> SFSpeechRecognizer? {
        let candidates = [
            SFSpeechRecognizer(locale: Locale(identifier: "en-US")),
            SFSpeechRecognizer(locale: Locale(identifier: "en-IN")),
            SFSpeechRecognizer(locale: Locale.current),
            SFSpeechRecognizer()
        ].compactMap { $0 }
        // Prefer an available on-device recognizer, then any available recognizer, then first non-nil.
        if let onDev = candidates.first(where: { $0.isAvailable && $0.supportsOnDeviceRecognition }) {
            return onDev
        }
        if let avail = candidates.first(where: { $0.isAvailable }) {
            return avail
        }
        return candidates.first
    }

    init() {
        self.baseUrl = ProcessInfo.processInfo.environment["NOVA_URL"] ?? "http://localhost:5059"
        self.speechRecognizer = Self.pickBestSpeechRecognizer()

        let savedName = (UserDefaults.standard.string(forKey: "nova.assistantName") ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if !savedName.isEmpty {
            self.assistantName = savedName
            self.output = "Ready. Say \"\(savedName)\", \"Hey \(savedName)\", or press ⌥Space."
        }

        let voices = SpeechOutputController.voiceOptions()
        self.femaleVoices = voices
        let voicePrefVersion = UserDefaults.standard.integer(forKey: "nova.voicePrefVersion")
        let savedVoiceId = UserDefaults.standard.string(forKey: "nova.selectedVoiceId") ?? ""
        if voicePrefVersion >= 3 && !savedVoiceId.isEmpty && voices.contains(where: { $0.id == savedVoiceId }) {
            self.selectedVoiceId = savedVoiceId
        } else {
            // Upgrade once to Neerja Calm Deep (-10Hz) — free deeper Indian girl neural voice.
            self.selectedVoiceId = SpeechOutputController.defaultFemaleVoiceIdentifier()
            UserDefaults.standard.set(3, forKey: "nova.voicePrefVersion")
            UserDefaults.standard.set(self.selectedVoiceId, forKey: "nova.selectedVoiceId")
        }
        self.speaker.baseUrl = self.baseUrl

        if UserDefaults.standard.object(forKey: "nova.speakRepliesEnabled") != nil {
            self.speakRepliesEnabled = UserDefaults.standard.bool(forKey: "nova.speakRepliesEnabled")
        }
        if UserDefaults.standard.object(forKey: "nova.wakeWordEnabled") != nil {
            self.wakeWordEnabled = UserDefaults.standard.bool(forKey: "nova.wakeWordEnabled")
        } else {
            // Hands-free wake word ("Nova" / "Hey Nova" / "Hi Nova") is ON by default.
            self.wakeWordEnabled = true
        }

        speaker.onDidFinish = { [weak self] in
            guard let self else { return }
            let shouldFollowUp = self.autoListenAfterSpeech
            self.autoListenAfterSpeech = false
            if self.voiceState == .speaking {
                self.voiceState = .idle
                self.stopAnimationTimerIfIdle()
                self.notifyStateChanged()
            }
            if shouldFollowUp {
                self.onRequestShowPopover?()
                self.startCommandCapture(fromWakeWord: false, noSpeechTimeout: self.confirmationNoSpeechTimeoutSeconds)
            } else if self.wakeWordEnabled {
                self.ensurePermissionsAndStartWake()
            }
        }

        Task { await refreshDoctor() }
    }

    /// Called once AppDelegate wires up status-bar & HUD observers so hands-free wake starts immediately on launch.
    func startIfWakeEnabledOnLaunch() {
        if wakeWordEnabled {
            ensurePermissionsAndStartWake()
        }
    }

    var menuBarTitle: String {
        if isGuiding && voiceState != .capturingCommand && voiceState != .speaking {
            return "🧭 Guiding"
        }
        let n = assistantName.isEmpty ? "Nova" : assistantName
        switch voiceState {
        case .idle:             return "✦ \(n)"
        case .wakeListening:    return "◉ \(n)"
        case .capturingCommand: return "🎙 Listening"
        case .transcribing:     return "⏳ \(n)"
        case .running:          return "⏳ \(n)"
        case .speaking:         return "🔊 \(n)"
        }
    }

    private func notifyStateChanged() {
        onStateChange?()
    }

    // MARK: - Reactive Animation Timer (runs ONLY while HUD is active; 0% idle CPU)

    private func startAnimationTimer() {
        if uiTimer != nil { return }
        uiTimer = Timer.scheduledTimer(withTimeInterval: 0.05, repeats: true) { [weak self] _ in
            Task { @MainActor in
                self?.tickUiAnimation()
            }
        }
    }

    private func stopAnimationTimerIfIdle() {
        if voiceState == .idle || voiceState == .wakeListening {
            uiTimer?.invalidate()
            uiTimer = nil
            audioLevel = 0.0
        }
    }

    private func tickUiAnimation() {
        wavePhase += 0.24
        if wavePhase > Double.pi * 200 { wavePhase = 0 }

        switch voiceState {
        case .capturingCommand:
            let metrics = recorder.audioMetrics()
            let aboveFloor = max(0.0, Double(metrics.rawRms - metrics.noiseFloor * 1.1))
            let normalized = min(1.0, aboveFloor * 26.0)
            // Snappy rise when voice hits, smooth graceful decay in pauses
            if normalized > audioLevel {
                audioLevel = audioLevel * 0.35 + normalized * 0.65
            } else {
                audioLevel = audioLevel * 0.78 + normalized * 0.22
            }
            checkCaptureSilence(rawRms: metrics.rawRms, noiseFloor: metrics.noiseFloor)

        case .transcribing, .running:
            audioLevel = 0.28 + 0.14 * sin(wavePhase * 0.7)

        case .speaking:
            if let liveLevel = speaker.currentPlaybackLevel {
                audioLevel = audioLevel * 0.35 + liveLevel * 0.65
            } else {
                // Organic vocal cadence while preparing neural audio or speaking via macOS fallback
                let cadence = 0.30 + 0.24 * abs(sin(wavePhase * 0.85)) + 0.12 * abs(cos(wavePhase * 1.6))
                audioLevel = min(0.90, cadence)
            }

        case .idle, .wakeListening:
            stopAnimationTimerIfIdle()
        }
    }

    // MARK: - Server Doctor & Agent Execution

    func refreshDoctor() async {
        guard let url = URL(string: "\(baseUrl)/doctor") else { return }
        do {
            let (data, _) = try await URLSession.shared.data(from: url)
            if let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any] {
                let reachable = (obj["serverReachable"] as? Bool) ?? false
                let agentOk = (obj["macAgentConnected"] as? Bool) ?? false
                let recipes = obj["recipes"] as? [String: Any]
                let active = (recipes?["active"] as? Int) ?? 0
                isConnected = reachable && agentOk
                statusLine = isConnected
                    ? "Connected (\(active) recipes)"
                    : (reachable ? "Server up, MacAgent offline" : "Server unreachable")
            }
            if let profileUrl = URL(string: "\(baseUrl)/assistant/profile"),
               let (pData, _) = try? await URLSession.shared.data(from: profileUrl),
               let pObj = try? JSONSerialization.jsonObject(with: pData) as? [String: Any],
               let serverName = (pObj["name"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines),
               !serverName.isEmpty, serverName != assistantName {
                assistantName = serverName
            }
        } catch {
            isConnected = false
            statusLine = "Server offline at \(baseUrl)"
        }
    }

    func handleGlobalHotKey() {
        if voiceState == .running || voiceState == .transcribing {
            stopExecution()
            return
        }
        if voiceState == .speaking {
            stopSpeaking()
            startCommandCapture(fromWakeWord: false)
            return
        }
        if voiceState == .capturingCommand {
            finishCommandCapture(runCaptured: true)
            return
        }
        startCommandCapture(fromWakeWord: false)
    }

    func toggleVoiceButton() {
        if isRunning {
            stopExecution()
        } else if voiceState == .capturingCommand {
            finishCommandCapture(runCaptured: true)
        } else if voiceState == .speaking {
            stopSpeaking()
            startCommandCapture(fromWakeWord: false)
        } else {
            startCommandCapture(fromWakeWord: false)
        }
    }

    /// Immediately aborts any in-flight command locally and on Nova.Server (triggered by saying "stop" / "quit" / "nova stop" / "nova quit", pressing ⌥Space while running, or clicking Stop).
    func stopExecution() {
        activeRunToken = UUID()
        activeTranscribeToken = UUID()
        activeAgentTask?.cancel()
        activeAgentTask = nil
        transcribeTask?.cancel()
        transcribeTask = nil
        isMidRunListening = false
        runningGoalText = ""
        deferredAgentObj = nil
        autoListenAfterSpeech = false
        speaker.stop()
        teardownAudioEngine()
        pendingStatus = nil

        NSSound(named: NSSound.Name("Pop"))?.play()
        hudCaption = "Stopped execution."
        output = "Execution stopped."

        if let url = URL(string: "\(baseUrl)/agent/stop") {
            var req = URLRequest(url: url)
            req.httpMethod = "POST"
            req.timeoutInterval = 5
            Task { _ = try? await URLSession.shared.data(for: req) }
        }

        resumeIdleOrWake()
    }

    func confirmPendingAction() {
        activeRunToken = UUID()
        activeTranscribeToken = UUID()
        activeAgentTask?.cancel()
        activeAgentTask = nil
        transcribeTask?.cancel()
        transcribeTask = nil
        isMidRunListening = false
        deferredAgentObj = nil
        autoListenAfterSpeech = false
        speaker.stop()
        teardownAudioEngine()
        pendingStatus = nil
        voiceState = .idle
        sendGoal("yes", channel: lastConfirmChannel)
    }

    func cancelPendingAction() {
        activeRunToken = UUID()
        activeTranscribeToken = UUID()
        activeAgentTask?.cancel()
        activeAgentTask = nil
        transcribeTask?.cancel()
        transcribeTask = nil
        isMidRunListening = false
        deferredAgentObj = nil
        autoListenAfterSpeech = false
        speaker.stop()
        teardownAudioEngine()
        pendingStatus = nil
        voiceState = .idle
        sendGoal("cancel", channel: lastConfirmChannel)
    }

    func testSelectedVoice() {
        guard !isRunning && !isListening else { return }
        let n = assistantName.isEmpty ? "Nova" : assistantName
        let sample = selectedVoiceId.contains("hi-IN")
            ? "नमस्ते! मैं \(n) हूँ, बताइए आज मैं आपकी क्या मदद कर सकती हूँ?"
            : "Hi, I'm \(n). Ready whenever you are!"
        hudCaption = sample
        speakReply(sample)
    }

    func syncContactsFromMac() {
        output = "Requesting macOS Contacts access..."
        let store = CNContactStore()
        store.requestAccess(for: .contacts) { [weak self] granted, err in
            guard let self else { return }
            guard granted else {
                Task { @MainActor in
                    let detail = err?.localizedDescription ?? "Enable Nova in System Settings > Privacy & Security > Contacts."
                    self.output = "Contacts permission denied: \(detail)"
                }
                return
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
            var rows: [[String: Any]] = []
            do {
                try store.enumerateContacts(with: CNContactFetchRequest(keysToFetch: keys)) { c, _ in
                    let formatted = (CNContactFormatter.string(from: c, style: .fullName) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                    let parts = [c.givenName, c.middleName, c.familyName].map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty }
                    let name = !formatted.isEmpty ? formatted : (!parts.isEmpty ? parts.joined(separator: " ") : c.organizationName.trimmingCharacters(in: .whitespacesAndNewlines))
                    let nick = c.nickname.trimmingCharacters(in: .whitespacesAndNewlines)
                    let phones = c.phoneNumbers.map { $0.value.stringValue.trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty }
                    let emails = c.emailAddresses.map { ($0.value as String).trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty }
                    if !name.isEmpty || !nick.isEmpty {
                        rows.append([
                            "name": name.isEmpty ? nick : name,
                            "nickname": nick,
                            "phones": phones,
                            "emails": emails,
                            "source": "macos-contacts"
                        ])
                    }
                }
            } catch {
                Task { @MainActor in self.output = "Failed reading Contacts: \(error.localizedDescription)" }
                return
            }

            let uploadedRows = rows
            Task { @MainActor in
                guard let url = URL(string: "\(self.baseUrl)/contacts/upload") else { return }
                var req = URLRequest(url: url)
                req.httpMethod = "POST"
                req.timeoutInterval = 30
                req.setValue("application/json", forHTTPHeaderField: "Content-Type")
                req.httpBody = try? JSONSerialization.data(withJSONObject: ["contacts": uploadedRows, "source": "macos-contacts"])
                do {
                    let (data, _) = try await URLSession.shared.data(for: req)
                    if let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any],
                       let msg = obj["message"] as? String {
                        self.output = msg
                    } else {
                        self.output = "Uploaded \(uploadedRows.count) contacts to Nova."
                    }
                } catch {
                    self.output = "Failed uploading contacts to Nova Server: \(error.localizedDescription)"
                }
            }
        }
    }

    func stopSpeaking() {
        autoListenAfterSpeech = false
        speaker.stop()
        if voiceState == .speaking {
            voiceState = .idle
            stopAnimationTimerIfIdle()
            notifyStateChanged()
            if wakeWordEnabled {
                ensurePermissionsAndStartWake()
            }
        }
    }

    func clearRecentContext() {
        sessionId = ""
        pendingStatus = nil
        output = "Started a fresh session (recent context cleared)."
        guard let url = URL(string: "\(baseUrl)/context") else { return }
        var req = URLRequest(url: url)
        req.httpMethod = "DELETE"
        Task { _ = try? await URLSession.shared.data(for: req) }
    }

    func sendGoal(_ textOverride: String? = nil, confirm: Bool = false, channel: String = "text") {
        let text = (textOverride ?? goal).trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { return }

        let low = text.lowercased()
        if Self.isStopVoicePhrase(text, assistantName: assistantName) && (voiceState == .running || voiceState == .transcribing) {
            if textOverride == nil { goal = "" }
            stopExecution()
            return
        }
        guard voiceState != .running else { return }

        if isGuiding && (low.contains("stop guiding") || low.contains("stop guide") || low == "stop" || low.contains("exit guide")) {
            if textOverride == nil { goal = "" }
            stopGuideMode(announce: channel == "voice")
            return
        }
        if isGuiding && (low.contains("what next") || low.contains("next step") || low == "next" || low.contains("repeat")) {
            if textOverride == nil { goal = "" }
            requestGuideStep(force: true)
            return
        }
        if Self.isGuideCommand(low) {
            if textOverride == nil { goal = "" }
            startGuideMode(goal: text, voiceMode: channel == "voice" || speakRepliesEnabled)
            return
        }

        activeAgentTask?.cancel()
        transcribeTask?.cancel()
        transcribeTask = nil
        isMidRunListening = false
        deferredAgentObj = nil
        teardownAudioEngine()
        speaker.stop()
        if textOverride == nil { goal = "" }
        let runToken = UUID()
        activeRunToken = runToken
        runningGoalText = text
        voiceState = .running
        hudCaption = text
        output = "Running: \(text)..."
        startAnimationTimer()
        notifyStateChanged()
        // Keep lightweight on-device voice listener active while executing so "stop" / "nova stop" / "nova quit"
        // aborts immediately, and saying "Nova ..." listens and decides whether to continue, quit, or run a new command.
        startRunningInterruptListener()

        activeAgentTask = Task {
            guard let url = URL(string: "\(baseUrl)/agent") else {
                guard self.activeRunToken == runToken else { return }
                self.activeAgentTask = nil
                self.runningGoalText = ""
                output = "Invalid server URL."
                resumeIdleOrWake()
                return
            }

            var req = URLRequest(url: url)
            req.httpMethod = "POST"
            req.timeoutInterval = 1800 // 30m so continuous active chat never drops mid-conversation
            req.setValue("application/json", forHTTPHeaderField: "Content-Type")
            let payload: [String: Any] = [
                "goal": text,
                "confirm": confirm,
                "sessionId": sessionId,
                "inputChannel": channel
            ]
            req.httpBody = try? JSONSerialization.data(withJSONObject: payload)

            do {
                let (data, _) = try await URLSession.shared.data(for: req)
                guard self.activeRunToken == runToken, !Task.isCancelled else { return }
                self.activeAgentTask = nil
                self.runningGoalText = ""
                guard let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
                    if !self.isMidRunListening {
                        self.teardownAudioEngine()
                        output = String(data: data, encoding: .utf8) ?? "Unreadable response."
                        resumeIdleOrWake()
                    }
                    return
                }
                if self.isMidRunListening {
                    // User is currently speaking a mid-run "Nova ..." command: hold this completion
                    // until we know whether they want to continue or switch to a new command.
                    self.deferredAgentObj = obj
                    self.deferredAgentChannel = channel
                    return
                }
                self.teardownAudioEngine()
                self.applyAgentResponse(obj, channel: channel)
            } catch {
                guard self.activeRunToken == runToken, !Task.isCancelled else { return }
                self.activeAgentTask = nil
                self.runningGoalText = ""
                if !self.isMidRunListening {
                    self.teardownAudioEngine()
                    output = "Error reaching Nova: \(error.localizedDescription)"
                    resumeIdleOrWake()
                }
            }
        }
    }

    private func applyAgentResponse(_ obj: [String: Any], channel: String) {
        if let sid = obj["sessionId"] as? String, !sid.isEmpty { sessionId = sid }
        if let updatedName = (obj["assistantName"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines),
           !updatedName.isEmpty, updatedName != assistantName {
            assistantName = updatedName
        }
        let status = (obj["status"] as? String) ?? "-"
        let message = (obj["message"] as? String) ?? ""
        let summary = (obj["summary"] as? String) ?? ""
        let prompt = obj["prompt"] as? String
        let confirmMode = (obj["confirmMode"] as? String) ?? channel

        if status == "NeedsConfirmation" || status == "NeedsArguments" || status == "NeedsClarification" {
            pendingStatus = status
            lastConfirmChannel = confirmMode
            let spokenPrompt = SpeechOutputController.cleanForDisplay(prompt ?? message)
            hudCaption = spokenPrompt
            output = spokenPrompt
            notifyStateChanged()
            // Open the Speak menu so the user sees the confirmation prompt & listens for follow-up commands.
            onRequestShowPopover?()
            if confirmMode == "voice" || speakRepliesEnabled {
                autoListenAfterSpeech = true
                speakReply(spokenPrompt)
            } else {
                startCommandCapture(fromWakeWord: false, noSpeechTimeout: confirmationNoSpeechTimeoutSeconds)
            }
        } else {
            pendingStatus = nil
            let rawBody = !message.isEmpty ? message : summary
            let body = SpeechOutputController.cleanForDisplay(rawBody)
            hudCaption = body
            output = body
            if speakRepliesEnabled && status != "Cancelled" {
                autoListenAfterSpeech = false
                speakReply(body)
            } else {
                resumeIdleOrWake()
            }
        }
    }

    /// Detects explicit stop/quit abort commands ("stop", "quit", "nova stop", "<customName> stop", "<customName> quit")
    /// without false-triggering on long unrelated background speech.
    private static func isStopVoicePhrase(_ raw: String, assistantName: String = "Nova") -> Bool {
        let cleaned = raw
            .lowercased()
            .trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(.punctuationCharacters))
            .replacingOccurrences(of: #"\s+"#, with: " ", options: .regularExpression)
        guard !cleaned.isEmpty else { return false }

        let nameEsc = Self.activeWakeNamePattern(for: assistantName)
        let targeted = "(?:\\b(?:(?:hey|hi|ok|okay)\\s+)?\(nameEsc)\\s+(?:stop|quit|abort|cancel)\\b|\\b(?:stop|quit|abort)\\s+\(nameEsc)\\b|\\bstop\\s+(?:executing|execution|running|command|chatting)\\b)"
        if cleaned.range(of: targeted, options: .regularExpression) != nil {
            return true
        }

        let words = cleaned.split(separator: " ")
        if words.count <= 3 {
            let standalone = #"^(?:please\s+)?(?:stop|quit|abort|cancel)(?:\s+(?:it|now|please|execution|command|chatting))?$"#
            return cleaned.range(of: standalone, options: .regularExpression) != nil
        }
        return false
    }

    /// Detects "continue / never mind / keep going" phrases after a mid-run "Nova" wake interrupt
    /// so the currently executing task continues uninterrupted.
    private static func isContinueVoicePhrase(_ raw: String) -> Bool {
        let cleaned = raw
            .lowercased()
            .trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(.punctuationCharacters))
            .replacingOccurrences(of: #"\s+"#, with: " ", options: .regularExpression)
        guard !cleaned.isEmpty else { return true }

        let pattern = #"^(?:(?:no|nah|oh|wait|actually|ok|okay|please)\s+)*(?:continue(?:\s+(?:it|chatting|running|doing\s+it|that|please))?|keep\s+(?:going|chatting|running|doing\s+it|at\s+it)|carry\s+on|go\s+on|resume(?:\s+it)?|never\s*mind|nothing|ignore(?:\s+(?:me|that))?|it'?s\s+fine|all\s+good|stay\s+on\s+it)$"#
        return cleaned.range(of: pattern, options: .regularExpression) != nil
    }

    /// Lightweight on-device voice listener active while Nova is executing a command (0 API cost):
    /// - "stop" / "quit" / "nova stop" / "nova quit" -> aborts immediately.
    /// - "Nova" / "Hey Nova" -> listens to the user's mid-run command while keeping the task running,
    ///   then decides whether to continue, quit, or cancel and act on the new command.
    private func startRunningInterruptListener() {
        guard voiceState == .running, !isMidRunListening else { return }
        guard AVCaptureDevice.authorizationStatus(for: .audio) == .authorized,
              SFSpeechRecognizer.authorizationStatus() == .authorized,
              let recognizer = speechRecognizer, recognizer.isAvailable else { return }

        teardownRecognitionTaskOnly()
        ensureAudioEngineRunning()
        guard audioEngine?.isRunning == true else { return }

        let n = assistantName.isEmpty ? "Nova" : assistantName
        let req = SFSpeechAudioBufferRecognitionRequest()
        req.shouldReportPartialResults = true
        req.taskHint = .unspecified
        req.contextualStrings = [n, "Hey \(n)", "Hi \(n)", "\(n) stop", "\(n) quit", "Stop", "Quit", "Cancel", "Continue"]
        if useOnDeviceForWake && recognizer.supportsOnDeviceRecognition {
            req.requiresOnDeviceRecognition = true
        }
        recognitionRequest = req
        recorder.setSpeechRequest(req)

        let abortTaskToken = UUID()
        activeWakeTaskToken = abortTaskToken
        recognitionTask = recognizer.recognitionTask(with: req) { [weak self] result, error in
            Task { @MainActor in
                guard let self,
                      self.voiceState == .running,
                      !self.isMidRunListening,
                      self.activeWakeTaskToken == abortTaskToken else { return }
                if let result {
                    // Priority 1: immediate stop/quit buzzword aborts right away (~150ms).
                    for hypothesis in result.transcriptions.prefix(2) {
                        if Self.isStopVoicePhrase(hypothesis.formattedString, assistantName: self.assistantName) {
                            self.stopExecution()
                            return
                        }
                    }
                    // Priority 2: mid-run wake word (strictly the active set name on top hypothesis) -> listen first, then decide continue vs quit vs new command.
                    let topText = result.bestTranscription.formattedString
                    if Self.containsWakePhrase(topText, assistantName: self.assistantName) {
                        self.beginMidRunInterruptCapture(initialTranscript: topText)
                        return
                    }
                    if result.isFinal {
                        Task { @MainActor in
                            try? await Task.sleep(nanoseconds: 150_000_000)
                            if self.voiceState == .running && !self.isMidRunListening && self.activeWakeTaskToken == abortTaskToken {
                                self.startRunningInterruptListener()
                            }
                        }
                    }
                } else if error != nil {
                    Task { @MainActor in
                        try? await Task.sleep(nanoseconds: 350_000_000)
                        if self.voiceState == .running && !self.isMidRunListening && self.activeWakeTaskToken == abortTaskToken {
                            self.startRunningInterruptListener()
                        }
                    }
                }
            }
        }
    }

    private func beginMidRunInterruptCapture(initialTranscript: String) {
        NSSound(named: NSSound.Name("Tink"))?.play()
        isMidRunListening = true
        let trailing = Self.extractAfterWakePhrase(initialTranscript, assistantName: assistantName)
        beginCommandCaptureSession(includePreRoll: true, initialTrailingText: trailing, noSpeechTimeout: 6.0)
    }

    private func resolveMidRunInterrupt(_ rawTranscript: String) {
        isMidRunListening = false
        let cleaned = Self.stripWakePhrase(rawTranscript, assistantName: assistantName)

        // 1. User asked to stop / quit.
        if Self.isStopVoicePhrase(cleaned, assistantName: assistantName) {
            stopExecution()
            return
        }

        // 2. User said "continue" / "never mind" / nothing -> keep the background task running!
        if cleaned.isEmpty || Self.isContinueVoicePhrase(cleaned) {
            if let doneObj = deferredAgentObj {
                let ch = deferredAgentChannel
                deferredAgentObj = nil
                applyAgentResponse(doneObj, channel: ch)
                return
            }
            if activeAgentTask != nil {
                voiceState = .running
                hudCaption = runningGoalText.isEmpty ? "Continuing..." : runningGoalText
                output = "Continuing: \(runningGoalText)..."
                startAnimationTimer()
                notifyStateChanged()
                startRunningInterruptListener()
                return
            }
            resumeIdleOrWake()
            return
        }

        // 3. User gave a new command mid-run -> stop the previous server run cleanly, then execute the new command!
        switchToNewCommandMidRun(cleaned)
    }

    private func switchToNewCommandMidRun(_ newGoal: String) {
        activeRunToken = UUID()
        activeAgentTask?.cancel()
        activeAgentTask = nil
        deferredAgentObj = nil
        runningGoalText = ""
        teardownAudioEngine()
        speaker.stop()
        pendingStatus = nil

        voiceState = .transcribing
        hudCaption = "Switching to: \(newGoal)"
        output = "Stopping previous command and running: \(newGoal)..."
        startAnimationTimer()
        notifyStateChanged()

        let switchToken = UUID()
        activeTranscribeToken = switchToken
        transcribeTask = Task {
            if let url = URL(string: "\(baseUrl)/agent/stop") {
                var req = URLRequest(url: url)
                req.httpMethod = "POST"
                req.timeoutInterval = 5
                _ = try? await URLSession.shared.data(for: req)
                try? await Task.sleep(nanoseconds: 150_000_000)
            }
            guard self.activeTranscribeToken == switchToken, !Task.isCancelled else { return }
            self.voiceState = .idle
            self.goal = newGoal
            self.sendGoal(newGoal, channel: "voice")
        }
    }

    private func speakReply(_ text: String) {
        teardownAudioEngine()
        voiceState = .speaking
        startAnimationTimer()
        notifyStateChanged()
        speaker.speak(text, voiceIdentifier: selectedVoiceId)
    }

    private func resumeIdleOrWake() {
        voiceState = .idle
        stopAnimationTimerIfIdle()
        notifyStateChanged()
        if wakeWordEnabled {
            ensurePermissionsAndStartWake()
        }
    }

    // MARK: - Live Read-Only Screen Guide Mode ("Guide Me" Co-Pilot)

    private static func isGuideCommand(_ lower: String) -> Bool {
        if lower.contains("guide me") || lower.contains("walk me through") ||
           lower.contains("coach me") || lower.contains("keep inspecting my screen") ||
           lower.hasPrefix("teach me how to ") || lower.hasPrefix("show me how to ") {
            return true
        }
        if lower.contains("tell me how") &&
           (lower.contains("guide") || lower.contains("not do my work") || lower.contains("step by step") || lower.contains("screen")) {
            return true
        }
        return false
    }

    func startGuideMode(goal: String, voiceMode: Bool) {
        stopGuideMode(announce: false)
        teardownAudioEngine()
        speaker.stop()

        guideSessionId = String(UUID().uuidString.replacingOccurrences(of: "-", with: "").prefix(10))
        guideGoal = goal
        guideVoiceMode = voiceMode
        guideStepNumber = 0
        isGuiding = true
        hudCaption = "Looking at your screen to guide you..."
        output = "[Guide Mode] Watching your screen (read-only): \(goal)"
        notifyStateChanged()

        requestGuideStep(force: true)

        guidePollTimer = Timer.scheduledTimer(withTimeInterval: 3.5, repeats: true) { [weak self] _ in
            Task { @MainActor in
                guard let self, self.isGuiding else { return }
                if self.voiceState == .capturingCommand || self.voiceState == .speaking || self.voiceState == .transcribing {
                    return
                }
                self.requestGuideStep(force: false)
            }
        }
    }

    func requestGuideStep(force: Bool) {
        guard isGuiding, !guidePollInFlight else { return }
        guard let url = URL(string: "\(baseUrl)/guide/step") else { return }
        guidePollInFlight = true

        let sid = guideSessionId
        let goalText = guideGoal
        Task {
            defer { self.guidePollInFlight = false }
            var req = URLRequest(url: url)
            req.httpMethod = "POST"
            req.timeoutInterval = 35
            req.setValue("application/json", forHTTPHeaderField: "Content-Type")
            let body: [String: Any] = [
                "sessionId": sid,
                "goal": goalText,
                "force": force
            ]
            req.httpBody = try? JSONSerialization.data(withJSONObject: body)

            do {
                let (data, _) = try await URLSession.shared.data(for: req)
                guard self.isGuiding, self.guideSessionId == sid else { return }
                guard let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any] else { return }
                let status = (obj["status"] as? String) ?? "waiting"
                let instruction = (obj["instruction"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                let stepNum = (obj["stepNumber"] as? Int) ?? self.guideStepNumber
                let done = (obj["done"] as? Bool) ?? false

                if status == "error" {
                    let err = (obj["error"] as? String) ?? "Guide mode could not inspect the screen."
                    self.hudCaption = err
                    self.output = "[Guide Error] \(err)"
                    self.stopGuideMode(announce: false)
                    return
                }

                if (status == "step" || status == "done") && !instruction.isEmpty {
                    self.guideStepNumber = stepNum
                    self.hudCaption = instruction
                    self.output = "[Guide Step \(stepNum)]\n\(instruction)"
                    self.notifyStateChanged()

                    if done {
                        self.guidePollTimer?.invalidate()
                        self.guidePollTimer = nil
                        self.isGuiding = false
                        self.notifyStateChanged()
                    }
                    if self.guideVoiceMode {
                        self.autoListenAfterSpeech = false
                        self.speakReply(instruction)
                    } else if !done && self.wakeWordEnabled && self.voiceState == .idle {
                        self.ensurePermissionsAndStartWake()
                    }
                } else if self.wakeWordEnabled && self.voiceState == .idle {
                    self.ensurePermissionsAndStartWake()
                }
            } catch {
                // Keep polling quietly on transient network hiccup unless forced.
                if force {
                    self.output = "Guide request failed: \(error.localizedDescription)"
                }
            }
        }
    }

    func stopGuideMode(announce: Bool) {
        guidePollTimer?.invalidate()
        guidePollTimer = nil
        let sid = guideSessionId
        let wasGuiding = isGuiding
        isGuiding = false
        guideStepNumber = 0
        guideSessionId = ""
        guideGoal = ""
        guidePollInFlight = false
        notifyStateChanged()

        if !sid.isEmpty, let url = URL(string: "\(baseUrl)/guide/stop/\(sid)") {
            var req = URLRequest(url: url)
            req.httpMethod = "POST"
            Task { _ = try? await URLSession.shared.data(for: req) }
        }

        if wasGuiding {
            output = "Guide mode stopped."
            if announce && speakRepliesEnabled {
                speakReply("Guide mode stopped.")
            } else {
                resumeIdleOrWake()
            }
        }
    }

    // MARK: - Permissions

    private func requestVoicePermissions(completion: @escaping @MainActor (Bool, String?) -> Void) {
        AVCaptureDevice.requestAccess(for: .audio) { micOk in
            guard micOk else {
                Task { @MainActor in
                    completion(false, "Microphone permission denied. Enable Nova in System Settings > Privacy & Security > Microphone.")
                }
                return
            }
            SFSpeechRecognizer.requestAuthorization { auth in
                Task { @MainActor in
                    if auth == .authorized {
                        completion(true, nil)
                    } else {
                        completion(false, "Speech Recognition permission denied. Enable Nova in System Settings > Privacy & Security > Speech Recognition.")
                    }
                }
            }
        }
    }

    // MARK: - Wake Word — On-Device, Zero API Cost

    func retryWakeListening() {
        wakeWordEnabled = true
        wakeAvailabilityRetries = 0
        wakeAudioRetries = 0
        wakeConsecutiveFastErrors = 0
        audioRecoveryTask?.cancel()
        audioRecoveryTask = nil
        useOnDeviceForWake = true
        speechRecognizer = Self.pickBestSpeechRecognizer()
        teardownAudioEngine()
        voiceState = .idle
        notifyStateChanged()
        ensurePermissionsAndStartWake()
    }

    private func ensurePermissionsAndStartWake() {
        guard wakeWordEnabled else {
            wakeStatus = "Hands-free wake word is off."
            return
        }
        guard voiceState == .idle else { return }
        wakeStatus = "Checking Microphone & Speech permissions..."
        requestVoicePermissions { [weak self] ok, err in
            guard let self else { return }
            guard ok else {
                let reason = err ?? "Voice permissions denied."
                self.output = reason
                self.wakeStatus = "Permission needed: enable Nova in Microphone & Speech Recognition, then click Retry."
                // Do NOT permanently turn wakeWordEnabled off in UserDefaults so granting permission or clicking Retry recovers cleanly.
                self.notifyStateChanged()
                return
            }
            self.startWakeListeningLoop()
        }
    }

    private func startWakeListeningLoop() {
        guard wakeWordEnabled, voiceState == .idle || voiceState == .wakeListening else { return }
        if speechRecognizer == nil || speechRecognizer?.isAvailable == false {
            speechRecognizer = Self.pickBestSpeechRecognizer()
        }
        guard let recognizer = speechRecognizer, recognizer.isAvailable else {
            wakeStatus = "Speech recognizer unavailable — retrying..."
            output = "Apple Speech Recognizer unavailable (check System Settings > Privacy & Security > Speech Recognition)."
            if wakeAvailabilityRetries < 6 {
                wakeAvailabilityRetries += 1
                Task { @MainActor in
                    try? await Task.sleep(nanoseconds: 2_000_000_000)
                    if self.wakeWordEnabled && self.voiceState == .idle {
                        self.startWakeListeningLoop()
                    }
                }
            }
            return
        }

        teardownRecognitionTaskOnly()
        ensureAudioEngineRunning()
        guard audioEngine?.isRunning == true else {
            voiceState = .idle
            notifyStateChanged()
            if wakeAudioRetries < 8 {
                wakeAudioRetries += 1
                wakeStatus = "Audio device switching — reconnecting mic (\(wakeAudioRetries)/8)..."
                audioRecoveryTask?.cancel()
                audioRecoveryTask = Task { @MainActor in
                    try? await Task.sleep(nanoseconds: 1_200_000_000)
                    guard !Task.isCancelled, self.wakeWordEnabled, self.voiceState == .idle else { return }
                    self.startWakeListeningLoop()
                }
            } else {
                wakeStatus = "Microphone engine not running — click Retry."
            }
            return
        }

        wakeAvailabilityRetries = 0
        wakeAudioRetries = 0
        audioRecoveryTask?.cancel()
        audioRecoveryTask = nil
        wakeReceivedAnyResultInTask = false
        voiceState = .wakeListening
        wakeTaskStartedAt = Date()
        stopAnimationTimerIfIdle()
        let modeTag = (useOnDeviceForWake && recognizer.supportsOnDeviceRecognition) ? "on-device" : "cloud"
        let n = assistantName.isEmpty ? "Nova" : assistantName
        wakeStatus = "Listening for \"\(n)\" / \"Hey \(n)\" (\(recognizer.locale.identifier), \(modeTag))"
        notifyStateChanged()

        let req = SFSpeechAudioBufferRecognitionRequest()
        req.shouldReportPartialResults = true
        req.taskHint = .unspecified
        req.contextualStrings = [n, "Hey \(n)", "Hi \(n)", "OK \(n)", "Okay \(n)", "Hello \(n)"]
        if useOnDeviceForWake && recognizer.supportsOnDeviceRecognition {
            req.requiresOnDeviceRecognition = true
        }
        recognitionRequest = req
        recorder.setSpeechRequest(req)

        let thisTaskToken = UUID()
        activeWakeTaskToken = thisTaskToken
        recognitionTask = recognizer.recognitionTask(with: req) { [weak self] result, error in
            Task { @MainActor in
                // CRITICAL: Ignore stale callbacks from previously cancelled wake tasks so they never trigger a restart storm!
                guard let self, self.voiceState == .wakeListening, self.activeWakeTaskToken == thisTaskToken else { return }
                if let result {
                    self.wakeReceivedAnyResultInTask = true
                    self.wakeConsecutiveFastErrors = 0
                    let best = result.bestTranscription.formattedString
                    if !best.isEmpty {
                        self.lastWakeHeard = String(best.suffix(48))
                    }
                    // Match strictly against the active set assistant name on the top recognition hypothesis
                    // so unrelated names never false-trigger wake listening.
                    if !best.isEmpty && Self.containsWakePhrase(best, assistantName: self.assistantName) {
                        self.triggerFromWakeWord(initialTranscript: best)
                        return
                    }
                    if result.isFinal && self.wakeWordEnabled {
                        Task { @MainActor in
                            try? await Task.sleep(nanoseconds: 150_000_000)
                            if self.voiceState == .wakeListening && self.wakeWordEnabled && self.activeWakeTaskToken == thisTaskToken {
                                self.startWakeListeningLoop()
                            }
                        }
                        return
                    }
                }
                if let error, self.voiceState == .wakeListening && self.wakeWordEnabled {
                    if self.useOnDeviceForWake && !self.wakeReceivedAnyResultInTask {
                        self.wakeConsecutiveFastErrors += 1
                        if self.wakeConsecutiveFastErrors >= 2 {
                            self.useOnDeviceForWake = false
                            self.wakeStatus = "Switching wake recognizer to standard mode..."
                        }
                    } else if !self.wakeReceivedAnyResultInTask {
                        self.wakeStatus = "Wake listener restarting (\(error.localizedDescription))"
                    }
                    Task { @MainActor in
                        try? await Task.sleep(nanoseconds: 350_000_000)
                        if self.voiceState == .wakeListening && self.wakeWordEnabled && self.activeWakeTaskToken == thisTaskToken {
                            self.startWakeListeningLoop()
                        }
                    }
                }
            }
        }

        wakeRecycleTimer?.invalidate()
        wakeRecycleTimer = Timer.scheduledTimer(withTimeInterval: 45.0, repeats: false) { [weak self] _ in
            Task { @MainActor in
                guard let self, self.voiceState == .wakeListening, self.wakeWordEnabled, self.activeWakeTaskToken == thisTaskToken else { return }
                self.startWakeListeningLoop()
            }
        }
    }

    private static func activeWakeNamePattern(for assistantName: String) -> String {
        let active = assistantName.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let target = active.isEmpty ? "nova" : active
        return NSRegularExpression.escapedPattern(for: target)
    }

    /// Matches strictly the active set assistant name ("<Name>", "Hey <Name>", "Hi <Name>", "OK <Name>", ...).
    private static func containsWakePhrase(_ rawText: String, assistantName: String = "Nova") -> Bool {
        let lower = rawText.lowercased()
        let name = activeWakeNamePattern(for: assistantName)
        let pattern = "(?:\\b(?:hey|hi|ok|okay|hello|yo)\\s+\(name)\\b|\\b\(name)\\b)"
        return lower.range(of: pattern, options: .regularExpression) != nil
    }

    /// Extracts only the spoken command text AFTER the last wake phrase so earlier background words are discarded.
    private static func extractAfterWakePhrase(_ raw: String, assistantName: String = "Nova") -> String {
        let name = activeWakeNamePattern(for: assistantName)
        let pattern = "(?:^|\\b)(?:(?:hey|hi|ok|okay|hello|yo)\\s+)?\(name)\\b[\\s,.:;!\\-]*"
        guard let regex = try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive]) else {
            return raw.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        let ns = raw as NSString
        let matches = regex.matches(in: raw, range: NSRange(location: 0, length: ns.length))
        guard let last = matches.last else {
            return raw.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        let afterIdx = last.range.location + last.range.length
        guard afterIdx <= ns.length else { return "" }
        return ns.substring(from: afterIdx).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private static func stripWakePhrase(_ raw: String, assistantName: String = "Nova") -> String {
        let name = activeWakeNamePattern(for: assistantName)
        let pattern = "^(?:(?:hey|hi|ok|okay|hello|yo)\\s+)?\(name)(?:[\\s,.:;!\\-]+|$)"
        if let regex = try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive]) {
            let range = NSRange(raw.startIndex..., in: raw)
            return regex.stringByReplacingMatches(in: raw, range: range, withTemplate: "")
                .trimmingCharacters(in: .whitespacesAndNewlines)
        }
        return raw.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private static func isQuickConfirmationReply(_ raw: String) -> Bool {
        let cleaned = raw
            .lowercased()
            .trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(.punctuationCharacters))
            .replacingOccurrences(of: #"\s+"#, with: " ", options: .regularExpression)
        guard !cleaned.isEmpty else { return false }
        let quickReplies: Set<String> = [
            "yes", "yeah", "yep", "yup", "sure", "ok", "okay", "confirm", "confirmed",
            "send", "send it", "go ahead", "proceed", "do it", "yes please", "yes send it",
            "call him", "call her", "yes call him", "yes call her", "place the call", "yes place the call",
            "start the call", "yes start it", "yes do it", "yes go ahead",
            "haan", "ha", "han", "kar do", "haan kar do", "bhej do", "haan bhej do", "laga do",
            "no", "nope", "nah", "cancel", "stop", "dont", "don't", "dont send", "don't send",
            "abort", "never mind", "nevermind", "nahi", "no cancel", "mat bhejo"
        ]
        return quickReplies.contains(cleaned)
    }

    private func triggerFromWakeWord(initialTranscript: String) {
        NSSound(named: NSSound.Name("Tink"))?.play()
        let trailing = Self.extractAfterWakePhrase(initialTranscript, assistantName: assistantName)
        // Permissions are already granted in wake mode — transition immediately with zero async delay so we don't drop words.
        beginCommandCaptureSession(includePreRoll: true, initialTrailingText: trailing, noSpeechTimeout: defaultNoSpeechTimeoutSeconds)
    }

    // MARK: - Active Command Capture (Auto-Stop on Silence + Gemini 3.5 Flash WAV STT)

    func startCommandCapture(fromWakeWord: Bool, initialTrailingText: String = "", noSpeechTimeout: TimeInterval? = nil) {
        let timeout = noSpeechTimeout ?? (pendingStatus != nil ? confirmationNoSpeechTimeoutSeconds : defaultNoSpeechTimeoutSeconds)
        requestVoicePermissions { [weak self] ok, err in
            guard let self else { return }
            guard ok else {
                self.output = err ?? "Voice permissions denied."
                return
            }
            if !fromWakeWord {
                NSSound(named: NSSound.Name("Tink"))?.play()
            }
            self.beginCommandCaptureSession(includePreRoll: fromWakeWord, initialTrailingText: initialTrailingText, noSpeechTimeout: timeout)
        }
    }

    private func beginCommandCaptureSession(includePreRoll: Bool, initialTrailingText: String, noSpeechTimeout: TimeInterval) {
        wakeRecycleTimer?.invalidate()
        teardownRecognitionTaskOnly()
        ensureAudioEngineRunning()
        guard audioEngine?.isRunning == true else { return }

        recorder.beginCapture(includePreRoll: includePreRoll)
        voiceState = .capturingCommand
        captureStartedAt = Date()
        lastSpeechActivityAt = Date()
        activeNoSpeechTimeoutSeconds = noSpeechTimeout
        detectedSpeechInCapture = !initialTrailingText.isEmpty
        consecutiveSpeechTicks = 0
        lastPartialTranscript = initialTrailingText
        goal = initialTrailingText
        hudCaption = initialTrailingText.isEmpty
            ? (isMidRunListening ? "Say stop, continue, or a new command..." : (pendingStatus != nil ? "Listening for your reply..." : "Listening..."))
            : initialTrailingText
        output = isMidRunListening
            ? "Listening while current command runs — say \"stop\", \"continue\", or a new command."
            : (pendingStatus != nil
                ? "Listening... say \"yes\", \"no\", or your follow-up command."
                : "Listening... speak your command (auto-runs after a brief pause).")
        startAnimationTimer()
        notifyStateChanged()

        if let recognizer = speechRecognizer, recognizer.isAvailable {
            let req = SFSpeechAudioBufferRecognitionRequest()
            req.shouldReportPartialResults = true
            req.taskHint = pendingStatus != nil ? .confirmation : .search
            let n = assistantName.isEmpty ? "Nova" : assistantName
            req.contextualStrings = pendingStatus != nil
                ? ["Yes", "No", "Cancel", "Send it", "Confirm", "Stop", "Haan", "Nahi"]
                : [n, "Hey \(n)", "Hi \(n)", "OK \(n)"]
            if useOnDeviceForWake && recognizer.supportsOnDeviceRecognition {
                req.requiresOnDeviceRecognition = true
            }
            recognitionRequest = req
            recorder.setSpeechRequest(req)
            recognitionTask = recognizer.recognitionTask(with: req) { [weak self] result, _ in
                Task { @MainActor in
                    guard let self, self.voiceState == .capturingCommand else { return }
                    if let result {
                        let live = Self.stripWakePhrase(result.bestTranscription.formattedString, assistantName: self.assistantName)
                        if !live.isEmpty && live != self.lastPartialTranscript {
                            self.lastPartialTranscript = live
                            self.goal = live
                            self.hudCaption = live
                            self.detectedSpeechInCapture = true
                            self.lastSpeechActivityAt = Date()
                        }
                    }
                }
            }
        }
    }

    private func checkCaptureSilence(rawRms: Float, noiseFloor: Float) {
        guard voiceState == .capturingCommand else { return }
        let now = Date()
        let elapsed = now.timeIntervalSince(captureStartedAt)
        // Adaptive threshold based on unboosted room noise floor so quiet fan hum never resets the silence timer.
        let speechThreshold = max(Float(0.009), noiseFloor * 2.6)

        if elapsed >= echoIgnoreSeconds {
            if rawRms >= speechThreshold {
                consecutiveSpeechTicks += 1
                if detectedSpeechInCapture || consecutiveSpeechTicks >= 2 {
                    detectedSpeechInCapture = true
                    lastSpeechActivityAt = now
                }
            } else {
                consecutiveSpeechTicks = 0
            }
        }

        let silentFor = now.timeIntervalSince(lastSpeechActivityAt)
        let isFastConfirm = pendingStatus == "NeedsConfirmation" && Self.isQuickConfirmationReply(lastPartialTranscript)
        let isFastInterrupt = isMidRunListening && (Self.isStopVoicePhrase(lastPartialTranscript, assistantName: assistantName) || Self.isContinueVoicePhrase(lastPartialTranscript))
        let effectiveCutoff = (isFastConfirm || isFastInterrupt) ? quickConfirmSilenceSeconds : silenceCutoffSeconds

        if elapsed >= maxCommandSeconds {
            finishCommandCapture(runCaptured: true)
        } else if detectedSpeechInCapture && silentFor >= effectiveCutoff {
            finishCommandCapture(runCaptured: true)
        } else if !detectedSpeechInCapture && elapsed >= activeNoSpeechTimeoutSeconds {
            if isMidRunListening {
                // No follow-up spoken after saying "Nova" mid-run -> silently resume the running task!
                finishCommandCapture(runCaptured: false)
                return
            }
            NSSound(named: NSSound.Name("Basso"))?.play()
            let activeName = assistantName.isEmpty ? "Nova" : assistantName
            output = pendingStatus != nil
                ? "Still waiting for confirmation — click Confirm/Cancel, click Speak, or say \"Hey \(activeName) yes\"."
                : "No speech detected."
            finishCommandCapture(runCaptured: false)
        }
    }

    func finishCommandCapture(runCaptured: Bool) {
        let appleFallback = Self.stripWakePhrase(lastPartialTranscript, assistantName: assistantName)
        let wavData = recorder.finishCaptureWav()
        let wasMidRun = isMidRunListening
        teardownAudioEngine()

        guard runCaptured else {
            if wasMidRun {
                resolveMidRunInterrupt("")
            } else {
                resumeIdleOrWake()
            }
            return
        }

        NSSound(named: NSSound.Name("Pop"))?.play()

        // Mid-run "Nova ..." instant fast-path for "stop" / "quit" / "continue" / "never mind" (0.0s STT!)
        if wasMidRun && !appleFallback.isEmpty &&
           (Self.isStopVoicePhrase(appleFallback, assistantName: assistantName) || Self.isContinueVoicePhrase(appleFallback)) {
            sttBadge = "STT: Instant"
            resolveMidRunInterrupt(appleFallback)
            return
        }

        // 0.0s fast-path for unambiguous 1-2 word voice confirmations ("yes", "no", "cancel", "send it", "haan", "nahi").
        if !wasMidRun && pendingStatus != nil && !appleFallback.isEmpty && Self.isQuickConfirmationReply(appleFallback) {
            sttBadge = "STT: Instant"
            goal = appleFallback
            sendGoal(appleFallback, channel: "voice")
            return
        }

        guard let wav = wavData else {
            if wasMidRun {
                resolveMidRunInterrupt(appleFallback)
                return
            }
            if !appleFallback.isEmpty {
                sttBadge = "Apple Speech"
                goal = appleFallback
                sendGoal(appleFallback, channel: "voice")
            } else {
                let activeName = assistantName.isEmpty ? "Nova" : assistantName
                output = "Didn't catch anything. Press ⌥Space or say \"Hey \(activeName)\" to try again."
                resumeIdleOrWake()
            }
            return
        }

        let tToken = UUID()
        activeTranscribeToken = tToken
        voiceState = .transcribing
        hudCaption = appleFallback.isEmpty ? "Transcribing..." : appleFallback
        output = "Transcribing with Gemini..."
        startAnimationTimer()
        notifyStateChanged()

        transcribeTask = Task {
            let transcript = await transcribeViaServer(wavData: wav, fallback: appleFallback)
            guard self.activeTranscribeToken == tToken, !Task.isCancelled else { return }
            let cleaned = Self.stripWakePhrase(transcript, assistantName: self.assistantName)
            if wasMidRun {
                self.resolveMidRunInterrupt(cleaned)
                return
            }
            guard !cleaned.isEmpty else {
                let activeName = self.assistantName.isEmpty ? "Nova" : self.assistantName
                output = "Didn't catch a command. Press ⌥Space or say \"Hey \(activeName)\" to try again."
                resumeIdleOrWake()
                return
            }
            goal = cleaned
            sendGoal(cleaned, channel: "voice")
        }
    }

    private func transcribeViaServer(wavData: Data, fallback: String) async -> String {
        guard let url = URL(string: "\(baseUrl)/voice/transcribe") else {
            sttBadge = "Apple Speech (fallback)"
            return fallback
        }
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.timeoutInterval = 30
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        let payload: [String: Any] = [
            "audioBase64": wavData.base64EncodedString(),
            "format": "wav"
        ]
        req.httpBody = try? JSONSerialization.data(withJSONObject: payload)

        do {
            let (data, resp) = try await URLSession.shared.data(for: req)
            let http = resp as? HTTPURLResponse
            if let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any],
               http?.statusCode == 200,
               (obj["success"] as? Bool) == true {
                let modelName = (obj["model"] as? String) ?? "gemini"
                sttBadge = "STT: \(modelName)"
                let text = (obj["text"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                return text.isEmpty ? fallback : text
            }
        } catch {
            // Fall back to Apple on-device transcript when server transcription is unavailable.
        }
        sttBadge = "STT: Apple (fallback)"
        return fallback
    }

    // MARK: - Audio Engine Lifecycle

    private func ensureAudioEngineRunning() {
        if let existing = audioEngine, existing.isRunning { return }
        teardownAudioEngine()

        let engine = AVAudioEngine()
        let inputNode = engine.inputNode
        let format = inputNode.outputFormat(forBus: 0)
        guard format.sampleRate > 0 && format.channelCount > 0 else {
            output = "No active microphone input device found."
            return
        }

        let rec = recorder
        inputNode.installTap(onBus: 0, bufferSize: 1024, format: format) { buffer, _ in
            rec.append(buffer: buffer)
        }

        do {
            engine.prepare()
            try engine.start()
            audioEngine = engine
            if let obs = audioConfigObserver { NotificationCenter.default.removeObserver(obs) }
            audioConfigObserver = NotificationCenter.default.addObserver(
                forName: .AVAudioEngineConfigurationChange,
                object: engine,
                queue: .main
            ) { [weak self] _ in
                Task { @MainActor in
                    guard let self else { return }
                    let wasWake = (self.voiceState == .wakeListening && self.wakeWordEnabled)
                    let wasRunning = (self.voiceState == .running && !self.isMidRunListening)
                    guard wasWake || wasRunning else { return }
                    self.teardownAudioEngine()
                    if wasWake {
                        self.voiceState = .idle
                        self.wakeStatus = "Audio device changed — reconnecting mic..."
                        self.notifyStateChanged()
                    }
                    // Debounce ~0.8s so Bluetooth (A2DP <-> HFP) / audio device switches finish settling before restarting CoreAudio.
                    self.audioRecoveryTask?.cancel()
                    self.audioRecoveryTask = Task { @MainActor in
                        try? await Task.sleep(nanoseconds: 800_000_000)
                        guard !Task.isCancelled else { return }
                        if wasWake && self.wakeWordEnabled && self.voiceState == .idle {
                            self.wakeAudioRetries = 0
                            self.startWakeListeningLoop()
                        } else if wasRunning && self.voiceState == .running && !self.isMidRunListening {
                            self.startRunningInterruptListener()
                        }
                    }
                }
            }
        } catch {
            output = "Microphone failed to start: \(error.localizedDescription)"
            teardownAudioEngine()
        }
    }

    private func teardownRecognitionTaskOnly() {
        activeWakeTaskToken = UUID()
        wakeRecycleTimer?.invalidate()
        wakeRecycleTimer = nil
        recorder.setSpeechRequest(nil)
        recognitionRequest?.endAudio()
        recognitionTask?.cancel()
        recognitionRequest = nil
        recognitionTask = nil
    }

    private func teardownAudioEngine() {
        teardownRecognitionTaskOnly()
        if let obs = audioConfigObserver {
            NotificationCenter.default.removeObserver(obs)
            audioConfigObserver = nil
        }
        if let engine = audioEngine {
            engine.stop()
            engine.inputNode.removeTap(onBus: 0)
            audioEngine = nil
        }
        recorder.resetAll()
    }
}

// MARK: - Original Nova Aurora Waveform (Voice-Reactive Bars)

struct NovaAuroraWaveView: View {
    let state: VoiceState
    let level: Double
    let phase: Double
    var barCount: Int = 9
    var maxHeight: CGFloat = 28

    private var gradientColors: [Color] {
        switch state {
        case .capturingCommand:
            return [Color(red: 0.16, green: 0.90, blue: 0.96), Color(red: 0.35, green: 0.56, blue: 1.0), Color(red: 0.68, green: 0.42, blue: 1.0)]
        case .transcribing, .running:
            return [Color(red: 0.38, green: 0.68, blue: 1.0), Color(red: 0.58, green: 0.46, blue: 0.98), Color(red: 0.30, green: 0.85, blue: 0.92)]
        case .speaking:
            return [Color(red: 0.22, green: 0.92, blue: 0.72), Color(red: 0.24, green: 0.74, blue: 0.98), Color(red: 0.56, green: 0.52, blue: 1.0)]
        case .idle, .wakeListening:
            return [Color.gray.opacity(0.6), Color.gray.opacity(0.4)]
        }
    }

    var body: some View {
        HStack(spacing: 3.5) {
            ForEach(0..<barCount, id: \.self) { i in
                let h = barHeight(index: i)
                Capsule(style: .continuous)
                    .fill(
                        LinearGradient(
                            colors: gradientColors,
                            startPoint: .bottom,
                            endPoint: .top
                        )
                    )
                    .frame(width: 3.5, height: h)
                    .animation(.easeOut(duration: 0.08), value: h)
            }
        }
        .frame(height: maxHeight)
    }

    private func barHeight(index: Int) -> CGFloat {
        let mid = Double(barCount - 1) / 2.0
        let distFromCenter = abs(Double(index) - mid) / max(1.0, mid) // 0 at center, 1 at edges
        let envelope = 1.0 - 0.55 * distFromCenter

        let wave: Double
        switch state {
        case .capturingCommand:
            // Center-weighted voice-reactive equalizer with subtle ripple
            let ripple = 0.5 + 0.5 * sin(phase * 1.3 + Double(index) * 0.75)
            let energy = max(0.14, level)
            wave = (0.22 + 0.78 * energy * (0.55 + 0.45 * ripple)) * envelope
        case .transcribing, .running:
            // Smooth traveling aurora pulse
            let travel = 0.5 + 0.5 * sin(phase * 1.15 - Double(index) * 0.65)
            wave = (0.22 + 0.62 * travel) * envelope
        case .speaking:
            // Rhythmic speaking wave
            let cadence = 0.5 + 0.5 * sin(phase * 1.45 + Double(index) * 0.9)
            wave = (0.20 + 0.72 * level * (0.45 + 0.55 * cadence)) * envelope
        case .idle, .wakeListening:
            wave = 0.16
        }

        return max(4.5, CGFloat(wave) * maxHeight)
    }
}

// MARK: - Floating Voice HUD Pill (Non-Activating Glass Overlay)

struct NovaFloatingHudView: View {
    @ObservedObject var vm: NovaClientViewModel

    private var stateLabel: String {
        if vm.isGuiding && vm.voiceState != .capturingCommand {
            return vm.guideStepNumber > 0 ? "Guiding · Step \(vm.guideStepNumber)" : "Guiding · Watching Screen"
        }
        switch vm.voiceState {
        case .capturingCommand: return vm.isMidRunListening ? "Listening · Task Running" : "Listening"
        case .transcribing:     return vm.isMidRunListening ? "Deciding..." : "Transcribing"
        case .running:          return vm.assistantName
        case .speaking:         return "Speaking"
        case .idle, .wakeListening:
            return vm.pendingStatus == "NeedsConfirmation" ? "Confirm" : vm.assistantName
        }
    }

    private var accentColor: Color {
        if vm.isGuiding && vm.voiceState != .capturingCommand {
            return Color(red: 1.0, green: 0.76, blue: 0.28)
        }
        switch vm.voiceState {
        case .capturingCommand: return Color(red: 0.22, green: 0.88, blue: 0.98)
        case .transcribing, .running: return Color(red: 0.52, green: 0.56, blue: 1.0)
        case .speaking: return Color(red: 0.24, green: 0.90, blue: 0.75)
        default: return Color.white.opacity(0.45)
        }
    }

    var body: some View {
        VStack(spacing: 8) {
            HStack(spacing: 14) {
                // Live reactive Nova aurora wave
                NovaAuroraWaveView(
                    state: vm.voiceState,
                    level: vm.audioLevel,
                    phase: vm.wavePhase,
                    barCount: 9,
                    maxHeight: 28
                )
                .padding(.leading, 4)

                VStack(alignment: .leading, spacing: 2) {
                    Text(stateLabel.uppercased())
                        .font(.system(size: 9.5, weight: .bold, design: .rounded))
                        .tracking(1.1)
                        .foregroundColor(accentColor)

                    Text(vm.hudCaption.isEmpty ? "Speak now..." : vm.hudCaption)
                        .font(.system(size: 13.5, weight: .medium, design: .rounded))
                        .foregroundColor(.white.opacity(0.95))
                        .lineLimit(3)
                        .truncationMode(.tail)
                }
                .frame(maxWidth: .infinity, alignment: .leading)

                if vm.isListening {
                    Button(action: { vm.finishCommandCapture(runCaptured: true) }) {
                        Image(systemName: "arrow.up.circle.fill")
                            .font(.system(size: 22))
                            .foregroundColor(accentColor)
                    }
                    .buttonStyle(.plain)
                    .help("Send command now")
                } else if vm.isRunning {
                    Button(action: { vm.stopExecution() }) {
                        Image(systemName: "stop.circle.fill")
                            .font(.system(size: 22))
                            .foregroundColor(Color(red: 1.0, green: 0.36, blue: 0.36))
                    }
                    .buttonStyle(.plain)
                    .help("Stop execution (or say \"stop\" / \"quit\")")
                } else if vm.isSpeaking {
                    Button(action: { vm.stopSpeaking() }) {
                        Image(systemName: "stop.circle.fill")
                            .font(.system(size: 20))
                            .foregroundColor(.white.opacity(0.8))
                    }
                    .buttonStyle(.plain)
                    .help("Stop speaking")
                }
            }

            if vm.isGuiding {
                HStack(spacing: 8) {
                    Button("Next Hint") { vm.requestGuideStep(force: true) }
                        .buttonStyle(.borderedProminent)
                        .tint(Color(red: 0.92, green: 0.66, blue: 0.18))
                        .controlSize(.small)
                    Button("Stop Guide") { vm.stopGuideMode(announce: false) }
                        .buttonStyle(.bordered)
                        .controlSize(.small)
                    Spacer()
                    Text("Watching screen (read-only)")
                        .font(.caption2)
                        .foregroundColor(.white.opacity(0.65))
                }
            }

            if vm.pendingStatus == "NeedsConfirmation" {
                HStack(spacing: 8) {
                    Button(action: { vm.confirmPendingAction() }) {
                        Text("Confirm (Yes)")
                            .font(.system(size: 12, weight: .semibold))
                            .foregroundColor(.white)
                            .padding(.horizontal, 12)
                            .padding(.vertical, 5)
                            .background(Color(red: 0.18, green: 0.72, blue: 0.62))
                            .cornerRadius(7)
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)

                    Button(action: { vm.cancelPendingAction() }) {
                        Text("Cancel")
                            .font(.system(size: 12, weight: .medium))
                            .foregroundColor(.white.opacity(0.92))
                            .padding(.horizontal, 12)
                            .padding(.vertical, 5)
                            .background(Color.white.opacity(0.16))
                            .cornerRadius(7)
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)

                    Spacer()
                    Text("or say \"yes\" / \"no\"")
                        .font(.caption2)
                        .foregroundColor(.white.opacity(0.65))
                }
            }
        }
        .padding(.horizontal, 18)
        .padding(.vertical, 12)
        .frame(width: 420)
        .background(
            ZStack {
                RoundedRectangle(cornerRadius: 24, style: .continuous)
                    .fill(Color.black.opacity(0.76))
                RoundedRectangle(cornerRadius: 24, style: .continuous)
                    .fill(.ultraThinMaterial.opacity(0.35))
            }
        )
        .overlay(
            RoundedRectangle(cornerRadius: 24, style: .continuous)
                .stroke(
                    LinearGradient(
                        colors: [accentColor.opacity(0.85), Color.purple.opacity(0.45), accentColor.opacity(0.35)],
                        startPoint: .topLeading,
                        endPoint: .bottomTrailing
                    ),
                    lineWidth: 1.4
                )
        )
        .shadow(color: accentColor.opacity(0.28 + 0.25 * vm.audioLevel), radius: 16, x: 0, y: 6)
        .padding(18) // room for soft outer glow inside transparent NSPanel
    }
}

final class ClickableHudPanel: NSPanel {
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }
}

final class FirstMouseHostingView<Content: View>: NSHostingView<Content> {
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
}

@MainActor
final class NovaHudPanelController {
    private let panel: ClickableHudPanel
    private let hostingView: FirstMouseHostingView<NovaFloatingHudView>

    init(vm: NovaClientViewModel) {
        let hv = FirstMouseHostingView(rootView: NovaFloatingHudView(vm: vm))
        hv.wantsLayer = true
        hv.layer?.backgroundColor = NSColor.clear.cgColor
        self.hostingView = hv

        let p = ClickableHudPanel(
            contentRect: NSRect(x: 0, y: 0, width: 456, height: 150),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        p.isOpaque = false
        p.backgroundColor = .clear
        p.hasShadow = false
        p.level = .floating
        p.becomesKeyOnlyIfNeeded = true
        p.hidesOnDeactivate = false
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]
        // CRITICAL: keep false so AppKit never intercepts clicks on Confirm (Yes) / Cancel / Stop buttons.
        p.isMovableByWindowBackground = false
        p.contentView = hv
        self.panel = p
    }

    func updateVisibility(visible: Bool) {
        if visible {
            resizeAndPositionBottomCenter()
            if !panel.isVisible {
                panel.alphaValue = 0
                panel.orderFrontRegardless()
                NSAnimationContext.runAnimationGroup { ctx in
                    ctx.duration = 0.18
                    panel.animator().alphaValue = 1
                }
            }
            // Re-fit one tick later after SwiftUI finishes laying out newly shown Confirm/Cancel or Guide rows.
            DispatchQueue.main.async { [weak self] in
                self?.resizeAndPositionBottomCenter()
            }
        } else if panel.isVisible {
            NSAnimationContext.runAnimationGroup({ ctx in
                ctx.duration = 0.22
                panel.animator().alphaValue = 0
            }, completionHandler: { [weak panel] in
                Task { @MainActor in
                    panel?.orderOut(nil)
                }
            })
        }
    }

    private func resizeAndPositionBottomCenter() {
        hostingView.layoutSubtreeIfNeeded()
        let fit = hostingView.fittingSize
        let targetWidth = max(456.0, ceil(fit.width))
        let targetHeight = max(112.0, ceil(fit.height))
        let screen = NSScreen.main ?? NSScreen.screens.first
        guard let frame = screen?.visibleFrame else { return }
        let x = frame.midX - targetWidth / 2
        let y = frame.minY + 24
        panel.setFrame(NSRect(x: x, y: y, width: targetWidth, height: targetHeight), display: true)
    }
}

// MARK: - SwiftUI Menu Bar Popover UI

struct NovaPopoverView: View {
    @ObservedObject var vm: NovaClientViewModel

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Circle()
                    .fill(vm.isConnected ? Color.green : Color.orange)
                    .frame(width: 8, height: 8)
                Text(vm.assistantName)
                    .font(.headline)
                if vm.isListening || vm.isRunning || vm.isSpeaking {
                    NovaAuroraWaveView(
                        state: vm.voiceState,
                        level: vm.audioLevel,
                        phase: vm.wavePhase,
                        barCount: 7,
                        maxHeight: 16
                    )
                    .padding(.leading, 4)
                }
                Spacer()
                Text(vm.statusLine)
                    .font(.caption)
                    .foregroundColor(.secondary)
                Button("Refresh") { Task { await vm.refreshDoctor() } }
                    .controlSize(.small)
            }

            HStack(spacing: 6) {
                TextField("Ask \(vm.assistantName) or press ⌥Space...", text: $vm.goal)
                    .textFieldStyle(.roundedBorder)
                    .onSubmit { vm.sendGoal() }
                    .disabled(vm.isRunning)

                if vm.isRunning {
                    Button("Stop") {
                        vm.stopExecution()
                    }
                    .tint(.red)
                } else {
                    Button(vm.isListening ? "Stop" : "Speak") {
                        vm.toggleVoiceButton()
                    }
                }

                Button("Run") {
                    vm.sendGoal()
                }
                .keyboardShortcut(.defaultAction)
                .disabled(vm.isRunning || vm.goal.trimmingCharacters(in: .whitespaces).isEmpty)
            }

            HStack(spacing: 12) {
                Toggle("Hands-free (\(vm.assistantName) / Hey \(vm.assistantName))", isOn: $vm.wakeWordEnabled)
                    .toggleStyle(.checkbox)
                    .font(.caption)
                Toggle("Speak Replies", isOn: $vm.speakRepliesEnabled)
                    .toggleStyle(.checkbox)
                    .font(.caption)
                Spacer()
                if vm.isSpeaking {
                    Button("Mute Now") { vm.stopSpeaking() }
                        .controlSize(.mini)
                } else {
                    Text(vm.sttBadge)
                        .font(.caption2)
                        .foregroundColor(.secondary)
                }
            }

            if !vm.femaleVoices.isEmpty {
                HStack(spacing: 6) {
                    Text("Voice:")
                        .font(.caption)
                        .foregroundColor(.secondary)
                    Picker("", selection: $vm.selectedVoiceId) {
                        ForEach(vm.femaleVoices) { v in
                            Text(v.displayName).tag(v.id)
                        }
                    }
                    .labelsHidden()
                    .controlSize(.small)
                    Button("Test") { vm.testSelectedVoice() }
                        .controlSize(.small)
                        .disabled(vm.isRunning || vm.isListening)
                }
            }

            if vm.wakeWordEnabled {
                HStack(spacing: 6) {
                    Text(vm.lastWakeHeard.isEmpty ? vm.wakeStatus : "\(vm.wakeStatus) | Heard: \"\(vm.lastWakeHeard)\"")
                        .font(.caption2)
                        .foregroundColor(vm.voiceState == .wakeListening ? .secondary : .orange)
                        .lineLimit(1)
                        .truncationMode(.tail)
                    Spacer()
                    if vm.voiceState != .wakeListening && !vm.isRunning && !vm.isListening && !vm.isSpeaking {
                        Button("Retry Wake") { vm.retryWakeListening() }
                            .controlSize(.mini)
                    }
                }
            }

            if vm.pendingStatus == "NeedsConfirmation" {
                HStack {
                    Button("Confirm (Yes)") { vm.confirmPendingAction() }
                    Button("Cancel") { vm.cancelPendingAction() }
                    Spacer()
                    Text(vm.isListening ? "Listening — say yes / no..." : "or say \"yes\" / \"no\"")
                        .font(.caption2)
                        .foregroundColor(vm.isListening ? .accentColor : .secondary)
                }
                .controlSize(.small)
            } else if vm.pendingStatus != nil {
                HStack {
                    Text(vm.isListening ? "Listening for your reply..." : "Reply by voice or type above")
                        .font(.caption2)
                        .foregroundColor(vm.isListening ? .accentColor : .secondary)
                    Spacer()
                }
            }

            ScrollView {
                Text(vm.output)
                    .font(.system(.body, design: .monospaced))
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .textSelection(.enabled)
            }
            .frame(height: 160)
            .padding(6)
            .background(Color(NSColor.textBackgroundColor))
            .cornerRadius(6)

            HStack {
                Button("New Session") {
                    vm.clearRecentContext()
                }
                .controlSize(.small)
                Button("Sync Contacts") {
                    vm.syncContactsFromMac()
                }
                .controlSize(.small)
                Text("⌥Space")
                    .font(.caption2)
                    .foregroundColor(.secondary)
                Spacer()
                Button("Quit Nova Bar") { NSApp.terminate(nil) }
                    .controlSize(.small)
            }
        }
        .padding(12)
        .frame(width: 440)
    }
}

// MARK: - AppDelegate

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate, NSPopoverDelegate {
    private var statusItem: NSStatusItem!
    private var popover: NSPopover!
    private var hud: NovaHudPanelController!
    private let vm = NovaClientViewModel()
    private var hotKey: GlobalHotKeyManager?
    private var outsideClickMonitor: Any?

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.setActivationPolicy(.accessory)

        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if let button = statusItem.button {
            button.title = vm.menuBarTitle
            button.action = #selector(togglePopover(_:))
            button.target = self
        }

        popover = NSPopover()
        popover.contentSize = NSSize(width: 440, height: 365)
        popover.behavior = .transient
        popover.delegate = self
        popover.contentViewController = NSHostingController(rootView: NovaPopoverView(vm: vm))

        hud = NovaHudPanelController(vm: vm)

        vm.onStateChange = { [weak self] in
            guard let self else { return }
            self.statusItem.button?.title = self.vm.menuBarTitle
            self.hud.updateVisibility(visible: self.vm.shouldShowHud)
        }

        vm.onRequestShowPopover = { [weak self] in
            self?.showPopover(activate: true)
        }

        hotKey = GlobalHotKeyManager { [weak self] in
            self?.vm.handleGlobalHotKey()
        }
        hotKey?.registerOptionSpace()

        // Start hands-free wake word ("Nova" / "Hey Nova" / "Hi Nova") automatically on launch.
        vm.startIfWakeEnabledOnLaunch()
    }

    func applicationDidResignActive(_ notification: Notification) {
        closePopover()
    }

    func popoverDidClose(_ notification: Notification) {
        removeOutsideClickMonitor()
    }

    private func closePopover() {
        removeOutsideClickMonitor()
        if popover.isShown {
            popover.performClose(nil)
        }
    }

    private func installOutsideClickMonitor() {
        removeOutsideClickMonitor()
        outsideClickMonitor = NSEvent.addGlobalMonitorForEvents(matching: [.leftMouseDown, .rightMouseDown]) { [weak self] _ in
            Task { @MainActor in
                self?.closePopover()
            }
        }
    }

    private func removeOutsideClickMonitor() {
        if let monitor = outsideClickMonitor {
            NSEvent.removeMonitor(monitor)
            outsideClickMonitor = nil
        }
    }

    private func showPopover(activate: Bool) {
        guard let button = statusItem.button else { return }
        if !popover.isShown {
            Task { await vm.refreshDoctor() }
            popover.show(relativeTo: button.bounds, of: button, preferredEdge: .minY)
        }
        if activate {
            NSApp.activate(ignoringOtherApps: true)
        }
        installOutsideClickMonitor()
    }

    @objc private func togglePopover(_ sender: Any?) {
        if popover.isShown {
            closePopover()
        } else {
            showPopover(activate: true)
        }
    }
}

MainActor.assumeIsolated {
    let app = NSApplication.shared
    let delegate = AppDelegate()
    app.delegate = delegate
    app.run()
}
