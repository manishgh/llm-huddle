using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Cli.Server;

internal sealed class ProjectApprovalPolicyService(PlanningHuddleStore plans,NativeDestinationStore routing,NativeDestinationService native,
    IServiceProvider services,AgentRegistry bus,WorkspaceConfig config)
{
    internal async Task<ProjectApprovalPolicy> SetAsync(string project,int expectedVersion,bool enabled,IReadOnlyList<ProjectApprovalParticipantScope>? participants,
        bool acknowledge,string requestId,CancellationToken ct)
    {
        if(!Guid.TryParse(requestId,out _))throw new ArgumentException("Use a UUID policy request ID.");
        if(enabled)
        {
            if(!acknowledge)throw new ArgumentException("Explicitly acknowledge automatic approval of future agreed huddles in this project.");
            if(participants is null||participants.Count is < PlanningHuddleStore.MinParticipants or > PlanningHuddleStore.MaxParticipants||participants.Select(p=>p.AgentId).Distinct(StringComparer.Ordinal).Count()!=participants.Count)
                throw new ArgumentException("Choose between two and eight registered native participants.");
            var registrations=await bus.ListAgentsAsync(ct);var destinations=native.ProjectWorkDestinations(project);var node=config.ResolvedWorkspaceRoot??Environment.CurrentDirectory;
            foreach(var scope in participants)
            {
                var registration=registrations.FirstOrDefault(r=>r.AgentId==scope.AgentId);
                var family=scope.Host switch{"codex"=>LlmHuddle.Core.Protocol.ModelFamily.CodexGpt,"claude"=>LlmHuddle.Core.Protocol.ModelFamily.Claude,"antigravity" or "agy" or "gemini"=>LlmHuddle.Core.Protocol.ModelFamily.Gemini,_=>LlmHuddle.Core.Protocol.ModelFamily.Unknown};
                if(registration is null||family==LlmHuddle.Core.Protocol.ModelFamily.Unknown||registration.Family!=family||!NativeDestinationService.SameFolder(registration.WorkspaceRoot,node))
                    throw new ArgumentException("Each policy participant must be registered with the selected native family in this node workspace.");
                if(string.IsNullOrWhiteSpace(scope.WorkspacePath)||!Path.IsPathFullyQualified(scope.WorkspacePath)||!Directory.Exists(scope.WorkspacePath)||scope.WorkspacePath.StartsWith("\\\\",StringComparison.Ordinal)||scope.WorkspacePath.StartsWith("//",StringComparison.Ordinal))
                    throw new ArgumentException("Each policy folder must be an existing absolute local directory.");
                if(!destinations.Any(d=>PlanningHuddleStore.WithinApprovalScope(scope,d)))throw new ArgumentException("The policy must match an existing owner-selected reusable work destination for every participant.");
            }
        }
        return plans.SetApprovalPolicy(project,Environment.UserName,expectedVersion,enabled,enabled?participants:null,requestId);
    }
    internal async Task RunOnce(CancellationToken ct)
    {
        var first=plans.EnabledApprovalPolicies();if(first.Count==0)return;
        // Resolve the collaboration store lazily: a node with no opt-in must not open
        // project credentials/state or keep its SQLite pool alive merely for this runner.
        var projects=services.GetRequiredService<ICollaborationService>();
        var owned=(await projects.ListProjectsAsync(Environment.UserName,ct)).Select(p=>p.ProjectId).ToHashSet(StringComparer.Ordinal);
        var registered=await bus.ListAgentsAsync(ct);var node=config.ResolvedWorkspaceRoot??Environment.CurrentDirectory;
        foreach(var policy in EnabledPolicies(first).Where(p=>owned.Contains(p.ProjectId)&&p.OwnerUserId==Environment.UserName))
        {
            ct.ThrowIfCancellationRequested();
            // The switch covers agents on other computers too. Each delivery checks its own agent and folder again.
            if(!policy.WholeProject&&policy.Participants.Any(p=>!Directory.Exists(p.WorkspacePath)||!registered.Any(r=>r.AgentId==p.AgentId&&r.Family==(p.Host switch{"codex"=>LlmHuddle.Core.Protocol.ModelFamily.CodexGpt,"claude"=>LlmHuddle.Core.Protocol.ModelFamily.Claude,"antigravity" or "agy" or "gemini"=>LlmHuddle.Core.Protocol.ModelFamily.Gemini,_=>LlmHuddle.Core.Protocol.ModelFamily.Unknown})&&NativeDestinationService.SameFolder(r.WorkspaceRoot,node))))continue;
            foreach(var h in plans.List(policy.ProjectId).Where(h=>h.AllAccepted&&!h.RequireManualApproval&&!h.RequiresFreshApproval&&h.State is PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested))
            {
                ct.ThrowIfCancellationRequested();
                if(h.CreatedAtUtc<=policy.EffectiveFromUtc)continue;
                routing.MaterializeProjectDefaults(h.ProjectId,h.HuddleId,h.Participants.Select(p=>p.AgentId).ToArray(),h.CreatedAtUtc);
                routing.WithApprovalRouting(h,(selected,current)=>plans.ApproveUnderPolicy(h.ProjectId,h.HuddleId,h.Revision,policy.PolicyId,policy.Version,selected,current));
            }
        }
    }
    private IEnumerable<ProjectApprovalPolicy> EnabledPolicies(IReadOnlyList<ProjectApprovalPolicy> first)
    {
        var page=first;
        while(page.Count>0){foreach(var policy in page)yield return policy;page=plans.EnabledApprovalPolicies(page[^1].ProjectId);}
    }
}
internal sealed class ProjectApprovalPolicyRunner(ProjectApprovalPolicyService service):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            try{await service.RunOnce(ct);}catch(Exception)when(!ct.IsCancellationRequested){ /* Metadata only; no automated substitute approval on failure. */ }
            await Task.Delay(TimeSpan.FromSeconds(2),ct);
        }
    }
}
