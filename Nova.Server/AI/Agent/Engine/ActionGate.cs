using System.Text.Json;
using System.Text.RegularExpressions;
using Nova.Core.Computer;

namespace Nova.Server.AI.Agent.Engine;

public enum GateKind
{
    Execute,
    /// <summary>Selector matches nothing usable in the latest observation.</summary>
    NotGrounded,
    /// <summary>Several plausible targets; the user must choose. Never guessed.</summary>
    NeedsClarification,
    BlockedFailedRepeat,
    BlockedDuplicateSuccess,
    BlockedNonIdempotentRepeat,
    BlockedNoProgress
}

public sealed class GateDecision
{
    public GateKind Kind { get; init; }
    public string Message { get; init; } = string.Empty;
    public string Signature { get; init; } = string.Empty;
    public string TargetKey { get; init; } = string.Empty;
    public string TargetFingerprint { get; init; } = string.Empty;
    public ActionRisk Risk { get; init; }
    public int TargetIndex { get; init; } = -1;
    public int Attempt { get; init; } = 1;
    public List<string> Candidates { get; init; } = new();
    public bool Allowed => Kind == GateKind.Execute;
}

/// <summary>
/// Decides whether a proposed action may be sent to the device, using the latest
/// observation and the action ledger of the active subgoal. Pure: no I/O.
/// </summary>
public sealed class ActionGate
{
    private readonly AgentOptions _options;

    public ActionGate(AgentOptions options) => _options = options;

    public GateDecision Evaluate(AgentExecutionState state, NovaAgentAction action, IReadOnlyList<string> entityInputs)
    {
        var obs = state.Observation ?? throw new InvalidOperationException("No observation is available to ground the action.");
        var sub = state.Active;
        var type = action.Type ?? string.Empty;

        var targetIndex = -1;
        var targetFingerprint = obs.Fingerprint;
        SelectorResolution? resolution = null;

        if (SelectorQuery.IsSelectorAction(type))
        {
            var query = SelectorQuery.FromAction(action);
            resolution = AccessibilityMatcher.Resolve(obs, query);
            targetFingerprint = resolution.Fingerprint;

            switch (resolution.Status)
            {
                case MatchStatus.Absent:
                case MatchStatus.NotActionable:
                    return Make(GateKind.NotGrounded, action, obs, -1, targetFingerprint,
                        $"{resolution.Reason} Selector [{query.Describe()}] is not grounded in the latest observation; it was NOT sent. " +
                        "Choose a listed element by id, or refresh/scroll if the target is not listed.");

                case MatchStatus.Ambiguous:
                {
                    var labels = resolution.Candidates.Select(obs.LabelOf).ToList();
                    var risk = ActionCanonicalizer.Classify(action);
                    if (risk == ActionRisk.NonIdempotent || UsesEntityInput(query, entityInputs))
                    {
                        return Make(GateKind.NeedsClarification, action, obs, -1, targetFingerprint,
                            $"The target is ambiguous: {labels.Count} different elements match. Nothing was chosen on the user's behalf.",
                            labels);
                    }
                    return Make(GateKind.NotGrounded, action, obs, -1, targetFingerprint,
                        $"Selector [{query.Describe()}] matches {labels.Count} different elements ({string.Join("; ", labels.Take(4))}); it was NOT sent. Pick one by id.",
                        labels);
                }
            }

            targetIndex = resolution.Target;

            var disambiguation = CheckEntityDisambiguation(obs, query, targetIndex, entityInputs);
            if (disambiguation is not null)
            {
                var preferred = disambiguation.Value.Preferred;
                return Make(preferred >= 0 ? GateKind.NotGrounded : GateKind.NeedsClarification,
                    action, obs, targetIndex, targetFingerprint,
                    preferred >= 0
                        ? $"A plainer match for the user's name is listed: id {preferred} ({obs.LabelOf(preferred)}). Use it instead of a longer or decorated label."
                        : "Several different elements equally match the name the user gave; choosing one would be a guess.",
                    disambiguation.Value.Labels);
            }
        }

        var element = targetIndex >= 0 ? obs.Elements[targetIndex] : null;
        var riskClass = ActionCanonicalizer.Classify(action, element);

        // A commit press (Call, Send, Delete…) must not run while nothing on screen names the
        // entity the user gave: the window may still show the previous run's contact, so the
        // commit would act on the wrong one. Live Phone run pressed "Call" with another
        // person's pane open and the app then quit.
        if (riskClass == ActionRisk.NonIdempotent &&
            entityInputs.Count > 0 &&
            !NamesTheEntity(obs, entityInputs))
        {
            return Make(GateKind.NotGrounded, action, obs, targetIndex, targetFingerprint,
                $"BLOCKED: nothing on screen names {string.Join(" or ", entityInputs.Select(v => $"'{v}'"))}, " +
                $"so {ActionCanonicalizer.Describe(action, obs, targetIndex)} could act on whatever is shown instead. " +
                "Nothing was sent. Find the named item first: type it into the app's search field or pick it from the list, then press.");
        }

        var signature = ActionCanonicalizer.Signature(action);
        var targetKey = ActionCanonicalizer.TargetKey(action, obs, targetIndex);

        var prior = state.LedgerFor(sub.Index)
            .Where(r => r.Outcome != ActionOutcome.Blocked &&
                        (r.Signature == signature || r.TargetKey == targetKey))
            .ToList();
        var attempts = prior.Count(r => r.Outcome is ActionOutcome.Failed or ActionOutcome.Succeeded) + 1;

        GateDecision Block(GateKind kind, string message) => new()
        {
            Kind = kind, Message = message, Signature = signature, TargetKey = targetKey,
            TargetFingerprint = targetFingerprint, Risk = riskClass, TargetIndex = targetIndex, Attempt = attempts
        };

        var lastFailed = prior.LastOrDefault(r => r.Outcome == ActionOutcome.Failed);
        if (lastFailed is not null)
        {
            var provablyNoEffect = lastFailed.Failure is FailureReason.TargetNotFound or FailureReason.SelectorNotGrounded;
            var targetChanged = lastFailed.TargetFingerprint != targetFingerprint;
            if (provablyNoEffect && targetChanged && attempts <= _options.MaxExecutionsPerSignature)
            {
                // Same text, but the refreshed tree resolves it to different elements: new evidence.
                return Allowed(signature, targetKey, targetFingerprint, riskClass, targetIndex, attempts);
            }
            return Block(GateKind.BlockedFailedRepeat,
                $"BLOCKED: {ActionCanonicalizer.Describe(action, obs, targetIndex)} already failed ({lastFailed.Failure}) and the target is unchanged. " +
                "It was NOT sent again. Pick a different listed element or method.");
        }

        var lastSucceeded = prior.LastOrDefault(r => r.Outcome == ActionOutcome.Succeeded);
        if (lastSucceeded is not null)
        {
            if (riskClass == ActionRisk.NonIdempotent || lastSucceeded.EffectUnknown)
            {
                return Block(GateKind.BlockedNonIdempotentRepeat,
                    $"BLOCKED: {ActionCanonicalizer.Describe(action, obs, targetIndex)} has side effects and was already executed once. " +
                    "It will not be repeated. The command succeeding does not prove the outcome: check the UI and report subtask_done with evidence ids, or stop.");
            }

            if (riskClass == ActionRisk.Navigation)
            {
                if (obs.Fingerprint != lastSucceeded.PostFingerprint && attempts <= 8)
                    return Allowed(signature, targetKey, targetFingerprint, riskClass, targetIndex, attempts);
                return Block(GateKind.BlockedNoProgress,
                    $"BLOCKED: {ActionCanonicalizer.Describe(action, obs, targetIndex)} was already done and the UI did not change. Try something else.");
            }

            // "type apple twice" is a request to type the same text twice, so the duplicate rule
            // must not treat the second one as a mistake. The goal itself sets the budget.
            if (type.Equals("computer.type", StringComparison.OrdinalIgnoreCase))
            {
                var requested = RequestedRepetitions(sub.Goal);
                if (requested > 1 && attempts <= requested)
                    return Allowed(signature, targetKey, targetFingerprint, riskClass, targetIndex, attempts);
            }

            // Needed again only if the first execution DID change the UI and the UI has since
            // gone back to how it looked before it (its effect is gone). An action that never changed
            // anything is not "needed again": repeating it would just do nothing again.
            var effectWasObserved = lastSucceeded.PostFingerprint != lastSucceeded.PreFingerprint;
            if (effectWasObserved && obs.Fingerprint == lastSucceeded.PreFingerprint && attempts <= _options.MaxExecutionsPerSignature)
                return Allowed(signature, targetKey, targetFingerprint, riskClass, targetIndex, attempts);

            return Block(GateKind.BlockedDuplicateSuccess,
                $"BLOCKED: {ActionCanonicalizer.Describe(action, obs, targetIndex)} already succeeded. Do not repeat it. " +
                "Use the refreshed elements to choose the next action, or report subtask_done citing evidence ids.");
        }

        return Allowed(signature, targetKey, targetFingerprint, riskClass, targetIndex, attempts);
    }

    private static GateDecision Allowed(string signature, string targetKey, string fingerprint, ActionRisk risk, int index, int attempt) => new()
    {
        Kind = GateKind.Execute, Signature = signature, TargetKey = targetKey,
        TargetFingerprint = fingerprint, Risk = risk, TargetIndex = index, Attempt = attempt
    };

    private static GateDecision Make(GateKind kind, NovaAgentAction action, ObservationIndex obs, int index,
        string fingerprint, string message, List<string>? candidates = null) => new()
    {
        Kind = kind,
        Message = message,
        Signature = ActionCanonicalizer.Signature(action),
        TargetKey = ActionCanonicalizer.TargetKey(action, obs, index),
        TargetFingerprint = fingerprint,
        Risk = ActionCanonicalizer.Classify(action, index >= 0 ? obs.Elements[index] : null),
        TargetIndex = index,
        Candidates = candidates ?? new List<string>()
    };

    /// <summary>True when any label or value on screen names an entity the user gave.</summary>
    private static bool NamesTheEntity(ObservationIndex obs, IReadOnlyList<string> entityInputs) =>
        obs.Elements.Any(e => entityInputs.Any(input =>
            NameMatcher.Mentions(e.Title, input) ||
            NameMatcher.Mentions(e.Description, input) ||
            NameMatcher.Mentions(e.Value, input)));

    /// <summary>
    /// True when the selector the planner wrote names the entity the user gave. Ambiguity is only
    /// escalated to the user when the choice hinges on that entity; an unrelated duplicate control
    /// is a grounding problem the planner can fix itself.
    /// </summary>
    private static bool UsesEntityInput(SelectorQuery query, IReadOnlyList<string> entityInputs)
    {
        var selectorText = string.Join(" ", query.TitleEquals, query.TitleContains,
            query.DescriptionContains, query.ValueContains);

        return entityInputs.Any(input =>
            NameMatcher.Normalize(input).Length >= 2 && NameMatcher.Mentions(selectorText, input));
    }

    private static readonly Regex RepetitionPattern = new(
        @"\b(twice|thrice|two\s+times|three\s+times|four\s+times|(?<n>\d{1,2})\s+times)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>How many times the active subgoal explicitly asks for the same action (default 1).</summary>
    private static int RequestedRepetitions(string? goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return 1;

        var match = RepetitionPattern.Match(goal);
        if (!match.Success) return 1;

        if (match.Groups["n"].Success && int.TryParse(match.Groups["n"].Value, out var count))
            return Math.Clamp(count, 1, 8);

        return match.Value.Replace(" ", string.Empty).ToLowerInvariant() switch
        {
            "twice" or "twotimes" => 2,
            "thrice" or "threetimes" => 3,
            "fourtimes" => 4,
            _ => 1
        };
    }

    /// <summary>
    /// Corrects a planner choice that is a <em>longer spelling</em> of a user-provided name when a
    /// plainer label for that name is listed. "Alice Smith" loses to "Alice"; "Papa Ji, Outgoing
    /// phone, Yesterday, Call" loses to "Papa Ji, Call". Only labels that open with the name compete
    /// ("Papa Ji, ..."): a label that merely mentions it ("Start voice call with Mamma") is a
    /// different control and is never swapped. Equally plain labels of different people
    /// ("Alice Smith", "Alice Jones") are a real ambiguity and are put to the user.
    /// Returns the plainer element, or (-1, tied candidates), or null when the choice already is
    /// the plainest.
    /// </summary>
    private static (int Preferred, List<string> Labels)? CheckEntityDisambiguation(
        ObservationIndex obs, SelectorQuery query, int target, IReadOnlyList<string> entityInputs)
    {
        var chosen = obs.Elements[target];

        // Web search/listing pages routinely render multiple <a> links for the same or similar items
        // (thumbnail link + title link, official video + lyric video) with reversible navigation.
        // Entity disambiguation protects contact/person selection (e.g. calling Alice Smith vs Alice Jones),
        // not a planner-selected DOM hyperlink on a web page.
        if (chosen.Role.Equals("AXLink", StringComparison.OrdinalIgnoreCase) &&
            chosen.SubRole.StartsWith(WebDomAdapter.DomSubRolePrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        foreach (var raw in entityInputs)
        {
            if (NameMatcher.Normalize(raw).Length < 2) continue;

            // Only a longer spelling of the name can be corrected; an exact name or a label that
            // merely mentions it leaves nothing to prefer.
            if (RankOf(chosen, raw) != 2) continue;

            var variants = new List<(int Index, int Extra)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < obs.Elements.Count; i++)
            {
                var e = obs.Elements[i];
                if (!seen.Add(ObservationIndex.LogicalIdentityOf(e))) continue; // identical copies count once
                if (i != target && !string.Equals(e.Role, chosen.Role, StringComparison.OrdinalIgnoreCase)) continue;
                if (!AccessibilityMatcher.IsUsable(e, new SelectorQuery
                    { RequiredAction = query.RequiredAction, RequireTextEntry = query.RequireTextEntry })) continue;

                var extra = ExtraWords(e, raw);
                if (extra is null) continue; // unrelated or a mere mention
                variants.Add((i, extra.Value));
            }

            if (variants.Count == 0) continue;

            var plainest = variants.Where(v => v.Extra == variants.Min(x => x.Extra)).ToList();
            if (plainest.Count == 1)
            {
                var best = plainest[0].Index;
                // The planner already picked the plainest label (possibly an identical copy of it).
                if (best == target ||
                    ObservationIndex.LogicalIdentityOf(obs.Elements[best]) == ObservationIndex.LogicalIdentityOf(chosen))
                    return null;
                return (best, new List<string> { obs.LabelOf(best) });
            }

            return (-1, plainest.Select(v => obs.LabelOf(v.Index)).ToList());
        }

        return null;
    }

    /// <summary>
    /// How many words a label adds after the name, or null when the label does not open with the
    /// name at all. An exact label adds none. Fewer words = plainer, less decorated label.
    /// </summary>
    private static int? ExtraWords(AccessibilityElement element, string name)
    {
        var nameTokens = NameMatcher.Tokens(name).Count;
        if (nameTokens == 0) return null;

        int? best = null;
        foreach (var field in LabelFields(element))
        {
            if (NameMatcher.Rank(field, name) < 2) continue;
            var extra = NameMatcher.Tokens(field).Count - nameTokens;
            if (best is null || extra < best) best = extra;
        }

        return best;
    }

    private static int RankOf(AccessibilityElement element, string name) =>
        NameMatcher.BestRank(LabelFields(element), name);

    private static IEnumerable<string> LabelFields(AccessibilityElement e) =>
        new[] { e.Title, e.Description }.Where(f => !string.IsNullOrWhiteSpace(f));
}
