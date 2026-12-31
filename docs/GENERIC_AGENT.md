# Nova Generic Agent (Brain v2) — Reading Guide

This replaces the 6-stage regex pre-routing + fake-AX translation pipeline with **one clean, native tool-calling agent loop** while reusing all of Nova's existing macOS and browser execution "hands".

---

## Read These 4 Files (in order, ~15 minutes total)

1. **`Nova.Server/AI/ToolCalling.cs`** — The minimal OpenAI-compatible `ToolSpec`, `ToolCall`, `ChatTurn`, `ToolChatReply`, and `IToolChatModelProvider` types.
2. **`Nova.Server/AI/GenericAgent/GenericNovaAgent.cs`** — The **entire brain** (~250 lines):
   - Loads recent multi-turn conversation history (`SessionState.Turns`) and saved user memory (`IMemoryStore`).
   - Sends `messages` + `tools` to the model (`openai/gpt-oss-120b` on Groq).
   - Executes each requested tool call, compacts superseded DOM/AX snapshots so tokens stay bounded, enforces repeated-failure / confirmation guards, and stops when the model produces its final answer.
3. **`Nova.Server/AI/GenericAgent/GenericToolRegistry.cs`** — The 20 generic tools exposed to the model:
   - **Browser DOM (direct to `Nova.BrowserExtension` / CDP, zero fake-AX):** `web_navigate`, `web_inspect`, `web_click`, `web_type`, `web_select`, `web_read`, `web_scroll`, `web_tabs`.
   - **Native macOS apps (AX tree):** `mac_open_app`, `mac_inspect`, `mac_click`, `mac_type`, `mac_key`.
   - **Utilities, system & safety:** `web_search`, `math_eval`, `memory`, `run_capability` (dynamically exposes all canonical recipes in `Nova.Server/Knowledge/Recipes/*.json`), `vision_check` (ephemeral 6s storyboard, deleted immediately), `wait_for_update` (bounded reply/update watcher with hard 2-minute no-reply cap), `ask_user`.
4. **`Nova.Server/Execution/Runs/AgentRequestHandler.cs`** — Request entry point:
   - Zero-token fast paths (`MemoryHelpers` single-fact save/recall and exact `FastRoutes` like `calculate 15% of 240`, `set volume to 25`, `go back`) still run instantaneously with 0 LLM calls.
   - Everything else goes straight into `GenericNovaAgent.RunAsync(...)`.
   - Set `"Agent:Engine": "legacy"` (or env `Agent__Engine=legacy`) to compare against the old pipeline at any time.

---

## Request Flow

```
User prompt (CLI / HTTP /agent)
   │
   ├─ Pending confirmation / clarification? ──▶ SessionResolver resumes cleanly
   ├─ Pure single-fact memory or 0-token FastRoute? ──▶ Runs in <0.3s, 0 LLM calls
   └─ Everything else ──▶ GenericNovaAgent (1 native tool-calling loop)
                             ├─ Browser tasks ──▶ web_* ──▶ Nova.BrowserExtension (DOM + Shadow DOM)
                             ├─ Native Mac apps ──▶ mac_* ──▶ Nova.MacAgent (AX + input)
                             ├─ OS / drafts / workspace ──▶ run_capability ──▶ Canonical Recipes
                             ├─ Exact math / memory / search ──▶ local mechanisms
                             └─ Stuck / visual check ──▶ vision_check (6s ephemeral storyboard)
```

## Non-Negotiable Safety Invariants (Preserved)

- **Grounded IDs only:** `web_click`, `web_type`, `web_select`, and `mac_click` reject any `[id]` not present in the latest live snapshot.
- **Irreversible confirmation gate:** Consequential controls (`Send`, `Submit`, `Buy`, `Delete`, `Call`, etc.) and irreversible recipes (`contacts.call`) pause with `NeedsConfirmation` unless the user explicitly confirmed (`-y`).
- **Drafts never send:** `draft.email`, `draft.message`, and `draft.reply` only compose/copy drafts.
- **Privacy:** Internal `vision_check` storyboards are capped at 6s (<= 10s) and deleted immediately in `finally`.
- **Zero hardcoded websites or apps** anywhere in the agent or tool registry.
