using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;

namespace LlmHuddle.Infrastructure.Connectors;

/// <summary>Shared request and usage handling for the three provider APIs used by text-only planners.</summary>
public abstract class HttpModelBackend(HttpClient? httpClient) : IModelBackend
{
    private readonly HttpClient _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };

    public abstract string Kind { get; }
    protected abstract string DefaultEndpoint { get; }
    protected abstract string DefaultKeyVariable { get; }
    protected virtual bool RequiresKey(ModelBackendProfile profile) => true;
    protected abstract HttpRequestMessage BuildRequest(ModelBackendProfile profile, ModelPrompt prompt, string endpoint, string? apiKey);
    protected abstract string ReadText(JsonElement root);

    public async Task<ModelExecutionResult> ExecuteAsync(ModelBackendProfile profile, ModelPrompt prompt, CancellationToken ct = default)
    {
        var apiKey = string.IsNullOrWhiteSpace(profile.ApiKeyEnvVar) ? null : Environment.GetEnvironmentVariable(profile.ApiKeyEnvVar);
        if (RequiresKey(profile) && string.IsNullOrWhiteSpace(apiKey))
            return Failed($"Missing API key in env var '{profile.ApiKeyEnvVar ?? DefaultKeyVariable}'.");

        var endpoint = string.IsNullOrWhiteSpace(profile.EndpointUrl) ? DefaultEndpoint : profile.EndpointUrl;
        using var request = BuildRequest(profile, prompt, endpoint, apiKey);
        using var response = await _http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            return WithUsage(Failed(body) with { IsRateLimited = true }, body, response);
        if (!response.IsSuccessStatusCode)
            return WithUsage(Failed($"{Kind} HTTP {(int)response.StatusCode}: {body}"), body, response);

        using var doc = JsonDocument.Parse(body);
        return WithUsage(new ModelExecutionResult(true, false, ReadText(doc.RootElement).Trim(), 0, 0, 0, 0), body, response);
    }

    protected static StringContent Json(object payload) => new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private static ModelExecutionResult Failed(string message) => new(false, false, string.Empty, 0, 0, 0, 0, message);

    /// <summary>Reads provider usage counters and truncation flags from Anthropic, OpenAI-compatible and Gemini responses.</summary>
    internal static ModelExecutionResult WithUsage(ModelExecutionResult result, string body, HttpResponseMessage response)
    {
        var requestId = response.Headers.TryGetValues("request-id", out var ids) ? ids.FirstOrDefault() :
            response.Headers.TryGetValues("x-request-id", out ids) ? ids.FirstOrDefault() : null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var truncated = root.TryGetProperty("stop_reason", out var stop) && stop.GetString() == "max_tokens";
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
                truncated |= choices.EnumerateArray().Any(c => c.TryGetProperty("finish_reason", out var f) && f.GetString() == "length");
            if (root.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array)
                truncated |= candidates.EnumerateArray().Any(c => c.TryGetProperty("finishReason", out var f) && f.GetString() == "MAX_TOKENS");
            result = result with
            {
                OutputTruncated = truncated, Success = result.Success && !truncated,
                ErrorMessage = truncated ? "Provider output limit reached." : result.ErrorMessage
            };
            if (requestId is null && root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String) requestId = id.GetString();

            var gemini = root.TryGetProperty("usageMetadata", out var usage);
            if (!gemini && !root.TryGetProperty("usage", out usage)) return result with { ProviderRequestId = requestId };
            var inputName = gemini ? "promptTokenCount" : usage.TryGetProperty("prompt_tokens", out _) ? "prompt_tokens" : "input_tokens";
            var outputName = gemini ? "candidatesTokenCount" : inputName == "prompt_tokens" ? "completion_tokens" : "output_tokens";
            var complete = usage.TryGetProperty(inputName, out var input) && input.TryGetInt32(out _) &&
                usage.TryGetProperty(outputName, out var output) && output.TryGetInt32(out _);
            var cached = gemini ? Int(usage, "cachedContentTokenCount") : Int(usage, "cache_read_input_tokens");
            if (usage.TryGetProperty("prompt_tokens_details", out var details)) cached = Int(details, "cached_tokens");
            var inputTokens = Int(usage, inputName);
            var outputTokens = Int(usage, outputName);
            var writes = Int(usage, "cache_creation_input_tokens");
            var thoughts = gemini ? Int(usage, "thoughtsTokenCount") : 0;
            complete = complete && inputTokens >= 0 && outputTokens >= 0 && cached >= 0 && writes >= 0 && thoughts >= 0 &&
                (inputName == "input_tokens" || cached <= inputTokens);
            return result with
            {
                UsageSource = complete ? "provider_reported" : "provider_partial", ProviderRequestId = requestId,
                UncachedInputTokens = Math.Max(0, inputName == "input_tokens" ? inputTokens : inputTokens - cached),
                CachedReadTokens = Math.Max(0, cached), CacheWriteTokens = Math.Max(0, writes),
                OutputTokens = checked(Math.Max(0, outputTokens) + Math.Max(0, thoughts))
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or OverflowException)
        { return result with { ProviderRequestId = requestId }; }
    }

    private static int Int(JsonElement obj, string name) => obj.TryGetProperty(name, out var p) && p.TryGetInt32(out var v) ? v : 0;
}

public sealed class AnthropicApiBackend(HttpClient? httpClient = null) : HttpModelBackend(httpClient)
{
    private const int MinAnthropicCacheBytes = 4096; // ~1,024 tokens minimum required by Anthropic ephemeral cache breakpoint.
    public override string Kind => "anthropic";
    protected override string DefaultEndpoint => "https://api.anthropic.com/v1/messages";
    protected override string DefaultKeyVariable => "ANTHROPIC_API_KEY";

    protected override HttpRequestMessage BuildRequest(ModelBackendProfile profile, ModelPrompt prompt, string endpoint, string? apiKey)
    {
        // System instructions and sufficiently sized static huddle prefix are marked for Anthropic prompt caching.
        var useTwoBlockCache = !string.IsNullOrEmpty(prompt.StaticUserPrefix) &&
            Encoding.UTF8.GetByteCount(prompt.SystemPrompt) + Encoding.UTF8.GetByteCount(prompt.StaticUserPrefix) >= MinAnthropicCacheBytes;

        object[] userBlocks = useTwoBlockCache
            ? [
                new { type = "text", text = prompt.StaticUserPrefix!, cache_control = new { type = "ephemeral" } },
                new { type = "text", text = prompt.UserPrompt }
              ]
            : [new { type = "text", text = prompt.CombinedUserPrompt }];

        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = Json(new Dictionary<string, object>
            {
                ["model"] = profile.ModelId,
                ["max_tokens"] = prompt.OutputTokenLimit ?? 4096,
                ["system"] = new[] { new { type = "text", text = prompt.SystemPrompt, cache_control = new { type = "ephemeral" } } },
                ["messages"] = new[] { new { role = "user", content = userBlocks } }
            })
        };
        request.Headers.Add("x-api-key", apiKey);
        request.Headers.Add("anthropic-version", "2023-06-01");
        return request;
    }

    protected override string ReadText(JsonElement root) =>
        root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
            ? string.Join('\n', content.EnumerateArray().Where(i => i.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                .Select(i => i.GetProperty("text").GetString()))
            : string.Empty;
}

public sealed class OpenAiCompatibleBackend(HttpClient? httpClient = null) : HttpModelBackend(httpClient)
{
    public override string Kind => "openai-compatible";
    protected override string DefaultEndpoint => "https://api.openai.com/v1/chat/completions";
    protected override string DefaultKeyVariable => "OPENAI_API_KEY";
    protected override bool RequiresKey(ModelBackendProfile profile) => profile.Billing == BillingMode.MeteredApi;

    protected override HttpRequestMessage BuildRequest(ModelBackendProfile profile, ModelPrompt prompt, string endpoint, string? apiKey)
    {
        // CombinedUserPrompt orders static huddle prefix keys strictly before dynamic turn state for OpenAI automatic prefix caching.
        var payload = new Dictionary<string, object>
        {
            ["model"] = profile.ModelId,
            ["messages"] = new[] { new { role = "system", content = prompt.SystemPrompt }, new { role = "user", content = prompt.CombinedUserPrompt } }
        };
        if (prompt.OutputTokenLimit is { } limit) payload["max_completion_tokens"] = limit;
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = Json(payload) };
        if (!string.IsNullOrWhiteSpace(apiKey)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return request;
    }

    protected override string ReadText(JsonElement root) =>
        root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
        choices[0].TryGetProperty("message", out var message) && message.TryGetProperty("content", out var content)
            ? content.GetString() ?? string.Empty
            : string.Empty;
}

public sealed class GeminiApiBackend(HttpClient? httpClient = null) : HttpModelBackend(httpClient)
{
    public override string Kind => "gemini";
    protected override string DefaultEndpoint => "https://generativelanguage.googleapis.com/v1beta";
    protected override string DefaultKeyVariable => "GEMINI_API_KEY";

    protected override HttpRequestMessage BuildRequest(ModelBackendProfile profile, ModelPrompt prompt, string endpoint, string? apiKey)
    {
        var payload = new Dictionary<string, object>
        {
            ["systemInstruction"] = new { parts = new[] { new { text = prompt.SystemPrompt } } },
            ["contents"] = new[] { new { role = "user", parts = new[] { new { text = prompt.CombinedUserPrompt } } } }
        };
        if (prompt.OutputTokenLimit is { } limit) payload["generationConfig"] = new { maxOutputTokens = limit };
        var request = new HttpRequestMessage(HttpMethod.Post, $"{endpoint.TrimEnd('/')}/models/{profile.ModelId}:generateContent") { Content = Json(payload) };
        request.Headers.Add("x-goog-api-key", apiKey);
        return request;
    }

    protected override string ReadText(JsonElement root) =>
        root.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array && candidates.GetArrayLength() > 0 &&
        candidates[0].TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array
            ? string.Join('\n', parts.EnumerateArray().Where(p => p.TryGetProperty("text", out _)).Select(p => p.GetProperty("text").GetString()))
            : string.Empty;
}
