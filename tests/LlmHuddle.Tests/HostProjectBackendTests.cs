using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;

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
    private HostProjectService Service(params IHostProjectAdapter[] adapters)=>new(Store(),new NativeDestinationStore(Path.Combine(_root,"native.db")),adapters,new WorkspaceConfig{ResolvedWorkspaceRoot=_root});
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
        Assert.True(Directory.Exists(folder));Assert.Equal("folder-bound",bound.Status);Assert.Null(bound.NativeProjectId);Assert.Equal("Project folder linked.",bound.Detail);
        var missingParent=Path.Combine(_root,"absent-parent","child");
        await Assert.ThrowsAsync<ArgumentException>(()=>service.CreateAsync(Project(),"claude","folder",missingParent,Key(),CancellationToken.None,true));Assert.False(Directory.Exists(Path.GetDirectoryName(missingParent)));
        var unsupported=Path.Combine(_root,"must-not-create");await Assert.ThrowsAsync<InvalidOperationException>(()=>service.CreateAsync(Project(),"claude","native",unsupported,Key(),CancellationToken.None,true));Assert.False(Directory.Exists(unsupported));
        var automatic=await service.CreateAsync(Project(),"claude","folder",null,Key(),CancellationToken.None,true);Assert.Equal(_root,Path.GetDirectoryName(automatic.WorkspacePath));Assert.True(Directory.Exists(automatic.WorkspacePath));
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANewClaudeProjectIsAChatInItsFolderThatOpensInTheApp(bool desktop)
    {
        Directory.CreateDirectory(_root);
        var service = Service(new ClaudeHostProjectAdapter(() => Fixture, () => desktop, ["--claude-project-fixture"]));
        var binding = await service.CreateAsync(Project(), "claude", "native", _root, Key(), CancellationToken.None);
        Assert.Equal("confirmed", binding.Status);
        Assert.Equal(Guid.Parse(binding.BindingId).ToString("D"), binding.DefaultThreadId);
        Assert.Equal(desktop, binding.Detail.Contains("open in the Claude app", StringComparison.Ordinal));
        var calls = File.ReadAllLines(Path.Combine(_root, "claude-calls.log")).Select(line => JsonSerializer.Deserialize<string[]>(line)!).ToArray();
        Assert.Equal(desktop ? 2 : 1, calls.Length);
        Assert.Equal(["--print", "--session-id", binding.DefaultThreadId!, "--name", "Example project"], calls[0][..5]);
        if (desktop) Assert.Equal(["--desktop", "--resume", binding.DefaultThreadId!], calls[1]);
    }
    [Fact]
    public async Task AProjectStillGetsItsFolderWhenClaudeCannotStartAChat()
    {
        Directory.CreateDirectory(_root); File.WriteAllText(Path.Combine(_root, "claude-signed-out"), "");
        var service = Service(new ClaudeHostProjectAdapter(() => Fixture, () => true, ["--claude-project-fixture"]));
        var binding = await service.CreateAsync(Project(), "claude", "native", _root, Key(), CancellationToken.None);
        Assert.Equal("folder-bound", binding.Status); Assert.Null(binding.DefaultThreadId); Assert.Contains("Run claude once", binding.Detail);
        Assert.Single(File.ReadAllLines(Path.Combine(_root, "claude-calls.log")));
    }
    [Fact]
    public void TheNewestClaudeCommandOfTheClaudeAppIsFound()
    {
        foreach (var version in new[] { "2.1.9", "2.1.10", "predownload-version" }) Directory.CreateDirectory(Path.Combine(_root, "claude_one", "claude-code", version, "build"));
        Assert.Equal(Path.Combine(_root, "claude_one", "claude-code", "2.1.10", "build", "claude.exe"), PtyManagedSessionManager.ClaudeAppCopies(_root).First());
        Assert.Empty(PtyManagedSessionManager.ClaudeAppCopies(Path.Combine(_root, "absent")));
    }
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "LlmHuddle.SessionFixture" + (OperatingSystem.IsWindows() ? ".exe" : ""));
    private sealed class Sessions:IManagedSessionManager
    {
        public int Starts;public NativeManagedLaunch? Purpose;public string? Workspace;public string? NativeId;
        public Task<ManagedSessionInfo> StartNativeAsync(string owner,NativeManagedLaunch purpose,string workspace,string? nativeId,string name,string requestId,int columns=100,int rows=30,CancellationToken ct=default,string? agentId=null,string? projectId=null)
        {Starts++;Purpose=purpose;Workspace=workspace;NativeId=nativeId;return Task.FromResult(new ManagedSessionInfo("fixture-agy-session",owner,"antigravity","Antigravity",name,workspace,ManagedSessionState.Running,columns,rows,123,null,DateTimeOffset.UtcNow,null,0,0));}
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
        public Task<IReadOnlyList<ManagedProviderInfo>> ListProvidersAsync(string owner,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<IReadOnlyList<ManagedSessionInfo>> ListAsync(string owner,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<ManagedSessionInfo?> GetAsync(string owner,string id,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<ManagedSessionInfo> StartAsync(string owner,string provider,string name,string request,int columns=100,int rows=30,CancellationToken ct=default,string? agentId=null,string? projectId=null,string? workspace=null)=>throw new NotSupportedException();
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
        Assert.Equal(NativeManagedLaunch.AntigravityProjectNew,sessions.Purpose);Assert.Null(sessions.NativeId);Assert.Equal(_root,sessions.Workspace);Assert.Equal(1,sessions.Starts);
        Assert.Equal("opened",result.Status);Assert.Null(result.NativeProjectId);Assert.Equal("fixture-agy-session",result.ManagedSessionId);
        await service.CreateAsync(project,"antigravity","native",_root,Key(),CancellationToken.None);Assert.Equal(1,sessions.Starts);
        var missing=Service(new AntigravityHostProjectAdapter(sessions,installedOverride:false));await Assert.ThrowsAsync<InvalidOperationException>(()=>missing.CreateAsync(Project(),"antigravity","native",_root,Key(),CancellationToken.None));Assert.Equal(1,sessions.Starts);
    }
    [Fact]
    public void AntigravityLinksOnlyOneMarkedChatInAnOrdinaryProjectWithTheExactFolder()
    {
        var workspace = Path.Combine(_root, "shared folder");
        var configs = Directory.CreateDirectory(Path.Combine(_root, "config", "projects")).FullName;
        var index = Directory.CreateDirectory(Path.Combine(_root, "antigravity")).FullName;
        var binding = Store().Begin("p", "antigravity", "native", workspace, Key()).Binding;
        var launch = PtyManagedSessionManager.NativeArguments(NativeManagedLaunch.AntigravityProjectNew, null, "host-project-" + binding.BindingId);
        Assert.StartsWith("Huddle setup " + binding.BindingId + ".", launch[2]);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {DataSource=Path.Combine(index,"conversation_summaries.db"), Pooling=false}.ToString());
        db.Open();
        using var schema = db.CreateCommand();
        schema.CommandText = "CREATE TABLE conversation_summaries(project_id,conversation_id); CREATE TABLE conversations_fts(conversation_id,user_body)";
        schema.ExecuteNonQuery();
        string AddProject(string path, bool sidecar=false, bool git=false)
        {
            var id = Guid.NewGuid().ToString();
            var folder = new {folderUri=new Uri(path).AbsoluteUri};
            object resource = git ? new {gitFolder=folder} : folder;
            var config = new Dictionary<string,object> {["id"]=id, ["name"]="Original", ["projectResources"]=new {resources=new[]{resource}}};
            if (sidecar) config["sidecar"] = new {sidecarId="helper"};
            File.WriteAllText(Path.Combine(configs,id+".json"),JsonSerializer.Serialize(config));
            return id;
        }
        string AddChat(string project, string prompt)
        {
            var chat = Guid.NewGuid().ToString();
            using var cmd = db.CreateCommand();
            cmd.CommandText="INSERT INTO conversation_summaries VALUES($p,$c); INSERT INTO conversations_fts VALUES($c,$text)";
            cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$c",chat);cmd.Parameters.AddWithValue("$text",prompt);
            cmd.ExecuteNonQuery();return chat;
        }
        AddChat(AddProject(workspace,true),launch[2]);
        AddChat(AddProject(workspace+"-other"),launch[2]);
        var original=AddProject(workspace,git:true);
        Assert.Equal(original,AntigravityDesktopIndex.ExistingProject(workspace,"Original",_root));
        var reused = PtyManagedSessionManager.NativeArguments(NativeManagedLaunch.AntigravityChatNew, original, "host-project-" + binding.BindingId);
        Assert.Equal(new[]{"--project="+original,"--prompt-interactive",launch[2]},reused);
        AddChat(original,"An unrelated chat");
        Assert.Null(AntigravityDesktopIndex.FindDefault(binding,_root));
        var chat=AddChat(original,launch[2]);
        Assert.Equal((original,chat),AntigravityDesktopIndex.FindDefault(binding,_root));
        AddChat(original,launch[2]);
        Assert.Null(AntigravityDesktopIndex.FindDefault(binding,_root));
    }

    [Fact]
    public async Task AntigravityExistingChatResumesTheSelectedIdWithoutCreatingAProject()
    {
        Directory.CreateDirectory(_root);
        var sessions = new Sessions();
        var service = Service(new AntigravityHostProjectAdapter(sessions, installedOverride: true));
        var project = Project();
        var thread = Guid.NewGuid().ToString();
        var request = Key();
        var binding = await service.CreateAsync(project, "antigravity", "existing", null, request, CancellationToken.None, threadId: thread);
        Assert.Equal(thread, binding.SelectedThreadId);
        Assert.Equal(thread, sessions.NativeId);
        Assert.Equal(NativeManagedLaunch.AntigravityChatResume, sessions.Purpose);
        await service.CreateAsync(project, "antigravity", "existing", null, request, CancellationToken.None, threadId: thread);
        Assert.Equal(1, sessions.Starts);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(project, "antigravity", "existing",
            null, request, CancellationToken.None, threadId: Guid.NewGuid().ToString()));
    }
    [Fact]
    public void UpgradingAnExistingBindingClaimsOneNewProjectAndPreservesTheOldTerminal()
    {
        var store = Store();
        var binding = store.Complete(store.Begin("p", "codex", "native", _root, Key()), "opened", "Folder opened");
        store.RecordDefaultChat(binding, "previous-terminal");
        var upgrade = store.ClaimCodexUpgrade("p");
        Assert.NotNull(upgrade.Claim);
        Assert.Null(Store().ClaimCodexUpgrade("p").Claim);
        var thread = Guid.NewGuid().ToString();
        store.Complete(upgrade, "confirmed", "Ready", "project-id", defaultThreadId: thread);
        var repeated = Store().ClaimCodexUpgrade("p");
        Assert.Null(repeated.Claim);
        Assert.Equal(thread, repeated.Binding.DefaultThreadId);
        Assert.Equal("previous-terminal", repeated.Binding.DefaultChatSessionId);
    }
    [Theory]
    [InlineData("native")]
    [InlineData("existing")]
    [InlineData("move")]
    public async Task CodexUsesExactProjectAndChatWithoutStartingAModelTurn(string mode)
    {
        var thread = Guid.NewGuid().ToString();
        var binding = new HostProjectBinding(Key(), "project", "codex", mode, "requested", null, _root, "",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow) { SelectedThreadId = mode == "native" ? null : thread };
        var responses = new List<object> { new {} };
        if (mode != "native") responses.Add(new { thread = new { id = thread } });
        if (mode != "existing")
        {
            responses.Add(new { project = new { id = "native-project" } });
            if (mode == "native") responses.Add(new { thread = new { id = thread, projectId = "native-project" } });
            responses.Add(mode == "move" ? new { thread = new { id = thread, projectId = "native-project" } } : (object)new {});
        }
        var input = string.Join("\n", responses.Select((result, index) => JsonSerializer.Serialize(new { id = index + 1, result })));
        using var sent = new StringWriter();
        var receipt = await CodexHostProjectAdapter.ConfigureAsync(binding, "Example", new CodexConnection(new StringReader(input), sent, CancellationToken.None));
        Assert.Equal("confirmed", receipt.Status);
        Assert.Equal(thread, receipt.DefaultThreadId);
        Assert.Equal(mode == "existing" ? null : "native-project", receipt.NativeProjectId);
        var calls = sent.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        var methods = calls.Select(call => call.GetProperty("method").GetString()).ToArray();
        Assert.Equal(mode == "native", methods.Contains("thread/start"));
        Assert.Equal(mode == "move", methods.Contains("thread/metadata/update"));
        Assert.Equal(mode != "existing", methods.Contains("project/create"));
        Assert.DoesNotContain("turn/start", methods);
        if (mode == "move") Assert.Equal(thread, calls[^1].GetProperty("params").GetProperty("threadId").GetString());
    }
    [Fact]
    public async Task OwnerProjectCreationAndHostBindingStaySeparateIdempotentAndAuthenticated()
    {
        var node=Path.Combine(_root,"node");Directory.CreateDirectory(node);
        await using var app=HuddleServer.BuildWebApplication(new WorkspaceConfig{ResolvedWorkspaceRoot=node},"http://127.0.0.1:0",securityOptions: new("fixture-signing"));await app.StartAsync();
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http=new HttpClient{BaseAddress=new(address)};http.DefaultRequestHeaders.Add("Origin",address);
            var request=Key();Assert.Equal(HttpStatusCode.Forbidden,(await http.PostAsJsonAsync("/api/operator/projects",new{name="Example",requestId=request})).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync("/api/operator/native-project-hosts")).StatusCode);
            http.DefaultRequestHeaders.Add("X-Huddle-Desktop","1");
            var response=await http.PostAsJsonAsync("/api/operator/projects",new{name="Example",requestId=request});Assert.Equal(HttpStatusCode.OK,response.StatusCode);var project=(await response.Content.ReadFromJsonAsync<CollaborationProject>(LlmHuddle.Infrastructure.HuddleJson.Options))!;
            var repeated=(await (await http.PostAsJsonAsync("/api/operator/projects",new{name="Example",requestId=request})).Content.ReadFromJsonAsync<CollaborationProject>(LlmHuddle.Infrastructure.HuddleJson.Options))!;Assert.Equal(project.ProjectId,repeated.ProjectId);Assert.Equal(Environment.UserName,project.RequestedByUserId);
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
