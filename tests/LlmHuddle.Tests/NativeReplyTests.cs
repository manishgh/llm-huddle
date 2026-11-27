using System.Text.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.Persistence.InMemory;

namespace LlmHuddle.Tests;

public sealed class NativeReplyTests:IDisposable
{
    private readonly string _root=Path.Combine(Path.GetTempPath(),"huddle-native-replies-"+Guid.NewGuid().ToString("N"));
    private const string Id="561b3716-d644-4d06-b4cc-a152f3a2968b";
    private static string Key()=>Guid.NewGuid().ToString("N");
    [Theory]
    [InlineData("codex","reply")]
    [InlineData("claude","reply")]
    [InlineData("codex","mismatch")]
    [InlineData("claude","mismatch")]
    [InlineData("codex","failure")]
    [InlineData("claude","failure")]
    [InlineData("claude","missing-id")]
    public async Task RealFixtureProcessOnlyReturnsVerifiedMatchingFinalReply(string host,string scenario)
    {
        Directory.CreateDirectory(_root);
        var adapter=new InstalledCliNativeAdapter(host,LlmHuddle.Infrastructure.ManagedSessions.PtyManagedSessionManager.ResolveExecutable("dotnet"),_root,
            [typeof(LlmHuddle.SessionFixture.FixtureAnchor).Assembly.Location,"--native-reply-fixture",host,scenario]);
        var fresh=scenario=="missing-id";
        var result=await adapter.DispatchAsync(new("project","huddle",host,3),new(host,host,fresh?"new":"existing",fresh?null:Id,_root,"pending",""),"Fixed test instruction",CancellationToken.None);
        if(scenario=="reply"){Assert.True(result.Success);Assert.Equal("Verified fixture final reply",result.Reply);Assert.Equal(Id,result.NativeId);}
        else {Assert.Null(result.Reply);if(scenario=="missing-id")Assert.Null(result.NativeId);else Assert.False(result.Success);}
    }
    private sealed class Adapter(NativeDispatchResult result):INativeHostAdapter
    {
        public NativeHostInfo Info=>new("codex","Fixture",true,true,true,"Fixture");
        public ModelFamily Family=>ModelFamily.CodexGpt;
        public bool VerifyExisting(string id,string workspace)=>true;
        public Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope,NativeDestination destination,string instruction,CancellationToken ct)=>Task.FromResult(result);
    }
    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public void StructuredCompletedAssistantReplyIsCapturedButToolOutputIsNot(string host)
    {
        var capture=new NativeCliReplyCapture(host,Id);
        if(host=="codex")
        {
            capture.Observe(JsonSerializer.Serialize(new{type="thread.started",thread_id=Id}));
            capture.Observe("{\"type\":\"item.completed\",\"item\":{\"type\":\"command_execution\",\"text\":\"Not an assistant reply\"}}");
            capture.Observe("{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"Checked the relevant files; authorization blocks changes.\"}}");
            Assert.Null(capture.Complete(0).Reply);
            capture.Observe("{\"type\":\"turn.completed\"}");
        }
        else
        {
            capture.Observe(JsonSerializer.Serialize(new{type="system",session_id=Id}));
            capture.Observe("{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"Partial response\"}]}}");
            Assert.Null(capture.Complete(0).Reply);
            capture.Observe(JsonSerializer.Serialize(new{type="result",subtype="success",is_error=false,session_id=Id,result="Checked the relevant files; authorization blocks changes."}));
        }
        var result=capture.Complete(0);Assert.True(result.Success);Assert.Equal(Id,result.NativeId);
        Assert.Equal("Checked the relevant files; authorization blocks changes.",result.Reply);
        Assert.Null(capture.Complete(1).Reply);
    }
    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public void WrongOrChangingSessionIdentityCannotAttachAnUnrelatedReply(string host)
    {
        var wrong=Guid.NewGuid().ToString("D");var capture=new NativeCliReplyCapture(host,Id);
        if(host=="codex")
        {
            capture.Observe(JsonSerializer.Serialize(new{type="thread.started",thread_id=wrong}));
            capture.Observe("{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"Unrelated reply\"}}");
            capture.Observe("{\"type\":\"turn.completed\"}");
            capture.Observe(JsonSerializer.Serialize(new{type="thread.started",thread_id=Id}));
        }
        else capture.Observe(JsonSerializer.Serialize(new{type="result",subtype="success",session_id=wrong,result="Unrelated reply"}));
        var result=capture.Complete(0);Assert.False(result.Success);Assert.Null(result.Reply);Assert.Equal(Id,result.NativeId);
    }
    [Fact]
    public void NominatedFreshClaudeIdAndCodexCommentaryAreNotConfirmedFinalReplies()
    {
        var claude=new NativeCliReplyCapture("claude",Id,allowExpectedIdFallback:false);
        claude.Observe("{\"type\":\"result\",\"subtype\":\"success\",\"result\":\"No observed session ID\"}");
        Assert.Null(claude.Complete(0).NativeId);Assert.Null(claude.Complete(0).Reply);
        var codex=new NativeCliReplyCapture("codex",Id);
        codex.Observe(JsonSerializer.Serialize(new{type="thread.started",thread_id=Id}));
        codex.Observe("{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"phase\":\"commentary\",\"text\":\"I will investigate\"}}");
        codex.Observe("{\"type\":\"turn.completed\"}");Assert.Null(codex.Complete(0).Reply);
        codex.Observe("{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"phase\":\"final_answer\",\"text\":\"Actual final reply\"}}");
        Assert.Equal("Actual final reply",codex.Complete(0).Reply);
    }
    [Fact]
    public void HandoffAckErrorsAndMissingSessionAreNotParticipantRepliesAndLargeRepliesAreMarked()
    {
        var ack=new NativeCliReplyCapture("codex",Id);ack.Observe("{\"status\":\"accepted\",\"text\":\"Host acknowledged handoff\"}");
        Assert.False(ack.Complete(0).Success);Assert.Null(ack.Complete(0).Reply);
        var capture=new NativeCliReplyCapture("codex",Id);
        capture.Observe(JsonSerializer.Serialize(new{type="item.completed",item=new{type="agent_message",text=new string('x',9000)}}));
        capture.Observe("{\"type\":\"turn.completed\"}");Assert.Null(capture.Complete(0).Reply);
        capture.Observe(JsonSerializer.Serialize(new{type="thread.started",thread_id=Id}));
        Assert.Equal(8000,capture.Complete(0).Reply!.Length);Assert.True(capture.Complete(0).ReplyTruncated);
        capture.Observe("{\"type\":\"turn.failed\"}");Assert.Null(capture.Complete(0).Reply);
    }
    private async Task<(PlanningHuddleStore Plans,PlanningHuddle Huddle,NativeDestinationStore Destinations,NativeDestinationService Service)> Setup(NativeDispatchResult result)
    {
        Directory.CreateDirectory(_root);var plans=new PlanningHuddleStore(Path.Combine(_root,"planning.db"));
        var h=plans.Create("project","Goal",["codex","claude"],Key());
        h=plans.ProposeRole("codex",h.HuddleId,h.Revision,"Research","Inspect files",Key());
        h=plans.ProposeRole("claude",h.HuddleId,h.Revision,"Review","Evaluate",Key());
        h=plans.Accept("codex",h.HuddleId,h.Revision,Key());h=plans.Approve("project",h.HuddleId,h.Revision,Key());
        var bus=new InMemoryRelayStore(new InMemoryBusHub());
        await bus.UpsertAgentAsync(new("codex","Codex",ModelFamily.CodexGpt,"fixture",AgentRole.Coder,BillingMode.SubscriptionCli,[],_root,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow));
        var destinations=new NativeDestinationStore(Path.Combine(_root,"destinations.db"));
        var service=new NativeDestinationService(destinations,plans,bus,new RelayWorkspaceConfig{ResolvedWorkspaceRoot=_root},[new Adapter(result)]);
        return(plans,h,destinations,service);
    }
    [Fact]
    public async Task DispatchRecordsActualReplyOnceInApprovedWorkThreadAndReceiptHistory()
    {
        var (plans,h,destinations,service)=await Setup(new(true,Id,"Native turn completed","Investigated files; changes require permission."));
        await service.SelectAsync("project",h.HuddleId,"codex","codex","existing",Id,_root,Key(),CancellationToken.None);
        await service.RunOnce(CancellationToken.None);await service.RunOnce(CancellationToken.None);
        var conversation=plans.Read("codex",h.HuddleId);var reply=Assert.Single(conversation.Events,e=>e.Kind=="work.native_reply");
        Assert.Equal("codex",reply.ActorId);Assert.Equal(h.Revision,reply.Revision);Assert.Contains("Investigated files",reply.Message);
        Assert.Contains(PlanningWorkThreads.Read(conversation,h.Revision)!.Events,e=>e.EventId==reply.EventId);
        var receipt=Assert.Single(destinations.History("project",h.HuddleId));Assert.True(receipt.ReplyRecorded);
        Assert.NotNull(receipt.ClaimedAtUtc);Assert.NotNull(receipt.CompletedAtUtc);Assert.Equal(reply.Message,receipt.Reply);
    }
    [Fact]
    public async Task DurableOutboxReplaysAfterStopWithoutReauthorizingOrDuplicatingHistoricalReply()
    {
        var (plans,h,destinations,service)=await Setup(new(true,Id,"Fixture"));
        var d=new NativeDestination("codex","codex","existing",Id,_root,"pending","");destinations.Save("project",h.HuddleId,d,Key());
        var generation=destinations.Claim("project",h.HuddleId,"codex",h.Revision,d)!;
        destinations.Complete("project",h.HuddleId,"codex",h.Revision,generation,"completed","Verified native final reply",Id,"Late actual reply");
        plans.Stop("project",h.HuddleId,h.Revision,Key());
        // Simulate a crash after transcript commit and before marking the outbox projected.
        var pending=Assert.Single(destinations.UnrecordedReplies());
        plans.RecordNativeReply("project",h.HuddleId,"codex",h.Revision,"codex",Id,pending.Reply!,false,"native-reply:"+pending.ReceiptId);
        await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Task.Run(service.FlushReplies)));
        var conversation=plans.Read("codex",h.HuddleId);Assert.Equal(PlanningHuddleState.Stopped,conversation.Huddle.State);
        Assert.Single(conversation.Events,e=>e.Kind=="work.native_reply");Assert.Empty(destinations.UnrecordedReplies());
        Assert.False(PlanningWorkThreads.Read(conversation,h.Revision)!.WorkAuthorized);
        destinations.Complete("project",h.HuddleId,"codex",h.Revision,generation,"completed","Stale replacement",Id,"Must not replace reply");
        Assert.Equal("Late actual reply",Assert.Single(destinations.History("project",h.HuddleId)).Reply);
    }
    [Fact]
    public async Task ApprovedPendingChoiceReportsHostFolderAndBindingWaitWithoutChangingStoredState()
    {
        var (plans,h,destinations,service)=await Setup(new(true,Id,"Fixture"));
        var folder=Path.Combine(_root,"project-folder");Directory.CreateDirectory(folder);
        await service.SelectAsync("project",h.HuddleId,"codex","codex","existing",Id,folder,Key(),CancellationToken.None);
        Assert.Equal("ready",Assert.Single(await service.ListAsync("project",h.HuddleId,CancellationToken.None)).Status);
        var bus=new InMemoryRelayStore(new InMemoryBusHub());var config=new RelayWorkspaceConfig{ResolvedWorkspaceRoot=_root};
        var absentHost=new NativeDestinationService(destinations,plans,bus,config,[]);
        Assert.Equal("waiting-for-host",Assert.Single(absentHost.List("project",h.HuddleId)).Status);
        Directory.Delete(folder);
        Assert.Equal("waiting-for-folder",Assert.Single(service.List("project",h.HuddleId)).Status);Directory.CreateDirectory(folder);
        var missingNativeMetadata=new NativeDestinationService(destinations,plans,bus,config,[new InstalledCliNativeAdapter("codex","fixture",Path.Combine(_root,"no-metadata"))]);
        Assert.Equal("waiting-for-binding",Assert.Single(missingNativeMetadata.List("project",h.HuddleId)).Status);
        var missingRegistration=new NativeDestinationService(destinations,plans,bus,config,[new Adapter(new(true,Id,"Fixture"))]);
        Assert.Equal("waiting-for-binding",Assert.Single(await missingRegistration.ListAsync("project",h.HuddleId,CancellationToken.None)).Status);
        var antigravity=new AntigravityDestinationHost(_root);antigravity.Heartbeat("different-project","","codex",folder,Id,true);
        var agChoice=new NativeDestination("claude","antigravity","existing",Id,folder,"pending","");destinations.Save("project",h.HuddleId,agChoice,Key());
        var wrongScope=new NativeDestinationService(destinations,plans,bus,config,[antigravity]);
        Assert.Equal("waiting-for-binding",Assert.Single(wrongScope.List("project",h.HuddleId),d=>d.AgentId=="claude").Status);
        Assert.All(destinations.List("project",h.HuddleId),d=>Assert.Equal("pending",d.Status));Assert.Empty(destinations.History("project",h.HuddleId));
    }
    [Fact]
    public async Task MismatchedAdapterSessionFailsClosedBeforeDurableReceiptAndTranscript()
    {
        var (plans,h,destinations,service)=await Setup(new(true,Guid.NewGuid().ToString("D"),"Fixture","Unrelated reply"));
        await service.SelectAsync("project",h.HuddleId,"codex","codex","existing",Id,_root,Key(),CancellationToken.None);
        await service.RunOnce(CancellationToken.None);
        var receipt=Assert.Single(destinations.History("project",h.HuddleId));Assert.Equal("failed",receipt.Status);Assert.Equal(Id,receipt.NativeId);Assert.Null(receipt.Reply);
        Assert.DoesNotContain(plans.Read("codex",h.HuddleId).Events,e=>e.Kind=="work.native_reply");
    }
    public void Dispose(){if(Directory.Exists(_root))Directory.Delete(_root,true);}
}
