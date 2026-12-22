using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Tests;

[Collection("Managed terminal environment")]
public sealed class NativeProjectChatTests
{
    private static string Id()=>Guid.NewGuid().ToString("N");
    [Fact]
    public void NativeMetadataUsesExactFolderTitleAndBoundedLabeledPreviewWithoutTranscripts()
    {
        var root=Directory.CreateTempSubdirectory("chat-metadata-").FullName;
        try
        {
            var sessions=Directory.CreateDirectory(Path.Combine(root,"sessions")).FullName;var workspace=Directory.CreateDirectory(Path.Combine(root,"project")).FullName;
            var ours=Guid.NewGuid().ToString("D");var other=Guid.NewGuid().ToString("D");
            using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(root,"state_5.sqlite"),Pooling=false}.ToString()))
            {
                db.Open();using var cmd=db.CreateCommand();cmd.CommandText="CREATE TABLE threads(id TEXT,cwd TEXT,title TEXT,updated_at INTEGER,archived INTEGER,first_user_message TEXT); INSERT INTO threads VALUES($id,$cwd,'Human title',1795778901,0,$preview),($other,'/unrelated','PRIVATE_UNRELATED',1795778901,0,'SECRET');";
                cmd.Parameters.AddWithValue("$id",ours);cmd.Parameters.AddWithValue("$other",other);cmd.Parameters.AddWithValue("$cwd",workspace);cmd.Parameters.AddWithValue("$preview",new string('P',400)+"PRIVATE_TRANSCRIPT");cmd.ExecuteNonQuery();
            }
            var choice=Assert.Single(NativeChatMetadataCatalog.List("codex",sessions,workspace));
            Assert.Equal(ours,choice.NativeId);Assert.Equal("Human title",choice.Title);Assert.Null(choice.Summary);
            Assert.Equal(180,choice.Preview!.Length);Assert.Equal("metadata-preview",choice.DescriptionKind);Assert.Equal("codex-native-state-database",choice.Provenance);
            Assert.DoesNotContain("PRIVATE_",JsonSerializer.Serialize(choice));
            var claude=Directory.CreateDirectory(Path.Combine(root,"claude")).FullName;
            File.WriteAllText(Path.Combine(claude,ours+".jsonl"),JsonSerializer.Serialize(new{sessionId=ours,cwd=workspace,message=new {content="RAW_PRIVATE_TRANSCRIPT"}})+"\n"+
                string.Concat(Enumerable.Repeat("{\"type\":\"user\",\"message\":\"PRIVATE_TRANSCRIPT\"}\n",40))+
                JsonSerializer.Serialize(new{type="custom-title",sessionId=ours,customTitle="Late native title"})+"\n");
            File.WriteAllText(Path.Combine(claude,"sessions-index.json"),JsonSerializer.Serialize(new{entries=new[]{new {sessionId=ours,summary="Native summary",firstPrompt="Metadata preview",modified="2026-11-27T10:00:00Z"}}}));
            var indexed=Assert.Single(NativeChatMetadataCatalog.List("claude",claude,workspace));
            Assert.Equal("Native summary",indexed.Summary);Assert.Null(indexed.Preview);Assert.Equal("host-summary",indexed.DescriptionKind);
            Assert.Equal("Late native title",indexed.Title);
            Assert.DoesNotContain("RAW_PRIVATE",JsonSerializer.Serialize(indexed));
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public async Task RealNativeResumeHasNoPromptUsesSelectedFolderAndDeduplicatesConcurrentOpen()
    {
        var root=Directory.CreateTempSubdirectory("native-interactive-").FullName;
        try
        {
            var folder=Directory.CreateDirectory(Path.Combine(root,"selected")).FullName;
            await using var manager=new PtyManagedSessionManager(root,"owner",[new("codex","Fixture native CLI",PtyManagedSessionManager.ResolveExecutable("dotnet")!,[typeof(FixtureAnchor).Assembly.Location,"--native-chat-fixture"])]);
            var id=Guid.NewGuid().ToString("D");
            var opened=await Task.WhenAll(manager.StartNativeAsync("owner",NativeManagedLaunch.CodexChatResume,folder,id,"Resume",Id()),manager.StartNativeAsync("owner",NativeManagedLaunch.CodexChatResume,folder,id,"Resume",Id()));
            Assert.Equal(opened[0].SessionId,opened[1].SessionId);Assert.Equal(folder,opened[0].Workspace);Assert.Equal(id,opened[0].NativeChatId);
            var text="";using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while(!text.Contains("NATIVE_CWD="+folder,StringComparison.Ordinal)){text=(await manager.ReadOutputAsync("owner",opened[0].SessionId,ct:deadline.Token)).Text;await Task.Delay(25,deadline.Token);}
            Assert.Contains("NATIVE_ARGS=[\"resume\",\""+id+"\"]",text);
            Assert.Single(await manager.ListAsync("owner"));
            await manager.StopAsync("owner",opened[0].SessionId,Id());
            Assert.Equal(new[]{"--new-project","--prompt-interactive","This is the default Huddle project chat. Reply Ready and wait for an approved assignment."},PtyManagedSessionManager.NativeArguments(NativeManagedLaunch.AntigravityProjectNew,null));
            Assert.Equal(new[]{"--conversation="+id},PtyManagedSessionManager.NativeArguments(NativeManagedLaunch.AntigravityChatResume,id));
            Assert.Equal(new[]{"--project=native-project","--prompt-interactive","This is a new Huddle project chat. Reply Ready and wait for an approved assignment."},PtyManagedSessionManager.NativeArguments(NativeManagedLaunch.AntigravityChatNew,"native-project"));
            Assert.Empty(PtyManagedSessionManager.NativeArguments(NativeManagedLaunch.AntigravityChatNew,null));
            Assert.Empty(PtyManagedSessionManager.NativeArguments(NativeManagedLaunch.ClaudeChatNew,null));
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public async Task OwnerPickerStartsRealNewTerminalAndRejectsForeignOrUnverifiedChoices()
    {
        var root=Directory.CreateTempSubdirectory("chat-picker-http-").FullName;
        var priorCodexHome=Environment.GetEnvironmentVariable("CODEX_HOME");
        Environment.SetEnvironmentVariable("CODEX_HOME",Path.Combine(root,"native-codex"));
        var config=new WorkspaceConfig{ResolvedWorkspaceRoot=root,Profiles=[],KeepTerminalsRunning=false};config.ManagedCliProviders.Clear();
        config.ManagedCliProviders.Add(new("codex","Fixture native CLI",PtyManagedSessionManager.ResolveExecutable("dotnet")!,[typeof(FixtureAnchor).Assembly.Location,"--native-chat-fixture"]));
        await using var app=HuddleServer.BuildWebApplication(config,"http://127.0.0.1:0",securityOptions: new("owner"));
        try
        {
            await app.StartAsync();using var client=new HttpClient{BaseAddress=new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())};
            var projects=app.Services.GetRequiredService<ICollaborationService>();var project=await projects.CreateProjectAsync(new("Project",CollaborationProjectKind.Research,"Picker",Environment.UserName,Id(),"codex"));
            var foreign=await projects.CreateProjectAsync(new("Other",CollaborationProjectKind.Research,"Foreign","another-owner",Id(),"codex"));
            var folder=Directory.CreateDirectory(Path.Combine(root,"selected")).FullName;
            app.Services.GetRequiredService<NativeDestinationStore>().SetProjectWorkingFolder(project.ProjectId,folder);
            var nativeId=Guid.NewGuid().ToString("D");var nativeSessions=Directory.CreateDirectory(Path.Combine(root,"native-codex","sessions")).FullName;
            File.WriteAllText(Path.Combine(nativeSessions,nativeId+".jsonl"),JsonSerializer.Serialize(new{type="session_meta",payload=new{id=nativeId,cwd=folder,title="Verified existing chat"}})+"\n");
            var route=$"/api/operator/projects/{project.ProjectId}/host-projects/codex/chats";
            Assert.Equal(HttpStatusCode.Unauthorized,(await client.GetAsync(route)).StatusCode);
            client.DefaultRequestHeaders.Authorization=new("Bearer","owner");
            using var listed=JsonDocument.Parse(await client.GetStringAsync(route));Assert.True(listed.RootElement.GetProperty("canStartNew").GetBoolean());
            Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync($"/api/operator/projects/{foreign.ProjectId}/host-projects/codex/chats")).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict,(await client.PostAsJsonAsync(route,new{mode="existing",nativeId=Guid.NewGuid().ToString("D"),requestId=Id()})).StatusCode);
            var request=new{mode="new",requestId=Id()};using var response=await client.PostAsJsonAsync(route,request);response.EnsureSuccessStatusCode();
            using var opened=JsonDocument.Parse(await response.Content.ReadAsStringAsync());var session=opened.RootElement.GetProperty("sessionId").GetString()!;
            Assert.Equal("interactive-chat",opened.RootElement.GetProperty("workflow").GetString());
            using var retry=await client.PostAsJsonAsync(route,request);using var repeated=JsonDocument.Parse(await retry.Content.ReadAsStringAsync());Assert.Equal(session,repeated.RootElement.GetProperty("sessionId").GetString());
            Assert.Empty(app.Services.GetRequiredService<ProjectPlanningConnectionStore>().List(project.ProjectId));
            Assert.Empty(app.Services.GetRequiredService<NativeDestinationStore>().CurrentProjectDefaults(project.ProjectId,["codex"]));
            using var resume=await client.PostAsJsonAsync(route,new{mode="existing",nativeId,requestId=Id()});resume.EnsureSuccessStatusCode();
            using var resumed=JsonDocument.Parse(await resume.Content.ReadAsStringAsync());var resumedId=resumed.RootElement.GetProperty("sessionId").GetString()!;
            var selected=await app.Services.GetRequiredService<IManagedSessionManager>().GetAsync(Environment.UserName,resumedId);
            Assert.Equal(nativeId,selected!.NativeChatId);Assert.Equal(folder,selected.Workspace);
            await app.Services.GetRequiredService<IManagedSessionManager>().StopAsync(Environment.UserName,resumedId,Id());
            await app.Services.GetRequiredService<IManagedSessionManager>().StopAsync(Environment.UserName,session,Id());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME",priorCodexHome);
            await app.StopAsync();await app.DisposeAsync();using var pool=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(root,".llm-huddle","collaboration.db"),Mode=SqliteOpenMode.ReadWriteCreate,Pooling=true,DefaultTimeout=5}.ToString());SqliteConnection.ClearPool(pool);Directory.Delete(root,true);
        }
    }
}
