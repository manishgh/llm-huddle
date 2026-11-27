using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using LlmHuddle.Cli.McpTools;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Services;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LlmHuddle.Tests;

public sealed class PlanningHuddleMcpTests
{
    [Fact]
    public async Task InfluenceListenerIsNotReadyInNewsAndScopedWaitIgnoresOtherProjectChanges()
    {
        await using var fixture=await Fixture.Open();await using var carbon=await fixture.Agent("carbon");
        var influence=await fixture.Create("carbon","claude");
        var news=await fixture.Create("carbon","claude");
        var first=await Call(carbon,"huddle_plan_wait",new {projectId=influence.ProjectId,timeoutSeconds=0});
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var waiting=Call(carbon,"huddle_plan_wait",new {projectId=influence.ProjectId,listenerMode="antigravity",afterCursor=first.GetProperty("nextCursor").GetString(),timeoutSeconds=30},stop.Token);
        await Until(()=>fixture.Listeners.IsListening("carbon",influence.ProjectId,influence.HuddleId),stop.Token);
        Assert.False(fixture.Listeners.IsListening("carbon",news.ProjectId,news.HuddleId));
        fixture.Planning.Discuss("claude",news.HuddleId,"News changed",Id());
        await Task.Delay(350,stop.Token);Assert.False(waiting.IsCompleted);
        stop.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>waiting);
        using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Until(()=>!fixture.Listeners.IsListening("carbon"),cleanup.Token);
        using var legacy=fixture.Listeners.Listen("carbon");
        Assert.False(fixture.Listeners.IsListening("carbon",news.ProjectId,news.HuddleId));
    }

    [Fact]
    public async Task AuthenticatedProjectMemberInvitesNativePeerAndSuggestsWithoutAssigningOrApproving()
    {
        await using var fixture=await Fixture.Open();
        var existing=await fixture.Create("claude","carbon");
        fixture.App.Services.GetRequiredService<ChatConnectionStore>().Register("carbon","Antigravity","Carbon",null);
        await using var claude=await fixture.Agent("claude");
        await using var carbon=await fixture.Agent("carbon");
        await using var outsider=await fixture.Agent("outsider");
        var args=new {projectId=existing.ProjectId,peerAgentId="carbon",goal="Design X together",requestId=Id()};
        await Rejected(outsider,"huddle_plan_invite",args);
        await Rejected(claude,"huddle_plan_invite",new {projectId=existing.ProjectId,peerAgentId="api-carbon",goal="Goal",requestId=Id()});
        await Rejected(claude,"huddle_plan_invite",new {projectId=existing.ProjectId,peerAgentId="unregistered",goal="Goal",requestId=Id()});
        var initial=await Call(carbon,"huddle_plan_wait",new {timeoutSeconds=0});
        var invited=await Call(claude,"huddle_plan_invite",args);
        var id=invited.GetProperty("huddle").GetProperty("huddleId").GetString()!;
        Assert.Equal(id,(await Call(claude,"huddle_plan_invite",args)).GetProperty("huddle").GetProperty("huddleId").GetString());
        await Rejected(claude,"huddle_plan_invite",args with {goal="Different terms"});
        var freshProject=await fixture.App.Services.GetRequiredService<ICollaborationService>().CreateProjectAsync(new(
            "Fresh project",CollaborationProjectKind.Research,"No huddle exists yet",Environment.UserName,Id(),"claude"));
        var fresh=await Call(claude,"huddle_plan_invite",new {projectId=freshProject.ProjectId,peerAgentId="carbon",goal="First plan",requestId=Id()});
        Assert.False(fresh.GetProperty("workAuthorized").GetBoolean());
        var wake=await Call(carbon,"huddle_plan_wait",new {afterCursor=initial.GetProperty("nextCursor").GetString(),timeoutSeconds=0});
        Assert.True(wake.GetProperty("changed").GetBoolean());
        Assert.Contains(wake.GetProperty("items").EnumerateArray(),e=>e.GetProperty("huddleId").GetString()==id);
        var suggestion=new {huddleId=id,expectedRevision=1,peerAgentId="carbon",role="Designer",contribution="Design X",requestId=Id()};
        var beforeSuggestion=AntigravityPlanningWake.WakeKey("carbon",fixture.Planning.Read("carbon",id));
        await Call(claude,"huddle_plan_suggest",suggestion);
        await Call(claude,"huddle_plan_suggest",suggestion);
        var history=fixture.Planning.Read("carbon",id);
        Assert.Single(history.Events,e=>e.Kind=="plan.role_suggested");
        Assert.NotEqual(beforeSuggestion,AntigravityPlanningWake.WakeKey("carbon",history));
        Assert.Equal(PlanningActorKind.Agent,history.Events[0].ActorKind);
        Assert.Equal("claude",history.Events[0].ActorId);
        Assert.All(history.Huddle.Participants,p=>{Assert.Null(p.Role);Assert.Null(p.AcceptedRevision);});
        Assert.False(history.Huddle.WorkAuthorized);
        await Rejected(outsider,"huddle_plan_suggest",suggestion);
        await Rejected(carbon,"huddle_plan_accept",new {huddleId=id,expectedRevision=1,requestId=Id()});
        var role=await Call(carbon,"huddle_plan_role",new {huddleId=id,expectedRevision=1,role="Designer",contribution="My design",requestId=Id()});
        await Rejected(claude,"huddle_plan_suggest",suggestion with {requestId=Id()});
        Assert.Equal(2,role.GetProperty("huddle").GetProperty("revision").GetInt32());
        fixture.Planning.Stop(existing.ProjectId,id,2,Id());
        await Rejected(claude,"huddle_plan_suggest",new {huddleId=id,expectedRevision=2,peerAgentId="carbon",role="Designer",contribution="Design X",requestId=Id()});
    }

    [Fact]
    public async Task SelectedAgentsDiscussAcceptAndReportProgressWithoutReadingExactChatHistory()
    {
        await using var fixture = await Fixture.Open();
        await using var alpha = await fixture.Agent("alpha");
        await using var beta = await fixture.Agent("beta");
        await using var outsider = await fixture.Agent("outsider");
        var huddle = await fixture.Create("alpha", "beta");
        var chatStore = fixture.App.Services.GetRequiredService<ChatConnectionStore>();
        var left = chatStore.Register("alpha", "Test", "private alpha", null);
        var right = chatStore.Register("beta", "Test", "private beta", null);
        var exactConnection = chatStore.Allow("separate-exact-chat-project", left.ChatId, right.ChatId, "Author", "Reviewer", "Private exact chat assignment");
        chatStore.Send("alpha", left.ChatId, left.Secret, exactConnection.ConnectionId, "PRIVATE_EXACT_CHAT_TRANSCRIPT");

        var names = (await alpha.ListToolsAsync()).Select(t => t.Name).ToArray();
        Assert.Contains("huddle_plan_wait", names);
        Assert.Contains("huddle_plan_accept", names);
        Assert.DoesNotContain("huddle_plan_approve", names);
        Assert.Empty((await Call(outsider, "huddle_plan_inbox", new { })).GetProperty("items").EnumerateArray());
        await Rejected(outsider, "huddle_plan_read", new { huddleId = huddle.HuddleId, agentId = "alpha" });
        await Rejected(outsider, "huddle_plan_discuss", new { huddleId = huddle.HuddleId, message = "forged", requestId = Id(), agentId = "alpha" });
        await Rejected(alpha, "huddle_plan_approve", new { huddleId = huddle.HuddleId, expectedRevision = huddle.Revision, requestId = Id() });

        var discussion = await Call(alpha, "huddle_plan_discuss", new { huddleId = huddle.HuddleId, message = "Let's compare the approaches", requestId = Id() });
        Assert.False(discussion.GetProperty("workAuthorized").GetBoolean());
        var firstRole = await Call(alpha, "huddle_plan_role", new { huddleId = huddle.HuddleId, expectedRevision = huddle.Revision,
            role = "Implementer", contribution = "Build the selected design", requestId = Id() });
        var revision = firstRole.GetProperty("huddle").GetProperty("revision").GetInt32();
        var secondRole = await Call(beta, "huddle_plan_role", new { huddleId = huddle.HuddleId, expectedRevision = revision,
            role = "Reviewer", contribution = "Test the edge cases", requestId = Id() });
        revision = secondRole.GetProperty("huddle").GetProperty("revision").GetInt32();
        await Rejected(alpha, "huddle_plan_accept", new { huddleId = huddle.HuddleId, expectedRevision = revision - 1, requestId = Id() });
        var accepted = await Call(alpha, "huddle_plan_accept", new { huddleId = huddle.HuddleId, expectedRevision = revision, requestId = Id() });
        Assert.False(accepted.GetProperty("workAuthorized").GetBoolean());
        Assert.Equal(PlanningHuddleState.Planning, fixture.Planning.Read("alpha", huddle.HuddleId).Huddle.State);
        fixture.Planning.Approve(huddle.ProjectId, huddle.HuddleId, revision, Id());
        await Rejected(beta,"huddle_plan_discuss",new {huddleId=huddle.HuddleId,message="Wrong revision",requestId=Id(),approvedRevision=revision-1});
        await Rejected(beta,"huddle_plan_discuss",new {huddleId=huddle.HuddleId,message="Mixed guards",requestId=Id(),approvedRevision=revision,expectedRevision=revision});
        var exactProgress=new {huddleId=huddle.HuddleId,message="Exact approved progress",requestId=Id(),approvedRevision=revision};
        await Call(beta,"huddle_plan_discuss",exactProgress);
        await Call(beta,"huddle_plan_discuss",exactProgress);
        Assert.Single(fixture.Planning.Read("beta",huddle.HuddleId).Events,e=>e.Message=="Exact approved progress");
        var progress = await Call(beta, "huddle_plan_discuss", new { huddleId = huddle.HuddleId, message = "Edge cases checked", requestId = Id() });
        Assert.True(progress.GetProperty("workAuthorized").GetBoolean());
        var history = await Call(alpha, "huddle_plan_read", new { huddleId = huddle.HuddleId });
        Assert.Contains("Let's compare", history.GetRawText().Replace("\\u0027", "'", StringComparison.Ordinal));
        Assert.Contains("Edge cases checked", history.GetRawText());
        Assert.DoesNotContain("PRIVATE_EXACT_CHAT_TRANSCRIPT", history.GetRawText());
        Assert.Contains(history.GetProperty("conversation").GetProperty("events").EnumerateArray(), e => e.GetProperty("kind").GetString() == "work.progress");
        fixture.Planning.Stop(huddle.ProjectId, huddle.HuddleId, revision, Id());
        await Rejected(beta,"huddle_plan_discuss",exactProgress with {requestId=Id()});
        await Rejected(alpha, "huddle_plan_discuss", new { huddleId = huddle.HuddleId, message = "stopped", requestId = Id() });
        Assert.False(fixture.Planning.Read("alpha", huddle.HuddleId).Huddle.WorkAuthorized);
    }

    [Fact]
    public async Task PlanningAndLegacyWaitsWakeForInvitationsWithoutWritingRelayMessages()
    {
        await using var fixture = await Fixture.Open();
        await using var alpha = await fixture.Agent("alpha");
        var initial = await Call(alpha, "huddle_plan_wait", new { timeoutSeconds = 0 });
        var cursor = initial.GetProperty("nextCursor").GetString();
        Assert.False(fixture.Listeners.IsListening("alpha"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = Call(alpha, "huddle_plan_wait", new { afterCursor = cursor, timeoutSeconds = 30 }, deadline.Token);
        await Until(() => fixture.Listeners.IsListening("alpha"), deadline.Token);
        var invited = await fixture.Create("alpha", "beta");
        var discovered = await pending.WaitAsync(deadline.Token);
        Assert.True(discovered.GetProperty("changed").GetBoolean());
        Assert.Equal(invited.HuddleId, Assert.Single(discovered.GetProperty("items").EnumerateArray()).GetProperty("huddleId").GetString());
        Assert.False(fixture.Listeners.IsListening("alpha"));
        var unchanged = await Call(alpha, "huddle_plan_wait", new { afterCursor = discovered.GetProperty("nextCursor").GetString(), timeoutSeconds = 0 });
        Assert.False(unchanged.GetProperty("changed").GetBoolean());
        Assert.Empty(unchanged.GetProperty("items").EnumerateArray());

        var relay = fixture.App.Services.GetRequiredService<IRelayStore>();
        var sequence = await relay.GetLatestSequenceAsync();
        var legacy = Call(alpha, "huddle_wait", new { agentId = "alpha", afterSeqId = sequence, timeoutSeconds = 30 }, deadline.Token);
        await Until(() => fixture.Listeners.IsListening("alpha"), deadline.Token);
        await fixture.Create("alpha", "gamma");
        var legacyResult = await legacy.WaitAsync(deadline.Token);
        Assert.Equal(0, legacyResult.GetProperty("count").GetInt32());
        Assert.Empty(legacyResult.GetProperty("messages").EnumerateArray());
        Assert.Equal(sequence, legacyResult.GetProperty("nextAfterSeqId").GetInt64());
        Assert.Equal(2, legacyResult.GetProperty("planningInvitations").GetArrayLength());
        Assert.False(fixture.Listeners.IsListening("alpha"));
        Assert.Empty(await relay.QueryMessagesAsync());

        var tools = new RelayMcpTools(fixture.App.Services.GetRequiredService<RelayCoordinatorService>(), fixture.Planning, null, fixture.Listeners);
        var timer = Stopwatch.StartNew();
        var filtered = tools.WaitForMessagesAsync("alpha", threadId: "an-exact-thread-filter", timeoutSeconds: 1, ct: deadline.Token);
        await fixture.Create("alpha", "delta");
        using var filteredResult = JsonDocument.Parse(await filtered);
        Assert.True(timer.Elapsed >= TimeSpan.FromMilliseconds(800));
        Assert.False(filteredResult.RootElement.TryGetProperty("planningInvitations", out _));
        Assert.False(fixture.Listeners.IsListening("alpha"));
    }

    [Fact]
    public async Task PlanningWaitCancellationReleasesPresenceAndDoesNotLeakOtherInboxChanges()
    {
        await using var fixture = await Fixture.Open();
        await using var alpha = await fixture.Agent("alpha");
        var first = await Call(alpha, "huddle_plan_wait", new { timeoutSeconds = 0 });
        var cursor = first.GetProperty("nextCursor").GetString();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var waiting = Call(alpha, "huddle_plan_wait", new { afterCursor = cursor, timeoutSeconds = int.MaxValue }, stop.Token);
        await Until(() => fixture.Listeners.IsListening("alpha"), stop.Token);
        await fixture.Create("outsider", "beta");
        await Task.Delay(350, stop.Token);
        Assert.False(waiting.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Until(() => !fixture.Listeners.IsListening("alpha"), cleanup.Token);
        var stillEmpty = await Call(alpha, "huddle_plan_wait", new { afterCursor = cursor, timeoutSeconds = 0 });
        Assert.False(stillEmpty.GetProperty("changed").GetBoolean());
        Assert.Empty(stillEmpty.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task ReservedApiIdentityCannotImpersonateManagedPlanningParticipants()
    {
        await using var fixture = await Fixture.Open();
        await using var managedIdentity = await fixture.Agent("api-openai");
        var huddle = await fixture.Create("api-openai", "alpha");
        await Rejected(managedIdentity, "huddle_plan_inbox", new { });
        await Rejected(managedIdentity, "huddle_plan_wait", new { timeoutSeconds = 0 });
        await Rejected(managedIdentity, "huddle_plan_read", new { huddleId = huddle.HuddleId });
        await Rejected(managedIdentity, "huddle_plan_discuss", new { huddleId = huddle.HuddleId, message = "forged API progress", requestId = Id() });
        await Rejected(managedIdentity, "huddle_plan_role", new { huddleId = huddle.HuddleId, expectedRevision = 1, role = "forged", contribution = "forged", requestId = Id() });
        await Rejected(managedIdentity, "huddle_plan_accept", new { huddleId = huddle.HuddleId, expectedRevision = 1, requestId = Id() });
        var legacy = await Call(managedIdentity, "huddle_wait", new { agentId = "api-openai", timeoutSeconds = 0 });
        Assert.False(legacy.TryGetProperty("planningInvitations", out _));
        Assert.False(fixture.Listeners.IsListening("api-openai"));
    }

    [Fact]
    public async Task UnchangedPlanningCursorDoesNotMaskLegacyOrPlanningTimeout()
    {
        await using var fixture = await Fixture.Open();
        await using var alpha = await fixture.Agent("alpha");
        await fixture.Create("alpha", "beta");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var initial = await Call(alpha, "huddle_plan_wait", new { timeoutSeconds = 0 }, deadline.Token);
        var timer = Stopwatch.StartNew();
        var legacy = await Call(alpha, "huddle_wait", new { agentId = "alpha", timeoutSeconds = 1 }, deadline.Token);
        Assert.True(timer.Elapsed >= TimeSpan.FromMilliseconds(800));
        Assert.Empty(legacy.GetProperty("messages").EnumerateArray());
        Assert.Single(legacy.GetProperty("planningInvitations").EnumerateArray());
        Assert.False(fixture.Listeners.IsListening("alpha"));
        timer.Restart();
        var planning = await Call(alpha, "huddle_plan_wait", new { afterCursor = initial.GetProperty("nextCursor").GetString(), timeoutSeconds = 1 }, deadline.Token);
        Assert.True(timer.Elapsed >= TimeSpan.FromMilliseconds(800));
        Assert.False(planning.GetProperty("changed").GetBoolean());
        Assert.Empty(planning.GetProperty("items").EnumerateArray());
        Assert.False(fixture.Listeners.IsListening("alpha"));
    }

    [Fact]
    public void MultipleWaitersForOneAgentDoNotClearEachOthersAvailability()
    {
        var presence = new PlanningListenerPresence();
        var first = presence.Listen("alpha");
        using var second = presence.Listen("ALPHA");
        Assert.True(presence.IsListening("alpha"));
        Assert.False(presence.IsListening("beta"));
        first.Dispose();
        first.Dispose();
        Assert.True(presence.IsListening("alpha"));
        second.Dispose();
        Assert.False(presence.IsListening("alpha"));
    }

    [Fact]
    public async Task PlanOnlyWakeCannotSkipRelayMessageArrivingAfterItsEmptySnapshot()
    {
        await using var fixture = await Fixture.Open();
        var inner = fixture.App.Services.GetRequiredService<IRelayStore>();
        var wrapped = DispatchProxy.Create<IRelayStore, DeliveryRaceStore>();
        var race = (DeliveryRaceStore)(object)wrapped;
        race.Inner = inner;
        race.ShouldInject = () => fixture.Planning.Inbox("alpha").Count > 0;
        race.Inject = async () =>
        {
            await inner.AppendMessageAsync(new RelayMessage(Id(), 0, "parallel-thread", null, null, "sender-fixture", ModelFamily.Custom,
                "alpha", MessageIntent.Chat, DebateMove.None, "arrived after empty read", "concurrent delivery", [], DateTimeOffset.UtcNow));
        };
        var coordinator = new RelayCoordinatorService(wrapped, fixture.App.Services.GetRequiredService<IRelayEventNotifier>(), [],
            fixture.App.Services.GetRequiredService<IPreflightRunner>(), fixture.App.Services.GetRequiredService<IWorktreeManager>(),
            new RelayWorkspaceConfig { Profiles = [] });
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        http.HttpContext.Items[CollaborationActor.AgentItemKey] = "alpha";
        var actor = new CollaborationActor(http, new(), requireHttpAgent: true);
        var tools = new RelayMcpTools(coordinator, fixture.Planning, actor, fixture.Listeners);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var waiting = tools.WaitForMessagesAsync("alpha", afterSeqId: 0, timeoutSeconds: 30, ct: deadline.Token);
        await Until(() => fixture.Listeners.IsListening("alpha"), deadline.Token);
        await fixture.Create("alpha", "beta");
        using var notification = JsonDocument.Parse(await waiting);
        Assert.True(race.Injected);
        Assert.Equal(0, notification.RootElement.GetProperty("count").GetInt32());
        Assert.Equal(0, notification.RootElement.GetProperty("nextAfterSeqId").GetInt64());
        Assert.Equal(1, await inner.GetLatestSequenceAsync());
        using var next = JsonDocument.Parse(await tools.WaitForMessagesAsync("alpha", afterSeqId: 0, timeoutSeconds: 0));
        Assert.Equal("arrived after empty read", Assert.Single(next.RootElement.GetProperty("messages").EnumerateArray()).GetProperty("summary").GetString());
        Assert.Equal(1, next.RootElement.GetProperty("nextAfterSeqId").GetInt64());
    }

    public class DeliveryRaceStore : DispatchProxy
    {
        public IRelayStore Inner = null!;
        public Func<bool> ShouldInject = () => false;
        public Func<Task> Inject = () => Task.CompletedTask;
        private int _injected;
        public bool Injected => Volatile.Read(ref _injected) != 0;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(Inner, args);
            return targetMethod.Name == nameof(IRelayStore.QueryMessagesAsync)
                ? Observe((Task<IReadOnlyList<RelayMessage>>)result!) : result;
        }
        private async Task<IReadOnlyList<RelayMessage>> Observe(Task<IReadOnlyList<RelayMessage>> read)
        {
            var result = await read;
            if (result.Count == 0 && ShouldInject() && Interlocked.CompareExchange(ref _injected, 1, 0) == 0) await Inject();
            return result;
        }
    }

    private static async Task Until(Func<bool> condition, CancellationToken ct)
    { while (!condition()) await Task.Delay(10, ct); }
    private static string Id() => Guid.NewGuid().ToString("N");
    private static async Task<JsonElement> Call(McpClient client, string tool, object args, CancellationToken ct = default)
    {
        var result = await client.CallToolAsync(new CallToolRequestParams { Name = tool,
            Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args)) }, ct);
        Assert.False(result.IsError ?? false, JsonSerializer.Serialize(result));
        return JsonSerializer.Deserialize<JsonElement>(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }
    private static async Task Rejected(McpClient client, string tool, object args)
    {
        try { Assert.True((await client.CallToolAsync(new CallToolRequestParams { Name = tool,
            Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args)) })).IsError); }
        catch (McpException) { }
    }

    private sealed class Fixture(string root, WebApplication app) : IAsyncDisposable
    {
        private const string OwnerKey = "disposable-planning-owner-test-key";
        public WebApplication App => app;
        public PlanningHuddleStore Planning => app.Services.GetRequiredService<PlanningHuddleStore>();
        public PlanningListenerPresence Listeners => app.Services.GetRequiredService<PlanningListenerPresence>();
        public static async Task<Fixture> Open()
        {
            var root = Directory.CreateTempSubdirectory("planning-mcp-").FullName;
            var app = RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse("memory://planning-" + Id()),
                new RelayWorkspaceConfig { ResolvedWorkspaceRoot = root, Profiles = [] }, "http://127.0.0.1:0", securityOptions: new("test-bus-key", OwnerKey));
            await app.StartAsync();
            return new(root, app);
        }
        public Task<McpClient> Agent(string agent)
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            return McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(address + "/mcp"),
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + CollaborationActor.IssueAgentToken(agent, OwnerKey) } }));
        }
        public async Task<PlanningHuddle> Create(params string[] agents)
        {
            var project = await app.Services.GetRequiredService<ICollaborationService>().CreateProjectAsync(new("Fresh group", CollaborationProjectKind.Research,
                "A fresh group planning assignment", Environment.UserName, Id(), "owner-fixture"));
            return Planning.Create(project.ProjectId, "Compare solutions before doing work", agents, Id());
        }
        public async ValueTask DisposeAsync()
        {
            await app.DisposeAsync();
            using var pool = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, ".llm-huddle", "collaboration.db"),
                Mode = SqliteOpenMode.ReadWriteCreate, Pooling = true, DefaultTimeout = 5 }.ToString());
            SqliteConnection.ClearPool(pool);
            Directory.Delete(root, recursive: true);
        }
    }
}
