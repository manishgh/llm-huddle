using System.Text.Json;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

// A projection of the original durable history, never another grant or message store.
internal static class PlanningWorkThreads
{
    internal sealed record Participant(string AgentId, string? Role, string? Contribution);
    internal sealed record Terms(int Revision, string Goal, string? OwnerFeedback, Participant[] Roles, string? ApprovalSource=null);
    internal sealed record Summary(string ThreadId, int Revision, DateTimeOffset ApprovedAtUtc, int ProgressCount,
        bool Active, string Goal, string ApprovedBy, string? ApprovalSource);
    internal sealed record Thread(string ThreadId, string HuddleId, string ProjectId, int Revision,
        int CurrentRevision, DateTimeOffset ApprovedAtUtc, string Goal, string? OwnerFeedback,
        IReadOnlyList<Participant> Participants, IReadOnlyList<PlanningHuddleEvent> Events,
        PlanningHuddleState State, bool WorkAuthorized, string Status, string? ApprovalSource=null);

    internal static IReadOnlyList<Summary> List(PlanningHuddleConversation conversation) =>
        conversation.Events.Where(e => e.Kind == "work.approved").Select(e => e.Revision).Distinct()
            .Select(revision => Read(conversation, revision)).OfType<Thread>()
            .Select(t => new Summary(t.ThreadId, t.Revision, t.ApprovedAtUtc,
                t.Events.Count(e => e.Kind == "work.progress"), t.WorkAuthorized, t.Goal,
                t.Events.First(e => e.Kind == "work.approved").ActorId, t.ApprovalSource)).ToArray();

    internal static Thread? Read(PlanningHuddleConversation conversation, int revision)
    {
        var approval = conversation.Events.FirstOrDefault(e => e.Kind == "work.approved" && e.Revision == revision);
        if (approval is null) return null;
        // Approvals already persist the exact goal, feedback and roles. Never substitute mutable current terms.
        var terms = JsonSerializer.Deserialize<Terms>(approval.DataJson ?? "null",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (terms is null || terms.Revision != revision || terms.Roles is null)
            throw new InvalidOperationException("The approved revision has no recoverable terms snapshot.");
        var huddle = conversation.Huddle;
        var active = huddle.WorkAuthorized && huddle.Revision == revision;
        var events = conversation.Events.Where(e => e.Revision == revision &&
            (e.Kind is "work.approved" or "work.progress" or "work.native_reply" ||
             (e.Sequence > approval.Sequence && e.Kind is "owner.message" or "work.review" or "work.checkpoint_requested" or "work.checkpoint_resolved" or "blackboard.published")))
            .OrderBy(e => e.Sequence).ToArray();
        return new($"{huddle.HuddleId}:work:{revision}", huddle.HuddleId, huddle.ProjectId, revision,
            huddle.Revision, approval.CreatedAtUtc, terms.Goal, terms.OwnerFeedback, terms.Roles, events,
            huddle.State, active, active ? "active" : huddle.State == PlanningHuddleState.Stopped ? "stopped" :
                huddle.Revision != revision ? "superseded" : "inactive", terms.ApprovalSource);
    }
}
