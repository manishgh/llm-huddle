namespace LlmHuddle.Core.Caching;

/// <summary>Only optional historical summaries may be omitted. Evidence and constraints are atomic.</summary>
public sealed record ReviewContextPolicy
{
    public int MaxInputTokens { get; init; } = 16_000;
    public int MaxOutputTokens { get; init; } = 2_048;
    public string Version { get; init; } = "review-context-v1";
    public int MaxHistoryTurns { get; init; } = 4;
    public int MaxHistoryTokens { get; init; } = 1_200;
    [System.Text.Json.Serialization.JsonIgnore]
    public IReviewHistorySelector HistorySelector { get; init; } = new RecentReviewHistorySelector();
}

/// <summary>Extension hook for domain-specific optional-history relevance; mandatory evidence is never passed here.</summary>
public interface IReviewHistorySelector
{
    IReadOnlyList<string> Select(IReadOnlyList<string> history, ReviewContextPolicy policy);
}

public sealed class RecentReviewHistorySelector : IReviewHistorySelector
{
    public IReadOnlyList<string> Select(IReadOnlyList<string> history, ReviewContextPolicy policy)
    {
        var selected = new List<string>();
        var tokens = 0;
        foreach (var turn in history.Reverse())
        {
            // Generated review notifications duplicate the mandatory patch and prior-verdict evidence.
            if (turn.StartsWith("[ReviewRequest]", StringComparison.Ordinal) ||
                turn.StartsWith("[ReviewVerdict]", StringComparison.Ordinal)) continue;
            var cost = TokenEstimator.EstimateTokens(turn);
            if (selected.Count >= policy.MaxHistoryTurns || tokens + cost > policy.MaxHistoryTokens) continue;
            selected.Add(turn);
            tokens += cost;
        }
        selected.Reverse();
        return selected.AsReadOnly();
    }
}

public sealed record ReviewEvidenceManifest(string PolicyVersion, string EvidenceHash,
    int EvidenceCharacters, int IncludedHistoryTurns, int OmittedHistoryTurns, bool FullEvidenceCoverage)
{
    public IReadOnlyList<string> ChangedPaths { get; init; } = [];
    public int IncludedHunks { get; init; }
    public int OmittedHunks { get; init; }
    public string MandatoryContextHash { get; init; } = "";
    public string? BaseRevision { get; init; }
    public string? HeadRevision { get; init; }
}

public sealed class ReviewContextCapacityException(string message) : InvalidOperationException(message);
