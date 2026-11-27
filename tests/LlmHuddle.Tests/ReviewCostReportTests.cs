using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Persistence.InMemory;

namespace LlmHuddle.Tests;

public sealed class ReviewCostReportTests
{
    [Fact]
    public void AcceptedCostIncludesRejectedAndFailedEffortAcrossTheCohort()
    {
        var entries = new[] { Entry("a", "approved", .02m), Entry("b", "approved", .03m), Entry("c", "rejected", .04m) with { Outcome = "failed" } };
        var report = InMemoryRelayStore.BuildTelemetryReport(entries, [Review("approved", ReviewState.Approved), Review("rejected", ReviewState.ChangesRequested)]);
        Assert.Equal(1, report.AcceptedAutomatedReviews);
        Assert.Equal(.09m, report.MeteredCostPerAcceptedReviewUsd);
        Assert.Equal(3, report.Attempts.Count);
        Assert.Equal(2, report.ReviewOutcomes.Count);
    }

    [Fact]
    public void MissingUsageOrPricingAndZeroApprovalsHaveUnknownUnitCost()
    {
        var known = Entry("a", "approved", .02m);
        Assert.Null(InMemoryRelayStore.BuildTelemetryReport([known]).MeteredCostPerAcceptedReviewUsd);
        foreach (var unknown in new[] { known with { UsageSource = "unknown" }, known with { EstimatedMeteredCostUsd = null } })
        {
            var report = InMemoryRelayStore.BuildTelemetryReport([unknown], [Review("approved", ReviewState.Approved)]);
            Assert.Null(report.MeteredCostPerAcceptedReviewUsd);
            Assert.Null(report.EstimatedMeteredCostUsd);
        }
    }

    [Fact]
    public void RelayHitsAndHistoricalEstimatesDoNotCountAsProviderCacheHits()
    {
        var provider = Entry("a", "review", .02m) with { UncachedInputTokens = 100, CachedReadTokens = 100 };
        var relay = provider with { EntryId = "b", DeduplicatedHit = true, UsageSource = "relay_cache", CachedReadTokens = 10000, BackendCalls = 0, AvoidedInputTokens = 10000 };
        var legacy = provider with { EntryId = "c", UsageSource = "legacy_estimate", CachedReadTokens = 10000 };
        var report = InMemoryRelayStore.BuildTelemetryReport([provider, relay, legacy]);
        Assert.Equal(.5, report.PrefixCacheHitRatio);
        Assert.Equal(10000, report.AvoidedInputTokens);
        Assert.Equal(2, report.BackendCalls);
        Assert.Null(report.EstimatedMeteredCostUsd);
    }

    [Fact]
    public void HistoricalCacheHitHasNoBackendCallsOrProviderEvidence()
    {
        var legacy = LlmHuddle.Infrastructure.Persistence.RelayJson.Deserialize<TokenUsageEntry>("""
            {"entryId":"old","threadId":"t","agentOrProfileId":"p","family":"Gemini","modelId":"m","billing":"MeteredApi","uncachedInputTokens":0,"cachedReadTokens":8000,"cacheWriteTokens":0,"outputTokens":400,"deduplicatedHit":true,"actualMeteredCostUsd":0,"baselineCostWithoutOptimizationUsd":1,"createdAtUtc":"2026-01-01T00:00:00Z"}
            """);
        var report = InMemoryRelayStore.BuildTelemetryReport([legacy]);
        Assert.Equal(0, report.BackendCalls);
        Assert.Equal(0, report.ProviderReportedInputTokens);
        Assert.Equal(0, report.AvoidedInputTokens);
        Assert.Equal(0, report.TotalEstimatedSavingsUsd);
    }

    internal static async Task VerifyRoundTripAsync(LlmHuddle.Core.Interfaces.IRelayStore writer, LlmHuddle.Core.Interfaces.IRelayStore reader)
    {
        var review = Review("cost-contract-review", ReviewState.Approved) with { ThreadId = "cost-contract" };
        await writer.SaveReviewSessionAsync(review);
        var entry = Entry("cost-contract-entry", review.ReviewId, .012345678m) with
        {
            ThreadId = review.ThreadId, InvocationId = "cost-contract-invocation", OperationKind = "review",
            Outcome = "success", ProviderRequestId = "request-123", RawProviderUsage = "{\"input_tokens\":100}",
            RateCardVersion = "test-rates-v1", PromptHash = "prompt-sha", EvidenceHash = "evidence-sha"
        };
        await writer.RecordTokenUsageAsync(entry);
        var report = await reader.GetCostTelemetryReportAsync(review.ThreadId);
        Assert.Equal(.012345678m, report.EstimatedMeteredCostUsd);
        Assert.Equal(.012345678m, report.MeteredCostPerAcceptedReviewUsd);
        Assert.Equal(1, report.AcceptedAutomatedReviews);
        var attempt = Assert.Single(report.Attempts);
        Assert.Equal(entry, attempt);
        Assert.Equal(review.ReviewId, Assert.Single(report.ReviewOutcomes).ReviewId);
    }

    private static TokenUsageEntry Entry(string id, string review, decimal cost) =>
        new(id, "thread", "profile", ModelFamily.Gemini, "model", BillingMode.MeteredApi, 100, 0, 0, 10, false, cost, cost, DateTimeOffset.UtcNow)
        { ReviewId = review, TaskId = id, UsageSource = "provider_reported", EstimatedMeteredCostUsd = cost };

    private static ReviewSession Review(string id, ReviewState state) =>
        new(id, "thread", null, "author", ModelFamily.Claude, "reviewer", "diff", "adr", [], 1, 3, true, state, null, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
}
