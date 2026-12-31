using System.Text.RegularExpressions;

namespace Nova.Server.Execution.Recipes;

/// <summary>
/// A recipe is a typed sequence of steps. The same document is used in two states:
///
///   trace  — concrete arguments recorded from a run that actually worked
///   recipe — {{slots}} instead of literals, plus pre/post conditions
///
/// Promotion from trace to recipe is mechanical: replace literals with slots and add
/// checks. There is no second format to invent later.
/// </summary>
public sealed class RecipeDefinition
{
    public int SchemaVersion { get; set; } = 1;

    /// <summary>Stable dotted id, e.g. "whatsapp.create_group".</summary>
    public string Id { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    /// <summary>App this recipe drives. Empty for recipes composed only of other recipes.</summary>
    public string App { get; set; } = string.Empty;

    /// <summary>safe | reversible | irreversible. Irreversible needs approval before running.</summary>
    public string Risk { get; set; } = RiskLevels.Safe;

    /// <summary>Learned recipes start as drafts: the router never offers them, a human promotes them.</summary>
    public bool Draft { get; set; }

    /// <summary>
    /// True when this recipe cannot prove its outcome from the world (for example a
    /// notification that leaves no readable state). It still runs, but it is never
    /// reported as verified.
    /// </summary>
    public bool Unverifiable { get; set; }

    /// <summary>
    /// Present only when this recipe was learned from a single-app accessibility run.
    /// It lets the old capability API read the same document without a second store.
    /// </summary>
    public RecipeOrigin? Origin { get; set; }

    public List<RecipeParam> Params { get; set; } = new();

    /// <summary>Must hold before the first step. Replay is refused otherwise.</summary>
    public List<RecipeCheck> Pre { get; set; } = new();

    public List<RecipeStep> Steps { get; set; } = new();

    /// <summary>Must hold at the end for the run to be reported as done.</summary>
    public List<RecipeCheck> Post { get; set; } = new();

    public RecipeStats Stats { get; set; } = new();

    public double SuccessRate => Stats.Runs == 0 ? 0 : (double)Stats.Successes / Stats.Runs;

    /// <summary>Returns a copy with every {{slot}} resolved, used when recording a trace.</summary>
    public RecipeDefinition Bind(RecipeBindings bindings) => new()
    {
        SchemaVersion = SchemaVersion,
        Id = Id,
        Title = Title,
        App = App,
        Risk = Risk,
        Draft = Draft,
        Unverifiable = Unverifiable,
        Origin = Origin,
        Params = Params,
        Pre = Pre.Select(check => check.Bind(bindings)).ToList(),
        Steps = Steps.Select(step => step.Bind(bindings)).ToList(),
        Post = Post.Select(check => check.Bind(bindings)).ToList(),
        Stats = Stats
    };
}

/// <summary>
/// Metadata for a recipe that came from a single-app accessibility capability. The recipe
/// document itself is canonical; this only carries fields the old capability API needs.
/// </summary>
public sealed class RecipeOrigin
{
    public const string AppCapability = "app-capability";

    public string Kind { get; set; } = AppCapability;

    public string Application { get; set; } = string.Empty;

    public string BundleId { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    /// <summary>The semantic action key used by the single-app path (e.g. send_message).</summary>
    public string Action { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public double Confidence { get; set; }

    public bool RequiresVisualConfirmation { get; set; }

    public DateTime UpdatedAt { get; set; }

    /// <summary>Input values used when the capability was learned, kept for the legacy reader.</summary>
    public Dictionary<string, string> Arguments { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

public static class RiskLevels
{
    public const string Safe = "safe";
    public const string Reversible = "reversible";
    public const string Irreversible = "irreversible";
}

public sealed class RecipeParam
{
    public string Name { get; set; } = string.Empty;

    /// <summary>string | number | bool | string[].</summary>
    public string Type { get; set; } = "string";

    public bool Required { get; set; }

    public string? Default { get; set; }

    /// <summary>When true (default), a supplied argument must appear in the user's request.</summary>
    public bool Grounded { get; set; } = true;
}

public sealed class RecipeStats
{
    public int Runs { get; set; }
    public int Successes { get; set; }
    public DateTime? LastRunAt { get; set; }
    public long LastDurationMs { get; set; }
}

/// <summary>One primitive operation, executed by exactly one mechanism.</summary>
public sealed class RecipeStep
{
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// Either <see cref="Call"/> (compose another recipe) or <see cref="Mechanism"/>.
    /// Never both.
    /// </summary>
    public string? Call { get; set; }

    /// <summary>url | cli | applescript | shortcut | ax | agent.</summary>
    public string? Mechanism { get; set; }

    public string? Op { get; set; }

    /// <summary>When set, the mechanism's value is bound to this name for later steps.</summary>
    public string? Output { get; set; }

    public Dictionary<string, string> Args { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// macOS permission this step needs: automation | screen-recording | accessibility.
    /// Empty means no special permission. Declared by the recipe, never guessed.
    /// </summary>
    public string? Permission { get; set; }

    /// <summary>Target bundle id for an automation permission, e.g. com.apple.Music.</summary>
    public string? Target { get; set; }

    /// <summary>Checked right after this step's mechanism reports success.</summary>
    public RecipeCheck? Post { get; set; }

    /// <summary>A critical failure ends the recipe even if OnFail says otherwise.</summary>
    public bool Critical { get; set; }

    /// <summary>abort | skip | replan | ax-fallback.</summary>
    public string OnFail { get; set; } = OnFailActions.Abort;

    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// False for a step whose repeated execution can duplicate or toggle a real effect
    /// (creating a note, sending a notification, opening a compose window). Such a step
    /// is never retried by the repair loop.
    /// </summary>
    public bool Idempotent { get; set; } = true;

    public RecipeStep Bind(RecipeBindings bindings) => Bind(bindings, escapeAppleScript: false);

    public RecipeStep Bind(RecipeBindings bindings, bool escapeAppleScript) => new()
    {
        Id = Id,
        Call = Call,
        Mechanism = Mechanism,
        Op = Op,
        Output = Output,
        Args = Args.ToDictionary(
            kv => kv.Key,
            kv => escapeAppleScript && kv.Key.Equals("script", StringComparison.OrdinalIgnoreCase)
                ? bindings.ResolveAppleScript(kv.Value)
                : bindings.Resolve(kv.Value),
            StringComparer.OrdinalIgnoreCase),
        Permission = Permission,
        Target = Target,
        Post = Post?.Bind(bindings),
        Critical = Critical,
        OnFail = OnFail,
        TimeoutSeconds = TimeoutSeconds,
        Idempotent = Idempotent
    };
}

public static class OnFailActions
{
    public const string Abort = "abort";
    public const string Skip = "skip";
    public const string Replan = "replan";
    public const string AxFallback = "ax-fallback";
}

/// <summary>A predicate over the world, used for preconditions and postconditions.</summary>
public sealed class RecipeCheck
{
    public string Check { get; set; } = string.Empty;

    public Dictionary<string, string> Args { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Override the generic message shown when this check fails.</summary>
    public string? Message { get; set; }

    public RecipeCheck Bind(RecipeBindings bindings) => new()
    {
        Check = Check,
        Args = Args.ToDictionary(kv => kv.Key, kv => bindings.Resolve(kv.Value), StringComparer.OrdinalIgnoreCase),
        Message = Message
    };
}

/// <summary>Parameter values for one run. Resolves {{name}} placeholders.</summary>
public sealed class RecipeBindings
{
    private static readonly Regex Slot = new(@"\{\{\s*([A-Za-z0-9_\-]+)\s*\}\}", RegexOptions.Compiled);

    private readonly Dictionary<string, string> _values;

    public RecipeBindings(IEnumerable<KeyValuePair<string, string>>? values = null)
    {
        _values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (values is null) return;
        foreach (var pair in values) _values[pair.Key] = pair.Value;
    }

    public IReadOnlyDictionary<string, string> Values => _values;

    public bool TryGet(string name, out string value) => _values.TryGetValue(name, out value!);

    public void Set(string name, string value) => _values[name] = value;

    public string Resolve(string template) =>
        Slot.Replace(template, match =>
            _values.TryGetValue(match.Groups[1].Value, out var value) ? value : match.Value);

    /// <summary>
    /// Resolves slots for an AppleScript source string. Values are escaped so a quote or
    /// backslash in a name cannot break out of the literal or append AppleScript.
    /// </summary>
    public string ResolveAppleScript(string template) =>
        Slot.Replace(template, match =>
            _values.TryGetValue(match.Groups[1].Value, out var value)
                ? EscapeAppleScript(value)
                : match.Value);

    public static string EscapeAppleScript(string? value) =>
        (value ?? string.Empty)
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);

    public RecipeBindings Merge(IReadOnlyDictionary<string, string> overrides)
    {
        var merged = new RecipeBindings(_values);
        foreach (var pair in overrides) merged._values[pair.Key] = pair.Value;
        return merged;
    }
}
