using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using LlmHuddle.Core.Collaboration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;

namespace LlmHuddle.Tests;

public sealed class ProjectPlanningConnectionTests:IDisposable
{
    private readonly string _root=Path.Combine(Path.GetTempPath(),"huddle-project-planners-"+Guid.NewGuid().ToString("N"));
    private static string Key()=>Guid.NewGuid().ToString("N");
    private sealed class Clock:TimeProvider{public DateTimeOffset Now=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Now;}
    [Fact]
    public async Task ConnectionGenerationHealthCreationAndTurnClaimsAreDurableAndFenced()
    {
        var clock=new Clock();var path=Path.Combine(_root,"connections.db");var store=new ProjectPlanningConnectionStore(path,clock);
        var c=store.Set("project","carbon","antigravity",_root,true);Assert.False(c.Ready);Assert.False(c.HostAlive);
        Assert.Equal(c.Generation,store.Set("project","carbon","antigravity",_root,true).Generation);
        Assert.True(store.Heartbeat(c.ConnectionId,c.Generation,"idle","Host waiting"));Assert.True(store.Find(c.ConnectionId)!.Ready);
        store.Heartbeat(c.ConnectionId,c.Generation,"failed","Host failed");Assert.False(store.Find(c.ConnectionId)!.Ready);Assert.True(store.Find(c.ConnectionId)!.HostAlive);
        store.Heartbeat(c.ConnectionId,c.Generation,"uncertain","Native outcome unknown");Assert.False(store.Find(c.ConnectionId)!.Ready);
        var claims=await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Task.Run(()=>new ProjectPlanningConnectionStore(path,clock).ClaimNativeChat(c.ConnectionId,c.Generation))));
        var claim=Assert.Single(claims.OfType<string>());Assert.True(store.CompleteNativeChat(c.ConnectionId,c.Generation,claim,null,false));
        Assert.False(store.ReleaseNativeChatBeforeSend(c.ConnectionId,c.Generation,claim));
        var disabled=store.Set("project","carbon","antigravity",_root,false);Assert.NotEqual(c.Generation,disabled.Generation);
        var reconnected=store.Set("project","carbon","antigravity",_root,true);Assert.Equal(c.ConnectionId,reconnected.ConnectionId);Assert.NotEqual(c.Generation,reconnected.Generation);
        Assert.Null(store.ClaimNativeChat(c.ConnectionId,reconnected.Generation));Assert.False(store.Heartbeat(c.ConnectionId,c.Generation,"idle","Stale"));
        Assert.False(store.ApplyIfCurrent(c.ConnectionId,c.Generation,()=>throw new InvalidOperationException("Stale action must never run")));
        Assert.Throws<InvalidOperationException>(()=>store.Set("project","carbon","antigravity",Path.Combine(_root,"changed"),true));
        var before=store.Set("project","other","antigravity",_root,true);var beforeClaim=store.ClaimNativeChat(before.ConnectionId,before.Generation)!;
        Assert.True(store.ReleaseNativeChatBeforeSend(before.ConnectionId,before.Generation,beforeClaim));Assert.NotNull(store.ClaimNativeChat(before.ConnectionId,before.Generation));
        var id=store.Set("project","codex","codex",_root,true);
        var turn=store.TryClaimTurn(id.ConnectionId,id.Generation,"huddle",1,0);Assert.NotNull(turn);Assert.Null(store.TryClaimTurn(id.ConnectionId,id.Generation,"huddle",1,0));
        Assert.True(store.CompleteTurn(id.ConnectionId,id.Generation,turn!,"completed","Proposed"));Assert.Null(store.TryClaimTurn(id.ConnectionId,id.Generation,"huddle",1,0));
        store.Heartbeat(id.ConnectionId,id.Generation,"idle","Waiting");clock.Now=clock.Now.AddSeconds(76);
        Assert.False(store.Find(id.ConnectionId)!.Ready);Assert.False(store.Find(id.ConnectionId)!.HostAlive);Assert.Equal("offline",store.Find(id.ConnectionId)!.Status);
        Assert.Single(store.ListEnabled("codex","codex"));Assert.Empty(store.ListEnabled("codex","antigravity"));Assert.Empty(store.List("other-project"));
    }
    [Fact]
    public async Task OwnerConnectionEndpointChecksIdentityScopeAndExposesManagedReadinessWithoutNativeWait()
    {
        var node=Path.Combine(_root,"node");Directory.CreateDirectory(node);var password=new LocalDashboardPassword(node,credentialDirectory:Path.Combine(_root,"credentials"));password.SetPassword("fixture planning connection password 327");
        await using var app=HuddleServer.BuildWebApplication(new WorkspaceConfig{ResolvedWorkspaceRoot=node},"http://127.0.0.1:0",securityOptions: new("fixture-node-signing"){DashboardPassword=password});
        await app.StartAsync();
        try
        {
            // This endpoint test never launches the installed provider; real caller coverage uses fixtures below.
            await app.Services.GetServices<IHostedService>().OfType<NativePlanningRunner>().Single().StopAsync(CancellationToken.None);
            var bus=app.Services.GetRequiredService<LlmHuddle.Infrastructure.Collaboration.AgentRegistry>();
            foreach(var (agent,family,workspace) in new[]{("codex",ModelFamily.CodexGpt,node),("carbon",ModelFamily.Gemini,node),("foreign-codex",ModelFamily.CodexGpt,Path.GetTempPath()),("claude",ModelFamily.Claude,node),("local-ollama",ModelFamily.OllamaLocal,node)})
                await bus.UpsertAgentAsync(new(agent,agent,family,"fixture",BillingMode.SubscriptionCli,workspace,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow));
            var projects=app.Services.GetRequiredService<ICollaborationService>();
            var own=await projects.CreateProjectAsync(new("Owner",CollaborationProjectKind.Research,"Fixture",Environment.UserName,Key(),"codex"));
            var foreign=await projects.CreateProjectAsync(new("Foreign",CollaborationProjectKind.Research,"Fixture","another-user",Key(),"codex"));
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http=new HttpClient(new HttpClientHandler{CookieContainer=new CookieContainer()}){BaseAddress=new(address)};http.DefaultRequestHeaders.Add("Origin",address);
            var route="/api/operator/projects/"+own.ProjectId+"/planning-connections";
            Assert.Equal(HttpStatusCode.Unauthorized,(await http.GetAsync(route)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized,(await http.PutAsJsonAsync(route+"/codex",new{enabled=true})).StatusCode);
            Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync("/api/dashboard/login",new{password="fixture planning connection password 327"})).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync("/api/operator/projects/"+foreign.ProjectId+"/planning-connections")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await http.PutAsJsonAsync("/api/operator/projects/"+foreign.ProjectId+"/planning-connections/codex",new{enabled=true})).StatusCode);
            foreach(var bad in new[]{"unknown","api-model","foreign-codex","local-ollama"})Assert.Equal(HttpStatusCode.BadRequest,(await http.PutAsJsonAsync(route+"/"+bad,new{enabled=true})).StatusCode);
            var claudeResponse=await http.PutAsJsonAsync(route+"/claude",new{enabled=true});Assert.Equal(HttpStatusCode.OK,claudeResponse.StatusCode);
            Assert.Equal("claude",(await claudeResponse.Content.ReadFromJsonAsync<ProjectPlanningConnection>())!.Host);
            Assert.Equal(HttpStatusCode.BadRequest,(await http.PutAsJsonAsync(route+"/codex",new{})).StatusCode);
            var response=await http.PutAsJsonAsync(route+"/codex",new{enabled=true,host="arbitrary-program",workspacePath="ignored-user-path"});Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            var connected=(await response.Content.ReadFromJsonAsync<ProjectPlanningConnection>())!;Assert.Equal("codex",connected.Host);Assert.Equal(node,connected.WorkspacePath);Assert.False(connected.Ready);
            var repeated=(await (await http.PutAsJsonAsync(route+"/codex",new{enabled=true})).Content.ReadFromJsonAsync<ProjectPlanningConnection>())!;Assert.Equal(connected.Generation,repeated.Generation);
            var connections=app.Services.GetRequiredService<ProjectPlanningConnectionStore>();connections.Heartbeat(connected.ConnectionId,connected.Generation,"idle","Fixture host confirmed");
            var plans=app.Services.GetRequiredService<PlanningHuddleStore>();var h=plans.Create(own.ProjectId,"Goal",["codex","carbon"],Key());
            using(var detail=JsonDocument.Parse(await http.GetStringAsync("/api/operator/projects/"+own.ProjectId+"/huddles/"+h.HuddleId)))
            {
                var r=detail.RootElement.GetProperty("planningRoutes").EnumerateArray().Single(p=>p.GetProperty("agentId").GetString()=="codex");Assert.True(r.GetProperty("ready").GetBoolean());Assert.Equal("managed-cli",r.GetProperty("mode").GetString());
            }
            Assert.Equal(HttpStatusCode.OK,(await http.PutAsJsonAsync(route+"/codex",new{enabled=false})).StatusCode);
            Assert.False(connections.Find(connected.ConnectionId)!.Ready);Assert.False(connections.Heartbeat(connected.ConnectionId,connected.Generation,"idle","Old heartbeat"));
            var disconnected=connections.Find(connected.ConnectionId)!;
            var automatic=(await (await http.PutAsJsonAsync(route+"/codex",new{enabled=true,onlyIfMissing=true})).Content.ReadFromJsonAsync<ProjectPlanningConnection>())!;
            Assert.False(automatic.Enabled);
            Assert.Equal(disconnected.Generation,automatic.Generation);
            var newAutomatic=(await (await http.PutAsJsonAsync(route+"/carbon",new{enabled=true,onlyIfMissing=true})).Content.ReadFromJsonAsync<ProjectPlanningConnection>())!;
            Assert.True(newAutomatic.Enabled);
            Assert.True(newAutomatic.RequiresProjectBoundHost);
            Assert.False(AntigravityPlanningBridge.MatchesProject(newAutomatic,null));
            Assert.False(AntigravityPlanningBridge.MatchesProject(newAutomatic,foreign.ProjectId));
            Assert.True(AntigravityPlanningBridge.MatchesProject(newAutomatic,own.ProjectId));
            var legacy=connections.Set(foreign.ProjectId,"carbon","antigravity",node,true);
            Assert.True(AntigravityPlanningBridge.MatchesProject(legacy,null));
            var manual=(await (await http.PutAsJsonAsync(route+"/codex",new{enabled=true})).Content.ReadFromJsonAsync<ProjectPlanningConnection>())!;
            Assert.True(manual.Enabled);
            Assert.DoesNotContain(plans.Read("codex",h.HuddleId).Events,e=>e.Kind=="work.approved");
        }
        finally{await app.StopAsync();}
    }
    [Fact]
    public async Task TwoIndependentRealFixturePlannersNegotiateButOnlyHumanApprovalStartsWork()
    {
        Directory.CreateDirectory(_root);var store=new ProjectPlanningConnectionStore(Path.Combine(_root,"connections.db"));
        var plans=new PlanningHuddleStore(Path.Combine(_root,"planning.db"));var bus=TestAgents.Create();
        foreach(var agent in new[]{"codex-a","codex-b"})
        {
            await bus.UpsertAgentAsync(new(agent,agent,ModelFamily.CodexGpt,"fixture",BillingMode.SubscriptionCli,_root,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow));
            store.Set("project",agent,"codex",_root,true);
        }
        var evidence=Path.Combine(_root,"calls");var caller=new CodexPlanningCaller(PtyManagedSessionManager.ResolveExecutable("dotnet"),[typeof(LlmHuddle.SessionFixture.FixtureAnchor).Assembly.Location,"--native-planning-fixture",evidence]);
        using var worker=new NativePlanningRunner(store,plans,bus,new WorkspaceConfig{ResolvedWorkspaceRoot=_root},caller);
        var h=plans.Create("project","Discuss an independently bounded research plan",["codex-a","codex-b"],Key());
        var unrelated=plans.Create("other-project","Must never receive a connected project planner",["codex-a","codex-b"],Key());
        for(var i=0;i<8&&!plans.Read("codex-a",h.HuddleId).Huddle.AllAccepted;i++)await worker.RunOnce(CancellationToken.None);
        h=plans.Read("codex-a",h.HuddleId).Huddle;Assert.True(h.AllAccepted);Assert.False(h.WorkAuthorized);Assert.Equal(PlanningHuddleState.Planning,h.State);
        Assert.All(h.Participants,p=>Assert.Equal(p.AgentId+" independent role",p.Role));
        Assert.DoesNotContain(plans.Read("codex-a",h.HuddleId).Events,e=>e.Kind=="work.approved");
        Assert.All(plans.Read("codex-a",unrelated.HuddleId).Huddle.Participants,p=>Assert.Null(p.Role));
        // The leader drafts both roles and the other agent only accepts: two calls instead of three.
        var completedBefore=Directory.GetFiles(evidence).Length;Assert.Equal(2,completedBefore);await worker.RunOnce(CancellationToken.None);Assert.Equal(completedBefore,Directory.GetFiles(evidence).Length);
        var processIds=new HashSet<int>();
        foreach(var file in Directory.GetFiles(evidence))
        {
            using var capture=JsonDocument.Parse(File.ReadAllText(file));var root=capture.RootElement;processIds.Add(root.GetProperty("pid").GetInt32());
            Assert.False(root.GetProperty("token").GetBoolean());Assert.False(root.GetProperty("apiKey").GetBoolean());
            Assert.False(root.GetProperty("cwd").GetString()!.StartsWith(_root,StringComparison.OrdinalIgnoreCase));
            var args=root.GetProperty("arguments").EnumerateArray().Select(a=>a.GetString()).ToArray();
            Assert.Contains("--ignore-user-config",args);Assert.Contains("--strict-config",args);Assert.Contains("--ephemeral",args);Assert.Contains("read-only",args);Assert.Contains("shell_tool",args);Assert.Contains("plugins",args);Assert.Contains("hooks",args);Assert.DoesNotContain("--model",args);
        }
        Assert.True(processIds.Count>=2);
        h=plans.Approve("project",h.HuddleId,h.Revision,Key());Assert.True(h.WorkAuthorized);await worker.RunOnce(CancellationToken.None);Assert.Equal(completedBefore,Directory.GetFiles(evidence).Length);
        foreach(var c in store.List("project")){Assert.Null(c.NativeId);Assert.True(c.Ready);Assert.InRange(store.Turns(c.ConnectionId).Count,1,12);}
    }
    public void Dispose()
    {
        if(!Directory.Exists(_root))return;
        foreach(var path in Directory.EnumerateFiles(_root,"*.db",SearchOption.AllDirectories))
        {using var c=new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder{DataSource=Path.GetFullPath(path),Mode=Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,Pooling=true,DefaultTimeout=5}.ToString());Microsoft.Data.Sqlite.SqliteConnection.ClearPool(c);}
        Directory.Delete(_root,true);
    }
}
