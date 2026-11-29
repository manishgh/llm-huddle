using System.Net;
using System.Net.Http.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.Persistence;
using LlmHuddle.Infrastructure.Persistence.InMemory;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Tests;

public sealed class ProjectAccessTests:IDisposable
{
    private readonly string _root=Path.Combine(Path.GetTempPath(),"huddle-project-access-"+Guid.NewGuid().ToString("N"));
    private static string Key()=>Guid.NewGuid().ToString("N");
    private sealed class Host:INativeHostAdapter
    {
        public NativeHostInfo Info=>new("codex","Fixture",true,true,true,"Fixture only",true);
        public ModelFamily Family=>ModelFamily.CodexGpt;
        public bool Verified=true;
        public int Calls;
        public bool VerifyExisting(string nativeId,string workspace)=>Verified;
        public Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope,NativeDestination destination,string instruction,CancellationToken ct){Calls++;throw new InvalidOperationException("Saving project metadata must never dispatch.");}
    }
    [Fact]
    public async Task BeforeAnyHuddle_DefaultsValidatePersistReplayAndRevokeWithoutDispatchOrChangingExistingChoices()
    {
        Directory.CreateDirectory(_root);var db=Path.Combine(_root,"destinations.db");var store=new NativeDestinationStore(db);var plans=new PlanningHuddleStore(Path.Combine(_root,"plans.db"));var host=new Host();var bus=new InMemoryRelayStore(new InMemoryBusHub());
        await bus.UpsertAgentAsync(new("codex","Codex",ModelFamily.CodexGpt,"fixture",AgentRole.Coder,BillingMode.SubscriptionCli,[],_root,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow));
        var service=new NativeDestinationService(store,plans,bus,new RelayWorkspaceConfig{ResolvedWorkspaceRoot=_root},[host]);var request=Key();
        var saved=await service.SetProjectWorkDestinationAsync("project","codex","codex","new",null,_root,request,true,CancellationToken.None);
        Assert.Single(new NativeDestinationStore(db).ListProjectDestinations("project"));Assert.Empty(store.ListProjectDestinations("other"));Assert.Empty(store.Pending());Assert.Equal(0,host.Calls);
        Assert.Equal(saved,await service.SetProjectWorkDestinationAsync("project","codex","codex","new",null,_root,request,true,CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.SetProjectWorkDestinationAsync("project","codex","codex","new",null,_root,request,false,CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.SetProjectWorkDestinationAsync("project","unregistered","codex","new",null,_root,Key(),false,CancellationToken.None));
        host.Verified=false;await Assert.ThrowsAsync<InvalidOperationException>(()=>service.SetProjectWorkDestinationAsync("project","codex","codex","existing",Guid.NewGuid().ToString(),_root,Key(),false,CancellationToken.None));Assert.Equal("new",Assert.Single(store.ListProjectDestinations("project")).Mode);
        var huddle=plans.Create("project","Existing huddle",["codex","carbon"],Key());store.MaterializeProjectDefaults("project",huddle.HuddleId,["codex","carbon"],huddle.CreatedAtUtc);Assert.Single(store.List("project",huddle.HuddleId));
        service.RevokeProjectWorkDestination("project","codex",Key());Assert.Empty(store.ListProjectDestinations("project"));Assert.Single(store.List("project",huddle.HuddleId));
        Assert.Equal(saved,store.ReplayProjectDestination("project",saved,request));Assert.Empty(store.ListProjectDestinations("project"));Assert.Equal(0,host.Calls);
    }
    [Fact]
    public async Task OwnerCookieOnly_ExplicitScope_ForeignProjectAndInvalidUpdatesRetainCurrentDefault()
    {
        var workspace=Path.Combine(_root,"node");Directory.CreateDirectory(workspace);var password=new LocalDashboardPassword(workspace,credentialDirectory:Path.Combine(_root,"credentials"));password.SetPassword("fixture private password 84739");
        await using var app=RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse("memory://project-access-"+Key()),new RelayWorkspaceConfig{ResolvedWorkspaceRoot=workspace},"http://127.0.0.1:0",securityOptions:new("fixture-agent","fixture-node"){DashboardPassword=password});await app.StartAsync();
        try{var projects=app.Services.GetRequiredService<ICollaborationService>();var owner=await projects.CreateProjectAsync(new("Owner",CollaborationProjectKind.Implementation,"Fixture",Environment.UserName,Key(),"codex"));var foreign=await projects.CreateProjectAsync(new("Foreign",CollaborationProjectKind.Implementation,"Fixture","someone-else",Key(),"codex"));var store=app.Services.GetRequiredService<NativeDestinationStore>();store.SetProjectDestination(owner.ProjectId,new("codex","codex","new",null,_root,"project-default","Fixture"),Key());
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var http=new HttpClient(new HttpClientHandler{CookieContainer=new CookieContainer()}){BaseAddress=new(address)};var route="/api/operator/projects/"+owner.ProjectId+"/work-destinations";
            Assert.Contains("renderProjectAccess",await http.GetStringAsync("/assets/project-access.js"));Assert.Equal(HttpStatusCode.Unauthorized,(await http.GetAsync(route)).StatusCode);http.DefaultRequestHeaders.Authorization=new("Bearer","fixture-agent");Assert.Equal(HttpStatusCode.Unauthorized,(await http.GetAsync(route)).StatusCode);http.DefaultRequestHeaders.Authorization=null;http.DefaultRequestHeaders.Add("Origin",address);Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync("/api/dashboard/login",new{password="fixture private password 84739"})).StatusCode);
            var progressRoute=route+"/progress/codex";
            var progress=new {agentId="codex",workspacePath=_root,enabled=true};
            using(var anonymous=new HttpClient{BaseAddress=new(address)})
            {
                anonymous.DefaultRequestHeaders.Add("Origin",address);
                Assert.Equal(HttpStatusCode.Unauthorized,(await anonymous.PutAsJsonAsync(progressRoute,progress)).StatusCode);
            }
            Assert.Equal(HttpStatusCode.Forbidden,(await http.PutAsJsonAsync(progressRoute.Replace(owner.ProjectId,foreign.ProjectId),progress)).StatusCode);
            Assert.False(Assert.Single((await http.GetFromJsonAsync<DestinationPage>(route))!.ProgressPermissions).Enabled);
            Assert.Equal(HttpStatusCode.OK,(await http.PutAsJsonAsync(progressRoute,progress)).StatusCode);
            Assert.True(store.AllowsCodexProgress(owner.ProjectId,"codex",_root));
            Assert.Equal(HttpStatusCode.BadRequest,(await http.PutAsJsonAsync(progressRoute,new {agentId="codex",workspacePath="relative",enabled=true})).StatusCode);
            Assert.True(Assert.Single((await http.GetFromJsonAsync<DestinationPage>(route))!.ProgressPermissions).Enabled);
            Assert.Equal(HttpStatusCode.OK,(await http.PutAsJsonAsync(progressRoute,new {agentId="codex",workspacePath=_root,enabled=false})).StatusCode);
            Assert.False(store.AllowsCodexProgress(owner.ProjectId,"codex",_root));
            Assert.Single((await http.GetFromJsonAsync<DestinationPage>(route))!.Items);Assert.Equal(HttpStatusCode.BadRequest,(await http.PutAsJsonAsync(route+"/codex",new{host="codex",mode="new",workspacePath=_root,requestId=Key()})).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,(await http.PutAsJsonAsync(route+"/codex",new{host="codex",mode="new",workspacePath="relative",requestId=Key(),acknowledgeProjectScope=true})).StatusCode);Assert.Single(store.ListProjectDestinations(owner.ProjectId));
            var foreignRoute="/api/operator/projects/"+foreign.ProjectId+"/work-destinations";Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync(foreignRoute)).StatusCode);Assert.Equal(HttpStatusCode.Forbidden,(await http.DeleteAsync(foreignRoute+"/codex")).StatusCode);
            Assert.Equal(HttpStatusCode.OK,(await http.SendAsync(new HttpRequestMessage(HttpMethod.Delete,route+"/codex"){Content=JsonContent.Create(new{requestId=Key()})})).StatusCode);Assert.Empty(store.ListProjectDestinations(owner.ProjectId));Assert.Empty(store.Pending());
        }finally{await app.StopAsync();}
    }
    private sealed record DestinationPage(NativeDestination[] Items,CodexProgressPermission[] ProgressPermissions);
    public void Dispose(){if(!Directory.Exists(_root))return;foreach(var file in Directory.EnumerateFiles(_root,"*.db",SearchOption.AllDirectories)){using var connection=new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder{DataSource=Path.GetFullPath(file),Mode=Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,Pooling=true,DefaultTimeout=5}.ToString());Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);}Directory.Delete(_root,true);}
}
