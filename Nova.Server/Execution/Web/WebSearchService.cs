using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nova.Server.Execution.Web;

public sealed record WebSearchResult(string Title, string Url, string Snippet);

public sealed record WebSearchResponse(
    bool Ok,
    string Provider,
    string Query,
    IReadOnlyList<WebSearchResult> Results,
    string? Error = null)
{
    public string FormatSummary(int maxItems = 3)
    {
        if (!Ok || Results.Count == 0)
            return Error ?? $"No search results found for '{Query}'.";

        var lines = new List<string>();
        foreach (var item in Results.Take(maxItems))
        {
            var snippet = string.IsNullOrWhiteSpace(item.Snippet) ? item.Url : item.Snippet;
            lines.Add($"- {item.Title}: {snippet} ({item.Url})");
        }
        return string.Join("\n", lines);
    }
}

public interface IWebSearchService
{
    Task<WebSearchResponse> SearchAsync(string query, int maxResults = 5, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves a bare website/service name (e.g. "codeforces") to its real homepage URL
    /// from live search results without guessing a TLD or hardcoding a site list.
    /// </summary>
    Task<string?> ResolveOfficialUrlAsync(string siteName, CancellationToken cancellationToken = default);
}

/// <summary>
/// Headless web search service.
/// Uses BRAVE_SEARCH_API_KEY or TAVILY_API_KEY when configured, and falls back to
/// DuckDuckGo HTML / Instant Answer with zero API-key setup required.
/// </summary>
public sealed class WebSearchService : IWebSearchService
{
    private readonly HttpClient _http;
    private readonly IConfiguration? _config;

    public WebSearchService(HttpClient http, IConfiguration? config = null)
    {
        _http = http;
        _config = config;
        if (!_http.DefaultRequestHeaders.UserAgent.Any())
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("NovaAssistant/1.0 (+https://localhost)");
    }

    public async Task<WebSearchResponse> SearchAsync(
        string query,
        int maxResults = 5,
        CancellationToken cancellationToken = default)
    {
        query = (query ?? string.Empty).Trim();
        if (query.Length == 0)
            return new WebSearchResponse(false, "none", query, Array.Empty<WebSearchResult>(), "Search query cannot be empty.");

        var limit = Math.Clamp(maxResults, 1, 10);

        var braveKey = _config?["Search:BraveApiKey"] ?? Environment.GetEnvironmentVariable("BRAVE_SEARCH_API_KEY");
        if (!string.IsNullOrWhiteSpace(braveKey))
        {
            var brave = await SearchBraveAsync(query, limit, braveKey, cancellationToken);
            if (brave.Ok && brave.Results.Count > 0) return brave;
        }

        var tavilyKey = _config?["Search:TavilyApiKey"] ?? Environment.GetEnvironmentVariable("TAVILY_API_KEY");
        if (!string.IsNullOrWhiteSpace(tavilyKey))
        {
            var tavily = await SearchTavilyAsync(query, limit, tavilyKey, cancellationToken);
            if (tavily.Ok && tavily.Results.Count > 0) return tavily;
        }

        var ddgInstant = await SearchDuckDuckGoInstantAsync(query, limit, cancellationToken);
        if (ddgInstant.Ok && ddgInstant.Results.Count > 0) return ddgInstant;

        var wiki = await SearchWikipediaApiAsync(query, limit, cancellationToken);
        if (wiki.Ok && wiki.Results.Count > 0) return wiki;

        return new WebSearchResponse(
            false,
            wiki.Provider,
            query,
            Array.Empty<WebSearchResult>(),
            "No search results returned. For full web search across all sites, export BRAVE_SEARCH_API_KEY or TAVILY_API_KEY.");
    }

    private static readonly string[] AggregatorHostMarkers =
    {
        "wikipedia.", "wikimedia.", "britannica.", "fandom.", "wikia.",
        "reddit.", "quora.", "facebook.", "pinterest.", "duckduckgo."
    };

    public async Task<string?> ResolveOfficialUrlAsync(string siteName, CancellationToken cancellationToken = default)
    {
        var cleaned = (siteName ?? string.Empty).Trim();
        if (cleaned.Length < 2) return null;

        var response = await SearchAsync(cleaned + " official website", maxResults: 5, cancellationToken);
        if (!response.Ok || response.Results.Count == 0) return null;

        return PickConfidentOfficialUrl(cleaned, response.Results);
    }

    internal static string? PickConfidentOfficialUrl(string siteName, IReadOnlyList<WebSearchResult> results)
    {
        var cleaned = (siteName ?? string.Empty).Trim();
        if (cleaned.Length < 2 || results.Count == 0) return null;

        var tokens = Regex.Matches(cleaned.ToLowerInvariant(), @"[a-z0-9]+")
            .Select(m => m.Value)
            .Where(t => t.Length >= 2)
            .ToList();
        if (tokens.Count == 0) return null;

        var joined = string.Concat(tokens);

        // Pass 1: confident host match (all requested tokens appear in the host, or the host's
        // registrable label equals the joined tokens). Never blanket-block a host the user named.
        foreach (var item in results)
        {
            if (!TryParseHttpUri(item.Url, out var uri)) continue;
            var host = StripWww(uri.Host);
            var registrable = RegistrableLabel(host);
            var hostMatches = registrable.Equals(joined, StringComparison.Ordinal) ||
                              tokens.All(t => host.Contains(t, StringComparison.Ordinal));
            if (!hostMatches) continue;

            // Reject encyclopedia/aggregator hosts unless the user actually asked for that host.
            if (IsAggregatorHost(host) && !registrable.Equals(joined, StringComparison.Ordinal) &&
                !tokens.All(t => registrable.Contains(t, StringComparison.Ordinal)))
                continue;

            return $"{uri.Scheme}://{uri.Host}/";
        }

        // Pass 2: title starts with the requested name on a non-aggregator root/homepage URL
        // (e.g. "Hacker News" -> https://news.ycombinator.com/).
        foreach (var item in results)
        {
            if (!TryParseHttpUri(item.Url, out var uri)) continue;
            var host = StripWww(uri.Host);
            if (IsAggregatorHost(host)) continue;

            var title = (item.Title ?? string.Empty).Trim();
            var isRootPath = string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/";
            if (isRootPath && title.StartsWith(cleaned, StringComparison.OrdinalIgnoreCase))
                return $"{uri.Scheme}://{uri.Host}/";
        }

        // Nothing confident: return null rather than falling back to an encyclopedia or unrelated page.
        return null;
    }

    private static bool TryParseHttpUri(string? raw, out Uri uri)
    {
        if (Uri.TryCreate(raw, UriKind.Absolute, out var parsed) &&
            parsed.Scheme is "http" or "https" &&
            !string.IsNullOrWhiteSpace(parsed.Host))
        {
            uri = parsed;
            return true;
        }
        uri = null!;
        return false;
    }

    private static string StripWww(string host)
    {
        var lower = host.ToLowerInvariant();
        return lower.StartsWith("www.", StringComparison.Ordinal) ? lower[4..] : lower;
    }

    private static string RegistrableLabel(string hostWithoutWww)
    {
        var parts = hostWithoutWww.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return hostWithoutWww;
        // Handle simple two-part public suffixes like .co.uk / .com.au / .org.in generically.
        var last = parts[^1];
        var secondLast = parts[^2];
        if (parts.Length >= 3 && last.Length == 2 && secondLast is "co" or "com" or "org" or "net" or "gov" or "edu")
            return parts[^3];
        return secondLast;
    }

    private static bool IsAggregatorHost(string hostWithoutWww) =>
        AggregatorHostMarkers.Any(marker => hostWithoutWww.Contains(marker, StringComparison.Ordinal));

    private async Task<WebSearchResponse> SearchBraveAsync(string query, int limit, string apiKey, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://api.search.brave.com/res/v1/web/search?q={Uri.EscapeDataString(query)}&count={limit}");
            req.Headers.Add("Accept", "application/json");
            req.Headers.Add("X-Subscription-Token", apiKey);

            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return new WebSearchResponse(false, "brave", query, Array.Empty<WebSearchResult>(), $"Brave Search returned {(int)resp.StatusCode}.");

            var body = await resp.Content.ReadAsStringAsync(ct);
            return new WebSearchResponse(true, "brave", query, ParseBraveJson(body, limit));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new WebSearchResponse(false, "brave", query, Array.Empty<WebSearchResult>(), ex.Message);
        }
    }

    private async Task<WebSearchResponse> SearchTavilyAsync(string query, int limit, string apiKey, CancellationToken ct)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new { api_key = apiKey, query, max_results = limit });
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.tavily.com/search")
            {
                Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json")
            };
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return new WebSearchResponse(false, "tavily", query, Array.Empty<WebSearchResult>(), $"Tavily returned {(int)resp.StatusCode}.");

            var body = await resp.Content.ReadAsStringAsync(ct);
            return new WebSearchResponse(true, "tavily", query, ParseTavilyJson(body, limit));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new WebSearchResponse(false, "tavily", query, Array.Empty<WebSearchResult>(), ex.Message);
        }
    }

    private async Task<WebSearchResponse> SearchWikipediaApiAsync(string query, int limit, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(
                $"https://en.wikipedia.org/w/api.php?action=query&list=search&srsearch={Uri.EscapeDataString(query)}&srlimit={limit}&format=json",
                ct);
            if (!resp.IsSuccessStatusCode)
                return new WebSearchResponse(false, "wikipedia", query, Array.Empty<WebSearchResult>(), $"Wikipedia API returned {(int)resp.StatusCode}.");

            var body = await resp.Content.ReadAsStringAsync(ct);
            var parsed = ParseWikipediaJson(body, limit);
            return new WebSearchResponse(parsed.Count > 0, "wikipedia", query, parsed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new WebSearchResponse(false, "wikipedia", query, Array.Empty<WebSearchResult>(), ex.Message);
        }
    }

    internal static List<WebSearchResult> ParseWikipediaJson(string json, int limit)
    {
        var results = new List<WebSearchResult>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("query", out var q) ||
            !q.TryGetProperty("search", out var items) ||
            items.ValueKind != JsonValueKind.Array)
            return results;

        foreach (var item in items.EnumerateArray())
        {
            if (results.Count >= limit) break;
            var title = GetString(item, "title");
            var snippet = StripTags(GetString(item, "snippet"));
            if (string.IsNullOrWhiteSpace(title)) continue;
            var url = "https://en.wikipedia.org/wiki/" + Uri.EscapeDataString(title.Replace(' ', '_'));
            results.Add(new WebSearchResult(title, url, snippet));
        }
        return results;
    }

    private async Task<WebSearchResponse> SearchDuckDuckGoInstantAsync(string query, int limit, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(
                $"https://api.duckduckgo.com/?q={Uri.EscapeDataString(query)}&format=json&no_html=1&skip_disambig=1",
                ct);
            if (!resp.IsSuccessStatusCode)
                return new WebSearchResponse(false, "duckduckgo-instant", query, Array.Empty<WebSearchResult>(), $"DuckDuckGo Instant returned {(int)resp.StatusCode}.");

            var body = await resp.Content.ReadAsStringAsync(ct);
            var parsed = ParseDuckDuckGoInstantJson(body, limit);
            return new WebSearchResponse(parsed.Count > 0, "duckduckgo-instant", query, parsed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new WebSearchResponse(false, "duckduckgo-instant", query, Array.Empty<WebSearchResult>(), ex.Message);
        }
    }

    internal static List<WebSearchResult> ParseBraveJson(string json, int limit)
    {
        var results = new List<WebSearchResult>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("web", out var web) ||
            !web.TryGetProperty("results", out var items) ||
            items.ValueKind != JsonValueKind.Array)
            return results;

        foreach (var item in items.EnumerateArray())
        {
            if (results.Count >= limit) break;
            var url = GetString(item, "url");
            var title = GetString(item, "title");
            var snippet = GetString(item, "description");
            if (!string.IsNullOrWhiteSpace(url))
                results.Add(new WebSearchResult(title, url, snippet));
        }
        return results;
    }

    internal static List<WebSearchResult> ParseTavilyJson(string json, int limit)
    {
        var results = new List<WebSearchResult>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var items) || items.ValueKind != JsonValueKind.Array)
            return results;

        foreach (var item in items.EnumerateArray())
        {
            if (results.Count >= limit) break;
            var url = GetString(item, "url");
            var title = GetString(item, "title");
            var snippet = GetString(item, "content");
            if (!string.IsNullOrWhiteSpace(url))
                results.Add(new WebSearchResult(title, url, snippet));
        }
        return results;
    }

    internal static List<WebSearchResult> ParseDuckDuckGoHtml(string html, int limit)
    {
        var results = new List<WebSearchResult>();
        var linkMatches = Regex.Matches(
            html,
            @"<a[^>]*class=""[^""]*result__a[^""]*""[^>]*href=""(?<href>[^""]+)""[^>]*>(?<title>.*?)</a>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var snippetMatches = Regex.Matches(
            html,
            @"class=""[^""]*result__snippet[^""]*""[^>]*>(?<snippet>.*?)</(?:a|div|span)>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        for (var i = 0; i < linkMatches.Count && results.Count < limit; i++)
        {
            var rawHref = WebUtility.HtmlDecode(linkMatches[i].Groups["href"].Value);
            var url = UnwrapDuckDuckGoRedirect(rawHref);
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                continue;

            var title = StripTags(linkMatches[i].Groups["title"].Value);
            var snippet = i < snippetMatches.Count ? StripTags(snippetMatches[i].Groups["snippet"].Value) : string.Empty;
            results.Add(new WebSearchResult(title, url, snippet));
        }

        return results;
    }

    internal static List<WebSearchResult> ParseDuckDuckGoInstantJson(string json, int limit)
    {
        var results = new List<WebSearchResult>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var abstractText = GetString(root, "AbstractText");
        var abstractUrl = GetString(root, "AbstractURL");
        var heading = GetString(root, "Heading");
        if (!string.IsNullOrWhiteSpace(abstractText) && !string.IsNullOrWhiteSpace(abstractUrl))
            results.Add(new WebSearchResult(string.IsNullOrWhiteSpace(heading) ? "Answer" : heading, abstractUrl, abstractText));

        if (root.TryGetProperty("RelatedTopics", out var topics) && topics.ValueKind == JsonValueKind.Array)
        {
            foreach (var topic in topics.EnumerateArray())
            {
                if (results.Count >= limit) break;
                var text = GetString(topic, "Text");
                var url = GetString(topic, "FirstURL");
                if (!string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(url))
                    results.Add(new WebSearchResult(text.Split(" - ")[0], url, text));
            }
        }
        return results;
    }

    private static string UnwrapDuckDuckGoRedirect(string href)
    {
        if (href.StartsWith("//", StringComparison.Ordinal)) href = "https:" + href;
        var uddg = Regex.Match(href, @"[?&]uddg=([^&]+)");
        return uddg.Success ? Uri.UnescapeDataString(uddg.Groups[1].Value) : href;
    }

    private static string StripTags(string html) =>
        Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<.*?>", " ")), @"\s+", " ").Trim();

    private static string GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;
}
