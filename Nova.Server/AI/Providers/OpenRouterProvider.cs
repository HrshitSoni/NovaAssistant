using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Nova.Server.AI.Providers;

public class OpenRouterProvider : IAIProvider
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;

    public OpenRouterProvider(
        HttpClient httpClient,
        IConfiguration configuration)
    {
        _httpClient = httpClient;
        _configuration = configuration;
    }

    public async Task<string> GetResponseAsync(
        string systemPrompt,
        string message,
        string? imagePath = null,
        string? sessionId = null)
    {
        var apiKey =
            _configuration["OpenRouter:ApiKey"];

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                "OpenRouter API key is not configured.");
        }

        var models =
            _configuration
                .GetSection("OpenRouter:Models")
                .Get<string[]>();

        if (models is null || models.Length == 0)
        {
            throw new InvalidOperationException(
                "No OpenRouter models are configured.");
        }

        // ---------------------------------------------------------
        // Build the dynamic user content.
        //
        // The stable system prompt remains completely separate.
        // ---------------------------------------------------------

        object userContent;

        if (!string.IsNullOrWhiteSpace(imagePath) &&
            File.Exists(imagePath))
        {
            Console.WriteLine(
                $"Sending screenshot to OpenRouter: {imagePath}");

            var imageBytes =
                await File.ReadAllBytesAsync(imagePath);

            var base64 =
                Convert.ToBase64String(imageBytes);

            var dataUrl =
                $"data:image/png;base64,{base64}";

            userContent =
                new object[]
                {
                    new
                    {
                        type = "text",
                        text = message
                    },

                    new
                    {
                        type = "image_url",
                        image_url = new
                        {
                            url = dataUrl
                        }
                    }
                };
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(imagePath))
            {
                Console.WriteLine(
                    $"Screenshot not found: {imagePath}");
            }

            Console.WriteLine(
                "Sending text only to OpenRouter.");

            userContent = message;
        }

        Exception? lastException = null;

        foreach (var model in models)
        {
            if (string.IsNullOrWhiteSpace(model))
            {
                continue;
            }

            Console.WriteLine(
                $"Trying OpenRouter model: {model}");

            try
            {
                return await SendRequestAsync(
                    apiKey,
                    model,
                    systemPrompt,
                    userContent,
                    sessionId);
            }
            catch (HttpRequestException ex)
            {
                lastException = ex;

                Console.WriteLine(
                    $"OpenRouter model failed: {model}");

                Console.WriteLine(
                    ex.Message);

                if (ex.StatusCode == HttpStatusCode.TooManyRequests ||
                    ex.StatusCode == HttpStatusCode.BadGateway ||
                    ex.StatusCode == HttpStatusCode.ServiceUnavailable ||
                    ex.StatusCode == HttpStatusCode.GatewayTimeout)
                {
                    Console.WriteLine(
                        "Trying next configured model...");

                    continue;
                }

                throw;
            }
        }

        throw new HttpRequestException(
            "All configured OpenRouter models failed.",
            lastException);
    }

    private async Task<string> SendRequestAsync(
        string apiKey,
        string model,
        string systemPrompt,
        object userContent,
        string? sessionId)
    {
        // ---------------------------------------------------------
        // IMPORTANT:
        //
        // Keep this ordering stable.
        //
        // 1. Stable system prompt
        // 2. Dynamic user state
        //
        // This gives provider-side prompt caching the best chance
        // to reuse the stable prefix.
        // ---------------------------------------------------------

        var messages =
            new object[]
            {
                new
                {
                    role = "system",
                    content = systemPrompt
                },

                new
                {
                    role = "user",
                    content = userContent
                }
            };

        var requestBody =
            new
            {
                model,

                // Stable session for the entire agent run.
                session_id =
                    string.IsNullOrWhiteSpace(sessionId)
                        ? null
                        : sessionId,

                messages,

                // Ask OpenRouter to return detailed usage.
                usage = new
                {
                    include = true
                }
            };

        var json =
            JsonSerializer.Serialize(
                requestBody);

        using var request =
            new HttpRequestMessage(
                HttpMethod.Post,
                "https://openrouter.ai/api/v1/chat/completions");

        request.Headers.Authorization =
            new AuthenticationHeaderValue(
                "Bearer",
                apiKey);

        request.Headers.TryAddWithoutValidation(
            "HTTP-Referer",
            "http://localhost:5059");

        request.Headers.TryAddWithoutValidation(
            "X-Title",
            "Nova Assistant");

        request.Content =
            new StringContent(
                json,
                Encoding.UTF8,
                "application/json");

        var startedAt =
            DateTime.UtcNow;

        var response =
            await _httpClient.SendAsync(request);

        var elapsed =
            DateTime.UtcNow - startedAt;

        var responseBody =
            await response.Content.ReadAsStringAsync();

        Console.WriteLine(
            $"OpenRouter request completed in " +
            $"{elapsed.TotalMilliseconds:0} ms");

        if (!response.IsSuccessStatusCode)
        {
            Console.WriteLine(
                $"OpenRouter error response: {responseBody}");

            throw new HttpRequestException(
                $"OpenRouter returned {(int)response.StatusCode} " +
                $"{response.StatusCode}: {responseBody}",
                null,
                response.StatusCode);
        }

        using var document =
            JsonDocument.Parse(responseBody);

        LogUsage(document);

        // ---------------------------------------------------------
        // Extract model response.
        // ---------------------------------------------------------

        if (!document.RootElement.TryGetProperty(
                "choices",
                out var choices))
        {
            throw new InvalidOperationException(
                "OpenRouter response did not contain choices.");
        }

        if (choices.GetArrayLength() == 0)
        {
            throw new InvalidOperationException(
                "OpenRouter returned no choices.");
        }

        var messageElement =
            choices[0]
                .GetProperty("message");

        if (!messageElement.TryGetProperty(
                "content",
                out var contentElement))
        {
            throw new InvalidOperationException(
                "OpenRouter response did not contain message content.");
        }

        if (contentElement.ValueKind ==
            JsonValueKind.Null)
        {
            return string.Empty;
        }

        if (contentElement.ValueKind !=
            JsonValueKind.String)
        {
            return contentElement.ToString();
        }

        return contentElement.GetString()
               ?? string.Empty;
    }

    private static void LogUsage(
        JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty(
                "usage",
                out var usage))
        {
            Console.WriteLine(
                "OpenRouter usage information unavailable.");

            return;
        }

        var promptTokens =
            GetLong(
                usage,
                "prompt_tokens");

        var completionTokens =
            GetLong(
                usage,
                "completion_tokens");

        var totalTokens =
            GetLong(
                usage,
                "total_tokens");

        long cachedTokens = 0;

        long cacheWriteTokens = 0;

        if (usage.TryGetProperty(
                "prompt_tokens_details",
                out var details))
        {
            cachedTokens =
                GetLong(
                    details,
                    "cached_tokens");

            cacheWriteTokens =
                GetLong(
                    details,
                    "cache_write_tokens");
        }

        Console.WriteLine(
            "OpenRouter usage:");

        Console.WriteLine(
            $"  Prompt tokens: {promptTokens}");

        Console.WriteLine(
            $"  Completion tokens: {completionTokens}");

        Console.WriteLine(
            $"  Total tokens: {totalTokens}");

        Console.WriteLine(
            $"  Cached tokens: {cachedTokens}");

        Console.WriteLine(
            $"  Cache write tokens: {cacheWriteTokens}");

        if (cachedTokens > 0)
        {
            Console.WriteLine(
                "  >>> PROMPT CACHE HIT <<<");
        }
        else if (cacheWriteTokens > 0)
        {
            Console.WriteLine(
                "  >>> PROMPT CACHE WRITE <<<");
        }
        else
        {
            Console.WriteLine(
                "  >>> NO PROMPT CACHE HIT <<<");
        }

        // Optional: OpenRouter can also return cost.
        if (usage.TryGetProperty(
                "cost",
                out var costElement))
        {
            Console.WriteLine(
                $"  Cost: {costElement}");
        }

        if (usage.TryGetProperty(
                "cache_discount",
                out var discountElement))
        {
            Console.WriteLine(
                $"  Cache discount: {discountElement}");
        }
    }

    private static long GetLong(
        JsonElement element,
        string property)
    {
        if (!element.TryGetProperty(
                property,
                out var value))
        {
            return 0;
        }

        if (value.ValueKind ==
            JsonValueKind.Number)
        {
            if (value.TryGetInt64(
                    out var result))
            {
                return result;
            }
        }

        return 0;
    }
}