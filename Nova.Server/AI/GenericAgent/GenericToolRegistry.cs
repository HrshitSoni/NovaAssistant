using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nova.Core.Commands;
using Nova.Core.Computer;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Contacts;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Web;

namespace Nova.Server.AI.GenericAgent;

/// <summary>Outcome of running one generic tool call.</summary>
public sealed class GenericToolResult
{
    public bool Ok { get; init; }
    public string Output { get; init; } = string.Empty;
    public string? CompactTag { get; init; }
    public TerminationReason? PauseReason { get; init; }
    public string? PausePrompt { get; init; }
    public bool VerifiedEvidence { get; init; }

    public static GenericToolResult Success(string output, string? compactTag = null, bool verified = true) =>
        new() { Ok = true, Output = output, CompactTag = compactTag, VerifiedEvidence = verified };

    public static GenericToolResult Error(string message) =>
        new() { Ok = false, Output = "ERROR: " + message };

    public static GenericToolResult Pause(TerminationReason reason, string prompt) =>
        new() { Ok = false, Output = prompt, PauseReason = reason, PausePrompt = prompt };
}

/// <summary>Per-run grounded state (last inspected web DOM and macOS AX element tables).</summary>
public sealed class GenericToolSession
{
    public string DeviceId { get; init; } = string.Empty;
    public bool Confirm { get; init; }
    public string? SessionId { get; init; }
    public string ActiveApp { get; set; } = string.Empty;
    public string LastWebUrl { get; set; } = string.Empty;
    public string LastWebTitle { get; set; } = string.Empty;
    public bool LastWebMediaPlaying { get; set; }
    public Dictionary<int, WebElementRef> WebElements { get; } = new();
    public Dictionary<int, MacElementRef> MacElements { get; } = new();
    public List<ActionRecord> RecordedWebActions { get; } = new();
    public bool HadNonWebMutation { get; set; }
    public int MaxIdleWaitSeconds { get; init; } = 120;
    public int MaxTotalWaitSeconds { get; init; } = 240;
    public int IdleWaitSecondsUsed { get; set; }
    public int TotalWaitSecondsUsed { get; set; }
    public string LastWaitSnapshot { get; set; } = string.Empty;
    public string ExpectedContactName { get; set; } = string.Empty;
    public List<string> ExpectedContactPhones { get; set; } = new();
    public bool OpenedExpectedContact { get; set; }
    /// <summary>True once Nova has explicitly typed into an in-app Search/Filter bar during this run.</summary>
    public bool SearchedContactInApp { get; set; }
    /// <summary>
    /// When set (after ONE explicit user confirmation for continue-chat), allows sending chat replies
    /// strictly inside this verified contact's chat without re-asking on every message.
    /// </summary>
    public string? ContinueChatContact { get; set; }
    /// <summary>True once a chat send actually succeeded during this run (used to keep continue-chat alive until WAIT_TIMEOUT or user stop).</summary>
    public bool SentChatMessageInRun { get; set; }
}

public sealed record WebElementRef(
    int Id,
    string Tag,
    string Role,
    string Text,
    string Href,
    string Value,
    string Context,
    bool Selected);

public sealed record MacElementRef(
    int Id,
    string Role,
    string SubRole,
    string Title,
    string Description,
    string Value,
    bool HasPress,
    bool HasBounds,
    int X,
    int Y,
    int Width,
    int Height,
    bool Focused = false,
    bool Selected = false);

/// <summary>
/// Single clean catalog of generic tools bridging the tool-calling LLM directly to Nova's
/// existing browser extension, macOS Accessibility/input commands, canonical recipes, headless
/// web search, exact local math, personal memory, and ephemeral vision verification.
/// Zero hardcoded websites or application-specific flows.
/// </summary>
public sealed class GenericToolRegistry
{
    private static readonly Regex ConsequentialControl = new(
        @"\b(?:send|submit|buy|purchase|pay\s*now|checkout|place\s+order|delete|remove|trash|post|publish|call|dial|transfer|confirm\s+order|forward|reply\s+all)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NonChatDangerousControl = new(
        @"\b(?:buy|purchase|pay\s*now|checkout|place\s+order|delete|remove|trash|call|dial|transfer|confirm\s+order|forward|reply\s+all)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ChatSendControl = new(
        @"\b(?:send|reply)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool IsSendAuthorizedForActiveChat(GenericToolSession session)
    {
        if (session.Confirm) return true;
        if (string.IsNullOrWhiteSpace(session.ContinueChatContact)) return false;

        // Wildcard "*" only applies when no specific different contact was resolved in this run.
        if (session.ContinueChatContact == "*")
            return string.IsNullOrWhiteSpace(session.ExpectedContactName);

        // If a contact was explicitly resolved in this run, it MUST match ContinueChatContact
        // (so switching to a different contact still requires explicit confirmation!).
        if (!string.IsNullOrWhiteSpace(session.ExpectedContactName))
        {
            return string.Equals(session.ContinueChatContact, session.ExpectedContactName, StringComparison.OrdinalIgnoreCase) &&
                   (session.OpenedExpectedContact || IsExpectedContactHeaderVisible(session));
        }

        // Follow-up turn where the authorized contact's chat is ALREADY open on screen:
        // verify their name is actually visible in the open app/web header before authorizing.
        return IsContactNameVisibleInOpenChat(session, session.ContinueChatContact);
    }

    private static readonly Regex SearchFieldPattern = new(
        @"\b(?:search|find|filter|address|url|location|spotlight|lookup|jump\s+to)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ComposerFieldPattern = new(
        @"\b(?:message|compose|chat|reply|comment|post|email|mail|body|send|tweet|status|caption|write\s+a\s+message)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> DedicatedToolRecipeIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "url.open", "app.open", "math.calculate", "reason.solve",
        "web.back", "web.search", "web.answer", "ui.press"
    };

    private readonly IDeviceCommandGateway _gateway;
    private readonly CapabilityService? _capabilities;
    private readonly IRecipeStore? _recipes;
    private readonly IWebSearchService? _webSearch;
    private readonly IMemoryStore? _memory;
    private readonly IChatModelProvider? _visionModel;
    private readonly IContactBook? _contacts;

    /// <summary>Injectable delay so unit tests execute with zero real sleeps.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } =
        (span, ct) => span <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(span, ct);

    public GenericToolRegistry(
        IDeviceCommandGateway gateway,
        CapabilityService? capabilities = null,
        IRecipeStore? recipes = null,
        IWebSearchService? webSearch = null,
        IMemoryStore? memory = null,
        IChatModelProvider? visionModel = null,
        IContactBook? contacts = null)
    {
        _gateway = gateway;
        _capabilities = capabilities;
        _recipes = recipes;
        _webSearch = webSearch;
        _memory = memory;
        _visionModel = visionModel;
        _contacts = contacts;
    }

    public async Task<IReadOnlyList<ToolSpec>> BuildSpecsAsync(CancellationToken ct)
    {
        var capabilityCatalog = await BuildCapabilitySummaryAsync(ct);

        static object Schema(object properties, params string[] required)
        {
            var dict = new Dictionary<string, object>
            {
                ["type"] = "object",
                ["properties"] = properties
            };
            if (required.Length > 0)
                dict["required"] = required;
            return dict;
        }

        static object Str(string desc) => new { type = "string", description = desc };
        static object Int(string desc) => new { type = "integer", description = desc };
        static object Bool(string desc) => new { type = "boolean", description = desc };

        return new List<ToolSpec>
        {
            // --- Browser DOM tools (direct, zero fake-AX translation) ---
            new("web_navigate",
                "Open a URL in the active browser (uses extension/CDP directly) and return a compact snapshot of the loaded page.",
                Schema(new { url = Str("Full URL or domain, e.g. https://example.com"), new_tab = Bool("Open in a new tab (default true)") }, "url")),

            new("web_inspect",
                "Inspect the active browser tab's live DOM elements (links, buttons, inputs, selects, tabs, sortable headers, Shadow DOM) and mediaPlaying state.",
                Schema(new { max_elements = Int("Max elements to return (default 90, max 200)") })),

            new("web_click",
                "Click a live web element by its [id] from the latest web snapshot, wait for navigation if it is a link, and return the refreshed page snapshot.",
                Schema(new { id = Int("Element [id] from the latest web snapshot") }, "id")),

            new("web_type",
                "Type text into a live web input/search box by [id] (replaces existing text) and optionally submit the form/search. Returns refreshed snapshot.",
                Schema(new { id = Int("Input element [id] from the latest web snapshot"), text = Str("Text to type"), submit = Bool("Submit with Enter after typing (default false)") }, "id", "text")),

            new("web_select",
                "Select an option in an HTML <select> dropdown by [id] and return the refreshed page snapshot.",
                Schema(new { id = Int("Select element [id]"), option = Str("Visible option text or value") }, "id", "option")),

            new("web_read",
                "Read the full visible text of the active web page (for answering questions, summarizing discussions, comparing prices, or reading articles/specs).",
                Schema(new { max_chars = Int("Max characters to read (default 7000)") })),

            new("web_scroll",
                "Scroll the active browser page up or down and return the refreshed snapshot.",
                Schema(new { direction = Str("down or up"), pixels = Int("Pixels to scroll (default 600)") }, "direction")),

            new("web_tabs",
                "Manage browser tabs and history: list open tabs, switch to a tab by tab_id/url/title, or navigate back/forward.",
                Schema(new { action = Str("list | switch | back | forward"), tab_id = Str("Tab id when switching"), url = Str("URL substring when switching"), title = Str("Title substring when switching") }, "action")),

            // --- Native macOS App tools (Accessibility tree) ---
            new("mac_open_app",
                "Open or activate a native macOS application and return a compact snapshot of its Accessibility UI.",
                Schema(new { app = Str("Application name, e.g. Finder, TextEdit, Calculator, Notes") }, "app")),

            new("mac_inspect",
                "Inspect a native macOS application's Accessibility UI AND any popups, sheets, download bubbles, Open/Save dialogs, or alerts appearing over it (pass empty app '' to inspect the frontmost window and active popups).",
                Schema(new { app = Str("Application name, or empty string '' to inspect the frontmost window & popups"), include_menus = Bool("Include top menu bar items (default false)") })),

            new("mac_click",
                "Click/press a native macOS UI element or popup/dialog button by its [id] from the latest mac_inspect/mac_open_app snapshot.",
                Schema(new { app = Str("Application name (or empty string '' for frontmost popup/dialog)"), id = Int("Element [id] from the latest mac snapshot") }, "id")),

            new("mac_type",
                "Type text into a native macOS application (optionally targeting element [id]) and optionally press Enter.",
                Schema(new { app = Str("Application name"), text = Str("Text to type"), id = Int("Optional target element [id]"), press_enter = Bool("Press Enter after typing (default false)") }, "app", "text")),

            new("mac_key",
                "Press a key in a native macOS application (enter, escape, tab, up, down, left, right).",
                Schema(new { app = Str("Application name"), key = Str("Key name") }, "app", "key")),

            new("mac_focus",
                "Focus the real-life visual view on what Nova is working on without closing any apps: bring an app forward ('focus_app'), hide overlapping background windows so only the active utility is visible ('hide_others'), or reveal the desktop cleanly ('show_desktop').",
                Schema(new
                {
                    mode = Str("focus_app | hide_others | show_desktop"),
                    app = Str("Optional application name to bring to front first")
                }, "mode")),

            // --- Knowledge, System, Memory, Math, Drafting, Vision & Clarification ---
            new("web_search",
                "Headless web search returning top titles, URLs, and snippets (great for finding official site URLs or quick factual answers without opening a browser).",
                Schema(new { query = Str("Search query") }, "query")),

            new("math_eval",
                "Evaluate an exact arithmetic expression locally (supports +, -, *, /, ^, %, '15% of 240', sqrt, etc.).",
                Schema(new { expression = Str("Math expression") }, "expression")),

            new("memory",
                "Save, list, or delete personal facts in Nova's persistent user memory.",
                Schema(new { action = Str("save | list | delete"), key = Str("Fact key for save/delete"), value = Str("Fact value for save") }, "action")),

            new("resolve_contact",
                "Resolve a person's exact saved contact name, phone, or email from the user's synced local contact book (filtered in code; never guess contact names). ALWAYS call this FIRST before searching, opening a chat, messaging, or calling any named person.",
                Schema(new { query = Str("Spoken or typed contact name/nickname, e.g. Mamma, Jay, Om Choubey") }, "query")),

            new("run_capability",
                "Run a canonical macOS system/workspace/drafting capability by id. Available: " + capabilityCatalog,
                Schema(new
                {
                    id = Str("Exact capability id from the list"),
                    args_json = Str("Optional JSON object string of key-value arguments matching the capability's parameters, e.g. '{\"level\":\"25\"}'")
                }, "id")),

            new("vision_check",
                "Capture an ephemeral 6-second 4-frame screen storyboard, inspect it with the vision model, and delete the file immediately. Use ONLY when stuck, verifying video playback/visual state, or inspecting canvas/visual-only UI.",
                Schema(new { question = Str("Specific visual question to answer from the screen") }, "question")),

            new("wait_for_update",
                "Wait briefly (5-30s, default 20s) and re-check a native Mac app or active browser tab for a new reply or async UI update. Automatically enforces a hard 2-minute (120s) no-reply timeout so Nova never waits forever.",
                Schema(new
                {
                    seconds = Int("Seconds to wait before re-checking (5-30, default 20)"),
                    app = Str("Optional native macOS app name to re-inspect (omit to re-inspect active browser tab)"),
                    use_vision = Bool("Also run an ephemeral visual check to read chat bubbles or visual-only updates (default false)"),
                    question = Str("Optional visual question when use_vision=true")
                })),

            new("ask_user",
                "Pause and ask the user a short question when a genuine ambiguity or risky/irreversible confirmation requires their decision.",
                Schema(new { question = Str("Concise question for the user"), kind = Str("clarify | confirm (default clarify)") }, "question"))
        };
    }

    public async Task<GenericToolResult> ExecuteAsync(
        ToolCall call,
        GenericToolSession session,
        CancellationToken ct)
    {
        var args = call.ParseArguments();

        try
        {
            return call.Name.ToLowerInvariant() switch
            {
                "web_navigate" => await WebNavigateAsync(args, session, ct),
                "web_inspect" => await WebInspectAsync(args, session, ct),
                "web_click" => await WebClickAsync(args, session, ct),
                "web_type" => await WebTypeAsync(args, session, ct),
                "web_select" => await WebSelectAsync(args, session, ct),
                "web_read" => await WebReadAsync(args, session, ct),
                "web_scroll" => await WebScrollAsync(args, session, ct),
                "web_tabs" => await WebTabsAsync(args, session, ct),
                "mac_open_app" => await MacOpenAppAsync(args, session, ct),
                "mac_inspect" => await MacInspectAsync(args, session, ct),
                "mac_click" => await MacClickAsync(args, session, ct),
                "mac_type" => await MacTypeAsync(args, session, ct),
                "mac_key" => await MacKeyAsync(args, session, ct),
                "mac_focus" => await MacFocusAsync(args, session, ct),
                "web_search" => await WebSearchAsync(args, ct),
                "math_eval" => MathEval(args),
                "memory" => await MemoryAsync(args, ct),
                "resolve_contact" => await ResolveContactAsync(args, session, ct),
                "run_capability" => await RunCapabilityAsync(args, session, ct),
                "vision_check" => await VisionCheckAsync(args, session, ct),
                "wait_for_update" => await WaitForUpdateAsync(args, session, ct),
                "ask_user" => AskUser(args, session),
                _ => GenericToolResult.Error($"Unknown tool '{call.Name}'. Pick one of the declared tools.")
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return GenericToolResult.Error($"{call.Name} failed: {TextNormalizer.Compact(ex.Message, 180)}");
        }
    }

    // ------------------------------------------------------------------
    // Web DOM tools
    // ------------------------------------------------------------------

    private async Task<GenericToolResult> WebNavigateAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var url = GetString(args, "url").Trim();
        if (string.IsNullOrWhiteSpace(url))
            return GenericToolResult.Error("web_navigate requires a 'url' argument.");
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url;

        var newTab = GetBool(args, "new_tab", defaultValue: true);
        var navArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["url"] = url,
            ["newTab"] = newTab ? "true" : "false"
        };
        var navRes = await SendDeviceAsync(session, "web.navigate", navArgs, ct);

        if (!navRes.Success)
        {
            // Fallback when no browser window is open yet: open URL via macOS default browser.
            var fallback = await SendDeviceAsync(session, "mac.open_url", new() { ["url"] = url }, ct);
            if (!fallback.Success)
                return GenericToolResult.Error($"Could not navigate to '{url}': {navRes.Message}");
            await Delay(TimeSpan.FromMilliseconds(900), ct);
        }

        RecordWebAction(session, "web.navigate", navArgs, ActionRisk.Navigation);

        // Inspect loaded page (brief retry if tab is still transitioning off chrome://newtab).
        var snap = await InspectWebSnapshotAsync(session, maxElements: 90, retries: 2, ct);
        if (string.IsNullOrWhiteSpace(session.LastWebUrl))
            session.LastWebUrl = url;
        return GenericToolResult.Success($"Navigated to {url}.\n{snap.Text}", compactTag: "web_snapshot", verified: snap.Ok);
    }

    private async Task<GenericToolResult> WebInspectAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var max = Math.Clamp(GetInt(args, "max_elements", 90), 20, 200);
        var snap = await InspectWebSnapshotAsync(session, max, retries: 1, ct);
        return snap.Ok
            ? GenericToolResult.Success(snap.Text, compactTag: "web_snapshot")
            : GenericToolResult.Error(snap.Text);
    }

    private async Task<GenericToolResult> WebClickAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var id = GetInt(args, "id", -1);
        if (id <= 0 || !session.WebElements.TryGetValue(id, out var el))
            return GenericToolResult.Error($"Element [{id}] is not in the latest web snapshot. Call web_inspect first and use a listed [id].");

        if (!session.Confirm && IsConsequentialWebTarget(el))
        {
            var isAllowedChatSend = IsSendAuthorizedForActiveChat(session) &&
                                    ChatSendControl.IsMatch(el.Text) &&
                                    !NonChatDangerousControl.IsMatch(el.Text);
            if (!isAllowedChatSend)
            {
                return GenericToolResult.Pause(
                    TerminationReason.NeedsConfirmation,
                    $"Clicking '{el.Text}' looks consequential/irreversible. Should I proceed?");
            }
        }

        var cmdArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = id.ToString(),
            ["text"] = el.Text
        };
        if (!string.IsNullOrWhiteSpace(el.Href))
            cmdArgs["href"] = el.Href;

        var res = await SendDeviceAsync(session, "web.click", cmdArgs, ct);
        if (!res.Success)
            return GenericToolResult.Error($"web_click [{id}] ('{el.Text}') failed: {res.Message}");

        RecordWebAction(session, "web.click", cmdArgs, IsConsequentialWebTarget(el) ? ActionRisk.NonIdempotent : ActionRisk.Interaction);
        if (MatchesExpectedContact(session, el.Text, el.Context, el.Value))
            session.OpenedExpectedContact = true;
        else if (session.SearchedContactInApp && !IsWebMessageComposer(el) && !IsConsequentialWebTarget(el) &&
                 !el.Role.Equals("searchbox", StringComparison.OrdinalIgnoreCase))
            session.OpenedExpectedContact = true;
        if (ChatSendControl.IsMatch(el.Text))
        {
            session.SentChatMessageInRun = true;
            session.IdleWaitSecondsUsed = 0;
            session.LastWaitSnapshot = string.Empty;
        }

        var snap = await InspectWebSnapshotAsync(session, maxElements: 90, retries: 1, ct);
        if (!session.OpenedExpectedContact && IsExpectedContactHeaderVisible(session))
            session.OpenedExpectedContact = true;

        // If a video element is present on a non-search page and still buffering, wait briefly so
        // mediaPlaying reflects real playback before the model decides its next step.
        if (snap.Ok && !session.LastWebMediaPlaying &&
            !SubgoalVerifier.IsSearchResultsUrl(session.LastWebUrl) &&
            session.WebElements.Values.Any(e => e.Tag.Equals("video", StringComparison.OrdinalIgnoreCase)))
        {
            for (var i = 0; i < 3 && !session.LastWebMediaPlaying; i++)
            {
                await Delay(TimeSpan.FromMilliseconds(700), ct);
                snap = await InspectWebSnapshotAsync(session, maxElements: 90, retries: 0, ct);
            }
        }

        return GenericToolResult.Success($"Clicked [{id}] '{el.Text}'.\n{snap.Text}", compactTag: "web_snapshot");
    }

    private async Task<GenericToolResult> WebTypeAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var id = GetInt(args, "id", 0);
        var text = GetString(args, "text");
        var submit = GetBool(args, "submit", defaultValue: false);

        if (id > 0 && !session.WebElements.ContainsKey(id))
            return GenericToolResult.Error($"Input [{id}] is not in the latest web snapshot. Call web_inspect first.");

        if (id > 0 && session.WebElements.TryGetValue(id, out var targetWebEl) && IsWebMessageComposer(targetWebEl))
        {
            if (!string.IsNullOrWhiteSpace(session.ExpectedContactName) && !session.OpenedExpectedContact)
            {
                return GenericToolResult.Error(
                    $"BLOCKED: You have NOT opened/clicked the chat for '{session.ExpectedContactName}' yet. " +
                    $"Never type into an already-open random chat! First search for '{session.ExpectedContactName}' and click their chat.");
            }

            if (submit && !IsSendAuthorizedForActiveChat(session))
            {
                if (!string.IsNullOrWhiteSpace(session.ExpectedContactName) && session.OpenedExpectedContact)
                {
                    await SendDeviceAsync(session, "web.type", new()
                    {
                        ["id"] = id.ToString(),
                        ["value"] = text,
                        ["replace"] = "true",
                        ["submit"] = "false"
                    }, ct);
                    return GenericToolResult.Pause(
                        TerminationReason.NeedsConfirmation,
                        $"I have written the message for {session.ExpectedContactName}: \"{TextNormalizer.Compact(text, 120)}\". Do you want me to send it?");
                }

                return GenericToolResult.Pause(
                    TerminationReason.NeedsConfirmation,
                    $"Should I send \"{TextNormalizer.Compact(text, 80)}\" on this page? Say yes to send, or no to cancel.");
            }
        }

        var cmdArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["value"] = text,
            ["replace"] = "true",
            ["submit"] = submit ? "true" : "false"
        };
        if (id > 0) cmdArgs["id"] = id.ToString();

        var res = await SendDeviceAsync(session, "web.type", cmdArgs, ct);
        if (!res.Success)
            return GenericToolResult.Error($"web_type failed: {res.Message}");

        if (id > 0 && session.WebElements.TryGetValue(id, out var typedWebEl) &&
            !IsWebMessageComposer(typedWebEl) &&
            (typedWebEl.Role.Equals("searchbox", StringComparison.OrdinalIgnoreCase) ||
             SearchFieldPattern.IsMatch(StripControlMarks($"{typedWebEl.Text} {typedWebEl.Context}"))))
        {
            session.SearchedContactInApp = true;
        }

        RecordWebAction(session, "web.type", cmdArgs, submit ? ActionRisk.NonIdempotent : ActionRisk.Input);

        if (submit)
        {
            if (id > 0 && session.WebElements.TryGetValue(id, out var submittedEl) && IsWebMessageComposer(submittedEl))
                session.SentChatMessageInRun = true;
            session.IdleWaitSecondsUsed = 0;
            session.LastWaitSnapshot = string.Empty;
            await Delay(TimeSpan.FromMilliseconds(850), ct);
        }

        var snap = await InspectWebSnapshotAsync(session, maxElements: 90, retries: 1, ct);
        return GenericToolResult.Success(
            $"Typed '{TextNormalizer.Compact(text, 60)}' into [{id}] (submit={submit}).\n{snap.Text}",
            compactTag: "web_snapshot");
    }

    private async Task<GenericToolResult> WebSelectAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var id = GetInt(args, "id", -1);
        var option = GetString(args, "option").Trim();
        if (string.IsNullOrWhiteSpace(option))
            return GenericToolResult.Error("web_select requires 'option'.");
        if (id > 0 && !session.WebElements.TryGetValue(id, out var el))
            return GenericToolResult.Error($"Dropdown [{id}] is not in the latest web snapshot. Call web_inspect first.");
        else el = id > 0 ? session.WebElements[id] : null;

        var res = await SendDeviceAsync(session, "web.select", new()
        {
            ["id"] = id > 0 ? id.ToString() : string.Empty,
            ["option"] = option,
            ["label"] = el?.Text ?? string.Empty
        }, ct);
        if (!res.Success)
            return GenericToolResult.Error($"web_select failed: {res.Message}");
        session.HadNonWebMutation = true;

        var snap = await InspectWebSnapshotAsync(session, maxElements: 90, retries: 1, ct);
        return GenericToolResult.Success($"Selected '{option}' in [{id}].\n{snap.Text}", compactTag: "web_snapshot");
    }

    private async Task<GenericToolResult> WebReadAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var maxChars = Math.Clamp(GetInt(args, "max_chars", 7000), 500, 20000);
        var res = await SendDeviceAsync(session, "web.read", new() { ["maxChars"] = maxChars.ToString() }, ct);
        if (!res.Success || string.IsNullOrWhiteSpace(res.Message))
            return GenericToolResult.Error($"web_read failed: {res.Message}");

        try
        {
            using var doc = JsonDocument.Parse(res.Message);
            var root = doc.RootElement;
            if (root.TryGetProperty("success", out var ok) && ok.ValueKind != JsonValueKind.True)
                return GenericToolResult.Error(GetJsonStr(root, "error"));

            var title = GetJsonStr(root, "title");
            var url = GetJsonStr(root, "url");
            var text = GetJsonStr(root, "text");
            session.LastWebTitle = title;
            session.LastWebUrl = url;
            RecordWebAction(session, "web.read", new() { ["maxChars"] = maxChars.ToString() }, ActionRisk.Meta);
            return GenericToolResult.Success($"PAGE: {title}\nURL: {url}\n---\n{text}");
        }
        catch (JsonException)
        {
            return GenericToolResult.Success(TextNormalizer.Compact(res.Message, maxChars));
        }
    }

    private async Task<GenericToolResult> WebScrollAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var direction = GetString(args, "direction").Trim().ToLowerInvariant();
        if (direction != "up") direction = "down";
        var pixels = Math.Clamp(GetInt(args, "pixels", 600), 100, 2000);

        var res = await SendDeviceAsync(session, "web.scroll", new()
        {
            ["direction"] = direction,
            ["amount"] = pixels.ToString()
        }, ct);
        if (!res.Success)
            return GenericToolResult.Error($"web_scroll failed: {res.Message}");

        var snap = await InspectWebSnapshotAsync(session, maxElements: 90, retries: 0, ct);
        return GenericToolResult.Success($"Scrolled {direction} {pixels}px.\n{snap.Text}", compactTag: "web_snapshot");
    }

    private async Task<GenericToolResult> WebTabsAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var action = GetString(args, "action").Trim().ToLowerInvariant();
        switch (action)
        {
            case "list":
            {
                var res = await SendDeviceAsync(session, "web.status", new(), ct);
                if (!res.Success) return GenericToolResult.Error($"web_tabs list failed: {res.Message}");
                return GenericToolResult.Success(FormatTabList(res.Message));
            }
            case "switch":
            {
                var swArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var tabId = GetString(args, "tab_id").Trim();
                var url = GetString(args, "url").Trim();
                var title = GetString(args, "title").Trim();
                if (!string.IsNullOrWhiteSpace(tabId)) swArgs["id"] = tabId;
                if (!string.IsNullOrWhiteSpace(url)) swArgs["url"] = url;
                if (!string.IsNullOrWhiteSpace(title)) swArgs["title"] = title;
                var res = await SendDeviceAsync(session, "web.switch_tab", swArgs, ct);
                if (!res.Success) return GenericToolResult.Error($"web_tabs switch failed: {res.Message}");
                session.HadNonWebMutation = true;
                var snap = await InspectWebSnapshotAsync(session, maxElements: 90, retries: 1, ct);
                return GenericToolResult.Success($"Switched tab.\n{snap.Text}", compactTag: "web_snapshot");
            }
            case "back":
            case "forward":
            {
                var res = await SendDeviceAsync(session, action == "back" ? "web.back" : "web.forward", new(), ct);
                if (!res.Success) return GenericToolResult.Error($"web_tabs {action} failed: {res.Message}");
                if (action == "back") RecordWebAction(session, "web.back", new(), ActionRisk.Navigation);
                else session.HadNonWebMutation = true;
                var snap = await InspectWebSnapshotAsync(session, maxElements: 90, retries: 1, ct);
                return GenericToolResult.Success($"Navigated {action}.\n{snap.Text}", compactTag: "web_snapshot");
            }
            default:
                return GenericToolResult.Error("web_tabs action must be one of: list, switch, back, forward.");
        }
    }

    // ------------------------------------------------------------------
    // Native macOS AX tools
    // ------------------------------------------------------------------

    private async Task<GenericToolResult> MacFocusAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var mode = GetString(args, "mode").Trim().ToLowerInvariant();
        if (mode is not ("focus_app" or "hide_others" or "show_desktop"))
            mode = "focus_app";

        var app = GetString(args, "app").Trim();
        if (string.IsNullOrWhiteSpace(app) && mode == "focus_app")
            app = session.ActiveApp;

        var cmdArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["mode"] = mode
        };
        if (!string.IsNullOrWhiteSpace(app))
            cmdArgs["app"] = app;

        var res = await SendDeviceAsync(session, "mac.focus_view", cmdArgs, ct);
        if (!res.Success)
            return GenericToolResult.Error($"mac_focus ({mode}) failed: {res.Message}");

        if (!string.IsNullOrWhiteSpace(app) && mode != "show_desktop")
            session.ActiveApp = app;
        await Delay(TimeSpan.FromMilliseconds(220), ct);
        return GenericToolResult.Success(res.Message);
    }

    private async Task<GenericToolResult> MacOpenAppAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var app = GetString(args, "app").Trim();
        if (string.IsNullOrWhiteSpace(app))
            return GenericToolResult.Error("mac_open_app requires 'app'.");

        var openRes = await SendDeviceAsync(session, "mac.open_app", new() { ["app"] = app }, ct);
        if (!openRes.Success)
            return GenericToolResult.Error($"Could not open app '{app}': {openRes.Message}");

        session.ActiveApp = app;
        session.HadNonWebMutation = true;
        await Delay(TimeSpan.FromMilliseconds(500), ct);
        var snap = await InspectMacSnapshotAsync(session, app, includeMenus: false, ct);
        return GenericToolResult.Success($"Opened '{app}'.\n{snap.Text}", compactTag: "mac_snapshot");
    }

    private async Task<GenericToolResult> MacInspectAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var app = GetString(args, "app").Trim();
        if (app.Equals("frontmost", StringComparison.OrdinalIgnoreCase) ||
            app.Equals("popup", StringComparison.OrdinalIgnoreCase) ||
            app.Equals("popups", StringComparison.OrdinalIgnoreCase))
        {
            app = string.Empty;
        }
        if (string.IsNullOrWhiteSpace(app))
        {
            // Inspect frontmost app + any overlay popups/sheets/Open/Save dialogs on screen.
            var fg = await SendDeviceAsync(session, "computer.get_foreground_app", new(), ct);
            if (fg.Success && !string.IsNullOrWhiteSpace(fg.Message))
                app = fg.Message.Trim();
            else
                app = session.ActiveApp;
        }

        var includeMenus = GetBool(args, "include_menus", defaultValue: false);
        if (!string.IsNullOrWhiteSpace(app))
            session.ActiveApp = app;
        var snap = await InspectMacSnapshotAsync(session, app, includeMenus, ct);
        return snap.Ok
            ? GenericToolResult.Success(snap.Text, compactTag: "mac_snapshot")
            : GenericToolResult.Error(snap.Text);
    }

    private async Task<GenericToolResult> MacClickAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var app = GetString(args, "app").Trim();
        if (string.IsNullOrWhiteSpace(app)) app = session.ActiveApp;
        var id = GetInt(args, "id", -1);
        if (id <= 0 || !session.MacElements.TryGetValue(id, out var el))
            return GenericToolResult.Error($"Native element [{id}] is not in the latest mac snapshot. Call mac_inspect first.");

        var rawLabel = !string.IsNullOrWhiteSpace(el.Title) ? el.Title : el.Description;
        var cleanTitle = StripControlMarks(el.Title);
        var cleanDesc = StripControlMarks(el.Description);
        var label = !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : cleanDesc;
        if (!session.Confirm &&
            ((!string.IsNullOrWhiteSpace(cleanTitle) && ConsequentialControl.IsMatch(cleanTitle)) ||
             (!string.IsNullOrWhiteSpace(cleanDesc) && ConsequentialControl.IsMatch(cleanDesc))) &&
            !AccessibilityMatcher.IsTextEntryRole(el.Role))
        {
            var isAllowedChatSend = IsSendAuthorizedForActiveChat(session) &&
                                    (ChatSendControl.IsMatch(cleanTitle) || ChatSendControl.IsMatch(cleanDesc)) &&
                                    !NonChatDangerousControl.IsMatch(cleanTitle) &&
                                    !NonChatDangerousControl.IsMatch(cleanDesc);
            if (!isAllowedChatSend)
            {
                return GenericToolResult.Pause(
                    TerminationReason.NeedsConfirmation,
                    $"Should I press '{label}' in {app}? Say yes to proceed, or no to cancel.");
            }
        }

        session.HadNonWebMutation = true;
        NovaCommandResult res;
        if ((el.HasPress && IsUniqueMacSelector(session, el)) || !el.HasBounds)
        {
            var pressArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["app"] = app,
                ["role"] = el.Role
            };
            if (!string.IsNullOrWhiteSpace(el.Title)) pressArgs["titleEquals"] = el.Title;
            else if (!string.IsNullOrWhiteSpace(el.Description)) pressArgs["descriptionContains"] = el.Description;
            res = await SendDeviceAsync(session, "computer.find_and_press", pressArgs, ct);
        }
        else
        {
            // Avoid calling activate_app when clicking an overlay/frontmost popup without an explicit app,
            // since re-activating a background window can dismiss transient popovers or cover system XPC dialogs.
            if (!string.IsNullOrWhiteSpace(app) && !IsPopupElementRole(el.Role, el.SubRole))
                await SendDeviceAsync(session, "computer.activate_app", new() { ["app"] = app }, ct);
            res = await SendDeviceAsync(session, "computer.click", new()
            {
                ["x"] = (el.X + el.Width / 2).ToString(),
                ["y"] = (el.Y + el.Height / 2).ToString(),
                ["coordSpace"] = "logical"
            }, ct);
        }

        if (!res.Success)
            return GenericToolResult.Error($"mac_click [{id}] in {app} failed: {res.Message}");

        if (MatchesExpectedContact(session, cleanTitle, cleanDesc, el.Value))
            session.OpenedExpectedContact = true;
        else if (session.SearchedContactInApp &&
                 !IsClearlySearchOrFilterInput(el) &&
                 !IsMessageComposerInput(el) &&
                 !ChatSendControl.IsMatch(cleanTitle) &&
                 !ChatSendControl.IsMatch(cleanDesc))
            session.OpenedExpectedContact = true;
        if (ChatSendControl.IsMatch(cleanTitle) || ChatSendControl.IsMatch(cleanDesc))
        {
            session.SentChatMessageInRun = true;
            session.IdleWaitSecondsUsed = 0;
            session.LastWaitSnapshot = string.Empty;
        }

        await Delay(TimeSpan.FromMilliseconds(350), ct);
        var snap = await InspectMacSnapshotAsync(session, app, includeMenus: false, ct);
        if (!session.OpenedExpectedContact && IsExpectedContactHeaderVisible(session))
            session.OpenedExpectedContact = true;
        return GenericToolResult.Success($"Clicked [{id}] '{label}' in {app}.\n{snap.Text}", compactTag: "mac_snapshot");
    }

    private async Task<GenericToolResult> MacTypeAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var app = GetString(args, "app").Trim();
        if (string.IsNullOrWhiteSpace(app)) app = session.ActiveApp;
        var text = GetString(args, "text");
        var id = GetInt(args, "id", 0);
        var pressEnter = GetBool(args, "press_enter", defaultValue: false);
        if (string.IsNullOrWhiteSpace(app))
            return GenericToolResult.Error("mac_type requires 'app'.");

        if (id > 0 && !session.MacElements.ContainsKey(id))
            return GenericToolResult.Error($"Native element [{id}] is not in the latest mac snapshot. Call mac_inspect first and pass a listed [id].");

        session.MacElements.TryGetValue(id, out var selectedMacEl);
        var isSearchInput = selectedMacEl is not null && IsClearlySearchOrFilterInput(selectedMacEl);
        var isComposerInput = selectedMacEl is not null && IsMessageComposerInput(selectedMacEl);

        // HARD CODE-SIDE WRONG-CHAT GUARD: if a contact was resolved for this task, NEVER type into a
        // non-search / message box until that exact contact's chat row has actually been clicked/verified!
        if (!string.IsNullOrWhiteSpace(session.ExpectedContactName) && !isSearchInput &&
            !session.OpenedExpectedContact && !IsExpectedContactHeaderVisible(session))
        {
            return GenericToolResult.Error(
                $"BLOCKED: You have NOT opened/clicked the chat for '{session.ExpectedContactName}' yet. " +
                $"Never type into whoever's chat happens to be open! First search for '{session.ExpectedContactName}' in the Search field (with press_enter=false) and click their matching chat row.");
        }

        // Hard safety gate: NEVER press Enter / send in ANY native app unless the user explicitly confirmed
        // (via voice 'yes', -y, or an active one-confirmation continue-chat grant for this exact verified contact),
        // except when targeting an unmistakable Search/Address field.
        var draftThenConfirm = false;
        if (pressEnter && !IsSendAuthorizedForActiveChat(session) && !isSearchInput)
        {
            if (isComposerInput && !string.IsNullOrWhiteSpace(session.ExpectedContactName) &&
                (session.OpenedExpectedContact || IsExpectedContactHeaderVisible(session)))
            {
                // Verified contact's chat IS open: write the draft WITHOUT pressing Enter, then ask aloud to send!
                pressEnter = false;
                draftThenConfirm = true;
            }
            else
            {
                return GenericToolResult.Pause(
                    TerminationReason.NeedsConfirmation,
                    $"Should I send \"{TextNormalizer.Compact(text, 80)}\" in {app}? Say yes to send, or no to cancel.");
            }
        }

        if (id <= 0)
        {
            var textFields = session.MacElements.Values
                .Where(e => AccessibilityMatcher.IsTextEntryRole(e.Role))
                .ToList();
            if (textFields.Count >= 2)
            {
                var choices = string.Join(", ", textFields.Take(6).Select(f =>
                {
                    var lbl = !string.IsNullOrWhiteSpace(f.Title) ? f.Title : f.Description;
                    var pos = f.HasBounds ? $" @({f.X + f.Width / 2},{f.Y + f.Height / 2})" : string.Empty;
                    return $"[{f.Id}] {f.Role} \"{TextNormalizer.Compact(lbl, 30)}\"{pos}";
                }));
                return GenericToolResult.Error(
                    $"Multiple text inputs exist in {app} ({choices}). Pass explicit 'id' to mac_type instead of typing blind into whichever field is focused.");
            }
        }

        session.HadNonWebMutation = true;
        await SendDeviceAsync(session, "computer.activate_app", new() { ["app"] = app }, ct);

        NovaCommandResult res;
        if (id > 0 && session.MacElements.TryGetValue(id, out var el))
        {
            if (IsUniqueMacSelector(session, el) || !el.HasBounds)
            {
                var setArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["app"] = app,
                    ["role"] = el.Role,
                    ["text"] = text,
                    ["mode"] = "replace"
                };
                if (!string.IsNullOrWhiteSpace(el.Title)) setArgs["titleEquals"] = el.Title;
                else if (!string.IsNullOrWhiteSpace(el.Description)) setArgs["descriptionContains"] = el.Description;
                res = await SendDeviceAsync(session, "computer.edit_accessibility_value", setArgs, ct);
                if (!res.Success && el.HasBounds)
                {
                    await SendDeviceAsync(session, "computer.click", new()
                    {
                        ["x"] = (el.X + el.Width / 2).ToString(),
                        ["y"] = (el.Y + el.Height / 2).ToString(),
                        ["coordSpace"] = "logical"
                    }, ct);
                    await Delay(TimeSpan.FromMilliseconds(180), ct);
                    res = await SendDeviceAsync(session, "computer.type", new() { ["text"] = text }, ct);
                }
            }
            else
            {
                // Non-unique label/role (e.g. multiple unlabeled text fields): click this element's exact grounded bounds first.
                await SendDeviceAsync(session, "computer.click", new()
                {
                    ["x"] = (el.X + el.Width / 2).ToString(),
                    ["y"] = (el.Y + el.Height / 2).ToString(),
                    ["coordSpace"] = "logical"
                }, ct);
                await Delay(TimeSpan.FromMilliseconds(180), ct);
                res = await SendDeviceAsync(session, "computer.type", new() { ["text"] = text }, ct);
            }
        }
        else
        {
            res = await SendDeviceAsync(session, "computer.type", new() { ["text"] = text }, ct);
        }

        if (!res.Success)
            return GenericToolResult.Error($"mac_type in {app} failed: {res.Message}");

        if (isSearchInput && !string.IsNullOrWhiteSpace(session.ExpectedContactName))
            session.SearchedContactInApp = true;

        if (draftThenConfirm)
        {
            return GenericToolResult.Pause(
                TerminationReason.NeedsConfirmation,
                $"I have written the message for {session.ExpectedContactName}: \"{TextNormalizer.Compact(text, 120)}\". Do you want me to send it?");
        }

        if (pressEnter)
        {
            await SendDeviceAsync(session, "computer.press_key", new() { ["key"] = "enter" }, ct);
            if (!isSearchInput)
                session.SentChatMessageInRun = true;
            session.IdleWaitSecondsUsed = 0;
            session.LastWaitSnapshot = string.Empty;
        }

        await Delay(TimeSpan.FromMilliseconds(350), ct);
        var snap = await InspectMacSnapshotAsync(session, app, includeMenus: false, ct);
        return GenericToolResult.Success($"Typed '{TextNormalizer.Compact(text, 60)}' in {app}.\n{snap.Text}", compactTag: "mac_snapshot");
    }

    private async Task<GenericToolResult> MacKeyAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var app = GetString(args, "app").Trim();
        if (string.IsNullOrWhiteSpace(app)) app = session.ActiveApp;
        var key = GetString(args, "key").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(key))
            return GenericToolResult.Error("mac_key requires 'key'.");

        // Block pressing Enter/Return without explicit user confirmation unless focus is unmistakably on a Search/Address box
        // or the user already granted continue-chat permission for this exact verified contact.
        if (!IsSendAuthorizedForActiveChat(session) && key is "enter" or "return")
        {
            var focusedSafeSearch = session.MacElements.Values.Any(e => e.Focused && IsClearlySearchOrFilterInput(e));
            if (!focusedSafeSearch)
            {
                var appLabel = string.IsNullOrWhiteSpace(app) ? "the active app" : app;
                return GenericToolResult.Pause(
                    TerminationReason.NeedsConfirmation,
                    $"Pressing Enter in {appLabel} may send a message or submit an action. Say yes to proceed, or no to cancel.");
            }
        }

        session.HadNonWebMutation = true;
        if (!string.IsNullOrWhiteSpace(app))
            await SendDeviceAsync(session, "computer.activate_app", new() { ["app"] = app }, ct);
        var res = await SendDeviceAsync(session, "computer.press_key", new() { ["key"] = key }, ct);
        if (!res.Success)
            return GenericToolResult.Error($"mac_key '{key}' failed: {res.Message}");

        await Delay(TimeSpan.FromMilliseconds(300), ct);
        if (key is "enter" or "return" && !session.MacElements.Values.Any(e => e.Focused && IsClearlySearchOrFilterInput(e)))
        {
            session.SentChatMessageInRun = true;
            session.IdleWaitSecondsUsed = 0;
            session.LastWaitSnapshot = string.Empty;
        }
        if (!string.IsNullOrWhiteSpace(app))
        {
            var snap = await InspectMacSnapshotAsync(session, app, includeMenus: false, ct);
            return GenericToolResult.Success($"Pressed '{key}' in {app}.\n{snap.Text}", compactTag: "mac_snapshot");
        }
        return GenericToolResult.Success($"Pressed '{key}'.");
    }

    // ------------------------------------------------------------------
    // Search, Math, Memory, Canonical Capabilities, Vision, Ask User
    // ------------------------------------------------------------------

    private async Task<GenericToolResult> WebSearchAsync(JsonElement args, CancellationToken ct)
    {
        if (_webSearch is null)
            return GenericToolResult.Error("Headless web search is not configured.");
        var query = GetString(args, "query").Trim();
        if (string.IsNullOrWhiteSpace(query))
            return GenericToolResult.Error("web_search requires 'query'.");

        var response = await _webSearch.SearchAsync(query, maxResults: 5, ct);
        if (!response.Ok || response.Results.Count == 0)
            return GenericToolResult.Error(response.Error ?? $"No web search results found for '{query}'.");

        var sb = new StringBuilder();
        for (var i = 0; i < response.Results.Count; i++)
        {
            var r = response.Results[i];
            sb.AppendLine($"{i + 1}. {r.Title} — {r.Url}");
            if (!string.IsNullOrWhiteSpace(r.Snippet))
                sb.AppendLine($"   {TextNormalizer.Compact(r.Snippet, 180)}");
        }
        return GenericToolResult.Success(sb.ToString().Trim());
    }

    private static GenericToolResult MathEval(JsonElement args)
    {
        var expr = GetString(args, "expression").Trim();
        if (string.IsNullOrWhiteSpace(expr))
            return GenericToolResult.Error("math_eval requires 'expression'.");

        return MathMechanism.TryEvaluate(expr, out var value, out var err)
            ? GenericToolResult.Success($"{expr} = {value}")
            : GenericToolResult.Error(err ?? $"Could not evaluate '{expr}'.");
    }

    private async Task<GenericToolResult> MemoryAsync(JsonElement args, CancellationToken ct)
    {
        if (_memory is null)
            return GenericToolResult.Error("Memory store is not configured.");

        var action = GetString(args, "action").Trim().ToLowerInvariant();
        switch (action)
        {
            case "save":
            {
                var key = GetString(args, "key").Trim();
                var value = GetString(args, "value").Trim();
                if (key.Length == 0 || value.Length == 0)
                    return GenericToolResult.Error("memory save requires both 'key' and 'value'.");
                if (AssistantProfile.IsAssistantNameKey(key))
                {
                    try
                    {
                        var saved = await AssistantProfile.SetNameAsync(_memory, value, ct);
                        return GenericToolResult.Success($"Renamed assistant to '{saved}' (saved '{AssistantProfile.MemoryKey}' = '{saved}').");
                    }
                    catch (ArgumentException ex)
                    {
                        return GenericToolResult.Error(ex.Message);
                    }
                }
                await _memory.SetAsync(key, value, "fact", ct);
                return GenericToolResult.Success($"Remembered '{key}' = '{value}'.");
            }
            case "list":
            {
                var items = await _memory.ListAsync(ct);
                if (items.Count == 0) return GenericToolResult.Success("(no saved memories)");
                return GenericToolResult.Success(string.Join("\n", items.Select(m => $"- {m.Key}: {m.Value}")));
            }
            case "delete":
            {
                var key = GetString(args, "key").Trim();
                if (key.Length == 0) return GenericToolResult.Error("memory delete requires 'key'.");
                var removed = await _memory.DeleteAsync(key, ct);
                return GenericToolResult.Success(removed ? $"Deleted memory '{key}'." : $"No memory named '{key}' existed.");
            }
            default:
                return GenericToolResult.Error("memory action must be save, list, or delete.");
        }
    }

    private async Task<GenericToolResult> ResolveContactAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var query = GetString(args, "query").Trim();
        if (string.IsNullOrWhiteSpace(query))
            return GenericToolResult.Error("resolve_contact requires 'query'.");

        if (_contacts is null)
        {
            session.ExpectedContactName = query;
            session.ExpectedContactPhones = new List<string>();
            session.OpenedExpectedContact = false;
            return GenericToolResult.Success(
                $"No synced contact book is configured; search specifically for '{query}' in the app's Search field (press_enter=false) and click their chat before typing any message.");
        }

        var aliases = _memory is not null ? await _memory.ListAsync(ct) : null;
        var res = await _contacts.ResolveAsync(query, aliases, ct);

        switch (res.Kind)
        {
            case ContactResolutionKind.Exact when res.Matched is not null:
                session.ExpectedContactName = res.Matched.Name;
                session.ExpectedContactPhones = res.Matched.Phones.ToList();
                session.OpenedExpectedContact = false;
                session.SearchedContactInApp = false;
                var phoneHint = res.Matched.Phones.Count > 0 ? $" | phone: {res.Matched.Phones[0]}" : string.Empty;
                var emailHint = res.Matched.Emails.Count > 0 ? $" | email: {res.Matched.Emails[0]}" : string.Empty;
                return GenericToolResult.Success(
                    $"VERIFIED CONTACT: \"{res.Matched.Name}\"{phoneHint}{emailHint}. " +
                    $"Search for \"{res.Matched.Name}\" in the app's Search field (press_enter=false) and click their chat row before typing any message.");

            case ContactResolutionKind.Ambiguous:
                return GenericToolResult.Pause(TerminationReason.NeedsClarification, res.Message);

            case ContactResolutionKind.NotFound:
                // Never dead-end when someone isn't in local synced contacts (unsaved chat, group, handle,
                // different spelling, or app-only contact): let Nova search directly inside the target app/site
                // while keeping the wrong-chat guard active on 'query'.
                session.ExpectedContactName = query;
                session.ExpectedContactPhones = new List<string>();
                session.OpenedExpectedContact = false;
                session.SearchedContactInApp = false;
                return GenericToolResult.Success(
                    $"'{query}' was not found in your local synced contacts. Do NOT stop here — open the target app or website and search for '{query}' directly in its own Search / New Chat bar (press_enter=false). " +
                    $"If the full name returns no results, also try searching by first name or last name. Click their matching chat row and verify their chat is open before typing any message. " +
                    $"Only call ask_user if searching inside the app ALSO finds no match or multiple ambiguous matches.");

            case ContactResolutionKind.NotSynced:
            default:
                session.ExpectedContactName = query;
                session.ExpectedContactPhones = new List<string>();
                session.OpenedExpectedContact = false;
                session.SearchedContactInApp = false;
                return GenericToolResult.Success(
                    $"Contact book is not synced yet (run 'nova contacts sync' to sync Gmail/macOS Contacts). " +
                    $"Search carefully for '{query}' in the app's Search / New Chat field (press_enter=false) and click their exact chat row before typing any message.");
        }
    }

    private async Task<GenericToolResult> RunCapabilityAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        if (_capabilities is null || _recipes is null)
            return GenericToolResult.Error("Canonical capability engine is not configured.");

        var id = GetString(args, "id").Trim();
        if (string.IsNullOrWhiteSpace(id))
            return GenericToolResult.Error("run_capability requires 'id'.");

        var recipe = await _recipes.GetAsync(id, ct);
        if (recipe is null)
            return GenericToolResult.Error($"No capability named '{id}' exists.");

        var argMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static void PopulateArgs(JsonElement source, Dictionary<string, string> target)
        {
            if (source.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in source.EnumerateObject())
                {
                    target[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? string.Empty
                        : prop.Value.GetRawText();
                }
            }
            else if (source.ValueKind == JsonValueKind.String)
            {
                var raw = source.GetString();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { AllowTrailingCommas = true });
                        if (doc.RootElement.ValueKind == JsonValueKind.Object)
                            PopulateArgs(doc.RootElement, target);
                    }
                    catch (JsonException) { }
                }
            }
        }

        if (args.TryGetProperty("args_json", out var rawArgsJson))
            PopulateArgs(rawArgsJson, argMap);
        if (args.TryGetProperty("args", out var rawArgs))
            PopulateArgs(rawArgs, argMap);

        var missing = recipe.Params
            .Where(p => p.Required && (!argMap.TryGetValue(p.Name, out var v) || string.IsNullOrWhiteSpace(v)))
            .Select(p => p.Name)
            .ToList();
        if (missing.Count > 0)
            return GenericToolResult.Error($"Capability '{id}' requires missing argument(s): {string.Join(", ", missing)}.");

        var decision = new RouteDecision
        {
            Goal = $"{id}({string.Join(", ", argMap.Select(kv => $"{kv.Key}={kv.Value}"))})",
            Recipe = recipe,
            Arguments = argMap
        };
        var req = new NovaAgentRequest
        {
            Goal = decision.Goal,
            DeviceId = session.DeviceId,
            Confirm = session.Confirm,
            SessionId = session.SessionId ?? string.Empty
        };

        session.HadNonWebMutation = true;
        var outcome = await _capabilities.ExecuteDecisionAsync(decision, req, ct);
        if (outcome.Status == "NeedsConfirmation")
            return GenericToolResult.Pause(TerminationReason.NeedsConfirmation, outcome.Message);
        if (!outcome.Ok)
            return GenericToolResult.Error(outcome.Message);
        return GenericToolResult.Success(outcome.Message, verified: outcome.Verified);
    }

    private async Task<GenericToolResult> VisionCheckAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var question = GetString(args, "question").Trim();
        if (string.IsNullOrWhiteSpace(question))
            question = "Describe what is currently visible on the screen and whether anything is loading, playing, or blocking progress.";

        var cap = await SendDeviceAsync(session, "mac.capture_storyboard", new() { ["duration"] = "6" }, ct);
        if (!cap.Success || string.IsNullOrWhiteSpace(cap.Message))
            return GenericToolResult.Error($"Could not capture storyboard: {cap.Message}");

        string? path = null;
        try
        {
            using var doc = JsonDocument.Parse(cap.Message);
            var root = doc.RootElement;
            path = GetJsonStr(root, "storyboardPath");
            var moving = root.TryGetProperty("moving", out var mv) && mv.ValueKind == JsonValueKind.True;
            var pct = root.TryGetProperty("maxDeltaPercent", out var p) && p.TryGetDouble(out var dv) ? dv : 0;

            if (_visionModel is not null && !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                try
                {
                    const string sys =
                        "You inspect a 2x2 chronological 6-second screen storyboard. Be strictly literal and factual in 1-4 sentences. " +
                        "ALWAYS distinguish content shown inside an open application window, preview sheet, or popover/dialog " +
                        "(look for window frames, rounded borders, traffic-light buttons, toolbars, buttons, or open popovers) " +
                        "from the actual bare desktop background behind desktop icons. " +
                        "If any popover, picker, dropdown, or apply/confirm button is still open on screen waiting for selection, state it explicitly.";
                    var reply = await _visionModel.GetResponseAsync(sys, $"Question: {question}\nLocal frame motion: {pct:0.##}% (moving={moving})", path, ct);
                    return GenericToolResult.Success($"Visual (6s storyboard, moving={moving}, delta={pct:0.##}%): {reply.Trim()}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return GenericToolResult.Success($"Vision model unavailable ({TextNormalizer.Compact(ex.Message, 80)}). Local motion check: moving={moving}, delta={pct:0.##}%.");
                }
            }
            return GenericToolResult.Success($"Local 6s motion check: moving={moving}, delta={pct:0.##}%.");
        }
        finally
        {
            // Privacy invariant: always delete ephemeral internal storyboard immediately.
            try { if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    private async Task<GenericToolResult> WaitForUpdateAsync(JsonElement args, GenericToolSession session, CancellationToken ct)
    {
        var idleLeft = session.MaxIdleWaitSeconds - session.IdleWaitSecondsUsed;
        var totalLeft = session.MaxTotalWaitSeconds - session.TotalWaitSecondsUsed;
        var allowed = Math.Min(idleLeft, totalLeft);

        if (allowed <= 0)
        {
            return GenericToolResult.Error(
                $"WAIT_TIMEOUT: Reached the {session.MaxIdleWaitSeconds}s no-reply wait limit " +
                $"(idle={session.IdleWaitSecondsUsed}/{session.MaxIdleWaitSeconds}s, total={session.TotalWaitSecondsUsed}/{session.MaxTotalWaitSeconds}s). " +
                "Stop waiting immediately, leave any sent message as-is, and report the outcome to the user.");
        }

        var requested = Math.Clamp(GetInt(args, "seconds", 20), 5, 30);
        var step = Math.Min(requested, allowed);
        var useVision = GetBool(args, "use_vision", defaultValue: false);
        var app = GetString(args, "app").Trim();
        if (string.IsNullOrWhiteSpace(app) && !string.IsNullOrWhiteSpace(session.ActiveApp))
            app = session.ActiveApp;

        // If vision_check will capture a 6s storyboard, subtract that capture window from the sleep so wall-clock wait matches 'step'.
        var sleepSec = useVision ? Math.Max(0, step - 6) : step;
        if (sleepSec > 0)
            await Delay(TimeSpan.FromSeconds(sleepSec), ct);

        session.IdleWaitSecondsUsed += step;
        session.TotalWaitSecondsUsed += step;

        string obsText;
        string compactTag;
        if (useVision)
        {
            var q = GetString(args, "question").Trim();
            if (string.IsNullOrWhiteSpace(q))
                q = "Check whether any new incoming message, reply, or meaningful UI change appeared on screen.";
            var visArgs = JsonSerializer.SerializeToElement(new { question = q });
            var visRes = await VisionCheckAsync(visArgs, session, ct);
            obsText = visRes.Output;
            compactTag = "wait_snapshot";
        }
        else if (!string.IsNullOrWhiteSpace(app))
        {
            var snap = await InspectMacSnapshotAsync(session, app, includeMenus: false, ct);
            obsText = snap.Text;
            compactTag = "mac_snapshot";
        }
        else
        {
            var snap = await InspectWebSnapshotAsync(session, maxElements: 90, retries: 0, ct);
            obsText = snap.Text;
            compactTag = "web_snapshot";
        }

        var changed = !string.IsNullOrEmpty(session.LastWaitSnapshot) &&
                      !string.Equals(obsText, session.LastWaitSnapshot, StringComparison.Ordinal);
        session.LastWaitSnapshot = obsText;

        var remIdle = Math.Max(0, session.MaxIdleWaitSeconds - session.IdleWaitSecondsUsed);
        var remTotal = Math.Max(0, session.MaxTotalWaitSeconds - session.TotalWaitSecondsUsed);
        var status = $"WAIT STATUS: waited {step}s (idle={session.IdleWaitSecondsUsed}/{session.MaxIdleWaitSeconds}s, " +
                     $"total={session.TotalWaitSecondsUsed}/{session.MaxTotalWaitSeconds}s, changed={changed}).";

        if (remIdle == 0 || remTotal == 0)
        {
            status += $"\nWAIT_TIMEOUT: Reached the {session.MaxIdleWaitSeconds}s no-reply limit. " +
                      "If no new reply is visible below, STOP waiting now, leave the sent message there, and report back to the user.";
        }

        return GenericToolResult.Success($"{status}\n{obsText}", compactTag: compactTag);
    }

    internal static readonly Regex ConfirmationQuestionPattern = new(
        @"\b(?:do you confirm|are you sure|do you (?:still )?want me to (?:send|submit|delete|proceed|call|start|place|dial|buy|post|publish|continue|go ahead)|would you like me to (?:submit|send|proceed|delete|buy|post|publish|call|start|place|dial|continue)|should i (?:send|submit|delete|proceed|call|start|place|press|click|buy|post|publish)|reply\s+'?yes'?|confirm\s+(?:submitting|sending|deleting|purchasing|posting|calling))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static GenericToolResult AskUser(JsonElement args, GenericToolSession session)
    {
        var question = GetString(args, "question").Trim();
        if (string.IsNullOrWhiteSpace(question)) question = "Please clarify how you would like me to proceed.";
        var kind = GetString(args, "kind").Trim().ToLowerInvariant();
        var isConfirm = kind == "confirm" || ConfirmationQuestionPattern.IsMatch(question);
        if (isConfirm && session.Confirm)
        {
            return GenericToolResult.Success(
                "User already granted explicit confirmation (confirm=true). Do not ask again — execute the requested action now.");
        }
        if (isConfirm && IsSendAuthorizedForActiveChat(session) && !NonChatDangerousControl.IsMatch(question))
        {
            return GenericToolResult.Success(
                $"Continue-chat permission is active for '{session.ContinueChatContact}'. Do not ask confirmation again for replies in this verified chat — send directly.");
        }
        var reason = isConfirm ? TerminationReason.NeedsConfirmation : TerminationReason.NeedsClarification;
        return GenericToolResult.Pause(reason, question);
    }

    // ------------------------------------------------------------------
    // Snapshot inspection & compact formatting
    // ------------------------------------------------------------------

    private async Task<(bool Ok, string Text)> InspectWebSnapshotAsync(
        GenericToolSession session, int maxElements, int retries, CancellationToken ct)
    {
        NovaCommandResult res = new();
        for (var attempt = 0; attempt <= retries; attempt++)
        {
            res = await SendDeviceAsync(session, "web.inspect", new() { ["maxElements"] = maxElements.ToString() }, ct);
            if (res.Success && !string.IsNullOrWhiteSpace(res.Message))
                break;
            if (attempt < retries)
                await Delay(TimeSpan.FromMilliseconds(450), ct);
        }

        if (!res.Success || string.IsNullOrWhiteSpace(res.Message))
            return (false, $"web_inspect unavailable ({res.Message}).");

        try
        {
            using var doc = JsonDocument.Parse(res.Message);
            var root = doc.RootElement;
            if (!root.TryGetProperty("success", out var ok) || ok.ValueKind != JsonValueKind.True)
                return (false, GetJsonStr(root, "error"));

            var url = GetJsonStr(root, "url");
            var title = GetJsonStr(root, "title");
            var mediaPlaying = root.TryGetProperty("mediaPlaying", out var mp) && mp.ValueKind == JsonValueKind.True;
            var scrollY = root.TryGetProperty("scrollY", out var sy) && sy.TryGetInt32(out var syv) ? syv : 0;
            var maxScrollY = root.TryGetProperty("maxScrollY", out var msy) && msy.TryGetInt32(out var msyv) ? msyv : 0;

            session.LastWebUrl = url;
            session.LastWebTitle = title;
            session.LastWebMediaPlaying = mediaPlaying;
            session.WebElements.Clear();

            var lines = new List<string>();
            var total = 0;
            if (root.TryGetProperty("elements", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                total = arr.GetArrayLength();
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var id = item.TryGetProperty("id", out var idp) && idp.TryGetInt32(out var idv) ? idv : 0;
                    if (id <= 0) continue;

                    var tag = GetJsonStr(item, "tag");
                    var role = GetJsonStr(item, "role");
                    var type = GetJsonStr(item, "type");
                    var text = GetJsonStr(item, "text");
                    var val = GetJsonStr(item, "value");
                    var href = GetJsonStr(item, "href");
                    var ctx = GetJsonStr(item, "ctx");
                    var focused = item.TryGetProperty("focused", out var f) && f.ValueKind == JsonValueKind.True;
                    var selected = item.TryGetProperty("selected", out var s) && s.ValueKind == JsonValueKind.True;

                    var optText = string.Empty;
                    if (item.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                    {
                        var list = opts.EnumerateArray()
                            .Where(o => o.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(o.GetString()))
                            .Select(o => o.GetString()!.Trim())
                            .Take(10)
                            .ToList();
                        if (list.Count > 0) optText = " options=[" + string.Join(" | ", list) + "]";
                    }

                    session.WebElements[id] = new WebElementRef(id, tag, role, text, href, val, ctx, selected);

                    var kind = !string.IsNullOrWhiteSpace(role) ? role :
                               tag == "input" && !string.IsNullOrWhiteSpace(type) ? type : tag;
                    var sbLine = new StringBuilder();
                    sbLine.Append('[').Append(id).Append("] ").Append(kind);
                    if (!string.IsNullOrWhiteSpace(text))
                        sbLine.Append(" \"").Append(TextNormalizer.Compact(text, 70)).Append('"');
                    if (!string.IsNullOrWhiteSpace(val) && !val.Equals(text, StringComparison.OrdinalIgnoreCase))
                        sbLine.Append(" val=\"").Append(TextNormalizer.Compact(val, 40)).Append('"');
                    if (!string.IsNullOrWhiteSpace(href))
                        sbLine.Append(" href=").Append(TextNormalizer.Compact(href, 56));
                    if (selected) sbLine.Append(" [selected]");
                    if (focused) sbLine.Append(" [focused]");
                    if (!string.IsNullOrEmpty(optText)) sbLine.Append(optText);
                    if (!string.IsNullOrWhiteSpace(ctx))
                        sbLine.Append(" | ").Append(TextNormalizer.Compact(ctx, 72));
                    lines.Add(sbLine.ToString());
                }
            }

            var sb = new StringBuilder();
            sb.AppendLine($"PAGE: {title}");
            sb.AppendLine($"URL: {url}");
            sb.AppendLine($"STATE: scroll={scrollY}/{maxScrollY} | mediaPlaying={mediaPlaying} | elements={lines.Count}/{total}");
            foreach (var line in lines)
            {
                if (sb.Length + line.Length + 2 > 5400)
                {
                    sb.AppendLine($"... ({lines.Count - sb.ToString().Count(c => c == '\n') + 3} more elements omitted; use web_scroll or web_read)");
                    break;
                }
                sb.AppendLine(line);
            }
            return (true, sb.ToString().Trim());
        }
        catch (JsonException ex)
        {
            return (false, $"Malformed web_inspect payload: {ex.Message}");
        }
    }

    private async Task<(bool Ok, string Text)> InspectMacSnapshotAsync(
        GenericToolSession session, string app, bool includeMenus, CancellationToken ct)
    {
        var res = await SendDeviceAsync(session, "computer.inspect_accessibility", new()
        {
            ["app"] = app,
            ["maxDepth"] = "14",
            ["maxElements"] = "160"
        }, ct);
        if (!res.Success || string.IsNullOrWhiteSpace(res.Message))
            return (false, $"mac_inspect failed for '{app}': {res.Message}");

        try
        {
            var elements = ParseAccessibilityElements(res.Message);
            if (elements.Count == 0)
                return (false, $"mac_inspect returned 0 accessibility elements for '{app}'.");

            session.MacElements.Clear();
            bool IsMenuRole(string role) => role is "AXMenuBar" or "AXMenuBarItem" or "AXMenu" or "AXMenuItem";

            var hasWindowOrControl = elements.Any(e =>
                !e.Role.Equals("AXApplication", StringComparison.OrdinalIgnoreCase) &&
                !IsMenuRole(e.Role) &&
                (e.Actions is { Count: > 0 } || AccessibilityMatcher.IsTextEntryRole(e.Role) ||
                 !string.IsNullOrWhiteSpace(e.Title) || !string.IsNullOrWhiteSpace(e.Description)));

            var showMenus = includeMenus || !hasWindowOrControl;
            var lines = new List<string>();
            var nextId = 1;

            foreach (var e in elements)
            {
                if (!showMenus && IsMenuRole(e.Role)) continue;
                if (e.Role is "AXMenu" or "AXMenuBar") continue;
                var hasLabel = !string.IsNullOrWhiteSpace(e.Title) || !string.IsNullOrWhiteSpace(e.Description) || !string.IsNullOrWhiteSpace(e.Value);
                var hasPress = e.Actions?.Any(a => a.Equals("AXPress", StringComparison.OrdinalIgnoreCase)) == true;
                var isInput = AccessibilityMatcher.IsTextEntryRole(e.Role);
                if (!hasLabel && !hasPress && !isInput) continue;

                var id = nextId++;
                session.MacElements[id] = new MacElementRef(
                    id, e.Role, e.SubRole, e.Title, e.Description, e.Value,
                    hasPress, e.HasBounds, e.X, e.Y, e.Width, e.Height, e.Focused, e.Selected);

                var isPopup = IsPopupElementRole(e.Role, e.SubRole);
                var sbLine = new StringBuilder();
                sbLine.Append('[').Append(id).Append("] ");
                if (isPopup) sbLine.Append("[POPUP] ");
                sbLine.Append(e.Role);
                if (!string.IsNullOrWhiteSpace(e.SubRole) && !e.SubRole.Equals(e.Role, StringComparison.OrdinalIgnoreCase))
                    sbLine.Append('(').Append(TextNormalizer.Compact(e.SubRole, 24)).Append(')');
                if (!string.IsNullOrWhiteSpace(e.Title)) sbLine.Append(" \"").Append(TextNormalizer.Compact(e.Title, 60)).Append('"');
                if (!string.IsNullOrWhiteSpace(e.Description) && !e.Description.Equals(e.Title, StringComparison.OrdinalIgnoreCase))
                    sbLine.Append(" desc=\"").Append(TextNormalizer.Compact(e.Description, 50)).Append('"');
                if (!string.IsNullOrWhiteSpace(e.Value)) sbLine.Append(" val=\"").Append(TextNormalizer.Compact(e.Value, 50)).Append('"');
                if (e.Focused) sbLine.Append(" [focused]");
                if (e.Selected) sbLine.Append(" [selected]");
                if (e.HasBounds && (isInput || hasPress))
                    sbLine.Append($" @({e.X + e.Width / 2},{e.Y + e.Height / 2})");
                lines.Add(sbLine.ToString());
            }

            var sb = new StringBuilder();
            sb.AppendLine($"APP: {app} (elements={lines.Count}, menus={(showMenus ? "shown" : "hidden")})");
            foreach (var line in lines)
            {
                if (sb.Length + line.Length + 2 > 4500) break;
                sb.AppendLine(line);
            }
            return (true, sb.ToString().Trim());
        }
        catch (JsonException ex)
        {
            return (false, $"Malformed mac_inspect payload: {ex.Message}");
        }
    }

    internal static List<AccessibilityElement> ParseAccessibilityElements(string payload)
    {
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Name.Equals("elements", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Array)
                {
                    root = prop.Value;
                    break;
                }
            }
        }

        if (root.ValueKind != JsonValueKind.Array)
            throw new JsonException($"Expected JSON array or object with 'elements', got {root.ValueKind}.");

        return JsonSerializer.Deserialize<List<AccessibilityElement>>(root.GetRawText(), opts)
               ?? new List<AccessibilityElement>();
    }

    private static bool IsPopupElementRole(string? role, string? subRole) =>
        role is "AXSheet" or "AXPopover" or "AXDialog" or "AXSystemDialog" or "AXAlert" or "AXDrawer" ||
        subRole is "AXDialog" or "AXSystemDialog" or "AXFloatingWindow" or "AXSystemFloatingWindow" or "AXSheet" or "AXPopover";

    private static bool IsUniqueMacSelector(GenericToolSession session, MacElementRef target)
    {
        var hasTitle = !string.IsNullOrWhiteSpace(target.Title);
        var hasDesc = !string.IsNullOrWhiteSpace(target.Description);
        if (!hasTitle && !hasDesc) return false;

        var matches = 0;
        foreach (var other in session.MacElements.Values)
        {
            if (!other.Role.Equals(target.Role, StringComparison.OrdinalIgnoreCase)) continue;
            if (hasTitle)
            {
                if (other.Title.Equals(target.Title, StringComparison.OrdinalIgnoreCase))
                    matches++;
            }
            else if (other.Description.Contains(target.Description, StringComparison.OrdinalIgnoreCase))
            {
                matches++;
            }
            if (matches > 1) return false;
        }
        return matches == 1;
    }

    private static void RecordWebAction(
        GenericToolSession session,
        string op,
        Dictionary<string, string> args,
        ActionRisk risk = ActionRisk.Interaction)
    {
        session.RecordedWebActions.Add(new ActionRecord
        {
            Step = session.RecordedWebActions.Count + 1,
            Type = op,
            DispatchedType = op,
            DispatchedArguments = new Dictionary<string, string>(args, StringComparer.OrdinalIgnoreCase),
            Risk = risk,
            Outcome = ActionOutcome.Succeeded,
            AtUtc = DateTime.UtcNow
        });
    }

    private async Task<string> BuildCapabilitySummaryAsync(CancellationToken ct)
    {
        if (_recipes is null) return "(none)";
        var all = await _recipes.ListAsync(ct);
        var items = all
            .Where(r => !r.Draft && !DedicatedToolRecipeIds.Contains(r.Id))
            .OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .Select(r =>
            {
                var ps = string.Join(",", r.Params.Select(p => p.Required ? p.Name + "*" : p.Name));
                var risk = r.Risk == RiskLevels.Irreversible ? " [confirm]" : string.Empty;
                return $"{r.Id}({ps}){risk}";
            });
        return string.Join("; ", items);
    }

    private static string FormatTabList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "No tabs returned.";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("tabs", out var tabs) || tabs.ValueKind != JsonValueKind.Array)
                return json;
            var sb = new StringBuilder("OPEN TABS:\n");
            foreach (var t in tabs.EnumerateArray())
            {
                var id = t.TryGetProperty("id", out var idp) ? idp.ToString() : "?";
                var title = GetJsonStr(t, "title");
                var url = GetJsonStr(t, "url");
                var active = t.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True ? " [ACTIVE]" : string.Empty;
                sb.AppendLine($"- [{id}] {TextNormalizer.Compact(title, 60)} — {TextNormalizer.Compact(url, 80)}{active}");
            }
            return sb.ToString().Trim();
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static string StripControlMarks(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch is '\u200E' or '\u200F' or '\u200B' or '\uFEFF') continue;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    private static bool IsMessageComposerInput(MacElementRef el)
    {
        var combined = StripControlMarks($"{el.Title} {el.Description}");
        if (SearchFieldPattern.IsMatch(combined) && !ComposerFieldPattern.IsMatch(combined))
            return false;
        return ComposerFieldPattern.IsMatch(combined);
    }

    private static bool MatchesContactFields(
        string targetName,
        IReadOnlyList<string>? phones,
        params string?[] fields)
    {
        if (string.IsNullOrWhiteSpace(targetName)) return false;
        var targetNorm = FileContactBook.Normalize(targetName);
        var targetTokens = FileContactBook.Tokenize(targetNorm);
        var phoneTails = (phones ?? Array.Empty<string>())
            .Select(FileContactBook.DigitsOnly)
            .Where(d => d.Length >= 7)
            .Select(d => d.Length > 10 ? d[^10..] : d)
            .ToList();

        foreach (var raw in fields)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var norm = FileContactBook.Normalize(raw);
            if (!string.IsNullOrWhiteSpace(targetNorm) && norm.Contains(targetNorm, StringComparison.Ordinal))
                return true;
            var candTokens = FileContactBook.Tokenize(norm);
            if (targetTokens.Length >= 2 && targetTokens.All(t => candTokens.Any(ct => FileContactBook.TokensFuzzyMatch(t, ct))))
                return true;
            if (targetTokens.Length == 1 && targetTokens[0].Length >= 4 && candTokens.Any(ct => FileContactBook.TokensFuzzyMatch(targetTokens[0], ct)))
                return true;
            if (phoneTails.Count > 0)
            {
                var digits = FileContactBook.DigitsOnly(raw);
                if (phoneTails.Any(tail => digits.Contains(tail, StringComparison.Ordinal)))
                    return true;
            }
        }
        return false;
    }

    private static bool MatchesExpectedContact(GenericToolSession session, params string?[] fields) =>
        MatchesContactFields(session.ExpectedContactName, session.ExpectedContactPhones, fields);

    private static bool IsExpectedContactHeaderVisible(GenericToolSession session) =>
        IsContactNameVisibleInOpenChat(session, session.ExpectedContactName, session.ExpectedContactPhones);

    private static bool IsContactNameVisibleInOpenChat(
        GenericToolSession session,
        string contactName,
        IReadOnlyList<string>? phones = null)
    {
        if (string.IsNullOrWhiteSpace(contactName)) return false;

        foreach (var el in session.MacElements.Values)
        {
            if (IsClearlySearchOrFilterInput(el)) continue;
            if ((el.Selected || el.Role is "AXStaticText" or "AXHeading" or "AXButton") &&
                MatchesContactFields(contactName, phones, el.Title, el.Description, el.Value))
            {
                if (el.Selected || (el.HasBounds && (el.Y < 220 || el.X > 320)) || !el.HasBounds)
                    return true;
            }
        }
        foreach (var el in session.WebElements.Values)
        {
            if (MatchesContactFields(contactName, phones, el.Text, el.Context, el.Value))
                return true;
        }
        return false;
    }

    private static bool IsClearlySearchOrFilterInput(MacElementRef el)
    {
        var title = StripControlMarks(el.Title);
        var desc = StripControlMarks(el.Description);
        var combined = $"{title} {desc}".Trim();
        if (ComposerFieldPattern.IsMatch(combined)) return false;
        if (el.Role.Equals("AXSearchField", StringComparison.OrdinalIgnoreCase) ||
            el.SubRole.Equals("AXSearchField", StringComparison.OrdinalIgnoreCase))
            return true;
        return SearchFieldPattern.IsMatch(combined);
    }

    private static bool IsWebMessageComposer(WebElementRef el)
    {
        if (el.Role.Equals("searchbox", StringComparison.OrdinalIgnoreCase)) return false;
        var combined = StripControlMarks($"{el.Text} {el.Context} {el.Value}");
        if (SearchFieldPattern.IsMatch(combined) && !ComposerFieldPattern.IsMatch(combined))
            return false;
        return ComposerFieldPattern.IsMatch(combined);
    }

    private static bool IsConsequentialWebTarget(WebElementRef el)
    {
        if (el.Tag is "input" && !el.Role.Equals("button", StringComparison.OrdinalIgnoreCase))
            return ConsequentialControl.IsMatch(StripControlMarks(el.Value));
        var isClickable = el.Tag is "button" or "a" or "span" or "div" || el.Role is "button" or "menuitem";
        if (!isClickable) return false;
        var text = StripControlMarks(el.Text);
        var val = StripControlMarks(el.Value);
        return ConsequentialControl.IsMatch(text) || ConsequentialControl.IsMatch(val);
    }

    private Task<NovaCommandResult> SendDeviceAsync(
        GenericToolSession session, string type, Dictionary<string, string> args, CancellationToken ct) =>
        _gateway.SendAsync(session.DeviceId, type, args, ct);

    private static string GetString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() ?? string.Empty
            : string.Empty;

    private static int GetInt(JsonElement obj, string name, int fallback)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var p)) return fallback;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n)) return n;
        if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), out var s)) return s;
        return fallback;
    }

    private static bool GetBool(JsonElement obj, string name, bool defaultValue)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var p)) return defaultValue;
        if (p.ValueKind == JsonValueKind.True) return true;
        if (p.ValueKind == JsonValueKind.False) return false;
        if (p.ValueKind == JsonValueKind.String && bool.TryParse(p.GetString(), out var b)) return b;
        return defaultValue;
    }

    private static string GetJsonStr(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() ?? string.Empty
            : string.Empty;
}
