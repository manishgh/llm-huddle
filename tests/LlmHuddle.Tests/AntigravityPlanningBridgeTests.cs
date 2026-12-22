using System.Text.Json;
using LlmHuddle.Cli.McpTools;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Http;

namespace LlmHuddle.Tests;

public sealed class AntigravityPlanningBridgeTests
{
    private static string Id()=>Guid.NewGuid().ToString("N");
    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public async Task UnconfirmedCreationNeverDuplicatesAndPeerRevisionBeforeCreateUsesFreshPlan(bool revise,bool revokeBeforeCreate)
    {
        var root=Directory.CreateTempSubdirectory("bridge-claim-").FullName;
        try
        {
            var connections=new ProjectPlanningConnectionStore(Path.Combine(root,"connections.db"));
            var binding=connections.Set("news","carbon","antigravity",root,true);
            var plans=new PlanningHuddleStore(Path.Combine(root,"plans.db"));
            var plan=plans.Create("news","Goal",["carbon","claude"],Id());
            var context=new HttpContextAccessor{HttpContext=new DefaultHttpContext()};context.HttpContext.Items[CollaborationActor.AgentItemKey]="carbon";
            var tools=new PlanningHuddleTools(plans,new CollaborationActor(context,new(),requireHttpAgent:true),new PlanningListenerPresence());
            var reads=0;var creates=0;var wakes=0;var requestedRevision=0;
            async Task<JsonElement> Tool(string name,object arguments,CancellationToken ct)
            {
                var input=JsonSerializer.SerializeToElement(arguments);string Text(string key)=>input.GetProperty(key).GetString()!;
                string result;
                if(name=="huddle_plan_wait")result=await tools.WaitAsync(timeoutSeconds:0,projectId:"news",ct:ct);
                else if(name=="huddle_plan_read")
                {
                    if(++reads==2&&revise)plan=plans.ProposeRole("claude",plan.HuddleId,plan.Revision,"Reviewer","Check choices",Id());
                    if(reads==2&&revokeBeforeCreate)connections.Set("news","carbon","antigravity",root,false);
                    result=tools.Read(Text("huddleId"),compact:input.GetProperty("compact").GetBoolean());
                }
                else result=tools.Delivery(Text("huddleId"),input.GetProperty("expectedRevision").GetInt32(),Text("requestId"),Text("mode"),Text("status"),input.TryGetProperty("lease",out var lease)?lease.GetString():null);
                return JsonSerializer.Deserialize<JsonElement>(result);
            }
            Task<NativeDispatchResult> Create(ProjectPlanningConnection b,string instruction,CancellationToken ct)
            {creates++;requestedRevision=plan.Revision;Assert.Contains(AntigravityPlanningWake.Invitation(plan.HuddleId,plan.Revision),instruction);return Task.FromResult(new NativeDispatchResult(true,null,"Accepted without confirmed ID"));}
            Task<int> Wake(ProjectPlanningConnection b,string native,CancellationToken ct){wakes++;return Task.FromResult(0);}
            await AntigravityPlanningBridge.RunConnectionAsync(connections,binding,"carbon",Tool,Create,Wake,default);
            if(revokeBeforeCreate)
            {
                Assert.Equal(0,creates);
                binding=connections.Set("news","carbon","antigravity",root,true);
                await AntigravityPlanningBridge.RunConnectionAsync(connections,binding,"carbon",Tool,Create,Wake,default);
            }
            await AntigravityPlanningBridge.RunConnectionAsync(connections,binding,"carbon",Tool,Create,Wake,default);
            Assert.Equal(1,creates);Assert.Equal(0,wakes);Assert.Equal(revise?2:1,requestedRevision);
            Assert.Equal("uncertain",connections.Find(binding.ConnectionId)!.Status);
            Assert.Null(connections.Find(binding.ConnectionId)!.NativeId);
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public async Task AuthenticatedIndependentSidecarIsIdleThenCreatesSeparateProjectChatAndStopsOnRevocation()
    {
        var root=Directory.CreateTempSubdirectory("planning-bridge-").FullName;
        const string key="disposable-bridge-owner";
        await using var app=HuddleServer.BuildWebApplication(new WorkspaceConfig{ResolvedWorkspaceRoot=root,Profiles=[]},"http://127.0.0.1:0",securityOptions: new(key));
        Task<int>? bridge=null;using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await app.StartAsync();var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()+"/mcp";
            var project=await app.Services.GetRequiredService<ICollaborationService>().CreateProjectAsync(new("News",CollaborationProjectKind.Research,"New dedicated planning",Environment.UserName,Id(),"carbon"));
            var connections=new ProjectPlanningConnectionStore(Path.Combine(root,".llm-huddle","project-planning.db"));
            var binding=connections.Set(project.ProjectId,"carbon","antigravity",root,true);
            var ignored=connections.Set("influence","carbon","antigravity",root,true);
            var output=Path.Combine(root,"native-argv.jsonl");
            var runtime=new AntigravityPlanningWake.WakeRuntimeOptions(CollaborationActor.IssueAgentToken("carbon",key),Path.Combine(root,"sidecar-data"),
                new(PtyManagedSessionManager.ResolveExecutable("dotnet")!,[typeof(FixtureAnchor).Assembly.Location,"--antigravity-planning-fixture",output]));
            Assert.Equal(1,await AntigravityPlanningBridge.RunAsync(root,address,project.ProjectId,stop.Token,
                runtime with {ScopedToken=CollaborationActor.IssueAgentToken("carbon","wrong-disposable-key")}));
            Assert.False(connections.Find(binding.ConnectionId)!.Ready);Assert.False(File.Exists(output));
            bridge=AntigravityPlanningBridge.RunAsync(root,address,project.ProjectId,stop.Token,runtime);
            var presence=app.Services.GetRequiredService<PlanningListenerPresence>();
            await Until(()=>connections.Find(binding.ConnectionId)!.Ready&&presence.IsListening("carbon",project.ProjectId),stop.Token);
            Assert.False(File.Exists(output));Assert.False(connections.Find(ignored.ConnectionId)!.Ready);
            var plans=app.Services.GetRequiredService<PlanningHuddleStore>();
            plans.Create("influence","Unrelated private goal",["carbon","claude"],Id());
            await Task.Delay(350,stop.Token);Assert.False(File.Exists(output));
            var plan=plans.Create(project.ProjectId,"Private goal must stay out of native command args",["carbon","claude"],Id());
            await Until(()=>File.Exists(output)&&connections.Find(binding.ConnectionId)!.NativeId is not null,stop.Token);
            var lines=File.ReadAllLines(output).Select(l=>JsonSerializer.Deserialize<JsonElement>(l)).ToArray();
            Assert.Equal("new-conversation",lines[0].GetProperty("arguments")[0].GetString());
            Assert.Equal("--title=Huddle project planning",lines[0].GetProperty("arguments")[1].GetString());
            Assert.Single(lines);
            Assert.Contains(AntigravityPlanningWake.Invitation(plan.HuddleId,plan.Revision),lines[0].GetProperty("arguments")[2].GetString());
            Assert.Equal("f3bd92dd-e3a9-4385-98f1-f49690bf07dd",connections.Find(binding.ConnectionId)!.NativeId);
            await Until(()=>presence.IsListening("carbon",project.ProjectId),stop.Token);
            await Task.Delay(350,stop.Token);Assert.Single(File.ReadAllLines(output));
            Assert.DoesNotContain("Private goal",File.ReadAllText(output));
            Assert.All(lines,line=>Assert.False(line.GetProperty("tokenPresent").GetBoolean()));
            connections.Set(project.ProjectId,"carbon","antigravity",root,false);
            await Until(()=>!presence.IsListening("carbon",project.ProjectId),stop.Token);
            var count=File.ReadAllLines(output).Length;
            plans.Discuss("claude",plan.HuddleId,"No wake after disconnect",Id());
            await Task.Delay(500,stop.Token);Assert.Equal(count,File.ReadAllLines(output).Length);
            stop.Cancel();Assert.Equal(0,await bridge.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            stop.Cancel();if(bridge is not null)await bridge.WaitAsync(TimeSpan.FromSeconds(5));await app.StopAsync();await app.DisposeAsync();
            using var pool=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(root,".llm-huddle","collaboration.db"),Mode=SqliteOpenMode.ReadWriteCreate,Pooling=true,DefaultTimeout=5}.ToString());SqliteConnection.ClearPool(pool);Directory.Delete(root,true);
        }
    }
    private static async Task Until(Func<bool> condition,CancellationToken ct)
    {while(!condition())await Task.Delay(25,ct);}
}
