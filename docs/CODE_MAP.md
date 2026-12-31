# Nova — one command, end to end

The goal of this document: after reading it and the files it points to, you can draw
this diagram from memory and answer the questions at the bottom.

Trace used: `POST /agent` with `{"goal": "call papa ji", "deviceId": "<machine name>"}`.

Total C#: ~11,400 lines. The path below is ~12 methods. **Ignore the rest for now.**

```
phone / curl
   │  POST /agent { goal, deviceId }
   ▼
Program.cs                       exposes the endpoint, converts result to JSON
   ▼
NovaAgent.RunWithResultAsync     creates run state, catches termination, builds result
   ▼
NovaAgent.ExecuteAsync           ONE plan call, resolve app, build subgoals, start loop
   ▼
NovaAgent.RunLoopAsync           repeat: observe → plan one action → execute → verify
   │
   ├─► PlannerPrompt.Build       shrink the AX tree into a ~6.7k-char prompt
   ├─► IChatModelProvider        Gemini (OpenAI-compatible), returns ONE JSON action
   ├─► ActionGate                is this action allowed against the live screen?
   ├─► IDeviceCommandGateway     send command over SignalR, wait ≤25 s
   │        ▼
   │   Nova.MacAgent            receives "ReceiveCommand"
   │        ▼
   │   CommandHandler           switch on command type
   │        ▼
   │   Swift helper             /usr/bin/swift, reads or drives the AX tree
   │        ▼
   │   "CommandResult"          back over SignalR
   │        ▼
   │   CommandResultWaiter      completes the pending Task on the server
   │
   └─► SubgoalVerifier          done only if a FRESH observation shows the outcome
```

---

## Step 1 — the door

**`Nova.Server/Program.cs`**

- `:213` `MapPost("/agent", ...)` — the only endpoint that matters.
- `:223` calls `agent.RunWithResultAsync(request, ct)`.
- `:244` maps `Success` / `NeedsClarification` / `NeedsConfirmation` / `OutcomeUnconfirmed`
  to HTTP 200, everything else to 400. That's the entire API contract.
- `:95` fail-fast if no model is configured. No local fallback exists.

Read time: 20 minutes. Ignore `/command` and `/applications` — leftovers.

## Step 2 — the run's lifetime

**`Nova.Server/AI/Agent/NovaAgent.cs:98` `RunWithResultAsync`**

Three things only:

1. Create `AgentExecutionState` (the ledger: subgoals, actions tried, observations).
2. Call `ExecuteAsync`. Any failure is thrown as `AgentTerminatedException`, which
   carries a *reason* (`StepLimitReached`, `OutcomeUnconfirmed`, …) instead of a bare error.
3. `BuildResult` — the JSON you saw in the response.

This is the pattern to copy anywhere: **failure is a typed value, not an exception you log.**

## Step 3 — the one expensive call

**`NovaAgent.cs:144` `ExecuteAsync`**

```
:151  gateway.EnsureOnline(deviceId)          // MacAgent connected?
:155  ParseIntentWithRetryAsync(goal)         // THE planning call, 1 model request
:157  GroundInputsInGoal(...)                 // keep user's words, don't let the model rename them
:163  web routing (skip for "call papa ji")
:185  ResolveApplicationAsync(...)            // "Phone" -> installed .app + bundle id
:212  FindCachedCapabilityAsync(...)          // has a recipe been learned for this?
:215  build subgoals (up to 8)                // each subgoal gets its own verification
:241  EnsureApplicationActiveAsync(...)       // bring it to the front
:245  RunLoopAsync(...)
```

The single most important idea here: **the model plans once, then the loop plans one
action at a time.** You are not asking for a 10-step plan and trusting it.

## Step 4 — the loop

**`NovaAgent.cs:430` `RunLoopAsync`** — the heart of the whole system.

Per iteration:

1. `:434` step budget. `MaxSteps` default 12, hard cap 30. Over budget → terminate.
2. `:441` special case: a subgoal that is just "open app" is proven by a foreground
   check plus a real window, not by `activate` returning success.
3. `:511` `PlannerPrompt.Build(...)` — the current AX tree, the ledger of what already
   failed, the goal. Budget is `(2800 - 400) * 2.8 ≈ 6,720` chars.
4. `:515` `_model.GetResponseAsync(...)` — one JSON action out.
5. `:518` parse. Two unparseable replies in a row → terminate. No infinite retry.
6. `:549` `ProcessActionAsync(...)` — gate it, execute it, verify it.

Everything you found confusing about Nova lives in the *inputs* to step 3: how the tree
is chosen (`ObservationProjector.cs:310`), what the prompt says (`PlannerPrompt.cs:363`),
and why an action is refused (`ActionGate.cs:333`).

## Step 5 — gate, execute, verify

**`NovaAgent.cs:553` `ProcessActionAsync`**

- `:558` `TryExpandRef` — the model may answer `"el_12"`; this turns that into a real
  selector copied from the observation. The model never invents a selector.
- `_gate.Evaluate(...)` — `ActionGate` refuses: duplicate actions, presses on elements
  that vanished, dial/send/delete when nothing on screen names the user's entity,
  a second attempt at an action that already succeeded.
- `:725` `ExecuteActionAsync` — writes an `ActionRecord` to the ledger *before* sending.
  That ordering is what makes duplicate suppression possible.
- `:1466` `SendAsync` → `IDeviceCommandGateway.SendAsync`.

**`Nova.Server/AI/Agent/Engine/IDeviceCommandGateway.cs:47`**

The only bridge to the Mac. `:64` — every command gets a 25 s timeout. A dead MacAgent
must not hang an HTTP request forever. `:68` registers a pending `Task` keyed by
`command.Id`, then sends over SignalR.

## Step 6 — the other process

**`Nova.MacAgent/Program.cs`**

- `:67` `connection.On<NovaCommand>("ReceiveCommand", ...)` → `CommandHandler.HandleAsync`.
- `:71` sends `CommandResult` back. That's it. The MacAgent has no intelligence.

**`Nova.MacAgent/Commands/CommandHandler.cs`**

- `~:53` one `switch` on `command.Type`. That's the whole command surface.
- `:111` `computer.press_accessibility` → `MacAccessibilityActionInvoker` → the Swift file.
- `:103` `computer.inspect_accessibility` → `MacAccessibilityInspector` → `accessibility_inspector.swift`.

**`Nova.MacAgent/Computer/Accessibility/MacAccessibilityInspector.cs`**

- `:35` spawns `/usr/bin/swift accessibility_inspector.swift app=... maxDepth=... maxElements=...`
- 15 s timeout, JSON on stdout, deserialized into `MacAccessibilityElement`.

**`Nova.MacAgent/Computer/Accessibility/Native/*.swift`** — three files:
read the tree, press an element, set a value. No logic beyond AX calls.

## Step 7 — the answer travelling back

- `CommandResult` hits **`Nova.Server/Hubs/NovaHub.cs:46`** → `_resultWaiter.Complete(result)`.
- The `Task` created at `IDeviceCommandGateway.cs:68` completes.
- `RunLoopAsync` continues with the result, then calls `ObserveAsync` (`NovaAgent.cs:910`).
- **`SubgoalVerifier.cs:172`** decides if the subgoal is actually done. If not, loop again.

Rule to remember: **a successful command is not a completed task.** `press` returning
`true` proves the click landed, not that the call started.

---

## Reading order (do it in this order, not file order)

| # | File | Why | Time |
|---|---|---|---|
| 1 | `Nova.Server/Program.cs` | the contract | 20 min |
| 2 | `NovaAgent.cs:98-245` | the run's shape | 45 min |
| 3 | `NovaAgent.cs:430-553` | the loop | 45 min |
| 4 | `IDeviceCommandGateway.cs` | the boundary | 15 min |
| 5 | `Nova.MacAgent/Program.cs` | the other side | 15 min |
| 6 | `CommandHandler.cs:53-130` + one handler | the switch | 30 min |
| 7 | `MacAccessibilityInspector.cs` + one Swift file | how the tree is read | 30 min |
| 8 | `NovaAgent.cs:553-725` | gate + ledger | 60 min |
| 9 | `ActionGate.cs` | why actions get refused | 45 min |
| 10 | `PlannerPrompt.cs` + `ObservationProjector.cs` | what the model actually sees | 60 min |

~6 hours total, and you'd know the system better than most people who work on agents.

## Delete-list candidates (after you understand them)

Not now. But once the trace is clear, these are the things that exist only because of
abandoned directions — each one is a file you can remove instead of read:

- `/command` endpoint + `CommandOrchestrator` (duplicates the gateway)
- `/applications` endpoint unless the agent needs it
- `TryStoredCapabilityAsync` + `SaveLearnedCapabilityAsync` (recipes — keep the idea, the
  current code is the least-tested part)
- multi-destination web plan special cases in `RunLoopAsync`
- `MacScreenInspector` / screenshot path, if tier 5 inspection is enough

## Questions that prove you understand it

Answer these without opening a file. If you can't, re-read that step.

1. Which HTTP endpoint starts a run, and what makes it return 400 vs 200?
2. How many model calls does a normal 10-action run make? (Answer: 1 plan + 1 per action.)
3. What happens if the model returns garbage twice in a row?
4. Why is the action recorded in the ledger *before* it is sent to the Mac?
5. What stops a dead MacAgent from hanging the request forever?
6. Where is the decision "this subgoal is done" made, and what does it look at?
7. The model says `"press el_12"`. What turns that into a real UI element?
8. Why can a command succeed and the task still fail?
