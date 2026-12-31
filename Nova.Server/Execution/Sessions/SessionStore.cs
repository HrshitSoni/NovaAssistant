using System.Text.Json;
using System.Text.RegularExpressions;
using Nova.Server.AI.Agent;
using Nova.Server.Execution.Recipes;

namespace Nova.Server.Execution.Sessions;

public sealed class SessionTurn
{
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    public string RunId { get; set; } = string.Empty;
    public string Goal { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
}

public sealed class PendingPrompt
{
    public string Status { get; set; } = string.Empty; // NeedsConfirmation | NeedsArguments | NeedsClarification
    public string OriginalGoal { get; set; } = string.Empty;
    public string? RecipeId { get; set; }
    public string ReplyChannel { get; set; } = "text"; // voice | text
    public bool WantsContinueChat { get; set; }
    public string? ActiveContact { get; set; }
    public string? ActiveApp { get; set; }
    public bool AlreadyConfirmed { get; set; }
    public List<string> Candidates { get; set; } = new();
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Time-bounded, contact-scoped permission allowing Nova to continue sending replies in a single
/// verified chat after ONE explicit user confirmation. Revoked immediately on stop/cancel/new-session
/// or when messaging any different contact.
/// </summary>
public sealed class ActiveChatPermission
{
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromMinutes(30);

    public string ContactName { get; set; } = string.Empty; // Exact verified contact name, or "*" for an unnamed active thread
    public string AppName { get; set; } = string.Empty;
    public DateTime GrantedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; } = DateTime.UtcNow.Add(DefaultDuration);

    public bool IsActiveAt(DateTime utcNow) =>
        !string.IsNullOrWhiteSpace(ContactName) && utcNow < ExpiresAtUtc;

    public void Touch(DateTime utcNow) =>
        ExpiresAtUtc = utcNow.Add(DefaultDuration);
}

public sealed class SessionState
{
    public string SessionId { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public PendingPrompt? Pending { get; set; }
    public ActiveChatPermission? ContinueChat { get; set; }
    public List<SessionTurn> Turns { get; set; } = new();
}

public interface ISessionStore
{
    Task<SessionState?> GetAsync(string sessionId, CancellationToken cancellationToken = default);
    Task SaveAsync(SessionState session, CancellationToken cancellationToken = default);
}

public sealed class FileSessionStore : ISessionStore
{
    private readonly string _rootPath;

    public FileSessionStore(string? rootPath = null) =>
        _rootPath = rootPath ?? Path.Combine(AppContext.BaseDirectory, "Knowledge", "Sessions");

    public async Task<SessionState?> GetAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !Directory.Exists(_rootPath)) return null;
        var path = Path.Combine(_rootPath, Safe(sessionId) + ".json");
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<SessionState>(stream, RecipeJson.Options, cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    public async Task SaveAsync(SessionState session, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(session.SessionId)) return;
        Directory.CreateDirectory(_rootPath);
        session.UpdatedAtUtc = DateTime.UtcNow;
        if (session.Turns.Count > 20)
            session.Turns = session.Turns.TakeLast(20).ToList();

        var path = Path.Combine(_rootPath, Safe(session.SessionId) + ".json");
        var temp = path + ".tmp";
        await using (var stream = File.Create(temp))
            await JsonSerializer.SerializeAsync(stream, session, RecipeJson.Options, cancellationToken);
        File.Move(temp, path, overwrite: true);
    }

    private static string Safe(string id) =>
        string.Concat(id.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
}

public sealed record FollowUpResolution(bool Cancelled, string? Note);

/// <summary>
/// Resolves a user's follow-up reply against a pending confirmation, missing argument,
/// or clarification prompt in the same session so multi-turn tasks resume seamlessly.
/// </summary>
public static class SessionResolver
{
    private static readonly Regex Affirmative = new(
        @"^(?:yes|y|yeah|yep|yup|haan|ha|han|confirm|confirmed|ok|okay|sure|proceed|go\s+ahead|do\s+it|send\s+it|call\s+(?:him|her|them)|place\s+(?:the\s+)?call|start\s+(?:the\s+)?(?:call|video\s+call)|submit\s+it|kar\s+do|bhej\s+do|laga\s+do|yes\s+please|yes\s+send\s+it|yes\s+go\s+ahead|yes\s+proceed|yes\s+do\s+it)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AffirmativePrefix = new(
        @"^(?:yes|y|yeah|yep|yup|haan|ha|han|confirm|confirmed|ok|okay|sure|proceed|go\s+ahead|send\s+it|please\s+(?:do|send|call|start|place|submit))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NegationInsideReply = new(
        @"\b(?:no|not|don'?t|do\s+not|never|cancel|stop|abort|wait|hold\s+on|nahi|mat|instead|someone\s+else|different)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RecentConfirmationQuestion = new(
        @"\b(?:do you (?:still )?want me to|would you like me to|should i (?:send|submit|delete|proceed|call|start|place|press|click|buy|post|publish)|do you confirm|are you sure|say yes to proceed|reply\s+'?yes'?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ContinueChatPhrase = new(
        @"\b(?:continue\s+(?:the\s+|this\s+)?chat(?:ting)?|keep\s+(?:the\s+)?chat(?:ting)?|keep\s+replying|auto[\s-]?reply|auto[\s-]?chat|active\s+chat(?:ting)?|chat\s+back\s+and\s+forth|don'?t\s+ask\s+(?:me\s+)?(?:again|each\s+time|every\s+time)|without\s+asking\s+(?:again|each\s+time|every\s+time)|after\s+one\s+confirmation|permission\s+to\s+continue\s+(?:the\s+|this\s+)?chat(?:ting)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RevokeContinueChatPhrase = new(
        @"\b(?:stop\s+(?:auto[\s-]?reply|continue\s+chat(?:ting)?|chatting)|revoke\s+(?:send|chat|auto[\s-]?reply)|ask\s+(?:me\s+)?(?:before\s+sending|each\s+time|every\s+time)|disable\s+auto[\s-]?reply)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Negative = new(
        @"^(?:no|n|nope|nah|nahi|cancel|stop|abort|never\s*mind|dont|don't|no\s+thanks|don't\s+send|do\s+not\s+send|no\s+cancel|no\s+stop)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool RequestsContinueChat(string? text) =>
        !string.IsNullOrWhiteSpace(text) && ContinueChatPhrase.IsMatch(text);

    public static bool RevokesContinueChat(string? text) =>
        !string.IsNullOrWhiteSpace(text) && RevokeContinueChatPhrase.IsMatch(text);

    public static FollowUpResolution ApplyFollowUp(SessionState session, NovaAgentRequest request)
    {
        var reply = (request.Goal ?? string.Empty).Trim();
        if (reply.Length == 0) return new FollowUpResolution(false, null);

        // Voice STT frequently appends punctuation (e.g. "Yes.", "Yes, call him."). Normalize before matching.
        var normalizedReply = Regex.Replace(reply, @"[,!?.]+", " ").Trim();
        normalizedReply = Regex.Replace(normalizedReply, @"\s+", " ");

        var pending = session.Pending;
        if (pending is null)
        {
            // Even if Pending was cleared (e.g. brief interruption like a sneeze right after a confirmation prompt),
            // honor a natural affirmative reply immediately following a confirmation question within the last 3 minutes.
            var lastTurn = session.Turns.LastOrDefault();
            if (!request.Confirm &&
                lastTurn is not null &&
                (DateTime.UtcNow - lastTurn.AtUtc) <= TimeSpan.FromMinutes(3) &&
                RecentConfirmationQuestion.IsMatch(lastTurn.Summary ?? string.Empty) &&
                !NegationInsideReply.IsMatch(normalizedReply) &&
                (Affirmative.IsMatch(normalizedReply) || (AffirmativePrefix.IsMatch(normalizedReply) && normalizedReply.Length <= 80)))
            {
                request.Confirm = true;
                return new FollowUpResolution(false, "Confirmed previous prompt from natural affirmative reply.");
            }
            return new FollowUpResolution(false, null);
        }

        if (Negative.IsMatch(normalizedReply))
        {
            session.Pending = null;
            session.ContinueChat = null;
            return new FollowUpResolution(true, $"Cancelled pending action '{pending.OriginalGoal}'.");
        }

        switch (pending.Status)
        {
            case "NeedsConfirmation":
            {
                var hasNegation = NegationInsideReply.IsMatch(normalizedReply);
                var isNaturalYes = Affirmative.IsMatch(normalizedReply) ||
                                   (!hasNegation && AffirmativePrefix.IsMatch(normalizedReply) && normalizedReply.Length <= 80);
                var replyGrantsContinue = !hasNegation && AffirmativePrefix.IsMatch(normalizedReply) && RequestsContinueChat(normalizedReply);
                if (isNaturalYes || replyGrantsContinue)
                {
                    var resumedGoal = pending.OriginalGoal;
                    // Preserve already-verified contact so STT variants like "Piyush Ji" never re-trigger disambiguation.
                    if (!string.IsNullOrWhiteSpace(pending.ActiveContact) &&
                        !resumedGoal.Contains(pending.ActiveContact, StringComparison.OrdinalIgnoreCase))
                    {
                        resumedGoal = $"{resumedGoal} (confirmed contact: {pending.ActiveContact})";
                    }
                    request.Goal = resumedGoal;
                    request.Confirm = true;
                    if (string.IsNullOrWhiteSpace(request.InputChannel) || request.InputChannel == "text")
                        request.InputChannel = string.IsNullOrWhiteSpace(pending.ReplyChannel) ? "text" : pending.ReplyChannel;

                    var enableContinue = pending.WantsContinueChat || replyGrantsContinue;
                    if (enableContinue)
                    {
                        var now = DateTime.UtcNow;
                        session.ContinueChat = new ActiveChatPermission
                        {
                            ContactName = string.IsNullOrWhiteSpace(pending.ActiveContact) ? "*" : pending.ActiveContact.Trim(),
                            AppName = pending.ActiveApp?.Trim() ?? string.Empty,
                            GrantedAtUtc = now,
                            ExpiresAtUtc = now.Add(ActiveChatPermission.DefaultDuration)
                        };
                    }

                    session.Pending = null;
                    var note = enableContinue
                        ? $"Confirmed and enabled continue-chat permission for '{session.ContinueChat!.ContactName}' (30m, single-chat scope)."
                        : $"Confirmed and resumed '{pending.OriginalGoal}'.";
                    return new FollowUpResolution(false, note);
                }
                // User gave a brand new command instead of answering confirmation.
                session.Pending = null;
                return new FollowUpResolution(false, null);
            }

            case "NeedsArguments":
                request.Goal = $"{pending.OriginalGoal} {reply}";
                if (pending.AlreadyConfirmed)
                    request.Confirm = true;
                session.Pending = null;
                return new FollowUpResolution(false, $"Resumed '{pending.OriginalGoal}' with '{reply}'.");

            case "NeedsClarification":
            {
                if (Affirmative.IsMatch(normalizedReply))
                {
                    request.Goal = $"{pending.OriginalGoal} — user confirmed: proceed.";
                    request.Confirm = true;
                    session.Pending = null;
                    return new FollowUpResolution(false, $"Approved and resumed '{pending.OriginalGoal}'.");
                }
                var chosen = reply;
                if (int.TryParse(reply, out var num) && num >= 1 && num <= pending.Candidates.Count)
                    chosen = pending.Candidates[num - 1];
                request.Goal = $"{pending.OriginalGoal} ({chosen})";
                if (pending.AlreadyConfirmed)
                    request.Confirm = true;
                session.Pending = null;
                return new FollowUpResolution(false, $"Resumed '{pending.OriginalGoal}' with choice '{chosen}'.");
            }

            default:
                session.Pending = null;
                return new FollowUpResolution(false, null);
        }
    }
}
