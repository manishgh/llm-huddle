using LlmHuddle.Core.Configuration;
using LlmHuddle.Cli.Worker;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Execution;
using LlmHuddle.Infrastructure.Persistence;

namespace LlmHuddle.Tests;

public sealed class ReviewStateMachineTests
{
    private sealed class FakeFailingPreflightRunner : IPreflightRunner
    {
        public Task<PreflightResult> RunAsync(IReadOnlyList<string> commands, string workingDirectory, CancellationToken ct = default) =>
            Task.FromResult(new PreflightResult(false, 1, "CS0103: The name 'foo' does not exist in the current context"));
    }

    private sealed class CountingBackend(string response = """{"summary":"LGTM","findings":[]}""") : IModelBackend
    {
        public int CallCount { get; private set; }
        public string Kind => "cli";

        public Task<ModelExecutionResult> ExecuteAsync(
            ModelBackendProfile profile,
            LlmHuddle.Core.Caching.CompiledPrompt prompt,
            string? workingDirectory = null,
            CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(new ModelExecutionResult(true, false, response, 10, 50, 0, 15));
        }
    }

    [Fact]
    public async Task PreflightFailure_ShortCircuitsWithZeroReviewerModelCalls()
    {
        var config = new RelayWorkspaceConfig
        {
            PreflightCommands = ["dotnet build"]
        };
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse($"memory://preflight-{Guid.NewGuid():N}"));
        var countingBackend = new CountingBackend();
        var coordinator = new RelayCoordinatorService(
            store,
            notifier,
            [countingBackend],
            new FakeFailingPreflightRunner(),
            new GitWorktreeManager(),
            config);

        var review = await coordinator.RequestCrossModelReviewAsync(
            threadId: "feat-1",
            taskId: null,
            authorAgentId: "claude-coder",
            authorFamily: ModelFamily.Claude,
            adrSummary: "Use immutable records",
            diffContent: "+ broken code",
            changedFiles: ["src/Broken.cs"],
            runPreflight: true,
            autoInvokeBackendIfAvailable: true,
            preferredBackendProfile: "gemini-cli");

        Assert.Equal(ReviewState.PreflightFailed, review.State);
        Assert.Equal(0, countingBackend.CallCount);
        Assert.Contains("CS0103", review.PreflightOutput);
    }

    [Fact]
    public void CrossFamilyAndSelfReviewGuards_PreventEchoChamberReviews()
    {
        var now = DateTimeOffset.UtcNow;
        var session = new ReviewSession(
            ReviewId: "rev-1",
            ThreadId: "t-1",
            TaskId: null,
            AuthorAgentId: "claude-coder",
            AuthorFamily: ModelFamily.Claude,
            AssignedReviewerSelector: "@role:Reviewer&!Claude",
            DiffArtifactId: "art-1",
            AdrSummary: "ADR",
            ChangedFiles: ["Program.cs"],
            CurrentRound: 0,
            MaxRounds: 3,
            EnforceCrossFamily: true,
            State: ReviewState.AwaitingReview,
            PreflightOutput: "OK",
            Rounds: [],
            CreatedAtUtc: now,
            UpdatedAtUtc: now);

        // Self-review blocked
        Assert.Throws<InvalidOperationException>(() =>
            ReviewStateMachine.ApplyVerdict(session, "claude-coder", ModelFamily.Gemini, [], "Self LGTM", false, now));

        // Same model family blocked
        Assert.Throws<InvalidOperationException>(() =>
            ReviewStateMachine.ApplyVerdict(session, "another-claude", ModelFamily.Claude, [], "Same family LGTM", false, now));
    }

    [Theory]
    [InlineData("I couldn't review this patch.", ReviewState.EscalatedToHuman)]
    [InlineData("{", ReviewState.EscalatedToHuman)]
    [InlineData("""Error while reviewing {"findings":[]}""", ReviewState.EscalatedToHuman)]
    [InlineData("""{"findings":[{"severity":"Major","description":"Broken"}],"findings":[]}""", ReviewState.EscalatedToHuman)]
    [InlineData("""{"summary":"Review unavailable"}""", ReviewState.EscalatedToHuman)]
    [InlineData("""{"findings":null}""", ReviewState.EscalatedToHuman)]
    [InlineData("""{"findings":[null]}""", ReviewState.EscalatedToHuman)]
    [InlineData("""{"findings":[{"severity":"Critical","description":"Broken"}]}""", ReviewState.EscalatedToHuman)]
    [InlineData("""{"findings":[],"disputeArchitecture":"yes"}""", ReviewState.EscalatedToHuman)]
    [InlineData("""{"summary":"Clean","findings":[]}""", ReviewState.Approved)]
    [InlineData("""{"findings":[{"severity":"Major","description":"Broken"}]}""", ReviewState.ChangesRequested)]
    [InlineData("```json\n{\"findings\":[]}\n```", ReviewState.Approved)]
    public async Task AutomatedReview_PersistsOnlyValidatedVerdicts(string response, ReviewState expected)
    {
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse($"memory://verdict-{Guid.NewGuid():N}"));
        var backend = new CountingBackend(response);
        var coordinator = new RelayCoordinatorService(store, notifier, [backend],
            new ProcessPreflightRunner(), new GitWorktreeManager(), new RelayWorkspaceConfig());

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var review = await coordinator.RequestCrossModelReviewAsync("thread", null, "author", ModelFamily.Claude,
                "ADR", "+ patch", [], autoInvokeBackendIfAvailable: true, preferredBackendProfile: "gemini-cli");
            var saved = await store.GetReviewSessionAsync(review.ReviewId);
            Assert.Equal(expected, Assert.Single(saved!.Rounds).ResultingState);
            Assert.Equal(expected, saved.State);
        }
        Assert.Equal(expected == ReviewState.EscalatedToHuman ? 2 : 1, backend.CallCount);
    }

    [Fact]
    public async Task ReviewWorker_EscalatesUnreadableReplyAndNotifiesAuthor()
    {
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse($"memory://review-worker-{Guid.NewGuid():N}"));
        var config = new RelayWorkspaceConfig();
        var coordinator = new RelayCoordinatorService(store, notifier, [new CountingBackend("Review unavailable")],
            new ProcessPreflightRunner(), new GitWorktreeManager(), config);
        var review = await coordinator.RequestCrossModelReviewAsync("thread", null, "author", ModelFamily.Claude,
            "ADR", "+ patch", []);
        var worker = new RelayAutonomousWorker(coordinator, "reviewer", config.Profiles["gemini-cli"], AgentRole.Reviewer, false);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = worker.RunLoopAsync(stop.Token);
        try
        {
            var replies = await coordinator.WaitForMessagesAsync("author", "thread", 0, TimeSpan.FromSeconds(5), ct: stop.Token);
            Assert.Contains(replies, m => m.ReviewId == review.ReviewId && m.Summary.Contains("EscalatedToHuman"));
            var saved = await store.GetReviewSessionAsync(review.ReviewId, stop.Token);
            Assert.Equal(ReviewState.EscalatedToHuman, saved!.State);
            Assert.Contains("invalid", Assert.Single(saved.Rounds).Summary, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await stop.CancelAsync();
            try { await running; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    [Fact]
    public void BoundedRounds_ConvergesToApprovedOrEscalatesToHumanAtMaxRounds()
    {
        var now = DateTimeOffset.UtcNow;
        var session = new ReviewSession(
            ReviewId: "rev-bounded",
            ThreadId: "t-1",
            TaskId: null,
            AuthorAgentId: "claude-coder",
            AuthorFamily: ModelFamily.Claude,
            AssignedReviewerSelector: "@role:Reviewer&!Claude",
            DiffArtifactId: "art-1",
            AdrSummary: "ADR",
            ChangedFiles: ["Auth.cs"],
            CurrentRound: 0,
            MaxRounds: 2,
            EnforceCrossFamily: true,
            State: ReviewState.AwaitingReview,
            PreflightOutput: "OK",
            Rounds: [],
            CreatedAtUtc: now,
            UpdatedAtUtc: now);

        // Round 1: Major finding -> ChangesRequested (since round 1 < maxRounds 2)
        var round1 = ReviewStateMachine.ApplyVerdict(
            session,
            "gemini-reviewer",
            ModelFamily.Gemini,
            [new ReviewFinding("f1", FindingSeverity.Major, "security", "Auth.cs", 42, 45, "Missing token expiry check", "Validate exp claim")],
            "Needs expiry check",
            disputeArchitecture: false,
            nowUtc: now);

        Assert.Equal(ReviewState.ChangesRequested, round1.State);
        Assert.Equal(1, round1.CurrentRound);

        // Coder resubmits patch -> AwaitingReview
        var resubmitted = ReviewStateMachine.ResubmitPatch(round1, "art-2", ["Auth.cs"], preflightPassed: true, "OK", now);
        Assert.Equal(ReviewState.AwaitingReview, resubmitted.State);

        // Round 2 (== MaxRounds): Still Blocking -> EscalatedToHuman (stops endless AI thrashing!)
        var round2Escalated = ReviewStateMachine.ApplyVerdict(
            resubmitted,
            "codex-reviewer",
            ModelFamily.CodexGpt,
            [new ReviewFinding("f2", FindingSeverity.Blocking, "security", "Auth.cs", 44, 44, "Clock skew bug", "Use UtcNow")],
            "Still broken at max rounds",
            disputeArchitecture: false,
            nowUtc: now);

        Assert.Equal(ReviewState.EscalatedToHuman, round2Escalated.State);
        Assert.Equal(2, round2Escalated.CurrentRound);

        // Verify clean path on minor/nit findings -> Approved
        var round2Clean = ReviewStateMachine.ApplyVerdict(
            resubmitted,
            "gemini-reviewer",
            ModelFamily.Gemini,
            [new ReviewFinding("f3", FindingSeverity.Nit, "style", "Auth.cs", 10, 10, "Consider XML doc", null)],
            "Approved with minor nit",
            disputeArchitecture: false,
            nowUtc: now);

        Assert.Equal(ReviewState.Approved, round2Clean.State);
    }
}
