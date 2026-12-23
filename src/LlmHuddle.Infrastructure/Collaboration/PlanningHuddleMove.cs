namespace LlmHuddle.Infrastructure.Collaboration;

public sealed partial class PlanningHuddleStore
{
    /// <summary>Owner-only operation. Caller verifies ownership of both projects and quiesces native routes first.
    /// History remains immutable; project-scoped routes, grants and policies are never copied.</summary>
    public PlanningHuddle MoveProject(string sourceProjectId,string targetProjectId,string huddleId,int expectedRevision,long expectedEventSequence,string requestId)
    {
        Text(sourceProjectId,256);Text(targetProjectId,256);
        if(sourceProjectId==targetProjectId)throw new ArgumentException("Choose a distinct destination project.");
        return Change("owner.move_project",requestId,new {sourceProjectId,targetProjectId,huddleId,expectedRevision,expectedEventSequence},(db,tx)=>
        {
            RequireVisibleProject(db,tx,targetProjectId);
            var previous=Owner(db,tx,sourceProjectId,huddleId);Revision(previous,expectedRevision);RequireOpen(previous);
            if(previous.LastEventSequence!=expectedEventSequence)throw new InvalidOperationException("The huddle history changed; inspect it before moving.");
            var moved=NewRevision(previous) with {ProjectId=targetProjectId,ParentId=null,State=PlanningHuddleState.ChangesRequested,RequiresFreshApproval=true,
                OwnerFeedback="Project scope changed. Previous approvals are historical; every participant must accept this revision and the owner must manually approve it before work resumes.",
                PlanningExpiresAtUtc=_clock.GetUtcNow().Add(_planningTtl),PlanningBudgetUsd=0,
                ModelProfiles=new System.Collections.ObjectModel.ReadOnlyDictionary<string,string>(new Dictionary<string,string>())};
            Save(db,tx,moved);
            using var index=Command(db,tx,"UPDATE planning_huddles SET project_id=$target WHERE huddle_id=$h",("$target",targetProjectId),("$h",huddleId));index.ExecuteNonQuery();
            return Event(db,tx,moved,PlanningActorKind.Owner,Environment.UserName,"huddle.project_moved",moved.OwnerFeedback,
                Json(new {sourceProjectId,targetProjectId,previousRevision=previous.Revision,previousOwnerFeedback=previous.OwnerFeedback,
                    requiresFreshManualApproval=true,nativeScopesTransferred=false,priorWorkAuthorizationSuperseded=true}));
        });
    }
}
