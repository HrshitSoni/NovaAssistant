using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Nova.Server.AI;
using Nova.Server.Diagnostics;

namespace Nova.Server.AI.Providers;

public class OpenAiCompatibleProvider : IChatModelProvider, IToolChatModelProvider
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly string? _modelOverride;
    private readonly TokenUsageTracker? _usageTracker;

    /// <summary>Injectable so retry/backoff tests do not sleep.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } =
        (span, token) => span <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(span, token);

    /// <summary>
    /// Injectable so a key exported in the developer's shell cannot leak into tests.
    /// A generic key wins; otherwise use the host's own key. GROQ_API_KEY is never sent to a
    /// Google host, so a stale Groq key cannot masquerade as a Gemini key.
    /// </summary>
    internal Func<string?, string?> EnvironmentApiKey { get; set; } = baseUrl =>
        ChooseEnvironmentKey(
            baseUrl,
            Environment.GetEnvironmentVariable("NOVA_API_KEY"),
            Environment.GetEnvironmentVariable("GEMINI_API_KEY"),
            Environment.GetEnvironmentVariable("GROQ_API_KEY"));

    /// <summary>Host-aware choice of environment key, split out so it is testable without
    /// touching the process environment.</summary>
    
    internal static string? ChooseEnvironmentKey(
        string? baseUrl, string? novaKey, string? geminiKey, string? groqKey)
    {
        if (!string.IsNullOrWhiteSpace(novaKey))
            return novaKey;

        var isGoogleHost = baseUrl?.Contains(
            "googleapis.com",
            StringComparison.OrdinalIgnoreCase) == true;

        return isGoogleHost ? geminiKey : groqKey;
    }

    internal static string? SelectModel(
        string? baseUrl,
        string? configuredModel,
        string? configuredVisionModel,
        string? modelOverride,
        bool hasImage,
        out bool usedVisionModel)
    {
        usedVisionModel = false;
        if (!string.IsNullOrWhiteSpace(modelOverride))
            return modelOverride.Trim();

        if (hasImage && !string.IsNullOrWhiteSpace(configuredVisionModel))
        {
            var vision = configuredVisionModel.Trim();
            var isGoogleHost = baseUrl?.Contains("googleapis.com", StringComparison.OrdinalIgnoreCase) == true;
            // If the user overrode BaseUrl to Google without clearing a vendor-prefixed Groq vision model
            // from appsettings.json, keep the natively multimodal Google model instead of 404ing.
            if (!(isGoogleHost && vision.Contains('/', StringComparison.Ordinal)))
            {
                usedVisionModel = true;
                return vision;
            }
        }

        return configuredModel;
    }

    internal static string GetImageMimeType(string path)
    {
        var ext = Path.GetExtension(path);
        if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
            return "image/jpeg";
        if (ext.Equals(".webp", StringComparison.OrdinalIgnoreCase))
            return "image/webp";
        return "image/png";
    }


    /// <summary>Token accounting of the most recent reply, including prefix-cache reuse.</summary>
    internal PromptUsage? LastUsage { get; private set; }

    internal readonly record struct PromptUsage(
        int PromptTokens,
        int CachedTokens,
        int CompletionTokens,
        string FinishReason);

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public OpenAiCompatibleProvider(
        HttpClient httpClient,
        IConfiguration configuration,
        TokenUsageTracker? usageTracker = null)
        : this(httpClient, configuration, null, usageTracker)
    {
    }

    internal OpenAiCompatibleProvider(
        HttpClient httpClient,
        IConfiguration configuration,
        string? modelOverride,
        TokenUsageTracker? usageTracker = null)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _modelOverride = string.IsNullOrWhiteSpace(modelOverride) ? null : modelOverride.Trim();
        _usageTracker = usageTracker;
    }

    public async Task<string> GetResponseAsync(
        string systemPrompt,
        string message,
        string? imagePath = null,
        CancellationToken cancellationToken = default)
    {
        // No silent fallback: a missing endpoint fails here with a clear message instead of
        // hanging or calling a stale local server.
        var baseUrl = _configuration["Model:BaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException(
                "No model endpoint is configured. Set Model__BaseUrl (for example " +
                "https://generativelanguage.googleapis.com/v1beta/openai) in the environment or in appsettings.json.");

        var hasImage = !string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath);
        var model = SelectModel(
            baseUrl,
            _configuration["Model:Model"],
            _configuration["Model:VisionModel"],
            _modelOverride,
            hasImage,
            out var usedVisionModel);
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException(
                "No model is configured. Set Model__Model (for example openai/gpt-oss-120b) " +
                "in the environment or in appsettings.json.");

        // The key may live only in the shell profile, outside the app's configuration.
        var apiKey = _configuration["Model:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey))
            apiKey = EnvironmentApiKey(baseUrl);

        var chatPath =
            _configuration["Model:ChatCompletionsPath"]
            ?? "/v1/chat/completions";

        var maxTokens =
            int.TryParse(_configuration["Model:MaxTokens"], out var configuredMaxTokens) && configuredMaxTokens > 0
                ? configuredMaxTokens
                : 1500;

        var reasoningEffort =
            _configuration["Model:ReasoningEffort"];

        object userContent;

        if (hasImage)
        {
            Console.WriteLine(
                $"Sending image to model '{model}': {imagePath}");

            var imageBytes =
                await File.ReadAllBytesAsync(
                    imagePath!,
                    cancellationToken);

            var base64 =
                Convert.ToBase64String(imageBytes);

            var mimeType = GetImageMimeType(imagePath!);
            var dataUrl =
                $"data:{mimeType};base64,{base64}";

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
                    $"Screenshot not found for the model request: {imagePath}");
            }

            userContent = message;
        }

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
            new Dictionary<string, object?>
            {
                ["model"] = model,
                ["messages"] = messages,
                // Reasoning models on OpenAI-compatible hosts (Groq, OpenAI) reject or ignore
                // the legacy max_tokens and require max_completion_tokens.
                ["temperature"] = 0.1
            };

        // Reasoning models (Gemini 3+, gpt-oss) spend output tokens thinking before the
        // JSON reply. Keep that budget small so the action object is not truncated.
        // Dedicated vision models (e.g. Llama 4 Scout) are non-reasoning and reject reasoning_effort.
        var isReasoningModel = !usedVisionModel && !string.IsNullOrWhiteSpace(reasoningEffort);
        requestBody[isReasoningModel ? "max_completion_tokens" : "max_tokens"] = maxTokens;

        if (isReasoningModel)
            requestBody["reasoning_effort"] = reasoningEffort;

        // Opt-in: force a single JSON object instead of prose. Supported by most
        // OpenAI-compatible hosts; leave off if a host rejects the field.
        if (_configuration.GetValue("Model:JsonMode", false))
            requestBody["response_format"] = new { type = "json_object" };

        var maxRetries =
            int.TryParse(_configuration["Model:MaxRetries"], out var configuredRetries) && configuredRetries >= 0
                ? configuredRetries
                : 3;

        HttpRequestMessage CreateRequest()
        {
            var request =
                new HttpRequestMessage(
                    HttpMethod.Post,
                    $"{baseUrl.TrimEnd('/')}{chatPath}");

            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                request.Headers.Authorization =
                    new AuthenticationHeaderValue(
                        "Bearer",
                        apiKey);
            }

            request.Content =
                new StringContent(
                    JsonSerializer.Serialize(requestBody),
                    Encoding.UTF8,
                    "application/json");

            return request;
        }

        // Rough size report: rate-limited free tiers (Groq: 8K TPM) budget on prompt + completion,
        // so the log makes it obvious when a single step is too expensive for the plan.
        var approximatePromptTokens =
            (systemPrompt.Length + message.Length) / 3;

        HttpResponseMessage? response = null;
        string responseBody = string.Empty;
        var startedAt = DateTime.UtcNow;
        var degraded = 0;

        for (var attempt = 0; ; attempt++)
        {
            using var request = CreateRequest();

            response = await _httpClient.SendAsync(
                request,
                cancellationToken);

            responseBody =
                await response.Content.ReadAsStringAsync(
                    cancellationToken);

            // Hosts differ in which OpenAI fields they accept. Groq rejects forced JSON with
            // json_validate_failed; Gemini may reject max_completion_tokens, temperature, or
            // response_format. Drop or rename only the field the host named, then retry once per
            // field instead of failing the whole run.
            if ((int)response.StatusCode == 400 &&
                degraded < 4 &&
                TryDegradeRequest(responseBody, requestBody, out var degradedField))
            {
                degraded++;
                Console.WriteLine(
                    $"Model rejected '{degradedField}' (HTTP 400); retrying without it.");

                response.Dispose();
                response = null;
                continue;
            }

            var rateLimited = (int)response.StatusCode == 429 ||
                              (int)response.StatusCode >= 500;

            if (!rateLimited || attempt >= maxRetries)
                break;

            var wait = RetryDelay(response, attempt);
            Console.WriteLine(
                $"Model returned {(int)response.StatusCode}; retrying in {wait.TotalSeconds:0.#}s " +
                $"(attempt {attempt + 1}/{maxRetries}).");

            response.Dispose();
            response = null;

            await Delay(wait, cancellationToken);
        }

        var elapsed =
            DateTime.UtcNow - startedAt;

        Console.WriteLine(
            $"Model request ({model}) {(response is { IsSuccessStatusCode: true } ? "succeeded" : "failed")} in " +
            $"{elapsed.TotalMilliseconds:0} ms " +
            $"(prompt ~{approximatePromptTokens} tokens from {systemPrompt.Length + message.Length} chars)");

        if (response is null)
            throw new InvalidOperationException("Model request produced no response.");

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"Model endpoint returned {(int)response.StatusCode} " +
                    $"{response.StatusCode}: {responseBody}");
            }
        }

        using var document =
            JsonDocument.Parse(responseBody);

        if (!document.RootElement.TryGetProperty(
                "choices",
                out var choices))
        {
            throw new InvalidOperationException(
                "Model response did not contain choices.");
        }

        if (choices.GetArrayLength() == 0)
        {
            throw new InvalidOperationException(
                "Model returned no choices.");
        }

        var messageElement =
            choices[0].GetProperty("message");

        var finishReason = choices[0].TryGetProperty("finish_reason", out var finish)
            ? finish.ToString()
            : "?";

        var usage = document.RootElement.TryGetProperty("usage", out var usageElement)
            ? usageElement
            : default;

        var promptTokens = usage.ValueKind == JsonValueKind.Object &&
                           usage.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out var ptn)
            ? ptn
            : approximatePromptTokens;

        var completionTokens = usage.ValueKind == JsonValueKind.Object &&
                               usage.TryGetProperty("completion_tokens", out var ct2) && ct2.TryGetInt32(out var ctn)
            ? ctn
            : 0;

        var reportedPromptTokens = usage.ValueKind == JsonValueKind.Object &&
                                   promptTokens > 0;

        // Hosts that cache the fixed prefix (Groq: every request, no config needed) report the
        // reused tokens here. Groq does not count cached input tokens toward the per-minute
        // limit, so a warm cache is what makes a small free tier workable.
        var cachedTokens = usage.ValueKind == JsonValueKind.Object &&
                           usage.TryGetProperty("prompt_tokens_details", out var promptDetails) &&
                           promptDetails.ValueKind == JsonValueKind.Object &&
                           promptDetails.TryGetProperty("cached_tokens", out var cached) &&
                           cached.TryGetInt32(out var cachedCount)
            ? cachedCount
            : 0;

        var cacheNote = cachedTokens > 0
            ? $", {cachedTokens} cached ({(cachedTokens * 100.0 / Math.Max(1, promptTokens)):0}% of prompt, not counted toward TPM)"
            : string.Empty;

        Console.WriteLine(
            $"Model tokens: prompt {promptTokens}{cacheNote}, completion {completionTokens}, finish {finishReason}" +
            (reportedPromptTokens ? string.Empty : " (estimated prompt size; host reported no usage)"));

        LastUsage = new PromptUsage(promptTokens, cachedTokens, completionTokens, finishReason);
        _usageTracker?.Record(model, promptTokens, cachedTokens, completionTokens);

        if (!messageElement.TryGetProperty(
                "content",
                out var contentElement))
        {
            throw new InvalidOperationException(
                "Model response did not contain message content.");
        }

        if (contentElement.ValueKind ==
            JsonValueKind.Null)
        {
            LogEmptyContent(usage, finishReason);
            return string.Empty;
        }

        if (contentElement.ValueKind !=
            JsonValueKind.String)
        {
            return contentElement.ToString();
        }

        var content = contentElement.GetString() ?? string.Empty;
        if (content.Trim().Length == 0)
            LogEmptyContent(usage, finishReason);

        return content;
    }

    public async Task<ToolChatReply> ChatWithToolsAsync(
        IReadOnlyList<ChatTurn> messages,
        IReadOnlyList<ToolSpec> tools,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = _configuration["Model:BaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException(
                "No model endpoint is configured. Set Model__BaseUrl in the environment or appsettings.json.");

        var model = SelectModel(
            baseUrl,
            _configuration["Model:Model"],
            _configuration["Model:VisionModel"],
            _modelOverride,
            hasImage: false,
            out _);
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException(
                "No model is configured. Set Model__Model in the environment or appsettings.json.");

        var apiKey = _configuration["Model:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey))
            apiKey = EnvironmentApiKey(baseUrl);

        var chatPath = _configuration["Model:ChatCompletionsPath"] ?? "/v1/chat/completions";
        var maxTokens =
            int.TryParse(_configuration["Model:MaxTokens"], out var configuredMaxTokens) && configuredMaxTokens > 0
                ? configuredMaxTokens
                : 1500;
        var reasoningEffort = _configuration["Model:ReasoningEffort"];

        var wireMessages = new List<object>(messages.Count);
        foreach (var turn in messages)
        {
            if (turn.Role == "assistant" && turn.ToolCalls is { Count: > 0 })
            {
                var toolCallsWire = turn.ToolCalls.Select(tc =>
                {
                    var callObj = new Dictionary<string, object?>
                    {
                        ["id"] = tc.Id,
                        ["type"] = "function",
                        ["function"] = new { name = tc.Name, arguments = tc.ArgumentsJson }
                    };
                    if (tc.ExtraContent is { } tcExtra)
                        callObj["extra_content"] = tcExtra;
                    return callObj;
                }).ToArray();

                var assistantMsg = new Dictionary<string, object?>
                {
                    ["role"] = "assistant",
                    ["content"] = string.IsNullOrWhiteSpace(turn.Content) ? null : turn.Content,
                    ["tool_calls"] = toolCallsWire
                };
                if (turn.ExtraContent is { } msgExtra)
                    assistantMsg["extra_content"] = msgExtra;

                wireMessages.Add(assistantMsg);
            }
            else if (turn.Role == "tool")
            {
                wireMessages.Add(new
                {
                    role = "tool",
                    tool_call_id = turn.ToolCallId ?? string.Empty,
                    name = turn.Name ?? string.Empty,
                    content = turn.Content ?? string.Empty
                });
            }
            else
            {
                wireMessages.Add(new
                {
                    role = turn.Role,
                    content = turn.Content ?? string.Empty
                });
            }
        }

        var wireTools = tools.Select(t => new
        {
            type = "function",
            function = new
            {
                name = t.Name,
                description = t.Description,
                parameters = t.ParametersSchema
            }
        }).ToArray();

        var requestBody = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = wireMessages,
            ["temperature"] = 0.1
        };
        if (wireTools.Length > 0)
        {
            requestBody["tools"] = wireTools;
            requestBody["tool_choice"] = "auto";
        }

        var isReasoningModel = !string.IsNullOrWhiteSpace(reasoningEffort);
        requestBody[isReasoningModel ? "max_completion_tokens" : "max_tokens"] = maxTokens;
        if (isReasoningModel)
            requestBody["reasoning_effort"] = reasoningEffort;

        var maxRetries =
            int.TryParse(_configuration["Model:MaxRetries"], out var configuredRetries) && configuredRetries >= 0
                ? configuredRetries
                : 3;

        var serializedBody = JsonSerializer.Serialize(requestBody);
        var approximatePromptTokens = serializedBody.Length / 4;

        HttpResponseMessage? response = null;
        string responseBody = string.Empty;
        var startedAt = DateTime.UtcNow;
        var degraded = 0;
        var toolFormatRetries = 0;

        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}{chatPath}");
            if (!string.IsNullOrWhiteSpace(apiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json");

            response = await _httpClient.SendAsync(request, cancellationToken);
            responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if ((int)response.StatusCode == 400 &&
                degraded < 4 &&
                TryDegradeRequest(responseBody, requestBody, out var degradedField))
            {
                degraded++;
                Console.WriteLine($"Tool model rejected '{degradedField}' (HTTP 400); retrying without it.");
                response.Dispose();
                response = null;
                continue;
            }

            // Groq occasionally returns HTTP 400 tool_use_failed when a model emits malformed tool JSON; retry once.
            if ((int)response.StatusCode == 400 &&
                toolFormatRetries < 1 &&
                responseBody.Contains("tool_use_failed", StringComparison.OrdinalIgnoreCase))
            {
                toolFormatRetries++;
                Console.WriteLine("Model returned tool_use_failed (HTTP 400); retrying once.");
                response.Dispose();
                response = null;
                continue;
            }

            var rateLimited = (int)response.StatusCode == 429 || (int)response.StatusCode >= 500;
            if (!rateLimited || attempt >= maxRetries) break;

            var wait = RetryDelay(response, attempt);
            Console.WriteLine($"Model returned {(int)response.StatusCode}; retrying in {wait.TotalSeconds:0.#}s (attempt {attempt + 1}/{maxRetries}).");
            response.Dispose();
            response = null;
            await Delay(wait, cancellationToken);
        }

        var elapsed = DateTime.UtcNow - startedAt;
        Console.WriteLine(
            $"Tool model request ({model}) {(response is { IsSuccessStatusCode: true } ? "succeeded" : "failed")} in " +
            $"{elapsed.TotalMilliseconds:0} ms (~{approximatePromptTokens} tokens)");

        if (response is null)
            throw new InvalidOperationException("Model request produced no response.");

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"Model endpoint returned {(int)response.StatusCode} {response.StatusCode}: {responseBody}");
            }
        }

        using var doc = JsonDocument.Parse(responseBody);
        if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            throw new InvalidOperationException("Model returned no choices.");

        var choice = choices[0];
        var messageEl = choice.GetProperty("message");
        var finishReason = choice.TryGetProperty("finish_reason", out var finish) ? finish.ToString() : "?";

        if (doc.RootElement.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
        {
            var pt = usageEl.TryGetProperty("prompt_tokens", out var ptp) && ptp.TryGetInt32(out var ptn) ? ptn : approximatePromptTokens;
            var ct2 = usageEl.TryGetProperty("completion_tokens", out var ctp) && ctp.TryGetInt32(out var ctn) ? ctn : 0;
            var cached = usageEl.TryGetProperty("prompt_tokens_details", out var ptd) &&
                         ptd.ValueKind == JsonValueKind.Object &&
                         ptd.TryGetProperty("cached_tokens", out var cp) && cp.TryGetInt32(out var cn)
                ? cn
                : 0;
            LastUsage = new PromptUsage(pt, cached, ct2, finishReason);
            _usageTracker?.Record(model, pt, cached, ct2);
            var cacheNote = cached > 0 ? $", {cached} cached ({cached * 100.0 / Math.Max(1, pt):0}%)" : string.Empty;
            Console.WriteLine($"Tool model tokens: prompt {pt}{cacheNote}, completion {ct2}, finish {finishReason}");
        }

        var contentText = string.Empty;
        if (messageEl.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
        {
            contentText = System.Text.RegularExpressions.Regex.Replace(
                contentEl.GetString() ?? string.Empty,
                @"<think>.*?</think>",
                string.Empty,
                System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        }

        JsonElement? messageExtraContent = messageEl.TryGetProperty("extra_content", out var mec)
            ? mec.Clone()
            : null;

        var calls = new List<ToolCall>();
        if (messageEl.TryGetProperty("tool_calls", out var tcEl) && tcEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in tcEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("id", out var idp) && idp.ValueKind == JsonValueKind.String
                    ? idp.GetString() ?? $"call_{calls.Count + 1}"
                    : $"call_{calls.Count + 1}";
                if (!item.TryGetProperty("function", out var fn) || fn.ValueKind != JsonValueKind.Object) continue;
                var name = fn.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String
                    ? np.GetString() ?? string.Empty
                    : string.Empty;
                var argsJson = fn.TryGetProperty("arguments", out var ap)
                    ? (ap.ValueKind == JsonValueKind.String ? ap.GetString() ?? "{}" : ap.GetRawText())
                    : "{}";
                JsonElement? callExtraContent = item.TryGetProperty("extra_content", out var cec)
                    ? cec.Clone()
                    : null;
                if (!string.IsNullOrWhiteSpace(name))
                    calls.Add(new ToolCall(id, name.Trim(), argsJson, callExtraContent));
            }
        }

        return new ToolChatReply(contentText, calls, finishReason, messageExtraContent);
    }

    /// <summary>
    /// A reasoning model can spend the whole completion budget thinking and return empty
    /// content with finish_reason "length". Say so instead of leaving a silent blank reply.
    /// </summary>
    private static void LogEmptyContent(JsonElement usage, string finishReason)
    {
        var reasoningTokens = usage.ValueKind == JsonValueKind.Object &&
                              usage.TryGetProperty("completion_tokens_details", out var details) &&
                              details.ValueKind == JsonValueKind.Object &&
                              details.TryGetProperty("reasoning_tokens", out var rt) &&
                              rt.TryGetInt32(out var count)
            ? count
            : -1;

        Console.WriteLine(
            $"Model returned empty content (finish_reason={finishReason}" +
            (reasoningTokens >= 0 ? $", reasoning_tokens={reasoningTokens}" : string.Empty) +
            "). If finish_reason is 'length', raise Model__MaxTokens or lower Model__ReasoningEffort.");
    }

    /// <summary>
    /// OpenAI-compatible hosts disagree about the reasoning/JSON fields. When a 400 names a
    /// field, remove it or switch to its equivalent so the next attempt can use the same prompt.
    /// </summary>
    private static bool TryDegradeRequest(
        string body,
        Dictionary<string, object?> request,
        out string field)
    {
        field = string.Empty;

        bool Mentions(params string[] names) =>
            names.Any(name => body.Contains(name, StringComparison.OrdinalIgnoreCase));

        if (request.ContainsKey("response_format") &&
            Mentions("response_format", "json_validate_failed", "json_object", "response format"))
        {
            request.Remove("response_format");
            field = "response_format";
            return true;
        }

        if (request.ContainsKey("max_completion_tokens") &&
            Mentions("max_completion_tokens"))
        {
            request["max_tokens"] = request["max_completion_tokens"];
            request.Remove("max_completion_tokens");
            field = "max_completion_tokens (switched to max_tokens)";
            return true;
        }

        if (request.ContainsKey("max_tokens") && Mentions("max_tokens"))
        {
            request["max_completion_tokens"] = request["max_tokens"];
            request.Remove("max_tokens");
            field = "max_tokens (switched to max_completion_tokens)";
            return true;
        }

        if (request.ContainsKey("reasoning_effort") &&
            Mentions("reasoning_effort", "reasoning effort"))
        {
            request.Remove("reasoning_effort");
            field = "reasoning_effort";
            return true;
        }

        if (request.ContainsKey("temperature") && Mentions("temperature"))
        {
            request.Remove("temperature");
            field = "temperature";
            return true;
        }

        return false;
    }

    /// <summary>
    /// How long to wait before retrying a rate-limited request. Prefers the server's own
    /// instruction (Retry-After, or Groq's x-ratelimit-reset-tokens), capped so a run cannot
    /// stall for minutes; otherwise exponential backoff.
    /// </summary>
    private static TimeSpan RetryDelay(HttpResponseMessage response, int attempt)
    {
        var serverHint = response.Headers.RetryAfter switch
        {
            { Delta: { } delta } when delta > TimeSpan.Zero => delta,
            { Date: { } date } => date - DateTimeOffset.UtcNow,
            _ => TimeSpan.Zero
        };

        if (serverHint <= TimeSpan.Zero &&
            response.Headers.TryGetValues("x-ratelimit-reset-tokens", out var resets) &&
            resets.FirstOrDefault() is { } resetText)
        {
            serverHint = ParseDuration(resetText);
        }

        if (serverHint > TimeSpan.Zero)
        {
            var cap = TimeSpan.FromSeconds(30);
            return serverHint > cap ? cap : serverHint;
        }

        var seconds = Math.Min(8, Math.Pow(2, attempt));
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Parses "450ms", "8s", "1m2.5s" or a bare number of seconds.</summary>
    private static TimeSpan ParseDuration(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return TimeSpan.Zero;

        double total = 0;
        var number = string.Empty;

        foreach (var c in text)
        {
            if (char.IsDigit(c) || c == '.')
            {
                number += c;
                continue;
            }

            if (number.Length == 0) continue;
            if (!double.TryParse(number, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var value))
            {
                number = string.Empty;
                continue;
            }

            total += c switch
            {
                'm' => value * 60,
                'h' => value * 3600,
                _ => value // 's' or 'ms' treated as seconds; close enough for a backoff
            };
            number = string.Empty;
        }

        if (number.Length > 0 &&
            double.TryParse(number, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var trailing))
            total += trailing;

        return TimeSpan.FromSeconds(Math.Max(0, total));
    }
}