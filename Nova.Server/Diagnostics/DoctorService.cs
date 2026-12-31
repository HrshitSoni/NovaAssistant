using System.Text.Json;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.AI.Providers;
using Nova.Server.Devices;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Runs;

namespace Nova.Server.Diagnostics;

/// <summary>
/// Pre-flight check for everything Nova needs to finish a run: server build/port,
/// connected Mac agent, model key, recipe catalogue, and macOS TCC permissions.
/// Never triggers a macOS permission prompt.
/// </summary>
public sealed class DoctorService
{
    private readonly IConfiguration _config;
    private readonly DeviceRegistry _devices;
    private readonly IDeviceCommandGateway _gateway;
    private readonly IRecipeStore _recipes;
    private readonly IPermissionService _permissions;

    public DoctorService(
        IConfiguration config,
        DeviceRegistry devices,
        IDeviceCommandGateway gateway,
        IRecipeStore recipes,
        IPermissionService permissions)
    {
        _config = config;
        _devices = devices;
        _gateway = gateway;
        _recipes = recipes;
        _permissions = permissions;
    }

    public async Task<object> CheckAsync(
        IReadOnlyCollection<string> listenUrls,
        string? macAgentUrl = null,
        CancellationToken cancellationToken = default)
    {
        var issues = new List<string>();
        var warnings = new List<string>();

        var stale = BuildInfo.IsStale(out var onDiskUtc);
        if (stale)
            warnings.Add($"Running server binary ({BuildInfo.BuiltAtUtc:HH:mm:ss}Z) is older than the build on disk ({onDiskUtc:HH:mm:ss}Z). Restart Nova.Server.");

        var effectiveUrls = listenUrls.Count > 0
            ? listenUrls.ToArray()
            : new[] { _config["Urls"] ?? "http://localhost:5000" };
        var expectedMacAgentUrl = macAgentUrl ?? ReadMacAgentUrl() ?? "http://localhost:5059";
        var portAgreement = PortsAgree(effectiveUrls, expectedMacAgentUrl);
        if (!portAgreement)
            issues.Add($"Port mismatch: server is listening on [{string.Join(", ", effectiveUrls)}], while MacAgent targets '{expectedMacAgentUrl}'.");

        var onlineDevices = _devices.GetAll().Where(d => d.IsOnline).ToList();
        if (onlineDevices.Count == 0)
            issues.Add("No MacAgent is connected. Start it with: dotnet run --project Nova.MacAgent");

        var modelBaseUrl = _config["Model:BaseUrl"];
        var modelName = _config["Model:Model"];
        var visionModelName = _config["Model:VisionModel"];
        var novaKey = Environment.GetEnvironmentVariable("NOVA_API_KEY");
        var geminiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        var groqKey = Environment.GetEnvironmentVariable("GROQ_API_KEY");
        var envKey = OpenAiCompatibleProvider.ChooseEnvironmentKey(modelBaseUrl, novaKey, geminiKey, groqKey);
        var keySource =
            !string.IsNullOrWhiteSpace(_config["Model:ApiKey"]) ? "Model:ApiKey" :
            string.IsNullOrWhiteSpace(envKey) ? "(missing)" :
            envKey == novaKey ? "NOVA_API_KEY" :
            envKey == geminiKey ? "GEMINI_API_KEY" :
            "GROQ_API_KEY";
        var keyPresent = keySource != "(missing)";
        if (!keyPresent)
            issues.Add("Model API key is missing. Export GROQ_API_KEY (or NOVA_API_KEY) and restart Nova.Server.");

        var allRecipes = await _recipes.ListAsync(cancellationToken);
        var activeCount = allRecipes.Count(r => !r.Draft);
        var draftCount = allRecipes.Count(r => r.Draft);

        var accessibility = await _permissions.CheckAsync("accessibility", null, cancellationToken);
        if (accessibility.State == PermissionStates.Denied)
            issues.Add("Accessibility permission is denied. Enable it in System Settings > Privacy & Security > Accessibility.");

        var screenRecording = await _permissions.CheckAsync("screen-recording", null, cancellationToken);
        if (screenRecording.State == PermissionStates.Denied)
            warnings.Add("Screen Recording permission is not granted (needed for `screenshot`). Enable it in System Settings > Privacy & Security > Screen Recording.");

        var automationTargets = allRecipes
            .SelectMany(r => r.Steps)
            .Where(s => string.Equals(s.Permission, "automation", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(s.Target))
            .Select(s => s.Target!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var automation = new Dictionary<string, PermissionResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in automationTargets)
        {
            var res = await _permissions.CheckAsync("automation", target, cancellationToken);
            automation[target] = res;
            if (res.State == PermissionStates.Denied)
                warnings.Add($"Automation permission for '{target}' is denied. Enable it in System Settings > Privacy & Security > Automation.");
        }

        var bluetooth = await CheckBluetoothAsync(onlineDevices.FirstOrDefault()?.DeviceId, cancellationToken);
        if (bluetooth.State == PermissionStates.Denied)
            warnings.Add("Bluetooth permission is denied. Enable it in System Settings > Privacy & Security > Bluetooth.");

        var webDom = await CheckWebDomAsync(onlineDevices.FirstOrDefault()?.DeviceId, warnings, cancellationToken);

        return new
        {
            ok = issues.Count == 0,
            serverReachable = true,
            serverBuild = BuildInfo.Describe(),
            staleBinary = stale,
            listenUrls = effectiveUrls,
            macAgentUrl = expectedMacAgentUrl,
            portAgreement,
            macAgentConnected = onlineDevices.Count > 0,
            devices = _devices.GetAll(),
            model = new
            {
                baseUrl = modelBaseUrl,
                model = modelName,
                visionModel = visionModelName,
                keyPresent,
                keySource
            },
            recipes = new
            {
                active = activeCount,
                draft = draftCount,
                total = allRecipes.Count
            },
            permissions = new
            {
                accessibility,
                screenRecording,
                automation,
                bluetooth
            },
            webDom,
            issues,
            warnings
        };
    }

    internal const int ExpectedExtensionVersion = 2;

    private async Task<PermissionResult> CheckWebDomAsync(
        string? deviceId,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return new PermissionResult(PermissionStates.Unknown, "MacAgent is not connected.");

        try
        {
            var result = await _gateway.SendAsync(
                deviceId,
                "web.status",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                cancellationToken);
            var text = FailureText.OneLine(result.Message);
            if (!result.Success)
                return new PermissionResult(PermissionStates.Unknown, text);

            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(result.Message);
                var root = doc.RootElement;
                var transport = root.TryGetProperty("transport", out var tr) && tr.ValueKind == System.Text.Json.JsonValueKind.String
                    ? tr.GetString() ?? string.Empty
                    : string.Empty;
                if (transport.Equals("extension", StringComparison.OrdinalIgnoreCase))
                {
                    var extVer = root.TryGetProperty("extVersion", out var ev) && ev.TryGetInt32(out var v) ? v : 1;
                    if (extVer < ExpectedExtensionVersion)
                    {
                        warnings.Add($"Nova Browser Extension in your browser is outdated (v{extVer}; expected v{ExpectedExtensionVersion}). Open brave://extensions (or chrome://extensions) and click Reload on Nova.");
                        return new PermissionResult(PermissionStates.Allowed, $"Browser extension connected (OUTDATED v{extVer} — reload extension!).");
                    }
                    return new PermissionResult(PermissionStates.Allowed, $"Browser extension DOM v{extVer} is active.");
                }
            }
            catch (System.Text.Json.JsonException) { }

            return new PermissionResult(PermissionStates.Allowed, "Browser CDP DOM inspection is active.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PermissionResult(PermissionStates.Unknown, FailureText.OneLine(ex.Message));
        }
    }

    private async Task<PermissionResult> CheckBluetoothAsync(string? deviceId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return new PermissionResult(PermissionStates.Unknown, "MacAgent is not connected.");

        try
        {
            var result = await _gateway.SendAsync(
                deviceId,
                "computer.bluetooth",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["action"] = "status" },
                cancellationToken);

            var text = FailureText.OneLine(result.Message);
            if (result.Success)
                return new PermissionResult(PermissionStates.Allowed, text.Length > 0 ? text : "Bluetooth accessible.");

            if (text.Contains("Privacy & Security", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("denied", StringComparison.OrdinalIgnoreCase))
                return new PermissionResult(PermissionStates.Denied, text);

            return new PermissionResult(PermissionStates.Unknown, text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PermissionResult(PermissionStates.Unknown, FailureText.OneLine(ex.Message));
        }
    }

    internal static bool PortsAgree(IReadOnlyCollection<string> serverUrls, string macAgentUrl)
    {
        if (!Uri.TryCreate(macAgentUrl, UriKind.Absolute, out var agentUri)) return false;
        foreach (var raw in serverUrls)
        {
            if (Uri.TryCreate(raw.Replace("*", "localhost").Replace("+", "localhost"), UriKind.Absolute, out var serverUri) &&
                serverUri.Port == agentUri.Port)
                return true;
        }
        return false;
    }

    private static string? ReadMacAgentUrl()
    {
        var candidates = new[]
        {
            Path.Combine(Directory.GetCurrentDirectory(), "Nova.MacAgent", "appsettings.json"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Nova.MacAgent", "appsettings.json")
        };

        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("NovaServer", out var ns) &&
                    ns.TryGetProperty("Url", out var url) &&
                    url.ValueKind == JsonValueKind.String)
                    return url.GetString();
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                // Ignore unreadable config.
            }
        }
        return null;
    }
}
