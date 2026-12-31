using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Nova.Server.AI.Providers;
using Xunit;

namespace Nova.Tests;

/// <summary>
/// The provider is the edge to whatever model host is configured (local llama.cpp,
/// Groq, Mistral, Gemini). These tests pin the wire contract without a network call.
/// </summary>
public class ProviderTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();

        public List<string> Bodies { get; } = new();
        public List<string?> Authorizations { get; } = new();
        public List<TimeSpan> Delays { get; } = new();

        public StubHandler Then(Func<HttpResponseMessage> response)
        {
            _responses.Enqueue(response);
            return this;
        }

        public static HttpResponseMessage Json(string content, HttpStatusCode status = HttpStatusCode.OK, int cachedTokens = 0) =>
            new(status)
            {
                Content = new StringContent(
                    System.Text.Json.JsonSerializer.Serialize(new
                    {
                        choices = new[] { new { message = new { content }, finish_reason = "stop" } },
                        usage = new
                        {
                            prompt_tokens = 1200,
                            completion_tokens = 40,
                            prompt_tokens_details = new { cached_tokens = cachedTokens }
                        }
                    }),
                    Encoding.UTF8,
                    "application/json")
            };

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            Authorizations.Add(request.Headers.Authorization?.ToString());
            return _responses.Count > 0
                ? _responses.Dequeue()()
                : Json(string.Empty);
        }
    }

    private static (OpenAiCompatibleProvider Provider, StubHandler Handler) Create(
        StubHandler handler,
        params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();

        var provider = new OpenAiCompatibleProvider(new HttpClient(handler), configuration)
        {
            Delay = (span, _) => { handler.Delays.Add(span); return Task.CompletedTask; }
        };

        return (provider, handler);
    }

    [Fact]
    public async Task GroqSettings_UseReasoningFieldsAndBearerAuth()
    {
        var (provider, handler) = Create(
            new StubHandler().Then(() => StubHandler.Json("{\"type\":\"agent.refresh_accessibility\",\"arguments\":{}}")),
            ("Model:BaseUrl", "https://api.groq.com/openai"),
            ("Model:Model", "openai/gpt-oss-120b"),
            ("Model:ApiKey", "gsk_test"),
            ("Model:MaxTokens", "800"),
            ("Model:ReasoningEffort", "low"),
            ("Model:JsonMode", "true"));

        var reply = await provider.GetResponseAsync("system", "user");

        Assert.Contains("agent.refresh_accessibility", reply);
        var body = handler.Bodies.Single();
        Assert.Contains("\"max_completion_tokens\":800", body);
        Assert.DoesNotContain("\"max_tokens\"", body);          // deprecated for reasoning models
        Assert.Contains("\"reasoning_effort\":\"low\"", body);
        Assert.Contains("\"json_object\"", body);
        Assert.Equal("Bearer gsk_test", handler.Authorizations.Single());
    }

    [Fact]
    public async Task AnEndpointWithoutAKey_SendsNoAuthorizationHeader()
    {
        var (provider, handler) = Create(
            new StubHandler().Then(() => StubHandler.Json("{}")),
            ("Model:BaseUrl", "http://127.0.0.1:8080"),
            ("Model:Model", "local"));
        provider.EnvironmentApiKey = _ => null;

        await provider.GetResponseAsync("system", "user");

        var body = handler.Bodies.Single();
        Assert.Contains("\"max_tokens\"", body);
        Assert.DoesNotContain("max_completion_tokens", body);
        Assert.DoesNotContain("reasoning_effort", body);
        Assert.DoesNotContain("response_format", body);
        Assert.Null(handler.Authorizations.Single());           // no key configured, no header
    }

    [Fact]
    public async Task CachedPromptTokens_AreReported_SoTheFixedPrefixIsVisibleInTheLog()
    {
        // Groq caches the identical prompt prefix automatically and excludes cached tokens from
        // the per-minute limit, so the fixed system prompt only costs tokens on the first call.
        var (provider, _) = Create(
            new StubHandler().Then(() => StubHandler.Json("{}", cachedTokens: 4608)),
            ("Model:BaseUrl", "https://api.groq.com/openai"),
            ("Model:Model", "openai/gpt-oss-120b"));

        await provider.GetResponseAsync("system", "user");

        Assert.NotNull(provider.LastUsage);
        Assert.Equal(4608, provider.LastUsage!.Value.CachedTokens);
        Assert.Equal(1200, provider.LastUsage!.Value.PromptTokens);
    }

    [Fact]
    public async Task RateLimitedReply_IsRetried_InsteadOfFailingTheRun()
    {
        var (provider, handler) = Create(
            new StubHandler()
                .Then(() => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(4)) },
                    Content = new StringContent("{\"error\":\"rate limit\"}", Encoding.UTF8, "application/json")
                })
                .Then(() => StubHandler.Json("{\"type\":\"agent.refresh_accessibility\",\"arguments\":{}}")),
            ("Model:BaseUrl", "https://api.groq.com/openai"),
            ("Model:Model", "openai/gpt-oss-120b"));

        var reply = await provider.GetResponseAsync("system", "user");

        Assert.Contains("refresh_accessibility", reply);
        Assert.Equal(2, handler.Bodies.Count);
        Assert.Equal(TimeSpan.FromSeconds(4), Assert.Single(handler.Delays)); // honours the server's hint
    }

    [Fact]
    public async Task ErrorStatus_SurfacesTheHostMessage()
    {
        var (provider, _) = Create(
            new StubHandler().Then(() => new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"error\":{\"message\":\"Invalid API Key\"}}", Encoding.UTF8, "application/json")
            }),
            ("Model:BaseUrl", "https://api.groq.com/openai"),
            ("Model:Model", "openai/gpt-oss-120b"),
            ("Model:ApiKey", "gsk_bad"));

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => provider.GetResponseAsync("system", "user"));

        Assert.Contains("401", error.Message);
        Assert.Contains("Invalid API Key", error.Message);
    }

    [Fact]
    public async Task RejectedJsonMode_IsRetriedOnceWithoutResponseFormat()
    {
        // Groq's gpt-oss JSON mode can answer HTTP 400 json_validate_failed with an empty
        // failed_generation for the same prompt that succeeds without response_format.
        var (provider, handler) = Create(
            new StubHandler()
                .Then(() => new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        "{\"error\":{\"message\":\"Failed to validate JSON.\",\"code\":\"json_validate_failed\",\"failed_generation\":\"\"}}",
                        Encoding.UTF8,
                        "application/json")
                })
                .Then(() => StubHandler.Json("{\"type\":\"agent.done\",\"arguments\":{}}")),
            ("Model:BaseUrl", "https://api.groq.com/openai"),
            ("Model:Model", "openai/gpt-oss-120b"),
            ("Model:JsonMode", "true"));

        var reply = await provider.GetResponseAsync("system", "user");

        Assert.Contains("agent.done", reply);
        Assert.Equal(2, handler.Bodies.Count);
        Assert.Contains("response_format", handler.Bodies[0]);
        Assert.DoesNotContain("response_format", handler.Bodies[1]);
        Assert.Empty(handler.Delays);                            // retried immediately, not rate-limited
    }

    [Fact]
    public async Task HostRejectingMaxCompletionTokens_IsRetriedWithMaxTokens()
    {
        // Gemini's OpenAI-compatible endpoint may reject max_completion_tokens or a field it
        // does not implement. The provider drops only the named field and retries the same prompt.
        var (provider, handler) = Create(
            new StubHandler()
                .Then(() => new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        "{\"error\":{\"message\":\"Unknown parameter: max_completion_tokens\"}}",
                        Encoding.UTF8,
                        "application/json")
                })
                .Then(() => StubHandler.Json("{\"type\":\"agent.done\",\"arguments\":{}}")),
            ("Model:BaseUrl", "https://generativelanguage.googleapis.com/v1beta/openai"),
            ("Model:Model", "gemini-3.5-flash-lite"),
            ("Model:MaxTokens", "900"),
            ("Model:ReasoningEffort", "low"));

        var reply = await provider.GetResponseAsync("system", "user");

        Assert.Contains("agent.done", reply);
        Assert.Equal(2, handler.Bodies.Count);
        Assert.Contains("max_completion_tokens", handler.Bodies[0]);
        Assert.Contains("max_tokens", handler.Bodies[1]);
        Assert.DoesNotContain("max_completion_tokens", handler.Bodies[1]);
        Assert.Empty(handler.Delays);
    }

    [Fact]
    public void ShippedConfiguration_IsGroqAndUsesTheGroqKey()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"))
            .Build();

        var baseUrl = configuration["Model:BaseUrl"];

        Assert.Equal("https://api.groq.com/openai/v1", baseUrl);
        Assert.Equal("openai/gpt-oss-120b", configuration["Model:Model"]);
        Assert.Equal(
            "gsk_test",
            OpenAiCompatibleProvider.ChooseEnvironmentKey(baseUrl, null, null, "gsk_test"));
        Assert.Null(
            OpenAiCompatibleProvider.ChooseEnvironmentKey(baseUrl, null, "AIza_test", null));
    }

    [Fact]
    public void GoogleHost_NeverReusesTheGroqKey()
    {
        const string google = "https://generativelanguage.googleapis.com/v1beta/openai";
        const string groq = "https://api.groq.com/openai";

        Assert.Null(OpenAiCompatibleProvider.ChooseEnvironmentKey(google, null, null, "gsk_test"));
        Assert.Equal("AIza_test", OpenAiCompatibleProvider.ChooseEnvironmentKey(google, null, "AIza_test", "gsk_test"));
        Assert.Equal("generic_test", OpenAiCompatibleProvider.ChooseEnvironmentKey(google, "generic_test", "AIza_test", "gsk_test"));
        Assert.Equal("gsk_test", OpenAiCompatibleProvider.ChooseEnvironmentKey(groq, null, null, "gsk_test"));
    }

    [Fact]
    public async Task OtherBadRequests_AreNotRetried()
    {
        var (provider, handler) = Create(
            new StubHandler().Then(() => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{\"error\":{\"message\":\"context_length_exceeded\"}}", Encoding.UTF8, "application/json")
            }),
            ("Model:BaseUrl", "https://api.groq.com/openai"),
            ("Model:Model", "openai/gpt-oss-120b"),
            ("Model:JsonMode", "true"));

        await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetResponseAsync("system", "user"));

        Assert.Single(handler.Bodies);
        Assert.Contains("response_format", handler.Bodies[0]);
    }
}
