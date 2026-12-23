using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

/// <summary>Plans made inside a chat thread. Each is a planning huddle of its own with the thread as its parent: the agents agree on it and the owner
/// approves it, by the same rules as any other plan. The thread gets a "plan.started" event and every result, so the conversation goes on in one place.</summary>
public sealed partial class PlanningHuddleStore
{
    private static bool IsNegotiating(PlanningHuddle h) => h.State is PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested;

    private static PlanningHuddle RequirePlanThread(PlanningHuddle thread, string[] agents, PlanningHuddle[] existing)
    {
        if (!thread.IsChat) throw new InvalidOperationException("Make the plan in a chat thread.");
        RequireOpen(thread);
        if (agents.Any(id => thread.Participants.All(p => p.AgentId != id))) throw new ArgumentException("Choose agents of this thread.");
        if (existing.Any(h => h.ParentId == thread.HuddleId && IsNegotiating(h)))
            throw new InvalidOperationException("This thread already has an open plan. Approve it, change it or drop it first.");
        return thread;
    }

    /// <summary>The plans of a chat thread, oldest first.</summary>
    public IReadOnlyList<PlanningHuddleConversation> PlansOf(string projectId, string threadId) => Transaction<IReadOnlyList<PlanningHuddleConversation>>((db, tx) =>
        PlansOf(db, tx, projectId, threadId).Select(h => Conversation(db, tx, Expire(db, tx, h))).ToArray());

    private static IEnumerable<PlanningHuddle> PlansOf(SqliteConnection db, SqliteTransaction tx, string projectId, string threadId) =>
        All(db, tx).Where(h => h.ProjectId == projectId && h.ParentId == threadId).OrderBy(h => h.CreatedAtUtc);

    private static PlanningHuddle[] WithPlans(SqliteConnection db, SqliteTransaction tx, PlanningHuddle thread) =>
        [thread, .. PlansOf(db, tx, thread.ProjectId, thread.HuddleId)];

    /// <summary>The answer of an agent that worked on an approved plan. Nobody is asked to react to it.</summary>
    private void PostResultInThread(SqliteConnection db, SqliteTransaction tx, PlanningHuddle plan, string agentId, string message)
    {
        if (plan.ParentId is null || Find(db, tx, plan.ParentId) is not { State: PlanningHuddleState.Open } thread) return;
        Event(db, tx, thread with { UpdatedAtUtc = _clock.GetUtcNow() }, PlanningActorKind.Agent, agentId, "work.native_reply", message, Json(new { planId = plan.HuddleId }));
    }

    /// <summary>True for an event in a chat thread that belongs to one of its plans.</summary>
    public static bool FromPlan(PlanningHuddleEvent e)
    {
        if (e.DataJson is null || !e.DataJson.Contains("planId", StringComparison.Ordinal)) return false;
        using var data = JsonDocument.Parse(e.DataJson);
        return data.RootElement.ValueKind == JsonValueKind.Object && data.RootElement.TryGetProperty("planId", out _);
    }

    /// <summary>Gives each thread its newest plan and everything in its plans that waits for the owner, so a list needs to look only at threads.</summary>
    private static IEnumerable<StudioThread> WithPlans(IReadOnlyList<StudioThread> all)
    {
        var plans = all.Where(t => t.ParentId is not null).ToLookup(t => t.ParentId);
        return all.Select(t => plans[t.HuddleId].ToArray() is not { Length: > 0 } own ? t : t with
        {
            Plan = own.MaxBy(p => p.UpdatedAtUtc)!.Plan,
            NeedsApproval = own.Any(p => p.NeedsApproval),
            Questions = own.SelectMany(p => p.Questions).ToArray(),
            LastEventSequence = Math.Max(t.LastEventSequence, own.Max(p => p.LastEventSequence)),
            UpdatedAtUtc = own.Select(p => p.UpdatedAtUtc).Append(t.UpdatedAtUtc).Max()
        });
    }
}
