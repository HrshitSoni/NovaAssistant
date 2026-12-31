using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Nova.Server.AI.Agent;
using Nova.Server.Execution.Web;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class SiteResolutionTests
{
    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(_responder(request));
    }

    private sealed class CountingWebSearch : IWebSearchService
    {
        public int ResolveCalls { get; private set; }
        public string? ReturnUrl { get; set; }

        public Task<WebSearchResponse> SearchAsync(string query, int maxResults = 5, CancellationToken ct = default) =>
            Task.FromResult(new WebSearchResponse(false, "fake", query, Array.Empty<WebSearchResult>()));

        public Task<string?> ResolveOfficialUrlAsync(string siteName, CancellationToken ct = default)
        {
            ResolveCalls++;
            return Task.FromResult(ReturnUrl);
        }
    }

    [Fact]
    public async Task ResolveOfficialUrl_OnlyWikipediaResult_ReturnsNull()
    {
        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("api.duckduckgo.com"))
                return JsonOk("{\"AbstractText\":\"\",\"AbstractURL\":\"\",\"RelatedTopics\":[]}");
            if (url.Contains("en.wikipedia.org"))
                return JsonOk("{\"query\":{\"search\":[{\"title\":\"YouTube\",\"snippet\":\"Video platform\"}]}}");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var svc = new WebSearchService(new HttpClient(handler));
        var resolved = await svc.ResolveOfficialUrlAsync("youtube");

        Assert.Null(resolved);
    }

    [Fact]
    public async Task ResolveOfficialUrl_BrandDomainPlusWikipedia_ReturnsBrandDomain()
    {
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("api.search.brave.com"))
            {
                return JsonOk("""
                    {
                      "web": {
                        "results": [
                          { "title": "Codeforces - Wikipedia", "url": "https://en.wikipedia.org/wiki/Codeforces", "description": "Wiki" },
                          { "title": "Codeforces", "url": "https://codeforces.com/problemset", "description": "Programming contests" }
                        ]
                      }
                    }
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Search:BraveApiKey"] = "test-key" })
            .Build();
        var svc = new WebSearchService(new HttpClient(handler), config);

        var resolved = await svc.ResolveOfficialUrlAsync("codeforces");
        Assert.Equal("https://codeforces.com/", resolved);
    }

    [Fact]
    public void PickConfidentOfficialUrl_TwoWordName_AcceptsNonAggregatorRootTitleMatch_AndRejectsEncyclopedia()
    {
        var withRoot = new[]
        {
            new WebSearchResult("Hacker News - Wikipedia", "https://en.wikipedia.org/wiki/Hacker_News", "Wiki"),
            new WebSearchResult("Hacker News", "https://news.ycombinator.com/", "Social news")
        };
        Assert.Equal("https://news.ycombinator.com/", WebSearchService.PickConfidentOfficialUrl("hacker news", withRoot));

        var wikiOnly = new[]
        {
            new WebSearchResult("Hacker News", "https://en.wikipedia.org/wiki/Hacker_News", "Wiki")
        };
        Assert.Null(WebSearchService.PickConfidentOfficialUrl("hacker news", wikiOnly));
    }

    [Fact]
    public void HostMatchesSiteName_HandlesWwwTokensAndMismatch()
    {
        Assert.True(NovaAgent.HostMatchesSiteName("https://www.youtube.com/watch?v=123", "youtube"));
        Assert.True(NovaAgent.HostMatchesSiteName("https://codeforces.com/problemset", "codeforces"));
        Assert.False(NovaAgent.HostMatchesSiteName("https://en.wikipedia.org/wiki/YouTube", "youtube"));
        Assert.False(NovaAgent.HostMatchesSiteName("https://example.org/", "otherbrand"));
    }

    [Fact]
    public async Task AlreadyOnTargetSite_CompletesWithoutCallingResolveOrNavigate()
    {
        var h = new Harness("Brave Browser");
        h.Device.Add("Brave Browser", Window("YouTube"));
        var search = new CountingWebSearch { ReturnUrl = "https://en.wikipedia.org/wiki/YouTube" };
        h.WebSearch = search;

        h.Device.Intercept = (_, type, _) => type == "web.inspect"
            ? new Nova.Core.Commands.NovaCommandResult
            {
                Success = true,
                Message = "{\"success\":true,\"url\":\"https://www.youtube.com/\",\"title\":\"YouTube\",\"mediaPlaying\":false,\"elements\":[]}"
            }
            : null;

        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Brave Browser", "open youtube", "open_website"));

        var result = await h.RunAsync("open youtube");

        Assert.True(result.Success, result.Message);
        Assert.Equal(0, search.ResolveCalls);
        Assert.DoesNotContain(h.Device.Log, c => c.Type == "web.navigate");
    }

    private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };
}
