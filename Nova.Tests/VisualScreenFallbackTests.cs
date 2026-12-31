using Nova.Core.Commands;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.AI.GenericAgent;
using Xunit;

namespace Nova.Tests;

public class VisualScreenFallbackTests
{
    private sealed class VisualFakeDevice : IDeviceCommandGateway
    {
        public List<(string Command, Dictionary<string, string> Args)> Sent { get; } = new();
        public List<string> CreatedTempFiles { get; } = new();
        public bool FailPrimaryWebClick { get; set; }

        public void EnsureOnline(string deviceId) { }

        public Task<NovaCommandResult> SendAsync(
            string deviceId,
            string commandType,
            Dictionary<string, string>? arguments,
            CancellationToken cancellationToken = default)
        {
            var args = arguments is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(arguments, StringComparer.OrdinalIgnoreCase);
            Sent.Add((commandType, args));

            switch (commandType)
            {
                case "mac.record_start":
                {
                    var p = args.TryGetValue("path", out var reqPath) && !string.IsNullOrWhiteSpace(reqPath)
                        ? reqPath
                        : Path.Combine(Path.GetTempPath(), $"nova-test-rec-{Guid.NewGuid():N}.mov");
                    Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                    File.WriteAllBytes(p, new byte[] { 1, 2, 3, 4 });
                    CreatedTempFiles.Add(p);
                    return Task.FromResult(new NovaCommandResult
                    {
                        Success = true,
                        Message = $$"""{"success":true,"recording":true,"path":"{{p.Replace("\\", "\\\\")}}"}"""
                    });
                }

                case "mac.record_stop":
                {
                    var lastRec = CreatedTempFiles.LastOrDefault(f => f.EndsWith(".mov")) ?? string.Empty;
                    return Task.FromResult(new NovaCommandResult
                    {
                        Success = true,
                        Message = $$"""{"success":true,"path":"{{lastRec.Replace("\\", "\\\\")}}","durationSeconds":4.2}"""
                    });
                }

                case "mac.capture_visual_frame":
                {
                    var f = Path.Combine(Path.GetTempPath(), $"nova-test-frame-{Guid.NewGuid():N}.jpg");
                    File.WriteAllBytes(f, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
                    CreatedTempFiles.Add(f);
                    return Task.FromResult(new NovaCommandResult
                    {
                        Success = true,
                        Message = $$"""{"success":true,"path":"{{f.Replace("\\", "\\\\")}}","logicalWidth":1440,"logicalHeight":900,"foregroundApp":"WallSpace"}"""
                    });
                }

                case "mac.open_app":
                    return Task.FromResult(new NovaCommandResult { Success = true, Message = "Opened." });

                case "computer.inspect_accessibility":
                    return Task.FromResult(new NovaCommandResult
                    {
                        Success = true,
                        Message = """
                        [
                          {"role":"AXButton","title":"Apply Wallpaper","description":"","value":"","x":400,"y":300,"width":160,"height":40,"actions":[]},
                          {"role":"AXButton","title":"Apply Wallpaper","description":"","value":"","x":620,"y":300,"width":160,"height":40,"actions":[]},
                          {"role":"AXButton","title":"Apply Wallpaper","description":"","value":"","x":840,"y":300,"width":160,"height":40,"actions":[]}
                        ]
                        """
                    });

                case "web.inspect":
                    return Task.FromResult(new NovaCommandResult
                    {
                        Success = true,
                        Message = """{"success":true,"url":"https://site.example/post","title":"Post","mediaPlaying":false,"elements":[{"id":1,"tag":"button","role":"button","text":"Action menu","value":"","href":"","ctx":""}]}"""
                    });

                case "web.click":
                    if (FailPrimaryWebClick)
                        return Task.FromResult(new NovaCommandResult { Success = false, Message = "Element click failed." });
                    return Task.FromResult(new NovaCommandResult { Success = true, Message = "clicked" });

                default:
                    return Task.FromResult(new NovaCommandResult { Success = true, Message = "ok" });
            }
        }
    }

    private sealed class QueuedToolModel : IToolChatModelProvider
    {
        private readonly Queue<ToolChatReply> _replies = new();
        public void Enqueue(ToolChatReply r) => _replies.Enqueue(r);

        public Task<ToolChatReply> ChatWithToolsAsync(
            IReadOnlyList<ChatTurn> messages,
            IReadOnlyList<ToolSpec> tools,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_replies.Count > 0
                ? _replies.Dequeue()
                : new ToolChatReply("Done.", Array.Empty<ToolCall>(), "stop"));
    }

    private sealed class QueuedVisionModel : IChatModelProvider
    {
        private readonly Queue<string> _replies = new();
        public List<string?> SeenImagePaths { get; } = new();
        public void Enqueue(string json) => _replies.Enqueue(json);

        public Task<string> GetResponseAsync(
            string systemPrompt,
            string message,
            string? imagePath = null,
            CancellationToken cancellationToken = default)
        {
            SeenImagePaths.Add(imagePath);
            Assert.NotNull(imagePath);
            Assert.True(File.Exists(imagePath!), "Ephemeral gridded frame must exist while vision model reads it.");
            return Task.FromResult(_replies.Count > 0
                ? _replies.Dequeue()
                : """{"action":"done","verified":true,"message":"Done visually."}""");
        }
    }

    [Fact]
    public async Task GenericNovaAgent_EscalatesToFullScreenRecordingVisualLastTryWhenPrimaryRetriesFail()
    {
        var device = new VisualFakeDevice { FailPrimaryWebClick = true };
        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };

        var primaryModel = new QueuedToolModel();
        primaryModel.Enqueue(new ToolChatReply("", new[] { new ToolCall("p0", "web_inspect", "{}") }, "tool_calls"));
        // 3 consecutive tool failures trigger RecoveryExhausted -> automatic VisualScreenFallbackRunner!
        primaryModel.Enqueue(new ToolChatReply("", new[] { new ToolCall("p1", "web_click", """{"id":1}""") }, "tool_calls"));
        primaryModel.Enqueue(new ToolChatReply("", new[] { new ToolCall("p2", "web_click", """{"id":999}""") }, "tool_calls"));
        primaryModel.Enqueue(new ToolChatReply("", new[] { new ToolCall("p3", "web_click", """{"id":998}""") }, "tool_calls"));

        var visionModel = new QueuedVisionModel();
        visionModel.Enqueue("""{"action":"hover","x":520,"y":420,"target":"wallpaper card"}""");
        visionModel.Enqueue("""{"action":"click","x":520,"y":460,"target":"Set Wallpaper button","consequential":false}""");
        visionModel.Enqueue("""{"action":"focus","mode":"show_desktop"}""");
        visionModel.Enqueue("""{"action":"done","verified":true,"message":"Wallpaper changed and visually verified on the desktop."}""");

        var fallback = new VisualScreenFallbackRunner(device, visionModel) { Delay = (_, _) => Task.CompletedTask };
        var agent = new GenericNovaAgent(primaryModel, tools, visualFallback: fallback);

        var result = await agent.RunAsync(
            new NovaAgentRequest { Goal = "change my wallpaper", DeviceId = "mac-1", Confirm = false },
            session: null,
            CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Contains("visually verified", result.Message, StringComparison.OrdinalIgnoreCase);

        // Verify start-to-finish full screen recording wrapped the visual execution pass.
        var recStartIdx = device.Sent.FindIndex(c => c.Command == "mac.record_start");
        var hoverIdx = device.Sent.FindIndex(c => c.Command == "computer.hover");
        var clickIdx = device.Sent.FindIndex(c => c.Command == "computer.click" && c.Args.GetValueOrDefault("coordSpace") == "normalized");
        var desktopIdx = device.Sent.FindIndex(c => c.Command == "mac.focus_view" && c.Args.GetValueOrDefault("mode") == "show_desktop");
        var recStopIdx = device.Sent.FindIndex(c => c.Command == "mac.record_stop");

        Assert.True(recStartIdx >= 0, "Expected mac.record_start before visual execution.");
        Assert.True(recStartIdx < hoverIdx && hoverIdx < clickIdx && clickIdx < desktopIdx && desktopIdx < recStopIdx,
            "Expected start-to-finish recording to bracket every visual action.");

        // Privacy invariant: every ephemeral frame and internal recovery recording must be deleted.
        foreach (var path in device.CreatedTempFiles)
            Assert.False(File.Exists(path), $"Temporary recovery artifact leaked on disk: {path}");
    }

    [Fact]
    public async Task GenericNovaAgent_EscalatesEarlyOnUnchangedAxTreeStallAndUsesLogicalCoordSpace()
    {
        var device = new VisualFakeDevice();
        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };

        var primaryModel = new QueuedToolModel();
        primaryModel.Enqueue(new ToolChatReply("", new[] { new ToolCall("m0", "mac_open_app", """{"app":"WallSpace"}""") }, "tool_calls"));
        // 6 clicks across different AX buttons that all return the exact same unchanged AX snapshot -> early visual escalation!
        for (var i = 1; i <= 6; i++)
        {
            var id = ((i - 1) % 3) + 1;
            primaryModel.Enqueue(new ToolChatReply("", new[] { new ToolCall($"m{i}", "mac_click", $$"""{"app":"WallSpace","id":{{id}}}""") }, "tool_calls"));
        }

        var visionModel = new QueuedVisionModel();
        visionModel.Enqueue("""{"action":"click","x":300,"y":400,"target":"Set as wallpaper","consequential":false}""");
        visionModel.Enqueue("""{"action":"done","verified":true,"message":"Applied wallpaper via visual fallback."}""");

        var fallback = new VisualScreenFallbackRunner(device, visionModel) { Delay = (_, _) => Task.CompletedTask };
        var agent = new GenericNovaAgent(primaryModel, tools, visualFallback: fallback) { MaxTurns = 20 };

        var result = await agent.RunAsync(
            new NovaAgentRequest { Goal = "change wallpaper using WallSpace", DeviceId = "mac-1" },
            session: null,
            CancellationToken.None);

        Assert.True(result.Success, result.Message);
        // Verify primary AX bounds clicks sent coordSpace=logical (fixing the 2x Retina divide-by-two bug!).
        Assert.Contains(device.Sent, c => c.Command == "computer.click" && c.Args.GetValueOrDefault("coordSpace") == "logical");
        // Verify early stall escalation happened well before exhausting 20 primary turns.
        Assert.True(result.Steps < 15, $"Expected early visual escalation, got {result.Steps} steps.");
        Assert.Contains(device.Sent, c => c.Command == "mac.record_start");
        Assert.Contains(device.Sent, c => c.Command == "mac.record_stop");
    }

    [Fact]
    public async Task VisualScreenFallback_EnforcesHardConfirmationGateOnDeleteUnlessConfirmed()
    {
        var device = new VisualFakeDevice();
        var visionModel = new QueuedVisionModel();
        visionModel.Enqueue("""{"action":"click","x":720,"y":610,"target":"Delete comment","consequential":true}""");

        var fallback = new VisualScreenFallbackRunner(device, visionModel) { Delay = (_, _) => Task.CompletedTask };

        // 1. With Confirm=false: MUST pause with NeedsConfirmation and NEVER click Delete!
        var unconfirmed = await fallback.TryRecoverAsync(
            new NovaAgentRequest { Goal = "delete the comment", DeviceId = "mac-1", Confirm = false },
            new GenericToolSession { DeviceId = "mac-1", Confirm = false },
            "primary failed",
            new List<ActionSummary>(),
            startingStepNumber: 5,
            recoveryCount: 1,
            CancellationToken.None);

        Assert.NotNull(unconfirmed);
        Assert.Equal(TerminationReason.NeedsConfirmation, unconfirmed!.Status);
        Assert.DoesNotContain(device.Sent, c => c.Command == "computer.click");

        // 2. With Confirm=true: proceeds cleanly, clicks Delete, and completes!
        visionModel.Enqueue("""{"action":"click","x":720,"y":610,"target":"Delete comment","consequential":true}""");
        visionModel.Enqueue("""{"action":"done","verified":true,"message":"Comment deleted."}""");

        var confirmed = await fallback.TryRecoverAsync(
            new NovaAgentRequest { Goal = "delete the comment", DeviceId = "mac-1", Confirm = true },
            new GenericToolSession { DeviceId = "mac-1", Confirm = true },
            "primary failed",
            new List<ActionSummary>(),
            startingStepNumber: 5,
            recoveryCount: 1,
            CancellationToken.None);

        Assert.NotNull(confirmed);
        Assert.True(confirmed!.Success, confirmed.Message);
        Assert.Contains(device.Sent, c => c.Command == "computer.click" && c.Args.GetValueOrDefault("x") == "720" && c.Args.GetValueOrDefault("y") == "610");
    }
}
