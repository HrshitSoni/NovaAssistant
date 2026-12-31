using System.Text.Json;
using Nova.Core.Computer;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Knowledge.Applications;

namespace Nova.Server.Execution.Recipes;

/// <summary>Evaluates a precondition or postcondition against the world.</summary>
public interface IRecipeCheckEvaluator
{
    Task<StepResult> EvaluateAsync(
        RecipeCheck check,
        RecipeBindings bindings,
        CancellationToken cancellationToken);
}

/// <summary>
/// The checks that do not need app-specific knowledge. A recipe may only use a check
/// that exists here, which is what keeps the format honest: an unverifiable step is a
/// bug, not a wish.
/// </summary>
public sealed class DefaultRecipeCheckEvaluator : IRecipeCheckEvaluator
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(400);
    private const int RetryAttempts = 6;

    /// <summary>A page may redirect and load slowly, so give navigation its own budget.</summary>
    private const int PageRetryAttempts = 12;

    private readonly IProcessRunner _runner;
    private readonly IDeviceCommandGateway? _gateway;
    private readonly IMacApplicationRegistry? _applications;

    /// <summary>Injectable so checks that wait for an app to draw do not slow unit tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } =
        (span, token) => span <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(span, token);

    public DefaultRecipeCheckEvaluator(
        IProcessRunner runner,
        IDeviceCommandGateway? gateway = null,
        IMacApplicationRegistry? applications = null)
    {
        _runner = runner;
        _gateway = gateway;
        _applications = applications;
    }

    public async Task<StepResult> EvaluateAsync(
        RecipeCheck check,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        var args = check.Args.ToDictionary(kv => kv.Key, kv => bindings.Resolve(kv.Value), StringComparer.OrdinalIgnoreCase);
        string Arg(string key) => args.TryGetValue(key, out var value) ? value : string.Empty;

        switch (check.Check)
        {
            case "not_empty":
                return string.IsNullOrWhiteSpace(Arg("text"))
                    ? StepResult.Failure(check.Message ?? "expected a non-empty value")
                    : StepResult.Success(Arg("text"));

            case "text_contains":
                return Arg("text").Contains(Arg("expected"), StringComparison.OrdinalIgnoreCase)
                    ? StepResult.Success(Arg("text"))
                    : StepResult.Failure(check.Message ?? $"'{Arg("text")}' does not contain '{Arg("expected")}'");

            case "equals":
                return string.Equals(Arg("text"), Arg("expected"), StringComparison.OrdinalIgnoreCase)
                    ? StepResult.Success(Arg("text"))
                    : StepResult.Failure(check.Message ?? $"expected '{Arg("expected")}', saw '{Arg("text")}'");

            case "process_running":
            {
                var result = await _runner.RunAsync(
                    "/usr/bin/pgrep",
                    new[] { "-x", Arg("name") },
                    TimeSpan.FromSeconds(5),
                    cancellationToken);

                return result.ExitCode == 0
                    ? StepResult.Success($"process '{Arg("name")}' is running")
                    : StepResult.Failure(check.Message ?? $"process '{Arg("name")}' is not running");
            }

            case "process_not_running":
            {
                var name = Arg("name").Trim();
                if (string.IsNullOrWhiteSpace(name))
                    return StepResult.Failure(check.Message ?? "process_not_running requires a 'name' argument");

                for (var attempt = 0; attempt < RetryAttempts; attempt++)
                {
                    var result = await _runner.RunAsync(
                        "/usr/bin/pgrep",
                        new[] { "-x", name },
                        TimeSpan.FromSeconds(5),
                        cancellationToken);

                    if (result.ExitCode != 0)
                        return StepResult.Success($"process '{name}' is not running");

                    if (attempt + 1 < RetryAttempts)
                        await Delay(RetryDelay, cancellationToken);
                }

                return StepResult.Failure(check.Message ?? $"process '{name}' is still running");
            }

            case "app_installed":
                return await AppInstalledAsync(Arg("app"), check.Message, cancellationToken);

            case "app_foreground":
            {
                var script = "tell application \"System Events\" to get name of first process whose frontmost is true";
                var expected = Arg("app").Trim();
                var seen = string.Empty;

                for (var attempt = 0; attempt < RetryAttempts; attempt++)
                {
                    var result = await _runner.RunAsync(
                        "/usr/bin/osascript",
                        new[] { "-e", script },
                        TimeSpan.FromSeconds(10),
                        cancellationToken);

                    seen = result.StdOut.Trim();

                    // The process name can differ from the application name ("Code" vs
                    // "Visual Studio Code"), so either side may be the longer label.
                    var matches = seen.Length > 0 &&
                                  (seen.Contains(expected, StringComparison.OrdinalIgnoreCase) ||
                                   expected.Contains(seen, StringComparison.OrdinalIgnoreCase));

                    if (result.ExitCode == 0 && matches)
                        return StepResult.Success($"'{expected}' is in front (saw '{seen}')");

                    if (attempt + 1 < RetryAttempts)
                        await Delay(RetryDelay, cancellationToken);
                }

                return StepResult.Failure(check.Message ?? $"'{expected}' is not in front (saw '{seen}')");
            }

            case "file_exists":
                return File.Exists(Arg("path"))
                    ? StepResult.Success($"file exists: {Arg("path")}")
                    : StepResult.Failure(check.Message ?? $"expected file '{Arg("path")}' to exist");

            case "clipboard_equals":
            {
                var result = await _runner.RunAsync(
                    "/usr/bin/pbpaste",
                    Array.Empty<string>(),
                    TimeSpan.FromSeconds(5),
                    cancellationToken);

                var actual = result.StdOut.TrimEnd('\r', '\n');
                var expected = Arg("text").TrimEnd('\r', '\n');
                return result.ExitCode == 0 && string.Equals(actual, expected, StringComparison.Ordinal)
                    ? StepResult.Success("clipboard holds the requested text")
                    : StepResult.Failure(check.Message ?? "clipboard does not hold the requested text");
            }

            case "volume_equals":
            {
                var script = "output volume of (get volume settings)";
                var result = await _runner.RunAsync(
                    "/usr/bin/osascript",
                    new[] { "-e", script },
                    TimeSpan.FromSeconds(10),
                    cancellationToken);

                var actual = result.StdOut.Trim();
                var matches = int.TryParse(actual, out var actualLevel) &&
                              int.TryParse(Arg("level"), out var expectedLevel) &&
                              actualLevel == expectedLevel;
                return result.ExitCode == 0 && matches
                    ? StepResult.Success($"output volume is {actual}")
                    : StepResult.Failure(check.Message ?? $"expected volume {Arg("level")}, saw {actual}");
            }

            case "page_loaded":
                return await PageLoadedAsync(Arg("url"), bindings, check, cancellationToken);

            case "web_state_match":
                return await WebStateMatchAsync(args, bindings, check, cancellationToken);

            case "bluetooth_connected":
            {
                var expectedConnected = !Arg("connected").Trim().Equals("false", StringComparison.OrdinalIgnoreCase) &&
                                        !Arg("connected").Trim().Equals("0", StringComparison.OrdinalIgnoreCase);
                return await BluetoothStateAsync(
                    Arg("name"), expectedConnected, check, bindings, cancellationToken);
            }

            case "bluetooth_power":
                return await BluetoothPowerAsync(
                    Arg("state"), check, bindings, cancellationToken);

            case "ax_query_match":
                return await AxQueryMatchAsync(args, bindings, check, cancellationToken);

            case "window_exists":
                return await WindowCheckAsync(
                    Arg("app"), string.Empty, bindings, check, cancellationToken);

            case "window_title_contains":
                return await WindowCheckAsync(
                    Arg("app"), Arg("expected"), bindings, check, cancellationToken);

            default:
                return StepResult.Failure($"unknown check '{check.Check}'");
        }
    }

    /// <summary>
    /// Reads the live connection state from the device. The status command asks macOS,
    /// so a successful connect step is not accepted as its own proof.
    /// </summary>
    private async Task<StepResult> AppInstalledAsync(string appName, string? overrideMessage, CancellationToken cancellationToken)
    {
        var name = (appName ?? string.Empty).Trim();
        if (name.Length == 0)
            return StepResult.Failure("app_installed check needs an 'app' name");

        if (_applications is not null)
        {
            var found = await _applications.FindApplicationAsync(name, cancellationToken);
            return found is not null
                ? StepResult.Success($"installed: {found.Name}")
                : StepResult.Failure(overrideMessage ?? $"'{name}' is not an installed macOS application.");
        }

        // Fallback when no registry was injected: check standard macOS app directories.
        var bundleName = name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? name : name + ".app";
        var candidates = new[]
        {
            Path.Combine("/Applications", bundleName),
            Path.Combine("/System/Applications", bundleName),
            Path.Combine("/System/Applications/Utilities", bundleName)
        };
        return candidates.Any(Directory.Exists)
            ? StepResult.Success($"installed: {name}")
            : StepResult.Failure(overrideMessage ?? $"'{name}' is not an installed macOS application.");
    }

    private async Task<StepResult> BluetoothStateAsync(
        string name,
        bool expectedConnected,
        RecipeCheck check,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
            return StepResult.Failure("bluetooth_connected check needs a device name");

        if (_gateway is null || !bindings.TryGet("deviceId", out var deviceId) ||
            string.IsNullOrWhiteSpace(deviceId))
            return StepResult.Failure("bluetooth_connected check needs a connected MacAgent");

        var arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["action"] = "status",
            ["name"] = name
        };

        var seen = "no answer";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = await _gateway.SendAsync(
                deviceId, "computer.bluetooth", arguments, cancellationToken);

            seen = result.Message;
            if (result.Success &&
                TryReadBool(result.Message, "connected", out var connected) &&
                connected == expectedConnected)
            {
                var actual = TryReadString(result.Message, "name") ?? name;
                return StepResult.Success(
                    expectedConnected
                        ? $"macOS reports '{actual}' is connected"
                        : $"macOS reports '{actual}' is not connected");
            }

            if (attempt + 1 < 3) await Delay(RetryDelay, cancellationToken);
        }

        var state = expectedConnected ? "connected" : "disconnected";
        return StepResult.Failure(
            check.Message ?? $"'{name}' is not {state}: {CompactJson(seen)}");
    }

    /// <summary>Reads the controller power state from the device.</summary>
    private async Task<StepResult> BluetoothPowerAsync(
        string state,
        RecipeCheck check,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        var expected = state.Trim().Equals("on", StringComparison.OrdinalIgnoreCase) ||
                       state.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        if (!expected &&
            !state.Trim().Equals("off", StringComparison.OrdinalIgnoreCase) &&
            !state.Trim().Equals("false", StringComparison.OrdinalIgnoreCase))
            return StepResult.Failure($"bluetooth_power check needs state 'on' or 'off', saw '{state}'");

        if (_gateway is null || !bindings.TryGet("deviceId", out var deviceId) ||
            string.IsNullOrWhiteSpace(deviceId))
            return StepResult.Failure("bluetooth_power check needs a connected MacAgent");

        var arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["action"] = "status"
        };

        var seen = "no answer";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = await _gateway.SendAsync(
                deviceId, "computer.bluetooth", arguments, cancellationToken);

            seen = result.Message;
            if (result.Success &&
                TryReadBool(result.Message, "power", out var power) &&
                power == expected)
                return StepResult.Success($"Bluetooth is {(expected ? "on" : "off")}");

            if (attempt + 1 < 3) await Delay(RetryDelay, cancellationToken);
        }

        return StepResult.Failure(
            check.Message ?? $"Bluetooth is not {(expected ? "on" : "off")}: {CompactJson(seen)}");
    }

    private static bool TryReadBool(string? json, string property, out bool value)
    {
        value = false;
        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(property, out var element) ||
                (element.ValueKind != JsonValueKind.True && element.ValueKind != JsonValueKind.False))
                return false;

            value = element.GetBoolean();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? TryReadString(string? json, string property)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(property, out var element) &&
                   element.ValueKind == JsonValueKind.String
                ? element.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string CompactJson(string? json) =>
        string.IsNullOrWhiteSpace(json) ? "no answer" : TextNormalizer.Compact(json, 200);

    /// <summary>
    /// A page is loaded only when the browser's window/tab title or web-area URL names the
    /// destination. Address-bar text is captured for the failure message but is never proof.
    /// The browser may need a few hundred milliseconds after /usr/bin/open returns.
    /// </summary>
    private async Task<StepResult> PageLoadedAsync(
        string url,
        RecipeBindings bindings,
        RecipeCheck check,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
            return StepResult.Failure(check.Message ?? "page_loaded requires a 'url' argument");

        if (_gateway is null)
            return StepResult.Failure(check.Message ?? "page_loaded requires a live device gateway");

        NavigationSnapshot? last = null;
        string? lastLoadError = null;
        var sawStillLoading = false;

        for (var attempt = 0; attempt < PageRetryAttempts; attempt++)
        {
            // Prefer live browser tab state (extension/CDP web.status) when available:
            // it reads the real active tab URL and title directly without deep AX traversal.
            var webProbe = await ProbeWebStatusAsync(bindings, url, cancellationToken);
            if (!string.IsNullOrWhiteSpace(webProbe.ErrorTitle))
            {
                return StepResult.Failure(
                    check.Message ?? $"the browser showed a page load error for '{url}' ('{webProbe.ErrorTitle}')");
            }
            if (webProbe.StillLoading) sawStillLoading = true;
            if (webProbe.Snapshot is not null)
            {
                last = webProbe.Snapshot;
                if (NavigationEvidence.TryProve(null, webProbe.Snapshot, url, out var webEvidence))
                    return StepResult.Success(webEvidence);
            }

            var axSnap = await SnapshotAsync(bindings, cancellationToken);
            if (axSnap is not null)
            {
                last = axSnap;
                if (NavigationEvidence.IsBrowserErrorTitle(axSnap.Title))
                    lastLoadError = axSnap.Title;
                // The browser may still show the previous page while the new one loads, so
                // keep polling until the title/URL actually names the destination.
                if (NavigationEvidence.TryProve(null, axSnap, url, out var evidence))
                    return StepResult.Success(evidence);
            }

            if (attempt + 1 < PageRetryAttempts)
                await Delay(RetryDelay, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(lastLoadError))
            return StepResult.Failure(check.Message ?? $"the browser showed a page load error for '{url}' ('{lastLoadError}')");

        if (sawStillLoading)
            return StepResult.Failure(check.Message ?? $"'{url}' was still loading and did not finish before the timeout (check network or DNS connectivity)");

        if (last is null)
            return StepResult.Failure(check.Message ?? "could not read the browser's window or URL");

        return StepResult.Failure(check.Message ?? (NavigationEvidence.AddressChanged(null, last)
            ? "the address bar changed, but the window/tab title and page URL did not; typing is not proof the page loaded"
            : "the window/tab title and page URL do not show the destination"));
    }

    /// <summary>
    /// Verifies live browser DOM state via <c>web.inspect</c> (used by learned web recipes).
    /// Requires at least one concrete predicate (urlContains, titleContains, or mediaPlaying=true)
    /// and rejects browser error pages.
    /// </summary>
    private async Task<StepResult> WebStateMatchAsync(
        Dictionary<string, string> args,
        RecipeBindings bindings,
        RecipeCheck check,
        CancellationToken cancellationToken)
    {
        if (_gateway is null)
            return StepResult.Failure(check.Message ?? "web_state_match requires a live device gateway");
        if (!bindings.TryGet("deviceId", out var deviceId) || string.IsNullOrWhiteSpace(deviceId))
            return StepResult.Failure(check.Message ?? "web_state_match requires a 'deviceId' binding");

        var urlContains = args.GetValueOrDefault("urlContains")?.Trim() ?? string.Empty;
        var titleContains = args.GetValueOrDefault("titleContains")?.Trim() ?? string.Empty;
        var requireMedia = string.Equals(args.GetValueOrDefault("mediaPlaying")?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        if (urlContains.Length == 0 && titleContains.Length == 0 && !requireMedia)
            return StepResult.Failure(check.Message ?? "web_state_match requires urlContains, titleContains, or mediaPlaying");

        string lastReason = "web.inspect did not return active page state";

        for (var attempt = 0; attempt < PageRetryAttempts; attempt++)
        {
            var res = await _gateway.SendAsync(
                deviceId,
                "web.inspect",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["maxElements"] = "40" },
                cancellationToken);

            if (res.Success && !string.IsNullOrWhiteSpace(res.Message))
            {
                try
                {
                    using var doc = JsonDocument.Parse(res.Message);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object &&
                        root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True)
                    {
                        var url = root.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? "" : "";
                        var title = root.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                        var mediaPlaying = root.TryGetProperty("mediaPlaying", out var mp) && mp.ValueKind == JsonValueKind.True;

                        if (NavigationEvidence.IsBrowserErrorTitle(title))
                        {
                            return StepResult.Failure(check.Message ?? $"browser showed an error page ('{title}')");
                        }

                        var urlOk = urlContains.Length == 0 || url.Contains(urlContains, StringComparison.OrdinalIgnoreCase);
                        var titleOk = titleContains.Length == 0 ||
                                      title.Contains(titleContains, StringComparison.OrdinalIgnoreCase) ||
                                      (titleContains.Length >= 5 &&
                                       System.Text.RegularExpressions.Regex.Replace(title, @"[^a-z0-9]+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                                           .Contains(System.Text.RegularExpressions.Regex.Replace(titleContains, @"[^a-z0-9]+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase), StringComparison.OrdinalIgnoreCase));
                        var mediaOk = !requireMedia || mediaPlaying;

                        if (urlOk && titleOk && mediaOk)
                            return StepResult.Success($"web state matched (url='{url}', title='{title}', mediaPlaying={mediaPlaying})");

                        lastReason = $"live page (url='{url}', title='{title}', mediaPlaying={mediaPlaying}) did not match expected state";
                    }
                }
                catch (JsonException)
                {
                    lastReason = "web.inspect returned unreadable JSON";
                }
            }

            if (attempt + 1 < PageRetryAttempts)
                await Delay(RetryDelay, cancellationToken);
        }

        return StepResult.Failure(check.Message ?? lastReason);
    }

    /// <summary>
    /// Re-queries the live accessibility tree and requires at least one match. Used as the
    /// postcondition of a learned app capability, whose last recorded step was this query.
    /// </summary>
    private async Task<StepResult> AxQueryMatchAsync(
        Dictionary<string, string> args,
        RecipeBindings bindings,
        RecipeCheck check,
        CancellationToken cancellationToken)
    {
        if (_gateway is null)
            return StepResult.Failure(check.Message ?? "ax_query_match requires a live device gateway");

        if (!bindings.TryGet("deviceId", out var deviceId) || string.IsNullOrWhiteSpace(deviceId))
            return StepResult.Failure(check.Message ?? "ax_query_match requires a 'deviceId' binding");

        if (string.IsNullOrWhiteSpace(args.GetValueOrDefault("app")))
            return StepResult.Failure(check.Message ?? "ax_query_match requires an 'app' argument");

        var query = new Dictionary<string, string>(args, StringComparer.OrdinalIgnoreCase);
        query.Remove("requireMatch");

        try
        {
            var result = await _gateway.SendAsync(
                deviceId,
                "computer.query_accessibility",
                query,
                cancellationToken);

            if (!result.Success)
                return StepResult.Failure(check.Message ?? $"accessibility query failed: {result.Message}");

            if (!TryCount(result.Message, out var count) || count == 0)
                return StepResult.Failure(check.Message ?? "the accessibility query found no matching elements");

            return StepResult.Success($"accessibility query matched {count} element(s)");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return StepResult.Failure(check.Message ?? ex.Message);
        }
    }

    private static bool TryCount(string? message, out int count)
    {
        count = 0;
        if (string.IsNullOrWhiteSpace(message)) return false;

        try
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                count = root.GetArrayLength();
                return true;
            }

            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("elements", out var elements) &&
                elements.ValueKind == JsonValueKind.Array)
            {
                count = elements.GetArrayLength();
                return true;
            }
        }
        catch (JsonException)
        {
            // Unreadable evidence is a failed check, not a pass.
        }

        return false;
    }

    private async Task<StepResult> WindowCheckAsync(
        string app,
        string expectedTitle,
        RecipeBindings bindings,
        RecipeCheck check,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(app))
            return StepResult.Failure(check.Message ?? "the window check requires an 'app' argument");

        if (_gateway is null)
            return StepResult.Failure(check.Message ?? "the window check requires a live device gateway");

        for (var attempt = 0; attempt < RetryAttempts; attempt++)
        {
            var elements = await InspectAsync(app, bindings, cancellationToken);
            var windows = elements?
                .Where(element => element.Role.Equals("AXWindow", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (windows is { Count: > 0 })
            {
                if (string.IsNullOrWhiteSpace(expectedTitle))
                    return StepResult.Success($"'{app}' exposes a window: {windows[0].Title}");

                var named = windows.FirstOrDefault(window =>
                    window.Title.Contains(expectedTitle, StringComparison.OrdinalIgnoreCase));
                if (named is not null)
                    return StepResult.Success($"'{app}' exposes a window titled '{named.Title}'");
            }

            if (attempt + 1 < RetryAttempts)
                await Delay(RetryDelay, cancellationToken);
        }

        var fallback = string.IsNullOrWhiteSpace(expectedTitle)
            ? $"'{app}' did not expose a window"
            : $"'{app}' did not expose a window titled '{expectedTitle}'";

        return StepResult.Failure(check.Message ?? fallback);
    }

    internal sealed record WebStatusProbe(NavigationSnapshot? Snapshot, string? ErrorTitle, bool StillLoading);

    /// <summary>
    /// Queries <c>web.status</c> (browser extension / CDP) for the live active tab's loaded URL,
    /// title, and load status. Distinguishes browser error pages and still-loading timeouts from
    /// address-bar-only typing.
    /// </summary>
    private async Task<WebStatusProbe> ProbeWebStatusAsync(
        RecipeBindings bindings,
        string targetUrl,
        CancellationToken cancellationToken)
    {
        if (_gateway is null) return new WebStatusProbe(null, null, false);
        if (!bindings.TryGet("deviceId", out var deviceId) || string.IsNullOrWhiteSpace(deviceId))
            return new WebStatusProbe(null, null, false);

        try
        {
            var result = await _gateway.SendAsync(
                deviceId,
                "web.status",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                cancellationToken);

            if (!result.Success || string.IsNullOrWhiteSpace(result.Message))
                return new WebStatusProbe(null, null, false);

            return InspectWebStatus(result.Message, targetUrl);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or JsonException)
        {
            return new WebStatusProbe(null, null, false);
        }
    }

    internal static NavigationSnapshot? TryExtractActiveTabSnapshot(string json, string targetUrl) =>
        InspectWebStatus(json, targetUrl).Snapshot;

    internal static WebStatusProbe InspectWebStatus(string json, string targetUrl)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new WebStatusProbe(null, null, false);
            if (!root.TryGetProperty("success", out var ok) || ok.ValueKind != JsonValueKind.True)
                return new WebStatusProbe(null, null, false);

            JsonElement? chosen = null;
            if (root.TryGetProperty("activeTab", out var activeProp) && activeProp.ValueKind == JsonValueKind.Object)
            {
                chosen = activeProp;
            }
            else if (root.TryGetProperty("tabs", out var tabsProp) && tabsProp.ValueKind == JsonValueKind.Array)
            {
                var token = NavigationEvidence.RequiredToken(targetUrl);
                foreach (var tab in tabsProp.EnumerateArray())
                {
                    if (tab.ValueKind != JsonValueKind.Object) continue;
                    if (tab.TryGetProperty("active", out var act) && act.ValueKind == JsonValueKind.True)
                    {
                        chosen = tab;
                        break;
                    }
                    // CDP /json/list returns active tab first, or we can prefer one whose URL names the target.
                    var tabUrl = tab.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? "" : "";
                    if (chosen is null || (token.Length > 0 && tabUrl.Contains(token, StringComparison.OrdinalIgnoreCase)))
                        chosen = tab;
                }
            }

            if (chosen is null) return new WebStatusProbe(null, null, false);

            var url = chosen.Value.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String
                ? (urlProp.GetString() ?? string.Empty).Trim()
                : string.Empty;
            var title = chosen.Value.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String
                ? (titleProp.GetString() ?? string.Empty).Trim()
                : string.Empty;
            var status = chosen.Value.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String
                ? (statusProp.GetString() ?? string.Empty).Trim()
                : string.Empty;

            if (url.StartsWith("chrome-error://", StringComparison.OrdinalIgnoreCase) ||
                NavigationEvidence.IsBrowserErrorTitle(title))
            {
                return new WebStatusProbe(null, string.IsNullOrWhiteSpace(title) ? url : title, false);
            }

            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return new WebStatusProbe(null, null, false);

            if (status.Equals("loading", StringComparison.OrdinalIgnoreCase) &&
                !NavigationEvidence.IsRealTitle(title))
                return new WebStatusProbe(null, null, true);

            return new WebStatusProbe(new NavigationSnapshot(title, url, url), null, false);
        }
        catch (JsonException)
        {
            return new WebStatusProbe(null, null, false);
        }
    }

    private async Task<NavigationSnapshot?> SnapshotAsync(
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        if (_gateway is null) return null;
        if (!bindings.TryGet("deviceId", out var deviceId) || string.IsNullOrWhiteSpace(deviceId))
            return null;

        var foreground = await _gateway.SendAsync(
            deviceId,
            "computer.get_foreground_app",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            cancellationToken);

        if (!foreground.Success || string.IsNullOrWhiteSpace(foreground.Message))
            return null;

        var elements = await InspectAsync(foreground.Message.Trim(), bindings, cancellationToken);
        return elements is null
            ? null
            : NavigationEvidence.Capture(new AccessibilityObservation
            {
                Application = foreground.Message.Trim(),
                Elements = elements
            });
    }

    private async Task<List<AccessibilityElement>?> InspectAsync(
        string app,
        RecipeBindings bindings,
        CancellationToken cancellationToken)
    {
        if (_gateway is null) return null;
        if (!bindings.TryGet("deviceId", out var deviceId) || string.IsNullOrWhiteSpace(deviceId))
            return null;

        try
        {
            var result = await _gateway.SendAsync(
                deviceId,
                "computer.inspect_accessibility",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["app"] = app,
                    ["maxDepth"] = "8",
                    ["maxElements"] = "400"
                },
                cancellationToken);

            if (!result.Success || string.IsNullOrWhiteSpace(result.Message))
                return null;

            return JsonSerializer.Deserialize<List<AccessibilityElement>>(
                result.Message,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }
}
