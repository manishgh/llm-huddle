using Npgsql;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Persistence.InMemory;

namespace LlmHuddle.Infrastructure.Persistence.Postgres;

public sealed class PostgresRelayEventNotifier : IRelayEventNotifier
{
    public const string ChannelName = "llm_huddle_events";

    private readonly NpgsqlDataSource _dataSource;
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private readonly CancellationTokenSource _cts = new();
    private Task? _listenerLoop;
    private long _lastObservedNotifiedSeq;

    public PostgresRelayEventNotifier(string connectionString)
    {
        _dataSource = NpgsqlDataSource.Create(connectionString);
    }

    public async Task PublishAsync(RelayBusEvent busEvent, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT pg_notify(@channel, @payload);";
        cmd.Parameters.AddWithValue("channel", ChannelName);
        cmd.Parameters.AddWithValue("payload", $"{busEvent.SeqId}:{busEvent.EventType}");
        await cmd.ExecuteNonQueryAsync(ct);
        ReleaseWaiters();
    }

    public async Task<bool> WaitForSignalAsync(long knownSeqId, TimeSpan timeout, CancellationToken ct = default)
    {
        EnsureListenerStarted();

        if (Interlocked.Read(ref _lastObservedNotifiedSeq) > knownSeqId)
        {
            return true;
        }

        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await ReadSeqSafeAsync(ct) > knownSeqId)
            {
                return true;
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            var slice = remaining < TimeSpan.FromMilliseconds(500) ? remaining : TimeSpan.FromMilliseconds(500);
            try
            {
                await _signal.WaitAsync(slice, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Slice timeout
            }

            if (Interlocked.Read(ref _lastObservedNotifiedSeq) > knownSeqId ||
                await ReadSeqSafeAsync(ct) > knownSeqId)
            {
                return true;
            }
        }

        return false;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        if (_listenerLoop is not null)
        {
            try
            {
                await _listenerLoop;
            }
            catch
            {
                // Listener stopped
            }
        }

        _cts.Dispose();
        _signal.Dispose();
        await _dataSource.DisposeAsync();
    }

    private void EnsureListenerStarted()
    {
        if (_listenerLoop is not null)
        {
            return;
        }

        _listenerLoop = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await using var conn = await _dataSource.OpenConnectionAsync(_cts.Token);
                    conn.Notification += (_, args) =>
                    {
                        var colonIdx = args.Payload.IndexOf(':');
                        var seqPart = colonIdx > 0 ? args.Payload[..colonIdx] : args.Payload;
                        if (long.TryParse(seqPart, out var seq))
                        {
                            Interlocked.Exchange(ref _lastObservedNotifiedSeq, Math.Max(_lastObservedNotifiedSeq, seq));
                        }

                        ReleaseWaiters();
                    };

                    await using (var listenCmd = conn.CreateCommand())
                    {
                        listenCmd.CommandText = $"LISTEN {ChannelName};";
                        await listenCmd.ExecuteNonQueryAsync(_cts.Token);
                    }

                    while (!_cts.IsCancellationRequested)
                    {
                        await conn.WaitAsync(_cts.Token);
                    }
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), _cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        });
    }

    private void ReleaseWaiters()
    {
        try
        {
            if (_signal.CurrentCount < 64)
            {
                _signal.Release(8);
            }
        }
        catch
        {
            // Ignore race
        }
    }

    private async Task<long> ReadSeqSafeAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = await _dataSource.OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT CASE WHEN is_called THEN last_value ELSE 0 END FROM llm_huddle_seq;";
            var res = await cmd.ExecuteScalarAsync(ct);
            return Convert.ToInt64(res ?? 0L);
        }
        catch
        {
            return 0L;
        }
    }
}

public sealed class PostgresRelayStore : IRelayStore, IReviewSessionCompareExchange, IInferenceCacheCoordinator
{
    public const string SchemaDdl =
        """
        CREATE SEQUENCE IF NOT EXISTS llm_huddle_seq START WITH 1 INCREMENT BY 1;

        CREATE TABLE IF NOT EXISTS agents (
            agent_id TEXT PRIMARY KEY,
            payload_json JSONB NOT NULL,
            updated_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE TABLE IF NOT EXISTS threads (
            thread_id TEXT PRIMARY KEY,
            payload_json JSONB NOT NULL,
            updated_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE TABLE IF NOT EXISTS messages (
            seq_id BIGINT PRIMARY KEY,
            message_id TEXT NOT NULL,
            thread_id TEXT NOT NULL,
            recipient_selector TEXT NOT NULL,
            payload_json JSONB NOT NULL,
            created_at_utc TIMESTAMPTZ NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_mr_messages_thread_seq ON messages(thread_id, seq_id);

        CREATE TABLE IF NOT EXISTS artifacts (
            artifact_id TEXT PRIMARY KEY,
            kind TEXT NOT NULL,
            payload_json JSONB NOT NULL,
            created_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE TABLE IF NOT EXISTS reviews (
            review_id TEXT PRIMARY KEY,
            thread_id TEXT NOT NULL,
            state TEXT NOT NULL,
            payload_json JSONB NOT NULL,
            updated_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE TABLE IF NOT EXISTS swarm_tasks (
            task_id TEXT PRIMARY KEY,
            thread_id TEXT NOT NULL,
            state TEXT NOT NULL,
            payload_json JSONB NOT NULL,
            created_at_utc TIMESTAMPTZ NOT NULL,
            updated_at_utc TIMESTAMPTZ NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_mr_swarm_tasks_state ON swarm_tasks(state, created_at_utc);

        CREATE TABLE IF NOT EXISTS file_leases (
            lease_id TEXT PRIMARY KEY,
            owner_agent_id TEXT NOT NULL,
            task_id TEXT NULL,
            path_pattern TEXT NOT NULL,
            expires_at_utc TIMESTAMPTZ NOT NULL,
            payload_json JSONB NOT NULL
        );

        CREATE TABLE IF NOT EXISTS inference_reservations (cache_key TEXT PRIMARY KEY, owner_token TEXT NOT NULL, expires_at_utc TIMESTAMPTZ NOT NULL);

        CREATE TABLE IF NOT EXISTS inference_cache (
            cache_key TEXT PRIMARY KEY,
            expires_at_utc TIMESTAMPTZ NOT NULL,
            payload_json JSONB NOT NULL
        );

        CREATE TABLE IF NOT EXISTS token_ledger (
            entry_id TEXT PRIMARY KEY,
            thread_id TEXT NULL,
            payload_json JSONB NOT NULL,
            created_at_utc TIMESTAMPTZ NOT NULL
        );
        """;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresRelayStore(string connectionString)
    {
        _dataSource = NpgsqlDataSource.Create(connectionString);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await LockLeaseAllocationAsync(conn, tx, ct);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = SchemaDdl;
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<long> GetLatestSequenceAsync(CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT CASE WHEN is_called THEN last_value ELSE 0 END FROM llm_huddle_seq;";
        var val = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt64(val ?? 0L);
    }

    public async Task<AgentRegistration> UpsertAgentAsync(AgentRegistration agent, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            SELECT nextval('llm_huddle_seq');
            INSERT INTO agents (agent_id, payload_json, updated_at_utc)
            VALUES (lower(@id), @json::jsonb, @ts)
            ON CONFLICT (agent_id) DO UPDATE SET payload_json = EXCLUDED.payload_json, updated_at_utc = EXCLUDED.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("id", agent.AgentId);
        cmd.Parameters.AddWithValue("json", RelayJson.Serialize(agent));
        cmd.Parameters.AddWithValue("ts", agent.LastHeartbeatUtc);
        await cmd.ExecuteNonQueryAsync(ct);
        return agent;
    }

    public async Task<IReadOnlyList<AgentRegistration>> ListAgentsAsync(CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json::text FROM agents ORDER BY agent_id;";
        var list = new List<AgentRegistration>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(RelayJson.Deserialize<AgentRegistration>(reader.GetString(0)));
        }

        return list;
    }

    public async Task MarkAgentRateLimitedAsync(string agentId, DateTimeOffset rateLimitedUntilUtc, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var getCmd = conn.CreateCommand();
        getCmd.CommandText = "SELECT payload_json::text FROM agents WHERE agent_id = lower(@id);";
        getCmd.Parameters.AddWithValue("id", agentId);
        if (await getCmd.ExecuteScalarAsync(ct) is string json)
        {
            var updated = RelayJson.Deserialize<AgentRegistration>(json) with { RateLimitedUntilUtc = rateLimitedUntilUtc };
            await UpsertAgentAsync(updated, ct);
        }
    }

    public async Task<RelayThread> CreateOrUpdateThreadAsync(RelayThread thread, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO threads (thread_id, payload_json, updated_at_utc)
            VALUES (lower(@id), @json::jsonb, @ts)
            ON CONFLICT (thread_id) DO UPDATE SET payload_json = EXCLUDED.payload_json, updated_at_utc = EXCLUDED.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("id", thread.ThreadId);
        cmd.Parameters.AddWithValue("json", RelayJson.Serialize(thread));
        cmd.Parameters.AddWithValue("ts", thread.UpdatedAtUtc);
        await cmd.ExecuteNonQueryAsync(ct);
        return thread;
    }

    public async Task<RelayThread?> GetThreadAsync(string threadId, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json::text FROM threads WHERE thread_id = lower(@id);";
        cmd.Parameters.AddWithValue("id", threadId);
        return await cmd.ExecuteScalarAsync(ct) is string json
            ? RelayJson.Deserialize<RelayThread>(json)
            : null;
    }

    public async Task<IReadOnlyList<RelayThread>> ListThreadsAsync(int limit = 50, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json::text FROM threads ORDER BY updated_at_utc DESC LIMIT @lim;";
        cmd.Parameters.AddWithValue("lim", limit);
        var list = new List<RelayThread>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(RelayJson.Deserialize<RelayThread>(reader.GetString(0)));
        }

        return list;
    }

    public async Task<RelayMessage> AppendMessageAsync(RelayMessage message, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var seqCmd = conn.CreateCommand();
        seqCmd.CommandText = "SELECT nextval('llm_huddle_seq');";
        var seq = Convert.ToInt64(await seqCmd.ExecuteScalarAsync(ct) ?? 1L);
        var persisted = message with { SeqId = seq };

        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO messages (seq_id, message_id, thread_id, recipient_selector, payload_json, created_at_utc)
            VALUES (@seq, @mid, lower(@tid), @sel, @json::jsonb, @ts);
            """;
        cmd.Parameters.AddWithValue("seq", persisted.SeqId);
        cmd.Parameters.AddWithValue("mid", persisted.MessageId);
        cmd.Parameters.AddWithValue("tid", persisted.ThreadId);
        cmd.Parameters.AddWithValue("sel", persisted.RecipientSelector);
        cmd.Parameters.AddWithValue("json", RelayJson.Serialize(persisted));
        cmd.Parameters.AddWithValue("ts", persisted.CreatedAtUtc);
        await cmd.ExecuteNonQueryAsync(ct);
        return persisted;
    }

    public async Task<IReadOnlyList<RelayMessage>> QueryMessagesAsync(
        string? threadId = null,
        string? forAgentOrSelector = null,
        long afterSeqId = 0,
        int limit = 100,
        CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        AgentRegistration? agent = null;
        if (!string.IsNullOrWhiteSpace(forAgentOrSelector))
        {
            await using var aCmd = conn.CreateCommand();
            aCmd.CommandText = "SELECT payload_json::text FROM agents WHERE agent_id = lower(@id);";
            aCmd.Parameters.AddWithValue("id", forAgentOrSelector);
            if (await aCmd.ExecuteScalarAsync(ct) is string aJson)
            {
                agent = RelayJson.Deserialize<AgentRegistration>(aJson);
            }
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = string.IsNullOrWhiteSpace(threadId)
            ? "SELECT payload_json::text FROM messages WHERE seq_id > @after ORDER BY seq_id ASC LIMIT @lim;"
            : "SELECT payload_json::text FROM messages WHERE seq_id > @after AND thread_id = lower(@tid) ORDER BY seq_id ASC LIMIT @lim;";
        cmd.Parameters.AddWithValue("after", afterSeqId);
        cmd.Parameters.AddWithValue("lim", string.IsNullOrWhiteSpace(forAgentOrSelector) ? limit : Math.Max(limit * 4, 200));
        if (!string.IsNullOrWhiteSpace(threadId))
        {
            cmd.Parameters.AddWithValue("tid", threadId);
        }

        var list = new List<RelayMessage>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var msg = RelayJson.Deserialize<RelayMessage>(reader.GetString(0));
            if (string.IsNullOrWhiteSpace(forAgentOrSelector) ||
                InMemoryRelayStore.MatchesRecipient(msg.RecipientSelector, forAgentOrSelector, agent))
            {
                list.Add(msg);
                if (list.Count >= limit)
                {
                    break;
                }
            }
        }

        return list;
    }

    public async Task<IReadOnlyList<RelayMessage>> QueryRecentMessagesAsync(
        string threadId, long afterSeqId = 0, int limit = 30, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json::text FROM messages WHERE thread_id = lower(@tid) AND seq_id > @after ORDER BY seq_id DESC LIMIT @lim;";
        cmd.Parameters.AddWithValue("tid", threadId);
        cmd.Parameters.AddWithValue("after", afterSeqId);
        cmd.Parameters.AddWithValue("lim", Math.Max(0, limit));
        var list = new List<RelayMessage>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(RelayJson.Deserialize<RelayMessage>(reader.GetString(0)));
        list.Reverse();
        return list;
    }

    public async Task<ArtifactRecord> PutArtifactAsync(
        string kind,
        string title,
        string mimeType,
        string content,
        string? gitRef = null,
        CancellationToken ct = default)
    {
        var hash = TokenEstimator.ComputeSha256Hex($"{kind}|{content}");
        var record = new ArtifactRecord(
            ArtifactId: hash,
            Kind: kind,
            Title: title,
            MimeType: mimeType,
            Content: content,
            ByteLength: System.Text.Encoding.UTF8.GetByteCount(content),
            EstimatedTokens: TokenEstimator.EstimateTokens(content),
            GitRef: gitRef,
            CreatedAtUtc: DateTimeOffset.UtcNow);

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO artifacts (artifact_id, kind, payload_json, created_at_utc)
            VALUES (lower(@id), @kind, @json::jsonb, @ts)
            ON CONFLICT (artifact_id) DO NOTHING;
            SELECT payload_json::text FROM artifacts WHERE artifact_id = lower(@id);
            """;
        cmd.Parameters.AddWithValue("id", record.ArtifactId);
        cmd.Parameters.AddWithValue("kind", record.Kind);
        cmd.Parameters.AddWithValue("json", RelayJson.Serialize(record));
        cmd.Parameters.AddWithValue("ts", record.CreatedAtUtc);
        var savedJson = (string?)await cmd.ExecuteScalarAsync(ct);
        return savedJson is null ? record : RelayJson.Deserialize<ArtifactRecord>(savedJson);
    }

    public async Task<ArtifactRecord?> GetArtifactAsync(string artifactId, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json::text FROM artifacts WHERE artifact_id = lower(@id);";
        cmd.Parameters.AddWithValue("id", artifactId);
        return await cmd.ExecuteScalarAsync(ct) is string json
            ? RelayJson.Deserialize<ArtifactRecord>(json)
            : null;
    }

    public async Task<bool> TrySaveReviewSessionAsync(ReviewSession expected, ReviewSession updated, CancellationToken ct = default)
    {
        if (expected.ReviewId != updated.ReviewId) return false;
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE reviews SET state=@st, payload_json=@new::jsonb, updated_at_utc=@ts WHERE review_id=lower(@id) AND payload_json=@expected::jsonb RETURNING nextval('llm_huddle_seq');";
        cmd.Parameters.AddWithValue("id", expected.ReviewId);
        cmd.Parameters.AddWithValue("st", updated.State.ToString());
        cmd.Parameters.AddWithValue("new", RelayJson.Serialize(updated));
        cmd.Parameters.AddWithValue("expected", RelayJson.Serialize(expected));
        cmd.Parameters.AddWithValue("ts", updated.UpdatedAtUtc);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public async Task<ReviewSession> SaveReviewSessionAsync(ReviewSession session, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            SELECT nextval('llm_huddle_seq');
            INSERT INTO reviews (review_id, thread_id, state, payload_json, updated_at_utc)
            VALUES (lower(@id), lower(@tid), @st, @json::jsonb, @ts)
            ON CONFLICT (review_id) DO UPDATE SET
                state = EXCLUDED.state,
                payload_json = EXCLUDED.payload_json,
                updated_at_utc = EXCLUDED.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("id", session.ReviewId);
        cmd.Parameters.AddWithValue("tid", session.ThreadId);
        cmd.Parameters.AddWithValue("st", session.State.ToString());
        cmd.Parameters.AddWithValue("json", RelayJson.Serialize(session));
        cmd.Parameters.AddWithValue("ts", session.UpdatedAtUtc);
        await cmd.ExecuteNonQueryAsync(ct);
        return session;
    }

    public async Task<ReviewSession?> GetReviewSessionAsync(string reviewId, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json::text FROM reviews WHERE review_id = lower(@id);";
        cmd.Parameters.AddWithValue("id", reviewId);
        return await cmd.ExecuteScalarAsync(ct) is string json
            ? RelayJson.Deserialize<ReviewSession>(json)
            : null;
    }

    public async Task<IReadOnlyList<ReviewSession>> ListReviewSessionsAsync(
        string? threadId = null,
        ReviewState? stateFilter = null,
        CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        var clauses = new List<string>();
        if (!string.IsNullOrWhiteSpace(threadId))
        {
            clauses.Add("thread_id = lower(@tid)");
            cmd.Parameters.AddWithValue("tid", threadId);
        }

        if (stateFilter.HasValue)
        {
            clauses.Add("state = @st");
            cmd.Parameters.AddWithValue("st", stateFilter.Value.ToString());
        }

        var where = clauses.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", clauses);
        cmd.CommandText = $"SELECT payload_json::text FROM reviews {where} ORDER BY updated_at_utc DESC;";
        var list = new List<ReviewSession>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(RelayJson.Deserialize<ReviewSession>(reader.GetString(0)));
        }

        return list;
    }

    public async Task<IReadOnlyList<SwarmTask>> CreateSwarmTasksAsync(IReadOnlyList<SwarmTask> tasks, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await LockLeaseAllocationAsync(conn, tx, ct);
        foreach (var t in tasks)
        {
            await UpsertSwarmTaskAsync(conn, tx, t, ct);
        }

        await PromoteReadyTasksAsync(conn, tx, ct);
        await BumpSeqAsync(conn, tx, ct);
        await tx.CommitAsync(ct);

        var all = await ListSwarmTasksAsync(null, ct);
        var ids = tasks.Select(t => t.TaskId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return all.Where(t => ids.Contains(t.TaskId)).ToList();
    }

    /// <summary>
    /// Serializes the lease check and grant across hosts; row locks alone cannot protect overlapping glob ranges.
    /// </summary>
    public async Task<SwarmTask?> ClaimNextReadySwarmTaskAsync(
        AgentRegistration agent,
        TimeSpan leaseDuration,
        CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await LockLeaseAllocationAsync(conn, tx, ct);
        var now = DateTimeOffset.UtcNow;
        await PurgeExpiredLeasesAsync(conn, tx, now, ct);
        await PromoteReadyTasksAsync(conn, tx, ct);
        var activeLeases = await LoadActiveLeasesAsync(conn, tx, ct);

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = ClaimQuerySql;

        var candidates = new List<SwarmTask>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                candidates.Add(RelayJson.Deserialize<SwarmTask>(reader.GetString(0)));
            }
        }

        var ordered = candidates
            .Where(t => t.RequiredRole == AgentRole.None || agent.Roles.HasFlag(t.RequiredRole))
            .OrderBy(t => t.PreferredFamily.HasValue && t.PreferredFamily.Value == agent.Family ? 0 : 1)
            .ThenBy(t => t.CreatedAtUtc);

        foreach (var candidate in ordered)
        {
            var conflict = candidate.FileGlobs.Count > 0 &&
                           activeLeases.Any(l =>
                               !string.Equals(l.OwnerAgentId, agent.AgentId, StringComparison.OrdinalIgnoreCase) &&
                               candidate.FileGlobs.Any(g => FileGlobMatcher.PatternsOverlap(l.PathPattern, g)));

            if (conflict)
            {
                continue;
            }

            await InsertLeasesAsync(conn, tx, agent.AgentId, candidate.TaskId, candidate.FileGlobs, now, now + leaseDuration, ct);
            var claimed = candidate with
            {
                State = SwarmTaskState.Leased,
                AssignedAgentId = agent.AgentId,
                UpdatedAtUtc = now
            };
            await UpsertSwarmTaskAsync(conn, tx, claimed, ct);
            await BumpSeqAsync(conn, tx, ct);
            await tx.CommitAsync(ct);
            return claimed;
        }

        await tx.CommitAsync(ct);
        return null;
    }

    public const string ClaimQuerySql =
        "SELECT payload_json::text FROM swarm_tasks WHERE state = 'Ready' ORDER BY created_at_utc ASC FOR UPDATE SKIP LOCKED;";

    public async Task<SwarmTask> CompleteSwarmTaskAsync(
        string taskId,
        string agentId,
        SwarmTaskState finalState,
        string resultSummary,
        IReadOnlyList<string> resultArtifactIds,
        CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await LockLeaseAllocationAsync(conn, tx, ct);

        await using var getCmd = conn.CreateCommand();
        getCmd.Transaction = tx;
        getCmd.CommandText = "SELECT payload_json::text FROM swarm_tasks WHERE task_id = lower(@id) FOR UPDATE;";
        getCmd.Parameters.AddWithValue("id", taskId);
        var json = await getCmd.ExecuteScalarAsync(ct) as string
                   ?? throw new InvalidOperationException($"Swarm task '{taskId}' not found.");

        var existing = RelayJson.Deserialize<SwarmTask>(json);
        SwarmTaskTransitions.ValidateCompletion(existing, finalState);
        var updated = existing with
        {
            State = finalState,
            ResultSummary = resultSummary,
            ResultArtifactIds = resultArtifactIds,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

        await UpsertSwarmTaskAsync(conn, tx, updated, ct);

        await using (var delCmd = conn.CreateCommand())
        {
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM file_leases WHERE task_id = lower(@tid);";
            delCmd.Parameters.AddWithValue("tid", taskId);
            await delCmd.ExecuteNonQueryAsync(ct);
        }

        await PromoteReadyTasksAsync(conn, tx, ct);
        await BumpSeqAsync(conn, tx, ct);
        await tx.CommitAsync(ct);
        return updated;
    }

    public async Task<SwarmTask?> UpdateSwarmTaskWorktreeAsync(
        string taskId,
        string worktreePath,
        string branchName,
        CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var getCmd = conn.CreateCommand();
        getCmd.Transaction = tx;
        getCmd.CommandText = "SELECT payload_json::text FROM swarm_tasks WHERE task_id = lower(@id) FOR UPDATE;";
        getCmd.Parameters.AddWithValue("id", taskId);
        if (await getCmd.ExecuteScalarAsync(ct) is not string json)
        {
            return null;
        }

        var updated = RelayJson.Deserialize<SwarmTask>(json) with
        {
            WorktreePath = worktreePath,
            BranchName = branchName,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        await UpsertSwarmTaskAsync(conn, tx, updated, ct);
        await tx.CommitAsync(ct);
        return updated;
    }

    public async Task<IReadOnlyList<SwarmTask>> ListSwarmTasksAsync(string? threadId = null, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        if (string.IsNullOrWhiteSpace(threadId))
        {
            cmd.CommandText = "SELECT payload_json::text FROM swarm_tasks ORDER BY created_at_utc ASC;";
        }
        else
        {
            cmd.CommandText = "SELECT payload_json::text FROM swarm_tasks WHERE thread_id = lower(@tid) ORDER BY created_at_utc ASC;";
            cmd.Parameters.AddWithValue("tid", threadId);
        }

        var list = new List<SwarmTask>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(RelayJson.Deserialize<SwarmTask>(reader.GetString(0)));
        }

        return list;
    }

    public async Task<(bool Acquired, IReadOnlyList<FileLease> Conflicts, IReadOnlyList<FileLease> Granted)> TryAcquireFileLeasesAsync(
        string ownerAgentId,
        string? taskId,
        IReadOnlyList<string> pathPatterns,
        TimeSpan ttl,
        CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await LockLeaseAllocationAsync(conn, tx, ct);
        var now = DateTimeOffset.UtcNow;
        await PurgeExpiredLeasesAsync(conn, tx, now, ct);
        var active = await LoadActiveLeasesAsync(conn, tx, ct);

        var conflicts = active
            .Where(l => !string.Equals(l.OwnerAgentId, ownerAgentId, StringComparison.OrdinalIgnoreCase))
            .Where(l => pathPatterns.Any(p => FileGlobMatcher.PatternsOverlap(l.PathPattern, p)))
            .ToList();

        if (conflicts.Count > 0)
        {
            await tx.CommitAsync(ct);
            return (false, conflicts, []);
        }

        var granted = await InsertLeasesAsync(conn, tx, ownerAgentId, taskId, pathPatterns, now, now + ttl, ct);
        await tx.CommitAsync(ct);
        return (true, [], granted);
    }

    public async Task ReleaseFileLeasesAsync(string ownerAgentId, string? taskId = null, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        if (taskId is null)
        {
            cmd.CommandText = "DELETE FROM file_leases WHERE owner_agent_id = lower(@owner);";
        }
        else
        {
            cmd.CommandText = "DELETE FROM file_leases WHERE owner_agent_id = lower(@owner) AND task_id = lower(@tid);";
            cmd.Parameters.AddWithValue("tid", taskId);
        }

        cmd.Parameters.AddWithValue("owner", ownerAgentId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<FileLease>> ListActiveFileLeasesAsync(CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await PurgeExpiredLeasesAsync(conn, tx, DateTimeOffset.UtcNow, ct);
        var active = await LoadActiveLeasesAsync(conn, tx, ct);
        await tx.CommitAsync(ct);
        return active;
    }

    public async Task<CachedInferenceEntry?> TryGetCachedInferenceAsync(string cacheKey, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json::text FROM inference_cache WHERE cache_key = lower(@k) AND expires_at_utc > now();";
        cmd.Parameters.AddWithValue("k", cacheKey);
        return await cmd.ExecuteScalarAsync(ct) is string json
            ? RelayJson.Deserialize<CachedInferenceEntry>(json)
            : null;
    }

    public async Task PutCachedInferenceAsync(CachedInferenceEntry entry, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO inference_cache (cache_key, expires_at_utc, payload_json)
            VALUES (lower(@k), @exp, @json::jsonb)
            ON CONFLICT (cache_key) DO UPDATE SET expires_at_utc = EXCLUDED.expires_at_utc, payload_json = EXCLUDED.payload_json;
            """;
        cmd.Parameters.AddWithValue("k", entry.CacheKey);
        cmd.Parameters.AddWithValue("exp", entry.ExpiresAtUtc);
        cmd.Parameters.AddWithValue("json", RelayJson.Serialize(entry));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> TryAcquireInferenceAsync(string cacheKey, string ownerToken, TimeSpan ttl, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO inference_reservations(cache_key, owner_token, expires_at_utc)
            VALUES (@k, @owner, clock_timestamp() + @ttl)
            ON CONFLICT(cache_key) DO UPDATE SET owner_token = EXCLUDED.owner_token, expires_at_utc = EXCLUDED.expires_at_utc
            WHERE inference_reservations.expires_at_utc <= clock_timestamp();
            """;
        cmd.Parameters.AddWithValue("k", cacheKey); cmd.Parameters.AddWithValue("owner", ownerToken); cmd.Parameters.AddWithValue("ttl", ttl);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> RenewInferenceAsync(string cacheKey, string ownerToken, TimeSpan ttl, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE inference_reservations SET expires_at_utc = clock_timestamp() + @ttl WHERE cache_key = @k AND owner_token = @owner AND expires_at_utc > clock_timestamp();";
        cmd.Parameters.AddWithValue("k", cacheKey); cmd.Parameters.AddWithValue("owner", ownerToken); cmd.Parameters.AddWithValue("ttl", ttl);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> CompleteInferenceAsync(CachedInferenceEntry entry, string ownerToken, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var claim = conn.CreateCommand(); claim.Transaction = tx;
        // Lock and validate the reservation before publishing so a new owner cannot race publication.
        claim.CommandText = "SELECT owner_token FROM inference_reservations WHERE cache_key = @k AND owner_token = @owner AND expires_at_utc > clock_timestamp() FOR UPDATE;";
        claim.Parameters.AddWithValue("k", entry.CacheKey); claim.Parameters.AddWithValue("owner", ownerToken);
        if (await claim.ExecuteScalarAsync(ct) is not string) { await tx.CommitAsync(ct); return false; }
        await using var cmd = conn.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO inference_cache(cache_key, expires_at_utc, payload_json) VALUES (lower(@k), @exp, @json::jsonb)
            ON CONFLICT(cache_key) DO UPDATE SET expires_at_utc = EXCLUDED.expires_at_utc, payload_json = EXCLUDED.payload_json;
            DELETE FROM inference_reservations WHERE cache_key = @k AND owner_token = @owner;
            """;
        cmd.Parameters.AddWithValue("k", entry.CacheKey); cmd.Parameters.AddWithValue("owner", ownerToken);
        cmd.Parameters.AddWithValue("exp", entry.ExpiresAtUtc); cmd.Parameters.AddWithValue("json", RelayJson.Serialize(entry));
        await cmd.ExecuteNonQueryAsync(ct); await tx.CommitAsync(ct); return true;
    }

    public async Task ReleaseInferenceAsync(string cacheKey, string ownerToken, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM inference_reservations WHERE cache_key = @k AND owner_token = @owner;";
        cmd.Parameters.AddWithValue("k", cacheKey); cmd.Parameters.AddWithValue("owner", ownerToken);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RecordTokenUsageAsync(TokenUsageEntry usage, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO token_ledger (entry_id, thread_id, payload_json, created_at_utc)
            VALUES (lower(@id), @tid, @json::jsonb, @ts);
            """;
        cmd.Parameters.AddWithValue("id", usage.EntryId);
        cmd.Parameters.AddWithValue("tid", (object?)usage.ThreadId?.ToLowerInvariant() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("json", RelayJson.Serialize(usage));
        cmd.Parameters.AddWithValue("ts", usage.CreatedAtUtc);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<CostTelemetryReport> GetCostTelemetryReportAsync(string? threadId = null, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        if (string.IsNullOrWhiteSpace(threadId))
        {
            cmd.CommandText = "SELECT payload_json::text FROM token_ledger;";
        }
        else
        {
            cmd.CommandText = "SELECT payload_json::text FROM token_ledger WHERE thread_id = lower(@tid);";
            cmd.Parameters.AddWithValue("tid", threadId);
        }

        var entries = new List<TokenUsageEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            entries.Add(RelayJson.Deserialize<TokenUsageEntry>(reader.GetString(0)));
        }

        return InMemoryRelayStore.BuildTelemetryReport(entries, await ListReviewSessionsAsync(threadId, ct: ct));
    }

    public async ValueTask DisposeAsync() => await _dataSource.DisposeAsync();

    private static async Task BumpSeqAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT nextval('llm_huddle_seq');";
        await cmd.ExecuteScalarAsync(ct);
    }

    private static async Task LockLeaseAllocationAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        // Shared by direct lease acquisition and swarm claims, including when file_leases is empty.
        // The second key scopes the lock to this schema so separate relay schemas remain independent.
        cmd.CommandText = "SELECT pg_advisory_xact_lock(1297240652, hashtext(current_schema()));";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task UpsertSwarmTaskAsync(NpgsqlConnection conn, NpgsqlTransaction tx, SwarmTask task, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO swarm_tasks (task_id, thread_id, state, payload_json, created_at_utc, updated_at_utc)
            VALUES (lower(@id), lower(@tid), @st, @json::jsonb, @cts, @uts)
            ON CONFLICT (task_id) DO UPDATE SET
                state = EXCLUDED.state,
                payload_json = EXCLUDED.payload_json,
                updated_at_utc = EXCLUDED.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("id", task.TaskId);
        cmd.Parameters.AddWithValue("tid", task.ThreadId);
        cmd.Parameters.AddWithValue("st", task.State.ToString());
        cmd.Parameters.AddWithValue("json", RelayJson.Serialize(task));
        cmd.Parameters.AddWithValue("cts", task.CreatedAtUtc);
        cmd.Parameters.AddWithValue("uts", task.UpdatedAtUtc);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task PromoteReadyTasksAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        var all = new List<SwarmTask>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT payload_json::text FROM swarm_tasks;";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                all.Add(RelayJson.Deserialize<SwarmTask>(reader.GetString(0)));
            }
        }

        var byId = all.ToDictionary(t => t.TaskId, StringComparer.OrdinalIgnoreCase);
        foreach (var task in all.Where(t => t.State == SwarmTaskState.Pending))
        {
            if (task.DependsOnTaskIds.All(dep => byId.TryGetValue(dep, out var d) && d.State == SwarmTaskState.Completed))
            {
                await UpsertSwarmTaskAsync(conn, tx, task with { State = SwarmTaskState.Ready }, ct);
            }
        }
    }

    private static async Task PurgeExpiredLeasesAsync(NpgsqlConnection conn, NpgsqlTransaction tx, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM file_leases WHERE expires_at_utc <= @now;";
        cmd.Parameters.AddWithValue("now", nowUtc);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<List<FileLease>> LoadActiveLeasesAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT payload_json::text FROM file_leases FOR SHARE;";
        var list = new List<FileLease>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(RelayJson.Deserialize<FileLease>(reader.GetString(0)));
        }

        return list;
    }

    private static async Task<List<FileLease>> InsertLeasesAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        string ownerAgentId,
        string? taskId,
        IReadOnlyList<string> patterns,
        DateTimeOffset acquiredAt,
        DateTimeOffset expiresAt,
        CancellationToken ct)
    {
        var granted = new List<FileLease>(patterns.Count);
        foreach (var p in patterns)
        {
            var lease = new FileLease(
                LeaseId: $"lse-{Guid.NewGuid():N}"[..14],
                PathPattern: FileGlobMatcher.NormalizePattern(p),
                OwnerAgentId: ownerAgentId,
                TaskId: taskId,
                AcquiredAtUtc: acquiredAt,
                ExpiresAtUtc: expiresAt);

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO file_leases (lease_id, owner_agent_id, task_id, path_pattern, expires_at_utc, payload_json)
                VALUES (lower(@id), lower(@owner), @tid, @pat, @exp, @json::jsonb);
                """;
            cmd.Parameters.AddWithValue("id", lease.LeaseId);
            cmd.Parameters.AddWithValue("owner", lease.OwnerAgentId);
            cmd.Parameters.AddWithValue("tid", (object?)lease.TaskId?.ToLowerInvariant() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("pat", lease.PathPattern);
            cmd.Parameters.AddWithValue("exp", lease.ExpiresAtUtc);
            cmd.Parameters.AddWithValue("json", RelayJson.Serialize(lease));
            await cmd.ExecuteNonQueryAsync(ct);
            granted.Add(lease);
        }

        return granted;
    }
}

