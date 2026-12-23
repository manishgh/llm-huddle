using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

/// <summary>What one agent has not read yet in a chat thread.</summary>
/// <param name="Target">Last message addressed to the agent. It starts the turn.</param>
/// <param name="Through">Last sequence included in the turn.</param>
/// <param name="Messages">Messages of other people and agents since the agent's last completed turn.</param>
public sealed record ChatTurn(long Target, long Through, IReadOnlyList<PlanningHuddleEvent> Messages);

/// <summary>Chat threads: the owner writes, the addressed agents answer straight away with read-only turns.
/// They have no roles, no approval and no expiry, and they never authorize work.</summary>
public sealed partial class PlanningHuddleStore
{
    public const string ChatKind = "chat";
    public const string DefaultThreadTitle = "General";

    public PlanningHuddle CreateChat(string projectId, string title, IReadOnlyList<string> agentIds, string requestId)
    {
        Text(title, 120);
        var agents = ChatAgents(agentIds);
        return Change("owner.create_chat", requestId, new { projectId, title, agents }, (db, tx) =>
            InsertChat(db, tx, projectId, title.Trim(), agents, isDefault: false));
    }

    /// <summary>Returns the project's "General" thread and creates it when it is missing.</summary>
    public PlanningHuddle EnsureDefaultThread(string projectId, IReadOnlyList<string> agentIds)
    {
        Text(projectId, 256);
        if (FindDefaultThread(projectId) is { } existing) return existing;
        var agents = ChatAgents(agentIds);
        return Transaction((db, tx) => All(db, tx).FirstOrDefault(h => h.ProjectId == projectId && IsOpenDefault(h)) ??
            InsertChat(db, tx, projectId, DefaultThreadTitle, agents, isDefault: true));
    }

    public PlanningHuddle? FindDefaultThread(string projectId) => List(projectId).FirstOrDefault(IsOpenDefault);
    private static bool IsOpenDefault(PlanningHuddle h) => h.IsDefault && h.State == PlanningHuddleState.Open;

    public PlanningHuddle SetChatParticipants(string projectId, string huddleId, IReadOnlyList<string> agentIds, string requestId)
    {
        var agents = ChatAgents(agentIds);
        return Change("owner.chat_participants", requestId, new { projectId, huddleId, agents }, (db, tx) =>
        {
            var huddle = Owner(db, tx, projectId, huddleId);
            if (!huddle.IsChat) throw new InvalidOperationException("Only a chat thread can change its participants.");
            RequireOpen(huddle);
            huddle = huddle with
            {
                Participants = agents.Select(id => huddle.Participants.FirstOrDefault(p => p.AgentId == id) ?? NewParticipant(id)).ToArray(),
                UpdatedAtUtc = _clock.GetUtcNow()
            };
            Save(db, tx, huddle);
            return Event(db, tx, huddle, PlanningActorKind.Owner, Environment.UserName, "chat.participants_changed", null, Json(new { agents }));
        });
    }

    public IReadOnlyList<PlanningHuddle> ListOpenChats() => Transaction<IReadOnlyList<PlanningHuddle>>((db, tx) =>
        All(db, tx).Where(h => h.IsChat && h.State == PlanningHuddleState.Open).OrderBy(h => h.CreatedAtUtc).ToArray());

    /// <summary>Finds the next turn for one agent. <paramref name="claimedThrough"/> is the last message that already started a turn, and
    /// <paramref name="readThrough"/> the last sequence a completed turn contained, so a failed turn's messages are sent again with the next one.</summary>
    public static ChatTurn? NextChatTurn(PlanningHuddleConversation conversation, string agentId, long claimedThrough, long readThrough)
    {
        var target = FindChatTarget(conversation, agentId, claimedThrough);
        if (target is null || ChatTurnHeld(conversation, agentId, claimedThrough)) return null;
        var messages = conversation.Events.Where(e => e.Sequence > readThrough && (!Wrote(e, agentId) || FromPlan(e)) && IsChatMessage(e)).ToArray();
        return new(target.Sequence, conversation.Events[^1].Sequence, messages);
    }

    /// <summary>True when a peer's message waits because <see cref="AutomaticTurnLimit"/> was reached.</summary>
    public static bool ChatTurnHeld(PlanningHuddleConversation conversation, string agentId, long claimedThrough)
    {
        if (FindChatTarget(conversation, agentId, claimedThrough) is not { } target) return false;
        var ownerSpoke = conversation.Events.LastOrDefault(e => e.ActorKind == PlanningActorKind.Owner)?.Sequence ?? 0;
        return target.Sequence > ownerSpoke &&
            conversation.Events.Count(e => Wrote(e, agentId) && e.Kind == "work.native_reply" && !FromPlan(e) && e.Sequence > ownerSpoke) > AutomaticTurnLimit;
    }

    private static PlanningHuddleEvent? FindChatTarget(PlanningHuddleConversation conversation, string agentId, long claimedThrough) =>
        !conversation.Huddle.IsChat || conversation.Huddle.State != PlanningHuddleState.Open ||
        !conversation.Huddle.Participants.Any(p => p.AgentId == agentId) ? null :
        conversation.Events.LastOrDefault(e => e.Sequence > claimedThrough && IsChatMessage(e) && !Wrote(e, agentId) && EventMentionsAgent(e.DataJson, agentId));

    private static bool IsChatMessage(PlanningHuddleEvent e) =>
        e.Kind is "owner.message" or "planning.discussion" or "work.native_reply" or "plan.started" && !string.IsNullOrEmpty(e.Message);
    private static bool Wrote(PlanningHuddleEvent e, string agentId) => e.ActorKind == PlanningActorKind.Agent && e.ActorId == agentId;

    /// <summary>Leaves out messages the owner addressed to other agents, and the answers to them, so that only the chosen agents respond.</summary>
    public static IEnumerable<PlanningHuddleEvent> AddressedTo(PlanningHuddleConversation conversation, string agentId)
    {
        var addressed = true;
        foreach (var e in conversation.Events)
        {
            if (e.Kind is "owner.message" or "planning.discussion")
            {
                var named = HasMentions(e.DataJson);
                var mine = EventMentionsAgent(e.DataJson, agentId);
                if (e.Kind == "owner.message") addressed = !named || mine;
                if (!(e.Kind == "owner.message" ? addressed : named ? mine : addressed)) continue;
            }
            else if (e.ActorKind == PlanningActorKind.Owner) addressed = true;
            yield return e;
        }
    }

    private static bool HasMentions(string? dataJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(dataJson ?? "null");
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("mentions", out var mentions) &&
                mentions.ValueKind == JsonValueKind.Array && mentions.GetArrayLength() > 0;
        }
        catch (JsonException) { return false; }
    }

    private PlanningHuddle InsertChat(SqliteConnection db, SqliteTransaction tx, string projectId, string title, string[] agents, bool isDefault)
    {
        RequireVisibleProject(db, tx, projectId);
        var now = _clock.GetUtcNow();
        var huddle = new PlanningHuddle(NewId(), projectId, title, 1, PlanningHuddleState.Open, agents.Select(NewParticipant).ToArray(),
            null, now, now, now, 0, new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(new Dictionary<string, string>()))
            { Kind = ChatKind, IsDefault = isDefault, Title = title };
        Save(db, tx, huddle);
        return Event(db, tx, huddle, PlanningActorKind.Owner, Environment.UserName, "huddle.created", null, Json(new { kind = ChatKind, title, agents }));
    }

    private static PlanningParticipant NewParticipant(string id) => new(id, null, null, null, 0, 0, null);
    private static string[] ChatAgents(IReadOnlyList<string> agentIds)
    {
        ArgumentNullException.ThrowIfNull(agentIds);
        var agents = agentIds.Select(Agent).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (agents.Length is < 1 or > MaxParticipants || agents.Any(a => a.StartsWith("api-", StringComparison.Ordinal)))
            throw new ArgumentException("Choose between one and eight installed agents.");
        return agents;
    }
}
