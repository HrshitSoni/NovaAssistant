using System.Text.Json;

namespace Nova.Server.Execution.Recipes;

/// <summary>The four states macOS can report for a permission.</summary>
public static class PermissionStates
{
    public const string Allowed = "allowed";
    public const string Denied = "denied";
    public const string NeedsConsent = "needsConsent";
    public const string Unknown = "unknown";
}

public sealed record PermissionResult(string State, string Message)
{
    public bool Allowed => State == PermissionStates.Allowed;
}

/// <summary>
/// Checks a macOS permission before a step runs. Kept behind an interface so unit tests
/// never touch TCC, and so the runner stays platform-agnostic.
/// </summary>
public interface IPermissionService
{
    Task<PermissionResult> CheckAsync(
        string kind,
        string? target,
        CancellationToken cancellationToken = default);

    Task<PermissionResult> EnsureAsync(
        string kind,
        string? target,
        CancellationToken cancellationToken = default);
}

/// <summary>Used by tests and by non-macOS hosts: every step is assumed allowed.</summary>
public sealed class NoopPermissionService : IPermissionService
{
    public Task<PermissionResult> CheckAsync(
        string kind,
        string? target,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new PermissionResult(PermissionStates.Allowed, "permission checks disabled"));

    public Task<PermissionResult> EnsureAsync(
        string kind,
        string? target,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new PermissionResult(PermissionStates.Allowed, "permission checks disabled"));
}

/// <summary>
/// Runs the Swift helper on the Mac. It first asks macOS for the current state; only when
/// the state is "needsConsent" does it ask again with the prompt enabled. A permission the
/// user already denied cannot be re-prompted by any app — the helper reports "denied" and
/// the runner tells the user exactly which Settings pane to open.
/// </summary>
public sealed class MacPermissionService : IPermissionService
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PromptTimeout = TimeSpan.FromSeconds(120);

    private readonly IProcessRunner _runner;
    private readonly string _scriptPath;
    private readonly object _gate = new();
    private readonly Dictionary<string, (PermissionResult Result, DateTime At)> _allowed =
        new(StringComparer.OrdinalIgnoreCase);

    public MacPermissionService(IProcessRunner runner)
    {
        _runner = runner;
        _scriptPath = Path.Combine(AppContext.BaseDirectory, "permission_check.swift");
    }

    public Task<PermissionResult> CheckAsync(
        string kind,
        string? target,
        CancellationToken cancellationToken = default) =>
        RunAsync(kind, target, ask: false, cancellationToken);

    public async Task<PermissionResult> EnsureAsync(
        string kind,
        string? target,
        CancellationToken cancellationToken = default)
    {
        var key = $"{kind}|{target}";

        lock (_gate)
        {
            if (_allowed.TryGetValue(key, out var cached) &&
                DateTime.UtcNow - cached.At < CacheFor)
                return cached.Result;
        }

        var check = await RunAsync(kind, target, ask: false, cancellationToken);
        if (check.Allowed)
        {
            Remember(key, check);
            return check;
        }

        // "denied" is final until the user changes it in System Settings; asking again
        // would just return the same answer. "unknown" means the helper could not tell.
        if (check.State != PermissionStates.NeedsConsent) return check;

        var prompted = await RunAsync(kind, target, ask: true, cancellationToken);
        if (prompted.Allowed) Remember(key, prompted);
        return prompted;
    }

    private void Remember(string key, PermissionResult result)
    {
        lock (_gate) _allowed[key] = (result, DateTime.UtcNow);
    }

    private async Task<PermissionResult> RunAsync(
        string kind,
        string? target,
        bool ask,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_scriptPath))
            return new PermissionResult(
                PermissionStates.Unknown,
                "permission helper was not found next to the server.");

        var arguments = new List<string>
        {
            _scriptPath,
            $"kind={kind}",
            $"ask={(ask ? "true" : "false")}"
        };

        if (!string.IsNullOrWhiteSpace(target))
            arguments.Add($"target={target}");

        var result = await _runner.RunAsync(
            "/usr/bin/swift",
            arguments,
            ask ? PromptTimeout : CheckTimeout,
            cancellationToken);

        if (result.TimedOut)
            return new PermissionResult(
                PermissionStates.NeedsConsent,
                "macOS is showing a permission prompt; approve it, then run the command again.");

        if (string.IsNullOrWhiteSpace(result.StdOut))
            return new PermissionResult(
                PermissionStates.Unknown,
                string.IsNullOrWhiteSpace(result.StdErr)
                    ? "the permission helper returned nothing."
                    : result.StdErr.Trim());

        try
        {
            using var document = JsonDocument.Parse(result.StdOut);
            var root = document.RootElement;
            var state = root.TryGetProperty("state", out var stateValue)
                ? stateValue.GetString() ?? PermissionStates.Unknown
                : PermissionStates.Unknown;
            var message = root.TryGetProperty("message", out var messageValue)
                ? messageValue.GetString() ?? string.Empty
                : string.Empty;

            return new PermissionResult(state, message);
        }
        catch (JsonException)
        {
            return new PermissionResult(PermissionStates.Unknown, result.StdOut.Trim());
        }
    }
}
