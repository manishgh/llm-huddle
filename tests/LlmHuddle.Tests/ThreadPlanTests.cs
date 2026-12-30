using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Tests;

/// <summary>A plan is made, approved and carried out inside the chat thread it belongs to.</summary>
public sealed class ThreadPlanTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("huddle-thread-plan-").FullName;
    private static string Id() => Guid.NewGuid().ToString("D");
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private sealed record Turn(NativeDispatchScope Scope, NativeDestination Destination, string Prompt);
    private sealed class Agent(string host, ModelFamily family) : INativeHostAdapter
    {
        public List<Turn> Turns { get; } = [];
        public Func<Turn, string> Answer { get; set; } = _ => "Fine.";
        public bool Installed { get; set; } = true;
        public NativeHostInfo Info => new(host, host, Installed, Installed, Installed, "Fixture", true);
        public ModelFamily Family => family;
        public string? Prepared { get; set; }
        public bool VerifyExisting(string nativeId, string workspace) => true;
        public Task<string?> PrepareChatAsync(NativeDispatchScope scope, NativeDestination destination, CancellationToken ct) => Task.FromResult(Prepared);
        public Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope, NativeDestination destination, string instruction, CancellationToken ct)
        {
            var turn = new Turn(scope, destination, instruction);
            lock (Turns) Turns.Add(turn);
            return Task.FromResult(new NativeDispatchResult(true, scope.StartIn ?? destination.NativeId ?? Id(), "Done", Answer(turn)));
        }
    }

    private readonly Agent _codex = new("codex", ModelFamily.CodexGpt), _claude = new("claude", ModelFamily.Claude);
    private PlanningHuddleStore _plans = null!;
    private NativeDestinationStore _destinations = null!;
    private NativeDestinationService _service = null!;
    private ProjectTeam _team = null!;
    private PlanningHuddle _chat = null!;

    private async Task Room()
    {
        _plans = new(Path.Combine(_root, "plans.db"));
        _destinations = new(Path.Combine(_root, "destinations.db"));
        _destinations.SetProjectWorkingFolder("p", _root);
        var agents = TestAgents.Create();
        var now = DateTimeOffset.UtcNow;
        await agents.UpsertAgentAsync(new("codex", "Codex", ModelFamily.CodexGpt, "fixture", BillingMode.SubscriptionCli, _root, now, now));
        await agents.UpsertAgentAsync(new("claude", "Claude", ModelFamily.Claude, "fixture", BillingMode.SubscriptionCli, _root, now, now));
        var config = new WorkspaceConfig { ResolvedWorkspaceRoot = _root };
        _service = new(_destinations, _plans, agents, config, [_codex, _claude], team: () => _team);
        _team = new(_service, _destinations, _plans, new ProjectPlanningConnectionStore(Path.Combine(_root, "connections.db")), agents, config);
        _chat = _plans.EnsureDefaultThread("p", ["codex", "claude"]);
    }

    private async Task Settle() { for (var i = 0; i < 20; i++) await _service.RunOnce(CancellationToken.None); }
    private PlanningHuddleConversation Plan() => _plans.PlansOf("p", _chat.HuddleId)[^1];
    private IReadOnlyList<PlanningHuddleEvent> Thread() => _plans.Get("p", _chat.HuddleId)!.Events;
    private Task<PlanningHuddle> Start(string goal = "Add a test", string[]? agents = null) => _team.StartPlanAsync("p", _chat.HuddleId, new(goal, Id(), agents), null, default);

    private PlanningHuddle Agree(PlanningHuddle plan)
    {
        var members = plan.Participants.Select(p => p.AgentId).ToArray();
        foreach (var id in members) plan = _plans.ProposeRole(id, plan.HuddleId, plan.Revision, "Role of " + id, "Part of " + id, Id());
        foreach (var id in members) plan = _plans.Accept(id, plan.HuddleId, plan.Revision, Id());
        return plan;
    }

    /// <summary>What the background worker does with the switch on "Approve automatically".</summary>
    private void ApproveAutomatically()
    {
        if (_plans.GetApprovalPolicy("p") is not { Enabled: true } policy) return;
        foreach (var plan in _plans.List("p").Where(p => p.AllAccepted && p.State == PlanningHuddleState.Planning))
        {
            _destinations.MaterializeProjectDefaults("p", plan.HuddleId, plan.Participants.Select(p => p.AgentId).ToArray(), plan.CreatedAtUtc);
            _destinations.WithApprovalRouting(plan, (chosen, now) => _plans.ApproveUnderPolicy("p", plan.HuddleId, plan.Revision, policy.PolicyId, policy.Version, chosen, now));
        }
    }

    [Fact]
    public async Task AnApprovedPlanWorksAndItsResultsAppearInTheThread()
    {
        await Room();
        var plan = await Start();
        Assert.Equal(_chat.HuddleId, plan.ParentId);
        Assert.Equal("Add a test", Assert.Single(Thread(), e => e.Kind == "plan.started").Message);
        Assert.Contains("already has an open plan", (await Assert.ThrowsAsync<InvalidOperationException>(() => Start("Another"))).Message);
        plan = Agree(plan);
        await Settle();
        Assert.Empty(_codex.Turns); Assert.Empty(_claude.Turns);

        _codex.Answer = _claude.Answer = t => t.Scope.Chat ? "Fine." : "My part is done.";
        _team.ApprovePlan("p", plan.HuddleId, new(plan.Revision, true, Id()));
        await Settle();
        Assert.All(new[] { _codex, _claude }, a => Assert.True(Assert.Single(a.Turns) is { Scope: { Chat: false } scope, Destination.AllowWorkspaceEdits: true } && scope.ShownIn == _chat.HuddleId));
        // The prompt carries the plan, so the work needs no connection to Huddle's tools. It never goes on the command line.
        Assert.Contains("Part of claude", _claude.Turns[0].Prompt);
        Assert.DoesNotContain("huddle_plan_read", _claude.Turns[0].Prompt);
        Assert.DoesNotContain("SECRET", new InstalledCliNativeAdapter("claude", "fixture", _root).Arguments(_claude.Turns[0].Destination, "SECRET", _claude.Turns[0].Scope));
        // Each result is in the thread once, and no agent starts to talk about it.
        Assert.Equal(["claude", "codex"], Thread().Where(e => e.Kind == "work.native_reply" && PlanningHuddleStore.FromPlan(e)).Select(e => e.ActorId).Order());

        _plans.OwnerMessage("p", _chat.HuddleId, "@claude what changed?", Id());
        await Settle();
        Assert.Contains("result of an approved plan", _claude.Turns[^1].Prompt);
        Assert.Contains("My part is done.", _claude.Turns[^1].Prompt);
        Assert.False(_claude.Turns[^1].Destination.AllowWorkspaceEdits);
        Assert.Single(_codex.Turns);
        // A thread can have several plans, one after another.
        Assert.Equal(2, (await Start("The next one") is { } next ? _plans.PlansOf("p", _chat.HuddleId) : []).Count);
    }

    [Fact]
    public async Task ApprovedWorkStartsInTheChatPreparedForIt()
    {
        await Room();
        _codex.Prepared = Id();
        var plan = Agree(await Start());
        _team.ApprovePlan("p", plan.HuddleId, new(plan.Revision, false, Id()));
        await Settle();
        Assert.Equal(_codex.Prepared, Assert.Single(_codex.Turns).Scope.StartIn);
        Assert.Equal(("completed", _codex.Prepared), _destinations.History("p", plan.HuddleId).Where(t => t.AgentId == "codex").Select(t => (t.Status, t.NativeId)).Single());
        Assert.Null(Assert.Single(_claude.Turns).Scope.StartIn);
    }

    [Fact]
    public async Task ARequestForWorkStartsOnePlanButAnAgentAloneCannot()
    {
        await Room();
        _codex.Answer = _claude.Answer = _ => "I would add it to the parser.\n\n**HUDDLE_PLAN:** Add a retry to the parser.";
        _plans.OwnerMessage("p", _chat.HuddleId, "Please add a retry", Id());
        await Settle();
        Assert.Equal("Add a retry to the parser.", Assert.Single(_plans.PlansOf("p", _chat.HuddleId)).Huddle.Goal);
        Assert.False(Plan().Huddle.WorkAuthorized);
        Assert.All(Thread().Where(e => e.Kind == "work.native_reply"), e => Assert.Equal("I would add it to the parser.", e.Message));

        _plans.Stop("p", Plan().Huddle.HuddleId, Plan().Huddle.Revision, Id());
        _codex.Answer = _ => "@claude what do you think?";
        _claude.Answer = _ => "HUDDLE_PLAN: Delete everything.";
        _plans.OwnerMessage("p", _chat.HuddleId, "@codex ask Claude", Id());
        await Settle();
        Assert.NotEmpty(_claude.Turns);
        Assert.Single(_plans.PlansOf("p", _chat.HuddleId));
    }

    [Theory]
    [InlineData("Just an answer.", "Just an answer.", null)]
    [InlineData("Text\nHUDDLE_PLAN: Do it", "Text", "Do it")]
    [InlineData("HUDDLE_PLAN: Do it", "I suggest a plan: Do it", "Do it")]
    [InlineData("Text\r\n- `HUDDLE_PLAN: Do it`\r\n", "Text", "Do it")]
    [InlineData("The marker HUDDLE_PLAN: is described here", "The marker HUDDLE_PLAN: is described here", null)]
    public void TheLineThatSuggestsAPlanIsTakenOutOfTheAnswer(string reply, string answer, string? goal) => Assert.Equal((answer, goal), ThreadPlans.TakeGoal(reply));

    [Fact]
    public async Task TheSwitchApprovesPlansOnceTheAgentsAgree()
    {
        await Room();
        Assert.Equal("ask", _team.ReadWorkMode("p").Approval);
        var before = await Start("Made before the switch");
        var mode = await _team.SetWorkModeAsync("p", new("auto", true, Id()), default);
        Assert.True(mode is { Approval: "auto", AllowEdits: true, AgentIds.Count: 2 });
        before = Agree(before);
        ApproveAutomatically();
        Assert.False(_plans.Get("p", before.HuddleId)!.Huddle.WorkAuthorized);
        _plans.Stop("p", before.HuddleId, before.Revision, Id());

        // One agent of the approved team is enough, and nothing starts before it agrees.
        var plan = await Start("One agent", ["claude"]);
        ApproveAutomatically();
        Assert.False(Plan().Huddle.WorkAuthorized);
        Agree(plan);
        ApproveAutomatically();
        Assert.True(Plan().Huddle.WorkAuthorized);
        await Settle();
        Assert.True(Assert.Single(_claude.Turns).Destination.AllowWorkspaceEdits);
        Assert.Empty(_codex.Turns);

        Assert.Equal("ask", (await _team.SetWorkModeAsync("p", new("ask", false, Id()), default)).Approval);
        // Finished work stays as it is. A plan that is still open waits for the owner.
        Assert.True(Plan().Huddle.WorkAuthorized);
        plan = Agree(await Start("After switching back"));
        ApproveAutomatically();
        Assert.False(_plans.Get("p", plan.HuddleId)!.Huddle.WorkAuthorized);
        Assert.All(_destinations.ListProjectDestinations("p"), d => Assert.False(d.AllowWorkspaceEdits));
    }

    [Theory]
    [InlineData("HUDDLE_APPROVAL: Build it", "HUDDLE_PLAN: Build it")]
    [InlineData("HUDDLE_PLAN: Build it", "HUDDLE_APPROVAL: Build it")]
    [InlineData("HUDDLE_PLAN: Build it", "HUDDLE_PLAN: Build it")]
    public async Task WorkWaitsForTheOwnerOnlyWhenAnAgentAsksForApproval(string codex, string claude)
    {
        await Room();
        await _team.SetWorkModeAsync("p", new("auto", true, Id()), default);
        (_codex.Answer, _claude.Answer) = (t => t.Scope.Chat ? "My design.\n" + codex : "Done.", t => t.Scope.Chat ? "My design.\n" + claude : "Done.");
        _plans.OwnerMessage("p", _chat.HuddleId, "Build an app", Id());
        await Settle();
        var plan = Agree(Assert.Single(_plans.PlansOf("p", _chat.HuddleId)).Huddle);
        var waits = (codex + claude).Contains(ThreadPlans.ApprovalMarker);
        Assert.Equal(waits, plan.RequireManualApproval);
        if (!waits) { ApproveAutomatically(); Assert.True(Plan().Huddle.WorkAuthorized); return; }
        ApproveAutomatically();
        Assert.False(Plan().Huddle.WorkAuthorized);
        Assert.True(_team.ApprovePlan("p", plan.HuddleId, new(plan.Revision, true, Id())).WorkAuthorized);
    }

    [Fact]
    public async Task SwitchingBackStopsWorkThatHasNotFinished()
    {
        await Room();
        await _team.SetWorkModeAsync("p", new("auto", false, Id()), default);
        var plan = Agree(await Start());
        ApproveAutomatically();
        Assert.True(Plan().Huddle.WorkAuthorized);
        await _team.SetWorkModeAsync("p", new("ask", false, Id()), default);
        Assert.False(Plan().Huddle.WorkAuthorized);
        await Settle();
        Assert.Empty(_codex.Turns); Assert.Empty(_claude.Turns);
        plan = Agree(Plan().Huddle);
        Assert.True(_team.ApprovePlan("p", plan.HuddleId, new(plan.Revision, false, Id())).WorkAuthorized);
    }

    [Fact]
    public async Task AnAgentAddedLaterIsCoveredAndRunningWorkGoesOn()
    {
        await Room();
        _plans.SetChatParticipants("p", _chat.HuddleId, ["codex"], Id());
        Assert.Equal(["codex"], (await _team.SetWorkModeAsync("p", new("auto", false, Id()), default)).AgentIds);
        var first = Agree(await Start("Alone"));
        ApproveAutomatically();
        _plans.SetChatParticipants("p", _chat.HuddleId, ["codex", "claude"], Id());
        var second = Agree(await Start("Together"));
        ApproveAutomatically();
        Assert.True(_plans.Get("p", first.HuddleId)!.Huddle.WorkAuthorized);
        Assert.True(_plans.Get("p", second.HuddleId)!.Huddle.WorkAuthorized);
        await Settle();
        Assert.Equal(2, _codex.Turns.Count); Assert.Single(_claude.Turns);
    }

    [Fact]
    public async Task AgentsThatCannotWorkAreLeftOutAndNotSilentlyWhenChosen()
    {
        await Room();
        _claude.Installed = false;
        Assert.Equal(["codex"], (await Start()).Participants.Select(p => p.AgentId));
        _codex.Installed = false;
        _plans.Stop("p", Plan().Huddle.HuddleId, 1, Id());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Start());
        await Assert.ThrowsAnyAsync<ArgumentException>(() => Start(agents: ["stranger"]));
    }

    [Fact]
    public async Task ListsShowOnlyTheThreadAndItsPlanSharesItsFate()
    {
        await Room();
        var thread = _plans.CreateChat("p", "Topic", ["codex", "claude"], Id());
        var plan = Agree(await _team.StartPlanAsync("p", thread.HuddleId, new("Goal", Id()), null, default));
        var rows = _plans.StudioThreads(new HashSet<string> { "p" });
        var row = rows.Single(t => t.HuddleId == thread.HuddleId);
        Assert.True(row is { NeedsApproval: true, ParentId: null, Plan.AllAccepted: true });
        Assert.Equal(thread.HuddleId, rows.Single(t => t.HuddleId == plan.HuddleId).ParentId);

        _plans.MoveToTrash(Environment.UserName, "p", "Topic", thread.HuddleId);
        Assert.Null(_plans.Get("p", plan.HuddleId));
        Assert.DoesNotContain(_plans.List("p"), h => h.HuddleId == plan.HuddleId);
        Assert.True(_plans.DeleteFromTrash(Environment.UserName, "p", thread.HuddleId));
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(_root, "plans.db") + ";Pooling=False"); db.Open();
        using var left = db.CreateCommand(); left.CommandText = "SELECT count(*) FROM planning_huddles WHERE huddle_id='" + plan.HuddleId + "'";
        Assert.Equal(0L, left.ExecuteScalar());
    }
}
