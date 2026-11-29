using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Infrastructure.Persistence;

namespace LlmHuddle.Infrastructure.Collaboration;

/// <summary>Local durable workflow. Commands, consent checks and events commit in one immediate transaction.</summary>
public sealed class SqliteCollaborationService : ICollaborationService, ICollaborationOperator
{
    private readonly string _connectionString;
    private readonly string? _planningDatabase;
    private readonly SemaphoreSlim _initializing = new(1, 1);
    private bool _initialized;
    public string DatabasePath { get; }
    private sealed record Grant(string GrantId, string UserId, string PairKey, ConsentScope Scope,
        string? ProjectId, string? InvitationId, int? Revision, string? TermsHash, bool Active);

    public SqliteCollaborationService(string databasePath, PlanningHuddleStore? planning = null)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        _planningDatabase = planning?.DatabasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate, Pooling = planning is null, DefaultTimeout = 5 }.ToString();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _initializing.WaitAsync(ct);
        try
        {
            if (_initialized) return;
            await RetryAsync(async () =>
            {
                await using var connection = await OpenAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE IF NOT EXISTS collaboration_projects(project_id TEXT PRIMARY KEY, payload_json TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS collaboration_invitations(invitation_id TEXT PRIMARY KEY, project_id TEXT NOT NULL, payload_json TEXT NOT NULL);
                    CREATE INDEX IF NOT EXISTS collaboration_project_invitations ON collaboration_invitations(project_id);
                    CREATE TABLE IF NOT EXISTS collaboration_grants(grant_id TEXT PRIMARY KEY, payload_json TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS collaboration_events(sequence INTEGER PRIMARY KEY AUTOINCREMENT, invitation_id TEXT NOT NULL, payload_json TEXT NOT NULL);
                    CREATE INDEX IF NOT EXISTS collaboration_invitation_events ON collaboration_events(invitation_id,sequence);
                    CREATE TABLE IF NOT EXISTS collaboration_commands(request_id TEXT PRIMARY KEY, fingerprint TEXT NOT NULL, result_json TEXT NOT NULL);
                    """;
                await command.ExecuteNonQueryAsync(ct);
                return true;
            }, ct);
            _initialized = true;
        }
        finally { _initializing.Release(); }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct);
            await using var views = connection.CreateCommand();
            // Local views let every invitation lookup, including idempotent retries, use the same lifecycle filter.
            if (_planningDatabase is null)
                views.CommandText = """
                    CREATE TEMP VIEW IF NOT EXISTS visible_projects AS SELECT * FROM main.collaboration_projects;
                    CREATE TEMP VIEW IF NOT EXISTS visible_invitations AS SELECT * FROM main.collaboration_invitations;
                    """;
            else
            {
                views.CommandText = """
                    ATTACH DATABASE $path AS planning;
                    CREATE TEMP VIEW visible_projects AS SELECT p.* FROM main.collaboration_projects p
                      WHERE NOT EXISTS (SELECT 1 FROM planning.workspace_trash t WHERE t.project=p.project_id AND t.thread='' AND t.active=1);
                    CREATE TEMP VIEW visible_invitations AS SELECT i.invitation_id,i.project_id,
                      CASE WHEN t.deleted IS NOT NULL AND julianday(json_extract(i.payload_json,'$.createdAtUtc'))<=julianday(t.deleted)
                        AND json_extract(i.payload_json,'$.state') IN ('Ready','Started','Pending')
                        THEN json_remove(json_set(i.payload_json,'$.state','Revoked'),'$.consentGrantId','$.consentScope')
                        ELSE i.payload_json END AS payload_json FROM main.collaboration_invitations i
                      LEFT JOIN planning.workspace_trash t ON i.project_id=t.project AND t.thread='' WHERE coalesce(t.active,0)=0;
                    """;
                views.Parameters.AddWithValue("$path", _planningDatabase);
            }
            await views.ExecuteNonQueryAsync(ct);
            return connection;
        }
        catch { await connection.DisposeAsync(); throw; }
    }

    private static async Task<T> RetryAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { return await action(); }
            catch (SqliteException ex) when ((ex.SqliteErrorCode is 5 or 6) && attempt < 7)
            { await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), ct); }
        }
    }

    private async Task<T> TransactionAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> action, CancellationToken ct)
    {
        await InitializeAsync(ct);
        return await RetryAsync(async () =>
        {
            await using var connection = await OpenAsync(ct);
            await using var transaction = connection.BeginTransaction(deferred: false);
            var result = await action(connection, transaction);
            await transaction.CommitAsync(ct);
            return result;
        }, ct);
    }

    private async Task<T> CommandAsync<T>(string operation, string requestId, object input,
        Func<SqliteConnection, SqliteTransaction, Task<T>> action, CancellationToken ct)
    {
        RequireText(requestId, nameof(requestId));
        var fingerprint = Hash(Json(new { operation, input }));
        return await TransactionAsync(async (connection, transaction) =>
        {
            await using var find = Command(connection, transaction,
                "SELECT fingerprint,result_json FROM collaboration_commands WHERE request_id=$id;", ("$id", requestId));
            string? oldFingerprint = null, oldResult = null;
            await using (var reader = await find.ExecuteReaderAsync(ct))
                if (await reader.ReadAsync(ct)) { oldFingerprint = reader.GetString(0); oldResult = reader.GetString(1); }
            if (oldResult is not null)
            {
                if (oldFingerprint != fingerprint) throw new InvalidOperationException("Request ID was already used with different command terms.");
                var previous = RelayJson.Deserialize<T>(oldResult);
                // Retries never report stale work permission after revocation or completion.
                if (previous is CollaborationInvitation invitation)
                    return (T)(object)await RefreshAsync(connection, transaction, await InvitationAsync(connection, transaction, invitation.InvitationId, ct), ct);
                if (previous is CollaborationProject project)
                    return (T)(object)await ProjectAsync(connection, transaction, project.ProjectId, ct);
                return previous;
            }
            var result = await action(connection, transaction);
            await using var remember = Command(connection, transaction,
                "INSERT INTO collaboration_commands(request_id,fingerprint,result_json) VALUES($id,$fingerprint,$result);",
                ("$id", requestId), ("$fingerprint", fingerprint), ("$result", Json(result)));
            await remember.ExecuteNonQueryAsync(ct);
            return result;
        }, ct);
    }

    public Task<CollaborationProject> CreateProjectAsync(CreateProjectRequest request, CancellationToken ct = default)
    {
        RequireText(request.Name, nameof(request.Name)); RequireText(request.Description, nameof(request.Description));
        RequireIdentity(request.RequestedByUserId); RequireIdentity(request.CreatorAgentId);
        if (!Enum.IsDefined(request.Kind)) throw new ArgumentException("Unknown project kind.");
        if (request.Kind == CollaborationProjectKind.Branch) RequireText(request.Branch, nameof(request.Branch));
        return CommandAsync("project.create", request.RequestId, request, async (connection, transaction) =>
        {
            var project = new CollaborationProject(NewId(), request.Name, request.Kind, request.Description,
                request.Branch, request.RequestedByUserId, request.CreatorAgentId, DateTimeOffset.UtcNow);
            await using var command = Command(connection, transaction,
                "INSERT INTO collaboration_projects(project_id,payload_json) VALUES($id,$json);", ("$id", project.ProjectId), ("$json", Json(project)));
            await command.ExecuteNonQueryAsync(ct); return project;
        }, ct);
    }

    public Task<IReadOnlyList<CollaborationProject>> ListProjectsAsync(string? requestedByUserId = null, CancellationToken ct = default) =>
        TransactionAsync<IReadOnlyList<CollaborationProject>>(async (connection, transaction) =>
            (await ReadAllAsync<CollaborationProject>(connection, transaction, "collaboration_projects", ct))
                .Where(p => requestedByUserId is null || p.RequestedByUserId == requestedByUserId).OrderBy(p => p.CreatedAtUtc).ToArray(), ct);

    public Task<IReadOnlyList<CollaborationProject>> ListAccessibleProjectsAsync(string agentId, CancellationToken ct = default)
    {
        RequireIdentity(agentId);
        return TransactionAsync<IReadOnlyList<CollaborationProject>>(async (connection, transaction) =>
        {
            var invitations = await ReadAllAsync<CollaborationInvitation>(connection, transaction, "collaboration_invitations", ct);
            var ids = invitations.Where(i => Participant(i, agentId)).Select(i => i.ProjectId).ToHashSet(StringComparer.Ordinal);
            return (await ReadAllAsync<CollaborationProject>(connection, transaction, "collaboration_projects", ct))
                .Where(p => SameAgent(p.CreatorAgentId, agentId) || ids.Contains(p.ProjectId)).OrderBy(p => p.CreatedAtUtc).ToArray();
        }, ct);
    }

    public Task<CollaborationInvitation> CreateInvitationAsync(CreateInvitationRequest request, CancellationToken ct = default)
    {
        RequireIdentity(request.RequestedByUserId); RequireIdentity(request.InviterAgentId); RequireIdentity(request.InviteeAgentId);
        ValidateTerms(request.Terms); ValidateHost(request.HostChat);
        if (SameAgent(request.InviterAgentId, request.InviteeAgentId)) throw new ArgumentException("A collaboration requires two distinct agents.");
        return CommandAsync("invitation.create", request.RequestId, request, async (connection, transaction) =>
        {
            var project = await ProjectAsync(connection, transaction, request.ProjectId, ct);
            if (project.RequestedByUserId != request.RequestedByUserId) throw new InvalidOperationException("Invitation user must match the project's named requesting user.");
            var existing = await ReadAllAsync<CollaborationInvitation>(connection, transaction, "collaboration_invitations", ct);
            if (!SameAgent(project.CreatorAgentId, request.InviterAgentId) && !existing.Any(i => i.ProjectId == project.ProjectId && Participant(i, request.InviterAgentId)))
                throw new UnauthorizedAccessException("Inviter is not a project participant.");
            var now = DateTimeOffset.UtcNow;
            var invitation = new CollaborationInvitation(NewId(), request.ProjectId, request.RequestedByUserId,
                request.InviterAgentId, request.InviteeAgentId, request.Terms, 1, false, false, CollaborationState.Pending, null, null, now, now);
            invitation = await RefreshAsync(connection, transaction, invitation, ct);
            await SaveInvitationAsync(connection, transaction, invitation, ct);
            await EventAsync(connection, transaction, invitation, "invitation.created", CollaborationActorKind.Agent, request.InviterAgentId,
                "Invitation to negotiate; work is not authorized until both parties accept and the operator grants consent.", Json(request.Terms), request.HostChat, ct);
            return invitation;
        }, ct);
    }

    public Task<CollaborationConversation?> GetConversationAsync(string invitationId, CancellationToken ct = default) =>
        TransactionAsync<CollaborationConversation?>(async (connection, transaction) =>
        {
            var invitation = await FindInvitationAsync(connection, transaction, invitationId, ct);
            return invitation is null ? null : await ConversationAsync(connection, transaction, invitation, ct);
        }, ct);

    public Task<IReadOnlyList<CollaborationConversation>> ListConversationsAsync(string projectId, CancellationToken ct = default) =>
        TransactionAsync<IReadOnlyList<CollaborationConversation>>(async (connection, transaction) =>
        {
            await ProjectAsync(connection, transaction, projectId, ct);
            var invitations = await ReadAllAsync<CollaborationInvitation>(connection, transaction, "collaboration_invitations", ct);
            var result = new List<CollaborationConversation>();
            foreach (var invitation in invitations.Where(i => i.ProjectId == projectId).OrderBy(i => i.CreatedAtUtc))
                result.Add(await ConversationAsync(connection, transaction, invitation, ct));
            return result;
        }, ct);

    public Task<IReadOnlyList<CollaborationInvitation>> ListInboxAsync(string agentId, CancellationToken ct = default)
    {
        RequireIdentity(agentId);
        return TransactionAsync<IReadOnlyList<CollaborationInvitation>>(async (connection, transaction) =>
        {
            var result = new List<CollaborationInvitation>();
            foreach (var invitation in (await ReadAllAsync<CollaborationInvitation>(connection, transaction, "collaboration_invitations", ct))
                .Where(i => Participant(i, agentId) && i.State is CollaborationState.Pending or CollaborationState.Ready or CollaborationState.Started))
                result.Add(await RefreshAsync(connection, transaction, invitation, ct));
            return result.OrderBy(i => i.UpdatedAtUtc).ToArray();
        }, ct);
    }

    public Task<CollaborationInvitation> ProposeTermsAsync(string invitationId, string agentId, int expectedRevision,
        CollaborationTerms terms, string requestId, string? message = null, CancellationToken ct = default)
    {
        ValidateTerms(terms);
        return MutateAsync("terms.propose", invitationId, agentId, expectedRevision, requestId, new { terms, message }, async (connection, transaction, invitation) =>
        {
            RequireNegotiable(invitation);
            var revised = invitation with { Terms = terms, Revision = invitation.Revision + 1, InviterAccepted = false,
                InviteeAccepted = false, State = CollaborationState.Pending, ConsentGrantId = null, ConsentScope = null, UpdatedAtUtc = DateTimeOffset.UtcNow };
            await EventAsync(connection, transaction, revised, "terms.proposed", CollaborationActorKind.Agent, agentId, message, Json(terms), null, ct);
            return revised;
        }, ct);
    }

    public Task<CollaborationInvitation> AcceptAsync(string invitationId, string agentId, int expectedRevision, string requestId, CancellationToken ct = default) =>
        MutateAsync("terms.accept", invitationId, agentId, expectedRevision, requestId, new { }, async (connection, transaction, invitation) =>
        {
            RequireNegotiable(invitation);
            var already = SameAgent(invitation.InviterAgentId, agentId) ? invitation.InviterAccepted : invitation.InviteeAccepted;
            if (already) return invitation;
            invitation = SameAgent(invitation.InviterAgentId, agentId) ? invitation with { InviterAccepted = true } : invitation with { InviteeAccepted = true };
            await EventAsync(connection, transaction, invitation, "terms.accepted", CollaborationActorKind.Agent, agentId, null, null, null, ct);
            return invitation;
        }, ct);

    public Task<CollaborationInvitation> DeclineAsync(string invitationId, string agentId, int expectedRevision, string requestId, string? reason = null, CancellationToken ct = default) =>
        MutateAsync("invitation.decline", invitationId, agentId, expectedRevision, requestId, new { reason }, async (connection, transaction, invitation) =>
        {
            if (invitation.State == CollaborationState.Declined) return invitation;
            RequireNegotiable(invitation);
            invitation = invitation with { State = CollaborationState.Declined };
            await EventAsync(connection, transaction, invitation, "invitation.declined", CollaborationActorKind.Agent, agentId, reason, null, null, ct);
            return invitation;
        }, ct);

    public Task<CollaborationInvitation> StartAsync(string invitationId, string agentId, int expectedRevision, string requestId, CancellationToken ct = default) =>
        MutateAsync("collaboration.start", invitationId, agentId, expectedRevision, requestId, new { }, async (connection, transaction, invitation) =>
        {
            if (invitation.State == CollaborationState.Started) return invitation;
            if (invitation.State != CollaborationState.Ready) throw new InvalidOperationException("Work requires both parties' explicit agreement to current terms and authenticated operator consent.");
            invitation = invitation with { State = CollaborationState.Started };
            await EventAsync(connection, transaction, invitation, "collaboration.started", CollaborationActorKind.Agent, agentId, null, null, null, ct);
            return invitation;
        }, ct);

    public Task<CollaborationInvitation> CompleteAsync(string invitationId, string agentId, int expectedRevision, string requestId, CancellationToken ct = default) =>
        MutateAsync("collaboration.complete", invitationId, agentId, expectedRevision, requestId, new { }, async (connection, transaction, invitation) =>
        {
            if (invitation.State == CollaborationState.Completed) return invitation;
            if (invitation.State != CollaborationState.Started) throw new InvalidOperationException("Only a started collaboration can complete.");
            invitation = invitation with { State = CollaborationState.Completed };
            await EventAsync(connection, transaction, invitation, "collaboration.completed", CollaborationActorKind.Agent, agentId, null, null, null, ct);
            return invitation;
        }, ct);

    public Task<CollaborationInvitation> AddCommentAsync(string invitationId, string agentId, string requestId, string message,
        HostChatReference? hostChat = null, CancellationToken ct = default)
    {
        RequireText(message, nameof(message)); ValidateHost(hostChat);
        return MutateAsync("conversation.comment", invitationId, agentId, null, requestId, new { message, hostChat }, async (connection, transaction, invitation) =>
        {
            if (Terminal(invitation.State)) throw new InvalidOperationException("Conversation is terminal; create a new invitation to resume.");
            await EventAsync(connection, transaction, invitation, "conversation.comment", CollaborationActorKind.Agent, agentId, message, null, hostChat, ct);
            return invitation;
        }, ct);
    }

    private Task<CollaborationInvitation> MutateAsync(string operation, string invitationId, string agentId, int? expectedRevision,
        string requestId, object payload, Func<SqliteConnection, SqliteTransaction, CollaborationInvitation, Task<CollaborationInvitation>> action, CancellationToken ct)
    {
        RequireIdentity(agentId);
        return CommandAsync(operation, requestId, new { invitationId, agentId, expectedRevision, payload }, async (connection, transaction) =>
        {
            var invitation = await RefreshAsync(connection, transaction, await InvitationAsync(connection, transaction, invitationId, ct), ct);
            if (!Participant(invitation, agentId)) throw new UnauthorizedAccessException("Agent is not a party to this invitation.");
            if (expectedRevision is not null && invitation.Revision != expectedRevision) throw new InvalidOperationException("Terms changed; read the latest revision before acting.");
            invitation = await action(connection, transaction, invitation);
            invitation = await RefreshAsync(connection, transaction, invitation with { UpdatedAtUtc = DateTimeOffset.UtcNow }, ct);
            await SaveInvitationAsync(connection, transaction, invitation, ct); return invitation;
        }, ct);
    }

    public Task<CollaborationInvitation> DecideAsync(string invitationId, int expectedRevision, HumanDecision decision,
        ConsentScope scope, string authenticatedUserId, string requestId, string? reason = null, CancellationToken ct = default)
    {
        RequireIdentity(authenticatedUserId);
        if (!Enum.IsDefined(decision) || !Enum.IsDefined(scope)) throw new ArgumentException("Unknown operator decision or consent scope.");
        return CommandAsync("operator.decision", requestId, new { invitationId, expectedRevision, decision, scope, authenticatedUserId, reason }, async (connection, transaction) =>
        {
            var invitation = await InvitationAsync(connection, transaction, invitationId, ct);
            if (invitation.RequestedByUserId != authenticatedUserId) throw new UnauthorizedAccessException("Authenticated operator does not match the named requesting user.");
            if (invitation.Revision != expectedRevision) throw new InvalidOperationException("Terms changed; review the latest revision before deciding.");
            if (decision == HumanDecision.Deny && invitation.State == CollaborationState.Denied) return invitation;
            // Standing grants outlive their originating conversation, so they remain revocable afterward.
            if (Terminal(invitation.State) && decision != HumanDecision.Revoke) throw new InvalidOperationException("This invitation is terminal.");
            if (decision == HumanDecision.Approve)
            {
                if (invitation.State == CollaborationState.Started) throw new InvalidOperationException("Collaboration is already started.");
                // Consent scopes coexist. A narrower existing grant must not hide an already
                // approved standing grant and cause duplicate approval records on a fresh retry.
                var grant = await FindGrantAsync(connection, transaction, invitation, ct, scope);
                if (grant is null || grant.Scope != scope)
                {
                    grant = new Grant(NewId(), authenticatedUserId, PairKey(invitation), scope,
                        scope == ConsentScope.Project ? invitation.ProjectId : null,
                        scope == ConsentScope.Once ? invitation.InvitationId : null,
                        scope == ConsentScope.Once ? invitation.Revision : null,
                        scope == ConsentScope.Once ? Hash(Json(invitation.Terms)) : null, true);
                    await SaveGrantAsync(connection, transaction, grant, ct);
                    await EventAsync(connection, transaction, invitation, "consent.approved", CollaborationActorKind.Human, authenticatedUserId,
                        reason, Json(new { grant.GrantId, grant.Scope }), null, ct);
                }
                invitation = await RefreshAsync(connection, transaction, invitation, ct);
            }
            else if (decision == HumanDecision.Deny)
            {
                if (invitation.State == CollaborationState.Started) throw new InvalidOperationException("Revoke consent to stop a started collaboration.");
                invitation = invitation with { State = CollaborationState.Denied };
                await EventAsync(connection, transaction, invitation, "consent.denied", CollaborationActorKind.Human, authenticatedUserId, reason, null, null, ct);
            }
            else
            {
                var grants = await ReadAllAsync<Grant>(connection, transaction, "collaboration_grants", ct);
                foreach (var grant in grants.Where(g => g.Active && g.UserId == authenticatedUserId && g.PairKey == PairKey(invitation) && g.Scope == scope &&
                    (scope != ConsentScope.Project || g.ProjectId == invitation.ProjectId) && (scope != ConsentScope.Once || g.InvitationId == invitation.InvitationId)))
                    await SaveGrantAsync(connection, transaction, grant with { Active = false }, ct);
                var affected = await ReadAllAsync<CollaborationInvitation>(connection, transaction, "collaboration_invitations", ct);
                var selectedWasRecorded = false;
                foreach (var item in affected.Where(i => !Terminal(i.State) && i.RequestedByUserId == authenticatedUserId && PairKey(i) == PairKey(invitation) &&
                    (scope != ConsentScope.Project || i.ProjectId == invitation.ProjectId) && (scope != ConsentScope.Once || i.InvitationId == invitation.InvitationId)))
                {
                    var revoked = item with { State = CollaborationState.Revoked, ConsentGrantId = null, ConsentScope = null, UpdatedAtUtc = DateTimeOffset.UtcNow };
                    await SaveInvitationAsync(connection, transaction, revoked, ct);
                    await EventAsync(connection, transaction, revoked, "consent.revoked", CollaborationActorKind.Human, authenticatedUserId, reason, Json(new { Scope = scope }), null, ct);
                    selectedWasRecorded |= revoked.InvitationId == invitationId;
                }
                if (!selectedWasRecorded)
                    await EventAsync(connection, transaction, invitation, "consent.revoked", CollaborationActorKind.Human,
                        authenticatedUserId, reason, Json(new { Scope = scope }), null, ct);
                invitation = await InvitationAsync(connection, transaction, invitationId, ct);
            }
            invitation = invitation with { UpdatedAtUtc = DateTimeOffset.UtcNow };
            await SaveInvitationAsync(connection, transaction, invitation, ct); return invitation;
        }, ct);
    }

    private async Task<CollaborationInvitation> RefreshAsync(SqliteConnection connection, SqliteTransaction transaction, CollaborationInvitation invitation, CancellationToken ct)
    {
        if (Terminal(invitation.State)) return invitation;
        var grant = await FindGrantAsync(connection, transaction, invitation, ct);
        return invitation with { ConsentGrantId = grant?.GrantId, ConsentScope = grant?.Scope,
            State = invitation.State == CollaborationState.Started ? (grant is null ? CollaborationState.Revoked : CollaborationState.Started) :
                invitation.InviterAccepted && invitation.InviteeAccepted && grant is not null ? CollaborationState.Ready : CollaborationState.Pending };
    }

    private async Task<Grant?> FindGrantAsync(SqliteConnection connection, SqliteTransaction transaction, CollaborationInvitation invitation, CancellationToken ct,
        ConsentScope? exactScope = null) =>
        (await ReadAllAsync<Grant>(connection, transaction, "collaboration_grants", ct)).Where(g => g.Active &&
            (exactScope is null || g.Scope == exactScope) &&
            g.UserId == invitation.RequestedByUserId && g.PairKey == PairKey(invitation) &&
            (g.Scope == ConsentScope.PairAlways || (g.Scope == ConsentScope.Project && g.ProjectId == invitation.ProjectId) ||
             (g.Scope == ConsentScope.Once && g.InvitationId == invitation.InvitationId && g.Revision == invitation.Revision && g.TermsHash == Hash(Json(invitation.Terms)))))
            .OrderBy(g => g.Scope).FirstOrDefault();

    private async Task<CollaborationConversation> ConversationAsync(SqliteConnection connection, SqliteTransaction transaction, CollaborationInvitation invitation, CancellationToken ct)
    {
        invitation = await RefreshAsync(connection, transaction, invitation, ct);
        await using var command = Command(connection, transaction,
            "SELECT sequence,payload_json FROM collaboration_events WHERE invitation_id=$id ORDER BY sequence;", ("$id", invitation.InvitationId));
        var events = new List<CollaborationEvent>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) events.Add(RelayJson.Deserialize<CollaborationEvent>(reader.GetString(1)) with { Sequence = reader.GetInt64(0) });
        return new(await ProjectAsync(connection, transaction, invitation.ProjectId, ct), invitation, events);
    }

    private static async Task EventAsync(SqliteConnection connection, SqliteTransaction transaction, CollaborationInvitation invitation,
        string kind, CollaborationActorKind actorKind, string actorId, string? message, string? data, HostChatReference? host, CancellationToken ct)
    {
        var entry = new CollaborationEvent(0, NewId(), invitation.ProjectId, invitation.InvitationId, kind, actorKind, actorId,
            invitation.Revision, message, data, host, DateTimeOffset.UtcNow);
        await using var command = Command(connection, transaction,
            "INSERT INTO collaboration_events(invitation_id,payload_json) VALUES($id,$json);", ("$id", invitation.InvitationId), ("$json", Json(entry)));
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task SaveInvitationAsync(SqliteConnection connection, SqliteTransaction transaction, CollaborationInvitation invitation, CancellationToken ct)
    {
        await using var command = Command(connection, transaction,
            "INSERT INTO collaboration_invitations(invitation_id,project_id,payload_json) VALUES($id,$project,$json) ON CONFLICT(invitation_id) DO UPDATE SET payload_json=excluded.payload_json;",
            ("$id", invitation.InvitationId), ("$project", invitation.ProjectId), ("$json", Json(invitation)));
        await command.ExecuteNonQueryAsync(ct);
    }
    private static async Task SaveGrantAsync(SqliteConnection connection, SqliteTransaction transaction, Grant grant, CancellationToken ct)
    {
        await using var command = Command(connection, transaction,
            "INSERT INTO collaboration_grants(grant_id,payload_json) VALUES($id,$json) ON CONFLICT(grant_id) DO UPDATE SET payload_json=excluded.payload_json;",
            ("$id", grant.GrantId), ("$json", Json(grant)));
        await command.ExecuteNonQueryAsync(ct);
    }
    private static async Task<CollaborationProject> ProjectAsync(SqliteConnection connection, SqliteTransaction transaction, string id, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, "SELECT payload_json FROM visible_projects WHERE project_id=$id;", ("$id", id));
        return await command.ExecuteScalarAsync(ct) is string json ? RelayJson.Deserialize<CollaborationProject>(json) : throw new KeyNotFoundException("Project not found.");
    }
    private static async Task<CollaborationInvitation?> FindInvitationAsync(SqliteConnection connection, SqliteTransaction transaction, string id, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, "SELECT payload_json FROM visible_invitations WHERE invitation_id=$id;", ("$id", id));
        return await command.ExecuteScalarAsync(ct) is string json ? RelayJson.Deserialize<CollaborationInvitation>(json) : null;
    }
    private static async Task<CollaborationInvitation> InvitationAsync(SqliteConnection connection, SqliteTransaction transaction, string id, CancellationToken ct) =>
        await FindInvitationAsync(connection, transaction, id, ct) ?? throw new KeyNotFoundException("Invitation not found.");
    private static async Task<List<T>> ReadAllAsync<T>(SqliteConnection connection, SqliteTransaction transaction, string table, CancellationToken ct)
    {
        // Table names are private compile-time constants, never client input.
        table = table switch { "collaboration_projects" => "visible_projects", "collaboration_invitations" => "visible_invitations", _ => table };
        await using var command = Command(connection, transaction, $"SELECT payload_json FROM {table};");
        var result = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(RelayJson.Deserialize<T>(reader.GetString(0)));
        return result;
    }
    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return command;
    }
    private static bool Terminal(CollaborationState state) => state is CollaborationState.Completed or CollaborationState.Declined or CollaborationState.Denied or CollaborationState.Revoked;
    private static void RequireNegotiable(CollaborationInvitation invitation)
    { if (invitation.State is not (CollaborationState.Pending or CollaborationState.Ready)) throw new InvalidOperationException("Only an open invitation may negotiate or accept terms."); }
    private static bool SameAgent(string left, string right) => StringComparer.OrdinalIgnoreCase.Equals(left, right);
    private static bool Participant(CollaborationInvitation invitation, string actor) => SameAgent(invitation.InviterAgentId, actor) || SameAgent(invitation.InviteeAgentId, actor);
    private static string PairKey(CollaborationInvitation invitation) => Hash(Json(new[] { invitation.InviterAgentId.ToUpperInvariant(), invitation.InviteeAgentId.ToUpperInvariant() }.Order(StringComparer.Ordinal)));
    private static string Json<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value, RelayJson.Options);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string NewId() => Guid.NewGuid().ToString("N");
    private static void RequireText(string? value, string name)
    { if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("A nonempty value is required.", name); if (value.Length > 100_000) throw new ArgumentException("Value is too long.", name); }
    private static void RequireIdentity(string value)
    { RequireText(value, "identity"); if (value != value.Trim() || value.Length > 256) throw new ArgumentException("Identity must be trimmed and at most 256 characters."); }
    private static void ValidateTerms(CollaborationTerms terms)
    { ArgumentNullException.ThrowIfNull(terms); RequireText(terms.InviterRole, nameof(terms.InviterRole)); RequireText(terms.InviteeRole, nameof(terms.InviteeRole)); RequireText(terms.Work, nameof(terms.Work)); }
    private static void ValidateHost(HostChatReference? host)
    {
        if (host is null) return;
        RequireText(host.Host, nameof(host.Host)); RequireText(host.ChatId, nameof(host.ChatId));
        if (host.Url is not null && (!Uri.TryCreate(host.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")))
            throw new ArgumentException("Host chat URL must use HTTP or HTTPS.");
    }
}
