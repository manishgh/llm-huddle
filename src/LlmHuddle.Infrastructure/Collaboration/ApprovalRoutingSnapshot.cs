using System.Text.Json;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed partial class NativeDestinationStore
{
    // Lock order is native routing DB -> planning DB. No async wait or provider turn is held here;
    // callbacks may commit an approval or synchronously START an already authorized host call.
    public T WithApprovalRouting<T>(PlanningHuddle h,Func<IReadOnlyList<NativeDestination>,IReadOnlyList<NativeDestination>,T> action)
    {
        using var db=Open();using var tx=db.BeginTransaction(deferred:false);
        var members=h.Participants.Select(p=>p.AgentId).ToArray();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT value FROM native_destinations WHERE project=$p AND huddle=$h";cmd.Parameters.AddWithValue("$p",h.ProjectId);cmd.Parameters.AddWithValue("$h",h.HuddleId);
        var explicitChoices=new List<NativeDestination>();using(var r=cmd.ExecuteReader())while(r.Read())explicitChoices.Add(JsonSerializer.Deserialize<NativeDestination>(r.GetString(0))!);
        var routing=explicitChoices.Concat(ReadProjectDefaults(db,tx,h.ProjectId,members,h.CreatedAtUtc).Where(d=>!explicitChoices.Any(e=>e.AgentId==d.AgentId))).Where(d=>members.Contains(d.AgentId,StringComparer.Ordinal)).ToArray();
        var current=ReadProjectDefaults(db,tx,h.ProjectId,members,_defaultClock.GetUtcNow());
        var result=action(routing,current);tx.Commit();return result;
    }
    public static bool SameWorkDestination(NativeDestination a,NativeDestination b)=>a.AgentId==b.AgentId&&a.Host==b.Host&&a.Mode==b.Mode&&a.NativeId==b.NativeId&&a.ForkFrom==b.ForkFrom&&a.AllowWorkspaceEdits==b.AllowWorkspaceEdits&&
        a.WorkspacePath.Equals(b.WorkspacePath,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal);
}
