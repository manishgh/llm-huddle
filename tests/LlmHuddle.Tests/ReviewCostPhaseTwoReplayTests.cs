using System.Globalization;
using System.Text.Json;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Execution;
using LlmHuddle.Infrastructure.Persistence;
using Xunit.Abstractions;
using static LlmHuddle.Tests.ReviewCostBaselineTests;

namespace LlmHuddle.Tests;

public sealed class ReviewCostPhaseTwoReplayTests(ITestOutputHelper output)
{
    private sealed class DelayedReplayBackend(Corpus corpus) : IModelBackend
    {
        private readonly ReplayBackend inner = new(corpus);
        public string Kind => "fixture";
        public int Calls => inner.Calls;
        public async Task<ModelExecutionResult> ExecuteAsync(ModelBackendProfile profile, CompiledPrompt prompt,
            string? workingDirectory = null, CancellationToken ct = default)
        {
            await Task.Delay(40, ct);
            return await inner.ExecuteAsync(profile, prompt, workingDirectory, ct);
        }
    }

    [Fact]
    public async Task ConcurrentDuplicates_SameImmutableCorpus_CoalesceWithoutClaimingSequentialSavings()
    {
        var corpus = JsonSerializer.Deserialize<Corpus>(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "review-cost-corpus-v1.json")), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var backend = new DelayedReplayBackend(corpus);
        var config = new RelayWorkspaceConfig { Profiles = new() { ["fixture-api"] = Profile("fixture-api", 2m) } };
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse($"memory://duplicate-corpus-{Guid.NewGuid():N}"));
        await using var ownedStore = store;
        await using var ownedNotifier = notifier;
        var coordinator = new RelayCoordinatorService(store, notifier, [backend], new ProcessPreflightRunner(), new GitWorktreeManager(), config);
        var dedup = 0;
        foreach (var round in corpus.Cases.SelectMany(c => c.Rounds))
        {
            var diff = $"case:{round.Marker}\n--- a/src/Fixture.cs\n+++ b/src/Fixture.cs\n" +
                string.Join('\n', Enumerable.Range(1, round.RepeatLines).Select(i => round.Diff.Replace("{0}", i.ToString(CultureInfo.InvariantCulture))));
            var first = coordinator.AskModelWithCachingAsync(null, "code-review", "Review authorization and expiry invariants.", diff, explicitProfileId: "fixture-api", requireStructuredReview: true);
            var second = coordinator.AskModelWithCachingAsync(null, "code-review", "Review authorization and expiry invariants.", diff, explicitProfileId: "fixture-api", requireStructuredReview: true);
            var results = await Task.WhenAll(first, second);
            Assert.Equal(results[0].ResponseText, results[1].ResponseText);
            Assert.Equal(1, results.Count(r => r.Usage.DeduplicatedHit));
            dedup += results.Count(r => r.Usage.DeduplicatedHit);
        }
        Assert.Equal(5, backend.Calls);
        Assert.Equal(5, dedup);
        output.WriteLine("Separate concurrent stress: same five corpus payloads, two simultaneous requests each; uncoalesced reference=10 calls, observed=5 calls, relay reuse=5. Injected 40ms backend delay enables overlap and is not a latency benchmark. Sequential unique cold corpus has no coalescing savings.");
    }

    [Fact]
    public async Task ImmutableCorpus_PairsLegacyAndBoundedContext_SeparatesEstimatesFromScriptedUsage()
    {
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "review-cost-corpus-v1.json"));
        Assert.Equal("fc3c4abeeead7a8876fcea3a82ba0a040da47a1cb61ce6c726cc93d7431b10fc",
            TokenEstimator.ComputeSha256Hex(System.Text.Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal)));
        var corpus = JsonSerializer.Deserialize<Corpus>(bytes, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var backend = new ReplayBackend(corpus);
        var history = Enumerable.Range(1, 30).Select(i => $"Historical discussion {i}: " + new string('x', 800)).ToArray();
        var beforeEstimate = 0;
        var afterEstimate = 0;
        var input = 0;
        var read = 0;
        var write = 0;
        var generated = 0;
        foreach (var item in corpus.Cases)
        foreach (var round in item.Rounds)
        {
            var diff = $"case:{round.Marker}\n--- a/src/Fixture.cs\n+++ b/src/Fixture.cs\n" +
                string.Join('\n', Enumerable.Range(1, round.RepeatLines).Select(i => round.Diff.Replace("{0}", i.ToString(CultureInfo.InvariantCulture))));
            var request = new PromptCompilationRequest
            {
                CurrentInstruction = "Review correctness and authorization invariants.",
                PinnedAdrText = "Preserve authorization and expiry invariants.",
                AppendOnlyTurnSummaries = history,
                DiffOrArtifactDelta = diff
            };
            var before = PromptCacheCompiler.Compile(request);
            var after = PromptCacheCompiler.Compile(request with { ContextPolicy = new ReviewContextPolicy { MaxInputTokens = 7000, MaxOutputTokens = 2048 } });
            int Estimate(CompiledPrompt p) => TokenEstimator.EstimateTokens(p.RenderSystemPrompt() + "\n\n" + p.RenderUserPrompt());
            var oldTokens = Estimate(before);
            var newTokens = Estimate(after);
            Assert.True(newTokens <= 7000);
            Assert.True(newTokens < oldTokens);
            Assert.Contains(diff, after.RenderUserPrompt());
            Assert.Contains(request.PinnedAdrText, after.RenderSystemPrompt());
            Assert.True(after.EvidenceManifest!.FullEvidenceCoverage);
            Assert.Equal(TokenEstimator.ComputeSha256Hex(diff), after.EvidenceManifest.EvidenceHash);
            Assert.True(after.EvidenceManifest.OmittedHistoryTurns > 0);
            var oldResult = await backend.ExecuteAsync(Profile("fixture-api", 2m), before);
            var newResult = await backend.ExecuteAsync(Profile("fixture-api", 2m), after);
            Assert.Equal(oldResult, newResult);
            using var verdict = JsonDocument.Parse(newResult.OutputText);
            Assert.Equal(round.Major, verdict.RootElement.GetProperty("findings").GetArrayLength() > 0);
            beforeEstimate += oldTokens;
            afterEstimate += newTokens;
            input += newResult.UncachedInputTokens;
            read += newResult.CachedReadTokens;
            write += newResult.CacheWriteTokens;
            generated += newResult.OutputTokens;
            output.WriteLine($"{item.Id}/{round.Marker}: estimated_rendered_before={oldTokens}; estimated_rendered_after={newTokens}; omitted_history={after.EvidenceManifest.OmittedHistoryTurns}; scripted_verdict_unchanged=true");
        }
        Assert.Equal(12800, input);
        Assert.Equal(2700, read);
        Assert.Equal(200, write);
        Assert.Equal(730, generated);
        var fixedCost = (input * 2m + read * .2m + write * 2.5m + generated * 10m) / 1_000_000m;
        Assert.Equal(.03394m, fixedCost);
        output.WriteLine(FormattableString.Invariant($"paired totals: estimated_rendered_before={beforeEstimate}; estimated_rendered_after={afterEstimate}; estimated_reduction_pct={(1d - (double)afterEstimate / beforeEstimate) * 100:F3}; fixed_provider_input_each={input}; fixed_provider_output_each={generated}; fixed_fixture_usd_each={fixedCost:F6}; actual_fixture_usd_delta=0.000000"));
        output.WriteLine("Five labeled rounds, including two seeded major defects. Scripted equality checks evidence preservation and deterministic fixture behavior; it does not measure live model quality, provider billing savings, or latency. History is a disclosed stress overlay, not a change to the phase-one corpus.");
    }
}

