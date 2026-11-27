using LlmHuddle.Cli.Worker;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Execution;
using LlmHuddle.Infrastructure.Persistence;

namespace LlmHuddle.Tests;

public sealed class ReviewWorkerRetryTests
{
    private sealed class WaitingBackend : IModelBackend
    {
        public string Kind => "fixture";
        private int _waitingAttempts;
        public int WaitingAttempts => Volatile.Read(ref _waitingAttempts);
        public TaskCompletionSource WorkerRetryObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ModelExecutionResult> ExecuteAsync(ModelBackendProfile profile, CompiledPrompt prompt,
            string? workingDirectory = null, CancellationToken ct = default)
        {
            if (prompt.RenderUserPrompt().Contains("blocked-payload", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _waitingAttempts) >= 2) WorkerRetryObserved.TrySetResult();
                throw new InferenceReservationWaitTimeoutException("another owner is still running");
            }
            return Task.FromResult(new ModelExecutionResult(true, false, """{"summary":"clean","findings":[]}""", 10, 0, 0, 5));
        }
    }

    [Fact]
    public async Task ReservationWaitTimeout_LeavesPendingReviewAndWorkerProcessesOtherReviews()
    {
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse($"memory://worker-retry-{Guid.NewGuid():N}"));
        await using var ownedStore = store;
        await using var ownedNotifier = notifier;
        var backend = new WaitingBackend();
        var profile = ReviewCostBaselineTests.Profile("fixture-api", 2m);
        var config = new RelayWorkspaceConfig { Profiles = new() { [profile.ProfileId] = profile } };
        var coordinator = new RelayCoordinatorService(store, notifier, [backend], new ProcessPreflightRunner(), new GitWorktreeManager(), config);
        var waiting = await coordinator.RequestCrossModelReviewAsync("waiting", null, "author", ModelFamily.Claude, "ADR", "blocked-payload", ["a.cs"]);
        var ready = await coordinator.RequestCrossModelReviewAsync("ready", null, "author", ModelFamily.Claude, "ADR", "ready-payload", ["b.cs"]);
        // Synchronous callers still receive this specific timeout.
        await Assert.ThrowsAsync<InferenceReservationWaitTimeoutException>(() => coordinator.ExecuteAutomatedBackendReviewAsync(
            waiting, "blocked-payload", profile.ProfileId, null, CancellationToken.None));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var worker = new RelayAutonomousWorker(coordinator, "worker", profile, AgentRole.Reviewer, false);
        var run = worker.RunLoopAsync(cancellation.Token);
        try
        {
            while ((await store.GetReviewSessionAsync(ready.ReviewId))!.State != ReviewState.Approved)
            {
                Assert.False(run.IsCompleted, "Worker exited before processing the next review.");
                await Task.Delay(10, cancellation.Token);
            }
            // Review enumeration order is unspecified. Approval of the ready review does not
            // imply the worker has attempted the blocked review yet; observe both independently.
            await Task.WhenAny(backend.WorkerRetryObserved.Task, run).WaitAsync(cancellation.Token);
            Assert.False(run.IsCompleted, "Worker exited before retrying the pending review.");
            await backend.WorkerRetryObserved.Task.WaitAsync(cancellation.Token);
            Assert.Equal(ReviewState.AwaitingReview, (await store.GetReviewSessionAsync(waiting.ReviewId))!.State);
            Assert.True(backend.WaitingAttempts >= 2);
        }
        finally
        {
            cancellation.Cancel();
            try { await run; } catch (OperationCanceledException) { }
        }
    }
}
