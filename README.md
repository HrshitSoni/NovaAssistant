# NovaAssistant

Personal macOS + iOS AI assistant powered by a local .NET 10 server (`Nova.Server`), native macOS automation agent (`Nova.MacAgent`), browser DOM bridge (`Nova.BrowserExtension`), native macOS menu-bar voice app (`Nova.MenuBar`), and native iPhone remote (`Nova.iOS`).

---

## 📱 Nova iOS App (iPhone)

Control Nova from your iPhone over local Wi-Fi (or your own hosted server URL later):
- **Auto Voice on Launch & Background** — starts listening automatically on open and stays listening hands-free for your wake word (`Nova` / `Hey Nova` or your custom name) even in the background.
- **Kill Switch** — cancel any active command immediately (button or voice `"stop"` / `"Nova stop"`).
- **Text Field** — type commands anytime.
- **Editable Server URL** — tap the top-right status pill to switch between your Mac local URL and a hosted HTTPS URL anytime.

### Download `NovaMobile.ipa`
- **Direct IPA Download:** [Download NovaMobile.ipa (Latest)](https://github.com/HrshitSoni/NovaAssistant/releases/download/ios-latest/NovaMobile.ipa)
- **GitHub Releases Page:** [View `ios-latest` Release](https://github.com/HrshitSoni/NovaAssistant/releases/tag/ios-latest)
- **Cloud Build Status:** [GitHub Actions — Build Nova iOS IPA](https://github.com/HrshitSoni/NovaAssistant/actions/workflows/ios-ipa.yml)

*(Built automatically in the cloud via [`.github/workflows/ios-ipa.yml`](.github/workflows/ios-ipa.yml) whenever `Nova.iOS/` is updated — no Xcode needed on your Mac.)*

### How to Install on Your iPhone (Free Apple ID)

#### Option 1 — Sideloadly (Fastest, ~1 minute)
1. Download **[NovaMobile.ipa](https://github.com/HrshitSoni/NovaAssistant/releases/download/ios-latest/NovaMobile.ipa)** to your Mac.
2. Install **[Sideloadly](https://sideloadly.io)** (~50 MB) and open it.
3. Connect your iPhone via USB and tap **Trust** on your iPhone.
4. Drag **`NovaMobile.ipa`** into Sideloadly, enter your Apple ID, and click **Start**.

#### Option 2 — AltStore (Auto-refreshes over Wi-Fi)
1. Install **[AltServer](https://altstore.io)** on your Mac and install **AltStore** on your iPhone.
2. Download **[NovaMobile.ipa](https://github.com/HrshitSoni/NovaAssistant/releases/download/ios-latest/NovaMobile.ipa)** on your iPhone and open it in **AltStore**.
3. AltStore installs Nova and refreshes the free 7-day certificate automatically whenever your iPhone and Mac share Wi-Fi.

#### First-Time iPhone Setup
1. On your iPhone, go to **Settings → General → VPN & Device Management** → tap your Apple ID → **Trust**.
2. Go to **Settings → Privacy & Security → Developer Mode** → toggle **ON** (restarts once if not enabled yet).
3. On your Mac, start Nova (`nova up`) while connected to the same Wi-Fi network.
4. Open **Nova** on your iPhone and tap **Allow** for **Microphone**, **Speech Recognition**, and **Local Network**.
5. If the top-right status pill doesn't show **Connected** right away, tap it and pick **Mac LAN IP** or paste the LAN URL printed by `nova up`.

---

## 💻 Quick Start on macOS

### Prerequisites
- macOS (Apple Silicon) + .NET 10 SDK
- `GEMINI_API_KEY` (or `GROQ_API_KEY`) exported in `~/.zshrc`
- Local neural TTS venv (one-time):
  ```zsh
  uv venv .local/tts-venv && uv pip install --python .local/tts-venv/bin/python edge-tts
  ```

### One-Command Launch (Server + MacAgent + Menu-Bar App)
```zsh
./scripts/nova-up
```
*(Or `nova up` if `scripts/nova` is on your `PATH`; run `./scripts/nova-up stop` or `nova down` to stop all 3.)*

---

## Repository Layout
- `Nova.Server/` — ASP.NET Core AI agent loop, Gemini/Groq providers, voice STT/TTS, memory, session & one-time confirmation engine
- `Nova.MacAgent/` — Native macOS Accessibility, input, screen recording, Bluetooth, and WebSocket bridge agent
- `Nova.BrowserExtension/` — Chromium/Brave DOM inspection & web control extension
- `Nova.MenuBar/` — Native macOS SwiftUI menu-bar voice assistant
- `Nova.iOS/` — Native iOS SwiftUI remote app (`NovaMobile.xcodeproj`)
- `Nova.Core/` — Shared contracts and models
- `Nova.Tests/` — Unit test suite (`dotnet test`)
- `scripts/` — `nova`, `nova-up`, `nova-menubar` CLI & launchers
