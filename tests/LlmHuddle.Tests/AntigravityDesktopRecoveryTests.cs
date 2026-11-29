using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.Persistence.InMemory;

namespace LlmHuddle.Tests;

public sealed class AntigravityDesktopRecoveryTests
{
    private sealed class Clock:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
    }
    private sealed class Launcher:IAntigravityDesktopLauncher
    {
        public int Calls;
        public AntigravityLaunchResult EnsureRunning(){Interlocked.Increment(ref Calls);return new(AntigravityLaunchState.Starting,"Fixture");}
    }
    [Fact]
    public async Task ApprovedProjectsShareOneLaunchThenTheirSidecarDeliversEachChatOnce()
    {
        var root=Directory.CreateTempSubdirectory("recovery-").FullName;
        try
        {
            var plans=new PlanningHuddleStore(Path.Combine(root,"plans.db"));
            var routes=new NativeDestinationStore(Path.Combine(root,"routes.db"));
            var connections=new ProjectPlanningConnectionStore(Path.Combine(root,"connections.db"));
            var host=new AntigravityDestinationHost(root);var launcher=new Launcher();
            var bus=new InMemoryRelayStore(new InMemoryBusHub());
            await bus.UpsertAgentAsync(new("carbon","Carbon",ModelFamily.Gemini,"fixture",AgentRole.Coder,BillingMode.SubscriptionCli,[],root,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow));
            var service=new NativeDestinationService(routes,plans,bus,new RelayWorkspaceConfig{ResolvedWorkspaceRoot=root},[host],launcher,connections);
            var selected=new Dictionary<string,string>();var huddles=new List<PlanningHuddle>();
            string Id()=>Guid.NewGuid().ToString("N");
            foreach(var project in new[]{"first","second"})
            {
                var folder=Directory.CreateDirectory(Path.Combine(root,project)).FullName;routes.SetProjectWorkingFolder(project,folder);
                var connection=connections.Set(project,"carbon","antigravity",root,true);
                var claim=connections.ClaimNativeChat(connection.ConnectionId,connection.Generation)!;
                var chat=Guid.NewGuid().ToString("D");selected[project]=chat;
                connections.CompleteNativeChat(connection.ConnectionId,connection.Generation,claim,chat,true);
                var h=plans.Create(project,"Goal",["carbon","codex"],Id());
                routes.Save(project,h.HuddleId,new("carbon","antigravity","existing",chat,folder,"pending",""),Id());
                foreach(var agent in new[]{"carbon","codex"})h=plans.ProposeRole(agent,h.HuddleId,h.Revision,"Role","Contribution",Id());
                foreach(var agent in new[]{"carbon","codex"})h=plans.Accept(agent,h.HuddleId,h.Revision,Id());
                huddles.Add(h);
            }
            foreach(var h in huddles)service.List(h.ProjectId,h.HuddleId);
            await service.RunOnce(default);Assert.Equal(0,launcher.Calls);
            foreach(var h in huddles)plans.Approve(h.ProjectId,h.HuddleId,h.Revision,Id());
            await Task.WhenAll(service.RunOnce(default),service.RunOnce(default));
            Assert.Equal(1,launcher.Calls);Assert.Empty(routes.History("first",huddles[0].HuddleId));
            Assert.Contains(service.List("first",huddles[0].HuddleId),d=>d.Status=="starting-host");
            var delivered=new List<string>();
            var bridge=new AntigravityWorkBridge("carbon",connections,routes,host,plans);
            Task<PlanningHuddleConversation> Read(string id,CancellationToken ct)=>Task.FromResult(plans.Read("carbon",id));
            Task<NativeDispatchResult> Send(NativeDispatchScope scope,NativeDestination destination,string prompt,CancellationToken ct)
            {Assert.Equal(selected[scope.ProjectId],destination.NativeId);delivered.Add(scope.ProjectId);return Task.FromResult(new NativeDispatchResult(true,destination.NativeId,"Delivered"));}
            await bridge.PollAsync(Read,Send,default);await bridge.PollAsync(Read,Send,default);
            Assert.Equal(new[]{"first","second"},delivered);Assert.Equal(1,launcher.Calls);
        }
        finally{Directory.Delete(root,true);}
    }
    [Theory]
    [InlineData("fresh-bridge")]
    [InlineData("stale-bridge")]
    [InlineData("unapproved")]
    [InlineData("stopped")]
    [InlineData("disconnected")]
    [InlineData("wrong-chat")]
    [InlineData("wrong-folder")]
    [InlineData("wrong-family")]
    [InlineData("wrong-node")]
    [InlineData("uncertain")]
    [InlineData("dispatched")]
    public async Task RecoveryNeverCreatesAuthority(string condition)
    {
        var root=Directory.CreateTempSubdirectory("recovery-denied-").FullName;
        try
        {
            string Id()=>Guid.NewGuid().ToString("N");
            var plans=new PlanningHuddleStore(Path.Combine(root,"plans.db"));var routes=new NativeDestinationStore(Path.Combine(root,"routes.db"));
            var connections=new ProjectPlanningConnectionStore(Path.Combine(root,"connections.db"));var launcher=new Launcher();var bus=new InMemoryRelayStore(new InMemoryBusHub());
            var folder=Directory.CreateDirectory(Path.Combine(root,"project")).FullName;
            routes.SetProjectWorkingFolder("project",condition=="wrong-folder"?root:folder);
            await bus.UpsertAgentAsync(new("carbon","Carbon",condition=="wrong-family"?ModelFamily.Claude:ModelFamily.Gemini,"fixture",AgentRole.Coder,BillingMode.SubscriptionCli,[],condition=="wrong-node"?folder:root,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow));
            var c=connections.Set("project","carbon","antigravity",root,true);var chat=Guid.NewGuid().ToString("D");
            connections.CompleteNativeChat(c.ConnectionId,c.Generation,connections.ClaimNativeChat(c.ConnectionId,c.Generation)!,chat,true);
            if(condition=="disconnected")connections.Set("project","carbon","antigravity",root,false);
            var h=plans.Create("project","Goal",["carbon","codex"],Id());
            foreach(var agent in new[]{"carbon","codex"})h=plans.ProposeRole(agent,h.HuddleId,h.Revision,"Role","Contribution",Id());
            foreach(var agent in new[]{"carbon","codex"})h=plans.Accept(agent,h.HuddleId,h.Revision,Id());
            routes.Save("project",h.HuddleId,new("carbon","antigravity","existing",condition=="wrong-chat"?Guid.NewGuid().ToString("D"):chat,folder,condition=="uncertain"?"uncertain":"pending","",DispatchedRevision:condition=="dispatched"?h.Revision:null),Id());
            if(condition!="unapproved")plans.Approve("project",h.HuddleId,h.Revision,Id());
            if(condition=="stopped")plans.Stop("project",h.HuddleId,h.Revision,Id());
            var clock=new Clock();var host=new AntigravityDestinationHost(root,clock);
            if(condition is "fresh-bridge" or "stale-bridge")host.Heartbeat("project",h.HuddleId,"carbon",folder,chat,false);
            if(condition=="stale-bridge")clock.Now=clock.Now.AddSeconds(76);
            var service=new NativeDestinationService(routes,plans,bus,new RelayWorkspaceConfig{ResolvedWorkspaceRoot=root},[host],launcher,connections);
            await service.ListAsync("project",h.HuddleId,default);await service.RunOnce(default);
            Assert.Equal(condition=="stale-bridge"?1:0,launcher.Calls);Assert.Empty(routes.History("project",h.HuddleId));
        }
        finally{Directory.Delete(root,true);}
    }
}
