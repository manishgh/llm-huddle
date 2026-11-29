using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.Persistence.InMemory;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LlmHuddle.Tests;

public sealed class ProjectApprovalPolicyTests:IDisposable
{
    private readonly string _root=Path.Combine(Path.GetTempPath(),"huddle-policy-"+Guid.NewGuid().ToString("N"));
    private static string Key()=>Guid.NewGuid().ToString("N");
    private sealed class Clock:TimeProvider{public DateTimeOffset Now=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Now;}
    private PlanningHuddleStore Plans(Clock clock)=>new(Path.Combine(_root,"planning.db"),clock);
    private ProjectApprovalParticipantScope[] Scopes()=>[new("codex","codex",_root,"new",null,false),new("claude","claude",_root,"new",null,false)];
    private NativeDestination[] Routes()=>Scopes().Select(s=>new NativeDestination(s.AgentId,s.Host,s.Mode,s.NativeId,s.WorkspacePath,"pending","",AllowWorkspaceEdits:s.AllowWorkspaceEdits)).ToArray();
    private static PlanningHuddle Agreed(PlanningHuddleStore plans,string project,string goal="Scope-bound goal")
    {
        var h=plans.Create(project,goal,["codex","claude"],Key());
        h=plans.ProposeRole("codex",h.HuddleId,h.Revision,"Research","Inspect evidence",Key());h=plans.ProposeRole("claude",h.HuddleId,h.Revision,"Review","Check evidence",Key());return plans.Accept("codex",h.HuddleId,h.Revision,Key());
    }
    [Fact]
    public async Task PolicyApprovesOnlyNewAgreedExactScopeAndRecordsOneOwnerPolicyApproval()
    {
        var clock=new Clock();var plans=Plans(clock);var older=Agreed(plans,"p");var request=Key();
        var policy=plans.SetApprovalPolicy("p",Environment.UserName,0,true,Scopes(),request);
        Assert.Equal(policy.PolicyId,plans.SetApprovalPolicy("p",Environment.UserName,0,true,Scopes(),request).PolicyId);
        Assert.Throws<InvalidOperationException>(()=>plans.SetApprovalPolicy("p",Environment.UserName,0,false,null,request));
        Assert.Null(plans.ApproveUnderPolicy("p",older.HuddleId,older.Revision,policy.PolicyId,policy.Version,Routes(),Routes()));
        clock.Now=clock.Now.AddSeconds(1);var h=Agreed(plans,"p");
        var results=await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Task.Run(()=>plans.ApproveUnderPolicy("p",h.HuddleId,h.Revision,policy.PolicyId,policy.Version,Routes(),Routes()))));
        Assert.Single(results.OfType<PlanningHuddle>());var conversation=plans.Read("codex",h.HuddleId);Assert.True(conversation.Huddle.WorkAuthorized);
        var approved=Assert.Single(conversation.Events,e=>e.Kind=="work.approved");Assert.Equal(PlanningActorKind.Owner,approved.ActorKind);
        using var data=JsonDocument.Parse(approved.DataJson!);Assert.Equal("project-standing-policy",data.RootElement.GetProperty("approvalSource").GetString());Assert.Equal(policy.Version,data.RootElement.GetProperty("policyVersion").GetInt32());
        foreach(var invalid in new[]{Routes().Select((r,i)=>i==0?r with{Host="antigravity"}:r).ToArray(),Routes().Select((r,i)=>i==0?r with{AllowWorkspaceEdits=true}:r).ToArray(),Routes().Select((r,i)=>i==0?r with{WorkspacePath=Path.Combine(_root,"other")}:r).ToArray(),Routes().Select((r,i)=>i==0?r with{Mode="existing",NativeId=Guid.NewGuid().ToString("D")}:r).ToArray(),Routes().Take(1).ToArray()})
        {var candidate=Agreed(plans,"p");Assert.Null(plans.ApproveUnderPolicy("p",candidate.HuddleId,candidate.Revision,policy.PolicyId,policy.Version,invalid,Routes()));}
        var noCurrent=Agreed(plans,"p");Assert.Null(plans.ApproveUnderPolicy("p",noCurrent.HuddleId,noCurrent.Revision,policy.PolicyId,policy.Version,Routes(),[]));
        var partial=plans.Create("p","Wait for all participants",["codex","claude"],Key());Assert.Null(plans.ApproveUnderPolicy("p",partial.HuddleId,partial.Revision,policy.PolicyId,policy.Version,Routes(),Routes()));
    }
    [Fact]
    public void OneOffWorkSettingsRequireOwnerApprovalAcrossRetriesAndRevisions()
    {
        var clock = new Clock();
        var plans = Plans(clock);
        var policy = plans.SetApprovalPolicy("p", Environment.UserName, 0, true, Scopes(), Key());
        clock.Now = clock.Now.AddSeconds(1);
        var request = Key();
        var huddle = plans.Create("p", "Review the draft", ["codex", "claude"], request, requireManualApproval: true);
        Assert.Throws<InvalidOperationException>(() => plans.Create("p", "Review the draft", ["codex", "claude"], request));
        foreach (var agent in new[] { "codex", "claude" })
            huddle = plans.ProposeRole(agent, huddle.HuddleId, huddle.Revision, "Review", "Check the draft", Key());
        huddle = plans.Accept("codex", huddle.HuddleId, huddle.Revision, Key());
        Assert.True(huddle.AllAccepted);
        Assert.Null(plans.ApproveUnderPolicy("p", huddle.HuddleId, huddle.Revision, policy.PolicyId, policy.Version, Routes(), Routes()));
        huddle = plans.Approve("p", huddle.HuddleId, huddle.Revision, Key());
        Assert.True(huddle.WorkAuthorized);
        huddle = plans.RequestChanges("p", huddle.HuddleId, huddle.Revision, "Check the preview too", Key());
        foreach (var agent in new[] { "codex", "claude" })
            huddle = plans.Accept(agent, huddle.HuddleId, huddle.Revision, Key());
        Assert.Null(plans.ApproveUnderPolicy("p", huddle.HuddleId, huddle.Revision, policy.PolicyId, policy.Version, Routes(), Routes()));
    }
    [Fact]
    public void ImmutableCreationCutoffPreventsRetroactiveApprovalAfterClockRollback()
    {
        var clock=new Clock();clock.Now=clock.Now.AddMinutes(1);var plans=Plans(clock);var older=Agreed(plans,"p");clock.Now=clock.Now.AddMinutes(-1);
        var policy=plans.SetApprovalPolicy("p",Environment.UserName,0,true,Scopes(),Key());Assert.True(older.CreatedAtUtc>policy.EffectiveFromUtc);
        Assert.Null(plans.ApproveUnderPolicy("p",older.HuddleId,older.Revision,policy.PolicyId,policy.Version,Routes(),Routes()));
    }
    [Fact]
    public void RevocationInvalidatesCurrentAutomaticPermissionsButRetainsManualAndHistory()
    {
        var clock=new Clock();var plans=Plans(clock);var policy=plans.SetApprovalPolicy("p",Environment.UserName,0,true,Scopes(),Key());clock.Now=clock.Now.AddSeconds(1);
        var automatic=Agreed(plans,"p");Assert.NotNull(plans.ApproveUnderPolicy("p",automatic.HuddleId,automatic.Revision,policy.PolicyId,policy.Version,Routes(),Routes()));
        var manual=Agreed(plans,"p");plans.Approve("p",manual.HuddleId,manual.Revision,Key());
        clock.Now=clock.Now.AddSeconds(1);var disabled=plans.SetApprovalPolicy("p",Environment.UserName,policy.Version,false,null,Key());Assert.False(disabled.Enabled);
        var current=plans.Read("codex",automatic.HuddleId);Assert.False(current.Huddle.WorkAuthorized);Assert.True(current.Huddle.RequiresFreshApproval);Assert.Equal(automatic.Revision+1,current.Huddle.Revision);Assert.All(current.Huddle.Participants,p=>Assert.Null(p.AcceptedRevision));
        Assert.Single(current.Events,e=>e.Kind=="work.approved");Assert.Single(current.Events,e=>e.Kind=="policy.approval_revoked");Assert.True(plans.Read("codex",manual.HuddleId).Huddle.WorkAuthorized);
        var starts=0;Assert.Throws<InvalidOperationException>(()=>plans.WithAuthorizedWorkStart("p",automatic.HuddleId,automatic.Revision,Routes()[0],()=>++starts,Routes()));Assert.Equal(0,starts);
        Assert.Equal(1,plans.WithAuthorizedWorkStart("p",manual.HuddleId,manual.Revision,Routes()[0],()=>++starts,[]));
        var reenabled=plans.SetApprovalPolicy("p",Environment.UserName,disabled.Version,true,Scopes(),Key());
        Assert.Null(plans.ApproveUnderPolicy("p",automatic.HuddleId,current.Huddle.Revision,reenabled.PolicyId,reenabled.Version,Routes(),Routes()));
    }
    [Fact]
    public async Task NativeStartAndRevocationAreSerializedAcrossIndependentStoreConnections()
    {
        var clock=new Clock();var plans=Plans(clock);var policy=plans.SetApprovalPolicy("p",Environment.UserName,0,true,Scopes(),Key());clock.Now=clock.Now.AddSeconds(1);var h=Agreed(plans,"p");plans.ApproveUnderPolicy("p",h.HuddleId,h.Revision,policy.PolicyId,policy.Version,Routes(),Routes());
        using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();var starts=0;
        var start=Task.Run(()=>plans.WithAuthorizedWorkStart("p",h.HuddleId,h.Revision,Routes()[0],()=>{Interlocked.Increment(ref starts);entered.Set();Assert.True(release.Wait(TimeSpan.FromSeconds(5)));return true;},Routes()));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var revoke=Task.Run(()=>Plans(clock).SetApprovalPolicy("p",Environment.UserName,policy.Version,false,null,Key()));
        try{await Task.Delay(100);Assert.False(revoke.IsCompleted);}finally{release.Set();}
        Assert.True(await start);await revoke;Assert.Equal(1,starts);
        Assert.Throws<InvalidOperationException>(()=>plans.WithAuthorizedWorkStart("p",h.HuddleId,h.Revision,Routes()[0],()=>Interlocked.Increment(ref starts),Routes()));Assert.Equal(1,starts);
    }
    [Fact]
    public void MoveRequiresFreshManualApprovalEvenIfLegacyWriterDropsTheNewFlag()
    {
        var clock=new Clock();var plans=Plans(clock);var policy=plans.SetApprovalPolicy("target",Environment.UserName,0,true,Scopes(),Key());clock.Now=clock.Now.AddSeconds(1);
        var h=Agreed(plans,"source","Goal text contains project-standing-policy but is not an approval source");h=plans.MoveProject("source","target",h.HuddleId,h.Revision,h.LastEventSequence,Key());
        foreach(var agent in new[]{"codex","claude"})h=plans.Accept(agent,h.HuddleId,h.Revision,Key());
        Assert.Null(plans.ApproveUnderPolicy("target",h.HuddleId,h.Revision,policy.PolicyId,policy.Version,Routes(),Routes()));
        using(var db=new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder{DataSource=Path.Combine(_root,"planning.db"),Pooling=false}.ToString()))
        {db.Open();using var cmd=db.CreateCommand();cmd.CommandText="UPDATE planning_huddles SET payload_json=json_remove(payload_json,'$.requiresFreshApproval') WHERE huddle_id=$h";cmd.Parameters.AddWithValue("$h",h.HuddleId);cmd.ExecuteNonQuery();}
        Assert.False(plans.Read("codex",h.HuddleId).Huddle.RequiresFreshApproval);Assert.Null(plans.ApproveUnderPolicy("target",h.HuddleId,h.Revision,policy.PolicyId,policy.Version,Routes(),Routes()));
        h=plans.Approve("target",h.HuddleId,h.Revision,Key());Assert.False(h.RequiresFreshApproval);
        h=plans.RequestChanges("target",h.HuddleId,h.Revision,"Reconsider the same policy-bounded scope",Key());foreach(var agent in new[]{"codex","claude"})h=plans.Accept(agent,h.HuddleId,h.Revision,Key());
        Assert.NotNull(plans.ApproveUnderPolicy("target",h.HuddleId,h.Revision,policy.PolicyId,policy.Version,Routes(),Routes()));
    }
    [Fact]
    public void DestinationChangesAndDefaultRevocationFenceAutomaticDispatch()
    {
        var clock=new Clock();var plans=Plans(clock);var routes=new NativeDestinationStore(Path.Combine(_root,"native.db"),clock);
        foreach(var d in Routes())routes.SetProjectDestination("p",d,Key());
        var policy=plans.SetApprovalPolicy("p",Environment.UserName,0,true,Scopes(),Key());clock.Now=clock.Now.AddSeconds(1);var h=Agreed(plans,"p");routes.MaterializeProjectDefaults("p",h.HuddleId,["codex","claude"],h.CreatedAtUtc);
        routes.WithApprovalRouting(h,(selected,current)=>plans.ApproveUnderPolicy("p",h.HuddleId,h.Revision,policy.PolicyId,policy.Version,selected,current));
        var changed=Routes()[0] with{AllowWorkspaceEdits=true};routes.Save("p",h.HuddleId,changed,Key(),validateBeforeCommit:()=>plans.InvalidateAutomaticApprovalForRoute("p",h.HuddleId,changed));
        Assert.False(plans.Read("codex",h.HuddleId).Huddle.WorkAuthorized);Assert.True(plans.Read("codex",h.HuddleId).Huddle.RequiresFreshApproval);
        var next=Agreed(plans,"p");routes.MaterializeProjectDefaults("p",next.HuddleId,["codex","claude"],next.CreatedAtUtc);routes.WithApprovalRouting(next,(selected,current)=>plans.ApproveUnderPolicy("p",next.HuddleId,next.Revision,policy.PolicyId,policy.Version,selected,current));
        routes.ClearProjectDefault("p","codex",Key(),()=>plans.InvalidateAutomaticApprovalsForProjectDefault("p","codex",null));Assert.False(plans.Read("codex",next.HuddleId).Huddle.WorkAuthorized);
        var candidate=Agreed(plans,"p");Assert.Null(routes.WithApprovalRouting(candidate,(selected,current)=>plans.ApproveUnderPolicy("p",candidate.HuddleId,candidate.Revision,policy.PolicyId,policy.Version,selected,current)));
    }
    [Fact]
    public async Task AntigravityRechecksAutomaticAuthorityAndLatestDefaultsAfterReadingApproval()
    {
        var clock=new Clock();var plans=new PlanningHuddleStore(Path.Combine(_root,".llm-huddle","planning.db"),clock);var routing=new NativeDestinationStore(Path.Combine(_root,"native.db"),clock);
        var nativeId=Guid.NewGuid().ToString("D");var scopes=new[]{new ProjectApprovalParticipantScope("carbon","antigravity",_root,"existing",nativeId,false),new ProjectApprovalParticipantScope("codex","codex",_root,"new",null,false)};
        foreach(var s in scopes)routing.SetProjectDestination("p",new(s.AgentId,s.Host,s.Mode,s.NativeId,s.WorkspacePath,"project-default",""),Key());
        var policy=plans.SetApprovalPolicy("p",Environment.UserName,0,true,scopes,Key());clock.Now=clock.Now.AddSeconds(1);
        PlanningHuddle NewAgreement()
        {
            var h=plans.Create("p","Approved native scope",["carbon","codex"],Key());foreach(var agent in new[]{"carbon","codex"})h=plans.ProposeRole(agent,h.HuddleId,h.Revision,"Research","Inspect evidence",Key());h=plans.Accept("carbon",h.HuddleId,h.Revision,Key());
            routing.MaterializeProjectDefaults("p",h.HuddleId,["carbon","codex"],h.CreatedAtUtc);return routing.WithApprovalRouting(h,(chosen,current)=>plans.ApproveUnderPolicy("p",h.HuddleId,h.Revision,policy.PolicyId,policy.Version,chosen,current))!;
        }
        var approved=NewAgreement();var host=new AntigravityDestinationHost(_root,clock);host.Heartbeat("p","","carbon",_root,nativeId,false);var reads=0;var sends=0;
        Assert.False(await host.ProcessOnceAsync("p",approved.HuddleId,"carbon",_root,routing,_=>
        {
            var snapshot=plans.Read("carbon",approved.HuddleId);if(++reads==2)policy=plans.SetApprovalPolicy("p",Environment.UserName,policy.Version,false,null,Key());return Task.FromResult(snapshot);
        },(_,_,_,_)=>{sends++;return Task.FromResult(new NativeDispatchResult(true,nativeId,"Must not run"));},CancellationToken.None));Assert.Equal(0,sends);
        clock.Now=clock.Now.AddSeconds(1);policy=plans.SetApprovalPolicy("p",Environment.UserName,policy.Version,true,scopes,Key());clock.Now=clock.Now.AddSeconds(1);approved=NewAgreement();reads=0;
        Assert.False(await host.ProcessOnceAsync("p",approved.HuddleId,"carbon",_root,routing,_=>
        {
            var snapshot=plans.Read("carbon",approved.HuddleId);if(++reads==2)routing.ClearProjectDefault("p","carbon",Key());return Task.FromResult(snapshot);
        },(_,_,_,_)=>{sends++;return Task.FromResult(new NativeDispatchResult(true,nativeId,"Must not run"));},CancellationToken.None));Assert.Equal(0,sends);
    }
    public class ProjectDomainProxy:System.Reflection.DispatchProxy
    {
        public IReadOnlyList<CollaborationProject> Items=[];
        protected override object? Invoke(System.Reflection.MethodInfo? method,object?[]? args)
        {
            if(method!.Name!=nameof(ICollaborationService.ListProjectsAsync))throw new NotSupportedException();
            var owner=args?[0] as string;return Task.FromResult<IReadOnlyList<CollaborationProject>>(Items.Where(p=>owner is null||p.RequestedByUserId==owner).ToArray());
        }
    }
    [Fact]
    public async Task WorkerPaginatesPastProject128AndDoesNotApproveForeignProjects()
    {
        var clock=new Clock();var plans=Plans(clock);var routing=new NativeDestinationStore(Path.Combine(_root,"native.db"),clock);var ids=Enumerable.Range(0,129).Select(i=>"p"+i.ToString("D3")).ToArray();
        foreach(var id in ids.Append("z-foreign"))plans.SetApprovalPolicy(id,Environment.UserName,0,true,Scopes(),Key());
        Assert.Equal(128,plans.EnabledApprovalPolicies().Count);Assert.Equal(2,plans.EnabledApprovalPolicies(plans.EnabledApprovalPolicies()[^1].ProjectId).Count);
        foreach(var id in new[]{ids[^1],"z-foreign"})foreach(var route in Routes())routing.SetProjectDestination(id,route,Key());
        clock.Now=clock.Now.AddSeconds(1);var target=Agreed(plans,ids[^1]);var foreign=Agreed(plans,"z-foreign");
        var domain=System.Reflection.DispatchProxy.Create<ICollaborationService,ProjectDomainProxy>();((ProjectDomainProxy)domain).Items=ids.Append("z-foreign").Select(id=>new CollaborationProject(id,id,CollaborationProjectKind.Research,"Fixture",null,id=="z-foreign"?"another-user":Environment.UserName,"llm-huddle",clock.Now)).ToArray();
        var bus=new InMemoryRelayStore(new InMemoryBusHub());foreach(var(agent,family)in new[]{("codex",ModelFamily.CodexGpt),("claude",ModelFamily.Claude)})await bus.UpsertAgentAsync(new(agent,agent,family,"fixture",AgentRole.Coder,BillingMode.SubscriptionCli,[],_root,clock.Now,clock.Now));
        var config=new RelayWorkspaceConfig{ResolvedWorkspaceRoot=_root};var native=new NativeDestinationService(routing,plans,bus,config,[]);using var services=new ServiceCollection().AddSingleton(domain).BuildServiceProvider();var worker=new ProjectApprovalPolicyService(plans,routing,native,services,bus,config);
        await worker.RunOnce(CancellationToken.None);Assert.True(plans.Read("codex",target.HuddleId).Huddle.WorkAuthorized);Assert.False(plans.Read("codex",foreign.HuddleId).Huddle.WorkAuthorized);
        await worker.RunOnce(CancellationToken.None);Assert.Single(plans.Read("codex",target.HuddleId).Events,e=>e.Kind=="work.approved");
    }
    [Fact]
    public void ReplayedDefaultMutationsDoNotRepeatPermissionRevocationCallbacks()
    {
        var clock=new Clock();var routing=new NativeDestinationStore(Path.Combine(_root,"native.db"),clock);var set=Key();var clear=Key();var callbacks=0;
        routing.SetProjectDestination("p",Routes()[0],set,()=>callbacks++);routing.SetProjectDestination("p",Routes()[0],set,()=>callbacks++);Assert.Equal(1,callbacks);
        routing.ClearProjectDefault("p","codex",clear,()=>callbacks++);routing.SetProjectDestination("p",Routes()[0],Key());
        routing.ClearProjectDefault("p","codex",clear,()=>callbacks++);Assert.Equal(2,callbacks);Assert.Single(routing.ListProjectDestinations("p"));
    }
    [Fact]
    public async Task DisabledByDefaultRunnerDoesNotResolveOrReadAnyProjectStore()
    {
        var clock=new Clock();var plans=Plans(clock);var routing=new NativeDestinationStore(Path.Combine(_root,"native.db"),clock);var bus=new InMemoryRelayStore(new InMemoryBusHub());var config=new RelayWorkspaceConfig{ResolvedWorkspaceRoot=_root};
        using var services=new ServiceCollection().BuildServiceProvider(); // Intentionally no ICollaborationService registration.
        var worker=new ProjectApprovalPolicyService(plans,routing,new NativeDestinationService(routing,plans,bus,config,[]),services,bus,config);
        await worker.RunOnce(CancellationToken.None);Assert.Empty(plans.EnabledApprovalPolicies());
    }
    [Fact]
    public async Task OwnerEndpointRequiresExplicitConsentAndCurrentVersion()
    {
        var node=Path.Combine(_root,"node");Directory.CreateDirectory(node);var password=new LocalDashboardPassword(node,credentialDirectory:Path.Combine(_root,"credentials"));password.SetPassword("fixture approval policy password 592");
        await using var app=RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse("memory://policy-"+Key()),new RelayWorkspaceConfig{ResolvedWorkspaceRoot=node},"http://127.0.0.1:0",securityOptions:new("fixture-agent","fixture-node-signing"){DashboardPassword=password});await app.StartAsync();
        try
        {
            await app.Services.GetServices<IHostedService>().OfType<ProjectApprovalPolicyRunner>().Single().StopAsync(CancellationToken.None);
            var projects=app.Services.GetRequiredService<ICollaborationService>();var project=await projects.CreateProjectAsync(new("Policy",CollaborationProjectKind.Research,"Fixture",Environment.UserName,Key(),"codex"));var foreign=await projects.CreateProjectAsync(new("Foreign",CollaborationProjectKind.Research,"Fixture","someone-else",Key(),"codex"));
            var bus=app.Services.GetRequiredService<LlmHuddle.Core.Interfaces.IRelayStore>();foreach(var(agent,family)in new[]{("codex",ModelFamily.CodexGpt),("claude",ModelFamily.Claude)})await bus.UpsertAgentAsync(new(agent,agent,family,"fixture",AgentRole.Coder,BillingMode.SubscriptionCli,[],node,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow));
            var scopes=Scopes().Select(p=>p with{WorkspacePath=node}).ToArray();var routing=app.Services.GetRequiredService<NativeDestinationStore>();foreach(var s in scopes)routing.SetProjectDestination(project.ProjectId,new(s.AgentId,s.Host,s.Mode,s.NativeId,s.WorkspacePath,"project-default",""),Key());
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var http=new HttpClient(new HttpClientHandler{CookieContainer=new CookieContainer()}){BaseAddress=new(address)};http.DefaultRequestHeaders.Add("Origin",address);var route="/api/operator/projects/"+project.ProjectId+"/auto-approval-policy";
            Assert.Equal(HttpStatusCode.Unauthorized,(await http.GetAsync(route)).StatusCode);Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync("/api/dashboard/login",new{password="fixture approval policy password 592"})).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,(await http.PutAsJsonAsync(route,new{enabled=true,expectedVersion=0,participants=scopes,requestId=Key()})).StatusCode);
            var request=Key();var payload=new{enabled=true,expectedVersion=0,participants=scopes,acknowledgeAutomaticApproval=true,requestId=request};Assert.Equal(HttpStatusCode.OK,(await http.PutAsJsonAsync(route,payload)).StatusCode);Assert.Equal(HttpStatusCode.OK,(await http.PutAsJsonAsync(route,payload)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict,(await http.PutAsJsonAsync(route,new{enabled=false,expectedVersion=0,requestId=Key()})).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync("/api/operator/projects/"+foreign.ProjectId+"/auto-approval-policy")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await http.PutAsJsonAsync("/api/operator/projects/"+foreign.ProjectId+"/auto-approval-policy",payload)).StatusCode);
            Assert.Equal(HttpStatusCode.OK,(await http.PutAsJsonAsync(route,new{enabled=false,expectedVersion=1,requestId=Key()})).StatusCode);
            using var state=JsonDocument.Parse(await http.GetStringAsync(route));Assert.False(state.RootElement.GetProperty("policy").GetProperty("enabled").GetBoolean());
        }
        finally{await app.StopAsync();}
    }
    public void Dispose()
    {
        if(!Directory.Exists(_root))return;foreach(var file in Directory.EnumerateFiles(_root,"*.db",SearchOption.AllDirectories))
        {using var c=new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder{DataSource=Path.GetFullPath(file),Mode=Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,Pooling=true,DefaultTimeout=5}.ToString());Microsoft.Data.Sqlite.SqliteConnection.ClearPool(c);}Directory.Delete(_root,true);
    }
}
