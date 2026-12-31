using System.Text.Json;
using Nova.Core.Commands;
using Nova.Core.Computer;
using Nova.Server.AI.Agent.Engine;

namespace Nova.Tests.Support;

public enum PressResult { Ok, NotFound, Rejected }

public sealed record SentCommand(string Type, Dictionary<string, string> Args);

public sealed class FakeApp
{
    public string Name { get; init; } = string.Empty;
    public List<AccessibilityElement> Elements { get; set; } = new();
}

/// <summary>
/// Deterministic stand-in for Nova.MacAgent. It keeps a mutable accessibility tree per
/// application, applies the device's selector rules to presses, honours maxElements the
/// way the real inspector does (a prefix of the traversal), and records every command.
/// </summary>
public sealed class FakeDevice : IDeviceCommandGateway
{
    public Dictionary<string, FakeApp> Apps { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Foreground { get; set; } = string.Empty;
    public bool Online { get; set; } = true;
    public List<SentCommand> Log { get; } = new();
    public int InspectCount { get; private set; }
    public List<int> InspectMax { get; } = new();
    public List<int> InspectDepths { get; } = new();

    /// <summary>Decides what a press does. Mutate the UI here to model a transition.</summary>
    public Func<FakeDevice, FakeApp, AccessibilityElement, PressResult> OnPress { get; set; } = (_, _, _) => PressResult.Ok;

    /// <summary>Runs after every inspection (counted), so a test can make the UI change over time.</summary>
    public Action<FakeDevice, FakeApp, int>? OnInspect { get; set; }

    public Func<FakeDevice, FakeApp, string, NovaCommandResult?>? OnKey { get; set; }

    public Func<FakeDevice, string, Dictionary<string, string>, NovaCommandResult?>? Intercept { get; set; }

    public FakeApp Add(string name, params AccessibilityElement[] elements)
    {
        var app = new FakeApp { Name = name, Elements = elements.ToList() };
        Apps[name] = app;
        if (Foreground.Length == 0) Foreground = name;
        return app;
    }

    public void EnsureOnline(string deviceId)
    {
        if (!Online) throw new InvalidOperationException("device offline");
    }

    public IEnumerable<SentCommand> Of(string type) => Log.Where(c => c.Type == type);

    public int PressesOf(string title) => Log.Count(c =>
        (c.Type is "computer.find_and_press" or "computer.press_accessibility") &&
        (c.Args.GetValueOrDefault("titleEquals") == title || c.Args.GetValueOrDefault("titleContains") == title ||
         c.Args.GetValueOrDefault("descriptionContains") == title));

    public int Presses => Log.Count(c => c.Type is "computer.find_and_press" or "computer.press_accessibility");

    public Task<NovaCommandResult> SendAsync(string deviceId, string type, Dictionary<string, string> arguments, CancellationToken ct)
    {
        var args = new Dictionary<string, string>(arguments, StringComparer.OrdinalIgnoreCase);
        Log.Add(new SentCommand(type, args));

        var custom = Intercept?.Invoke(this, type, args);
        if (custom is not null) return Task.FromResult(custom);

        var app = args.TryGetValue("app", out var name) && Apps.TryGetValue(name, out var found)
            ? found
            : Apps.GetValueOrDefault(Foreground) ?? new FakeApp { Name = Foreground };

        switch (type)
        {
            case "computer.get_foreground_app":
                return Ok(Foreground);
            case "computer.activate_app":
                Foreground = args["app"];
                return Ok(Foreground);
            case "mac.open_app":
                // Opening an app brings it to the front on macOS.
                if (args.TryGetValue("app", out var opened)) Foreground = opened;
                return Ok("opened");
            case "computer.inspect_accessibility":
            {
                InspectCount++;
                var max = int.Parse(args.GetValueOrDefault("maxElements", "80"));
                var depth = int.Parse(args.GetValueOrDefault("maxDepth", "12"));
                InspectMax.Add(max);
                InspectDepths.Add(depth);
                var snapshot = app.Elements.Where(e => e.Depth <= depth).Take(max).ToList();
                OnInspect?.Invoke(this, app, InspectCount);
                return Ok(JsonSerializer.Serialize(snapshot));
            }
            case "computer.find_and_press":
            case "computer.press_accessibility":
                return Press(app, args);
            case "computer.set_accessibility_value":
            {
                var field = app.Elements.FirstOrDefault(e => e.Enabled && AccessibilityMatcher.IsTextEntryRole(e.Role) &&
                    (!args.TryGetValue("titleEquals", out var t) || TextNormalizer.EqualsFolded(e.Title, t)));
                if (field is null) return Fail("{\"success\":false,\"error\":\"No matching editable accessibility element was updated.\"}");
                field.Value = args.GetValueOrDefault("value", "");
                return Ok("{\"success\":true,\"applied\":true}");
            }
            case "computer.type":
            {
                var field = app.Elements.FirstOrDefault(e => e.Focused && AccessibilityMatcher.IsTextEntryRole(e.Role));
                if (field is not null) field.Value += args.GetValueOrDefault("text", "");
                return Ok("typed");
            }
            case "computer.press_key":
                {
                var custom2 = OnKey?.Invoke(this, app, args.GetValueOrDefault("key", ""));
                return custom2 is not null ? Task.FromResult(custom2) : Ok("pressed");
            }
            case "computer.scroll":
                return Ok("scrolled");
        }
        return Fail("Unknown command " + type);
    }

    private Task<NovaCommandResult> Press(FakeApp app, Dictionary<string, string> args)
    {
        var query = new SelectorQuery
        {
            Role = args.GetValueOrDefault("role", ""),
            TitleEquals = args.GetValueOrDefault("titleEquals", ""),
            TitleContains = args.GetValueOrDefault("titleContains", ""),
            DescriptionContains = args.GetValueOrDefault("descriptionContains", ""),
            ValueContains = args.GetValueOrDefault("valueContains", ""),
            RequiredAction = args.GetValueOrDefault("action", "AXPress"),
            AllowGroundedClickFallback = string.Equals(args.GetValueOrDefault("allowClickFallback", ""), "true", StringComparison.OrdinalIgnoreCase)
        };

        var target = app.Elements.FirstOrDefault(e => AccessibilityMatcher.TextMatches(e, query) && AccessibilityMatcher.IsUsable(e, query));
        if (target is null)
            return Fail("{\"success\":false,\"error\":\"No matching accessibility element was pressed.\"}");

        switch (OnPress(this, app, target))
        {
            case PressResult.NotFound:
                return Fail("{\"success\":false,\"error\":\"No matching accessibility element was pressed.\"}");
            case PressResult.Rejected:
                // The helper prints the failing element's payload, then the final verdict.
                return Fail("{\"success\":false,\"error\":\"cannotComplete\"}\n{\"success\":false,\"error\":\"No matching accessibility element was pressed.\"}");
            default:
                return Ok("{\"success\":true,\"role\":\"" + target.Role + "\",\"error\":\"success\"}");
        }
    }

    private static Task<NovaCommandResult> Ok(string message) =>
        Task.FromResult(new NovaCommandResult { Success = true, Message = message });

    private static Task<NovaCommandResult> Fail(string message) =>
        Task.FromResult(new NovaCommandResult { Success = false, Message = message });
}

public static class Ui
{
    public static AccessibilityElement E(string role, string title = "", string description = "", string value = "",
        int depth = 1, bool enabled = true, bool focused = false, bool selected = false, params string[] actions) => new()
    {
        Role = role, Title = title, Description = description, Value = value, Depth = depth,
        Enabled = enabled, Focused = focused, Selected = selected, Actions = actions.ToList()
    };

    public static AccessibilityElement Window(string title) => E("AXWindow", title, depth: 0);
    public static AccessibilityElement Button(string title, int depth = 1) => E("AXButton", title, depth: depth, actions: "AXPress");
    public static AccessibilityElement Row(string title, int depth = 2) => E("AXRow", title, depth: depth, actions: "AXPress");
    public static AccessibilityElement Text(string text, int depth = 2) => E("AXStaticText", value: text, depth: depth);
}
