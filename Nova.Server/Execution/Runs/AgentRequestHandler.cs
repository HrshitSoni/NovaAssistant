using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.AI.GenericAgent;
using Nova.Server.Diagnostics;
using Nova.Server.Execution.Context;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Sessions;

namespace Nova.Server.Execution.Runs;

/// <summary>An /agent reply: HTTP status, JSON body, and the record that was persisted.</summary>
public sealed record AgentReply(int StatusCode, Dictionary<string, object?> Body, RunRecord Record);

/// <summary>
/// The /agent pipeline: whole-request recipe, then a deterministic compound plan made only of
/// recipes, then the accessibility planner. Every outcome gets a run id, a diagnosis and a
/// one-sentence summary, and is saved to the run ledger.
/// </summary>
public sealed class AgentRequestHandler
{
    private readonly CapabilityService _capabilities;
    private readonly CompoundPlanner? _compound;
    private readonly Func<NovaAgentRequest, CancellationToken, Task<AgentRunResult>> _agent;
    private readonly IRunStore _runs;
    private readonly Func<IReadOnlyList<string>> _onlineDevices;
    private readonly ISessionStore? _sessions;
    private readonly IMemoryStore? _memory;
    private readonly IRecipeStore? _recipeStore;
    private readonly ConversationNormalizer? _normalizer;
    private readonly IDeviceCommandGateway? _gateway;
    private readonly GenericNovaAgent? _genericAgent;
    private readonly IConfirmationNotifier? _confirmationNotifier;
    private readonly IRecentContextStore? _recentContext;
    private readonly ConcurrentDictionary<string, PendingRecording> _pendingRecordings = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRuns = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex UnnamedStopExecutionPattern = new(
        @"^(?:(?:stop|quit|abort)(?:\s+(?:it|now|executing|execution|running|command|please))?|cancel\s+(?:execution|running|command))$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed record PendingRecording(string DeviceId, int PostRollMs, int MinDurationMs);

    public int ActiveRunCount => _activeRuns.Count;

    /// <summary>Immediately cancels all currently running /agent executions on this server.</summary>
    public int CancelActiveRuns()
    {
        var cancelled = 0;
        foreach (var kv in _activeRuns.ToArray())
        {
            if (_activeRuns.TryRemove(kv.Key, out var cts))
            {
                try
                {
                    cts.Cancel();
                    cancelled++;
                }
                catch (ObjectDisposedException) { }
            }
        }
        return cancelled;
    }

    internal static bool IsStopExecutionCommand(string? goal, string? assistantName = null)
    {
        if (string.IsNullOrWhiteSpace(goal)) return false;
        var cleaned = Regex.Replace(goal.Trim(), @"[,.!?;:]+$", string.Empty).Trim();
        cleaned = Regex.Replace(cleaned, @"\s+", " ");
        if (UnnamedStopExecutionPattern.IsMatch(cleaned)) return true;

        var active = AssistantProfile.NormalizeValidName(assistantName) ?? AssistantProfile.DefaultName;
        var esc = Regex.Escape(active);
        var namedPattern = $@"^(?:(?:hey|hi|ok|okay)\s+)?(?:{esc}\s+(?:stop|quit|abort)(?:\s+(?:it|now|executing|execution|running|command|please))?|(?:stop|quit|abort)\s+{esc})$";
        return Regex.IsMatch(cleaned, namedPattern, RegexOptions.IgnoreCase);
    }

    public AgentRequestHandler(
        CapabilityService capabilities,
        CompoundPlanner? compound,
        Func<NovaAgentRequest, CancellationToken, Task<AgentRunResult>> agent,
        IRunStore runs,
        Func<IReadOnlyList<string>> onlineDevices,
        ISessionStore? sessions = null,
        IMemoryStore? memory = null,
        IRecipeStore? recipeStore = null,
        ConversationNormalizer? normalizer = null,
        IDeviceCommandGateway? gateway = null,
        GenericNovaAgent? genericAgent = null,
        IConfirmationNotifier? confirmationNotifier = null,
        IRecentContextStore? recentContext = null)
    {
        _capabilities = capabilities;
        _compound = compound;
        _agent = agent;
        _runs = runs;
        _onlineDevices = onlineDevices;
        _sessions = sessions;
        _memory = memory;
        _recipeStore = recipeStore;
        _normalizer = normalizer;
        _gateway = gateway;
        _genericAgent = genericAgent;
        _confirmationNotifier = confirmationNotifier;
        _recentContext = recentContext;
    }

    public async Task<AgentReply> HandleAsync(NovaAgentRequest request, CancellationToken cancellationToken)
    {
        var record = new RunRecord
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            StartedAt = DateTime.UtcNow,
            Goal = request.Goal ?? string.Empty,
            Confirm = request.Confirm,
            ServerBuild = BuildInfo.Describe()
        };

        var warnings = new List<string>();
        ResolveDevice(request, warnings);
        record.DeviceId = request.DeviceId ?? string.Empty;

        var sessionId = string.IsNullOrWhiteSpace(request.SessionId)
            ? Guid.NewGuid().ToString("N")[..10]
            : request.SessionId.Trim();
        request.SessionId = sessionId;

        SessionState? session = null;
        if (_sessions is not null)
        {
            session = await _sessions.GetAsync(sessionId, cancellationToken)
                      ?? new SessionState { SessionId = sessionId };
        }

        var status = 200;
        Dictionary<string, object?> body = new();
        var wantsVideoConfirmation = false;
        var videoPostRollMs = 8000;
        var videoMinDurationMs = 10000;
        var recordingStarted = false;
        var handoffRecordingToClient = false;
        var hadError = false;
        string? savedVideoPath = null;
        string? ctxApp = null;
        string? ctxUrl = null;
        string? ctxTitle = null;
        string? ctxContact = null;
        var ctxActions = new List<string>();

        var assistantName = await AssistantProfile.GetNameAsync(_memory, cancellationToken);

        // Handle explicit stop/quit commands ("stop", "quit", "nova stop", "<customName> stop") immediately
        // before registering this call as an active run so it cancels other in-flight runs instead of itself.
        if (IsStopExecutionCommand(request.Goal, assistantName))
        {
            if (session is not null && session.ContinueChat is not null)
            {
                session.ContinueChat = null;
                if (_sessions is not null)
                {
                    try { await _sessions.SaveAsync(session, CancellationToken.None); } catch { }
                }
            }
            var stopped = CancelActiveRuns();
            if (stopped > 0 || session?.Pending is null)
            {
                var msg = stopped > 0
                    ? $"Stopped {stopped} active execution(s)."
                    : "Nothing is currently running.";
                var diag = new RunDiagnosis
                {
                    Phase = "done",
                    ActiveSubgoal = "Stop execution",
                    Verification = "verified",
                    NextSafeOption = "Nothing to do."
                };
                Fill(record, "control", stopped > 0 ? "Cancelled" : "Completed", true, true, msg, diag);
                body = Common(record, diag, warnings);
                body["stoppedCount"] = stopped;
                body["assistantName"] = assistantName;
                record.FinishedAt = DateTime.UtcNow;
                body["runId"] = record.Id;
                body["sessionId"] = sessionId;
                body["confirmMode"] = string.Equals(request.InputChannel, "voice", StringComparison.OrdinalIgnoreCase) ? "voice" : "text";
                return new AgentReply(200, body, record);
            }
        }

        // Handle voice/text assistant rename commands ("I will address you as Rain", "call yourself Jarvis", "reset your name").
        if (session?.Pending is null && AssistantProfile.TryParseRenameCommand(request.Goal, out var requestedName, out var isReset))
        {
            assistantName = await AssistantProfile.SetNameAsync(_memory, requestedName, cancellationToken);
            var msg = isReset
                ? $"Got it! My name is back to {assistantName}. Say \"Hey {assistantName}\" or \"{assistantName}\" anytime."
                : $"Got it! From now on you can address me as {assistantName}. Say \"Hey {assistantName}\" or \"{assistantName}\" anytime.";
            var diag = new RunDiagnosis
            {
                Phase = "done",
                ActiveSubgoal = $"Rename assistant to '{assistantName}'",
                Verification = "verified",
                NextSafeOption = "Nothing to do."
            };
            Fill(record, "memory", "Completed", true, true, msg, diag);
            body = Common(record, diag, warnings);
            body["assistantName"] = assistantName;
            record.FinishedAt = DateTime.UtcNow;
            body["runId"] = record.Id;
            body["sessionId"] = sessionId;
            body["confirmMode"] = string.Equals(request.InputChannel, "voice", StringComparison.OrdinalIgnoreCase) ? "voice" : "text";
            return new AgentReply(200, body, record);
        }

        if (session is not null && SessionResolver.RevokesContinueChat(request.Goal))
        {
            session.ContinueChat = null;
            if (_sessions is not null)
            {
                try { await _sessions.SaveAsync(session, CancellationToken.None); } catch { }
            }
            var diag = new RunDiagnosis
            {
                Phase = "done",
                ActiveSubgoal = "Revoke continue-chat permission",
                Verification = "verified",
                NextSafeOption = "Nova will ask confirmation before sending each message."
            };
            Fill(record, "session", "Completed", true, true, "Revoked continue-chat permission. Nova will ask for confirmation before sending each message.", diag);
            body = Common(record, diag, warnings);
            record.FinishedAt = DateTime.UtcNow;
            body["runId"] = record.Id;
            body["sessionId"] = sessionId;
            body["confirmMode"] = string.Equals(request.InputChannel, "voice", StringComparison.OrdinalIgnoreCase) ? "voice" : "text";
            return new AgentReply(200, body, record);
        }

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _activeRuns[record.Id] = runCts;
        cancellationToken = runCts.Token;

        try
        {
            if (string.IsNullOrWhiteSpace(request.Goal))
                throw new ArgumentException("The request has no goal. Say what Nova should do.");

            // Detect and strip any explicit video confirmation clause up front so normalization
            // and routing see the clean goal, but wait to start mac.record_start until right
            // before task execution (avoiding 10-15s of idle terminal recording while thinking).
            if (VideoConfirmationHelper.TryExtract(request.Goal, out var strippedGoal, out var requestedSec) &&
                _gateway is not null &&
                !string.IsNullOrWhiteSpace(request.DeviceId))
            {
                request.Goal = strippedGoal;
                record.Goal = strippedGoal;
                wantsVideoConfirmation = true;
                if (requestedSec is > 0)
                {
                    videoPostRollMs = Math.Clamp(requestedSec.Value * 1000, 3000, 60_000);
                    videoMinDurationMs = Math.Max(videoPostRollMs, 10000);
                }
            }

            // Front door: in legacy mode, messy/corrected/referential/chatty requests spend a normalizer call.
            // In generic tool-calling mode, GenericNovaAgent already has full session history and tools directly.
            var handledMemory = false;
            if (_genericAgent is null &&
                _normalizer is not null &&
                session?.Pending is null &&
                !(_memory is not null && MemoryHelpers.TryParseRemember(request.Goal, out _, out _)) &&
                ConversationNormalizer.NeedsNormalization(request.Goal, session?.Turns.Count > 0) &&
                !await FastRouteWouldHandleAsync(request.Goal, cancellationToken))
            {
                var entries = _memory is null ? new List<MemoryEntry>() : (await _memory.ListAsync(cancellationToken)).ToList();
                var understood = await _normalizer.NormalizeAsync(
                    request.Goal, session?.Turns ?? new List<SessionTurn>(), entries, cancellationToken);

                if (understood is { Kind: "chat" })
                {
                    var diag = new RunDiagnosis { Phase = "done", ActiveSubgoal = "Conversation", Verification = "verified", NextSafeOption = "Nothing to do." };
                    Fill(record, "chat", "Completed", true, true, understood.Reply!, diag);
                    body = Common(record, diag, warnings);
                    status = 200;
                    handledMemory = true;
                }
                else if (understood is { Kind: "clarify" })
                {
                    var diag = new RunDiagnosis
                    {
                        Phase = "routing",
                        ActiveSubgoal = "Understanding the request",
                        BlockedReason = understood.Question,
                        Verification = "not-run",
                        NextSafeOption = "Answer the question and Nova will continue."
                    };
                    Fill(record, "chat", "NeedsClarification", false, false, understood.Question!, diag);
                    body = Common(record, diag, warnings);
                    body["candidates"] = Array.Empty<string>();
                    status = 200;
                    handledMemory = true;
                }
                else if (understood is { Kind: "command" } &&
                         !string.Equals(understood.Goal, request.Goal, StringComparison.Ordinal))
                {
                    warnings.Add($"Understood as: {understood.Goal}");
                    request.Goal = understood.Goal;
                }
            }

            // 0a. Natural-language memory save ("remember that mom is Mamma").
            if (handledMemory)
            {
                // Answered by the front door.
            }
            else if (_memory is not null && MemoryHelpers.TryParseRemember(request.Goal, out var memKey, out var memVal))
            {
                await _memory.SetAsync(memKey, memVal, "fact", cancellationToken);
                var diag = new RunDiagnosis
                {
                    Phase = "done",
                    ActiveSubgoal = $"Remember '{memKey}'",
                    Verification = "verified",
                    NextSafeOption = "Nothing to do."
                };
                Fill(record, "memory", "Completed", true, true, $"Remembered '{memKey}' = '{memVal}'.", diag);
                body = Common(record, diag, warnings);
                status = 200;
                handledMemory = true;
            }
            else if (_memory is not null)
            {
                var memEntries = await _memory.ListAsync(cancellationToken);
                if (MemoryHelpers.TryMatchRecall(request.Goal, memEntries, out var recalled, out var listAll))
                {
                    var replyText = listAll
                        ? (memEntries.Count == 0
                            ? "No memories are saved yet."
                            : string.Join("\n", memEntries.Select(e => $"- {e.Key}: {e.Value}")))
                        : $"Your {recalled!.Key} is {recalled.Value}.";
                    var diag = new RunDiagnosis
                    {
                        Phase = "done",
                        ActiveSubgoal = listAll ? "List saved memories" : $"Recall '{recalled!.Key}'",
                        Verification = "verified",
                        NextSafeOption = "Nothing to do."
                    };
                    Fill(record, "memory", "Completed", true, true, replyText, diag);
                    body = Common(record, diag, warnings);
                    status = 200;
                    handledMemory = true;
                }
            }

            if (handledMemory)
            {
                // Already populated above.
            }
            else
            {
                // 0b. Conversational resume if this session has a pending prompt (or natural yes to a recent confirmation question).
                var cancelledPending = false;
                if (session is not null)
                {
                    var followUp = SessionResolver.ApplyFollowUp(session, request);
                    if (!string.IsNullOrWhiteSpace(request.Goal)) record.Goal = request.Goal;
                    record.Confirm = request.Confirm;
                    if (!string.IsNullOrWhiteSpace(followUp.Note)) warnings.Add(followUp.Note);
                    if (followUp.Cancelled)
                    {
                        cancelledPending = true;
                        var diag = new RunDiagnosis
                        {
                            Phase = "done",
                            Verification = "verified",
                            NextSafeOption = "Nothing to do."
                        };
                        Fill(record, "session", "Completed", true, true, followUp.Note ?? "Cancelled.", diag);
                        body = Common(record, diag, warnings);
                        status = 200;
                    }
                }

                if (!cancelledPending)
                {
                    // 0c. Apply relevant personal memory aliases before routing.
                    if (_memory is not null)
                    {
                        var entries = await _memory.ListAsync(cancellationToken);
                        request.Goal = MemoryHelpers.ApplyRelevantMemory(request.Goal, entries, warnings);
                        record.Goal = request.Goal;
                    }

                    // Start user-requested video confirmation right before task execution so we
                    // capture the actual task and final outcome instead of dead front-door wait.
                    if (wantsVideoConfirmation && _gateway is not null && !string.IsNullOrWhiteSpace(request.DeviceId))
                    {
                        var startRes = await _gateway.SendAsync(
                            request.DeviceId,
                            "mac.record_start",
                            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["path"] = $"~/Desktop/nova-confirmation-{record.Id}.mov"
                            },
                            cancellationToken);
                        if (startRes.Success)
                            recordingStarted = true;
                        else
                            warnings.Add($"Could not start video confirmation recording: {FailureText.OneLine(startRes.Message, 100)}");
                    }

                    // Generic tool-calling mode: 0-token literal FastRoutes shortcut instantaneously,
                    // and everything else goes directly into the unified GenericNovaAgent loop (skipping
                    // legacy LLM routers, regex splitters, compound planners, and fake-AX translation).
                    if (_genericAgent is not null)
                    {
                        RouteDecision? fastDecision = null;
                        if (_recipeStore is not null)
                        {
                            var activeRecipes = (await _recipeStore.ListAsync(cancellationToken)).Where(r => !r.Draft).ToList();
                            fastDecision = FastRoutes.TryMatch(request.Goal, activeRecipes);
                        }

                        var fastHandled = false;
                        if (fastDecision is not null)
                        {
                            var fastOutcome = await _capabilities.ExecuteDecisionAsync(fastDecision, request, cancellationToken);
                            if (fastOutcome.Matched && !IsSafeRecipeFallback(fastOutcome))
                            {
                                (status, body) = RecipeReply(record, fastOutcome, warnings);
                                CaptureRecipeContext(fastOutcome, ref ctxApp, ref ctxUrl, ctxActions);
                                fastHandled = true;
                            }
                            else if (fastOutcome.Matched)
                            {
                                warnings.Add($"Fast route '{fastOutcome.RecipeId}' did not apply ({FailureText.OneLine(fastOutcome.Message, 120)}); handed off to generic agent.");
                            }
                        }

                        if (!fastHandled)
                        {
                            var genericResult = await _genericAgent.RunAsync(request, session, cancellationToken);
                            (status, body) = AgentReplyBody(record, genericResult, "generic tool-calling agent", null, warnings);
                            CaptureAgentContext(genericResult, ref ctxApp, ref ctxUrl, ref ctxTitle, ref ctxContact, ctxActions);
                        }
                    }
                    else
                    {
                    // 1. Legacy pipeline: whole-request recipe -> compound plan -> AX agent.
                    var outcome = await _capabilities.ExecuteAsync(request, cancellationToken);
                    var fellBackFromRecipe = false;
                    string? failedRecipeId = null;

                    if (outcome.Matched && IsSafeRecipeFallback(outcome))
                    {
                        // Safe/reversible recipe failed before any non-idempotent side effect (e.g.
                        // app.open failed because the requested name is a website, not an installed app).
                        // Fall back cleanly to the general planner instead of dead-ending.
                        fellBackFromRecipe = true;
                        failedRecipeId = outcome.RecipeId;
                        warnings.Add($"Recipe '{outcome.RecipeId}' did not apply ({FailureText.OneLine(outcome.Message, 120)}); fell back to general agent.");
                    }

                    if (outcome.Matched && !fellBackFromRecipe)
                    {
                        (status, body) = RecipeReply(record, outcome, warnings);
                        CaptureRecipeContext(outcome, ref ctxApp, ref ctxUrl, ctxActions);
                    }
                    else
                    {
                        // 2. Every clause of a compound request is a known recipe: compose them, no AX.
                        var plan = _compound is null || fellBackFromRecipe ? null : await _compound.TryAsync(request, cancellationToken);
                        if (plan is { Handled: true })
                        {
                            (status, body) = PlanReply(record, plan, warnings);
                        }
                        else
                        {
                            // 3. Fall back to the general browser-DOM / accessibility planner.
                            request.RecipeRouted = true;
                            var result = await _agent(request, cancellationToken);
                            CaptureAgentContext(result, ref ctxApp, ref ctxUrl, ref ctxTitle, ref ctxContact, ctxActions);

                            // If a learned/custom recipe failed and the general agent succeeded,
                            // demote the broken learned recipe back to draft so the router stops
                            // picking the stale version while the newly learned draft replaces it.
                            if (fellBackFromRecipe && result.Success && !string.IsNullOrWhiteSpace(failedRecipeId) && _recipeStore is not null)
                            {
                                var stale = await _recipeStore.GetAsync(failedRecipeId, cancellationToken);
                                if (stale is { Draft: false, Origin: not null })
                                {
                                    stale.Draft = true;
                                    await _recipeStore.SaveAsync(stale, cancellationToken);
                                    warnings.Add($"Demoted stale learned recipe '{failedRecipeId}' back to draft after general agent succeeded.");
                                }
                            }

                            (status, body) = AgentReplyBody(record, result, outcome.Message, plan, warnings);
                            if (fellBackFromRecipe)
                                body["fallbackFromRecipe"] = failedRecipeId;
                        }
                    }
                    }
                }
                else
                {
                    // Already populated above.
                    status = 200;
                    body = Common(record, record.Diagnosis, warnings);
                }
            }
        }
        catch (OperationCanceledException)
        {
            hadError = true;
            var diag = new RunDiagnosis
            {
                Phase = "stopped",
                ActiveSubgoal = record.Goal,
                BlockedReason = "Execution stopped by user.",
                Verification = "not-run",
                NextSafeOption = "Ready for your next command."
            };
            Fill(record, "control", "Cancelled", false, false, "Execution stopped.", diag);
            status = 200;
            body = Common(record, diag, warnings);
        }
        catch (Exception ex)
        {
            hadError = true;
            (status, body) = ErrorReply(record, ex, warnings);
        }
        finally
        {
            _activeRuns.TryRemove(record.Id, out _);
            if (recordingStarted && _gateway is not null && !string.IsNullOrWhiteSpace(request.DeviceId))
            {
                var isWaitingForUser = record.Status is "NeedsConfirmation" or "NeedsArguments" or "NeedsClarification";
                if (request.ClientStopsRecording && !hadError && !isWaitingForUser)
                {
                    handoffRecordingToClient = true;
                    _pendingRecordings[record.Id] = new PendingRecording(request.DeviceId, videoPostRollMs, videoMinDurationMs);
                    var runIdCopy = record.Id;
                    var watchdogDelay = TimeSpan.FromMilliseconds(videoMinDurationMs + videoPostRollMs + 20_000);
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(watchdogDelay);
                        if (_pendingRecordings.TryRemove(runIdCopy, out var orphan))
                        {
                            try
                            {
                                await _gateway.SendAsync(
                                    orphan.DeviceId,
                                    "mac.record_stop",
                                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                                    {
                                        ["postRollMs"] = "0",
                                        ["minDurationMs"] = "0"
                                    },
                                    CancellationToken.None);
                            }
                            catch { }
                        }
                    });
                }
                else
                {
                    // Stop immediately with short buffer on error/clarification prompts so the Mac
                    // never stays stuck recording while waiting for user input.
                    var stopPostRoll = (hadError || isWaitingForUser) ? 500 : videoPostRollMs;
                    var stopMinDuration = (hadError || isWaitingForUser) ? 1500 : videoMinDurationMs;
                    try
                    {
                        var stopRes = await _gateway.SendAsync(
                            request.DeviceId,
                            "mac.record_stop",
                            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["postRollMs"] = stopPostRoll.ToString(),
                                ["minDurationMs"] = stopMinDuration.ToString()
                            },
                            CancellationToken.None);
                        if (stopRes.Success && !string.IsNullOrWhiteSpace(stopRes.Message))
                        {
                            using var doc = JsonDocument.Parse(stopRes.Message);
                            if (doc.RootElement.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String)
                                savedVideoPath = p.GetString();
                        }
                    }
                    catch { }
                }
            }
        }

        if (handoffRecordingToClient)
        {
            body["videoRecordingPending"] = true;
            body["videoPostRollMs"] = videoPostRollMs;
            body["videoMinDurationMs"] = videoMinDurationMs;
        }
        else if (!string.IsNullOrWhiteSpace(savedVideoPath))
        {
            body["videoConfirmationPath"] = savedVideoPath;
            record.Summary = $"{record.Summary}\nVideo confirmation saved: {savedVideoPath}";
            body["summary"] = record.Summary;
        }

        record.FinishedAt = DateTime.UtcNow;
        var confirmMode = string.Equals(request.InputChannel, "voice", StringComparison.OrdinalIgnoreCase)
            ? "voice"
            : "text";
        // Re-read assistantName from memory AFTER execution so any rename performed by the agent
        // via the memory tool (in any language) syncs immediately to the menu-bar wake listener.
        assistantName = await AssistantProfile.GetNameAsync(_memory, CancellationToken.None);
        body["runId"] = record.Id;
        body["sessionId"] = sessionId;
        body["confirmMode"] = confirmMode;
        body["assistantName"] = assistantName;
        var candidates = body.TryGetValue("candidates", out var candObj) && candObj is IEnumerable<string> candList
            ? candList.Where(c => !string.IsNullOrWhiteSpace(c)).ToList()
            : new List<string>();
        var wantsContinueChat = SessionResolver.RequestsContinueChat(record.Goal);
        var interactivePrompt = BuildInteractivePrompt(record.Status, record.Message, candidates, confirmMode, wantsContinueChat);
        body["prompt"] = interactivePrompt;
        record.Response = JsonSerializer.SerializeToElement(body, RecipeJson.Options);

        if (_sessions is not null && session is not null)
        {
            session.Turns.Add(new SessionTurn
            {
                AtUtc = record.FinishedAt,
                RunId = record.Id,
                Goal = record.Goal,
                Status = record.Status,
                Summary = !string.IsNullOrWhiteSpace(record.Message)
                    ? TextNormalizer.Compact(record.Message, 500)
                    : record.Summary
            });

            if (record.Status is "NeedsConfirmation" or "NeedsArguments" or "NeedsClarification")
            {
                session.Pending = new PendingPrompt
                {
                    Status = record.Status,
                    OriginalGoal = record.Goal,
                    RecipeId = record.RecipeId,
                    ReplyChannel = confirmMode,
                    WantsContinueChat = wantsContinueChat,
                    ActiveContact = ctxContact,
                    ActiveApp = ctxApp,
                    AlreadyConfirmed = request.Confirm,
                    Candidates = candidates
                };
            }
            else if (record.Success)
            {
                session.Pending = null;
                if (session.ContinueChat is not null && !session.ContinueChat.IsActiveAt(record.FinishedAt))
                    session.ContinueChat = null;
            }

            try { await _sessions.SaveAsync(session, CancellationToken.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }

        if (_recentContext is not null && !string.IsNullOrWhiteSpace(record.Goal))
        {
            var entry = new RecentContextEntry
            {
                AtUtc = record.FinishedAt,
                RunId = record.Id,
                SessionId = sessionId,
                Channel = confirmMode,
                Path = record.Path,
                Goal = record.Goal,
                Status = record.Status,
                Success = record.Success,
                Reply = !string.IsNullOrWhiteSpace(record.Message)
                    ? TextNormalizer.Compact(record.Message, 500)
                    : record.Summary,
                ActiveApp = ctxApp,
                ActiveUrl = ctxUrl,
                ActiveTitle = ctxTitle,
                ActiveContact = ctxContact,
                Actions = ctxActions
            };
            try { await _recentContext.RecordAsync(entry, CancellationToken.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }

        if (_confirmationNotifier is not null &&
            record.Status is "NeedsConfirmation" or "NeedsArguments" or "NeedsClarification")
        {
            await _confirmationNotifier.NotifyAsync(new ConfirmationNotification(
                record.Id,
                sessionId,
                record.Status,
                confirmMode,
                interactivePrompt ?? record.Message,
                record.Goal), CancellationToken.None);
        }

        try
        {
            await _runs.SaveAsync(record, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Console.WriteLine($"Could not save run {record.Id}: {ex.Message}");
        }

        Console.WriteLine($"[run {record.Id}] {record.Path} {record.Status}: {record.Summary}");
        return new AgentReply(status, body, record);
    }

    /// <summary>
    /// Finalizes a video confirmation recording that was kept running so an interactive CLI client
    /// could print its answer live on screen before the post-roll finishes.
    /// </summary>
    public async Task<(bool Ok, string? Path, double DurationSeconds, string? Error)> StopPendingRecordingAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        if (_gateway is null)
            return (false, null, 0, "Device gateway unavailable.");

        if (!_pendingRecordings.TryRemove(runId, out var pending))
            return (false, null, 0, $"No active video recording is pending for run '{runId}'.");

        try
        {
            var stopRes = await _gateway.SendAsync(
                pending.DeviceId,
                "mac.record_stop",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["postRollMs"] = pending.PostRollMs.ToString(),
                    ["minDurationMs"] = pending.MinDurationMs.ToString()
                },
                cancellationToken);

            if (!stopRes.Success || string.IsNullOrWhiteSpace(stopRes.Message))
                return (false, null, 0, stopRes.Message ?? "Could not stop screen recording.");

            string? path = null;
            double duration = 0;
            using (var doc = JsonDocument.Parse(stopRes.Message))
            {
                if (doc.RootElement.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String)
                    path = p.GetString();
                if (doc.RootElement.TryGetProperty("durationSeconds", out var d) && d.TryGetDouble(out var sec))
                    duration = sec;
            }

            if (!string.IsNullOrWhiteSpace(path))
            {
                try
                {
                    var existing = await _runs.GetAsync(runId, CancellationToken.None);
                    if (existing is not null)
                    {
                        existing.Summary = $"{existing.Summary}\nVideo confirmation saved: {path}";
                        await _runs.SaveAsync(existing, CancellationToken.None);
                    }
                }
                catch { }
            }

            return (!string.IsNullOrWhiteSpace(path), path, duration, string.IsNullOrWhiteSpace(path) ? "Recording produced no file." : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, null, 0, ex.Message);
        }
    }

    /// <summary>
    /// When the request is already a plain command a fast route understands, normalizing it
    /// would only add latency.
    /// </summary>
    private async Task<bool> FastRouteWouldHandleAsync(string goal, CancellationToken cancellationToken)
    {
        if (_recipeStore is null) return false;
        try
        {
            var recipes = (await _recipeStore.ListAsync(cancellationToken)).Where(r => !r.Draft).ToList();
            return FastRoutes.TryMatch(goal, recipes) is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// When the caller gave no device id and exactly one Mac agent is online, use it. A wrong
    /// id is never replaced silently: the diagnosis names the devices that are connected.
    /// </summary>
    private void ResolveDevice(NovaAgentRequest request, List<string> warnings)
    {
        var online = _onlineDevices();
        if (string.IsNullOrWhiteSpace(request.DeviceId))
        {
            if (online.Count == 1)
            {
                request.DeviceId = online[0];
                warnings.Add($"No deviceId was given; using the only connected Mac agent '{online[0]}'.");
            }
            return;
        }

        if (online.Count > 0 && !online.Contains(request.DeviceId, StringComparer.OrdinalIgnoreCase))
            warnings.Add($"Device '{request.DeviceId}' is not connected. Connected: {string.Join(", ", online)}.");
    }

    private static (int, Dictionary<string, object?>) RecipeReply(RunRecord record, CapabilityOutcome outcome, List<string> warnings)
    {
        var diagnosis = RunDiagnoser.FromRecipe(outcome);
        Fill(record, "recipe", outcome.Status, outcome.Ok, outcome.Verified, outcome.Message, diagnosis);
        record.RecipeId = outcome.RecipeId;

        var body = Common(record, diagnosis, warnings);
        body["recipe"] = outcome.RecipeId;
        body["arguments"] = outcome.Arguments;
        body["durationMs"] = (long?)outcome.Run?.Duration.TotalMilliseconds;
        body["steps"] = outcome.Run?.Trace;
        body["repaired"] = outcome.Repaired;
        body["repair"] = outcome.RepairSummary;
        body["actions"] = Array.Empty<object>();
        body["subgoals"] = Array.Empty<object>();
        body["recoveries"] = 0;
        body["candidates"] = Array.Empty<string>();
        return (200, body);
    }

    private static (int, Dictionary<string, object?>) PlanReply(RunRecord record, CompoundPlanOutcome plan, List<string> warnings)
    {
        var diagnosis = plan.Diagnosis();
        Fill(record, "plan", plan.Status, plan.Ok, plan.Verified, plan.Message, diagnosis);
        record.Plan = plan.Clauses.Select(clause => clause.Text).ToList();

        var body = Common(record, diagnosis, warnings);
        body["recipe"] = null;
        body["plan"] = plan.Clauses.Select((clause, index) => new
        {
            number = index + 1,
            clause = clause.Text,
            recipe = clause.Decision?.Recipe?.Id,
            arguments = clause.Decision?.Arguments,
            status = clause.Outcome?.Status ?? "NotRun",
            verified = clause.Outcome?.Verified ?? false,
            message = clause.Outcome?.Message,
            steps = clause.Outcome?.Run?.Trace
        }).ToList();
        body["actions"] = Array.Empty<object>();
        body["subgoals"] = Array.Empty<object>();
        body["recoveries"] = 0;
        body["candidates"] = Array.Empty<string>();
        return (200, body);
    }

    private static (int, Dictionary<string, object?>) AgentReplyBody(
        RunRecord record,
        AgentRunResult result,
        string routerReason,
        CompoundPlanOutcome? plan,
        List<string> warnings)
    {
        var diagnosis = RunDiagnoser.FromAgent(result);
        Fill(record, "agent", result.Status.ToString(), result.Success, result.Success, result.Message, diagnosis);
        record.Plan = result.Subgoals.Select(sub => sub.Goal).ToList();
        warnings.AddRange(result.Warnings);

        var body = Common(record, diagnosis, warnings);
        body["recipe"] = null;
        body["routerReason"] = routerReason;
        body["planReason"] = plan?.Reason;
        body["candidates"] = result.Candidates;
        body["subgoals"] = result.Subgoals;
        body["actions"] = result.Actions;
        body["steps"] = result.Steps;
        body["recoveries"] = result.Recoveries;

        // Clarification / confirmation / unconfirmed outcomes are handled results, not server errors.
        var handled = result.Success || result.Status is
            TerminationReason.NeedsClarification or
            TerminationReason.NeedsConfirmation or
            TerminationReason.OutcomeUnconfirmed;
        return (handled ? 200 : 400, body);
    }

    private static (int, Dictionary<string, object?>) ErrorReply(RunRecord record, Exception ex, List<string> warnings)
    {
        var diagnosis = RunDiagnoser.FromException(ex);
        Fill(record, "error", "Failed", false, false, ex.Message, diagnosis);
        var body = Common(record, diagnosis, warnings);
        return (400, body);
    }

    private static void Fill(RunRecord record, string path, string status, bool ok, bool verified, string message, RunDiagnosis diagnosis)
    {
        record.Path = path;
        record.Status = status;
        record.Success = ok;
        record.Verified = verified;
        record.Message = message;
        record.Diagnosis = diagnosis;
        record.Summary = RunDiagnoser.Summarize(diagnosis, message);
    }

    /// <summary>
    /// True when a failed recipe can safely fall back to the general agent:
    /// - Never for irreversible recipes.
    /// - Never after a non-idempotent step has already been attempted.
    /// - Never for NeedsArguments, NeedsConfirmation, or macOS TCC permission denials.
    /// </summary>
    internal static bool IsSafeRecipeFallback(CapabilityOutcome outcome)
    {
        if (!outcome.Matched || outcome.Ok || outcome.Status != "Failed") return false;
        var recipe = outcome.Decision?.Recipe;
        if (recipe is null || string.Equals(recipe.Risk, RiskLevels.Irreversible, StringComparison.OrdinalIgnoreCase))
            return false;

        var errorText = outcome.Run?.Error ?? outcome.Message ?? string.Empty;
        if (errorText.Contains("Privacy & Security", StringComparison.OrdinalIgnoreCase) ||
            errorText.Contains("not authorized", StringComparison.OrdinalIgnoreCase) ||
            errorText.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
            errorText.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
            errorText.Contains("-1743", StringComparison.OrdinalIgnoreCase) ||
            errorText.Contains("no previous page", StringComparison.OrdinalIgnoreCase) ||
            errorText.Contains("no next page", StringComparison.OrdinalIgnoreCase) ||
            errorText.Contains("Cannot find a next page in history", StringComparison.OrdinalIgnoreCase) ||
            errorText.Contains("already at the start of this tab's history", StringComparison.OrdinalIgnoreCase) ||
            errorText.Contains("already at the end of this tab's history", StringComparison.OrdinalIgnoreCase))
            return false;

        // If any non-idempotent step was executed in the trace, never retry or fall back automatically.
        var trace = outcome.Run?.Trace;
        if (trace is { Count: > 0 })
        {
            foreach (var ran in trace)
            {
                var def = recipe.Steps.FirstOrDefault(s => string.Equals(s.Id, ran.StepId, StringComparison.OrdinalIgnoreCase));
                if (def is { Idempotent: false })
                    return false;
            }
        }

        return true;
    }

    private static string? BuildInteractivePrompt(
        string status,
        string message,
        IReadOnlyList<string> candidates,
        string confirmMode,
        bool wantsContinueChat = false)
    {
        var clean = FailureText.OneLine(message);
        var isVoice = string.Equals(confirmMode, "voice", StringComparison.OrdinalIgnoreCase);
        return status switch
        {
            "NeedsConfirmation" => wantsContinueChat
                ? (isVoice
                    ? $"{clean} Say yes to send and continue chatting without asking each time, or no to cancel."
                    : $"{clean} Reply 'yes' to send and continue this chat without asking each time, or 'no' to cancel:")
                : (isVoice
                    ? (clean.Contains("yes", StringComparison.OrdinalIgnoreCase) ? clean : $"{clean} Say yes to proceed, or no to cancel.")
                    : $"{clean} Reply 'yes' to proceed (or 'yes, continue chat' to keep chatting without asking each time), or 'no' to cancel:"),
            "NeedsArguments" => isVoice
                ? $"{clean} Please say the missing detail, or say cancel."
                : $"{clean} Enter the missing value (or 'cancel'):",
            "NeedsClarification" => candidates.Count > 0
                ? (isVoice
                    ? $"{clean} " + string.Join(", ", candidates.Select((c, i) => $"{i + 1}: {c}")) + ". Which one?"
                    : $"{clean}\n" +
                      string.Join("\n", candidates.Select((c, i) => $"  {i + 1}. {c}")) +
                      "\nChoose a number or type your answer (or 'cancel'):")
                : (isVoice ? clean : $"{clean} Type your answer (or 'cancel'):"),
            _ => null
        };
    }

    private static void CaptureAgentContext(
        AgentRunResult result,
        ref string? activeApp,
        ref string? activeUrl,
        ref string? activeTitle,
        ref string? activeContact,
        List<string> actions)
    {
        if (!string.IsNullOrWhiteSpace(result.ActiveApp)) activeApp = result.ActiveApp;
        if (!string.IsNullOrWhiteSpace(result.ActiveUrl)) activeUrl = result.ActiveUrl;
        if (!string.IsNullOrWhiteSpace(result.ActiveTitle)) activeTitle = result.ActiveTitle;
        if (!string.IsNullOrWhiteSpace(result.ActiveContact)) activeContact = result.ActiveContact;
        foreach (var act in result.Actions.TakeLast(5))
        {
            if (!string.IsNullOrWhiteSpace(act.Description))
                actions.Add($"{act.Description} -> {act.Outcome}");
        }
    }

    private static void CaptureRecipeContext(
        CapabilityOutcome outcome,
        ref string? activeApp,
        ref string? activeUrl,
        List<string> actions)
    {
        if (outcome.Arguments is not null)
        {
            if (outcome.Arguments.TryGetValue("url", out var url) && !string.IsNullOrWhiteSpace(url))
                activeUrl = url;
            if (outcome.Arguments.TryGetValue("app", out var app) && !string.IsNullOrWhiteSpace(app))
                activeApp = app;
        }
        if (!string.IsNullOrWhiteSpace(outcome.RecipeId))
        {
            var argSummary = outcome.Arguments is { Count: > 0 }
                ? string.Join(", ", outcome.Arguments.Select(kv => $"{kv.Key}={kv.Value}"))
                : string.Empty;
            actions.Add(string.IsNullOrEmpty(argSummary)
                ? $"recipe:{outcome.RecipeId}"
                : $"recipe:{outcome.RecipeId}({TextNormalizer.Compact(argSummary, 80)})");
        }
    }

    private static Dictionary<string, object?> Common(RunRecord record, RunDiagnosis diagnosis, List<string> warnings) => new()
    {
        ["runId"] = record.Id,
        ["success"] = record.Success,
        ["verified"] = record.Verified,
        ["status"] = record.Status,
        ["summary"] = record.Summary,
        ["message"] = record.Message,
        ["error"] = record.Success ? null : diagnosis.BlockedReason ?? record.Message,
        ["path"] = record.Path,
        ["diagnosis"] = diagnosis,
        ["warnings"] = warnings.Distinct().ToList()
    };
}
