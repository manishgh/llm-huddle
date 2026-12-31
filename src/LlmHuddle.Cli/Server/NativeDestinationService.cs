using System.Diagnostics;
using System.Text.Json;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;
using Microsoft.Extensions.Hosting;
namespace LlmHuddle.Cli.Server;
internal sealed record NativeHostInfo(string Host,string Label,bool Available,bool CanCreate,bool CanResume,string Detail,bool CanRequestWorkspaceEdits=false);
internal sealed record NativeChatChoice(string NativeId,string Label,string? Title=null,string? Summary=null,DateTimeOffset? LastActiveUtc=null,string Provenance="verified-native-session",string? Preview=null,string? DescriptionKind=null);
internal sealed record NativeDispatchScope(string ProjectId,string HuddleId,string AgentId,int Revision,string? ModelId=null,bool Chat=false)
{
    public (string Path,string Branch)? RemoteWorktree{get;init;}
    /// <summary>The thread whose Watch agents view shows this turn: for a plan, the thread it was made in.</summary>
    public string? ShownIn{get;init;}
    /// <summary>An empty chat prepared for this turn. The turn is still the agent's first in this thread.</summary>
    public string? StartIn{get;init;}
    /// <summary>Huddle's rules for a chat answer. The tool gets them beside the message, so the owner's chat shows only what was said.</summary>
    public string? Rules{get;init;}
    /// <summary>A file with the same text, for a tool that can read it from there. Other processes can read a command line.</summary>
    public string? RulesFile{get;init;}
    /// <summary>The Antigravity project in which a new chat starts.</summary>
    public string? NativeProject{get;init;}
    /// <summary>The whole conversation or plan is in the prompt. It goes through standard input: command lines are visible to other processes and limited in length.</summary>
    internal bool ThroughInput=>Chat||ShownIn is not null;
}
internal sealed record NativeDispatchResult(bool Success,string? NativeId,string Detail,string? Reply=null,bool ReplyTruncated=false)
{
    public TurnUsage? Usage{get;init;}
    /// <summary>Why the tool could not start on another computer, in words for the owner.</summary>
    public string? Problem{get;init;}
    public bool SessionLost{get;init;}
    /// <summary>The chat is open in the tool's own app, which allows only one writer.</summary>
    public bool InUse{get;init;}
    /// <summary>The turn went on in a copy of the chat, so its ID is a new one.</summary>
    public bool Copied{get;init;}
}
internal interface INativeHostAdapter
{
    NativeHostInfo Info {get;}
    ModelFamily Family {get;}
    /// <summary>The agent runs on another computer, so its folder and sessions cannot be checked here.</summary>
    bool IsRemote=>false;
    /// <summary>Whether the agent can call Huddle's tools during approved work.</summary>
    bool HasTools=>true;
    /// <summary>The tool takes <see cref="NativeDispatchScope.Rules"/> apart from the message.</summary>
    bool HidesRules=>false;
    /// <summary>Puts text into an existing chat that the model reads and the tool's app does not show. False: the tool cannot do this.</summary>
    Task<bool> TellAsync(string folder,string nativeId,string text,CancellationToken ct)=>Task.FromResult(false);
    bool VerifyExisting(string nativeId,string workspace);
    /// <summary>Prepares a chat that the tool's app shows in the right project. Null: the turn starts its own chat, or keeps the one it has.</summary>
    Task<string?> PrepareChatAsync(NativeDispatchScope scope,NativeDestination destination,CancellationToken ct)=>Task.FromResult<string?>(null);
    Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope,NativeDestination destination,string instruction,CancellationToken ct);
}
internal sealed partial class NativeDestinationService(NativeDestinationStore destinations,PlanningHuddleStore plans,AgentRegistry bus,
    WorkspaceConfig config,IEnumerable<INativeHostAdapter> adapters, IAntigravityDesktopLauncher? desktopLauncher=null, ProjectPlanningConnectionStore? planningConnections=null, RemoteComputers? remote=null, Func<ProjectTeam>? team=null, ProjectContext? context=null, ProjectMemory? memory=null)
{
    /// <summary>A plan made in a thread works without any setup: the agent gets it in its prompt and does not have to fetch it with Huddle's tools.</summary>
    private static bool UsesTools(PlanningHuddle plan,INativeHostAdapter adapter)=>adapter is AntigravityDestinationHost||adapter.HasTools&&plan.ParentId is null;
    /// <summary>The tool of this agent, on the computer where the agent runs. An agent on another computer never falls back to this one.</summary>
    private INativeHostAdapter? Adapter(string project,string agent,string host)
    {
        var adapter=adapters.SingleOrDefault(a=>a.Info.Host==host);
        return remote?.Place(project,agent) is {} place?(adapter as InstalledCliNativeAdapter)?.At(place,remote):adapter;
    }
    private static bool FolderReady(INativeHostAdapter adapter,string folder)=>adapter.IsRemote||Directory.Exists(folder);
    private NativeDestination Placed(string project,NativeDestination d)=>remote?.Place(project,d.AgentId) is {} place?d with {Place=place.Label}:d;
    internal IReadOnlyList<NativeHostInfo> Hosts()=>adapters.Select(a=>a.Info).ToArray();
    internal IReadOnlyList<NativeDestination> List(string project,string huddle)
    {
        var conversation=plans.Get(project,huddle)??throw new KeyNotFoundException();var plan=conversation.Huddle;
        var explicitChoices=destinations.List(project,huddle);
        return explicitChoices.Concat(destinations.ProjectDefaults(project,plan.Participants.Select(p=>p.AgentId).ToArray(),plan.CreatedAtUtc)
            .Where(d=>!explicitChoices.Any(e=>e.AgentId==d.AgentId))).OrderBy(d=>d.AgentId,StringComparer.Ordinal).Select(d=>Placed(project,ReadStatus(conversation,d))).ToArray();
    }
    private NativeDestination ReadStatus(PlanningHuddleConversation conversation,NativeDestination d)
    {
        var plan=conversation.Huddle;
        if(plan.WorkAuthorized&&d.Status=="completed"&&d.DispatchedRevision==plan.Revision&&
           PlanningHuddleStore.FollowUpHeld(conversation,d.AgentId,destinations.DeliveredThrough(plan.ProjectId,plan.HuddleId,d,plan.Revision)))
            return d with {Detail=$"Paused after {PlanningHuddleStore.AutomaticTurnLimit} automatic replies to other agents. Send a message in this thread to continue."};
        if(!plan.WorkAuthorized||d.Status is "dispatching" or "uncertain"||d.DispatchedRevision==plan.Revision||d.Mode=="new"&&d.DispatchedRevision is not null&&d.NativeId is null)return d;
        try
        {
            var adapter=Adapter(plan.ProjectId,d.AgentId,d.Host);
            if(adapter is AntigravityDestinationHost recoveryHost)
            {
                try{recoveryHost.ValidateBinding(plan.ProjectId,plan.HuddleId,d.AgentId,d.Mode,d.NativeId,d.WorkspacePath);}
                catch(InvalidOperationException){var desktop=DesktopStatus(plan,d);if(desktop.Status!=d.Status)return desktop;}
            }
            if(adapter is null||!adapter.Info.Available)return d with {Status="waiting-for-host",Detail=adapter is {IsRemote:true}?adapter.Info.Detail:"This revision is approved; its selected native host is unavailable. No dispatch or reply is confirmed."};
            if(!Path.IsPathFullyQualified(d.WorkspacePath)||!FolderReady(adapter,d.WorkspacePath))return d with {Status="waiting-for-folder",Detail="This revision is approved; its selected project folder is unavailable. No dispatch or reply is confirmed."};
            if(adapter is AntigravityDestinationHost ag)ag.ValidateBinding(plan.ProjectId,plan.HuddleId,d.AgentId,d.Mode,d.Mode=="new"?null:d.NativeId,d.WorkspacePath);
            else if(d.NativeId is not null&&!adapter.VerifyExisting(d.NativeId,d.SessionFolder))return d with {Status="waiting-for-binding",Detail="This revision is approved; its native conversation identity or project folder binding cannot currently be verified."};
            lock(_worktreeFailures)if(_worktreeFailures.TryGetValue(WorktreeKey(plan,d),out var failed))
                return d with {Status="waiting-for-folder",Detail="Git could not create this agent's worktree: "+failed.Detail+" Huddle tries again every minute."};
            return d with {Status="ready",Detail="This revision is approved; waiting for its selected native dispatch. No new reply is confirmed."};
        }
        catch(Exception e)when(e is IOException or InvalidOperationException or UnauthorizedAccessException)
        {return d with {Status="waiting-for-binding",Detail="This revision is approved; its selected native host binding is not currently available."};}
    }
    internal async Task<IReadOnlyList<NativeDestination>> ListAsync(string project,string huddle,CancellationToken ct)
    {
        if(plans.Get(project,huddle) is {Huddle.IsChat:true} chat)return await ChatStatusAsync(chat,ct);
        var items=List(project,huddle);
        if(!items.Any(d=>d.Status=="ready"||d.RecoveryRevision is not null))return items;
        var registered=await bus.ListAgentsAsync(ct);
        var nodeRoot=config.ResolvedWorkspaceRoot??Environment.CurrentDirectory;
        return items.Select(d=>(d.Status=="ready"||d.RecoveryRevision is not null)&&!registered.Any(r=>r.AgentId==d.AgentId&&r.Family==adapters.Single(a=>a.Info.Host==d.Host).Family&&SameFolder(r.WorkspaceRoot,nodeRoot))
            ?d with {Status="waiting-for-binding",Detail="This revision is approved; matching participant family and node workspace registration is required before dispatch.",RecoveryRevision=null}:d).ToArray();
    }
    internal async Task<NativeDestination> SelectAsync(string project,string huddle,string agent,string host,string mode,string? nativeId,string workspace,string requestId,CancellationToken ct,bool allowWorkspaceEdits=false,bool useForFutureHuddles=false)
    {
        var plan=plans.Get(project,huddle)?.Huddle??throw new KeyNotFoundException();
        if(!plan.Participants.Any(p=>p.AgentId==agent)||agent.StartsWith("api-",StringComparison.Ordinal))throw new ArgumentException("Choose a native participant in this huddle.");
        var adapter=Adapter(project,agent,host)??throw new ArgumentException("Choose a supported native host.");
        if(mode is not ("new" or "existing"))throw new ArgumentException("Choose new or existing.");
        if(mode=="existing"&&adapter.IsRemote)throw new ArgumentException("An agent on another computer starts with a new chat.");
        var root=Path.GetFullPath(config.ResolvedWorkspaceRoot??Environment.CurrentDirectory);
        if(!Path.IsPathFullyQualified(workspace)||!Directory.Exists(workspace))throw new ArgumentException("Use an explicit existing absolute project folder.");
        workspace=Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if(mode=="existing")nativeId=Guid.TryParse(nativeId,out var uuid)?uuid.ToString("D"):throw new ArgumentException("Use an explicit native session UUID.");
        else if(!string.IsNullOrEmpty(nativeId))throw new ArgumentException("New destinations cannot claim an existing session ID.");
        var proposed=new NativeDestination(agent,host,mode,nativeId,workspace,"pending","Waiting for owner approval of an accepted current revision.",AllowWorkspaceEdits:allowWorkspaceEdits);
        if(destinations.Replay(project,huddle,proposed,requestId,useForFutureHuddles) is {} replay)return replay;
        if(!adapter.Info.Available || !(mode=="new"?adapter.Info.CanCreate:adapter.Info.CanResume))throw new InvalidOperationException(adapter.Info.Detail);
        await VerifyParticipant(agent,adapter,root,ct);
        if(adapter is AntigravityDestinationHost ag) ag.ValidateBinding(project,huddle,agent,mode,nativeId,workspace,requireProjectBinding:useForFutureHuddles);
        if(adapter is not AntigravityDestinationHost && mode=="existing"&&!adapter.VerifyExisting(nativeId!,workspace))throw new InvalidOperationException("Native session lookup failed or its folder does not match. Existing destination was retained.");
        return destinations.Save(project,huddle,proposed,requestId,useForFutureHuddles,()=>
        {
            plans.InvalidateAutomaticApprovalForRoute(project,huddle,proposed);
            if(useForFutureHuddles)plans.InvalidateAutomaticApprovalsForProjectDefault(project,agent,proposed);
        });
    }
    internal async Task<IReadOnlyList<NativeChatChoice>> ChatsAsync(string project,string huddle,string agent,string host,string workspace,CancellationToken ct)
    {
        var plan=plans.Get(project,huddle)?.Huddle??throw new KeyNotFoundException();
        if(!plan.Participants.Any(p=>p.AgentId==agent))throw new KeyNotFoundException();
        if(!Path.IsPathFullyQualified(workspace)||!Directory.Exists(workspace))throw new ArgumentException("Choose an existing absolute project folder.");
        var adapter=Adapter(project,agent,host)??throw new ArgumentException("Choose a supported native host.");
        await VerifyParticipant(agent,adapter,config.ResolvedWorkspaceRoot??Environment.CurrentDirectory,ct);
        return adapter switch
        {
            AntigravityDestinationHost ag=>ag.ListChats(project,huddle,agent,workspace),
            InstalledCliNativeAdapter cli=>cli.ListChats(workspace),
            _=>[]
        };
    }
    private async Task<AgentRegistration> VerifyParticipant(string agent,INativeHostAdapter adapter,string workspace,CancellationToken ct)
    {
        var registration=(await bus.ListAgentsAsync(ct)).FirstOrDefault(r=>r.AgentId==agent);
        if(registration is null||registration.Family!=adapter.Family||!SameFolder(registration.WorkspaceRoot,workspace))
            throw new InvalidOperationException("Register this participant with its matching native family and workspace before choosing this host.");
        return registration;
    }
    private readonly Dictionary<string,Task> _running=new();
    private readonly object _dispatchGate=new();
    private int _scanOffset;
    internal async Task RunOnce(CancellationToken ct,bool waitForCompletion=true)
    {
        var page=destinations.Pending(_scanOffset);
        _scanOffset=page.Count<256||_scanOffset>int.MaxValue-256?0:_scanOffset+256;
        foreach(var (project,huddle) in page)
        {
            var conversation=plans.Get(project,huddle);
            var plan=conversation?.Huddle;
            if(conversation is null||plan is null||plan.State!=PlanningHuddleState.Approved||!plan.AllAccepted)continue;
            foreach(var destination in destinations.List(project,huddle))
            {
                if(destination.Status=="dispatching"||destination.Mode=="new"&&destination.DispatchedRevision is not null&&destination.NativeId is null)continue;
                if(destination.DispatchedRevision==plan.Revision)
                {
                    if(destination.Status=="completed"&&destination.NativeId is not null&&
                       PlanningHuddleStore.LatestTargetedFollowUp(conversation,destination.AgentId,destinations.DeliveredThrough(project,huddle,destination,plan.Revision)) is {} followUp)
                    {
                        var followKey=$"{project}:{huddle}:{destination.AgentId}:{plan.Revision}:f:{followUp.TargetSequence}";
                        lock(_dispatchGate)
                        {
                            foreach(var done in _running.Where(p=>p.Value.IsCompleted).Select(p=>p.Key).ToArray())_running.Remove(done);
                            if(_running.Count>=4||_running.ContainsKey(followKey))continue;
                            _running.Add(followKey,Task.Run(()=>DispatchFollowUpOne(project,huddle,plan,destination,followUp.TargetSequence,followUp.DeltaFromSequence,ct),ct));
                        }
                    }
                    continue;
                }
                try{await RecoverDesktop(plan,destination,ct);}catch(InvalidOperationException){lock(_wakeGate)_wakeStatus.Remove(WakeKey(plan,destination)); /* Authority changed; no desktop start. */ }
                var key=project+":"+huddle+":"+destination.AgentId+":"+plan.Revision;
                lock(_dispatchGate)
                {
                    foreach(var done in _running.Where(p=>p.Value.IsCompleted).Select(p=>p.Key).ToArray())_running.Remove(done);
                    if(_running.Count>=4||_running.ContainsKey(key))continue;
                    _running.Add(key,Task.Run(()=>DispatchOne(project,huddle,plan,destination,ct),ct));
                }
            }
        }
        await RunChats(ct);
        FlushReplies();
        if(waitForCompletion){Task[] tasks;lock(_dispatchGate)tasks=_running.Values.ToArray();await Task.WhenAll(tasks);FlushReplies();}
    }
    internal void FlushReplies()
    {
        foreach(var delivery in destinations.UnrecordedReplies())
        {
            var requestPrefix = delivery.TargetSequence is not null ? "native-followup-reply:" : "native-reply:";
            plans.RecordNativeReply(delivery.ProjectId,delivery.HuddleId,delivery.AgentId,delivery.Revision,
                delivery.Host,delivery.NativeId!,delivery.Reply!,delivery.ReplyTruncated,requestPrefix+delivery.ReceiptId);
            destinations.MarkReplyRecorded(delivery);
        }
    }
    internal async Task Drain(){Task[] tasks;lock(_dispatchGate)tasks=_running.Values.ToArray();await Task.WhenAll(tasks);}
    private async Task DispatchOne(string project,string huddle,PlanningHuddle plan,NativeDestination destination,CancellationToken ct)
    {
        var adapter=Adapter(project,destination.AgentId,destination.Host);
        if(adapter is null||adapter is AntigravityDestinationHost||!adapter.Info.Available||!plan.Participants.Any(p=>p.AgentId==destination.AgentId&&p.AcceptedRevision==plan.Revision))return;
        string? modelId;
        try
        {
            var registration=await VerifyParticipant(destination.AgentId,adapter,config.ResolvedWorkspaceRoot??Environment.CurrentDirectory,ct);
            modelId=registration.ModelId;
            if(!FolderReady(adapter,destination.SessionFolder)||!Path.IsPathFullyQualified(destination.WorkspacePath))return;
            if(destination.NativeId is not null&&!adapter.VerifyExisting(destination.NativeId,destination.SessionFolder))return;
        }
        catch(InvalidOperationException){return;}
        if(!adapter.IsRemote&&!await PrepareWorktree(plan,destination,ct))return;
        var worktree=adapter.IsRemote?null:WorktreeOf(plan,destination);
        // A new chat starts inside its worktree. An existing chat can resume only from its own folder, so it is told the path instead.
        if(destination.NativeId is null&&worktree is not null)destination=destination with {RunFolder=GitWorktrees.RunFolder(destination.WorkspacePath,worktree)};
        var current=plans.Get(project,huddle);
        var seen=current?.Huddle.LastEventSequence;
        var approved=current?.Events.LastOrDefault(e=>e.Kind=="work.approved"&&e.Revision==plan.Revision)?.Sequence??0;
        if(destinations.Claim(project,huddle,destination.AgentId,plan.Revision,destination,seen,destination.RunFolder) is not {} generation)return;
        var latest=plans.Get(project,huddle)?.Huddle;
        if(latest is null||latest.State!=PlanningHuddleState.Approved||latest.Revision!=plan.Revision||!latest.AllAccepted)
        {destinations.Complete(project,huddle,destination.AgentId,plan.Revision,generation,"cancelled","Approval changed before dispatch; no native turn was started.");return;}
        try
        {
            var instruction=UsesTools(plan,adapter)?HandoffInstructions.Kickoff(plan,destination,approved,worktree,adapter.IsRemote):HandoffInstructions.WithPlan(plans.Get(project,huddle)!,destination,0,worktree,adapter.IsRemote);
            var scope=Scope(plan,destination,modelId,adapter);
            if(destination.NativeId is null)scope=scope with {StartIn=await adapter.PrepareChatAsync(scope,destination,ct)};
            if(!UsesTools(plan,adapter))(scope,instruction)=await DeliverPlan(scope,adapter,destination,instruction,ct);
            var task=destinations.WithApprovalRouting(plan,(routing,currentDefaults)=>
            {
                if(!routing.Any(d=>NativeDestinationStore.SameWorkDestination(d,destination)))throw new InvalidOperationException("The native destination changed before dispatch.");
                return plans.WithAuthorizedWorkStart(project,huddle,plan.Revision,destination,
                    ()=>adapter.DispatchAsync(scope,destination,instruction,ct),currentDefaults);
            });
            var result=KeepNotes(project,destination.AgentId,await task);
            if(result.NativeId is null&&destination.Mode=="new")result=new(false,null,result.Problem??"Native conversation ID was not confirmed; inspect native host. No further creation will be attempted."){Usage=result.Usage};
            if(result.NativeId is not null&&destination.NativeId is not null&&(!Guid.TryParse(result.NativeId,out var returned)||!Guid.TryParse(destination.NativeId,out var requested)||returned!=requested))
                result=new(false,destination.NativeId,"Native host returned a different session ID; requested binding retained. Inspect native host."){Usage=result.Usage};
            destinations.Complete(project,huddle,destination.AgentId,plan.Revision,generation,result.Success?"completed":"failed",result.Detail,result.NativeId,
                result.Success?result.Reply:null,result.ReplyTruncated,result.Usage);
            FlushReplies();
        }
        catch(OperationCanceledException){destinations.Complete(project,huddle,destination.AgentId,plan.Revision,generation,"uncertain","Dispatch interrupted; inspect native host before any further action.");throw;}
        catch(Exception ex) when(ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {destinations.Complete(project,huddle,destination.AgentId,plan.Revision,generation,"failed","Native host could not complete the dispatch; no automatic retry.");}
    }

    private static NativeDispatchScope Scope(PlanningHuddle plan,NativeDestination d,string? model,INativeHostAdapter adapter)=>
        new(plan.ProjectId,plan.HuddleId,d.AgentId,plan.Revision,model){ShownIn=plan.ParentId,RemoteWorktree=adapter.IsRemote&&HandoffInstructions.OwnWorktree(plan,d)?
            (GitWorktrees.PathFor("",plan.HuddleId,d.AgentId).Replace('\\','/'),GitWorktrees.Branch(plan.HuddleId,d.AgentId)):null};
    private static string? WorktreeOf(PlanningHuddle plan,NativeDestination d)
    {
        var path=GitWorktrees.PathFor(d.WorkspacePath,plan.HuddleId,d.AgentId);
        return plan.WorkspaceMode=="worktree"&&GitWorktrees.Exists(path)?path:null;
    }
    private readonly Dictionary<string,(DateTimeOffset RetryAt,string Detail)> _worktreeFailures=new();
    private static string WorktreeKey(PlanningHuddle plan,NativeDestination d)=>plan.HuddleId+":"+d.AgentId;
    // The owner chose separate worktrees. Editing the shared folder instead would mix agents' changes, so wait and say why.
    private async Task<bool> PrepareWorktree(PlanningHuddle plan,NativeDestination d,CancellationToken ct)
    {
        if(plan.WorkspaceMode!="worktree"||!d.AllowWorkspaceEdits||WorktreeOf(plan,d) is not null||GitWorktrees.RepositoryRoot(d.WorkspacePath) is null)return true;
        var key=WorktreeKey(plan,d);
        lock(_worktreeFailures)if(_worktreeFailures.TryGetValue(key,out var failed)&&failed.RetryAt>DateTimeOffset.UtcNow)return false;
        await _worktreeGate.WaitAsync(ct);
        try
        {
            var (ready,detail)=await GitWorktrees.ProvisionAsync(d.WorkspacePath,plan.HuddleId,d.AgentId,ct);
            lock(_worktreeFailures){if(ready)_worktreeFailures.Remove(key);else _worktreeFailures[key]=(DateTimeOffset.UtcNow.AddMinutes(1),detail);}
            return ready;
        }
        finally{_worktreeGate.Release();}
    }
    private readonly SemaphoreSlim _worktreeGate=new(1,1); // Git locks the repository while it adds a worktree.

    private async Task DispatchFollowUpOne(string project,string huddle,PlanningHuddle plan,NativeDestination destination,long targetSequence,long deltaFromSequence,CancellationToken ct)
    {
        var adapter=Adapter(project,destination.AgentId,destination.Host);
        if(adapter is null||adapter is AntigravityDestinationHost||!adapter.Info.Available||!adapter.Info.CanResume||destination.NativeId is null||
           !plan.Participants.Any(p=>p.AgentId==destination.AgentId&&p.AcceptedRevision==plan.Revision))return;
        string? modelId;
        try
        {
            var registration=await VerifyParticipant(destination.AgentId,adapter,config.ResolvedWorkspaceRoot??Environment.CurrentDirectory,ct);
            modelId=registration.ModelId;
            if(!FolderReady(adapter,destination.SessionFolder)||!Path.IsPathFullyQualified(destination.WorkspacePath))return;
            if(destination.Mode=="existing"&&!adapter.VerifyExisting(destination.NativeId,destination.SessionFolder))return;
        }
        catch(InvalidOperationException){return;}
        if(destinations.ClaimFollowUp(project,huddle,destination.AgentId,plan.Revision,targetSequence,destination) is not {} generation)return;
        var latest=plans.Get(project,huddle)?.Huddle;
        if(latest is null||latest.State!=PlanningHuddleState.Approved||latest.Revision!=plan.Revision||!latest.AllAccepted)
        {destinations.CompleteFollowUp(project,huddle,destination.AgentId,plan.Revision,targetSequence,generation,"cancelled","Approval changed before follow-up dispatch; no native turn was started.");return;}
        try
        {
            var resumable=destination with {Mode="existing"};
            var instruction=UsesTools(plan,adapter)?HandoffInstructions.FollowUp(plan,destination,targetSequence,deltaFromSequence,adapter.IsRemote?null:WorktreeOf(plan,destination),adapter.IsRemote):HandoffInstructions.WithPlan(plans.Get(project,huddle)!,destination,deltaFromSequence,adapter.IsRemote?null:WorktreeOf(plan,destination),adapter.IsRemote);
            var scope=Scope(plan,destination,modelId,adapter);
            if(!UsesTools(plan,adapter))(scope,instruction)=await DeliverPlan(scope,adapter,resumable,instruction,ct);
            var task=destinations.WithApprovalRouting(plan,(routing,currentDefaults)=>
            {
                if(!routing.Any(d=>d.AgentId==destination.AgentId&&d.Host==destination.Host&&d.AllowWorkspaceEdits==destination.AllowWorkspaceEdits&&SameFolder(d.WorkspacePath,destination.WorkspacePath)))
                    throw new InvalidOperationException("The native destination changed before follow-up dispatch.");
                return plans.WithAuthorizedWorkStart(project,huddle,plan.Revision,destination,
                    ()=>adapter.DispatchAsync(scope,resumable,instruction,ct),currentDefaults);
            });
            var result=KeepNotes(project,destination.AgentId,await task);
            if(!result.Copied&&result.NativeId is not null&&(!Guid.TryParse(result.NativeId,out var returned)||!Guid.TryParse(destination.NativeId,out var requested)||returned!=requested))
                result=new(false,destination.NativeId,"Native host returned a different session ID on follow-up; retained bound session."){Usage=result.Usage};
            destinations.CompleteFollowUp(project,huddle,destination.AgentId,plan.Revision,targetSequence,generation,result.Success?"completed":"failed",result.Detail,result.Copied?result.NativeId??destination.NativeId:destination.NativeId,
                result.Success?result.Reply:null,result.ReplyTruncated,result.Usage);
            FlushReplies();
        }
        catch(OperationCanceledException){destinations.CompleteFollowUp(project,huddle,destination.AgentId,plan.Revision,targetSequence,generation,"uncertain","Follow-up dispatch interrupted; inspect native host before any further action.");throw;}
        catch(Exception ex) when(ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {destinations.CompleteFollowUp(project,huddle,destination.AgentId,plan.Revision,targetSequence,generation,"failed","Native host could not complete follow-up dispatch.");}
    }

    internal static bool SameFolder(string left,string right)=>Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal);
}
internal sealed class NativeDestinationRunner(NativeDestinationService service):BackgroundService
{
    public override async Task StopAsync(CancellationToken cancellationToken){await base.StopAsync(cancellationToken);try{await service.Drain().WaitAsync(cancellationToken);}catch(OperationCanceledException){ }}
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            try{await service.RunOnce(stoppingToken,waitForCompletion:false);}catch(Exception)when(!stoppingToken.IsCancellationRequested){ /* Metadata stays in durable receipts; no transcript logging. */ }
            await Task.Delay(TimeSpan.FromSeconds(2),stoppingToken);
        }
    }
}
/// <summary>Official persistent CLI turn interfaces. Does not open or impersonate a desktop window.</summary>
internal sealed class InstalledCliNativeAdapter(string host,string? executable,string sessionRoot,IReadOnlyList<string>? prefixArguments=null,
    Func<string,string,string,bool>? allowsProgress=null,LlmHuddle.Cli.Security.AgentLaunchCredentials? credentials=null,Func<string,string?>? sessionFile=null,AgentActivityLog? activity=null,
    IProjectChats? projectChats=null,Func<NativeDispatchScope,NativeDestination,CancellationToken,Task<string?>>? nativeProject=null):INativeHostAdapter
{
    private RemotePlace? _place;
    private RemoteComputers? _remote;
    /// <summary>The same tool on another computer.</summary>
    internal InstalledCliNativeAdapter At(RemotePlace place,RemoteComputers remote)=>
        new(host,executable,sessionRoot,null,allowsProgress,credentials,sessionFile,activity){_place=place,_remote=remote};
    public bool IsRemote=>_place is not null;
    public bool HasTools=>_place is null||_remote!.HasTools(_place,host);

    internal static string? ResolveInstalled(string command)
    {
        var path=PtyManagedSessionManager.ResolveExecutable(command);
        if(path is not null && (!OperatingSystem.IsWindows()||Path.GetExtension(path).Equals(".exe",StringComparison.OrdinalIgnoreCase)))return path;
        return PtyManagedSessionManager.InstalledElsewhere(command);
    }

    internal static bool IsConcreteModelId(string? modelId) =>
        !string.IsNullOrWhiteSpace(modelId) &&
        !modelId.Equals("fixture", StringComparison.OrdinalIgnoreCase) &&
        !modelId.Equals("unknown", StringComparison.OrdinalIgnoreCase) &&
        !modelId.Equals("default", StringComparison.OrdinalIgnoreCase) &&
        modelId.Length <= 128 &&
        modelId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');

    public ModelFamily Family => host switch
    {
        "codex" => ModelFamily.CodexGpt,
        "gemini" or "agy" => ModelFamily.Gemini,
        _ => ModelFamily.Claude
    };

    private string HostLabel => host switch
    {
        "codex" => "Codex CLI",
        "gemini" => "Gemini CLI",
        "agy" => "Antigravity CLI",
        _ => "Claude Code CLI"
    };

    public NativeHostInfo Info=>_place is not null?new(host,HostLabel+" · "+_place.ComputerName,_place.Problem is null,_place.Problem is null,_place.Problem is null,_place.Problem??"Runs in "+_place.Label+".",true):new(host,HostLabel,executable is not null,executable is not null,executable is not null,
        executable is null?"Native executable not installed. No alternate provider will be started.":"Persistent native CLI turn; read-only kickoff and stored CLI login; broader execution needs native owner authorization. Does not open a desktop window. Existing UUID must match this workspace's native metadata. Workspace edits require explicit owner opt-in and retain native permissions.",true);
    public bool VerifyExisting(string id,string workspace)=>IsRemote||Guid.TryParse(id,out var uuid)&&ReadMetadata(workspace,uuid).Any();
    internal IReadOnlyList<NativeChatChoice> ListChats(string workspace)=>IsRemote?[]:NativeChatMetadataCatalog.List(host,sessionRoot,workspace);
    private IEnumerable<NativeChatChoice> ReadMetadata(string workspace,Guid? required)
    {
        if(!Directory.Exists(sessionRoot))yield break;
        foreach(var file in Directory.EnumerateFiles(sessionRoot,"*.jsonl",SearchOption.AllDirectories).Take(20000))
        {
            if(required is {} expected&&!Path.GetFileName(file).Contains(expected.ToString("D"),StringComparison.OrdinalIgnoreCase))continue;
            NativeChatChoice? choice=null;
            try
            {
                using var reader=new StreamReader(file);var consumed=0;
                for(var n=0;n<32;n++)
                {
                    var line=ReadBoundedLine(reader,65536-consumed);if(line is null)break;consumed+=line.Length;if(consumed>=65536)break;
                    try
                    {
                        using var doc=JsonDocument.Parse(line);var data=doc.RootElement;
                        if(host=="codex")
                        {if(!data.TryGetProperty("type",out var type)||type.GetString()!="session_meta"||!data.TryGetProperty("payload",out data))continue;}
                        var idKey=host=="codex"?"id":"sessionId";
                        if(data.TryGetProperty(idKey,out var sid)&&Guid.TryParse(sid.GetString(),out var parsed)&&(required is null||parsed==required)&&
                            data.TryGetProperty("cwd",out var cwd)&&cwd.GetString() is {} folder&&NativeDestinationService.SameFolder(folder,workspace))
                        {choice=new(parsed.ToString("D"),HostLabel+" · "+parsed.ToString("D"));break;}
                    }
                    catch(JsonException){ }
                }
            }
            catch(Exception e)when(e is IOException or UnauthorizedAccessException){ }
            if(choice is not null)yield return choice;
        }
    }
    internal static readonly string[] UnusedInChat=["apps","plugins","browser_use","computer_use","image_generation","multi_agent","goals","tool_suggest",
        "skill_mcp_dependency_install","workspace_dependencies"];
    // A --print turn cannot ask for permission, so every other call that needs approval is refused.
    private static readonly string ClaudeHuddleTools=string.Join(',',LlmHuddle.Cli.Security.AgentToolPolicy.WorkTools.Select(tool=>"mcp__llm-huddle__"+tool));
    /// <summary>Without an <paramref name="instruction"/> the tool reads it from its standard input.</summary>
    internal IReadOnlyList<string> Arguments(NativeDestination d,string? instruction,NativeDispatchScope? scope=null)
    {
        if(scope?.ThroughInput==true)instruction=null;
        var modelId = scope?.ModelId;
        if(host=="codex")
        {
            var args=new List<string>{"exec","--sandbox",d.AllowWorkspaceEdits?"workspace-write":"read-only"};
            // Codex refuses to start outside a Git repository. Reading there is safe; editing still needs a repository.
            if(!d.AllowWorkspaceEdits)args.Add("--skip-git-repo-check");
            if(IsConcreteModelId(modelId))args.AddRange(["--model",modelId!]);
            // Codex sends the definitions of every enabled feature with each request. A read-only answer needs none of these,
            // and leaving them out saves over a third of the input of a short turn. Approved work keeps the owner's full setup.
            if(scope?.Chat==true)foreach(var feature in UnusedInChat)args.AddRange(["-c",$"features.{feature}=false"]);
            if(scope is not null && scope.AgentId==d.AgentId && d.Host==host &&
                allowsProgress?.Invoke(scope.ProjectId,d.AgentId,d.WorkspacePath)==true)
                args.AddRange(["-c","mcp_servers.llm-huddle.tools.huddle_plan_discuss.approval_mode=\"approve\""]);
            // Codex keeps these as a developer message, which its app does not show. A TOML string is written like a JSON string.
            if(scope?.Rules is {} rules)args.AddRange(["-c","developer_instructions="+JsonSerializer.Serialize(rules)]);
            if(d.NativeId is not null)args.AddRange(["resume",d.NativeId]);
            else if(d.ForkFrom is not null)args.AddRange(["fork",d.ForkFrom]);
            args.AddRange(["--json",instruction??"-"]);
            return args;
        }
        if(host=="agy")
        {
            if(d.NativeId is null&&d.ForkFrom is not null)throw new InvalidOperationException("Antigravity cannot copy a chat.");
            // The prompt is one JSON line on standard input, see AgyPrompt. Without a terminal, agy refuses every step that would need a permission.
            var args=new List<string>{"--input-format","stream-json","--output-format","stream-json","--mode",d.AllowWorkspaceEdits?"accept-edits":"plan"};
            if(IsConcreteModelId(modelId))args.AddRange(["--model",modelId!]);
            if(d.NativeId is not null)args.Add("--conversation="+d.NativeId);
            else if(scope?.NativeProject is {} inProject)args.Add("--project="+inProject);
            return args;
        }
        if(host=="gemini")
        {
            var args=new List<string>();
            if(IsConcreteModelId(modelId))args.AddRange(["--model",modelId!]);
            args.AddRange(["--approval-mode",d.AllowWorkspaceEdits?"auto_edit":"plan"]);
            if(d.NativeId is not null)args.AddRange(["--resume",d.NativeId]);
            else if(d.ForkFrom is not null)args.AddRange(["--session-file",sessionFile?.Invoke(d.ForkFrom)??throw new InvalidOperationException("The linked chat no longer exists.")]);
            else args.AddRange(["--session-id",Guid.NewGuid().ToString("D")]);
            args.AddRange(["--output-format","stream-json"]);
            if(instruction is not null)args.AddRange(["--prompt",instruction]);
            return args;
        }
        var claudeArgs=new List<string>{"--permission-mode",d.AllowWorkspaceEdits?"acceptEdits":"plan","--allowedTools",ClaudeHuddleTools,"--print","--output-format","stream-json","--verbose"};
        if(IsConcreteModelId(modelId))claudeArgs.AddRange(["--model",modelId!]);
        if(d.NativeId is null&&d.ForkFrom is not null)claudeArgs.AddRange(["--resume",d.ForkFrom,"--fork-session"]);
        if(d.NativeId is null)claudeArgs.AddRange(["--session-id",Guid.NewGuid().ToString("D")]);
        else claudeArgs.AddRange(["--resume",d.NativeId]);
        // Without "off" Claude repeats the instructions of the chat's first turn, which may have been made before Huddle's rules.
        if(scope?.Rules is {} system)claudeArgs.AddRange([scope.RulesFile is null?"--append-system-prompt":"--append-system-prompt-file",scope.RulesFile??system,"--system-prompt-snapshot","off"]);
        // A chat answer needs no MCP servers, and their tool definitions would be sent with every request.
        if(scope?.Chat==true)claudeArgs.Add("--strict-mcp-config");
        if(instruction is not null)claudeArgs.Add(instruction);
        return claudeArgs;
    }
    internal static string AgyPrompt(string text)=>JsonSerializer.Serialize(new{@event="user",message=new{content=text}})+"\n";
    public bool HidesRules=>!IsRemote&&(host is "codex" or "claude");
    public async Task<bool> TellAsync(string folder,string nativeId,string text,CancellationToken ct)
    {
        if(host!="codex"||IsRemote||executable is null||prefixArguments is not null)return false;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try{return await CodexConnection.RunAsync(executable,folder,connection=>connection.TellAsync(nativeId,text),timeout.Token);}
        catch(Exception e)when(e is IOException or InvalidOperationException or JsonException or KeyNotFoundException or System.ComponentModel.Win32Exception
            ||e is OperationCanceledException&&!ct.IsCancellationRequested){return false;}
    }
    public async Task<string?> PrepareChatAsync(NativeDispatchScope scope,NativeDestination d,CancellationToken ct)
    {
        if(projectChats is null||IsRemote)return null;
        // Codex copies a linked chat into the project first. Its rules can then go into the copy, where its app does not show them.
        if(d.ForkFrom is not null)return host=="codex"&&d.NativeId is null&&scope.Chat?await projectChats.CopyAsync(scope,d with {NativeId=d.ForkFrom},ct):null;
        return d.NativeId is null||host=="codex"&&CodexSessionUsage.IsHidden(sessionRoot,d.NativeId)?await projectChats.OpenAsync(scope,d,ct):null;
    }
    public async Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope,NativeDestination d,string instruction,CancellationToken ct)
    {
        if(scope.StartIn is not null)d=d with {NativeId=scope.StartIn};
        if(host=="claude"&&!IsRemote&&scope is {Rules:not null,RulesFile:null})
        {
            var file=Path.Combine(Path.GetTempPath(),"llm-huddle-"+Guid.NewGuid().ToString("N")+".txt");
            try
            {
                await using(var stream=new FileStream(file,OperatingSystem.IsWindows()?new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.Write}:
                    new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.Write,UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite}))
                    await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(scope.Rules),ct);
                return await DispatchAsync(scope with {RulesFile=file},d,instruction,ct);
            }
            finally{File.Delete(file);}
        }
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromMinutes(15));
        if(_place is null)
        {
            if(nativeProject is not null&&d.NativeId is null)scope=scope with {NativeProject=await nativeProject(scope,d,timeout.Token)};
            var (process,arguments)=Local(scope,d,instruction);
            var used=d.NativeId??d.ForkFrom;
            var before=host!="codex"?null:used is null?new TurnUsage(0,0,0,0):CodexSessionUsage.Total(sessionRoot,used);
            var result=await RunAsync(process,arguments,scope,d,host=="agy"?AgyPrompt(instruction):scope.ThroughInput?instruction:"",null,timeout.Token);
            // The owner reads this chat in the Codex app. Only chats of threads are copied; a chat the owner chose for work stays the one that is used.
            if(result.InUse&&scope.ThroughInput&&projectChats is not null&&await projectChats.CopyAsync(scope,d,timeout.Token) is {} copy)
            {
                d=d with {NativeId=copy};
                (process,arguments)=Local(scope,d,instruction);
                result=await RunAsync(process,arguments,scope,d,instruction,null,timeout.Token) with {Copied=true};
            }
            return host=="codex"?result with {Usage=before is null?null:result.Usage?.Since(before)}:result;
        }
        return await RemoteAsync(scope,d,instruction,timeout.Token);
    }
    private async Task<NativeDispatchResult> RemoteAsync(NativeDispatchScope scope,NativeDestination d,string instruction,CancellationToken ct)
    {
        if(_place!.Problem is {} problem)return new(false,d.NativeId,problem){Problem=problem};
        var arguments=Arguments(d,null,scope);
        int? port=!scope.Chat&&HasTools?RemoteComputers.NewPort():null;
        var command=new RemoteCommand(host,port is {} p?[..RemoteComputers.ToolArguments(host,p),..arguments]:arguments,_place.Folder)
        {
            // An agent that cannot reach Huddle gets no credential either.
            Environment=port is null?new Dictionary<string,string>():credentials?.For(host,scope.AgentId,LlmHuddle.Cli.Security.AgentLaunchCredentials.Turn,LlmHuddle.Cli.Security.AgentToolSet.Work)??new Dictionary<string,string>(),
            Session=d.NativeId,Worktree=scope.RemoteWorktree
        };
        var start=_remote!.Start(_place.Computer!,command,port);
        var progress=new RemoteComputers.Progress(_place.ComputerName,host,_place.Folder);
        var result=await RunAsync(start.Process,arguments,scope,d,start.Script+instruction,progress,ct);
        if(progress.Problem is {} failed)return new(false,d.NativeId,failed){Problem=failed,SessionLost=progress.SessionLost};
        return host=="codex"?result with {Usage=_remote.TurnUsage(d.NativeId,result.NativeId,result.Usage)}:result;
    }
    private (ProcessStartInfo Process,IReadOnlyList<string> Arguments) Local(NativeDispatchScope scope,NativeDestination d,string instruction)
    {
        if(executable is null)throw new InvalidOperationException("Native executable unavailable.");
        var start=new ProcessStartInfo(executable){WorkingDirectory=d.SessionFolder,UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,RedirectStandardInput=true}.WithUtf8Streams();
        foreach(var arg in prefixArguments??[])start.ArgumentList.Add(arg);
        var arguments=Arguments(d,instruction,scope);
        foreach(var arg in arguments)start.ArgumentList.Add(arg);
        var allowed=new HashSet<string>(["PATH","SystemRoot","WINDIR","COMSPEC","PATHEXT","TEMP","TMP","TMPDIR","HOME","USERPROFILE","APPDATA","LOCALAPPDATA",
            "XDG_CONFIG_HOME","XDG_DATA_HOME","XDG_CACHE_HOME","LANG","LC_ALL","LC_CTYPE","USER","LOGNAME","CODEX_HOME","CLAUDE_CONFIG_DIR","GEMINI_CONFIG_DIR"],StringComparer.OrdinalIgnoreCase);
        foreach(var key in start.Environment.Keys.Where(k=>!allowed.Contains(k)).ToArray())start.Environment.Remove(key);
        foreach(var (key,value) in credentials?.For(host,scope.AgentId,LlmHuddle.Cli.Security.AgentLaunchCredentials.Turn,
            scope.Chat?LlmHuddle.Cli.Security.AgentToolSet.Chat:LlmHuddle.Cli.Security.AgentToolSet.Work)??new Dictionary<string,string>())start.Environment[key]=value;
        return (start,arguments);
    }
    private async Task<NativeDispatchResult> RunAsync(ProcessStartInfo start,IReadOnlyList<string> arguments,NativeDispatchScope scope,NativeDestination d,string input,
        RemoteComputers.Progress? progress,CancellationToken ct)
    {
        using var process=Process.Start(start)??throw new IOException("Native process unavailable.");
        // Written while output is read, so neither side can block the other.
        async Task SendPrompt()
        {
            try{await process.StandardInput.WriteAsync(input.AsMemory(),ct);process.StandardInput.Close();}
            catch(IOException){ /* The process ended early; its exit code decides. */ }
        }
        var steps=new AgentTurnActivity(activity,scope.ProjectId,scope.ShownIn??scope.HuddleId,scope.AgentId,host);
        var sessionOption=arguments.ToList().IndexOf("--session-id");
        var capture=new NativeCliReplyCapture(host,d.NativeId??(sessionOption>=0?arguments[sessionOption+1]:null),allowExpectedIdFallback:d.NativeId is not null);
        void Observe(string line){if(progress?.Observe(line)==true)return;capture.Observe(line);steps.Observe(line);}
        async Task ReadOutput()
        {
            var buffer=new char[4096];var line=new System.Text.StringBuilder();var oversized=false;
            int count;
            while((count=await process.StandardOutput.ReadAsync(buffer,ct))!=0)
                for(var i=0;i<count;i++)
                {
                    if(buffer[i]=='\n'){if(!oversized)Observe(line.ToString());line.Clear();oversized=false;}
                    else if(line.Length<65536&&!oversized)line.Append(buffer[i]);
                    else {oversized=true;line.Clear();}
                }
            if(!oversized&&line.Length>0)Observe(line.ToString());
        }
        // Errors may contain private text, so only the one Huddle can act on is recognized and nothing is kept.
        var inUse=false;
        async Task ReadError()
        {
            const string open="already has an active writer";var buffer=new char[4096];var end="";int count;
            while((count=await process.StandardError.ReadAsync(buffer,ct))!=0)
            {
                var text=end+new string(buffer,0,count);
                inUse|=host=="codex"&&text.Contains(open,StringComparison.Ordinal);
                end=text.Length<open.Length?text:text[^open.Length..];
            }
        }
        try
        {
            await Task.WhenAll(SendPrompt(),ReadOutput(),ReadError(),process.WaitForExitAsync(ct));
            var result=capture.Complete(process.ExitCode);
            if(inUse&&!result.Success)result=result with {InUse=true,Problem="This chat is open in the Codex app. Close it there, then send the message again."};
            steps.End(result.Success,result.Success?"Finished":progress?.Problem??"Ended without an answer");
            // Without a copy, the next turn would write into the owner's original chat.
            return d.NativeId is null&&d.ForkFrom is not null&&d.ForkFrom.Equals(result.NativeId,StringComparison.OrdinalIgnoreCase)
                ?new(false,null,"The tool did not copy the linked chat."){Usage=result.Usage}:result;
        }
        catch{steps.End(false,"Stopped");try{if(!process.HasExited)process.Kill(true);}catch(InvalidOperationException){ }throw;}
    }
    private static string? ReadBoundedLine(StreamReader reader,int limit)
    {if(limit<=0)return null;var b=new System.Text.StringBuilder();while(b.Length<limit){var c=reader.Read();if(c<0)return b.Length==0?null:b.ToString();if(c=='\n')return b.ToString();b.Append((char)c);}return null;}
}
