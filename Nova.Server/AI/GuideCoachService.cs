using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nova.Server.AI.Agent.Engine;

namespace Nova.Server.AI;

public sealed record GuideStepRequest(
    string? SessionId,
    string? Goal,
    string? DeviceId = null,
    bool Force = false);

public sealed record GuideStepResponse(
    bool Success,
    string SessionId,
    string Status, // step | waiting | done | stopped | error
    bool Done,
    bool Changed,
    int StepNumber,
    string Instruction,
    string App,
    string? Error = null);

/// <summary>
/// Read-only live screen coaching engine ("Guide Me" mode).
///
/// Never clicks, types, or switches apps. Instead:
///   1. Captures an ephemeral resized screenshot + 36x24 pixel fingerprint from Nova.MacAgent.
///   2. Runs a zero-LLM local pixel/app change check when polling so idle screens cost 0 tokens.
///   3. When the user advances on screen (or asks for the first/next step), calls the multimodal
///      vision model to give ONE concise, spatial instruction (1-2 spoken sentences) based on
///      what is visibly on screen right now.
///   4. Always deletes the ephemeral screenshot immediately in <c>finally</c>.
/// </summary>
public sealed class GuideCoachService
{
    public const int MaxStepsPerSession = 15;
    public static readonly TimeSpan MaxSessionDuration = TimeSpan.FromMinutes(5);
    public const double ChangeThreshold = 0.032; // 3.2% mean RGB diff (ignores clock & blinking cursor)

    private static readonly Regex GuideIntentRegex = new(
        @"^(?:please\s+)?(?:guide\s+me|walk\s+me\s+through|coach\s+me|teach\s+me\s+how\s+to|tell\s+me\s+how\s+(?:can\s+i|to)\b.*\b(?:screen|step\s+by\s+step|guide)|show\s+me\s+how\s+to\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const string GuideSystemPrompt = """
You are Nova in READ-ONLY Live Screen Guide mode. You NEVER perform actions yourself — the user is driving the Mac while you watch their screen and coach them one step at a time.

Rules:
1. Look closely at the attached live screenshot and current foreground app.
2. Give ONLY the SINGLE next concrete, spatial action the user should do right now, in 1-2 short natural spoken sentences (for example: "Click the green WhatsApp icon in your Dock at the bottom." or "Click the Search bar near the top-left of WhatsApp and type the person's name.").
3. Be spatial and specific: mention left/right/top/bottom, icon color/shape, or visible button/field labels so the user finds it immediately.
4. NEVER list all future steps at once — just the ONE step visible right now.
5. Do NOT repeat the exact same instruction unless the user hasn't moved yet (if the screen still needs the same step, set "unchanged": true).
6. If the user's goal is already visibly completed on screen, set "done": true and give a short 1-sentence confirmation.
7. Reply ONLY with a single JSON object (no markdown fences):
{"done": false, "unchanged": false, "instruction": "Your single concise spoken step here."}
""";

    private sealed class GuideSession
    {
        public string SessionId { get; init; } = string.Empty;
        public string Goal { get; set; } = string.Empty;
        public DateTime StartedAtUtc { get; init; } = DateTime.UtcNow;
        public int StepNumber { get; set; }
        public string LastApp { get; set; } = string.Empty;
        public byte[]? LastThumb { get; set; }
        public string LastInstruction { get; set; } = string.Empty;
        public List<string> History { get; } = new();
    }

    private readonly IDeviceCommandGateway _gateway;
    private readonly IChatModelProvider _visionModel;
    private readonly ConcurrentDictionary<string, GuideSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public GuideCoachService(IDeviceCommandGateway gateway, IChatModelProvider visionModel)
    {
        _gateway = gateway;
        _visionModel = visionModel;
    }

    public static bool IsGuideRequest(string? text)
    {
        var t = (text ?? string.Empty).Trim();
        if (t.Length == 0) return false;
        if (GuideIntentRegex.IsMatch(t)) return true;
        var low = t.ToLowerInvariant();
        return low.Contains("guide me", StringComparison.Ordinal) ||
               low.Contains("walk me through", StringComparison.Ordinal) ||
               low.Contains("keep inspecting my screen", StringComparison.Ordinal) ||
               (low.Contains("tell me how") && (low.Contains("guide") || low.Contains("not do my work") || low.Contains("step by step")));
    }

    public bool StopSession(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        return _sessions.TryRemove(sessionId.Trim(), out _);
    }

    public async Task<GuideStepResponse> NextStepAsync(
        GuideStepRequest request,
        string resolvedDeviceId,
        CancellationToken ct = default)
    {
        var sid = string.IsNullOrWhiteSpace(request.SessionId)
            ? Guid.NewGuid().ToString("N")[..10]
            : request.SessionId.Trim();

        var session = _sessions.GetOrAdd(sid, _ => new GuideSession
        {
            SessionId = sid,
            Goal = (request.Goal ?? string.Empty).Trim()
        });

        if (!string.IsNullOrWhiteSpace(request.Goal) && string.IsNullOrWhiteSpace(session.Goal))
            session.Goal = request.Goal.Trim();

        if (string.IsNullOrWhiteSpace(session.Goal))
            return new GuideStepResponse(false, sid, "error", false, false, session.StepNumber, string.Empty, string.Empty, "Guide mode requires a goal.");

        if (DateTime.UtcNow - session.StartedAtUtc > MaxSessionDuration || session.StepNumber >= MaxStepsPerSession)
        {
            _sessions.TryRemove(sid, out _);
            return new GuideStepResponse(
                true, sid, "done", true, false, session.StepNumber,
                "Guide session reached its safety limit. Ask again anytime if you need more steps.",
                session.LastApp);
        }

        if (string.IsNullOrWhiteSpace(resolvedDeviceId))
            return new GuideStepResponse(false, sid, "error", false, false, session.StepNumber, string.Empty, string.Empty, "No Mac agent is connected.");

        var cap = await _gateway.SendAsync(resolvedDeviceId, "mac.capture_guide_frame", new Dictionary<string, string>(), ct);
        if (!cap.Success || string.IsNullOrWhiteSpace(cap.Message))
            return new GuideStepResponse(false, sid, "error", false, false, session.StepNumber, string.Empty, string.Empty, $"Screen capture failed: {cap.Message}");

        string? imagePath = null;
        string fgApp = string.Empty;
        byte[]? thumb = null;

        try
        {
            using var doc = JsonDocument.Parse(cap.Message);
            var root = doc.RootElement;
            if (root.TryGetProperty("success", out var okEl) && okEl.ValueKind != JsonValueKind.True)
            {
                var err = root.TryGetProperty("error", out var e) ? e.GetString() : "Capture failed.";
                return new GuideStepResponse(false, sid, "error", false, false, session.StepNumber, string.Empty, string.Empty, err);
            }
            imagePath = root.TryGetProperty("path", out var p) ? p.GetString() : null;
            fgApp = root.TryGetProperty("app", out var a) ? (a.GetString() ?? string.Empty) : string.Empty;
            var thumbB64 = root.TryGetProperty("thumbBase64", out var tb) ? tb.GetString() : null;
            if (!string.IsNullOrWhiteSpace(thumbB64))
            {
                try { thumb = Convert.FromBase64String(thumbB64); } catch { }
            }

            if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
                return new GuideStepResponse(false, sid, "error", false, false, session.StepNumber, string.Empty, fgApp, "Ephemeral guide frame missing on disk.");

            var isFirstStep = session.StepNumber == 0;
            var appChanged = !string.Equals(fgApp, session.LastApp, StringComparison.OrdinalIgnoreCase);
            var pixelDiff = ComputeThumbnailDiff(session.LastThumb, thumb);
            var screenChanged = isFirstStep || appChanged || pixelDiff >= ChangeThreshold;

            // Zero-token fast path while polling: if the user hasn't acted yet, do NOT call the vision model!
            if (!request.Force && !screenChanged)
            {
                return new GuideStepResponse(
                    true, sid, "waiting", false, false, session.StepNumber,
                    session.LastInstruction, fgApp);
            }

            session.LastApp = fgApp;
            session.LastThumb = thumb;

            var historyBlock = session.History.Count == 0
                ? "(none yet — this is step 1)"
                : string.Join("\n", session.History.TakeLast(6).Select((h, i) => $"- {h}"));

            var userPrompt =
                $"User's goal: {session.Goal}\n" +
                $"Current foreground app: {(string.IsNullOrWhiteSpace(fgApp) ? "(unknown)" : fgApp)}\n" +
                $"Previous instructions already given:\n{historyBlock}\n\n" +
                "Inspect the attached live screenshot and return the SINGLE next concrete step in JSON.";

            var rawReply = await _visionModel.GetResponseAsync(GuideSystemPrompt, userPrompt, imagePath, ct);
            var (done, unchanged, instruction) = ParseGuideReply(rawReply);

            if (string.IsNullOrWhiteSpace(instruction))
            {
                return new GuideStepResponse(
                    true, sid, "waiting", false, false, session.StepNumber,
                    session.LastInstruction, fgApp);
            }

            if (!request.Force && unchanged && !done &&
                string.Equals(instruction.Trim(), session.LastInstruction.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return new GuideStepResponse(
                    true, sid, "waiting", false, false, session.StepNumber,
                    session.LastInstruction, fgApp);
            }

            session.StepNumber++;
            session.LastInstruction = instruction;
            session.History.Add($"Step {session.StepNumber}: {instruction}");

            if (done)
                _sessions.TryRemove(sid, out _);

            return new GuideStepResponse(
                true,
                sid,
                done ? "done" : "step",
                done,
                true,
                session.StepNumber,
                instruction,
                fgApp);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new GuideStepResponse(false, sid, "error", false, false, session.StepNumber, string.Empty, fgApp, ex.Message);
        }
        finally
        {
            // Privacy invariant: always delete the ephemeral screenshot immediately.
            try { if (!string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath)) File.Delete(imagePath); } catch { }
        }
    }

    /// <summary>
    /// Computes normalized mean RGB pixel difference (0.0..1.0) between two 36x24 BMP pixel arrays,
    /// skipping the top ~10% rows (macOS menu bar clock/status icons) to avoid false triggers.
    /// </summary>
    internal static double ComputeThumbnailDiff(byte[]? a, byte[]? b)
    {
        if (a is null || b is null || a.Length == 0 || b.Length == 0 || a.Length != b.Length)
            return 1.0;

        // BMP rows are bottom-up, so the last ~10% of bytes correspond to the top macOS menu bar.
        var usableLen = (int)(a.Length * 0.90);
        if (usableLen <= 0) return 1.0;

        long totalDiff = 0;
        for (var i = 0; i < usableLen; i++)
            totalDiff += Math.Abs(a[i] - b[i]);

        return totalDiff / (usableLen * 255.0);
    }

    internal static (bool Done, bool Unchanged, string Instruction) ParseGuideReply(string raw)
    {
        var cleaned = Regex.Replace(raw ?? string.Empty, @"<think>.*?</think>", string.Empty, RegexOptions.Singleline | RegexOptions.IgnoreCase).Trim();
        var start = cleaned.IndexOf('{');
        var end = cleaned.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            var json = cleaned[start..(end + 1)];
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var done = root.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.True;
                var unchanged = root.TryGetProperty("unchanged", out var u) && u.ValueKind == JsonValueKind.True;
                var instr = root.TryGetProperty("instruction", out var ins) && ins.ValueKind == JsonValueKind.String
                    ? (ins.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                if (!string.IsNullOrWhiteSpace(instr))
                    return (done, unchanged, instr);
            }
            catch (JsonException) { }
        }

        // Fallback: plain-text instruction
        return (false, false, cleaned.Trim('"', ' ', '\n', '\r'));
    }
}
