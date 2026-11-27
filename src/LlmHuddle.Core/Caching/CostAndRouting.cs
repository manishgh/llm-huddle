using System.Text;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;

namespace LlmHuddle.Core.Caching;

public static class DeduplicationKeyBuilder
{
    // JSON framing preserves boundaries and every byte of the effective prompt (including whitespace).
    public static string BuildCompleteKey(string operationKind, CompiledPrompt prompt,
        ModelBackendProfile profile, string workspaceIdentity, bool requireStructuredReview, string? backendFingerprint = null)
    {
        var canonical = System.Text.Json.JsonSerializer.Serialize(new
        {
            Version = "relay-inference-v2", Operation = operationKind,
            Workspace = workspaceIdentity, StructuredReview = requireStructuredReview,
            Schema = requireStructuredReview ? "cmrp-v1" : "text-v1",
            System = prompt.RenderSystemPrompt(), User = prompt.RenderUserPrompt(),
            Blocks = prompt.Blocks.Select(b => new { b.Zone, b.Label, b.Content, b.Cacheable }),
            PolicyVersion = prompt.EvidenceManifest?.PolicyVersion,
            EvidenceHash = prompt.EvidenceManifest?.EvidenceHash,
            MandatoryContextHash = prompt.EvidenceManifest?.MandatoryContextHash,
            BackendFingerprint = backendFingerprint,
            Profile = new { profile.ProfileId, profile.Kind, profile.Family, profile.ModelId,
                profile.Billing, profile.CacheRevision, profile.EndpointUrl, profile.Command, profile.Arguments, profile.ApiKeyEnvVar },
            OutputTokenLimit = prompt.OutputTokenLimit
        });
        return "v2:" + TokenEstimator.ComputeSha256Hex(canonical);
    }

    public static string BuildReviewOrAnalysisKey(
        string operationKind,
        string diffOrPayload,
        string? pinnedContextHash,
        string rubricVersion,
        ModelFamily targetFamily)
    {
        var normalizedPayload = TokenEstimator.NormalizeUnifiedDiff(diffOrPayload);
        var canonical = $"{operationKind.Trim().ToLowerInvariant()}|{targetFamily}|{rubricVersion.Trim()}|{pinnedContextHash ?? "none"}|{normalizedPayload}";
        return TokenEstimator.ComputeSha256Hex(canonical);
    }
}

public sealed record CompactionResult(
    bool WasCompacted,
    string? NewEpochSummary,
    long NewCompactedUpToSeqId,
    IReadOnlyList<RelayMessage> RemainingTailMessages);

public static class ContextCompactor
{
    public static CompactionResult CompactIfNeeded(
        string? existingEpochSummary,
        IReadOnlyList<RelayMessage> uncompactedMessages,
        int tokenThreshold,
        int keepRecentCount = 4)
    {
        var totalTokens = TokenEstimator.EstimateTokens(existingEpochSummary) +
                          uncompactedMessages.Sum(m => TokenEstimator.EstimateTokens(m.Summary) + TokenEstimator.EstimateTokens(m.Body));

        if (totalTokens <= tokenThreshold || uncompactedMessages.Count <= keepRecentCount)
        {
            return new CompactionResult(false, existingEpochSummary, 0, uncompactedMessages);
        }

        var splitIndex = uncompactedMessages.Count - keepRecentCount;
        var toCompact = uncompactedMessages.Take(splitIndex).ToList();
        var remaining = uncompactedMessages.Skip(splitIndex).ToList();

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(existingEpochSummary))
        {
            sb.AppendLine(existingEpochSummary.Trim());
        }

        sb.AppendLine($"[Epoch compacted through seq #{toCompact[^1].SeqId}]");
        foreach (var msg in toCompact)
        {
            var artifactRefs = msg.Artifacts.Count > 0
                ? $" (artifacts: {string.Join(", ", msg.Artifacts.Select(a => $"{a.Kind}:{a.ArtifactId[..Math.Min(8, a.ArtifactId.Length)]}"))})"
                : string.Empty;
            sb.AppendLine($"- [{msg.Intent}] {msg.SenderId} ({msg.SenderFamily}): {msg.Summary}{artifactRefs}");
        }

        return new CompactionResult(
            WasCompacted: true,
            NewEpochSummary: sb.ToString().Trim(),
            NewCompactedUpToSeqId: toCompact[^1].SeqId,
            RemainingTailMessages: remaining);
    }
}

public sealed record CachedInferenceEntry(
    string CacheKey,
    string OperationKind,
    ModelFamily ModelFamily,
    string ModelId,
    string ResponseText,
    int SavedInputTokens,
    int SavedOutputTokens,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record TokenUsageEntry(
    string EntryId,
    string? ThreadId,
    string AgentOrProfileId,
    ModelFamily Family,
    string ModelId,
    BillingMode Billing,
    int UncachedInputTokens,
    int CachedReadTokens,
    int CacheWriteTokens,
    int OutputTokens,
    bool DeduplicatedHit,
    decimal ActualMeteredCostUsd,
    decimal BaselineCostWithoutOptimizationUsd,
    DateTimeOffset CreatedAtUtc)
{
    // Additive metadata keeps historical JSON ledger rows readable. Unknown is never provider evidence.
    public string TaskId { get; init; } = "";
    public string InvocationId { get; init; } = "";
    public string? ReviewId { get; init; }
    public string OperationKind { get; init; } = "unknown";
    public string Outcome { get; init; } = "unknown";
    public string UsageSource { get; init; } = "legacy_estimate";
    public int BackendCalls { get; init; } = 1;
    public double BackendLatencyMs { get; init; }
    public DateTimeOffset? StartedAtUtc { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; init; }
    public decimal? EstimatedMeteredCostUsd { get; init; }
    public int AvoidedInputTokens { get; init; }
    public int AvoidedOutputTokens { get; init; }
    public string? RawProviderUsage { get; init; }
    public string? ProviderRequestId { get; init; }
    public string? PromptHash { get; init; }
    public string? EvidenceHash { get; init; }
    public string RateCardVersion { get; init; } = "unknown";
    public decimal InputRateUsdPerMillion { get; init; }
    public decimal CachedReadRateUsdPerMillion { get; init; }
    public decimal CacheWriteRateUsdPerMillion { get; init; }
    public decimal OutputRateUsdPerMillion { get; init; }
    public decimal EstimatedSavingsUsd => Math.Max(0m, BaselineCostWithoutOptimizationUsd - ActualMeteredCostUsd);
}

public sealed record CostTelemetryReport(
    int TotalInvocations,
    int DeduplicatedHits,
    long TotalUncachedInputTokens,
    long TotalCachedReadTokens,
    long TotalCacheWriteTokens,
    long TotalOutputTokens,
    double PrefixCacheHitRatio,
    decimal ActualMeteredCostUsd,
    decimal BaselineUnoptimizedCostUsd,
    decimal TotalEstimatedSavingsUsd)
{
    public long ProviderReportedInputTokens { get; init; }
    public long ProviderReportedOutputTokens { get; init; }
    public long CliEstimatedInputTokens { get; init; }
    public long CliEstimatedOutputTokens { get; init; }
    public long LegacyEstimatedInputTokens { get; init; }
    public long LegacyEstimatedOutputTokens { get; init; }
    public int UnknownUsageAttempts { get; init; }
    public int BackendCalls { get; init; }
    public int RetryAttempts { get; init; }
    public int InvalidVerdicts { get; init; }
    public int HumanEscalations { get; init; }
    public int AcceptedAutomatedReviews { get; init; }
    public int MissingMeteredUsageAttempts { get; init; }
    public int UnpricedMeteredAttempts { get; init; }
    public long AvoidedInputTokens { get; init; }
    public long AvoidedOutputTokens { get; init; }
    public decimal? EstimatedMeteredCostUsd { get; init; }
    public decimal? MeteredCostPerAcceptedReviewUsd { get; init; }
    public double? TotalInputTokensPerAcceptedReview { get; init; }
    public double? TotalOutputTokensPerAcceptedReview { get; init; }
    public double? P50TaskLatencyMs { get; init; }
    public double? P95TaskLatencyMs { get; init; }
    public IReadOnlyList<TokenUsageEntry> Attempts { get; init; } = [];
    public IReadOnlyList<ReviewSession> ReviewOutcomes { get; init; } = [];
}

public static class CostCalculator
{
    public static TokenUsageEntry ComputeUsage(
        string entryId,
        string? threadId,
        ModelBackendProfile profile,
        int uncachedInputTokens,
        int cachedReadTokens,
        int cacheWriteTokens,
        int outputTokens,
        bool deduplicatedHit,
        DateTimeOffset nowUtc)
    {
        var totalEquivalentInput = uncachedInputTokens + cachedReadTokens + cacheWriteTokens;
        var baselineUsd =
            (totalEquivalentInput / 1_000_000m * profile.InputUsdPerMillion) +
            (outputTokens / 1_000_000m * profile.OutputUsdPerMillion);

        decimal actualUsd;
        if (deduplicatedHit || profile.Billing != BillingMode.MeteredApi)
        {
            // Flat-rate subscriptions, local Ollama, and SQLite dedup cache hits incur $0 marginal API spend
            actualUsd = 0m;
        }
        else
        {
            actualUsd =
                (uncachedInputTokens / 1_000_000m * profile.InputUsdPerMillion) +
                (cachedReadTokens / 1_000_000m * profile.CachedInputUsdPerMillion) +
                (cacheWriteTokens / 1_000_000m * profile.CacheWriteUsdPerMillion) +
                (outputTokens / 1_000_000m * profile.OutputUsdPerMillion);
        }

        return new TokenUsageEntry(
            entryId,
            threadId,
            profile.ProfileId,
            profile.Family,
            profile.ModelId,
            profile.Billing,
            uncachedInputTokens,
            cachedReadTokens,
            cacheWriteTokens,
            outputTokens,
            deduplicatedHit,
            decimal.Round(actualUsd, 6),
            decimal.Round(baselineUsd, 6),
            nowUtc);
    }
}

public static class ModelRoutingPolicy
{
    /// <summary>
    /// Selects the optimal model profile using Subscription-First Quota Arbitrage + Role/Tier Matching + Cross-Family Enforcement.
    /// </summary>
    public static ModelBackendProfile? SelectBestProfile(
        IEnumerable<ModelBackendProfile> profiles,
        IReadOnlyDictionary<string, DateTimeOffset> rateLimitedProfiles,
        AgentRole requiredRole,
        TaskComplexity complexity,
        ModelFamily? excludeFamily,
        DateTimeOffset nowUtc)
    {
        var candidates = profiles
            .Where(p => p.SupportedRoles.HasFlag(requiredRole))
            .Where(p => !rateLimitedProfiles.TryGetValue(p.ProfileId, out var until) || until <= nowUtc)
            .ToList();

        if (candidates.Count == 0)
        {
            return null;
        }

        if (excludeFamily.HasValue && excludeFamily.Value != ModelFamily.Unknown)
        {
            var crossFamily = candidates.Where(p => p.Family != excludeFamily.Value).ToList();
            if (crossFamily.Count > 0)
            {
                candidates = crossFamily;
            }
        }

        return candidates
            .OrderBy(p => GetBillingPriority(p.Billing, complexity))
            .ThenBy(p => complexity == TaskComplexity.LowMechanical ? (p.IsLowCostTier ? 0 : 1) : (p.IsLowCostTier ? 1 : 0))
            .ThenBy(p => p.InputUsdPerMillion)
            .First();
    }

    private static int GetBillingPriority(BillingMode billing, TaskComplexity complexity) =>
        (billing, complexity) switch
        {
            (BillingMode.LocalFree, TaskComplexity.LowMechanical) => 0,
            (BillingMode.SubscriptionInteractive, _) => 1,
            (BillingMode.SubscriptionCli, _) => 2,
            (BillingMode.LocalFree, _) => 3,
            (BillingMode.MeteredApi, _) => 4,
            _ => 5
        };
}
