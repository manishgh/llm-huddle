using LlmHuddle.Core.Configuration;

namespace LlmHuddle.Core.Interfaces;

/// <summary>A single text-only request: stable instructions plus the current conversation input.</summary>
public sealed record ModelPrompt(string SystemPrompt, string UserPrompt, int? OutputTokenLimit = null);

public sealed record ModelExecutionResult(
    bool Success,
    bool IsRateLimited,
    string OutputText,
    int UncachedInputTokens,
    int CachedReadTokens,
    int CacheWriteTokens,
    int OutputTokens,
    string? ErrorMessage = null)
{
    public bool OutputTruncated { get; init; }
    /// <summary><c>provider_reported</c> when the provider returned complete usage counters, otherwise <c>provider_partial</c> or <c>unknown</c>.</summary>
    public string UsageSource { get; init; } = "unknown";
    public string? ProviderRequestId { get; init; }
}

public interface IModelBackend
{
    string Kind { get; }
    Task<ModelExecutionResult> ExecuteAsync(ModelBackendProfile profile, ModelPrompt prompt, CancellationToken ct = default);
}
