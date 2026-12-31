using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nova.Core.Commands;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;

namespace Nova.Server.AI.GenericAgent;

/// <summary>
/// General "one last try" visual screen-recording execution runner.
///
/// Triggered automatically by <see cref="GenericNovaAgent"/> when standard DOM / Accessibility
/// retries fail or stall. Starts a continuous full-execution screen recording from start to finish
/// (<c>mac.record_start</c> -> live 0..1000 coordinate-gridded visual frames -> real OS pointer/key
/// execution -> <c>mac.record_stop</c>), enforcing the exact same send/delete safety gates and
/// deleting temporary internal recovery recordings/frames immediately in <c>finally</c>.
///
/// Zero hardcoded apps or websites.
/// </summary>
public sealed class VisualScreenFallbackRunner
{
    public const int DefaultMaxSteps = 12;

    private static readonly Regex ConsequentialTarget = new(
        @"\b(?:send|submit|delete|remove|trash|buy|purchase|pay\s*now|checkout|place\s+order|post|publish|call|dial|transfer|confirm\s+order|forward|reply\s+all)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SearchTarget = new(
        @"\b(?:search|find|filter|address|url|location|spotlight|lookup)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const string VisualSystemPrompt = """
You are Nova's visual screen-recording fallback executor. Standard DOM/Accessibility retries failed, so you are now operating directly from live screen frames while the full execution is being recorded.

Each image has a cyan 0..1000 x 0..1000 normalized coordinate grid overlaid (origin 0,0 is top-left; 1000,1000 is bottom-right; axis labels 100..900 mark grid lines).
Inspect the live screen carefully and output EXACTLY ONE raw JSON object (no markdown fences, no commentary) choosing the single best next action:

Actions:
- {"action":"click","x":500,"y":300,"target":"short label of what is at (x,y)","consequential":false}
- {"action":"double_click","x":500,"y":300,"target":"short label","consequential":false}
- {"action":"right_click","x":500,"y":300,"target":"short label"}
- {"action":"hover","x":500,"y":300,"target":"element to hover so hidden buttons/menus appear"}
- {"action":"type","text":"text to type","press_enter":false,"x":500,"y":300,"target":"input box label"} (x,y optional if already focused)
- {"action":"key","key":"enter|escape|tab|down|up|left|right|space|backspace|cmd+a|cmd+l|cmd+w","target":"why","consequential":false}
- {"action":"scroll","direction":"down|up","amount":6,"x":500,"y":500,"target":"area to scroll"}
- {"action":"focus","mode":"focus_app|hide_others|show_desktop","app":"optional app name"}
- {"action":"wait","seconds":2}
- {"action":"ask_user","kind":"confirm|clarify","question":"concise question"}
- {"action":"done","verified":true,"message":"short natural human reply saying what was done, plain text with no markdown or technical/verification jargon"}

Rules:
1. Aim precisely using the 0..1000 grid lines (pick the exact visual center of buttons, menu items, icons, or thumbnails).
2. If an app or site has broader categories/tags instead of an exact narrow phrase, pick the closest matching broader category or visible item rather than fixating.
3. If controls only appear on hover (cards, comment menus, toolbar overlays), use "hover" first or click the revealed menu item directly.
4. Set "consequential":true if clicking/submitting sends a message/email, posts/deletes content, buys/pays, or performs an irreversible change. If user confirmation is already GRANTED (confirm=true), proceed directly without asking again.
5. Distinguish open app preview windows, dialogs, and popovers (window borders, traffic-light dots, toolbars, open choosers) from the actual applied desktop/system result. If a selection popover, dropdown, or target chooser is still open on screen, click the required option inside it to actually apply the change FIRST, and then use {"action":"focus","mode":"show_desktop"} before verifying desktop/wallpaper results.
6. Only return {"action":"done","verified":true,...} once the final screen frame visually confirms the real applied result (never while an unapplied preview or open chooser popover is still on screen).
""";

    private readonly IDeviceCommandGateway _gateway;
    private readonly IChatModelProvider _visionModel;

    public int MaxSteps { get; set; } = DefaultMaxSteps;

    /// <summary>Injectable delay so unit tests run with zero real sleeps.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } =
        (span, ct) => span <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(span, ct);

    public VisualScreenFallbackRunner(
        IDeviceCommandGateway gateway,
        IChatModelProvider visionModel)
    {
        _gateway = gateway;
        _visionModel = visionModel;
    }

    public async Task<AgentRunResult?> TryRecoverAsync(
        NovaAgentRequest request,
        GenericToolSession toolSession,
        string primaryFailureReason,
        List<ActionSummary> existingActions,
        int startingStepNumber,
        int recoveryCount,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(toolSession.DeviceId))
            return null;

        ct.ThrowIfCancellationRequested();

        var recoveryId = Guid.NewGuid().ToString("N")[..10];
        var tempRecDir = Path.Combine(Path.GetTempPath(), "nova-visual-recovery");
        var tempRecPath = Path.Combine(tempRecDir, $"recovery-{recoveryId}.mov");
        var startedRecording = false;
        string? recordedVideoPath = null;
        var stepNumber = startingStepNumber;
        var visualLog = new List<string>();
        var lastSignature = string.Empty;
        var repeatCount = 0;

        try
        {
            // Start continuous full-execution screen recording from start to finish of this last-try pass.
            var recStart = await _gateway.SendAsync(
                toolSession.DeviceId,
                "mac.record_start",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["path"] = tempRecPath,
                    ["warmupMs"] = "300"
                },
                ct);
            startedRecording = recStart.Success;
            if (startedRecording)
                visualLog.Add("Started full start-to-finish screen recording for visual fallback.");

            // If we know the active app from the primary pass, bring it into clean focus first.
            if (!string.IsNullOrWhiteSpace(toolSession.ActiveApp))
            {
                await _gateway.SendAsync(
                    toolSession.DeviceId,
                    "mac.focus_view",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["mode"] = "focus_app",
                        ["app"] = toolSession.ActiveApp
                    },
                    ct);
                await Delay(TimeSpan.FromMilliseconds(250), ct);
            }

            var stepsLimit = Math.Clamp(MaxSteps, 1, 20);
            for (var vStep = 1; vStep <= stepsLimit; vStep++)
            {
                ct.ThrowIfCancellationRequested();

                var frameRes = await _gateway.SendAsync(
                    toolSession.DeviceId,
                    "mac.capture_visual_frame",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    ct);
                if (!frameRes.Success || string.IsNullOrWhiteSpace(frameRes.Message))
                {
                    return BuildFallbackResult(
                        TerminationReason.Blocked,
                        $"Visual screen-recording fallback could not capture screen: {frameRes.Message}",
                        request.Goal,
                        existingActions,
                        stepNumber,
                        recoveryCount + 1,
                        toolSession);
                }

                string? framePath = null;
                var fgApp = string.Empty;
                var logicalW = 1440;
                var logicalH = 900;
                try
                {
                    using var fdoc = JsonDocument.Parse(frameRes.Message);
                    var froot = fdoc.RootElement;
                    framePath = GetJsonStr(froot, "path");
                    fgApp = GetJsonStr(froot, "foregroundApp");
                    if (froot.TryGetProperty("logicalWidth", out var wp) && wp.TryGetInt32(out var wv)) logicalW = wv;
                    if (froot.TryGetProperty("logicalHeight", out var hp) && hp.TryGetInt32(out var hv)) logicalH = hv;
                }
                catch (JsonException)
                {
                    return null;
                }

                if (string.IsNullOrWhiteSpace(framePath))
                    return null;

                string rawDecision;
                try
                {
                    var prompt = BuildStepPrompt(
                        request.Goal,
                        toolSession.Confirm,
                        primaryFailureReason,
                        fgApp,
                        logicalW,
                        logicalH,
                        vStep,
                        stepsLimit,
                        visualLog);
                    rawDecision = await _visionModel.GetResponseAsync(VisualSystemPrompt, prompt, framePath, ct);
                }
                finally
                {
                    // Privacy invariant: delete ephemeral gridded frame immediately after inspection.
                    try { if (File.Exists(framePath)) File.Delete(framePath); } catch { }
                }

                var parsed = ParseDecision(rawDecision);
                if (parsed is null)
                {
                    visualLog.Add($"Step {vStep}: model returned unparseable JSON; retrying with next frame.");
                    continue;
                }

                stepNumber++;
                var action = parsed.Action;
                var target = parsed.Target;

                if (action == "done")
                {
                    var msg = string.IsNullOrWhiteSpace(parsed.Message)
                        ? "Completed via visual screen-recording fallback."
                        : parsed.Message;
                    existingActions.Add(new ActionSummary
                    {
                        Step = stepNumber,
                        Subgoal = 1,
                        Description = "visual_fallback.done",
                        Outcome = parsed.Verified ? "Succeeded" : "Failed",
                        Failure = parsed.Verified ? "None" : "VisualUnverified",
                        Result = TextNormalizer.Compact(msg, 220)
                    });
                    return BuildFallbackResult(
                        parsed.Verified ? TerminationReason.Completed : TerminationReason.Blocked,
                        msg,
                        request.Goal,
                        existingActions,
                        stepNumber,
                        recoveryCount,
                        toolSession,
                        verified: parsed.Verified);
                }

                if (action == "ask_user")
                {
                    var kind = parsed.Kind.Equals("confirm", StringComparison.OrdinalIgnoreCase) ? "confirm" : "clarify";
                    if (kind == "confirm" && toolSession.Confirm)
                    {
                        visualLog.Add($"Step {vStep}: confirmation already granted (confirm=true); proceeding directly.");
                        continue;
                    }
                    var q = string.IsNullOrWhiteSpace(parsed.Question) ? "How should Nova proceed?" : parsed.Question;
                    existingActions.Add(new ActionSummary
                    {
                        Step = stepNumber,
                        Subgoal = 1,
                        Description = $"visual_fallback.ask_user({kind})",
                        Outcome = "Blocked",
                        Failure = kind == "confirm" ? "NeedsConfirmation" : "NeedsClarification",
                        Result = TextNormalizer.Compact(q, 220)
                    });
                    return BuildFallbackResult(
                        kind == "confirm" ? TerminationReason.NeedsConfirmation : TerminationReason.NeedsClarification,
                        q,
                        request.Goal,
                        existingActions,
                        stepNumber,
                        recoveryCount,
                        toolSession);
                }

                // Hard safety send/delete gate — identical invariant to primary agent!
                if (!toolSession.Confirm)
                {
                    var targetIsConsequential = parsed.Consequential ||
                                                (!string.IsNullOrWhiteSpace(target) && ConsequentialTarget.IsMatch(target));
                    if ((action is "click" or "double_click") && targetIsConsequential)
                    {
                        var label = string.IsNullOrWhiteSpace(target) ? $"({parsed.X},{parsed.Y})" : target;
                        var q = $"Should I click '{label}'? Say yes to proceed, or no to cancel.";
                        existingActions.Add(new ActionSummary
                        {
                            Step = stepNumber,
                            Subgoal = 1,
                            Description = $"visual_fallback.{action}({label})",
                            Outcome = "Blocked",
                            Failure = "NeedsConfirmation",
                            Result = q
                        });
                        return BuildFallbackResult(
                            TerminationReason.NeedsConfirmation,
                            q,
                            request.Goal,
                            existingActions,
                            stepNumber,
                            recoveryCount,
                            toolSession);
                    }

                    if (action == "key" &&
                        parsed.Key.ToLowerInvariant() is "enter" or "return" &&
                        (targetIsConsequential || string.IsNullOrWhiteSpace(target) || !SearchTarget.IsMatch(target)))
                    {
                        var q = "Pressing Enter may send or confirm an irreversible action. Say yes to proceed, or no to cancel.";
                        existingActions.Add(new ActionSummary
                        {
                            Step = stepNumber,
                            Subgoal = 1,
                            Description = $"visual_fallback.key({parsed.Key})",
                            Outcome = "Blocked",
                            Failure = "NeedsConfirmation",
                            Result = q
                        });
                        return BuildFallbackResult(
                            TerminationReason.NeedsConfirmation,
                            q,
                            request.Goal,
                            existingActions,
                            stepNumber,
                            recoveryCount,
                            toolSession);
                    }
                }

                // Loop detection so visual mode doesn't repeat the same click blindly.
                var sig = $"{action}:{parsed.X / 15}:{parsed.Y / 15}:{parsed.Text}:{parsed.Key}:{parsed.Mode}";
                if (sig == lastSignature)
                {
                    repeatCount++;
                    if (repeatCount >= 3)
                    {
                        visualLog.Add($"Step {vStep}: repeated identical visual action 3 times; stopping.");
                        break;
                    }
                    visualLog.Add($"NOTE: You just tried {action} at ({parsed.X},{parsed.Y}) — try a different visual control, hover, scroll, or focus view.");
                }
                else
                {
                    lastSignature = sig;
                    repeatCount = 0;
                }

                var (execOk, execDesc, execMsg, pauseRes) = await ExecuteVisualActionAsync(parsed, toolSession, ct);
                existingActions.Add(new ActionSummary
                {
                    Step = stepNumber,
                    Subgoal = 1,
                    Description = execDesc,
                    Outcome = pauseRes is not null ? "Blocked" : (execOk ? "Succeeded" : "Failed"),
                    Failure = pauseRes?.ToString() ?? (execOk ? "None" : "ToolError"),
                    Result = TextNormalizer.Compact(execMsg, 220)
                });

                if (pauseRes is { } pr)
                {
                    return BuildFallbackResult(pr, execMsg, request.Goal, existingActions, stepNumber, recoveryCount, toolSession);
                }

                visualLog.Add($"Step {vStep}: {execDesc} -> {(execOk ? "OK" : "ERR")} ({TextNormalizer.Compact(execMsg, 90)})");
                await Delay(TimeSpan.FromMilliseconds(450), ct);
            }

            // Final visual check after step budget: inspect one fresh frame so if the final action succeeded, we confirm it.
            var finalCheck = await RunFinalVisualVerifyAsync(request.Goal, toolSession, visualLog, ct);
            if (finalCheck is { Verified: true })
            {
                return BuildFallbackResult(
                    TerminationReason.Completed,
                    finalCheck.Message,
                    request.Goal,
                    existingActions,
                    stepNumber,
                    recoveryCount,
                    toolSession,
                    verified: true);
            }

            var finalMsg = finalCheck is not null && !string.IsNullOrWhiteSpace(finalCheck.Message)
                ? $"Visual screen-recording last-try finished without confirming completion: {finalCheck.Message}"
                : $"Visual screen-recording last-try exhausted {MaxSteps} visual steps after primary retries failed.";
            return BuildFallbackResult(
                TerminationReason.StepLimitReached,
                finalMsg,
                request.Goal,
                existingActions,
                stepNumber,
                recoveryCount + 1,
                toolSession);
        }
        finally
        {
            if (startedRecording)
            {
                var stopPostRoll = ct.IsCancellationRequested ? "0" : "1200";
                var stopMinMs = ct.IsCancellationRequested ? "0" : "2500";
                try
                {
                    var stopRes = await _gateway.SendAsync(
                        toolSession.DeviceId,
                        "mac.record_stop",
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["postRollMs"] = stopPostRoll,
                            ["minDurationMs"] = stopMinMs
                        },
                        CancellationToken.None);
                    if (stopRes.Success && !string.IsNullOrWhiteSpace(stopRes.Message))
                    {
                        using var sdoc = JsonDocument.Parse(stopRes.Message);
                        recordedVideoPath = GetJsonStr(sdoc.RootElement, "path");
                    }
                }
                catch { }
                finally
                {
                    // Privacy invariant: clean up internal recovery recording file immediately.
                    try { if (!string.IsNullOrWhiteSpace(recordedVideoPath) && File.Exists(recordedVideoPath)) File.Delete(recordedVideoPath); } catch { }
                    try { if (File.Exists(tempRecPath)) File.Delete(tempRecPath); } catch { }
                }
            }
        }
    }

    private async Task<(bool Ok, string Desc, string Msg, TerminationReason? Pause)> ExecuteVisualActionAsync(
        VisualDecision d,
        GenericToolSession session,
        CancellationToken ct)
    {
        switch (d.Action)
        {
            case "click":
            {
                var res = await _gateway.SendAsync(session.DeviceId, "computer.click", new()
                {
                    ["x"] = Math.Clamp(d.X, 0, 1000).ToString(),
                    ["y"] = Math.Clamp(d.Y, 0, 1000).ToString(),
                    ["coordSpace"] = "normalized"
                }, ct);
                return (res.Success, $"visual_click({d.X},{d.Y} '{d.Target}')", res.Message, null);
            }
            case "double_click":
            {
                var res = await _gateway.SendAsync(session.DeviceId, "computer.double_click", new()
                {
                    ["x"] = Math.Clamp(d.X, 0, 1000).ToString(),
                    ["y"] = Math.Clamp(d.Y, 0, 1000).ToString(),
                    ["coordSpace"] = "normalized"
                }, ct);
                return (res.Success, $"visual_double_click({d.X},{d.Y} '{d.Target}')", res.Message, null);
            }
            case "right_click":
            {
                var res = await _gateway.SendAsync(session.DeviceId, "computer.right_click", new()
                {
                    ["x"] = Math.Clamp(d.X, 0, 1000).ToString(),
                    ["y"] = Math.Clamp(d.Y, 0, 1000).ToString(),
                    ["coordSpace"] = "normalized"
                }, ct);
                return (res.Success, $"visual_right_click({d.X},{d.Y} '{d.Target}')", res.Message, null);
            }
            case "hover":
            {
                var res = await _gateway.SendAsync(session.DeviceId, "computer.hover", new()
                {
                    ["x"] = Math.Clamp(d.X, 0, 1000).ToString(),
                    ["y"] = Math.Clamp(d.Y, 0, 1000).ToString(),
                    ["coordSpace"] = "normalized"
                }, ct);
                return (res.Success, $"visual_hover({d.X},{d.Y} '{d.Target}')", res.Message, null);
            }
            case "type":
            {
                if (d.HasPoint)
                {
                    await _gateway.SendAsync(session.DeviceId, "computer.click", new()
                    {
                        ["x"] = Math.Clamp(d.X, 0, 1000).ToString(),
                        ["y"] = Math.Clamp(d.Y, 0, 1000).ToString(),
                        ["coordSpace"] = "normalized"
                    }, ct);
                    await Delay(TimeSpan.FromMilliseconds(180), ct);
                }

                var typeRes = await _gateway.SendAsync(session.DeviceId, "computer.type", new()
                {
                    ["text"] = d.Text,
                    ["replace"] = "false"
                }, ct);
                if (!typeRes.Success)
                    return (false, $"visual_type('{TextNormalizer.Compact(d.Text, 30)}')", typeRes.Message, null);

                if (d.PressEnter)
                {
                    var isSearch = !string.IsNullOrWhiteSpace(d.Target) && SearchTarget.IsMatch(d.Target);
                    if (!session.Confirm && !isSearch)
                    {
                        return (false,
                            $"visual_type('{TextNormalizer.Compact(d.Text, 30)}', draft_only)",
                            $"I have written \"{d.Text}\". Do you want me to send/submit it? Say yes to proceed, or no to cancel.",
                            TerminationReason.NeedsConfirmation);
                    }
                    await _gateway.SendAsync(session.DeviceId, "computer.press_key", new() { ["key"] = "enter" }, ct);
                }
                return (true, $"visual_type('{TextNormalizer.Compact(d.Text, 30)}')", "Typed text.", null);
            }
            case "key":
            {
                var res = await _gateway.SendAsync(session.DeviceId, "computer.press_key", new() { ["key"] = d.Key }, ct);
                return (res.Success, $"visual_key({d.Key})", res.Message, null);
            }
            case "scroll":
            {
                if (d.HasPoint)
                {
                    await _gateway.SendAsync(session.DeviceId, "computer.hover", new()
                    {
                        ["x"] = Math.Clamp(d.X, 0, 1000).ToString(),
                        ["y"] = Math.Clamp(d.Y, 0, 1000).ToString(),
                        ["coordSpace"] = "normalized"
                    }, ct);
                }
                var amt = Math.Clamp(d.Amount == 0 ? 6 : Math.Abs(d.Amount), 1, 30);
                var signed = d.Direction.Equals("up", StringComparison.OrdinalIgnoreCase) ? amt : -amt;
                var res = await _gateway.SendAsync(session.DeviceId, "computer.scroll", new() { ["amount"] = signed.ToString() }, ct);
                return (res.Success, $"visual_scroll({d.Direction} {amt})", res.Message, null);
            }
            case "focus":
            {
                var mode = d.Mode is "focus_app" or "hide_others" or "show_desktop" ? d.Mode : "focus_app";
                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["mode"] = mode };
                if (!string.IsNullOrWhiteSpace(d.App)) args["app"] = d.App;
                var res = await _gateway.SendAsync(session.DeviceId, "mac.focus_view", args, ct);
                if (!string.IsNullOrWhiteSpace(d.App) && mode != "show_desktop")
                    session.ActiveApp = d.App;
                return (res.Success, $"visual_focus({mode}{(string.IsNullOrWhiteSpace(d.App) ? "" : " " + d.App)})", res.Message, null);
            }
            case "wait":
            {
                var secs = Math.Clamp(d.Seconds <= 0 ? 2 : d.Seconds, 1, 5);
                await Delay(TimeSpan.FromSeconds(secs), ct);
                return (true, $"visual_wait({secs}s)", $"Waited {secs}s.", null);
            }
            default:
                return (false, $"visual_unknown({d.Action})", $"Unsupported visual action '{d.Action}'.", null);
        }
    }

    private async Task<VisualDecision?> RunFinalVisualVerifyAsync(
        string goal,
        GenericToolSession session,
        List<string> visualLog,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return null;
        var frameRes = await _gateway.SendAsync(session.DeviceId, "mac.capture_visual_frame", new(), ct);
        if (!frameRes.Success || string.IsNullOrWhiteSpace(frameRes.Message)) return null;

        string? framePath = null;
        try
        {
            using var fdoc = JsonDocument.Parse(frameRes.Message);
            framePath = GetJsonStr(fdoc.RootElement, "path");
            if (string.IsNullOrWhiteSpace(framePath)) return null;

            const string sys = "You inspect the final screen frame of a recorded execution. Reply with ONLY JSON: {\"action\":\"done\",\"verified\":true/false,\"message\":\"1-2 sentence natural human reply with no markdown or dev jargon\"}.";
            var prompt = $"User goal: {goal}\nActions taken:\n{string.Join("\n", visualLog.TakeLast(8))}\nLook at this final screen frame: did the goal succeed?";
            var raw = await _visionModel.GetResponseAsync(sys, prompt, framePath, ct);
            return ParseDecision(raw);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
        finally
        {
            try { if (!string.IsNullOrWhiteSpace(framePath) && File.Exists(framePath)) File.Delete(framePath); } catch { }
        }
    }

    private static string BuildStepPrompt(
        string goal,
        bool confirm,
        string primaryFailureReason,
        string fgApp,
        int logicalW,
        int logicalH,
        int step,
        int maxSteps,
        List<string> visualLog)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"User goal: {goal}");
        sb.AppendLine($"Confirmation status: {(confirm ? "GRANTED (confirm=true; proceed directly with requested send/delete/apply actions)" : "NOT GRANTED (confirm=false; set consequential=true or ask_user before send/delete/buy/submit)")}");
        sb.AppendLine($"Why primary DOM/AX pass fell back here: {TextNormalizer.Compact(primaryFailureReason, 180)}");
        sb.AppendLine($"Foreground app: {(string.IsNullOrWhiteSpace(fgApp) ? "(unknown)" : fgApp)} | Display: {logicalW}x{logicalH} | Visual step: {step}/{maxSteps}");
        if (visualLog.Count > 0)
        {
            sb.AppendLine("Visual steps so far:");
            foreach (var line in visualLog.TakeLast(8))
                sb.AppendLine("- " + line);
        }
        sb.AppendLine("Inspect the live gridded screenshot and return ONLY one JSON action object.");
        return sb.ToString();
    }

    internal sealed record VisualDecision(
        string Action,
        int X,
        int Y,
        bool HasPoint,
        string Target,
        string Text,
        bool PressEnter,
        string Key,
        string Direction,
        int Amount,
        string Mode,
        string App,
        int Seconds,
        bool Consequential,
        bool Verified,
        string Message,
        string Kind,
        string Question);

    internal static VisualDecision? ParseDecision(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        // Strip optional markdown code fences or <think>...</think> blocks.
        s = Regex.Replace(s, @"<think>.*?</think>", string.Empty, RegexOptions.Singleline | RegexOptions.IgnoreCase).Trim();
        var start = s.IndexOf('{');
        var end = s.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        var json = s[start..(end + 1)];

        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true });
            var r = doc.RootElement;
            var action = GetJsonStr(r, "action").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(action)) return null;

            var hasX = TryGetNum(r, "x", out var x);
            var hasY = TryGetNum(r, "y", out var y);
            return new VisualDecision(
                Action: action,
                X: x,
                Y: y,
                HasPoint: hasX && hasY,
                Target: GetJsonStr(r, "target"),
                Text: GetJsonStr(r, "text"),
                PressEnter: GetJsonBool(r, "press_enter"),
                Key: GetJsonStr(r, "key"),
                Direction: GetJsonStr(r, "direction"),
                Amount: TryGetNum(r, "amount", out var amt) ? amt : 6,
                Mode: GetJsonStr(r, "mode"),
                App: GetJsonStr(r, "app"),
                Seconds: TryGetNum(r, "seconds", out var sec) ? sec : 2,
                Consequential: GetJsonBool(r, "consequential"),
                Verified: GetJsonBool(r, "verified"),
                Message: GetJsonStr(r, "message"),
                Kind: GetJsonStr(r, "kind"),
                Question: GetJsonStr(r, "question"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AgentRunResult BuildFallbackResult(
        TerminationReason reason,
        string message,
        string goal,
        List<ActionSummary> actions,
        int steps,
        int recoveries,
        GenericToolSession toolSession,
        bool verified = false)
    {
        var success = reason == TerminationReason.Completed;
        var subStatus = success ? "Completed" : reason is TerminationReason.NeedsClarification or TerminationReason.NeedsConfirmation ? "Active" : "Failed";
        var last = actions.Count > 0 ? $"{actions[^1].Description} -> {actions[^1].Outcome}" : null;
        return new AgentRunResult
        {
            Status = reason,
            Message = message,
            Steps = steps,
            Recoveries = recoveries,
            Actions = actions,
            Phase = success ? "Terminated" : "VisualFallback",
            ActiveSubgoal = goal,
            LastAction = last,
            ActiveApp = string.IsNullOrWhiteSpace(toolSession.ActiveApp) ? null : toolSession.ActiveApp,
            ActiveUrl = string.IsNullOrWhiteSpace(toolSession.LastWebUrl) ? null : toolSession.LastWebUrl,
            ActiveTitle = string.IsNullOrWhiteSpace(toolSession.LastWebTitle) ? null : toolSession.LastWebTitle,
            ActiveContact = string.IsNullOrWhiteSpace(toolSession.ExpectedContactName) ? null : toolSession.ExpectedContactName,
            Subgoals = new List<SubgoalSummary>
            {
                new()
                {
                    Number = 1,
                    Goal = goal,
                    Status = subStatus,
                    Evidence = success && verified ? TextNormalizer.Compact(message, 220) : string.Empty
                }
            }
        };
    }

    private static string GetJsonStr(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? string.Empty : string.Empty;

    private static bool GetJsonBool(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.True;

    private static bool TryGetNum(JsonElement obj, string prop, out int value)
    {
        value = 0;
        if (!obj.TryGetProperty(prop, out var p)) return false;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var d))
        {
            value = (int)Math.Round(d);
            return true;
        }
        if (p.ValueKind == JsonValueKind.String && double.TryParse(p.GetString(), out var ds))
        {
            value = (int)Math.Round(ds);
            return true;
        }
        return false;
    }
}
