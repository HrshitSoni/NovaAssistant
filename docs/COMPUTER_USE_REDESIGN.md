# NovaAssistant computer-use reliability redesign

Status: implemented. The deterministic-double tests still run in CI, and the main paths
have since been verified on a real Mac. This document is kept as the design history for
the accessibility fallback (`/agent` when no recipe matches).

## 1. Root cause (with source references)

References are to the checkout **before** this change (`NovaAgent.cs` as originally uploaded).
Both reported terminations were reproduced against the original code with a fake device that returns scripted
results and a scripted planner that repeats itself (what a 2B model at temperature 0.1 does when its prompt does not change):

| Reported error | Reproduced result (original code) |
|---|---|
| "repeated an already-successful action even after one recovery turn" | device presses = 1, inspections = **2**, planner calls = 3 |
| "repeated a previously failed action/selector following its recovery turn" | device presses = 1, inspections = 3, planner calls = 3 |

**A. Success-repeat: the "recovery turn" carried no new evidence.** `NovaAgent.cs:373-391` blocks the
duplicate, writes a text note into `previousResult`/`lastFailure`, and `continue`s. It never re-inspects
(contrast the failure branch, which calls `InspectApplicationAsync` at line 456). The planner is asked again with the same
tree plus one sentence, repeats itself, and line 377-381 throws. The comment above it says "and a fresh observation"; the code does not do that.
The guard also compares only against `successfulActions[^1]` (A,B,A,B alternation is invisible) and uses raw
`ToString()` of argument values (`ActionSignature`, line ~1435), so casing, argument order, or a different selector field defeats it.

**B. Failure-repeat: recovery was prose, not evidence.** Lines 436-456 refresh the tree but the only thing telling the planner
what to do differently is a 240-character string. Nothing is offered to choose instead, and nothing forces a different proposal.
A small model deterministically re-proposes the same selector; the third identical proposal throws (line 441-446).

**C. What the planner can see is truncated before relevance ranking.** The inspector is a depth-first walk
(`accessibility_inspector.swift`) and the server asks for 80 elements (`NovaAgent.cs:707`). The prompt then picks 18 of those 80
(`Take(18)`, line 1753). An element that is later than position 80 in traversal order can never be selected, however relevant.
(This is a mechanism established by reading the code; whether it is what hid the call control in your WhatsApp run cannot be
established without a real-device log.)

**D. Successful presses can be reported as failures (MacAgent).** `accessibility_press.swift` prints one JSON object for each matching
element whose `AXPress` fails (line 135) and keeps walking, then prints a second object for a later match that succeeds.
`CommandHandler.cs:649` did `JsonDocument.Parse(output)` on that two-line output, which throws, so a press that finally worked was
reported `Success=false`. The agent then "recovered" from a failure that had already caused a click.

**E. Other boundary defects found by reading** (all fixed, see section 3): the value setter did not forward `titleEquals`
(key list in `MacAccessibilityValueSetter.cs`, around line 50) and the Swift script did not implement it, so an exact-title selector was widened to "first settable element of
this role"; the Swift inspector hard-capped `maxElements` at 250 (`accessibility_inspector.swift:71`) although the C# callers clamp to 5000 and recipes ask for 2000;
the stored-capability path only handled `Success=false`, so an exception aborted the whole run, and recipe steps were never added to the duplicate history;
a subgoal such as "Open the first email" matched the "open <app>" pattern and aborted the run because "first email" is not an installed app.

## 2. Design

```
RunWithResultAsync
  parse intent (2 attempts) ──► ground inputs in the user's words ──► resolve app from registry
  BeginSubgoal(i): resolve/activate app, fresh observation, baseline
  loop:
    observe (fresh, app-scoped; escalate budget only if truncated and target absent)
    ├ launch subgoal ─► VerifyLaunch (foreground + real AXWindow)
    ├ URL subgoal    ─► grounded actions / verification (existing helpers), never re-submit
    └ planner turn   ─► PlannerPrompt (relevance-selected, budgeted) ─► PlannerResponseParser
         expand ref → selector from the observation ─► ActionValidator ─► ActionGate
              Execute ─► device ─► DeviceResultClassifier ─► ledger ─► observe
              Blocked/NotGrounded ─► feedback + FRESH observation + recovery budget
              Ambiguous ─► stop with candidates (NeedsClarification)
         subtask_done ─► SubgoalVerifier on a fresh observation (bounded read-only waits)
```

Files (all under `Nova.Server/AI/Agent/Engine/` unless noted):

* `AgentExecutionState.cs` – explicit state: goal, subgoals, target app, latest observation + generation + timestamp, last proposed/executed action,
  action ledger (canonical signature, target key, outcome, failure reason, pre/post fingerprint), recovery counts, termination reason.
  `ActionOutcome` (did the command work?) is separate from `SubgoalStatus` (is the user-level outcome proven?).
* `ActionCanonicalizer.cs` – canonical signatures (type family, role, set of selector texts regardless of which field held them, diacritic/case/whitespace folded,
  default and irrelevant arguments dropped, key aliases, `edit(replace)` ≡ `set`). Also the generic side-effect classifier (whole-word verbs such as call, send, submit, pay, delete; Enter key).
* `AccessibilityMatcher.cs`, `TextNormalizer.cs` – selector resolution that mirrors the Swift helpers (role equality, `titleEquals`, whole-word `titleContains`,
  diacritic-insensitive substring, enabled + action). Result: Unique / DuplicateIdentical / Ambiguous / Absent / NotActionable.
* `ObservationIndex.cs` – ids, hierarchy (derived from pre-order + depth), fingerprints, new/changed-since diff.
* `ObservationProjector.cs`, `PlannerPrompt.cs` – relevance-based projection over the **whole** tree under a character budget derived from the 4096-token window
  (not raised). Exact matches of user-provided values are always kept; menu-bar noise is demoted; identical copies are collapsed (`x3`). The planner selects by `ref` id, so it cannot invent a selector.
* `ActionGate.cs` – the single policy point (section 2.1). `SubgoalVerifier.cs` – completion (section 2.2).
* `DeviceResultClassifier.cs` – last JSON line is the verdict; classifies NotFound (provably no effect) vs OS-rejected / timeout (effect unknown).
* `IDeviceCommandGateway.cs`, `IAccessibilityObservationStore.cs`, `AgentOptions.cs` – seams and limits; production wiring is unchanged (the public `NovaAgent` constructor is the same, DI needs no edits).

### 2.1 Gate rules
1. Selector absent / disabled / lacks the action → **not sent**; feedback + fresh observation. Ambiguous → never guessed: ask (`NeedsClarification`, with candidates).
2. Names are compared by whole words through `NameMatcher` (`exact` / `variant` / `mention`), after stripping invisible bidi marks and folding case and diacritics. When the planner's choice is a **longer spelling** of a user-provided name ("Alice Smith" for "Alice", "Papa Ji, Outgoing phone, …" for "Papa Ji") and a **plainer** label for that name is listed, the plainer one is used (or the user is asked when several are equally plain, e.g. "Alice Smith" vs "Alice Jones"). A label that merely **mentions** the name ("Start voice call with Mamma") is a different control and is never swapped for the bare-name element.
3. Previously **failed** target: blocked. It is allowed again only if the failure provably had no effect (not found) **and** the refreshed tree now resolves the selector to different elements, at most twice per signature.
   OS-rejected/timeout failures of side-effecting actions are never retried (the OS may have acted).
4. Previously **succeeded**: side-effecting actions are never repeated in the subgoal. Navigation (arrows, scroll) may repeat only if the UI changed. Other actions are "needed again" only if the first run changed the UI and the UI has since returned to its earlier state.
   A blocked repeat is followed by a fresh observation (delayed transitions get a short wait); nothing is re-sent.
5. Recovery budget per subgoal (4) and per run (10), plus a step limit. When spent: `RecoveryExhausted`, or `OutcomeUnconfirmed` if a side-effecting action had already been sent.

### 2.2 Completion rules
A subgoal completes only from a **fresh** observation (newer than the last action) in which: every user-provided value is visible; and either typed text is visible in a text-entry control, or the planner cited ids of elements that are **new or changed** since the subgoal began.
Launch needs the app in the foreground and a real `AXWindow`. URL navigation keeps the existing title/address verification and never re-submits.
A side-effecting action that is never confirmed ends as `OutcomeUnconfirmed` ("sent once, not repeated"), not as success.

## 3. Changes outside the agent

| File | Change | Why |
|---|---|---|
| `Nova.MacAgent/Computer/Accessibility/AccessibilityResultInterpreter.cs` (new), `Commands/CommandHandler.cs` | last JSON line decides success | defect D |
| `MacAccessibilityValueSetter.cs`, `Native/accessibility_set_value.swift` | forward and honour `titleEquals` | defect E |
| `Native/accessibility_inspector.swift` | cap 250 → 5000 (still bounded by the existing 15 s process timeout) | defect E |
| `Nova.Server/Execution/CapabilityExecutor.cs`, `CapabilityExecutionResult.cs` | report `CompletedSteps` | partial recipe execution must be visible |
| `Nova.Server/Knowledge/Applications/AccessibilityObservationStore.cs` | implements `IAccessibilityObservationStore` | seam |
| `Nova.Server/Program.cs` | `/agent` returns structured result (`status`, `candidates`, `subgoals`, `actions`, `warnings`) | observability |
| both csproj | `InternalsVisibleTo Nova.Tests` | tests |

### 3.1 Model configuration

The configured model is cloud-hosted (Groq, `openai/gpt-oss-120b` on the OpenAI-compatible
endpoint `https://api.groq.com/openai/v1`) and configured in
`Nova.Server/appsettings.json` (`Model:BaseUrl`, `Model:ChatCompletionsPath`, `Model:Model`,
`Model:MaxTokens`, `Model:ReasoningEffort`, `Model:JsonMode`, `Agent:PlannerContextTokens`).
A Gemini endpoint/model can be used by changing the same values. Environment variables
(`Model__BaseUrl`, …) still override the file, and the key comes from `Model__ApiKey`, then
`NOVA_API_KEY`, then the host's key (`GEMINI_API_KEY` for a Google host, otherwise `GROQ_API_KEY`).
The provider drops or renames a field the host rejects with HTTP 400 (`max_completion_tokens`,
`temperature`, `response_format`, `reasoning_effort`) and retries, so the same code works with
Groq, Gemini, or another OpenAI-compatible host.
There is **no local fallback**: a server started without model configuration (or without a
cloud key) prints a clear `FATAL` message and exits non-zero instead of silently calling the
old llama.cpp endpoint on `127.0.0.1:8080`.

Compound requests are routed per subgoal: the whole-request router still refuses a partial
match, but each planned non-navigation subgoal is offered to the capability layer on its own. A
matched recipe replaces the accessibility loop for that subgoal only; everything else falls back
to live discovery. URL steps keep the deterministic in-app navigation (and its evidence) instead
of delegating to a recipe that would open the default browser. A subgoal that opens a web page is
complete only when a window/tab title or page URL actually changed; text in the address bar is
input, never proof.

Not changed: `MacAccessibilityInspector.cs`, `MacAccessibilityActionInvoker.cs`, `AccessibilityElement/Observation`.
The press helper's "first match wins" behaviour was traced but left alone; ambiguity is detected server-side from the observation (see limits).

## 4. Behaviour changes you should know about
* `computer.click` / `double_click` are no longer accepted from the planner: the observation exposes no coordinates, so any coordinate would be fabricated.
* A confirmation that claims nothing usable is listed is checked against the observation once: if actionable elements are listed, the planner is corrected and told their ids instead of the run stopping on a false premise.
* Observation depth is 12 levels, not 8: controls inside a content pane (the Phone contact pane's Call button is at depth 10) were cut off, so a contact could be opened but never called.
* A commit press (Call, Send, Delete…) is blocked when nothing on screen names the entity the user gave: the window may still show the previous run's item, and the press would act on the wrong one.
* A text field is never flagged "blocked" by its own press, and the prompt names the focused field at the top level: after focusing the search field the planner used to believe it could not type there and scrolled instead.
* The planner now selects elements by `{"ref": id}`; explicit selectors are still accepted but must resolve in the latest observation.
* A persisted snapshot is no longer reused for decisions (the old 3-second reuse could pre-date activation); one extra inspection per run.
* Base observation budget is 120 elements (was 80); it escalates to 250 once, only when truncated and a user-provided value is not visible.
* `RunAsync` still throws on non-completion (`AgentRunFailedException`, an `InvalidOperationException`); the `/agent` endpoint now uses `RunWithResultAsync`.
* Existing consequential-control confirmation (delete/send/pay/…) is unchanged; it now returns `NeedsConfirmation` instead of throwing.
* Recipe success is evidence-backed: a recipe needs a recipe-level or step-level postcondition to be reported as `verified`. Without one it runs but returns `CompletedUnverified`; recipes whose outcome the Mac cannot expose set `"unverifiable": true`.
* Steps can declare `"idempotent": false` (create a note, send a notification, dial, compose, press). The repair loop never retries such a step, because a failed command may already have applied.
* URL/open checks need a changed window/tab title or page URL; text in the address bar is never accepted as proof.
* AppleScript recipe values are escaped for quotes, backslashes and control characters, and `number` parameters are validated before substitution.
* A missing model configuration or missing cloud key now exits non-zero, so a supervisor cannot mistake a failed start for a running server.
* A successful recipe run records its trace and asks `RecipeLearningService` to promote a draft after two stable traces; draft recipes stay invisible to the router until a human promotes them.
* Learned single-app accessibility actions and declarative recipes share one store: `Knowledge/Recipes/*.json`. A learned action carries `origin.kind: "app-capability"` and the same steps, and its final accessibility query becomes an `ax_query_match` postcondition. It is a draft, so compound tasks see it only after promotion; `FindCapabilityAsync` continues to read it directly for single-app reuse. Legacy `Knowledge/Applications/*.json` files are imported once at startup.

## 5. Tests

`Nova.Tests` (xunit; run with `dotnet test Nova.Tests`). 192 tests, all driven by a fake device (stateful UI, injectable press failures,
delayed transitions, a stateful tab model), a scripted local model that records every prompt, and in-memory registry/stores. No WhatsApp account, contact, or call is involved.

Coverage: repeated failed action recovery; repeated successful action blocking; canonical signatures; selector change after refresh; bounded retries and safe termination;
subgoal completion verification (click ≠ done, evidence must be new, fabricated ids ignored, launch needs a window, typed text verified from the field);
name matching (`NameMatcher`: bidi marks, case, diacritics, CJK, word boundaries, variant vs mention);
exact recipient names (5 names incl. diacritics/CJK, invented input dropped); ambiguous targets (never guessed, exact match wins, a call button is not replaced by the bare name); stale capability fallback
(fail, throw, partial side effect); malformed model output (prose, truncated, trailing commas, think blocks, unsupported/ungrounded actions, 3 in a row, unusable plan);
multiple subgoals across apps; website navigation with tab preservation and no re-submission; prompt stays inside the context budget; Mac boundary semantics;
recipe verification status, non-idempotent retry refusal, AppleScript escaping and number validation, page-loaded proof, unified learned-action/recipe storage, draft promotion, legacy import, and Groq configuration/key agreement.

## 6. Verification actually performed

* `dotnet build Nova.Server/Nova.Server.csproj`: 0 warnings, 0 errors.
* `dotnet test Nova.Tests/Nova.Tests.csproj`: 192/192 passing. The only warning is the
  pre-existing `NU1903` advisory for `Microsoft.AspNetCore.SignalR.Common` 10.0.11.
* Swift edits were reviewed by eye; no Swift toolchain was run.
* The two reported failures were reproduced on the original code (section 1) with the same fakes.
* Swift edits (2 files, 3 lines) were reviewed by eye only; there is no Swift toolchain here.

## 7. What still needs a real macOS integration test
1. The two Swift edits compile and behave (`accessibility_set_value.swift`, `accessibility_inspector.swift`), including a large `maxElements` staying under the 15 s timeout on a heavy app.
2. A real chat app: that the planner's `ref` selection works against the live tree, that duplicate hidden controls are handled (the device still acts on the first match), and that verification finds new elements after a call/send.
3. Whether 120/250 elements and the 25 s/15 s timeouts fit your machine. Compare `Planner prompt: N chars` log lines with real token counts from llama.cpp.
4. `AXPress` semantics on non-pressable rows (Catalyst/Electron lists). The observation has no frames, so there is no coordinate fallback.
5. Accessibility permission edge cases and multi-window apps.

## 8. Known limits and follow-ups
* Verification is deliberately strict: a call/send whose result never appears in the tree ends `OutcomeUnconfirmed`. That is correct but may be noisy for apps with poor accessibility.
* Server-side ambiguity detection works on the observation; a duplicate beyond the budget is still invisible. A device-side `requireUnique` option in `accessibility_press.swift` is the right follow-up (not done: it cannot be tested here).
* The side-effect verb list is a heuristic in one place (`ActionCanonicalizer`); extend it rather than adding app-specific rules.
* `LocalQwenProvider` sends `max_tokens = 5000` against a 4096 context. Not changed (no demonstrated failure), but planner replies need only a few hundred tokens; capping it would reduce latency.
* `MacInputController.cs` in this checkout is older than `MacInputController.cs.backup-ax-depth-20261018-015700` (it lacks key-chord support the backup has). Untouched; check whether that was intended.
* The repo contains many `*.bak*`/`*.backup*` files; backups of files changed here are in `.nova-backups/`.
