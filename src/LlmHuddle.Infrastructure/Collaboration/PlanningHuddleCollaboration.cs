using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed record BlackboardEntrySummary(
    string Key,
    int Version,
    string AuthorId,
    string Title,
    string ContentType,
    int ByteLength,
    DateTimeOffset UpdatedAtUtc);

public sealed record BlackboardEntry(
    string Key,
    int Version,
    string AuthorId,
    string Title,
    string ContentType,
    string Content,
    int ByteLength,
    DateTimeOffset UpdatedAtUtc);

/// <summary>Event-driven notification channel pulsed whenever <see cref="PlanningHuddleStore"/> commits a write.</summary>
public sealed class PlanningInboxSignal
{
    private readonly object _gate = new();
    private long _version;
    private TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static PlanningInboxSignal Shared { get; } = new();

    public long Version
    {
        get { lock (_gate) return _version; }
    }

    public void Pulse()
    {
        TaskCompletionSource prior;
        lock (_gate)
        {
            _version++;
            prior = _tcs;
            _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        prior.TrySetResult();
    }

    public async Task WaitAsync(long observedVersion, TimeSpan maxWait, CancellationToken ct)
    {
        Task waiter;
        lock (_gate)
        {
            if (_version != observedVersion) return;
            waiter = _tcs.Task;
        }
        if (maxWait <= TimeSpan.Zero) return;
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delayTask = Task.Delay(maxWait, delayCts.Token);
        var completed = await Task.WhenAny(waiter, delayTask).ConfigureAwait(false);
        if (completed == waiter)
        {
            await delayCts.CancelAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        else
        {
            await delayTask.ConfigureAwait(false);
        }
    }
}

/// <summary>Builds a deterministic, bounded read-only directory/manifest overview for prompt caching without reading file contents.</summary>
public static class RepoMapBuilder
{
    private static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".llm-huddle", "node_modules", "bin", "obj", "__pycache__", ".venv", "venv", ".vs", ".idea", "dist", "build", "coverage", ".pytest_cache"
    };

    public static string? Build(string? workingFolder, int maxBytes = 2000)
    {
        if (string.IsNullOrWhiteSpace(workingFolder) || !Path.IsPathFullyQualified(workingFolder) || !Directory.Exists(workingFolder))
            return null;

        try
        {
            var root = Path.GetFullPath(workingFolder);
            var lines = new List<string>();

            var topFiles = Directory.EnumerateFiles(root)
                .Select(Path.GetFileName)
                .Where(f => !string.IsNullOrEmpty(f) && !f.StartsWith(".env", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.Ordinal)
                .Take(20)
                .ToArray();
            if (topFiles.Length > 0)
                lines.Add("files: " + string.Join(", ", topFiles));

            var topDirs = Directory.EnumerateDirectories(root)
                .Select(d => new DirectoryInfo(d))
                .Where(d => d.LinkTarget is null && !IgnoredDirs.Contains(d.Name) && !d.Name.StartsWith('.'))
                .OrderBy(d => d.Name, StringComparer.Ordinal)
                .Take(24)
                .ToArray();

            foreach (var dir in topDirs)
            {
                var subDirs = Directory.EnumerateDirectories(dir.FullName)
                    .Select(sd => new DirectoryInfo(sd))
                    .Where(sd => sd.LinkTarget is null && !IgnoredDirs.Contains(sd.Name) && !sd.Name.StartsWith('.'))
                    .Select(sd => sd.Name + "/")
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .Take(8)
                    .ToArray();
                lines.Add(subDirs.Length > 0
                    ? $"dir {dir.Name}/: {string.Join(", ", subDirs)}"
                    : $"dir {dir.Name}/");
            }

            if (lines.Count == 0) return "empty-workspace";

            var sb = new StringBuilder();
            foreach (var line in lines)
            {
                var candidate = sb.Length == 0 ? line : "\n" + line;
                if (Encoding.UTF8.GetByteCount(sb.ToString()) + Encoding.UTF8.GetByteCount(candidate) > maxBytes)
                    break;
                sb.Append(candidate);
            }
            return sb.Length == 0 ? null : sb.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

public sealed partial class PlanningHuddleStore
{
    // Not an email address (name@codex) or a package scope (@claude/sdk).
    private static readonly Regex MentionPattern = new(@"(?<![a-zA-Z0-9_.-])@([a-zA-Z0-9_-]+)(?![a-zA-Z0-9_/-])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BlackboardKeyPattern = new(@"^[a-zA-Z0-9._/-]{1,128}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string ElectDefaultLeader(IReadOnlyList<string> agents, IReadOnlyDictionary<string, string>? modelProfiles = null)
    {
        ArgumentNullException.ThrowIfNull(agents);
        if (agents.Count == 0) throw new ArgumentException("At least one participant is required.");

        static int Score(string agentId, string? modelBinding)
        {
            var normalizedId = agentId.ToLowerInvariant();
            var score = normalizedId.StartsWith("api-", StringComparison.Ordinal) ? 0 : 100;
            var combined = string.IsNullOrEmpty(modelBinding)
                ? normalizedId
                : normalizedId + " " + modelBinding.ToLowerInvariant();

            if (combined.Contains("opus", StringComparison.Ordinal) ||
                combined.Contains("carbon", StringComparison.Ordinal) ||
                combined.Contains("pro", StringComparison.Ordinal) ||
                combined.Contains("o3", StringComparison.Ordinal))
            {
                score += 40;
            }
            else if (combined.Contains("astra", StringComparison.Ordinal) ||
                     combined.Contains("gpt-5", StringComparison.Ordinal) ||
                     combined.Contains("sonnet", StringComparison.Ordinal) ||
                     combined.Contains("claude", StringComparison.Ordinal))
            {
                score += 30;
            }
            else if (combined.Contains("neon", StringComparison.Ordinal) ||
                     combined.Contains("codex", StringComparison.Ordinal) ||
                     combined.Contains("gemini", StringComparison.Ordinal))
            {
                score += 20;
            }
            else
            {
                score += 10;
            }
            return score;
        }

        return agents
            .Select(id => id.ToLowerInvariant())
            .OrderByDescending(id => Score(id, modelProfiles?.GetValueOrDefault(id)))
            .ThenBy(id => id, StringComparer.Ordinal)
            .First();
    }

    public static string NormalizeWorkspaceMode(string? workspaceMode, bool allowNull = true)
    {
        if (string.IsNullOrWhiteSpace(workspaceMode))
            return allowNull ? "auto" : throw new ArgumentException("Choose auto, worktree, shared-leases, or sequential.");
        var normalized = workspaceMode.Trim().ToLowerInvariant();
        if (normalized is not ("auto" or "worktree" or "shared-leases" or "sequential"))
            throw new ArgumentException("Workspace mode must be auto, worktree, shared-leases, or sequential.");
        return normalized;
    }

    private static IReadOnlyDictionary<string, string[]>? NormalizePathLeases(
        IReadOnlyDictionary<string, string[]>? pathLeases,
        IReadOnlyCollection<string> validAgents)
    {
        if (pathLeases is null) return null;
        var sorted = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (rawKey, rawPatterns) in pathLeases)
        {
            var agent = Agent(rawKey);
            if (!validAgents.Contains(agent, StringComparer.Ordinal))
                throw new ArgumentException("Path leases may only target invited participants.");
            ArgumentNullException.ThrowIfNull(rawPatterns);
            if (rawPatterns.Length > 32)
                throw new ArgumentException("At most 32 path lease patterns are allowed per participant.");
            var cleaned = rawPatterns.Select(p =>
            {
                Text(p, 256);
                var trimmed = p.Trim();
                if (trimmed.Any(char.IsControl)) throw new ArgumentException("Invalid path lease glob.");
                return trimmed;
            }).Distinct(StringComparer.Ordinal).ToArray();
            if (!sorted.TryAdd(agent, cleaned))
                throw new ArgumentException("Duplicate participant in path leases.");
        }
        return new ReadOnlyDictionary<string, string[]>(sorted);
    }

    private static string[]? NormalizeRawMentions(IReadOnlyList<string>? mentions)
    {
        if (mentions is null) return null;
        if (mentions.Count > 32) throw new ArgumentException("Too many mention targets.");
        return mentions
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim().TrimStart('@').ToLowerInvariant())
            .Where(m => m.Length is > 0 and <= 64)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(m => m, StringComparer.Ordinal)
            .ToArray();
    }

    public static string[] ExtractMentions(PlanningHuddle huddle, string message, IReadOnlyList<string>? explicitMentions = null)
    {
        var participantSet = huddle.Participants.Select(p => p.AgentId).ToHashSet(StringComparer.Ordinal);
        var raw = new HashSet<string>(StringComparer.Ordinal);
        if (explicitMentions is not null)
        {
            foreach (var item in explicitMentions)
            {
                if (!string.IsNullOrWhiteSpace(item))
                    raw.Add(item.Trim().TrimStart('@').ToLowerInvariant());
            }
        }
        if (!string.IsNullOrEmpty(message))
        {
            foreach (Match match in MentionPattern.Matches(message))
            {
                raw.Add(match.Groups[1].Value.ToLowerInvariant());
            }
        }

        var resolved = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var token in raw)
        {
            if (token == "all")
            {
                foreach (var p in participantSet) resolved.Add(p);
            }
            else if (token == "leader")
            {
                if (!string.IsNullOrEmpty(huddle.LeaderAgentId) && participantSet.Contains(huddle.LeaderAgentId))
                    resolved.Add(huddle.LeaderAgentId);
            }
            else if (participantSet.Contains(token))
            {
                resolved.Add(token);
            }
        }
        return resolved.ToArray();
    }

    public PlanningHuddle OwnerMessage(string projectId, string huddleId, string message, string requestId,
        IReadOnlyList<string>? mentions = null, string? replyToEventId = null)
    {
        Text(projectId, 256); Text(huddleId, 256); Text(message, 8000);
        if (replyToEventId is not null)
        {
            if (string.IsNullOrWhiteSpace(replyToEventId)) replyToEventId = null;
            else Text(replyToEventId, 256);
        }
        var normalizedMentions = NormalizeRawMentions(mentions);
        return Change("owner.message", requestId, new { projectId, huddleId, message, mentions = normalizedMentions, replyToEventId }, (db, tx) =>
        {
            var huddle = Owner(db, tx, projectId, huddleId);
            RequireOpen(huddle);
            var parsedMentions = ExtractMentions(huddle, message, normalizedMentions);
            // In a chat everyone answers unless the owner names someone.
            if (huddle.IsChat && parsedMentions.Length == 0) parsedMentions = ExtractMentions(huddle, "", ["all"]);
            huddle = huddle with { UpdatedAtUtc = _clock.GetUtcNow() };
            Save(db, tx, huddle);
            return Event(db, tx, huddle, PlanningActorKind.Owner, Environment.UserName, "owner.message", message,
                Json(new { mentions = parsedMentions, replyToEventId }));
        });
    }

    public PlanningHuddle ElectLeader(string projectId, string huddleId, string leaderAgentId, string requestId)
    {
        Text(projectId, 256); Text(huddleId, 256);
        leaderAgentId = Agent(leaderAgentId);
        return Change("owner.elect_leader", requestId, new { projectId, huddleId, leaderAgentId }, (db, tx) =>
        {
            var huddle = Owner(db, tx, projectId, huddleId);
            RequireOpen(huddle);
            if (!huddle.Participants.Any(p => p.AgentId == leaderAgentId))
                throw new ArgumentException("Choose a selected participant in this huddle as leader.");
            if (leaderAgentId.StartsWith("api-", StringComparison.Ordinal) && huddle.Participants.Any(p => !p.AgentId.StartsWith("api-", StringComparison.Ordinal)))
                throw new ArgumentException("Choose a native participant as leader when native agents are present.");
            huddle = huddle with { LeaderAgentId = leaderAgentId, UpdatedAtUtc = _clock.GetUtcNow() };
            Save(db, tx, huddle);
            return Event(db, tx, huddle, PlanningActorKind.Owner, Environment.UserName, "huddle.leader_elected", null,
                Json(new { leaderAgentId, source = "owner-override" }));
        });
    }

    public PlanningHuddle SetWorkspaceMode(string projectId, string huddleId, string workspaceMode, string requestId,
        IReadOnlyDictionary<string, string[]>? pathLeases = null)
    {
        Text(projectId, 256); Text(huddleId, 256);
        var mode = NormalizeWorkspaceMode(workspaceMode, allowNull: false);
        return Change("owner.workspace_mode", requestId, new { projectId, huddleId, workspaceMode = mode, pathLeases }, (db, tx) =>
        {
            var huddle = Owner(db, tx, projectId, huddleId);
            RequireOpen(huddle);
            var validAgents = huddle.Participants.Select(p => p.AgentId).ToArray();
            var normalizedLeases = NormalizePathLeases(pathLeases, validAgents);
            var updatedLeases = pathLeases is not null ? normalizedLeases : huddle.PathLeases;
            huddle = huddle with { WorkspaceMode = mode, PathLeases = updatedLeases, UpdatedAtUtc = _clock.GetUtcNow() };
            Save(db, tx, huddle);
            return Event(db, tx, huddle, PlanningActorKind.Owner, Environment.UserName, "huddle.workspace_mode_updated", null,
                Json(new { workspaceMode = mode, pathLeases = updatedLeases }));
        });
    }

    public PlanningHuddle ReviewWork(string agentId, string huddleId, int approvedRevision, string targetAgentId,
        string verdict, string summary, string requestId, string? artifactRef = null)
    {
        agentId = Agent(agentId); targetAgentId = Agent(targetAgentId); Text(huddleId, 256); Text(summary, 8000);
        if (verdict is not ("approved" or "changes_requested" or "comment"))
            throw new ArgumentException("Review verdict must be approved, changes_requested, or comment.");
        if (artifactRef is not null)
        {
            if (string.IsNullOrWhiteSpace(artifactRef)) artifactRef = null;
            else Text(artifactRef, 512);
        }
        return Change("agent.review", requestId, new { agentId, huddleId, approvedRevision, targetAgentId, verdict, summary, artifactRef }, (db, tx) =>
        {
            var huddle = Participant(db, tx, agentId, huddleId);
            RequireOpen(huddle);
            Revision(huddle, approvedRevision);
            if (!huddle.WorkAuthorized) throw new InvalidOperationException("This exact revision is no longer approved.");
            if (targetAgentId == agentId || !huddle.Participants.Any(p => p.AgentId == targetAgentId))
                throw new ArgumentException("Choose another participant in this huddle to review.");
            var participant = huddle.Participants.Single(p => p.AgentId == agentId);
            Budget(participant);
            participant = participant with { DiscussionCount = participant.DiscussionCount + 1, LastActiveUtc = _clock.GetUtcNow() };
            huddle = Replace(huddle, participant) with { UpdatedAtUtc = _clock.GetUtcNow() };
            Save(db, tx, huddle);
            var mentions = ExtractMentions(huddle, summary, [targetAgentId]);
            return Event(db, tx, huddle, PlanningActorKind.Agent, agentId, "work.review", summary,
                Json(new { targetAgentId, verdict, mentions, artifactRef }));
        });
    }

    public PlanningHuddle RequestCheckpoint(string agentId, string huddleId, int approvedRevision,
        string question, string proposedAction, string requestId)
    {
        agentId = Agent(agentId); Text(huddleId, 256); Text(question, 8000); Text(proposedAction, 4000);
        return Change("agent.checkpoint", requestId, new { agentId, huddleId, approvedRevision, question, proposedAction }, (db, tx) =>
        {
            var huddle = Participant(db, tx, agentId, huddleId);
            RequireOpen(huddle);
            Revision(huddle, approvedRevision);
            if (!huddle.WorkAuthorized) throw new InvalidOperationException("This exact revision is no longer approved.");
            var participant = huddle.Participants.Single(p => p.AgentId == agentId);
            Budget(participant);
            participant = participant with { DiscussionCount = participant.DiscussionCount + 1, LastActiveUtc = _clock.GetUtcNow() };
            huddle = Replace(huddle, participant) with { UpdatedAtUtc = _clock.GetUtcNow() };
            Save(db, tx, huddle);
            return Event(db, tx, huddle, PlanningActorKind.Agent, agentId, "work.checkpoint_requested", question,
                Json(new { proposedAction, status = "pending", mentions = new[] { "owner" } }));
        });
    }

    public PlanningHuddle ResolveCheckpoint(string projectId, string huddleId, string checkpointEventId,
        string decision, string requestId, string? note = null)
    {
        Text(projectId, 256); Text(huddleId, 256); Text(checkpointEventId, 256);
        if (decision is not ("approve" or "reject" or "guide"))
            throw new ArgumentException("Checkpoint decision must be approve, reject, or guide.");
        if (note is not null)
        {
            if (string.IsNullOrWhiteSpace(note)) note = null;
            else Text(note, 8000);
        }
        return Change("owner.resolve_checkpoint", requestId, new { projectId, huddleId, checkpointEventId, decision, note }, (db, tx) =>
        {
            var huddle = Owner(db, tx, projectId, huddleId);
            RequireOpen(huddle);
            var events = Conversation(db, tx, huddle).Events;
            var target = events.FirstOrDefault(e => e.EventId == checkpointEventId && e.Kind == "work.checkpoint_requested")
                ?? throw new KeyNotFoundException("Checkpoint request not found in this huddle.");
            if (events.Any(e => e.Kind == "work.checkpoint_resolved" && MatchesCheckpointId(e.DataJson, checkpointEventId)))
                throw new InvalidOperationException("This checkpoint has already been resolved.");
            var message = note ?? (decision == "approve" ? "Approved next step" : decision == "reject" ? "Rejected next step" : "Guidance provided");
            var askingAgentId = target.ActorId;
            huddle = huddle with { UpdatedAtUtc = _clock.GetUtcNow() };
            Save(db, tx, huddle);
            return Event(db, tx, huddle, PlanningActorKind.Owner, Environment.UserName, "work.checkpoint_resolved", message,
                Json(new { checkpointEventId, decision, targetAgentId = askingAgentId, mentions = new[] { askingAgentId } }));
        });
    }

    public BlackboardEntrySummary PutBlackboard(string agentId, string huddleId, string key, string title,
        string content, string requestId, string? contentType = null)
    {
        agentId = Agent(agentId); Text(huddleId, 256);
        key = ValidateBlackboardKey(key);
        Text(title, 256);
        var normalizedType = string.IsNullOrWhiteSpace(contentType) ? "text/markdown" : contentType.Trim();
        Text(normalizedType, 128);
        Text(content, 32000);

        Change("agent.blackboard_put", requestId, new { agentId, huddleId, key, title, contentType = normalizedType, content }, (db, tx) =>
        {
            var huddle = Participant(db, tx, agentId, huddleId);
            RequireOpen(huddle);
            var now = _clock.GetUtcNow();
            int nextVersion = 1;
            using (var check = Command(db, tx, "SELECT version FROM planning_blackboard WHERE huddle_id=$h AND entry_key=$k;",
                ("$h", huddleId), ("$k", key)))
            {
                if (check.ExecuteScalar() is long existingVer) nextVersion = checked((int)existingVer + 1);
            }
            using (var upsert = Command(db, tx, """
                INSERT INTO planning_blackboard(huddle_id, entry_key, version, author_id, title, content_type, content, updated_at_utc)
                VALUES($h, $k, $v, $a, $t, $ct, $c, $u)
                ON CONFLICT(huddle_id, entry_key) DO UPDATE SET
                    version = excluded.version,
                    author_id = excluded.author_id,
                    title = excluded.title,
                    content_type = excluded.content_type,
                    content = excluded.content,
                    updated_at_utc = excluded.updated_at_utc;
                """,
                ("$h", huddleId), ("$k", key), ("$v", nextVersion), ("$a", agentId),
                ("$t", title), ("$ct", normalizedType), ("$c", content), ("$u", now.ToString("O"))))
            {
                upsert.ExecuteNonQuery();
            }
            var participant = huddle.Participants.Single(p => p.AgentId == agentId) with { LastActiveUtc = now };
            huddle = Replace(huddle, participant) with { UpdatedAtUtc = now };
            Save(db, tx, huddle);
            var byteLength = Encoding.UTF8.GetByteCount(content);
            return Event(db, tx, huddle, PlanningActorKind.Agent, agentId, "blackboard.published", title,
                Json(new { key, version = nextVersion, title, contentType = normalizedType, byteLength }));
        });

        return GetBlackboardSummaryForAgent(agentId, huddleId, key)
            ?? throw new InvalidOperationException("Failed to read published blackboard entry.");
    }

    public IReadOnlyList<BlackboardEntrySummary> ListBlackboard(string projectId, string huddleId)
    {
        Text(projectId, 256); Text(huddleId, 256);
        return Transaction<IReadOnlyList<BlackboardEntrySummary>>((db, tx) =>
        {
            _ = Owner(db, tx, projectId, huddleId);
            return ReadBlackboardSummaries(db, tx, huddleId);
        });
    }

    public BlackboardEntry? GetBlackboard(string projectId, string huddleId, string key)
    {
        Text(projectId, 256); Text(huddleId, 256); key = ValidateBlackboardKey(key);
        return Transaction((db, tx) =>
        {
            _ = Owner(db, tx, projectId, huddleId);
            return ReadBlackboardEntry(db, tx, huddleId, key);
        });
    }

    public IReadOnlyList<BlackboardEntrySummary> ListBlackboardForAgent(string agentId, string huddleId)
    {
        agentId = Agent(agentId); Text(huddleId, 256);
        return Transaction<IReadOnlyList<BlackboardEntrySummary>>((db, tx) =>
        {
            _ = Participant(db, tx, agentId, huddleId);
            return ReadBlackboardSummaries(db, tx, huddleId);
        });
    }

    public BlackboardEntry? GetBlackboardForAgent(string agentId, string huddleId, string key)
    {
        agentId = Agent(agentId); Text(huddleId, 256); key = ValidateBlackboardKey(key);
        return Transaction((db, tx) =>
        {
            _ = Participant(db, tx, agentId, huddleId);
            return ReadBlackboardEntry(db, tx, huddleId, key);
        });
    }

    private BlackboardEntrySummary? GetBlackboardSummaryForAgent(string agentId, string huddleId, string key) =>
        Transaction((db, tx) =>
        {
            _ = Participant(db, tx, agentId, huddleId);
            var full = ReadBlackboardEntry(db, tx, huddleId, key);
            return full is null ? null : new BlackboardEntrySummary(full.Key, full.Version, full.AuthorId, full.Title, full.ContentType, full.ByteLength, full.UpdatedAtUtc);
        });

    private static IReadOnlyList<BlackboardEntrySummary> ReadBlackboardSummaries(SqliteConnection db, SqliteTransaction tx, string huddleId)
    {
        using var cmd = Command(db, tx,
            "SELECT entry_key, version, author_id, title, content_type, content, updated_at_utc FROM planning_blackboard WHERE huddle_id=$h ORDER BY entry_key;",
            ("$h", huddleId));
        using var reader = cmd.ExecuteReader();
        var items = new List<BlackboardEntrySummary>();
        while (reader.Read())
        {
            var content = reader.GetString(5);
            items.Add(new BlackboardEntrySummary(
                reader.GetString(0),
                reader.GetInt32(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                Encoding.UTF8.GetByteCount(content),
                DateTimeOffset.Parse(reader.GetString(6))));
        }
        return items;
    }

    private static BlackboardEntry? ReadBlackboardEntry(SqliteConnection db, SqliteTransaction tx, string huddleId, string key)
    {
        using var cmd = Command(db, tx,
            "SELECT entry_key, version, author_id, title, content_type, content, updated_at_utc FROM planning_blackboard WHERE huddle_id=$h AND entry_key=$k;",
            ("$h", huddleId), ("$k", key));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        var content = reader.GetString(5);
        return new BlackboardEntry(
            reader.GetString(0),
            reader.GetInt32(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            content,
            Encoding.UTF8.GetByteCount(content),
            DateTimeOffset.Parse(reader.GetString(6)));
    }

    private static string ValidateBlackboardKey(string key)
    {
        Text(key, 128);
        var trimmed = key.Trim();
        if (!BlackboardKeyPattern.IsMatch(trimmed) || trimmed.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Blackboard key must match [a-zA-Z0-9._/-]{1,128}.");
        return trimmed;
    }

    private static bool MatchesCheckpointId(string? dataJson, string checkpointEventId)
    {
        if (string.IsNullOrWhiteSpace(dataJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("checkpointEventId", out var prop) &&
                prop.GetString() == checkpointEventId;
        }
        catch (JsonException) { return false; }
    }

    public static bool EventMentionsAgent(string? dataJson, string agentId)
    {
        if (string.IsNullOrWhiteSpace(dataJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (doc.RootElement.TryGetProperty("targetAgentId", out var target) &&
                string.Equals(target.GetString(), agentId, StringComparison.OrdinalIgnoreCase))
                return true;
            if (doc.RootElement.TryGetProperty("mentions", out var mentions) && mentions.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in mentions.EnumerateArray())
                {
                    if (string.Equals(item.GetString(), agentId, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Automatic turns one agent may take on peer messages before the owner speaks again. Stops two agents answering each other forever.</summary>
    public const int AutomaticTurnLimit = 6;

    /// <summary>Finds the latest post-approval event addressing <paramref name="agentId"/> that its session has not been given.
    /// <paramref name="deliveredThrough"/> is the last sequence handed to that session. The agent's own posts are not proof that it
    /// read a message: a turn can post or finish after a peer wrote to it. Only records without that sequence use the agent's last post.</summary>
    public static (long TargetSequence, long DeltaFromSequence)? LatestTargetedFollowUp(PlanningHuddleConversation conversation, string agentId,
        long? deliveredThrough = null) =>
        FindTargetedFollowUp(conversation, agentId, deliveredThrough) is { Held: false } found ? (found.Target, found.Delta) : null;

    /// <summary>True when a peer's message waits because <see cref="AutomaticTurnLimit"/> was reached. The next owner message releases it.</summary>
    public static bool FollowUpHeld(PlanningHuddleConversation conversation, string agentId, long? deliveredThrough = null) =>
        FindTargetedFollowUp(conversation, agentId, deliveredThrough) is { Held: true };

    private static (long Target, long Delta, bool Held)? FindTargetedFollowUp(PlanningHuddleConversation conversation, string agentId, long? deliveredThrough)
    {
        var huddle = conversation.Huddle;
        if (!huddle.WorkAuthorized || !huddle.AllAccepted) return null;
        var approval = conversation.Events.LastOrDefault(e => e.Kind == "work.approved" && e.Revision == huddle.Revision);
        if (approval is null) return null;
        bool Own(PlanningHuddleEvent e) => e.ActorKind == PlanningActorKind.Agent && e.ActorId == agentId;
        var baseline = Math.Max(approval.Sequence, deliveredThrough ?? conversation.Events
            .Where(e => Own(e) && e.Kind != "handoff.receipt").Select(e => e.Sequence).DefaultIfEmpty(0).Max());
        var answered = conversation.Events.Where(e => Own(e) && e.Kind == "handoff.receipt")
            .Select(e => AnsweredEventId(e.DataJson)).Where(id => id is not null).ToHashSet(StringComparer.Ordinal);

        var target = conversation.Events.LastOrDefault(e => e.Revision == huddle.Revision && e.Sequence > baseline && !Own(e) &&
            e.Kind is "owner.message" or "work.review" or "work.checkpoint_resolved" or "work.progress" or "work.native_reply" &&
            EventMentionsAgent(e.DataJson, agentId) && !answered.Contains(e.EventId));
        if (target is null) return null;

        var ownerSpoke = conversation.Events.Last(e => e.ActorKind == PlanningActorKind.Owner || e.Sequence == approval.Sequence).Sequence;
        var held = target.Sequence > ownerSpoke &&
            conversation.Events.Count(e => Own(e) && e.Kind == "work.native_reply" && e.Sequence > ownerSpoke) > AutomaticTurnLimit;
        return (target.Sequence, baseline, held);
    }

    private static string? AnsweredEventId(string? dataJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(dataJson ?? "null");
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("receipt", out var stage) && stage.GetString() == "answered" &&
                root.TryGetProperty("replyToEventId", out var id) ? id.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}
