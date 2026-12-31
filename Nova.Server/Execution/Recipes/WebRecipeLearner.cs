using System.Text.RegularExpressions;
using Nova.Core.Computer;
using Nova.Server.AI.Agent.Engine;

namespace Nova.Server.Execution.Recipes;

/// <summary>
/// Builds a parameterized draft recipe from a clean, verified browser-DOM run and saves it
/// into the single canonical <see cref="IRecipeStore"/>. After 2 stable successful traces,
/// <see cref="RecipeLearningService"/> auto-promotes safe/reversible drafts automatically.
/// Zero site-specific or app-specific hardcoding: every recipe is derived purely from the
/// live URL host, stable DOM labels, and user-provided parameters observed during the run.
/// </summary>
public static class WebRecipeLearner
{
    public const string WebOriginKind = "learned-web";

    private static readonly HashSet<string> LearnableWebOps = new(StringComparer.OrdinalIgnoreCase)
    {
        "web.navigate", "web.type", "web.click", "web.read", "web.back"
    };

    private static readonly Regex ConsequentialClickText = new(
        @"\b(?:send|post|publish|delete|remove|buy|purchase|checkout|pay|order|confirm|transfer|unsubscribe|submit\s+order|place\s+order)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Attempts to distill a clean web-DOM run into a draft <see cref="RecipeDefinition"/>.
    /// Returns <c>null</c> if the run had consequential actions, no replayable DOM steps,
    /// unparameterized literal typing, or no observable postcondition.
    /// </summary>
    public static RecipeDefinition? TryBuildDraft(
        string originalGoal,
        string actionName,
        IReadOnlyList<ActionRecord> ledger,
        IReadOnlyDictionary<string, string> inputs,
        AccessibilityObservation finalObservation)
    {
        var succeeded = ledger
            .Where(r => r.Outcome == ActionOutcome.Succeeded)
            .ToList();
        if (succeeded.Count == 0) return null;

        // Collect dispatched web.* steps and ensure no non-web or consequential side effects occurred.
        var webActions = new List<(string Op, Dictionary<string, string> Args, ActionRisk Risk)>();
        string? observedHost = null;

        foreach (var rec in succeeded)
        {
            var op = !string.IsNullOrWhiteSpace(rec.DispatchedType) ? rec.DispatchedType : rec.Type;
            if (!LearnableWebOps.Contains(op)) return null;

            if (rec.Risk == ActionRisk.NonIdempotent && !op.Equals("web.type", StringComparison.OrdinalIgnoreCase))
                return null;

            var args = rec.DispatchedArguments.Count > 0
                ? new Dictionary<string, string>(rec.DispatchedArguments, StringComparer.OrdinalIgnoreCase)
                : ExtractStringArgs(rec.Action);

            if (op.Equals("web.navigate", StringComparison.OrdinalIgnoreCase) &&
                args.TryGetValue("url", out var navUrl) &&
                TryExtractHost(navUrl, out var navHost))
            {
                observedHost ??= navHost;
            }

            webActions.Add((op.ToLowerInvariant(), args, rec.Risk));
        }

        if (webActions.Count < 2) return null;

        // Derive host from final observation if not seen in web.navigate (e.g. already on site).
        if (string.IsNullOrWhiteSpace(observedHost))
        {
            var finalUrl = finalObservation.Elements
                .FirstOrDefault(e => string.Equals(e.SubRole, "dom:url", StringComparison.OrdinalIgnoreCase) ||
                                     (e.Role.Equals("AXWindow", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(e.Value)))
                ?.Value;
            if (!TryExtractHost(finalUrl, out observedHost)) return null;
        }

        // Convert concrete web.* commands into replayable, parameterized device steps.
        // Never persist ephemeral DOM ids (data-nova-id) because they change across page loads.
        var steps = new List<RecipeStep>();
        var usedParams = new Dictionary<string, RecipeParam>(StringComparer.OrdinalIgnoreCase);
        var hasMutation = false;

        for (var i = 0; i < webActions.Count; i++)
        {
            var (op, rawArgs, _) = webActions[i];
            var stepArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (op == "web.navigate")
            {
                if (!rawArgs.TryGetValue("url", out var url) || string.IsNullOrWhiteSpace(url)) return null;
                stepArgs["url"] = ParameterizeValue(url, inputs, usedParams);
                stepArgs["newTab"] = "false";
            }
            else if (op == "web.type")
            {
                var typed = rawArgs.GetValueOrDefault("value") ?? rawArgs.GetValueOrDefault("text") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(typed)) return null;

                // Typed text must correspond to a user parameter so we don't hardcode a single query.
                var parameterized = ParameterizeValue(typed, inputs, usedParams);
                if (!parameterized.Contains("{{", StringComparison.Ordinal)) return null;

                stepArgs["value"] = parameterized;
                stepArgs["replace"] = rawArgs.GetValueOrDefault("replace") ?? "true";
                stepArgs["submit"] = rawArgs.GetValueOrDefault("submit") ?? "true";
                hasMutation = true;
            }
            else if (op == "web.click")
            {
                var text = (rawArgs.GetValueOrDefault("text") ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(text)) return null;
                if (ConsequentialClickText.IsMatch(text)) return null;

                // Drop ephemeral 'id'; match by text (parameterized if it contains a user input).
                stepArgs["text"] = ParameterizeValue(text, inputs, usedParams);
                hasMutation = true;
            }
            else if (op == "web.read")
            {
                stepArgs["maxChars"] = rawArgs.GetValueOrDefault("maxChars") ?? "8000";
            }

            steps.Add(new RecipeStep
            {
                Id = $"step_{i + 1}_{op.Replace("web.", "", StringComparison.Ordinal)}",
                Mechanism = "device",
                Op = op,
                Output = op == "web.read" ? "pageText" : null,
                Args = stepArgs,
                Idempotent = true,
                TimeoutSeconds = 15
            });
        }

        // Build an independent observable postcondition from the final verified observation.
        var mediaPlaying = finalObservation.Elements.Any(e =>
            e.Description.Contains("media playing", StringComparison.OrdinalIgnoreCase) ||
            e.Description.Contains("video playing", StringComparison.OrdinalIgnoreCase));

        var post = new List<RecipeCheck>();
        if (steps[^1].Op == "web.read")
        {
            post.Add(new RecipeCheck
            {
                Check = "not_empty",
                Args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["text"] = "{{pageText}}" }
            });
        }
        else
        {
            var checkArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["urlContains"] = observedHost!
            };
            if (mediaPlaying)
                checkArgs["mediaPlaying"] = "true";
            else if (usedParams.Count == 1)
                checkArgs["titleContains"] = "{{" + usedParams.Keys.First() + "}}";

            post.Add(new RecipeCheck
            {
                Check = "web_state_match",
                Args = checkArgs
            });
        }

        var hostSlug = Slug(observedHost!);
        var actionSlug = Slug(string.IsNullOrWhiteSpace(actionName) ? InferActionSlug(steps, mediaPlaying) : actionName);
        if (hostSlug.Length == 0 || actionSlug.Length == 0) return null;

        var id = $"learned.web.{hostSlug}.{actionSlug}";
        var title = BuildTitle(observedHost!, actionSlug, usedParams.Keys);

        return new RecipeDefinition
        {
            SchemaVersion = 1,
            Id = id,
            Title = title,
            App = string.Empty,
            Risk = hasMutation ? RiskLevels.Reversible : RiskLevels.Safe,
            Draft = true,
            Unverifiable = false,
            Origin = new RecipeOrigin
            {
                Kind = WebOriginKind,
                Application = observedHost!,
                Action = actionSlug,
                Description = TextNormalizer.Compact(originalGoal, 160),
                Confidence = 0.80,
                UpdatedAt = DateTime.UtcNow,
                Arguments = inputs.ToDictionary(k => k.Key, k => k.Value, StringComparer.OrdinalIgnoreCase)
            },
            Params = usedParams.Values.ToList(),
            Pre = new List<RecipeCheck>(),
            Steps = steps,
            Post = post
        };
    }

    /// <summary>
    /// Saves the learned web draft (preserving an existing promotion if already promoted),
    /// records a successful trace, and auto-promotes once 2 stable traces exist.
    /// </summary>
    public static async Task<RecipeDefinition> RecordAndMaybePromoteAsync(
        RecipeDefinition draft,
        IRecipeStore recipes,
        ITraceStore traces,
        CancellationToken cancellationToken = default)
    {
        var existing = await recipes.GetAsync(draft.Id, cancellationToken);
        if (existing is { Draft: false })
        {
            // Preserve an existing promotion and cumulative stats.
            draft.Draft = false;
            draft.Stats = existing.Stats;
        }
        else if (existing is not null)
        {
            draft.Stats = existing.Stats;
        }

        await recipes.SaveAsync(draft, cancellationToken);

        await traces.RecordAsync(new RecipeTrace
        {
            RecipeId = draft.Id,
            Ok = true,
            DurationMs = 0,
            Recipe = draft
        }, cancellationToken);

        var learner = new RecipeLearningService(traces, recipes);
        var promoted = await learner.TryPromoteAsync(draft.Id, cancellationToken);
        return promoted ?? draft;
    }

    private static string ParameterizeValue(
        string value,
        IReadOnlyDictionary<string, string> inputs,
        Dictionary<string, RecipeParam> usedParams)
    {
        foreach (var pair in inputs)
        {
            var raw = (pair.Value ?? string.Empty).Trim();
            if (raw.Length < 2) continue;

            if (string.Equals(value, raw, StringComparison.OrdinalIgnoreCase) ||
                value.Contains(raw, StringComparison.OrdinalIgnoreCase))
            {
                var paramName = Slug(pair.Key);
                if (paramName.Length == 0) paramName = "query";
                usedParams.TryAdd(paramName, new RecipeParam { Name = paramName, Type = "string", Required = true });
                return "{{" + paramName + "}}";
            }
        }
        return value;
    }

    private static Dictionary<string, string> ExtractStringArgs(Nova.Server.AI.Agent.NovaAgentAction action)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in action.Arguments)
        {
            if (kv.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                dict[kv.Key] = kv.Value.GetString() ?? string.Empty;
        }
        return dict;
    }

    private static bool TryExtractHost(string? url, out string? host)
    {
        host = null;
        if (string.IsNullOrWhiteSpace(url)) return false;
        var trimmed = url.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            trimmed = "https://" + trimmed;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            return false;
        var h = uri.Host.ToLowerInvariant();
        if (h.StartsWith("www.", StringComparison.Ordinal)) h = h[4..];
        if (!h.Contains('.')) return false;
        host = h;
        return true;
    }

    private static string InferActionSlug(List<RecipeStep> steps, bool mediaPlaying)
    {
        if (mediaPlaying) return "play";
        if (steps.Any(s => s.Op == "web.read")) return "read";
        if (steps.Any(s => s.Op == "web.type")) return "search";
        return "workflow";
    }

    private static string BuildTitle(string host, string actionSlug, IEnumerable<string> paramNames)
    {
        var p = string.Join(", ", paramNames.Select(n => "{{" + n + "}}"));
        return string.IsNullOrWhiteSpace(p)
            ? $"{actionSlug.Replace('_', ' ')} on {host}"
            : $"{actionSlug.Replace('_', ' ')} ({p}) on {host}";
    }

    private static string Slug(string value)
    {
        var s = Regex.Replace((value ?? string.Empty).Trim().ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
        return s.Length > 36 ? s[..36].TrimEnd('_') : s;
    }
}
