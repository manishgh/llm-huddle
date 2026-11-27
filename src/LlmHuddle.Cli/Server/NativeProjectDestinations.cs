using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

internal sealed partial class NativeDestinationService
{
    internal IReadOnlyList<NativeDestination> ProjectDefaults(string project,string huddle)
    {
        var plan=plans.Get(project,huddle)?.Huddle??throw new KeyNotFoundException();
        return destinations.CurrentProjectDefaults(project,plan.Participants.Select(p=>p.AgentId).ToArray());
    }
    internal void ClearProjectDefault(string project,string huddle,string agent,string requestId)
    {
        var plan=plans.Get(project,huddle)?.Huddle??throw new KeyNotFoundException();
        if(!plan.Participants.Any(p=>p.AgentId==agent))throw new KeyNotFoundException();
        destinations.ClearProjectDefault(project,agent,requestId);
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
