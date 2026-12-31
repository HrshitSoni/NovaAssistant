using System.Diagnostics;
using Nova.Server.AI.Agent.Engine;

namespace Nova.Server.Execution.Recipes;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

/// <summary>Seam for tests: nothing in the runner spawns a process directly.</summary>
public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(
        string file,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}

public sealed class SystemProcessRunner : IProcessRunner
{
    public async Task<ProcessResult> RunAsync(
        string file,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = file,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            return new ProcessResult(-1, string.Empty, $"Failed to start {file}.", false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token);

            return new ProcessResult(
                process.ExitCode,
                (await stdout).Trim(),
                (await stderr).Trim(),
                false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }

            if (cancellationToken.IsCancellationRequested) throw;

            return new ProcessResult(-1, string.Empty, $"Timed out after {timeout.TotalSeconds:0}s.", true);
        }
    }
}

/// <summary>
/// One way of doing something on the Mac. Mechanisms are dumb: they know their own
/// operation, never the app and never the intent.
/// </summary>
public interface IMechanism
{
    string Name { get; }

    Task<StepResult> ExecuteAsync(
        RecipeStep step,
        RecipeBindings bindings,
        CancellationToken cancellationToken);
}

public sealed class MechanismRegistry
{
    private readonly Dictionary<string, IMechanism> _byName;

    public MechanismRegistry(IEnumerable<IMechanism> mechanisms)
    {
        _byName = new Dictionary<string, IMechanism>(StringComparer.OrdinalIgnoreCase);
        foreach (var mechanism in mechanisms) _byName[mechanism.Name] = mechanism;
    }

    public IReadOnlyCollection<string> Names => _byName.Keys;

    public IMechanism? Find(RecipeStep step) =>
        step.Mechanism is not null && _byName.TryGetValue(step.Mechanism, out var mechanism)
            ? mechanism
            : null;
}

internal static class StepArguments
{
    public static string? Get(RecipeStep step, string key) =>
        step.Args.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    public static IReadOnlyList<string> Split(RecipeStep step, string key) =>
        Get(step, key) is { } raw
            ? raw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : Array.Empty<string>();
}

/// <summary>Tier 1: hand the URL to LaunchServices.</summary>
public sealed class UrlMechanism : IMechanism
{
    private readonly IProcessRunner _runner;

    public UrlMechanism(IProcessRunner runner) => _runner = runner;

    public string Name => "url";

    public async Task<StepResult> ExecuteAsync(
        RecipeStep step,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        if (StepArguments.Get(step, "url") is not { } rawUrl)
            return StepResult.Failure("url mechanism requires a 'url' argument");

        var url = Normalize(rawUrl);

        var result = await _runner.RunAsync(
            "/usr/bin/open",
            new[] { url },
            TimeSpan.FromSeconds(step.TimeoutSeconds),
            cancellationToken);

        return result.ExitCode == 0 && !result.TimedOut
            ? StepResult.Success($"opened {url}")
            : StepResult.Failure($"open failed: {Describe(result)}");
    }

    internal static string Describe(ProcessResult result) =>
        string.IsNullOrWhiteSpace(result.StdErr) ? $"exit {result.ExitCode}" : result.StdErr;

    /// <summary>
    /// "github.com" becomes "https://github.com"; spaces become %20. Scheme-qualified values
    /// (tel:, mailto:, sms:, shortcuts:) are left alone.
    /// </summary>
    internal static string Normalize(string url)
    {
        var value = url.Trim().Replace(" ", "%20", StringComparison.Ordinal);

        return System.Text.RegularExpressions.Regex.IsMatch(value, @"^[a-zA-Z][a-zA-Z0-9+.\-]*:")
            ? value
            : "https://" + value;
    }
}

/// <summary>Tier 4: run a binary. "args" is pipe-separated, e.g. "-a|Safari".</summary>
public sealed class CliMechanism : IMechanism
{
    private readonly IProcessRunner _runner;

    public CliMechanism(IProcessRunner runner) => _runner = runner;

    public string Name => "cli";

    public async Task<StepResult> ExecuteAsync(
        RecipeStep step,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        if (StepArguments.Get(step, "file") is not { } file)
            return StepResult.Failure("cli mechanism requires a 'file' argument");

        var result = await _runner.RunAsync(
            file,
            StepArguments.Split(step, "args"),
            TimeSpan.FromSeconds(step.TimeoutSeconds),
            cancellationToken);

        return result.ExitCode == 0 && !result.TimedOut
            ? StepResult.Success(Truncate(result.StdOut.Length > 0 ? result.StdOut : $"exit 0 from {file}"), result.StdOut)
            : StepResult.Failure($"{file} failed: {UrlMechanism.Describe(result)}");
    }

    private static string Truncate(string value) => value.Length <= 300 ? value : value[..300] + "…";
}

/// <summary>Tier 2: AppleScript / JXA through osascript.</summary>
public sealed class AppleScriptMechanism : IMechanism
{
    private readonly IProcessRunner _runner;

    public AppleScriptMechanism(IProcessRunner runner) => _runner = runner;

    public string Name => "applescript";

    public async Task<StepResult> ExecuteAsync(
        RecipeStep step,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        if (StepArguments.Get(step, "script") is not { } script)
            return StepResult.Failure("applescript mechanism requires a 'script' argument");

        var result = await _runner.RunAsync(
            "/usr/bin/osascript",
            new[] { "-e", script },
            TimeSpan.FromSeconds(step.TimeoutSeconds),
            cancellationToken);

        if (result.TimedOut)
            return StepResult.Failure(
                "osascript did not answer in time — macOS is probably showing a permission " +
                "prompt. Approve it in System Settings > Privacy & Security > Automation, then run again.");

        if (LooksLikeAutomationDenial(result.StdErr))
        {
            var target = string.IsNullOrWhiteSpace(step.Target) ? "the target app" : step.Target;
            return StepResult.Failure(
                $"macOS denied Automation access to {target}. Open System Settings > " +
                "Privacy & Security > Automation, enable it for the app running Nova, then run again.");
        }

        return result.ExitCode == 0 && !result.TimedOut
            ? StepResult.Success(string.IsNullOrWhiteSpace(result.StdOut) ? "osascript ok" : result.StdOut, result.StdOut)
            : StepResult.Failure($"osascript failed: {UrlMechanism.Describe(result)}");
    }

    private static bool LooksLikeAutomationDenial(string stderr) =>
        stderr.Contains("-1743", StringComparison.Ordinal) ||
        stderr.Contains("Not authorized to send Apple events", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Tier 3: run a Shortcut by name. This is the universal adapter for apps with no API.</summary>
public sealed class ShortcutMechanism : IMechanism
{
    private readonly IProcessRunner _runner;

    public ShortcutMechanism(IProcessRunner runner) => _runner = runner;

    public string Name => "shortcut";

    public async Task<StepResult> ExecuteAsync(
        RecipeStep step,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        if (StepArguments.Get(step, "name") is not { } name)
            return StepResult.Failure("shortcut mechanism requires a 'name' argument");

        var arguments = new List<string> { "run", name };
        if (StepArguments.Get(step, "input") is { } input)
        {
            arguments.Add("-i");
            arguments.Add(input);
        }

        var result = await _runner.RunAsync(
            "/usr/bin/shortcuts",
            arguments,
            TimeSpan.FromSeconds(step.TimeoutSeconds),
            cancellationToken);

        return result.ExitCode == 0 && !result.TimedOut
            ? StepResult.Success(string.IsNullOrWhiteSpace(result.StdOut) ? $"ran shortcut '{name}'" : result.StdOut, result.StdOut)
            : StepResult.Failure($"shortcut '{name}' failed: {UrlMechanism.Describe(result)}");
    }
}

/// <summary>
/// Tier 5: run one of the device's own commands (Bluetooth, input, window state)
/// through the live MacAgent. Unlike accessibility, the command is not tied to an AX
/// tree; the device owns the implementation and its result.
/// </summary>
public sealed class DeviceMechanism : IMechanism
{
    private readonly IDeviceCommandGateway _gateway;

    public DeviceMechanism(IDeviceCommandGateway gateway) => _gateway = gateway;

    public string Name => "device";

    public async Task<StepResult> ExecuteAsync(
        RecipeStep step,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        if (!bindings.TryGet("deviceId", out var deviceId) || string.IsNullOrWhiteSpace(deviceId))
            return StepResult.Failure("device mechanism requires a 'deviceId' binding");

        if (string.IsNullOrWhiteSpace(step.Op))
            return StepResult.Failure("device mechanism requires an 'op' command name");

        var arguments = new Dictionary<string, string>(step.Args, StringComparer.OrdinalIgnoreCase);
        arguments.Remove("requireMatch");

        try
        {
            var result = await _gateway.SendAsync(
                deviceId,
                step.Op,
                arguments,
                cancellationToken);

            return result.Success
                ? StepResult.Success(result.Message, result.Message)
                : StepResult.Failure(Describe(result.Message));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return StepResult.Failure(ex.Message);
        }
    }

    /// <summary>
    /// The device answers with one JSON object (or several JSON lines). A user-facing failure
    /// should name the problem in one clear sentence, not print raw JSON.
    /// </summary>
    private static string Describe(string message) =>
        string.IsNullOrWhiteSpace(message)
            ? "the device reported a failure"
            : Nova.Server.Execution.Runs.FailureText.OneLine(message);
}

/// <summary>
/// Tier 5: accessibility through the existing device gateway. The only mechanism that
/// needs a live MacAgent, because only the device can read its own AX tree.
/// </summary>
public sealed class AxMechanism : IMechanism
{
    private readonly IDeviceCommandGateway _gateway;

    public AxMechanism(IDeviceCommandGateway gateway) => _gateway = gateway;

    public string Name => "ax";

    public async Task<StepResult> ExecuteAsync(
        RecipeStep step,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        if (!bindings.TryGet("deviceId", out var deviceId) || string.IsNullOrWhiteSpace(deviceId))
            return StepResult.Failure("ax mechanism requires a 'deviceId' binding");

        var commandType = CommandType(step.Op);
        if (commandType is null)
            return StepResult.Failure($"unknown ax op '{step.Op}'");

        var arguments = new Dictionary<string, string>(step.Args, StringComparer.OrdinalIgnoreCase);
        var requireMatch = arguments.TryGetValue("requireMatch", out var requireMatchText);
        arguments.Remove("requireMatch");
        requireMatch = requireMatch && bool.TryParse(requireMatchText, out var matched) && matched;

        try
        {
            var result = await _gateway.SendAsync(
                deviceId,
                commandType,
                arguments,
                cancellationToken);

            if (!result.Success) return StepResult.Failure(result.Message);

            // A learned capability's final query must prove a matching element exists.
            // query_accessibility returns a JSON array; an empty array is not success.
            if (requireMatch &&
                commandType.Equals("computer.query_accessibility", StringComparison.OrdinalIgnoreCase) &&
                !HasMatches(result.Message))
            {
                return StepResult.Failure(
                    "the accessibility verification query returned no matching elements.");
            }

            return StepResult.Success(result.Message, result.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return StepResult.Failure(ex.Message);
        }
    }

    /// <summary>
    /// Accepts the recipe-friendly aliases and the device command names used by learned
    /// app capabilities. Both describe the same mechanism, so one store can hold both.
    /// </summary>
    internal static string? CommandType(string? op) => (op ?? string.Empty).Trim() switch
    {
        "press" => "computer.press_accessibility",
        "find_press" => "computer.find_and_press",
        "query" => "computer.query_accessibility",
        "inspect" => "computer.inspect_accessibility",
        "activate" => "computer.activate_app",
        "set_value" => "computer.set_accessibility_value",
        "edit_value" => "computer.edit_accessibility_value",
        "type" => "computer.type",
        "key" => "computer.press_key",
        var value when value.StartsWith("computer.", StringComparison.OrdinalIgnoreCase) => value,
        _ => null
    };

    private static bool HasMatches(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(message);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array &&
                   document.RootElement.GetArrayLength() > 0;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }
}

/// <summary>
/// Headless web search mechanism: queries IWebSearchService (Brave/Tavily/DuckDuckGo)
/// and returns live titles, snippets, and URLs without opening a browser tab.
/// </summary>
public sealed class SearchMechanism : IMechanism
{
    private readonly Nova.Server.Execution.Web.IWebSearchService _search;

    public SearchMechanism(Nova.Server.Execution.Web.IWebSearchService search) => _search = search;

    public string Name => "search";

    public async Task<StepResult> ExecuteAsync(
        RecipeStep step,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        var query = StepArguments.Get(step, "query");
        if (string.IsNullOrWhiteSpace(query))
            return StepResult.Failure("search mechanism requires a 'query' argument");

        var max = int.TryParse(StepArguments.Get(step, "maxResults"), out var parsed) ? parsed : 3;
        var response = await _search.SearchAsync(query, max, cancellationToken);
        if (!response.Ok || response.Results.Count == 0)
            return StepResult.Failure(response.Error ?? $"no search results found for '{query}'");

        var summary = response.FormatSummary(max);
        return StepResult.Success(summary, summary);
    }
}

/// <summary>
/// Pure deterministic arithmetic evaluator (+, -, *, /, %, ^, parentheses).
/// Evaluates math expressions directly without opening a GUI Calculator app or invoking a shell.
/// </summary>
public sealed class MathMechanism : IMechanism
{
    public string Name => "math";

    public Task<StepResult> ExecuteAsync(
        RecipeStep step,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        var raw = StepArguments.Get(step, "expression");
        if (string.IsNullOrWhiteSpace(raw))
            return Task.FromResult(StepResult.Failure("math mechanism requires an 'expression' argument"));

        if (!TryEvaluate(raw, out var value, out var error))
            return Task.FromResult(StepResult.Failure(error ?? $"could not evaluate '{raw}'"));

        var formatted = value.ToString("G15", System.Globalization.CultureInfo.InvariantCulture);
        var text = $"{raw.Trim()} = {formatted}";
        return Task.FromResult(StepResult.Success(text, formatted));
    }

    internal static bool TryEvaluate(string expression, out double result, out string? error)
    {
        result = 0;
        error = null;
        var normalized = NormalizeNaturalExpression(expression);

        var parser = new Parser(normalized);
        try
        {
            result = parser.ParseExpression();
            parser.SkipSpaces();
            if (!parser.AtEnd)
            {
                error = $"unexpected character '{parser.Peek}' in expression '{expression}'";
                return false;
            }
            if (double.IsNaN(result) || double.IsInfinity(result))
            {
                error = $"expression '{expression}' did not produce a finite number";
                return false;
            }
            return true;
        }
        catch (FormatException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    internal static string NormalizeNaturalExpression(string expression)
    {
        var s = expression
            .Replace("×", "*", StringComparison.Ordinal)
            .Replace("÷", "/", StringComparison.Ordinal)
            .Replace("−", "-", StringComparison.Ordinal)
            .Replace(",", string.Empty, StringComparison.Ordinal)
            .Trim();

        // "15% of 240" or "15 percent of 240" -> "((15)/100)*(240)"
        s = System.Text.RegularExpressions.Regex.Replace(
            s,
            @"(\d+(?:\.\d+)?)\s*(?:%|\bpercent\b)\s+of\s+(\([^()]+\)|\d+(?:\.\d+)?)",
            "(($1)/100)*($2)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // "square root of 144" / "sqrt of 144" -> "sqrt(144)"
        s = System.Text.RegularExpressions.Regex.Replace(
            s,
            @"\b(?:square\s+root|sqrt)\s+(?:of\s+)?(\([^()]+\)|\d+(?:\.\d+)?)",
            "sqrt($1)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // "2 to the power of 16" -> "(2)^(16)"
        s = System.Text.RegularExpressions.Regex.Replace(
            s,
            @"(\([^()]+\)|\d+(?:\.\d+)?)\s+(?:to\s+the\s+power\s+of|raised\s+to(?:\s+the\s+power\s+of)?)\s+(\([^()]+\)|\d+(?:\.\d+)?)",
            "($1)^($2)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // Word operators
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\b(?:times|multiplied\s+by)\b", "*", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\b(?:divided\s+by|over)\b", "/", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\bplus\b", "+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\bminus\b", "-", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        return s;
    }

    private sealed class Parser
    {
        private readonly string _s;
        private int _i;

        public Parser(string s) => _s = s;
        public bool AtEnd => _i >= _s.Length;
        public char Peek => AtEnd ? '\0' : _s[_i];

        public void SkipSpaces()
        {
            while (!AtEnd && char.IsWhiteSpace(_s[_i])) _i++;
        }

        public double ParseExpression()
        {
            var left = ParseTerm();
            while (true)
            {
                SkipSpaces();
                if (Peek == '+') { _i++; left += ParseTerm(); }
                else if (Peek == '-') { _i++; left -= ParseTerm(); }
                else return left;
            }
        }

        private double ParseTerm()
        {
            var left = ParsePower();
            while (true)
            {
                SkipSpaces();
                if (Peek == '*') { _i++; left *= ParsePower(); }
                else if (Peek == '/')
                {
                    _i++;
                    var right = ParsePower();
                    if (right == 0) throw new FormatException("division by zero");
                    left /= right;
                }
                else if (Peek == '%')
                {
                    _i++;
                    var right = ParsePower();
                    if (right == 0) throw new FormatException("modulo by zero");
                    left %= right;
                }
                else return left;
            }
        }

        private double ParsePower()
        {
            var left = ParseUnary();
            SkipSpaces();
            if (Peek == '^')
            {
                _i++;
                var right = ParsePower();
                return Math.Pow(left, right);
            }
            return left;
        }

        private double ParseUnary()
        {
            SkipSpaces();
            if (Peek == '+') { _i++; return ParseUnary(); }
            if (Peek == '-') { _i++; return -ParseUnary(); }
            return ParsePrimary();
        }

        private double ParsePrimary()
        {
            SkipSpaces();
            if (Peek == '(')
            {
                _i++;
                var inner = ParseExpression();
                SkipSpaces();
                if (Peek != ')') throw new FormatException("missing closing parenthesis ')'");
                _i++;
                return inner;
            }

            if (_s.AsSpan(_i).StartsWith("sqrt", StringComparison.OrdinalIgnoreCase))
            {
                _i += 4;
                SkipSpaces();
                if (Peek != '(') throw new FormatException("expected '(' after sqrt");
                _i++;
                var arg = ParseExpression();
                SkipSpaces();
                if (Peek != ')') throw new FormatException("missing closing parenthesis ')' after sqrt");
                _i++;
                if (arg < 0) throw new FormatException("cannot take square root of a negative number");
                return Math.Sqrt(arg);
            }

            var start = _i;
            var hasDot = false;
            while (!AtEnd && (char.IsDigit(Peek) || (Peek == '.' && !hasDot)))
            {
                if (Peek == '.') hasDot = true;
                _i++;
            }
            if (_i == start) throw new FormatException($"expected a number at position {start}");
            return double.Parse(_s[start.._i], System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}

/// <summary>
/// Direct model-reasoning mechanism for symbolic math (calculus, algebra, equations),
/// coding/algorithm problems, and general explanations that need no GUI or OS action.
/// </summary>
public sealed class ReasonMechanism : IMechanism
{
    private readonly Nova.Server.AI.IChatModelProvider _model;

    public ReasonMechanism(Nova.Server.AI.IChatModelProvider model) => _model = model;

    public string Name => "reason";

    public async Task<StepResult> ExecuteAsync(
        RecipeStep step,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        var prompt = StepArguments.Get(step, "problem");
        if (string.IsNullOrWhiteSpace(prompt)) prompt = StepArguments.Get(step, "prompt");
        if (string.IsNullOrWhiteSpace(prompt))
            return StepResult.Failure("reason mechanism requires a 'problem' argument");

        var today = DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var system =
            $"You are Nova, a concise and helpful assistant. Today's date is {today} (UTC).\n" +
            "Answer the user's request directly: math (algebra, calculus, percentages, equations), unit conversions, " +
            "date calculations, coding/logic problems, or short factual/educational/literary summaries and explanations.\n" +
            "- For math/calculation/conversion problems, show brief step-by-step working and end with 'Answer: <final result>'.\n" +
            "- For summaries or explanations, answer directly and follow any requested length (e.g. two sentences).\n" +
            "- STRICT FORMATTING: Plain text only. Use simple readable math like x = 2, x = 1/2, x^3/3 + C, sqrt(9), +/-. " +
            "NEVER use LaTeX (no \\frac, \\[, \\(, \\sqrt, \\pm, \\cdot) and NEVER use Markdown (no **, ##, ```).";

        try
        {
            var raw = (await _model.GetResponseAsync(system, prompt, null, cancellationToken))?.Trim() ?? string.Empty;
            var answer = CleanPlainText(raw);
            if (string.IsNullOrWhiteSpace(answer))
                return StepResult.Failure("the model returned an empty answer");

            if (IsRefusal(answer))
                return StepResult.Failure($"the model declined to answer: {answer}");

            return StepResult.Success(answer, answer);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return StepResult.Failure($"reasoning failed: {ex.Message}");
        }
    }

    internal static bool IsRefusal(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim().Replace('’', '\'');
        return trimmed.Length < 180 &&
               System.Text.RegularExpressions.Regex.IsMatch(
                   trimmed,
                   @"^(?:i'm\s+sorry|i\s+am\s+sorry|sorry)[,\s]+(?:but\s+)?i\s+(?:can't|cannot|am\s+unable\s+to)\s+(?:help|assist|fulfill|comply|provide|answer)|" +
                   @"^i\s+(?:can't|cannot|am\s+unable\s+to)\s+(?:help|assist|fulfill|comply)\s+with\s+that\b",
                   System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    internal static string CleanPlainText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var text = raw;
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\\d?frac\{([^{}]+)\}\{([^{}]+)\}", "($1)/($2)");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\\sqrt\{([^{}]+)\}", "sqrt($1)");
        text = text.Replace(@"\pm", "+/-", StringComparison.Ordinal)
                   .Replace(@"\cdot", "*", StringComparison.Ordinal)
                   .Replace(@"\times", "*", StringComparison.Ordinal)
                   .Replace(@"\int", "integral", StringComparison.Ordinal)
                   .Replace(@"\displaystyle", string.Empty, StringComparison.Ordinal)
                   .Replace(@"\qquad", "  ", StringComparison.Ordinal)
                   .Replace(@"\quad", " ", StringComparison.Ordinal)
                   .Replace(@"\,", " ", StringComparison.Ordinal)
                   .Replace(@"\;", " ", StringComparison.Ordinal)
                   .Replace(@"\[", string.Empty, StringComparison.Ordinal)
                   .Replace(@"\]", string.Empty, StringComparison.Ordinal)
                   .Replace(@"\(", string.Empty, StringComparison.Ordinal)
                   .Replace(@"\)", string.Empty, StringComparison.Ordinal)
                   .Replace("**", string.Empty, StringComparison.Ordinal);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\[([^\]]+)\]\((?:https?://|mailto:)[^)]+\)", "$1");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?m)^\s*#{1,6}\s+", string.Empty);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?m)^\s*[\*\-•]\s+", string.Empty);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?<!\d)\*([^*\n]+?)\*(?!\d)", "$1");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"~~([^~\n]+?)~~", "$1");
        text = text.Replace("`", string.Empty, StringComparison.Ordinal);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\n{3,}", "\n\n");
        return text.Trim();
    }
}

/// <summary>
/// Read-only workspace briefing mechanism: gathers live macOS context (frontmost app, running
/// apps, visible window titles, open browser tabs, active git repos) from the MacAgent, combines
/// it with recent Nova runs and saved memory, and asks the model for a concise, strictly grounded
/// briefing of what the user is currently doing.
/// </summary>
public sealed class WorkspaceSummaryMechanism : IMechanism
{
    private readonly IDeviceCommandGateway _gateway;
    private readonly Nova.Server.AI.IChatModelProvider _model;
    private readonly Nova.Server.Execution.Runs.IRunStore? _runs;
    private readonly Nova.Server.Execution.Memory.IMemoryStore? _memory;

    public WorkspaceSummaryMechanism(
        IDeviceCommandGateway gateway,
        Nova.Server.AI.IChatModelProvider model,
        Nova.Server.Execution.Runs.IRunStore? runs = null,
        Nova.Server.Execution.Memory.IMemoryStore? memory = null)
    {
        _gateway = gateway;
        _model = model;
        _runs = runs;
        _memory = memory;
    }

    public string Name => "workspace";

    public async Task<StepResult> ExecuteAsync(
        RecipeStep step,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        if (!bindings.TryGet("deviceId", out var deviceId) || string.IsNullOrWhiteSpace(deviceId))
            return StepResult.Failure("workspace mechanism requires a connected Mac device");

        var question = StepArguments.Get(step, "question");
        if (string.IsNullOrWhiteSpace(question))
            question = "Give me a concise summary of what I am currently doing.";

        var wantsDetail = WantsDetailedAnswer(question);
        var contextArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (wantsDetail) contextArgs["includePageText"] = "true";

        var snapshotResult = await _gateway.SendAsync(
            deviceId,
            "computer.workspace_context",
            contextArgs,
            cancellationToken);

        if (!snapshotResult.Success || string.IsNullOrWhiteSpace(snapshotResult.Message))
            return StepResult.Failure($"could not inspect live workspace: {snapshotResult.Message}");

        var recentRuns = new List<object>();
        if (_runs is not null)
        {
            try
            {
                var list = await _runs.ListAsync(8, cancellationToken);
                foreach (var r in list)
                {
                    recentRuns.Add(new
                    {
                        goal = Nova.Server.AI.Agent.Engine.TextNormalizer.Compact(r.Goal, 90),
                        status = r.Status,
                        verified = r.Verified,
                        summary = Nova.Server.AI.Agent.Engine.TextNormalizer.Compact(r.Summary, 100)
                    });
                }
            }
            catch { }
        }

        var memories = new List<object>();
        if (_memory is not null)
        {
            try
            {
                var mems = await _memory.ListAsync(cancellationToken);
                foreach (var m in mems.Take(10))
                    memories.Add(new { key = m.Key, value = m.Value });
            }
            catch { }
        }

        var system = wantsDetail
            ? "You are Nova, a personal macOS assistant answering the user's specific or detailed question about their live computer workspace.\n" +
              "Base EVERY statement strictly on the provided live workspace snapshot (frontmost app, running apps, visible and off-screen window titles, open browser tabs with URLs, activePageExcerpt if present, active git projects including changedFiles and lastCommit, recent Nova runs, and saved memory).\n" +
              "- Answer the user's EXACT question directly and thoroughly. Do NOT compress everything into a generic 5-line summary.\n" +
              "- Include exact window titles, exact tab titles/URLs, changed file paths, and active page details when relevant to what they asked.\n" +
              "- If a specific item the user asked about is NOT present in the snapshot (for example, an incognito/private browser tab blocked by browser privacy rules, or an app with no exposed window title), say plainly what IS visible and what is not exposed to Nova.\n" +
              "- Never invent apps, tabs, files, or details not in the snapshot.\n" +
              "- STRICT FORMATTING: Plain text only. NEVER use Markdown (no **, ##, ```) and NEVER use LaTeX."
            : "You are Nova, a sharp, concise personal macOS assistant giving the user a live briefing of their computer workspace.\n" +
              "Base EVERY statement strictly on the provided live workspace snapshot (frontmost app, running apps, visible window titles, open browser tabs, active git projects with changedFiles and lastCommit, recent Nova runs, and saved memory).\n" +
              "- Never invent apps, tabs, files, or tasks not present in the snapshot.\n" +
              "- Group open browser tabs and windows into clear themes instead of dumping raw URLs.\n" +
              "- Structure concisely in plain text:\n" +
              "  Current focus: <what the user is actively working on right now>\n" +
              "  Apps & windows: <key open apps and windows>\n" +
              "  Websites & tabs: <grouped open browser tabs, or note if the browser bridge is offline>\n" +
              "  Projects & recent activity: <active git repos, key changed files or last commit, and recent runs/blockers if present>\n" +
              "  Next step: <one short practical suggestion>\n" +
              "- Speak naturally like a human assistant summarizing what matters — never leak internal code, tools, or memory keys.\n" +
              "- STRICT FORMATTING: Plain text only. NEVER use Markdown (no *, **, ##, ```) and NEVER use LaTeX.";

        var contextJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            question,
            liveWorkspace = TryParseJsonElement(snapshotResult.Message),
            recentNovaRuns = recentRuns,
            savedMemory = memories
        });

        try
        {
            var raw = (await _model.GetResponseAsync(system, contextJson, null, cancellationToken))?.Trim() ?? string.Empty;
            var answer = ReasonMechanism.CleanPlainText(raw);
            if (string.IsNullOrWhiteSpace(answer))
                return StepResult.Failure("the model returned an empty workspace summary");
            if (ReasonMechanism.IsRefusal(answer))
                return StepResult.Failure($"the model declined to summarize the workspace: {answer}");

            return StepResult.Success(answer, answer);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return StepResult.Failure($"workspace summary failed: {ex.Message}");
        }
    }

    internal static bool WantsDetailedAnswer(string? question) =>
        !string.IsNullOrWhiteSpace(question) &&
        System.Text.RegularExpressions.Regex.IsMatch(
            question,
            @"\b(?:more\s+detail|detailed|in\s+detail|everything\s+(?:you\s+can|that|open)|all\s+(?:the\s+)?(?:details|windows|tabs|files)|" +
            @"what\s+can\s+you\s+see|which\s+files|what\s+files|on\s+my\s+screen|on\s+this\s+page|tell\s+me\s+(?:more\s+)?about|list\s+all)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static object TryParseJsonElement(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch
        {
            return json;
        }
    }
}

/// <summary>
/// Generic safe drafting mechanism for emails, chat/SMS messages, and replies.
/// Generates clean, ready-to-review plain-text drafts, copies them to the clipboard (and opens
/// a Mail compose draft window when an email recipient is provided), and NEVER sends anything
/// automatically.
/// </summary>
public sealed class DraftMechanism : IMechanism
{
    private readonly Nova.Server.AI.IChatModelProvider _model;
    private readonly IProcessRunner _runner;
    private readonly IDeviceCommandGateway? _gateway;

    public DraftMechanism(
        Nova.Server.AI.IChatModelProvider model,
        IProcessRunner runner,
        IDeviceCommandGateway? gateway = null)
    {
        _model = model;
        _runner = runner;
        _gateway = gateway;
    }

    public string Name => "draft";

    public async Task<StepResult> ExecuteAsync(
        RecipeStep step,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        var op = (step.Op ?? "message").Trim().ToLowerInvariant();
        return op switch
        {
            "email" => await DraftEmailAsync(step, cancellationToken),
            "reply" => await DraftReplyAsync(step, bindings, cancellationToken),
            _ => await DraftMessageAsync(step, cancellationToken)
        };
    }

    private async Task<StepResult> DraftEmailAsync(RecipeStep step, CancellationToken ct)
    {
        var to = CleanArg(step, "to");
        var givenSubject = CleanArg(step, "subject");
        var topic = CleanArg(step, "topic");
        var tone = CleanArg(step, "tone");
        if (string.IsNullOrWhiteSpace(tone)) tone = "clear and professional";

        if (string.IsNullOrWhiteSpace(topic) && string.IsNullOrWhiteSpace(givenSubject))
            return StepResult.Failure("draft.email requires a 'topic' or 'subject'");

        const string system =
            "You are Nova's email drafter. Write a clean, concise, ready-to-send email draft based strictly on the user's instructions.\n" +
            "- Never invent facts, dates, attachments, or promises the user did not mention.\n" +
            "- Return ONLY JSON: {\"subject\":\"<concise subject>\",\"body\":\"<plain text email body>\"}\n" +
            "- Plain text only inside subject and body (no Markdown **, ##, or LaTeX).";

        var userPrompt =
            $"Recipient: {(string.IsNullOrWhiteSpace(to) ? "(not specified)" : to)}\n" +
            $"Requested subject: {(string.IsNullOrWhiteSpace(givenSubject) ? "(generate concise subject)" : givenSubject)}\n" +
            $"Tone: {tone}\n" +
            $"What to say: {(string.IsNullOrWhiteSpace(topic) ? givenSubject : topic)}";

        string raw;
        try
        {
            raw = (await _model.GetResponseAsync(system, userPrompt, null, ct))?.Trim() ?? string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return StepResult.Failure($"email drafting failed: {ex.Message}");
        }

        var (subject, body) = ParseEmailDraft(raw, givenSubject);
        if (string.IsNullOrWhiteSpace(body))
            return StepResult.Failure("the model returned an empty email draft");
        if (ReasonMechanism.IsRefusal(body))
            return StepResult.Failure($"the model declined to draft the email: {body}");

        await CopyToClipboardBestEffortAsync(body, ct);

        var openedDraftWindow = false;
        var shouldOpen = !string.Equals(StepArguments.Get(step, "openMail"), "false", StringComparison.OrdinalIgnoreCase);
        if (shouldOpen && !string.IsNullOrWhiteSpace(to))
        {
            var mailto = $"mailto:{Uri.EscapeDataString(to)}?subject={Uri.EscapeDataString(subject)}&body={Uri.EscapeDataString(body)}";
            var openRes = await _runner.RunAsync("/usr/bin/open", new[] { mailto }, TimeSpan.FromSeconds(10), ct);
            openedDraftWindow = openRes.ExitCode == 0 && !openRes.TimedOut;
        }

        var note = openedDraftWindow
            ? "Draft email opened in Mail and body copied to clipboard (NOT sent):"
            : "Draft email copied to clipboard (NOT sent):";
        var formatted =
            $"{note}\n" +
            (string.IsNullOrWhiteSpace(to) ? string.Empty : $"To: {to}\n") +
            $"Subject: {subject}\n\n" +
            body;

        return StepResult.Success(formatted, formatted);
    }

    private async Task<StepResult> DraftMessageAsync(RecipeStep step, CancellationToken ct)
    {
        var recipient = CleanArg(step, "recipient");
        var topic = CleanArg(step, "topic");
        var tone = CleanArg(step, "tone");
        var channel = CleanArg(step, "channel");
        if (string.IsNullOrWhiteSpace(tone)) tone = "natural and concise";

        if (string.IsNullOrWhiteSpace(topic))
            return StepResult.Failure("draft.message requires a 'topic' describing what to say");

        const string system =
            "You are Nova's message drafter. Write ONE clean, natural, ready-to-paste message (SMS, chat, or DM) based strictly on the user's request.\n" +
            "- Keep it concise and human-sounding; never invent facts or details not provided.\n" +
            "- Output ONLY the message text itself in plain text (no quotes around it, no preamble, no Markdown, no LaTeX).";

        var userPrompt =
            $"Recipient: {(string.IsNullOrWhiteSpace(recipient) ? "(unspecified)" : recipient)}\n" +
            (string.IsNullOrWhiteSpace(channel) ? string.Empty : $"Style/Channel: {channel}\n") +
            $"Tone: {tone}\n" +
            $"What to say: {topic}";

        string raw;
        try
        {
            raw = (await _model.GetResponseAsync(system, userPrompt, null, ct))?.Trim() ?? string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return StepResult.Failure($"message drafting failed: {ex.Message}");
        }

        var draft = ReasonMechanism.CleanPlainText(raw).Trim('"');
        if (string.IsNullOrWhiteSpace(draft))
            return StepResult.Failure("the model returned an empty message draft");
        if (ReasonMechanism.IsRefusal(draft))
            return StepResult.Failure($"the model declined to draft the message: {draft}");

        await CopyToClipboardBestEffortAsync(draft, ct);

        var header = string.IsNullOrWhiteSpace(recipient)
            ? "Draft message (copied to clipboard, NOT sent):"
            : $"Draft message for {recipient} (copied to clipboard, NOT sent):";
        var formatted = $"{header}\n\n{draft}";
        return StepResult.Success(formatted, formatted);
    }

    private async Task<StepResult> DraftReplyAsync(RecipeStep step, RecipeBindings bindings, CancellationToken ct)
    {
        var context = CleanArg(step, "context");
        var intent = CleanArg(step, "intent");
        var tone = CleanArg(step, "tone");
        if (string.IsNullOrWhiteSpace(tone)) tone = "polite and concise";

        if (string.IsNullOrWhiteSpace(intent))
            return StepResult.Failure("draft.reply requires an 'intent' describing how to reply");

        // If no context text was provided, try reading the active browser tab (e.g. open webmail/chat) read-only.
        if (string.IsNullOrWhiteSpace(context) &&
            _gateway is not null &&
            bindings.TryGet("deviceId", out var deviceId) &&
            !string.IsNullOrWhiteSpace(deviceId))
        {
            try
            {
                var readRes = await _gateway.SendAsync(
                    deviceId,
                    "web.read",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["maxChars"] = "3000" },
                    ct);
                if (readRes.Success && !string.IsNullOrWhiteSpace(readRes.Message))
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(readRes.Message);
                    if (doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String)
                        context = t.GetString() ?? string.Empty;
                }
            }
            catch { }
        }

        const string system =
            "You are Nova's reply drafter. Write ONE clear, ready-to-paste reply in plain text based on the original message/context and the user's intent.\n" +
            "- Never invent facts not present in the context or user intent.\n" +
            "- Output ONLY the reply text itself in plain text (no preamble, no Markdown, no LaTeX).";

        var userPrompt =
            $"Tone: {tone}\n" +
            $"How to reply: {intent}\n" +
            (string.IsNullOrWhiteSpace(context) ? string.Empty : $"\nOriginal context:\n{context}");

        string raw;
        try
        {
            raw = (await _model.GetResponseAsync(system, userPrompt, null, ct))?.Trim() ?? string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return StepResult.Failure($"reply drafting failed: {ex.Message}");
        }

        var draft = ReasonMechanism.CleanPlainText(raw).Trim('"');
        if (string.IsNullOrWhiteSpace(draft))
            return StepResult.Failure("the model returned an empty reply draft");
        if (ReasonMechanism.IsRefusal(draft))
            return StepResult.Failure($"the model declined to draft the reply: {draft}");

        await CopyToClipboardBestEffortAsync(draft, ct);
        var formatted = $"Draft reply (copied to clipboard, NOT sent):\n\n{draft}";
        return StepResult.Success(formatted, formatted);
    }

    private static string CleanArg(RecipeStep step, string key)
    {
        var raw = StepArguments.Get(step, key)?.Trim() ?? string.Empty;
        if (raw.StartsWith("{{", StringComparison.Ordinal) && raw.EndsWith("}}", StringComparison.Ordinal))
            return string.Empty;
        return raw;
    }

    internal static (string Subject, string Body) ParseEmailDraft(string raw, string fallbackSubject)
    {
        var json = Nova.Server.AI.Agent.Engine.PlannerResponseParser.ExtractFirstObject(raw, out _);
        if (json is not null)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json, new System.Text.Json.JsonDocumentOptions { AllowTrailingCommas = true });
                var root = doc.RootElement;
                var subj = root.TryGetProperty("subject", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.String
                    ? ReasonMechanism.CleanPlainText(s.GetString() ?? string.Empty)
                    : string.Empty;
                var body = root.TryGetProperty("body", out var b) && b.ValueKind == System.Text.Json.JsonValueKind.String
                    ? ReasonMechanism.CleanPlainText(b.GetString() ?? string.Empty)
                    : string.Empty;
                if (!string.IsNullOrWhiteSpace(body))
                    return (string.IsNullOrWhiteSpace(subj) ? fallbackSubject : subj, body);
            }
            catch (System.Text.Json.JsonException) { }
        }

        var clean = ReasonMechanism.CleanPlainText(raw);
        return (string.IsNullOrWhiteSpace(fallbackSubject) ? "Draft" : fallbackSubject, clean);
    }

    private async Task CopyToClipboardBestEffortAsync(string text, CancellationToken ct)
    {
        try
        {
            var escaped = text
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal)
                .Replace("\r", string.Empty, StringComparison.Ordinal)
                .Replace("\n", "\\n", StringComparison.Ordinal);
            await _runner.RunAsync(
                "/usr/bin/osascript",
                new[] { "-e", $"set the clipboard to \"{escaped}\"" },
                TimeSpan.FromSeconds(5),
                ct);
        }
        catch { }
    }
}
