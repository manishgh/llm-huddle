using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;

namespace LlmHuddle.Infrastructure.Connectors;

public sealed class CliSubprocessBackend : IModelBackend
{
    public string Kind => "cli";

    public async Task<ModelExecutionResult> ExecuteAsync(
        ModelBackendProfile profile,
        CompiledPrompt prompt,
        string? workingDirectory = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(profile.Command))
        {
            return new ModelExecutionResult(false, false, string.Empty, 0, 0, 0, 0, ErrorMessage: "CLI profile Command is empty.");
        }

        var fullPrompt = $"{prompt.RenderSystemPrompt()}\n\n{prompt.RenderUserPrompt()}";
        var psi = new ProcessStartInfo
        {
            FileName = profile.Command,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Directory.GetCurrentDirectory() : workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var pipeViaStdin = fullPrompt.Length > 6000 || !profile.Arguments.Any(a => a.Contains("{prompt}", StringComparison.Ordinal));
        foreach (var arg in profile.Arguments)
        {
            var boundedArg = arg.Replace("{max_output_tokens}", (prompt.OutputTokenLimit ?? 4096).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
            if (arg.Contains("{prompt}", StringComparison.Ordinal))
            {
                psi.ArgumentList.Add(pipeViaStdin ? boundedArg.Replace("{prompt}", "-", StringComparison.Ordinal) : boundedArg.Replace("{prompt}", fullPrompt, StringComparison.Ordinal));
            }
            else
            {
                psi.ArgumentList.Add(boundedArg);
            }
        }

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return new ModelExecutionResult(false, false, string.Empty, 0, 0, 0, 0, ErrorMessage: $"Failed to start '{profile.Command}'.");
            }

            if (pipeViaStdin)
            {
                await proc.StandardInput.WriteAsync(fullPrompt.AsMemory(), ct);
            }

            proc.StandardInput.Close();

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            var combined = $"{stdout}\n{stderr}";

            // Explicit Codex JSONL can include completed, billed turns even before a failing exit.
            if (profile.Arguments.Contains("--json") && profile.Arguments.Contains("exec") &&
                TryParseCodexJson(stdout, out var reported))
                return Bound(reported with
                {
                    Success = proc.ExitCode == 0 && reported.Success,
                    IsRateLimited = proc.ExitCode != 0 && IsRateLimitText(combined),
                    UsageSource = proc.ExitCode != 0 ? "provider_partial" : reported.UsageSource
                });

            if (proc.ExitCode != 0)
            {
                var rateLimited = IsRateLimitText(combined);
                return new ModelExecutionResult(
                    Success: false,
                    IsRateLimited: rateLimited,
                    OutputText: stdout,
                    UncachedInputTokens: 0,
                    CachedReadTokens: 0,
                    CacheWriteTokens: 0,
                    OutputTokens: 0,
                    ErrorMessage: string.IsNullOrWhiteSpace(stderr) ? $"Process exited with code {proc.ExitCode}" : stderr.Trim());
            }

            return Bound(new ModelExecutionResult(
                Success: true,
                IsRateLimited: false,
                OutputText: stdout.Trim(),
                UncachedInputTokens: prompt.TotalEstimatedTokens,
                CachedReadTokens: 0,
                CacheWriteTokens: 0,
                OutputTokens: TokenEstimator.EstimateTokens(stdout)) { UsageSource = "local_estimate" });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ModelExecutionResult(false, false, string.Empty, 0, 0, 0, 0, ErrorMessage: ex.Message);
        }

        ModelExecutionResult Bound(ModelExecutionResult result)
            => EnforceOutputLimit(result, prompt.OutputTokenLimit,
                profile.Arguments.Any(a => a.Contains("{max_output_tokens}", StringComparison.Ordinal)));
    }

    internal static ModelExecutionResult EnforceOutputLimit(ModelExecutionResult result, int? outputLimit, bool configuredArgument)
        {
            var exceeded = outputLimit is { } limit &&
                (result.OutputTokens >= limit || TokenEstimator.EstimateTokens(result.OutputText) >= limit);
            return result with { Success = result.Success && !exceeded, OutputTruncated = exceeded,
                OutputLimitSupport = configuredArgument ? "configured-cli-argument" : "postflight-only",
                ErrorMessage = exceeded ? "CLI response reached the review output budget; human review is required." : result.ErrorMessage };
        }

    internal static bool TryParseCodexJson(string stdout, out ModelExecutionResult result)
    {
        result = new ModelExecutionResult(true, false, "", 0, 0, 0, 0);
        var messages = new List<string>();
        var rawUsage = new List<string>();
        int input = 0, cached = 0, output = 0;
        var failed = false;
        var partial = false;
        try
        {
            foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var type)) return false;
                if (type.GetString() == "item.completed" && root.TryGetProperty("item", out var item) &&
                    item.TryGetProperty("type", out var itemType) && itemType.GetString() == "agent_message" &&
                    item.TryGetProperty("text", out var text)) messages.Add(text.GetString() ?? "");
                if (type.GetString() == "turn.completed")
                {
                    if (!root.TryGetProperty("usage", out var usage) ||
                        !usage.TryGetProperty("input_tokens", out var inp) || !inp.TryGetInt32(out var i) ||
                        !usage.TryGetProperty("cached_input_tokens", out var cache) || !cache.TryGetInt32(out var c) ||
                        !usage.TryGetProperty("output_tokens", out var outp) || !outp.TryGetInt32(out var o) ||
                        i < 0 || c < 0 || o < 0 || c > i) { partial = true; continue; }
                    input = checked(input + i - c); cached = checked(cached + c); output = checked(output + o);
                    rawUsage.Add(usage.GetRawText());
                }
                if (type.GetString() is "turn.failed" or "error") failed = true;
            }
            if (rawUsage.Count == 0 || (!failed && messages.Count == 0)) return false;
            result = new ModelExecutionResult(!failed, false, messages.LastOrDefault() ?? "", input, cached, 0, output,
                ErrorMessage: failed ? "Codex JSONL reported a failed turn." : null)
            { UsageSource = failed || partial ? "provider_partial" : "provider_reported", RawProviderUsage = "[" + string.Join(',', rawUsage) + "]" };
            return true;
        }
        catch (Exception ex) when (ex is JsonException or OverflowException) { return false; }
    }

    internal static bool IsRateLimitText(string text) =>
        text.Contains("429", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("usage limit", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("quota exceeded", StringComparison.OrdinalIgnoreCase);
}

public sealed class AnthropicApiBackend(HttpClient? httpClient = null) : IModelBackend
{
    private readonly HttpClient _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };

    public string Kind => "anthropic";

    public async Task<ModelExecutionResult> ExecuteAsync(
        ModelBackendProfile profile,
        CompiledPrompt prompt,
        string? workingDirectory = null,
        CancellationToken ct = default)
    {
        var apiKey = ResolveApiKey(profile);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new ModelExecutionResult(false, false, string.Empty, 0, 0, 0, 0,
                ErrorMessage: $"Missing API key in env var '{profile.ApiKeyEnvVar ?? "ANTHROPIC_API_KEY"}'.");
        }

        var endpoint = string.IsNullOrWhiteSpace(profile.EndpointUrl)
            ? "https://api.anthropic.com/v1/messages"
            : profile.EndpointUrl;

        var systemBlocks = prompt.Blocks
            .Where(b => b.Zone is PromptStabilityZone.Zone0FrozenGlobal or PromptStabilityZone.Zone1PinnedContextPack)
            .Select(b => new Dictionary<string, object>
            {
                ["type"] = "text",
                ["text"] = b.Content,
                ["cache_control"] = new Dictionary<string, string> { ["type"] = "ephemeral" }
            })
            .ToList();

        var userBlocks = new List<Dictionary<string, object>>();
        foreach (var b in prompt.Blocks.Where(b => b.Zone is PromptStabilityZone.Zone2AppendOnlySpine or PromptStabilityZone.Zone3VolatileDelta))
        {
            var dict = new Dictionary<string, object>
            {
                ["type"] = "text",
                ["text"] = b.Content
            };
            if (b.Cacheable)
            {
                dict["cache_control"] = new Dictionary<string, string> { ["type"] = "ephemeral" };
            }

            userBlocks.Add(dict);
        }

        var payload = new Dictionary<string, object>
        {
            ["model"] = profile.ModelId,
            ["max_tokens"] = prompt.OutputTokenLimit ?? 4096,
            ["system"] = systemBlocks,
            ["messages"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["role"] = "user",
                    ["content"] = userBlocks
                }
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-api-key", apiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");

        using var resp = await _http.SendAsync(req, ct);
        var rawBody = await resp.Content.ReadAsStringAsync(ct);

        if (resp.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return AnthropicApiBackend.WithProviderUsage(new ModelExecutionResult(false, true, string.Empty, 0, 0, 0, 0, ErrorMessage: rawBody), rawBody, resp);
        }

        if (!resp.IsSuccessStatusCode)
        {
            return AnthropicApiBackend.WithProviderUsage(new ModelExecutionResult(false, false, string.Empty, 0, 0, 0, 0,
                ErrorMessage: $"Anthropic HTTP {(int)resp.StatusCode}: {rawBody}"), rawBody, resp);
        }

        using var doc = JsonDocument.Parse(rawBody);
        var root = doc.RootElement;
        var textSb = new StringBuilder();
        if (root.TryGetProperty("content", out var contentArr) && contentArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in contentArr.EnumerateArray())
            {
                if (item.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    textSb.AppendLine(t.GetString());
                }
            }
        }

        int uncachedIn = 0, cacheRead = 0, cacheWrite = 0, outTokens = 0;
        if (root.TryGetProperty("usage", out var usage))
        {
            uncachedIn = GetInt(usage, "input_tokens");
            cacheRead = GetInt(usage, "cache_read_input_tokens");
            cacheWrite = GetInt(usage, "cache_creation_input_tokens");
            outTokens = GetInt(usage, "output_tokens");
        }

        return AnthropicApiBackend.WithProviderUsage(new ModelExecutionResult(
            Success: true,
            IsRateLimited: false,
            OutputText: textSb.ToString().Trim(),
            UncachedInputTokens: uncachedIn,
            CachedReadTokens: cacheRead,
            CacheWriteTokens: cacheWrite,
            OutputTokens: outTokens), rawBody, resp);
    }

    internal static ModelExecutionResult WithProviderUsage(ModelExecutionResult result, string body, HttpResponseMessage response)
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
            result = result with { OutputLimitSupport = "native", OutputTruncated = truncated,
                Success = result.Success && !truncated, ErrorMessage = truncated ? "Provider output limit reached; review is incomplete." : result.ErrorMessage };
            if (requestId is null && root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                requestId = id.GetString();
            var gemini = root.TryGetProperty("usageMetadata", out var usage);
            if (!gemini && !root.TryGetProperty("usage", out usage))
                return result with { ProviderRequestId = requestId };
            var inputName = gemini ? "promptTokenCount" : usage.TryGetProperty("prompt_tokens", out _) ? "prompt_tokens" : "input_tokens";
            var outputName = gemini ? "candidatesTokenCount" : inputName == "prompt_tokens" ? "completion_tokens" : "output_tokens";
            var complete = usage.TryGetProperty(inputName, out var input) && input.TryGetInt32(out _) &&
                usage.TryGetProperty(outputName, out var output) && output.TryGetInt32(out _);
            var cached = gemini ? GetInt(usage, "cachedContentTokenCount") : GetInt(usage, "cache_read_input_tokens");
            if (usage.TryGetProperty("prompt_tokens_details", out var details)) cached = GetInt(details, "cached_tokens");
            var inputTokens = GetInt(usage, inputName);
            var outputTokens = GetInt(usage, outputName);
            var writes = GetInt(usage, "cache_creation_input_tokens");
            var thoughts = gemini ? GetInt(usage, "thoughtsTokenCount") : 0;
            complete = complete && inputTokens >= 0 && outputTokens >= 0 && cached >= 0 && writes >= 0 && thoughts >= 0 &&
                (inputName == "input_tokens" || cached <= inputTokens);
            return result with
            {
                UsageSource = complete ? "provider_reported" : "provider_partial",
                RawProviderUsage = usage.GetRawText(), ProviderRequestId = requestId,
                UncachedInputTokens = Math.Max(0, inputName == "input_tokens" ? inputTokens : inputTokens - cached),
                CachedReadTokens = Math.Max(0, cached), CacheWriteTokens = Math.Max(0, writes),
                OutputTokens = checked(Math.Max(0, outputTokens) + Math.Max(0, thoughts))
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or OverflowException)
        { return result with { ProviderRequestId = requestId }; }
    }

    internal static string? ResolveApiKey(ModelBackendProfile profile) =>
        string.IsNullOrWhiteSpace(profile.ApiKeyEnvVar)
            ? null
            : Environment.GetEnvironmentVariable(profile.ApiKeyEnvVar);

    internal static int GetInt(JsonElement obj, string propName) =>
        obj.TryGetProperty(propName, out var p) && p.TryGetInt32(out var v) ? v : 0;
}

public sealed class OpenAiCompatibleBackend(HttpClient? httpClient = null) : IModelBackend
{
    private readonly HttpClient _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };

    public string Kind => "openai-compatible";

    public async Task<ModelExecutionResult> ExecuteAsync(
        ModelBackendProfile profile,
        CompiledPrompt prompt,
        string? workingDirectory = null,
        CancellationToken ct = default)
    {
        var apiKey = AnthropicApiBackend.ResolveApiKey(profile);
        if (profile.Billing == LlmHuddle.Core.Protocol.BillingMode.MeteredApi && string.IsNullOrWhiteSpace(apiKey))
        {
            return new ModelExecutionResult(false, false, string.Empty, 0, 0, 0, 0,
                ErrorMessage: $"Missing API key in env var '{profile.ApiKeyEnvVar ?? "OPENAI_API_KEY"}'.");
        }

        var endpoint = string.IsNullOrWhiteSpace(profile.EndpointUrl)
            ? "https://api.openai.com/v1/chat/completions"
            : profile.EndpointUrl;

        // Strict static-to-dynamic ordering maximizes automatic prefix cache hits
        var messages = new List<Dictionary<string, string>>
        {
            new()
            {
                ["role"] = "system",
                ["content"] = prompt.RenderSystemPrompt()
            }
        };

        foreach (var b in prompt.Blocks.Where(b => b.Zone is PromptStabilityZone.Zone2AppendOnlySpine or PromptStabilityZone.Zone3VolatileDelta))
        {
            messages.Add(new Dictionary<string, string>
            {
                ["role"] = "user",
                ["content"] = b.Content
            });
        }

        var payload = new Dictionary<string, object>
        {
            ["model"] = profile.ModelId,
            ["messages"] = messages
        };
        if (prompt.OutputTokenLimit is { } outputLimit) payload["max_completion_tokens"] = outputLimit;

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using var resp = await _http.SendAsync(req, ct);
        var rawBody = await resp.Content.ReadAsStringAsync(ct);

        if (resp.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return AnthropicApiBackend.WithProviderUsage(new ModelExecutionResult(false, true, string.Empty, 0, 0, 0, 0, ErrorMessage: rawBody), rawBody, resp);
        }

        if (!resp.IsSuccessStatusCode)
        {
            return AnthropicApiBackend.WithProviderUsage(new ModelExecutionResult(false, false, string.Empty, 0, 0, 0, 0,
                ErrorMessage: $"OpenAI-Compatible HTTP {(int)resp.StatusCode}: {rawBody}"), rawBody, resp);
        }

        using var doc = JsonDocument.Parse(rawBody);
        var root = doc.RootElement;
        var outputText = string.Empty;
        if (root.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0 &&
            choices[0].TryGetProperty("message", out var msgObj) &&
            msgObj.TryGetProperty("content", out var contentProp))
        {
            outputText = contentProp.GetString() ?? string.Empty;
        }

        int totalPrompt = 0, cachedPrompt = 0, outTokens = 0;
        if (root.TryGetProperty("usage", out var usage))
        {
            totalPrompt = AnthropicApiBackend.GetInt(usage, "prompt_tokens");
            outTokens = AnthropicApiBackend.GetInt(usage, "completion_tokens");
            if (usage.TryGetProperty("prompt_tokens_details", out var details))
            {
                cachedPrompt = AnthropicApiBackend.GetInt(details, "cached_tokens");
            }
        }

        var uncachedPrompt = Math.Max(0, totalPrompt - cachedPrompt);
        return AnthropicApiBackend.WithProviderUsage(new ModelExecutionResult(
            Success: true,
            IsRateLimited: false,
            OutputText: outputText.Trim(),
            UncachedInputTokens: uncachedPrompt,
            CachedReadTokens: cachedPrompt,
            CacheWriteTokens: 0,
            OutputTokens: outTokens), rawBody, resp);
    }
}

public sealed class GeminiApiBackend(HttpClient? httpClient = null) : IModelBackend
{
    private readonly HttpClient _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };

    public string Kind => "gemini";

    public async Task<ModelExecutionResult> ExecuteAsync(
        ModelBackendProfile profile,
        CompiledPrompt prompt,
        string? workingDirectory = null,
        CancellationToken ct = default)
    {
        var apiKey = AnthropicApiBackend.ResolveApiKey(profile);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new ModelExecutionResult(false, false, string.Empty, 0, 0, 0, 0,
                ErrorMessage: $"Missing API key in env var '{profile.ApiKeyEnvVar ?? "GEMINI_API_KEY"}'.");
        }

        var baseEndpoint = (string.IsNullOrWhiteSpace(profile.EndpointUrl)
            ? "https://generativelanguage.googleapis.com/v1beta"
            : profile.EndpointUrl).TrimEnd('/');
        var url = $"{baseEndpoint}/models/{profile.ModelId}:generateContent";

        var userParts = prompt.Blocks
            .Where(b => b.Zone is PromptStabilityZone.Zone2AppendOnlySpine or PromptStabilityZone.Zone3VolatileDelta)
            .Select(b => new Dictionary<string, string> { ["text"] = b.Content })
            .ToList();

        var payload = new Dictionary<string, object>
        {
            ["systemInstruction"] = new Dictionary<string, object>
            {
                ["parts"] = new[]
                {
                    new Dictionary<string, string> { ["text"] = prompt.RenderSystemPrompt() }
                }
            },
            ["contents"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["role"] = "user",
                    ["parts"] = userParts
                }
            }
        };

        if (prompt.OutputTokenLimit is { } outputLimit)
            payload["generationConfig"] = new Dictionary<string, object> { ["maxOutputTokens"] = outputLimit };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-goog-api-key", apiKey);

        using var resp = await _http.SendAsync(req, ct);
        var rawBody = await resp.Content.ReadAsStringAsync(ct);

        if (resp.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return AnthropicApiBackend.WithProviderUsage(new ModelExecutionResult(false, true, string.Empty, 0, 0, 0, 0, ErrorMessage: rawBody), rawBody, resp);
        }

        if (!resp.IsSuccessStatusCode)
        {
            return AnthropicApiBackend.WithProviderUsage(new ModelExecutionResult(false, false, string.Empty, 0, 0, 0, 0,
                ErrorMessage: $"Gemini HTTP {(int)resp.StatusCode}: {rawBody}"), rawBody, resp);
        }

        using var doc = JsonDocument.Parse(rawBody);
        var root = doc.RootElement;
        var textSb = new StringBuilder();
        if (root.TryGetProperty("candidates", out var cands) &&
            cands.ValueKind == JsonValueKind.Array &&
            cands.GetArrayLength() > 0 &&
            cands[0].TryGetProperty("content", out var contentObj) &&
            contentObj.TryGetProperty("parts", out var parts) &&
            parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var t))
                {
                    textSb.AppendLine(t.GetString());
                }
            }
        }

        int totalPrompt = 0, cachedTokens = 0, outTokens = 0;
        if (root.TryGetProperty("usageMetadata", out var meta))
        {
            totalPrompt = AnthropicApiBackend.GetInt(meta, "promptTokenCount");
            cachedTokens = AnthropicApiBackend.GetInt(meta, "cachedContentTokenCount");
            outTokens = AnthropicApiBackend.GetInt(meta, "candidatesTokenCount");
        }

        var uncachedPrompt = Math.Max(0, totalPrompt - cachedTokens);
        return AnthropicApiBackend.WithProviderUsage(new ModelExecutionResult(
            Success: true,
            IsRateLimited: false,
            OutputText: textSb.ToString().Trim(),
            UncachedInputTokens: uncachedPrompt,
            CachedReadTokens: cachedTokens,
            CacheWriteTokens: 0,
            OutputTokens: outTokens), rawBody, resp);
    }
}
