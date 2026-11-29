using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.Persistence.InMemory;

namespace LlmHuddle.Tests;

public sealed class AntigravityWorkBridgeTests
{
    private sealed class CodexHost : INativeHostAdapter
    {
        public ModelFamily Family=>ModelFamily.CodexGpt;
        public NativeHostInfo Info=>new("codex","Fixture Codex",true,false,true,"",true);
        public Dictionary<string,string> Chats {get;}=new();
        public bool VerifyExisting(string id,string folder)=>Chats.GetValueOrDefault(folder)==id;
        public Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope,NativeDestination choice,string prompt,CancellationToken ct)
        {
            Assert.Equal(scope.ProjectId=="news",choice.AllowWorkspaceEdits);
            Assert.True(VerifyExisting(choice.NativeId!,choice.WorkspacePath));
            return Task.FromResult(new NativeDispatchResult(true,choice.NativeId,"Delivered","Verified "+scope.ProjectId));
        }
    }
    [Fact]
    public async Task OneSidecarDeliversEachApprovedProjectToItsOwnChatWithItsSelectedAccess()
    {
        var root=Directory.CreateTempSubdirectory("huddle-work-bridge-").FullName;
        try
        {
            var routes=new ProjectPlanningConnectionStore(Path.Combine(root,"connections.db"));
            var store=new NativeDestinationStore(Path.Combine(root,"native.db"));
            var plans=new PlanningHuddleStore(Path.Combine(root,"plans.db"));
            var host=new AntigravityDestinationHost(root);
            var bridge=new AntigravityWorkBridge("carbon",routes,store,host,plans);
            var codex=new CodexHost();
            var bus=new InMemoryRelayStore(new InMemoryBusHub());
            await bus.UpsertAgentAsync(new("codex","Codex",ModelFamily.CodexGpt,"fixture",AgentRole.Coder,BillingMode.SubscriptionCli,[],root,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow));
            var service=new NativeDestinationService(store,plans,bus,new RelayWorkspaceConfig{ResolvedWorkspaceRoot=root},[codex,host]);
            var expected=new Dictionary<string,NativeDestination>();
            var approved=new Dictionary<string,PlanningHuddle>();
            string Id()=>Guid.NewGuid().ToString("N");
            foreach(var project in new[]{"notes","news"})
            {
                var folder=Directory.CreateDirectory(Path.Combine(root,project)).FullName;
                store.SetProjectWorkingFolder(project,folder);
                var connection=routes.Set(project,"carbon","antigravity",root,true);
                var claim=routes.ClaimNativeChat(connection.ConnectionId,connection.Generation)!;
                var chat=Guid.NewGuid().ToString("D");
                Assert.True(routes.CompleteNativeChat(connection.ConnectionId,connection.Generation,claim,chat,true));
                var h=plans.Create(project,"Milestone",["carbon","codex"],Id());
                var choice=new NativeDestination("carbon","antigravity","existing",chat,folder,"pending","",AllowWorkspaceEdits:project=="notes");
                expected[project]=choice;
                store.Save(project,h.HuddleId,choice,Id());
                codex.Chats[folder]=Guid.NewGuid().ToString("D");
                await service.SelectAsync(project,h.HuddleId,"codex","codex","existing",codex.Chats[folder],folder,Id(),default,allowWorkspaceEdits:project=="news");
                foreach(var agent in new[]{"carbon","codex"})h=plans.ProposeRole(agent,h.HuddleId,h.Revision,"Role","Contribution",Id());
                foreach(var agent in new[]{"carbon","codex"})h=plans.Accept(agent,h.HuddleId,h.Revision,Id());
                approved[project]=h;
            }
            var delivered=new List<string>();
            Task<PlanningHuddleConversation> Read(string id,CancellationToken ct)=>Task.FromResult(plans.Read("carbon",id));
            Task<NativeDispatchResult> Send(NativeDispatchScope scope, NativeDestination d,string prompt,CancellationToken ct)
            {
                Assert.Equal(expected[scope.ProjectId],d);
                Assert.Equal(approved[scope.ProjectId].HuddleId,scope.HuddleId);
                Assert.Contains("approvedRevision="+scope.Revision,prompt);
                Assert.Contains(d.AllowWorkspaceEdits?"approved edits only":"read-only assignment",prompt);
                delivered.Add(scope.ProjectId);
                plans.DiscussApproved("carbon",scope.HuddleId,scope.Revision,"Reviewed "+scope.ProjectId,Id());
                return Task.FromResult(new NativeDispatchResult(true,d.NativeId,"Delivered"));
            }
            await bridge.PollAsync(Read,Send,default);
            await service.RunOnce(default);
            Assert.Empty(delivered);
            foreach(var (project,destination) in expected)
                Assert.Equal(destination.NativeId,Assert.Single(service.ProjectChats(project,"antigravity",destination.WorkspacePath,routes)).NativeId);
            foreach(var (project,h) in approved)service.ApproveWithDefaults(project,h.HuddleId,h.Revision,Id());
            var notes=expected["notes"];
            Assert.Throws<InvalidOperationException>(()=>host.ValidateBinding("news",approved["news"].HuddleId,"carbon","existing",notes.NativeId,notes.WorkspacePath));
            routes.Set("notes","carbon","antigravity",root,false);
            await bridge.PollAsync(Read,Send,default);
            Assert.Equal(new[]{"news"},delivered);
            routes.Set("notes","carbon","antigravity",root,true);
            await bridge.PollAsync(Read,Send,default);
            await bridge.PollAsync(Read,Send,default);
            Assert.Equal(new[]{"news","notes"},delivered);
            await service.RunOnce(default);
            await service.RunOnce(default);
            foreach(var (project,h) in approved)
            {
                var thread=PlanningWorkThreads.Read(plans.Read("codex",h.HuddleId),h.Revision)!;
                Assert.Single(thread.Events,e=>e.ActorId=="carbon"&&e.Kind=="work.progress"&&e.Message=="Reviewed "+project);
                Assert.Single(thread.Events,e=>e.ActorId=="codex"&&e.Kind=="work.native_reply"&&e.Message=="Verified "+project);
                Assert.Equal(2,store.History(project,h.HuddleId).Count);
            }
        }
        finally { Directory.Delete(root,true); }
    }
}
