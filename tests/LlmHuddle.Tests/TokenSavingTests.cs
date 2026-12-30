using System.Net.Http.Json;
using System.Text.Json;
using LlmHuddle.Cli.McpTools;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;

namespace LlmHuddle.Tests;

/// <summary>What Huddle sends to agents stays small, and what each agent used is recorded.</summary>
public sealed class TokenSavingTests : IDisposable
{
    private const string Chat = "561b3716-d644-4d06-b4cc-a152f3a2968b";
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "huddle-tokens-" + Guid.NewGuid().ToString("N"))).FullName;
    private static string Id() => Guid.NewGuid().ToString("D");
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private string Workspace => Directory.CreateDirectory(Path.Combine(_root, "node")).FullName;

    private static TurnUsage? Captured(string host, params string[] lines)
    {
        var capture = new NativeCliReplyCapture(host, null);
        foreach (var line in lines) capture.Observe(line);
        return capture.Complete(0).Usage;
    }

    [Fact]
    public void EachToolsOwnTokenCountsAreRead()
    {
        Assert.Equal(new(900, 600, 0, 12), Captured("codex", """{"type":"turn.completed","usage":{"input_tokens":900,"cached_input_tokens":600,"output_tokens":12}}"""));
        Assert.Null(Captured("codex", """{"type":"turn.completed"}"""));
        Assert.Equal(new(500, 200, 0, 7), Captured("gemini", """{"type":"result","status":"success","stats":{"input_tokens":500,"cached":200,"output_tokens":7}}"""));
        // The first two lines are one model call, and the final total of a resumed Claude session can include earlier runs.
        const string call = """{"type":"assistant","message":{"id":"CALL","usage":{"input_tokens":5,"cache_read_input_tokens":100,"cache_creation_input_tokens":20,"output_tokens":1}}}""";
        const string total = """{"type":"result","subtype":"success","result":"Hi","usage":{"input_tokens":9999,"cache_read_input_tokens":9999,"output_tokens":40}}""";
        Assert.Equal(new(250, 200, 40, 40), Captured("claude", call, call, call.Replace("CALL", "NEXT"), total));
        Assert.Equal(new(19998, 9999, 0, 40), Captured("claude", total));
    }

    [Fact]
    public async Task ACodexTurnCountsOnlyItself()
    {
        var sessions = Directory.CreateDirectory(Path.Combine(_root, "sessions", "2026"));
        static string Total(int input, int cached, int output) => JsonSerializer.Serialize(new { type = "event_msg", payload = new { type = "token_count", info = new { total_token_usage = new { input_tokens = input, cached_input_tokens = cached, output_tokens = output } } } });
        var file = Path.Combine(sessions.FullName, $"rollout-2026-{Chat}.jsonl");
        // The total is far from the end, and later lines only mention its name.
        File.WriteAllLines(file, [Total(1, 1, 1), Total(700, 300, 4), JsonSerializer.Serialize(new { type = "response_item", payload = new { type = "message", text = "\"token_count\"" + new string('x', 400_000) } })]);
        Assert.Equal(new(700, 300, 0, 4), CodexSessionUsage.Total(Path.Combine(_root, "sessions"), Chat));
        Assert.Null(CodexSessionUsage.Total(Path.Combine(_root, "sessions"), Id()));

        var adapter = new InstalledCliNativeAdapter("codex", PtyManagedSessionManager.ResolveExecutable("dotnet"), Path.Combine(_root, "sessions"),
            [typeof(FixtureAnchor).Assembly.Location, "--native-destination-fixture", Path.Combine(_root, "call.json")]);
        async Task<TurnUsage?> Turn(string? nativeId) =>
            (await adapter.DispatchAsync(new("p", "h", "codex", 1, Chat: true), new("codex", "codex", "new", nativeId, _root, "ready", ""), "Hello", CancellationToken.None)).Usage;
        Assert.Equal(new(1000, 400, 0, 10), await Turn(null));
        Assert.Equal(new(300, 100, 0, 6), await Turn(Chat));
        File.Delete(file);
        Assert.Null(await Turn(Chat)); // Unknown is better than the total of the whole chat.
    }

    private sealed class Agent(string host, ModelFamily family) : INativeHostAdapter
    {
        public List<string> Prompts { get; } = [];
        public TaskCompletionSource<string> Reply { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public NativeHostInfo Info => new(host, host, true, true, true, "Fixture", true);
        public ModelFamily Family => family;
        public bool VerifyExisting(string nativeId, string workspace) => true;
        public async Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope, NativeDestination destination, string instruction, CancellationToken ct)
        {
            lock (Prompts) Prompts.Add(instruction);
            return new(true, destination.NativeId ?? Id(), "Done", await Reply.Task.WaitAsync(ct)) { Usage = new(100, 60, 0, 5) };
        }
    }

    [Fact]
    public async Task RequestsFromSeveralAgentsBecomeOneTurnAndUsageIsSummed()
    {
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var destinations = new NativeDestinationStore(Path.Combine(_root, "destinations.db"));
        destinations.SetProjectWorkingFolder("project", _root);
        var agents = TestAgents.Create();
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, family) in new[] { ("astra", ModelFamily.CodexGpt), ("opus", ModelFamily.Claude), ("gem", ModelFamily.Gemini) })
            await agents.UpsertAgentAsync(new(id, id, family, "fixture", BillingMode.SubscriptionCli, _root, now, now));
        Agent codex = new("codex", ModelFamily.CodexGpt), claude = new("claude", ModelFamily.Claude), gemini = new("gemini", ModelFamily.Gemini);
        var service = new NativeDestinationService(destinations, plans, agents, new WorkspaceConfig { ResolvedWorkspaceRoot = _root }, [codex, claude, gemini]);
        async Task Until(Func<bool> done)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!done()) { await service.RunOnce(CancellationToken.None, waitForCompletion: false); await Task.Delay(20, limit.Token); }
        }
        var chat = plans.CreateChat("project", "Ideas", ["astra", "opus", "gem"], Id());
        int Answers() => plans.Get("project", chat.HuddleId)!.Events.Count(e => e.Kind == "work.native_reply");
        plans.OwnerMessage("project", chat.HuddleId, "@astra @opus look at this", Id());
        await Until(() => codex.Prompts.Count == 1 && claude.Prompts.Count == 1);
        codex.Reply.SetResult("@gem check the first part");
        await Until(() => Answers() == 1);
        for (var i = 0; i < 5; i++) await service.RunOnce(CancellationToken.None, waitForCompletion: false);
        Assert.Empty(gemini.Prompts);
        claude.Reply.SetResult("@gem check the second part");
        gemini.Reply.SetResult("Both are fine.");
        await Until(() => Answers() == 3);
        await service.Drain();
        Assert.Contains("first part", Assert.Single(gemini.Prompts));
        Assert.Contains("second part", gemini.Prompts[0]);

        Assert.Equal([new("astra", 1, 1, 100, 60, 0, 5), new("gem", 1, 1, 100, 60, 0, 5), new AgentUsage("opus", 1, 1, 100, 60, 0, 5)], destinations.Usage("project", chat.HuddleId));
        Assert.Empty(destinations.Usage("project", "other"));
        Assert.Equal(3, destinations.Usage("project", null).Count);
    }

    [Fact]
    public void MessagesThatDoNotFitKeepTheirBeginning()
    {
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var chat = plans.CreateChat("project", "Ideas", ["astra"], Id());
        for (var i = 0; i < 30; i++) plans.OwnerMessage("project", chat.HuddleId, $"Topic {i:00} " + new string('z', 3000), Id());
        var turn = PlanningHuddleStore.NextChatTurn(plans.Get("project", chat.HuddleId)!, "astra", 0, 0)!;
        var prompt = NativeDestinationService.ChatPrompt(plans.Get("project", chat.HuddleId)!.Huddle, new("astra", "codex", "new", Id(), _root, "ready", ""), turn);
        Assert.InRange(prompt.Length, 15_000, 21_000);
        Assert.StartsWith("New messages (", prompt);
        Assert.Contains("older ones shortened", prompt);
        Assert.Contains("Topic 29 ", prompt);
        Assert.Contains("Topic 20 ", prompt);
        Assert.DoesNotContain("Topic 00 ", prompt);
    }

    [Fact]
    public void TheOwnersChatShowsOnlyWhatTheOwnerTyped()
    {
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var chat = plans.CreateChat("project", "Secret title", ["claude", "codex"], Id());
        plans.OwnerMessage("project", chat.HuddleId, "Just \"this\"", Id());
        NativeDestination To(string host) => new(host, host, "new", null, _root, "ready", "");
        ChatTurn Turn(string agent) => PlanningHuddleStore.NextChatTurn(plans.Get("project", chat.HuddleId)!, agent, 0, 0)!;
        Assert.Equal("Just \"this\"", NativeDestinationService.ChatPrompt(chat, To("claude"), Turn("claude"), rulesHidden: true));
        Assert.StartsWith("You are \"claude\"", NativeDestinationService.ChatPrompt(chat, To("claude"), Turn("claude")));

        // With more to read, every line names its sender, so another agent cannot pass for the owner.
        plans.OwnerMessage("project", chat.HuddleId, "And that", Id());
        var several = NativeDestinationService.ChatPrompt(chat, To("codex"), Turn("codex"), rulesHidden: true);
        Assert.StartsWith("New messages", several);
        Assert.DoesNotContain("HUDDLE_PLAN", several);

        var rules = NativeDestinationService.ChatRules(chat, To("codex"), null);
        Assert.Contains(ThreadPlans.Marker, rules); Assert.Contains(ThreadPlans.ApprovalMarker, rules); Assert.DoesNotContain("Secret", rules);
        var scope = new NativeDispatchScope("project", chat.HuddleId, "a", 1, Chat: true) { Rules = rules };
        IReadOnlyList<string> Arguments(string host) => new InstalledCliNativeAdapter(host, "fixture", _root).Arguments(To(host) with { NativeId = Id() }, null, scope);
        Assert.Contains(rules, Arguments("claude"));
        var codex = Assert.Single(Arguments("codex"), a => a.StartsWith("developer_instructions=", StringComparison.Ordinal));
        Assert.Equal(rules, JsonSerializer.Deserialize<string>(codex["developer_instructions=".Length..]));
    }

    [Fact]
    public void AReadRepeatsNothingTheAgentAlreadyHas()
    {
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var h = plans.Create("project", "Goal " + new string('g', 2000), ["astra", "opus"], Id(), leaderAgentId: "astra");
        var http = new DefaultHttpContext();
        http.Items[CollaborationActor.AgentItemKey] = "astra";
        var tools = new PlanningHuddleTools(plans, new CollaborationActor(new HttpContextAccessor { HttpContext = http }, new WorkspaceConfig { ResolvedWorkspaceRoot = _root }), new PlanningListenerPresence());
        JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;
        PlannedRole[] roles = [new("astra", "Lead", "Build it"), new("opus", "Reviewer", "Check it")];
        var receipt = tools.Draft(h.HuddleId, 1, roles, Id());
        Assert.DoesNotContain("ggg", receipt);
        Assert.Equal(2, Json(receipt).GetProperty("revision").GetInt32());
        for (var i = 0; i < 20; i++) plans.OwnerMessage("project", h.HuddleId, "Note " + i, Id());

        var first = Json(tools.Read(h.HuddleId));
        var events = first.GetProperty("conversation").GetProperty("events").EnumerateArray().ToArray();
        Assert.Equal(12, events.Length);
        Assert.Equal(10, first.GetProperty("olderEventsLeftOut").GetInt32());
        Assert.Equal(2, first.GetProperty("conversation").GetProperty("huddle").GetProperty("participants").GetArrayLength());
        Assert.False(first.TryGetProperty("summary", out _));
        plans.PutBlackboard("astra", h.HuddleId, "summary", "Summary", "We agreed on SQLite.", Id());
        Assert.Equal("We agreed on SQLite.", Json(tools.Read(h.HuddleId)).GetProperty("summary").GetString());

        var seen = first.GetProperty("lastEventSequence").GetInt64();
        plans.OwnerMessage("project", h.HuddleId, "Something new", Id());
        var next = tools.Read(h.HuddleId, seen);
        Assert.DoesNotContain("ggg", next);
        Assert.True(Json(next).GetProperty("conversation").GetProperty("huddle").GetProperty("planUnchanged").GetBoolean());
        Assert.Contains("Something new", next);
        // A changed plan is sent again, once and not a second time inside its event.
        seen = Json(next).GetProperty("lastEventSequence").GetInt64();
        plans.RequestChanges("project", h.HuddleId, 2, "Use Postgres", Id());
        var changed = tools.Read(h.HuddleId, seen);
        Assert.Equal(2, changed.Split("Goal ggg").Length);
        Assert.Contains("Use Postgres", changed);
        Assert.Equal(plans.Get("project", h.HuddleId)!.Events.Count, Json(tools.Read(h.HuddleId, 0)).GetProperty("conversation").GetProperty("events").GetArrayLength());
        Assert.True(Json(tools.Read(h.HuddleId, compact: false)).GetProperty("conversation").GetProperty("huddle").TryGetProperty("planningExpiresAtUtc", out _));
    }

    [Fact]
    public void OnlyTheLeaderDraftsAndNobodyElseIsAcceptedOrOverwritten()
    {
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var h = plans.Create("project", "Goal", ["astra", "opus", "gem"], Id(), leaderAgentId: "astra");
        PlannedRole Role(string id) => new(id, id + " drafted", "Work");
        Assert.Throws<InvalidOperationException>(() => plans.DraftPlan("opus", h.HuddleId, 1, [Role("astra"), Role("opus"), Role("gem")], Id()));
        Assert.Throws<ArgumentException>(() => plans.DraftPlan("astra", h.HuddleId, 1, [Role("astra"), Role("opus")], Id()));
        Assert.Throws<ArgumentException>(() => plans.DraftPlan("astra", h.HuddleId, 1, [Role("astra"), Role("opus"), Role("gem"), Role("other")], Id()));
        plans.ProposeRole("opus", h.HuddleId, 1, "Own choice", "Mine", Id());
        var request = Id();
        PlannedRole[] draft = [Role("astra"), Role("opus"), Role("gem")];
        h = plans.DraftPlan("astra", h.HuddleId, 2, draft, request);
        Assert.Equal(h.Revision, plans.DraftPlan("astra", h.HuddleId, 2, draft, request).Revision);
        Assert.Equal(["astra drafted", "Own choice", "gem drafted"], new[] { "astra", "opus", "gem" }.Select(id => h.Participants.Single(p => p.AgentId == id).Role));
        Assert.Equal("astra", Assert.Single(h.Participants, p => p.AcceptedRevision is not null).AgentId);
        Assert.False(h.AllAccepted);
        Assert.Throws<InvalidOperationException>(() => plans.Approve("project", h.HuddleId, h.Revision, Id()));
        plans.Accept("opus", h.HuddleId, h.Revision, Id());
        Assert.True(plans.Accept("gem", h.HuddleId, h.Revision, Id()).AllAccepted);
    }

    [Fact]
    public async Task ATurnListsOnlyTheToolsItCanUseAndTheOwnerCanReadUsage()
    {
        await using var app = HuddleServer.BuildWebApplication(new WorkspaceConfig { ResolvedWorkspaceRoot = Workspace, Profiles = [] }, "http://127.0.0.1:0",
            securityOptions: new("fixture-signing"));
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var credentials = app.Services.GetRequiredService<AgentLaunchCredentials>();
        async Task<string[]> Tools(string token, string query = "")
        {
            await using var client = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new(address + "/mcp" + query), AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token } }));
            return (await client.ListToolsAsync()).Select(t => t.Name).Order().ToArray();
        }
        string Token(AgentToolSet tools) => credentials.For("codex", "codex", AgentLaunchCredentials.Turn, tools)["LLM_HUDDLE_AGENT_TOKEN"];
        Assert.Equal(["huddle_blackboard_get", "huddle_plan_read"], await Tools(Token(AgentToolSet.Chat)));
        Assert.Equal(AgentToolPolicy.WorkTools.Order(), await Tools(Token(AgentToolSet.Work)));
        var own = CollaborationActor.IssueAgentToken("codex", "fixture-signing");
        var all = await Tools(own);
        Assert.Contains("huddle_collab_invite", all);
        var threads = await Tools(own, "?tools=threads");
        Assert.Contains("huddle_plan_draft", threads);
        Assert.DoesNotContain(threads, t => t.StartsWith("huddle_collab_") || t.StartsWith("huddle_chat_") || t == "huddle_plan_delivery");

        using var http = new HttpClient { BaseAddress = new(address) };
        http.DefaultRequestHeaders.Add("X-Huddle-Desktop", "1");
        http.DefaultRequestHeaders.Add("Origin", address);
        var created = await http.PostAsJsonAsync("/api/operator/projects", new { name = "Usage", requestId = Id() });
        var project = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("projectId").GetString()!;
        var chat = app.Services.GetRequiredService<PlanningHuddleStore>().CreateChat(project, "Ideas", ["codex"], Id());
        var store = app.Services.GetRequiredService<NativeDestinationStore>();
        var (generation, _) = store.ClaimChatTurn(project, chat.HuddleId, new("codex", "codex", "new", null, _root, "ready", ""), 1, 1)!.Value;
        store.CompleteFollowUp(project, chat.HuddleId, "codex", 1, 1, generation, "failed", "No answer", usage: new(40, 30, 0, 2));
        var usage = await http.GetFromJsonAsync<JsonElement>($"/api/operator/projects/{project}/huddles/{chat.HuddleId}/usage");
        var row = Assert.Single(usage.GetProperty("thread").EnumerateArray());
        Assert.Equal(40, row.GetProperty("inputTokens").GetInt64());
        Assert.Equal(30, row.GetProperty("cachedInputTokens").GetInt64());
        Assert.Equal(1, usage.GetProperty("project").GetArrayLength());
        await app.StopAsync();
    }
}
