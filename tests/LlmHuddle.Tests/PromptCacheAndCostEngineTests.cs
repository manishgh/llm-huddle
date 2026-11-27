using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Execution;
using LlmHuddle.Infrastructure.Persistence;

namespace LlmHuddle.Tests;

public sealed class PromptCacheAndCostEngineTests
{
    private sealed class ScriptedBackend : IModelBackend
    {
        private readonly Func<ModelBackendProfile, CompiledPrompt, ModelExecutionResult> _handler;
        public int Invocations { get; private set; }
        public List<string> InvokedProfiles { get; } = [];
        public string Kind { get; }

        public ScriptedBackend(string kind, Func<ModelBackendProfile, CompiledPrompt, ModelExecutionResult> handler)
        {
            Kind = kind;
            _handler = handler;
        }

        public Task<ModelExecutionResult> ExecuteAsync(
            ModelBackendProfile profile,
            CompiledPrompt prompt,
            string? workingDirectory = null,
            CancellationToken ct = default)
        {
            Invocations++;
            InvokedProfiles.Add(profile.ProfileId);
            return Task.FromResult(_handler(profile, prompt));
        }
    }

    [Fact]
    public void PromptCacheCompiler_PreservesExactByteForBytePrefixAcrossTurns()
    {
        var pinnedFiles = new Dictionary<string, string>
        {
            ["src/Z.cs"] = "public interface IZ {}",
            ["src/A.cs"] = "public interface IA {}"
        };
        var spine = new[] { "[Chat] claude: Proposed repository pattern", "[ReviewVerdict] gemini: Approved ADR" };

        var turn1 = PromptCacheCompiler.Compile(new PromptCompilationRequest
        {
            RepoArchitectureSummary = "Clean Architecture (.NET 10)",
            PinnedAdrText = "ADR-001: Keep Core dependency-free",
            PinnedReferenceFiles = pinnedFiles,
            AppendOnlyTurnSummaries = spine,
            CurrentInstruction = "Review patch #1",
            DiffOrArtifactDelta = "+ public sealed class ServiceA : IA {}",
            VolatileMetadataFooter = "timestamp=2026-11-22T15:00:00Z round=1"
        });

        // Reorder dictionary insertion order & change volatile tail completely
        var reorderedFiles = new Dictionary<string, string>
        {
            ["src/A.cs"] = "public interface IA {}",
            ["src/Z.cs"] = "public interface IZ {}"
        };

        var turn2 = PromptCacheCompiler.Compile(new PromptCompilationRequest
        {
            RepoArchitectureSummary = "Clean Architecture (.NET 10)",
            PinnedAdrText = "ADR-001: Keep Core dependency-free",
            PinnedReferenceFiles = reorderedFiles,
            AppendOnlyTurnSummaries = spine,
            CurrentInstruction = "Review patch #2",
            DiffOrArtifactDelta = "+ public sealed class ServiceZ : IZ {}",
            VolatileMetadataFooter = "timestamp=2026-11-22T15:09:59Z round=2"
        });

        Assert.Equal(turn1.StablePrefixHash, turn2.StablePrefixHash);
        Assert.Equal(turn1.RenderSystemPrompt(), turn2.RenderSystemPrompt());
        Assert.Equal(
            turn1.Blocks.Single(b => b.Zone == PromptStabilityZone.Zone2AppendOnlySpine).Content,
            turn2.Blocks.Single(b => b.Zone == PromptStabilityZone.Zone2AppendOnlySpine).Content);
        Assert.NotEqual(
            turn1.Blocks.Single(b => b.Zone == PromptStabilityZone.Zone3VolatileDelta).Content,
            turn2.Blocks.Single(b => b.Zone == PromptStabilityZone.Zone3VolatileDelta).Content);
    }

    [Fact]
    public void DeduplicationKeyBuilder_IgnoresVolatileGitIndexHashesAndTimestamps()
    {
        const string diffA = """
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 1111111..2222222 100644
            --- a/src/Foo.cs	2026-11-22 14:00:00.000000000 +0100
            +++ b/src/Foo.cs	2026-11-22 14:01:00.000000000 +0100
            @@ -1,3 +1,4 @@
            +using System;
             namespace Demo;
            """;

        const string diffB = """
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 9999999..8888888 100644
            --- a/src/Foo.cs	2026-11-22 16:45:12.000000000 +0100
            +++ b/src/Foo.cs	2026-11-22 16:45:59.000000000 +0100
            @@ -1,3 +1,4 @@
            +using System;
             namespace Demo;
            """;

        var keyA = DeduplicationKeyBuilder.BuildReviewOrAnalysisKey("code-review", diffA, "adr-hash", "v1", ModelFamily.Gemini);
        var keyB = DeduplicationKeyBuilder.BuildReviewOrAnalysisKey("code-review", diffB, "adr-hash", "v1", ModelFamily.Gemini);

        Assert.Equal(keyA, keyB);
    }

    [Fact]
    public async Task AskModelWithCaching_DeduplicatesIdenticalDiffsAndFailsOverOn429RateLimit()
    {
        var config = new RelayWorkspaceConfig
        {
            Profiles = new Dictionary<string, ModelBackendProfile>(StringComparer.OrdinalIgnoreCase)
            {
                ["codex-cli"] = new ModelBackendProfile
                {
                    ProfileId = "codex-cli",
                    Kind = "cli",
                    Family = ModelFamily.CodexGpt,
                    ModelId = "codex-sub",
                    Billing = BillingMode.SubscriptionCli
                },
                ["gemini-api"] = new ModelBackendProfile
                {
                    ProfileId = "gemini-api",
                    Kind = "gemini",
                    Family = ModelFamily.Gemini,
                    ModelId = "gemini-2.5-pro",
                    Billing = BillingMode.MeteredApi,
                    InputUsdPerMillion = 2.00m,
                    CachedInputUsdPerMillion = 0.20m,
                    OutputUsdPerMillion = 10.00m
                }
            }
        };

        var cliBackend = new ScriptedBackend("cli", (_, _) =>
            new ModelExecutionResult(false, IsRateLimited: true, string.Empty, 0, 0, 0, 0, ErrorMessage: "429 5-hour subscription quota reached"));

        var geminiBackend = new ScriptedBackend("gemini", (_, _) =>
            new ModelExecutionResult(true, false, """{"summary":"Clean patch","findings":[]}""",
                UncachedInputTokens: 500, CachedReadTokens: 4_500, CacheWriteTokens: 0, OutputTokens: 200)
                { UsageSource = "provider_reported" });

        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse($"memory://cost-{Guid.NewGuid():N}"));
        var coordinator = new RelayCoordinatorService(
            store,
            notifier,
            [cliBackend, geminiBackend],
            new ProcessPreflightRunner(),
            new GitWorktreeManager(),
            config);

        await coordinator.EnsureThreadAsync("epic-cost", adrMarkdown: "Use strict nullability and immutable DTOs.");

        // 1st call: tries subscription-first 'codex-cli' -> hits 429 -> automatically fails over to 'gemini-api'!
        var first = await coordinator.AskModelWithCachingAsync(
            threadId: "epic-cost",
            operationKind: "code-review",
            instruction: "Audit nullability",
            diffOrPayload: "--- a/A.cs\n+++ b/A.cs\n+string? x = null;",
            excludeFamily: ModelFamily.Claude);

        Assert.Equal(1, cliBackend.Invocations);
        Assert.Equal(1, geminiBackend.Invocations);
        Assert.Equal("gemini-api", first.Usage.AgentOrProfileId);
        Assert.False(first.Usage.DeduplicatedHit);
        Assert.True(first.Usage.EstimatedSavingsUsd > 0m);

        // The complete effective prompt must match exactly for a relay cache hit.
        var second = await coordinator.AskModelWithCachingAsync(
            threadId: "epic-cost",
            operationKind: "code-review",
            instruction: "Audit nullability",
            diffOrPayload: "--- a/A.cs\n+++ b/A.cs\n+string? x = null;",
            explicitProfileId: "gemini-api");

        Assert.Equal(1, geminiBackend.Invocations); // Still 1!
        Assert.True(second.Usage.DeduplicatedHit);
        Assert.Equal(0m, second.Usage.ActualMeteredCostUsd);

        var telemetry = await store.GetCostTelemetryReportAsync("epic-cost");
        Assert.Equal(3, telemetry.TotalInvocations); // Includes the failed subscription attempt.
        Assert.Equal(1, telemetry.DeduplicatedHits);
        Assert.True(telemetry.PrefixCacheHitRatio > 0.5);
        Assert.True(telemetry.TotalEstimatedSavingsUsd > 0m);
    }

    [Fact]
    public void ContextCompactor_RollsOlderMessagesIntoEpochSummaryAboveThreshold()
    {
        var messages = Enumerable.Range(1, 10)
            .Select(i => new RelayMessage(
                MessageId: $"m{i}",
                SeqId: i,
                ThreadId: "t1",
                TaskId: null,
                ReviewId: null,
                SenderId: i % 2 == 0 ? "gemini" : "claude",
                SenderFamily: i % 2 == 0 ? ModelFamily.Gemini : ModelFamily.Claude,
                RecipientSelector: "*",
                Intent: MessageIntent.Chat,
                DebateMove: DebateMove.None,
                Summary: $"Completed architectural milestone #{i}",
                Body: new string('x', 400),
                Artifacts: [],
                CreatedAtUtc: DateTimeOffset.UtcNow))
            .ToList();

        var result = ContextCompactor.CompactIfNeeded(null, messages, tokenThreshold: 300, keepRecentCount: 3);

        Assert.True(result.WasCompacted);
        Assert.Equal(7, result.NewCompactedUpToSeqId);
        Assert.Equal(3, result.RemainingTailMessages.Count);
        Assert.Contains("milestone #1", result.NewEpochSummary);
        Assert.Contains("milestone #7", result.NewEpochSummary);
    }
}
