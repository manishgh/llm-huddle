using System.Text.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Tests;

/// <summary>Messages between agents must arrive whether the recipient is idle, busy or has just answered.</summary>
public sealed class MessageDeliveryTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "huddle-delivery-" + Guid.NewGuid().ToString("N"))).FullName;
    private static string Id() => Guid.NewGuid().ToString("D");

    private sealed class ScriptedAdapter(string host, ModelFamily family) : INativeHostAdapter
    {
        public List<string> Instructions { get; } = [];
        public Func<int, string> Turn { get; set; } = _ => "Done.";
        private readonly string _session = Id();
        public NativeHostInfo Info => new(host, host, true, true, true, "Fixture", true);
        public ModelFamily Family => family;
        public bool VerifyExisting(string nativeId, string workspace) => true;
        public Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope, NativeDestination destination, string instruction, CancellationToken ct)
        {
            int turn;
            lock (Instructions) { Instructions.Add(instruction); turn = Instructions.Count; }
            return Task.Run(() => new NativeDispatchResult(true, _session, "Completed turn", Turn(turn)), ct);
        }
    }

    private sealed record Room(PlanningHuddleStore Plans, PlanningHuddle Huddle, NativeDestinationStore Destinations,
        NativeDestinationService Service, ScriptedAdapter Codex, ScriptedAdapter Claude)
    {
        public async Task Settle() { for (var i = 0; i < 24; i++) await Service.RunOnce(CancellationToken.None); }
    }

    private async Task<Room> ApprovedRoom(bool withClaude = true)
    {
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var destinations = new NativeDestinationStore(Path.Combine(_root, "destinations.db"));
        var bus = TestAgents.Create();
        var now = DateTimeOffset.UtcNow;
        await bus.UpsertAgentAsync(new("astra", "Astra", ModelFamily.CodexGpt, "fixture", BillingMode.SubscriptionCli, _root, now, now));
        await bus.UpsertAgentAsync(new("opus", "Opus", ModelFamily.Claude, "fixture", BillingMode.SubscriptionCli, _root, now, now));
        ScriptedAdapter codex = new("codex", ModelFamily.CodexGpt), claude = new("claude", ModelFamily.Claude);
        var service = new NativeDestinationService(destinations, plans, bus, new WorkspaceConfig { ResolvedWorkspaceRoot = _root }, [codex, claude]);
        var h = plans.Create("project", "Ship it", ["astra", "opus"], Id());
        h = plans.ProposeRole("astra", h.HuddleId, h.Revision, "API", "Build the API", Id());
        h = plans.ProposeRole("opus", h.HuddleId, h.Revision, "Review", "Review the API", Id());
        h = plans.Accept("astra", h.HuddleId, h.Revision, Id());
        await service.SelectAsync("project", h.HuddleId, "astra", "codex", "new", null, _root, Id(), CancellationToken.None);
        if (withClaude) await service.SelectAsync("project", h.HuddleId, "opus", "claude", "new", null, _root, Id(), CancellationToken.None);
        h = plans.Approve("project", h.HuddleId, h.Revision, Id());
        return new(plans, h, destinations, service, codex, claude);
    }

    [Fact]
    public async Task MessageThatArrivesDuringATurnIsDeliveredAfterThatTurn()
    {
        var room = await ApprovedRoom();
        var (plans, h) = (room.Plans, room.Huddle);
        long asked = 0;
        room.Claude.Turn = turn =>
        {
            if (turn != 1) return "Handled.";
            // A peer writes while this agent works, then the agent posts progress without having seen it.
            asked = plans.DiscussApproved("astra", h.HuddleId, h.Revision, "@opus please check the 409 response", Id()).LastEventSequence;
            plans.DiscussApproved("opus", h.HuddleId, h.Revision, "Still reviewing the first endpoint.", Id());
            return "First endpoint reviewed.";
        };
        await room.Settle();
        Assert.Equal(2, room.Claude.Instructions.Count);
        Assert.Contains($"through sequence {asked}", room.Claude.Instructions[1]);
        Assert.Single(room.Codex.Instructions);
        Assert.Equal(asked, room.Destinations.List("project", h.HuddleId).Single(d => d.AgentId == "opus").DispatchedSequence);
    }

    [Fact]
    public async Task FinalAnswerThatNamesAPeerWakesThatPeerOnly()
    {
        var room = await ApprovedRoom();
        room.Codex.Turn = turn =>
        {
            if (turn != 1) return "Thanks.";
            // Both agents start together. Opus must have started, or its first turn already includes this answer.
            Assert.True(SpinWait.SpinUntil(() => { lock (room.Claude.Instructions) return room.Claude.Instructions.Count > 0; }, TimeSpan.FromSeconds(30)));
            return "API is ready. @opus please review it. Contact me@opus or @astra.";
        };
        await room.Settle();
        Assert.Equal(2, room.Claude.Instructions.Count);
        Assert.Single(room.Codex.Instructions);
        var reply = room.Plans.Get("project", room.Huddle.HuddleId)!.Events.First(e => e.Kind == "work.native_reply" && e.ActorId == "astra");
        using var data = JsonDocument.Parse(reply.DataJson!);
        Assert.Equal(["opus"], data.RootElement.GetProperty("mentions").EnumerateArray().Select(m => m.GetString()!));
    }

    [Fact]
    public async Task AnAgentThatStartsAfterAPeerAnsweredGetsThatAnswerInItsFirstTurn()
    {
        var room = await ApprovedRoom(withClaude: false);
        room.Codex.Turn = _ => "API is ready. @opus please review it.";
        await room.Settle();
        await room.Service.SelectAsync("project", room.Huddle.HuddleId, "opus", "claude", "new", null, _root, Id(), CancellationToken.None);
        await room.Settle();
        Assert.Single(room.Claude.Instructions);
        var reply = room.Plans.Get("project", room.Huddle.HuddleId)!.Events.First(e => e.Kind == "work.native_reply" && e.ActorId == "astra");
        Assert.True(room.Destinations.List("project", room.Huddle.HuddleId).Single(d => d.AgentId == "opus").DispatchedSequence >= reply.Sequence);
    }

    [Fact]
    public async Task AgentsThatKeepAnsweringEachOtherPauseUntilTheOwnerSpeaks()
    {
        var room = await ApprovedRoom();
        room.Codex.Turn = _ => "@opus your turn";
        room.Claude.Turn = _ => "@astra your turn";
        await room.Settle();
        var paused = 1 + PlanningHuddleStore.AutomaticTurnLimit;
        Assert.Equal(paused, room.Codex.Instructions.Count);
        Assert.Equal(paused, room.Claude.Instructions.Count);
        // Both agents run at the same time. A last turn that starts after the peer's final reply already includes it,
        // so a message can be left waiting for one agent or for both.
        var waiting = room.Service.List("project", room.Huddle.HuddleId)
            .Where(d => d.Detail.Contains("Paused after", StringComparison.Ordinal)).Select(d => d.AgentId).ToHashSet();
        Assert.NotEmpty(waiting);

        // Any owner message releases the waiting message, so nothing is lost.
        room.Codex.Turn = room.Claude.Turn = _ => "Finished.";
        room.Plans.OwnerMessage("project", room.Huddle.HuddleId, "Looks good, wrap up.", Id());
        await room.Settle();
        Assert.Equal(paused + (waiting.Contains("astra") ? 1 : 0), room.Codex.Instructions.Count);
        Assert.Equal(paused + (waiting.Contains("opus") ? 1 : 0), room.Claude.Instructions.Count);
        Assert.DoesNotContain(room.Service.List("project", room.Huddle.HuddleId), d => d.Detail.Contains("Paused after", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OwnerMessagesAreNotLimitedAndAnsweredHandoffsAreNotRepeated()
    {
        var room = await ApprovedRoom();
        await room.Settle();
        for (var i = 0; i < 18; i++)
        {
            room.Plans.OwnerMessage("project", room.Huddle.HuddleId, $"@astra question {i}", Id());
            await room.Service.RunOnce(CancellationToken.None);
        }
        Assert.Equal(19, room.Codex.Instructions.Count);

        room.Plans.OwnerMessage("project", room.Huddle.HuddleId, "@opus one more thing", Id());
        var question = room.Plans.Get("project", room.Huddle.HuddleId)!.Events[^1];
        room.Plans.RespondToHandoff("opus", room.Huddle.HuddleId, room.Huddle.Revision, question.EventId, "answered", Id(), "Already done.");
        await room.Settle();
        Assert.Single(room.Claude.Instructions);
    }

    [Theory]
    [InlineData("@opus check this", true)]
    [InlineData("(@opus) check this", true)]
    [InlineData("mail opus at team@opus", false)]
    [InlineData("install @opus/sdk", false)]
    public void MentionsIgnoreEmailAddressesAndPackageNames(string message, bool expected)
    {
        var plans = new PlanningHuddleStore(Path.Combine(_root, "mentions.db"));
        var h = plans.Create("project", "Goal", ["astra", "opus"], Id());
        Assert.Equal(expected, PlanningHuddleStore.ExtractMentions(h, message).Contains("opus"));
    }

    [Fact]
    public void StreamedAndLongAnswersKeepTheirEnding()
    {
        var id = Id();
        var gemini = new NativeCliReplyCapture("gemini", id);
        void Message(string text) => gemini.Observe(JsonSerializer.Serialize(new { type = "message", role = "assistant", content = text, delta = true }));
        gemini.Observe(JsonSerializer.Serialize(new { type = "init", session_id = id }));
        Message("Looking at the files.");
        gemini.Observe("{\"type\":\"tool_use\"}");
        Message("The API is "); Message("ready.");
        gemini.Observe("{\"type\":\"result\",\"status\":\"success\"}");
        Assert.Equal("The API is ready.", gemini.Complete(0).Reply);

        var codex = new NativeCliReplyCapture("codex", id);
        codex.Observe(JsonSerializer.Serialize(new { type = "thread.started", thread_id = id }));
        codex.Observe(JsonSerializer.Serialize(new { type = "item.completed", item = new { type = "agent_message", text = new string('x', 9000) + " @opus please review" } }));
        codex.Observe("{\"type\":\"turn.completed\"}");
        var reply = codex.Complete(0);
        Assert.True(reply.ReplyTruncated);
        Assert.True(reply.Reply!.Length <= NativeCliReplyCapture.ReplyLimit);
        Assert.EndsWith("@opus please review", reply.Reply);
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    [Fact]
    public async Task AnAgentThatMayEditStartsInItsOwnWorktreeAndKeepsItsCommitsOnRetry()
    {
        void Git(string folder, params string[] arguments)
        {
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = folder, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var argument in new[] { "-c", "safe.directory=*", "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false" }.Concat(arguments)) start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start)!;
            process.StandardOutput.ReadToEnd(); var error = process.StandardError.ReadToEnd(); process.WaitForExit();
            Assert.True(process.ExitCode == 0, error);
        }
        var repository = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(repository, "app")).FullName;
        File.WriteAllText(Path.Combine(project, "a.txt"), "a");
        Git(repository, "init", "-q"); Git(repository, "add", "."); Git(repository, "commit", "-qm", "first");

        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var destinations = new NativeDestinationStore(Path.Combine(_root, "destinations.db"));
        var bus = TestAgents.Create();
        var now = DateTimeOffset.UtcNow;
        await bus.UpsertAgentAsync(new("astra", "Astra", ModelFamily.CodexGpt, "fixture", BillingMode.SubscriptionCli, _root, now, now));
        await bus.UpsertAgentAsync(new("opus", "Opus", ModelFamily.Claude, "fixture", BillingMode.SubscriptionCli, _root, now, now));
        ScriptedAdapter codex = new("codex", ModelFamily.CodexGpt), claude = new("claude", ModelFamily.Claude);
        var service = new NativeDestinationService(destinations, plans, bus, new WorkspaceConfig { ResolvedWorkspaceRoot = _root }, [codex, claude]);
        var h = plans.Create("project", "Ship it", ["astra", "opus"], Id(), workspaceMode: "worktree",
            pathLeases: new Dictionary<string, string[]> { ["opus"] = ["app/**"] });
        h = plans.ProposeRole("astra", h.HuddleId, h.Revision, "API", "Review", Id());
        h = plans.ProposeRole("opus", h.HuddleId, h.Revision, "Build", "Build", Id());
        h = plans.Accept("astra", h.HuddleId, h.Revision, Id());
        await service.SelectAsync("project", h.HuddleId, "astra", "codex", "new", null, project, Id(), CancellationToken.None);
        await service.SelectAsync("project", h.HuddleId, "opus", "claude", "new", null, project, Id(), CancellationToken.None, allowWorkspaceEdits: true);
        h = plans.Approve("project", h.HuddleId, h.Revision, Id());
        await service.RunOnce(CancellationToken.None);

        var worktree = GitWorktrees.PathFor(project, h.HuddleId, "opus");
        var opus = destinations.List("project", h.HuddleId).Single(d => d.AgentId == "opus");
        Assert.Equal(Path.Combine(worktree, "app"), opus.SessionFolder);
        Assert.True(File.Exists(Path.Combine(opus.SessionFolder, "a.txt")));
        Assert.Contains("Make every change there", Assert.Single(claude.Instructions));
        Assert.Contains("opus: app/**", claude.Instructions[0]);
        // A read-only agent needs no worktree of its own.
        Assert.Contains("read-only", Assert.Single(codex.Instructions));
        Assert.Equal(project, destinations.List("project", h.HuddleId).Single(d => d.AgentId == "astra").SessionFolder);

        // If the folder is lost, the branch and its commits are used again.
        File.WriteAllText(Path.Combine(worktree, "app", "b.txt"), "b");
        Git(worktree, "add", "."); Git(worktree, "commit", "-qm", "work");
        Git(repository, "worktree", "remove", "--force", worktree);
        Assert.True((await GitWorktrees.ProvisionAsync(project, h.HuddleId, "opus", CancellationToken.None)).Ready);
        Assert.True(File.Exists(Path.Combine(worktree, "app", "b.txt")));
    }
}
