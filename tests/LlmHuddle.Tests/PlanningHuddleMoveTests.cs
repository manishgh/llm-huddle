using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Tests;

public sealed class PlanningHuddleMoveTests
{
    private static string Id()=>Guid.NewGuid().ToString("N");
    [Fact]
    public void MovePreservesHistoryAndSupersedesPermissionUntilFreshExplicitOwnerApproval()
    {
        var root=Directory.CreateTempSubdirectory("huddle-move-").FullName;
        try
        {
            var store=new PlanningHuddleStore(Path.Combine(root,"planning.db"));
            var h=store.Create("onboarding","Influence",["carbon","codex"],Id());
            foreach(var agent in new[]{"carbon","codex"})h=store.ProposeRole(agent,h.HuddleId,h.Revision,"Role","Contribution",Id());
            foreach(var agent in new[]{"carbon","codex"})h=store.Accept(agent,h.HuddleId,h.Revision,Id());
            h=store.Approve("onboarding",h.HuddleId,h.Revision,Id());
            h=store.DiscussApproved("carbon",h.HuddleId,h.Revision,"Progress one",Id());
            h=store.DiscussApproved("codex",h.HuddleId,h.Revision,"Progress two",Id());
            var previous=store.Read("carbon",h.HuddleId);var request=Id();
            Assert.Throws<InvalidOperationException>(()=>store.MoveProject("onboarding","influence",h.HuddleId,h.Revision,h.LastEventSequence-1,request));
            var moved=store.MoveProject("onboarding","influence",h.HuddleId,h.Revision,h.LastEventSequence,request);
            Assert.Equal(h.HuddleId,moved.HuddleId);Assert.Equal(h.Revision+1,moved.Revision);Assert.True(moved.RequiresFreshApproval);
            Assert.False(moved.WorkAuthorized);Assert.Equal(PlanningHuddleState.ChangesRequested,moved.State);Assert.All(moved.Participants,p=>Assert.Null(p.AcceptedRevision));
            Assert.Empty(moved.ModelProfiles);Assert.Equal(0,moved.PlanningBudgetUsd);Assert.Null(store.Get("onboarding",h.HuddleId));
            var history=store.Get("influence",h.HuddleId)!;Assert.Equal(previous.Events,history.Events.Take(previous.Events.Count));
            using(var db=new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder{DataSource=Path.Combine(root,"planning.db"),Pooling=false}.ToString()))
            {db.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT project_id FROM planning_huddles WHERE huddle_id=$h";cmd.Parameters.AddWithValue("$h",h.HuddleId);Assert.Equal("influence",cmd.ExecuteScalar());}
            Assert.Single(history.Events,e=>e.Kind=="huddle.project_moved");Assert.Equal(2,history.Events.Count(e=>e.Kind=="work.progress"));
            var retried=store.MoveProject("onboarding","influence",h.HuddleId,h.Revision,h.LastEventSequence,request);
            Assert.Equal(moved.Revision,retried.Revision);Assert.Equal(moved.LastEventSequence,retried.LastEventSequence);
            Assert.Single(store.Read("carbon",h.HuddleId).Events,e=>e.Kind=="huddle.project_moved");
            Assert.Throws<InvalidOperationException>(()=>store.DiscussApproved("carbon",h.HuddleId,h.Revision,"Stale work",Id()));
            foreach(var agent in new[]{"carbon","codex"})moved=store.Accept(agent,h.HuddleId,moved.Revision,Id());
            Assert.True(moved.RequiresFreshApproval);Assert.False(moved.WorkAuthorized);
            var approved=store.Approve("influence",h.HuddleId,moved.Revision,Id());Assert.True(approved.WorkAuthorized);Assert.False(approved.RequiresFreshApproval);
        }
        finally{Directory.Delete(root,true);}
    }
}
