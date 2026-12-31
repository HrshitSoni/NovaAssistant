# Nova iOS App (`NovaMobile`)

Minimal native SwiftUI iPhone remote for Nova:
- **Auto Voice on Launch & Background:** Immediately listens when you open the app, and stays listening hands-free for your active wake word (e.g. `"Nova"` / `"Hey Nova"`) even when the app is in the background (`UIBackgroundModes = audio`).
- **Kill Switch:** Tap **Kill Switch** (or say `"stop"` / `"Nova stop"`) anytime to cancel the active command on your Mac immediately.
- **Text Field:** Type commands anytime at the bottom bar.
- **Editable Server URL:** Tap the top-right status pill (`Connected` / `Server URL`) to point at your Mac on Wi-Fi (`http://Harshits-MacBook-Air.local:5059`) now, or swap in your hosted HTTPS URL later.

## Option 1 (Recommended — No Xcode Needed): Download `.ipa` from GitHub Releases
1. Push `Nova.iOS/` and `.github/workflows/ios-ipa.yml` to `main` on GitHub — GitHub Actions automatically builds `NovaMobile.ipa` in the cloud (~1–2 min).
2. Download `NovaMobile.ipa` from:
   - Release page: `https://github.com/HrshitSoni/NovaAssistant/releases/tag/ios-latest`
   - Direct link: `https://github.com/HrshitSoni/NovaAssistant/releases/download/ios-latest/NovaMobile.ipa`
3. Install onto your iPhone (free Apple ID, ~50 MB app on Mac):
   - **Sideloadly** (`https://sideloadly.io`) — plug in iPhone, drag `NovaMobile.ipa` into Sideloadly, enter your Apple ID, click **Start**.
   - **AltStore** (`https://altstore.io`) — installs via AltServer on your Mac and auto-refreshes over Wi-Fi every 7 days.
4. On your iPhone:
   - Go to **Settings → General → VPN & Device Management** → trust your Apple ID developer certificate.
   - *(iOS 16+)* Go to **Settings → Privacy & Security → Developer Mode** → turn ON.
5. Make sure Nova is running on your Mac (`nova up`), open **Nova** on your iPhone, and allow **Microphone**, **Speech Recognition**, and **Local Network**.

## Option 2: Direct via Xcode
Open `Nova.iOS/NovaMobile.xcodeproj` in Xcode → select your Apple ID under **Signing & Capabilities** → plug in iPhone → press **Cmd + R**.
