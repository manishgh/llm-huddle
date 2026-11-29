using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

internal sealed partial class NativeDestinationService
{
    private readonly object _wakeGate=new();
    private DateTimeOffset _nextWake;
    private (string Status,string Detail)? _lastWakeStatus;
    private readonly Dictionary<string,(string Status,string Detail)> _wakeStatus=new();
    private static string WakeKey(PlanningHuddle h,NativeDestination d)=>h.ProjectId+":"+h.HuddleId+":"+h.Revision+":"+d.AgentId+":"+d.NativeId+":"+d.WorkspacePath+":"+d.AllowWorkspaceEdits;
    private NativeDestination DesktopStatus(PlanningHuddle h,NativeDestination d)
    {
        if(planningConnections?.List(h.ProjectId).SingleOrDefault(c=>c.AgentId==d.AgentId&&c.Host=="antigravity") is not {Enabled:true} connection||connection.NativeId!=d.NativeId)return d;
        lock(_wakeGate)return _wakeStatus.TryGetValue(WakeKey(h,d),out var status)?d with {Status=status.Status,Detail=status.Detail,RecoveryRevision=h.Revision}:d;
    }
    private async Task RecoverDesktop(PlanningHuddle plan,NativeDestination choice,CancellationToken ct)
    {
        if(desktopLauncher is null||planningConnections is null||choice is not {Host:"antigravity",Mode:"existing",NativeId:not null}||
            choice.Status is "dispatching" or "uncertain"||choice.DispatchedRevision==plan.Revision||!plan.WorkAuthorized||!plan.AllAccepted||
            !plan.Participants.Any(p=>p.AgentId==choice.AgentId&&p.AcceptedRevision==plan.Revision)||choice.AgentId.StartsWith("api-",StringComparison.Ordinal))return;
        var node=config.ResolvedWorkspaceRoot??Environment.CurrentDirectory;
        if(!(await bus.ListAgentsAsync(ct)).Any(r=>r.AgentId==choice.AgentId&&r.Family==ModelFamily.Gemini&&SameFolder(r.WorkspaceRoot,node)))return;
        var connection=planningConnections.List(plan.ProjectId).SingleOrDefault(c=>c.AgentId==choice.AgentId&&c.Host=="antigravity");
        if(connection is not {Enabled:true,NativeId:not null}||connection.Status=="uncertain"||connection.NativeId!=choice.NativeId||!SameFolder(connection.WorkspacePath,node))return;
        if(destinations.GetProjectWorkingFolder(plan.ProjectId) is not {} folder||!Directory.Exists(folder)||!SameFolder(folder,choice.WorkspacePath))return;
        lock(_wakeGate)
        {
            // Connection, routing, and standing-policy revocations cannot cross the synchronous launch boundary.
            planningConnections.ApplyIfCurrent(connection.ConnectionId,connection.Generation,()=>destinations.WithApprovalRouting(plan,(routing,current)=>
            {
                var saved=routing.SingleOrDefault(d=>d.AgentId==choice.AgentId);
                if(saved is null||!NativeDestinationStore.SameWorkDestination(saved,choice)||saved.Status is "dispatching" or "uncertain"||saved.DispatchedRevision==plan.Revision)return false;
                if(destinations.GetProjectWorkingFolder(plan.ProjectId) is not {} currentFolder||!SameFolder(currentFolder,folder))return false;
                return plans.WithAuthorizedWorkStart(plan.ProjectId,plan.HuddleId,plan.Revision,choice,()=>
                {
                    var key=WakeKey(plan,choice);
                    // A live bridge is the delivery owner's responsibility. Never claim or send its work here.
                    var host=adapters.OfType<AntigravityDestinationHost>().SingleOrDefault();
                    try{host?.ValidateBinding(plan.ProjectId,plan.HuddleId,choice.AgentId,"existing",choice.NativeId,folder);if(host is not null){_wakeStatus.Remove(key);return true;}}
                    catch(InvalidOperationException){ }
                    if(DateTimeOffset.UtcNow<_nextWake)
                    {
                        if(_lastWakeStatus is {} shared)_wakeStatus[key]=shared;
                        return true;
                    }
                    var result=desktopLauncher.EnsureRunning();
                    var status=result.State switch
                    {
                        AntigravityLaunchState.Starting=>("starting-host","Starting Antigravity; waiting for this project's work bridge. No delivery is confirmed."),
                        AntigravityLaunchState.AlreadyRunning=>("waiting-for-bridge","Antigravity is running; waiting for this project's matching Huddle work bridge. No delivery is confirmed."),
                        AntigravityLaunchState.Unavailable=>("blocked-host-install","Antigravity installation is unavailable. Install Antigravity to resume approved work."),
                        _=>("waiting-for-host","Antigravity recovery failed; retrying after a delay. No delivery is confirmed.")
                    };
                    _wakeStatus[key]=status;
                    _lastWakeStatus=status;
                    _nextWake=DateTimeOffset.UtcNow.AddSeconds(result.State==AntigravityLaunchState.Unavailable?60:15);
                    return true;
                },current);
            }));
        }
    }
}
