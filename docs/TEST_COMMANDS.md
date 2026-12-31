# Test commands

Run the server and the Mac agent, then one command at a time:

```
cd ~/Assistant/NovaAssistant
export GROQ_API_KEY="<your Groq API key>"   # free tier: https://console.groq.com/keys
dotnet run --project Nova.Server --launch-profile http     # terminal 1, must print:
#   Model endpoint: https://api.groq.com/openai/v1 / openai/gpt-oss-120b
dotnet run --project Nova.MacAgent                         # terminal 2, only needed for ax.*
```

The server also accepts `NOVA_API_KEY` or `Model__ApiKey`. If the key is only in `~/.zshrc`,
start the server from a shell that has sourced it. A missing/wrong key exits non-zero after a
clear `FATAL` line; Nova never falls back to a local model.

In a third terminal (after `source ~/.zshrc`):

```
nova "<command>"
```

What to look at in the output: `path` (recipe vs agent), `recipe` (the capability it
picked), `verified` (the outcome was checked in the world), `status`
(`Completed`, `CompletedUnverified`, `NeedsConfirmation`, …), and `steps` (the per-step trace
with mechanism, evidence and timing).

## Group A — works with no permissions

| Command | Expected recipe | Mechanism |
|---|---|---|
| `nova "copy hello from nova to the clipboard"` | `clipboard.copy` | applescript |
| `nova "send a notification saying nova is alive"` | `system.notification` | applescript |
| `nova "open github.com"` | `url.open` | url |
| `nova "search the web for cheap flights to goa"` | `web.search` | url |
| `nova "what is the capital of France"` | `web.answer` | search (headless) |
| `nova "open Safari"` | `app.open` | cli |
| `nova "compose an email to test@example.com"` | `mail.compose` | url |

Verify the clipboard with `pbpaste`. Verify the notification visually.

## Group A2 — Bluetooth (needs MacAgent connected)

Nova talks to IOBluetooth directly; `blueutil` is not required. Device names are matched
by their words, so `"JBL essential flip 3 SE"` finds the paired `"JBL Flip Essential 3 SE"`.
The postcondition asks macOS for the live connection state, so it is not trusted from the
connect call itself.

| Command | Expected recipe | Check |
|---|---|---|
| `nova "turn on bluetooth"` | `bluetooth.on` | controller power is on |
| `nova "connect to JBL essential flip 3 SE"` | `bluetooth.connect` | device reports connected |
| `nova "open bluetooth and connect to JBL essential flip 3 SE"` | `bluetooth.connect` | one recipe handles both outcomes |
| `nova "disconnect from JBL Flip"` | `bluetooth.disconnect`* | device reports disconnected |

\* `bluetooth.disconnect` uses the same matching and verification; it is reversible because
the device can be connected again.

If the result says Bluetooth access is denied, allow the app running Nova in
**System Settings → Privacy & Security → Bluetooth**, then run again.

## Group B — needs a one-time macOS permission

First run shows a system prompt. Approve it, then run again.

| Command | Expected recipe | Permission |
|---|---|---|
| `nova "add a reminder to test nova tomorrow"` | `reminders.add` | Automation → Reminders |
| `nova "create a note called nova test"` | `notes.create` | Automation → Notes |
| `nova "play or pause music"` | `music.toggle` | Automation → Music |
| `nova "take a screenshot"` | `screenshot` | Screen Recording |

If a command times out instead of prompting, the prompt may be behind another window.

## Group C — irreversible, gated

| Command | Expected result |
|---|---|
| `nova "call papa ji"` | `status: NeedsConfirmation`, **no call placed** |
| `nova "call papa ji" -y` | actually dials through FaceTime |

`risk: irreversible` is declared in the recipe, so the gate is in the runner, not in the
model's judgement.

## Group D — accessibility (needs MacAgent connected)

| Command | Expected recipe | Note |
|---|---|---|
| `nova "press the Format button in Notes"` | `ui.press` | needs Notes open; the button's label lives in `AXDescription` |
| `nova "press the Done button in Notes"` | `ui.press` | only works when a Done button is actually on screen |

`ui.press` matches the name against `AXTitle`, `AXDescription` and `AXValue`, so it works
whether an app exposes a button's label in the title or the description.

`/devices` must list your Mac first. If it says `no device`, restart Nova.MacAgent.

## Group E — no capability, falls back to the planner

| Command | Expected |
|---|---|
| `nova "play chess for me"` | `path: agent`, the old AX planner runs |
| `nova "submit codeforces problem 2000A"` | `path: agent`; each subgoal is retried against the recipes first, then live AX |

These are the interesting failures: they show the boundary. `path: agent` means the
whole-request router found nothing, not that the command is broken: inside the agent, each
non-navigation subgoal is offered to the recipes again, while URL steps use the deterministic
in-app navigation. A web step counts as done only after a window/tab title or page URL changes;
address-bar text is not accepted.

## Reading a failure

`steps[]` is the trace. Each entry has:

- `mechanism` — what ran
- `ok` — whether the mechanism reported success
- `evidence` — what it observed (the thing a postcondition checks)
- `error` — why it stopped

A `Failed` status with an empty `steps` array means it failed before executing anything,
which is the correct behaviour for a missing argument or an unconfirmed irreversible action.

## Self-repair

When a recipe step fails, Nova tries to find the correct execution method and then runs it:

- For an `ax` press that missed, it inspects the live accessibility tree and proposes every
  element that actually carries the user's label, in preference order: enabled and pressable
  first, then the role the recipe asked for. That is why a disabled toolbar button no longer
  hides an enabled menu bar item with the same label.
- It tries up to **3 corrected methods** for the failed step. Each method gets up to **3
  execution retries** before Nova moves to the next one.
- A retry resumes from the failed step. Steps that already succeeded are never replayed, and
  the bindings they produced are kept, so the run continues from the last good stage instead
  of starting over.
- Irreversible recipes are never repaired automatically.
- If no method works, Nova reports the failed step and stops.

The `/agent` response shows `repaired: true` and a `repair` summary such as:

```
label 'Format' is on AXMenuBarItem in Title; retrying with titleContains and role AXMenuBarItem
```

## Permissions

Recipes declare the macOS permission a step needs:

- `automation` + `target` (bundle id) — AppleScript / osascript
- `screen-recording` — screenshot / screencapture

Nova checks the state before running (via the Swift helper), asks macOS for the prompt when the
state is undecided, and fails fast with the exact Settings pane when it is denied.

Note: macOS will not re-prompt after a denial — the user has to enable it in
System Settings → Privacy & Security → Automation / Screen Recording.

## Diagnostics and Run Ledger

Check server, MacAgent, port agreement, model key, recipes, and TCC permissions without triggering prompts:

```
./scripts/nova doctor
curl -s http://localhost:5059/doctor
```

Inspect recent runs and their structured `diagnosis`:

```
./scripts/nova runs
./scripts/nova runs <runId>
curl -s http://localhost:5059/runs
curl -s http://localhost:5059/runs/<runId>
```

## Compound recipe plans

A compound request whose clauses all map to known recipes runs as `path: plan` without entering the AX planner:

```
./scripts/nova "turn on bluetooth and copy hello from nova to the clipboard"
```

## Generic `web.*` DOM layer (Extension or CDP) with automatic AX fallback

1. **Recommended (zero CLI flags):** Load `Nova.BrowserExtension` once in `brave://extensions` or `chrome://extensions` (Developer mode → Load unpacked). It connects automatically to `Nova.MacAgent` at `ws://127.0.0.1:5065/ws` and works in your normal logged-in tabs.
2. **Alternative (CDP):** Launch Brave/Chrome with `--remote-debugging-port=9222`.
3. **Fallback:** If neither is connected, Nova automatically falls back to 3-tier AX + clear-before-type + grounded click.

Check status with `./scripts/nova doctor`.

## Sessions, Personal Memory, and Recipe Promotion

- **Conversational resume:** Every `/agent` reply returns a `sessionId`. Pass `-s <sessionId>` to answer confirmations (`"yes"` / `"no"`), missing arguments, or clarifications in the same session:
  ```
  ./scripts/nova "call Mamma" -s s1
  ./scripts/nova "yes" -s s1
  ```
- **Personal memory:** Save facts/aliases via natural language (`./scripts/nova "remember that mom is Mamma"`) or `GET/POST/DELETE /memory` (`./scripts/nova memory`).
- **Recipe review & promotion (P3):**
  ```
  ./scripts/nova recipes
  curl -s http://localhost:5059/recipes/<id>
  curl -s -X POST http://localhost:5059/recipes/<id>/promote
  curl -s -X POST http://localhost:5059/recipes/<id>/reject
  ```

