using System.Text.Json;
using Microsoft.Data.Sqlite;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure;

namespace LlmHuddle.Tests;

public sealed class PlanningHuddleStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llm-huddle-planning-test-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "planning.db");
    private static string Key() => Guid.NewGuid().ToString("N");
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private PlanningHuddleStore Store(Clock? clock = null) => new(Database, clock);
    private PlanningHuddle Create(PlanningHuddleStore store) => store.Create("project", "Research the safest implementation plan", ["carbon", "codex", "claude"], Key());
    private static PlanningHuddle ProposeAll(PlanningHuddleStore store, PlanningHuddle huddle)
    {
        foreach (var participant in huddle.Participants)
            huddle = store.ProposeRole(participant.AgentId, huddle.HuddleId, huddle.Revision,
                participant.AgentId + " role", "Propose and review " + participant.AgentId + " responsibilities", Key());
        return huddle;
    }
    private static PlanningHuddle AcceptAll(PlanningHuddleStore store, PlanningHuddle huddle)
    {
        foreach (var participant in huddle.Participants)
            huddle = store.Accept(participant.AgentId, huddle.HuddleId, huddle.Revision, Key());
        return huddle;
    }

    [Fact]
    public void TrashRestoresHistoryButNeverRestartsWorkOrResurrectsIndependentlyTrashedThreads()
    {
        var store = Store();
        var first = AcceptAll(store, ProposeAll(store, Create(store)));
        store.Approve("project", first.HuddleId, first.Revision, Key());
        store.DiscussApproved("codex", first.HuddleId, first.Revision, "Verified preview", Key());
        var second = Create(store);
        var other = store.Create("other", "Unrelated project", ["codex", "carbon"], Key());
        store.MoveToTrash("owner", "project", "Project", first.HuddleId);
        Assert.Null(store.Get("project", first.HuddleId));
        var receipt = Key();
        for (var attempt = 0; attempt < 2; attempt++)
            store.RecordNativeReply("project", first.HuddleId, "codex", first.Revision, "codex", "chat-1", "Already dispatched", false, receipt);
        Assert.Throws<UnauthorizedAccessException>(() => store.DiscussApproved("codex", first.HuddleId, first.Revision, "Late update", Key()));
        Assert.Equal(second.HuddleId, Assert.Single(store.List("project")).HuddleId);
        store.MoveToTrash("owner", "project", "Project", null);
        Assert.Empty(Store().List("project"));
        Assert.Equal(other.HuddleId, Assert.Single(store.Inbox("codex")).HuddleId);
        Assert.Empty(store.ListTrash("someone else"));
        Assert.Null(Assert.Single(store.ListTrash("owner")).ThreadId);
        Assert.Throws<KeyNotFoundException>(() => Create(store));
        Assert.Throws<KeyNotFoundException>(() => store.RestoreFromTrash("owner", "project", first.HuddleId));
        Assert.False(store.RestoreFromTrash("other", "project", null));
        Assert.True(Store().RestoreFromTrash("owner", "project", null));
        Assert.Equal(PlanningHuddleState.Stopped, Assert.Single(store.List("project")).State);
        Assert.True(store.RestoreFromTrash("owner", "project", first.HuddleId));
        var history = store.Get("project", first.HuddleId)!;
        Assert.False(history.Huddle.WorkAuthorized);
        Assert.Contains(history.Events, e => e.Kind == "work.progress" && e.Message == "Verified preview");
        Assert.Single(history.Events, e => e.Kind == "work.native_reply");
        Assert.Throws<InvalidOperationException>(() => store.DiscussApproved("codex", first.HuddleId, first.Revision, "Late update", Key()));
        Assert.Empty(store.ListTrash("owner"));
    }

    [Fact]
    public void DisplayTitlePersistsWithoutChangingPlanAndIsClearedWhenGoalChanges()
    {
        var store = Store();
        var agreed = AcceptAll(store, ProposeAll(store, Create(store)));
        store.SetTitle("project", agreed.HuddleId, agreed.Revision, "Plan the first milestone");
        var saved = Store().List("project").Single();
        Assert.Equal("Plan the first milestone", saved.Title);
        Assert.Equal(agreed.Goal, saved.Goal);
        Assert.Equal(agreed.Revision, saved.Revision);
        Assert.True(saved.AllAccepted);
        Assert.False(saved.WorkAuthorized);
        Assert.Throws<KeyNotFoundException>(() => store.SetTitle("other", agreed.HuddleId, agreed.Revision, "Other title"));
        var revised = store.UpdateGoal("project", agreed.HuddleId, agreed.Revision, "Review another milestone", Key());
        Assert.Null(revised.Title);
        Assert.Throws<InvalidOperationException>(() => store.SetTitle("project", agreed.HuddleId, agreed.Revision, "Stale title"));
    }

    [Fact]
    public void PartialParticipationAndCombinedPlanVersionsStayVisibleUntilOwnerApprovesUnanimousCurrentPlan()
    {
        var store = Store(); var huddle = Create(store);
        Assert.False(huddle.WorkAuthorized); Assert.False(huddle.AllRolesProposed); Assert.False(huddle.AllAccepted);
        Assert.All(huddle.Participants, p => Assert.Null(p.Role));
        Assert.Single(store.Inbox("carbon")); Assert.Empty(store.Inbox("outsider"));
        var first = store.ProposeRole("carbon", huddle.HuddleId, huddle.Revision, "Architecture", "Investigate alternatives", Key());
        Assert.Equal(2, first.Revision);
        Assert.Equal(first.Revision, first.Participants.Single(p => p.AgentId == "carbon").AcceptedRevision);
        Assert.Equal(2, first.Participants.Count(p => p.Role is null));
        Assert.Throws<InvalidOperationException>(() => store.Approve("project", huddle.HuddleId, first.Revision, Key()));
        Assert.Throws<InvalidOperationException>(() => store.Accept("codex", huddle.HuddleId, first.Revision, Key()));
        var second = store.ProposeRole("codex", huddle.HuddleId, first.Revision, "Implementation", "Draft changes", Key());
        Assert.Null(second.Participants.Single(p => p.AgentId == "carbon").AcceptedRevision);
        var third = store.ProposeRole("claude", huddle.HuddleId, second.Revision, "Review", "Adversarial review", Key());
        Assert.True(third.AllRolesProposed); Assert.False(third.AllAccepted);
        Assert.Throws<InvalidOperationException>(() => store.Accept("carbon", huddle.HuddleId, first.Revision, Key()));
        var accepted = AcceptAll(store, third); Assert.True(accepted.AllAccepted); Assert.False(accepted.WorkAuthorized);
        var approved = store.Approve("project", huddle.HuddleId, accepted.Revision, Key());
        Assert.True(approved.WorkAuthorized); Assert.Equal(PlanningHuddleState.Approved, approved.State);
        store.Discuss("carbon", huddle.HuddleId, "Starting the approved investigation", Key());
        var conversation = Store().Read("claude", huddle.HuddleId);
        Assert.Contains(conversation.Events, e => e.Kind == "work.progress");
        Assert.Single(conversation.Events, e => e.Kind == "work.approved");
        Assert.Equal(conversation.Events.Last().Sequence, conversation.Huddle.LastEventSequence);
        Assert.Equal(conversation.Events.OrderBy(e => e.Sequence), conversation.Events);
    }

    [Fact]
    public void RoleGoalAndOwnerRequestedChangesInvalidateAllPreviousAgreementAndApproval()
    {
        var store = Store(); var accepted = AcceptAll(store, ProposeAll(store, Create(store)));
        var edited = store.ProposeRole("carbon", accepted.HuddleId, accepted.Revision, "Revised role", "Narrow the investigation", Key());
        Assert.False(edited.AllAccepted);
        Assert.All(edited.Participants.Where(p => p.AgentId != "carbon"), p => Assert.Null(p.AcceptedRevision));
        var goalChanged = store.UpdateGoal("project", edited.HuddleId, edited.Revision, "Evaluate another goal", Key());
        Assert.All(goalChanged.Participants, p => Assert.Null(p.AcceptedRevision));
        var approved = store.Approve("project", goalChanged.HuddleId, AcceptAll(store, goalChanged).Revision, Key());
        Assert.Throws<InvalidOperationException>(() => store.ProposeRole("carbon", approved.HuddleId, approved.Revision, "Unapproved", "New work", Key()));
        var revised = store.RequestChanges("project", approved.HuddleId, approved.Revision, "Explain rollback and recovery before continuing", Key());
        Assert.Equal(PlanningHuddleState.ChangesRequested, revised.State); Assert.False(revised.WorkAuthorized);
        Assert.All(revised.Participants, p => Assert.Null(p.AcceptedRevision));
        Assert.Throws<InvalidOperationException>(() => store.Approve("project", revised.HuddleId, revised.Revision, Key()));
        Assert.Throws<InvalidOperationException>(() => store.Approve("project", revised.HuddleId, approved.Revision, Key()));
        Assert.True(store.Approve("project", revised.HuddleId, AcceptAll(store, revised).Revision, Key()).WorkAuthorized);
        var events = store.Read("carbon", revised.HuddleId).Events;
        Assert.Contains(events, e => e.Kind == "plan.changes_requested" && e.Message!.Contains("rollback", StringComparison.Ordinal));
    }

    [Fact]
    public void RequestRetriesArePayloadBoundAndReturnCurrentStoppedStateWithoutDuplicateMessagesOrApproval()
    {
        var store = Store(); var createKey = Key(); var agents = new[] { "carbon", "codex" };
        var huddle = store.Create("project", "Goal", agents, createKey);
        Assert.Equal(huddle.HuddleId, Store().Create("project", "Goal", agents.Reverse().ToArray(), createKey).HuddleId);
        Assert.Throws<InvalidOperationException>(() => store.Create("project", "Changed goal", agents, createKey));
        var discussionKey = Key(); store.Discuss("carbon", huddle.HuddleId, "Question about the goal", discussionKey);
        Store().Discuss("carbon", huddle.HuddleId, "Question about the goal", discussionKey);
        Assert.Single(store.Read("codex", huddle.HuddleId).Events, e => e.Kind == "planning.discussion");
        var agreed = AcceptAll(store, ProposeAll(store, huddle)); var approvalKey = Key();
        store.Approve("project", huddle.HuddleId, agreed.Revision, approvalKey);
        Store().Approve("project", huddle.HuddleId, agreed.Revision, approvalKey);
        store.Stop("project", huddle.HuddleId, agreed.Revision, Key(), "Owner revoked work permission");
        var replay = Store().Approve("project", huddle.HuddleId, agreed.Revision, approvalKey);
        Assert.Equal(PlanningHuddleState.Stopped, replay.State); Assert.False(replay.WorkAuthorized);
        Assert.Single(store.Read("carbon", huddle.HuddleId).Events, e => e.Kind == "work.approved");
        Assert.Throws<InvalidOperationException>(() => store.Discuss("carbon", huddle.HuddleId, "After stop", Key()));
        Assert.Throws<InvalidOperationException>(() => store.Accept("carbon", huddle.HuddleId, replay.Revision, Key()));
        Assert.Empty(store.Inbox("carbon"));
        Assert.Contains(store.Get("project", huddle.HuddleId)!.Events, e => e.Kind == "huddle.stopped");
    }

    [Fact]
    public void DiscussionAndProposalsShareOneLifetimeParticipantBudget()
    {
        var store = Store(); var huddle = Create(store);
        huddle = store.ProposeRole("carbon", huddle.HuddleId, huddle.Revision, "Research", "Investigate", Key());
        for (var i = 1; i < PlanningHuddleStore.AgentContributionLimit; i++) store.Discuss("carbon", huddle.HuddleId, "Discussion " + i, Key());
        var participant = store.Read("carbon", huddle.HuddleId).Huddle.Participants.Single(p => p.AgentId == "carbon");
        Assert.Equal(0, participant.RemainingContributions); Assert.Equal(19, participant.DiscussionCount); Assert.Equal(1, participant.ProposalCount);
        Assert.Throws<InvalidOperationException>(() => store.Discuss("carbon", huddle.HuddleId, "Over budget", Key()));
        Assert.Throws<InvalidOperationException>(() => store.ProposeRole("carbon", huddle.HuddleId, huddle.Revision, "Extra", "Over budget", Key()));
        Assert.Equal(PlanningHuddleStore.AgentContributionLimit, store.Discuss("codex", huddle.HuddleId, "Separate participant budget", Key())
            .Participants.Single(p => p.AgentId == "carbon").DiscussionCount + participant.ProposalCount);
    }

    [Fact]
    public void PlanningTtlExpiresOnceAndApprovedWorkNeedsExplicitStopOrFreshRequestedChanges()
    {
        var clock = new Clock(); var store = Store(clock); var pending = Create(store);
        Assert.Equal(clock.Now.AddHours(24), pending.PlanningExpiresAtUtc);
        var agreed = AcceptAll(store, ProposeAll(store, Create(store)));
        var approved = store.Approve("project", agreed.HuddleId, agreed.Revision, Key());
        clock.Now = clock.Now.AddHours(25);
        var expired = store.Get("project", pending.HuddleId)!;
        Assert.Equal(PlanningHuddleState.Expired, expired.Huddle.State); Assert.False(expired.Huddle.WorkAuthorized);
        Assert.Single(store.Get("project", pending.HuddleId)!.Events, e => e.Kind == "planning.expired");
        Assert.Throws<InvalidOperationException>(() => store.Discuss("carbon", pending.HuddleId, "Late discussion", Key()));
        Assert.Throws<InvalidOperationException>(() => store.Approve("project", pending.HuddleId, pending.Revision, Key()));
        Assert.True(store.Get("project", approved.HuddleId)!.Huddle.WorkAuthorized);
        var changes = store.RequestChanges("project", approved.HuddleId, approved.Revision, "Reopen planning explicitly", Key());
        Assert.Equal(clock.Now.AddHours(24), changes.PlanningExpiresAtUtc);
        Assert.False(changes.WorkAuthorized);
        clock.Now = clock.Now.AddHours(25);
        Assert.Equal(PlanningHuddleState.Expired, store.Get("project", approved.HuddleId)!.Huddle.State);
        Assert.Equal(PlanningHuddleState.Stopped, store.Stop("project", approved.HuddleId, changes.Revision, Key()).State);
    }

    [Fact]
    public void ImmutablePolicyAndReadOnlyAutomaticSnapshotsPreserveParticipantStateAndActivityCursor()
    {
        var clock = new Clock(); var store = Store(clock); var key = Key();
        var profiles = new Dictionary<string, string> { ["carbon"] = "configured-profile" };
        var auto = store.Create("project", "Automatic planning", ["carbon", "codex"], key, 0.25m, profiles);
        profiles["carbon"] = "mutated caller dictionary";
        Assert.Equal(0.25m, auto.PlanningBudgetUsd); Assert.Equal("configured-profile", auto.ModelProfiles["carbon"]);
        Assert.Throws<InvalidOperationException>(() => store.Create("project", "Automatic planning", ["carbon", "codex"], key, 1m,
            new Dictionary<string, string> { ["carbon"] = "configured-profile" }));
        Assert.Throws<ArgumentException>(() => store.Create("project", "Bad participant", ["carbon", "codex"], Key(), 0,
            new Dictionary<string, string> { ["outsider"] = "profile" }));
        Assert.Throws<ArgumentException>(() => store.Create("project", "Negative budget", ["carbon", "codex"], Key(), -1));
        Create(store);
        Assert.Single(store.ListAutomaticPlanning());
        var activity = store.DiscussPlanning("carbon", auto.HuddleId, auto.Revision, "Planning response", Key());
        Assert.True(activity.LastEventSequence > auto.LastEventSequence);
        Assert.Equal(activity.LastEventSequence, Assert.Single(Store(clock).ListAutomaticPlanning()).LastEventSequence);
        clock.Now = clock.Now.AddDays(2);
        Assert.Empty(store.ListAutomaticPlanning());
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            db.Open(); using var query = db.CreateCommand(); query.CommandText = "SELECT count(*) FROM planning_huddle_events WHERE payload_json LIKE '%planning.expired%';";
            Assert.Equal(0L, query.ExecuteScalar());
        }
        Assert.Single(store.Get("project", auto.HuddleId)!.Events, e => e.Kind == "planning.expired");
    }

    [Fact]
    public void IndependentGroupsInOneProjectAndOutsiderIsolationAreMaintained()
    {
        var store = Store(); var first = Create(store); var second = Create(store);
        Assert.NotEqual(first.HuddleId, second.HuddleId); Assert.Equal(2, Store().List("project").Count);
        store.Discuss("carbon", first.HuddleId, "Only this group", Key());
        Assert.DoesNotContain(store.Read("carbon", second.HuddleId).Events, e => e.Message == "Only this group");
        Assert.Null(store.Get("other-project", first.HuddleId));
        Assert.Throws<KeyNotFoundException>(() => store.Approve("other-project", first.HuddleId, first.Revision, Key()));
        Assert.Throws<UnauthorizedAccessException>(() => store.Read("outsider", first.HuddleId));
        Assert.Throws<UnauthorizedAccessException>(() => store.ProposeRole("outsider", first.HuddleId, first.Revision, "Hijack", "Change work", Key()));
        Assert.Throws<ArgumentException>(() => store.Create("project", "Duplicate IDs", ["carbon", "CARBON"], Key()));
        var four = store.Create("project", "Four participants", ["carbon", "codex", "claude", "gemini"], Key());
        Assert.Equal(4, four.Participants.Count);
        Assert.Throws<ArgumentException>(() => store.Create("project", "Too many", ["a1", "a2", "a3", "a4", "a5", "a6", "a7", "a8", "a9"], Key()));
    }

    [Fact]
    public void ActiveGroupCapIsExplicitAndOwnerStopFreesCapacity()
    {
        var store = Store(); var first = store.Create("project", "Capacity test 0", ["carbon", "codex"], Key());
        for (var i = 1; i < PlanningHuddleStore.ActiveHuddleLimit; i++)
            store.Create("project", "Capacity test " + i, ["carbon", "codex"], Key());
        Assert.Equal(PlanningHuddleStore.ActiveHuddleLimit, store.List("project").Count);
        Assert.Throws<InvalidOperationException>(() => store.Create("project", "Over capacity", ["carbon", "codex"], Key()));
        store.Stop("project", first.HuddleId, first.Revision, Key());
        Assert.Equal(PlanningHuddleState.Planning, store.Create("project", "Replacement group", ["carbon", "codex"], Key()).State);
    }

    [Fact]
    public async Task RoleEditsRacingAcceptanceCannotApproveAnUnacceptedCombinedRevision()
    {
        var first = Store(); var second = Store(); var huddle = AcceptAll(first, ProposeAll(first, Create(first)));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var edit = Task.Run(async () => { await gate.Task; return first.ProposeRole("carbon", huddle.HuddleId, huddle.Revision, "Changed role", "Changed work", Key()); });
        var approval = Task.Run(async () =>
        {
            await gate.Task;
            try { second.Approve("project", huddle.HuddleId, huddle.Revision, Key()); return true; }
            catch (InvalidOperationException) { return false; }
        });
        gate.SetResult();
        PlanningHuddle? edited = null;
        try { edited = await edit; } catch (InvalidOperationException) { }
        var approved = await approval;
        var current = first.Read("codex", huddle.HuddleId).Huddle;
        if (approved) { Assert.Null(edited); Assert.Equal(PlanningHuddleState.Approved, current.State); Assert.True(current.AllAccepted); }
        else { Assert.NotNull(edited); Assert.False(current.AllAccepted); Assert.False(current.WorkAuthorized); }
    }

    [Fact]
    public void AutomaticPlanningResponseCannotArriveAsWorkAfterOwnerApprovesOrPlanChanges()
    {
        var store = Store(); var huddle = AcceptAll(store, ProposeAll(store, Create(store)));
        store.Approve("project", huddle.HuddleId, huddle.Revision, Key());
        Assert.Throws<InvalidOperationException>(() => store.DiscussPlanning("carbon", huddle.HuddleId, huddle.Revision, "Late API planning response", Key()));
        var changes = store.RequestChanges("project", huddle.HuddleId, huddle.Revision, "Revise the plan", Key());
        Assert.Throws<InvalidOperationException>(() => store.DiscussPlanning("carbon", huddle.HuddleId, huddle.Revision, "Stale version", Key()));
        Assert.False(store.DiscussPlanning("carbon", huddle.HuddleId, changes.Revision, "Current planning response", Key()).WorkAuthorized);
    }

    public void Dispose()
    { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
}
