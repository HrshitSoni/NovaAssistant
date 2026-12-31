using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Nova.Server.AI.Providers;
using Nova.Server.Diagnostics;

namespace Nova.Server.AI;

public sealed record VoiceTranscriptionResult(
    bool Success,
    string Text,
    string Engine,
    string Model,
    string? Error = null);

/// <summary>
/// Transcribes short voice-command WAV clips (recorded in memory by Nova.MenuBar) using
/// Gemini's OpenAI-compatible multimodal <c>input_audio</c> endpoint (e.g. gemini-3.5-flash),
/// keeping API keys strictly on Nova.Server and never writing user audio to disk.
/// </summary>
public sealed class VoiceTranscriptionService
{
    public const int MaxAudioBytes = 5 * 1024 * 1024; // 5 MB (~160s of 16kHz 16-bit mono WAV)
    private const string DefaultGoogleBaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai";
    private const string DefaultGeminiVoiceModel = "gemini-3.5-flash-lite";

    private static string BuildTranscriptionPrompt(string? assistantName)
    {
        var active = string.IsNullOrWhiteSpace(assistantName) ? "Nova" : assistantName.Trim();
        return "Transcribe the spoken command into plain text, preserving exact person names, app names, URLs, Hinglish/Hindi in Latin script, and code terms. " +
               $"Omit any leading wake phrase ('Hey {active}', 'Hi {active}', 'Okay {active}', '{active}'). " +
               "Output ONLY the clean transcript (or empty string if silence/only wake phrase).";
    }

    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly TokenUsageTracker? _usageTracker;

    /// <summary>Injectable so unit tests never read real shell environment variables.</summary>
    internal Func<string?, string?> EnvironmentApiKey { get; set; } = baseUrl =>
        OpenAiCompatibleProvider.ChooseEnvironmentKey(
            baseUrl,
            Environment.GetEnvironmentVariable("NOVA_API_KEY"),
            Environment.GetEnvironmentVariable("GEMINI_API_KEY"),
            Environment.GetEnvironmentVariable("GROQ_API_KEY"));

    internal Func<string?> GeminiApiKey { get; set; } =
        () => Environment.GetEnvironmentVariable("GEMINI_API_KEY");

    public VoiceTranscriptionService(HttpClient httpClient, IConfiguration configuration, TokenUsageTracker? usageTracker = null)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _usageTracker = usageTracker;
    }

    public async Task<VoiceTranscriptionResult> TranscribeWavAsync(
        byte[] wavBytes,
        string format = "wav",
        CancellationToken cancellationToken = default,
        string? assistantName = null)
    {
        if (wavBytes is null || wavBytes.Length < 44)
            return new VoiceTranscriptionResult(false, string.Empty, "none", string.Empty, "Audio clip is empty or too short.");

        if (wavBytes.Length > MaxAudioBytes)
            return new VoiceTranscriptionResult(false, string.Empty, "none", string.Empty, $"Audio clip exceeds {MaxAudioBytes / (1024 * 1024)} MB limit.");

        var normalizedFormat = string.IsNullOrWhiteSpace(format) ? "wav" : format.Trim().ToLowerInvariant();
        if (normalizedFormat is not ("wav" or "mp3" or "m4a" or "ogg" or "flac"))
            normalizedFormat = "wav";

        var (baseUrl, model, apiKey, engine) = ResolveEndpoint();
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(apiKey))
        {
            return new VoiceTranscriptionResult(
                false,
                string.Empty,
                "unconfigured",
                string.Empty,
                "Voice transcription requires GEMINI_API_KEY (or Voice:BaseUrl / Voice:Model / Voice:ApiKey).");
        }

        var chatPath = _configuration["Voice:ChatCompletionsPath"]
                       ?? _configuration["Model:ChatCompletionsPath"]
                       ?? "/chat/completions";

        var base64Audio = Convert.ToBase64String(wavBytes);
        var requestBody = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["temperature"] = 0.0,
            ["max_completion_tokens"] = 256,
            ["reasoning_effort"] = _configuration["Voice:ReasoningEffort"] ?? "minimal",
            ["messages"] = new object[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = BuildTranscriptionPrompt(assistantName) },
                        new
                        {
                            type = "input_audio",
                            input_audio = new
                            {
                                data = base64Audio,
                                format = normalizedFormat
                            }
                        }
                    }
                }
            }
        };

        var endpoint = $"{baseUrl.TrimEnd('/')}{chatPath}";
        string responseBody = string.Empty;
        HttpResponseMessage? response = null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json");

            response = await _httpClient.SendAsync(req, cancellationToken);
            responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if ((int)response.StatusCode == 400 && attempt == 0 &&
                (responseBody.Contains("reasoning_effort", StringComparison.OrdinalIgnoreCase) ||
                 responseBody.Contains("thinking", StringComparison.OrdinalIgnoreCase) ||
                 responseBody.Contains("minimal", StringComparison.OrdinalIgnoreCase) ||
                 responseBody.Contains("max_completion_tokens", StringComparison.OrdinalIgnoreCase)))
            {
                requestBody.Remove("reasoning_effort");
                if (requestBody.Remove("max_completion_tokens"))
                    requestBody["max_tokens"] = 256;
                response.Dispose();
                response = null;
                continue;
            }
            break;
        }

        if (response is null)
            return new VoiceTranscriptionResult(false, string.Empty, engine, model, "No response from transcription endpoint.");

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var snippet = responseBody.Length > 220 ? responseBody[..220] : responseBody;
                return new VoiceTranscriptionResult(
                    false,
                    string.Empty,
                    engine,
                    model,
                    $"Transcription HTTP {(int)response.StatusCode}: {snippet}");
            }
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return new VoiceTranscriptionResult(false, string.Empty, engine, model, "Transcription returned no choices.");

            var msg = choices[0].GetProperty("message");
            var rawText = msg.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String
                ? contentEl.GetString() ?? string.Empty
                : string.Empty;

            if (doc.RootElement.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            {
                var pt = usageEl.TryGetProperty("prompt_tokens", out var ptp) && ptp.TryGetInt32(out var ptn) ? ptn : 0;
                var ct2 = usageEl.TryGetProperty("completion_tokens", out var ctp) && ctp.TryGetInt32(out var ctn) ? ctn : 0;
                var cached = usageEl.TryGetProperty("prompt_tokens_details", out var ptd) &&
                             ptd.ValueKind == JsonValueKind.Object &&
                             ptd.TryGetProperty("cached_tokens", out var cp) && cp.TryGetInt32(out var cn)
                    ? cn
                    : 0;
                _usageTracker?.Record(model, pt, cached, ct2);
            }

            var cleaned = CleanTranscript(rawText, assistantName);
            return new VoiceTranscriptionResult(true, cleaned, engine, model);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException)
        {
            return new VoiceTranscriptionResult(false, string.Empty, engine, model, $"Malformed transcription response: {ex.Message}");
        }
    }

    internal (string BaseUrl, string Model, string? ApiKey, string Engine) ResolveEndpoint()
    {
        var configuredVoiceUrl = _configuration["Voice:BaseUrl"];
        var configuredVoiceModel = _configuration["Voice:Model"];
        var configuredVoiceKey = _configuration["Voice:ApiKey"];
        if (!string.IsNullOrWhiteSpace(configuredVoiceUrl) && !string.IsNullOrWhiteSpace(configuredVoiceModel))
        {
            var key = !string.IsNullOrWhiteSpace(configuredVoiceKey)
                ? configuredVoiceKey
                : EnvironmentApiKey(configuredVoiceUrl);
            var eng = configuredVoiceUrl.Contains("googleapis.com", StringComparison.OrdinalIgnoreCase) ? "gemini" : "custom";
            return (configuredVoiceUrl, configuredVoiceModel, key, eng);
        }

        var modelBaseUrl = _configuration["Model:BaseUrl"] ?? string.Empty;
        var modelName = _configuration["Model:Model"] ?? string.Empty;
        if (modelBaseUrl.Contains("googleapis.com", StringComparison.OrdinalIgnoreCase))
        {
            var key = _configuration["Model:ApiKey"];
            if (string.IsNullOrWhiteSpace(key))
                key = EnvironmentApiKey(modelBaseUrl);
            return (modelBaseUrl, string.IsNullOrWhiteSpace(modelName) ? DefaultGeminiVoiceModel : modelName, key, "gemini");
        }

        // If main chat runs on another provider (e.g. Groq), still use Gemini audio transcription
        // whenever GEMINI_API_KEY is available in the environment.
        var geminiKey = GeminiApiKey();
        if (!string.IsNullOrWhiteSpace(geminiKey))
        {
            return (
                DefaultGoogleBaseUrl,
                string.IsNullOrWhiteSpace(configuredVoiceModel) ? DefaultGeminiVoiceModel : configuredVoiceModel,
                geminiKey,
                "gemini");
        }

        return (string.Empty, string.Empty, null, "unconfigured");
    }

    internal static string CleanTranscript(string raw, string? assistantName = null)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var text = System.Text.RegularExpressions.Regex.Replace(
            raw,
            @"<think>.*?</think>",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();

        text = text.Trim('"', '\'', '“', '”', ' ');

        var active = string.IsNullOrWhiteSpace(assistantName) ? "Nova" : assistantName.Trim();
        var nameEsc = System.Text.RegularExpressions.Regex.Escape(active);

        // If pre-roll audio caught trailing words before an explicit greeting wake phrase ("... hi rain open youtube"),
        // keep only the command spoken after the wake phrase.
        var greetingWake = System.Text.RegularExpressions.Regex.Match(
            text,
            $@"\b(?:hey|hi|ok|okay|hello|yo)\s+{nameEsc}(?:[\s,.:;!\-]+|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.RightToLeft);
        if (greetingWake.Success)
        {
            text = text[(greetingWake.Index + greetingWake.Length)..].Trim();
        }
        else
        {
            // Otherwise strip a leading standalone wake word matching strictly the active assistant name.
            text = System.Text.RegularExpressions.Regex.Replace(
                text,
                $@"^{nameEsc}(?:[\s,.:;!\-]+|$)",
                string.Empty,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        }
        return text;
    }
}
