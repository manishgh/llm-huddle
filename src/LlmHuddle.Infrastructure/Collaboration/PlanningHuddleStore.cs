using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using LlmHuddle.Infrastructure;

namespace LlmHuddle.Infrastructure.Collaboration;

public enum PlanningHuddleState { Planning, ChangesRequested, Approved, Stopped, Expired, Open }
public enum PlanningActorKind { Owner, Agent, System }
public sealed record PlanningParticipant(string AgentId, string? Role, string? Contribution, int? AcceptedRevision,
    int DiscussionCount, int ProposalCount, DateTimeOffset? LastActiveUtc)
{
    public int RemainingContributions => Math.Max(0, PlanningHuddleStore.AgentContributionLimit - DiscussionCount - ProposalCount);
}
public sealed record PlanningHuddle(string HuddleId, string ProjectId, string Goal, int Revision, PlanningHuddleState State,
    IReadOnlyList<PlanningParticipant> Participants, string? OwnerFeedback, DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc, DateTimeOffset PlanningExpiresAtUtc, decimal PlanningBudgetUsd,
    IReadOnlyDictionary<string, string> ModelProfiles, long LastEventSequence = 0)
{
    private readonly string _workspaceMode = "auto";
    public bool AllRolesProposed => Participants.All(p => p.Role is not null && p.Contribution is not null);
    public bool AllAccepted => AllRolesProposed && Participants.All(p => p.AcceptedRevision == Revision);
    public bool WorkAuthorized => State == PlanningHuddleState.Approved;
    public bool RequiresFreshApproval { get; init; }
    public string? Title { get; init; }
    public bool RequireManualApproval { get; init; }
    public string? LeaderAgentId { get; init; }
    /// <summary>"chat" for a chat thread. Work threads, including all earlier ones, have no kind.</summary>
    public string? Kind { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool IsChat => Kind == PlanningHuddleStore.ChatKind;
    /// <summary>The project's "General" thread.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsDefault { get; init; }
    /// <summary>The chat thread this plan was made in. The page shows the plan there, not as a thread of its own.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ParentId { get; init; }
    public string WorkspaceMode
    {
        get => _workspaceMode;
        init => _workspaceMode = string.IsNullOrWhiteSpace(value) ? "auto" : value;
    }
    public IReadOnlyDictionary<string, string[]>? PathLeases { get; init; }
}
public sealed record PlanningHuddleEvent(long Sequence, string EventId, string HuddleId, int Revision,
    PlanningActorKind ActorKind, string ActorId, string Kind, string? Message, string? DataJson, DateTimeOffset CreatedAtUtc);
/// <summary>One participant's part in a plan that the leader drafts.</summary>
public sealed record PlannedRole(string AgentId, string Role, string Contribution);
public sealed record PlanningHuddleConversation(PlanningHuddle Huddle, IReadOnlyList<PlanningHuddleEvent> Events);

/// <summary>Goal-first planning among 2–8 authenticated agent identities. The host verifies participant IDs
/// before owner creation and binds every agentId argument to its authenticated credential; labels are not identity.
/// Owner operations require human authentication at the host boundary. No invitations launch work or copy native history.
/// Every plan edit, acceptance, approval and transcript append is serialized in a SQLite immediate transaction.</summary>
public sealed partial class PlanningHuddleStore
{
    public const int MinParticipants = 2;
    public const int MaxParticipants = 8;
    public const int AgentContributionLimit = 20;
    public const int ActiveHuddleLimit = 128;
    private readonly string _connectionString;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _planningTtl;
    private readonly PlanningInboxSignal _signal;
    [ThreadStatic] private static bool _mutatedInTx;
    internal string DatabasePath => new SqliteConnectionStringBuilder(_connectionString).DataSource;
    public PlanningInboxSignal Signal => _signal;

    public PlanningHuddleStore(string dbPath, TimeProvider? clock = null, TimeSpan? planningTtl = null, PlanningInboxSignal? signal = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        _clock = clock ?? TimeProvider.System; _planningTtl = planningTtl ?? TimeSpan.FromHours(24);
        _signal = signal ?? PlanningInboxSignal.Shared;
        if (_planningTtl <= TimeSpan.Zero || _planningTtl > TimeSpan.FromDays(7)) throw new ArgumentException("Planning TTL must be positive and at most seven days.");
        var path = Path.GetFullPath(dbPath); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 5 }.ToString();
        Retry(() =>
        {
            using var db = Open(); using var command = db.CreateCommand(); command.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS planning_huddles(huddle_id TEXT PRIMARY KEY,project_id TEXT NOT NULL,payload_json TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS planning_project_huddles ON planning_huddles(project_id);
                CREATE TABLE IF NOT EXISTS planning_huddle_events(sequence INTEGER PRIMARY KEY AUTOINCREMENT,huddle_id TEXT NOT NULL,payload_json TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS planning_huddle_event_order ON planning_huddle_events(huddle_id,sequence);
                CREATE TABLE IF NOT EXISTS planning_huddle_requests(request_id TEXT PRIMARY KEY,fingerprint TEXT NOT NULL,huddle_id TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS workspace_trash(project TEXT NOT NULL,thread TEXT NOT NULL,title TEXT NOT NULL,owner TEXT NOT NULL,
                    deleted TEXT NOT NULL,active INTEGER NOT NULL,PRIMARY KEY(project,thread));
                CREATE TABLE IF NOT EXISTS planning_blackboard(
                    huddle_id TEXT NOT NULL,
                    entry_key TEXT NOT NULL,
                    version INTEGER NOT NULL,
                    author_id TEXT NOT NULL,
                    title TEXT NOT NULL,
                    content_type TEXT NOT NULL,
                    content TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL,
                    PRIMARY KEY(huddle_id, entry_key)
                );
                CREATE VIEW IF NOT EXISTS visible_huddles AS SELECT h.* FROM planning_huddles h WHERE NOT EXISTS
                    (SELECT 1 FROM workspace_trash t WHERE t.project=h.project_id AND t.thread IN ('',h.huddle_id) AND t.active=1);
                """;
            command.ExecuteNonQuery(); return true;
        });
    }

    public PlanningHuddle Create(string projectId, string goal, IReadOnlyList<string> verifiedAgentIds, string requestId,
        decimal planningBudgetUsd = 0, IReadOnlyDictionary<string, string>? modelProfiles = null, string? initiatingAgentId = null,
        bool requireManualApproval = false, string? leaderAgentId = null, string? workspaceMode = null,
        IReadOnlyDictionary<string, string[]>? pathLeases = null, string? parentId = null)
    {
        Text(projectId, 256); Text(goal, 20000); ArgumentNullException.ThrowIfNull(verifiedAgentIds);
        var agents = verifiedAgentIds.Select(Agent).Order(StringComparer.Ordinal).ToArray();
        if(initiatingAgentId is not null)
        {
            initiatingAgentId=Agent(initiatingAgentId);
            if(!agents.Contains(initiatingAgentId,StringComparer.Ordinal) || planningBudgetUsd!=0 || modelProfiles?.Count>0)
                throw new ArgumentException("Agent invitations require the initiator and native participants with no API budget.");
        }
        if (agents.Length < (parentId is null ? MinParticipants : 1) || agents.Length > MaxParticipants || agents.Distinct(StringComparer.Ordinal).Count() != agents.Length)
            throw new ArgumentException("Select between two and eight distinct verified agent identities.");
        if (planningBudgetUsd < 0) throw new ArgumentException("Planning budget must be nonnegative.");
        var profiles = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in modelProfiles ?? new Dictionary<string, string>())
        {
            var agent = Agent(entry.Key); Text(entry.Value, 256);
            if (!agents.Contains(agent, StringComparer.Ordinal)) throw new ArgumentException("Model profiles may only target invited agent IDs.");
            if (!profiles.TryAdd(agent, entry.Value)) throw new ArgumentException("Model profile policy contains a duplicate agent identity.");
        }
        string? explicitLeader = null;
        if (!string.IsNullOrWhiteSpace(leaderAgentId))
        {
            explicitLeader = Agent(leaderAgentId);
            if (!agents.Contains(explicitLeader, StringComparer.Ordinal))
                throw new ArgumentException("Leader must be one of the selected participants.");
            if (explicitLeader.StartsWith("api-", StringComparison.Ordinal) && agents.Any(a => !a.StartsWith("api-", StringComparison.Ordinal)))
                throw new ArgumentException("Choose a native participant as leader when native agents are present.");
        }
        var electedLeader = explicitLeader ?? ElectDefaultLeader(agents, profiles);
        var normalizedMode = NormalizeWorkspaceMode(workspaceMode);
        var normalizedLeases = NormalizePathLeases(pathLeases, agents);

        object fingerprint=initiatingAgentId is null ? new { projectId, goal, agents, planningBudgetUsd, profiles } :
            new { projectId, goal, agents, planningBudgetUsd, profiles, initiatingAgentId };
        // Keep the original fingerprint for retries of requests made before manual-only or unified huddle options.
        if (requireManualApproval) fingerprint = new { creation = fingerprint, requireManualApproval };
        if (explicitLeader is not null || normalizedMode != "auto" || normalizedLeases is not null)
            fingerprint = new { creation = fingerprint, leaderAgentId = explicitLeader, workspaceMode = normalizedMode, pathLeases = normalizedLeases };
        if (parentId is not null) fingerprint = new { creation = fingerprint, parentId };
        return Change(initiatingAgentId is null?"owner.create":"agent.create", requestId, fingerprint, (db, tx) =>
        {
            RequireVisibleProject(db, tx, projectId);
            var existing = All(db, tx).Select(h => Expire(db, tx, h)).ToArray();
            var parent = parentId is null ? null : RequirePlanThread(Owner(db, tx, projectId, parentId), agents, existing);
            // A thread collects many finished plans, so only the open ones count.
            if (existing.Count(h => IsNegotiating(h) || h.State == PlanningHuddleState.Approved && h.ParentId is null) >= ActiveHuddleLimit)
                throw new InvalidOperationException("Active planning huddle limit reached; stop an existing group first.");
            var now = _clock.GetUtcNow();
            var huddle = new PlanningHuddle(NewId(), projectId, goal, 1, PlanningHuddleState.Planning,
                agents.Select(id => new PlanningParticipant(id, null, null, null, 0, 0, null)).ToArray(), null, now, now, now.Add(_planningTtl),
                planningBudgetUsd, new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(profiles))
                {
                    RequireManualApproval = requireManualApproval,
                    LeaderAgentId = electedLeader,
                    WorkspaceMode = normalizedMode,
                    PathLeases = normalizedLeases,
                    ParentId = parentId
                };
            Save(db, tx, huddle); huddle = Event(db, tx, huddle, initiatingAgentId is null?PlanningActorKind.Owner:PlanningActorKind.Agent,
                initiatingAgentId??Environment.UserName, "huddle.created", null, PlanData(huddle));
            if (parent is not null) Event(db, tx, parent with { UpdatedAtUtc = now }, initiatingAgentId is null ? PlanningActorKind.Owner : PlanningActorKind.Agent,
                initiatingAgentId ?? Environment.UserName, "plan.started", goal, Json(new { planId = huddle.HuddleId }));
            return huddle;
        });
    }

    public PlanningHuddleConversation? Get(string projectId, string huddleId)
    {
        Text(projectId, 256); Text(huddleId, 256);
        return Transaction((db, tx) =>
        {
            var huddle = Find(db, tx, huddleId);
            return huddle is null || huddle.ProjectId != projectId ? null : Conversation(db, tx, Expire(db, tx, huddle));
        });
    }
    public IReadOnlyList<PlanningHuddle> List(string projectId)
    {
        Text(projectId, 256);
        return Transaction<IReadOnlyList<PlanningHuddle>>((db, tx) => All(db, tx).Where(h => h.ProjectId == projectId)
            .Select(h => Expire(db, tx, h)).OrderBy(h => h.CreatedAtUtc).ThenBy(h => h.HuddleId, StringComparer.Ordinal).ToArray());
    }
    public IReadOnlyList<PlanningHuddle> Inbox(string agentId)
    {
        agentId = Agent(agentId);
        return Transaction<IReadOnlyList<PlanningHuddle>>((db, tx) => All(db, tx)
            .Where(h => h.Participants.Any(p => p.AgentId == agentId)).Select(h => Expire(db, tx, h))
            .Where(h => h.State != PlanningHuddleState.Stopped).OrderBy(h => h.CreatedAtUtc).ThenBy(h => h.HuddleId, StringComparer.Ordinal).ToArray());
    }
    public IReadOnlyList<PlanningHuddle> ListAutomaticPlanning() => Transaction<IReadOnlyList<PlanningHuddle>>((db, tx) => All(db, tx)
        .Where(h => h.State is PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested)
        .Where(h => _clock.GetUtcNow() < h.PlanningExpiresAtUtc && h.ModelProfiles.Count > 0)
        .OrderBy(h => h.CreatedAtUtc).ThenBy(h => h.HuddleId, StringComparer.Ordinal).Take(ActiveHuddleLimit).ToArray());
    public PlanningHuddleConversation Read(string agentId, string huddleId)
    {
        agentId = Agent(agentId); Text(huddleId, 256);
        return Transaction((db, tx) => Conversation(db, tx, Participant(db, tx, agentId, huddleId)));
    }

    /// <summary>Starts a planner call only while <paramref name="expected"/> is still the open revision.
    /// The check commits before the call starts: the busy-retry helper must never repeat a (possibly paid) model call.
    /// A reply that arrives after the plan changed is rejected when it is saved, because every write names its revision.</summary>
    public Task<T> StartPlanningCall<T>(PlanningHuddle expected, Func<Task<T>> start)
    {
        Transaction((db, tx) =>
        {
            var current = Owner(db, tx, expected.ProjectId, expected.HuddleId);
            RequirePlanning(current);
            Revision(current, expected.Revision);
            return true;
        });
        return start();
    }

    public PlanningHuddle Discuss(string agentId, string huddleId, string message, string requestId, IReadOnlyList<string>? mentions = null) =>
        DiscussCore(agentId, huddleId, message, requestId, null, null, mentions);

    public PlanningHuddle DiscussPlanning(string agentId, string huddleId, int expectedRevision, string message, string requestId, IReadOnlyList<string>? mentions = null) =>
        DiscussCore(agentId, huddleId, message, requestId, expectedRevision, null, mentions);

    public PlanningHuddle DiscussApproved(string agentId, string huddleId, int approvedRevision, string message, string requestId, IReadOnlyList<string>? mentions = null) =>
        DiscussCore(agentId, huddleId, message, requestId, null, approvedRevision, mentions);

    private PlanningHuddle DiscussCore(string agentId, string huddleId, string message, string requestId, int? planningRevision, int? approvedRevision = null,
        IReadOnlyList<string>? mentions = null)
    {
        agentId = Agent(agentId); Text(message, 8000);
        var normalizedMentions = NormalizeRawMentions(mentions);
        object fingerprint = approvedRevision is null
            ? new { agentId, huddleId, message, planningRevision }
            : new { agentId, huddleId, message, approvedRevision };
        if (normalizedMentions is not null)
            fingerprint = new { discussion = fingerprint, mentions = normalizedMentions };
        return Change(approvedRevision is not null?"agent.discuss_approved":planningRevision is null ? "agent.discuss" : "agent.discuss_planning", requestId, fingerprint, (db, tx) =>
        {
            var huddle = Participant(db, tx, agentId, huddleId); RequireOpen(huddle);
            if (planningRevision is { } expected) { RequirePlanning(huddle); Revision(huddle, expected); }
            if(approvedRevision is {} approved)
            {Revision(huddle,approved);if(!huddle.WorkAuthorized)throw new InvalidOperationException("This exact revision is no longer approved.");}
            var participant = huddle.Participants.Single(p => p.AgentId == agentId); if (!huddle.IsChat) Budget(participant);
            participant = participant with { DiscussionCount = participant.DiscussionCount + 1, LastActiveUtc = _clock.GetUtcNow() };
            huddle = Replace(huddle, participant) with { UpdatedAtUtc = _clock.GetUtcNow() };
            Save(db, tx, huddle);
            var parsedMentions = ExtractMentions(huddle, message, normalizedMentions);
            var dataJson = parsedMentions.Length > 0 ? Json(new { mentions = parsedMentions }) : null;
            huddle = Event(db, tx, huddle, PlanningActorKind.Agent, agentId,
                huddle.State == PlanningHuddleState.Approved ? "work.progress" : "planning.discussion", message, dataJson);
            return huddle;
        });
    }

    public PlanningHuddle SuggestRole(string agentId,string huddleId,int expectedRevision,string peerAgentId,string role,string contribution,string requestId)
    {
        agentId=Agent(agentId); peerAgentId=Agent(peerAgentId); Text(role,256); Text(contribution,8000);
        return Change("agent.suggest_role",requestId,new {agentId,huddleId,expectedRevision,peerAgentId,role,contribution},(db,tx)=>
        {
            var huddle=Participant(db,tx,agentId,huddleId); RequirePlanning(huddle); Revision(huddle,expectedRevision);
            if(agentId==peerAgentId || !huddle.Participants.Any(p=>p.AgentId==peerAgentId))
                throw new ArgumentException("Choose a different selected participant.");
            var participant=huddle.Participants.Single(p=>p.AgentId==agentId); Budget(participant);
            huddle=Replace(huddle,participant with {DiscussionCount=participant.DiscussionCount+1,LastActiveUtc=_clock.GetUtcNow()})
                with {UpdatedAtUtc=_clock.GetUtcNow()};
            Save(db,tx,huddle);
            return Event(db,tx,huddle,PlanningActorKind.Agent,agentId,"plan.role_suggested",null,Json(new {peerAgentId,role,contribution}));
        });
    }

    public PlanningHuddle ProposeRole(string agentId, string huddleId, int expectedRevision, string role, string contribution, string requestId)
    {
        agentId = Agent(agentId); Text(role, 256); Text(contribution, 8000);
        return Change("agent.propose_role", requestId, new { agentId, huddleId, expectedRevision, role, contribution }, (db, tx) =>
        {
            var huddle = Participant(db, tx, agentId, huddleId); RequirePlanning(huddle); Revision(huddle, expectedRevision);
            var current = huddle.Participants.Single(p => p.AgentId == agentId); Budget(current);
            huddle = NewRevision(huddle);
            current = current with { Role = role, Contribution = contribution, AcceptedRevision = huddle.Revision,
                ProposalCount = current.ProposalCount + 1, LastActiveUtc = _clock.GetUtcNow() };
            huddle = Replace(huddle, current); Save(db, tx, huddle);
            huddle = Event(db, tx, huddle, PlanningActorKind.Agent, agentId, "plan.role_proposed", null, PlanData(huddle));
            return huddle;
        });
    }
    /// <summary>Lets the leader propose a role for everyone in one revision instead of one revision per participant.
    /// A role that its participant already proposed is kept, and everyone but the leader still has to accept.</summary>
    public PlanningHuddle DraftPlan(string agentId, string huddleId, int expectedRevision, IReadOnlyList<PlannedRole> roles, string requestId)
    {
        agentId = Agent(agentId);
        if (roles is not { Count: >= 1 and <= MaxParticipants }) throw new ArgumentException("Give one role per participant.");
        roles = roles.Select(r => r with { AgentId = Agent(r.AgentId) }).ToArray();
        foreach (var r in roles) { Text(r.Role, 256); Text(r.Contribution, 8000); }
        if (roles.Select(r => r.AgentId).Distinct(StringComparer.Ordinal).Count() != roles.Count) throw new ArgumentException("Give one role per participant.");
        return Change("agent.draft_plan", requestId, new { agentId, huddleId, expectedRevision, roles }, (db, tx) =>
        {
            var huddle = Participant(db, tx, agentId, huddleId); RequirePlanning(huddle); Revision(huddle, expectedRevision);
            if (huddle.LeaderAgentId != agentId) throw new InvalidOperationException("Only the leader can draft the whole plan.");
            Budget(huddle.Participants.Single(p => p.AgentId == agentId));
            if (roles.Any(r => huddle.Participants.All(p => p.AgentId != r.AgentId))) throw new ArgumentException("Choose only selected participants.");
            if (huddle.Participants.Any(p => (p.AgentId == agentId || p.Role is null) && roles.All(r => r.AgentId != p.AgentId)))
                throw new ArgumentException("Include your own role and one for each participant without a role.");
            huddle = NewRevision(huddle);
            huddle = huddle with
            {
                Participants = huddle.Participants.Select(p =>
                {
                    if (p.AgentId != agentId && p.Role is not null) return p;
                    var planned = roles.Single(r => r.AgentId == p.AgentId);
                    p = p with { Role = planned.Role, Contribution = planned.Contribution };
                    return p.AgentId == agentId ? p with { AcceptedRevision = huddle.Revision, ProposalCount = p.ProposalCount + 1, LastActiveUtc = _clock.GetUtcNow() } : p;
                }).ToArray()
            };
            Save(db, tx, huddle);
            return Event(db, tx, huddle, PlanningActorKind.Agent, agentId, "plan.role_proposed", "Drafted the plan for everyone.", PlanData(huddle));
        });
    }
    public PlanningHuddle Accept(string agentId, string huddleId, int expectedRevision, string requestId)
    {
        agentId = Agent(agentId);
        return Change("agent.accept", requestId, new { agentId, huddleId, expectedRevision }, (db, tx) =>
        {
            var huddle = Participant(db, tx, agentId, huddleId); RequirePlanning(huddle); Revision(huddle, expectedRevision);
            if (!huddle.AllRolesProposed) throw new InvalidOperationException("Every participant must propose their own role before accepting the combined plan.");
            var participant = huddle.Participants.Single(p => p.AgentId == agentId);
            if (participant.AcceptedRevision == huddle.Revision) return huddle;
            participant = participant with { AcceptedRevision = huddle.Revision, LastActiveUtc = _clock.GetUtcNow() };
            huddle = Replace(huddle, participant) with { UpdatedAtUtc = _clock.GetUtcNow() };
            Save(db, tx, huddle); huddle = Event(db, tx, huddle, PlanningActorKind.Agent, agentId, "plan.accepted", null, null); return huddle;
        });
    }

    public PlanningHuddle Approve(string projectId, string huddleId, int expectedRevision, string requestId) =>
        Change("owner.approve", requestId, new { projectId, huddleId, expectedRevision }, (db, tx) =>
        {
            var huddle = Owner(db, tx, projectId, huddleId); Revision(huddle, expectedRevision);
            if (huddle.State == PlanningHuddleState.Approved) return huddle;
            RequirePlanning(huddle);
            if (!huddle.AllAccepted) throw new InvalidOperationException("All invited agents must accept this exact combined plan before owner approval.");
            huddle = huddle with { State = PlanningHuddleState.Approved, RequiresFreshApproval=false, UpdatedAtUtc = _clock.GetUtcNow() };
            Save(db, tx, huddle); huddle = Event(db, tx, huddle, PlanningActorKind.Owner, Environment.UserName, "work.approved", null, PlanData(huddle)); return huddle;
        });

    public PlanningHuddle RequestChanges(string projectId, string huddleId, int expectedRevision, string feedback, string requestId)
    {
        Text(feedback, 8000);
        return Change("owner.request_changes", requestId, new { projectId, huddleId, expectedRevision, feedback }, (db, tx) =>
        {
            var huddle = Owner(db, tx, projectId, huddleId); RequireOpen(huddle); Revision(huddle, expectedRevision);
            if (huddle.IsChat) throw new InvalidOperationException("A chat thread has no plan to change.");
            huddle = NewRevision(huddle) with { State = PlanningHuddleState.ChangesRequested, OwnerFeedback = feedback,
                PlanningExpiresAtUtc = _clock.GetUtcNow().Add(_planningTtl) };
            Save(db, tx, huddle); huddle = Event(db, tx, huddle, PlanningActorKind.Owner, Environment.UserName, "plan.changes_requested", feedback, PlanData(huddle)); return huddle;
        });
    }

    public PlanningHuddle UpdateGoal(string projectId, string huddleId, int expectedRevision, string goal, string requestId)
    {
        Text(goal, 20000);
        return Change("owner.update_goal", requestId, new { projectId, huddleId, expectedRevision, goal }, (db, tx) =>
        {
            var huddle = Owner(db, tx, projectId, huddleId); RequirePlanning(huddle); Revision(huddle, expectedRevision);
            huddle = NewRevision(huddle) with { Goal = goal, Title = null };
            Save(db, tx, huddle); huddle = Event(db, tx, huddle, PlanningActorKind.Owner, Environment.UserName, "plan.goal_updated", null, PlanData(huddle)); return huddle;
        });
    }

    public PlanningHuddle SetTitle(string projectId, string huddleId, int expectedRevision, string title)
    {
        Text(title, 120);
        return Transaction((db, tx) =>
        {
            var huddle = Owner(db, tx, projectId, huddleId);
            Revision(huddle, expectedRevision);
            var renamed = huddle with { Title = title.Trim() };
            Save(db, tx, renamed);
            return renamed;
        });
    }

    public PlanningHuddle Stop(string projectId, string huddleId, int expectedRevision, string requestId, string? reason = null) =>
        Change("owner.stop", requestId, new { projectId, huddleId, expectedRevision, reason }, (db, tx) =>
        {
            if (reason is not null) Text(reason, 8000);
            var huddle = Owner(db, tx, projectId, huddleId); Revision(huddle, expectedRevision);
            if (huddle.State == PlanningHuddleState.Stopped) return huddle;
            huddle = huddle with { State = PlanningHuddleState.Stopped, UpdatedAtUtc = _clock.GetUtcNow() };
            Save(db, tx, huddle); huddle = Event(db, tx, huddle, PlanningActorKind.Owner, Environment.UserName, "huddle.stopped", reason, null); return huddle;
        });

    /// <summary>The plan waits for the owner, even when the project approves plans automatically. Work that already started goes on.</summary>
    public PlanningHuddle HoldForOwner(string projectId, string huddleId, string requestId) =>
        Change("plan.hold", requestId, new { projectId, huddleId }, (db, tx) =>
        {
            var huddle = Owner(db, tx, projectId, huddleId);
            if (huddle.RequireManualApproval || huddle.State is not (PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested)) return huddle;
            huddle = huddle with { RequireManualApproval = true, UpdatedAtUtc = _clock.GetUtcNow() };
            Save(db, tx, huddle); return huddle;
        });

    private PlanningHuddle NewRevision(PlanningHuddle huddle) => huddle with { Revision = checked(huddle.Revision + 1),
        Participants = huddle.Participants.Select(p => p with { AcceptedRevision = null }).ToArray(), UpdatedAtUtc = _clock.GetUtcNow() };
    private static PlanningHuddle Replace(PlanningHuddle huddle, PlanningParticipant participant) => huddle with
        { Participants = huddle.Participants.Select(p => p.AgentId == participant.AgentId ? participant : p).ToArray() };
    private PlanningHuddle Expire(SqliteConnection db, SqliteTransaction tx, PlanningHuddle huddle)
    {
        if (huddle.State is not (PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested) || _clock.GetUtcNow() < huddle.PlanningExpiresAtUtc) return huddle;
        huddle = huddle with { State = PlanningHuddleState.Expired, UpdatedAtUtc = _clock.GetUtcNow() };
        Save(db, tx, huddle); return Event(db, tx, huddle, PlanningActorKind.System, "planning-timeout", "planning.expired", null, null);
    }
    private PlanningHuddle Participant(SqliteConnection db, SqliteTransaction tx, string agentId, string huddleId)
    {
        var huddle = Find(db, tx, huddleId);
        if (huddle is null || !huddle.Participants.Any(p => p.AgentId == agentId)) throw new UnauthorizedAccessException("This agent is not invited to this planning huddle.");
        return Expire(db, tx, huddle);
    }
    private PlanningHuddle Owner(SqliteConnection db, SqliteTransaction tx, string projectId, string huddleId)
    {
        Text(projectId, 256); Text(huddleId, 256);
        var huddle = Find(db, tx, huddleId);
        return huddle is not null && huddle.ProjectId == projectId ? Expire(db, tx, huddle) : throw new KeyNotFoundException("Planning huddle not found in this project.");
    }
    private static void Revision(PlanningHuddle huddle, int expected)
    { if (huddle.Revision != expected) throw new InvalidOperationException("Combined plan changed; read and acknowledge the latest revision."); }
    private static void RequirePlanning(PlanningHuddle huddle)
    { if (huddle.State is not (PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested)) throw new InvalidOperationException("This huddle is not open for planning."); }
    private static void RequireOpen(PlanningHuddle huddle)
    { if (huddle.State is PlanningHuddleState.Stopped or PlanningHuddleState.Expired) throw new InvalidOperationException("This huddle is closed."); }
    private static void Budget(PlanningParticipant participant)
    { if (participant.RemainingContributions == 0) throw new InvalidOperationException("Participant discussion/proposal limit reached; ask the owner to start a new bounded huddle."); }

    private PlanningHuddle Change(string operation, string requestId, object terms, Func<SqliteConnection, SqliteTransaction, PlanningHuddle> action,
        bool includeTrashed = false)
    {
        Text(requestId, 256); var fingerprint = Hash(Json(new { operation, terms }));
        return Transaction((db, tx) =>
        {
            using var lookup = Command(db, tx, "SELECT fingerprint,huddle_id FROM planning_huddle_requests WHERE request_id=$id;", ("$id", requestId));
            string? previous = null;
            using (var reader = lookup.ExecuteReader())
                if (reader.Read())
                {
                    if (reader.GetString(0) != fingerprint) throw new InvalidOperationException("Request ID already used with different planning command terms.");
                    previous = reader.GetString(1);
                }
            if (previous is not null)
                return Expire(db, tx, Find(db, tx, previous, includeTrashed) ?? throw new KeyNotFoundException("Planning huddle no longer exists."));
            var huddle = action(db, tx);
            using var remember = Command(db, tx, "INSERT INTO planning_huddle_requests(request_id,fingerprint,huddle_id) VALUES($id,$fingerprint,$huddle);",
                ("$id", requestId), ("$fingerprint", fingerprint), ("$huddle", huddle.HuddleId));
            remember.ExecuteNonQuery(); return huddle;
        });
    }
    private PlanningHuddleConversation Conversation(SqliteConnection db, SqliteTransaction tx, PlanningHuddle huddle)
    {
        using var command = Command(db, tx, "SELECT sequence,payload_json FROM planning_huddle_events WHERE huddle_id=$id ORDER BY sequence;", ("$id", huddle.HuddleId));
        using var reader = command.ExecuteReader(); var events = new List<PlanningHuddleEvent>();
        while (reader.Read()) events.Add(HuddleJson.Deserialize<PlanningHuddleEvent>(reader.GetString(1)) with { Sequence = reader.GetInt64(0) });
        return new(huddle, events);
    }
    private static PlanningHuddle? Find(SqliteConnection db, SqliteTransaction tx, string huddleId, bool includeTrashed = false)
    {
        using var command = Command(db, tx, includeTrashed
            ? "SELECT payload_json FROM planning_huddles WHERE huddle_id=$id;"
            : "SELECT payload_json FROM visible_huddles WHERE huddle_id=$id;", ("$id", huddleId));
        var huddle = command.ExecuteScalar() is string json ? HuddleJson.Deserialize<PlanningHuddle>(json) : null;
        // A plan is in Trash together with its thread.
        return !includeTrashed && huddle?.ParentId is { } parent && Find(db, tx, parent) is null ? null : huddle;
    }
    private static List<PlanningHuddle> All(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = Command(db, tx, "SELECT payload_json FROM visible_huddles;");
        using var reader = command.ExecuteReader(); var result = new List<PlanningHuddle>();
        while (reader.Read()) result.Add(HuddleJson.Deserialize<PlanningHuddle>(reader.GetString(0)));
        if (result.All(h => h.ParentId is null)) return result;
        var known = result.Select(h => h.HuddleId).ToHashSet(StringComparer.Ordinal);
        result.RemoveAll(h => h.ParentId is not null && !known.Contains(h.ParentId));
        return result;
    }
    private static void Save(SqliteConnection db, SqliteTransaction tx, PlanningHuddle huddle)
    {
        using var command = Command(db, tx, "INSERT INTO planning_huddles(huddle_id,project_id,payload_json) VALUES($id,$project,$json) ON CONFLICT(huddle_id) DO UPDATE SET payload_json=excluded.payload_json;",
            ("$id", huddle.HuddleId), ("$project", huddle.ProjectId), ("$json", Json(huddle))); command.ExecuteNonQuery();
        _mutatedInTx = true;
    }
    private PlanningHuddle Event(SqliteConnection db, SqliteTransaction tx, PlanningHuddle huddle, PlanningActorKind actorKind, string actorId, string kind, string? message, string? data,int? eventRevision=null)
    {
        var entry = new PlanningHuddleEvent(0, NewId(), huddle.HuddleId, eventRevision??huddle.Revision, actorKind, actorId, kind, message, data, _clock.GetUtcNow());
        using var command = Command(db, tx, "INSERT INTO planning_huddle_events(huddle_id,payload_json) VALUES($id,$json) RETURNING sequence;", ("$id", huddle.HuddleId), ("$json", Json(entry)));
        huddle = huddle with { LastEventSequence = (long)command.ExecuteScalar()! };
        Save(db, tx, huddle); return huddle;
    }
    private static string PlanData(PlanningHuddle huddle) => Json(new { huddle.Revision, huddle.Goal, huddle.OwnerFeedback,
        Roles = huddle.Participants.Select(p => new { p.AgentId, p.Role, p.Contribution }) });
    private T Transaction<T>(Func<SqliteConnection, SqliteTransaction, T> action) => Retry(() =>
    {
        _mutatedInTx = false;
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var result = action(db, tx);
        var mutated = _mutatedInTx;
        _mutatedInTx = false;
        tx.Commit();
        if (mutated) PulseSignal();
        return result;
    });
    private void PulseSignal()
    {
        _signal.Pulse();
        if (!ReferenceEquals(_signal, PlanningInboxSignal.Shared)) PlanningInboxSignal.Shared.Pulse();
    }
    private SqliteConnection Open()
    { var db = new SqliteConnection(_connectionString); try { db.Open(); return db; } catch { db.Dispose(); throw; } }
    private static T Retry<T>(Func<T> action)
    {
        for (var attempt = 0; ; attempt++)
            try { return action(); }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && attempt < 7) { Thread.Sleep(25 * (attempt + 1)); }
    }
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction tx, string sql, params (string Name, object Value)[] parameters)
    {
        var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value); return command;
    }
    private static string Agent(string value)
    {
        Text(value, 64); value = value.ToLowerInvariant();
        if (value.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))) throw new ArgumentException("A verified agent ID is required.");
        return value;
    }
    private static void Text(string? value, int maximum)
    { if (string.IsNullOrWhiteSpace(value) || value.Length > maximum) throw new ArgumentException("A nonempty bounded value is required."); }
    private static string Json<T>(T value) => JsonSerializer.Serialize(value, HuddleJson.Options);
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string NewId() => Guid.NewGuid().ToString("N");
}
