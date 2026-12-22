using System.Net.Http.Json;
using System.Text.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Tests;

/// <summary>In a chat thread the owner writes and only the addressed agents answer, straight away and read-only.</summary>
public sealed class ChatThreadTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "huddle-chat-" + Guid.NewGuid().ToString("N"))).FullName;
    private static string Id() => Guid.NewGuid().ToString("D");
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private sealed record Turn(NativeDispatchScope Scope, NativeDestination Destination, string Prompt);
    private sealed class Agent(string host, ModelFamily family) : INativeHostAdapter
    {
        public List<Turn> Turns { get; } = [];
        public Func<int, string?> Answer { get; set; } = n => "Answer " + n;
        public NativeHostInfo Info => new(host, host, true, true, true, "Fixture", true);
        public ModelFamily Family => family;
        public bool VerifyExisting(string nativeId, string workspace) => true;
        public Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope, NativeDestination destination, string instruction, CancellationToken ct)
        {
            int n;
            lock (Turns) { Turns.Add(new(scope, destination, instruction)); n = Turns.Count; }
            var answer = Answer(n);
            return Task.FromResult(answer is null ? new NativeDispatchResult(false, null, "Failed") : new NativeDispatchResult(true, destination.NativeId ?? Id(), "Done", answer));
        }
    }

    private readonly Agent _codex = new("codex", ModelFamily.CodexGpt), _claude = new("claude", ModelFamily.Claude);
    private async Task<(PlanningHuddleStore Plans, NativeDestinationStore Destinations, NativeDestinationService Service)> Room()
    {
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var destinations = new NativeDestinationStore(Path.Combine(_root, "destinations.db"));
        destinations.SetProjectWorkingFolder("project", _root);
        var agents = TestAgents.Create();
        var now = DateTimeOffset.UtcNow;
        await agents.UpsertAgentAsync(new("astra", "Astra", ModelFamily.CodexGpt, "fixture", BillingMode.SubscriptionCli, _root, now, now));
        await agents.UpsertAgentAsync(new("opus", "Opus", ModelFamily.Claude, "fixture", BillingMode.SubscriptionCli, _root, now, now));
        return (plans, destinations, new(destinations, plans, agents, new WorkspaceConfig { ResolvedWorkspaceRoot = _root }, [_codex, _claude]));
    }
    private static async Task Settle(NativeDestinationService service) { for (var i = 0; i < 20; i++) await service.RunOnce(CancellationToken.None); }

    [Fact]
    public async Task EveryoneAnswersUnlessTheOwnerNamesAnAgent()
    {
        var (plans, destinations, service) = await Room();
        var chat = plans.EnsureDefaultThread("project", ["opus", "astra"]);
        Assert.Equal(chat.HuddleId, plans.EnsureDefaultThread("project", ["opus"]).HuddleId);
        Assert.True(chat is { IsDefault: true, Title: "General", State: PlanningHuddleState.Open, WorkAuthorized: false });
        await Settle(service);
        Assert.Empty(_codex.Turns);

        plans.OwnerMessage("project", chat.HuddleId, "What does this project do?", Id());
        await Settle(service);
        Assert.Single(_codex.Turns); Assert.Single(_claude.Turns);
        Assert.Contains("What does this project do?", _claude.Turns[0].Prompt);
        Assert.Contains("Do not change files", _claude.Turns[0].Prompt);
        Assert.True(_claude.Turns[0].Scope.Chat);
        Assert.False(_claude.Turns[0].Destination.AllowWorkspaceEdits);

        plans.OwnerMessage("project", chat.HuddleId, "@opus and in one line?", Id());
        plans.OwnerMessage("project", chat.HuddleId, "Shorter please", Id(), ["opus"]);
        await Settle(service);
        Assert.Single(_codex.Turns);
        Assert.Equal(2, _claude.Turns.Count);
        // One turn covers both messages, in the same session, without repeating the rules or what it already read.
        Assert.Contains("and in one line?", _claude.Turns[1].Prompt);
        Assert.Contains("Shorter please", _claude.Turns[1].Prompt);
        Assert.Contains("Answer 1", _claude.Turns[1].Prompt);
        Assert.DoesNotContain("What does this project do?", _claude.Turns[1].Prompt);
        Assert.DoesNotContain("Do not change files", _claude.Turns[1].Prompt);
        Assert.NotNull(_claude.Turns[1].Destination.NativeId);
        var replies = plans.Get("project", chat.HuddleId)!.Events.Where(e => e.Kind == "work.native_reply").ToArray();
        Assert.Equal(["Answer 1", "Answer 1", "Answer 2"], replies.Select(e => e.Message));
        Assert.All(await service.ListAsync("project", chat.HuddleId, CancellationToken.None), d => Assert.Equal("completed", d.Status));
        Assert.Throws<InvalidOperationException>(() => plans.Approve("project", chat.HuddleId, 1, Id()));
    }

    [Fact]
    public async Task AgentsCanAskEachOtherButCannotTalkForever()
    {
        var (plans, _, service) = await Room();
        _codex.Answer = _ => "@opus your turn"; _claude.Answer = _ => "@astra your turn";
        var chat = plans.CreateChat("project", "Debate", ["astra", "opus"], Id());
        plans.OwnerMessage("project", chat.HuddleId, "@astra start", Id());
        await Settle(service);
        var turns = _codex.Turns.Count + _claude.Turns.Count;
        Assert.InRange(turns, 2 * PlanningHuddleStore.AutomaticTurnLimit, 2 * PlanningHuddleStore.AutomaticTurnLimit + 2);
        await Settle(service);
        Assert.Equal(turns, _codex.Turns.Count + _claude.Turns.Count);
        Assert.Contains(await service.ListAsync("project", chat.HuddleId, CancellationToken.None), d => d.Detail.StartsWith("Paused after", StringComparison.Ordinal));
        _codex.Answer = _claude.Answer = _ => "Agreed.";
        plans.OwnerMessage("project", chat.HuddleId, "Both: conclude", Id());
        await Settle(service);
        Assert.Equal(turns + 2, _codex.Turns.Count + _claude.Turns.Count);
    }

    [Fact]
    public async Task AFailedTurnIsReportedAndItsMessageIsSentAgainWithTheNextOne()
    {
        var (plans, destinations, service) = await Room();
        _claude.Answer = n => n == 1 ? null : "Here it is.";
        var chat = plans.CreateChat("project", "Retry", ["opus"], Id());
        plans.OwnerMessage("project", chat.HuddleId, "First question", Id());
        await Settle(service);
        Assert.Single(_claude.Turns);
        Assert.Equal("failed", destinations.History("project", chat.HuddleId).Single().Status);
        Assert.Equal("failed", Assert.Single(await service.ListAsync("project", chat.HuddleId, CancellationToken.None)).Status);
        plans.OwnerMessage("project", chat.HuddleId, "Please try again", Id());
        await Settle(service);
        Assert.Equal(2, _claude.Turns.Count);
        Assert.Contains("First question", _claude.Turns[1].Prompt);

        // A turn that was open when the node stopped does not block the thread.
        var target = plans.OwnerMessage("project", chat.HuddleId, "Interrupted", Id()).LastEventSequence;
        Assert.NotNull(destinations.ClaimChatTurn("project", chat.HuddleId, destinations.List("project", chat.HuddleId).Single(), 1, target));
        Assert.Null(destinations.ClaimChatTurn("project", chat.HuddleId, destinations.List("project", chat.HuddleId).Single(), 1, target));
        var (_, _, restarted) = await Room();
        await Settle(restarted);
        Assert.Contains("stopped before", destinations.History("project", chat.HuddleId)[0].Detail);
        plans.OwnerMessage("project", chat.HuddleId, "Hello?", Id());
        await Settle(restarted);
        Assert.Contains("Interrupted", _claude.Turns[^1].Prompt);

        // Closed threads and removed agents receive nothing.
        plans.Stop("project", chat.HuddleId, 1, Id());
        var before = _claude.Turns.Count;
        await Settle(restarted);
        Assert.Equal(before, _claude.Turns.Count);
    }

    [Fact]
    public async Task ParticipantsCanChangeAndANewAgentReadsTheEarlierConversation()
    {
        var (plans, _, service) = await Room();
        var chat = plans.CreateChat("project", "Grow", ["opus"], Id());
        plans.OwnerMessage("project", chat.HuddleId, "The code name is Heron", Id());
        await Settle(service);
        plans.SetChatParticipants("project", chat.HuddleId, ["opus", "astra"], Id());
        await Settle(service);
        Assert.Empty(_codex.Turns);
        plans.OwnerMessage("project", chat.HuddleId, "@astra what is the code name?", Id());
        await Settle(service);
        Assert.Contains("Heron", Assert.Single(_codex.Turns).Prompt);
        Assert.Throws<ArgumentException>(() => plans.SetChatParticipants("project", chat.HuddleId, [], Id()));
        var work = plans.Create("project", "Goal", ["astra", "opus"], Id());
        Assert.Throws<InvalidOperationException>(() => plans.SetChatParticipants("project", work.HuddleId, ["opus"], Id()));
    }

    [Fact]
    public async Task ChatTextGoesThroughStandardInputNotTheCommandLine()
    {
        var output = Path.Combine(_root, "invocation.json");
        var adapter = new InstalledCliNativeAdapter("codex", PtyManagedSessionManager.ResolveExecutable("dotnet"), _root,
            [typeof(FixtureAnchor).Assembly.Location, "--native-destination-fixture", output]);
        var text = "Großer Text “x” " + new string('y', 60_000);
        var result = await adapter.DispatchAsync(new("p", "h", "codex", 1, Chat: true), new("codex", "codex", "new", null, _root, "ready", ""), text, CancellationToken.None);
        Assert.True(result.Success);
        using var capture = JsonDocument.Parse(File.ReadAllText(output));
        Assert.Equal(["exec", "--sandbox", "read-only", "--skip-git-repo-check", .. InstalledCliNativeAdapter.UnusedInChat.SelectMany(f => new[] { "-c", $"features.{f}=false" }), "--json", "-"],
            capture.RootElement.GetProperty("arguments").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(text, capture.RootElement.GetProperty("prompt").GetString());
        var claude = new InstalledCliNativeAdapter("claude", "fixture", _root).Arguments(new("c", "claude", "new", null, _root, "ready", ""), "SECRET", new("p", "h", "c", 1, Chat: true));
        Assert.DoesNotContain("SECRET", claude);
        Assert.Contains("plan", claude);
    }

    [Fact]
    public void DuringPlanningAMessageToOneAgentWakesOnlyThatAgent()
    {
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var h = plans.Create("project", "Goal", ["astra", "opus"], Id());
        string? Wake(string agent) => AntigravityPlanningWake.WakeKey(agent, plans.Get("project", h.HuddleId)!);
        var (astra, opus) = (Wake("astra"), Wake("opus"));
        plans.OwnerMessage("project", h.HuddleId, "@opus which database?", Id());
        Assert.Equal(astra, Wake("astra"));
        Assert.NotEqual(opus, Wake("opus"));
        // The answer to a private question is not a reason for the other agent to respond either.
        plans.Discuss("opus", h.HuddleId, "SQLite.", Id());
        Assert.Equal(astra, Wake("astra"));
        plans.Discuss("opus", h.HuddleId, "@astra do you agree?", Id());
        Assert.NotEqual(astra, astra = Wake("astra"));
        plans.OwnerMessage("project", h.HuddleId, "Everyone, propose roles", Id());
        Assert.NotEqual(astra, Wake("astra"));
    }

    [Fact]
    public async Task OneStepPutsTheChosenAgentsIntoAProject()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "node")).FullName;
        await using var app = HuddleServer.BuildWebApplication(new WorkspaceConfig { ResolvedWorkspaceRoot = folder, Profiles = [] }, "http://127.0.0.1:0", 
            securityOptions: new("fixture-signing") { DashboardPassword = new(folder, credentialDirectory: Path.Combine(_root, "credentials")), AllowLocalDesktop = true });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var http = new HttpClient { BaseAddress = new(address) };
        http.DefaultRequestHeaders.Add("X-Huddle-Desktop", "1");
        http.DefaultRequestHeaders.Add("Origin", address);
        async Task<JsonElement> Send(HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, "/api/operator" + path) { Content = body is null ? null : JsonContent.Create(body) };
            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }
        var project = (await Send(HttpMethod.Post, "/projects", new { name = "Shared", requestId = Id() })).GetProperty("projectId").GetString();
        var setup = new { agents = new object[] { new { host = "claude" }, new { host = "codex" }, new { host = "cursor" } }, useWorktrees = true, requestId = Id() };
        var team = await Send(HttpMethod.Post, $"/projects/{project}/team", setup);
        Assert.Equal(folder, team.GetProperty("workspacePath").GetString());
        Assert.Contains("not a Git repository", team.GetProperty("warning").GetString());
        var agents = team.GetProperty("agents").EnumerateArray().ToDictionary(a => a.GetProperty("agentId").GetString()!, a => a.GetProperty("status").GetString());
        Assert.Equal(["claude", "codex", "cursor"], agents.Keys.Order());
        Assert.Equal("failed", agents["cursor"]);
        // Repeating the step changes nothing, whether or not the tools are installed on this computer.
        var again = await Send(HttpMethod.Post, $"/projects/{project}/team", setup);
        Assert.Equal(team.GetProperty("agents").ToString(), again.GetProperty("agents").ToString());

        var chat = await Send(HttpMethod.Post, $"/projects/{project}/chats", new { title = "Ideas", agentIds = new[] { "claude" }, requestId = Id() });
        Assert.Equal("chat", chat.GetProperty("kind").GetString());
        var changed = await Send(HttpMethod.Put, $"/projects/{project}/chats/{chat.GetProperty("huddleId").GetString()}/participants", new { agentIds = new[] { "claude", "codex" }, requestId = Id() });
        Assert.Equal(2, changed.GetProperty("participants").GetArrayLength());
        var threads = (await Send(HttpMethod.Get, "/studio")).GetProperty("threads").EnumerateArray().ToArray();
        Assert.All(threads, t => Assert.Equal("chat", t.GetProperty("kind").GetString()));
    }
}
