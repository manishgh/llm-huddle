using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

internal sealed partial class NativeDestinationService
{
    internal IReadOnlyList<NativeChatChoice> ProjectChats(string project,string host,string workspace,ProjectPlanningConnectionStore connections)
    {
        var adapter=adapters.FirstOrDefault(a=>a.Info.Host==host);
        if(adapter is InstalledCliNativeAdapter cli)return cli.ListChats(workspace);
        if(host=="antigravity")
        {
            var linked=connections.List(project).Where(c=>c.Enabled&&c.Host==host&&c.NativeId is not null).ToArray();
            var choices=linked.Where(c=>SameFolder(c.WorkspacePath,workspace))
                .Select(c=>new NativeChatChoice(c.NativeId!,"Dedicated Antigravity planning chat",Provenance:"huddle-project-planning-binding"));
            if(adapter is AntigravityDestinationHost workHost)
                choices=linked.SelectMany(c=>workHost.ListChats(project,"",c.AgentId,workspace)).Concat(choices);
            return choices.DistinctBy(chat=>chat.NativeId,StringComparer.OrdinalIgnoreCase).ToArray();
        }
        return [];
    }
    internal IReadOnlyList<NativeDestination> ProjectDefaults(string project,string huddle)
    {
        var plan=plans.Get(project,huddle)?.Huddle??throw new KeyNotFoundException();
        return destinations.CurrentProjectDefaults(project,plan.Participants.Select(p=>p.AgentId).ToArray());
    }
    internal void ClearProjectDefault(string project,string huddle,string agent,string requestId)
    {
        var plan=plans.Get(project,huddle)?.Huddle??throw new KeyNotFoundException();
        if(!plan.Participants.Any(p=>p.AgentId==agent))throw new KeyNotFoundException();
        destinations.ClearProjectDefault(project,agent,requestId,()=>plans.InvalidateAutomaticApprovalsForProjectDefault(project,agent,null));
    }
    internal PlanningHuddle ApproveWithDefaults(string project,string huddle,int expectedRevision,string requestId)
    {
        var plan=plans.Get(project,huddle)?.Huddle??throw new KeyNotFoundException();
        // Materialization cannot itself grant work. The authoritative approval remains the
        // planning store's fenced transaction; a rejected approval leaves only inert choices.
        if(plan.Revision==expectedRevision&&plan.AllAccepted&&plan.State is PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested)
            destinations.MaterializeProjectDefaults(project,huddle,plan.Participants.Select(p=>p.AgentId).ToArray(),plan.CreatedAtUtc);
        return plans.Approve(project,huddle,expectedRevision,requestId);
    }
}
