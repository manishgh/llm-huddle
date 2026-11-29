using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.Persistence.InMemory;

namespace LlmHuddle.Tests;

public sealed class NativeProjectDestinationTests:IDisposable
{
    private readonly string _root=Path.Combine(Path.GetTempPath(),"huddle-native-default-"+Guid.NewGuid().ToString("N"));
    private static string Key()=>Guid.NewGuid().ToString("N");
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Now=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Now;}
    private NativeDestination Destination(string host="codex")=>new("codex",host,"new",null,_root,"pending","");
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosedThreadRejectsRouteChangesAndLeavesFutureDefaultsAlone(bool expired)
    {
        var clock=new Clock();
        var plans=new PlanningHuddleStore(Path.Combine(_root,"plans.db"),clock);
        var routes=new NativeDestinationStore(Path.Combine(_root,"native.db"),clock);
        var thread=plans.Create("p","Goal",["codex","carbon"],Key());
        if(expired)clock.Now=thread.PlanningExpiresAtUtc.AddSeconds(1);
        else plans.Stop("p",thread.HuddleId,thread.Revision,Key());
        var route=Destination();
        Assert.Throws<InvalidOperationException>(()=>routes.Save("p",thread.HuddleId,route,Key(),true,
            ()=>plans.InvalidateAutomaticApprovalForRoute("p",thread.HuddleId,route)));
        Assert.Empty(routes.List("p",thread.HuddleId));
        Assert.Empty(routes.ListProjectDestinations("p"));
    }
    [Fact]
    public async Task DefaultsAreOptInVersionedProjectAndMemberScopedAndExplicitSelectionWins()
    {
        var clock=new Clock();var store=new NativeDestinationStore(Path.Combine(_root,"native.db"),clock);var d=Destination();
        store.Save("p","ordinary",d,Key());Assert.Empty(store.ProjectDefaults("p",["codex"],clock.Now));
        var request=Key();store.Save("p","original",d,request,useForFutureHuddles:true);
        Assert.NotNull(store.Replay("p","original",d,request,true));Assert.Throws<InvalidOperationException>(()=>store.Replay("p","original",d,request));
        clock.Now=clock.Now.AddSeconds(1);var created=clock.Now;
        clock.Now=clock.Now.AddSeconds(1);store.Save("p","later",Destination("claude"),Key(),true);
        Assert.Equal("codex",Assert.Single(store.ProjectDefaults("p",["codex"],created)).Host);
        Assert.Equal("claude",Assert.Single(store.ProjectDefaults("p",["codex"],clock.Now)).Host);
        Assert.Empty(store.ProjectDefaults("other",["codex"],clock.Now));Assert.Empty(store.ProjectDefaults("p",["another-agent"],clock.Now));
        await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Task.Run(()=>store.MaterializeProjectDefaults("p","target",["codex"],created))));
        Assert.Equal("codex",Assert.Single(store.List("p","target")).Host);
        store.Save("p","explicit",Destination("explicit-host"),Key());store.MaterializeProjectDefaults("p","explicit",["codex"],created);
        Assert.Equal("explicit-host",Assert.Single(store.List("p","explicit")).Host);
        clock.Now=clock.Now.AddSeconds(1);var clear=Key();store.ClearProjectDefault("p","codex",clear);store.ClearProjectDefault("p","codex",clear);
        Assert.Empty(store.ProjectDefaults("p",["codex"],clock.Now));
        Assert.Single(store.ProjectDefaults("p",["codex"],created));Assert.Single(store.List("p","target"));
        Assert.Throws<InvalidOperationException>(()=>store.ClearProjectDefault("other","codex",clear));
    }
    [Fact]
    public void CurrentSelectionAndReusableVersionCommitAtomicallyAndLegacyRetryIsPreserved()
    {
        var store=new NativeDestinationStore(Path.Combine(_root,"native.db"));var d=Destination();var collision=Key();
        store.ClearProjectDefault("p","codex",collision);
        Assert.Throws<InvalidOperationException>(()=>store.Save("p","must-rollback",d,collision,true));
        Assert.Empty(store.List("p","must-rollback"));
        var legacy=Key();store.Save("p","legacy",d,legacy);Assert.Equal(d,store.Save("p","legacy",d,legacy,false));
        Assert.Empty(store.ProjectDefaults("p",["codex"],DateTimeOffset.UtcNow));
    }
    [Fact]
    public void ApprovalMaterializesOnlyApplicableDefaultsWithoutPollingOrGrantingUnacceptedWork()
    {
        var clock=new Clock();var store=new NativeDestinationStore(Path.Combine(_root,"native.db"),clock);
        store.Save("p","source",Destination(),Key(),true);clock.Now=clock.Now.AddSeconds(1);
        var plans=new PlanningHuddleStore(Path.Combine(_root,"plans.db"),clock);
        var h=plans.Create("p","Goal",["codex","claude"],Key());var service=new NativeDestinationService(store,plans,new InMemoryRelayStore(new InMemoryBusHub()),new RelayWorkspaceConfig{ResolvedWorkspaceRoot=_root},[]);
        Assert.Single(service.ProjectDefaults("p",h.HuddleId));Assert.Empty(store.List("p",h.HuddleId));
        Assert.Throws<InvalidOperationException>(()=>service.ApproveWithDefaults("p",h.HuddleId,h.Revision,Key()));Assert.Empty(store.List("p",h.HuddleId));
        h=plans.ProposeRole("codex",h.HuddleId,h.Revision,"Research","Inspect",Key());h=plans.ProposeRole("claude",h.HuddleId,h.Revision,"Review","Verify",Key());h=plans.Accept("codex",h.HuddleId,h.Revision,Key());
        var request=Key();h=service.ApproveWithDefaults("p",h.HuddleId,h.Revision,request);Assert.True(h.WorkAuthorized);Assert.Single(store.List("p",h.HuddleId));
        service.ApproveWithDefaults("p",h.HuddleId,h.Revision,request);Assert.Single(store.List("p",h.HuddleId));
        service.RevokeProjectWorkDestination("p","codex",Key());Assert.Single(store.List("p",h.HuddleId));
    }
    [Fact]
    public void SameHuddleReadShowsSavedAndClearedFuturePreferenceWhileEarlierInheritedPreviewIsStable()
    {
        var clock=new Clock();var store=new NativeDestinationStore(Path.Combine(_root,"native.db"),clock);
        var plans=new PlanningHuddleStore(Path.Combine(_root,"plans.db"),clock);
        var author=plans.Create("p","Authoring huddle",["codex","claude"],Key());
        var service=new NativeDestinationService(store,plans,new InMemoryRelayStore(new InMemoryBusHub()),new RelayWorkspaceConfig{ResolvedWorkspaceRoot=_root},[]);
        Assert.Empty(service.ProjectDefaults("p",author.HuddleId));Assert.Empty(service.List("p",author.HuddleId));
        clock.Now=clock.Now.AddSeconds(1);store.Save("p",author.HuddleId,Destination(),Key(),useForFutureHuddles:true);
        Assert.Equal("codex",Assert.Single(service.ProjectDefaults("p",author.HuddleId)).Host);
        Assert.Equal("pending",Assert.Single(service.List("p",author.HuddleId)).Status);
        clock.Now=clock.Now.AddSeconds(1);var earlier=plans.Create("p","Created before clear",["codex","claude"],Key());
        Assert.Equal("project-default",Assert.Single(service.List("p",earlier.HuddleId)).Status);
        clock.Now=clock.Now.AddSeconds(1);service.RevokeProjectWorkDestination("p","codex",Key());
        Assert.Empty(service.ProjectDefaults("p",author.HuddleId));Assert.Empty(service.ProjectDefaults("p",earlier.HuddleId));
        Assert.Equal("codex",Assert.Single(service.List("p",earlier.HuddleId)).Host);
        Assert.Equal("pending",Assert.Single(service.List("p",author.HuddleId)).Status);
        store.Save("p",earlier.HuddleId,Destination("explicit-host"),Key());
        Assert.Equal("explicit-host",Assert.Single(service.List("p",earlier.HuddleId)).Host);
        clock.Now=clock.Now.AddSeconds(1);var later=plans.Create("p","Created after clear",["codex","claude"],Key());
        Assert.Empty(service.List("p",later.HuddleId));Assert.DoesNotContain(store.List("p",earlier.HuddleId),d=>d.Host!="explicit-host");
    }
    [Fact]
    public void ExactAntigravityHuddleBindingCannotBecomeAReusableProjectDefaultImplicitly()
    {
        Directory.CreateDirectory(_root);var clock=new Clock();var host=new AntigravityDestinationHost(_root,clock);
        var huddle=Key();var native=Guid.NewGuid().ToString("D");host.Heartbeat("p",huddle,"carbon",_root,native,true);
        host.ValidateBinding("p",huddle,"carbon","existing",native,_root);
        Assert.Throws<InvalidOperationException>(()=>host.ValidateBinding("p",huddle,"carbon","existing",native,_root,requireProjectBinding:true));
        host.Heartbeat("p","","carbon",_root,native,true);host.ValidateBinding("p",huddle,"carbon","existing",native,_root,requireProjectBinding:true);
        clock.Now=clock.Now.AddMinutes(2);
        Assert.Throws<InvalidOperationException>(()=>host.ValidateBinding("p",huddle,"carbon","existing",native,_root,requireProjectBinding:true));
    }
    public void Dispose(){if(Directory.Exists(_root))Directory.Delete(_root,true);}
}
