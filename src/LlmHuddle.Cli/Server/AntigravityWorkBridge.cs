using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

// One authenticated sidecar can wake existing chats without creating a conversation in a different native project.
internal sealed class AntigravityWorkBridge(string agent, ProjectPlanningConnectionStore connections,
    NativeDestinationStore destinations, AntigravityDestinationHost host, PlanningHuddleStore plans)
{
    private int offset;

    internal async Task PollAsync(Func<string,CancellationToken,Task<PlanningHuddleConversation>> read,
        Func<NativeDispatchScope,NativeDestination,string,CancellationToken,Task<NativeDispatchResult>> send,
        CancellationToken ct)
    {
        var routes = new Dictionary<string,(ProjectPlanningConnection Connection,string Folder)>();
        foreach (var binding in connections.ListEnabled(agent,"antigravity"))
        {
            if (binding.NativeId is null || destinations.GetProjectWorkingFolder(binding.ProjectId) is not {} folder ||
                !Directory.Exists(folder)) continue;
            host.LinkedHeartbeat(binding.ProjectId,agent,folder,binding.NativeId);
            routes.Add(binding.ProjectId,(binding,folder));
        }

        var page = destinations.Pending(offset);
        offset = page.Count < 256 || offset > int.MaxValue-256 ? 0 : offset+256;
        foreach (var (project,huddle) in page)
        {
            ct.ThrowIfCancellationRequested();
            if (!routes.TryGetValue(project,out var route)) continue;
            var saved=destinations.List(project,huddle).SingleOrDefault(d=>d.AgentId==agent);
            if(saved is not {Host:"antigravity",Mode:"existing"} || saved.Status=="dispatching") continue;
            var conversation=plans.Get(project,huddle);
            var plan=conversation?.Huddle;
            if(conversation is null || plan is not {WorkAuthorized:true}) continue;
            if(saved.DispatchedRevision==plan.Revision)
            {
                if(saved.Status!="completed" || saved.NativeId is null ||
                   PlanningHuddleStore.LatestTargetedFollowUp(conversation,agent) is not {} followUp ||
                   followUp.TargetSequence<=destinations.LastFollowUpSequence(project,huddle,agent,plan.Revision))
                    continue;
            }
            bool Matches(NativeDestination choice)
            {
                var current = connections.Find(route.Connection.ConnectionId);
                return choice.Mode=="existing" && current is {Enabled:true, NativeId:not null} &&
                    current.Generation==route.Connection.Generation && current.NativeId==choice.NativeId &&
                    NativeDestinationService.SameFolder(choice.WorkspacePath,route.Folder) &&
                    destinations.GetProjectWorkingFolder(project) is {} folder &&
                    NativeDestinationService.SameFolder(folder,route.Folder) && Directory.Exists(folder);
            }
            await host.ProcessOnceAsync(project,huddle,agent,route.Folder,destinations,
                token=>read(huddle,token),send,ct,Matches);
        }
    }
}
