using System.Text;
using System.Text.Json;

namespace Nova.Server.AI.Providers;

public class GeminiProvider : IAIProvider
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;

    public GeminiProvider(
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
            _configuration["Gemini:ApiKey"];

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                "Gemini API key is not configured.");
        }

        var model =
            _configuration["Gemini:Model"]
            ?? "gemini-3.5-flash";

        var parts =
            new List<object>();

        // ---------------------------------------------------------
        // Dynamic text prompt
        // ---------------------------------------------------------

        parts.Add(
            new
            {
                text = message
            });

        // ---------------------------------------------------------
        // Current screenshot
        // ---------------------------------------------------------

        if (!string.IsNullOrWhiteSpace(imagePath) &&
            File.Exists(imagePath))
        {
            Console.WriteLine(
                $"Sending screenshot to Gemini: {imagePath}");

            var imageBytes =
                await File.ReadAllBytesAsync(imagePath);

            var base64Image =
                Convert.ToBase64String(imageBytes);

            parts.Add(
                new
                {
                    inline_data = new
                    {
                        mime_type = "image/png",
                        data = base64Image
                    }
                });
        }
        else if (!string.IsNullOrWhiteSpace(imagePath))
        {
            Console.WriteLine(
                $"Screenshot not found: {imagePath}");
        }

        // ---------------------------------------------------------
        // Gemini request
        //
        // Stable Nova instructions go into systemInstruction.
        // Changing state goes into contents.
        // ---------------------------------------------------------

        var body = new Dictionary<string, object>
        {
            ["systemInstruction"] = new
            {
                parts = new[]
                {
                    new
                    {
                        text = systemPrompt
                    }
                }
            },

            ["contents"] = new[]
            {
                new
                {
                    role = "user",
                    parts = parts.ToArray()
                }
            }
        };

        var json =
            JsonSerializer.Serialize(body);

        var url =
            $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent";

        using var request =
            new HttpRequestMessage(
                HttpMethod.Post,
                url);

        request.Headers.Add(
            "x-goog-api-key",
            apiKey);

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
            $"Gemini request completed in " +
            $"{elapsed.TotalMilliseconds:0} ms");

        if (!response.IsSuccessStatusCode)
        {
            Console.WriteLine(
                $"Gemini error response: {responseBody}");

            throw new HttpRequestException(
                $"Gemini returned {(int)response.StatusCode} " +
                $"{response.StatusCode}: {responseBody}");
        }

        using var document =
            JsonDocument.Parse(responseBody);

        LogUsage(document);

        // ---------------------------------------------------------
        // Extract response
        // ---------------------------------------------------------

        if (!document.RootElement.TryGetProperty(
                "candidates",
                out var candidates))
        {
            throw new InvalidOperationException(
                "Gemini response did not contain candidates.");
        }

        if (candidates.GetArrayLength() == 0)
        {
            throw new InvalidOperationException(
                "Gemini returned no candidates.");
        }

        var content =
            candidates[0]
                .GetProperty("content");

        var responseParts =
            content.GetProperty("parts");

        foreach (var part in responseParts.EnumerateArray())
        {
            if (part.TryGetProperty(
                    "text",
                    out var textElement))
            {
                var text =
                    textElement.GetString();

                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }

        throw new InvalidOperationException(
            "Gemini response did not contain text.");
    }

    private static void LogUsage(
        JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty(
                "usageMetadata",
                out var usage))
        {
            Console.WriteLine(
                "Gemini usage information unavailable.");

            return;
        }

        var promptTokens =
            GetInt(
                usage,
                "promptTokenCount");

        var responseTokens =
            GetInt(
                usage,
                "candidatesTokenCount");

        var totalTokens =
            GetInt(
                usage,
                "totalTokenCount");

        var cachedTokens =
            GetInt(
                usage,
                "cachedContentTokenCount");

        Console.WriteLine(
            "Gemini usage:");

        Console.WriteLine(
            $"  Prompt tokens: {promptTokens}");

        Console.WriteLine(
            $"  Response tokens: {responseTokens}");

        Console.WriteLine(
            $"  Total tokens: {totalTokens}");

        Console.WriteLine(
            $"  Cached tokens: {cachedTokens}");

        if (cachedTokens > 0)
        {
            Console.WriteLine(
                "  >>> GEMINI CACHE HIT <<<");
        }
    }

    private static int GetInt(
        JsonElement element,
        string property)
    {
        if (!element.TryGetProperty(
                property,
                out var value))
        {
            return 0;
        }

        return value.ValueKind ==
               JsonValueKind.Number
            ? value.GetInt32()
            : 0;
    }
}