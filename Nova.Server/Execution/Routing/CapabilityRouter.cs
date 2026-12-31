using System.Text.Json;
using Nova.Server.AI;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Recipes;

namespace Nova.Server.Execution.Routing;

/// <summary>The model's decision: one capability and its arguments, or nothing.</summary>
public sealed class RouteDecision
{
    public required string Goal { get; init; }

    public RecipeDefinition? Recipe { get; init; }

    public IReadOnlyDictionary<string, string> Arguments { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Required parameters the model did not supply (or that were ungrounded).</summary>
    public IReadOnlyList<string> Missing { get; init; } = Array.Empty<string>();

    /// <summary>Arguments proposed by the model that did not appear in the request.</summary>
    public IReadOnlyList<string> RejectedArguments { get; init; } = Array.Empty<string>();

    public string? Reason { get; init; }

    public bool Matched => Recipe is not null;

    public bool Ready => Matched && Missing.Count == 0;
}

/// <summary>
/// One model call maps a request to a declared capability. It never picks a mechanism per
/// step: mechanisms belong to the recipe, which is why the result is deterministic and testable.
/// </summary>
public sealed class CapabilityRouter
{
    private readonly IChatModelProvider _model;

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
    private const int CacheLimit = 200;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, RouteDecision Decision)> _cache = new();

    public CapabilityRouter(IChatModelProvider model) => _model = model;

    /// <summary>Number of model calls avoided by fast routes and the decision cache (diagnostics).</summary>
    public int ModelCallsSaved { get; private set; }

    private static string CacheKey(string goal, IReadOnlyList<RecipeDefinition> available) =>
        goal.Trim().ToLowerInvariant() + "|" + string.Join(',', available.Select(r => r.Id));

    private static RouteDecision Rebind(RouteDecision cached, string goal) => new()
    {
        Goal = goal,
        Recipe = cached.Recipe,
        Arguments = cached.Arguments,
        Missing = cached.Missing,
        RejectedArguments = cached.RejectedArguments,
        Reason = cached.Reason
    };

    public async Task<RouteDecision> RouteAsync(
        string goal,
        IReadOnlyList<RecipeDefinition> recipes,
        CancellationToken cancellationToken = default)
    {
        var available = recipes
            .Where(recipe => !recipe.Draft)
            .OrderBy(recipe => recipe.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Cheap deterministic path: the user typed the capability's name exactly and it
        // needs no arguments. No reason to spend a model call on that.
        var exact = available.FirstOrDefault(recipe =>
            (recipe.Id.Equals(goal.Trim(), StringComparison.OrdinalIgnoreCase) ||
             recipe.Title.Equals(goal.Trim(), StringComparison.OrdinalIgnoreCase)) &&
            !recipe.Params.Any(parameter => parameter.Required));

        if (exact is not null)
            return new RouteDecision
            {
                Goal = goal,
                Recipe = exact,
                Reason = "exact id or title match"
            };

        if (available.Count == 0)
            return new RouteDecision { Goal = goal, Reason = "no capabilities are available" };

        var fast = FastRoutes.TryMatch(goal, available);
        if (fast is not null)
        {
            ModelCallsSaved++;
            return fast;
        }

        var key = CacheKey(goal, available);
        if (_cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < CacheLifetime)
        {
            ModelCallsSaved++;
            return Rebind(hit.Decision, goal);
        }

        var (system, message) = BuildPrompt(goal, available);

        string response;
        try
        {
            response = await _model.GetResponseAsync(system, message, null, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RouteDecision { Goal = goal, Reason = "router model call failed: " + ex.Message };
        }

        var decision = Parse(goal, response, available);

        // Only remember real model answers; a parse failure must be retried, not cached.
        var cacheable = PlannerResponseParser.ExtractFirstObject(response, out _) is not null &&
                        decision.Reason?.StartsWith("invalid JSON", StringComparison.OrdinalIgnoreCase) != true;
        if (cacheable)
        {
            if (_cache.Count >= CacheLimit) _cache.Clear();
            _cache[key] = (DateTime.UtcNow, decision);
        }

        return decision;
    }

    internal static RouteDecision Parse(
        string goal,
        string? response,
        IReadOnlyList<RecipeDefinition> available)
    {
        var json = PlannerResponseParser.ExtractFirstObject(response, out var error);
        if (json is null) return NoMatch(goal, error);

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return NoMatch(goal, "the reply was not a JSON object");

            var id = FindString(root, "recipe") ?? FindString(root, "id");
            var reason = FindString(root, "reason");

            if (string.IsNullOrWhiteSpace(id))
                return NoMatch(goal, reason ?? "no capability matched");

            var recipe = available.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));

            if (recipe is null)
                return NoMatch(goal, $"the model chose an unknown capability '{id}'");

            var arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (TryGetObject(root, "arguments", out var argumentObject) ||
                TryGetObject(root, "args", out argumentObject))
            {
                foreach (var property in argumentObject.EnumerateObject())
                    arguments[property.Name] = ValueAsString(property.Value);
            }

            var rejected = SlotProvenance.Filter(goal, recipe, arguments);

            var missing = recipe.Params
                .Where(parameter => parameter.Required && !arguments.ContainsKey(parameter.Name))
                .Select(parameter => parameter.Name)
                .ToList();

            return new RouteDecision
            {
                Goal = goal,
                Recipe = recipe,
                Arguments = arguments,
                Missing = missing,
                RejectedArguments = rejected,
                Reason = rejected.Count > 0 && missing.Count > 0
                    ? $"model proposed ungrounded value(s) for {string.Join(", ", rejected)}"
                    : reason
            };
        }
        catch (JsonException ex)
        {
            return NoMatch(goal, "invalid JSON: " + ex.Message);
        }
    }

    private static (string System, string Message) BuildPrompt(
        string goal,
        IReadOnlyList<RecipeDefinition> recipes)
    {
        const string system =
            "You are a capability router. You do not perform the task yourself.\n" +
            "Pick one capability only if the request asks for that capability's action and\n" +
            "the capability can accomplish the ENTIRE request by itself.\n" +
            "A partial match is not a match: opening an app or site is not playing, writing, clicking,\n" +
            "or submitting inside it; searching the web is not doing a task inside a website.\n" +
            "Use workspace.summary whenever the user asks what they are currently doing, working on, have open (apps, windows, websites/tabs), asks 'where were we', or wants a briefing of their computer.\n" +
            "Use draft.email when the user asks to draft or write an email (never sends); use draft.message when the user asks to draft a text/chat/WhatsApp/Slack message (never sends); use draft.reply when drafting a reply.\n" +
            "Use screen.record when the user asks to record their screen or record a video for N seconds.\n" +
            "Use math.calculate ONLY for direct numeric arithmetic expressions copied verbatim from the request (e.g. 12*8-9+223, 15% of 240, square root of 144, 2 to the power of 16). Never invent conversion constants for math.calculate.\n" +
            "Use reason.solve for symbolic math (integrals, derivatives, algebra, equations), unit conversions, date calculations (e.g. days until a date), coding/logic problems, and concise summaries or explanations of general knowledge topics that need no app, browser, or computer inspection.\n" +
            "Never use reason.solve when the user asks about their live computer/workspace/apps/tabs, or asks to open an app/website, click, play media, or operate their Mac.\n" +
            "Use web.answer (headless lookup) for live factual questions (what/who/when/how many/check info) that require looking up real-world facts, NOT unit conversions or date math.\n" +
            "Use web.search only when the user explicitly asks to search the web or google in a browser.\n" +
            "Use url.open only when the request contains a real URL or domain with a dot (e.g. example.com).\n" +
            "For notes.create, put the note content in 'body', and include 'title' only when the user explicitly specifies a title (otherwise omit 'title').\n" +
            "Do not invent parameter values such as URLs, emails, names, or queries. Use only\n" +
            "values that appear in the request, lightly normalised. If the capability clearly\n" +
            "matches but a required value is missing, choose it and omit that value.\n" +
            "If no capability's action matches, return recipe null.\n" +
            "Return exactly one JSON object and nothing outside it.";

        var catalogue = string.Join('\n', recipes.Select(Describe).Take(80));

        var message =
            $"User request:\n{goal}\n\n" +
            $"Capabilities:\n{catalogue}\n\n" +
            "Examples:\n" +
            "- \"open github.com\" -> {\"recipe\":\"url.open\",\"arguments\":{\"url\":\"github.com\"}}\n" +
            "- \"convert 5 meters to feet\" -> {\"recipe\":\"reason.solve\",\"arguments\":{\"problem\":\"convert 5 meters to feet\"}}\n" +
            "- \"summarize how photosynthesis works in two sentences\" -> {\"recipe\":\"reason.solve\",\"arguments\":{\"problem\":\"summarize how photosynthesis works in two sentences\"}}\n" +
            "- \"send a notification\" -> {\"recipe\":\"system.notification\",\"arguments\":{}}\n" +
            "- \"play chess for me\" -> {\"recipe\":null,\"reason\":\"no capability plays chess\"}\n" +
            "- \"do a barrel roll\" -> {\"recipe\":null,\"reason\":\"no matching capability\"}\n\n" +
            "Reply with exactly one JSON object:\n" +
            "{\"recipe\":\"<capability id>\",\"arguments\":{\"<name>\":\"<value>\"},\"confidence\":0.0,\"reason\":\"<short>\"}\n" +
            "If nothing fits: {\"recipe\":null,\"reason\":\"<why>\"}";

        return (system, message);
    }

    private static string Describe(RecipeDefinition recipe)
    {
        var parameters = recipe.Params.Count == 0
            ? "no parameters"
            : "parameters: " + string.Join(", ", recipe.Params.Select(parameter =>
                $"{parameter.Name} ({parameter.Type}{(parameter.Required ? ", required" : string.Empty)})"));

        var app = string.IsNullOrWhiteSpace(recipe.App) ? "none" : recipe.App;

        return $"- {recipe.Id} — {recipe.Title}. app: {app}. risk: {recipe.Risk}. {parameters}";
    }

    private static RouteDecision NoMatch(string goal, string reason) =>
        new() { Goal = goal, Reason = reason };

    private static string? FindString(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String)
                return property.Value.GetString();

        return null;
    }

    private static bool TryGetObject(JsonElement root, string name, out JsonElement value)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.Object)
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string ValueAsString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.Null => string.Empty,
        _ => value.GetRawText()
    };
}
