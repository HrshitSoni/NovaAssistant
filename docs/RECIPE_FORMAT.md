# Recipe format

The question this answers: *how do we store a command that worked, when the steps use
different mechanisms?*

Answer: **one schema, three kinds of step, and the mechanism is a field.**

Nothing in the format mentions a specific app. A step never says "press the Call button";
it says *which mechanism*, *which operation*, and *which arguments*.

## The one rule

```
step = (mechanism, op, args)
```

A mechanism is one of `url`, `cli`, `applescript`, `shortcut`, `ax`, `device`, `agent`.
That list is closed. Adding a mechanism is a code change; adding a recipe is a JSON file.

## Three kinds of step

| Kind | How you write it | When to use it | Model involved |
|---|---|---|---|
| **mechanism** | `"mechanism": "url"` | one primitive: open a URL, run a script, run a CLI, press an AX element | no |
| **call** | `"call": "app.open"` | compose another recipe — this is how "open WhatsApp" is written once and reused | no |
| **agent** | `"mechanism": "agent"` | genuine reasoning: write the solution, decide the next move | yes, bounded |

`call` is the piece that keeps recipes short. `agent` is the piece that lets a recipe
contain something you can't script, **without** turning the whole recipe into a clicker.

A step cannot be both `call` and `mechanism`. That is the only structural rule.

## The fields

```jsonc
{
  "schemaVersion": 1,
  "id": "whatsapp.create_group",     // stable, dotted
  "title": "Create a WhatsApp group",
  "app": "WhatsApp",                 // empty when composed only of calls
  "risk": "irreversible",            // safe | reversible | irreversible
  "unverifiable": false,             // true only when the world cannot prove the outcome
  "params": [
    { "name": "contacts", "type": "string[]", "required": true },
    { "name": "name",     "type": "string",   "required": true }
  ],
  "pre":  [ { "check": "app_foreground", "args": { "app": "WhatsApp" } } ],
  "steps": [ /* see below */ ],
  "post": [ { "check": "text_contains", "args": { "text": "{{name}}", "expected": "{{name}}" } } ],
  "stats": { "runs": 0, "successes": 0 }
}
```

Per step:

| Field | Meaning |
|---|---|
| `id` | used in the trace, so a failure names the exact step |
| `mechanism` / `call` | exactly one |
| `op` | mechanism-specific: `open`, `run`, `press`, `query` |
| `args` | strings, may contain `{{slots}}` |
| `output` | bind this step's *value* to a name for later steps |
| `post` | checked immediately after this step |
| `critical` | a failure here aborts even if `onFail` says otherwise |
| `onFail` | `abort` \| `skip` \| `replan` \| `ax-fallback` |
| `timeoutSeconds` | per step, default 30 |
| `idempotent` | default `true`; `false` means a retry could duplicate or toggle a real effect, so the repair loop never re-runs it |

`output` is what makes multi-step recipes possible: a Contacts lookup returns
`+91123`, binds it to `number`, and the next step dials `tel:{{number}}`.

## Example 1 — call a contact

```json
{
  "schemaVersion": 1,
  "id": "contacts.call",
  "title": "Call a contact",
  "app": "FaceTime",
  "risk": "irreversible",
  "params": [{ "name": "contact", "type": "string", "required": true }],
  "steps": [
    {
      "id": "number",
      "mechanism": "applescript",
      "op": "run",
      "output": "number",
      "args": {
        "script": "tell application \"Contacts\" to get value of (first phone of (first person whose name is \"{{contact}}\"))"
      },
      "post": { "check": "not_empty", "args": { "text": "{{number}}" } }
    },
    {
      "id": "dial",
      "mechanism": "url",
      "op": "open",
      "args": { "url": "tel:{{number}}" },
      "timeoutSeconds": 10
    }
  ]
}
```

Two mechanisms, zero clicks, one model call avoided entirely.

## Example 2 — WhatsApp group (your mixed case)

```json
{
  "schemaVersion": 1,
  "id": "whatsapp.create_group",
  "title": "Create a WhatsApp group",
  "app": "WhatsApp",
  "risk": "irreversible",
  "params": [
    { "name": "contacts", "type": "string[]", "required": true },
    { "name": "name", "type": "string", "required": true }
  ],
  "steps": [
    { "id": "open", "call": "app.open", "args": { "app": "WhatsApp" } },
    {
      "id": "menu",
      "mechanism": "ax",
      "op": "press",
      "args": { "name": "New group" },
      "onFail": "replan"
    },
    {
      "id": "pick",
      "mechanism": "ax",
      "op": "press",
      "args": { "name": "{{contacts}}" },
      "post": { "check": "text_contains", "args": { "text": "{{contacts}}", "expected": "{{contacts}}" } }
    },
    { "id": "next", "mechanism": "ax", "op": "press", "args": { "name": "Next" } },
    {
      "id": "name",
      "mechanism": "ax",
      "op": "press",
      "args": { "name": "Group name" },
      "output": "field"
    },
    { "id": "create", "mechanism": "ax", "op": "press", "args": { "name": "Create" }, "critical": true }
  ],
  "post": [{ "check": "text_contains", "args": { "text": "{{name}}", "expected": "{{name}}" } }]
}
```

This is exactly the split you described: **opening is `app.open` (cli), creating is AX**,
and the recipe is the thing that holds them together. The next person who writes
"open WhatsApp" calls the same `app.open`, not a copy of it.

## Example 3 — submit Codeforces 2000A

```json
{
  "schemaVersion": 1,
  "id": "codeforces.submit",
  "title": "Submit a solution to a Codeforces problem",
  "app": "Google Chrome",
  "risk": "irreversible",
  "params": [
    { "name": "problem", "type": "string", "required": true },
    { "name": "language", "type": "string", "required": false, "default": "C++17" }
  ],
  "steps": [
    {
      "id": "page",
      "call": "web.navigate",
      "args": { "url": "https://codeforces.com/problemset/problem/{{problem}}" }
    },
    {
      "id": "solve",
      "mechanism": "agent",
      "args": { "goal": "Write a correct {{language}} solution for Codeforces problem {{problem}}. Output only the code." },
      "output": "code"
    },
    {
      "id": "clipboard",
      "mechanism": "cli",
      "args": { "file": "/usr/bin/pbcopy", "args": "{{code}}" }
    },
    { "id": "submit_tab", "mechanism": "ax", "op": "press", "args": { "name": "Submit" }, "onFail": "replan" },
    { "id": "paste", "mechanism": "ax", "op": "press", "args": { "name": "Source code" } },
    { "id": "paste_keys", "mechanism": "shortcut", "args": { "name": "Paste Clipboard" } },
    { "id": "send", "mechanism": "ax", "op": "press", "args": { "name": "Submit" }, "critical": true }
  ],
  "post": [{ "check": "text_contains", "args": { "text": "{{verdict}}", "expected": "Accepted" } }]
}
```

Three mechanisms plus one agent step. **The `agent` step is a sub-intent**, not a script:
the runner stops, the agent writes the code, the runner resumes at `clipboard`. That is the
whole answer to "how do we divide trivial from complex" — the division is written down in
the recipe, once, instead of being re-decided at every step.

## Example 4 — "play chess for me"

Be honest about what this is:

```json
{
  "id": "chess.start_game",
  "steps": [
    { "id": "open", "call": "web.navigate", "args": { "url": "https://www.chess.com/play/computer" } },
    { "id": "start", "mechanism": "ax", "op": "press", "args": { "name": "Play" }, "onFail": "replan" }
  ],
  "post": [{ "check": "text_contains", "args": { "text": "{{board}}", "expected": "chessboard" } }]
}
```

Starting a game is a recipe. **Playing it is not** — it's a loop: read board → choose move →
make move, repeated. That's an `agent` loop with its own budget, and it should be a separate
capability (`chess.play_move`), not a 40-step recorded script. Recipes are for things that
happen the same way twice; games and debugging are not.

## Verification per mechanism

A step's `post` is not optional decoration — it's how the recipe knows the step worked.

| Mechanism | What the runner can trust | Typical post check |
|---|---|---|
| `url` | process exit 0 only launches the handler | `page_loaded` on a changed window/tab title or page URL |
| `cli` | exit code + stdout | `text_contains` on stdout, `file_exists` for output files |
| `applescript` | returned value | `not_empty`, `equals`, `clipboard_equals`, `volume_equals` |
| `shortcut` | exit code + stdout | `text_contains` |
| `ax` | the action was delivered, not that it worked | a check on a **fresh** observation, or mark the recipe `unverifiable` |
| `device` | the device's own command result | a fresh device query, e.g. `bluetooth_connected` |
| `agent` | nothing — it reports its own claim | always verify independently |

A URL's address-bar text is never proof: it only says what someone typed. `page_loaded`
requires a changed window/tab title or a changed `AXWebArea` URL that names the destination.
A recipe with no postcondition at all still runs, but it is reported as
`CompletedUnverified`; set `"unverifiable": true` when that is expected (a notification, a
play/pause toggle) so the status is honest instead of accidental.

The AX row is the important one: `press` returning success proves the click landed. It does
not prove the call started. That distinction is what the old code got wrong.

## Trace and recipe are the same document

A trace is a recipe with literals and outcomes. Promotion is mechanical:

1. Run the capability. Record every step with its resolved args and result.
2. On success, write the trace to `Knowledge/Traces/`.
3. When a trace succeeds twice with the same step shape, promote it:
   - diff the two runs, replace differing literals with `{{slots}}`
   - add the parameters you created to `params`
   - copy the observations that were true before step 1 into `pre`
   - copy the final observation into `post`
   - keep `stats` at zero — it has to earn its success rate again as a recipe
4. On replay failure at step *k*, set `onFail: replan` on step *k* and let the agent repair
   from there. Save the repaired trace as a new version.

No embeddings, no fine-tuning. Learning is: record, abstract, replay, decay.

## Storage on disk

```
Nova.Server/Knowledge/
  Recipes/
    contacts.call.json
    app.open.json
    whatsapp.create_group.json
    codeforces.submit.json
  Traces/
    2026-12-04T10-11-12_whatsapp.create_group.json
  Failures/
    whatsapp.create_group__login_wall.json
  Applications/          # legacy only: imported into Recipes once, then ignored
    ChatApp.json
```

- **Recipes** are hand-reviewed or promoted. They are the only thing that runs.
- **Traces** are raw evidence. Never executed directly.
- **Failures** are `{screen signature → known dead end, what to do instead}`. They stop the
  agent from rediscovering the same wall.

A recipe under 50% success over its last 10 runs is demoted: it stops being replayed and
goes back to discovery.

## How the AI fits (and what it must not decide)

One model call per command:

```
"call papa ji", "submit codeforces 2000A"
        ↓
  capability router: pick one id + fill params
        ↓
  { "id": "contacts.call", "args": { "contact": "Papa Ji" } }
```

That's it. The model does **not** pick mechanisms per step. Reasons:

1. **Mechanism is a property of the world, not of the sentence.** Whether WhatsApp has an
   AppleScript dictionary doesn't depend on how you phrased the request.
2. **It's testable.** A recipe is deterministic; a model choosing between five mechanisms at
   step 7 is not.
3. **It's fast and free.** One call instead of one per step, on an 8k/min tier.

If there is genuine ambiguity, it belongs in the recipe as `onFail: ax-fallback`, so the
fallback is declared, bounded and visible in the trace.

## One store for learned actions and recipes

`CapabilityDefinition` (the old single-app learned action) is no longer a second store. It is
a compatibility shape: `CapabilityRecipeAdapter` converts it to and from a
`RecipeDefinition`.

| Old capability field | Recipe document |
|---|---|
| `AccessibilitySteps[].CommandType` | `steps[].mechanism: "ax"`, `op` (`press`, `find_press`, `query`, …) |
| `AccessibilitySteps[].Arguments` | `steps[].args` (unchanged) |
| `RequiresVisualConfirmation` | preserved on the capability; also forces `risk: "irreversible"` |
| final `RequireMatch` query | `post: [{ "check": "ax_query_match", … }]` |
| `Application`, `BundleId`, `Version`, `Action`, `Confidence` | `origin: { "kind": "app-capability", … }` |

Rules:

- `ApplicationCapabilityStore` is a view over `IRecipeStore`. Saving a learned action writes
  one recipe file under `Knowledge/Recipes/`.
- Learned actions are written with `"draft": true`. The compound router filters drafts, so a
  learned action becomes available to compound tasks only after a human removes the flag
  (`draft: false` in `Knowledge/Recipes/<id>.json`). The single-app path
  (`FindCapabilityAsync`) still reads the same document directly, so single-app reuse is
  unchanged.
- Re-learning an action preserves an existing promotion (`"draft": false`).
- A final accessibility query with `RequireMatch` becomes an `ax_query_match` postcondition,
  so a promoted learned action is verified instead of trusting that a press returned success.
- `idempotent` is derived from the action, not from the risk class: typing is
  `idempotent: false` but may live in a `reversible` recipe. Send, call, submit and Enter
  make the recipe `irreversible`.
- Old `Knowledge/Applications/*.json` files are imported once at startup by
  `MigrateLegacyAsync()`; an existing recipe id is never overwritten.

## What exists now

| File | What it does |
|---|---|
| `Nova.Server/Execution/Recipes/RecipeModel.cs` | schema, slots, step outputs, draft flag |
| `Nova.Server/Execution/Recipes/RecipeResult.cs` | step result, run result, trace |
| `Nova.Server/Execution/Recipes/Mechanisms.cs` | `url`, `cli`, `applescript`, `shortcut`, `ax`, `device`, `search` |
| `Nova.Server/Execution/Recipes/RecipeChecks.cs` | `not_empty`, `text_contains`, `equals`, `process_running`, `app_foreground`, `file_exists`, `clipboard_equals`, `volume_equals`, `page_loaded`, `window_exists`, `window_title_contains`, `ax_query_match`, `bluetooth_connected`, `bluetooth_power` |
| `Nova.Server/Execution/Recipes/RecipeRunner.cs` | preconditions, steps, postconditions, `call`, `agent` hand-off, `onFail` |
| `Nova.Server/Execution/Recipes/RecipePersistence.cs` | JSON store, trace store, promoter, learning service |
| `Nova.Server/Execution/Routing/CapabilityRouter.cs` | one model call → `{id, args}`, deterministic fast path, slot provenance |
| `Nova.Server/Execution/Routing/RequestSplitter.cs` | deterministic conjunction splitter (never splits message/query text) |
| `Nova.Server/Execution/Routing/CompoundPlanner.cs` | composes known recipes for compound requests before AX |
| `Nova.Server/Execution/Runs/RunLedger.cs` | `Knowledge/Runs/<timestamp>_<id>.json` persistence + `FailureText` |
| `Nova.Server/Execution/Runs/RunDiagnoser.cs` | structured `diagnosis` + one-sentence `summary` for every run |
| `Nova.Server/Execution/Runs/AgentRequestHandler.cs` | `/agent` pipeline: recipe → compound plan → AX agent + run ledger |
| `Nova.Server/Diagnostics/DoctorService.cs` | `GET /doctor` pre-flight check (port, agent, key, recipes, TCC) |
| `Nova.Server/Knowledge/Applications/CapabilityRecipeAdapter.cs` | `CapabilityDefinition` ⇄ recipe document |
| `Nova.Server/Knowledge/Applications/ApplicationCapabilityStore.cs` | single-app view over the recipe store; one-time legacy import |
| `Nova.Server/Knowledge/Recipes/*.json` | seed recipes: `app.open`, `contacts.call`, `bluetooth.connect` |
| `Nova.Tests/RecipeRunnerTests.cs` | step execution, postconditions, AppleScript escaping, parameter validation |
| `Nova.Tests/RecipeStoreTests.cs` | store, corruption, promotion |
| `Nova.Tests/CapabilityRouterTests.cs` | routing, drafts, missing args |
| `Nova.Tests/RecipeCheckTests.cs` | page-loaded proof from a changed title/URL |
| `Nova.Tests/CapabilityServiceTests.cs` | verification status, non-idempotent retry refusal, learning |
| `Nova.Tests/ApplicationCapabilityStoreTests.cs` | learned actions in the recipe store, drafts, promotion, legacy import |

192 tests in total, all passing.

## What is not built yet

1. **Wiring the router into `/agent`** — today the endpoint still goes straight to the AX
   planner. Next: route first, run the recipe, fall back to `NovaAgent` only when nothing
   matches. This is the change that removes AX from the happy path.
2. **Agent-step resume** — the runner returns `AgentGoal`; the caller must run it and resume
   the recipe at the next step. Until then, recipes with `agent` steps stop there.
3. **`web.*` (Chrome CDP)** — needed for the Codeforces example.
4. **Approval hook** — `risk: irreversible` must pause before step 1 and ask for a tap.
5. **Parameter types** — everything is a string today; `string[]` params are not split yet.
6. **Draft review UI/endpoint** — drafts are invisible to the router by design, and there is
   no way to inspect or promote them except the store API.
