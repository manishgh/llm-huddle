using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Tests;

public sealed class HostProjectBackendTests:IDisposable
{
    private readonly string _root=Path.Combine(Path.GetTempPath(),"huddle-host-project-"+Guid.NewGuid().ToString("N"));
    private static string Key()=>Guid.NewGuid().ToString("N");
    private HostProjectStore Store()=>new(Path.Combine(_root,"native.db"));
    private CollaborationProject Project(string? id=null)=>new(id??Key(),"Example project",CollaborationProjectKind.Implementation,"Fixture",null,Environment.UserName,"llm-huddle",DateTimeOffset.UtcNow);
    private sealed class Adapter: IHostProjectAdapter
    {
        public int Calls;public bool Fail;
        public HostProjectCapability Capability=>new("fixture","Fixture host",true,true,true,"Fixture only");
        public Task<NativeHostProjectResult> CreateNativeAsync(HostProjectBinding binding,string displayName,CancellationToken ct)
        {Interlocked.Increment(ref Calls);if(Fail)throw new IOException("Uncertain native result");return Task.FromResult(new NativeHostProjectResult("opened","Native session opened, ID unconfirmed",ManagedSessionId:"fixture-session"));}
    }
    private HostProjectService Service(params IHostProjectAdapter[] adapters)=>new(Store(),new NativeDestinationStore(Path.Combine(_root,"native.db")),adapters,new RelayWorkspaceConfig{ResolvedWorkspaceRoot=_root});
    [Fact]
    public async Task ConcurrentNativeCreationClaimsPersistOnceWithoutInventingAConfirmedProjectId()
    {
        Directory.CreateDirectory(_root);var project=Project();var adapter=new Adapter();var service=Service(adapter);var request=Key();
        await Task.WhenAll(Enumerable.Range(0,12).Select(_=>Task.Run(()=>service.CreateAsync(project,"fixture","native",_root,request,CancellationToken.None))));
        Assert.Equal(1,adapter.Calls);var binding=Assert.Single(Store().List(project.ProjectId));Assert.Equal("opened",binding.Status);Assert.Null(binding.NativeProjectId);Assert.Equal("fixture-session",binding.ManagedSessionId);
        Assert.Equal(binding.BindingId,(await service.CreateAsync(project,"fixture","native",_root,Key(),CancellationToken.None)).BindingId);Assert.Equal(1,adapter.Calls);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.CreateAsync(project,"fixture","folder",_root,request,CancellationToken.None));
        var second=Project();adapter.Fail=true;var failed=await service.CreateAsync(second,"fixture","native",_root,Key(),CancellationToken.None);Assert.Equal("uncertain",failed.Status);
        Assert.Equal(failed.BindingId,(await service.CreateAsync(second,"fixture","native",_root,Key(),CancellationToken.None)).BindingId);Assert.Equal(2,adapter.Calls);
    }
    [Fact]
    public async Task MissingFolderCreationRequiresExplicitOptInAndExistingLocalParent()
    {
        Directory.CreateDirectory(_root);var service=Service(new FolderHostProjectAdapter("claude","Claude Code","claude"));
        var project=Project();var folder=Path.Combine(_root,"new-project");
        await Assert.ThrowsAsync<ArgumentException>(()=>service.CreateAsync(project,"claude","folder",folder,Key(),CancellationToken.None));Assert.False(Directory.Exists(folder));
        var bound=await service.CreateAsync(project,"claude","folder",folder,Key(),CancellationToken.None,createFolder:true);
        Assert.True(Directory.Exists(folder));Assert.Equal("folder-bound",bound.Status);Assert.Null(bound.NativeProjectId);Assert.Contains("explicit chat start",bound.Detail);
        var missingParent=Path.Combine(_root,"absent-parent","child");
        await Assert.ThrowsAsync<ArgumentException>(()=>service.CreateAsync(Project(),"claude","folder",missingParent,Key(),CancellationToken.None,true));Assert.False(Directory.Exists(Path.GetDirectoryName(missingParent)));
        var unsupported=Path.Combine(_root,"must-not-create");await Assert.ThrowsAsync<InvalidOperationException>(()=>service.CreateAsync(Project(),"claude","native",unsupported,Key(),CancellationToken.None,true));Assert.False(Directory.Exists(unsupported));
        var automatic=await service.CreateAsync(Project(),"claude","folder",null,Key(),CancellationToken.None,true);Assert.Equal(_root,Path.GetDirectoryName(automatic.WorkspacePath));Assert.True(Directory.Exists(automatic.WorkspacePath));
    }
    private sealed class Desktop:ICodexDesktopLauncher
    {
        public bool Available {get;set;}=true;public int Calls;public string? Folder;
        public Task<bool> OpenAsync(string workspace,CancellationToken ct){Calls++;Folder=workspace;return Task.FromResult(true);}
    }
    private sealed class Sessions:IManagedSessionManager
    {
        public int Starts;public NativeManagedLaunch? Purpose;public string? Workspace;
        public Task<ManagedSessionInfo> StartNativeAsync(string owner,NativeManagedLaunch purpose,string workspace,string? nativeId,string name,string requestId,int columns=100,int rows=30,CancellationToken ct=default)
        {Starts++;Purpose=purpose;Workspace=workspace;Assert.Null(nativeId);return Task.FromResult(new ManagedSessionInfo("fixture-agy-session",owner,"antigravity","Antigravity",name,workspace,ManagedSessionState.Running,columns,rows,123,null,DateTimeOffset.UtcNow,null,0,0));}
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
        public Task<IReadOnlyList<ManagedProviderInfo>> ListProvidersAsync(string owner,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<IReadOnlyList<ManagedSessionInfo>> ListAsync(string owner,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<ManagedSessionInfo?> GetAsync(string owner,string id,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<ManagedSessionInfo> StartAsync(string owner,string provider,string name,string request,int columns=100,int rows=30,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<ManagedSessionOutput> ReadOutputAsync(string owner,string id,long afterCursor=0,int maxCharacters=32768,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<ManagedSessionInfo> WriteInputAsync(string owner,string id,string input,string request,CancellationToken ct=default)=>throw new InvalidOperationException("Project startup must not submit any prompt or input.");
        public Task<ManagedSessionInfo> ResizeAsync(string owner,string id,int columns,int rows,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<ManagedSessionInfo> StopAsync(string owner,string id,string request,CancellationToken ct=default)=>throw new NotSupportedException();
    }
    [Fact]
    public async Task AntigravityNativeProjectUsesOnlyTrustedManagedStartupWithoutPromptOrConfirmedId()
    {
        Directory.CreateDirectory(_root);var sessions=new Sessions();var service=Service(new AntigravityHostProjectAdapter(sessions,installedOverride:true));var project=Project();
        var result=await service.CreateAsync(project,"antigravity","native",_root,Key(),CancellationToken.None);
        Assert.Equal(NativeManagedLaunch.AntigravityProjectNew,sessions.Purpose);Assert.Equal(_root,sessions.Workspace);Assert.Equal(1,sessions.Starts);
        Assert.Equal("opened",result.Status);Assert.Null(result.NativeProjectId);Assert.Equal("fixture-agy-session",result.ManagedSessionId);
        await service.CreateAsync(project,"antigravity","native",_root,Key(),CancellationToken.None);Assert.Equal(1,sessions.Starts);
        var missing=Service(new AntigravityHostProjectAdapter(sessions,installedOverride:false));await Assert.ThrowsAsync<InvalidOperationException>(()=>missing.CreateAsync(Project(),"antigravity","native",_root,Key(),CancellationToken.None));Assert.Equal(1,sessions.Starts);
    }
    [Fact]
    public async Task ExplicitCodexDesktopActionIsCapabilityGatedAndDurableWithoutSubmittingPrompts()
    {
        Directory.CreateDirectory(_root);var desktop=new Desktop();var adapter=new CodexHostProjectAdapter(desktop);var service=Service(adapter);var project=Project();
        var result=await service.CreateAsync(project,"codex","native",_root,Key(),CancellationToken.None);Assert.Equal("opened",result.Status);Assert.Null(result.NativeProjectId);Assert.Equal(_root,desktop.Folder);Assert.Equal(1,desktop.Calls);
        await service.CreateAsync(project,"codex","native",_root,Key(),CancellationToken.None);Assert.Equal(1,desktop.Calls);
        desktop.Available=false;
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.CreateAsync(Project(),"codex","native",_root,Key(),CancellationToken.None));Assert.Equal(1,desktop.Calls);
    }
    [Fact]
    public async Task OwnerProjectCreationAndHostBindingStaySeparateIdempotentAndAuthenticated()
    {
        var node=Path.Combine(_root,"node");Directory.CreateDirectory(node);var password=new LocalDashboardPassword(node,credentialDirectory:Path.Combine(_root,"credentials"));password.SetPassword("fixture host projects password 574");
        await using var app=RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse("memory://host-project-"+Key()),new RelayWorkspaceConfig{ResolvedWorkspaceRoot=node},"http://127.0.0.1:0",securityOptions:new("fixture-agent","fixture-signing"){DashboardPassword=password});await app.StartAsync();
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http=new HttpClient(new HttpClientHandler{CookieContainer=new CookieContainer()}){BaseAddress=new(address)};http.DefaultRequestHeaders.Add("Origin",address);
            var request=Key();Assert.Equal(HttpStatusCode.Unauthorized,(await http.PostAsJsonAsync("/api/operator/projects",new{name="Example",requestId=request})).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized,(await http.GetAsync("/api/operator/native-project-hosts")).StatusCode);
            Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync("/api/dashboard/login",new{password="fixture host projects password 574"})).StatusCode);
            var response=await http.PostAsJsonAsync("/api/operator/projects",new{name="Example",requestId=request});Assert.Equal(HttpStatusCode.OK,response.StatusCode);var project=(await response.Content.ReadFromJsonAsync<CollaborationProject>(LlmHuddle.Infrastructure.Persistence.RelayJson.Options))!;
            var repeated=(await (await http.PostAsJsonAsync("/api/operator/projects",new{name="Example",requestId=request})).Content.ReadFromJsonAsync<CollaborationProject>(LlmHuddle.Infrastructure.Persistence.RelayJson.Options))!;Assert.Equal(project.ProjectId,repeated.ProjectId);Assert.Equal(Environment.UserName,project.RequestedByUserId);
            var route="/api/operator/projects/"+project.ProjectId+"/host-projects";var hostRequest=Key();
            Assert.Equal(HttpStatusCode.Conflict,(await http.PostAsJsonAsync(route+"/claude",new{mode="native",workspacePath=node,requestId=hostRequest})).StatusCode);
            var boundResponse=await http.PostAsJsonAsync(route+"/claude",new{mode="folder",workspacePath=node,requestId=hostRequest});Assert.Equal(HttpStatusCode.OK,boundResponse.StatusCode);var bound=(await boundResponse.Content.ReadFromJsonAsync<HostProjectBinding>())!;Assert.Equal("folder-bound",bound.Status);
            Assert.Equal(HttpStatusCode.BadRequest,(await http.PostAsJsonAsync(route+"/arbitrary-executable",new{mode="native",workspacePath=node,requestId=Key()})).StatusCode);
            Assert.Empty(app.Services.GetRequiredService<ProjectPlanningConnectionStore>().List(project.ProjectId));Assert.Empty(app.Services.GetRequiredService<NativeDestinationStore>().Pending());
            var projects=app.Services.GetRequiredService<ICollaborationService>();var foreign=await projects.CreateProjectAsync(new("Foreign",CollaborationProjectKind.Research,"Fixture","another-user",Key(),"codex"));
            Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync("/api/operator/projects/"+foreign.ProjectId+"/host-projects")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await http.PostAsJsonAsync("/api/operator/projects/"+foreign.ProjectId+"/host-projects/claude",new{mode="folder",workspacePath=node,requestId=Key()})).StatusCode);
            var store=app.Services.GetRequiredService<HostProjectStore>();
            Assert.Single(store.List(project.ProjectId));Assert.Empty(store.List(foreign.ProjectId));

            var defaultRequest=new {mode="new",requestId=Key(),projectDefault=true};
            Assert.Equal(HttpStatusCode.BadRequest,(await http.PostAsJsonAsync(route+"/claude/chats",defaultRequest)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict,(await http.PostAsJsonAsync(route+"/codex/chats",defaultRequest)).StatusCode);
            var claim=store.Begin(project.ProjectId,"codex","native",node,Key());
            var codex=store.Complete(claim,"opened","Fixture Desktop folder-open receipt");
            store.RecordDefaultChat(codex,"original-session");
            store.RecordDefaultChat(codex,"unexpected-second-session");
            var chat=await http.PostAsJsonAsync(route+"/codex/chats",defaultRequest);
            Assert.Equal(HttpStatusCode.OK,chat.StatusCode);
            var receipt=await chat.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("interactive-chat",receipt.GetProperty("workflow").GetString());
            Assert.Equal("original-session",receipt.GetProperty("sessionId").GetString());
            Assert.Equal("original-session",store.List(project.ProjectId).Single(item=>item.Host=="codex").DefaultChatSessionId);
            Assert.Equal(HttpStatusCode.Forbidden,(await http.PostAsJsonAsync("/api/operator/projects/"+foreign.ProjectId+"/host-projects/codex/chats",defaultRequest)).StatusCode);
        }
        finally{await app.StopAsync();}
    }
    public void Dispose()
    {
        if(!Directory.Exists(_root))return;
        foreach(var file in Directory.EnumerateFiles(_root,"*.db",SearchOption.AllDirectories))
        {using var c=new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder{DataSource=Path.GetFullPath(file),Mode=Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,Pooling=true,DefaultTimeout=5}.ToString());Microsoft.Data.Sqlite.SqliteConnection.ClearPool(c);}
        Directory.Delete(_root,true);
    }
}
