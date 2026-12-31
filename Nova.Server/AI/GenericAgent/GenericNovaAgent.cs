using System.Text.RegularExpressions;
using Nova.Core.Computer;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Context;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Sessions;

namespace Nova.Server.AI.GenericAgent;

/// <summary>
/// Clean, readable, 100% generic tool-calling agent ("Nova Brain v2").
///
/// One conversation loop:
///   user goal + recent session turns + saved memory
///     -> model selects native tool calls (web_*, mac_*, run_capability, math_eval, memory, web_search, vision_check, ask_user)
///     -> tools execute directly on Nova.MacAgent / local mechanisms with grounded IDs & safety checks
///     -> tool outputs feed back (older DOM/AX snapshots are compacted so tokens stay small)
///     -> model returns the final verified answer once all parts of the request are complete.
///
/// Zero regex pre-routers, zero fake-AX translation for web pages, zero hardcoded apps or websites.
/// </summary>
public sealed class GenericNovaAgent
{
    public const int DefaultMaxTurns = 12;
    public const int DefaultContinueChatMaxTurns = 80;
    public const int DefaultMaxIdleWaitSeconds = 120;
    public const int DefaultMaxTotalWaitSeconds = 240;
    public const int DefaultContinueChatMaxTotalWaitSeconds = 3600;
    private const int MaxSessionHistoryTurns = FileRecentContextStore.DefaultMaxEntries;
    private const int MaxConsecutiveFailures = 3;

    // Kept compact and 100% static so Gemini implicit prefix caching reuses it at 90% discount across turns/requests.
    private const string SystemPrompt = """
You are a personal macOS assistant with live tools for browser DOM, native Mac apps, system controls, memory, math, search, and safe drafting.

Rules:
1. Grounding: NEVER invent URLs, element IDs, or facts. Only act on live [id]s from the latest snapshot.
2. Browser: use web_navigate, web_click, web_type, web_select, web_scroll, web_tabs, web_read.
   - Never mistake code symbols (e.g. collections.Counter, Array.prototype.map) for domains.
   - Call web_read to summarize or extract facts; don't guess from truncated labels.
   - For "play X", confirm mediaPlaying=true on the actual watch/media page (not search results). If asked to change/pause/control currently playing media without naming an app, check browser tabs (`web_tabs list`) or active media first instead of blindly opening another player.
3. Mac apps, Popups & Contacts: use mac_open_app, mac_inspect, mac_click, mac_type, mac_key.
   - Download bubbles, Open/Save dialogs, sheets, and permission popups are native macOS overlays: call mac_inspect (app="" for frontmost popups) to see [POPUP] controls first.
   - Always pass exact target `id` to mac_type when an app has multiple fields (never type blind into a chat).
   - For ANY named person (open chat / message / call): call resolve_contact(query) first. If not in synced contacts (unsaved/group/handle), NEVER stop—immediately search in the app's Search bar (press_enter=false), click their matching row, and verify their chat is open before typing.
   - When messaging with confirm=false: draft in the verified chat (mac_type press_enter=true drafts without sending and asks confirmation). On confirm=true, don't duplicate an existing draft—send cleanly.
4. System, memory & math: use run_capability (volume, bluetooth, clipboard, screenshots, workspace.summary, draft.*), math_eval, memory(save/list/delete). If asked to rename you in any language, call memory(save, key="assistant_name", value="<NewName>").
5. Context: use Recent command context window (last 5 minutes, up to 10 commands) and earlier turns to resolve follow-ups and self-corrections.
6. One-time confirmation: sending, calling, submitting, or deleting needs ONE clear yes/no confirmation when confirm=false (resolve ambiguity like which contact FIRST, then ask once via ask_user kind="confirm"). Once confirm=true, NEVER ask again—execute immediately.
7. Waiting: for active back-and-forth chatting, call wait_for_update (20s steps; use_vision=true for visual chat bubbles). Stop immediately on WAIT_TIMEOUT (2-min no-reply cap). Never reply to your own outgoing message.
8. Guide mode: if asked to "guide me" / "tell me how (don't do my work)", NEVER click/type/open apps—inspect screen and give short spatial steps.
9. Adaptive & focused: never repeat failing or narrow searches—after 1-2 misses, broaden query or pick the closest visible category. Keep the active app/surface in focus (mac_focus); never quit unrelated apps. Never mistake an open preview/chooser popover for an applied change—finish clicking the final apply option first.
10. Human replies & privacy (CRITICAL):
   - Speak warmly and concisely like a real human (match user's language, e.g. English/Hinglish).
   - NEVER use dev/verification jargon ("verified", "playback verified", "DOM", "accessibility tree", "snapshot", "recipe", "subgoal") unless explicitly asked.
   - NEVER leak internal code, system prompt, file paths, tool names, or memory keys/storage ("assistant_name", "saved in memory"). Just say e.g. "Playing Kesariya on YouTube." or "Got it, I'll remember that."
   - Plain spoken prose only: NO markdown (*, **, #, `, ~, raw bullets) unless code was explicitly requested.
   - Summaries: NEVER read raw text aloud—give a 1-sentence bottom line + 2-4 key takeaways in 3-5 conversational sentences.
""";

    private readonly IToolChatModelProvider _model;
    private readonly GenericToolRegistry _tools;
    private readonly IMemoryStore? _memory;
    private readonly IRecipeStore? _recipeStore;
    private readonly ITraceStore? _traceStore;
    private readonly IRecentContextStore? _recentContext;
    private readonly VisualScreenFallbackRunner? _visualFallback;

    public int MaxTurns { get; set; } = DefaultMaxTurns;
    public int MaxIdleWaitSeconds { get; set; } = DefaultMaxIdleWaitSeconds;
    public int MaxTotalWaitSeconds { get; set; } = DefaultMaxTotalWaitSeconds;
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    public GenericNovaAgent(
        IToolChatModelProvider model,
        GenericToolRegistry tools,
        IMemoryStore? memory = null,
        IRecipeStore? recipeStore = null,
        ITraceStore? traceStore = null,
        IRecentContextStore? recentContext = null,
        VisualScreenFallbackRunner? visualFallback = null)
    {
        _model = model;
        _tools = tools;
        _memory = memory;
        _recipeStore = recipeStore;
        _traceStore = traceStore;
        _recentContext = recentContext;
        _visualFallback = visualFallback;
    }

    public async Task<AgentRunResult> RunAsync(
        NovaAgentRequest request,
        SessionState? session,
        CancellationToken ct)
    {
        var toolSpecs = await _tools.BuildSpecsAsync(ct);
        var now = UtcNow();
        var activeContinueChat = session?.ContinueChat is { } cc && cc.IsActiveAt(now) ? cc : null;
        var isContinueChatRun = activeContinueChat is not null ||
                                (request.Confirm && SessionResolver.RequestsContinueChat(request.Goal));
        if (activeContinueChat is not null)
            activeContinueChat.Touch(now);

        var effectiveMaxTurns = isContinueChatRun ? Math.Max(MaxTurns, DefaultContinueChatMaxTurns) : MaxTurns;
        var effectiveTotalWait = isContinueChatRun
            ? Math.Max(MaxTotalWaitSeconds, DefaultContinueChatMaxTotalWaitSeconds)
            : MaxTotalWaitSeconds;

        var toolSession = new GenericToolSession
        {
            DeviceId = request.DeviceId ?? string.Empty,
            Confirm = request.Confirm,
            SessionId = request.SessionId,
            ContinueChatContact = activeContinueChat?.ContactName,
            MaxIdleWaitSeconds = Math.Clamp(MaxIdleWaitSeconds, 10, 600),
            MaxTotalWaitSeconds = Math.Clamp(Math.Max(effectiveTotalWait, MaxIdleWaitSeconds), 10, 7200)
        };

        var messages = await BuildInitialMessagesAsync(request.Goal, request.Confirm, session, ct);
        var actions = new List<ActionSummary>();
        var failedSignatures = new HashSet<string>(StringComparer.Ordinal);
        var consecutiveFailures = 0;
        var recoveryCount = 0;
        var stepNumber = 0;
        var executedAnyTool = false;
        var verifiedEvidence = false;
        var hitWaitTimeout = false;
        var usedWaitForUpdate = false;
        var searchTypeAttempts = 0;
        var turnsOnSameSurface = 0;
        var lastSurfaceKey = string.Empty;
        var unchangedSnapshotStreak = 0;
        var lastSnapshotFingerprint = string.Empty;
        var pivotHintInjected = false;
        var budgetHintInjected = false;

        for (var turn = 0; turn < effectiveMaxTurns; turn++)
        {
            ct.ThrowIfCancellationRequested();

            ToolChatReply reply;
            try
            {
                reply = await _model.ChatWithToolsAsync(messages, toolSpecs, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return BuildResult(
                    reason: TerminationReason.Blocked,
                    message: $"Model error: {ex.Message}",
                    goal: request.Goal,
                    actions,
                    steps: stepNumber,
                    recoveries: recoveryCount,
                    toolSession: toolSession);
            }

            // No tool calls -> model has finished and produced the final answer.
            if (reply.ToolCalls.Count == 0)
            {
                var rawFinal = string.IsNullOrWhiteSpace(reply.Content)
                    ? "All done."
                    : reply.Content.Trim();
                var finalText = FormatHumanReply(rawFinal, request.Goal);

                // In active continue-chat mode, do NOT stop prematurely after 1-3 messages:
                // keep waiting via wait_for_update and replying until WAIT_TIMEOUT (2 min no reply) or user stop!
                if (isContinueChatRun &&
                    toolSession.SentChatMessageInRun &&
                    !hitWaitTimeout &&
                    turn < effectiveMaxTurns - 2)
                {
                    messages.Add(ChatTurn.Assistant(finalText));
                    messages.Add(ChatTurn.User(
                        "[CONTINUE-CHAT ACTIVE] Do not stop chatting yet. The user asked to keep chatting continuously until no new reply arrives for 2 minutes (WAIT_TIMEOUT) or until they tell you to stop. Call wait_for_update now to watch for the next incoming message and reply naturally when one arrives."));
                    continue;
                }

                // If the model drafted a message and asked "Do you want me to send it?" in plain prose
                // instead of calling ask_user(kind="confirm"), promote it to NeedsConfirmation so the
                // session stores Pending and replying "yes" / "yes, continue chatting" resumes cleanly!
                if (!toolSession.Confirm &&
                    !GenericToolRegistry.IsSendAuthorizedForActiveChat(toolSession) &&
                    GenericToolRegistry.ConfirmationQuestionPattern.IsMatch(finalText))
                {
                    return BuildResult(
                        reason: TerminationReason.NeedsConfirmation,
                        message: finalText,
                        goal: request.Goal,
                        actions,
                        steps: stepNumber,
                        recoveries: recoveryCount,
                        toolSession: toolSession);
                }

                var verified = !executedAnyTool || verifiedEvidence;
                if (verified && recoveryCount == 0 && !toolSession.HadNonWebMutation && toolSession.RecordedWebActions.Count >= 2)
                    await TryLearnWebRecipeAsync(request.Goal, toolSession, ct);

                return BuildResult(
                    reason: TerminationReason.Completed,
                    message: finalText,
                    goal: request.Goal,
                    actions,
                    steps: stepNumber,
                    recoveries: recoveryCount,
                    verified: verified,
                    toolSession: toolSession);
            }

            messages.Add(ChatTurn.Assistant(reply.Content, reply.ToolCalls, reply.ExtraContent));

            foreach (var call in reply.ToolCalls)
            {
                ct.ThrowIfCancellationRequested();
                stepNumber++;
                var sig = $"{call.Name}:{call.ArgumentsJson}";
                GenericToolResult result;

                if (failedSignatures.Contains(sig))
                {
                    recoveryCount++;
                    consecutiveFailures++;
                    result = GenericToolResult.Error(
                        $"BLOCKED: '{call.Name}' with the exact same arguments already failed. Try a different approach or ask_user.");
                }
                else
                {
                    result = await _tools.ExecuteAsync(call, toolSession, ct);
                    executedAnyTool = true;
                    if (result.Ok)
                    {
                        consecutiveFailures = 0;
                        if (result.VerifiedEvidence) verifiedEvidence = true;
                        // If a state-changing action succeeded (e.g. clicking the right chat or navigating),
                        // earlier precondition failures may now be resolved, so clear the failure cache.
                        if (call.Name is not ("web_inspect" or "mac_inspect" or "web_read" or "vision_check" or "wait_for_update"))
                            failedSignatures.Clear();
                    }
                    else if (result.PauseReason is null)
                    {
                        failedSignatures.Add(sig);
                        recoveryCount++;
                        consecutiveFailures++;
                    }
                }

                if (call.Name is "web_type" or "mac_type" or "web_search")
                    searchTypeAttempts++;
                if (call.Name == "wait_for_update")
                {
                    usedWaitForUpdate = true;
                    if (result.Output.Contains("WAIT_TIMEOUT:", StringComparison.OrdinalIgnoreCase))
                    {
                        hitWaitTimeout = true;
                        consecutiveFailures = 0;
                    }
                }

                actions.Add(new ActionSummary
                {
                    Step = stepNumber,
                    Subgoal = 1,
                    Description = FormatActionDescription(call),
                    Outcome = result.PauseReason is not null
                        ? "Blocked"
                        : result.Ok ? "Succeeded" : "Failed",
                    Failure = result.PauseReason?.ToString() ?? (result.Ok ? "None" : "ToolError"),
                    Result = TextNormalizer.Compact(result.Output, 220)
                });

                if (result.PauseReason is { } pauseReason)
                {
                    return BuildResult(
                        reason: pauseReason,
                        message: result.PausePrompt ?? result.Output,
                        goal: request.Goal,
                        actions,
                        steps: stepNumber,
                        recoveries: recoveryCount,
                        toolSession: toolSession);
                }

                if (!string.IsNullOrEmpty(result.CompactTag))
                    CompactSupersededSnapshots(messages, result.CompactTag);

                // Anti-fixation nudge: if the agent spends multiple search/type steps or stalls on the
                // same surface without finishing, explicitly encourage broadening/pivoting instead of looping.
                var surfaceKey = $"{toolSession.ActiveApp}|{toolSession.LastWebUrl}";
                if (string.Equals(surfaceKey, lastSurfaceKey, StringComparison.OrdinalIgnoreCase))
                    turnsOnSameSurface++;
                else
                {
                    lastSurfaceKey = surfaceKey;
                    turnsOnSameSurface = 1;
                }

                var toolOutput = result.Output;
                if (call.Name is "web_click" or "web_inspect" or "mac_click" or "mac_inspect")
                {
                    // Compare the post-action UI snapshot body (ignoring the leading "Clicked [id]..." line)
                    // so clicking different unresponsive IDs on an unchanged screen still counts as stalled.
                    var nlIdx = result.Output.IndexOf('\n');
                    var snapBody = nlIdx >= 0 && nlIdx + 1 < result.Output.Length
                        ? result.Output[(nlIdx + 1)..]
                        : result.Output;
                    var fp = $"{surfaceKey}|{TextNormalizer.Compact(snapBody, 220)}";
                    if (string.Equals(fp, lastSnapshotFingerprint, StringComparison.Ordinal))
                        unchangedSnapshotStreak++;
                    else
                    {
                        lastSnapshotFingerprint = fp;
                        unchangedSnapshotStreak = 1;
                    }
                }
                else
                {
                    unchangedSnapshotStreak = 0;
                }

                if (!isContinueChatRun && !pivotHintInjected && (searchTypeAttempts >= 3 || turnsOnSameSurface >= 6))
                {
                    pivotHintInjected = true;
                    toolOutput += "\n[STRATEGY HINT: You have made several attempts on this same search/view without finishing. Stop repeating narrow query tweaks — broaden your query, pick the closest broader category/tab already visible on screen, try an alternative path (or mac_focus/vision_check), or ask_user if no close option exists.]";
                }
                else if (!isContinueChatRun && !budgetHintInjected && effectiveMaxTurns >= 8 && turn >= effectiveMaxTurns - 5)
                {
                    budgetHintInjected = true;
                    toolOutput += "\n[BUDGET HINT: Few steps remain. Finish with the closest matching available option now, or concisely report what options exist instead of retrying.]";
                }

                messages.Add(ChatTurn.Tool(call.Id, call.Name, toolOutput, result.CompactTag));

                if (consecutiveFailures >= MaxConsecutiveFailures)
                {
                    var internalFailureMsg = $"Stopped after {consecutiveFailures} consecutive tool failures. Last error: {TextNormalizer.Compact(result.Output, 180)}";
                    if (_visualFallback is not null)
                    {
                        var recovered = await _visualFallback.TryRecoverAsync(request, toolSession, internalFailureMsg, actions, stepNumber, recoveryCount, ct);
                        if (recovered is not null)
                            return recovered;
                    }
                    return BuildResult(
                        reason: TerminationReason.RecoveryExhausted,
                        message: "I ran into a snag and couldn't finish that. Want me to try another way?",
                        goal: request.Goal,
                        actions,
                        steps: stepNumber,
                        recoveries: recoveryCount,
                        toolSession: toolSession);
                }

                // Early stall escalation: if 4+ consecutive DOM/AX click/inspect steps produce the exact
                // same unchanged UI state, escalate directly to the visual last-try instead of burning extra turns.
                if (_visualFallback is not null && !(isContinueChatRun && usedWaitForUpdate) && unchangedSnapshotStreak >= 4)
                {
                    var stallMsg = $"Primary DOM/Accessibility UI stayed unchanged across {unchangedSnapshotStreak} consecutive steps.";
                    var recovered = await _visualFallback.TryRecoverAsync(request, toolSession, stallMsg, actions, stepNumber, recoveryCount, ct);
                    if (recovered is not null)
                        return recovered;
                }
            }
        }

        var internalLimitMsg = $"Reached the {effectiveMaxTurns}-turn limit before finishing.";
        if (_visualFallback is not null)
        {
            var recovered = await _visualFallback.TryRecoverAsync(request, toolSession, internalLimitMsg, actions, stepNumber, recoveryCount, ct);
            if (recovered is not null)
                return recovered;
        }

        return BuildResult(
            reason: TerminationReason.StepLimitReached,
            message: "I couldn't quite finish that step on my own. Could you take a quick look or rephrase what you'd like?",
            goal: request.Goal,
            actions,
            steps: stepNumber,
            recoveries: recoveryCount,
            toolSession: toolSession);
    }

    private async Task<List<ChatTurn>> BuildInitialMessagesAsync(
        string goal, bool confirm, SessionState? session, CancellationToken ct)
    {
        var now = UtcNow();
        var windowDuration = _recentContext?.WindowDuration ?? FileRecentContextStore.DefaultWindowDuration;
        var maxCommands = _recentContext?.MaxEntries ?? MaxSessionHistoryTurns;
        var cutoff = now - windowDuration;

        // Keep message[0] (SystemPrompt) 100% static so Gemini implicit prefix caching reuses the
        // system prompt + tool schemas at 90% discount across turns and consecutive requests.
        var dynamicContext = new List<string>();

        if (confirm)
        {
            dynamicContext.Add("Confirmation: GRANTED (confirm=true). Proceed directly without asking again.");
        }

        if (session?.ContinueChat is { } activeChat && activeChat.IsActiveAt(now))
        {
            var contactDesc = activeChat.ContactName == "*" ? "the current active chat" : $"'{activeChat.ContactName}'";
            dynamicContext.Add($"Continue-chat GRANTED for {contactDesc}: keep calling wait_for_update and replying naturally until WAIT_TIMEOUT (2 min) or user stop. Still confirm for any other contact or non-chat action.");
        }

        if (_memory is not null)
        {
            var memories = await _memory.ListAsync(ct);
            var customName = await AssistantProfile.GetNameAsync(_memory, ct);
            if (!customName.Equals(AssistantProfile.DefaultName, StringComparison.OrdinalIgnoreCase))
            {
                dynamicContext.Add($"Your name: {customName} (refer to yourself as {customName}).");
            }
            var userFacts = memories
                .Where(m => !AssistantProfile.IsAssistantNameKey(m.Key))
                .Take(10)
                .ToList();
            if (userFacts.Count > 0)
            {
                var facts = string.Join("; ", userFacts.Select(m => $"{m.Key}={m.Value}"));
                dynamicContext.Add($"User context (private; never mention storage/keys): {facts}");
            }
        }

        // Build unified short-term context window: rolling last 5 minutes / last 10 commands
        // across voice, CLI, and menu bar, merged & deduplicated with recent same-session turns.
        var merged = new List<RecentContextEntry>();
        var seenRunIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_recentContext is not null)
        {
            var recent = await _recentContext.GetRecentAsync(ct);
            foreach (var entry in recent)
            {
                if (string.IsNullOrWhiteSpace(entry.Goal) || entry.AtUtc < cutoff) continue;
                merged.Add(entry);
                if (!string.IsNullOrWhiteSpace(entry.RunId))
                    seenRunIds.Add(entry.RunId);
            }
        }

        if (session?.Turns is { Count: > 0 })
        {
            foreach (var past in session.Turns)
            {
                if (string.IsNullOrWhiteSpace(past.Goal)) continue;
                if (past.AtUtc != default && past.AtUtc < cutoff) continue;
                if (!string.IsNullOrWhiteSpace(past.RunId) && seenRunIds.Contains(past.RunId)) continue;

                // Avoid duplicate if same goal already appears within 2 seconds in the rolling store.
                if (merged.Any(m =>
                        string.Equals(m.Goal, past.Goal, StringComparison.OrdinalIgnoreCase) &&
                        Math.Abs((m.AtUtc - past.AtUtc).TotalSeconds) <= 2.0))
                    continue;

                merged.Add(new RecentContextEntry
                {
                    AtUtc = past.AtUtc == default ? now : past.AtUtc,
                    RunId = past.RunId,
                    SessionId = session.SessionId,
                    Goal = past.Goal,
                    Status = past.Status,
                    Success = string.Equals(past.Status, "Completed", StringComparison.OrdinalIgnoreCase),
                    Reply = past.Summary
                });
            }
        }

        var contextEntries = merged
            .OrderBy(e => e.AtUtc)
            .TakeLast(maxCommands)
            .ToList();

        var messages = new List<ChatTurn> { ChatTurn.System(SystemPrompt) };

        if (dynamicContext.Count > 0)
        {
            messages.Add(ChatTurn.User("[Session context]\n" + string.Join("\n", dynamicContext)));
            messages.Add(ChatTurn.Assistant("Understood."));
        }

        foreach (var past in contextEntries)
        {
            messages.Add(ChatTurn.User(TextNormalizer.Compact(past.Goal, 200)));
            var assistantText = RecentContextFormatter.FormatAssistantTurn(past, now);
            if (!string.IsNullOrWhiteSpace(assistantText))
                messages.Add(ChatTurn.Assistant(TextNormalizer.Compact(assistantText, 240)));
        }

        messages.Add(ChatTurn.User(goal));
        return messages;
    }

    /// <summary>
    /// Keeps prompt size bounded across multi-step browser/app loops: replaces earlier raw DOM/AX
    /// snapshots with a 1-line placeholder while preserving valid tool_call_id pairing.
    /// </summary>
    internal static void CompactSupersededSnapshots(List<ChatTurn> messages, string compactTag)
    {
        foreach (var msg in messages)
        {
            if (msg.Role == "tool" &&
                string.Equals(msg.CompactTag, compactTag, StringComparison.Ordinal) &&
                msg.Content is { Length: > 180 })
            {
                var firstLine = msg.Content.Split('\n', 2)[0].Trim();
                msg.Content = $"{TextNormalizer.Compact(firstLine, 120)} [earlier snapshot compacted; use latest snapshot]";
            }
        }
    }

    private async Task TryLearnWebRecipeAsync(string goal, GenericToolSession session, CancellationToken ct)
    {
        if (_recipeStore is null || _traceStore is null) return;

        try
        {
            // Only parameterize typed values that literally appear in the user's goal so learned
            // recipes stay general ({{query}}) instead of hardcoding one-off strings.
            var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var paramIdx = 0;
            foreach (var rec in session.RecordedWebActions)
            {
                if (!rec.DispatchedType.Equals("web.type", StringComparison.OrdinalIgnoreCase)) continue;
                var val = (rec.DispatchedArguments.GetValueOrDefault("value") ?? string.Empty).Trim();
                if (val.Length < 2) continue;
                if (goal.Contains(val, StringComparison.OrdinalIgnoreCase))
                {
                    var key = paramIdx == 0 ? "query" : $"query_{paramIdx + 1}";
                    inputs[key] = val;
                    paramIdx++;
                }
            }

            var finalObs = new AccessibilityObservation
            {
                Application = "Browser",
                CapturedAt = DateTime.UtcNow,
                Elements = new List<AccessibilityElement>()
            };
            if (!string.IsNullOrWhiteSpace(session.LastWebUrl))
            {
                finalObs.Elements.Add(new AccessibilityElement
                {
                    Role = "AXTextField",
                    SubRole = "dom:url",
                    Title = session.LastWebTitle,
                    Value = session.LastWebUrl,
                    Description = session.LastWebMediaPlaying ? "media playing" : string.Empty
                });
            }

            var draft = WebRecipeLearner.TryBuildDraft(
                goal,
                actionName: string.Empty,
                session.RecordedWebActions,
                inputs,
                finalObs);
            if (draft is null) return;

            var saved = await WebRecipeLearner.RecordAndMaybePromoteAsync(draft, _recipeStore, _traceStore, ct);
            Console.WriteLine($"Learned web recipe '{saved.Id}' (draft={saved.Draft}, params={saved.Params.Count}).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"Skipped web recipe learning: {ex.Message}");
        }
    }

    /// <summary>
    /// Cleans markdown noise (*, **, #, ~~, links, LaTeX delimiters) out of normal prose replies
    /// so responses read and speak naturally like a human assistant instead of showing/reading asterisks.
    /// Preserves fenced code blocks when the user explicitly asked for code, scripts, or examples.
    /// </summary>
    internal static string FormatHumanReply(string raw, string? goal = null)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        var wantsCode = !string.IsNullOrWhiteSpace(goal) &&
                        Regex.IsMatch(goal, @"\b(?:code|example|snippet|script|function|command|syntax|regex|sql|python|c#|csharp|swift|javascript|html|css|bash|zsh)\b", RegexOptions.IgnoreCase);

        if (wantsCode && raw.Contains("```", StringComparison.Ordinal))
        {
            // Keep fenced code blocks intact, clean prose outside them.
            var parts = Regex.Split(raw, @"(```[\s\S]*?```)");
            for (var i = 0; i < parts.Length; i++)
            {
                if (!parts[i].StartsWith("```", StringComparison.Ordinal))
                    parts[i] = StripMarkdownProse(parts[i]);
            }
            return Regex.Replace(string.Join(string.Empty, parts), @"\n{3,}", "\n\n").Trim();
        }

        return StripMarkdownProse(raw);
    }

    private static string StripMarkdownProse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var s = text;
        // Convert markdown links [Label](url) -> Label
        s = Regex.Replace(s, @"\[([^\]]+)\]\((?:https?://|mailto:)[^)]+\)", "$1");
        // Strip headings (### Heading -> Heading)
        s = Regex.Replace(s, @"(?m)^\s*#{1,6}\s+", string.Empty);
        // Strip horizontal rules (--- / ***)
        s = Regex.Replace(s, @"(?m)^\s*[-*_]{3,}\s*$", string.Empty);
        // Convert markdown bullet markers (* item / - item / • item) cleanly without raw asterisks
        s = Regex.Replace(s, @"(?m)^\s*[\*\-•]\s+", string.Empty);
        // Strip blockquote prefixes
        s = Regex.Replace(s, @"(?m)^\s*>\s?", string.Empty);
        // Strip bold/italic/strikethrough/inline code wrappers (preserve digit * digit math!)
        s = Regex.Replace(s, @"\*\*\*([^*\n]+?)\*\*\*", "$1");
        s = Regex.Replace(s, @"\*\*([^*\n]+?)\*\*", "$1");
        s = Regex.Replace(s, @"(?<!\d)\*([^*\n]+?)\*(?!\d)", "$1");
        s = Regex.Replace(s, @"__([^_\n]+?)__", "$1");
        s = Regex.Replace(s, @"~~([^~\n]+?)~~", "$1");
        s = Regex.Replace(s, @"`([^`\n]+?)`", "$1");
        // Strip stray unclosed ** or * not used as multiplication between numbers
        s = s.Replace("**", string.Empty, StringComparison.Ordinal);
        s = Regex.Replace(s, @"(?<!\d)\s*\*\s*(?!\d)", " ");
        // Strip LaTeX delimiters
        s = s.Replace(@"\(", string.Empty, StringComparison.Ordinal)
             .Replace(@"\)", string.Empty, StringComparison.Ordinal)
             .Replace(@"\[", string.Empty, StringComparison.Ordinal)
             .Replace(@"\]", string.Empty, StringComparison.Ordinal);
        s = Regex.Replace(s, @"[ \t]{2,}", " ");
        s = Regex.Replace(s, @"\n{3,}", "\n\n");
        return s.Trim();
    }

    private static string FormatActionDescription(ToolCall call)
    {
        var compactArgs = TextNormalizer.Compact(call.ArgumentsJson.Replace('\n', ' '), 90);
        return $"{call.Name}({compactArgs})";
    }

    private static AgentRunResult BuildResult(
        TerminationReason reason,
        string message,
        string goal,
        List<ActionSummary> actions,
        int steps,
        int recoveries,
        bool verified = false,
        GenericToolSession? toolSession = null)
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
            Phase = success ? "Terminated" : "Acting",
            ActiveSubgoal = goal,
            LastAction = last,
            ActiveApp = string.IsNullOrWhiteSpace(toolSession?.ActiveApp) ? null : toolSession.ActiveApp,
            ActiveUrl = string.IsNullOrWhiteSpace(toolSession?.LastWebUrl) ? null : toolSession.LastWebUrl,
            ActiveTitle = string.IsNullOrWhiteSpace(toolSession?.LastWebTitle) ? null : toolSession.LastWebTitle,
            ActiveContact = string.IsNullOrWhiteSpace(toolSession?.ExpectedContactName) ? null : toolSession.ExpectedContactName,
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
}
