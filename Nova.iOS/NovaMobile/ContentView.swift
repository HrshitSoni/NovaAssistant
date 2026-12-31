import SwiftUI

struct ContentView: View {
    @ObservedObject var vm: NovaViewModel
    @FocusState private var isTextFocused: Bool
    @State private var showServerSheet = false
    @State private var draftServerUrl = ""

    var body: some View {
        ZStack {
            // Deep midnight obsidian gradient backdrop
            LinearGradient(
                colors: [
                    Color(red: 0.03, green: 0.04, blue: 0.09),
                    Color(red: 0.05, green: 0.07, blue: 0.16),
                    Color(red: 0.03, green: 0.04, blue: 0.08)
                ],
                startPoint: .topLeading,
                endPoint: .bottomTrailing
            )
            .ignoresSafeArea()

            // Ambient radial glow reactive to voice state
            RadialGradient(
                colors: [orbPrimaryColor.opacity(0.24 + vm.audioLevel * 0.22), Color.clear],
                center: .center,
                startRadius: 20,
                endRadius: 260
            )
            .offset(y: -40)
            .ignoresSafeArea()
            .animation(.easeInOut(duration: 0.35), value: vm.voiceState)

            VStack(spacing: 0) {
                topBar
                    .padding(.horizontal, 20)
                    .padding(.top, 10)

                Spacer(minLength: 16)

                // Centerpiece voice orb (tap anytime to talk immediately or finish capture)
                VStack(spacing: 20) {
                    Button(action: {
                        isTextFocused = false
                        vm.handleOrbTap()
                    }) {
                        AuroraOrbView(
                            state: vm.voiceState,
                            level: vm.audioLevel,
                            phase: vm.wavePhase
                        )
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel("Voice command orb")

                    VStack(spacing: 6) {
                        Text(vm.statusCaption)
                            .font(.system(size: 16, weight: .semibold, design: .rounded))
                            .foregroundColor(.white.opacity(0.92))

                        if let err = vm.permissionError {
                            Text(err)
                                .font(.caption)
                                .foregroundColor(.orange)
                                .multilineTextAlignment(.center)
                                .padding(.horizontal, 28)
                        } else if !vm.liveTranscript.isEmpty {
                            Text("“\(vm.liveTranscript)”")
                                .font(.system(size: 15, weight: .medium, design: .rounded))
                                .foregroundColor(.cyan.opacity(0.95))
                                .multilineTextAlignment(.center)
                                .lineLimit(3)
                                .padding(.horizontal, 28)
                        }
                    }
                }

                // Clean human reply card (only when Nova has spoken/replied)
                if !vm.replyText.isEmpty {
                    ScrollView {
                        Text(vm.replyText)
                            .font(.system(size: 15, weight: .regular, design: .rounded))
                            .foregroundColor(.white.opacity(0.90))
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    .frame(maxHeight: 150)
                    .padding(.horizontal, 18)
                    .padding(.vertical, 14)
                    .background(
                        RoundedRectangle(cornerRadius: 20, style: .continuous)
                            .fill(Color.white.opacity(0.06))
                            .overlay(
                                RoundedRectangle(cornerRadius: 20, style: .continuous)
                                    .stroke(Color.white.opacity(0.12), lineWidth: 1)
                            )
                    )
                    .padding(.horizontal, 20)
                    .padding(.top, 22)
                }

                // Contextual one-time confirmation bar (appears only when Nova asks Yes/No)
                if vm.pendingStatus == "NeedsConfirmation" {
                    HStack(spacing: 12) {
                        Button(action: { vm.confirmPendingAction() }) {
                            Label("Yes, Proceed", systemImage: "checkmark.circle.fill")
                                .font(.system(size: 15, weight: .semibold, design: .rounded))
                                .frame(maxWidth: .infinity)
                                .padding(.vertical, 12)
                                .background(
                                    RoundedRectangle(cornerRadius: 14, style: .continuous)
                                        .fill(Color.green.opacity(0.85))
                                )
                                .foregroundColor(.white)
                        }
                        Button(action: { vm.cancelPendingAction() }) {
                            Label("Cancel", systemImage: "xmark.circle.fill")
                                .font(.system(size: 15, weight: .semibold, design: .rounded))
                                .frame(maxWidth: .infinity)
                                .padding(.vertical, 12)
                                .background(
                                    RoundedRectangle(cornerRadius: 14, style: .continuous)
                                        .fill(Color.white.opacity(0.12))
                                )
                                .foregroundColor(.white)
                        }
                    }
                    .padding(.horizontal, 20)
                    .padding(.top, 14)
                }

                Spacer(minLength: 16)

                // Dedicated Kill Switch button (always reachable, vivid crimson when active)
                killSwitchButton
                    .padding(.horizontal, 20)
                    .padding(.bottom, 12)

                // Clean Text Field bar
                textInputBar
                    .padding(.horizontal, 16)
                    .padding(.bottom, 14)
            }
        }
        .preferredColorScheme(.dark)
        .onChange(of: isTextFocused) { _, focused in
            if focused {
                vm.pauseCaptureForTyping()
            }
        }
        .sheet(isPresented: $showServerSheet) {
            serverUrlSheet
        }
    }

    private var orbPrimaryColor: Color {
        switch vm.voiceState {
        case .capturingCommand: return Color(red: 0.16, green: 0.88, blue: 0.96)
        case .transcribing, .running: return Color(red: 0.98, green: 0.52, blue: 0.25)
        case .speaking: return Color(red: 0.20, green: 0.90, blue: 0.62)
        case .wakeListening: return Color(red: 0.42, green: 0.54, blue: 1.0)
        case .idle: return Color.gray
        }
    }

    private var topBar: some View {
        HStack {
            HStack(spacing: 8) {
                Circle()
                    .fill(vm.voiceState == .wakeListening || vm.voiceState == .capturingCommand ? Color.orange : Color.white.opacity(0.3))
                    .frame(width: 8, height: 8)
                Text(vm.assistantName)
                    .font(.system(size: 20, weight: .bold, design: .rounded))
                    .foregroundColor(.white)
            }

            Spacer()

            Button(action: {
                draftServerUrl = vm.serverUrl
                showServerSheet = true
            }) {
                HStack(spacing: 6) {
                    Circle()
                        .fill(vm.isConnected ? (vm.macOnline ? Color.green : Color.yellow) : Color.red)
                        .frame(width: 7, height: 7)
                    Text(vm.isConnected ? (vm.macOnline ? "Connected" : "Mac Offline") : "Server URL")
                        .font(.system(size: 12, weight: .medium, design: .rounded))
                        .foregroundColor(.white.opacity(0.85))
                }
                .padding(.horizontal, 12)
                .padding(.vertical, 6)
                .background(
                    Capsule()
                        .fill(Color.white.opacity(0.08))
                        .overlay(Capsule().stroke(Color.white.opacity(0.14), lineWidth: 1))
                )
            }
            .buttonStyle(.plain)
        }
    }

    private var killSwitchButton: some View {
        let active = vm.isBusy || vm.pendingStatus != nil
        return Button(action: {
            isTextFocused = false
            vm.killCommand()
        }) {
            HStack(spacing: 10) {
                Image(systemName: "stop.circle.fill")
                    .font(.system(size: 20, weight: .bold))
                Text(active ? "KILL SWITCH — CANCEL COMMAND" : "Kill Switch")
                    .font(.system(size: 14, weight: .bold, design: .rounded))
                    .tracking(0.4)
            }
            .frame(maxWidth: .infinity)
            .padding(.vertical, 14)
            .background(
                RoundedRectangle(cornerRadius: 16, style: .continuous)
                    .fill(
                        active
                            ? LinearGradient(
                                colors: [Color(red: 0.90, green: 0.16, blue: 0.22), Color(red: 0.72, green: 0.08, blue: 0.16)],
                                startPoint: .leading,
                                endPoint: .trailing
                            )
                            : LinearGradient(
                                colors: [Color.red.opacity(0.20), Color.red.opacity(0.14)],
                                startPoint: .leading,
                                endPoint: .trailing
                            )
                    )
                    .overlay(
                        RoundedRectangle(cornerRadius: 16, style: .continuous)
                            .stroke(active ? Color.red.opacity(0.95) : Color.red.opacity(0.35), lineWidth: 1.2)
                    )
            )
            .foregroundColor(active ? .white : Color.red.opacity(0.9))
            .shadow(color: active ? Color.red.opacity(0.45) : .clear, radius: 14, y: 4)
        }
        .buttonStyle(.plain)
        .animation(.easeInOut(duration: 0.2), value: active)
    }

    private var textInputBar: some View {
        HStack(spacing: 10) {
            TextField("Ask \(vm.assistantName)...", text: $vm.textInput)
                .font(.system(size: 16, design: .rounded))
                .foregroundColor(.white)
                .submitLabel(.send)
                .focused($isTextFocused)
                .onSubmit {
                    isTextFocused = false
                    vm.submitTextInput()
                }
                .padding(.leading, 16)
                .padding(.vertical, 12)

            Button(action: {
                isTextFocused = false
                vm.submitTextInput()
            }) {
                Image(systemName: "arrow.up.circle.fill")
                    .font(.system(size: 32))
                    .foregroundStyle(
                        vm.textInput.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                            ? Color.white.opacity(0.22)
                            : Color.cyan
                    )
            }
            .disabled(vm.textInput.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || vm.voiceState == .running)
            .padding(.trailing, 8)
        }
        .background(
            RoundedRectangle(cornerRadius: 24, style: .continuous)
                .fill(Color.white.opacity(0.08))
                .overlay(
                    RoundedRectangle(cornerRadius: 24, style: .continuous)
                        .stroke(isTextFocused ? Color.cyan.opacity(0.6) : Color.white.opacity(0.14), lineWidth: 1)
                )
        )
    }

    private var serverUrlSheet: some View {
        NavigationStack {
            VStack(alignment: .leading, spacing: 16) {
                Text("Point Nova to your Mac on local Wi-Fi now, or swap in your hosted HTTPS URL anytime later.")
                    .font(.subheadline)
                    .foregroundColor(.secondary)

                TextField("http://Harshits-MacBook-Air.local:5059", text: $draftServerUrl)
                    .textInputAutocapitalization(.never)
                    .autocorrectionDisabled()
                    .keyboardType(.URL)
                    .padding(12)
                    .background(RoundedRectangle(cornerRadius: 12).fill(Color.white.opacity(0.08)))

                HStack(spacing: 10) {
                    Button("Mac (.local)") { draftServerUrl = NovaViewModel.defaultLocalServerUrl }
                        .buttonStyle(.bordered)
                    Button("Mac LAN IP") { draftServerUrl = NovaViewModel.fallbackLanIpUrl }
                        .buttonStyle(.bordered)
                }
                .font(.caption)

                Button(action: {
                    vm.updateServerUrl(draftServerUrl)
                    showServerSheet = false
                }) {
                    Text("Save & Connect")
                        .font(.headline)
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 12)
                }
                .buttonStyle(.borderedProminent)
                .tint(.cyan)

                Spacer()
            }
            .padding(20)
            .navigationTitle("Server URL")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Done") { showServerSheet = false }
                }
            }
        }
        .presentationDetents([.medium])
        .preferredColorScheme(.dark)
    }
}

/// Sleek animated aurora voice orb with live reactive rings & waveform bars.
struct AuroraOrbView: View {
    let state: MobileVoiceState
    let level: Double
    let phase: Double

    private var colors: [Color] {
        switch state {
        case .capturingCommand:
            return [Color(red: 0.14, green: 0.90, blue: 0.96), Color(red: 0.34, green: 0.56, blue: 1.0), Color(red: 0.68, green: 0.40, blue: 1.0)]
        case .transcribing, .running:
            return [Color(red: 0.98, green: 0.60, blue: 0.24), Color(red: 0.92, green: 0.32, blue: 0.62), Color(red: 0.56, green: 0.36, blue: 0.98)]
        case .speaking:
            return [Color(red: 0.18, green: 0.92, blue: 0.64), Color(red: 0.18, green: 0.72, blue: 0.96), Color(red: 0.46, green: 0.52, blue: 1.0)]
        case .wakeListening:
            return [Color(red: 0.30, green: 0.52, blue: 0.98), Color(red: 0.52, green: 0.38, blue: 0.94), Color(red: 0.18, green: 0.76, blue: 0.92)]
        case .idle:
            return [Color.gray.opacity(0.6), Color.gray.opacity(0.35)]
        }
    }

    var body: some View {
        let pulseScale = 1.0 + CGFloat(level) * 0.18
        ZStack {
            // Outer breathing halo
            Circle()
                .stroke(
                    AngularGradient(colors: colors + [colors.first ?? .cyan], center: .center),
                    lineWidth: 2.5
                )
                .frame(width: 176, height: 176)
                .scaleEffect(1.0 + CGFloat(level) * 0.26)
                .opacity(state == .idle ? 0.25 : 0.65)
                .blur(radius: 1.5)

            // Soft luminous glow core
            Circle()
                .fill(
                    LinearGradient(colors: colors, startPoint: .topLeading, endPoint: .bottomTrailing)
                )
                .frame(width: 146, height: 146)
                .scaleEffect(pulseScale)
                .shadow(color: (colors.first ?? .cyan).opacity(0.55), radius: 28)

            // Inner glass disc + live voice bars or mic glyph
            Circle()
                .fill(Color.black.opacity(0.28))
                .frame(width: 122, height: 122)
                .overlay(
                    Circle().stroke(Color.white.opacity(0.24), lineWidth: 1)
                )

            if state == .capturingCommand || state == .speaking || state == .running || state == .transcribing {
                HStack(spacing: 5) {
                    ForEach(0..<7, id: \.self) { i in
                        let norm = Double(i) / 6.0
                        let arch = 1.0 - abs(norm - 0.5) * 1.4
                        let wave = 0.5 + 0.5 * sin(phase + Double(i) * 0.75)
                        let h = max(8.0, (12.0 + 44.0 * max(0.18, level)) * arch * (0.45 + 0.55 * wave))
                        Capsule()
                            .fill(Color.white)
                            .frame(width: 5, height: CGFloat(h))
                    }
                }
            } else {
                Image(systemName: state == .wakeListening ? "waveform" : "mic.fill")
                    .font(.system(size: 38, weight: .semibold))
                    .foregroundColor(.white)
            }
        }
        .animation(.interactiveSpring(response: 0.22, dampingFraction: 0.75), value: level)
    }
}
