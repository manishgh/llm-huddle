using System.Text.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.Data.Sqlite;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.McpTools;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Tests;

public sealed class AntigravityPlanningRecoveryTests
{
    private static string Id()=>Guid.NewGuid().ToString("N");
    [Fact]
    public async Task ApprovedHuddleRecoversLegacyConfirmationAndRequestChangesWakesRecoveredChatWithoutPingOrCreation()
    {
        var root=Directory.CreateTempSubdirectory("recovery-mcp-").FullName;
        const string key="disposable-recovery-key";
        await using var app=RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse("memory://recover-"+Id()),new RelayWorkspaceConfig{ResolvedWorkspaceRoot=root,Profiles=[]},"http://127.0.0.1:0",securityOptions:new("bus",key));
        Task<int>? run=null;using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await app.StartAsync();var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()+"/mcp";
            var project=await app.Services.GetRequiredService<ICollaborationService>().CreateProjectAsync(new("News",CollaborationProjectKind.Research,"Recovery",Environment.UserName,Id(),"carbon"));
            var plans=app.Services.GetRequiredService<PlanningHuddleStore>();var plan=plans.Create(project.ProjectId,"Original goal",["carbon","claude"],Id());
            var delivery=plans.ClaimWake("carbon",plan.HuddleId,1,Id(),"antigravity");
            var receipt=plans.CompleteWake("carbon",plan.HuddleId,1,delivery.Receipt.RequestId,"antigravity",delivery.Lease,"accepted");
            foreach(var agent in new[]{"carbon","claude"})plan=plans.ProposeRole(agent,plan.HuddleId,plan.Revision,"Role","Contribution",Id());
            foreach(var agent in new[]{"carbon","claude"})plan=plans.Accept(agent,plan.HuddleId,plan.Revision,Id());
            plan=plans.Approve(project.ProjectId,plan.HuddleId,plan.Revision,Id());
            var database=Path.Combine(root,".llm-huddle","project-planning.db");var connections=new ProjectPlanningConnectionStore(database);
            var binding=connections.Set(project.ProjectId,"carbon","antigravity",root,true);var claim=connections.ClaimNativeChat(binding.ConnectionId,binding.Generation)!;
            connections.CompleteNativeChat(binding.ConnectionId,binding.Generation,claim,null,false);
            // Simulate the pre-marker production claim without altering any native-creation state.
            using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=database,Pooling=false}.ToString()))
            {db.Open();using var cmd=db.CreateCommand();cmd.CommandText="DELETE FROM project_planning_creation_prompts WHERE connection=$id";cmd.Parameters.AddWithValue("$id",binding.ConnectionId);cmd.ExecuteNonQuery();}
            var data=Directory.CreateDirectory(Path.Combine(root,"sidecar","data")).FullName;
            var events=Directory.CreateDirectory(Path.Combine(root,"sidecar","events")).FullName;
            var native=Guid.NewGuid().ToString("D");
            File.WriteAllText(Path.Combine(events,"native.json"),JsonSerializer.Serialize(new {timestampMs=receipt.UpdatedAtUtc.ToUnixTimeMilliseconds().ToString(),
                commandInvocationTimestampMs=receipt.UpdatedAtUtc.AddDays(-3).ToUnixTimeMilliseconds().ToString(),error="",payload=new {newConversation=new {
                    prompt=AntigravityPlanningRecovery.LegacyPrompt(project.ProjectId,plan.HuddleId,1),conversationId=native}}}));
            var output=Path.Combine(root,"native-argv.jsonl");
            var runtime=new AntigravityPlanningWake.WakeRuntimeOptions(CollaborationActor.IssueAgentToken("carbon",key),data,
                new(PtyManagedSessionManager.ResolveExecutable("dotnet")!,[typeof(FixtureAnchor).Assembly.Location,"--antigravity-planning-fixture",output]));
            run=AntigravityPlanningBridge.RunAsync(root,address,project.ProjectId,stop.Token,runtime);
            async Task Until(Func<bool> condition){while(!condition())await Task.Delay(25,stop.Token);}
            await Until(()=>connections.Find(binding.ConnectionId)!.NativeId==native);
            Assert.False(File.Exists(output));
            var presence=app.Services.GetRequiredService<PlanningListenerPresence>();
            await Until(()=>presence.IsListening("carbon",project.ProjectId));
            plan=plans.RequestChanges(project.ProjectId,plan.HuddleId,plan.Revision,"Clarify the plan",Id());
            string? completedLine=null;
            await Until(()=>{
                try
                {
                    using var file=new FileStream(output,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
                    using var reader=new StreamReader(file);
                    var contents=reader.ReadToEnd();
                    if(!contents.EndsWith('\n'))return false;
                    completedLine=Assert.Single(contents.Split('\n',StringSplitOptions.RemoveEmptyEntries));
                    return true;
                }
                catch(IOException){return false;}
            });
            using var sent=JsonDocument.Parse(completedLine!);
            Assert.Equal("send-message",sent.RootElement.GetProperty("arguments")[0].GetString());
            Assert.Equal(native,sent.RootElement.GetProperty("arguments")[1].GetString());
            Assert.Contains(AntigravityPlanningWake.Invitation(plan.HuddleId,plan.Revision),sent.RootElement.GetProperty("arguments")[2].GetString());
            stop.Cancel();Assert.Equal(0,await run.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            stop.Cancel();if(run is not null)await run.WaitAsync(TimeSpan.FromSeconds(5));
            await app.StopAsync();
            await app.DisposeAsync();
            using var pool=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(root,".llm-huddle","collaboration.db"),Mode=SqliteOpenMode.ReadWriteCreate,Pooling=true,DefaultTimeout=5}.ToString());SqliteConnection.ClearPool(pool);Directory.Delete(root,true);
        }
    }
    private sealed class Fixture:IDisposable
    {
        internal readonly string Root=Directory.CreateTempSubdirectory("ag-recovery-").FullName;
        internal string Data=>Path.Combine(Root,"sidecar","data");internal string Events=>Path.Combine(Root,"sidecar","events");
        internal readonly DateTimeOffset Now=DateTimeOffset.UtcNow;
        internal ProjectPlanningConnectionStore Store;internal ProjectPlanningConnection Binding;internal string Claim;
        internal PlanningWakeReceipt Receipt;
        internal Fixture()
        {
            Directory.CreateDirectory(Data);Directory.CreateDirectory(Events);
            Store=new(Path.Combine(Root,"connections.db"));Binding=Store.Set("news","carbon","antigravity",Root,true);
            Claim=Store.ClaimNativeChat(Binding.ConnectionId,Binding.Generation)!;
            Store.CompleteNativeChat(Binding.ConnectionId,Binding.Generation,Claim,null,false);
            Receipt=new(Id(),"carbon",1,Id(),"antigravity","accepted",Now);
        }
        internal string Prompt(bool legacy=false)=>legacy?AntigravityPlanningRecovery.LegacyPrompt(Binding.ProjectId,Receipt.HuddleId,Receipt.Revision):AntigravityPlanningBridge.CreationPrompt(Binding,Claim,Receipt.HuddleId,Receipt.Revision);
        internal void Event(string native,string? prompt=null,string name="event.json",DateTimeOffset? completion=null,string error="")
        {
            File.WriteAllText(Path.Combine(Events,name),JsonSerializer.Serialize(new {
                timestampMs=(completion??Now).ToUnixTimeMilliseconds().ToString(),commandInvocationTimestampMs=Now.AddDays(-4).ToUnixTimeMilliseconds().ToString(),error,
                payload=new {newConversation=new {prompt=prompt??Prompt(),conversationId=native}}}));
        }
        internal RecoveredPlanningChat? Find(bool legacy=false)=>AntigravityPlanningRecovery.Find(Data,Binding,Claim,[Receipt],Now,legacy);
        public void Dispose()=>Directory.Delete(Root,true);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UniqueTimelyScopedEventRecoversExistingClaimWithoutCreationOrRebinding(bool legacy)
    {
        using var f=new Fixture();var native=Guid.NewGuid().ToString("D");f.Event(native,f.Prompt(legacy));
        var found=f.Find(legacy);Assert.NotNull(found);Assert.Equal(native,found.NativeId);
        Assert.False(f.Store.RecoverNativeChat(f.Binding.ConnectionId,f.Binding.Generation,Id(),native));
        Assert.True(f.Store.RecoverNativeChat(f.Binding.ConnectionId,f.Binding.Generation,f.Claim,found.NativeId));
        Assert.Equal(native,f.Store.Find(f.Binding.ConnectionId)!.NativeId);
        Assert.False(f.Store.RecoverNativeChat(f.Binding.ConnectionId,f.Binding.Generation,f.Claim,Guid.NewGuid().ToString("D")));
        Assert.Null(f.Store.ClaimNativeChat(f.Binding.ConnectionId,f.Binding.Generation));
    }
    [Fact]
    public void RejectsWrongScopeStaleReceiptErrorsMalformedAmbiguousAndMarkerlessNewClaim()
    {
        using var f=new Fixture();var native=Guid.NewGuid().ToString("D");
        f.Event(native,f.Prompt(true));Assert.Null(f.Find());
        f.Event(native,f.Prompt()+" altered");Assert.Null(f.Find());
        f.Event(native,completion:f.Now.AddMinutes(-3));Assert.Null(f.Find());
        f.Event(native,error:"host failed");Assert.Null(f.Find());
        f.Event(native);Assert.Null(AntigravityPlanningRecovery.Find(f.Data,f.Binding,f.Claim,[f.Receipt with {AgentId="outsider"}],f.Now));
        f.Event(native);f.Event(Guid.NewGuid().ToString("D"),name:"conflict.json");Assert.Null(f.Find());
        File.Delete(Path.Combine(f.Events,"conflict.json"));File.WriteAllText(Path.Combine(f.Events,"bad.json"),"{");Assert.Null(f.Find());
        File.Delete(Path.Combine(f.Events,"bad.json"));f.Event("not-a-uuid");Assert.Null(f.Find());
    }
    [Fact]
    public void GenerationChangeOrRevocationCannotAttachOldConfirmedNativeChat()
    {
        using var f=new Fixture();var native=Guid.NewGuid().ToString("D");f.Event(native);
        Assert.NotNull(f.Find());f.Store.Set("news","carbon","antigravity",f.Root,false);
        Assert.False(f.Store.RecoverNativeChat(f.Binding.ConnectionId,f.Binding.Generation,f.Claim,native));
        var next=f.Store.Set("news","carbon","antigravity",f.Root,true);
        Assert.Null(f.Store.PendingNativeChatRecoveryClaim(next.ConnectionId,next.Generation));
        Assert.False(f.Store.RecoverNativeChat(next.ConnectionId,next.Generation,f.Claim,native));
        Assert.Null(f.Store.Find(next.ConnectionId)!.NativeId);
    }
    [Fact]
    public void RejectsLinkedOrUnboundedHostFiles()
    {
        using var f=new Fixture();f.Event(Guid.NewGuid().ToString("D"));
        File.WriteAllText(Path.Combine(f.Events,"large.json"),new string(' ',262145));Assert.Null(f.Find());
        File.Delete(Path.Combine(f.Events,"large.json"));
        var target=Path.Combine(f.Root,"outside.json");File.Copy(Path.Combine(f.Events,"event.json"),target);
        try{File.CreateSymbolicLink(Path.Combine(f.Events,"link.json"),target);Assert.Null(f.Find());}
        catch(Exception ex)when(ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException){}
        Assert.Null(AntigravityPlanningRecovery.Find(Path.Combine(f.Root,"wrong-data"),f.Binding,f.Claim,[f.Receipt],f.Now));
    }
}
