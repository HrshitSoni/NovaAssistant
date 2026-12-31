using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;

namespace Nova.Server.Execution.Contacts;

public sealed class ContactRecord
{
    public string Name { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public List<string> Phones { get; set; } = new();
    public List<string> Emails { get; set; } = new();
    public string Source { get; set; } = "local";
}

public sealed class ContactBookSnapshot
{
    public DateTime SyncedAtUtc { get; set; } = DateTime.UtcNow;
    public string Source { get; set; } = string.Empty;
    public List<ContactRecord> Contacts { get; set; } = new();
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ContactResolutionKind
{
    Exact,
    Ambiguous,
    NotFound,
    NotSynced
}

public sealed record ContactResolution(
    ContactResolutionKind Kind,
    string Query,
    ContactRecord? Matched,
    IReadOnlyList<ContactRecord> Candidates,
    string Message);

public interface IContactBook
{
    Task<ContactBookSnapshot> GetSnapshotAsync(CancellationToken ct = default);
    Task<ContactResolution> ResolveAsync(string query, IReadOnlyList<MemoryEntry>? aliases = null, CancellationToken ct = default);
    Task<(bool Ok, int Count, string Message)> SyncFromMacAsync(string deviceId, IDeviceCommandGateway gateway, CancellationToken ct = default);
    Task<(bool Ok, int Count, string Message)> ImportGoogleCsvAsync(string csvContent, CancellationToken ct = default);
    Task SaveContactsAsync(IEnumerable<ContactRecord> contacts, string source, bool merge = false, CancellationToken ct = default);
}

/// <summary>
/// Local, privacy-preserving contact book synced from macOS Contacts (including Gmail/Google
/// Contacts synced in macOS Internet Accounts) and/or Google Contacts CSV exports.
///
/// Filtering and fuzzy resolution run 100% deterministically in C# code — the full contact list
/// is NEVER sent into LLM prompts. Only a single matched contact (or a short ambiguity list for
/// user clarification) is ever returned.
/// </summary>
public sealed class FileContactBook : IContactBook
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileContactBook(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(AppContext.BaseDirectory, "Knowledge", "Contacts", "contacts.json");
    }

    public async Task<ContactBookSnapshot> GetSnapshotAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await LoadUnlockedAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ContactResolution> ResolveAsync(
        string query,
        IReadOnlyList<MemoryEntry>? aliases = null,
        CancellationToken ct = default)
    {
        var snapshot = await GetSnapshotAsync(ct);
        return ResolveDeterministic(query, snapshot.Contacts, aliases);
    }

    public async Task<(bool Ok, int Count, string Message)> SyncFromMacAsync(
        string deviceId,
        IDeviceCommandGateway gateway,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return (false, 0, "No online Mac agent is connected.");

        var res = await gateway.SendAsync(deviceId, "mac.sync_contacts", new Dictionary<string, string>(), ct);
        if (!res.Success || string.IsNullOrWhiteSpace(res.Message))
            return (false, 0, $"macOS Contacts sync failed: {res.Message}");

        try
        {
            using var doc = JsonDocument.Parse(res.Message);
            var root = doc.RootElement;
            if (root.TryGetProperty("success", out var okEl) && okEl.ValueKind != JsonValueKind.True)
            {
                var err = root.TryGetProperty("error", out var e) ? e.GetString() : "Unknown Contacts error.";
                return (false, 0, err ?? "Contacts sync failed.");
            }

            var list = new List<ContactRecord>();
            if (root.TryGetProperty("contacts", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var name = item.TryGetProperty("name", out var np) ? np.GetString()?.Trim() ?? string.Empty : string.Empty;
                    var nick = item.TryGetProperty("nickname", out var nkp) ? nkp.GetString()?.Trim() ?? string.Empty : string.Empty;
                    if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(nick)) continue;

                    var phones = ReadStringList(item, "phones");
                    var emails = ReadStringList(item, "emails");
                    list.Add(new ContactRecord
                    {
                        Name = string.IsNullOrWhiteSpace(name) ? nick : name,
                        Nickname = nick,
                        Phones = phones,
                        Emails = emails,
                        Source = "macos-contacts"
                    });
                }
            }

            await SaveContactsAsync(list, "macos-contacts", merge: true, ct);
            return (true, list.Count, $"Synced {list.Count} contact(s) from macOS Contacts (including Gmail/iCloud synced accounts).");
        }
        catch (JsonException ex)
        {
            return (false, 0, $"Could not parse synced contacts: {ex.Message}");
        }
    }

    public async Task<(bool Ok, int Count, string Message)> ImportGoogleCsvAsync(string csvContent, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(csvContent))
            return (false, 0, "CSV content is empty.");

        var parsed = ParseGoogleContactsCsv(csvContent);
        if (parsed.Count == 0)
            return (false, 0, "No valid contacts were found in that Google Contacts CSV.");

        await SaveContactsAsync(parsed, "google-csv", merge: true, ct);
        return (true, parsed.Count, $"Imported {parsed.Count} contact(s) from Google Contacts CSV.");
    }

    public async Task SaveContactsAsync(
        IEnumerable<ContactRecord> contacts,
        string source,
        bool merge = false,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var existing = merge ? (await LoadUnlockedAsync(ct)).Contacts : new List<ContactRecord>();
            var byKey = new Dictionary<string, ContactRecord>(StringComparer.OrdinalIgnoreCase);

            static string ContactKey(ContactRecord c)
            {
                var n = Normalize(c.Name);
                var p = c.Phones.FirstOrDefault() is { } ph ? DigitsOnly(ph) : string.Empty;
                return !string.IsNullOrWhiteSpace(n) ? $"{n}|{p}" : p;
            }

            foreach (var c in existing)
            {
                var key = ContactKey(c);
                if (!string.IsNullOrWhiteSpace(key)) byKey[key] = c;
            }

            foreach (var c in contacts)
            {
                if (string.IsNullOrWhiteSpace(c.Name) && string.IsNullOrWhiteSpace(c.Nickname)) continue;
                var clean = new ContactRecord
                {
                    Name = (string.IsNullOrWhiteSpace(c.Name) ? (c.Nickname ?? string.Empty) : c.Name).Trim(),
                    Nickname = (c.Nickname ?? string.Empty).Trim(),
                    Phones = (c.Phones ?? new()).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    Emails = (c.Emails ?? new()).Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    Source = string.IsNullOrWhiteSpace(c.Source) ? source : c.Source
                };
                var key = ContactKey(clean);
                if (!string.IsNullOrWhiteSpace(key))
                    byKey[key] = clean;
            }

            var snapshot = new ContactBookSnapshot
            {
                SyncedAtUtc = DateTime.UtcNow,
                Source = source,
                Contacts = byKey.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList()
            };

            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var tmp = _filePath + ".tmp";
            await using (var fs = File.Create(tmp))
                await JsonSerializer.SerializeAsync(fs, snapshot, RecipeJson.Options, ct);
            File.Move(tmp, _filePath, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Pure deterministic contact matcher: exact > alias > all-words > single-word > Levenshtein fuzzy > prefix.
    /// Zero LLM involvement; full contact book stays strictly inside C# code.
    /// </summary>
    public static ContactResolution ResolveDeterministic(
        string rawQuery,
        IReadOnlyList<ContactRecord> contacts,
        IReadOnlyList<MemoryEntry>? aliases = null)
    {
        var query = (rawQuery ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(query))
            return new ContactResolution(ContactResolutionKind.NotFound, query, null, Array.Empty<ContactRecord>(), "Contact name is empty.");

        if (contacts.Count == 0)
            return new ContactResolution(ContactResolutionKind.NotSynced, query, null, Array.Empty<ContactRecord>(),
                "No contacts are synced yet. Run 'nova contacts sync' (or 'nova contacts import <google.csv>') to sync your contacts.");

        // Expand any saved personal memory aliases (e.g. "mamma" -> "Mumma", "mom" -> "Mumma").
        var candidateQueries = new List<string> { query };
        var normQuery = Normalize(query);
        if (aliases is { Count: > 0 })
        {
            foreach (var mem in aliases)
            {
                if (string.IsNullOrWhiteSpace(mem.Key) || string.IsNullOrWhiteSpace(mem.Value)) continue;
                var mk = Normalize(mem.Key);
                if (mk == normQuery || (mk.Length >= 3 && normQuery.Length >= 3 && Levenshtein(mk, normQuery) <= 1))
                {
                    if (!candidateQueries.Contains(mem.Value.Trim(), StringComparer.OrdinalIgnoreCase))
                        candidateQueries.Add(mem.Value.Trim());
                }
            }
        }

        var scored = new List<(ContactRecord Contact, int Score)>();
        foreach (var contact in contacts)
        {
            var best = 0;
            foreach (var q in candidateQueries)
                best = Math.Max(best, ScoreContact(q, contact));
            if (best >= 74)
                scored.Add((contact, best));
        }

        if (scored.Count == 0)
            return new ContactResolution(ContactResolutionKind.NotFound, query, null, Array.Empty<ContactRecord>(),
                $"No synced contact matched '{query}'.");

        scored.Sort((a, b) => b.Score != a.Score
            ? b.Score.CompareTo(a.Score)
            : string.Compare(a.Contact.Name, b.Contact.Name, StringComparison.OrdinalIgnoreCase));

        var topScore = scored[0].Score;
        var close = scored
            .Where(s => topScore - s.Score <= 8)
            .Select(s => s.Contact)
            .Take(5)
            .ToList();

        if (close.Count == 1)
        {
            var matched = close[0];
            return new ContactResolution(ContactResolutionKind.Exact, query, matched, close, $"Matched contact '{matched.Name}'.");
        }

        // If exact full-name match beats partial matches (e.g. "Darshil" vs "Darshil New 2"), prefer exact match.
        if (topScore >= 98 && scored.Count > 1 && scored[1].Score < 98)
        {
            var matched = scored[0].Contact;
            return new ContactResolution(ContactResolutionKind.Exact, query, matched, new[] { matched }, $"Matched exact contact '{matched.Name}'.");
        }

        var listText = string.Join(", ", close.Select((c, i) => $"{i + 1}. {c.Name}"));
        return new ContactResolution(
            ContactResolutionKind.Ambiguous,
            query,
            null,
            close,
            $"Multiple contacts match '{query}': {listText}. Which one do you mean?");
    }

    internal static int ScoreContact(string query, ContactRecord contact)
    {
        var qNorm = Normalize(query);
        if (string.IsNullOrWhiteSpace(qNorm)) return 0;

        var nameNorm = Normalize(contact.Name);
        var nickNorm = Normalize(contact.Nickname);

        if (nameNorm == qNorm || (!string.IsNullOrWhiteSpace(nickNorm) && nickNorm == qNorm))
            return 100;

        // Phone digits lookup (last 10 digits)
        var qDigits = DigitsOnly(query);
        if (qDigits.Length >= 7)
        {
            var qTail = qDigits.Length > 10 ? qDigits[^10..] : qDigits;
            foreach (var ph in contact.Phones)
            {
                var pDigits = DigitsOnly(ph);
                if (pDigits.EndsWith(qTail, StringComparison.Ordinal))
                    return 99;
            }
        }

        var qTokens = Tokenize(qNorm);
        var nameTokens = Tokenize($"{nameNorm} {nickNorm}");
        if (qTokens.Length == 0 || nameTokens.Length == 0) return 0;

        // Multi-word query where every word matches a contact token exactly (e.g. "om choubey" -> "Om Choubey")
        if (qTokens.Length >= 2 && qTokens.All(qt => nameTokens.Any(nt => nt == qt)))
            return nameTokens.Length == qTokens.Length ? 100 : 96;

        // Multi-word query where every word fuzzy/phonetically matches a contact token
        // (e.g. "Pravin Kotharkar" <-> "Praveen Kotharkar Cg", "Sandip Sharma" <-> "Sandeep Sharma").
        if (qTokens.Length >= 2 && qTokens.All(qt => nameTokens.Any(nt => TokensFuzzyMatch(qt, nt))))
            return 92;

        // Single-word query matching an exact token (e.g. "jay" -> "Jay Sharma" & "Jay Patel" both score 90 -> Ambiguous!)
        if (qTokens.Length == 1 && nameTokens.Any(nt => nt == qTokens[0]))
            return 90;

        // Single-word phonetic/fuzzy token match (e.g. "pravin" <-> "praveen", "mamma" <-> "mumma")
        if (qTokens.Length == 1 && qTokens[0].Length >= 4 && nameTokens.Any(nt => TokensFuzzyMatch(qTokens[0], nt)))
            return 84;

        // Fuzzy phonetic/typo match on full name or single token (preserving first-letter compatibility so
        // distinct names like "Rohit Sharma" vs "Mohit Sharma" never falsely collide).
        if (qNorm.Length >= 4)
        {
            var maxDist = qNorm.Length >= 7 ? 2 : 1;
            if (!string.IsNullOrWhiteSpace(nameNorm) && CompatibleFirstLetter(nameNorm[0], qNorm[0]) &&
                Math.Abs(nameNorm.Length - qNorm.Length) <= maxDist && Levenshtein(nameNorm, qNorm) <= maxDist)
                return 84;
            if (!string.IsNullOrWhiteSpace(nickNorm) && CompatibleFirstLetter(nickNorm[0], qNorm[0]) &&
                Math.Abs(nickNorm.Length - qNorm.Length) <= maxDist && Levenshtein(nickNorm, qNorm) <= maxDist)
                return 84;
            if (qTokens.Length == 1 && nameTokens.Any(nt => nt.Length >= 4 && CompatibleFirstLetter(nt[0], qTokens[0][0]) &&
                Math.Abs(nt.Length - qTokens[0].Length) <= maxDist && Levenshtein(nt, qTokens[0]) <= maxDist))
                return 82;
        }

        // Prefix match on a contact token (>= 3 chars)
        if (qNorm.Length >= 3 && (nameNorm.StartsWith(qNorm, StringComparison.Ordinal) || nameTokens.Any(nt => nt.StartsWith(qNorm, StringComparison.Ordinal))))
            return 76;

        return 0;
    }

    public static List<ContactRecord> ParseGoogleContactsCsv(string csv)
    {
        var rows = ParseCsvRows(csv);
        if (rows.Count < 2) return new List<ContactRecord>();

        var header = rows[0].Select(h => h.Trim().TrimStart('\uFEFF')).ToList();
        int Col(params string[] names)
        {
            for (var i = 0; i < header.Count; i++)
            {
                if (names.Any(n => header[i].Equals(n, StringComparison.OrdinalIgnoreCase)))
                    return i;
            }
            return -1;
        }

        var idxName = Col("Name");
        var idxFirst = Col("First Name", "Given Name");
        var idxMiddle = Col("Middle Name", "Additional Name");
        var idxLast = Col("Last Name", "Family Name");
        var idxNick = Col("Nickname");
        var idxOrg = Col("Organization Name", "Organization 1 - Name");

        var phoneCols = new List<int>();
        var emailCols = new List<int>();
        for (var i = 0; i < header.Count; i++)
        {
            if (header[i].Contains("Phone", StringComparison.OrdinalIgnoreCase) && header[i].Contains("Value", StringComparison.OrdinalIgnoreCase))
                phoneCols.Add(i);
            else if ((header[i].Contains("E-mail", StringComparison.OrdinalIgnoreCase) || header[i].Contains("Email", StringComparison.OrdinalIgnoreCase)) &&
                     header[i].Contains("Value", StringComparison.OrdinalIgnoreCase))
                emailCols.Add(i);
        }

        static string Field(List<string> row, int idx) =>
            idx >= 0 && idx < row.Count ? row[idx].Trim() : string.Empty;

        var contacts = new List<ContactRecord>();
        for (var r = 1; r < rows.Count; r++)
        {
            var row = rows[r];
            var full = Field(row, idxName);
            if (string.IsNullOrWhiteSpace(full))
            {
                full = string.Join(" ", new[] { Field(row, idxFirst), Field(row, idxMiddle), Field(row, idxLast) }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
            }
            var nick = Field(row, idxNick);
            if (string.IsNullOrWhiteSpace(full)) full = Field(row, idxOrg);
            if (string.IsNullOrWhiteSpace(full)) full = nick;
            if (string.IsNullOrWhiteSpace(full)) continue;

            var phones = new List<string>();
            foreach (var pc in phoneCols)
            {
                var raw = Field(row, pc);
                if (string.IsNullOrWhiteSpace(raw)) continue;
                foreach (var part in raw.Split(":::", StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = part.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed)) phones.Add(trimmed);
                }
            }

            var emails = new List<string>();
            foreach (var ec in emailCols)
            {
                var raw = Field(row, ec);
                if (string.IsNullOrWhiteSpace(raw)) continue;
                foreach (var part in raw.Split(":::", StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = part.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed)) emails.Add(trimmed);
                }
            }

            contacts.Add(new ContactRecord
            {
                Name = full,
                Nickname = nick,
                Phones = phones.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Emails = emails.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Source = "google-csv"
            });
        }
        return contacts;
    }

    private static List<List<string>> ParseCsvRows(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else inQuotes = false;
                }
                else cell.Append(ch);
            }
            else
            {
                if (ch == '"') inQuotes = true;
                else if (ch == ',') { row.Add(cell.ToString()); cell.Clear(); }
                else if (ch == '\r') { /* skip */ }
                else if (ch == '\n')
                {
                    row.Add(cell.ToString()); cell.Clear();
                    if (row.Any(c => !string.IsNullOrWhiteSpace(c))) rows.Add(row);
                    row = new List<string>();
                }
                else cell.Append(ch);
            }
        }
        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            if (row.Any(c => !string.IsNullOrWhiteSpace(c))) rows.Add(row);
        }
        return rows;
    }

    private async Task<ContactBookSnapshot> LoadUnlockedAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath))
            return new ContactBookSnapshot();
        try
        {
            await using var fs = File.OpenRead(_filePath);
            return await JsonSerializer.DeserializeAsync<ContactBookSnapshot>(fs, RecipeJson.Options, ct)
                   ?? new ContactBookSnapshot();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return new ContactBookSnapshot();
        }
    }

    private static List<string> ReadStringList(JsonElement obj, string prop)
    {
        var list = new List<string>();
        if (!obj.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                list.Add(item.GetString()!.Trim());
        }
        return list;
    }

    internal static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var clean = Regex.Replace(value.ToLowerInvariant(), @"[\u200E\u200F\u200B\uFEFF]", "");
        clean = Regex.Replace(clean, @"[^a-z0-9\s]+", " ");
        return Regex.Replace(clean, @"\s+", " ").Trim();
    }

    internal static string DigitsOnly(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
            if (char.IsDigit(ch)) sb.Append(ch);
        return sb.ToString();
    }

    internal static string[] Tokenize(string normalized) =>
        normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Normalizes common phonetic spelling variants (ee/i, oo/u, aa/a, ph/f, ck/k, w/v, double letters)
    /// so names like "Pravin"/"Praveen", "Sandip"/"Sandeep", "Pooja"/"Puja" match reliably in code
    /// without colliding distinct names.
    /// </summary>
    internal static string PhoneticKey(string token)
    {
        if (string.IsNullOrEmpty(token)) return string.Empty;
        var s = token.ToLowerInvariant()
            .Replace("ee", "i")
            .Replace("ea", "i")
            .Replace("oo", "u")
            .Replace("aa", "a")
            .Replace("ph", "f")
            .Replace("ck", "k")
            .Replace("w", "v");
        var sb = new StringBuilder(s.Length);
        char prev = '\0';
        foreach (var ch in s)
        {
            if (ch == prev) continue;
            sb.Append(ch);
            prev = ch;
        }
        return sb.ToString();
    }

    internal static bool TokensFuzzyMatch(string qToken, string candidateToken)
    {
        if (string.IsNullOrEmpty(qToken) || string.IsNullOrEmpty(candidateToken)) return false;
        if (qToken == candidateToken) return true;
        if (!CompatibleFirstLetter(qToken[0], candidateToken[0])) return false;
        if (qToken.Length >= 4 && candidateToken.Length >= 4 && PhoneticKey(qToken) == PhoneticKey(candidateToken))
            return true;
        if (qToken.Length >= 3 && candidateToken.Length >= 3)
        {
            var maxDist = (qToken.Length >= 6 && candidateToken.Length >= 6) ? 2 : 1;
            if (Math.Abs(qToken.Length - candidateToken.Length) <= maxDist && Levenshtein(qToken, candidateToken) <= maxDist)
                return true;
        }
        return false;
    }

    private static bool CompatibleFirstLetter(char a, char b)
    {
        if (a == b) return true;
        return (a, b) switch
        {
            ('c', 'k') or ('k', 'c') => true,
            ('f', 'p') or ('p', 'f') => true,
            ('v', 'w') or ('w', 'v') => true,
            ('s', 'z') or ('z', 's') => true,
            ('s', 'c') or ('c', 's') => true,
            ('i', 'e') or ('e', 'i') => true,
            ('a', 'e') or ('e', 'a') => true,
            ('j', 'g') or ('g', 'j') => true,
            _ => false
        };
    }

    internal static int Levenshtein(string a, string b)
    {
        if (a == b) return 0;
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[b.Length];
    }
}
