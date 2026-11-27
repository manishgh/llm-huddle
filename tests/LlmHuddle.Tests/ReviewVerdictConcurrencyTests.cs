using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Execution;
using LlmHuddle.Infrastructure.Persistence;
using LlmHuddle.Infrastructure.Persistence.Http;
using LlmHuddle.Cli.Server;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Tests;

public sealed class ReviewVerdictConcurrencyTests
{
    internal static async Task VerifyCompareExchangeAsync(IRelayStore store, IRelayStore other)
    {
        var now = DateTimeOffset.UtcNow;
        var expected = new ReviewSession($"cas-{Guid.NewGuid():N}", "cas-thread", null, "author", ModelFamily.Claude,
            "@reviewer", "original-diff", "ADR", ["src/Test.cs"], 0, 3, true, ReviewState.AwaitingReview, null, [], now, now);
        await store.SaveReviewSessionAsync(expected);
        var candidate = ReviewStateMachine.ApplyVerdict(expected, "reviewer", ModelFamily.Gemini, [], "clean", false, now.AddSeconds(1));
        var saved = await Task.WhenAll(
            ((IReviewSessionCompareExchange)store).TrySaveReviewSessionAsync(expected, candidate),
            ((IReviewSessionCompareExchange)other).TrySaveReviewSessionAsync(expected, candidate));
        Assert.Single(saved, x => x);
        // A resubmitter holding an older snapshot cannot overwrite the winning verdict.
        Assert.False(await ((IReviewSessionCompareExchange)other).TrySaveReviewSessionAsync(expected,
            expected with { DiffArtifactId = "stale-revision", UpdatedAtUtc = now.AddSeconds(2) }));
        Assert.Single((await store.GetReviewSessionAsync(expected.ReviewId))!.Rounds);
    }

    [Fact]
    public async Task HttpConditionalTransition_RoundTripsAndRejectsStaleRevision()
    {
        await using var app = RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse($"memory://http-cas-{Guid.NewGuid():N}"),
            new RelayWorkspaceConfig(), "http://127.0.0.1:0", "test-token");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        await using var one = new HttpRelayStore(address, "test-token");
        await using var two = new HttpRelayStore(address, "test-token");
        await VerifyCompareExchangeAsync(one, two);
        await app.StopAsync();
    }

    private sealed class PausedBackend : IModelBackend
    {
        public string Kind => "fixture";
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;
        public int Calls => calls;
        public async Task<ModelExecutionResult> ExecuteAsync(ModelBackendProfile profile, CompiledPrompt prompt,
            string? workingDirectory = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref calls);
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new ModelExecutionResult(true, false, """{"summary":"clean old patch","findings":[]}""", 10, 0, 0, 5);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AutomatedSameReview_OneCommitAndNotification_StaleRevisionCannotBeApproved(bool sqlite, bool reviseWhileRunning)
    {
        var uri = sqlite ? $"sqlite://{Path.Combine(Path.GetTempPath(), $"review-race-{Guid.NewGuid():N}.db")}" : $"memory://review-race-{Guid.NewGuid():N}";
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse(uri));
        await using var ownedStore = store;
        await using var ownedNotifier = notifier;
        await store.InitializeAsync();
        var (otherStore, otherNotifier) = RelayBusFactory.Create(BusConnectionOptions.Parse(uri));
        await using var ownedOtherStore = otherStore;
        await using var ownedOtherNotifier = otherNotifier;
        await otherStore.InitializeAsync();
        await VerifyCompareExchangeAsync(store, otherStore);
        var backend = new PausedBackend();
        var profile = ReviewCostBaselineTests.Profile("fixture-api", 2m);
        var config = new RelayWorkspaceConfig { Profiles = new() { [profile.ProfileId] = profile } };
        var first = new RelayCoordinatorService(store, notifier, [backend], new ProcessPreflightRunner(), new GitWorktreeManager(), config);
        var second = new RelayCoordinatorService(otherStore, otherNotifier, [backend], new ProcessPreflightRunner(), new GitWorktreeManager(), config);
        const string oldDiff = "+return checked(a + b);";
        var pending = await first.RequestCrossModelReviewAsync("race", "task", "author", ModelFamily.Claude,
            "Preserve arithmetic checks", oldDiff, ["src/Test.cs"]);
        var one = first.ExecuteAutomatedBackendReviewAsync(pending, oldDiff, profile.ProfileId, null, CancellationToken.None);
        await backend.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var two = second.ExecuteAutomatedBackendReviewAsync(pending, oldDiff, profile.ProfileId, null, CancellationToken.None,
            reviewerAgentId: "background-worker");
        ReviewSession? revised = null;
        if (reviseWhileRunning)
        {
            var artifact = await store.PutArtifactAsync("git-diff", "new patch", "text/x-patch", "+return a / b;");
            revised = pending with { DiffArtifactId = artifact.ArtifactId, UpdatedAtUtc = pending.UpdatedAtUtc.AddSeconds(1) };
            await store.SaveReviewSessionAsync(revised);
        }
        backend.Release.TrySetResult();
        await Task.WhenAll(one, two).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, backend.Calls);
        var saved = (await store.GetReviewSessionAsync(pending.ReviewId))!;
        var notifications = (await store.QueryMessagesAsync(threadId: "race")).Where(m => m.Intent == MessageIntent.ReviewVerdict).ToArray();
        Assert.Equal(reviseWhileRunning ? ReviewState.AwaitingReview : ReviewState.Approved, saved.State);
        Assert.Equal(reviseWhileRunning ? 0 : 1, saved.Rounds.Count);
        Assert.Equal(reviseWhileRunning ? 0 : 1, notifications.Length);
        if (revised is not null) Assert.Equal(revised.DiffArtifactId, saved.DiffArtifactId);
    }
}
