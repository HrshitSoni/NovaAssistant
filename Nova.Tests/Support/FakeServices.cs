using System.Text.Json;
using Nova.Core.Computer;
using Nova.Server.AI;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution;
using Nova.Server.Knowledge.Applications;

namespace Nova.Tests.Support;

public sealed class PlannerCall
{
    public string System { get; }
    public string Message { get; }
    private readonly JsonElement _root;

    public PlannerCall(string system, string message)
    {
        System = system;
        Message = message;
        _root = JsonDocument.Parse(message).RootElement.Clone();
    }

    public IEnumerable<JsonElement> Elements => _root.GetProperty("elements").EnumerateArray();

    public bool Shows(string text) => Elements.Any(e => Matches(e, text));

    /// <summary>Id of the listed element whose title/description/value contains <paramref name="text"/>. Fails the test if it is not listed (grounding).</summary>
    public int IdOf(string text)
    {
        var hit = Elements.FirstOrDefault(e => Matches(e, text));
        if (hit.ValueKind == JsonValueKind.Undefined)
            throw new InvalidOperationException($"Test expected an element containing '{text}' to be listed to the planner, but it was not.");
        return hit.GetProperty("id").GetInt32();
    }

    public string Feedback => _root.TryGetProperty("feedback", out var f) ? f.GetString() ?? "" : "";
    public bool HasFlag(string text, string flag) => Elements.Any(e => Matches(e, text) &&
        e.TryGetProperty("flags", out var flags) && flags.EnumerateArray().Any(x => x.GetString()!.StartsWith(flag)));

    private static bool Matches(JsonElement e, string text) => new[] { "title", "description", "value" }.Any(k =>
        e.TryGetProperty(k, out var v) && (v.GetString() ?? "").Contains(text, StringComparison.OrdinalIgnoreCase));

    public JsonElement Root => _root;
}

/// <summary>Scripted model. Planner replies come from a queue so a test fixes the exact conversation.</summary>
public sealed class ScriptedAI : IChatModelProvider
{
    public Queue<string> IntentResponses { get; } = new();
    public Queue<string> PageReaderResponses { get; } = new();
    public Queue<string> VisualVerifyResponses { get; } = new();
    public Queue<Func<PlannerCall, string>> Planner { get; } = new();
    public Func<PlannerCall, string>? PlannerDefault { get; set; }

    /// <summary>Reply for the "Map an application" alias prompt.</summary>
    public string AliasResponse { get; set; } = "{\"application\":\"\"}";

    /// <summary>Reply for the unresolved-name website check.</summary>
    public string WebDestinationResponse { get; set; } = "{\"web\":false}";
    public List<PlannerCall> Calls { get; } = new();
    public int IntentCalls { get; private set; }

    public Task<string> GetResponseAsync(string systemPrompt, string message, string? imagePath = null, CancellationToken cancellationToken = default)
    {
        if (systemPrompt.Contains("LOCAL task parser"))
        {
            IntentCalls++;
            return Task.FromResult(IntentResponses.Count > 1 ? IntentResponses.Dequeue() : IntentResponses.Peek());
        }
        if (systemPrompt.Contains("task decomposer")) return Task.FromResult("{\"steps\":[]}");
        if (systemPrompt.Contains("Map an application")) return Task.FromResult(AliasResponse);
        if (systemPrompt.Contains("website or online service")) return Task.FromResult(WebDestinationResponse);
        if (systemPrompt.Contains("grounded page reader"))
        {
            return PageReaderResponses.Count > 0
                ? Task.FromResult(PageReaderResponses.Dequeue())
                : throw new InvalidOperationException("Unexpected grounded page reader call; the test scripted no reply.");
        }
        if (systemPrompt.Contains("strict visual verifier"))
        {
            return VisualVerifyResponses.Count > 0
                ? Task.FromResult(VisualVerifyResponses.Dequeue())
                : throw new InvalidOperationException("Unexpected visual verifier call; the test scripted no reply.");
        }

        var call = new PlannerCall(systemPrompt, message);
        Calls.Add(call);
        var responder = Planner.Count > 0 ? Planner.Dequeue() : PlannerDefault
            ?? throw new InvalidOperationException($"Unexpected planner call #{Calls.Count}; the test scripted no reply.");
        return Task.FromResult(responder(call));
    }

    public ScriptedAI Say(params Func<PlannerCall, string>[] replies)
    {
        foreach (var r in replies) Planner.Enqueue(r);
        return this;
    }

    public ScriptedAI SayRaw(params string[] replies) => Say(replies.Select(r => (Func<PlannerCall, string>)(_ => r)).ToArray());
}

public static class Reply
{
    public static Func<PlannerCall, string> Press(string text) => c =>
        $"{{\"type\":\"computer.find_and_press\",\"arguments\":{{\"ref\":{c.IdOf(text)}}},\"message\":\"press\"}}";

    public static Func<PlannerCall, string> Done(params string[] evidenceTexts) => c =>
        $"{{\"type\":\"agent.subtask_done\",\"arguments\":{{\"evidence\":[{string.Join(",", evidenceTexts.Select(t => c.IdOf(t)))}]}},\"message\":\"done\"}}";

    public static Func<PlannerCall, string> Raw(string json) => _ => json;
    public static string Refresh => "{\"type\":\"agent.refresh_accessibility\",\"arguments\":{}}";
}

public static class IntentJson
{
    public static string Single(string application, string goal, string action, Dictionary<string, string>? inputs = null) =>
        JsonSerializer.Serialize(new
        {
            application, goal, action,
            inputs = inputs ?? new(),
            constraints = Array.Empty<string>(),
            steps = Array.Empty<object>()
        });

    public static string Steps(string goal, params (string Goal, string App, Dictionary<string, string>? Inputs)[] steps) =>
        JsonSerializer.Serialize(new
        {
            application = steps.Length > 0 ? steps[0].App : "",
            goal,
            action = "multi_step",
            inputs = new Dictionary<string, string>(),
            constraints = Array.Empty<string>(),
            steps = steps.Select(s => new { goal = s.Goal, action = "step", application = s.App, inputs = s.Inputs ?? new(), constraints = Array.Empty<string>() })
        });
}

public sealed class FakeRegistry : IMacApplicationRegistry
{
    private readonly List<InstalledApplication> _apps;
    public FakeRegistry(params string[] names) =>
        _apps = names.Select(n => new InstalledApplication { Name = n, BundleId = "com.test." + n.Replace(" ", "").ToLowerInvariant() }).ToList();

    public Task<IReadOnlyList<InstalledApplication>> GetApplicationsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<InstalledApplication>>(_apps);

    public Task<InstalledApplication?> FindApplicationAsync(string application, CancellationToken cancellationToken = default) =>
        Task.FromResult(_apps.FirstOrDefault(a => a.Name.Equals(application, StringComparison.OrdinalIgnoreCase) ||
                                                  a.BundleId.Equals(application, StringComparison.OrdinalIgnoreCase)));
}

public sealed class FakeCapabilityStore : IApplicationCapabilityStore
{
    public CapabilityDefinition? Capability { get; set; }
    public List<ApplicationKnowledge> Saved { get; } = new();

    public Task<ApplicationKnowledge?> GetApplicationAsync(string application, CancellationToken cancellationToken = default) =>
        Task.FromResult<ApplicationKnowledge?>(null);

    public Task<CapabilityDefinition?> FindCapabilityAsync(string application, string action, CancellationToken cancellationToken = default) =>
        Task.FromResult(Capability is not null && Capability.Action == action ? Capability : null);

    public Task SaveApplicationAsync(ApplicationKnowledge knowledge, CancellationToken cancellationToken = default)
    {
        Saved.Add(knowledge);
        return Task.CompletedTask;
    }
}

public sealed class FakeExecutor : ICapabilityExecutor
{
    public Func<CapabilityDefinition, CapabilityExecutionResult>? Behavior { get; set; }
    public int Executions { get; private set; }
    public bool CanExecute(CapabilityDefinition capability) => true;

    public Task<CapabilityExecutionResult> ExecuteAsync(CapabilityDefinition capability, string deviceId, CancellationToken cancellationToken = default)
    {
        Executions++;
        return Task.FromResult(Behavior!(capability));
    }
}

public sealed class MemoryObservationStore : IAccessibilityObservationStore
{
    public List<AccessibilityObservation> Saved { get; } = new();
    public Task SaveAsync(AccessibilityObservation observation, CancellationToken cancellationToken = default)
    {
        Saved.Add(observation);
        return Task.CompletedTask;
    }
}
