using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Nova.Core.Commands;
using Nova.Core.Computer;
using Nova.MacAgent.Tools;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.AI.Providers;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Runs;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class VisualVerificationAndDraftTests
{
    private sealed class FixedModel : IChatModelProvider
    {
        public string Reply { get; set; } = string.Empty;
        public string? LastImagePath { get; private set; }
        public string? LastMessage { get; private set; }
        public Task<string> GetResponseAsync(string s, string m, string? img = null, CancellationToken ct = default)
        {
            LastMessage = m;
            LastImagePath = img;
            return Task.FromResult(Reply);
        }
    }

    private sealed class RecordingProcessRunner : IProcessRunner
    {
        public List<(string File, IReadOnlyList<string> Args)> Calls { get; } = new();
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add((fileName, arguments));
            return Task.FromResult(new ProcessResult(0, "ok", "", false));
        }
    }

    private sealed class MemoryRecipeStore : IRecipeStore
    {
        public List<RecipeDefinition> Recipes { get; } = new();
        public Task<IReadOnlyList<RecipeDefinition>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeDefinition>>(Recipes);
        public Task<RecipeDefinition?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Recipes.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)));
        public Task SaveAsync(RecipeDefinition recipe, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class NoTraceStore : ITraceStore
    {
        public Task RecordAsync(RecipeTrace trace, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RecipeTrace>> ListAsync(string? recipeId = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeTrace>>(Array.Empty<RecipeTrace>());
    }

    private sealed class NoRunStore : IRunStore
    {
        public Task SaveAsync(RunRecord run, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RunRecord>> ListAsync(int limit = 20, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RunRecord>>(Array.Empty<RunRecord>());
        public Task<RunRecord?> GetAsync(string id, CancellationToken ct = default) => Task.FromResult<RunRecord?>(null);
    }

    [Theory]
    [InlineData("open Calculator and record it", true, "open Calculator")]
    [InlineData("compose an email to alice@example.com with subject Hi and send me a video confirmation", true, "compose an email to alice@example.com with subject Hi")]
    [InlineData("play a match and send me a video", true, "play a match")]
    [InlineData("open Notes with video confirmation", true, "open Notes")]
    [InlineData("record a video while you open Finder", true, "open Finder")]
    [InlineData("record my screen for 20 seconds", false, "record my screen for 20 seconds")]
    [InlineData("record my screen", false, "record my screen")]
    public void VideoConfirmationHelper_ExtractsTaskVideoRequests_WithoutBreakingStandaloneRecord(
        string goal, bool expected, string expectedClean)
    {
        var matched = VideoConfirmationHelper.TryExtract(goal, out var clean);
        Assert.Equal(expected, matched);
        Assert.Equal(expectedClean, clean);
    }

    [Fact]
    public async Task AgentRequestHandler_WrapsTaskWithStartAndStopRecording_WhenVideoConfirmationRequested()
    {
        var device = new FakeDevice();
        device.Intercept = (_, type, args) => type switch
        {
            "mac.record_start" => new NovaCommandResult { Success = true, Message = $"{{\"success\":true,\"recording\":true,\"path\":\"{args["path"]}\"}}" },
            "mac.record_stop" => new NovaCommandResult { Success = true, Message = "{\"success\":true,\"path\":\"/Users/test/Desktop/nova-confirmation.mov\",\"bytes\":123456,\"durationSeconds\":5.2}" },
            _ => null
        };

        var store = new MemoryRecipeStore();
        store.Recipes.Add(new RecipeDefinition
        {
            Id = "math.calculate",
            Title = "Calculate a math expression",
            Params = new() { new() { Name = "expression", Required = true } },
            Steps = new() { new() { Id = "eval", Mechanism = "math", Op = "evaluate", Output = "result", Args = new() { ["expression"] = "{{expression}}" } } },
            Post = new() { new() { Check = "not_empty", Args = new() { ["text"] = "{{result}}" } } }
        });

        var runner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { new MathMechanism() }),
            new DefaultRecipeCheckEvaluator(new RecordingProcessRunner(), device));
        var service = new CapabilityService(store, new CapabilityRouter(new FixedModel()), runner, new NoTraceStore());
        var handler = new AgentRequestHandler(
            service,
            new CompoundPlanner(service),
            (_, _) => Task.FromResult(new AgentRunResult { Status = TerminationReason.Completed, Message = "ok" }),
            new NoRunStore(),
            () => new[] { "Mac" },
            gateway: device);

        var reply = await handler.HandleAsync(
            new NovaAgentRequest { Goal = "calculate 15% of 240 and send me a video confirmation" },
            CancellationToken.None);

        Assert.True(reply.Record.Success);
        Assert.Equal("15% of 240 = 36", reply.Record.Message);
        Assert.Equal("/Users/test/Desktop/nova-confirmation.mov", reply.Body["videoConfirmationPath"]);
        Assert.Contains("Video confirmation saved:", reply.Record.Summary);
        Assert.Contains(device.Log, c => c.Type == "mac.record_start");
        var stopCall = Assert.Single(device.Log, c => c.Type == "mac.record_stop");
        Assert.Equal("8000", stopCall.Args["postRollMs"]);
        Assert.Equal("10000", stopCall.Args["minDurationMs"]);
    }

    [Fact]
    public void VideoConfirmationHelper_ExtractsOptionalExplicitDuration()
    {
        Assert.True(VideoConfirmationHelper.TryExtract(
            "open youtube and play laavan song and send me a 15 second video confirmation",
            out var clean1,
            out var sec1));
        Assert.Equal("open youtube and play laavan song", clean1);
        Assert.Equal(15, sec1);

        Assert.True(VideoConfirmationHelper.TryExtract(
            "calculate 15% of 240 and record it for 20s",
            out var clean2,
            out var sec2));
        Assert.Equal("calculate 15% of 240", clean2);
        Assert.Equal(20, sec2);
    }

    [Fact]
    public async Task AgentRequestHandler_ClientStopsRecording_KeepsRecordingOpenUntilCliFinalizes()
    {
        var device = new FakeDevice();
        device.Intercept = (_, type, _) => type switch
        {
            "mac.record_start" => new NovaCommandResult { Success = true, Message = "{\"success\":true,\"recording\":true,\"path\":\"/Users/test/Desktop/nova-confirmation.mov\"}" },
            "mac.record_stop" => new NovaCommandResult { Success = true, Message = "{\"success\":true,\"path\":\"/Users/test/Desktop/nova-confirmation.mov\",\"bytes\":409600,\"durationSeconds\":10.2}" },
            _ => null
        };

        var store = new MemoryRecipeStore();
        store.Recipes.Add(new RecipeDefinition
        {
            Id = "math.calculate",
            Title = "Calculate a math expression",
            Params = new() { new() { Name = "expression", Required = true } },
            Steps = new() { new() { Id = "eval", Mechanism = "math", Op = "evaluate", Output = "result", Args = new() { ["expression"] = "{{expression}}" } } },
            Post = new() { new() { Check = "not_empty", Args = new() { ["text"] = "{{result}}" } } }
        });

        var runner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { new MathMechanism() }),
            new DefaultRecipeCheckEvaluator(new RecordingProcessRunner(), device));
        var service = new CapabilityService(store, new CapabilityRouter(new FixedModel()), runner, new NoTraceStore());
        var handler = new AgentRequestHandler(
            service,
            new CompoundPlanner(service),
            (_, _) => Task.FromResult(new AgentRunResult { Status = TerminationReason.Completed, Message = "ok" }),
            new NoRunStore(),
            () => new[] { "Mac" },
            gateway: device);

        var reply = await handler.HandleAsync(
            new NovaAgentRequest
            {
                Goal = "calculate 15% of 240 and send me a video confirmation",
                ClientStopsRecording = true
            },
            CancellationToken.None);

        Assert.True(reply.Record.Success);
        Assert.Equal("15% of 240 = 36", reply.Record.Message);
        Assert.Equal(true, reply.Body["videoRecordingPending"]);
        Assert.Contains(device.Log, c => c.Type == "mac.record_start");
        Assert.DoesNotContain(device.Log, c => c.Type == "mac.record_stop");

        // Now CLI prints the answer on screen and calls StopPendingRecordingAsync.
        var (ok, path, dur, err) = await handler.StopPendingRecordingAsync(reply.Record.Id, CancellationToken.None);
        Assert.True(ok, err);
        Assert.Equal("/Users/test/Desktop/nova-confirmation.mov", path);
        Assert.Equal(10.2, dur);
        var stopCall = Assert.Single(device.Log, c => c.Type == "mac.record_stop");
        Assert.Equal("8000", stopCall.Args["postRollMs"]);
        Assert.Equal("10000", stopCall.Args["minDurationMs"]);
    }

    [Fact]
    public async Task NovaAgent_VisualMotionFallback_VerifiesPlaybackViaShortEphemeralClip()
    {
        var h = new Harness("Brave Browser");
        h.Device.Add("Brave Browser", Window("Ocean Waves Official - Media"));

        h.Device.Intercept = (_, type, args) =>
        {
            if (type == "web.inspect")
            {
                // Page title/URL/DOM stay unchanged and mediaPlaying=false (e.g. canvas/custom player),
                // forcing AX/DOM verification to fail so the short visual motion fallback runs.
                const string json =
                    "{\"success\":true,\"url\":\"https://media.example.org/watch?v=1\",\"title\":\"Ocean Waves Official\",\"mediaPlaying\":false," +
                    "\"elements\":[{\"id\":1,\"tag\":\"button\",\"role\":\"button\",\"text\":\"Play\"}]}";
                return new NovaCommandResult { Success = true, Message = json };
            }
            if (type == "web.click")
            {
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"clicked\":\"Play\"}" };
            }
            if (type == "mac.verify_video_motion")
            {
                Assert.True(int.Parse(args["duration"]) <= 10, "Internal verification clip must never exceed 10 seconds.");
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"moving\":true,\"framesChecked\":4,\"maxDeltaPercent\":19.4,\"durationSeconds\":4.0}" };
            }
            return null;
        };

        h.Ai.IntentResponses.Enqueue(IntentJson.Single(
            "Brave Browser", "play ocean waves", "play_media",
            new Dictionary<string, string> { ["query"] = "ocean waves" }));
        h.Ai.SayRaw(
            "{\"type\":\"computer.find_and_press\",\"arguments\":{\"ref\":2},\"reason\":\"click play button\"}",
            "{\"type\":\"agent.subtask_done\",\"arguments\":{\"evidence\":[0]},\"message\":\"video playing\"}");

        var res = await h.RunAsync("play ocean waves");

        Assert.True(res.Success, res.Message);
        Assert.Contains(h.Device.Log, c => c.Type == "mac.verify_video_motion");
        Assert.Contains("ephemeral 4s local video motion check", res.Subgoals[0].Evidence, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NovaAgent_ScreenshotVerificationFallback_VerifiesAndDeletesTempScreenshot()
    {
        var tempPng = Path.Combine(Path.GetTempPath(), $"nova-test-shot-{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(tempPng, new byte[] { 137, 80, 78, 71 }); // minimal dummy PNG header

        try
        {
            var h = new Harness("Notes");
            h.Device.Add("Notes", Window("Notes"), Button("Toggle Theme"));
            h.Device.Intercept = (_, type, _) => type == "mac.screenshot"
                ? new NovaCommandResult { Success = true, Message = $"Screenshot captured: {tempPng}" }
                : null;

            h.Ai.IntentResponses.Enqueue(IntentJson.Single("Notes", "switch to dark appearance", "toggle_theme"));
            // Press button (AX tree stays unchanged so AX verifier fails -> triggers screenshot fallback).
            h.Ai.Say(
                Reply.Press("Toggle Theme"),
                Reply.Done("Toggle Theme"));
            h.Ai.VisualVerifyResponses.Enqueue("{\"verified\":true,\"observed\":\"App background switched to dark appearance.\"}");

            var res = await h.RunAsync("switch to dark appearance");

            Assert.True(res.Success, res.Message);
            Assert.Contains(h.Device.Log, c => c.Type == "mac.screenshot");
            Assert.Contains("ephemeral screenshot", res.Subgoals[0].Evidence, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(tempPng), "Internal verification screenshot must be deleted immediately after checking.");
        }
        finally
        {
            if (File.Exists(tempPng)) File.Delete(tempPng);
        }
    }

    [Fact]
    public async Task DraftMechanism_DraftsEmailMessageAndReply_AndNeverSends()
    {
        var recipeDir = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Nova.Server", "Knowledge", "Recipes"));

        var proc = new RecordingProcessRunner();
        var device = new FakeDevice();
        device.Intercept = (_, type, _) => type == "web.read"
            ? new NovaCommandResult { Success = true, Message = "{\"success\":true,\"title\":\"Inbox\",\"url\":\"https://mail.example.org\",\"text\":\"Can we move the meeting to 3pm?\"}" }
            : null;

        // 1. draft.email
        var emailRecipe = JsonSerializer.Deserialize<RecipeDefinition>(
            await File.ReadAllTextAsync(Path.Combine(recipeDir, "draft.email.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var emailModel = new FixedModel { Reply = "{\"subject\":\"Meeting reschedule\",\"body\":\"Hi Alex, 3pm works for me. Best, Harshit\"}" };
        var emailRunner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { new DraftMechanism(emailModel, proc, device) }),
            new DefaultRecipeCheckEvaluator(proc, device));

        var emailRes = await emailRunner.RunAsync(emailRecipe, new Dictionary<string, string>
        {
            ["to"] = "alex@example.com",
            ["topic"] = "agree to 3pm meeting"
        }, CancellationToken.None);
        Assert.True(emailRes.Ok, emailRes.Error);
        var emailOutcome = CapabilityOutcome.Finished(new RouteDecision { Goal = "draft email", Recipe = emailRecipe }, emailRes);
        Assert.True(emailOutcome.Verified);
        Assert.Contains("Subject: Meeting reschedule", emailOutcome.Message);
        Assert.Contains("NOT sent", emailOutcome.Message);
        Assert.Contains(proc.Calls, c => c.File == "/usr/bin/open" && c.Args[0].StartsWith("mailto:alex%40example.com", StringComparison.OrdinalIgnoreCase));

        // 2. draft.message
        var msgRecipe = JsonSerializer.Deserialize<RecipeDefinition>(
            await File.ReadAllTextAsync(Path.Combine(recipeDir, "draft.message.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var msgModel = new FixedModel { Reply = "Hey! Running 10 mins late, see you soon." };
        var msgRunner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { new DraftMechanism(msgModel, proc, device) }),
            new DefaultRecipeCheckEvaluator(proc, device));

        var msgRes = await msgRunner.RunAsync(msgRecipe, new Dictionary<string, string>
        {
            ["recipient"] = "Sam",
            ["topic"] = "running 10 minutes late"
        }, CancellationToken.None);
        Assert.True(msgRes.Ok, msgRes.Error);
        Assert.Contains("Running 10 mins late", msgRes.Trace[0].Evidence);
        Assert.Contains("NOT sent", msgRes.Trace[0].Evidence);

        // 3. draft.reply reads active browser tab when context is empty
        var replyRecipe = JsonSerializer.Deserialize<RecipeDefinition>(
            await File.ReadAllTextAsync(Path.Combine(recipeDir, "draft.reply.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var replyModel = new FixedModel { Reply = "Sounds good, 3pm works great for me!" };
        var replyRunner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { new DraftMechanism(replyModel, proc, device) }),
            new DefaultRecipeCheckEvaluator(proc, device));

        var replyRes = await replyRunner.RunAsync(replyRecipe, new Dictionary<string, string>
        {
            ["deviceId"] = "Mac",
            ["intent"] = "say yes"
        }, CancellationToken.None);
        Assert.True(replyRes.Ok, replyRes.Error);
        Assert.Contains("Can we move the meeting to 3pm?", replyModel.LastMessage ?? string.Empty);
        Assert.Contains("3pm works great", replyRes.Trace[0].Evidence);
    }

    [Fact]
    public async Task FastRoutes_MatchesRecordScreen_AndScreenRecordRecipeLoads()
    {
        var recipePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Nova.Server", "Knowledge", "Recipes", "screen.record.json"));
        var recipe = JsonSerializer.Deserialize<RecipeDefinition>(
            await File.ReadAllTextAsync(recipePath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        var d1 = FastRoutes.TryMatch("record my screen", new[] { recipe });
        Assert.NotNull(d1);
        Assert.Equal("screen.record", d1!.Recipe!.Id);
        Assert.Equal("10", d1.Arguments["duration"]);

        var d2 = FastRoutes.TryMatch("record my screen for 30 seconds", new[] { recipe });
        Assert.NotNull(d2);
        Assert.Equal("30", d2!.Arguments["duration"]);
    }

    [Fact]
    public void MacScreenRecorder_StopDelay_PreventsZeroSecondClipsAndAddsPostRoll()
    {
        // Fast 50ms task still waits ~9.95s so clip is >= 10s (never 0s / 1-frame).
        var fastDelay = MacScreenRecorder.ComputeStopDelayMs(elapsedMs: 50, postRollMs: 8000, minDurationMs: 10000);
        Assert.Equal(9950, fastDelay);

        // Long 23s task still keeps a full 8s post-roll so final playback/state is clearly visible.
        var longDelay = MacScreenRecorder.ComputeStopDelayMs(elapsedMs: 23000, postRollMs: 8000, minDurationMs: 10000);
        Assert.Equal(8000, longDelay);

        // Explicit longer user request (e.g. 20s) is respected up to 60s.
        var explicitDelay = MacScreenRecorder.ComputeStopDelayMs(elapsedMs: 5000, postRollMs: 20000, minDurationMs: 20000);
        Assert.Equal(20000, explicitDelay);

        // Unresolved template placeholder falls back to Desktop timestamped filename.
        var resolved = MacScreenRecorder.ResolveUserOutputPath("{{path}}", "nova-recording");
        Assert.DoesNotContain("{{path}}", resolved);
        Assert.EndsWith(".mov", resolved, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class CapturingHttpHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\"{\\\"verified\\\":true}\"}}]}",
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }

    [Fact]
    public async Task OpenAiCompatibleProvider_UsesVisionModelAndJpegMimeForImages_AndKeepsTextModelOtherwise()
    {
        var tempJpg = Path.Combine(Path.GetTempPath(), $"nova-test-sb-{Guid.NewGuid():N}.jpg");
        await File.WriteAllBytesAsync(tempJpg, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 });

        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Model:BaseUrl"] = "https://api.groq.com/openai/v1",
                    ["Model:Model"] = "openai/gpt-oss-120b",
                    ["Model:VisionModel"] = "meta-llama/llama-4-scout-17b-16e-instruct",
                    ["Model:ReasoningEffort"] = "low",
                    ["Model:ApiKey"] = "gsk_test"
                })
                .Build();

            var handler = new CapturingHttpHandler();
            var provider = new OpenAiCompatibleProvider(new HttpClient(handler), config);

            // 1. Text-only call uses Model:Model + reasoning_effort.
            await provider.GetResponseAsync("sys", "hello", null, CancellationToken.None);
            Assert.Contains("\"model\":\"openai/gpt-oss-120b\"", handler.Bodies[0]);
            Assert.Contains("\"reasoning_effort\":\"low\"", handler.Bodies[0]);

            // 2. Image call uses Model:VisionModel + image/jpeg data URL, without reasoning_effort.
            await provider.GetResponseAsync("sys", "inspect storyboard", tempJpg, CancellationToken.None);
            Assert.Contains("\"model\":\"meta-llama/llama-4-scout-17b-16e-instruct\"", handler.Bodies[1]);
            Assert.Contains("data:image/jpeg;base64,", handler.Bodies[1]);
            Assert.DoesNotContain("reasoning_effort", handler.Bodies[1]);

            // 3. Google host override does not send a vendor-prefixed Groq vision model.
            var googleModel = OpenAiCompatibleProvider.SelectModel(
                "https://generativelanguage.googleapis.com/v1beta/openai",
                "gemini-3.5-flash-lite",
                "meta-llama/llama-4-scout-17b-16e-instruct",
                null,
                hasImage: true,
                out var usedVision);
            Assert.Equal("gemini-3.5-flash-lite", googleModel);
            Assert.False(usedVision);
        }
        finally
        {
            if (File.Exists(tempJpg)) File.Delete(tempJpg);
        }
    }

    [Fact]
    public async Task NovaAgent_StoryboardVisualVerification_ConfirmsPlaybackAndDeletesStoryboard()
    {
        var tempStoryboard = Path.Combine(Path.GetTempPath(), $"nova-test-storyboard-{Guid.NewGuid():N}.jpg");
        await File.WriteAllBytesAsync(tempStoryboard, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 });

        try
        {
            var h = new Harness("Brave Browser");
            h.Device.Add("Brave Browser", Window("Ocean Waves Official - Media"));

            h.Device.Intercept = (_, type, args) =>
            {
                if (type == "web.inspect")
                {
                    return new NovaCommandResult
                    {
                        Success = true,
                        Message = "{\"success\":true,\"url\":\"https://media.example.org/watch?v=1\",\"title\":\"Ocean Waves Official\",\"mediaPlaying\":false,\"elements\":[{\"id\":1,\"tag\":\"button\",\"role\":\"button\",\"text\":\"Play\"}]}"
                    };
                }
                if (type == "web.click")
                    return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"clicked\":\"Play\"}" };
                if (type == "mac.capture_storyboard")
                {
                    var dur = int.Parse(args["duration"]);
                    Assert.InRange(dur, 3, 10);
                    return new NovaCommandResult
                    {
                        Success = true,
                        Message = JsonSerializer.Serialize(new
                        {
                            success = true,
                            moving = true,
                            framesChecked = 4,
                            maxDeltaPercent = 22.5,
                            durationSeconds = 4.0,
                            frameTimestamps = new[] { 0.3, 1.4, 2.6, 3.8 },
                            storyboardPath = tempStoryboard
                        })
                    };
                }
                return null;
            };

            h.Ai.IntentResponses.Enqueue(IntentJson.Single(
                "Brave Browser", "play ocean waves", "play_media",
                new Dictionary<string, string> { ["query"] = "ocean waves" }));
            h.Ai.SayRaw(
                "{\"type\":\"computer.find_and_press\",\"arguments\":{\"ref\":2},\"reason\":\"click play\"}",
                "{\"type\":\"agent.subtask_done\",\"arguments\":{\"evidence\":[0]},\"message\":\"playing\"}");
            h.Ai.VisualVerifyResponses.Enqueue(
                "{\"verified\":true,\"state\":\"completed\",\"observed\":\"Video advanced from 0:00 in frame 1 to 0:03 in frame 4 with active frames.\",\"next_action\":\"none\"}");

            var res = await h.RunAsync("play ocean waves");

            Assert.True(res.Success, res.Message);
            Assert.Contains(h.Device.Log, c => c.Type == "mac.capture_storyboard");
            Assert.Contains("4-frame 4s storyboard", res.Subgoals[0].Evidence, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(tempStoryboard), "Ephemeral verification storyboard must be deleted immediately.");
        }
        finally
        {
            if (File.Exists(tempStoryboard)) File.Delete(tempStoryboard);
        }
    }

    [Fact]
    public async Task NovaAgent_StoryboardVisualFeedback_GuidesPlannerToNextActionWhenPaused()
    {
        var tempStoryboard = Path.Combine(Path.GetTempPath(), $"nova-test-sb-paused-{Guid.NewGuid():N}.jpg");
        await File.WriteAllBytesAsync(tempStoryboard, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 });

        try
        {
            var h = new Harness("Brave Browser");
            h.Device.Add("Brave Browser", Window("Ocean Waves Official - Media"));
            var playClicked = false;

            h.Device.Intercept = (_, type, _) =>
            {
                if (type == "web.inspect")
                {
                    var playing = playClicked ? "true" : "false";
                    return new NovaCommandResult
                    {
                        Success = true,
                        Message = $"{{\"success\":true,\"url\":\"https://media.example.org/watch?v=1\",\"title\":\"Ocean Waves Official\",\"mediaPlaying\":{playing},\"elements\":[{{\"id\":1,\"tag\":\"a\",\"role\":\"link\",\"text\":\"Ocean Waves Official\"}},{{\"id\":2,\"tag\":\"button\",\"role\":\"button\",\"text\":\"Play\"}}]}}"
                    };
                }
                if (type == "web.click")
                {
                    // First click is on ref 2 (link), second click is on ref 3 (Play button).
                    if (h.Device.Log.Count(c => c.Type == "web.click") >= 2) playClicked = true;
                    return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"clicked\":\"ok\"}" };
                }
                if (type == "mac.capture_storyboard")
                {
                    return new NovaCommandResult
                    {
                        Success = true,
                        Message = JsonSerializer.Serialize(new
                        {
                            success = true,
                            moving = false,
                            framesChecked = 4,
                            maxDeltaPercent = 0.1,
                            durationSeconds = 4.0,
                            frameTimestamps = new[] { 0.3, 1.4, 2.6, 3.8 },
                            storyboardPath = tempStoryboard
                        })
                    };
                }
                return null;
            };

            h.Ai.IntentResponses.Enqueue(IntentJson.Single(
                "Brave Browser", "play ocean waves", "play_media",
                new Dictionary<string, string> { ["query"] = "ocean waves" }));
            h.Ai.SayRaw(
                "{\"type\":\"computer.find_and_press\",\"arguments\":{\"ref\":2},\"reason\":\"open video\"}",
                "{\"type\":\"agent.subtask_done\",\"arguments\":{\"evidence\":[0]},\"message\":\"done\"}",
                "{\"type\":\"computer.find_and_press\",\"arguments\":{\"ref\":3},\"reason\":\"click Play based on visual feedback\"}",
                "{\"type\":\"agent.subtask_done\",\"arguments\":{\"evidence\":[0]},\"message\":\"now playing\"}");
            h.Ai.VisualVerifyResponses.Enqueue(
                "{\"verified\":false,\"state\":\"paused\",\"observed\":\"Player stayed frozen at 0:00 across frames 1-4.\",\"next_action\":\"click the Play button\"}");

            var res = await h.RunAsync("play ocean waves");

            Assert.True(res.Success, res.Message);
            Assert.False(File.Exists(tempStoryboard), "Ephemeral storyboard must be deleted immediately.");
            // Verify the 3rd planner call actually received the visual timeline next_action guidance!
            Assert.True(h.Ai.Calls.Count >= 3);
            Assert.Contains("paused", h.Ai.Calls[2].Feedback, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("click the Play button", h.Ai.Calls[2].Feedback, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (File.Exists(tempStoryboard)) File.Delete(tempStoryboard);
        }
    }

    [Fact]
    public async Task NovaAgent_MidSubgoalVisualGuidance_InjectsStoryboardHintAfterTwoRecoveries()
    {
        var tempStoryboard = Path.Combine(Path.GetTempPath(), $"nova-test-sb-stuck-{Guid.NewGuid():N}.jpg");
        await File.WriteAllBytesAsync(tempStoryboard, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 });

        try
        {
            var h = new Harness("Notes");
            h.Device.Add("Notes", Window("Notes"), Button("Wrong A"), Button("Wrong B"), Button("Real Save"));
            var saved = false;

            h.Device.Intercept = (_, type, args) =>
            {
                if (type == "computer.find_and_press")
                {
                    if (args.TryGetValue("titleEquals", out var t) && t == "Real Save")
                    {
                        saved = true;
                        h.Device.Add("Notes", Text("Saved successfully"));
                        return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"action\":\"AXPress\",\"title\":\"Real Save\"}" };
                    }
                    return new NovaCommandResult { Success = false, Message = "{\"success\":false,\"error\":\"button disabled\"}" };
                }
                if (type == "mac.capture_storyboard")
                {
                    return new NovaCommandResult
                    {
                        Success = true,
                        Message = JsonSerializer.Serialize(new
                        {
                            success = true,
                            moving = false,
                            framesChecked = 4,
                            maxDeltaPercent = 0.0,
                            durationSeconds = 4.0,
                            frameTimestamps = new[] { 0.3, 1.4, 2.6, 3.8 },
                            storyboardPath = tempStoryboard
                        })
                    };
                }
                return null;
            };

            h.Ai.IntentResponses.Enqueue(IntentJson.Single("Notes", "save the note", "save_note"));
            h.Ai.Say(
                Reply.Press("Wrong A"),   // fails -> recovery 1
                Reply.Press("Wrong B"),   // fails -> recovery 2 -> triggers mid-subgoal visual storyboard!
                Reply.Press("Real Save"), // guided by visual storyboard!
                Reply.Done("Saved successfully"));
            h.Ai.VisualVerifyResponses.Enqueue(
                "{\"verified\":false,\"state\":\"unchanged\",\"observed\":\"Wrong A and Wrong B are grayed out; Real Save is active.\",\"next_action\":\"press Real Save\"}");

            var res = await h.RunAsync("save the note");

            Assert.True(saved);
            Assert.True(res.Success, res.Message);
            Assert.False(File.Exists(tempStoryboard), "Ephemeral guidance storyboard must be deleted immediately.");
            Assert.Contains(h.Ai.Calls, c => c.Feedback.Contains("press Real Save", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (File.Exists(tempStoryboard)) File.Delete(tempStoryboard);
        }
    }

    [Fact]
    public void SubgoalVerifier_RejectsMediaPlaybackOnSearchResultsPage_AndAllowsWatchPage()
    {
        var sub = new SubgoalState { Index = 2, Goal = "play the first video result" };
        var inputs = new[] { "shararat song" };

        // Exact repro of hover-preview false positive on search results page: must be rejected.
        var searchObs = new AccessibilityObservation
        {
            Application = "Brave Browser",
            Elements = new List<AccessibilityElement>
            {
                new()
                {
                    Role = "AXWindow",
                    Title = "shararat song - VideoSite - Brave Browser",
                    Value = "https://video.example.org/results?search_query=shararat+song",
                    Description = "media playing",
                    Enabled = true
                },
                new()
                {
                    Role = "AXTextField",
                    SubRole = "dom:url",
                    Title = "Address and search bar",
                    Value = "https://video.example.org/results?search_query=shararat+song",
                    Enabled = true
                }
            }
        };
        var searchIndex = ObservationIndex.Create(searchObs, 1, 80);
        Assert.False(SubgoalVerifier.TryVerifyMediaPlayback(searchIndex, sub, inputs, out _));

        // Actual media player page with matching title and active playback: must pass.
        var watchObs = new AccessibilityObservation
        {
            Application = "Brave Browser",
            Elements = new List<AccessibilityElement>
            {
                new()
                {
                    Role = "AXWindow",
                    Title = "Shararat Official Video - VideoSite - Brave Browser",
                    Value = "https://video.example.org/watch?v=abc123",
                    Description = "media playing",
                    Enabled = true
                }
            }
        };
        var watchIndex = ObservationIndex.Create(watchObs, 1, 80);
        Assert.True(SubgoalVerifier.TryVerifyMediaPlayback(watchIndex, sub, inputs, out var evidence));
        Assert.Contains("Shararat Official Video", evidence);
    }

    [Fact]
    public void NovaAgent_HasRenderedResultForQuery_WaitsForActualMatchingResultLinks()
    {
        // Stale homepage links still present right after SPA URL changed to /results?search_query=shararat+song.
        var staleDom = new AccessibilityObservation
        {
            Application = "Brave Browser",
            Elements = new List<AccessibilityElement>
            {
                new() { Role = "AXWindow", Title = "shararat song - VideoSite", Value = "https://video.example.org/results?search_query=shararat+song" },
                new() { Role = "AXSearchField", Title = "Search", Value = "shararat song", SubRole = "dom:1" },
                new() { Role = "AXLink", Title = "Mix - LAAVAN Official Video", SubRole = "dom:2" }
            }
        };
        Assert.False(NovaAgent.HasRenderedResultForQuery(staleDom, "shararat song"));

        // Freshly rendered search results contain a matching link.
        var freshDom = new AccessibilityObservation
        {
            Application = "Brave Browser",
            Elements = new List<AccessibilityElement>
            {
                new() { Role = "AXWindow", Title = "shararat song - VideoSite", Value = "https://video.example.org/results?search_query=shararat+song" },
                new() { Role = "AXSearchField", Title = "Search", Value = "shararat song", SubRole = "dom:1" },
                new() { Role = "AXLink", Title = "Shararat - 8K Video | Official", SubRole = "dom:2" }
            }
        };
        Assert.True(NovaAgent.HasRenderedResultForQuery(freshDom, "shararat song"));
    }

    [Fact]
    public void NovaAgent_TryVerifySiteSearch_AcceptsManualTypeAndSuggestionClick()
    {
        // Repro of run 5ce0af7a0a75: planner typed with submit=false, then clicked search suggestion
        // and the URL/title updated to the search results page.
        var state = new AgentExecutionState { OriginalGoal = "open site and play shararat song" };
        var initialObs = new AccessibilityObservation
        {
            Application = "Brave Browser",
            Elements = new List<AccessibilityElement>
            {
                new() { Role = "AXWindow", Title = "VideoSite", Value = "https://video.example.org/" }
            }
        };
        var sub = new SubgoalState
        {
            Index = 1,
            Goal = "search for shararat song",
            NavigationBaseline = NavigationEvidence.Capture(initialObs)
        };
        state.Subgoals.Add(new SubgoalState { Index = 0, Goal = "open site" });
        state.Subgoals.Add(sub);

        // Before results load (still at homepage URL), must not verify.
        state.Observation = ObservationIndex.Create(initialObs, 1, 80);
        state.Ledger.Add(new ActionRecord
        {
            SubgoalIndex = 1,
            Type = "computer.type",
            DispatchedType = "web.type",
            DispatchedArguments = new() { ["submit"] = "false", ["text"] = "shararat song" },
            Outcome = ActionOutcome.Succeeded
        });
        Assert.False(NovaAgent.TryVerifySiteSearch(state, sub, "shararat song", out _));

        // After clicking suggestion / pressing Enter and landing on results URL, must verify!
        state.Ledger.Add(new ActionRecord
        {
            SubgoalIndex = 1,
            Type = "computer.find_and_press",
            DispatchedType = "web.click",
            Outcome = ActionOutcome.Succeeded
        });
        state.Observation = ObservationIndex.Create(new AccessibilityObservation
        {
            Application = "Brave Browser",
            Elements = new List<AccessibilityElement>
            {
                new() { Role = "AXWindow", Title = "shararat song - VideoSite", Value = "https://video.example.org/results?search_query=shararat+song" }
            }
        }, 2, 80);

        Assert.True(NovaAgent.TryVerifySiteSearch(state, sub, "shararat song", out var evidence));
        Assert.Contains("shararat song", evidence, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SubgoalVerifier_Verify_NeverAcceptsMiniplayerPauseButtonOnSearchResultsPage()
    {
        // Exact repro of run da38c51bbfbb: on /results?search_query=kalyani+song, clicking Play (k)
        // on a miniplayer changed AXWindow and added Pause (k), which previously fell through to
        // generic delta verification and falsely marked "play kalyani song" as verified.
        var state = new AgentExecutionState { OriginalGoal = "open site and play kalyani song" };
        var baselineObs = new AccessibilityObservation
        {
            Application = "Brave Browser",
            Elements = new List<AccessibilityElement>
            {
                new() { Role = "AXWindow", Title = "Old Song - VideoSite", Value = "https://video.example.org/watch?v=old" },
                new() { Role = "AXTextField", SubRole = "dom:url", Title = "Address and search bar", Value = "https://video.example.org/watch?v=old" }
            }
        };
        var sub = new SubgoalState
        {
            Index = 1,
            Goal = "play kalyani song",
            Baseline = ObservationIndex.Create(baselineObs, 1, 80),
            NavigationBaseline = NavigationEvidence.Capture(baselineObs)
        };
        state.Subgoals.Add(new SubgoalState { Index = 0, Goal = "open site" });
        state.Subgoals.Add(sub);
        state.Ledger.Add(new ActionRecord
        {
            SubgoalIndex = 1,
            Type = "computer.find_and_press",
            DispatchedType = "web.click",
            Outcome = ActionOutcome.Succeeded,
            GenerationBefore = 1
        });

        var freshObs = new AccessibilityObservation
        {
            Application = "Brave Browser",
            Elements = new List<AccessibilityElement>
            {
                new() { Role = "AXWindow", Title = "kalyani song - VideoSite", Value = "https://video.example.org/results?search_query=kalyani+song", Description = "media playing" },
                new() { Role = "AXTextField", SubRole = "dom:url", Title = "Address and search bar", Value = "https://video.example.org/results?search_query=kalyani+song" },
                new() { Role = "AXButton", SubRole = "dom:5", Title = "Pause (k)" }
            }
        };
        var fresh = ObservationIndex.Create(freshObs, 2, 80);
        var claim = new EvidenceClaim
        {
            Message = "done",
            EvidenceIdentities = new[] { fresh.Identity[0], fresh.Identity[2] }
        };

        var verdict = SubgoalVerifier.Verify(state, sub, fresh, claim, new[] { "kalyani song" });
        Assert.False(verdict.Verified);
        Assert.Contains("search results page", verdict.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WebDomAdapter_ClickCommand_IncludesHrefForDriftProtection()
    {
        var link = new AccessibilityElement
        {
            Role = "AXLink",
            SubRole = "dom:37",
            Title = "KALYANI (with Shreya Ghoshal)",
            Description = "/watch?v=mQbZQKyIT2U"
        };
        var action = new NovaAgentAction { Type = "computer.find_and_press" };

        Assert.True(WebDomAdapter.TryBuildWebCommand(action, link, "play kalyani song", out var cmd));
        Assert.Equal("web.click", cmd.Type);
        Assert.Equal("37", cmd.Arguments["id"]);
        Assert.Equal("KALYANI (with Shreya Ghoshal)", cmd.Arguments["text"]);
        Assert.Equal("/watch?v=mQbZQKyIT2U", cmd.Arguments["href"]);
    }

    [Fact]
    public async Task ActionGate_AllowsPlannerSelectedWebLink_WhenMultipleSearchResultLinksShareTitle()
    {
        // Exact repro of run c8bc79c18134: two DOM <a> links (thumbnail + title, or official + lyric)
        // both start with "Kesariya - Brahmāstra...". Selecting one via ref must NOT fail with
        // SelectorAmbiguous / NeedsClarification.
        var h = new Harness("Brave Browser");
        h.Device.Add("Brave Browser", Window("kesariya - VideoSite"));
        var clickedWatch = false;

        h.Device.Intercept = (_, type, args) =>
        {
            if (type == "web.inspect")
            {
                var json = clickedWatch
                    ? "{\"success\":true,\"url\":\"https://video.example.org/watch?v=BddP6PYo2gs\",\"title\":\"Kesariya - Brahmāstra Official\",\"mediaPlaying\":true,\"elements\":[]}"
                    : "{\"success\":true,\"url\":\"https://video.example.org/results?search_query=kesariya\",\"title\":\"kesariya - VideoSite\",\"mediaPlaying\":false,\"elements\":[{\"id\":1,\"tag\":\"a\",\"role\":\"link\",\"text\":\"Kesariya - Brahmāstra | Ranbir Kapoor, Alia Bhat\",\"href\":\"/watch?v=BddP6PYo2gs\"},{\"id\":2,\"tag\":\"a\",\"role\":\"link\",\"text\":\"Kesariya - Brahmāstra | Ranbir Kapoor, Alia Bhat\",\"href\":\"/watch?v=BddP6PYo2gs&pp=abc\"}]}";
                return new NovaCommandResult { Success = true, Message = json };
            }
            if (type == "web.click")
            {
                clickedWatch = true;
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"clicked\":\"Kesariya\"}" };
            }
            return null;
        };

        h.Ai.IntentResponses.Enqueue(IntentJson.Single(
            "Brave Browser", "play kesariya song", "play_media",
            new Dictionary<string, string> { ["query"] = "kesariya" }));
        h.Ai.SayRaw(
            "{\"type\":\"computer.find_and_press\",\"arguments\":{\"ref\":2},\"reason\":\"click first kesariya result\"}");

        var res = await h.RunAsync("play kesariya song");

        Assert.True(res.Success, res.Message);
        Assert.True(clickedWatch);
        Assert.Contains(h.Device.Log, c => c.Type == "web.click" && c.Args.GetValueOrDefault("href") == "/watch?v=BddP6PYo2gs");
    }

    [Fact]
    public async Task AgentRequestHandler_StopsRecordingImmediately_WhenRunPausesForClarification()
    {
        var device = new FakeDevice();
        device.Intercept = (_, type, _) => type switch
        {
            "mac.record_start" => new NovaCommandResult { Success = true, Message = "{\"success\":true,\"recording\":true,\"path\":\"/Users/test/Desktop/nova-confirmation.mov\"}" },
            "mac.record_stop" => new NovaCommandResult { Success = true, Message = "{\"success\":true,\"path\":\"/Users/test/Desktop/nova-confirmation.mov\",\"bytes\":1024,\"durationSeconds\":2.0}" },
            _ => null
        };

        var store = new MemoryRecipeStore();
        var runner = new RecipeRunner(
            new MechanismRegistry(Array.Empty<IMechanism>()),
            new DefaultRecipeCheckEvaluator(new RecordingProcessRunner(), device));
        var service = new CapabilityService(store, new CapabilityRouter(new FixedModel()), runner, new NoTraceStore());
        var handler = new AgentRequestHandler(
            service,
            new CompoundPlanner(service),
            (_, _) => Task.FromResult(new AgentRunResult
            {
                Status = TerminationReason.NeedsClarification,
                Message = "Which Alice?"
            }),
            new NoRunStore(),
            () => new[] { "Mac" },
            gateway: device);

        var reply = await handler.HandleAsync(
            new NovaAgentRequest
            {
                Goal = "open chat and call Alice and send me a video confirmation",
                ClientStopsRecording = true
            },
            CancellationToken.None);

        Assert.Equal("NeedsClarification", reply.Record.Status);
        Assert.False(reply.Body.ContainsKey("videoRecordingPending"));
        Assert.Contains(device.Log, c => c.Type == "mac.record_stop");
    }
}
