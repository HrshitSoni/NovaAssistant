using System.Diagnostics;
using System.Text.Json;
using Nova.MacAgent.Computer.Web;

namespace Nova.MacAgent.Computer.Workspace;

/// <summary>
/// Read-only macOS workspace inspector: gathers running GUI apps, visible window titles,
/// live open browser tabs (via extension/CDP), and active dev project status (git branch /
/// working directory of running dev runtimes). Makes zero mutations and never opens apps.
/// </summary>
public sealed class MacWorkspaceInspector
{
    private const string ScriptName = "workspace_context.swift";
    private readonly string _scriptPath;
    private readonly MacWebController _web;

    public MacWorkspaceInspector(MacWebController web)
    {
        _web = web;
        _scriptPath = Path.Combine(AppContext.BaseDirectory, ScriptName);
    }

    public async Task<(bool Success, string Message)> CaptureAsync(
        bool includeActivePageText = false,
        CancellationToken cancellationToken = default)
    {
        var desktopTask = CaptureDesktopAsync(cancellationToken);
        var browserTask = CaptureBrowserTabsAsync(includeActivePageText, cancellationToken);
        var devTask = CaptureActiveDevWorkspacesAsync(cancellationToken);

        await Task.WhenAll(desktopTask, browserTask, devTask);

        var desktop = await desktopTask;
        var browser = await browserTask;
        var devProjects = await devTask;

        var payload = new Dictionary<string, object?>
        {
            ["success"] = true,
            ["capturedAtUtc"] = DateTime.UtcNow.ToString("O"),
            ["frontmostApp"] = desktop.FrontmostApp,
            ["runningApps"] = desktop.RunningApps,
            ["visibleWindows"] = desktop.VisibleWindows,
            ["browserConnected"] = browser.Connected,
            ["activeBrowserTab"] = browser.ActiveTab,
            ["activePageExcerpt"] = browser.ActivePageExcerpt,
            ["openBrowserTabs"] = browser.Tabs,
            ["activeProjects"] = devProjects
        };

        return (true, JsonSerializer.Serialize(payload));
    }

    private sealed record DesktopInfo(string FrontmostApp, List<string> RunningApps, List<object> VisibleWindows);

    private async Task<DesktopInfo> CaptureDesktopAsync(CancellationToken ct)
    {
        if (!File.Exists(_scriptPath))
            return new DesktopInfo(string.Empty, new(), new());

        var raw = await RunCommandAsync("/usr/bin/swift", new[] { _scriptPath }, TimeSpan.FromSeconds(10), ct);
        if (string.IsNullOrWhiteSpace(raw))
            return new DesktopInfo(string.Empty, new(), new());

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var front = root.TryGetProperty("frontmostApp", out var f) && f.ValueKind == JsonValueKind.String
                ? f.GetString() ?? string.Empty
                : string.Empty;

            var apps = new List<string>();
            if (root.TryGetProperty("runningApps", out var appsProp) && appsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in appsProp.EnumerateArray())
                {
                    if (a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                    {
                        var name = n.GetString();
                        if (!string.IsNullOrWhiteSpace(name)) apps.Add(name);
                    }
                }
            }

            var windows = new List<object>();
            if (root.TryGetProperty("visibleWindows", out var winProp) && winProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var w in winProp.EnumerateArray())
                {
                    var app = w.TryGetProperty("app", out var ap) && ap.ValueKind == JsonValueKind.String ? ap.GetString() ?? "" : "";
                    var title = w.TryGetProperty("title", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() ?? "" : "";
                    var onScreen = !w.TryGetProperty("onScreen", out var os) || os.ValueKind == JsonValueKind.True;
                    if (!string.IsNullOrWhiteSpace(app) && !string.IsNullOrWhiteSpace(title))
                        windows.Add(new { app, title, onScreen });
                }
            }

            return new DesktopInfo(front, apps, windows);
        }
        catch (JsonException)
        {
            return new DesktopInfo(string.Empty, new(), new());
        }
    }

    private sealed record BrowserTabsInfo(bool Connected, object? ActiveTab, string? ActivePageExcerpt, List<object> Tabs);

    private async Task<BrowserTabsInfo> CaptureBrowserTabsAsync(bool includeActivePageText, CancellationToken ct)
    {
        try
        {
            var (ok, payload) = await _web.ExecuteAsync("web.status", new Dictionary<string, string>(), ct);
            if (!ok || string.IsNullOrWhiteSpace(payload))
                return new BrowserTabsInfo(false, null, null, new());

            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            object? activeTab = null;
            if (root.TryGetProperty("activeTab", out var act) && act.ValueKind == JsonValueKind.Object)
            {
                activeTab = new
                {
                    title = Str(act, "title"),
                    url = Str(act, "url")
                };
            }

            var tabs = new List<object>();
            if (root.TryGetProperty("tabs", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in list.EnumerateArray().Take(35))
                {
                    var title = Str(t, "title");
                    var url = Str(t, "url");
                    if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(url)) continue;
                    var isActive = t.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True;
                    tabs.Add(new { title, url, active = isActive });
                }
            }

            string? excerpt = null;
            if (includeActivePageText)
            {
                try
                {
                    var (readOk, readPayload) = await _web.ExecuteAsync(
                        "web.read",
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["maxChars"] = "3000" },
                        ct);
                    if (readOk && !string.IsNullOrWhiteSpace(readPayload))
                    {
                        using var readDoc = JsonDocument.Parse(readPayload);
                        var text = Str(readDoc.RootElement, "text");
                        if (!string.IsNullOrWhiteSpace(text))
                            excerpt = text.Length > 2500 ? text[..2500] : text;
                    }
                }
                catch { }
            }

            return new BrowserTabsInfo(true, activeTab, excerpt, tabs);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new BrowserTabsInfo(false, null, null, new());
        }
    }

    private async Task<List<object>> CaptureActiveDevWorkspacesAsync(CancellationToken ct)
    {
        var projects = new List<object>();
        var candidateDirs = new HashSet<string>(StringComparer.Ordinal);

        // Include the current working directory if inside a git repo.
        var cwd = Directory.GetCurrentDirectory();
        if (!string.IsNullOrWhiteSpace(cwd)) candidateDirs.Add(cwd);

        // Also inspect working directories of active user dev runtimes (read-only via lsof).
        var lsof = await RunCommandAsync(
            "/usr/sbin/lsof",
            new[] { "-a", "-d", "cwd", "-F", "cn", "-c", "dotnet", "-c", "node", "-c", "python", "-c", "cargo", "-c", "go", "-c", "swift" },
            TimeSpan.FromSeconds(4),
            ct);
        if (!string.IsNullOrWhiteSpace(lsof))
        {
            foreach (var line in lsof.Split('\n'))
            {
                if (line.StartsWith("n/", StringComparison.Ordinal))
                {
                    var dir = line[1..].Trim();
                    if (dir.Length > 1 && Directory.Exists(dir))
                        candidateDirs.Add(dir);
                }
            }
        }

        var seenRepos = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dir in candidateDirs.Take(10))
        {
            var top = (await RunCommandAsync("/usr/bin/git", new[] { "-C", dir, "rev-parse", "--show-toplevel" }, TimeSpan.FromSeconds(2), ct)).Trim();
            if (string.IsNullOrWhiteSpace(top) || !seenRepos.Add(top)) continue;

            var branch = (await RunCommandAsync("/usr/bin/git", new[] { "-C", top, "rev-parse", "--abbrev-ref", "HEAD" }, TimeSpan.FromSeconds(2), ct)).Trim();
            var status = await RunCommandAsync("/usr/bin/git", new[] { "-C", top, "status", "--short" }, TimeSpan.FromSeconds(2), ct);
            var statusLines = string.IsNullOrWhiteSpace(status)
                ? Array.Empty<string>()
                : status.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var changedFiles = statusLines
                .Take(12)
                .Select(l => l.Trim())
                .ToArray();
            var lastCommit = (await RunCommandAsync("/usr/bin/git", new[] { "-C", top, "log", "-1", "--pretty=%s" }, TimeSpan.FromSeconds(2), ct)).Trim();

            projects.Add(new
            {
                name = Path.GetFileName(top),
                path = top,
                branch = string.IsNullOrWhiteSpace(branch) ? "unknown" : branch,
                uncommittedChanges = statusLines.Length,
                changedFiles,
                lastCommit
            });
            if (projects.Count >= 5) break;
        }

        return projects;
    }

    private static string Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;

    private static async Task<string> RunCommandAsync(
        string fileName,
        IReadOnlyList<string> args,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);

        try
        {
            if (!process.Start()) return string.Empty;
            var stdout = await process.StandardOutput.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            return process.ExitCode == 0 ? stdout : string.Empty;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return string.Empty;
        }
    }
}
