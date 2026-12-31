# Read order

The goal: understand Nova's primary path (recipe first) and where the accessibility
fallback lives, without reading the whole repo in file-name order.

Run the tests once before you start:

```
dotnet test Nova.Tests/Nova.Tests.csproj
```

---

## 30-minute pass (if you are short on time)

Read only these, in this order:

1. `docs/CODE_MAP.md` — the one-command diagram.
2. `Nova.Server/Program.cs` — DI at line ~45, `/agent` at line ~289.
3. `Nova.Server/Execution/Recipes/CapabilityService.cs` — route → gate → run → repair → trace.
4. `Nova.Server/Execution/Recipes/RecipeModel.cs` — the schema.
5. `Nova.Server/Execution/Recipes/RecipeRunner.cs` — the step loop and resume.
6. `Nova.Server/Execution/Recipes/Mechanisms.cs` — the six execution mechanisms.
7. `Nova.Server/Knowledge/Recipes/ui.press.json` — a recipe with a live selector.
8. `Nova.MacAgent/Commands/CommandHandler.cs` — how a command reaches the Mac.
9. `Nova.MacAgent/Computer/Accessibility/Native/accessibility_press.swift` — the AX press.
10. `Nova.Tests/CapabilityServiceTests.cs` + `Nova.Tests/RecipeRunnerTests.cs` — behaviour pinned as tests.

---

## Full read order

### Part 1 — Orientation (docs)

| # | File | What to look for |
|---|---|---|
| 1 | `docs/CODE_MAP.md` | The end-to-end path; ignore the old AX details on the first pass. |
| 2 | `docs/RECIPE_FORMAT.md` | Why a step is `(mechanism, op, args)` and how slots work. |
| 3 | `docs/TEST_COMMANDS.md` | How to run and what each command proves. |

### Part 2 — The primary path (server)

| # | File | What to look for |
|---|---|---|
| 4 | `Nova.Server/Program.cs` | DI lines ~45–153; `/agent` lines ~289–379. Note the recipe-first branch and the fallback branch. |
| 5 | `Nova.Server/Execution/Recipes/CapabilityService.cs` | `ExecuteAsync` (line 114): route, missing args, irreversible gate. `RunWithRepairAsync` (line 172): 3 repair methods × 3 execution retries, resume from the failed step. |
| 6 | `Nova.Server/Execution/Routing/CapabilityRouter.cs` | `RouteAsync` (line 38): one model call, exact id fast path, unknown-id rejection, draft exclusion. |
| 7 | `Nova.Server/Execution/Recipes/RecipeModel.cs` | `RecipeDefinition`, `RecipeStep`, `RecipeBindings`, `RiskLevels`, `OnFailActions`. |
| 8 | `Nova.Server/Execution/Recipes/RecipeResult.cs` | `StepResult`, `StepOutcome`, `RecipeRunResult` (including the bindings snapshot used by resume). |
| 9 | `Nova.Server/Execution/Recipes/RecipeRunner.cs` | `RunAsync` (31), `ResumeAsync` (42), `RunCoreAsync` (56): defaults, preconditions, permission gate, agent step, sub-recipe, failure handling. |
| 10 | `Nova.Server/Execution/Recipes/RecipeChecks.cs` | How postconditions are evaluated. |
| 11 | `Nova.Server/Execution/Recipes/Mechanisms.cs` | `IMechanism`, `MechanismRegistry`, `url`, `cli`, `applescript`, `shortcut`, `ax`, `device`. |

Also read `Nova.Server/AI/Agent/Engine/IDeviceCommandGateway.cs` — the interface the `ax`
mechanism uses to send a command to the connected Mac.

### Part 3 — Reliability

| # | File | What to look for |
|---|---|---|
| 12 | `Nova.Server/Execution/Recipes/RecipeRepair.cs` | Candidate discovery: enabled + pressable first, requested role as tie-breaker. This is what fixed the Format case. |
| 13 | `Nova.Server/Execution/Recipes/Permissions.cs` | `IPermissionService`, `MacPermissionService`, allowed cache, prompt/deny handling. |
| 14 | `Nova.Server/Execution/Recipes/Native/permission_check.swift` | The real macOS APIs: Automation, Screen Recording, Accessibility. |
| 15 | `Nova.Server/Execution/Recipes/RecipePersistence.cs` | `FileRecipeStore`, `FileTraceStore`, `RecipePromoter`, `RecipeLearningService`. |

### Part 4 — Recipes as data

Read these in increasing complexity; each one teaches one mechanism:

| # | Recipe | Mechanism |
|---|---|---|
| 16 | `Nova.Server/Knowledge/Recipes/url.open.json` | `url` |
| 17 | `Nova.Server/Knowledge/Recipes/app.open.json` | `url` / `cli` |
| 18 | `Nova.Server/Knowledge/Recipes/system.notification.json` | `applescript` |
| 19 | `Nova.Server/Knowledge/Recipes/clipboard.copy.json` | `cli` |
| 20 | `Nova.Server/Knowledge/Recipes/web.search.json` | `url` |
| 21 | `Nova.Server/Knowledge/Recipes/system.volume.json` | `cli` / `applescript` |
| 22 | `Nova.Server/Knowledge/Recipes/screenshot.json` | `cli` + permission |
| 23 | `Nova.Server/Knowledge/Recipes/music.toggle.json` | `applescript` + permission |
| 24 | `Nova.Server/Knowledge/Recipes/notes.create.json` | `applescript` + permission |
| 25 | `Nova.Server/Knowledge/Recipes/reminders.add.json` | `applescript` + permission |
| 26 | `Nova.Server/Knowledge/Recipes/mail.compose.json` | `url` |
| 27 | `Nova.Server/Knowledge/Recipes/contacts.call.json` | irreversible + `confirm` |
| 28 | `Nova.Server/Knowledge/Recipes/ui.press.json` | `ax` + dynamic selector + repair |
| 29 | `Nova.Server/Knowledge/Recipes/bluetooth.connect.json` | `device` + live `bluetooth_connected` postcheck |

### Part 5 — The Mac side

| # | File | What to look for |
|---|---|---|
| 29 | `Nova.MacAgent/Program.cs` | SignalR connect, infinite reconnect, heartbeat re-register. |
| 30 | `Nova.MacAgent/Commands/CommandHandler.cs` | `HandleAsync` (49), `PressAccessibility` (547), `InspectAccessibility` (652). |
| 31 | `Nova.MacAgent/Computer/Accessibility/MacAccessibilityActionInvoker.cs` | `PressAsync` and argument building. |
| 32 | `Nova.MacAgent/Computer/Accessibility/Native/accessibility_press.swift` | The actual AX traversal, selector rules, press. |
| 33 | `Nova.MacAgent/Computer/Accessibility/MacAccessibilityInspector.cs` | Tree inspection. |
| 34 | `Nova.MacAgent/Computer/Accessibility/Native/accessibility_inspector.swift` | What one observation contains. |
| 35 | `Nova.MacAgent/Computer/Accessibility/MacAccessibilityValueSetter.cs` + `set_value.swift` | Setting text values. |
| 36 | `Nova.MacAgent/Tools/MacScreenshot.cs`, `MacAppLauncher.cs`, `MacUrlLauncher.cs` | The non-AX tools. |
| 37 | `Nova.MacAgent/Computer/Bluetooth/MacBluetoothController.cs` + `Native/bluetooth_control.swift` | Paired-device matching, IOBluetooth connect/disconnect, power state. |
| 37 | `Nova.MacAgent/Computer/MacInputController.cs`, `MacApplicationController.cs`, `MacScreenInspector.cs` | Typing, foreground app, screenshot observation. |
| 38 | `Nova.Core/Commands/NovaCommand.cs`, `NovaCommandResult.cs`, `Nova.Core/Computer/AccessibilityElement.cs` | The shared DTOs both sides use. |

### Part 6 — The fallback (optional; read only if you care about unmatched goals)

`/agent` uses this path only when no recipe matches.

| # | File | What to look for |
|---|---|---|
| 39 | `Nova.Server/AI/Agent/NovaAgent.cs` | Start at `RunWithResultAsync` (98), then the action loop. Skip the long helper methods on the first pass. |
| 40 | `Nova.Server/AI/Agent/Engine/PlannerPrompt.cs` | What the planner sees and must return. |
| 41 | `Nova.Server/AI/Agent/Engine/ObservationIndex.cs`, `ObservationProjector.cs` | Turning an AX tree into a compact observation. |
| 42 | `Nova.Server/AI/Agent/Engine/ActionGate.cs`, `ActionCanonicalizer.cs`, `NameMatcher.cs`, `TextNormalizer.cs`, `AccessibilityMatcher.cs` | Safety, dedupe, matching. |
| 43 | `Nova.Server/AI/Agent/Engine/AgentExecutionState.cs`, `SubgoalVerifier.cs`, `NavigationEvidence.cs`, `DeviceResultClassifier.cs`, `AgentOptions.cs` | State, verification, page-open proof (title/URL, never address-bar text), result classification, limits. |
| 44 | `Nova.Server/Execution/CapabilityExecutor.cs`, `ICapabilityExecutor.cs`, `CapabilityExecutionResult.cs` | Executing cached capabilities in the fallback. |
| 45 | `Nova.Server/Knowledge/Applications/*.cs` | Application knowledge, legacy capability definitions, the recipe adapter and the single-app view over the recipe store; registry and observation store. |
| 46 | `Nova.Server/Services/CommandOrchestrator.cs`, `Nova.Server/Devices/*.cs`, `Nova.Server/Hubs/NovaHub.cs` | The command sender and SignalR device table (shared by both paths; the new path reaches them through `HubDeviceCommandGateway`). |
| 47 | `Nova.Server/AI/Providers/OpenAiCompatibleProvider.cs`, `Nova.Server/AI/IChatModelProvider.cs` | The cloud model client (Gemini/Groq/OpenAI-compatible) and its field-degradation retry. |

### Part 7 — Tests (read after the code they pin)

| # | File | Pins |
|---|---|---|
| 48 | `Nova.Tests/Support/FakeDevice.cs` | The deterministic Mac: AX rules, press semantics, transitions. |
| 49 | `Nova.Tests/CapabilityRouterTests.cs` | Routing, drafts, unknown ids, missing args. |
| 50 | `Nova.Tests/CapabilityServiceTests.cs` | End-to-end service, irreversible gate, 3×3 repair, resume. |
| 51 | `Nova.Tests/RecipeRunnerTests.cs` | Step order, outputs, permissions, failure actions. |
| 52 | `Nova.Tests/AxSelectorRepairTests.cs` | Candidate order and the disabled-button/enabled-menu-item case. |
| 53 | `Nova.Tests/RecipeStoreTests.cs` | File stores, promotion, learning. |
| 54 | `Nova.Tests/SelectorAndObservationTests.cs` | Selector and observation semantics. |
| 55 | `Nova.Tests/VerificationTests.cs`, `FailureRecoveryTests.cs`, `DuplicateAndSafetyTests.cs` | Fallback planner behaviour. |
| 56 | `Nova.Tests/RunDiagnosticsTests.cs`, `Nova.Tests/PlanAndRoutingTests.cs` | Run ledger, `diagnosis`, `doctor`, splitter, slot provenance, plan validation, compound planner. |
| 57 | `Nova.Tests/CanonicalSignatureTests.cs`, `NameMatcherTests.cs`, `ContextBudgetTests.cs`, `AgentOptionsTests.cs`, `ModelOutputAndCapabilityTests.cs`, `PlanningAndWebTests.cs`, `ProviderTests.cs`, `SubgoalRoutingTests.cs`, `MacAgentBoundaryTests.cs`, `RecipientAndAmbiguityTests.cs` | Edge cases; read only when the matching feature is relevant. |

---

## What you can skip on the first read

- `docs/COMPUTER_USE_REDESIGN.md` — design history for the fallback.
- `Nova.Server/AI/Agent/Engine/*` — only needed if you want the planner/fallback path.
- `Nova.Tests/RecipientAndAmbiguityTests.cs`, `PlanningAndWebTests.cs` — old planner edge cases.
- `skills-lock.json`, `.agents/` — tooling, not Nova.

---

## The one-sentence mental model

A command is routed to a declared recipe; the runner executes declared mechanisms step by
step; a permission gate and a bounded repair layer protect it; only when no recipe matches
does the old accessibility planner take over.
