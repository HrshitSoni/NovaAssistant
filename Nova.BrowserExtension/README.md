# Nova Web Bridge (Browser Extension)

Connects Brave, Chrome, Edge, Arc, or Vivaldi directly to `Nova.MacAgent` (`ws://127.0.0.1:5065/ws`) for generic DOM inspection and interaction — no `--remote-debugging-port` flag or browser restart required.

## Install once (3 steps)

1. Open `brave://extensions` (or `chrome://extensions`).
2. Turn on **Developer mode** (top right).
3. Click **Load unpacked** and select this `Nova.BrowserExtension` folder.

When `Nova.MacAgent` is running, the extension badge turns green (`ON`) and `./scripts/nova doctor` reports `Web DOM: allowed`.
