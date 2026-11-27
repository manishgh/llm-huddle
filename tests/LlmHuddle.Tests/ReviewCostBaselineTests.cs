using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Execution;
using LlmHuddle.Infrastructure.Persistence;
using LlmHuddle.Infrastructure.Persistence.InMemory;
using Xunit.Abstractions;

namespace LlmHuddle.Tests;

public sealed class ReviewCostBaselineTests(ITestOutputHelper output)
{
    internal sealed record Corpus(string Version, string Description, Case[] Cases);
    internal sealed record Case(string Id, Round[] Rounds);
    internal sealed record Round(string Marker, string Diff, int RepeatLines, bool Major, int Input, int Read, int Write, int Output);

    internal sealed class ReplayBackend(Corpus corpus) : IModelBackend
    {
        public string Kind => "fixture";
        public int Calls { get; private set; }
        public List<CompiledPrompt> Prompts { get; } = [];
        public Task<ModelExecutionResult> ExecuteAsync(ModelBackendProfile profile, CompiledPrompt prompt,
            string? workingDirectory = null, CancellationToken ct = default)
        {
            Calls++;
            Prompts.Add(prompt);
            if (profile.ProfileId == "fixture-throttled")
                return Task.FromResult(new ModelExecutionResult(false, true, "", 50, 0, 0, 0,
                    ErrorMessage: "Fixture 429") { UsageSource = "provider_reported", RawProviderUsage = "{\"input_tokens\":50}", ProviderRequestId = "fixture-429" });
            var text = prompt.Blocks.Single(b => b.Zone == PromptStabilityZone.Zone3VolatileDelta).Content;
            var round = corpus.Cases.SelectMany(c => c.Rounds).Single(r => text.Contains($"case:{r.Marker}\n", StringComparison.Ordinal));
            var response = JsonSerializer.Serialize(new
            {
                summary = round.Major ? "Seeded major defect" : "Fixture clean verdict",
                findings = round.Major ? new[] { new { severity = "Major", category = "correctness", filePath = "src/Fixture.cs", startLine = 1, endLine = 1, description = "Seeded invariant violation", suggestedFix = "Restore invariant" } } : []
            });
            return Task.FromResult(new ModelExecutionResult(true, false, response, round.Input, round.Read, round.Write, round.Output)
            {
                UsageSource = "provider_reported", ProviderRequestId = $"fixture-{round.Marker}",
                RawProviderUsage = JsonSerializer.Serialize(new { input = round.Input, read = round.Read, write = round.Write, output = round.Output })
            });
        }
    }

    [Fact]
    public async Task VersionedCorpus_ReplaysColdAndWarmThroughCoordinator_WithReconciledLedger()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "review-cost-corpus-v1.json");
        var corpus = JsonSerializer.Deserialize<Corpus>(await File.ReadAllTextAsync(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal("review-cost-corpus-v1", corpus.Version);
        output.WriteLine($"{corpus.Version}: {corpus.Description}");
        output.WriteLine("Captured unchanged phase-one reference: cold calls=6 USD=.033990; warm calls=0 hits=5 USD=0. Phase-two uses semantic prior findings so equivalent warm requests preserve all five hits.");
        var backend = new ReplayBackend(corpus);
        var profiles = new[] { Profile("fixture-throttled", 1m), Profile("fixture-api", 2m) };
        var config = new RelayWorkspaceConfig { Profiles = profiles.ToDictionary(p => p.ProfileId) };
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse($"memory://baseline-{Guid.NewGuid():N}"));
        await using var ownedStore = store;
        await using var ownedNotifier = notifier;
        var coordinator = new RelayCoordinatorService(store, notifier, [backend], new ProcessPreflightRunner(), new GitWorktreeManager(), config);
        foreach (var phase in new[] { "cold", "warm" })
        {
            var latencies = new List<double>();
            var accepted = 0;
            var falseApprovals = 0;
            var escalations = 0;
            var beforeCalls = backend.Calls;
            var legacyRenderedTotal = 0;
            var currentRenderedTotal = 0;
            var reconstructedRequests = new List<PromptCompilationRequest>();
            foreach (var item in corpus.Cases)
            {
                ReviewSession? review = null;
                var timer = Stopwatch.StartNew();
                foreach (var round in item.Rounds)
                {
                    var diff = $"case:{round.Marker}\n--- a/src/Fixture.cs\n+++ b/src/Fixture.cs\n" + string.Join('\n', Enumerable.Range(1, round.RepeatLines).Select(i => round.Diff.Replace("{0}", i.ToString(CultureInfo.InvariantCulture))));
                    review = await coordinator.RequestCrossModelReviewAsync($"{phase}:{item.Id}", $"{phase}:{item.Id}", "fixture-author", ModelFamily.Claude,
                        "Preserve authorization and expiry invariants.", diff, ["src/Fixture.cs"], existingReviewId: review?.ReviewId,
                        autoInvokeBackendIfAvailable: true, preferredBackendProfile: phase == "warm" ? "fixture-api" : null);
                    Assert.Equal(round.Major ? ReviewState.ChangesRequested : ReviewState.Approved, review.State);
                    if (phase == "cold")
                    {
                        timer.Stop();
                        // Rebuild the exact phase-one compiler request from the same request-time history.
                        // The final message is the just-submitted verdict and was absent at inference time.
                        var history = await store.QueryMessagesAsync(threadId: $"{phase}:{item.Id}", limit: 30);
                        var current = backend.Prompts[^1];
                        var delta = current.Blocks.Single(b => b.Zone == PromptStabilityZone.Zone3VolatileDelta).Content;
                        var legacyInstruction = delta["<current_turn_delta>\n".Length..delta.IndexOf("\nPinned review constraints:\n", StringComparison.Ordinal)];
                        var legacyRequest = new PromptCompilationRequest
                        {
                            PinnedAdrText = "Preserve authorization and expiry invariants.",
                            AppendOnlyTurnSummaries = history.Take(history.Count - 1).Select(m => $"[{m.Intent}] {m.SenderId} ({m.SenderFamily}): {m.Summary}").ToArray(),
                            CurrentInstruction = legacyInstruction,
                            DiffOrArtifactDelta = diff,
                            VolatileMetadataFooter = "operation=code-review"
                        };
                        reconstructedRequests.Add(legacyRequest);
                        var legacy = PromptCacheCompiler.Compile(legacyRequest);
                        var oldEstimate = TokenEstimator.EstimateTokens(legacy.RenderSystemPrompt() + "\n\n" + legacy.RenderUserPrompt());
                        var currentEstimate = TokenEstimator.EstimateTokens(current.RenderSystemPrompt() + "\n\n" + current.RenderUserPrompt());
                        legacyRenderedTotal += oldEstimate;
                        currentRenderedTotal += currentEstimate;
                        output.WriteLine($"original corpus {item.Id}/{round.Marker}: reconstructed_phase_one_rendered_estimate={oldEstimate}; actual_phase_two_backend_rendered_estimate={currentEstimate}");
                        timer.Start();
                    }
                    if (round.Major && review.State == ReviewState.Approved) falseApprovals++;
                }
                timer.Stop();
                latencies.Add(timer.Elapsed.TotalMilliseconds);
                if (review!.State == ReviewState.Approved) accepted++;
                if (review.State == ReviewState.EscalatedToHuman) escalations++;
                Assert.Equal(item.Rounds.Length, review.Rounds.Count);
            }
            foreach (var prompt in backend.Prompts.Skip(beforeCalls))
                output.WriteLine($"{phase} actual_backend_prompt: rendered_estimated_tokens={TokenEstimator.EstimateTokens(prompt.RenderSystemPrompt() + "\n\n" + prompt.RenderUserPrompt())}; evidence_manifest={JsonSerializer.Serialize(prompt.EvidenceManifest)}");
            var reports = await Task.WhenAll(corpus.Cases.Select(c => store.GetCostTelemetryReportAsync($"{phase}:{c.Id}")));
            if (phase == "cold") output.WriteLine($"original corpus five unique rounds: reconstructed_phase_one_rendered_estimate={legacyRenderedTotal}; actual_phase_two_backend_rendered_estimate={currentRenderedTotal}; fixed_scripted_cost_unchanged=true; excludes duplicate retry prompt");
            if (phase == "cold" && Environment.GetEnvironmentVariable("LLM_HUDDLE_PHASE_ONE_PROMPT_CAPTURE") is { Length: > 0 } capturePath)
                await File.WriteAllTextAsync(capturePath, JsonSerializer.Serialize(reconstructedRequests));
            var attempts = reports.SelectMany(r => r.Attempts).ToArray();
            var cost = reports.Sum(r => r.ActualMeteredCostUsd);
            Assert.Equal(3, accepted);
            Assert.Equal(0, falseApprovals);
            Assert.Equal(0, escalations);
            Assert.Equal(phase == "cold" ? 6 : 0, backend.Calls - beforeCalls);
            Assert.Equal(phase == "cold" ? 0.03399m : 0m, cost);
            Assert.Equal(phase == "cold" ? 12850 : 0, reports.Sum(r => r.TotalUncachedInputTokens));
            Assert.Equal(phase == "cold" ? 2700 : 0, reports.Sum(r => r.TotalCachedReadTokens));
            Assert.Equal(phase == "cold" ? 200 : 0, reports.Sum(r => r.TotalCacheWriteTokens));
            Assert.Equal(phase == "cold" ? 730 : 0, reports.Sum(r => r.TotalOutputTokens));
            Assert.Equal(phase == "warm" ? 5 : 0, reports.Sum(r => r.DeduplicatedHits));
            Assert.Equal(phase == "cold" ? 6 : 0, reports.Sum(r => r.BackendCalls));
            Assert.Equal(phase == "cold" ? 1 : 0, reports.Sum(r => r.RetryAttempts));
            Assert.Equal(3, reports.Sum(r => r.AcceptedAutomatedReviews));
            Assert.Equal(0, reports.Sum(r => r.InvalidVerdicts));
            Assert.Equal(0, reports.Sum(r => r.HumanEscalations));
            Assert.Equal(4, attempts.Select(a => a.TaskId).Distinct().Count());
            Assert.Equal(5, attempts.Select(a => a.InvocationId).Distinct().Count());
            Assert.All(attempts, a =>
            {
                Assert.False(string.IsNullOrWhiteSpace(a.TaskId));
                Assert.False(string.IsNullOrWhiteSpace(a.ReviewId));
                Assert.Equal("code-review", a.OperationKind);
                Assert.Equal(phase == "cold" ? "provider_reported" : "relay_cache", a.UsageSource);
                Assert.NotNull(a.EstimatedMeteredCostUsd);
                if (phase == "cold") Assert.StartsWith("fixture-", a.ProviderRequestId);
            });
            var combined = InMemoryRelayStore.BuildTelemetryReport(attempts, reports.SelectMany(r => r.ReviewOutcomes).ToArray());
            Assert.Equal(cost / accepted, combined.MeteredCostPerAcceptedReviewUsd);
            Assert.Equal(phase == "warm" ? 15700 : 0, combined.AvoidedInputTokens);
            Assert.Equal(phase == "warm" ? 730 : 0, combined.AvoidedOutputTokens);
            Assert.NotNull(combined.P50TaskLatencyMs);
            Assert.NotNull(combined.P95TaskLatencyMs);
            Assert.Equal(phase == "cold" ? 5250d : 0d, combined.TotalInputTokensPerAcceptedReview);
            Assert.Equal(phase == "cold" ? 730d / 3 : 0d, combined.TotalOutputTokensPerAcceptedReview);
            output.WriteLine(FormattableString.Invariant($"{phase} ledger: invalid_verdicts={combined.InvalidVerdicts}; avoided_input={combined.AvoidedInputTokens}; avoided_output={combined.AvoidedOutputTokens}; task_p50_ms={combined.P50TaskLatencyMs:F3}; task_p95_ms={combined.P95TaskLatencyMs:F3}; input_per_accepted={combined.TotalInputTokensPerAcceptedReview:F3}; output_per_accepted={combined.TotalOutputTokensPerAcceptedReview:F3}"));
            latencies.Sort();
            output.WriteLine(FormattableString.Invariant($"{phase}: accepted={accepted}; served=5; backend_calls={backend.Calls - beforeCalls}; retries={(phase == "cold" ? 1 : 0)}; input={reports.Sum(r => r.TotalUncachedInputTokens)}; read={reports.Sum(r => r.TotalCachedReadTokens)}; write={reports.Sum(r => r.TotalCacheWriteTokens)}; output={reports.Sum(r => r.TotalOutputTokens)}; fixture_usd={cost:F6}; usd_per_accepted={cost / accepted:F6}; p50_ms={latencies[1]:F3}; p95_ms={latencies[^1]:F3}; false_approvals={falseApprovals}; escalations={escalations}"));
        }
    }

    internal static ModelBackendProfile Profile(string id, decimal inputRate) => new()
    {
        ProfileId = id, Kind = "fixture", ModelId = "fixture-model-v1", Family = ModelFamily.Gemini,
        Billing = BillingMode.MeteredApi, InputUsdPerMillion = inputRate, CachedInputUsdPerMillion = 0.2m,
        CacheWriteUsdPerMillion = 2.5m, OutputUsdPerMillion = 10m
    };
}






