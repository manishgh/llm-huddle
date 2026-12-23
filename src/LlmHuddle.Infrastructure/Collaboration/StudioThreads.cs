using System.Text.Json;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed record StudioThread(string ProjectId, string HuddleId, string Name, int Revision,
    DateTimeOffset UpdatedAtUtc, PlanningHuddleState State, bool NeedsApproval, IReadOnlyList<PlanningHuddleEvent> Questions,
    string? Kind = null, bool IsDefault = false, long LastEventSequence = 0, IReadOnlyList<string>? AgentIds = null, string? ParentId = null, StudioPlan? Plan = null);

/// <summary>The newest plan of a chat thread.</summary>
public sealed record StudioPlan(string HuddleId, PlanningHuddleState State, bool AllAccepted);

public sealed partial class PlanningHuddleStore
{
    // One workspace snapshot, without loading every transcript into the dashboard.
    public IReadOnlyList<StudioThread> StudioThreads(IReadOnlySet<string> ownedProjects) =>
        Transaction<IReadOnlyList<StudioThread>>((db, tx) =>
        {
            var threads = new List<StudioThread>();
            foreach (var original in All(db, tx).Where(h => ownedProjects.Contains(h.ProjectId)))
            {
                var h = Expire(db, tx, original);
                var questions = new Dictionary<string, PlanningHuddleEvent>();
                if (h.WorkAuthorized)
                {
                    using var command = Command(db, tx, """
                        SELECT payload_json FROM planning_huddle_events
                        WHERE huddle_id=$id AND json_extract(payload_json,'$.kind')
                        IN ('work.checkpoint_requested','work.checkpoint_resolved') ORDER BY sequence
                        """, ("$id", h.HuddleId));
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        var e = HuddleJson.Deserialize<PlanningHuddleEvent>(reader.GetString(0));
                        if (e.Revision != h.Revision) continue;
                        if (e.Kind == "work.checkpoint_requested") questions[e.EventId] = e;
                        else
                        {
                            using var data = JsonDocument.Parse(e.DataJson!);
                            questions.Remove(data.RootElement.GetProperty("checkpointEventId").GetString()!);
                        }
                    }
                }
                var title = string.IsNullOrWhiteSpace(h.Title) ? h.Goal.Split('\n')[0] : h.Title;
                threads.Add(new(h.ProjectId, h.HuddleId, title.Length > 120 ? title[..120] + "…" : title,
                    h.Revision, h.UpdatedAtUtc, h.State, h.AllAccepted && h.State is
                        PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested, questions.Values.ToArray(), h.Kind, h.IsDefault, h.LastEventSequence, h.Participants.Select(p => p.AgentId).ToArray(), h.ParentId,
                    h.ParentId is null ? null : new(h.HuddleId, h.State, h.AllAccepted)));
            }
            return WithPlans(threads).OrderByDescending(t => t.UpdatedAtUtc).ToArray();
        });

    public PlanningHuddle ReportStep(string agentId, string huddleId, int approvedRevision, string status,
        string summary, string requestId)
    {
        agentId = Agent(agentId);
        Text(summary, 2000);
        if (status is not ("running" or "blocked" or "done"))
            throw new ArgumentException("Choose running, blocked or done.");
        return Change("agent.step", requestId, new { agentId, huddleId, approvedRevision, status, summary }, (db, tx) =>
        {
            var h = Participant(db, tx, agentId, huddleId);
            Revision(h, approvedRevision);
            if (!h.WorkAuthorized) throw new InvalidOperationException("This revision is not approved.");
            var participant = h.Participants.Single(p => p.AgentId == agentId);
            Budget(participant);
            var now = _clock.GetUtcNow();
            h = Replace(h, participant with { DiscussionCount = participant.DiscussionCount + 1, LastActiveUtc = now })
                with { UpdatedAtUtc = now };
            return Event(db, tx, h, PlanningActorKind.Agent, agentId, "work.progress", summary, Json(new { stepStatus = status }));
        });
    }

    public PlanningHuddle RespondToHandoff(string agentId, string huddleId, int expectedRevision, string eventId,
        string status, string requestId, string? answer = null)
    {
        agentId = Agent(agentId);
        Text(eventId, 256);
        string[] stages = ["received", "acknowledged", "answered"];
        if (!stages.Contains(status)) throw new ArgumentException("Unknown receipt status.");
        if (status == "answered") Text(answer ?? "", 8000);
        else if (answer != null) throw new ArgumentException("Only an answered receipt accepts a message.");
        return Change("agent.handoff", requestId, new { agentId, huddleId, expectedRevision, eventId, status, answer }, (db, tx) =>
        {
            var h = Participant(db, tx, agentId, huddleId);
            RequireOpen(h);
            Revision(h, expectedRevision);
            var events = Conversation(db, tx, h).Events;
            var target = events.SingleOrDefault(e => e.EventId == eventId && e.Revision == expectedRevision);
            if (target is null || target.Kind is not ("work.review" or "work.progress" or "planning.discussion" or
                    "owner.message" or "work.checkpoint_resolved" or "work.native_reply") ||
                (target.ActorKind == PlanningActorKind.Agent && target.ActorId == agentId) ||
                !EventMentionsAgent(target.DataJson, agentId))
                throw new ArgumentException("Choose a message addressed to you in this revision.");
            foreach (var e in events.Where(e => e.ActorId == agentId && e.ActorKind == PlanningActorKind.Agent &&
                         e.Sequence > target.Sequence && e.DataJson != null))
            {
                using var data = JsonDocument.Parse(e.DataJson!);
                var root = data.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("replyToEventId", out var id) &&
                    id.GetString() == eventId && root.TryGetProperty("receipt", out var prior) &&
                    Array.IndexOf(stages, prior.GetString()) >= Array.IndexOf(stages, status))
                    throw new InvalidOperationException("This handoff already reached that stage or later.");
            }
            var now = _clock.GetUtcNow();
            h = h with { UpdatedAtUtc = now };
            if (status == "answered")
            {
                var p = h.Participants.Single(p => p.AgentId == agentId);
                Budget(p);
                h = Replace(h, p with { DiscussionCount = p.DiscussionCount + 1, LastActiveUtc = now });
            }
            // Receipts never trigger another native turn. Explicit new requests use discuss/review.
            return Event(db, tx, h, PlanningActorKind.Agent, agentId, "handoff.receipt", answer,
                Json(new { replyToEventId = eventId, receipt = status, recipient = target.ActorId }));
        });
    }
}
