using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using LlmHuddle.Core.Collaboration;
using System.Text.Json;

using LlmHuddle.Cli.Server;

using LlmHuddle.Core.Configuration;

using LlmHuddle.Core.Protocol;

using LlmHuddle.Infrastructure.Collaboration;

using LlmHuddle.Infrastructure.Persistence.InMemory;



namespace LlmHuddle.Tests;



public sealed class NativeDestinationTests:IDisposable

{

    private readonly string _root=Path.Combine(Path.GetTempPath(),"huddle-native-test-"+Guid.NewGuid().ToString("N"));

    private string Db=>Path.Combine(_root,"destinations.db");

    private static string Key()=>Guid.NewGuid().ToString("N");

    private NativeDestinationStore Store()=>new(Db);

    [Theory]
    [InlineData("existing", true)]
    [InlineData("new", false)]
    public void ProgressPermissionMatchesApprovedCodexProjectAgentAndFolder(string mode,bool edits)
    {
        var store=new NativeDestinationStore(Db,configuredProgress:[new("project-one","participant",_root)]);
        var adapter=new InstalledCliNativeAdapter("codex","fixture",_root,allowsProgress:store.AllowsCodexProgress);
        var d=new NativeDestination("participant","codex",mode,mode=="existing"?Key():null,_root,"pending","",AllowWorkspaceEdits:edits);
        var scope=new NativeDispatchScope("project-one","huddle","participant",1);
        const string setting="mcp_servers.llm-huddle.tools.huddle_plan_discuss.approval_mode=\"approve\"";
        var args=adapter.Arguments(d,"Work",scope);
        Assert.Contains(setting,args);
        Assert.Contains(edits?"workspace-write":"read-only",args);
        Assert.DoesNotContain("--trust",args);
        Assert.DoesNotContain(setting,adapter.Arguments(d,"Work",scope with {ProjectId="other"}));
        Assert.DoesNotContain(setting,adapter.Arguments(d with {AgentId="other"},"Work",scope with {AgentId="other"}));
        Assert.DoesNotContain(setting,adapter.Arguments(d with {WorkspacePath=Path.Combine(_root,"child")},"Work",scope));
        Assert.DoesNotContain(setting,adapter.Arguments(d,"Work"));
        Assert.True(Assert.Single(store.ListCodexProgress("project-one")).Enabled);
        store.SetCodexProgress("project-one","participant",_root,false);
        Assert.DoesNotContain(setting,adapter.Arguments(d,"Work",scope));
        var reopened=new NativeDestinationStore(Db,configuredProgress:[new("project-one","participant",_root)]);
        Assert.False(Assert.Single(reopened.ListCodexProgress("project-one")).Enabled);
        reopened.SetCodexProgress("project-one","participant",_root,true);
        Assert.Contains(setting,adapter.Arguments(d,"Work",scope));
    }

    private sealed class Adapter:INativeHostAdapter

    {

        public NativeHostInfo Info=>new("codex","Fixture",true,true,true,"Fixture only");

        public ModelFamily Family=>ModelFamily.CodexGpt;

        public bool Existing=true;

        public int Calls;
        public Func<Task>? Wait;

        public bool VerifyExisting(string nativeId,string workspace)=>Existing;

        public async Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope,NativeDestination d,string instruction,CancellationToken ct)

        {Interlocked.Increment(ref Calls);Assert.Contains(scope.HuddleId,instruction);Assert.Contains("huddle_plan_discuss",instruction);Assert.DoesNotContain("PRIVATE",instruction);if(Wait is not null)await Wait();return new NativeDispatchResult(true,Guid.NewGuid().ToString("D"),"Fixture accepted");}

    }

    [Fact]
    public void PendingScanRotatesPastOldRowsAndEditOptInIsAnIdempotencyTerm()
    {
        Directory.CreateDirectory(_root);var store=Store();var d=new NativeDestination("codex","codex","new",null,_root,"pending","");
        var request=Key();store.Save("p","h000",d,request);
        Assert.Throws<InvalidOperationException>(()=>store.Save("p","h000",d with {AllowWorkspaceEdits=true},request));
        for(var i=1;i<270;i++)store.Save("p","h"+i.ToString("D3"),d,Key());
        Assert.Equal(256,store.Pending().Count);Assert.Contains(store.Pending(256),x=>x.Huddle=="h269");
        Assert.NotNull(store.Claim("p","h000","codex",1,d));Assert.DoesNotContain(store.Pending(),x=>x.Huddle=="h000");
    }

    [Fact]

    public async Task DurableConcurrentClaimsCompareSelectionsAndFenceStaleCompletion()

    {

        Directory.CreateDirectory(_root);var store=Store();var request=Key();

        var d=new NativeDestination("codex","codex","new",null,_root,"pending","Waiting");

        Assert.Equal(d,store.Save("p","h",d,request));Assert.Equal(d,Store().Replay("p","h",d,request));

        Assert.Throws<InvalidOperationException>(()=>Store().Save("p","h",d with {Host="claude"},request));

        var changed=d with {NativeId=Guid.NewGuid().ToString("D"),Mode="existing"};

        store.Save("p","h",changed,Key());Assert.Null(store.Claim("p","h","codex",3,d));

        var claims=await Task.WhenAll(Enumerable.Range(0,12).Select(_=>Task.Run(()=>Store().Claim("p","h","codex",3,changed))));

        var generation=Assert.Single(claims.OfType<string>());

        Store().Complete("p","h","codex",3,"wrong-generation","completed","Must be ignored");

        Assert.Equal("dispatching",Assert.Single(Store().List("p","h")).Status);

        store.Complete("p","h","codex",3,generation,"completed","Done");

        Assert.Equal("completed",Assert.Single(Store().List("p","h")).Status);

        Assert.Null(Store().Claim("p","h","codex",3));

    }

    [Fact]

    public async Task OnlyApprovedRevisionDispatchesAndFailedLookupRetainsExistingDestination()

    {

        Directory.CreateDirectory(_root);var work=Path.Combine(_root,"separate-project");Directory.CreateDirectory(work);

        var plans=new PlanningHuddleStore(Path.Combine(_root,"plans.db"));var adapter=new Adapter();var bus=new InMemoryRelayStore(new InMemoryBusHub());

        await bus.UpsertAgentAsync(new("codex","Codex",ModelFamily.CodexGpt,"fixture",AgentRole.Coder,BillingMode.SubscriptionCli,[],_root,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow));

        var service=new NativeDestinationService(Store(),plans,bus,new RelayWorkspaceConfig{ResolvedWorkspaceRoot=_root},[adapter]);

        var h=plans.Create("p","PRIVATE goal",["codex","claude"],Key());

        var request=Key();await service.SelectAsync("p",h.HuddleId,"codex","codex","new",null,work,request,CancellationToken.None);

        await service.RunOnce(CancellationToken.None);Assert.Equal(0,adapter.Calls);

        adapter.Existing=false;

        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.SelectAsync("p",h.HuddleId,"codex","codex","existing",Guid.NewGuid().ToString("D"),work,Key(),CancellationToken.None));

        Assert.Equal("new",Assert.Single(Store().List("p",h.HuddleId)).Mode);adapter.Existing=true;

        h=plans.ProposeRole("codex",h.HuddleId,h.Revision,"Build","PRIVATE own contribution",Key());

        h=plans.ProposeRole("claude",h.HuddleId,h.Revision,"Review","Verify",Key());h=plans.Accept("codex",h.HuddleId,h.Revision,Key());

        h=plans.Approve("p",h.HuddleId,h.Revision,Key());

        await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Task.Run(()=>service.RunOnce(CancellationToken.None))));

        Assert.Equal(1,adapter.Calls);await service.RunOnce(CancellationToken.None);Assert.Equal(1,adapter.Calls);

        Assert.Equal("completed",Assert.Single(service.List("p",h.HuddleId)).Status);

        plans.Stop("p",h.HuddleId,h.Revision,Key());await service.RunOnce(CancellationToken.None);Assert.Equal(1,adapter.Calls);

    }

    [Fact]

    public void InstalledAdaptersRequireMatchingNativeMetadataAndNeverUsePermissionBypassFlags()

    {

        Directory.CreateDirectory(_root);var id=Guid.NewGuid().ToString("D");var file=Path.Combine(_root,"rollout-"+id+".jsonl");

        File.WriteAllText(file,JsonSerializer.Serialize(new {type="session_meta",payload=new{id,cwd=_root}})+"\nPRIVATE transcript must not be mirrored");

        var adapter=new InstalledCliNativeAdapter("codex","fixture-executable",_root);

        Assert.True(adapter.VerifyExisting(id,_root));Assert.False(adapter.VerifyExisting(id,Path.Combine(_root,"wrong")));

        var d=new NativeDestination("codex","codex","existing",id,_root,"pending","");var args=adapter.Arguments(d,"Fixed instruction");

        Assert.Contains("resume",args);Assert.Contains("read-only",args);Assert.Contains("workspace-write",adapter.Arguments(d with {AllowWorkspaceEdits=true},"Fixed"));
        var claude=new InstalledCliNativeAdapter("claude","fixture",_root);Assert.Contains("plan",claude.Arguments(d,"Fixed"));Assert.Contains("default",claude.Arguments(d with {AllowWorkspaceEdits=true},"Fixed"));Assert.DoesNotContain(args,a=>a.Contains("dangerously",StringComparison.Ordinal));

        Assert.False(new InstalledCliNativeAdapter("claude",null,_root).Info.Available);

    }

    [Fact]

    public async Task RealSubprocessUsesFixedArgvReadOnlyModeAndReportsPersistentSessionId()

    {

        Directory.CreateDirectory(_root);var output=Path.Combine(_root,"invocation.json");

        var adapter=new InstalledCliNativeAdapter("codex",LlmHuddle.Infrastructure.ManagedSessions.PtyManagedSessionManager.ResolveExecutable("dotnet"),_root,

            [typeof(LlmHuddle.SessionFixture.FixtureAnchor).Assembly.Location,"--native-destination-fixture",output]);

        var result=await adapter.DispatchAsync(new("p","h","codex",2),new("codex","codex","new",null,_root,"pending",""),"Fixed approved reference",CancellationToken.None);

        Assert.True(result.Success);Assert.Equal("561b3716-d644-4d06-b4cc-a152f3a2968b",result.NativeId);

        using var capture=JsonDocument.Parse(File.ReadAllText(output));

        var args=capture.RootElement.GetProperty("arguments").EnumerateArray().Select(x=>x.GetString()).ToArray();

        Assert.Equal(new[]{"exec","--sandbox","read-only","--json","Fixed approved reference"},args);

        Assert.Equal(_root,capture.RootElement.GetProperty("cwd").GetString());

        Assert.False(capture.RootElement.GetProperty("tokenPresent").GetBoolean());

    }

    [Fact]
    public async Task IndependentApprovedTurnsOverlapWithoutBlockingScheduler()
    {
        Directory.CreateDirectory(_root);var plans=new PlanningHuddleStore(Path.Combine(_root,"plans.db"));
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var adapter=new Adapter{Wait=()=>release.Task};
        var bus=new InMemoryRelayStore(new InMemoryBusHub());
        foreach(var agent in new[]{"codex","codex2"})await bus.UpsertAgentAsync(new(agent,agent,ModelFamily.CodexGpt,"fixture",AgentRole.Coder,BillingMode.SubscriptionCli,[],_root,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow));
        var service=new NativeDestinationService(Store(),plans,bus,new RelayWorkspaceConfig{ResolvedWorkspaceRoot=_root},[adapter]);
        var h=plans.Create("p","PRIVATE goal",["codex","codex2"],Key());
        foreach(var agent in new[]{"codex","codex2"})
        {
            await service.SelectAsync("p",h.HuddleId,agent,"codex","new",null,_root,Key(),CancellationToken.None);
            h=plans.ProposeRole(agent,h.HuddleId,h.Revision,"Role","Contribution",Key());
        }
        h=plans.Accept("codex",h.HuddleId,h.Revision,Key());h=plans.Approve("p",h.HuddleId,h.Revision,Key());
        try
        {
            await service.RunOnce(CancellationToken.None,waitForCompletion:false).WaitAsync(TimeSpan.FromSeconds(2));
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while(Volatile.Read(ref adapter.Calls)<2)await Task.Delay(10,timeout.Token);
            Assert.Equal(2,adapter.Calls);Assert.False(release.Task.IsCompleted);
        }
        finally{release.TrySetResult();await service.Drain();}
    }
    [Fact]
    public async Task PrivateDestinationReadsRequireCookieAndRequestingProjectOwner()
    {
        Directory.CreateDirectory(_root);var workspace=Path.Combine(_root,"workspace");Directory.CreateDirectory(workspace);
        var password=new LocalDashboardPassword(workspace,credentialDirectory:Path.Combine(_root,"credentials"));password.SetPassword("fixture-only password 9173");
        await using var app=RelayHttpHub.BuildWebApplication(LlmHuddle.Core.Configuration.BusConnectionOptions.Parse("memory://native-owner-"+Key()),
            new RelayWorkspaceConfig{ResolvedWorkspaceRoot=workspace},"http://127.0.0.1:0",securityOptions:new("fixture-agent","fixture-signing"){DashboardPassword=password});
        await app.StartAsync();
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var projects=app.Services.GetRequiredService<ICollaborationService>();
            var foreign=await projects.CreateProjectAsync(new("Foreign",CollaborationProjectKind.Research,"Fixture","another-local-user",Key(),"codex"));
            var plan=app.Services.GetRequiredService<PlanningHuddleStore>().Create(foreign.ProjectId,"Private",["codex","claude"],Key());
            using var http=new HttpClient(new HttpClientHandler{CookieContainer=new CookieContainer()}){BaseAddress=new(address)};
            var route="/api/operator/projects/"+foreign.ProjectId+"/huddles/"+plan.HuddleId;
            Assert.Equal(HttpStatusCode.Unauthorized,(await http.GetAsync(route+"/destinations")).StatusCode);
            http.DefaultRequestHeaders.Add("Origin",address);
            Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync("/api/dashboard/login",new{password="fixture-only password 9173"})).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync(route+"/destinations")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync(route+"/native-chats/codex?host=codex&workspacePath="+Uri.EscapeDataString(workspace))).StatusCode);
        }
        finally{await app.StopAsync();}
    }
    public void Dispose()
    {
        if(!Directory.Exists(_root))return;
        foreach(var path in Directory.EnumerateFiles(_root,"*.db",SearchOption.AllDirectories))
        {
            using var connection=new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder{DataSource=Path.GetFullPath(path),Mode=Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,Pooling=true,DefaultTimeout=5}.ToString());
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
        }
        Directory.Delete(_root,true);
    }

}

