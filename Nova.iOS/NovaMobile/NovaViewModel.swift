import AVFoundation
import Combine
import Foundation
import Speech
import SwiftUI
import UIKit

enum MobileVoiceState: Equatable {
    case idle
    case wakeListening
    case capturingCommand
    case transcribing
    case running
    case speaking
}

@MainActor
final class NovaViewModel: ObservableObject {
    static let defaultLocalServerUrl = "http://Harshits-MacBook-Air.local:5059"
    static let fallbackLanIpUrl = "http://192.168.1.187:5059"

    @Published var serverUrl: String {
        didSet {
            let clean = NovaApiClient.normalizedBaseUrl(serverUrl)
            UserDefaults.standard.set(clean, forKey: "nova.ios.serverUrl")
        }
    }
    @Published var assistantName: String = "Nova" {
        didSet {
            let trimmed = assistantName.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !trimmed.isEmpty, trimmed != oldValue else { return }
            UserDefaults.standard.set(trimmed, forKey: "nova.ios.assistantName")
            if voiceState == .wakeListening {
                startWakeListeningLoop()
            }
        }
    }
    @Published var isConnected: Bool = false
    @Published var macOnline: Bool = false
    @Published var voiceState: MobileVoiceState = .idle
    @Published var textInput: String = ""
    @Published var liveTranscript: String = ""
    @Published var replyText: String = ""
    @Published var statusCaption: String = "Starting voice..."
    @Published var pendingStatus: String? = nil
    @Published var audioLevel: Double = 0.0
    @Published var wavePhase: Double = 0.0
    @Published var permissionError: String? = nil

    private let api = NovaApiClient()
    private let buffer = MobileAudioBuffer()
    private lazy var speaker = MobileSpeechPlayer(api: api)

    private var speechRecognizer: SFSpeechRecognizer?
    private var audioEngine: AVAudioEngine?
    private var recognitionRequest: SFSpeechAudioBufferRecognitionRequest?
    private var recognitionTask: SFSpeechRecognitionTask?
    private var uiTimer: Timer?
    private var wakeRecycleTimer: Timer?
    private var audioRecoveryTask: Task<Void, Never>?
    private var activeAgentTask: Task<Void, Never>?
    private var transcribeTask: Task<Void, Never>?

    private var sessionId: String = ""
    private var activeRunToken = UUID()
    private var activeTranscribeToken = UUID()
    private var activeWakeTaskToken = UUID()
    private var isMidRunListening = false
    private var deferredResponse: NovaAgentResponse?
    private var deferredChannel = "voice"
    private var lastConfirmChannel = "voice"
    private var runningGoalText = ""

    private var captureStartedAt = Date()
    private var lastSpeechActivityAt = Date()
    private var detectedSpeechInCapture = false
    private var consecutiveSpeechTicks = 0
    private var activeNoSpeechTimeout: TimeInterval = 6.0
    private var lastPartialTranscript = ""
    private var autoListenAfterSpeech = false
    private var hasStartedInitialSession = false
    private var isInBackground = false
    private var useOnDeviceForWake = true
    private var wakeReceivedAnyResult = false
    private var wakeFastErrors = 0
    private var wakeAudioRetries = 0

    nonisolated(unsafe) private var interruptionObserver: NSObjectProtocol?
    nonisolated(unsafe) private var routeChangeObserver: NSObjectProtocol?

    private let silenceCutoffSeconds: TimeInterval = 0.55
    private let quickConfirmSilenceSeconds: TimeInterval = 0.40
    private let launchListenTimeoutSeconds: TimeInterval = 5.0
    private let confirmationTimeoutSeconds: TimeInterval = 10.0
    private let maxCommandSeconds: TimeInterval = 25.0

    var isBusy: Bool {
        voiceState == .running || voiceState == .transcribing || voiceState == .speaking || voiceState == .capturingCommand
    }

    init() {
        let savedUrl = UserDefaults.standard.string(forKey: "nova.ios.serverUrl") ?? ""
        self.serverUrl = savedUrl.isEmpty ? Self.defaultLocalServerUrl : savedUrl
        let savedName = (UserDefaults.standard.string(forKey: "nova.ios.assistantName") ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if !savedName.isEmpty {
            self.assistantName = savedName
        }

        self.speechRecognizer = Self.pickBestRecognizer()
        self.installAudioSessionObservers()

        self.speaker.onDidFinish = { [weak self] in
            guard let self else { return }
            let shouldListen = self.autoListenAfterSpeech
            self.autoListenAfterSpeech = false
            if self.voiceState == .speaking {
                self.voiceState = .idle
                self.stopAnimationTimerIfIdle()
            }
            if shouldListen {
                self.startCommandCapture(fromWakeWord: false, noSpeechTimeout: self.confirmationTimeoutSeconds)
            } else {
                self.startWakeListeningWithPermissions()
            }
        }
    }

    deinit {
        if let obs = interruptionObserver { NotificationCenter.default.removeObserver(obs) }
        if let obs = routeChangeObserver { NotificationCenter.default.removeObserver(obs) }
    }

    private static func pickBestRecognizer() -> SFSpeechRecognizer? {
        let candidates = [
            SFSpeechRecognizer(locale: Locale(identifier: "en-US")),
            SFSpeechRecognizer(locale: Locale(identifier: "en-IN")),
            SFSpeechRecognizer(locale: Locale.current),
            SFSpeechRecognizer()
        ].compactMap { $0 }
        if let onDev = candidates.first(where: { $0.isAvailable && $0.supportsOnDeviceRecognition }) {
            return onDev
        }
        return candidates.first(where: { $0.isAvailable }) ?? candidates.first
    }

    // MARK: - Scene Lifecycle (Auto-listen on launch AND keep alive in background)

    func handleScenePhase(_ phase: ScenePhase) {
        switch phase {
        case .active:
            isInBackground = false
            Task { await refreshConnection() }
            if !hasStartedInitialSession {
                hasStartedInitialSession = true
                // Launch -> turn voice command ON automatically right away!
                requestPermissions { [weak self] granted, err in
                    guard let self else { return }
                    guard granted else {
                        self.permissionError = err
                        self.statusCaption = "Mic permission required"
                        return
                    }
                    self.permissionError = nil
                    self.beginCommandCaptureSession(includePreRoll: false, initialTrailingText: "", noSpeechTimeout: self.launchListenTimeoutSeconds)
                }
            } else if voiceState == .idle {
                startWakeListeningWithPermissions()
            }

        case .background:
            isInBackground = true
            // Keep AVAudioSession + wake listener running in background so "Hey <Name>" works anywhere.
            if voiceState == .capturingCommand && !detectedSpeechInCapture && !isMidRunListening {
                finishCommandCapture(runCaptured: false)
            } else if voiceState == .idle {
                startWakeListeningWithPermissions()
            }

        case .inactive:
            break

        @unknown default:
            break
        }
    }

    // MARK: - Server Connection & URL

    func refreshConnection() async {
        let res = await api.ping(baseUrl: serverUrl)
        if let res, res.ok {
            isConnected = true
            macOnline = res.macAgentConnected
            if !res.assistantName.isEmpty && res.assistantName != assistantName {
                assistantName = res.assistantName
            }
        } else {
            isConnected = false
            macOnline = false
        }
    }

    func updateServerUrl(_ newUrl: String) {
        let clean = NovaApiClient.normalizedBaseUrl(newUrl)
        guard !clean.isEmpty else { return }
        serverUrl = clean
        Task { await refreshConnection() }
    }

    // MARK: - User Actions: Orb Tap, Text Field, Kill Switch, Confirm/Cancel

    func handleOrbTap() {
        UIImpactFeedbackGenerator(style: .medium).impactOccurred()
        if voiceState == .capturingCommand {
            finishCommandCapture(runCaptured: true)
            return
        }
        if voiceState == .speaking {
            speaker.stop()
            voiceState = .idle
            startCommandCapture(fromWakeWord: false)
            return
        }
        if voiceState == .running || voiceState == .transcribing {
            killCommand()
            return
        }
        startCommandCapture(fromWakeWord: false)
    }

    func pauseCaptureForTyping() {
        if voiceState == .capturingCommand && !detectedSpeechInCapture {
            finishCommandCapture(runCaptured: false)
        }
    }

    func submitTextInput() {
        let trimmed = textInput.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        textInput = ""
        UIImpactFeedbackGenerator(style: .light).impactOccurred()
        sendGoal(trimmed, confirm: false, channel: "text")
    }

    func confirmPendingAction() {
        UIImpactFeedbackGenerator(style: .medium).impactOccurred()
        cancelLocalVoiceOnly()
        pendingStatus = nil
        sendGoal("yes", confirm: true, channel: lastConfirmChannel)
    }

    func cancelPendingAction() {
        UIImpactFeedbackGenerator(style: .light).impactOccurred()
        cancelLocalVoiceOnly()
        pendingStatus = nil
        sendGoal("cancel", confirm: false, channel: lastConfirmChannel)
    }

    /// Kill Switch: immediately aborts any in-flight command on iPhone AND Nova.Server.
    func killCommand() {
        UINotificationFeedbackGenerator().notificationOccurred(.warning)
        activeRunToken = UUID()
        activeTranscribeToken = UUID()
        activeAgentTask?.cancel()
        activeAgentTask = nil
        transcribeTask?.cancel()
        transcribeTask = nil
        isMidRunListening = false
        deferredResponse = nil
        autoListenAfterSpeech = false
        pendingStatus = nil
        runningGoalText = ""
        liveTranscript = ""
        speaker.stop()
        teardownAudioEngine()
        voiceState = .idle
        stopAnimationTimerIfIdle()
        statusCaption = "Cancelled"
        replyText = "Command cancelled."

        let base = serverUrl
        Task {
            await api.stopExecution(baseUrl: base)
        }

        // Smoothly re-arm background wake listening after a brief pause.
        Task { @MainActor in
            try? await Task.sleep(nanoseconds: 500_000_000)
            if self.voiceState == .idle {
                self.startWakeListeningWithPermissions()
            }
        }
    }

    private func cancelLocalVoiceOnly() {
        activeRunToken = UUID()
        activeTranscribeToken = UUID()
        activeAgentTask?.cancel()
        activeAgentTask = nil
        transcribeTask?.cancel()
        transcribeTask = nil
        isMidRunListening = false
        deferredResponse = nil
        autoListenAfterSpeech = false
        speaker.stop()
        teardownAudioEngine()
        voiceState = .idle
    }

    // MARK: - Send Goal to Nova.Server

    func sendGoal(_ text: String, confirm: Bool = false, channel: String) {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }

        if Self.isStopVoicePhrase(trimmed, assistantName: assistantName) &&
           (voiceState == .running || voiceState == .transcribing) {
            killCommand()
            return
        }
        guard voiceState != .running else { return }

        isMidRunListening = false
        deferredResponse = nil
        teardownAudioEngine()
        speaker.stop()

        let token = UUID()
        activeRunToken = token
        runningGoalText = trimmed
        liveTranscript = trimmed
        voiceState = .running
        statusCaption = "Working..."
        startAnimationTimer()
        startRunningInterruptListener()

        let base = serverUrl
        let sid = sessionId
        activeAgentTask = Task {
            do {
                let res = try await api.sendGoal(
                    baseUrl: base,
                    goal: trimmed,
                    sessionId: sid,
                    confirm: confirm,
                    inputChannel: channel
                )
                guard self.activeRunToken == token, !Task.isCancelled else { return }
                self.activeAgentTask = nil
                self.runningGoalText = ""
                self.isConnected = true

                if self.isMidRunListening {
                    self.deferredResponse = res
                    self.deferredChannel = channel
                    return
                }
                self.teardownAudioEngine()
                self.applyResponse(res, channel: channel)
            } catch {
                guard self.activeRunToken == token, !Task.isCancelled else { return }
                self.activeAgentTask = nil
                self.runningGoalText = ""
                if !self.isMidRunListening {
                    self.teardownAudioEngine()
                    self.isConnected = false
                    self.replyText = "Couldn't reach \(self.assistantName) at \(base). Check Wi-Fi or tap the status pill to update the URL."
                    self.statusCaption = "Server unreachable"
                    self.resumeWake()
                }
            }
        }
    }

    private func applyResponse(_ res: NovaAgentResponse, channel: String) {
        if let sid = res.sessionId, !sid.isEmpty { sessionId = sid }
        if let name = res.assistantName, !name.isEmpty, name != assistantName {
            assistantName = name
        }

        if res.status == "EmptyTranscript" {
            liveTranscript = ""
            resumeWake()
            return
        }

        let isPending = res.status == "NeedsConfirmation" || res.status == "NeedsArguments" || res.status == "NeedsClarification"
        let display = MobileSpeechPlayer.cleanForDisplay(isPending ? (res.prompt ?? res.message) : res.message)
        replyText = display
        liveTranscript = res.transcript ?? ""
        let preloadedMp3 = res.audioBase64.flatMap { Data(base64Encoded: $0) }

        if isPending {
            pendingStatus = res.status
            lastConfirmChannel = res.confirmMode
            statusCaption = res.status == "NeedsConfirmation" ? "Confirm to proceed" : "Reply needed"
            autoListenAfterSpeech = true
            speakReply(display, preloadedMp3: preloadedMp3)
        } else {
            pendingStatus = nil
            statusCaption = "Ready"
            if res.status != "Cancelled" && !display.isEmpty {
                autoListenAfterSpeech = false
                speakReply(display, preloadedMp3: preloadedMp3)
            } else {
                resumeWake()
            }
        }
    }

    private func speakReply(_ text: String, preloadedMp3: Data? = nil) {
        teardownAudioEngine()
        configureAudioSessionForVoice()
        voiceState = .speaking
        statusCaption = "Speaking..."
        startAnimationTimer()
        speaker.speak(text, baseUrl: serverUrl, preloadedMp3: preloadedMp3)
    }

    /// Sends raw captured WAV directly to Nova.Server (/voice/command) so the Mac handles
    /// Gemini transcription + agent execution in a single fast round-trip (zero on-device iPhone STT lag).
    private func sendVoiceAudio(_ wavData: Data, fallbackText: String) {
        guard voiceState != .running else { return }

        isMidRunListening = false
        deferredResponse = nil
        teardownAudioEngine()
        speaker.stop()

        let token = UUID()
        activeRunToken = token
        runningGoalText = fallbackText
        liveTranscript = fallbackText.isEmpty ? "Sent voice to Mac..." : fallbackText
        voiceState = .running
        statusCaption = "Working..."
        startAnimationTimer()
        startRunningInterruptListener()

        let base = serverUrl
        let sid = sessionId
        activeAgentTask = Task {
            do {
                let res = try await api.sendVoiceCommand(
                    baseUrl: base,
                    wavData: wavData,
                    sessionId: sid,
                    confirm: false,
                    fallbackText: fallbackText.isEmpty ? nil : fallbackText,
                    includeAudio: false
                )
                guard self.activeRunToken == token, !Task.isCancelled else { return }
                self.activeAgentTask = nil
                self.runningGoalText = ""
                self.isConnected = true

                if self.isMidRunListening {
                    self.deferredResponse = res
                    self.deferredChannel = "voice"
                    return
                }
                self.teardownAudioEngine()
                self.applyResponse(res, channel: "voice")
            } catch {
                guard self.activeRunToken == token, !Task.isCancelled else { return }
                self.activeAgentTask = nil
                self.runningGoalText = ""
                if !self.isMidRunListening {
                    self.teardownAudioEngine()
                    self.isConnected = false
                    self.replyText = "Couldn't reach \(self.assistantName) at \(base). Check Wi-Fi or tap the status pill to update the URL."
                    self.statusCaption = "Server unreachable"
                    self.resumeWake()
                }
            }
        }
    }

    private func resumeWake() {
        voiceState = .idle
        stopAnimationTimerIfIdle()
        startWakeListeningWithPermissions()
    }

    // MARK: - Permissions & iOS Audio Session (Foreground + Background)

    private func requestPermissions(completion: @escaping @MainActor (Bool, String?) -> Void) {
        AVAudioApplication.requestRecordPermission { micOk in
            guard micOk else {
                Task { @MainActor in
                    completion(false, "Microphone access is off. Enable it in iPhone Settings → Nova.")
                }
                return
            }
            SFSpeechRecognizer.requestAuthorization { auth in
                Task { @MainActor in
                    if auth == .authorized {
                        completion(true, nil)
                    } else {
                        completion(false, "Speech Recognition is off. Enable it in iPhone Settings → Nova.")
                    }
                }
            }
        }
    }

    @discardableResult
    private func configureAudioSessionForVoice() -> Bool {
        let session = AVAudioSession.sharedInstance()
        do {
            try session.setCategory(
                .playAndRecord,
                mode: .default,
                options: [.defaultToSpeaker, .allowBluetooth, .allowBluetoothA2DP, .mixWithOthers]
            )
            try session.setActive(true, options: [])
            return true
        } catch {
            return false
        }
    }

    private func installAudioSessionObservers() {
        interruptionObserver = NotificationCenter.default.addObserver(
            forName: AVAudioSession.interruptionNotification,
            object: nil,
            queue: .main
        ) { [weak self] note in
            let typeRaw = (note.userInfo?[AVAudioSessionInterruptionTypeKey] as? UInt) ?? 0
            let type = AVAudioSession.InterruptionType(rawValue: typeRaw)
            Task { @MainActor in
                guard let self else { return }
                if type == .began {
                    self.teardownAudioEngine()
                    if self.voiceState == .wakeListening || self.voiceState == .capturingCommand {
                        self.voiceState = .idle
                        self.statusCaption = "Audio paused"
                    }
                } else if type == .ended {
                    self.scheduleAudioRecovery(delayNs: 700_000_000)
                }
            }
        }

        routeChangeObserver = NotificationCenter.default.addObserver(
            forName: AVAudioSession.routeChangeNotification,
            object: nil,
            queue: .main
        ) { [weak self] note in
            let reasonRaw = (note.userInfo?[AVAudioSessionRouteChangeReasonKey] as? UInt) ?? 0
            let reason = AVAudioSession.RouteChangeReason(rawValue: reasonRaw)
            guard reason == .newDeviceAvailable || reason == .oldDeviceUnavailable else { return }
            Task { @MainActor in
                guard let self else { return }
                if self.voiceState == .wakeListening || (self.voiceState == .running && !self.isMidRunListening) {
                    self.teardownAudioEngine()
                    if self.voiceState == .wakeListening { self.voiceState = .idle }
                    self.scheduleAudioRecovery(delayNs: 800_000_000)
                }
            }
        }
    }

    private func scheduleAudioRecovery(delayNs: UInt64) {
        audioRecoveryTask?.cancel()
        audioRecoveryTask = Task { @MainActor in
            try? await Task.sleep(nanoseconds: delayNs)
            guard !Task.isCancelled else { return }
            if self.voiceState == .idle {
                self.wakeAudioRetries = 0
                self.startWakeListeningLoop()
            } else if self.voiceState == .running && !self.isMidRunListening {
                self.startRunningInterruptListener()
            }
        }
    }

    // MARK: - Wake Word Loop (Foreground & Background, strictly active set name)

    func startWakeListeningWithPermissions() {
        guard voiceState == .idle else { return }
        requestPermissions { [weak self] ok, err in
            guard let self else { return }
            guard ok else {
                self.permissionError = err
                self.statusCaption = "Mic permission required"
                return
            }
            self.permissionError = nil
            self.startWakeListeningLoop()
        }
    }

    private func startWakeListeningLoop() {
        guard voiceState == .idle || voiceState == .wakeListening else { return }
        if speechRecognizer == nil || speechRecognizer?.isAvailable == false {
            speechRecognizer = Self.pickBestRecognizer()
        }
        guard let recognizer = speechRecognizer, recognizer.isAvailable else {
            statusCaption = "Speech recognizer warming up..."
            scheduleAudioRecovery(delayNs: 1_800_000_000)
            return
        }

        teardownRecognitionTaskOnly()
        ensureAudioEngineRunning()
        guard audioEngine?.isRunning == true else {
            voiceState = .idle
            if wakeAudioRetries < 6 {
                wakeAudioRetries += 1
                statusCaption = "Reconnecting microphone..."
                scheduleAudioRecovery(delayNs: 1_200_000_000)
            } else {
                statusCaption = "Tap orb to speak"
            }
            return
        }

        wakeAudioRetries = 0
        wakeReceivedAnyResult = false
        voiceState = .wakeListening
        stopAnimationTimerIfIdle()
        let name = assistantName.isEmpty ? "Nova" : assistantName
        statusCaption = "Listening for \"\(name)\""

        let req = SFSpeechAudioBufferRecognitionRequest()
        req.shouldReportPartialResults = true
        req.taskHint = .unspecified
        req.contextualStrings = [name, "Hey \(name)", "Hi \(name)", "OK \(name)", "Okay \(name)"]
        if useOnDeviceForWake && recognizer.supportsOnDeviceRecognition {
            req.requiresOnDeviceRecognition = true
        }
        recognitionRequest = req
        buffer.setSpeechRequest(req)

        let token = UUID()
        activeWakeTaskToken = token
        recognitionTask = recognizer.recognitionTask(with: req) { [weak self] result, error in
            Task { @MainActor in
                guard let self, self.voiceState == .wakeListening, self.activeWakeTaskToken == token else { return }
                if let result {
                    self.wakeReceivedAnyResult = true
                    self.wakeFastErrors = 0
                    let best = result.bestTranscription.formattedString
                    if !best.isEmpty && Self.containsWakePhrase(best, assistantName: self.assistantName) {
                        let trailing = Self.extractAfterWakePhrase(best, assistantName: self.assistantName)
                        UIImpactFeedbackGenerator(style: .soft).impactOccurred()
                        self.beginCommandCaptureSession(
                            includePreRoll: true,
                            initialTrailingText: trailing,
                            noSpeechTimeout: self.launchListenTimeoutSeconds
                        )
                        return
                    }
                    if result.isFinal {
                        Task { @MainActor in
                            try? await Task.sleep(nanoseconds: 150_000_000)
                            if self.voiceState == .wakeListening && self.activeWakeTaskToken == token {
                                self.startWakeListeningLoop()
                            }
                        }
                    }
                } else if error != nil {
                    if self.useOnDeviceForWake && !self.wakeReceivedAnyResult {
                        self.wakeFastErrors += 1
                        if self.wakeFastErrors >= 2 {
                            self.useOnDeviceForWake = false
                        }
                    }
                    Task { @MainActor in
                        try? await Task.sleep(nanoseconds: 400_000_000)
                        if self.voiceState == .wakeListening && self.activeWakeTaskToken == token {
                            self.startWakeListeningLoop()
                        }
                    }
                }
            }
        }

        wakeRecycleTimer?.invalidate()
        wakeRecycleTimer = Timer.scheduledTimer(withTimeInterval: 45.0, repeats: false) { [weak self] _ in
            Task { @MainActor in
                guard let self, self.voiceState == .wakeListening, self.activeWakeTaskToken == token else { return }
                self.startWakeListeningLoop()
            }
        }
    }

    // MARK: - Mid-Run Voice Kill Switch ("stop" / "<Name> stop" / "<Name> ...")

    private func startRunningInterruptListener() {
        guard voiceState == .running, !isMidRunListening else { return }
        guard let recognizer = speechRecognizer, recognizer.isAvailable else { return }

        teardownRecognitionTaskOnly()
        ensureAudioEngineRunning()
        guard audioEngine?.isRunning == true else { return }

        let name = assistantName.isEmpty ? "Nova" : assistantName
        let req = SFSpeechAudioBufferRecognitionRequest()
        req.shouldReportPartialResults = true
        req.taskHint = .unspecified
        req.contextualStrings = [name, "Hey \(name)", "\(name) stop", "\(name) quit", "Stop", "Quit", "Cancel"]
        if useOnDeviceForWake && recognizer.supportsOnDeviceRecognition {
            req.requiresOnDeviceRecognition = true
        }
        recognitionRequest = req
        buffer.setSpeechRequest(req)

        let token = UUID()
        activeWakeTaskToken = token
        recognitionTask = recognizer.recognitionTask(with: req) { [weak self] result, error in
            Task { @MainActor in
                guard let self, self.voiceState == .running, !self.isMidRunListening, self.activeWakeTaskToken == token else { return }
                if let result {
                    for h in result.transcriptions.prefix(2) {
                        if Self.isStopVoicePhrase(h.formattedString, assistantName: self.assistantName) {
                            self.killCommand()
                            return
                        }
                    }
                    let top = result.bestTranscription.formattedString
                    if Self.containsWakePhrase(top, assistantName: self.assistantName) {
                        self.isMidRunListening = true
                        let trailing = Self.extractAfterWakePhrase(top, assistantName: self.assistantName)
                        self.beginCommandCaptureSession(includePreRoll: true, initialTrailingText: trailing, noSpeechTimeout: 6.0)
                        return
                    }
                    if result.isFinal {
                        Task { @MainActor in
                            try? await Task.sleep(nanoseconds: 150_000_000)
                            if self.voiceState == .running && !self.isMidRunListening && self.activeWakeTaskToken == token {
                                self.startRunningInterruptListener()
                            }
                        }
                    }
                } else if error != nil {
                    Task { @MainActor in
                        try? await Task.sleep(nanoseconds: 400_000_000)
                        if self.voiceState == .running && !self.isMidRunListening && self.activeWakeTaskToken == token {
                            self.startRunningInterruptListener()
                        }
                    }
                }
            }
        }
    }

    // MARK: - Command Capture + Gemini STT (with Instant Confirm Fast-Path)

    func startCommandCapture(fromWakeWord: Bool, noSpeechTimeout: TimeInterval? = nil) {
        let timeout = noSpeechTimeout ?? (pendingStatus != nil ? confirmationTimeoutSeconds : launchListenTimeoutSeconds)
        requestPermissions { [weak self] ok, err in
            guard let self else { return }
            guard ok else {
                self.permissionError = err
                self.statusCaption = "Mic permission required"
                return
            }
            self.permissionError = nil
            self.beginCommandCaptureSession(includePreRoll: fromWakeWord, initialTrailingText: "", noSpeechTimeout: timeout)
        }
    }

    private func beginCommandCaptureSession(includePreRoll: Bool, initialTrailingText: String, noSpeechTimeout: TimeInterval) {
        wakeRecycleTimer?.invalidate()
        teardownRecognitionTaskOnly()
        ensureAudioEngineRunning()
        guard audioEngine?.isRunning == true else {
            resumeWake()
            return
        }

        // Pure fast PCM audio capture (NO on-device iPhone transcription during capture!):
        // avoids 1-2s Apple Speech partial lag so VAD stops 0.55s after you finish speaking
        // and streams the trimmed WAV straight to your Mac in one shot.
        buffer.beginCapture(includePreRoll: includePreRoll)
        voiceState = .capturingCommand
        captureStartedAt = Date()
        lastSpeechActivityAt = Date()
        activeNoSpeechTimeout = noSpeechTimeout
        detectedSpeechInCapture = !initialTrailingText.isEmpty
        consecutiveSpeechTicks = 0
        lastPartialTranscript = initialTrailingText
        liveTranscript = initialTrailingText
        statusCaption = isMidRunListening
            ? "Say stop or a new command..."
            : (pendingStatus != nil ? "Say yes or no..." : "Listening...")
        startAnimationTimer()
    }

    private func checkCaptureSilence(rawRms: Float, noiseFloor: Float) {
        guard voiceState == .capturingCommand else { return }
        let now = Date()
        let elapsed = now.timeIntervalSince(captureStartedAt)
        let threshold = max(0.010, noiseFloor * 2.4)

        if elapsed > 0.15 && rawRms > threshold {
            consecutiveSpeechTicks += 1
            if consecutiveSpeechTicks >= 2 {
                detectedSpeechInCapture = true
                lastSpeechActivityAt = now
            }
        } else {
            consecutiveSpeechTicks = 0
        }

        let silentFor = now.timeIntervalSince(lastSpeechActivityAt)
        let cutoff = (pendingStatus == "NeedsConfirmation" || isMidRunListening)
            ? quickConfirmSilenceSeconds
            : silenceCutoffSeconds

        if elapsed >= maxCommandSeconds {
            finishCommandCapture(runCaptured: true)
        } else if detectedSpeechInCapture && silentFor >= cutoff {
            finishCommandCapture(runCaptured: true)
        } else if !detectedSpeechInCapture && elapsed >= activeNoSpeechTimeout {
            finishCommandCapture(runCaptured: false)
        }
    }

    func finishCommandCapture(runCaptured: Bool) {
        let trailingFallback = Self.stripWakePhrase(lastPartialTranscript, assistantName: assistantName)
        let wavData = buffer.finishCaptureWav()
        let wasMidRun = isMidRunListening
        teardownAudioEngine()

        guard runCaptured else {
            liveTranscript = ""
            if wasMidRun {
                resolveMidRunInterrupt("")
            } else {
                resumeWake()
            }
            return
        }

        guard let wav = wavData else {
            if wasMidRun {
                resolveMidRunInterrupt(trailingFallback)
            } else if !trailingFallback.isEmpty {
                sendGoal(trailingFallback, channel: "voice")
            } else {
                resumeWake()
            }
            return
        }

        if wasMidRun {
            // Mid-run interrupt needs the transcript first to decide stop vs continue vs switch command.
            let token = UUID()
            activeTranscribeToken = token
            voiceState = .transcribing
            statusCaption = "Listening..."
            startAnimationTimer()
            let base = serverUrl
            transcribeTask = Task {
                let serverText = await api.transcribeWav(baseUrl: base, wavData: wav)
                guard self.activeTranscribeToken == token, !Task.isCancelled else { return }
                let cleaned = Self.stripWakePhrase(serverText ?? trailingFallback, assistantName: self.assistantName)
                self.resolveMidRunInterrupt(cleaned)
            }
            return
        }

        // Standard command or confirmation -> send raw trimmed WAV directly to Mac in ONE single shot!
        sendVoiceAudio(wav, fallbackText: trailingFallback)
    }

    private func resolveMidRunInterrupt(_ raw: String) {
        isMidRunListening = false
        let cleaned = Self.stripWakePhrase(raw, assistantName: assistantName)
        if Self.isStopVoicePhrase(cleaned, assistantName: assistantName) {
            killCommand()
            return
        }
        if cleaned.isEmpty {
            if let done = deferredResponse {
                let ch = deferredChannel
                deferredResponse = nil
                applyResponse(done, channel: ch)
                return
            }
            if activeAgentTask != nil {
                voiceState = .running
                statusCaption = "Working..."
                startAnimationTimer()
                startRunningInterruptListener()
                return
            }
            resumeWake()
            return
        }

        // User spoke a new command mid-run -> stop previous run on server, then execute the new one.
        let base = serverUrl
        cancelLocalVoiceOnly()
        voiceState = .transcribing
        statusCaption = "Switching command..."
        let token = UUID()
        activeTranscribeToken = token
        transcribeTask = Task {
            await api.stopExecution(baseUrl: base)
            try? await Task.sleep(nanoseconds: 150_000_000)
            guard self.activeTranscribeToken == token, !Task.isCancelled else { return }
            self.voiceState = .idle
            self.sendGoal(cleaned, channel: "voice")
        }
    }

    // MARK: - Audio Engine & Animation Loop

    private func ensureAudioEngineRunning() {
        if let existing = audioEngine, existing.isRunning { return }
        teardownAudioEngine()
        guard configureAudioSessionForVoice() else { return }

        let engine = AVAudioEngine()
        let inputNode = engine.inputNode
        let format = inputNode.outputFormat(forBus: 0)
        guard format.sampleRate > 0 && format.channelCount > 0 else { return }

        let buf = buffer
        inputNode.installTap(onBus: 0, bufferSize: 1024, format: format) { pcm, _ in
            buf.append(buffer: pcm)
        }

        do {
            engine.prepare()
            try engine.start()
            audioEngine = engine
        } catch {
            teardownAudioEngine()
        }
    }

    private func teardownRecognitionTaskOnly() {
        activeWakeTaskToken = UUID()
        wakeRecycleTimer?.invalidate()
        wakeRecycleTimer = nil
        buffer.setSpeechRequest(nil)
        recognitionRequest?.endAudio()
        recognitionTask?.cancel()
        recognitionRequest = nil
        recognitionTask = nil
    }

    private func teardownAudioEngine() {
        teardownRecognitionTaskOnly()
        if let engine = audioEngine {
            engine.stop()
            engine.inputNode.removeTap(onBus: 0)
            audioEngine = nil
        }
        buffer.resetAll()
    }

    private func startAnimationTimer() {
        guard uiTimer == nil else { return }
        uiTimer = Timer.scheduledTimer(withTimeInterval: 0.05, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.tickUiAnimation() }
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
        wavePhase += 0.22
        if wavePhase > .pi * 200 { wavePhase = 0 }

        switch voiceState {
        case .capturingCommand:
            let m = buffer.audioMetrics()
            let above = max(0.0, Double(m.rawRms - m.noiseFloor * 1.1))
            let target = min(1.0, above * 26.0)
            audioLevel = target > audioLevel ? (audioLevel * 0.35 + target * 0.65) : (audioLevel * 0.78 + target * 0.22)
            checkCaptureSilence(rawRms: m.rawRms, noiseFloor: m.noiseFloor)

        case .transcribing, .running:
            audioLevel = 0.32 + 0.14 * sin(wavePhase * 0.75)

        case .speaking:
            if let live = speaker.currentPlaybackLevel {
                audioLevel = audioLevel * 0.35 + live * 0.65
            } else {
                audioLevel = 0.30 + 0.22 * abs(sin(wavePhase * 0.85))
            }

        case .idle, .wakeListening:
            stopAnimationTimerIfIdle()
        }
    }

    // MARK: - Strict Set-Name Wake & Stop Phrase Matching

    private static func activeWakeNamePattern(for assistantName: String) -> String {
        let active = assistantName.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let target = active.isEmpty ? "nova" : active
        return NSRegularExpression.escapedPattern(for: target)
    }

    static func containsWakePhrase(_ rawText: String, assistantName: String) -> Bool {
        let lower = rawText.lowercased()
        let name = activeWakeNamePattern(for: assistantName)
        let pattern = "(?:\\b(?:hey|hi|ok|okay|hello|yo)\\s+\(name)\\b|\\b\(name)\\b)"
        return lower.range(of: pattern, options: .regularExpression) != nil
    }

    static func extractAfterWakePhrase(_ raw: String, assistantName: String) -> String {
        let name = activeWakeNamePattern(for: assistantName)
        let pattern = "(?:^|\\b)(?:(?:hey|hi|ok|okay|hello|yo)\\s+)?\(name)\\b[\\s,.:;!\\-]*"
        guard let regex = try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive]) else {
            return raw.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        let ns = raw as NSString
        guard let last = regex.matches(in: raw, range: NSRange(location: 0, length: ns.length)).last else {
            return raw.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        let idx = last.range.location + last.range.length
        return idx <= ns.length ? ns.substring(from: idx).trimmingCharacters(in: .whitespacesAndNewlines) : ""
    }

    static func stripWakePhrase(_ raw: String, assistantName: String) -> String {
        let name = activeWakeNamePattern(for: assistantName)
        let pattern = "^(?:(?:hey|hi|ok|okay|hello|yo)\\s+)?\(name)(?:[\\s,.:;!\\-]+|$)"
        if let regex = try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive]) {
            return regex.stringByReplacingMatches(in: raw, range: NSRange(raw.startIndex..., in: raw), withTemplate: "")
                .trimmingCharacters(in: .whitespacesAndNewlines)
        }
        return raw.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    static func isStopVoicePhrase(_ raw: String, assistantName: String) -> Bool {
        let cleaned = raw.lowercased()
            .trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(.punctuationCharacters))
            .replacingOccurrences(of: #"\s+"#, with: " ", options: .regularExpression)
        guard !cleaned.isEmpty else { return false }
        let nameEsc = activeWakeNamePattern(for: assistantName)
        let targeted = "(?:\\b(?:(?:hey|hi|ok|okay)\\s+)?\(nameEsc)\\s+(?:stop|quit|abort|cancel)\\b|\\b(?:stop|quit|abort)\\s+\(nameEsc)\\b|\\bstop\\s+(?:executing|execution|running|command)\\b)"
        if cleaned.range(of: targeted, options: .regularExpression) != nil { return true }
        let words = cleaned.split(separator: " ")
        if words.count <= 3 {
            let standalone = #"^(?:please\s+)?(?:stop|quit|abort|cancel)(?:\s+(?:it|now|please|command))?$"#
            return cleaned.range(of: standalone, options: .regularExpression) != nil
        }
        return false
    }

    static func isQuickConfirmationReply(_ raw: String) -> Bool {
        let cleaned = raw.lowercased()
            .trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(.punctuationCharacters))
            .replacingOccurrences(of: #"\s+"#, with: " ", options: .regularExpression)
        let set: Set<String> = [
            "yes", "yeah", "yep", "yup", "sure", "ok", "okay", "confirm", "send it", "go ahead",
            "do it", "yes please", "call him", "call her", "yes call him", "yes call her",
            "haan", "ha", "han", "kar do", "haan kar do", "bhej do",
            "no", "nope", "nah", "cancel", "stop", "don't", "dont", "nahi", "mat bhejo"
        ]
        return set.contains(cleaned)
    }
}
