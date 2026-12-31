using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using Nova.Core.Commands;
using Nova.Core.Computer;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Devices;
using Nova.Server.Execution;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Web;
using Nova.Server.Hubs;
using Nova.Server.Knowledge.Applications;

namespace Nova.Server.AI.Agent;

/// <summary>
/// Natural-language entry point for the accessibility-first computer-use flow.
/// The model parses the task and chooses one action at a time from a
/// fresh, app-scoped accessibility observation. No cloud model is used here.
///
/// Execution is an explicit state machine (<see cref="AgentExecutionState"/>):
/// every proposed action is grounded and gated against the latest observation
/// (<see cref="ActionGate"/>), every result is recorded in a ledger, and a subgoal
/// is complete only when <see cref="SubgoalVerifier"/> finds its outcome in a
/// fresh observation. Command success never equals task completion.
/// </summary>
public sealed class NovaAgent
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private static readonly HashSet<string> LearnableActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "computer.find_and_press",
        "computer.press_accessibility",
        "computer.set_accessibility_value",
        "computer.edit_accessibility_value",
        "computer.type",
        "computer.press_key"
    };

    private readonly IChatModelProvider _model;
    private readonly IMacApplicationRegistry _applications;
    private readonly IApplicationCapabilityStore _capabilityStore;
    private readonly IAccessibilityObservationStore _observationStore;
    private readonly ICapabilityExecutor _capabilityExecutor;
    private readonly IDeviceCommandGateway _gateway;
    private readonly AgentOptions _options;
    private readonly ActionGate _gate;
    private readonly ISubgoalCapabilityRunner? _subgoalCapabilities;
    private readonly IWebSearchService? _webSearch;
    private readonly IRecipeStore? _recipeStore;
    private readonly ITraceStore? _traceStore;
    private readonly IUiMemoryStore? _uiMemory;

    /// <summary>Production constructor (resolved by dependency injection).</summary>
    public NovaAgent(
        IChatModelProvider localAI,
        IMacApplicationRegistry applications,
        IApplicationCapabilityStore capabilityStore,
        AccessibilityObservationStore observationStore,
        ICapabilityExecutor capabilityExecutor,
        DeviceRegistry devices,
        IHubContext<NovaHub> hub,
        CommandResultWaiter resultWaiter,
        ISubgoalCapabilityRunner subgoalCapabilities,
        AgentOptions options,
        IWebSearchService? webSearch = null,
        IRecipeStore? recipeStore = null,
        ITraceStore? traceStore = null,
        IUiMemoryStore? uiMemory = null)
        : this(localAI, applications, capabilityStore, observationStore, capabilityExecutor,
            new HubDeviceCommandGateway(devices, hub, resultWaiter), options, subgoalCapabilities, webSearch,
            recipeStore, traceStore, uiMemory)
    {
    }

    /// <summary>Seam used by tests: every external dependency is an abstraction.</summary>
    internal NovaAgent(
        IChatModelProvider localAI,
        IMacApplicationRegistry applications,
        IApplicationCapabilityStore capabilityStore,
        IAccessibilityObservationStore observationStore,
        ICapabilityExecutor capabilityExecutor,
        IDeviceCommandGateway gateway,
        AgentOptions options,
        ISubgoalCapabilityRunner? subgoalCapabilities = null,
        IWebSearchService? webSearch = null,
        IRecipeStore? recipeStore = null,
        ITraceStore? traceStore = null,
        IUiMemoryStore? uiMemory = null)
    {
        _model = localAI;
        _applications = applications;
        _capabilityStore = capabilityStore;
        _observationStore = observationStore;
        _capabilityExecutor = capabilityExecutor;
        _gateway = gateway;
        _options = options;
        _gate = new ActionGate(options);
        _subgoalCapabilities = subgoalCapabilities;
        _webSearch = webSearch;
        _recipeStore = recipeStore;
        _traceStore = traceStore;
        _uiMemory = uiMemory;
    }

    /// <summary>
    /// Compatibility entry point: returns when every subgoal was verified, otherwise throws
    /// <see cref="AgentRunFailedException"/> carrying the structured result.
    /// </summary>
    public async Task RunAsync(NovaAgentRequest request, CancellationToken cancellationToken)
    {
        var result = await RunWithResultAsync(request, cancellationToken);
        if (!result.Success) throw new AgentRunFailedException(result);
    }

    public async Task<AgentRunResult> RunWithResultAsync(NovaAgentRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Goal))
            throw new ArgumentException("Agent goal cannot be empty.");
        if (string.IsNullOrWhiteSpace(request.DeviceId))
            throw new ArgumentException("DeviceId cannot be empty.");

        var state = new AgentExecutionState { OriginalGoal = request.Goal, DeviceId = request.DeviceId };
        var context = new RunContext { Request = request, State = state, Ct = cancellationToken };
        var candidates = new List<string>();

        try
        {
            await ExecuteAsync(context);
            state.Termination = TerminationReason.Completed;
            state.TerminationDetail = !string.IsNullOrWhiteSpace(context.FinalAnswer)
                ? context.FinalAnswer
                : $"All {state.Subgoals.Count} subgoal(s) were verified from fresh accessibility observations.";
        }
        catch (AgentTerminatedException ex)
        {
            state.Termination = ex.Reason;
            state.TerminationDetail = ex.Message;
            candidates = ex.Candidates;
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or ArgumentException or OperationCanceledException)
        {
            // Setup problems (device offline, app not installed, device timeout) or cancellations
            // are a structured stop preserving the phase, active subgoal, and actions taken so far.
            state.Termination = TerminationReason.Blocked;
            state.TerminationDetail = ex is OperationCanceledException
                ? "The request was cancelled before it finished."
                : ex.Message;
        }

        state.MoveTo(AgentPhase.Terminated);
        Log(state, $"Run ended: {state.Termination}. {state.TerminationDetail}");
        return BuildResult(state, candidates);
    }

    private sealed class RunContext
    {
        public required NovaAgentRequest Request { get; init; }
        public required AgentExecutionState State { get; init; }
        public CancellationToken Ct { get; init; }
        public TaskIntent Intent { get; set; } = new();
        public string CapabilityContext { get; set; } = string.Empty;
        public bool IsMultiDestinationWebPlan { get; set; }
        public bool ExecutedCachedCapability { get; set; }
        public int MaxSteps { get; set; }
        public HashSet<int> CapabilityAttempts { get; } = new();
        public HashSet<int> GroundedSearchAttempts { get; } = new();
        public HashSet<int> VisualVerifyAttempts { get; } = new();
        public HashSet<int> VisualGuidanceAttempts { get; } = new();
        public Dictionary<string, string?> ResolvedSiteUrls { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<int, string> LastWebReadFingerprints { get; } = new();
        public string? FinalAnswer { get; set; }
        public InstalledApplication App => State.TargetApplication!;
    }

    // ------------------------------------------------------------------
    // Run setup
    // ------------------------------------------------------------------

    private async Task ExecuteAsync(RunContext ctx)
    {
        var request = ctx.Request;
        var state = ctx.State;
        var ct = ctx.Ct;
        ctx.MaxSteps = request.MaxSteps <= 0 ? 12 : Math.Min(request.MaxSteps, 30);
        _gateway.EnsureOnline(request.DeviceId);

        Log(state, "Accessibility-first agent: parsing the request with the model.");
        var intent = await ParseIntentWithRetryAsync(request.Goal, ct)
            ?? throw Terminate(state, TerminationReason.PlanParseFailed,
                "The model did not return a valid task plan after 2 attempts. No action was executed.");
        await GroundInputsInGoalAsync(intent, request.Goal, state, ct);
        ctx.Intent = intent;

        // A URL/domain is a destination, not a native application name. Some small
        // models confuse a website brand with an installed app (for example, selecting
        // a chess game for chess.com). Route any grounded web-navigation intent to an
        // installed browser before considering the foreground app.
        var isWebNavigationRequest = IsLikelyWebNavigationRequest(request.Goal, intent);
        if (isWebNavigationRequest)
        {
            var requestedBrowser = await ResolveBrowserApplicationAsync(request.Goal, ct);
            if (requestedBrowser is null)
                throw new InvalidOperationException("This request contains a website destination, but no supported browser was found in the installed-app registry.");

            if (!IsBrowserApplicationName(intent.Application) ||
                !NormalizeName(intent.Application).Equals(NormalizeName(requestedBrowser.Name), StringComparison.OrdinalIgnoreCase))
            {
                Log(state, $"Natural-language web routing: selected browser '{requestedBrowser.Name}' instead of model-inferred application '{intent.Application}'.");
                intent.Application = requestedBrowser.Name;
            }
        }

        if (string.IsNullOrWhiteSpace(intent.Application))
        {
            var foreground = await SendAsync(request.DeviceId, "computer.get_foreground_app", new Dictionary<string, string>(), ct);
            if (foreground.Success && !string.IsNullOrWhiteSpace(foreground.Message))
                intent.Application = foreground.Message.Trim();
        }

        var installed = await ResolveApplicationAsync(intent.Application, request.DeviceId, ct);
        if (installed is null)
        {
            // A small model often emits a website brand as the application ("Codeforces").
            // When no installed app matches but the name is a website or online service, run
            // the task in a browser instead of failing before any subgoal is attempted.
            var fallbackBrowser = await ResolveBrowserApplicationAsync(request.Goal, ct);
            if (fallbackBrowser is not null &&
                await LooksLikeWebDestinationAsync(intent.Application, request.Goal, ct))
            {
                Log(state,
                    $"'{intent.Application}' is not an installed application but names a website; " +
                    $"using '{fallbackBrowser.Name}'.");
                intent.Application = fallbackBrowser.Name;
                installed = fallbackBrowser;
            }
        }
        if (installed is null)
        {
            throw new InvalidOperationException(
                $"Could not resolve '{intent.Application}' to an installed application. " +
                "The accessibility inspector can only inspect an application that macOS has installed. " +
                "Check the app name or install the application first.");
        }

        intent.Application = installed.Name;
        if (string.IsNullOrWhiteSpace(intent.Action))
            intent.Action = "perform_task";
        state.TargetApplication = installed;

        Log(state, $"Parsed task JSON: {JsonSerializer.Serialize(intent, JsonOptions)}");
        Log(state, $"Resolved application: {installed.Name} ({installed.BundleId})");
        var cachedCapability = await FindCachedCapabilityAsync(installed.Name, intent.Action, ct);
        ctx.CapabilityContext = DescribeCapability(cachedCapability);

        var plannedSteps = intent.Steps.Where(s => !string.IsNullOrWhiteSpace(s.Goal)).Take(8).ToList();
        if (plannedSteps.Count == 0)
            plannedSteps.Add(new TaskStep { Goal = request.Goal, Action = intent.Action, Inputs = intent.Inputs, Constraints = intent.Constraints });

        var validation = TaskPlanValidator.Validate(plannedSteps, request.Goal);
        foreach (var w in validation.Warnings)
        {
            state.Warnings.Add(w);
            Log(state, w);
        }
        if (!validation.Valid)
            throw Terminate(state, TerminationReason.PlanParseFailed, validation.Error ?? "The task plan was invalid.");

        plannedSteps = validation.Steps;
        intent.Steps = plannedSteps;

        for (var i = 0; i < plannedSteps.Count; i++)
        {
            var step = plannedSteps[i];
            state.Subgoals.Add(new SubgoalState
            {
                Index = i,
                Goal = step.Goal,
                Action = string.IsNullOrWhiteSpace(step.Action) ? intent.Action : step.Action,
                ApplicationRequest = step.Application,
                Inputs = StepInputs(step, intent, plannedSteps.Count == 1),
                Constraints = step.Constraints.Count > 0 ? step.Constraints : intent.Constraints
            });
        }

        ctx.IsMultiDestinationWebPlan = plannedSteps.Count > 1 && isWebNavigationRequest &&
            plannedSteps.All(s => Regex.IsMatch(s.Goal ?? string.Empty, @"\b(open|navigate|visit|go\s+to|browse|load)\b", RegexOptions.IgnoreCase));
        Log(state, "Natural-language plan steps: " + JsonSerializer.Serialize(
            plannedSteps.Select((s, index) => new { number = index + 1, goal = s.Goal, action = s.Action, inputs = s.Inputs }), JsonOptions));

        ResetInspectTier(state);
        await EnsureApplicationActiveAsync(installed.Name, request.DeviceId, ct);
        await BeginSubgoalAsync(ctx, 0);

        await TryStoredCapabilityAsync(ctx, cachedCapability);
        await RunLoopAsync(ctx);
    }

    /// <summary>
    /// Reuse only an accessibility recipe for the exact semantic action. A stale recipe
    /// (failing, throwing, or partially applied) must never abort the run or hide what it
    /// already did: its steps are recorded in the ledger and live discovery takes over.
    /// </summary>
    private async Task TryStoredCapabilityAsync(RunContext ctx, CapabilityDefinition? cached)
    {
        var state = ctx.State;
        if (ctx.Intent.Steps.Count > 1 || cached is null ||
            !cached.ExecutionMethod.Equals("mac.accessibility", StringComparison.OrdinalIgnoreCase) ||
            cached.AccessibilitySteps is not { Count: > 0 } || !_capabilityExecutor.CanExecute(cached))
            return;

        Log(state, $"Trying stored accessibility capability '{cached.Action}'.");
        var executable = CloneCapability(cached);
        foreach (var input in ctx.Intent.Inputs)
            executable.Arguments[input.Key] = input.Value.Clone();

        CapabilityExecutionResult result;
        try
        {
            result = await _capabilityExecutor.ExecuteAsync(executable, ctx.Request.DeviceId, ctx.Ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = CapabilityExecutionResult.Fail("Stored capability threw: " + ex.Message, 0);
        }

        RecordRecipeSteps(ctx, executable, result);
        ctx.ExecutedCachedCapability = result.Success;
        state.Feedback = result.Success
            ? "A saved recipe already ran its steps. Do not repeat them; verify the result from the UI."
            : $"A saved recipe failed ({TextNormalizer.Compact(result.Message, 120)}). Some of its steps may already have run; they are listed as done/failed. Discover the live UI instead.";
        Log(state, result.Success
            ? "Stored capability ran; the planner must verify the resulting UI before declaring success."
            : $"Stored capability failed; switching to live discovery: {result.Message}");

        await ObserveAsync(ctx);
    }

    private void RecordRecipeSteps(RunContext ctx, CapabilityDefinition recipe, CapabilityExecutionResult result)
    {
        var state = ctx.State;
        var steps = recipe.AccessibilitySteps ?? new List<AccessibilityCapabilityStep>();
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var ran = i < result.CompletedSteps || result.Success;
            var failedHere = !result.Success && i == result.CompletedSteps;
            if (!ran && !failedHere) break;
            if (step.CommandType.Equals("computer.query_accessibility", StringComparison.OrdinalIgnoreCase) ||
                step.CommandType.Equals("computer.activate_app", StringComparison.OrdinalIgnoreCase))
                continue;

            var action = new NovaAgentAction { Type = step.CommandType };
            // A failed benign step is not recorded: blocking it would stop live discovery from using a
            // control the stale recipe merely failed to find. A side-effecting step that failed or threw
            // may still have taken effect, so it IS recorded (effect unknown) and stays blocked.
            if (failedHere && ActionCanonicalizer.Classify(action) != ActionRisk.NonIdempotent && !StepIsSideEffecting(step))
                continue;
            foreach (var pair in step.Arguments)
            {
                if (pair.Key.Equals("app", StringComparison.OrdinalIgnoreCase) || pair.Key.Equals("maxDepth", StringComparison.OrdinalIgnoreCase)) continue;
                var text = Regex.Replace(pair.Value ?? string.Empty, @"\{\{(?<n>[A-Za-z0-9_.-]+)\}\}", m =>
                    recipe.Arguments.TryGetValue(m.Groups["n"].Value, out var v) ? JsonToString(v) : m.Value);
                action.Arguments[pair.Key] = JsonSerializer.SerializeToElement(text);
            }

            state.Ledger.Add(new ActionRecord
            {
                Step = 0,
                SubgoalIndex = 0,
                Type = action.Type,
                Signature = ActionCanonicalizer.Signature(action),
                TargetKey = ActionCanonicalizer.TargetKey(action, null, -1),
                Description = "saved recipe: " + ActionCanonicalizer.Describe(action),
                Risk = ActionCanonicalizer.Classify(action),
                Outcome = failedHere ? ActionOutcome.Failed : ActionOutcome.Succeeded,
                Failure = failedHere ? FailureReason.DeviceError : FailureReason.None,
                EffectUnknown = failedHere,
                Result = failedHere ? result.Message : "ran as part of a saved recipe",
                AtUtc = _options.UtcNow(),
                GenerationBefore = state.ObservationGeneration,
                GenerationAfter = state.ObservationGeneration,
                Action = action
            });
        }
    }

    private static bool StepIsSideEffecting(AccessibilityCapabilityStep step)
    {
        var probe = new NovaAgentAction { Type = step.CommandType };
        foreach (var pair in step.Arguments)
            probe.Arguments[pair.Key] = JsonSerializer.SerializeToElement(pair.Value ?? string.Empty);
        return ActionCanonicalizer.Classify(probe) == ActionRisk.NonIdempotent;
    }

    // ------------------------------------------------------------------
    // Subgoal lifecycle
    // ------------------------------------------------------------------

    /// <summary>Activates a subgoal: resolves its application from the registry, brings it forward, and takes a fresh baseline observation.</summary>
    private async Task BeginSubgoalAsync(RunContext ctx, int index)
    {
        var state = ctx.State;
        state.ActiveIndex = index;
        var sub = state.Subgoals[index];
        sub.Status = SubgoalStatus.Active;
        state.MoveTo(AgentPhase.ActivatingSubgoal);
        state.ConsecutiveRefreshes = 0;
        state.OffTaskConfirmations = 0;
        // Re-check browser DOM availability on each new subgoal (e.g. after navigating off brave://newtab).
        state.WebDomAvailable = null;

        // Generic per-subgoal application routing. The planner may name a target app for
        // this step; a plain "open <installed app>" step is also resolved against the
        // registry. Website destinations are excluded from app lookup.
        var request = (sub.ApplicationRequest ?? string.Empty).Trim();
        if (IsGenericApplicationPlaceholder(request))
        {
            Log(state, $"Subgoal target '{request}' is a generic placeholder; staying in '{ctx.App.Name}'.");
            request = string.Empty;
        }

        var inferred = false;
        var probe = new TaskIntent { Goal = sub.Goal, Action = sub.Action, Inputs = sub.Inputs, Constraints = sub.Constraints,
            Steps = new List<TaskStep> { new() { Goal = sub.Goal, Action = sub.Action, Inputs = sub.Inputs } } };
        if (request.Length == 0 && !IsLikelyWebNavigationRequest(sub.Goal, probe) &&
            TryExtractApplicationLaunchTarget(sub.Goal, out var launchTarget))
        {
            request = launchTarget;
            inferred = true;
        }

        var switched = false;
        if (request.Length > 0)
        {
            var resolved = await ResolveApplicationAsync(request, ctx.Request.DeviceId, ctx.Ct);
            if (resolved is null && !inferred)
            {
                // A subgoal may name a website or online service (e.g. "YouTube", "Codeforces")
                // instead of a native app. Fall back to the active browser or an installed browser.
                if (await LooksLikeWebDestinationAsync(request, sub.Goal, ctx.Ct))
                {
                    if (IsBrowserApplicationName(ctx.App.Name))
                    {
                        Log(state, $"Subgoal application '{request}' is a website/online service; staying in browser '{ctx.App.Name}'.");
                        resolved = ctx.App;
                    }
                    else
                    {
                        resolved = await ResolveBrowserApplicationAsync(ctx.Request.Goal, ctx.Ct);
                        if (resolved is not null)
                            Log(state, $"Subgoal application '{request}' is a website/online service; routing to browser '{resolved.Name}'.");
                    }
                }
            }
            if (resolved is null && !inferred)
                throw new InvalidOperationException($"Could not resolve subgoal application '{request}' to an installed application. No actions for this subgoal were executed.");

            // "Open the first email" looks like "open <app>" but names no installed app. An inferred
            // target is advisory: if it is not installed, the subgoal simply runs in the current app.
            if (resolved is null)
            {
                Log(state, $"'{request}' (inferred from the subgoal wording) is not an installed application; staying in '{ctx.App.Name}'.");
            }
            else
            {
                // Never switch away from an active browser to a different app or another browser
                // mid-run unless the subgoal's own wording explicitly names that target app
                // (e.g. prevents "open the comments for the top story" from switching to Apple News).
                if (IsBrowserApplicationName(ctx.App.Name) &&
                    !MatchesApplication(ctx.App.Name, resolved.Name) &&
                    (IsBrowserApplicationName(resolved.Name) || sub.Index > 0) &&
                    !GoalExplicitlyNamesApp(sub.Goal, resolved.Name))
                {
                    Log(state, $"Keeping active browser '{ctx.App.Name}' instead of switching to '{resolved.Name}' (not explicitly requested in subgoal).");
                    resolved = ctx.App;
                }

                sub.ResolvedApplication = resolved;
                if (!MatchesApplication(ctx.App.Name, resolved.Name))
                {
                    Log(state, $"Subgoal application routing: switching from '{ctx.App.Name}' to '{resolved.Name}' for '{sub.Goal}'.");
                    state.TargetApplication = resolved;
                    ctx.Intent.Application = resolved.Name;
                    ResetInspectTier(state);
                    await EnsureApplicationActiveAsync(resolved.Name, ctx.Request.DeviceId, ctx.Ct);
                    var capability = await FindCachedCapabilityAsync(resolved.Name, sub.Action, ctx.Ct);
                    ctx.CapabilityContext = DescribeCapability(capability);
                    switched = true;
                }
            }
        }

        await ObserveAsync(ctx);
        sub.Baseline = state.Observation;
        sub.NavigationBaseline = NavigationEvidence.Capture(state.Observation!);
        if (switched) state.Feedback = $"Activated and inspected '{ctx.App.Name}' for this subgoal.";
        Log(state, $"Subgoal {index + 1}/{state.Subgoals.Count} active: {sub.Goal}");
    }

    /// <summary>Marks the active subgoal complete (with evidence). Returns false when it was the last one.</summary>
    private async Task<bool> CompleteSubgoalAsync(RunContext ctx, string evidence)
    {
        var state = ctx.State;
        var sub = state.Active;
        sub.Status = SubgoalStatus.Completed;
        sub.Evidence = evidence;
        Log(state, $"Subgoal {sub.Index + 1}/{state.Subgoals.Count} verified: {sub.Goal}. Evidence: {evidence}");

        if (sub.Index + 1 >= state.Subgoals.Count)
        {
            // Learn only from a clean, fully live run: not one that reused or partially ran a saved recipe.
            if (!ctx.ExecutedCachedCapability && state.RecoveryCount == 0 &&
                !state.Ledger.Any(r => r.Description.StartsWith("saved recipe", StringComparison.Ordinal)) &&
                state.Ledger.Any(r => r.Outcome == ActionOutcome.Succeeded) && state.Observation is not null)
            {
                if (state.WebDomAvailable == true && _recipeStore is not null && _traceStore is not null)
                {
                    await TryLearnWebRecipeAsync(ctx);
                }
                else if (state.Subgoals.Count == 1)
                {
                    await SaveLearnedCapabilityAsync(ctx.App, ctx.Intent, state.SuccessfulActions(), state.Observation.Observation, ctx.Ct);
                }
            }
            return false;
        }

        state.Feedback = $"Completed subgoal: {sub.Goal}. Next subgoal: {state.Subgoals[sub.Index + 1].Goal}";
        await BeginSubgoalAsync(ctx, sub.Index + 1);
        return true;
    }

    // ------------------------------------------------------------------
    // The loop
    // ------------------------------------------------------------------

    private async Task RunLoopAsync(RunContext ctx)
    {
        var state = ctx.State;
        var ct = ctx.Ct;

        while (true)
        {
            if (++state.Step > ctx.MaxSteps)
            {
                throw Terminate(state, TerminationReason.StepLimitReached,
                    $"Reached the {ctx.MaxSteps}-step limit before every subgoal was verified. " + Diagnose(state));
            }
            ct.ThrowIfCancellationRequested();

            var sub = state.Active;
            var app = ctx.App;

            // Launch subgoal: proven by foreground + a real window in a fresh tree, not by activation alone.
            if (IsApplicationLaunchSubgoal(sub.Goal, app.Name))
            {
                var fg = await SendAsync(ctx.Request.DeviceId, "computer.get_foreground_app", new Dictionary<string, string>(), ct);
                var launch = SubgoalVerifier.VerifyLaunch(fg.Success && MatchesApplication(fg.Message, app.Name), state.Observation!, app.Name);
                if (launch.Verified)
                {
                    if (await CompleteSubgoalAsync(ctx, launch.Evidence)) continue;
                    return;
                }

                if (++sub.VerificationObservations > _options.MaxVerificationObservations)
                    throw Terminate(state, TerminationReason.OutcomeUnconfirmed, $"'{app.Name}' was opened but never showed a usable window: {launch.Reason}");
                await _options.Delay(_options.VerificationDelay, ct);
                await EnsureApplicationActiveAsync(app.Name, ctx.Request.DeviceId, ct);
                await ObserveAsync(ctx);
                continue;
            }

            // Media playback subgoal: if the requested media is already playing in the live
            // observation (e.g. right after clicking a result), stop immediately instead of
            // making another planner turn that could re-type into the search box.
            if (SubgoalVerifier.IsMediaPlaybackGoal(sub.Goal) &&
                state.Observation is not null &&
                SubgoalVerifier.TryVerifyMediaPlayback(state.Observation, sub, EntityInputs(ctx), out var mediaEvidence))
            {
                Log(state, $"Verified media playback directly from live observation: {mediaEvidence}");
                if (await CompleteSubgoalAsync(ctx, mediaEvidence)) continue;
                return;
            }

            // Page-content reading subgoal (summarize / list / read / identify / tell): when
            // browser DOM access is active, read the live open page via web.read and answer
            // strictly from that text instead of looping in AX or calling offline web.answer.
            if (state.WebDomAvailable == true &&
                state.Observation is not null &&
                IsPageContentReadingSubgoal(sub.Goal))
            {
                var readOutcome = await TryHandlePageContentSubgoalAsync(ctx, sub);
                if (readOutcome == SubgoalRecipeResult.Finished) return;
                if (readOutcome == SubgoalRecipeResult.Advanced) continue;
            }

            // Site search subgoal after a site is open: find the page's one search box and submit the
            // user's own words in it (0 model calls), then prove it from the results URL/title.
            if (state.WebDomAvailable == true && state.Observation is not null && sub.Index > 0 &&
                SearchSubgoalQuery(sub, state.Observation.Observation) is { } searchQuery)
            {
                if (TryVerifySiteSearch(state, sub, searchQuery, out var searchEvidence))
                {
                    // Single-page apps often update URL/title before replacing the previous page's
                    // links in the DOM. When another subgoal follows, wait briefly for actual result
                    // links matching the query to render so the next subgoal never clicks stale links.
                    if (sub.Index + 1 < state.Subgoals.Count &&
                        !HasRenderedResultForQuery(state.Observation.Observation, searchQuery))
                    {
                        for (var poll = 0; poll < 4; poll++)
                        {
                            await _options.Delay(TimeSpan.FromMilliseconds(650), ct);
                            await ObserveAsync(ctx);
                            if (state.Observation is not null &&
                                HasRenderedResultForQuery(state.Observation.Observation, searchQuery))
                                break;
                        }
                    }

                    Log(state, $"Verified site search from the results page (no model call): {searchEvidence}");
                    if (await CompleteSubgoalAsync(ctx, searchEvidence)) continue;
                    return;
                }

                if (ctx.GroundedSearchAttempts.Add(sub.Index) &&
                    TryBuildGroundedSiteSearch(state.Observation, searchQuery, out var searchAction))
                {
                    Log(state, $"Grounded site search (no model call, step {state.Step}): '{searchQuery}'");
                    state.LastProposed = searchAction;
                    var searchIntent = new TaskIntent
                    {
                        Application = app.Name, Goal = sub.Goal, Action = sub.Action,
                        Inputs = sub.Inputs, Constraints = sub.Constraints, Steps = ctx.Intent.Steps
                    };
                    if (await ProcessActionAsync(ctx, searchAction, sub.Goal ?? string.Empty, searchIntent)) return;
                    continue;
                }
            }

            // A compound request never matches the whole-request capability router, so route
            // each subgoal by itself (including single-step plans whose wording was normalized,
            // unless the exact same goal was already routed by /agent). Page-opening steps keep
            // the deterministic in-app URL path below, because a recipe would open the default
            // browser and lose the in-app evidence.
            var alreadyRoutedWholeRequest = state.Subgoals.Count == 1 &&
                ctx.Request.RecipeRouted &&
                string.Equals(sub.Goal.Trim(), ctx.Request.Goal.Trim(), StringComparison.OrdinalIgnoreCase);
            if (_subgoalCapabilities is not null &&
                !alreadyRoutedWholeRequest &&
                !NavigationEvidence.IsPageOpenGoal(sub.Goal) &&
                !IsInAppContinuationSubgoal(state, sub) &&
                ctx.CapabilityAttempts.Add(sub.Index))
            {
                var recipeResult = await TrySubgoalCapabilityAsync(ctx, sub);
                if (recipeResult == SubgoalRecipeResult.Finished) return;
                if (recipeResult == SubgoalRecipeResult.Advanced) continue;
            }

            var stepIntent = new TaskIntent
            {
                Application = app.Name,
                Goal = sub.Goal,
                Action = sub.Action,
                Inputs = sub.Inputs,
                Constraints = sub.Constraints,
                Steps = ctx.Intent.Steps
            };
            var explicitlyAskedNewTab = Regex.IsMatch(sub.Goal ?? string.Empty, @"\b(?:new|another|separate)(?:\s+browser)?\s+tab\b", RegexOptions.IgnoreCase);
            var navigationUrl = GetExplicitUrlNavigationTarget(stepIntent, sub.Goal ?? string.Empty);

            // Check whether the active tab is ALREADY on the requested bare site BEFORE calling
            // ResolveOfficialUrlAsync, so we never navigate away or hit search when already there.
            if (navigationUrl is null &&
                IsBrowserApplicationName(app.Name) &&
                TryExtractBareWebsiteName(sub.Goal, out var bareSiteName))
            {
                if (!explicitlyAskedNewTab && !ctx.IsMultiDestinationWebPlan &&
                    IsAlreadyOnNamedSite(state.Observation!.Observation, bareSiteName, out var namedSiteEvidence))
                {
                    Log(state, $"Active tab already matches requested site '{bareSiteName}' ({namedSiteEvidence}); continuing on the same tab.");
                    if (await CompleteSubgoalAsync(ctx, namedSiteEvidence)) continue;
                    return;
                }

                if (_webSearch is not null)
                {
                    if (!ctx.ResolvedSiteUrls.TryGetValue(bareSiteName, out var resolvedUrl))
                    {
                        resolvedUrl = await _webSearch.ResolveOfficialUrlAsync(bareSiteName, ct);
                        // Cache both positive and negative (null) results so we don't re-query.
                        ctx.ResolvedSiteUrls[bareSiteName] = resolvedUrl;
                        if (!string.IsNullOrWhiteSpace(resolvedUrl))
                            Log(state, $"Resolved website '{bareSiteName}' via headless search -> {resolvedUrl}");
                        else
                            Log(state, $"Headless search found no confident homepage URL for '{bareSiteName}'; continuing without guessing.");
                    }
                    if (!string.IsNullOrWhiteSpace(resolvedUrl))
                        navigationUrl = resolvedUrl;
                }
            }

            // Same-website check: if the active tab is already on the target host (and the user
            // didn't explicitly ask for a new tab or a different path), stay on this tab and
            // continue to the next subgoal immediately (0 LLM calls).
            if (navigationUrl is not null && !explicitlyAskedNewTab && !ctx.IsMultiDestinationWebPlan &&
                IsAlreadyOnTargetWebsite(state.Observation!.Observation, navigationUrl, out var currentSiteEvidence))
            {
                Log(state, $"Active tab is already on target website ({currentSiteEvidence}); continuing on the same tab.");
                if (await CompleteSubgoalAsync(ctx, currentSiteEvidence)) continue;
                return;
            }

            // If the browser extension/CDP bridge is online and we need a different website (even if
            // the current tab is a blank brave://newtab where web.inspect cannot inject JS), reuse an
            // existing tab for that host via web.status + web.switch_tab or open via web.navigate (0 LLM calls).
            if (navigationUrl is not null &&
                !state.LedgerFor(sub.Index).Any(r =>
                    r.Type.Equals("web.navigate", StringComparison.OrdinalIgnoreCase) ||
                    r.Type.Equals("web.switch_tab", StringComparison.OrdinalIgnoreCase)))
            {
                string? statusPayload = null;
                var canUseWebBridge = state.WebDomAvailable == true;
                if (!canUseWebBridge && IsBrowserApplicationName(ctx.App.Name))
                {
                    try
                    {
                        var probe = await SendAsync(ctx.Request.DeviceId, "web.status", new Dictionary<string, string>(), ct);
                        if (probe.Success && !string.IsNullOrWhiteSpace(probe.Message))
                        {
                            using var pdoc = JsonDocument.Parse(probe.Message);
                            if (pdoc.RootElement.ValueKind == JsonValueKind.Object &&
                                pdoc.RootElement.TryGetProperty("available", out var av) &&
                                av.ValueKind == JsonValueKind.True)
                            {
                                canUseWebBridge = true;
                                statusPayload = probe.Message;
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { }
                }

                if (canUseWebBridge)
                {
                    var switchedExistingTab = false;
                    if (!explicitlyAskedNewTab && !ctx.IsMultiDestinationWebPlan)
                    {
                        try
                        {
                            if (statusPayload is null)
                            {
                                var statusRes = await SendAsync(ctx.Request.DeviceId, "web.status", new Dictionary<string, string>(), ct);
                                if (statusRes.Success) statusPayload = statusRes.Message;
                            }
                            if (!string.IsNullOrWhiteSpace(statusPayload) &&
                                TryFindMatchingOpenTab(statusPayload, navigationUrl, out var matchedTabId, out var matchedTabUrl))
                            {
                                var switchArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                                {
                                    ["id"] = matchedTabId,
                                    ["url"] = navigationUrl
                                };
                                var switchRes = await SendAsync(ctx.Request.DeviceId, "web.switch_tab", switchArgs, ct);
                                state.Ledger.Add(new ActionRecord
                                {
                                    Step = state.Step,
                                    SubgoalIndex = sub.Index,
                                    Type = "web.switch_tab",
                                    Signature = $"web.switch_tab:{navigationUrl}",
                                    TargetKey = "dom:tab:" + matchedTabId,
                                    Description = $"web.switch_tab '{matchedTabUrl}' (id={matchedTabId})",
                                    Risk = ActionRisk.Navigation,
                                    Outcome = switchRes.Success ? ActionOutcome.Succeeded : ActionOutcome.Failed,
                                    Failure = switchRes.Success ? FailureReason.None : FailureReason.DeviceError,
                                    Result = switchRes.Message ?? string.Empty,
                                    AtUtc = _options.UtcNow(),
                                    GenerationBefore = state.ObservationGeneration,
                                    GenerationAfter = state.ObservationGeneration
                                });
                                Log(state, $"Grounded web.switch_tab (no model call, step {state.Step}): reused tab {matchedTabId} ({matchedTabUrl}) -> {switchRes.Success}");
                                if (switchRes.Success)
                                {
                                    switchedExistingTab = true;
                                    state.WebDomAvailable = true; // bridge confirmed online; keep DOM inspect enabled across transient load errors
                                    await WaitForStableObservationAsync(ctx, expectedUrl: navigationUrl);
                                    if (IsUrlNavigationVerified(state.Observation!.Observation, navigationUrl, sub.NavigationBaseline, out var switchEvidence) ||
                                        IsAlreadyOnTargetWebsite(state.Observation!.Observation, navigationUrl, out switchEvidence))
                                    {
                                        if (await CompleteSubgoalAsync(ctx, switchEvidence)) continue;
                                        return;
                                    }
                                }
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Log(state, $"web.status tab check failed ({ex.Message}); falling back to web.navigate.");
                        }
                    }

                    if (!switchedExistingTab)
                    {
                        var navArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["url"] = navigationUrl,
                            ["newTab"] = "true"
                        };
                        var navResult = await SendAsync(ctx.Request.DeviceId, "web.navigate", navArgs, ct);
                        state.Ledger.Add(new ActionRecord
                        {
                            Step = state.Step,
                            SubgoalIndex = sub.Index,
                            Type = "web.navigate",
                            DispatchedType = "web.navigate",
                            DispatchedArguments = new Dictionary<string, string>(navArgs, StringComparer.OrdinalIgnoreCase),
                            Signature = $"web.navigate:{navigationUrl}",
                            TargetKey = "dom:url",
                            Description = $"web.navigate '{navigationUrl}' (newTab=true)",
                            Risk = ActionRisk.Navigation,
                            Outcome = navResult.Success ? ActionOutcome.Succeeded : ActionOutcome.Failed,
                            Failure = navResult.Success ? FailureReason.None : FailureReason.DeviceError,
                            Result = navResult.Message ?? string.Empty,
                            AtUtc = _options.UtcNow(),
                            GenerationBefore = state.ObservationGeneration,
                            GenerationAfter = state.ObservationGeneration
                        });
                        Log(state, $"Grounded web.navigate (no model call, step {state.Step}): {navigationUrl} -> {navResult.Success}");
                        if (navResult.Success)
                        {
                            state.WebDomAvailable = true; // bridge confirmed online; keep DOM inspect enabled across transient load errors
                            await WaitForStableObservationAsync(ctx, expectedUrl: navigationUrl);
                            if (IsUrlNavigationVerified(state.Observation!.Observation, navigationUrl, sub.NavigationBaseline, out var navEvidence) ||
                                IsAlreadyOnTargetWebsite(state.Observation!.Observation, navigationUrl, out navEvidence))
                            {
                                if (await CompleteSubgoalAsync(ctx, navEvidence)) continue;
                                return;
                            }
                        }
                    }
                }
            }

            var useDedicatedWebsiteTab = ctx.IsMultiDestinationWebPlan && navigationUrl is not null;
            var navigationGoal = useDedicatedWebsiteTab
                ? (sub.Goal ?? string.Empty) + " Open this destination in its own new browser tab and keep all previously opened website tabs open."
                : sub.Goal ?? string.Empty;
            stepIntent.Goal = navigationGoal;
            var successful = state.SuccessfulActions();

            // Once the requested URL was typed and Enter succeeded, never plan again while the
            // page loads and never re-submit: re-observe and verify.
            if (navigationUrl is not null && HasSubmittedNavigationUrl(successful, navigationUrl))
            {
                if (IsUrlNavigationVerified(state.Observation!.Observation, navigationUrl, sub.NavigationBaseline, out var evidence))
                {
                    if (await CompleteSubgoalAsync(ctx, evidence)) continue;
                    return;
                }

                if (sub.VerificationObservations >= 3)
                {
                    sub.Status = SubgoalStatus.Unconfirmed;
                    throw Terminate(state, TerminationReason.OutcomeUnconfirmed,
                        $"The requested URL '{navigationUrl}' was entered and submitted once, but Nova could not verify the destination from the accessibility tree. " +
                        "Stopped without opening another tab or repeating the submission.");
                }

                sub.VerificationObservations++;
                Log(state, $"URL submitted; waiting for stable observation ({sub.VerificationObservations}/3) without a model call.");
                await WaitForStableObservationAsync(ctx, expectedUrl: navigationUrl);
                continue;
            }

            // Deterministic grounded actions for explicit URL goals (no model call needed).
            var requiredNewTabCount = useDedicatedWebsiteTab
                ? sub.Index + 1
                : state.Subgoals.Take(sub.Index + 1).Count(s => Regex.IsMatch(s.Goal ?? string.Empty, @"\b(?:new|another|separate)(?:\s+browser)?\s+tab\b", RegexOptions.IgnoreCase));
            var grounded = navigationUrl is null
                ? null
                : TryBuildGroundedUrlNavigationAction(state.Observation!.Observation, navigationGoal, navigationUrl, successful, requiredNewTabCount);

            List<NovaAgentAction> plannedBatch;
            if (grounded is not null)
            {
                plannedBatch = new List<NovaAgentAction> { grounded };
                Log(state, $"Grounded URL-navigation action (no model call, step {state.Step}): {grounded.Type}");
            }
            else
            {
                // Bounded mid-subgoal visual guidance: if the planner is stuck (2+ recoveries in
                // this subgoal after taking actions), capture one short 4s 4-frame storyboard so
                // the vision model can see what changed over time and guide the next action.
                if (sub.RecoveryCount >= 2 &&
                    state.LedgerFor(sub.Index).Any() &&
                    ctx.VisualGuidanceAttempts.Add(sub.Index))
                {
                    await TryInjectVisualGuidanceAsync(ctx, sub);
                }

                state.MoveTo(AgentPhase.Planning);
                var inputs = EntityInputs(ctx);
                var uiHints = await LoadUiHintsAsync(ctx);
                var built = PlannerPrompt.Build(state, _options, ctx.Request.Goal, ctx.CapabilityContext, inputs, uiHints);
                Log(state, $"Planner prompt: {built.TotalChars} chars (budget {_options.MaxPromptChars}); {built.View.Elements.Count}/{built.View.Total} elements shown.");
                var response = await _model.GetResponseAsync(built.System, built.Message, string.Empty, ct);
                Log(state, $"Model decision (step {state.Step}): {TextNormalizer.Compact(response, 400)}");

                if (!PlannerResponseParser.TryParseBatch(response, _options.MaxBatchActions, out plannedBatch, out var parseError))
                {
                    if (++state.ConsecutiveInvalidReplies > _options.MaxConsecutiveInvalidReplies)
                    {
                        throw Terminate(state, TerminationReason.PlannerOutputInvalid,
                            $"The model returned {state.ConsecutiveInvalidReplies} unusable replies in a row (last: {parseError}). No further action was attempted.");
                    }
                    state.Feedback = $"Your previous reply was invalid ({parseError}) and nothing was executed. Reply with exactly one JSON object.";
                    RecordRecovery(ctx, "invalid planner reply: " + parseError);
                    continue;
                }

                state.ConsecutiveInvalidReplies = 0;
            }

            // Snapshot identities for queued batch refs before executing step 0 so any follow-up
            // batch step can verify its target element has not shifted in the refreshed tree.
            var batchRefIdentities = CaptureBatchRefIdentities(plannedBatch, state.Observation!);
            var startSubgoalIndex = state.ActiveIndex;

            for (var batchIdx = 0; batchIdx < plannedBatch.Count; batchIdx++)
            {
                var action = plannedBatch[batchIdx];
                if (batchIdx > 0)
                {
                    if (!CanContinueBatchStep(action, batchIdx, startSubgoalIndex, state, batchRefIdentities, out var stopReason))
                    {
                        Log(state, $"Stopped batch after {batchIdx} step(s) ({stopReason}); re-planning from fresh observation.");
                        break;
                    }
                    if (++state.Step > ctx.MaxSteps)
                    {
                        throw Terminate(state, TerminationReason.StepLimitReached,
                            $"Reached the {ctx.MaxSteps}-step limit before every subgoal was verified. " + Diagnose(state));
                    }
                    Log(state, $"Executing queued batch step {batchIdx + 1}/{plannedBatch.Count} (step {state.Step}): {action.Type}");
                }

                state.LastProposed = action;
                if (await ProcessActionAsync(ctx, action, navigationGoal, stepIntent)) return;
            }
        }
    }

    private enum SubgoalRecipeResult
    {
        /// <summary>No recipe covered this subgoal; continue with the accessibility planner.</summary>
        NotUsed,
        /// <summary>The recipe completed this subgoal and the next one is now active.</summary>
        Advanced,
        /// <summary>The recipe completed the last subgoal; the run is done.</summary>
        Finished
    }

    /// <summary>
    /// True when a later subgoal is continuing work inside the already-open app or website
    /// (for example "search for X", "play the first result", or "summarize the first paragraph"
    /// after opening a site). Such steps must run against the live app/page rather than being
    /// hijacked by an external web.search or web.answer recipe.
    /// </summary>
    internal static bool IsInAppContinuationSubgoal(AgentExecutionState state, SubgoalState sub)
    {
        if (sub.Index <= 0) return false;
        var goal = (sub.Goal ?? string.Empty).Trim();
        if (goal.Length == 0) return false;
        if (Regex.IsMatch(goal, @"\b(?:search\s+the\s+web|google\s+for|web\s+search)\b", RegexOptions.IgnoreCase))
            return false;
        // Global Mac workspace questions ("list currently open apps", "what apps are open", "what I am doing")
        // belong to the workspace.summary capability, not the currently focused app's UI tree.
        if (Regex.IsMatch(goal,
            @"\b(?:(?:currently\s+)?(?:open|running)\s+apps?|apps?\s+(?:i\s+)?(?:currently\s+)?have\s+open|" +
            @"open\s+browser\s+tabs?|all\s+(?:my\s+)?open\s+tabs?|what\s+i\s+am\s+doing|my\s+(?:workspace|computer|pc|mac)\s+summary)\b",
            RegexOptions.IgnoreCase))
            return false;

        if (Regex.IsMatch(goal,
            @"^(?:search|find|look\s+for|filter|play|pause|select|choose|type|enter|fill|submit|scroll|" +
            @"summarize|summarise|list|read|tell|extract|describe|explain|identify|get|show|check|report|" +
            @"what\s+is|what\s+are|open\s+(?:the\s+)?(?:first|second|third|top|next))\b",
            RegexOptions.IgnoreCase))
            return true;

        // When actively working inside a live browser page (Web DOM online), in-page navigation
        // clicks/tabs/repos/comments/problems belong to the live DOM planner, not external recipes.
        if (state.WebDomAvailable == true)
        {
            return Regex.IsMatch(goal,
                @"^(?:click|press|tap|sort|go\s+to|navigate(?:\s+to)?|" +
                @"open\s+(?:the\s+)?(?:latest|newest|cheapest|comments?|discussion|thread|problem|repo|repository|video|post|article|section|category|tab|link|result|item|channel|profile)\b|" +
                @"open\s+(?:the\s+)?\S+/\S+)",
                RegexOptions.IgnoreCase);
        }

        return false;
    }

    internal static bool IsPageContentReadingSubgoal(string? goal)
    {
        var text = (goal ?? string.Empty).Trim();
        if (text.Length == 0) return false;
        if (NavigationEvidence.IsPageOpenGoal(text) || SubgoalVerifier.IsMediaPlaybackGoal(text))
            return false;
        // If the subgoal starts with an interactive action (sort/filter/click/open/select/search),
        // let the planner perform the interaction first instead of reading the pre-action page.
        if (Regex.IsMatch(text, @"^\s*(?:sort|filter|click|press|open|go\s+to|navigate|select|choose|search)\b", RegexOptions.IgnoreCase))
            return false;

        return Regex.IsMatch(text,
            @"\b(?:summarize|summarise|list\s+(?:the\s+)?(?:top|first|latest|main)?|read\b|tell\s+(?:me|us|the|what|how|which|who|when|where|why)\b|extract|describe|explain|identify\s+(?:the\s+)?(?:first|top|latest|main)?|what\s+is|what\s+are|report\s+(?:the\s+)?)\b|" +
            @"^\s*(?:find|get|show|check)\s+(?:the\s+)?(?:first|top|latest|main|current|headline|post|story|article|paragraph|summary|weather|temperature|price|title|cheapest|lowest|highest|count|number|answer)\b",
            RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Reads the live open page via <c>web.read</c> and asks the model to answer strictly from
    /// that page text. If the model determines the target content is not on the current page yet
    /// (<c>needsNavigation: true</c>), returns <see cref="SubgoalRecipeResult.NotUsed"/> so the
    /// planner can navigate/search/click first, and re-runs once the observation fingerprint changes.
    /// </summary>
    private static readonly Regex SearchSubgoal = new(
        @"^\s*(?:please\s+)?(?:search(?:\s+for)?|look\s+up)\s+(?<q>.+?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The query of a "search for X" subgoal, copied verbatim from the user's own words. A trailing
    /// "on/in &lt;site&gt;" is dropped only when it names the page that is already open, so a query
    /// like "notes on calculus" is never cut.
    /// </summary>
    internal static string? ExtractSiteSearchQuery(string? goal, string? currentPageUrl)
    {
        if (string.IsNullOrWhiteSpace(goal)) return null;
        var match = SearchSubgoal.Match(goal);
        if (!match.Success) return null;

        var query = match.Groups["q"].Value.Trim().Trim('"', '\'');
        var suffix = Regex.Match(query, @"^(?<q>.+?)\s+(?:on|in|at)\s+(?<site>this\s+(?:site|page|website)|the\s+(?:site|page|website)|[a-z0-9.-]+)\s*$", RegexOptions.IgnoreCase);
        if (suffix.Success)
        {
            var site = suffix.Groups["site"].Value;
            var generic = Regex.IsMatch(site, @"^(?:this|the)\s", RegexOptions.IgnoreCase);
            if (generic || HostMatchesSiteName(currentPageUrl, site))
                query = suffix.Groups["q"].Value.Trim();
        }

        return query.Length >= 2 ? query : null;
    }

    private static string? SearchSubgoalQuery(SubgoalState sub, AccessibilityObservation observation)
    {
        var typed = sub.Inputs.Values
            .Where(v => v.ValueKind == JsonValueKind.String)
            .Select(v => (v.GetString() ?? string.Empty).Trim())
            .FirstOrDefault(v => v.Length >= 2 && !TryNormalizeHttpUrl(v, out _) &&
                                 (sub.Goal ?? string.Empty).Contains(v, StringComparison.OrdinalIgnoreCase));

        var parsed = ExtractSiteSearchQuery(sub.Goal, LoadedPageUrl(observation));
        if (parsed is null) return null;
        return typed is not null && parsed.Contains(typed, StringComparison.OrdinalIgnoreCase) ? typed : parsed;
    }

    /// <summary>Exactly one search-like text input on the live page, or no grounded action.</summary>
    internal static bool TryBuildGroundedSiteSearch(ObservationIndex obs, string query, out NovaAgentAction action)
    {
        action = new NovaAgentAction();
        var candidates = new List<int>();
        for (var i = 0; i < obs.Elements.Count; i++)
        {
            var e = obs.Elements[i];
            if (!e.Enabled || string.Equals(e.SubRole, "dom:url", StringComparison.OrdinalIgnoreCase)) continue;
            if (!e.SubRole.StartsWith(WebDomAdapter.DomSubRolePrefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!AccessibilityMatcher.IsTextEntryRole(e.Role)) continue;

            var labelled = e.Role.Equals("AXSearchField", StringComparison.OrdinalIgnoreCase) ||
                           e.Title.Contains("search", StringComparison.OrdinalIgnoreCase) ||
                           e.Description.Contains("search", StringComparison.OrdinalIgnoreCase);
            if (labelled) candidates.Add(i);
        }

        if (candidates.Count > 1)
            candidates = candidates.Where(i => obs.Elements[i].Role.Equals("AXSearchField", StringComparison.OrdinalIgnoreCase)).ToList();
        if (candidates.Count != 1) return false;

        action = new NovaAgentAction
        {
            Type = "computer.edit_accessibility_value",
            Message = "grounded site search",
            Arguments = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
            {
                ["ref"] = JsonSerializer.SerializeToElement(candidates[0]),
                ["text"] = JsonSerializer.SerializeToElement(query),
                ["mode"] = JsonSerializer.SerializeToElement("replace")
            }
        };
        return true;
    }

    /// <summary>
    /// A submitted search is proven by the page itself: at least one action ran in this subgoal
    /// (whether grounded web.type submit=true, manual type + Enter, or clicking a search/suggestion
    /// button), the URL or title changed since the subgoal began, and every word of the query now
    /// appears in the results URL or title.
    /// </summary>
    internal static bool TryVerifySiteSearch(AgentExecutionState state, SubgoalState sub, string query, out string evidence)
    {
        evidence = string.Empty;
        var acted = state.LedgerFor(sub.Index).Any(r =>
            r.Outcome == ActionOutcome.Succeeded &&
            (r.DispatchedType.Equals("web.type", StringComparison.OrdinalIgnoreCase) ||
             r.DispatchedType.Equals("web.click", StringComparison.OrdinalIgnoreCase) ||
             r.Type.Equals("computer.press_key", StringComparison.OrdinalIgnoreCase) ||
             r.Type.Equals("computer.type", StringComparison.OrdinalIgnoreCase) ||
             r.Type.Equals("computer.find_and_press", StringComparison.OrdinalIgnoreCase) ||
             r.Type.Equals("computer.edit_accessibility_value", StringComparison.OrdinalIgnoreCase) ||
             r.Type.Equals("computer.set_accessibility_value", StringComparison.OrdinalIgnoreCase)));
        if (!acted || state.Observation is null) return false;

        var observation = state.Observation.Observation;
        var snapshot = NavigationEvidence.Capture(observation);
        if (NavigationEvidence.IsBrowserErrorTitle(snapshot.Title)) return false;

        var url = LoadedPageUrl(observation);
        var baseline = sub.NavigationBaseline;
        var changed = !string.Equals(url, baseline?.WebAreaUrl ?? string.Empty, StringComparison.Ordinal) ||
                      !string.Equals(snapshot.Title, baseline?.Title ?? string.Empty, StringComparison.Ordinal);
        if (!changed) return false;

        var page = TextNormalizer.Fold(Uri.UnescapeDataString(url.Replace('+', ' ')) + " " + snapshot.Title);
        var tokens = Regex.Matches(TextNormalizer.Fold(query), @"[\p{L}\p{N}]{2,}").Select(m => m.Value).Distinct().ToList();
        if (tokens.Count == 0 || !tokens.All(t => page.Contains(t, StringComparison.Ordinal))) return false;

        evidence = $"Search for '{TextNormalizer.Compact(query, 60)}' was submitted and the page now shows its results ({TextNormalizer.Compact(url, 80)}).";
        return true;
    }

    private static readonly HashSet<string> SearchResultStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "song", "video", "music", "audio", "official", "full", "the", "for", "and", "with", "from", "how", "what", "best"
    };

    /// <summary>
    /// True when at least one non-input DOM element (e.g., result link/button/heading) on the live
    /// page already mentions a distinctive token from <paramref name="query"/>. Prevents SPAs from
    /// handing stale pre-search DOM links to the next subgoal.
    /// </summary>
    internal static bool HasRenderedResultForQuery(AccessibilityObservation observation, string query)
    {
        var allTokens = Regex.Matches(TextNormalizer.Fold(query), @"[\p{L}\p{N}]{2,}")
            .Select(m => m.Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (allTokens.Count == 0) return true;

        var distinctive = allTokens.Where(t => !SearchResultStopWords.Contains(t)).ToList();
        var required = distinctive.Count > 0 ? distinctive : allTokens;

        foreach (var e in observation.Elements)
        {
            if (e.Role.Equals("AXWindow", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(e.SubRole, "dom:url", StringComparison.OrdinalIgnoreCase)) continue;
            if (AccessibilityMatcher.IsTextEntryRole(e.Role)) continue;
            if (e.Role.Equals("AXButton", StringComparison.OrdinalIgnoreCase) &&
                e.Title.Equals("Search", StringComparison.OrdinalIgnoreCase)) continue;

            var text = TextNormalizer.Fold($"{e.Title} {e.Description}");
            if (string.IsNullOrWhiteSpace(text)) continue;

            // Ignore echoing the exact raw search box query chip unless it's a real link.
            if (e.Role.Equals("AXLink", StringComparison.OrdinalIgnoreCase) &&
                required.Any(t => text.Contains(t, StringComparison.Ordinal)))
                return true;
        }

        return false;
    }

    private async Task<SubgoalRecipeResult> TryHandlePageContentSubgoalAsync(RunContext ctx, SubgoalState sub)
    {
        var state = ctx.State;
        var obs = state.Observation!;
        var fingerprint = obs.Fingerprint ?? string.Empty;

        // Do not re-read the exact same unchanged page repeatedly for the same subgoal.
        if (ctx.LastWebReadFingerprints.TryGetValue(sub.Index, out var previousFp) &&
            string.Equals(previousFp, fingerprint, StringComparison.Ordinal))
            return SubgoalRecipeResult.NotUsed;

        ctx.LastWebReadFingerprints[sub.Index] = fingerprint;

        var readRes = await SendAsync(
            ctx.Request.DeviceId,
            "web.read",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["maxChars"] = "8000" },
            ctx.Ct);

        state.Ledger.Add(new ActionRecord
        {
            Step = state.Step,
            SubgoalIndex = sub.Index,
            Type = "web.read",
            DispatchedType = "web.read",
            DispatchedArguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["maxChars"] = "8000" },
            Signature = $"web.read:{sub.Index}:{fingerprint}",
            TargetKey = "dom:page",
            Description = "web.read active page",
            Risk = ActionRisk.Navigation,
            Outcome = readRes.Success ? ActionOutcome.Succeeded : ActionOutcome.Failed,
            Failure = readRes.Success ? FailureReason.None : FailureReason.DeviceError,
            Result = TextNormalizer.Compact(readRes.Message, 240),
            AtUtc = _options.UtcNow(),
            GenerationBefore = state.ObservationGeneration,
            GenerationAfter = state.ObservationGeneration
        });

        if (!readRes.Success || string.IsNullOrWhiteSpace(readRes.Message))
            return SubgoalRecipeResult.NotUsed;

        string pageTitle, pageUrl, pageText;
        try
        {
            using var doc = JsonDocument.Parse(readRes.Message);
            var root = doc.RootElement;
            if (!root.TryGetProperty("success", out var ok) || ok.ValueKind != JsonValueKind.True)
                return SubgoalRecipeResult.NotUsed;

            pageTitle = GetString(root, "title");
            pageUrl = GetString(root, "url");
            pageText = GetString(root, "text");
        }
        catch (JsonException)
        {
            return SubgoalRecipeResult.NotUsed;
        }

        if (string.IsNullOrWhiteSpace(pageText))
            return SubgoalRecipeResult.NotUsed;

        const string system =
            "You are Nova's grounded page reader. Answer the user's subgoal using ONLY the provided live web page title, URL, and text.\n" +
            "- Never invent facts and never use outside knowledge that is not present in the provided page text.\n" +
            "- If the requested article, section, post, location, or information is NOT present on this page yet (for example, the browser is still on a homepage or needs a search/click first), return ONLY JSON: {\"needsNavigation\":true,\"reason\":\"<brief reason>\"}\n" +
            "- Otherwise, return ONLY JSON: {\"needsNavigation\":false,\"answer\":\"<concise plain-text answer grounded in the page text>\"}\n" +
            "- Plain text only inside answer (no Markdown **, ##, or LaTeX). Return exactly one JSON object.";

        var userMsg =
            $"Overall request: {ctx.Request.Goal}\n" +
            $"Current subgoal: {sub.Goal}\n" +
            $"Page title: {pageTitle}\n" +
            $"Page URL: {pageUrl}\n\n" +
            $"Page text:\n{pageText}";

        string reply;
        try
        {
            reply = await _model.GetResponseAsync(system, userMsg, null, ctx.Ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log(state, $"Grounded page reader model call failed: {ex.Message}");
            return SubgoalRecipeResult.NotUsed;
        }

        try
        {
            using var parsed = ParseLenient(reply);
            var root = parsed.RootElement;
            var needsNav = root.TryGetProperty("needsNavigation", out var nn) && nn.ValueKind == JsonValueKind.True;
            if (needsNav)
            {
                var reason = GetString(root, "reason");
                Log(state, $"Live page '{pageTitle}' does not have the requested content yet ({reason}); handing off to planner.");
                state.Feedback =
                    $"Read the live page '{TextNormalizer.Compact(pageTitle, 80)}' ({pageUrl}), but the requested content is not there yet" +
                    (string.IsNullOrWhiteSpace(reason) ? "." : $" ({reason}).") +
                    " Navigate, search, or click the relevant link first.";
                return SubgoalRecipeResult.NotUsed;
            }

            var answer = Nova.Server.Execution.Recipes.ReasonMechanism.CleanPlainText(GetString(root, "answer"));
            if (string.IsNullOrWhiteSpace(answer))
                return SubgoalRecipeResult.NotUsed;

            ctx.FinalAnswer = answer;
            var evidence = $"Read from live page ({pageUrl}): {answer}";
            Log(state, $"Answered subgoal {sub.Index + 1}/{state.Subgoals.Count} from live page '{pageTitle}' via web.read.");
            return await CompleteSubgoalAsync(ctx, evidence)
                ? SubgoalRecipeResult.Advanced
                : SubgoalRecipeResult.Finished;
        }
        catch (JsonException)
        {
            return SubgoalRecipeResult.NotUsed;
        }
    }

    /// <summary>
    /// Handles an explicit <c>agent.read_page</c> action proposed by the planner: reads the active
    /// web page via <c>web.read</c>, extracts strictly grounded facts answering <paramref name="question"/>,
    /// and completes the subgoal when the page directly answers it (or places the extracted facts
    /// into Feedback so the planner can decide its next step).
    /// </summary>
    private async Task<bool> HandlePlannerReadPageAsync(RunContext ctx, SubgoalState sub, string question)
    {
        var state = ctx.State;
        var readRes = await SendAsync(
            ctx.Request.DeviceId,
            "web.read",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["maxChars"] = "8000" },
            ctx.Ct);

        state.Ledger.Add(new ActionRecord
        {
            Step = state.Step,
            SubgoalIndex = sub.Index,
            Type = "web.read",
            DispatchedType = "web.read",
            DispatchedArguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["maxChars"] = "8000" },
            Signature = $"web.read:{sub.Index}:{state.Step}",
            TargetKey = "dom:page",
            Description = "web.read active page",
            Risk = ActionRisk.Navigation,
            Outcome = readRes.Success ? ActionOutcome.Succeeded : ActionOutcome.Failed,
            Failure = readRes.Success ? FailureReason.None : FailureReason.DeviceError,
            Result = TextNormalizer.Compact(readRes.Message, 240),
            AtUtc = _options.UtcNow(),
            GenerationBefore = state.ObservationGeneration,
            GenerationAfter = state.ObservationGeneration
        });

        if (!readRes.Success || string.IsNullOrWhiteSpace(readRes.Message))
        {
            state.Feedback = "Could not read page text (browser DOM unavailable). Continue using visible elements.";
            RecordRecovery(ctx, "web.read failed");
            return false;
        }

        string title = string.Empty, url = string.Empty, pageText = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(readRes.Message);
            var root = doc.RootElement;
            if (root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True)
            {
                title = GetString(root, "title");
                url = GetString(root, "url");
                pageText = GetString(root, "text");
            }
        }
        catch (JsonException) { }

        if (string.IsNullOrWhiteSpace(pageText))
        {
            state.Feedback = "The page returned no readable text yet. Wait or navigate to the target page first.";
            RecordRecovery(ctx, "web.read returned empty text");
            return false;
        }

        const string system =
            "You are Nova's grounded page reader. Answer the question strictly from the provided live web page text.\n" +
            "- Never invent facts, prices, numbers, or claims not present in the page text.\n" +
            "- If the page does not contain the requested information yet (e.g. wrong page or still needs clicking/filtering), return answered: false and state what is currently on the page.\n" +
            "- Return ONLY JSON: {\"answered\":true|false,\"answer\":\"<concise plain-text answer or summary>\"}.";
        var prompt = $"User goal: {ctx.Request.Goal}\nQuestion: {question}\nPage title: {title}\nPage URL: {url}\n\nPage text:\n{TextNormalizer.Compact(pageText, 6500)}";

        try
        {
            var reply = await _model.GetResponseAsync(system, prompt, string.Empty, ctx.Ct);
            using var doc = ParseLenient(reply);
            var root = doc.RootElement;
            var answered = root.TryGetProperty("answered", out var a) && a.ValueKind == JsonValueKind.True;
            var answer = Nova.Server.Execution.Recipes.ReasonMechanism.CleanPlainText(GetString(root, "answer"));

            if (answered && !string.IsNullOrWhiteSpace(answer))
            {
                ctx.FinalAnswer = answer;
                var ev = $"Read live page '{TextNormalizer.Compact(title, 60)}' ({TextNormalizer.Compact(url, 70)}): {answer}";
                return !await CompleteSubgoalAsync(ctx, ev);
            }

            state.Feedback = string.IsNullOrWhiteSpace(answer)
                ? "The current page does not contain the requested answer yet. Navigate to the right item or filter first."
                : $"Page read ({TextNormalizer.Compact(title, 40)}): {TextNormalizer.Compact(answer, 240)}";
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            state.Feedback = $"Page text read failed ({TextNormalizer.Compact(ex.Message, 80)}). Continue using listed elements.";
            return false;
        }
    }

    /// <summary>
    /// Tries the declared-capability engine for one subgoal's exact wording. It never forces a
    /// partial match: a recipe must cover the whole subgoal, and a page-opening recipe must
    /// leave a real title/URL change behind before it counts.
    /// </summary>
    private async Task<SubgoalRecipeResult> TrySubgoalCapabilityAsync(RunContext ctx, SubgoalState sub)
    {
        var state = ctx.State;
        state.MoveTo(AgentPhase.Planning);

        CapabilityOutcome outcome;
        try
        {
            outcome = await _subgoalCapabilities!.RunAsync(
                sub.Goal, ctx.Request.DeviceId, ctx.Request.Confirm, ctx.Ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log(state, $"Subgoal recipe routing for '{sub.Goal}' failed: {ex.Message}. Falling back to live accessibility.");
            return SubgoalRecipeResult.NotUsed;
        }

        if (!outcome.Matched) return SubgoalRecipeResult.NotUsed;

        if (outcome.Status == "NeedsConfirmation")
            throw Terminate(state, TerminationReason.NeedsConfirmation, outcome.Message);

        if (!outcome.Ok)
        {
            Log(state, $"Subgoal recipe '{outcome.RecipeId}' matched but did not complete: {outcome.Message}");
            state.Feedback =
                $"A recipe for this step matched but did not complete ({TextNormalizer.Compact(outcome.Message, 120)}). " +
                "Some of its steps may already have run; do not repeat them. Inspect the live UI and continue.";
            return SubgoalRecipeResult.NotUsed;
        }

        var evidence = $"Recipe '{outcome.RecipeId}' completed: {outcome.Message}";
        await ObserveAsync(ctx);

        if (NavigationEvidence.IsPageOpenGoal(sub.Goal))
        {
            var fresh = NavigationEvidence.Capture(state.Observation!);
            if (!NavigationEvidence.TryProve(sub.NavigationBaseline, fresh, sub.Goal, out var proof))
            {
                Log(state, $"Recipe '{outcome.RecipeId}' ran but no title/URL change proves the page opened; continuing with live discovery.");
                state.Feedback =
                    "The recipe ran but the destination page did not visibly load (no changed title or URL). " +
                    "Typing in the address bar is not proof: load the page, then cite the changed title or URL.";
                return SubgoalRecipeResult.NotUsed;
            }

            evidence += " " + proof;
        }

        var isAnswerRecipe =
            outcome.RecipeId is not null &&
            (outcome.RecipeId.StartsWith("reason.", StringComparison.OrdinalIgnoreCase) ||
             outcome.RecipeId.StartsWith("math.", StringComparison.OrdinalIgnoreCase) ||
             outcome.RecipeId.Equals("web.answer", StringComparison.OrdinalIgnoreCase) ||
             outcome.RecipeId.Equals("workspace.summary", StringComparison.OrdinalIgnoreCase));
        if (isAnswerRecipe && !string.IsNullOrWhiteSpace(outcome.Message))
            ctx.FinalAnswer = outcome.Message.Trim();

        Log(state, $"Subgoal {sub.Index + 1}/{state.Subgoals.Count} handled by recipe '{outcome.RecipeId}'.");
        return await CompleteSubgoalAsync(ctx, evidence)
            ? SubgoalRecipeResult.Advanced
            : SubgoalRecipeResult.Finished;
    }

    /// <summary>Handles one proposed action. Returns true when the whole run is complete.</summary>
    private async Task<bool> ProcessActionAsync(RunContext ctx, NovaAgentAction action, string navigationGoal, TaskIntent stepIntent)
    {
        var state = ctx.State;
        var sub = state.Active;
        var obs = state.Observation!;

        // Resolve a planner element id into a real selector taken from the observation.
        var refError = TryExpandRef(action, obs);
        if (refError is not null)
        {
            AddBlocked(state, action, FailureReason.SelectorNotGrounded, refError);
            var escalateRef = NoteBlockedProposal(ctx, action, refError + " Choose an id from \"elements\".");
            RecordRecovery(ctx, refError);
            GuardRepeatedBlockedProposal(ctx, action);
            await ObserveAsync(ctx, forceEscalate: escalateRef || obs.Truncated);
            return false;
        }

        var focusFeedback = NormalizeFocusedTextEntryAction(action, obs.Observation, stepIntent, navigationGoal, state.SuccessfulActions());
        if (focusFeedback is not null) state.Feedback = focusFeedback;
        NormalizeSelectorAgainstObservation(action, obs);

        var type = action.Type ?? string.Empty;

        if (type.Equals("agent.confirmation_required", StringComparison.OrdinalIgnoreCase))
        {
            var question = string.IsNullOrWhiteSpace(action.Message)
                ? "the target is ambiguous or the step is risky."
                : action.Message;

            // A question about a later subgoal silently abandons the one in progress: the live
            // run asked how to open Calculator while "type Done in TextEdit" was still active.
            // Correct it once; only a repeated off-task question ends the run.
            if (IsOffTaskConfirmation(state, question))
            {
                RecordRecovery(ctx, "confirmation asked about a later subgoal");

                if (++state.OffTaskConfirmations > 1)
                {
                    throw Terminate(state, TerminationReason.NeedsClarification,
                        "The user must decide before Nova continues: " + question);
                }

                Log(state, $"Asked about a later step while '{sub.Goal}' is active; ignored.");
                state.Feedback =
                    $"That question is about a later step, not the active subgoal \"{sub.Goal}\". " +
                    $"Do not ask the user about steps that have not started. Finish \"{sub.Goal}\" now with one action.";
                return false;
            }

            // "Only a blocked button for Papa Ji is listed. No other selectable contact appears."
            // was false: the contact pane had several usable buttons. Asking on a false premise
            // stops a run that could continue, so the observation gets the last word once.
            var contradiction = ObservationContradiction(state, question);
            if (contradiction is not null)
            {
                RecordRecovery(ctx, "confirmation contradicted the observation");

                if (++state.FalsePremiseConfirmations > 1)
                {
                    throw Terminate(state, TerminationReason.NeedsClarification,
                        "The user must decide before Nova continues: " + question);
                }

                Log(state, "Confirmation claimed nothing usable is listed; the observation disagrees.");
                state.Feedback = contradiction;
                return false;
            }

            throw Terminate(state, TerminationReason.NeedsClarification,
                "The user must decide before Nova continues: " + question);
        }

        if (type.Equals("agent.read_page", StringComparison.OrdinalIgnoreCase))
        {
            var question = action.Arguments.TryGetValue("question", out var q) && q.ValueKind == JsonValueKind.String
                ? q.GetString() ?? sub.Goal
                : sub.Goal;
            return await HandlePlannerReadPageAsync(ctx, sub, question);
        }

        if (type.Equals("agent.refresh_accessibility", StringComparison.OrdinalIgnoreCase))
        {
            if (++state.ConsecutiveRefreshes > 2)
            {
                state.Feedback = "Refreshing did not reveal anything new. Choose a listed element or return agent.confirmation_required.";
                RecordRecovery(ctx, "repeated refresh without progress");
            }
            await ObserveAsync(ctx, forceEscalate: true);
            return false;
        }

        if (type.Equals("agent.subtask_done", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("agent.done", StringComparison.OrdinalIgnoreCase))
        {
            if (type.Equals("agent.done", StringComparison.OrdinalIgnoreCase) && sub.Index + 1 < state.Subgoals.Count)
                Log(state, "Planner declared the whole task done while subgoals remain; verifying only the active subgoal.");
            return await VerifyClaimAsync(ctx, action);
        }

        // computer.type sends keystrokes to whatever holds focus. When the tree lists text fields
        // but none is focused the text is silently lost (live: 16 characters "succeeded", nothing
        // appeared, and the planner then flailed with edits and Enter).
        var focusProblem = TextEntryFocusProblem(action, obs.Observation);
        if (focusProblem is not null)
        {
            AddBlocked(state, action, FailureReason.FocusLost, focusProblem);
            NoteBlockedProposal(ctx, action, focusProblem);
            RecordRecovery(ctx, focusProblem);
            GuardRepeatedBlockedProposal(ctx, action);
            await ObserveAsync(ctx, forceEscalate: obs.Truncated);
            return false;
        }

        var validation = ActionValidator.Validate(action, ctx.App.Name);
        if (validation.Kind == ValidationKind.NeedsConfirmation)
            throw Terminate(state, TerminationReason.NeedsConfirmation, "User confirmation is required before continuing: " + validation.Message);
        if (validation.Kind == ValidationKind.Invalid)
        {
            AddBlocked(state, action, FailureReason.InvalidAction, validation.Message);
            NoteBlockedProposal(ctx, action, validation.Message);
            RecordRecovery(ctx, validation.Message);
            GuardRepeatedBlockedProposal(ctx, action);
            return false;
        }

        state.MoveTo(AgentPhase.Gating);
        var entityInputs = EntityInputs(ctx);
        var decision = _gate.Evaluate(state, action, entityInputs);

        switch (decision.Kind)
        {
            case GateKind.Execute:
                await ExecuteActionAsync(ctx, action, decision);
                return false;

            case GateKind.NeedsClarification:
                AddBlocked(state, action, FailureReason.SelectorAmbiguous, decision.Message, decision);
                throw Terminate(state, TerminationReason.NeedsClarification,
                    decision.Message + " Candidates: " + string.Join("; ", decision.Candidates), decision.Candidates);

            case GateKind.NotGrounded:
                AddBlocked(state, action, decision.Candidates.Count > 0 ? FailureReason.SelectorAmbiguous : FailureReason.SelectorNotGrounded, decision.Message, decision);
                var escalateNotGrounded = NoteBlockedProposal(ctx, action, decision.Message);
                RecordRecovery(ctx, decision.Message);
                GuardRepeatedBlockedProposal(ctx, action);
                // The tree may simply be stale or truncated: refresh, escalating the inspection budget if it was cut off.
                await ObserveAsync(ctx, forceEscalate: escalateNotGrounded || obs.Truncated);
                return false;

            default:
            {
                var reason = decision.Kind switch
                {
                    GateKind.BlockedFailedRepeat => FailureReason.RepeatedFailure,
                    GateKind.BlockedNonIdempotentRepeat => FailureReason.NonIdempotentRepeat,
                    GateKind.BlockedNoProgress => FailureReason.NoProgress,
                    _ => FailureReason.RepeatedSuccess
                };
                AddBlocked(state, action, reason, decision.Message, decision);
                var escalateBlocked = NoteBlockedProposal(ctx, action, decision.Message);
                Log(state, $"Blocked {decision.Kind}: {decision.Signature}. Not sent; observing fresh state instead.");
                RecordRecovery(ctx, decision.Message);
                GuardRepeatedBlockedProposal(ctx, action);

                // Never execute again and never re-ask on the same stale picture. Re-observe so the
                // planner (or the verifier) can see whether the goal already advanced. A delayed UI
                // transition gets a short wait; no action is re-sent.
                if (decision.Kind == GateKind.BlockedNonIdempotentRepeat || decision.Kind == GateKind.BlockedDuplicateSuccess)
                    await _options.Delay(_options.VerificationDelay, ctx.Ct);
                await ObserveAsync(ctx, forceEscalate: escalateBlocked);
                return false;
            }
        }
    }

    // ------------------------------------------------------------------
    // Acting
    // ------------------------------------------------------------------

    private async Task ExecuteActionAsync(RunContext ctx, NovaAgentAction action, GateDecision decision)
    {
        var state = ctx.State;
        var sub = state.Active;
        var obs = state.Observation!;
        state.MoveTo(AgentPhase.Acting);

        // A different, executable action resets the "same blocked proposal" streak.
        state.LastBlockedSignature = string.Empty;
        state.ConsecutiveBlockedProposals = 0;

        var description = ActionCanonicalizer.Describe(action, obs, decision.TargetIndex);
        var record = new ActionRecord
        {
            Step = state.Step,
            SubgoalIndex = sub.Index,
            Type = action.Type,
            Signature = decision.Signature,
            TargetKey = decision.TargetKey,
            Description = description,
            Risk = decision.Risk,
            AtUtc = _options.UtcNow(),
            GenerationBefore = state.ObservationGeneration,
            PreFingerprint = obs.Fingerprint,
            TargetFingerprint = decision.TargetFingerprint,
            Action = CloneAction(action),
            Attempt = decision.Attempt
        };

        NovaCommand command;
        var targetElement = decision.TargetIndex >= 0 && decision.TargetIndex < obs.Elements.Count
            ? obs.Elements[decision.TargetIndex]
            : null;
        if (state.WebDomAvailable == true &&
            WebDomAdapter.TryBuildWebCommand(action, targetElement, sub.Goal, out var webCommand))
        {
            command = webCommand;
        }
        else
        {
            command = ToCommand(action, ctx.App.Name, ctx.State.CurrentInspectMaxDepth);
            // Generic clear-before-type: if typing into a non-empty single-line text/search field
            // and the user did not ask to append, select-all + delete first so old text is replaced.
            if (command.Type.Equals("computer.type", StringComparison.OrdinalIgnoreCase) &&
                WebDomAdapter.ShouldReplaceField(sub.Goal))
            {
                var focused = obs.Elements.FirstOrDefault(e => e.Focused);
                if (focused is not null &&
                    !string.IsNullOrWhiteSpace(focused.Value) &&
                    (focused.Role.Equals("AXTextField", StringComparison.OrdinalIgnoreCase) ||
                     focused.Role.Equals("AXSearchField", StringComparison.OrdinalIgnoreCase) ||
                     focused.Role.Equals("AXComboBox", StringComparison.OrdinalIgnoreCase)))
                {
                    command.Arguments["replace"] = "true";
                }
            }
        }

        // Keyboard/mouse actions go to whatever is focused: make sure that is the target app.
        if (!command.Type.StartsWith("web.", StringComparison.OrdinalIgnoreCase) &&
            NeedsForeground(action.Type) &&
            !await EnsureForegroundAsync(ctx))
        {
            record.Outcome = ActionOutcome.Failed;
            record.Failure = FailureReason.FocusLost;
            record.Result = $"'{ctx.App.Name}' was not the foreground application; the action was not sent.";
            state.Ledger.Add(record);
            state.LastExecuted = record;
            state.Feedback = record.Result;
            RecordRecovery(ctx, record.Result);
            await ObserveAsync(ctx);
            return;
        }

        state.PreActionObservation = obs;
        NovaCommandResult result;
        try
        {
            result = await SendAsync(ctx.Request.DeviceId, command.Type, command.Arguments, ctx.Ct);
        }
        catch (TimeoutException ex)
        {
            result = new NovaCommandResult { Success = false, Message = ex.Message };
        }

        var classified = DeviceResultClassifier.Classify(command.Type, result);
        record.DispatchedType = command.Type;
        record.DispatchedArguments = new Dictionary<string, string>(command.Arguments, StringComparer.OrdinalIgnoreCase);
        record.Outcome = classified.Outcome;
        record.Failure = classified.Failure;
        record.EffectUnknown = classified.EffectUnknown;
        record.Result = result.Message ?? string.Empty;
        state.Ledger.Add(record);
        state.LastExecuted = record;

        if (record.Outcome == ActionOutcome.Succeeded && targetElement is not null)
            await RecordUiHintAsync(ctx, obs.Observation, targetElement);
        Log(state, $"{command.Type}: outcome={record.Outcome}; failure={record.Failure}; result={TextNormalizer.Compact(record.Result, 160)}");

        if (record.Outcome == ActionOutcome.Failed)
        {
            state.Feedback = $"{description} FAILED ({record.Failure}): {TextNormalizer.Compact(record.Result, 100)}. " +
                             "It is blocked and will not be re-sent unchanged. Pick a different listed element or method.";
            Log(state, "Action failed. Refreshing this application's accessibility tree for recovery.");
        }
        else
        {
            state.Feedback = record.Risk == ActionRisk.NonIdempotent
                ? $"{description} was sent ONCE. The command succeeding does not prove the outcome and it must never be repeated. Look for new elements and report subtask_done with their ids."
                : string.Empty;
            state.ConsecutiveRefreshes = 0;
        }

        if (_options.PostActionDelay > TimeSpan.Zero || _options.StableWaitTimeout > TimeSpan.Zero)
            await WaitForStableObservationAsync(ctx);
        else
            await ObserveAsync(ctx);

        // After submitting a site search (even inside a combined "play <song>" subgoal), wait
        // briefly for SPA result links matching the query to render before the planner acts again,
        // so stale miniplayer or pre-search buttons are not clicked instead of the new results.
        if (record.Outcome == ActionOutcome.Succeeded &&
            command.Type.Equals("web.type", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(command.Arguments.GetValueOrDefault("submit"), "true", StringComparison.OrdinalIgnoreCase) &&
            state.Observation is not null)
        {
            var submittedQuery = command.Arguments.GetValueOrDefault("value") ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(submittedQuery) &&
                SubgoalVerifier.IsSearchResultsUrl(LoadedPageUrl(state.Observation.Observation)))
            {
                for (var poll = 0; poll < 4 && !HasRenderedResultForQuery(state.Observation.Observation, submittedQuery); poll++)
                {
                    await _options.Delay(TimeSpan.FromMilliseconds(650), ctx.Ct);
                    await ObserveAsync(ctx);
                }

                if (SubgoalVerifier.IsMediaPlaybackGoal(sub.Goal) && string.IsNullOrWhiteSpace(state.Feedback))
                {
                    state.Feedback =
                        $"Search results for '{TextNormalizer.Compact(submittedQuery, 50)}' are loaded. " +
                        "Click a matching result link (AXLink) to open and play it — do NOT click a miniplayer Play button on the search page.";
                }
            }
        }

        // After clicking a video/media link during a playback subgoal, give the player a short
        // buffer window (<= 2.1s) to start unmuted playback so the planner does not click a second
        // video before mediaPlaying flips true.
        if (record.Outcome == ActionOutcome.Succeeded &&
            command.Type.Equals("web.click", StringComparison.OrdinalIgnoreCase) &&
            SubgoalVerifier.IsMediaPlaybackGoal(sub.Goal) &&
            state.Observation is not null &&
            !SubgoalVerifier.IsSearchResultsUrl(LoadedPageUrl(state.Observation.Observation)) &&
            !SubgoalVerifier.TryVerifyMediaPlayback(state.Observation, sub, EntityInputs(ctx), out _))
        {
            var hasVideoPlayer = state.Observation.Elements.Any(e =>
                e.Description.Contains("video player", StringComparison.OrdinalIgnoreCase));
            if (hasVideoPlayer)
            {
                for (var poll = 0; poll < 3; poll++)
                {
                    await _options.Delay(TimeSpan.FromMilliseconds(700), ctx.Ct);
                    await ObserveAsync(ctx);
                    if (state.Observation is not null &&
                        SubgoalVerifier.TryVerifyMediaPlayback(state.Observation, sub, EntityInputs(ctx), out _))
                        break;
                }
            }
        }

        record.PostFingerprint = state.Observation!.Fingerprint;
        record.GenerationAfter = state.ObservationGeneration;

        if (record.Outcome == ActionOutcome.Failed)
            RecordRecovery(ctx, $"{description} failed: {record.Failure}");
    }

    private static bool NeedsForeground(string? type) =>
        type is not null && (type.Equals("computer.type", StringComparison.OrdinalIgnoreCase) ||
                             type.Equals("computer.press_key", StringComparison.OrdinalIgnoreCase) ||
                             type.Equals("computer.scroll", StringComparison.OrdinalIgnoreCase));

    private async Task<bool> EnsureForegroundAsync(RunContext ctx)
    {
        var device = ctx.Request.DeviceId;
        var name = CleanApplicationName(ctx.App.Name);
        var fg = await SendAsync(device, "computer.get_foreground_app", new Dictionary<string, string>(), ctx.Ct);
        if (fg.Success && MatchesApplication(fg.Message, name)) return true;

        Log(ctx.State, $"Focus check: foreground is '{fg.Message}', expected '{name}'. Re-activating before sending input.");
        await SendAsync(device, "computer.activate_app", new Dictionary<string, string> { ["app"] = name }, ctx.Ct);
        fg = await SendAsync(device, "computer.get_foreground_app", new Dictionary<string, string>(), ctx.Ct);
        return fg.Success && MatchesApplication(fg.Message, name);
    }

    // ------------------------------------------------------------------
    // Verification
    // ------------------------------------------------------------------

    /// <summary>The planner claims the subgoal is finished. Nothing is believed until a fresh observation shows it.</summary>
    private async Task<bool> VerifyClaimAsync(RunContext ctx, NovaAgentAction claimAction)
    {
        var state = ctx.State;
        var sub = state.Active;
        state.MoveTo(AgentPhase.Verifying);

        var obs = state.Observation!;
        var claim = new EvidenceClaim { Message = claimAction.Message ?? string.Empty, EvidenceIdentities = ParseEvidence(claimAction, obs) };
        var inputs = EntityInputs(ctx);

        var verdict = SubgoalVerifier.Verify(state, sub, state.Observation!, claim, inputs);
        var executed = state.LedgerFor(sub.Index).Any(r => r.Outcome == ActionOutcome.Succeeded);

        // Delayed UI transitions: observe again (read-only) instead of acting again.
        while (!verdict.Verified && verdict.MayImproveByWaiting && executed &&
               sub.VerificationObservations < _options.MaxVerificationObservations)
        {
            sub.VerificationObservations++;
            Log(state, $"Not yet proven ({verdict.Reason}) - observing again ({sub.VerificationObservations}/{_options.MaxVerificationObservations}) without re-sending any action.");
            await _options.Delay(_options.VerificationDelay, ctx.Ct);
            await ObserveAsync(ctx);
            verdict = SubgoalVerifier.Verify(state, sub, state.Observation!, claim, inputs);
        }

        if (verdict.Verified)
        {
            if (await CompleteSubgoalAsync(ctx, verdict.Evidence)) return false;
            return true;
        }

        // Visual verification fallback: only when AX/DOM could not confirm after a real action
        // already executed (never bypasses explicit URL page-open proof, max 1 attempt per subgoal).
        // Internal clips/storyboards/screenshots are strictly short (<= 10s) and deleted immediately.
        string? visualGuidance = null;
        if (executed &&
            !NavigationEvidence.IsPageOpenGoal(sub.Goal) &&
            ctx.VisualVerifyAttempts.Add(sub.Index))
        {
            var (visualVerdict, guidance, stillLoading) = await TryVisualVerificationAsync(ctx, sub, inputs);
            if (visualVerdict is { Verified: true })
            {
                Log(state, $"Visual verification confirmed subgoal {sub.Index + 1}: {visualVerdict.Evidence}");
                if (await CompleteSubgoalAsync(ctx, visualVerdict.Evidence)) return false;
                return true;
            }
            visualGuidance = guidance;
            if (stillLoading)
            {
                Log(state, "Visual timeline saw page/UI still loading; refreshing observation before next planner decision.");
                await ObserveAsync(ctx);
            }
        }

        sub.UnprovenClaims++;
        state.Feedback = string.IsNullOrWhiteSpace(visualGuidance)
            ? $"Completion NOT proven: {verdict.Reason} Cite ids of listed elements that show the outcome, or continue working."
            : $"{visualGuidance} Completion NOT proven: {verdict.Reason}";
        Log(state, state.Feedback);

        var sideEffects = state.LedgerFor(sub.Index).Any(r => r.Risk == ActionRisk.NonIdempotent && r.Outcome == ActionOutcome.Succeeded);
        if (sideEffects && sub.UnprovenClaims >= 2)
        {
            sub.Status = SubgoalStatus.Unconfirmed;
            var sent = state.LedgerFor(sub.Index).Last(r => r.Risk == ActionRisk.NonIdempotent && r.Outcome == ActionOutcome.Succeeded);
            throw Terminate(state, TerminationReason.OutcomeUnconfirmed,
                $"'{sent.Description}' was sent once (step {sent.Step}) and the device reported success, but the UI never showed its outcome: {verdict.Reason} " +
                "Nova did not repeat it. Check the application directly.");
        }

        RecordRecovery(ctx, "unproven completion claim: " + verdict.Reason);
        return false;
    }

    private sealed record StoryboardCapture(
        string StoryboardPath,
        bool Moving,
        double MaxDeltaPercent,
        double DurationSeconds,
        int FramesChecked,
        string TimestampsText);

    private sealed record StoryboardAnalysis(
        bool Verified,
        string State,
        string Observed,
        string NextAction);

    /// <summary>
    /// Privacy-preserving visual verification &amp; next-action feedback fallback used only when AX/DOM
    /// could not verify a subgoal after an action already ran:
    /// 1. Captures a short (4s, hard-capped 3..10s) ephemeral 4-frame timestamped storyboard
    ///    (MacAgent deletes the temp .mov immediately; Nova deletes the storyboard JPEG in finally)
    ///    and asks the vision model both whether the subgoal completed AND what next action to take
    ///    (e.g., wait for loading spinner, click Play on paused player, dismiss popup).
    /// 2. If vision analysis is unavailable on a motion task, still honors local 0-token motion proof.
    /// 3. Falls back cleanly to mac.verify_video_motion / mac.screenshot if storyboard is unavailable.
    /// </summary>
    private async Task<(VerificationResult? Verdict, string? Guidance, bool StillLoading)> TryVisualVerificationAsync(
        RunContext ctx,
        SubgoalState sub,
        IReadOnlyList<string> inputs)
    {
        var state = ctx.State;
        var ct = ctx.Ct;

        var isPlaybackOnSearchPage =
            SubgoalVerifier.IsMediaPlaybackGoal(sub.Goal) &&
            state.Observation is not null &&
            SubgoalVerifier.IsSearchResultsUrl(LoadedPageUrl(state.Observation.Observation));

        // 1. Preferred path: 4-frame timestamped storyboard over a 6s clip (hard-capped <= 10s).
        var storyboard = await TryCaptureStoryboardAsync(ctx, durationSeconds: 6, ct);
        if (storyboard is not null)
        {
            try
            {
                var analysis = await TryAnalyzeStoryboardAsync(ctx, sub, inputs, storyboard, ct);
                if (analysis is not null)
                {
                    if (analysis.Verified && !string.IsNullOrWhiteSpace(analysis.Observed) && !isPlaybackOnSearchPage)
                    {
                        if (!NeedsMotionVerification(sub.Goal) || MatchesLiveObservationInputs(state, inputs))
                        {
                            return (
                                VerificationResult.Ok(
                                    $"Verified visually across {storyboard.FramesChecked}-frame {storyboard.DurationSeconds:0.#}s storyboard ({storyboard.TimestampsText}): {TextNormalizer.Compact(analysis.Observed, 140)}"),
                                null,
                                false);
                        }
                    }

                    var guidance = FormatStoryboardGuidance(storyboard, analysis);
                    var stillLoading = string.Equals(analysis.State, "loading", StringComparison.OrdinalIgnoreCase);
                    return (null, guidance, stillLoading);
                }

                // Vision model unavailable (e.g., text-only provider without VisionModel):
                // for playback/motion goals, still honor the local 0-token AVFoundation motion check.
                if (NeedsMotionVerification(sub.Goal) &&
                    !isPlaybackOnSearchPage &&
                    storyboard.Moving &&
                    MatchesLiveObservationInputs(state, inputs))
                {
                    return (
                        VerificationResult.Ok(
                            $"Verified visually via ephemeral {storyboard.DurationSeconds:0.#}s local video motion check ({storyboard.MaxDeltaPercent:0.##}% frame change; temp clip deleted)."),
                        null,
                        false);
                }

                return (null, null, false);
            }
            finally
            {
                // Privacy rule: delete internal verification storyboard immediately after checking.
                try { if (File.Exists(storyboard.StoryboardPath)) File.Delete(storyboard.StoryboardPath); } catch { }
            }
        }

        // 2. Fallback path when device does not support mac.capture_storyboard:
        //    local motion check for media/motion goals, or ephemeral screenshot for static UI goals.
        if (NeedsMotionVerification(sub.Goal))
        {
            if (isPlaybackOnSearchPage) return (null, null, false);
            var motionRes = await SendAsync(
                ctx.Request.DeviceId,
                "mac.verify_video_motion",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["duration"] = "4" },
                ct);

            if (motionRes.Success && !string.IsNullOrWhiteSpace(motionRes.Message))
            {
                try
                {
                    using var doc = JsonDocument.Parse(motionRes.Message);
                    var root = doc.RootElement;
                    var ok = root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
                    var moving = root.TryGetProperty("moving", out var m) && m.ValueKind == JsonValueKind.True;
                    var pct = root.TryGetProperty("maxDeltaPercent", out var p) && p.TryGetDouble(out var dv) ? dv : 0;
                    var dur = root.TryGetProperty("durationSeconds", out var d) && d.TryGetDouble(out var sec) ? sec : 4;

                    if (ok && moving && MatchesLiveObservationInputs(state, inputs))
                    {
                        return (
                            VerificationResult.Ok(
                                $"Verified visually via ephemeral {dur:0.#}s local video motion check ({pct:0.##}% frame change; temp clip deleted)."),
                            null,
                            false);
                    }
                }
                catch (JsonException) { }
            }
            return (null, null, false);
        }

        // 3. Ephemeral screenshot visual verification (gracefully skipped if device or model doesn't support vision).
        var shot = await SendAsync(ctx.Request.DeviceId, "mac.screenshot", new Dictionary<string, string>(), ct);
        if (!shot.Success || string.IsNullOrWhiteSpace(shot.Message)) return (null, null, false);

        var prefix = "Screenshot captured:";
        var path = shot.Message.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? shot.Message[prefix.Length..].Trim()
            : shot.Message.Trim();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return (null, null, false);

        try
        {
            const string system =
                "You are Nova's strict visual verifier. Look ONLY at the provided screenshot and decide if the subgoal is visibly complete.\n" +
                "- Never guess or assume. If unsure or if the target state is not clearly visible, return verified: false.\n" +
                "- Return ONLY JSON: {\"verified\":true|false,\"state\":\"completed|loading|paused|error|unchanged|wrong_page\",\"observed\":\"<one short factual sentence>\",\"next_action\":\"<short concrete next step or none>\"}.";
            var msg = $"Subgoal: {sub.Goal}\nApp: {ctx.App.Name}\nExpected values: {string.Join(", ", inputs)}";
            var reply = await _model.GetResponseAsync(system, msg, path, ct);
            using var doc = ParseLenient(reply);
            var root = doc.RootElement;
            var verified = root.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True;
            var observed = GetString(root, "observed");
            var nextAction = GetString(root, "next_action");
            var visualState = GetString(root, "state");
            if (verified && !string.IsNullOrWhiteSpace(observed))
            {
                return (
                    VerificationResult.Ok($"Verified visually from ephemeral screenshot: {TextNormalizer.Compact(observed, 140)}"),
                    null,
                    false);
            }
            if (!string.IsNullOrWhiteSpace(observed))
            {
                var nextHint = string.IsNullOrWhiteSpace(nextAction) || nextAction.Equals("none", StringComparison.OrdinalIgnoreCase)
                    ? string.Empty
                    : $" Suggested next action: {TextNormalizer.Compact(nextAction, 100)}.";
                return (
                    null,
                    $"Visual check saw: {TextNormalizer.Compact(observed, 140)}.{nextHint}",
                    string.Equals(visualState, "loading", StringComparison.OrdinalIgnoreCase));
            }
            return (null, null, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log(state, $"Screenshot verification unavailable ({TextNormalizer.Compact(ex.Message, 90)}); keeping AX/DOM verdict.");
            return (null, null, false);
        }
        finally
        {
            // Privacy rule: delete internal verification screenshots immediately after checking.
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    /// <summary>
    /// Mid-subgoal visual guidance when the planner is stuck (2+ recoveries). Captures one short
    /// 4s 4-frame storyboard, asks the vision model what is visibly happening over time and what
    /// action to take next, deletes the storyboard immediately, and adds the insight to Feedback.
    /// </summary>
    private async Task TryInjectVisualGuidanceAsync(RunContext ctx, SubgoalState sub)
    {
        if (ctx.State.VisionModelUnavailable) return;

        var storyboard = await TryCaptureStoryboardAsync(ctx, durationSeconds: 6, ctx.Ct);
        if (storyboard is null) return;

        try
        {
            var inputs = EntityInputs(ctx);
            var analysis = await TryAnalyzeStoryboardAsync(ctx, sub, inputs, storyboard, ctx.Ct);
            if (analysis is null || string.IsNullOrWhiteSpace(analysis.Observed)) return;

            var guidance = FormatStoryboardGuidance(storyboard, analysis);
            Log(ctx.State, $"Visual timeline guidance (subgoal {sub.Index + 1}): {guidance}");
            // Prepend so the visual observation and suggested next action are never truncated behind older failure boilerplate.
            ctx.State.Feedback = string.IsNullOrWhiteSpace(ctx.State.Feedback)
                ? guidance
                : $"{guidance} Prior issue: {TextNormalizer.Compact(ctx.State.Feedback, 120)}";

            if (string.Equals(analysis.State, "loading", StringComparison.OrdinalIgnoreCase))
                await ObserveAsync(ctx);
        }
        finally
        {
            // Privacy rule: ephemeral storyboard is always deleted immediately.
            try { if (File.Exists(storyboard.StoryboardPath)) File.Delete(storyboard.StoryboardPath); } catch { }
        }
    }

    private async Task<StoryboardCapture?> TryCaptureStoryboardAsync(
        RunContext ctx,
        int durationSeconds,
        CancellationToken ct)
    {
        var res = await SendAsync(
            ctx.Request.DeviceId,
            "mac.capture_storyboard",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["duration"] = Math.Clamp(durationSeconds, 3, 10).ToString()
            },
            ct);

        if (!res.Success || string.IsNullOrWhiteSpace(res.Message)) return null;

        try
        {
            using var doc = JsonDocument.Parse(res.Message);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("success", out var ok) || ok.ValueKind != JsonValueKind.True) return null;

            var path = root.TryGetProperty("storyboardPath", out var sp) && sp.ValueKind == JsonValueKind.String
                ? sp.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

            var moving = root.TryGetProperty("moving", out var mv) && mv.ValueKind == JsonValueKind.True;
            var pct = root.TryGetProperty("maxDeltaPercent", out var p) && p.TryGetDouble(out var dv) ? dv : 0;
            var dur = root.TryGetProperty("durationSeconds", out var d) && d.TryGetDouble(out var sec) ? sec : durationSeconds;
            var frames = root.TryGetProperty("framesChecked", out var f) && f.TryGetInt32(out var fc) ? fc : 4;

            var tsList = new List<string>();
            if (root.TryGetProperty("frameTimestamps", out var ts) && ts.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in ts.EnumerateArray())
                    if (item.TryGetDouble(out var tv)) tsList.Add($"{tv:0.#}s");
            }
            var tsText = tsList.Count > 0 ? string.Join(" -> ", tsList) : $"0s -> {dur:0.#}s";

            return new StoryboardCapture(path, moving, pct, dur, frames, tsText);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<StoryboardAnalysis?> TryAnalyzeStoryboardAsync(
        RunContext ctx,
        SubgoalState sub,
        IReadOnlyList<string> inputs,
        StoryboardCapture capture,
        CancellationToken ct)
    {
        try
        {
            const string system =
                "You are Nova's strict visual verifier and next-action advisor. You are given a 2x2 timestamped storyboard " +
                "(Frames 1 to 4 in chronological order) from a short screen recording.\n" +
                "- Compare Frames 1 -> 2 -> 3 -> 4 carefully to judge what changed over time (e.g., loading spinner, video time advancing vs stuck at 0:00, popup blocking the page, or target state clearly complete).\n" +
                "- Never guess or assume. If the page is still loading, paused, or the goal is not clearly complete, set verified: false and give ONE concrete next_action.\n" +
                "- Return ONLY JSON: {\"verified\":true|false,\"state\":\"completed|loading|paused|error|unchanged|wrong_page\",\"observed\":\"<one short factual sentence describing Frames 1->4>\",\"next_action\":\"<short concrete next step or none>\"}.";

            var recent = string.Join("; ",
                ctx.State.LedgerFor(sub.Index).TakeLast(3).Select(r => $"{r.Description} -> {r.Outcome}"));
            var msg =
                $"Subgoal: {sub.Goal}\n" +
                $"App: {ctx.App.Name}\n" +
                $"Expected values: {(inputs.Count == 0 ? "(none)" : string.Join(", ", inputs))}\n" +
                $"Clip: {capture.DurationSeconds:0.#}s, {capture.FramesChecked} frames ({capture.TimestampsText}), local frame motion: {capture.MaxDeltaPercent:0.##}% (moving={capture.Moving})\n" +
                $"Recent actions: {(string.IsNullOrWhiteSpace(recent) ? "(none)" : recent)}";

            var reply = await _model.GetResponseAsync(system, msg, capture.StoryboardPath, ct);
            using var doc = ParseLenient(reply);
            var root = doc.RootElement;
            var verified = root.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True;
            var visualState = GetString(root, "state");
            var observed = GetString(root, "observed");
            var nextAction = GetString(root, "next_action");
            if (string.IsNullOrWhiteSpace(observed)) return null;
            return new StoryboardAnalysis(verified, visualState, observed, nextAction);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var msg = ex.Message ?? string.Empty;
            if (msg.Contains("404", StringComparison.Ordinal) ||
                msg.Contains("NotFound", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("decommissioned", StringComparison.OrdinalIgnoreCase))
            {
                ctx.State.VisionModelUnavailable = true;
            }
            Log(ctx.State, $"Storyboard vision analysis unavailable ({TextNormalizer.Compact(msg, 90)}); continuing with AX/DOM/local signals.");
            return null;
        }
    }

    private static string FormatStoryboardGuidance(StoryboardCapture capture, StoryboardAnalysis analysis)
    {
        var stateTag = string.IsNullOrWhiteSpace(analysis.State) ? string.Empty : $" [{analysis.State}]";
        var obs = TextNormalizer.Compact(analysis.Observed, 130).TrimEnd('.');
        var next = string.IsNullOrWhiteSpace(analysis.NextAction) ||
                   analysis.NextAction.Equals("none", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : $" Next: {TextNormalizer.Compact(analysis.NextAction, 90).TrimEnd('.')}.";
        return $"Visual ({capture.DurationSeconds:0.#}s, {capture.FramesChecked} frames){stateTag}: {obs}.{next}";
    }

    private static bool MatchesLiveObservationInputs(AgentExecutionState state, IReadOnlyList<string> inputs)
    {
        if (inputs.Count == 0) return true;
        var obsText = state.Observation is null
            ? string.Empty
            : TextNormalizer.Fold(string.Join(" ",
                state.Observation.Elements.Take(10).Select(e => $"{e.Title} {e.Value} {e.Description}")));

        return inputs.Any(inp =>
        {
            var folded = TextNormalizer.Fold(inp);
            return folded.Length >= 2 && obsText.Contains(folded, StringComparison.Ordinal);
        });
    }

    internal static bool NeedsMotionVerification(string? goal) =>
        !string.IsNullOrWhiteSpace(goal) &&
        (SubgoalVerifier.IsMediaPlaybackGoal(goal) ||
         Regex.IsMatch(goal, @"\b(?:video|playback|playing|stream|animation|match|game)\b", RegexOptions.IgnoreCase));

    private static List<string> ParseEvidence(NovaAgentAction action, ObservationIndex obs)
    {
        var identities = new List<string>();
        void AddId(JsonElement e)
        {
            int id;
            if (e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out id) ||
                e.ValueKind == JsonValueKind.String && int.TryParse(e.GetString(), out id))
            {
                if (id >= 0 && id < obs.Elements.Count) identities.Add(obs.Identity[id]);
            }
        }

        if (action.Arguments.TryGetValue("evidence", out var evidence))
        {
            if (evidence.ValueKind == JsonValueKind.Array) foreach (var item in evidence.EnumerateArray()) AddId(item);
            else AddId(evidence);
        }
        if (action.Arguments.TryGetValue("ref", out var single)) AddId(single);
        return identities;
    }

    // ------------------------------------------------------------------
    // Observation
    // ------------------------------------------------------------------

    private (string Label, int Depth, int MaxElements) InspectTierSpec(int tier) => tier switch
    {
        <= 0 => ("small", _options.InspectMaxDepth, _options.InspectMaxElements),
        1 => ("medium", _options.InspectMediumDepth, _options.InspectEscalatedMaxElements),
        _ => ("large", _options.InspectLargeDepth, _options.InspectLargeMaxElements)
    };

    private void ResetInspectTier(AgentExecutionState state)
    {
        var (_, depth, maxElements) = InspectTierSpec(0);
        state.CurrentInspectTier = 0;
        state.CurrentInspectMaxDepth = depth;
        state.CurrentInspectMaxElements = maxElements;
    }

    private void SetInspectTier(AgentExecutionState state, int tier)
    {
        var clamped = Math.Clamp(tier, 0, 2);
        var (_, depth, maxElements) = InspectTierSpec(clamped);
        state.CurrentInspectTier = clamped;
        state.CurrentInspectMaxDepth = depth;
        state.CurrentInspectMaxElements = maxElements;
    }

    /// <summary>
    /// Polls observations until two consecutive fingerprints match (UI stabilized) or the expected
    /// URL is proven loaded, bounded by timeout. Never throws on timeout and never re-sends an action.
    /// </summary>
    private async Task WaitForStableObservationAsync(
        RunContext ctx,
        string? expectedUrl = null,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null)
    {
        var effectiveTimeout = timeout ?? _options.StableWaitTimeout;
        var effectivePoll = pollInterval ?? _options.StablePollInterval;

        await WaitUntilStableAsync(
            async () =>
            {
                await ObserveAsync(ctx);
                return ctx.State.Observation?.Fingerprint ?? string.Empty;
            },
            () => expectedUrl is not null && ctx.State.Observation is not null &&
                  (IsUrlNavigationVerified(ctx.State.Observation.Observation, expectedUrl, ctx.State.Active.NavigationBaseline, out _) ||
                   IsAlreadyOnTargetWebsite(ctx.State.Observation.Observation, expectedUrl, out _)),
            _options.UtcNow,
            _options.Delay,
            effectiveTimeout,
            effectivePoll,
            ctx.Ct);
    }

    internal static async Task<int> WaitUntilStableAsync(
        Func<Task<string>> observeFingerprint,
        Func<bool> isSatisfied,
        Func<DateTime> utcNow,
        Func<TimeSpan, CancellationToken, Task> delay,
        TimeSpan timeout,
        TimeSpan pollInterval,
        CancellationToken ct)
    {
        const int maxPolls = 12;
        var deadline = utcNow() + timeout;
        var last = await observeFingerprint();
        var polls = 1;
        if (isSatisfied() || timeout <= TimeSpan.Zero) return polls;

        while (polls < maxPolls && utcNow() < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (pollInterval > TimeSpan.Zero)
                await delay(pollInterval, ct);

            var current = await observeFingerprint();
            polls++;
            if (isSatisfied() || string.Equals(current, last, StringComparison.Ordinal))
                return polls;

            last = current;
        }

        return polls;
    }

    internal static bool TryFindMatchingOpenTab(string? statusJson, string targetUrl, out string tabId, out string tabUrl)
    {
        tabId = string.Empty;
        tabUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(statusJson) || !Uri.TryCreate(targetUrl, UriKind.Absolute, out var target))
            return false;

        static string StripWww(string h) => h.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? h[4..] : h;
        var targetHost = StripWww(target.Host);
        var targetPath = target.AbsolutePath.TrimEnd('/');

        try
        {
            using var doc = JsonDocument.Parse(statusJson);
            if (!doc.RootElement.TryGetProperty("tabs", out var tabs) || tabs.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var tab in tabs.EnumerateArray())
            {
                if (tab.ValueKind != JsonValueKind.Object) continue;
                var url = tab.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? string.Empty : string.Empty;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)) continue;
                if (!StripWww(parsed.Host).Equals(targetHost, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(targetPath) && !parsed.AbsolutePath.StartsWith(targetPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                var id = tab.TryGetProperty("id", out var idProp)
                    ? (idProp.ValueKind == JsonValueKind.String ? idProp.GetString() ?? string.Empty : idProp.GetRawText())
                    : string.Empty;
                if (string.IsNullOrWhiteSpace(id)) continue;

                tabId = id;
                tabUrl = url;
                return true;
            }
        }
        catch (JsonException)
        {
            // Ignore malformed status payload.
        }

        return false;
    }

    /// <summary>
    /// Takes a fresh observation of the target application, recursively escalating across at most
    /// 3 depth tiers (small -> medium -> large) when the target entity or web content is missing.
    /// If all 3 tiers still find no usable web/target elements, stops with a clear explanation.
    /// </summary>
    private async Task ObserveAsync(RunContext ctx, bool forceEscalate = false)
    {
        var state = ctx.State;
        state.MoveTo(AgentPhase.Observing);
        if (state.CurrentInspectMaxDepth <= 0) ResetInspectTier(state);

        if (forceEscalate && state.CurrentInspectTier < 2)
        {
            SetInspectTier(state, state.CurrentInspectTier + 1);
            var (label, depth, max) = InspectTierSpec(state.CurrentInspectTier);
            Log(state, $"Escalating inspection to tier {state.CurrentInspectTier + 1}/3 ({label}: maxDepth={depth}, maxElements={max}).");
        }

        var observation = await InspectWithRetryAsync(ctx);
        var index = state.Observation = IndexObservation(state, observation);

        while (state.CurrentInspectTier < 2)
        {
            var missingEntity = MissingEntityInput(state, index);
            var emptyWebArea = HasEmptyWebArea(index);
            if (!missingEntity && !emptyWebArea) break;

            // Only escalate for missing entity when truncated OR when deeper content may exist (e.g. browser/web area).
            if (missingEntity && !index.Truncated && !HasWebAreaOrBrowser(ctx, index) &&
                !index.Elements.Any(e => e.Depth >= state.CurrentInspectMaxDepth))
                break;

            var reason = emptyWebArea
                ? "web area exposed no interactive elements yet"
                : $"target is not visible at depth {state.CurrentInspectMaxDepth}";

            SetInspectTier(state, state.CurrentInspectTier + 1);
            var (label, depth, max) = InspectTierSpec(state.CurrentInspectTier);
            Log(state, $"Observation {reason}; escalating to tier {state.CurrentInspectTier + 1}/3 ({label}: maxDepth={depth}, maxElements={max}).");
            index = state.Observation = IndexObservation(state, await InspectWithRetryAsync(ctx));
        }

        if (state.CurrentInspectTier >= 2 && HasEmptyWebArea(index))
        {
            var small = InspectTierSpec(0);
            var medium = InspectTierSpec(1);
            var large = InspectTierSpec(2);
            var visual = await TryVisualDiagnosisAsync(ctx, ct: ctx.Ct);
            var visualNote = string.IsNullOrWhiteSpace(visual) ? string.Empty : $" Visual fallback saw: {visual}";
            throw Terminate(state, TerminationReason.ObservationUnavailable,
                $"Tried 3 inspection depths on '{ctx.App.Name}' (small: depth {small.Depth}, medium: depth {medium.Depth}, large: depth {large.Depth}), " +
                $"but the web page area still exposed no interactive elements ({index.Elements.Count} total elements seen).{visualNote} " +
                "The page may still be loading, require scrolling, or macOS Accessibility may not be exposing web content for this window.");
        }
    }

    /// <summary>
    /// Vision fallback: only invoked when AX (all 3 depth tiers) and DOM both fail to expose
    /// interactive elements. Captures a screenshot and asks the multimodal model what is visibly
    /// on screen (never clicks blind coordinates).
    /// </summary>
    private async Task<string?> TryVisualDiagnosisAsync(RunContext ctx, CancellationToken ct)
    {
        string? path = null;
        try
        {
            var shot = await SendAsync(ctx.Request.DeviceId, "mac.screenshot", new Dictionary<string, string>(), ct);
            if (!shot.Success || string.IsNullOrWhiteSpace(shot.Message)) return null;

            var prefix = "Screenshot captured:";
            path = shot.Message.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? shot.Message[prefix.Length..].Trim()
                : shot.Message.Trim();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

            const string prompt =
                "You are Nova's visual fallback inspector. Look at the screenshot and describe in ONE short sentence " +
                "what is visibly shown on screen and whether a login wall, CAPTCHA, loading spinner, dialog, or error is blocking the goal. " +
                "Return ONLY JSON: {\"visible\":\"<short description>\",\"blocker\":\"<blocker or none>\"}.";
            var msg = $"Goal: {ctx.State.Active.Goal}\nApp: {ctx.App.Name}";
            var reply = await _model.GetResponseAsync(prompt, msg, path, ct);
            using var doc = ParseLenient(reply);
            var visible = GetString(doc.RootElement, "visible");
            var blocker = GetString(doc.RootElement, "blocker");
            if (string.IsNullOrWhiteSpace(visible)) return null;
            return string.IsNullOrWhiteSpace(blocker) || blocker.Equals("none", StringComparison.OrdinalIgnoreCase)
                ? visible
                : $"{visible} (blocker: {blocker})";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
        finally
        {
            // Privacy rule: delete internal diagnosis screenshots immediately after inspection.
            if (!string.IsNullOrWhiteSpace(path))
                try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    private static bool HasWebAreaOrBrowser(RunContext ctx, ObservationIndex index) =>
        IsBrowserApplicationName(ctx.App.Name) ||
        index.Elements.Any(e => string.Equals(e.Role, "AXWebArea", StringComparison.OrdinalIgnoreCase));

    private static bool HasEmptyWebArea(ObservationIndex index)
    {
        var webArea = index.Elements.FirstOrDefault(e =>
            string.Equals(e.Role, "AXWebArea", StringComparison.OrdinalIgnoreCase));
        if (webArea is null) return false;

        // True when AXWebArea exists, but no interactive or labeled element was found inside it.
        return !index.Elements.Any(e =>
            e.Depth > webArea.Depth &&
            (!string.IsNullOrWhiteSpace(e.Title) ||
             !string.IsNullOrWhiteSpace(e.Description) ||
             !string.IsNullOrWhiteSpace(e.Value) ||
             (e.Actions?.Any(a => a.Equals("AXPress", StringComparison.OrdinalIgnoreCase)) ?? false)));
    }

    private ObservationIndex IndexObservation(AgentExecutionState state, AccessibilityObservation observation)
    {
        state.ObservationGeneration++;
        state.ObservedAtUtc = observation.CapturedAt;
        return ObservationIndex.Create(observation, state.ObservationGeneration, state.CurrentInspectMaxElements);
    }

    private async Task<AccessibilityObservation> InspectWithRetryAsync(RunContext ctx)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await InspectApplicationAsync(ctx.State, ctx.App, ctx.Request.DeviceId, ctx.State.CurrentInspectMaxDepth, ctx.State.CurrentInspectMaxElements, ctx.Ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException && attempt < 2)
            {
                Log(ctx.State, $"Accessibility inspection failed (attempt {attempt}): {ex.Message}");
                await _options.Delay(_options.VerificationDelay, ctx.Ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                throw Terminate(ctx.State, TerminationReason.ObservationUnavailable,
                    $"Could not observe '{ctx.App.Name}' after 2 attempts, so no safe action can be chosen: {ex.Message}");
            }
        }
    }

    private bool MissingEntityInput(AgentExecutionState state, ObservationIndex index)
    {
        foreach (var value in state.Active.Inputs.Values)
        {
            if (value.ValueKind != JsonValueKind.String) continue;
            var text = value.GetString() ?? string.Empty;
            if (text.Length is < 2 or > 40 || TryNormalizeHttpUrl(text, out _)) continue;
            var folded = TextNormalizer.Fold(text);
            var found = index.Elements.Any(e =>
                TextNormalizer.Fold(e.Title).Contains(folded, StringComparison.Ordinal) ||
                TextNormalizer.Fold(e.Description).Contains(folded, StringComparison.Ordinal) ||
                TextNormalizer.Fold(e.Value).Contains(folded, StringComparison.Ordinal));
            if (!found) return true;
        }
        return false;
    }

    // ------------------------------------------------------------------
    // Bookkeeping
    // ------------------------------------------------------------------

    /// <summary>
    /// A single-step request owns every root input. A compound plan does not: copying all root
    /// values into every subgoal makes each action wait for values that belong to a later step
    /// (for example, pressing Enter to open a site was blocked because the unsent problem id
    /// "2000A" was not on screen yet). Each subgoal gets its own inputs plus only the root
    /// values its goal or action actually names.
    /// </summary>
    internal static Dictionary<string, JsonElement> StepInputs(TaskStep step, TaskIntent intent, bool inheritAll)
    {
        var inputs = new Dictionary<string, JsonElement>(step.Inputs, StringComparer.OrdinalIgnoreCase);
        if (inheritAll)
        {
            foreach (var pair in intent.Inputs) inputs.TryAdd(pair.Key, pair.Value);
            return inputs;
        }
        if (intent.Inputs.Count == 0) return inputs;

        var goal = TextNormalizer.Fold(step.Goal);
        var action = TextNormalizer.Fold(step.Action);
        foreach (var pair in intent.Inputs)
        {
            var value = pair.Value.ValueKind == JsonValueKind.String
                ? TextNormalizer.Fold(pair.Value.GetString())
                : string.Empty;
            var key = TextNormalizer.Fold(pair.Key);
            if ((value.Length > 0 && goal.Contains(value, StringComparison.Ordinal)) ||
                (key.Length > 0 &&
                 (goal.Contains(key, StringComparison.Ordinal) || action.Contains(key, StringComparison.Ordinal))))
                inputs.TryAdd(pair.Key, pair.Value);
        }
        return inputs;
    }

    private static readonly Regex IndefiniteEntityPlaceholder = new(
        @"^(?:any|a|an|some|random|first|second|third|top|next|one)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static List<string> EntityInputs(RunContext ctx)
    {
        var sub = ctx.State.Active;
        var source = sub.Inputs;
        return source.Values
            .Where(v => v.ValueKind == JsonValueKind.String)
            .Select(v => (v.GetString() ?? string.Empty).Trim())
            .Where(v => v.Length is >= 2 and <= 80 &&
                        !TryNormalizeHttpUrl(v, out _) &&
                        !IndefiniteEntityPlaceholder.IsMatch(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void AddBlocked(AgentExecutionState state, NovaAgentAction action, FailureReason reason, string message, GateDecision? decision = null)
    {
        var obs = state.Observation;
        var index = decision?.TargetIndex ?? -1;
        state.Ledger.Add(new ActionRecord
        {
            Step = state.Step,
            SubgoalIndex = state.ActiveIndex,
            Type = action.Type ?? string.Empty,
            Signature = decision?.Signature ?? ActionCanonicalizer.Signature(action),
            TargetKey = decision?.TargetKey ?? ActionCanonicalizer.TargetKey(action, obs, -1),
            Description = ActionCanonicalizer.Describe(action, obs, index),
            Risk = decision?.Risk ?? ActionCanonicalizer.Classify(action),
            Outcome = ActionOutcome.Blocked,
            Failure = reason,
            Result = message,
            AtUtc = _options.UtcNow(),
            GenerationBefore = state.ObservationGeneration,
            GenerationAfter = state.ObservationGeneration,
            PreFingerprint = obs?.Fingerprint ?? string.Empty,
            Action = CloneAction(action)
        });
    }

    /// <summary>Counts a recovery event and stops the run safely when the budget is spent.</summary>
    private void RecordRecovery(RunContext ctx, string reason)
    {
        var state = ctx.State;
        var sub = state.Active;
        sub.RecoveryCount++;
        state.RecoveryCount++;
        state.MoveTo(AgentPhase.Recovering);
        Log(state, $"Recovery {sub.RecoveryCount}/{_options.MaxRecoveryPerSubgoal} (run {state.RecoveryCount}/{_options.MaxRecoveryPerRun}): {TextNormalizer.Compact(reason, 160)}");

        if (sub.RecoveryCount <= _options.MaxRecoveryPerSubgoal && state.RecoveryCount <= _options.MaxRecoveryPerRun) return;

        var sideEffect = state.LedgerFor(sub.Index).Any(r =>
            r.Risk == ActionRisk.NonIdempotent && (r.Outcome == ActionOutcome.Succeeded || r.EffectUnknown));
        if (sideEffect) sub.Status = SubgoalStatus.Unconfirmed; else sub.Status = SubgoalStatus.Failed;
        throw Terminate(state,
            sideEffect ? TerminationReason.OutcomeUnconfirmed : TerminationReason.RecoveryExhausted,
            $"Recovery budget exhausted on subgoal {sub.Index + 1} ('{TextNormalizer.Compact(sub.Goal, 80)}'). " +
            (sideEffect ? "A side-effecting action was already sent and was NOT repeated. " : string.Empty) + Diagnose(state));
    }

    /// <summary>
    /// Records a blocked (never-sent) proposal. A weak planner can otherwise spend the whole
    /// recovery budget re-proposing one action the gate already refused, always on the same
    /// picture. Returns true when the same proposal has now been blocked twice in a row, which
    /// asks the engine to escalate the observation.
    /// </summary>
    private bool NoteBlockedProposal(RunContext ctx, NovaAgentAction action, string feedback)
    {
        var state = ctx.State;
        var signature = ActionCanonicalizer.Signature(action);
        if (string.Equals(signature, state.LastBlockedSignature, StringComparison.Ordinal))
            state.ConsecutiveBlockedProposals++;
        else
        {
            state.LastBlockedSignature = signature;
            state.ConsecutiveBlockedProposals = 1;
        }

        var repeats = state.ConsecutiveBlockedProposals;
        state.Feedback = repeats >= 2
            ? $"{feedback} You already proposed this exact action and it was blocked; it will not run. Do not propose it again; choose a different element or method."
            : feedback;
        Log(state, $"Blocked proposal {repeats}x in a row: {signature}");
        return repeats >= 2;
    }

    /// <summary>Stops after three identical blocked proposals instead of retrying them until the budget runs out.</summary>
    private void GuardRepeatedBlockedProposal(RunContext ctx, NovaAgentAction action)
    {
        var state = ctx.State;
        if (state.ConsecutiveBlockedProposals < 3) return;

        var sub = state.Active;
        sub.Status = SubgoalStatus.Failed;
        throw Terminate(state, TerminationReason.RecoveryExhausted,
            $"The planner proposed the same blocked action {state.ConsecutiveBlockedProposals} times in a row ({ActionCanonicalizer.Signature(action)}); it was never sent. " +
            "Stopped instead of retrying it again. " + Diagnose(state));
    }

    private static string Diagnose(AgentExecutionState state)
    {
        var problems = state.LedgerFor(state.ActiveIndex)
            .Where(r => r.Outcome is ActionOutcome.Failed or ActionOutcome.Blocked)
            .TakeLast(4)
            .Select(r => $"{r.Description} -> {r.Failure}" + (r.Outcome == ActionOutcome.Blocked ? " (not sent)" : string.Empty));
        var executed = state.LedgerFor(state.ActiveIndex).Count(r => r.Outcome == ActionOutcome.Succeeded);
        return $"Actions executed in this subgoal: {executed}. Recent problems: {string.Join("; ", problems)}. " +
               $"Latest observation: {state.Observation?.Elements.Count ?? 0} elements. Check macOS Accessibility permissions and the live UI.";
    }

    private AgentTerminatedException Terminate(AgentExecutionState state, TerminationReason reason, string detail, IEnumerable<string>? candidates = null)
    {
        state.Termination = reason;
        state.TerminationDetail = detail;
        state.MoveTo(AgentPhase.Terminated);
        return new AgentTerminatedException(reason, detail, candidates);
    }

    private void Log(AgentExecutionState state, string message)
    {
        var line = $"[{state.Phase}] {message}";
        Console.WriteLine(line);
        if (state.Trace.Count < 400) state.Trace.Add(line);
        _options.LogSink?.Invoke(line);
    }

    private static AgentRunResult BuildResult(AgentExecutionState state, List<string> candidates) => new()
    {
        Status = state.Termination,
        Message = state.TerminationDetail,
        Candidates = candidates,
        Steps = state.Step,
        Recoveries = state.RecoveryCount,
        Phase = state.StoppedIn.ToString(),
        ActiveSubgoal = state.Subgoals.Count > 0 && state.ActiveIndex < state.Subgoals.Count ? state.Active.Goal : null,
        LastAction = state.Ledger.Count > 0
            ? $"{state.Ledger[^1].Description} -> {state.Ledger[^1].Outcome}" +
              (state.Ledger[^1].Failure == FailureReason.None ? string.Empty : $" ({state.Ledger[^1].Failure})")
            : null,
        Warnings = state.Warnings.ToList(),
        Trace = state.Trace.ToList(),
        Subgoals = state.Subgoals.Select(s => new SubgoalSummary
        {
            Number = s.Index + 1, Goal = s.Goal, Status = s.Status.ToString(), Evidence = s.Evidence
        }).ToList(),
        Actions = state.Ledger.Select(r => new ActionSummary
        {
            Step = r.Step, Subgoal = r.SubgoalIndex + 1, Description = r.Description,
            Outcome = r.Outcome.ToString(), Failure = r.Failure.ToString(), Result = TextNormalizer.Compact(r.Result, 160)
        }).ToList()
    };

    // ------------------------------------------------------------------
    // Planning helpers
    // ------------------------------------------------------------------

    private static readonly HashSet<string> StrictPersonalInputKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "contact", "recipient", "to", "phone", "number", "email", "message", "body", "text", "password", "amount"
    };

    /// <summary>
    /// Grounds model-extracted inputs against trusted sources:
    /// - Personal/consequential keys (contact, recipient, message, amount...) MUST appear in the user's prompt.
    /// - Safe navigation/discovery keys (url, site, app, target...) are allowed if they come from:
    ///   (1) the user's prompt, (2) a URL whose host matches a brand word in the prompt,
    ///   (3) the installed-app registry, or (4) a live observation.
    /// </summary>
    private async Task GroundInputsInGoalAsync(
        TaskIntent intent, string goal, AgentExecutionState state, CancellationToken ct)
    {
        static string StripUrl(string v) => Regex.Replace(v, @"^https?://(www\.)?", string.Empty).TrimEnd('/');
        var foldedGoal = TextNormalizer.Fold(goal);
        var strippedGoal = StripUrl(foldedGoal);

        IReadOnlyList<InstalledApplication>? cachedApps = null;
        async Task<bool> MatchesInstalledAppAsync(string candidate)
        {
            cachedApps ??= await _applications.GetApplicationsAsync(ct);
            var norm = NormalizeName(candidate);
            return norm.Length >= 2 && cachedApps.Any(a =>
                NormalizeName(a.Name).Equals(norm, StringComparison.OrdinalIgnoreCase) ||
                NormalizeName(a.BundleId).Equals(norm, StringComparison.OrdinalIgnoreCase));
        }

        bool MatchesObservation(string foldedValue) =>
            state.Observation is not null &&
            state.Observation.Elements.Any(e =>
                TextNormalizer.Fold(e.Title).Contains(foldedValue, StringComparison.Ordinal) ||
                TextNormalizer.Fold(e.Description).Contains(foldedValue, StringComparison.Ordinal) ||
                TextNormalizer.Fold(e.Value).Contains(foldedValue, StringComparison.Ordinal));

        bool MatchesHostBrandInGoal(string rawValue)
        {
            if (!TryNormalizeHttpUrl(rawValue, out var normalized) || !Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
                return false;
            var host = uri.Host.ToLowerInvariant();
            if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
            var brand = host.Split('.')[0];
            return brand.Length >= 3 && Regex.IsMatch(foldedGoal, $@"\b{Regex.Escape(brand)}\b", RegexOptions.IgnoreCase);
        }

        async Task FilterAsync(Dictionary<string, JsonElement> inputs)
        {
            foreach (var key in inputs.Keys.ToList())
            {
                var value = inputs[key];
                if (value.ValueKind != JsonValueKind.String) continue;
                var raw = value.GetString() ?? string.Empty;
                var folded = TextNormalizer.Fold(raw);
                if (folded.Length == 0) { inputs.Remove(key); continue; }

                // 1. Direct prompt match (allowed for all keys).
                if (foldedGoal.Contains(folded, StringComparison.Ordinal) ||
                    strippedGoal.Contains(StripUrl(folded), StringComparison.Ordinal)) continue;

                // 2. Trusted world sources (allowed for safe navigation/discovery keys, never personal/consequential keys).
                if (!StrictPersonalInputKeys.Contains(key))
                {
                    if (MatchesHostBrandInGoal(raw) ||
                        MatchesObservation(folded) ||
                        await MatchesInstalledAppAsync(raw))
                    {
                        continue;
                    }
                }

                var warning = $"Input '{key}' = '{TextNormalizer.Compact(raw, 40)}' does not appear in the user's request and was ignored. Use the exact wording of the request.";
                state.Warnings.Add(warning);
                Log(state, warning);
                inputs.Remove(key);
            }
        }

        await FilterAsync(intent.Inputs);
        foreach (var step in intent.Steps) await FilterAsync(step.Inputs);
        if (state.Warnings.Count > 0) state.Feedback = string.Join(" ", state.Warnings.Take(2));
    }

    private async Task<TaskIntent?> ParseIntentWithRetryAsync(string goal, CancellationToken ct)
    {
        var note = string.Empty;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                return await ParseIntentAsync(goal, ct, note);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                Console.WriteLine($"Task parse attempt {attempt} was not usable: {ex.Message}");
                note = "\n\nYour previous reply was not one valid JSON object. Return exactly one valid JSON object and nothing else.";
            }
        }
        return null;
    }

    private static JsonDocument ParseLenient(string response)
    {
        var json = PlannerResponseParser.ExtractFirstObject(response, out var error)
            ?? throw new InvalidOperationException("Model response was unusable: " + error);
        return JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
    }

    /// <summary>Turns a planner element id into a selector copied from that element of the latest observation.</summary>
    internal static string? TryExpandRef(NovaAgentAction action, ObservationIndex obs)
    {
        if (!SelectorQuery.IsSelectorAction(action.Type ?? string.Empty) || !action.Arguments.TryGetValue("ref", out var reference))
            return null;

        int id;
        if (reference.ValueKind == JsonValueKind.Number && reference.TryGetInt32(out id)) { }
        else if (reference.ValueKind == JsonValueKind.String && int.TryParse(reference.GetString(), out id)) { }
        else return "ref must be an integer element id.";

        if (id < 0 || id >= obs.Elements.Count)
            return $"Element id {id} does not exist in the latest observation.";

        var element = obs.Elements[id];
        foreach (var key in new[] { "role", "subrole", "titleEquals", "titleContains", "descriptionContains", "valueContains", "ref" })
            action.Arguments.Remove(key);

        action.Arguments["role"] = JsonSerializer.SerializeToElement(element.Role);
        if (!string.IsNullOrWhiteSpace(element.SubRole) &&
            element.SubRole.StartsWith(WebDomAdapter.DomSubRolePrefix, StringComparison.OrdinalIgnoreCase))
        {
            action.Arguments["subrole"] = JsonSerializer.SerializeToElement(element.SubRole);
        }
        if (!string.IsNullOrWhiteSpace(element.Title))
        {
            action.Arguments["titleEquals"] = JsonSerializer.SerializeToElement(element.Title);
        }
        else if (!string.IsNullOrWhiteSpace(element.Description))
        {
            action.Arguments["descriptionContains"] = JsonSerializer.SerializeToElement(element.Description);
        }
        else if (!string.IsNullOrWhiteSpace(element.Value) && SelectorQuery.IsPress(action.Type ?? string.Empty))
        {
            action.Arguments["valueContains"] = JsonSerializer.SerializeToElement(element.Value);
        }
        else if (!string.IsNullOrEmpty(element.Role) &&
                 (AccessibilityMatcher.IsTextEntryRole(element.Role) ||
                  element.Role.Contains("Button", StringComparison.OrdinalIgnoreCase)))
        {
            // Allow grounding by role alone for standard interactive controls (text areas, fields,
            // search fields, combo boxes, buttons) when titles and descriptions are empty.
        }
        else
        {
            return $"Element id {id} has no title or description to select it by; choose another element.";
        }
        if (SelectorQuery.IsPress(action.Type ?? string.Empty) &&
            element.Enabled &&
            element.HasBounds &&
            !(element.Actions?.Any(a => a.Equals("AXPress", StringComparison.OrdinalIgnoreCase)) ?? false) &&
            AccessibilityMatcher.IsClickableRole(element.Role))
        {
            action.Arguments["allowClickFallback"] = JsonSerializer.SerializeToElement("true");
        }
        return null;
    }

    private async Task<TaskIntent> ParseIntentAsync(string goal, CancellationToken cancellationToken, string retryNote = "")
    {
        var systemPrompt = """
You are NovaAssistant's LOCAL task parser. Convert the request into one JSON object. Do not click, operate apps, or invent UI steps; extract intent only.
Return exactly:
{"application":"exact stated app or empty","goal":"faithful desired outcome","action":"lowercase_snake_case","inputs":{"field":"exact user value"},"constraints":["explicit constraints"],"steps":[{"goal":"ordered, verifiable user-level subgoal","action":"semantic operation","application":"installed app for this step or empty","inputs":{"field":"value used by this step"},"constraints":["relevant constraints"]}]}
Rules:
- Decompose compound requests into ordered subgoals (multiple outcomes, objects, destinations, apps, or activities); otherwise return one step.
- A request joined by "and"/"then" that asks for two different outcomes or system states is two steps, even when both belong to one app.
- A website task needs every required outcome as its own step: open the site, reach the named page/item, enter the values, then submit. Do not jump from opening the site to submitting.
- Each step is a user outcome in natural language, not clicks or an app recipe. Nova chooses actions from the live AX tree.
- Set application to the installed app for each step when identifiable; repeat it on later steps in that app; use "" to stay in the current app or when unspecified.
- "open/turn on/enable Bluetooth" means switch Bluetooth on, not open its settings window. Keep the user's device words exactly, including brand and model; never reorder or rewrite a device name.
- When the request names an accessory to connect, put the user's full device name in inputs as "device".
- Preserve exact text, names, destinations, ordering and constraints. Never invent a recipient, target, message or value.
- Tolerate minor spelling typos in verbs (e.g. "paly" -> play) while keeping user-provided names and queries verbatim in inputs.
- Conversational or self-corrected phrasing (e.g. "not X, I mean Y", "actually do Z", long run-on sentences): distill the user's real intended goal cleanly into concise, actionable subgoals rather than refusing or outputting prose.
- For website tasks, never set "application" to a website name; set "application" to "" (or the explicitly requested browser) and put the site in the first step's goal.
- Keep dependent in-page steps concrete (e.g. "open <site>", "find/select an item on the page", "interact/play/submit") rather than repeating vague filler words.
- Multiple web destinations: one step each, one destination per step, earlier pages kept in separate tabs. A URL/domain is a destination, not an app; never map a site to a similarly named desktop app. Include a canonical host when unambiguous.
- A step is complete only when the current AX observation supports it. Do not collapse everything into one vague step.
- Use {} when there are no inputs. Return JSON only, no markdown or explanation.
""";
        var response = await _model.GetResponseAsync(systemPrompt, goal + retryNote, string.Empty, cancellationToken);
        using var document = ParseLenient(response);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Model task parse was not a JSON object.");

        var intent = new TaskIntent
        {
            Application = GetString(root, "application"),
            Goal = GetString(root, "goal"),
            Action = NormalizeActionKey(GetString(root, "action")),
            Inputs = ReadObject(root, "inputs"),
            Constraints = ReadStringArray(root, "constraints"),
            Steps = ReadTaskSteps(root, "steps")
        };
        if (string.IsNullOrWhiteSpace(intent.Goal))
            intent.Goal = goal;
        if (intent.Steps.Count == 0)
            intent.Steps.Add(new TaskStep { Goal = intent.Goal, Action = intent.Action, Inputs = intent.Inputs, Constraints = intent.Constraints });
        if (intent.Steps.Count <= 1 && Regex.IsMatch(goal, @"\b(?:and then|then|after that|before|afterwards|and)\b|[,;]", RegexOptions.IgnoreCase))
        {
            const string decompositionPrompt = "You are Nova's task decomposer. Return only {\"steps\":[...]} where each step has goal, action, application, inputs, constraints. Split compound requests into ordered, independently verifiable user-level outcomes; do not split a single text or message on the word and. A request joined by and/then that asks for two different outcomes or system states is two steps. Keep device names exactly as written, including brand and model word order; when connecting an accessory put the full name in inputs as \"device\". Preserve exact values, names, destinations, order and constraints; never invent data. No clicks, selectors, keys or app recipes. Set application to the intended installed app per step when identifiable, else \"\". Multiple browser destinations: one step per destination, each with a canonical host when unambiguous, earlier pages in separate tabs; a site is not a desktop app and never invent a URL. One step for simple requests. Maximum 8.";
            var decompositionMessage = JsonSerializer.Serialize(new { originalGoal = goal, parsedIntent = new { intent.Application, intent.Goal, intent.Action, intent.Inputs, intent.Constraints } }, JsonOptions);
            try
            {
                var decompositionResponse = await _model.GetResponseAsync(decompositionPrompt, decompositionMessage, string.Empty, cancellationToken);
                using var decompositionDocument = ParseLenient(decompositionResponse);
                var decomposedSteps = ReadTaskSteps(decompositionDocument.RootElement, "steps");
                if (decomposedSteps.Count > 1) intent.Steps = decomposedSteps;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                Console.WriteLine($"Natural-language decomposition fallback did not return a valid plan; using the original single goal: {ex.Message}");
            }
        }
        return intent;
    }

    private static bool IsLikelyWebNavigationRequest(string goal, TaskIntent intent)
    {
        var pieces = new List<string> { goal ?? string.Empty, intent.Goal ?? string.Empty };
        pieces.AddRange(intent.Steps.Select(step => step.Goal ?? string.Empty));
        pieces.AddRange(intent.Inputs.Values.Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString() ?? string.Empty));
        foreach (var taskStep in intent.Steps)
            pieces.AddRange(taskStep.Inputs.Values.Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString() ?? string.Empty));
        var text = string.Join(" ", pieces);
        var hasNavigationVerb = Regex.IsMatch(text, @"\b(open|navigate|visit|go\s+to|browse|load)\b", RegexOptions.IgnoreCase);
        if (!hasNavigationVerb) return false;
        var hasUrlOrDomain = Regex.IsMatch(text,
            @"https?://|www\.|(?<![A-Za-z0-9@./])(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,}(?::\d+)?(?:/[^\s]*)?",
            RegexOptions.IgnoreCase);
        var hasExplicitWebsiteIntent = Regex.IsMatch(text, @"\b(website|websites|web\s+page|webpage|site|sites|url|browser|domain)\b", RegexOptions.IgnoreCase);
        return hasUrlOrDomain || (hasExplicitWebsiteIntent && intent.Steps.Count > 1);
    }

    /// <summary>
    /// Placeholders such as "web browser" name a kind of app, not an installed one. They
    /// must never go through the model alias fallback: that is how a run that already
    /// chose Google Chrome switched to Safari on its next subgoal and opened both.
    /// </summary>
    private static bool IsGenericApplicationPlaceholder(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var normalized = NormalizeName(name);
        return normalized is "browser" or "webbrowser" or "internetbrowser" or
            "thebrowser" or "abrowser" or "anybrowser" or "defaultbrowser" or
            "currentbrowser" or "web" or "theweb" or "website" or "webpage" or
            "webapp" or "webbrowsing" or "internet";
    }

    private static bool IsBrowserApplicationName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var normalized = NormalizeName(name);
        return normalized.Contains("googlechrome", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("chromium", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("safari", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("firefox", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("microsoftedge", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("brave", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("arc", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("vivaldi", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("opera", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("orion", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("duckduckgo", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("browser", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<InstalledApplication?> ResolveBrowserApplicationAsync(string goal, CancellationToken cancellationToken)
    {
        var apps = await _applications.GetApplicationsAsync(cancellationToken);
        var browsers = apps.Where(app => IsBrowserApplicationName(app.Name)).ToList();
        if (browsers.Count == 0) return null;

        // Honor a browser the user explicitly named; otherwise use the OS default HTTPS browser
        // so Nova does not open a different browser than /usr/bin/open.
        var goalNormalized = NormalizeName(goal ?? string.Empty);
        var explicitBrowser = browsers.FirstOrDefault(app =>
        {
            var norm = NormalizeName(app.Name);
            if (norm.Length == 0) return false;
            if (goalNormalized.Contains(norm, StringComparison.OrdinalIgnoreCase)) return true;
            var shortName = norm.Replace("google", string.Empty, StringComparison.OrdinalIgnoreCase)
                                .Replace("browser", string.Empty, StringComparison.OrdinalIgnoreCase)
                                .Replace("microsoft", string.Empty, StringComparison.OrdinalIgnoreCase);
            return shortName.Length >= 3 && goalNormalized.Contains(shortName, StringComparison.OrdinalIgnoreCase);
        });
        if (explicitBrowser is not null) return explicitBrowser;

        var defaultBundleId = ResolveDefaultBrowserBundleId();
        if (!string.IsNullOrWhiteSpace(defaultBundleId))
        {
            var osDefault = apps.FirstOrDefault(app =>
                !string.IsNullOrWhiteSpace(app.BundleId) &&
                app.BundleId.Equals(defaultBundleId, StringComparison.OrdinalIgnoreCase));
            if (osDefault is not null) return osDefault;
        }

        return browsers.FirstOrDefault();
    }

    private static string? _cachedDefaultBrowserBundleId;
    private static bool _defaultBrowserResolved;

    private string? ResolveDefaultBrowserBundleId()
    {
        if (_options.DefaultBrowserBundleId is not null)
            return _options.DefaultBrowserBundleId();
        if (_defaultBrowserResolved)
            return _cachedDefaultBrowserBundleId;

        _defaultBrowserResolved = true;
        if (!OperatingSystem.IsMacOS()) return null;

        try
        {
            using var process = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "/usr/bin/swift",
                    ArgumentList =
                    {
                        "-e",
                        "import AppKit; if let u = NSWorkspace.shared.urlForApplication(toOpen: URL(string:\"https://example.com\")!), let b = Bundle(url: u)?.bundleIdentifier { print(b) }"
                    },
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            if (!process.Start()) return null;
            if (!process.WaitForExit(3000)) { try { process.Kill(); } catch { } return null; }
            var output = process.StandardOutput.ReadToEnd().Trim();
            _cachedDefaultBrowserBundleId = string.IsNullOrWhiteSpace(output) ? null : output;
        }
        catch
        {
            _cachedDefaultBrowserBundleId = null;
        }
        return _cachedDefaultBrowserBundleId;
    }

    private async Task<InstalledApplication?> ResolveApplicationAsync(
        string requested, string deviceId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return null;
        requested = CleanApplicationName(requested);

        var exact = await _applications.FindApplicationAsync(requested, cancellationToken);
        if (exact is not null)
            return exact;

        var all = await _applications.GetApplicationsAsync(cancellationToken);
        var normalized = NormalizeName(requested);
        var close = all.Where(app =>
                NormalizeName(app.Name) == normalized ||
                NormalizeName(app.BundleId) == normalized ||
                NormalizeName(app.Name).Contains(normalized, StringComparison.Ordinal) ||
                normalized.Contains(NormalizeName(app.Name), StringComparison.Ordinal))
            .Take(8).ToList();
        if (close.Count == 1)
            return close[0];

        // Only ask the model to map an alias to a real installed app when
        // normal registry lookup did not resolve it. It must return a name from
        // this allowlist; an absent app cannot be inspected through AX.
        var candidates = all.Take(350).Select(a => new { a.Name, a.BundleId }).ToList();
        var aliasPrompt = """
Map an application mentioned by a user to an installed application from the supplied JSON list.
Return ONLY {"application":"EXACT installed name"}. If none is a clear match, return {"application":""}.
Do not invent an application name.
""";
        var aliasMessage = JsonSerializer.Serialize(new { requestedApplication = requested, installedApplications = candidates }, JsonOptions);
        try
        {
            var response = await _model.GetResponseAsync(aliasPrompt, aliasMessage, string.Empty, cancellationToken);
            using var document = ParseLenient(response);
            var selected = GetString(document.RootElement, "application");
            return all.FirstOrDefault(a => a.Name.Equals(selected, StringComparison.OrdinalIgnoreCase) ||
                                           a.BundleId.Equals(selected, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            Console.WriteLine($"Local app alias resolution did not produce a valid choice: {ex.Message}");
            return close.FirstOrDefault();
        }
    }

    /// <summary>
    /// Decides whether an unresolved application name is really a website or online service.
    /// This is only asked after registry lookup and alias mapping both failed, so it costs one
    /// small call on a genuinely ambiguous request, not on every run.
    /// </summary>
    private async Task<bool> LooksLikeWebDestinationAsync(
        string name, string goal, CancellationToken cancellationToken)
    {
        var prompt = """
Decide whether a name from a user's request is a website or online service that a browser opens,
or a desktop application.
Return ONLY {"web":true} when it is a website/online service, {"web":false} otherwise.
Examples: Codeforces, Gmail, YouTube, Amazon => true. Notes, Slack, Photoshop, Terminal => false.
Do not invent a URL.
""";
        var message = JsonSerializer.Serialize(new { name, request = goal }, JsonOptions);
        try
        {
            var response = await _model.GetResponseAsync(prompt, message, string.Empty, cancellationToken);
            using var document = ParseLenient(response);
            return document.RootElement.TryGetProperty("web", out var web) && web.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            Console.WriteLine($"Web-destination check did not produce a valid answer: {ex.Message}");
            return false;
        }
    }

    private async Task<CapabilityDefinition?> FindCachedCapabilityAsync(
        string appName, string action, CancellationToken cancellationToken)
    {
        // Only an exact semantic action key is safe to auto-reuse. Related
        // capabilities are not executed as if they were the requested action.
        return await _capabilityStore.FindCapabilityAsync(appName, action, cancellationToken);
    }

    private async Task EnsureApplicationActiveAsync(string appName, string deviceId, CancellationToken cancellationToken)
    {
        appName = CleanApplicationName(appName);

        // Force an explicit open command every time to ensure macOS draws a window,
        // bypassing the foreground check which falsely assumes foreground == has a window.
        var opened = await SendAsync(deviceId, "mac.open_app",
            new Dictionary<string, string> { ["app"] = appName }, cancellationToken);

        if (!opened.Success)
        {
            var activated = await SendAsync(deviceId, "computer.activate_app",
                new Dictionary<string, string> { ["app"] = appName }, cancellationToken);

            if (!activated.Success)
                throw new InvalidOperationException($"Could not open or activate '{appName}'.");
        }

        // A cold launch returns before the first window exists, so an immediate AX inspection
        // sees an empty tree. Give macOS a moment to draw the window.
        await _options.Delay(_options.AppLaunchSettleDelay, cancellationToken);
    }

    private async Task<AccessibilityObservation> InspectApplicationAsync(
        AgentExecutionState state, InstalledApplication app, string deviceId, int maxDepth, int maxElements, CancellationToken cancellationToken)
    {
        var cleanAppName = CleanApplicationName(app.Name);

        // When targeting a browser, try the generic web.* DOM layer (CDP) first.
        // If CDP is not active on the browser, cache WebDomAvailable=false and fall back to AX seamlessly.
        if (IsBrowserApplicationName(cleanAppName) && state.WebDomAvailable != false)
        {
            var webResult = await SendAsync(
                deviceId,
                "web.inspect",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["maxElements"] = Math.Clamp(maxElements, 40, 200).ToString()
                },
                cancellationToken);

            if (webResult.Success &&
                WebDomAdapter.TryParseObservation(webResult.Message, app, _options.UtcNow(), out var domObs))
            {
                state.WebDomAvailable = true;
                try { await _observationStore.SaveAsync(domObs, cancellationToken); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                return domObs;
            }

            if (state.WebDomAvailable is null)
            {
                Log(state, $"Browser DOM inspection is not active for '{cleanAppName}'; falling back to 3-tier AX.");
                state.WebDomAvailable = false;
            }
            else
            {
                Log(state, $"Transient web.inspect failure ({TextNormalizer.Compact(webResult.Message, 120)}); using AX for this observation.");
            }
        }

        var arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["app"] = cleanAppName,
            ["maxDepth"] = maxDepth.ToString(),
            ["maxElements"] = maxElements.ToString()
        };
        var result = await SendAsync(deviceId, "computer.inspect_accessibility", arguments, cancellationToken);
        if (!result.Success)
            throw new InvalidOperationException($"Accessibility inspection failed for '{app.Name}': {result.Message}");

        List<AccessibilityElement> elements;
        try
        {
            elements = ParseElements(result.Message);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Accessibility inspection for '{app.Name}' returned unreadable data: {ex.Message}");
        }

        if (elements.Count == 0)
        {
            throw new InvalidOperationException(
                $"No accessibility elements were found for '{app.Name}'. " +
                "The app-specific inspector ran, but returned an empty tree. Check macOS Accessibility permissions and ensure the app has a window open.");
        }

        var observation = new AccessibilityObservation
        {
            Application = cleanAppName,
            BundleId = app.BundleId,
            CapturedAt = _options.UtcNow(),
            Elements = elements
        };

        // Persisted only for diagnostics; decisions never read it back.
        try { await _observationStore.SaveAsync(observation, cancellationToken); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return observation;
    }

    private Task<NovaCommandResult> SendAsync(
        string deviceId, string type, Dictionary<string, string> arguments, CancellationToken cancellationToken) =>
        _gateway.SendAsync(deviceId, type, arguments, cancellationToken);

    /// <summary>
    /// If the planner presses a text-entry control that is already the unique focused field and
    /// the task asks to enter explicit text, type into that focus instead. Returns controller
    /// feedback when the proposed action had to be replaced.
    /// </summary>
    private static string? NormalizeFocusedTextEntryAction(
        NovaAgentAction action,
        AccessibilityObservation observation,
        TaskIntent intent,
        string originalGoal,
        List<NovaAgentAction> successfulActions)
    {
        if (!action.Type.Equals("computer.find_and_press", StringComparison.OrdinalIgnoreCase) &&
            !action.Type.Equals("computer.press_accessibility", StringComparison.OrdinalIgnoreCase))
            return null;

        var proposedRole = GetString(action.Arguments, "role");
        if (!IsTextEntryAccessibilityRole(proposedRole)) return null;
        if (!Regex.IsMatch(originalGoal ?? string.Empty, @"\b(type|enter|write|fill|input|paste)\b", RegexOptions.IgnoreCase))
            return null;

        var text = GetExplicitTextInput(intent);
        if (string.IsNullOrWhiteSpace(text)) return null;

        var focused = observation.Elements
            .Where(e => e.Focused && IsTextEntryAccessibilityRole(e.Role))
            .GroupBy(e => $"{e.Role}\u001f{e.SubRole}\u001f{e.Title}\u001f{e.Description}\u001f{e.Value}")
            .Select(g => g.First())
            .Take(2)
            .ToList();

        if (focused.Count != 1 || !string.Equals(focused[0].Role, proposedRole, StringComparison.OrdinalIgnoreCase))
            return null;

        var alreadyTyped = successfulActions.Any(a =>
            a.Type.Equals("computer.type", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(GetString(a.Arguments, "text"), text, StringComparison.Ordinal));

        if (alreadyTyped)
        {
            var textIsVisible = observation.Elements.Any(e =>
                IsTextEntryAccessibilityRole(e.Role) && !string.IsNullOrEmpty(e.Value) &&
                e.Value.Contains(text, StringComparison.Ordinal));
            action.Arguments.Clear();
            if (textIsVisible)
            {
                action.Type = "agent.subtask_done";
                action.Message = "The requested text is visible in the current accessibility observation.";
                return null;
            }

            action.Type = "agent.refresh_accessibility";
            return "This exact text was already typed once and is not visible in the tree. It will not be typed again; observe, then verify or choose another step.";
        }

        action.Type = "computer.type";
        action.Arguments.Clear();
        action.Arguments["text"] = JsonSerializer.SerializeToElement(text);
        action.Message = "The live accessibility tree proves a unique text-entry control is already focused; type the explicit user-provided text into that focus.";
        return null;
    }

    /// <summary>
    /// Re-grounds a selector whose fields do not describe one live element (for example a parent's
    /// name in titleContains and the child's label in descriptionContains) to the unique live
    /// actionable element the hints single out. Matching uses the device's own rules. Ambiguous
    /// selectors are left alone: the gate asks instead of guessing.
    /// </summary>
    private static void NormalizeSelectorAgainstObservation(NovaAgentAction action, ObservationIndex observation)
    {
        var type = action.Type ?? string.Empty;
        if (!SelectorQuery.IsPress(type)) return; // never guess the target of a value mutation

        var query = SelectorQuery.FromAction(action);
        if (!string.IsNullOrWhiteSpace(query.SubRole) &&
            query.SubRole.StartsWith(WebDomAdapter.DomSubRolePrefix, StringComparison.OrdinalIgnoreCase))
            return;
        var direct = AccessibilityMatcher.Resolve(observation, query);
        if (direct.Status is MatchStatus.Unique or MatchStatus.DuplicateIdentical or MatchStatus.Ambiguous) return;

        var hints = new[] { query.TitleEquals, query.TitleContains, query.DescriptionContains, query.ValueContains }
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (hints.Count == 0) return;

        var requested = string.IsNullOrWhiteSpace(query.RequiredAction) ? "AXPress" : query.RequiredAction;
        int Score(AccessibilityElement e)
        {
            var best = 0;
            var fields = new[] { e.Title, e.Description, e.Value };
            foreach (var hint in hints)
            {
                // A hint that names an entity ranks by how well the label names it: the exact
                // name beats a longer spelling, which beats a label that merely mentions it.
                // Labels that only contain the hint as text (no name relationship) still count.
                var rank = NameMatcher.BestRank(fields, hint);
                if (rank == 0 && !fields.Any(f => TextNormalizer.ContainsFolded(f, hint))) continue;

                var score = rank * 1000 + hint.Length;
                if (!string.IsNullOrWhiteSpace(query.TitleEquals) && hint.Equals(query.TitleEquals, StringComparison.OrdinalIgnoreCase)) score += 10000;
                best = Math.Max(best, score);
            }
            return best;
        }

        var candidates = observation.Elements
            .Where(e => e.Enabled && (e.Actions?.Any(a => a.Equals(requested, StringComparison.OrdinalIgnoreCase)) ?? false))
            .GroupBy(ObservationIndex.IdentityOf).Select(g => g.First())
            .Select(e => (Element: e, Score: Score(e)))
            .Where(x => x.Score >= 3)
            .OrderByDescending(x => x.Score)
            .ToList();
        if (candidates.Count == 0) return;

        var top = candidates.Where(x => x.Score == candidates[0].Score).Take(2).ToList();
        if (top.Count != 1) return; // ambiguous: keep the safety stop

        var target = top[0].Element;
        if (string.IsNullOrWhiteSpace(target.Title) && string.IsNullOrWhiteSpace(target.Description)) return;

        foreach (var key in new[] { "titleEquals", "titleContains", "descriptionContains", "valueContains" })
            action.Arguments.Remove(key);
        action.Arguments["role"] = JsonSerializer.SerializeToElement(target.Role);
        if (!string.IsNullOrWhiteSpace(target.Title))
            action.Arguments["titleEquals"] = JsonSerializer.SerializeToElement(target.Title);
        else
            action.Arguments["descriptionContains"] = JsonSerializer.SerializeToElement(target.Description);
        Console.WriteLine($"Grounded a mismatched accessibility selector to the unique live actionable element '{target.Role}' / '{target.Title}'.");
    }

    private static Dictionary<int, string> CaptureBatchRefIdentities(
        List<NovaAgentAction> batch,
        ObservationIndex obs)
    {
        var map = new Dictionary<int, string>();
        if (batch.Count <= 1) return map;

        for (var i = 1; i < batch.Count; i++)
        {
            var id = -1;
            if (batch[i].Arguments.TryGetValue("ref", out var refEl) &&
                ((refEl.ValueKind == JsonValueKind.Number && refEl.TryGetInt32(out id)) ||
                 (refEl.ValueKind == JsonValueKind.String && int.TryParse(refEl.GetString(), out id))) &&
                id >= 0 && id < obs.Identity.Length)
            {
                map[i] = obs.Identity[id];
            }
        }
        return map;
    }

    private static bool CanContinueBatchStep(
        NovaAgentAction nextAction,
        int batchIndex,
        int startSubgoalIndex,
        AgentExecutionState state,
        Dictionary<int, string> batchRefIdentities,
        out string stopReason)
    {
        stopReason = string.Empty;
        if (state.ActiveIndex != startSubgoalIndex)
        {
            stopReason = "subgoal advanced";
            return false;
        }
        if (state.LastExecuted is null || state.LastExecuted.Outcome != ActionOutcome.Succeeded)
        {
            stopReason = "previous step did not succeed";
            return false;
        }
        if (state.LastExecuted.Risk == ActionRisk.NonIdempotent)
        {
            stopReason = "previous step was non-idempotent";
            return false;
        }

        var type = nextAction.Type ?? string.Empty;
        if (type.StartsWith("agent.", StringComparison.OrdinalIgnoreCase))
        {
            stopReason = "meta/verification step requires a fresh planner turn";
            return false;
        }

        // If the previous step already navigated or submitted via Web DOM, drop any queued
        // follow-up Enter key so we never send a stray keystroke into the newly loaded page.
        if (type.Equals("computer.press_key", StringComparison.OrdinalIgnoreCase) &&
            nextAction.Arguments.TryGetValue("key", out var keyEl) &&
            keyEl.ValueKind == JsonValueKind.String &&
            (string.Equals(keyEl.GetString(), "enter", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(keyEl.GetString(), "return", StringComparison.OrdinalIgnoreCase)) &&
            (string.Equals(state.LastExecuted.DispatchedType, "web.navigate", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(state.LastExecuted.DispatchedType, "web.switch_tab", StringComparison.OrdinalIgnoreCase) ||
             (string.Equals(state.LastExecuted.DispatchedType, "web.type", StringComparison.OrdinalIgnoreCase) &&
              state.LastExecuted.DispatchedArguments.TryGetValue("submit", out var submitFlag) &&
              string.Equals(submitFlag, "true", StringComparison.OrdinalIgnoreCase))))
        {
            stopReason = $"{state.LastExecuted.DispatchedType} already completed navigation/submit";
            return false;
        }

        // If the queued step targets a ref from the original observation, re-ground it against
        // the fresh observation by its captured logical identity; abort cleanly if it moved/vanished.
        if (batchRefIdentities.TryGetValue(batchIndex, out var expectedIdentity) &&
            state.Observation is not null)
        {
            var freshIndex = state.Observation.IndexOfIdentity(expectedIdentity);
            if (freshIndex < 0)
            {
                stopReason = "target element changed after previous step";
                return false;
            }
            nextAction.Arguments["ref"] = JsonSerializer.SerializeToElement(freshIndex);
        }

        return true;
    }

    private async Task TryLearnWebRecipeAsync(RunContext ctx)
    {
        if (_recipeStore is null || _traceStore is null || ctx.State.Observation is null) return;
        try
        {
            var allInputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in ctx.Intent.Inputs)
                if (kv.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(kv.Value.GetString()))
                    allInputs[kv.Key] = kv.Value.GetString()!;
            foreach (var sg in ctx.State.Subgoals)
                foreach (var kv in sg.Inputs)
                    if (kv.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(kv.Value.GetString()))
                        allInputs.TryAdd(kv.Key, kv.Value.GetString()!);

            var draft = WebRecipeLearner.TryBuildDraft(
                ctx.Request.Goal,
                ctx.Intent.Action,
                ctx.State.Ledger,
                allInputs,
                ctx.State.Observation.Observation);
            if (draft is null) return;

            var saved = await WebRecipeLearner.RecordAndMaybePromoteAsync(draft, _recipeStore, _traceStore, ctx.Ct);
            Log(ctx.State, saved.Draft
                ? $"Learned web draft recipe '{saved.Id}' ({saved.Steps.Count} steps; will auto-promote after 2 stable runs)."
                : $"Learned web recipe '{saved.Id}' is active (auto-promoted from stable traces).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log(ctx.State, $"Skipped learning web recipe: {ex.Message}");
        }
    }

    private static string CurrentUiScope(AccessibilityObservation observation, string appName)
    {
        var url = LoadedPageUrl(observation);
        if (!string.IsNullOrWhiteSpace(url) &&
            TryNormalizeHttpUrl(url, out var norm) &&
            Uri.TryCreate(norm, UriKind.Absolute, out var uri) &&
            !string.IsNullOrWhiteSpace(uri.Host))
        {
            var host = uri.Host.ToLowerInvariant();
            if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
            return "host:" + host;
        }
        return "app:" + CleanApplicationName(appName);
    }

    private async Task<IReadOnlyList<UiElementHint>> LoadUiHintsAsync(RunContext ctx)
    {
        if (_uiMemory is null || ctx.State.Observation is null) return Array.Empty<UiElementHint>();
        try
        {
            var scope = CurrentUiScope(ctx.State.Observation.Observation, ctx.App.Name);
            return await _uiMemory.GetHintsAsync(scope, ctx.Ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Array.Empty<UiElementHint>();
        }
    }

    private async Task RecordUiHintAsync(RunContext ctx, AccessibilityObservation observation, AccessibilityElement element)
    {
        if (_uiMemory is null) return;
        if (string.Equals(element.SubRole, "dom:url", StringComparison.OrdinalIgnoreCase)) return;
        if (string.IsNullOrWhiteSpace(element.Title) && string.IsNullOrWhiteSpace(element.Description)) return;
        try
        {
            var scope = CurrentUiScope(observation, ctx.App.Name);
            await _uiMemory.RecordSuccessAsync(scope, element.Role, element.Title, element.Description, ctx.Ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    private async Task SaveLearnedCapabilityAsync(
        InstalledApplication app, TaskIntent intent, List<NovaAgentAction> actions,
        AccessibilityObservation finalObservation, CancellationToken cancellationToken)
    {
        if (actions.Count == 0 || actions.Any(a => !LearnableActions.Contains(a.Type)))
            return; // Do not learn coordinate-only or non-accessibility flows.

        if (!actions.Any(a => a.Type.Equals("computer.find_and_press", StringComparison.OrdinalIgnoreCase) ||
                              a.Type.Equals("computer.press_accessibility", StringComparison.OrdinalIgnoreCase) ||
                              a.Type.Equals("computer.set_accessibility_value", StringComparison.OrdinalIgnoreCase) ||
                              a.Type.Equals("computer.edit_accessibility_value", StringComparison.OrdinalIgnoreCase)))
            return; // A recipe must have a real accessibility selector, not just keyboard input.

        // Recipes must be parameterized. Do not save task-specific literal text as a reusable recipe.
        foreach (var action in actions)
        {
            var dynamicKey = action.Type.Equals("computer.type", StringComparison.OrdinalIgnoreCase) ? "text" :
                action.Type.Equals("computer.set_accessibility_value", StringComparison.OrdinalIgnoreCase) ? "value" :
                action.Type.Equals("computer.edit_accessibility_value", StringComparison.OrdinalIgnoreCase) ? "text" : null;
            if (dynamicKey is null) continue;
            var dynamicValue = GetString(action.Arguments, dynamicKey);
            if (!string.IsNullOrEmpty(dynamicValue) && !intent.Inputs.Any(input =>
                    input.Value.ValueKind == JsonValueKind.String &&
                    string.Equals(input.Value.GetString(), dynamicValue, StringComparison.Ordinal)))
                return;
        }

        // The executor requires a final matching accessibility query. Only learn
        // a recipe when an explicit input is visible in the verified final tree.
        var verificationInput = intent.Inputs.FirstOrDefault(input =>
            input.Value.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(input.Value.GetString()) &&
            finalObservation.Elements.Any(element =>
                element.Value.Contains(input.Value.GetString()!, StringComparison.OrdinalIgnoreCase)));
        if (string.IsNullOrWhiteSpace(verificationInput.Key))
            return;

        var steps = new List<AccessibilityCapabilityStep>();
        foreach (var action in actions)
        {
            steps.Add(new AccessibilityCapabilityStep
            {
                CommandType = action.Type,
                Arguments = ParameterizeArguments(action.Arguments, intent.Inputs),
                RequireMatch = false
            });
        }

        var knowledge = await _capabilityStore.GetApplicationAsync(app.Name, cancellationToken)
            ?? new ApplicationKnowledge
            {
                Application = app.Name,
                BundleId = app.BundleId,
                Version = app.Version
            };

        steps.Add(new AccessibilityCapabilityStep
        {
            CommandType = "computer.query_accessibility",
            Arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["app"] = app.Name,
                ["valueContains"] = "{{" + verificationInput.Key + "}}",
                ["maxDepth"] = "14",
                ["maxResults"] = "10",
                ["maxElements"] = "2000"
            },
            RequireMatch = true
        });

        var learned = new CapabilityDefinition
        {
            Id = $"{NormalizeActionKey(app.Name)}.{intent.Action}",
            Application = app.Name,
            Action = intent.Action,
            Description = intent.Goal,
            ExecutionMethod = "mac.accessibility",
            Arguments = intent.Inputs.ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.OrdinalIgnoreCase),
            AccessibilitySteps = steps,
            RequiresVisualConfirmation = false,
            Confidence = 0.72
        };

        var index = knowledge.Capabilities.FindIndex(c => c.Action.Equals(intent.Action, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
            knowledge.Capabilities[index] = learned;
        else
            knowledge.Capabilities.Add(learned);

        await _capabilityStore.SaveApplicationAsync(knowledge, cancellationToken);
        Console.WriteLine($"Saved verified accessibility capability '{learned.Action}' for '{app.Name}'.");
    }

    private static Dictionary<string, string> ParameterizeArguments(
        Dictionary<string, JsonElement> source,
        Dictionary<string, JsonElement> inputs)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in source)
        {
            var text = JsonToString(pair.Value);
            if (pair.Value.ValueKind == JsonValueKind.String)
            {
                var matched = inputs.FirstOrDefault(input =>
                    input.Value.ValueKind == JsonValueKind.String &&
                    string.Equals(input.Value.GetString(), text, StringComparison.Ordinal));
                if (!string.IsNullOrWhiteSpace(matched.Key))
                    text = "{{" + matched.Key + "}}";
            }
            result[pair.Key] = text;
        }
        return result;
    }

    private static CapabilityDefinition CloneCapability(CapabilityDefinition capability)
    {
        var json = JsonSerializer.Serialize(capability, JsonOptions);
        return JsonSerializer.Deserialize<CapabilityDefinition>(json, JsonOptions)
               ?? throw new InvalidOperationException("Could not clone stored capability.");
    }

    private static string DescribeCapability(CapabilityDefinition? capability)
    {
        if (capability is null)
            return "No matching saved capability was found. Discover the current UI from the accessibility observation.";

        var steps = capability.AccessibilitySteps?.Select(step => new
        {
            commandType = step.CommandType,
            arguments = step.Arguments
        }).ToList();
        return JsonSerializer.Serialize(new
        {
            capability.Id,
            capability.Action,
            capability.Description,
            capability.ExecutionMethod,
            capability.Confidence,
            accessibilitySteps = steps
        }, JsonOptions);
    }

    /// <summary>
    /// Why typing now would go nowhere, or null when it can proceed. computer.type sends
    /// keystrokes to whatever holds focus, so a proposed type with a listed-but-unfocused text
    /// field would be silently lost (live: 16 characters reported success, none appeared).
    /// </summary>
    private static string? TextEntryFocusProblem(NovaAgentAction action, AccessibilityObservation observation)
    {
        if (!action.Type.Equals("computer.type", StringComparison.OrdinalIgnoreCase))
            return null;

        var fields = observation.Elements
            .Where(e => e.Enabled && AccessibilityMatcher.IsTextEntryRole(e.Role))
            .GroupBy(ObservationIndex.LogicalIdentityOf)
            .Select(group => group.First())
            .ToList();

        // No text field in the tree (a web search box, a canvas): typing may still land.
        if (fields.Count == 0 || fields.Any(e => e.Focused))
            return null;

        var names = string.Join("; ", fields.Take(3).Select(e =>
            string.IsNullOrWhiteSpace(e.Title) ? e.Role : $"{e.Role} '{e.Title}'"));
        return $"Nothing is focused to type into, so these characters would be lost. Press a text field first ({names}), then type.";
    }

    private static readonly Regex NothingUsableListed = new(
        @"\b(only|no|nothing|none|not)\b.{0,60}?\b(listed|shown|visible|available|selectable|appears?|appeared|blocked)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// A correction when a confirmation claims nothing usable is listed but the observation holds
    /// actionable elements the run has not used yet, or null when the claim may be true.
    /// </summary>
    private static string? ObservationContradiction(AgentExecutionState state, string message)
    {
        if (!NothingUsableListed.IsMatch(message)) return null;

        var obs = state.Observation;
        if (obs is null) return null;

        // Same elements the planner is told are blocked: failed, or already used with an effect.
        var unavailable = state.LedgerFor(state.ActiveIndex)
            .Where(r => r.Outcome == ActionOutcome.Failed ||
                        (r.Outcome == ActionOutcome.Succeeded &&
                         r.Risk is ActionRisk.NonIdempotent or ActionRisk.Interaction))
            .Select(r => r.TargetKey)
            .ToHashSet(StringComparer.Ordinal);

        var options = new List<int>();
        for (var i = 0; i < obs.Elements.Count; i++)
        {
            var e = obs.Elements[i];
            if (!e.Enabled || e.Actions is not { Count: > 0 }) continue;

            var logical = ObservationIndex.LogicalIdentityOf(e);
            if (unavailable.Contains("press|el=" + logical) || unavailable.Contains("setvalue|el=" + logical))
                continue;

            options.Add(i);
        }

        if (options.Count == 0) return null;

        var examples = string.Join(", ", options.Take(3).Select(i => $"id {i} ({obs.LabelOf(i)})"));
        return $"That is not accurate: the latest observation lists {options.Count} usable element(s) apart from the blocked one, " +
               $"for example {examples}. Use one of them, or refresh or scroll if the element you need is not shown; " +
               "do not ask the user while a usable element is listed.";
    }

    /// <summary>
    /// True when a confirmation question names only things from a later subgoal. Asking it while
    /// the active subgoal is unfinished would abandon work the user already asked for.
    /// </summary>
    private static bool IsOffTaskConfirmation(AgentExecutionState state, string message)
    {
        if (state.ActiveIndex < 0 || state.ActiveIndex + 1 >= state.Subgoals.Count)
            return false;

        var asked = SignificantWords(message);
        if (asked.Count == 0)
            return false;

        if (SignificantWords(state.Subgoals[state.ActiveIndex].Goal).Overlaps(asked))
            return false;

        return state.Subgoals
            .Skip(state.ActiveIndex + 1)
            .Any(subgoal => SignificantWords(subgoal.Goal).Overlaps(asked));
    }

    /// <summary>Content words of a sentence, minus the verbs and nouns every step shares.</summary>
    private static HashSet<string> SignificantWords(string? text)
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text))
            return words;

        foreach (var word in Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+"))
        {
            if (word.Length < 3 || GenericStepWords.Contains(word))
                continue;
            words.Add(word);
        }

        return words;
    }

    private static readonly HashSet<string> GenericStepWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "then", "open", "launch", "start", "activate", "app", "application",
        "for", "with", "from", "into", "this", "that", "should", "would", "could",
        "which", "what", "how", "you", "your", "please", "choose", "method", "ways",
        "multiple", "menu", "dock", "spotlight", "first", "next", "current",
        "target", "risky", "ambiguous"
    };

    private static bool TryExtractApplicationLaunchTarget(string? goal, out string applicationTarget)
    {
        applicationTarget = string.Empty;
        if (string.IsNullOrWhiteSpace(goal)) return false;
        var match = Regex.Match(goal.Trim(), @"^(?:please\s+)?(?:open|launch|start|activate|bring\s+up|switch\s+to)\s+(?:the\s+)?(?<target>[\p{L}\p{N}][\p{L}\p{N} .&'’_-]{0,80})$", RegexOptions.IgnoreCase);
        if (!match.Success) return false;
        var target = match.Groups["target"].Value.Trim().TrimEnd('.', ',', ';', ':');
        target = Regex.Replace(target, @"\s+(?:application|app)$", string.Empty, RegexOptions.IgnoreCase).Trim();
        if (string.IsNullOrWhiteSpace(target)) return false;
        // If a compound request wasn't decomposed correctly, never mark its entire
        // goal complete merely because it begins with "open <app>".
        if (Regex.IsMatch(target, @"\s+(?:and|then|before|after)\s+", RegexOptions.IgnoreCase)) return false;
        applicationTarget = target;
        return true;
    }

    private static bool IsApplicationLaunchSubgoal(string? goal, string installedApplicationName)
    {
        return TryExtractApplicationLaunchTarget(goal, out var target) &&
               NormalizeName(target).Equals(NormalizeName(installedApplicationName), StringComparison.OrdinalIgnoreCase);
    }

    private static NovaAgentAction? TryBuildGroundedNewTabAction(AccessibilityObservation observation)
    {
        bool IsPressableNewTab(AccessibilityElement element) =>
            element.Enabled && element.Actions is not null &&
            element.Actions.Any(action => action.Equals("AXPress", StringComparison.OrdinalIgnoreCase)) &&
            (element.Role.Equals("AXButton", StringComparison.OrdinalIgnoreCase) ||
             element.Role.Equals("AXMenuItem", StringComparison.OrdinalIgnoreCase)) &&
            (string.Equals((element.Title ?? string.Empty).Trim(), "New Tab", StringComparison.OrdinalIgnoreCase) ||
             string.Equals((element.Description ?? string.Empty).Trim(), "New Tab", StringComparison.OrdinalIgnoreCase));

        var actionable = observation.Elements.Where(IsPressableNewTab).ToList();
        var buttons = actionable.Where(element => element.Role.Equals("AXButton", StringComparison.OrdinalIgnoreCase)).ToList();
        var candidates = buttons.Count > 0
            ? buttons
            : actionable.Where(element => element.Role.Equals("AXMenuItem", StringComparison.OrdinalIgnoreCase)).ToList();
        if (candidates.Count == 0) return null;

        // Prefer the shallowest live create-tab button. Tab-strip AXRadioButton
        // elements are intentionally excluded, so an existing tab is never selected.
        var shallowest = candidates.Min(element => element.Depth);
        var best = candidates.Where(element => element.Depth == shallowest)
            .GroupBy(element => $"{element.Role}\u001f{element.Title}\u001f{element.Description}")
            .Select(group => group.First())
            .Take(2)
            .ToList();
        if (best.Count != 1) return null;

        var target = best[0];
        var arguments = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
        {
            ["role"] = JsonSerializer.SerializeToElement(target.Role),
            ["action"] = JsonSerializer.SerializeToElement("AXPress"),
            ["maxDepth"] = JsonSerializer.SerializeToElement(Math.Max(1, target.Depth).ToString())
        };
        if (!string.IsNullOrWhiteSpace(target.Title))
            arguments["titleEquals"] = JsonSerializer.SerializeToElement(target.Title);
        else if (!string.IsNullOrWhiteSpace(target.Description))
            arguments["descriptionContains"] = JsonSerializer.SerializeToElement(target.Description);
        else
            return null;

        return new NovaAgentAction
        {
            Type = "computer.find_and_press",
            Arguments = arguments,
            Message = "The live accessibility tree exposes one actionable New Tab control; open exactly one tab for the current website subgoal."
        };
    }

    // one-label sibling website target fallback: only infer .com when another planned step grounds web intent.
    /// <summary>
    /// Extracts a bare website name from a step like "open codeforces" or "go to youtube website"
    /// when no TLD was typed, so headless web search can resolve its real homepage URL.
    /// </summary>
    internal static bool TryExtractBareWebsiteName(string? goal, out string siteName)
    {
        siteName = string.Empty;
        if (string.IsNullOrWhiteSpace(goal)) return false;

        var match = Regex.Match(
            goal.Trim(),
            @"^(?:open|visit|go\s+to|navigate\s+to|load)\s+(?:the\s+)?(?<site>[A-Za-z][A-Za-z0-9\s-]{1,30}?)(?:\s+(?:website|site|homepage|web\s+page))?(?:\s+in\s+(?:a\s+)?(?:new|separate|another)(?:\s+browser)?\s+tab)?$",
            RegexOptions.IgnoreCase);
        if (!match.Success) return false;

        var candidate = match.Groups["site"].Value.Trim();
        if (candidate.Contains('.') || candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 3)
            return false;

        // Exclude generic in-page item targets ("open a question", "open the first link", "open settings").
        if (Regex.IsMatch(candidate, @"^(?:a|an|any|the|first|second|third|top|next|this|that|new)\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(candidate, @"\b(?:question|problem|video|song|link|result|tab|window|page|email|message|file|folder|menu|settings)\b", RegexOptions.IgnoreCase))
            return false;

        siteName = candidate;
        return true;
    }

    private static string? GetExplicitUrlNavigationTarget(TaskIntent intent, string originalGoal)
    {
        var candidates = new List<string>();

        foreach (var input in intent.Inputs.Values)
        {
            if (input.ValueKind != JsonValueKind.String) continue;
            var value = input.GetString();
            if (!string.IsNullOrWhiteSpace(value) && TryNormalizeHttpUrl(value, out var normalized))
                candidates.Add(normalized);
        }

        var goalText = (originalGoal ?? string.Empty) + " " + (intent.Goal ?? string.Empty);
        foreach (var text in new[] { originalGoal ?? string.Empty, intent.Goal ?? string.Empty })
        {
            foreach (Match match in Regex.Matches(text, "https?://[^\\s\"'<>]+", RegexOptions.IgnoreCase))
            {
                var raw = match.Value.Trim().TrimEnd('.', ',', ';', ':', ')', ']', '}');
                if (TryNormalizeHttpUrl(raw, out var normalized)) candidates.Add(normalized);
            }

            foreach (Match match in Regex.Matches(text,
                @"(?<![A-Za-z0-9@./])(?:www\.)?(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,}(?::\d+)?(?:/[^\s""'<>]*)?",
                RegexOptions.IgnoreCase))
            {
                var raw = match.Value.Trim().TrimEnd('.', ',', ';', ':', ')', ']', '}');
                if (TryNormalizeHttpUrl(raw, out var normalized)) candidates.Add(normalized);
            }
        }

        if (candidates.Count == 0 && intent.Steps.Count > 1 &&
            Regex.IsMatch(goalText, @"\b(open|navigate|visit|go\s+to|load|browse)\b", RegexOptions.IgnoreCase))
        {
            var domainPattern = @"(?<![A-Za-z0-9@./])(?:www\.)?(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,}\b";
            bool StepContainsDomain(TaskStep step) =>
                Regex.IsMatch(step.Goal ?? string.Empty, domainPattern, RegexOptions.IgnoreCase) ||
                step.Inputs.Values.Any(value => value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(value.GetString()) && TryNormalizeHttpUrl(value.GetString()!, out _));

            // A known domain in a sibling step anchors the request as a compound web plan.
            // Only then interpret a final bare one-word destination (from a URL/site key, never
            // from an item/problem/query key like "any") as <label>.com.
            if (intent.Steps.Any(StepContainsDomain))
            {
                var urlKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "url", "site", "website", "domain", "destination" };
                var labels = intent.Inputs
                    .Where(kv => urlKeys.Contains(kv.Key) && kv.Value.ValueKind == JsonValueKind.String)
                    .Select(kv => (kv.Value.GetString() ?? string.Empty).Trim().Trim('.', ',', ';', ':', ')', ']', '}'))
                    .Where(value => Regex.IsMatch(value, @"^[A-Za-z][A-Za-z0-9-]{1,40}$"))
                    .Where(value => !new[] { "open", "visit", "navigate", "go", "to", "and", "then", "load", "browse", "website", "site", "url", "new", "tab", "the", "any", "some", "first", "second", "top", "next", "problem", "question", "video", "song", "page", "link", "result" }
                        .Contains(value, StringComparer.OrdinalIgnoreCase))
                    .Where(value => Regex.IsMatch(goalText, @"\b" + Regex.Escape(value) + @"\b", RegexOptions.IgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(2)
                    .ToList();

                if (labels.Count == 1 && TryNormalizeHttpUrl("https://" + labels[0] + ".com", out var inferredUrl))
                {
                    candidates.Add(inferredUrl);
                    Console.WriteLine($"Grounded a bare subgoal label '{labels[0]}' as '{inferredUrl}' because a sibling subgoal establishes compound website navigation.");
                }
            }
        }

        var urls = candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (urls.Count != 1) return null;
        if (!Regex.IsMatch(goalText, @"\b(navigate|go\s+to|visit|open|load|browse)\b", RegexOptions.IgnoreCase))
            return null;
        return urls[0];
    }

    private static readonly HashSet<string> CommonWebTlds = new(StringComparer.OrdinalIgnoreCase)
    {
        "com","org","net","io","dev","edu","gov","co","ai","app","me","gg","tv","info","biz",
        "xyz","tech","site","online","store","cloud","news","wiki","to","ly","so","sh","cc","pro",
        "live","media","blog","docs","page","link","run","space","tools","world","club","design",
        "work","pub","studio","digital","agency","finance","music","video","fm","am","is","im",
        "uk","de","fr","in","ca","au","jp","nl","se","ch","it","es","br","kr","cn","ru","pl",
        "eu","us","at","be","cz","dk","fi","gr","hk","hu","id","ie","il","mx","my","no","nz",
        "pt","ro","sg","sk","tr","tw","ua","vn","za","local","test","localhost"
    };

    internal static bool TryNormalizeHttpUrl(string value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var candidate = value.Trim().TrimEnd('.', ',', ';', ':', ')', ']', '}');

        if (!candidate.Contains("://", StringComparison.Ordinal))
        {
            var bareDomainPattern = @"^(?:www\.)?(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,}(?::\d+)?(?:/[^\s""'<>]*)?(?:\?[^\s""'<>]*)?(?:\#[^\s""'<>]*)?$";
            if (!Regex.IsMatch(candidate, bareDomainPattern, RegexOptions.IgnoreCase))
                return false;

            // Never mistake dotted code symbols (e.g. collections.Counter, System.String, os.path)
            // or file names (readme.md, script.py) for bare website domains.
            var hostEnd = candidate.IndexOfAny(new[] { ':', '/', '?', '#' });
            var hostPart = hostEnd >= 0 ? candidate[..hostEnd] : candidate;
            var hasExplicitWebSyntax =
                hostPart.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
                candidate.Contains(':') ||
                candidate.Contains('/');
            var lastDot = hostPart.LastIndexOf('.');
            if (lastDot < 0 || lastDot >= hostPart.Length - 1) return false;
            var rawTld = hostPart[(lastDot + 1)..];
            var hasUppercaseInTld = rawTld.Any(char.IsUpper);
            var allHostUpper = hostPart.Where(char.IsLetter).All(char.IsUpper);
            if (hasUppercaseInTld && !allHostUpper)
                return false;
            if (!hasExplicitWebSyntax && !CommonWebTlds.Contains(rawTld))
                return false;

            candidate = "https://" + candidate;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host))
            return false;

        normalized = uri.AbsoluteUri.TrimEnd('/');
        if (uri.AbsolutePath == "/" && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment))
            normalized = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }

    private static NovaAgentAction? TryBuildGroundedUrlNavigationAction(
        AccessibilityObservation observation, string originalGoal, string targetUrl,
        List<NovaAgentAction> successfulActions, int requiredNewTabCount = 1)
    {
        var requiresNewTab = Regex.IsMatch(originalGoal ?? string.Empty, @"\b(?:new|another|separate)(?:\s+browser)?\s+tab\b", RegexOptions.IgnoreCase);
        if (requiresNewTab && CountSuccessfulNewTabActions(successfulActions) < requiredNewTabCount)
        {
            var newTabAction = TryBuildGroundedNewTabAction(observation);
            if (newTabAction is null) return null;
            Console.WriteLine("Grounded new-tab action from the live accessibility tree; no model call is needed.");
            return newTabAction;
        }

        var focusedFields = observation.Elements
            .Where(e => e.Focused && IsAddressOrLocationTextEntry(e))
            .GroupBy(e => $"{e.Role}\u001f{e.SubRole}\u001f{e.Title}\u001f{e.Description}")
            .Select(g => g.First())
            .Take(2)
            .ToList();
        if (focusedFields.Count != 1) return null;

        var field = focusedFields[0];
        var alreadyTyped = HasSuccessfullyTypedUrl(successfulActions, targetUrl);
        if (UrlFieldValueMatches(field.Value, targetUrl) || alreadyTyped)
        {
            return new NovaAgentAction
            {
                Type = "computer.press_key",
                Arguments = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["key"] = JsonSerializer.SerializeToElement("enter")
                },
                Message = "The live accessibility tree shows the intended address/location field focused and the explicit URL entered; submit it."
            };
        }

        if (string.IsNullOrWhiteSpace(field.Value))
        {
            return new NovaAgentAction
            {
                Type = "computer.type",
                Arguments = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["text"] = JsonSerializer.SerializeToElement(targetUrl)
                },
                Message = "The live accessibility tree exposes one focused address/location field; type the explicit user-provided URL."
            };
        }

        // A non-empty, focused address field may contain a prior URL. Prefer setting
        // its observed AX value over appending text or relying on a keyboard shortcut.
        var arguments = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
        {
            ["role"] = JsonSerializer.SerializeToElement(field.Role),
            ["value"] = JsonSerializer.SerializeToElement(targetUrl)
        };
        if (!string.IsNullOrWhiteSpace(field.Title))
            arguments["titleEquals"] = JsonSerializer.SerializeToElement(field.Title);
        else if (!string.IsNullOrWhiteSpace(field.Description))
            arguments["descriptionContains"] = JsonSerializer.SerializeToElement(field.Description);
        else
            return null;

        return new NovaAgentAction
        {
            Type = "computer.set_accessibility_value",
            Arguments = arguments,
            Message = "The unique focused address/location field already contains text; replace its observed AX value with the explicit URL."
        };
    }

    private static int CountSuccessfulNewTabActions(List<NovaAgentAction> actions) => actions.Count(action =>
        (action.Type.Equals("computer.find_and_press", StringComparison.OrdinalIgnoreCase) ||
         action.Type.Equals("computer.press_accessibility", StringComparison.OrdinalIgnoreCase)) &&
        new[] { "titleEquals", "titleContains", "descriptionContains" }
            .Select(key => GetString(action.Arguments, key))
            .Any(value => Regex.IsMatch(value, @"\b(?:new|another|separate)(?:\s+browser)?\s+tab\b", RegexOptions.IgnoreCase)));

    private static bool IsAddressOrLocationTextEntry(AccessibilityElement element)
    {
        if (!IsTextEntryAccessibilityRole(element.Role)) return false;
        var label = (element.Title ?? string.Empty) + " " + (element.Description ?? string.Empty);
        return Regex.IsMatch(label, @"\b(address|location|url|web\s+address|address\s+bar|search\s+bar|omnibox)\b",
            RegexOptions.IgnoreCase);
    }

    private static bool HasSuccessfullyTypedUrl(List<NovaAgentAction> actions, string url) => actions.Any(action =>
        (action.Type.Equals("computer.type", StringComparison.OrdinalIgnoreCase) &&
         string.Equals(GetString(action.Arguments, "text"), url, StringComparison.OrdinalIgnoreCase)) ||
        (action.Type.Equals("computer.set_accessibility_value", StringComparison.OrdinalIgnoreCase) &&
         string.Equals(GetString(action.Arguments, "value"), url, StringComparison.OrdinalIgnoreCase)) ||
        (action.Type.Equals("computer.edit_accessibility_value", StringComparison.OrdinalIgnoreCase) &&
         string.Equals(GetString(action.Arguments, "text"), url, StringComparison.OrdinalIgnoreCase)));

    private static bool HasSubmittedNavigationUrl(List<NovaAgentAction> actions, string url)
    {
        var typedAt = actions.FindIndex(action =>
            (action.Type.Equals("computer.type", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(GetString(action.Arguments, "text"), url, StringComparison.OrdinalIgnoreCase)) ||
            (action.Type.Equals("computer.set_accessibility_value", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(GetString(action.Arguments, "value"), url, StringComparison.OrdinalIgnoreCase)) ||
            (action.Type.Equals("computer.edit_accessibility_value", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(GetString(action.Arguments, "text"), url, StringComparison.OrdinalIgnoreCase)));
        if (typedAt < 0) return false;

        for (var i = typedAt + 1; i < actions.Count; i++)
        {
            if (actions[i].Type.Equals("computer.press_key", StringComparison.OrdinalIgnoreCase) &&
                (GetString(actions[i].Arguments, "key").Equals("enter", StringComparison.OrdinalIgnoreCase) ||
                 GetString(actions[i].Arguments, "key").Equals("return", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private static bool UrlFieldValueMatches(string? currentValue, string targetUrl)
    {
        if (string.IsNullOrWhiteSpace(currentValue)) return false;
        if (currentValue.Contains(targetUrl, StringComparison.OrdinalIgnoreCase)) return true;
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var target)) return false;

        var candidate = currentValue.Trim();
        if (!candidate.Contains("://", StringComparison.Ordinal)) candidate = target.Scheme + "://" + candidate;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var current)) return false;

        static string HostWithoutWww(string host) => host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
        var sameHost = HostWithoutWww(current.Host).Equals(HostWithoutWww(target.Host), StringComparison.OrdinalIgnoreCase);
        var targetPath = target.AbsolutePath.TrimEnd('/');
        var currentPath = current.AbsolutePath.TrimEnd('/');
        return sameHost && targetPath.Equals(currentPath, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(current.Query, target.Query, StringComparison.Ordinal);
    }

    private static bool IsUrlNavigationVerified(
        AccessibilityObservation observation, string targetUrl, NavigationSnapshot? baseline, out string evidence)
    {
        evidence = string.Empty;
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var target)) return false;
        var host = target.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? target.Host[4..] : target.Host;

        var titledEvidence = observation.Elements
            .Where(element => element.Role.Equals("AXWindow", StringComparison.OrdinalIgnoreCase) ||
                              element.Role.Equals("AXWebArea", StringComparison.OrdinalIgnoreCase) ||
                              (element.Role.Equals("AXRadioButton", StringComparison.OrdinalIgnoreCase) &&
                               string.Equals(element.SubRole, "AXTabButton", StringComparison.OrdinalIgnoreCase) && element.Selected))
            .Select(element => element.Title ?? string.Empty)
            .FirstOrDefault(title =>
                title.Contains(host, StringComparison.OrdinalIgnoreCase) &&
                !IsBrowserErrorTitle(title));
        if (!string.IsNullOrWhiteSpace(titledEvidence))
        {
            evidence = $"A live window/tab title contains the destination host '{host}' (title: '{titledEvidence}').";
            return true;
        }

        // The address field is not proof by itself. Require a real title or page-URL change.
        var fresh = NavigationEvidence.Capture(observation);
        if (!IsBrowserErrorTitle(fresh.Title) && NavigationEvidence.TryProve(baseline, fresh, targetUrl, out var change))
        {
            evidence = change;
            return true;
        }

        return false;
    }

    internal static bool HostMatchesSiteName(string? loadedUrl, string siteName)
    {
        if (string.IsNullOrWhiteSpace(loadedUrl) || string.IsNullOrWhiteSpace(siteName)) return false;
        if (!TryNormalizeHttpUrl(loadedUrl, out var norm) || !Uri.TryCreate(norm, UriKind.Absolute, out var uri))
            return false;

        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        var parts = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var registrable = parts.Length >= 2 ? parts[^2] : host;

        var tokens = Regex.Matches(siteName.ToLowerInvariant(), @"[a-z0-9]+")
            .Select(m => m.Value)
            .Where(t => t.Length >= 2)
            .ToList();
        if (tokens.Count == 0) return false;

        var joined = string.Concat(tokens);
        return registrable.Equals(joined, StringComparison.Ordinal) ||
               tokens.All(t => host.Contains(t, StringComparison.Ordinal));
    }

    private static bool IsAlreadyOnNamedSite(AccessibilityObservation observation, string siteName, out string evidence)
    {
        evidence = string.Empty;
        var currentUrl = LoadedPageUrl(observation);
        if (HostMatchesSiteName(currentUrl, siteName))
        {
            evidence = $"Already on target website matching '{siteName}' ({currentUrl}).";
            return true;
        }
        return false;
    }

    private static string LoadedPageUrl(AccessibilityObservation observation)
    {
        // Only trust the actual loaded page URL (AXWebArea or browser extension dom:url),
        // never editable address-bar text (which may be typed but not submitted/loaded).
        var currentUrl = NavigationEvidence.Capture(observation).WebAreaUrl;
        if (string.IsNullOrWhiteSpace(currentUrl))
        {
            currentUrl = observation.Elements
                .FirstOrDefault(e => string.Equals(e.SubRole, "dom:url", StringComparison.OrdinalIgnoreCase) ||
                                     (e.Role.Equals("AXWindow", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(e.Value)))
                ?.Value ?? string.Empty;
        }
        return currentUrl;
    }

    private static bool IsAlreadyOnTargetWebsite(AccessibilityObservation observation, string targetUrl, out string evidence)
    {
        evidence = string.Empty;
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var target)) return false;
        static string StripWww(string h) => h.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? h[4..] : h;
        var targetHost = StripWww(target.Host);
        var targetPath = target.AbsolutePath.TrimEnd('/');

        var currentUrl = LoadedPageUrl(observation);
        if (!string.IsNullOrWhiteSpace(currentUrl) && TryNormalizeHttpUrl(currentUrl, out var normCurrent) &&
            Uri.TryCreate(normCurrent, UriKind.Absolute, out var current))
        {
            var currentHost = StripWww(current.Host);
            if (currentHost.Equals(targetHost, StringComparison.OrdinalIgnoreCase))
            {
                // If target asked for homepage ("/"), any page on that host counts as already on the site.
                // If target asked for a specific path (e.g. "/problemset"), require the path to match.
                if (string.IsNullOrEmpty(targetPath) ||
                    current.AbsolutePath.StartsWith(targetPath, StringComparison.OrdinalIgnoreCase))
                {
                    evidence = $"Already on target website '{currentHost}' ({current.AbsoluteUri}).";
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsBrowserErrorTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title) &&
        Regex.IsMatch(title, @"\b(?:network\s+error|server\s+not\s+found|page\s+load\s+error|can['’]t\s+be\s+reached|ERR_[A-Z_]+|problem\s+loading\s+page)\b", RegexOptions.IgnoreCase);

    private static bool GoalExplicitlyNamesApp(string? goal, string appName)
    {
        if (string.IsNullOrWhiteSpace(goal) || string.IsNullOrWhiteSpace(appName)) return false;
        var normGoal = NormalizeName(goal);
        var normApp = NormalizeName(appName);
        if (normGoal.Contains(normApp, StringComparison.OrdinalIgnoreCase)) return true;
        var shortName = normApp.Replace("google", string.Empty, StringComparison.OrdinalIgnoreCase)
                               .Replace("browser", string.Empty, StringComparison.OrdinalIgnoreCase)
                               .Replace("microsoft", string.Empty, StringComparison.OrdinalIgnoreCase);
        return shortName.Length >= 3 && normGoal.Contains(shortName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTextEntryAccessibilityRole(string? role) =>
        !string.IsNullOrWhiteSpace(role) &&
        (role.Equals("AXTextArea", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXTextField", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXSearchField", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXComboBox", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXTextEntryArea", StringComparison.OrdinalIgnoreCase));

    private static string GetExplicitTextInput(TaskIntent intent)
    {
        foreach (var preferred in new[] { "text", "query", "content", "body", "message", "value" })
        {
            if (intent.Inputs.TryGetValue(preferred, out var element) &&
                element.ValueKind == JsonValueKind.String)
            {
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }

        var stringValues = intent.Inputs.Values
            .Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToList();
        return stringValues.Count == 1 ? stringValues[0] : string.Empty;
    }

    private static NovaCommand ToCommand(NovaAgentAction action, string appName, int maxDepth = 12)
    {
        appName = CleanApplicationName(appName);
        var args = action.Arguments.ToDictionary(p => p.Key, p => JsonToString(p.Value), StringComparer.OrdinalIgnoreCase);
        if (action.Type.StartsWith("computer.find_and_press", StringComparison.OrdinalIgnoreCase) ||
            action.Type.Equals("computer.press_accessibility", StringComparison.OrdinalIgnoreCase) ||
            action.Type.Equals("computer.set_accessibility_value", StringComparison.OrdinalIgnoreCase) ||
            action.Type.Equals("computer.edit_accessibility_value", StringComparison.OrdinalIgnoreCase))
        {
            args["app"] = appName;
            args["maxDepth"] = Math.Clamp(maxDepth, 8, 40).ToString();
            if (action.Type.Equals("computer.find_and_press", StringComparison.OrdinalIgnoreCase) ||
                action.Type.Equals("computer.press_accessibility", StringComparison.OrdinalIgnoreCase))
                args.TryAdd("action", "AXPress");
        }
        if (action.Type.Equals("computer.activate_app", StringComparison.OrdinalIgnoreCase))
            args["app"] = appName;
        return new NovaCommand { Type = action.Type, Arguments = args };
    }

    private static List<AccessibilityElement> ParseElements(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && TryGetProperty(root, "elements", out var elementsProperty))
            root = elementsProperty;
        if (root.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Accessibility inspector did not return an array of elements.");
        return JsonSerializer.Deserialize<List<AccessibilityElement>>(root.GetRawText(), JsonOptions)
               ?? new List<AccessibilityElement>();
    }

    private static string GetString(JsonElement root, string property) =>
        TryGetProperty(root, property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string GetString(Dictionary<string, JsonElement> values, string property) =>
        values.TryGetValue(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static Dictionary<string, JsonElement> ReadObject(JsonElement root, string property)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (!TryGetProperty(root, property, out var value) || value.ValueKind != JsonValueKind.Object)
            return result;
        foreach (var item in value.EnumerateObject())
            result[item.Name] = item.Value.Clone();
        return result;
    }

    private static List<TaskStep> ReadTaskSteps(JsonElement root, string property)
    {
        var result = new List<TaskStep>();
        if (!TryGetProperty(root, property, out var value) || value.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var goal = GetString(item, "goal");
            if (string.IsNullOrWhiteSpace(goal)) continue;
            result.Add(new TaskStep
            {
                Goal = goal.Trim(),
                Action = GetString(item, "action"),
                Application = GetString(item, "application"),
                Inputs = ReadObject(item, "inputs"),
                Constraints = ReadStringArray(item, "constraints")
            });
            if (result.Count >= 8) break;
        }
        return result;
    }

    private static List<string> ReadStringArray(JsonElement root, string property)
    {
        var result = new List<string>();
        if (!TryGetProperty(root, property, out var value) || value.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                result.Add(item.GetString()!);
        return result;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string JsonToString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.Null => string.Empty,
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => value.ToString()
    };

    private static bool MatchesApplication(string actual, string expected) =>
        NormalizeName(actual).Equals(NormalizeName(expected), StringComparison.OrdinalIgnoreCase) ||
        NormalizeName(actual).EndsWith(NormalizeName(expected), StringComparison.OrdinalIgnoreCase);

    private static string CleanApplicationName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        // Unicode category Format includes left/right-to-left marks and zero-width
        // format controls that can make System Events fail to resolve an app process.
        return new string(value.Where(ch => char.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.Format).ToArray()).Trim();
    }

    private static string NormalizeName(string value) =>
        Regex.Replace((value ?? string.Empty).Trim().ToLowerInvariant().Replace(".app", string.Empty), "[^a-z0-9]+", string.Empty);

    private static string NormalizeActionKey(string value)
    {
        var normalized = Regex.Replace((value ?? string.Empty).Trim().ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');
        return string.IsNullOrWhiteSpace(normalized) ? "perform_task" : normalized;
    }

    private static NovaAgentAction CloneAction(NovaAgentAction action) => new()
    {
        Type = action.Type,
        Message = action.Message,
        Arguments = action.Arguments.ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.OrdinalIgnoreCase)
    };

    internal sealed class TaskIntent
    {
        public string Application { get; set; } = string.Empty;
        public string Goal { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public Dictionary<string, JsonElement> Inputs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Constraints { get; set; } = new();
        public List<TaskStep> Steps { get; set; } = new();
    }

    internal sealed class TaskStep
    {
        public string Goal { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string Application { get; set; } = string.Empty;
        public Dictionary<string, JsonElement> Inputs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Constraints { get; set; } = new();
    }
}
