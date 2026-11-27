using Microsoft.Data.Sqlite;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Persistence.InMemory;

namespace LlmHuddle.Infrastructure.Persistence.Sqlite;

public sealed class SqliteRelayEventNotifier : IRelayEventNotifier
{
    private readonly string _signalFilePath;
    private readonly string _connectionString;
    private readonly FileSystemWatcher? _watcher;
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);

    public SqliteRelayEventNotifier(string dbFilePath)
    {
        var fullDbPath = Path.GetFullPath(dbFilePath);
        var dir = Path.GetDirectoryName(fullDbPath) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(dir);
        _signalFilePath = fullDbPath + ".signal";
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullDbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        }.ToString();

        try
        {
            _watcher = new FileSystemWatcher(dir, Path.GetFileName(_signalFilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            _watcher.Changed += OnWatcherTriggered;
            _watcher.Created += OnWatcherTriggered;
        }
        catch
        {
            _watcher = null;
        }
    }

    public async Task PublishAsync(RelayBusEvent busEvent, CancellationToken ct = default)
    {
        try
        {
            var payload = System.Text.Encoding.UTF8.GetBytes($"{busEvent.SeqId}:{busEvent.EventType}:{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
            await using var fs = new FileStream(_signalFilePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            await fs.WriteAsync(payload, ct);
            await fs.FlushAsync(ct);
        }
        catch
        {
            // Best-effort cross-process wakeup pulse; polling fallback guarantees liveness
        }

        ReleaseWaiters();
    }

    public async Task<bool> WaitForSignalAsync(long knownSeqId, TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await ReadSeqSafeAsync(ct) > knownSeqId)
            {
                return true;
            }

            var step = deadline - DateTimeOffset.UtcNow;
            if (step <= TimeSpan.Zero)
            {
                break;
            }

            var waitSlice = step < TimeSpan.FromMilliseconds(200) ? step : TimeSpan.FromMilliseconds(200);
            try
            {
                await _signal.WaitAsync(waitSlice, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Slice elapsed
            }

            if (await ReadSeqSafeAsync(ct) > knownSeqId)
            {
                return true;
            }
        }

        return false;
    }

    public ValueTask DisposeAsync()
    {
        _watcher?.Dispose();
        _signal.Dispose();
        return ValueTask.CompletedTask;
    }

    private void OnWatcherTriggered(object sender, FileSystemEventArgs e) => ReleaseWaiters();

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
            // Ignore semaphore full race
        }
    }

    private async Task<long> ReadSeqSafeAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT current_seq FROM bus_meta WHERE id = 1;";
            var val = await cmd.ExecuteScalarAsync(ct);
            return val is long l ? l : Convert.ToInt64(val ?? 0L);
        }
        catch
        {
            return knownFallback();
        }

        static long knownFallback() => 0L;
    }
}

public sealed class SqliteRelayStore : IRelayStore, IReviewSessionCompareExchange, IInferenceCacheCoordinator
{
    private readonly string _dbFilePath;
    private readonly string _connectionString;

    public SqliteRelayStore(string dbFilePath)
    {
        _dbFilePath = Path.GetFullPath(dbFilePath);
        var dir = Path.GetDirectoryName(_dbFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbFilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 10
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await ExecuteWithBusyRetryAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA foreign_keys = ON;
                PRAGMA busy_timeout = 5000;

                CREATE TABLE IF NOT EXISTS bus_meta (
                    id INTEGER PRIMARY KEY CHECK (id = 1),
                    current_seq INTEGER NOT NULL
                );
                INSERT OR IGNORE INTO bus_meta (id, current_seq) VALUES (1, 0);

                CREATE TABLE IF NOT EXISTS agents (
                    agent_id TEXT PRIMARY KEY COLLATE NOCASE,
                    payload_json TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS threads (
                    thread_id TEXT PRIMARY KEY COLLATE NOCASE,
                    payload_json TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS messages (
                    seq_id INTEGER PRIMARY KEY,
                    message_id TEXT NOT NULL,
                    thread_id TEXT NOT NULL COLLATE NOCASE,
                    recipient_selector TEXT NOT NULL,
                    payload_json TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_messages_thread_seq ON messages(thread_id, seq_id);

                CREATE TABLE IF NOT EXISTS artifacts (
                    artifact_id TEXT PRIMARY KEY COLLATE NOCASE,
                    kind TEXT NOT NULL,
                    payload_json TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS reviews (
                    review_id TEXT PRIMARY KEY COLLATE NOCASE,
                    thread_id TEXT NOT NULL COLLATE NOCASE,
                    state TEXT NOT NULL,
                    payload_json TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS swarm_tasks (
                    task_id TEXT PRIMARY KEY COLLATE NOCASE,
                    thread_id TEXT NOT NULL COLLATE NOCASE,
                    state TEXT NOT NULL,
                    payload_json TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS file_leases (
                    lease_id TEXT PRIMARY KEY COLLATE NOCASE,
                    owner_agent_id TEXT NOT NULL COLLATE NOCASE,
                    task_id TEXT NULL COLLATE NOCASE,
                    path_pattern TEXT NOT NULL,
                    expires_at_utc TEXT NOT NULL,
                    payload_json TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS inference_reservations (cache_key TEXT PRIMARY KEY, owner_token TEXT NOT NULL, expires_at_utc TEXT NOT NULL);

                CREATE TABLE IF NOT EXISTS inference_cache (
                    cache_key TEXT PRIMARY KEY COLLATE NOCASE,
                    expires_at_utc TEXT NOT NULL,
                    payload_json TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS token_ledger (
                    entry_id TEXT PRIMARY KEY COLLATE NOCASE,
                    thread_id TEXT NULL COLLATE NOCASE,
                    payload_json TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync(ct);
            return 0;
        }, ct);
    }

    public Task<long> GetLatestSequenceAsync(CancellationToken ct = default) =>
        ExecuteWithBusyRetryAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT current_seq FROM bus_meta WHERE id = 1;";
            var res = await cmd.ExecuteScalarAsync(ct);
            return Convert.ToInt64(res ?? 0L);
        }, ct);

    public Task<AgentRegistration> UpsertAgentAsync(AgentRegistration agent, CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            await BumpSequenceAsync(conn, tx, ct);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO agents (agent_id, payload_json, updated_at_utc)
                VALUES ($id, $json, $ts)
                ON CONFLICT(agent_id) DO UPDATE SET payload_json = excluded.payload_json, updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("$id", agent.AgentId);
            cmd.Parameters.AddWithValue("$json", RelayJson.Serialize(agent));
            cmd.Parameters.AddWithValue("$ts", agent.LastHeartbeatUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
            return agent;
        }, ct);

    public Task<IReadOnlyList<AgentRegistration>> ListAgentsAsync(CancellationToken ct = default) =>
        ExecuteWithBusyRetryAsync<IReadOnlyList<AgentRegistration>>(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload_json FROM agents ORDER BY agent_id;";
            var list = new List<AgentRegistration>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                list.Add(RelayJson.Deserialize<AgentRegistration>(reader.GetString(0)));
            }

            return list;
        }, ct);

    public Task MarkAgentRateLimitedAsync(string agentId, DateTimeOffset rateLimitedUntilUtc, CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            await using var getCmd = conn.CreateCommand();
            getCmd.Transaction = tx;
            getCmd.CommandText = "SELECT payload_json FROM agents WHERE agent_id = $id;";
            getCmd.Parameters.AddWithValue("$id", agentId);
            var json = await getCmd.ExecuteScalarAsync(ct) as string;
            if (json is not null)
            {
                var updated = RelayJson.Deserialize<AgentRegistration>(json) with
                {
                    RateLimitedUntilUtc = rateLimitedUntilUtc
                };
                await using var setCmd = conn.CreateCommand();
                setCmd.Transaction = tx;
                setCmd.CommandText = "UPDATE agents SET payload_json = $json, updated_at_utc = $ts WHERE agent_id = $id;";
                setCmd.Parameters.AddWithValue("$id", agentId);
                setCmd.Parameters.AddWithValue("$json", RelayJson.Serialize(updated));
                setCmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O"));
                await setCmd.ExecuteNonQueryAsync(ct);
            }

            return 0;
        }, ct);

    public Task<RelayThread> CreateOrUpdateThreadAsync(RelayThread thread, CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO threads (thread_id, payload_json, updated_at_utc)
                VALUES ($id, $json, $ts)
                ON CONFLICT(thread_id) DO UPDATE SET payload_json = excluded.payload_json, updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("$id", thread.ThreadId);
            cmd.Parameters.AddWithValue("$json", RelayJson.Serialize(thread));
            cmd.Parameters.AddWithValue("$ts", thread.UpdatedAtUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
            return thread;
        }, ct);

    public Task<RelayThread?> GetThreadAsync(string threadId, CancellationToken ct = default) =>
        ExecuteWithBusyRetryAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload_json FROM threads WHERE thread_id = $id;";
            cmd.Parameters.AddWithValue("$id", threadId);
            var json = await cmd.ExecuteScalarAsync(ct) as string;
            return json is null ? null : RelayJson.Deserialize<RelayThread>(json);
        }, ct);

    public Task<IReadOnlyList<RelayThread>> ListThreadsAsync(int limit = 50, CancellationToken ct = default) =>
        ExecuteWithBusyRetryAsync<IReadOnlyList<RelayThread>>(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload_json FROM threads ORDER BY updated_at_utc DESC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$lim", limit);
            var list = new List<RelayThread>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                list.Add(RelayJson.Deserialize<RelayThread>(reader.GetString(0)));
            }

            return list;
        }, ct);

    public Task<RelayMessage> AppendMessageAsync(RelayMessage message, CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            var seq = await BumpSequenceAsync(conn, tx, ct);
            var persisted = message with { SeqId = seq };
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO messages (seq_id, message_id, thread_id, recipient_selector, payload_json, created_at_utc)
                VALUES ($seq, $mid, $tid, $sel, $json, $ts);
                """;
            cmd.Parameters.AddWithValue("$seq", persisted.SeqId);
            cmd.Parameters.AddWithValue("$mid", persisted.MessageId);
            cmd.Parameters.AddWithValue("$tid", persisted.ThreadId);
            cmd.Parameters.AddWithValue("$sel", persisted.RecipientSelector);
            cmd.Parameters.AddWithValue("$json", RelayJson.Serialize(persisted));
            cmd.Parameters.AddWithValue("$ts", persisted.CreatedAtUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
            return persisted;
        }, ct);

    public Task<IReadOnlyList<RelayMessage>> QueryMessagesAsync(
        string? threadId = null,
        string? forAgentOrSelector = null,
        long afterSeqId = 0,
        int limit = 100,
        CancellationToken ct = default) =>
        ExecuteWithBusyRetryAsync<IReadOnlyList<RelayMessage>>(async conn =>
        {
            AgentRegistration? agent = null;
            if (!string.IsNullOrWhiteSpace(forAgentOrSelector))
            {
                await using var agentCmd = conn.CreateCommand();
                agentCmd.CommandText = "SELECT payload_json FROM agents WHERE agent_id = $id;";
                agentCmd.Parameters.AddWithValue("$id", forAgentOrSelector);
                if (await agentCmd.ExecuteScalarAsync(ct) is string agentJson)
                {
                    agent = RelayJson.Deserialize<AgentRegistration>(agentJson);
                }
            }

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = string.IsNullOrWhiteSpace(threadId)
                ? "SELECT payload_json FROM messages WHERE seq_id > $after ORDER BY seq_id ASC LIMIT $lim;"
                : "SELECT payload_json FROM messages WHERE seq_id > $after AND thread_id = $tid ORDER BY seq_id ASC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$after", afterSeqId);
            cmd.Parameters.AddWithValue("$lim", string.IsNullOrWhiteSpace(forAgentOrSelector) ? limit : Math.Max(limit * 4, 200));
            if (!string.IsNullOrWhiteSpace(threadId))
            {
                cmd.Parameters.AddWithValue("$tid", threadId);
            }

            var results = new List<RelayMessage>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var msg = RelayJson.Deserialize<RelayMessage>(reader.GetString(0));
                if (string.IsNullOrWhiteSpace(forAgentOrSelector) ||
                    InMemoryRelayStore.MatchesRecipient(msg.RecipientSelector, forAgentOrSelector, agent))
                {
                    results.Add(msg);
                    if (results.Count >= limit)
                    {
                        break;
                    }
                }
            }

            return results;
        }, ct);

    public Task<IReadOnlyList<RelayMessage>> QueryRecentMessagesAsync(
        string threadId, long afterSeqId = 0, int limit = 30, CancellationToken ct = default) =>
        ExecuteWithBusyRetryAsync<IReadOnlyList<RelayMessage>>(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload_json FROM messages WHERE thread_id = $tid AND seq_id > $after ORDER BY seq_id DESC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$tid", threadId);
            cmd.Parameters.AddWithValue("$after", afterSeqId);
            cmd.Parameters.AddWithValue("$lim", Math.Max(0, limit));
            var list = new List<RelayMessage>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) list.Add(RelayJson.Deserialize<RelayMessage>(reader.GetString(0)));
            list.Reverse();
            return list;
        }, ct);

    public Task<ArtifactRecord> PutArtifactAsync(
        string kind,
        string title,
        string mimeType,
        string content,
        string? gitRef = null,
        CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            var hash = TokenEstimator.ComputeSha256Hex($"{kind}|{content}");
            await using var checkCmd = conn.CreateCommand();
            checkCmd.Transaction = tx;
            checkCmd.CommandText = "SELECT payload_json FROM artifacts WHERE artifact_id = $id;";
            checkCmd.Parameters.AddWithValue("$id", hash);
            if (await checkCmd.ExecuteScalarAsync(ct) is string existingJson)
            {
                return RelayJson.Deserialize<ArtifactRecord>(existingJson);
            }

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

            await using var insCmd = conn.CreateCommand();
            insCmd.Transaction = tx;
            insCmd.CommandText =
                """
                INSERT INTO artifacts (artifact_id, kind, payload_json, created_at_utc)
                VALUES ($id, $kind, $json, $ts);
                """;
            insCmd.Parameters.AddWithValue("$id", record.ArtifactId);
            insCmd.Parameters.AddWithValue("$kind", record.Kind);
            insCmd.Parameters.AddWithValue("$json", RelayJson.Serialize(record));
            insCmd.Parameters.AddWithValue("$ts", record.CreatedAtUtc.ToString("O"));
            await insCmd.ExecuteNonQueryAsync(ct);
            return record;
        }, ct);

    public Task<ArtifactRecord?> GetArtifactAsync(string artifactId, CancellationToken ct = default) =>
        ExecuteWithBusyRetryAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload_json FROM artifacts WHERE artifact_id = $id;";
            cmd.Parameters.AddWithValue("$id", artifactId);
            var json = await cmd.ExecuteScalarAsync(ct) as string;
            return json is null ? null : RelayJson.Deserialize<ArtifactRecord>(json);
        }, ct);

    public Task<bool> TrySaveReviewSessionAsync(ReviewSession expected, ReviewSession updated, CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            if (expected.ReviewId != updated.ReviewId) return false;
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE reviews SET state=$st, payload_json=$new, updated_at_utc=$ts WHERE review_id=$id AND payload_json=$expected;";
            cmd.Parameters.AddWithValue("$id", expected.ReviewId);
            cmd.Parameters.AddWithValue("$st", updated.State.ToString());
            cmd.Parameters.AddWithValue("$new", RelayJson.Serialize(updated));
            cmd.Parameters.AddWithValue("$expected", RelayJson.Serialize(expected));
            cmd.Parameters.AddWithValue("$ts", updated.UpdatedAtUtc.ToString("O"));
            if (await cmd.ExecuteNonQueryAsync(ct) != 1) return false;
            await BumpSequenceAsync(conn, tx, ct);
            return true;
        }, ct);

    public Task<ReviewSession> SaveReviewSessionAsync(ReviewSession session, CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            await BumpSequenceAsync(conn, tx, ct);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO reviews (review_id, thread_id, state, payload_json, updated_at_utc)
                VALUES ($id, $tid, $st, $json, $ts)
                ON CONFLICT(review_id) DO UPDATE SET
                    state = excluded.state,
                    payload_json = excluded.payload_json,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("$id", session.ReviewId);
            cmd.Parameters.AddWithValue("$tid", session.ThreadId);
            cmd.Parameters.AddWithValue("$st", session.State.ToString());
            cmd.Parameters.AddWithValue("$json", RelayJson.Serialize(session));
            cmd.Parameters.AddWithValue("$ts", session.UpdatedAtUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
            return session;
        }, ct);

    public Task<ReviewSession?> GetReviewSessionAsync(string reviewId, CancellationToken ct = default) =>
        ExecuteWithBusyRetryAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload_json FROM reviews WHERE review_id = $id;";
            cmd.Parameters.AddWithValue("$id", reviewId);
            var json = await cmd.ExecuteScalarAsync(ct) as string;
            return json is null ? null : RelayJson.Deserialize<ReviewSession>(json);
        }, ct);

    public Task<IReadOnlyList<ReviewSession>> ListReviewSessionsAsync(
        string? threadId = null,
        ReviewState? stateFilter = null,
        CancellationToken ct = default) =>
        ExecuteWithBusyRetryAsync<IReadOnlyList<ReviewSession>>(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            var clauses = new List<string>();
            if (!string.IsNullOrWhiteSpace(threadId))
            {
                clauses.Add("thread_id = $tid");
                cmd.Parameters.AddWithValue("$tid", threadId);
            }

            if (stateFilter.HasValue)
            {
                clauses.Add("state = $st");
                cmd.Parameters.AddWithValue("$st", stateFilter.Value.ToString());
            }

            var where = clauses.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", clauses);
            cmd.CommandText = $"SELECT payload_json FROM reviews {where} ORDER BY updated_at_utc DESC;";
            var list = new List<ReviewSession>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                list.Add(RelayJson.Deserialize<ReviewSession>(reader.GetString(0)));
            }

            return list;
        }, ct);

    public Task<IReadOnlyList<SwarmTask>> CreateSwarmTasksAsync(IReadOnlyList<SwarmTask> tasks, CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync<IReadOnlyList<SwarmTask>>(async (conn, tx) =>
        {
            await BumpSequenceAsync(conn, tx, ct);
            foreach (var t in tasks)
            {
                await UpsertSwarmTaskRowAsync(conn, tx, t, ct);
            }

            var all = await LoadAllSwarmTasksAsync(conn, tx, null, ct);
            await RefreshReadySwarmTasksAsync(conn, tx, all, ct);
            var refreshed = await LoadAllSwarmTasksAsync(conn, tx, null, ct);
            var createdIds = tasks.Select(t => t.TaskId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return refreshed.Where(t => createdIds.Contains(t.TaskId)).ToList();
        }, ct);

    public Task<SwarmTask?> ClaimNextReadySwarmTaskAsync(
        AgentRegistration agent,
        TimeSpan leaseDuration,
        CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            var now = DateTimeOffset.UtcNow;
            await PurgeExpiredLeasesAsync(conn, tx, now, ct);

            var allTasks = await LoadAllSwarmTasksAsync(conn, tx, null, ct);
            allTasks = await RefreshReadySwarmTasksAsync(conn, tx, allTasks, ct);
            var activeLeases = await LoadActiveLeasesAsync(conn, tx, ct);

            var candidates = allTasks
                .Where(t => t.State == SwarmTaskState.Ready)
                .Where(t => t.RequiredRole == AgentRole.None || agent.Roles.HasFlag(t.RequiredRole))
                .OrderBy(t => t.PreferredFamily.HasValue && t.PreferredFamily.Value == agent.Family ? 0 : 1)
                .ThenBy(t => t.CreatedAtUtc)
                .ToList();

            foreach (var candidate in candidates)
            {
                var hasConflict = candidate.FileGlobs.Count > 0 &&
                                  activeLeases.Any(l =>
                                      !string.Equals(l.OwnerAgentId, agent.AgentId, StringComparison.OrdinalIgnoreCase) &&
                                      candidate.FileGlobs.Any(g => FileGlobMatcher.PatternsOverlap(l.PathPattern, g)));

                if (hasConflict)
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
                await UpsertSwarmTaskRowAsync(conn, tx, claimed, ct);
                await BumpSequenceAsync(conn, tx, ct);
                return claimed;
            }

            return null;
        }, ct);

    public Task<SwarmTask> CompleteSwarmTaskAsync(
        string taskId,
        string agentId,
        SwarmTaskState finalState,
        string resultSummary,
        IReadOnlyList<string> resultArtifactIds,
        CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            var all = await LoadAllSwarmTasksAsync(conn, tx, null, ct);
            var existing = all.FirstOrDefault(t => string.Equals(t.TaskId, taskId, StringComparison.OrdinalIgnoreCase))
                           ?? throw new InvalidOperationException($"Swarm task '{taskId}' not found.");

            SwarmTaskTransitions.ValidateCompletion(existing, finalState);

            var updated = existing with
            {
                State = finalState,
                ResultSummary = resultSummary,
                ResultArtifactIds = resultArtifactIds,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await UpsertSwarmTaskRowAsync(conn, tx, updated, ct);

            await using var delLease = conn.CreateCommand();
            delLease.Transaction = tx;
            delLease.CommandText = "DELETE FROM file_leases WHERE task_id = $tid;";
            delLease.Parameters.AddWithValue("$tid", taskId);
            await delLease.ExecuteNonQueryAsync(ct);

            var refreshedAll = await LoadAllSwarmTasksAsync(conn, tx, null, ct);
            await RefreshReadySwarmTasksAsync(conn, tx, refreshedAll, ct);
            await BumpSequenceAsync(conn, tx, ct);
            return updated;
        }, ct);

    public Task<SwarmTask?> UpdateSwarmTaskWorktreeAsync(
        string taskId,
        string worktreePath,
        string branchName,
        CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            var all = await LoadAllSwarmTasksAsync(conn, tx, null, ct);
            var existing = all.FirstOrDefault(t => string.Equals(t.TaskId, taskId, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                return null;
            }

            var updated = existing with
            {
                WorktreePath = worktreePath,
                BranchName = branchName,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await UpsertSwarmTaskRowAsync(conn, tx, updated, ct);
            return updated;
        }, ct);

    public Task<IReadOnlyList<SwarmTask>> ListSwarmTasksAsync(string? threadId = null, CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync<IReadOnlyList<SwarmTask>>(async (conn, tx) =>
        {
            var all = await LoadAllSwarmTasksAsync(conn, tx, null, ct);
            all = await RefreshReadySwarmTasksAsync(conn, tx, all, ct);
            if (!string.IsNullOrWhiteSpace(threadId))
            {
                return all.Where(t => string.Equals(t.ThreadId, threadId, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            return all;
        }, ct);

    public Task<(bool Acquired, IReadOnlyList<FileLease> Conflicts, IReadOnlyList<FileLease> Granted)> TryAcquireFileLeasesAsync(
        string ownerAgentId,
        string? taskId,
        IReadOnlyList<string> pathPatterns,
        TimeSpan ttl,
        CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync<(bool, IReadOnlyList<FileLease>, IReadOnlyList<FileLease>)>(async (conn, tx) =>
        {
            var now = DateTimeOffset.UtcNow;
            await PurgeExpiredLeasesAsync(conn, tx, now, ct);
            var active = await LoadActiveLeasesAsync(conn, tx, ct);

            var conflicts = active
                .Where(l => !string.Equals(l.OwnerAgentId, ownerAgentId, StringComparison.OrdinalIgnoreCase))
                .Where(l => pathPatterns.Any(p => FileGlobMatcher.PatternsOverlap(l.PathPattern, p)))
                .ToList();

            if (conflicts.Count > 0)
            {
                return (false, conflicts, []);
            }

            var granted = await InsertLeasesAsync(conn, tx, ownerAgentId, taskId, pathPatterns, now, now + ttl, ct);
            return (true, [], granted);
        }, ct);

    public Task ReleaseFileLeasesAsync(string ownerAgentId, string? taskId = null, CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            if (taskId is null)
            {
                cmd.CommandText = "DELETE FROM file_leases WHERE owner_agent_id = $owner;";
            }
            else
            {
                cmd.CommandText = "DELETE FROM file_leases WHERE owner_agent_id = $owner AND task_id = $tid;";
                cmd.Parameters.AddWithValue("$tid", taskId);
            }

            cmd.Parameters.AddWithValue("$owner", ownerAgentId);
            await cmd.ExecuteNonQueryAsync(ct);
            return 0;
        }, ct);

    public Task<IReadOnlyList<FileLease>> ListActiveFileLeasesAsync(CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync<IReadOnlyList<FileLease>>(async (conn, tx) =>
        {
            await PurgeExpiredLeasesAsync(conn, tx, DateTimeOffset.UtcNow, ct);
            return await LoadActiveLeasesAsync(conn, tx, ct);
        }, ct);

    public Task<CachedInferenceEntry?> TryGetCachedInferenceAsync(string cacheKey, CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT payload_json FROM inference_cache WHERE cache_key = $key;";
            cmd.Parameters.AddWithValue("$key", cacheKey);
            if (await cmd.ExecuteScalarAsync(ct) is not string json)
            {
                return null;
            }

            var entry = RelayJson.Deserialize<CachedInferenceEntry>(json);
            if (entry.ExpiresAtUtc > DateTimeOffset.UtcNow)
            {
                return entry;
            }

            await using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM inference_cache WHERE cache_key = $key;";
            del.Parameters.AddWithValue("$key", cacheKey);
            await del.ExecuteNonQueryAsync(ct);
            return null;
        }, ct);

    public Task PutCachedInferenceAsync(CachedInferenceEntry entry, CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO inference_cache (cache_key, expires_at_utc, payload_json)
                VALUES ($key, $exp, $json)
                ON CONFLICT(cache_key) DO UPDATE SET expires_at_utc = excluded.expires_at_utc, payload_json = excluded.payload_json;
                """;
            cmd.Parameters.AddWithValue("$key", entry.CacheKey);
            cmd.Parameters.AddWithValue("$exp", entry.ExpiresAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$json", RelayJson.Serialize(entry));
            await cmd.ExecuteNonQueryAsync(ct);
            return 0;
        }, ct);

    public Task<bool> TryAcquireInferenceAsync(string cacheKey, string ownerToken, TimeSpan ttl, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        return ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO inference_reservations(cache_key, owner_token, expires_at_utc)
                VALUES ($key, $owner, $exp)
                ON CONFLICT(cache_key) DO UPDATE SET owner_token = excluded.owner_token, expires_at_utc = excluded.expires_at_utc
                WHERE inference_reservations.expires_at_utc <= $now;
                """;
            var now = DateTimeOffset.UtcNow;
            cmd.Parameters.AddWithValue("$key", cacheKey); cmd.Parameters.AddWithValue("$owner", ownerToken);
            cmd.Parameters.AddWithValue("$exp", now.Add(ttl).ToString("O")); cmd.Parameters.AddWithValue("$now", now.ToString("O"));
            return await cmd.ExecuteNonQueryAsync(ct) == 1;
        }, ct);
    }

    public Task<bool> RenewInferenceAsync(string cacheKey, string ownerToken, TimeSpan ttl, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        return ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "UPDATE inference_reservations SET expires_at_utc = $exp WHERE cache_key = $key AND owner_token = $owner AND expires_at_utc > $now;";
            var now = DateTimeOffset.UtcNow;
            cmd.Parameters.AddWithValue("$key", cacheKey); cmd.Parameters.AddWithValue("$owner", ownerToken);
            cmd.Parameters.AddWithValue("$exp", now.Add(ttl).ToString("O")); cmd.Parameters.AddWithValue("$now", now.ToString("O"));
            return await cmd.ExecuteNonQueryAsync(ct) == 1;
        }, ct);
    }

    public Task<bool> CompleteInferenceAsync(CachedInferenceEntry entry, string ownerToken, CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO inference_cache(cache_key, expires_at_utc, payload_json)
                SELECT $key, $exp, $json FROM inference_reservations
                WHERE cache_key = $key AND owner_token = $owner AND expires_at_utc > $now
                ON CONFLICT(cache_key) DO UPDATE SET expires_at_utc = excluded.expires_at_utc, payload_json = excluded.payload_json;
                """;
            cmd.Parameters.AddWithValue("$key", entry.CacheKey); cmd.Parameters.AddWithValue("$owner", ownerToken);
            cmd.Parameters.AddWithValue("$exp", entry.ExpiresAtUtc.ToString("O")); cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$json", RelayJson.Serialize(entry));
            var completed = await cmd.ExecuteNonQueryAsync(ct) == 1;
            await using var release = conn.CreateCommand(); release.Transaction = tx;
            release.CommandText = "DELETE FROM inference_reservations WHERE cache_key = $key AND owner_token = $owner;";
            release.Parameters.AddWithValue("$key", entry.CacheKey); release.Parameters.AddWithValue("$owner", ownerToken);
            await release.ExecuteNonQueryAsync(ct);
            return completed;
        }, ct);

    public Task ReleaseInferenceAsync(string cacheKey, string ownerToken, CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM inference_reservations WHERE cache_key = $key AND owner_token = $owner;";
            cmd.Parameters.AddWithValue("$key", cacheKey); cmd.Parameters.AddWithValue("$owner", ownerToken);
            return await cmd.ExecuteNonQueryAsync(ct);
        }, ct);

    public Task RecordTokenUsageAsync(TokenUsageEntry usage, CancellationToken ct = default) =>
        ExecuteInImmediateTxAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO token_ledger (entry_id, thread_id, payload_json, created_at_utc)
                VALUES ($id, $tid, $json, $ts);
                """;
            cmd.Parameters.AddWithValue("$id", usage.EntryId);
            cmd.Parameters.AddWithValue("$tid", (object?)usage.ThreadId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$json", RelayJson.Serialize(usage));
            cmd.Parameters.AddWithValue("$ts", usage.CreatedAtUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
            return 0;
        }, ct);

    public Task<CostTelemetryReport> GetCostTelemetryReportAsync(string? threadId = null, CancellationToken ct = default) =>
        ExecuteWithBusyRetryAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(threadId))
            {
                cmd.CommandText = "SELECT payload_json FROM token_ledger;";
            }
            else
            {
                cmd.CommandText = "SELECT payload_json FROM token_ledger WHERE thread_id = $tid;";
                cmd.Parameters.AddWithValue("$tid", threadId);
            }

            var entries = new List<TokenUsageEntry>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                entries.Add(RelayJson.Deserialize<TokenUsageEntry>(reader.GetString(0)));
            }

            return InMemoryRelayStore.BuildTelemetryReport(entries, await ListReviewSessionsAsync(threadId, ct: ct));
        }, ct);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<long> BumpSequenceAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE bus_meta SET current_seq = current_seq + 1 WHERE id = 1 RETURNING current_seq;";
        var val = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt64(val ?? 1L);
    }

    private static async Task UpsertSwarmTaskRowAsync(SqliteConnection conn, SqliteTransaction tx, SwarmTask task, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO swarm_tasks (task_id, thread_id, state, payload_json, created_at_utc, updated_at_utc)
            VALUES ($id, $tid, $st, $json, $cts, $uts)
            ON CONFLICT(task_id) DO UPDATE SET
                state = excluded.state,
                payload_json = excluded.payload_json,
                updated_at_utc = excluded.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("$id", task.TaskId);
        cmd.Parameters.AddWithValue("$tid", task.ThreadId);
        cmd.Parameters.AddWithValue("$st", task.State.ToString());
        cmd.Parameters.AddWithValue("$json", RelayJson.Serialize(task));
        cmd.Parameters.AddWithValue("$cts", task.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$uts", task.UpdatedAtUtc.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<List<SwarmTask>> LoadAllSwarmTasksAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string? threadId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (string.IsNullOrWhiteSpace(threadId))
        {
            cmd.CommandText = "SELECT payload_json FROM swarm_tasks ORDER BY created_at_utc ASC;";
        }
        else
        {
            cmd.CommandText = "SELECT payload_json FROM swarm_tasks WHERE thread_id = $tid ORDER BY created_at_utc ASC;";
            cmd.Parameters.AddWithValue("$tid", threadId);
        }

        var list = new List<SwarmTask>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(RelayJson.Deserialize<SwarmTask>(reader.GetString(0)));
        }

        return list;
    }

    private static async Task<List<SwarmTask>> RefreshReadySwarmTasksAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<SwarmTask> allTasks,
        CancellationToken ct)
    {
        var byId = allTasks.ToDictionary(t => t.TaskId, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < allTasks.Count; i++)
        {
            var t = allTasks[i];
            if (t.State != SwarmTaskState.Pending)
            {
                continue;
            }

            var depsCompleted = t.DependsOnTaskIds.All(dep =>
                byId.TryGetValue(dep, out var depTask) && depTask.State == SwarmTaskState.Completed);

            if (depsCompleted)
            {
                var ready = t with { State = SwarmTaskState.Ready };
                allTasks[i] = ready;
                byId[ready.TaskId] = ready;
                await UpsertSwarmTaskRowAsync(conn, tx, ready, ct);
            }
        }

        return allTasks;
    }

    private static async Task PurgeExpiredLeasesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM file_leases WHERE expires_at_utc <= $now;";
        cmd.Parameters.AddWithValue("$now", nowUtc.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<List<FileLease>> LoadActiveLeasesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT payload_json FROM file_leases;";
        var list = new List<FileLease>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(RelayJson.Deserialize<FileLease>(reader.GetString(0)));
        }

        return list;
    }

    private static async Task<List<FileLease>> InsertLeasesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string ownerAgentId,
        string? taskId,
        IReadOnlyList<string> pathPatterns,
        DateTimeOffset acquiredAt,
        DateTimeOffset expiresAt,
        CancellationToken ct)
    {
        var granted = new List<FileLease>(pathPatterns.Count);
        foreach (var rawPattern in pathPatterns)
        {
            var lease = new FileLease(
                LeaseId: $"lse-{Guid.NewGuid():N}"[..14],
                PathPattern: FileGlobMatcher.NormalizePattern(rawPattern),
                OwnerAgentId: ownerAgentId,
                TaskId: taskId,
                AcquiredAtUtc: acquiredAt,
                ExpiresAtUtc: expiresAt);

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO file_leases (lease_id, owner_agent_id, task_id, path_pattern, expires_at_utc, payload_json)
                VALUES ($id, $owner, $tid, $pat, $exp, $json);
                """;
            cmd.Parameters.AddWithValue("$id", lease.LeaseId);
            cmd.Parameters.AddWithValue("$owner", lease.OwnerAgentId);
            cmd.Parameters.AddWithValue("$tid", (object?)lease.TaskId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pat", lease.PathPattern);
            cmd.Parameters.AddWithValue("$exp", lease.ExpiresAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$json", RelayJson.Serialize(lease));
            await cmd.ExecuteNonQueryAsync(ct);
            granted.Add(lease);
        }

        return granted;
    }

    private async Task<T> ExecuteInImmediateTxAsync<T>(
        Func<SqliteConnection, SqliteTransaction, Task<T>> action,
        CancellationToken ct)
    {
        return await ExecuteWithBusyRetryAsync(async conn =>
        {
            await using var beginCmd = conn.CreateCommand();
            beginCmd.CommandText = "BEGIN IMMEDIATE;";
            await beginCmd.ExecuteNonQueryAsync(ct);

            // Bind commands via ambient connection; manage commit/rollback explicitly
            try
            {
                var result = await action(conn, null!);
                await using var commitCmd = conn.CreateCommand();
                commitCmd.CommandText = "COMMIT;";
                await commitCmd.ExecuteNonQueryAsync(ct);
                return result;
            }
            catch
            {
                try
                {
                    await using var rollbackCmd = conn.CreateCommand();
                    rollbackCmd.CommandText = "ROLLBACK;";
                    await rollbackCmd.ExecuteNonQueryAsync(CancellationToken.None);
                }
                catch
                {
                    // Ignore rollback error on aborted connection
                }

                throw;
            }
        }, ct);
    }

    private async Task<T> ExecuteWithBusyRetryAsync<T>(
        Func<SqliteConnection, Task<T>> action,
        CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var conn = new SqliteConnection(_connectionString);
                await conn.OpenAsync(ct);
                await using (var pragma = conn.CreateCommand())
                {
                    pragma.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA journal_mode = WAL;";
                    await pragma.ExecuteNonQueryAsync(ct);
                }

                return await action(conn);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && attempt < 12)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(15 * (attempt + 1)), ct);
            }
        }
    }
}

