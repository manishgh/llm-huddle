using LlmHuddle.Cli.Server;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;
using System.Text.Json;

namespace LlmHuddle.Tests;

public sealed class AntigravityDestinationHostTests
{
    private static string Id()=>Guid.NewGuid().ToString("N");
    private sealed class Clock:TimeProvider
    {internal DateTimeOffset Now=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Now;}

    [Fact]
    public void OfflineAdapterDoesNotCreateStateAndProjectEnrollmentCoversNewHuddlesOnlyForBoundParticipant()
    {
        var root=Directory.CreateTempSubdirectory("ag-project-").FullName;
        try
        {
            var host=new AntigravityDestinationHost(root);
            Assert.False(host.Info.Available);Assert.Empty(host.ListChats("p",Id(),"carbon",root));
            Assert.False(Directory.Exists(Path.Combine(root,".llm-huddle")));
            var native=Id();host.Heartbeat("p","","carbon",root,native,true);
            var first=Id();var later=Id();
            host.ValidateBinding("p",first,"carbon","existing",native,root);
            host.ValidateBinding("p",later,"carbon","new",null,root);
            Assert.Single(host.ListChats("p",later,"carbon",root));
            Assert.Throws<InvalidOperationException>(()=>host.ValidateBinding("other",later,"carbon","new",null,root));
            Assert.Throws<InvalidOperationException>(()=>host.ValidateBinding("p",later,"claude","new",null,root));
            host.Heartbeat("p",later,"carbon",root,Id(),false);
            Assert.Throws<InvalidOperationException>(()=>host.ValidateBinding("p",later,"carbon","new",null,root));
            host.ValidateBinding("p",first,"carbon","new",null,root);
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public async Task ExplicitSidecarBindingDispatchesApprovedRevisionOnceAndRejectsCrossBindingStopAndExpiredHeartbeat()
    {
        var root=Directory.CreateTempSubdirectory("ag-destination-").FullName;
        try
        {
            var clock=new Clock();var host=new AntigravityDestinationHost(root,clock);
            var native=Guid.NewGuid().ToString("D");host.Heartbeat("project","","carbon",root,native,true);
            var plans=new PlanningHuddleStore(Path.Combine(root,"plans.db"));
            var plan=plans.Create("project","Goal",["carbon","claude"],Id());
            foreach(var agent in new[]{"carbon","claude"})plan=plans.ProposeRole(agent,plan.HuddleId,plan.Revision,"Role","Contribution",Id());
            foreach(var agent in new[]{"carbon","claude"})plan=plans.Accept(agent,plan.HuddleId,plan.Revision,Id());
            plan=plans.Approve("project",plan.HuddleId,plan.Revision,Id());
            Assert.True(host.Info.CanCreate);Assert.Single(host.ListChats("project",plan.HuddleId,"carbon",root));
            Assert.Empty(host.ListChats("other",plan.HuddleId,"carbon",root));
            host.ValidateBinding("project",plan.HuddleId,"carbon","existing",native,root);
            Assert.Throws<InvalidOperationException>(()=>host.ValidateBinding("project",plan.HuddleId,"claude","existing",native,root));
            Assert.Throws<InvalidOperationException>(()=>host.ValidateBinding("project",plan.HuddleId,"carbon","existing",Id(),root));
            Assert.Throws<InvalidOperationException>(()=>host.ValidateBinding("project",plan.HuddleId,"carbon","existing",native,Path.GetTempPath()));
            var destinations=new NativeDestinationStore(Path.Combine(root,".llm-huddle","native-destinations.db"));
            var selected=new NativeDestination("carbon","antigravity","existing",native,root,"ready","Ready");
            destinations.Save("project",plan.HuddleId,selected,Guid.NewGuid().ToString());
            var calls=0;
            Task<NativeDispatchResult> Dispatch(NativeDispatchScope scope,NativeDestination destination,string instruction,CancellationToken ct)
            {calls++;Assert.Equal(plan.Revision,scope.Revision);Assert.DoesNotContain("Goal",instruction);return Task.FromResult(new NativeDispatchResult(true,native,"Sent"));}
            Task<PlanningHuddleConversation> Read(CancellationToken ct)=>Task.FromResult(plans.Read("carbon",plan.HuddleId));
            Assert.True(await host.ProcessOnceAsync("project",plan.HuddleId,"carbon",root,destinations,Read,Dispatch,default));
            Assert.False(await host.ProcessOnceAsync("project",plan.HuddleId,"carbon",root,destinations,Read,Dispatch,default));
            Assert.Equal(1,calls);
            plans.Stop("project",plan.HuddleId,plan.Revision,Id());
            Assert.False(await host.ProcessOnceAsync("project",plan.HuddleId,"carbon",root,destinations,Read,Dispatch,default));
            Assert.Equal(1,calls);
            clock.Now=clock.Now.AddSeconds(76);Assert.False(host.Info.Available);Assert.False(host.VerifyExisting(native,root));
            Assert.Throws<InvalidOperationException>(()=>host.ValidateBinding("project",plan.HuddleId,"carbon","new",null,root));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public async Task ApprovalStoppedAfterClaimCannotSendAndCreationWithoutConfirmedIdNeverDuplicates()
    {
        var root=Directory.CreateTempSubdirectory("ag-claim-").FullName;
        try
        {
            var host=new AntigravityDestinationHost(root);var plans=new PlanningHuddleStore(Path.Combine(root,"plan.db"));
            var plan=plans.Create("p","Goal",["carbon","claude"],Id());
            foreach(var agent in new[]{"carbon","claude"})plan=plans.ProposeRole(agent,plan.HuddleId,plan.Revision,"Role","Contribution",Id());
            foreach(var agent in new[]{"carbon","claude"})plan=plans.Accept(agent,plan.HuddleId,plan.Revision,Id());
            plan=plans.Approve("p",plan.HuddleId,plan.Revision,Id());
            host.Heartbeat("p",plan.HuddleId,"carbon",root,Id(),true);
            var store=new NativeDestinationStore(Path.Combine(root,".llm-huddle","native-destinations.db"));
            store.Save("p",plan.HuddleId,new("carbon","antigravity","new",null,root,"ready","Ready"),Guid.NewGuid().ToString());
            var reads=0;var sends=0;
            Task<PlanningHuddleConversation> Read(CancellationToken ct)
            {if(++reads==2)plans.Stop("p",plan.HuddleId,plan.Revision,Id());return Task.FromResult(plans.Read("carbon",plan.HuddleId));}
            Task<NativeDispatchResult> Send(NativeDispatchScope s,NativeDestination d,string i,CancellationToken ct)
            {sends++;return Task.FromResult(new NativeDispatchResult(true,null,"Accepted without ID"));}
            Assert.False(await host.ProcessOnceAsync("p",plan.HuddleId,"carbon",root,store,Read,Send,default));Assert.Equal(0,sends);
            Assert.Equal("cancelled",Assert.Single(store.List("p",plan.HuddleId)).Status);
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void NativeArgumentsAreAtomicAndOnlyTrustedReturnedUuidShapesAreRecognized()
    {
        var id=Guid.NewGuid().ToString("D");var prompt="Scoped instruction ; $(do not execute) \" quoted";
        var destination=new NativeDestination("carbon","antigravity","new",null,Path.GetTempPath(),"ready","");
        Assert.Equal(new[]{"new-conversation","--title=Huddle approved milestone",prompt},AntigravityDestinationHost.Arguments(destination,prompt));
        Assert.Equal(new[]{"send-message",id,prompt},AntigravityDestinationHost.Arguments(destination with {Mode="existing",NativeId=id},prompt));
        Assert.Equal(id,AntigravityDestinationHost.ReturnedId("{\"conversationId\":\""+id+"\"}"));
        Assert.Equal(id,AntigravityDestinationHost.ReturnedId(id));
        Assert.Null(AntigravityDestinationHost.ReturnedId("Created: "+id));
        Assert.Null(AntigravityDestinationHost.ReturnedId("{\"message\":\""+id+"\"}"));
    }

    [Fact]
    public async Task ActualNativeSubprocessGetsSeparateArgumentsAndExplicitWorkspace()
    {
        var root=Directory.CreateTempSubdirectory("ag-argv-").FullName;
        try
        {
            var output=Path.Combine(root,"argv.json");
            var command=new AntigravityPlanningWake.AgentApiCommand(PtyManagedSessionManager.ResolveExecutable("dotnet")!,
                [typeof(FixtureAnchor).Assembly.Location,"--native-destination-fixture",output]);
            var destination=new NativeDestination("carbon","antigravity","new",null,root,"ready","");
            var instruction="Scope ; $(not a shell) \"quotes\"";
            var result=await AntigravityDestinationHost.SendAsync(command,destination,instruction,default);
            Assert.True(result.Success);Assert.Null(result.NativeId); // Codex-shaped fixture output is not an Antigravity ID.
            using var captured=JsonDocument.Parse(File.ReadAllText(output));
            Assert.Equal(root,captured.RootElement.GetProperty("cwd").GetString());
            Assert.Equal(new[]{"new-conversation","--title=Huddle approved milestone",instruction},
                captured.RootElement.GetProperty("arguments").EnumerateArray().Select(x=>x.GetString()));
            Assert.False(captured.RootElement.GetProperty("tokenPresent").GetBoolean());
        }
        finally{Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewChatReceiptReusesConfirmedIdOrStopsWhenIdIsUnknown(bool confirmId)
    {
        var root=Directory.CreateTempSubdirectory("ag-created-").FullName;
        try
        {
            var host=new AntigravityDestinationHost(root);var plans=new PlanningHuddleStore(Path.Combine(root,"plans.db"));
            var plan=plans.Create("p","Goal",["carbon","claude"],Id());
            foreach(var agent in new[]{"carbon","claude"})plan=plans.ProposeRole(agent,plan.HuddleId,plan.Revision,"Role","Contribution",Id());
            foreach(var agent in new[]{"carbon","claude"})plan=plans.Accept(agent,plan.HuddleId,plan.Revision,Id());
            plan=plans.Approve("p",plan.HuddleId,plan.Revision,Id());
            host.Heartbeat("p",plan.HuddleId,"carbon",root,Id(),true);
            var store=new NativeDestinationStore(Path.Combine(root,".llm-huddle","native-destinations.db"));
            store.Save("p",plan.HuddleId,new("carbon","antigravity","new",null,root,"pending","Ready"),Guid.NewGuid().ToString());
            var created=Guid.NewGuid().ToString("D");var modes=new List<string>();
            Task<NativeDispatchResult> Send(NativeDispatchScope s,NativeDestination d,string i,CancellationToken ct)
            {modes.Add(d.Mode);if(d.Mode=="existing")Assert.Equal(created,d.NativeId);return Task.FromResult(new NativeDispatchResult(true,confirmId?created:null,"Accepted"));}
            Task<PlanningHuddleConversation> Read(CancellationToken ct)=>Task.FromResult(plans.Read("carbon",plan.HuddleId));
            Assert.True(await host.ProcessOnceAsync("p",plan.HuddleId,"carbon",root,store,Read,Send,default));
            plan=plans.RequestChanges("p",plan.HuddleId,plan.Revision,"New revision",Id());
            foreach(var agent in new[]{"carbon","claude"})plan=plans.Accept(agent,plan.HuddleId,plan.Revision,Id());
            plan=plans.Approve("p",plan.HuddleId,plan.Revision,Id());
            Assert.Equal(confirmId,await host.ProcessOnceAsync("p",plan.HuddleId,"carbon",root,store,Read,Send,default));
            Assert.Equal(confirmId?new[]{"new","existing"}:new[]{"new"},modes);
            var elsewhere=Directory.CreateDirectory(Path.Combine(root,"elsewhere")).FullName;
            host.Heartbeat("p",plan.HuddleId,"carbon",elsewhere,Id(),true);
            Assert.False(await host.ProcessOnceAsync("p",plan.HuddleId,"carbon",elsewhere,store,Read,Send,default));
        }
        finally{Directory.Delete(root,true);}
    }
}
