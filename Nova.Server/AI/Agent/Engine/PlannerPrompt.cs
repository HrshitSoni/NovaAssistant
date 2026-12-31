using System.Text.Json;
using Nova.Server.Execution.Memory;

namespace Nova.Server.AI.Agent.Engine;

/// <summary>Builds the planner prompt. Everything shown is derived from the latest observation and the run state.</summary>
public static class PlannerPrompt
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public const string System = """
You control ONE macOS app through its live Accessibility (AX) tree. Reply with ONE JSON object only, no prose:
{"type":"<action>","arguments":{...},"message":"<short reason>"}

Actions:
- computer.find_and_press {"ref":ID}  press a listed element.
- computer.select_option {"ref":ID,"option":"..."}  choose an option in a listed dropdown (<select>/AXPopUpButton).
- computer.set_accessibility_value {"ref":ID,"value":"..."}  set a text field.
- computer.edit_accessibility_value {"ref":ID,"text":"...","mode":"replace"}
- computer.type {"text":"..."}  only when a listed field is focused.
- computer.press_key {"key":"enter|tab|escape|up|down|left|right"}
- computer.scroll {"amount":-10..10}
- agent.read_page {"question":"..."}  read full text of the active web page to answer questions or inspect details.
- agent.refresh_accessibility {}  when the needed element is not listed.
- agent.subtask_done {"evidence":[ID,...],"message":"..."}  subgoal done and listed elements prove it.
- agent.confirmation_required {"message":"..."}  the user must choose (equal targets or risky step).

Rules:
1. Use ids from "elements"; they change each turn. Never invent an element, title or id. If missing, refresh or scroll.
2. Reply with one action, OR when 2-3 consecutive safe steps act on already-listed elements (e.g. click input -> type -> press enter), you may batch them as {"actions":[{"type":"...","arguments":{...}},...]}. Stop a batch before any page change or consequential click. Work only on "subgoal"; never skip ahead or ask about "next".
3. "last"/"failures" already happened. Never repeat a success or retry a failed/blocked action; pick another element or method. Never use an element flagged "blocked".
4. A successful click is not proof. Call subtask_done only when elements flagged "new" or changed show the result; cite their ids. A web page is open only after a window/tab title or page URL changed; address-bar text is not proof.
5. Copy names, text and URLs exactly from userGoal/inputs. If several elements fit a name equally and go to different destinations, return confirmation_required. Links with the same href go to the same destination — pick one directly.
6. Omitted fields: enabled=true, focused=false, selected=false. "x3"=3 identical copies. "new"=appeared after your last action. "press"=can be pressed.
7. Follow "feedback".
8. The menu bar is hidden unless the subgoal mentions a menu; work in the app window.
9. Don't open search/filters/menus when the needed element is already listed. If a name/item isn't listed, type it into the app's search field and pick the result. Continue in any new pane a press opens.
10. If "focused" names a text field, type there instead of scrolling. Scrolling cannot reveal something only reachable by searching.
11. On web pages, check "page" (url/scroll/mediaPlaying) and each element's "ctx" (timestamps, prices, rank, dropdown options). Use tabs/sort/filter controls (AXTab, AXPopUpButton with select_option) for latest/cheapest/top; use agent.read_page for full page text/details; never click a miniplayer button on a search results page.
""";

    public sealed class Built
    {
        public string System { get; init; } = PlannerPrompt.System;
        public string Message { get; init; } = string.Empty;
        public ObservationView View { get; init; } = new();
        public int TotalChars => System.Length + Message.Length;
    }

    /// <summary>
    /// The listed element that currently has keyboard focus, named at the top level of the prompt.
    /// Live runs pressed the search field, then scrolled looking for a "usable search field" even
    /// though the focused field was listed: a flag among 25 elements is easy to miss.
    /// </summary>
    private static object? FocusedField(ObservationView view)
    {
        foreach (var entry in view.Elements)
        {
            if (!entry.TryGetValue("focused", out var flag) || flag is not true) continue;
            return new
            {
                id = entry.GetValueOrDefault("id"),
                role = entry.GetValueOrDefault("role"),
                label = entry.GetValueOrDefault("description") ?? entry.GetValueOrDefault("title")
            };
        }
        return null;
    }

    private static object? WebPageSummary(ObservationIndex obs)
    {
        var urlEl = obs.Elements.FirstOrDefault(e =>
            string.Equals(e.SubRole, "dom:url", StringComparison.OrdinalIgnoreCase));
        if (urlEl is null) return null;

        var win = obs.Elements.FirstOrDefault(e =>
            e.Role.Equals("AXWindow", StringComparison.OrdinalIgnoreCase));
        var url = !string.IsNullOrWhiteSpace(urlEl.Value) ? urlEl.Value : (win?.Value ?? string.Empty);
        var mediaPlaying = win is not null &&
            win.Description.Contains("media playing", StringComparison.OrdinalIgnoreCase);

        return new
        {
            url = TextNormalizer.Compact(url, 140),
            title = TextNormalizer.Compact(win?.Title ?? string.Empty, 100),
            scroll = $"{obs.Observation.ScrollY}/{obs.Observation.MaxScrollY}",
            mediaPlaying
        };
    }

    public static Built Build(
        AgentExecutionState state,
        AgentOptions options,
        string userGoal,
        string capabilityContext,
        IReadOnlyList<string> inputValues,
        IReadOnlyList<UiElementHint>? preferredHints = null)
    {
        var obs = state.Observation ?? throw new InvalidOperationException("No observation to plan from.");
        var sub = state.Active;

        // Elements that appeared or changed since the last action are what the planner most needs to see.
        var fresh = state.LastExecuted is { } last && last.SubgoalIndex == sub.Index
            ? obs.NewOrChangedSince(state.PreActionObservation)
            : new HashSet<int>();

        var blocked = BlockedElements(state, obs);
        var relevance = new List<string> { sub.Goal, userGoal };
        relevance.AddRange(inputValues);

        var webPage = WebPageSummary(obs);

        object BuildEnvelope(ObservationView view) => new
        {
            userGoal = TextNormalizer.Compact(userGoal, 200),
            subgoal = new
            {
                n = sub.Index + 1,
                of = state.Subgoals.Count,
                goal = TextNormalizer.Compact(sub.Goal, 160),
                action = sub.Action,
                inputs = sub.Inputs.ToDictionary(p => p.Key, p => TextNormalizer.Compact(p.Value.ToString(), 100)),
                constraints = sub.Constraints.Take(3).Select(c => TextNormalizer.Compact(c, 60)).ToList()
            },
            done = state.Subgoals.Where(s => s.Status == SubgoalStatus.Completed).TakeLast(2).Select(s => TextNormalizer.Compact(s.Goal, 60)).ToList(),
            next = state.Subgoals.Skip(sub.Index + 1).Take(3).Select(s => TextNormalizer.Compact(s.Goal, 60)).ToList(),
            app = obs.Observation.Application,
            page = webPage,
            saved = TextNormalizer.Compact(capabilityContext, 100),
            last = LastAction(state),
            failures = Failures(state),
            feedback = TextNormalizer.Compact(state.Feedback, 360),
            ui = new { total = view.Total, shown = view.Elements.Count, omitted = view.Omitted, moreMayExist = obs.Truncated },
            step = state.Step,
            focused = FocusedField(view),
            elements = view.Elements
        };

        // Measure the fixed part, then give the rest of the context budget to elements.
        var empty = new ObservationView { Total = obs.Elements.Count };
        var fixedChars = JsonSerializer.Serialize(BuildEnvelope(empty), Json).Length;
        var budget = Math.Max(600, options.MaxPromptChars - System.Length - fixedChars);

        // The omitted-roles summary and the shown/total digits are only known after projecting, so
        // measure and shrink once or twice. Live runs exceeded the budget by ~70 chars.
        ObservationView view;
        string message;
        for (var attempt = 0; ; attempt++)
        {
            view = ObservationProjector.Project(new ProjectionRequest
            {
                Observation = obs,
                RelevanceTexts = relevance,
                InputValues = inputValues,
                NewElements = fresh,
                BlockedElements = blocked,
                PreferredHints = preferredHints ?? Array.Empty<UiElementHint>(),
                CharBudget = budget,
                MaxElements = options.PlannerMaxElements
            });

            message = JsonSerializer.Serialize(BuildEnvelope(view), Json);
            var overflow = System.Length + message.Length - options.MaxPromptChars;
            if (overflow <= 0 || attempt >= 2 || view.Elements.Count <= 5) break;
            budget = Math.Max(200, budget - overflow - 40);
        }

        return new Built { Message = message, View = view };
    }

    private static object? LastAction(AgentExecutionState state)
    {
        var r = state.LastExecuted;
        if (r is null) return null;
        return new
        {
            action = r.Description,
            commandOutcome = r.Outcome.ToString().ToLowerInvariant(),
            result = TextNormalizer.Compact(r.Result, 60),
            note = r.Risk == ActionRisk.NonIdempotent
                ? "side-effecting; sent once; success is not proof; never repeat"
                : "done; do not repeat"
        };
    }

    private static List<object> Failures(AgentExecutionState state) => state.LedgerFor(state.ActiveIndex)
        .Where(r => r.Outcome is ActionOutcome.Failed or ActionOutcome.Blocked)
        .TakeLast(3)
        .Select(r => (object)new
        {
            action = r.Description,
            why = r.Failure.ToString(),
            detail = TextNormalizer.Compact(r.Result, 60),
            blocked = r.Outcome == ActionOutcome.Failed
        })
        .ToList();

    /// <summary>Press/value targets that already failed, or were already executed with side effects, in this subgoal.</summary>
    private static HashSet<int> BlockedElements(AgentExecutionState state, ObservationIndex obs)
    {
        var keys = state.LedgerFor(state.ActiveIndex)
            .Where(r => r.Outcome == ActionOutcome.Failed ||
                        (r.Outcome == ActionOutcome.Succeeded && r.Risk is ActionRisk.NonIdempotent or ActionRisk.Interaction))
            .Select(r => r.TargetKey)
            .ToHashSet(StringComparer.Ordinal);
        var result = new HashSet<int>();
        if (keys.Count == 0) return result;
        for (var i = 0; i < obs.Elements.Count; i++)
        {
            // A text field is not used up by a press: typing into it is the normal next action.
            // Flagging it blocked made the planner refuse to type after focusing it (live:
            // "The only searchable field (id 78) is flagged blocked"), so it scrolled instead.
            if (AccessibilityMatcher.IsTextEntryRole(obs.Elements[i].Role)) continue;

            var logical = ObservationIndex.LogicalIdentityOf(obs.Elements[i]);
            if (keys.Contains("press|el=" + logical) || keys.Contains("setvalue|el=" + logical))
                result.Add(i);
        }
        return result;
    }
}

public static class PlannerResponseParser
{
    private static readonly JsonDocumentOptions Lenient = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private static readonly Dictionary<string, string> ShortNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["find_and_press"] = "computer.find_and_press", ["press_accessibility"] = "computer.press_accessibility",
        ["select_option"] = "computer.select_option",
        ["set_accessibility_value"] = "computer.set_accessibility_value", ["edit_accessibility_value"] = "computer.edit_accessibility_value",
        ["type"] = "computer.type", ["press_key"] = "computer.press_key", ["scroll"] = "computer.scroll",
        ["activate_app"] = "computer.activate_app", ["refresh_accessibility"] = "agent.refresh_accessibility",
        ["read_page"] = "agent.read_page",
        ["subtask_done"] = "agent.subtask_done", ["done"] = "agent.done", ["confirmation_required"] = "agent.confirmation_required"
    };

    public static bool TryParse(string? response, out NovaAgentAction? action, out string error)
    {
        action = null;
        if (!TryParseBatch(response, 1, out var batch, out error) || batch.Count == 0)
            return false;
        action = batch[0];
        return true;
    }

    /// <summary>
    /// Parses either a single action object <c>{"type":"...","arguments":{...}}</c> or a bounded
    /// batch <c>{"actions":[...]}</c> (up to <paramref name="maxActions"/> items).
    /// </summary>
    public static bool TryParseBatch(string? response, int maxActions, out List<NovaAgentAction> actions, out string error)
    {
        actions = new List<NovaAgentAction>();
        var json = ExtractFirstObject(response, out error);
        if (json is null) return false;

        try
        {
            using var document = JsonDocument.Parse(json, Lenient);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = "The reply was not a JSON object."; return false; }

            var limit = Math.Clamp(maxActions, 1, 5);
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Name.Equals("actions", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in prop.Value.EnumerateArray())
                    {
                        if (actions.Count >= limit) break;
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        if (!TryParseActionObject(item, out var parsed, out var itemError))
                        {
                            if (actions.Count == 0) { error = itemError; return false; }
                            break;
                        }
                        actions.Add(parsed!);
                    }
                    if (actions.Count == 0) { error = "The \"actions\" array contained no valid actions."; return false; }
                    error = string.Empty;
                    return true;
                }
            }

            if (!TryParseActionObject(root, out var single, out error))
                return false;
            actions.Add(single!);
            return true;
        }
        catch (JsonException ex)
        {
            error = "Invalid JSON: " + ex.Message;
            return false;
        }
    }

    private static bool TryParseActionObject(JsonElement obj, out NovaAgentAction? action, out string error)
    {
        action = null;
        string Str(string name)
        {
            foreach (var p in obj.EnumerateObject())
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    return p.Value.GetString() ?? string.Empty;
            return string.Empty;
        }

        var type = Str("type").Trim();
        if (type.Length == 0) { error = "The JSON object has no \"type\"."; return false; }
        if (ShortNames.TryGetValue(type, out var full)) type = full;

        var args = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in obj.EnumerateObject())
        {
            if (p.Name.Equals("arguments", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object)
                foreach (var a in p.Value.EnumerateObject()) args[a.Name] = a.Value.Clone();
        }

        action = new NovaAgentAction { Type = type, Arguments = args, Message = Str("message") };
        error = string.Empty;
        return true;
    }

    /// <summary>First balanced {...} object, ignoring &lt;think&gt; blocks and code fences.</summary>
    public static string? ExtractFirstObject(string? response, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(response)) { error = "The reply was empty."; return null; }

        var text = System.Text.RegularExpressions.Regex.Replace(response, @"<think>.*?</think>", "",
            System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var start = text.IndexOf('{');
        if (start < 0) { error = "The reply contained no JSON object."; return null; }

        var depth = 0; var inString = false; var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped) { escaped = false; continue; }
                if (ch == '\\') { escaped = true; continue; }
                if (ch == '"') inString = false;
                continue;
            }
            if (ch == '"') { inString = true; continue; }
            if (ch == '{') depth++;
            else if (ch == '}' && --depth == 0) return text[start..(i + 1)];
        }
        error = "The JSON object was cut off before it was closed.";
        return null;
    }

    private static object? WebPageSummary(ObservationIndex obs)
    {
        var urlEl = obs.Elements.FirstOrDefault(e =>
            string.Equals(e.SubRole, "dom:url", StringComparison.OrdinalIgnoreCase));
        if (urlEl is null) return null;

        var win = obs.Elements.FirstOrDefault(e =>
            e.Role.Equals("AXWindow", StringComparison.OrdinalIgnoreCase));
        var url = !string.IsNullOrWhiteSpace(urlEl.Value) ? urlEl.Value : (win?.Value ?? string.Empty);
        var mediaPlaying = win is not null &&
            win.Description.Contains("media playing", StringComparison.OrdinalIgnoreCase);

        return new
        {
            url = TextNormalizer.Compact(url, 140),
            title = TextNormalizer.Compact(win?.Title ?? string.Empty, 100),
            scroll = $"{obs.Observation.ScrollY}/{obs.Observation.MaxScrollY}",
            mediaPlaying
        };
    }
}

public enum ValidationKind { Ok, Invalid, NeedsConfirmation }

public sealed record ValidationResult(ValidationKind Kind, string Message)
{
    public static readonly ValidationResult Valid = new(ValidationKind.Ok, string.Empty);
}

/// <summary>Static checks on a proposed action. Failures here are recoverable feedback, not crashes.</summary>
public static class ActionValidator
{
    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "agent.done", "agent.subtask_done", "agent.refresh_accessibility", "agent.confirmation_required", "agent.read_page",
        "computer.activate_app", "computer.find_and_press", "computer.press_accessibility", "computer.select_option",
        "computer.set_accessibility_value", "computer.edit_accessibility_value",
        "computer.type", "computer.press_key", "computer.scroll"
    };

    private static readonly HashSet<string> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        "enter","return","escape","esc","backspace","delete","tab","space","up","down","left","right",
        "home","end","pageup","pagedown","up_arrow","down_arrow","left_arrow","right_arrow"
    };

    private static readonly string[] RiskyTargets =
        { "delete", "send", "purchase", "buy", "pay", "submit", "publish", "empty trash", "remove permanently" };

    public static ValidationResult Validate(NovaAgentAction action, string appName)
    {
        var type = action.Type ?? string.Empty;
        string S(string k) => action.Arguments.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        if (type.Equals("computer.click", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("computer.double_click", StringComparison.OrdinalIgnoreCase))
            return Bad("Coordinate clicks are unavailable: the observation exposes no coordinates. Use a listed element id.");

        if (!Allowed.Contains(type)) return Bad($"'{type}' is not a supported action.");

        if (SelectorQuery.IsPress(type) &&
            !HasSelector(action)) return Bad("A press needs {\"ref\":ID} or a selector copied from one listed element.");
        if (SelectorQuery.IsSelectOption(type) &&
            ((!action.Arguments.ContainsKey("option") && !action.Arguments.ContainsKey("value")) || !HasSelector(action)))
            return Bad("select_option needs {\"ref\":ID,\"option\":\"...\"} targeting a listed dropdown.");
        if (type.Equals("computer.set_accessibility_value", StringComparison.OrdinalIgnoreCase) &&
            (!action.Arguments.ContainsKey("value") || !HasSelector(action))) return Bad("set_accessibility_value needs a value and a target.");
        if (type.Equals("computer.edit_accessibility_value", StringComparison.OrdinalIgnoreCase) &&
            (!action.Arguments.ContainsKey("text") || !HasSelector(action))) return Bad("edit_accessibility_value needs text and a target.");
        if (type.Equals("computer.type", StringComparison.OrdinalIgnoreCase) && !action.Arguments.ContainsKey("text"))
            return Bad("computer.type needs a text argument.");

        if (type.Equals("computer.press_key", StringComparison.OrdinalIgnoreCase) && !Keys.Contains(S("key")))
            return Bad($"Unsupported key '{S("key")}'.");

        if (type.Equals("computer.scroll", StringComparison.OrdinalIgnoreCase) &&
            !(action.Arguments.TryGetValue("amount", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetInt32(out var n) && n is >= -100 and <= 100))
            return Bad("Scroll amount must be an integer between -100 and 100.");

        if (type.Equals("computer.activate_app", StringComparison.OrdinalIgnoreCase))
        {
            var requested = S("app");
            if (!string.IsNullOrWhiteSpace(requested) && !SameApp(requested, appName))
                return Bad("You cannot switch away from the application chosen for this subgoal.");
        }

        if (SelectorQuery.IsPress(type))
        {
            var label = string.Join(" ", S("titleEquals"), S("titleContains"), S("descriptionContains"));
            if (RiskyTargets.Any(t => label.Contains(t, StringComparison.OrdinalIgnoreCase)))
                return new ValidationResult(ValidationKind.NeedsConfirmation,
                    "A potentially consequential control was selected. Explicit user confirmation is required before pressing it.");
        }
        return ValidationResult.Valid;

        static ValidationResult Bad(string m) => new(ValidationKind.Invalid, m);
    }

    private static bool HasSelector(NovaAgentAction a) =>
        new[] { "role", "titleEquals", "titleContains", "descriptionContains" }.Any(k => a.Arguments.ContainsKey(k));

    public static string NormalizeAppName(string? v) =>
        System.Text.RegularExpressions.Regex.Replace((v ?? string.Empty).Trim().ToLowerInvariant().Replace(".app", ""), "[^a-z0-9]+", "");

    public static bool SameApp(string actual, string expected) =>
        NormalizeAppName(actual) == NormalizeAppName(expected) || NormalizeAppName(actual).EndsWith(NormalizeAppName(expected), StringComparison.Ordinal);
}
