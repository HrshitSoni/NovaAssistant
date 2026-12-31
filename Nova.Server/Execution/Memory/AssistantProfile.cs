using System.Globalization;
using System.Text.RegularExpressions;

namespace Nova.Server.Execution.Memory;

/// <summary>
/// Manages the user's customizable assistant name (default "Nova") persisted in <see cref="IMemoryStore"/>,
/// plus natural-language voice/text rename command parsing ("I will address you as Rain",
/// "call yourself Jarvis", "change your name to Luna", "reset your name").
/// </summary>
public static class AssistantProfile
{
    public const string DefaultName = "Nova";
    public const string MemoryKey = "assistant_name";

    private static readonly Regex ResetNamePattern = new(
        @"^\s*(?:please\s+)?(?:reset|restore|change\s+back)\s+(?:your\s+|the\s+|assistant\s+)?name(?:\s+(?:back\s+)?to\s+(?:default|nova))?\s*[\.\!\?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RenamePattern = new(
        @"^\s*(?:(?:from\s+now\s+on|starting\s+now|hey|ok|okay|please|aaj\s+se|ab\s+se)\s+)*" +
        @"(?:" +
            @"(?:i(?:['’]ll|\s+will|\s+am\s+going\s+to|\s+wanna|\s+want\s+to)\s+|let\s+me\s+)?(?:address|call|refer\s+to)\s+you\s+(?:as\s+)?|" +
            @"(?:change|set|update)\s+(?:your|the\s+assistant'?s?)\s+name\s+(?:back\s+)?to\s+|" +
            @"rename\s+(?:yourself|you)\s+(?:to|as)\s+|" +
            @"(?:your\s+(?:new\s+)?name\s+(?:is|will\s+be|shall\s+be)(?:\s+now)?|you\s+are\s+now\s+(?:named|called))\s+|" +
            @"(?:tumhara|tera|aapka)\s+(?:naya\s+)?naam\s+(?:ab\s+)?(?:hai\s+)?|" +
            @"(?:main|mai|hum)\s+(?:tumhe|tujhe|aapko)\s+" +
        @")(?<name>[A-Za-z][A-Za-z0-9'\- ]{0,28}?)\s*(?:from\s+now\s+on|hai|hoga|hogi|rakh\s+do|rakho|bulaunga|bulaungi|bolunga|bolungi)?[\.\!\?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> AssistantNameKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        MemoryKey,
        "assistant name",
        "preferred_name",
        "preferred name",
        "your_name",
        "your name",
        "wake_word",
        "wake_name",
        "bot_name"
    };

    public static bool IsAssistantNameKey(string? key) =>
        !string.IsNullOrWhiteSpace(key) && AssistantNameKeys.Contains(key.Trim());

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "stop", "quit", "cancel", "abort", "exit", "yes", "no", "ok", "okay", "continue",
        "me", "you", "it", "this", "that", "something", "anything", "nothing", "assistant",
        "default", "back", "now", "here", "there", "please"
    };

    public static async Task<string> GetNameAsync(IMemoryStore? memory, CancellationToken ct = default)
    {
        if (memory is null) return DefaultName;
        var entries = await memory.ListAsync(ct);
        var entry = entries.FirstOrDefault(e => e.Key.Equals(MemoryKey, StringComparison.OrdinalIgnoreCase))
                    ?? entries.FirstOrDefault(e => e.Key.Equals("preferred_name", StringComparison.OrdinalIgnoreCase));
        return NormalizeValidName(entry?.Value) ?? DefaultName;
    }

    public static async Task<string> SetNameAsync(IMemoryStore? memory, string? requestedName, CancellationToken ct = default)
    {
        var clean = NormalizeValidName(requestedName)
            ?? throw new ArgumentException("Please choose a valid 1-2 word name (letters/numbers, 2-24 characters).");
        if (memory is not null)
        {
            await memory.SetAsync(MemoryKey, clean, "preference", ct);
            // Keep legacy preferred_name in sync if it exists so older memory entries never override a rename/reset.
            var entries = await memory.ListAsync(ct);
            if (entries.Any(e => e.Key.Equals("preferred_name", StringComparison.OrdinalIgnoreCase)))
                await memory.SetAsync("preferred_name", clean, "preference", ct);
        }
        return clean;
    }

    public static bool TryParseRenameCommand(string? goal, out string newName, out bool isReset)
    {
        newName = string.Empty;
        isReset = false;
        if (string.IsNullOrWhiteSpace(goal)) return false;

        var trimmed = goal.Trim();
        if (ResetNamePattern.IsMatch(trimmed))
        {
            newName = DefaultName;
            isReset = true;
            return true;
        }

        var match = RenamePattern.Match(trimmed);
        if (!match.Success) return false;

        var raw = match.Groups["name"].Value.Trim();
        // Trim accidental trailing filler phrases ("Rain instead", "Rain please", "Sophie hai")
        raw = Regex.Replace(raw, @"\s+(?:instead|please|now|only|hai|hoga|hogi|rakh\s+do|rakho|bulaunga|bulaungi|bolunga|bolungi)$", string.Empty, RegexOptions.IgnoreCase).Trim();
        var valid = NormalizeValidName(raw);
        if (valid is null) return false;

        newName = valid;
        isReset = valid.Equals(DefaultName, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    public static string? NormalizeValidName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Trim().Trim('"', '\'', '“', '”', '.', '!', '?', ',', ';', ':');
        clean = Regex.Replace(clean, @"\s+", " ").Trim();
        if (clean.Length < 2 || clean.Length > 24) return null;

        var words = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || words.Length > 2) return null;
        if (words.Length == 1 && ReservedNames.Contains(words[0])) return null;
        if (!words.All(w => Regex.IsMatch(w, @"^[A-Za-z][A-Za-z0-9'\-]*$"))) return null;

        // Title-case cleanly while preserving existing internal caps like "Jarvis" / "AI" / "Nova"
        var formatted = words.Select(w =>
            char.IsUpper(w[0])
                ? w
                : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(w.ToLowerInvariant()));
        return string.Join(" ", formatted);
    }
}
