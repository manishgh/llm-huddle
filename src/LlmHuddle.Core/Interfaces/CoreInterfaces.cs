using LlmHuddle.Core.Configuration;

namespace LlmHuddle.Core.Interfaces;

/// <summary>A single text-only request: stable instructions, optional cacheable static huddle prefix, plus dynamic turn state.</summary>
public sealed record ModelPrompt(string SystemPrompt, string UserPrompt, int? OutputTokenLimit = null, string? StaticUserPrefix = null)
{
    public string CombinedUserPrompt
    {
        get
        {
            if (string.IsNullOrEmpty(StaticUserPrefix)) return UserPrompt;
            var left = StaticUserPrefix.Trim();
            var right = UserPrompt.Trim();
            if (left.Length >= 2 && right.Length >= 2 &&
                left.StartsWith('{') && left.EndsWith('}') &&
                right.StartsWith('{') && right.EndsWith('}'))
            {
                var leftInner = left[1..^1].Trim();
                var rightInner = right[1..^1].Trim();
                if (leftInner.Length == 0) return right;
                if (rightInner.Length == 0) return left;
                return "{" + leftInner + "," + rightInner + "}";
            }
            return StaticUserPrefix + "\n" + UserPrompt;
        }
    }
}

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
