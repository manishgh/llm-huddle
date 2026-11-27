using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;

namespace LlmHuddle.Core.Interfaces;

public interface IRelayStore : IAsyncDisposable
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<long> GetLatestSequenceAsync(CancellationToken ct = default);

    // Agents
    Task<AgentRegistration> UpsertAgentAsync(AgentRegistration agent, CancellationToken ct = default);
    Task<IReadOnlyList<AgentRegistration>> ListAgentsAsync(CancellationToken ct = default);
    Task MarkAgentRateLimitedAsync(string agentId, DateTimeOffset rateLimitedUntilUtc, CancellationToken ct = default);

    // Threads & Messages
    Task<RelayThread> CreateOrUpdateThreadAsync(RelayThread thread, CancellationToken ct = default);
    Task<RelayThread?> GetThreadAsync(string threadId, CancellationToken ct = default);
    Task<IReadOnlyList<RelayThread>> ListThreadsAsync(int limit = 50, CancellationToken ct = default);

    Task<RelayMessage> AppendMessageAsync(RelayMessage message, CancellationToken ct = default);
    Task<IReadOnlyList<RelayMessage>> QueryMessagesAsync(
        string? threadId = null,
        string? forAgentOrSelector = null,
        long afterSeqId = 0,
        int limit = 100,
        CancellationToken ct = default);

    /// <summary>Newest thread messages after the waterline, returned oldest first. Custom stores may override for an indexed tail query.</summary>
    Task<IReadOnlyList<RelayMessage>> QueryRecentMessagesAsync(
        string threadId, long afterSeqId = 0, int limit = 30, CancellationToken ct = default)
        => LlmHuddle.Core.Services.RecentMessageReader.ReadFallbackAsync(this, threadId, afterSeqId, limit, ct);

    // Content-Addressed Artifacts
    Task<ArtifactRecord> PutArtifactAsync(
        string kind,
        string title,
        string mimeType,
        string content,
        string? gitRef = null,
        CancellationToken ct = default);
    Task<ArtifactRecord?> GetArtifactAsync(string artifactId, CancellationToken ct = default);

    // Bounded Cross-Model Reviews
    Task<ReviewSession> SaveReviewSessionAsync(ReviewSession session, CancellationToken ct = default);
    Task<ReviewSession?> GetReviewSessionAsync(string reviewId, CancellationToken ct = default);
    Task<IReadOnlyList<ReviewSession>> ListReviewSessionsAsync(
        string? threadId = null,
        ReviewState? stateFilter = null,
        CancellationToken ct = default);

    // Swarm DAG & Atomic Task Claiming
    Task<IReadOnlyList<SwarmTask>> CreateSwarmTasksAsync(IReadOnlyList<SwarmTask> tasks, CancellationToken ct = default);
    Task<SwarmTask?> ClaimNextReadySwarmTaskAsync(
        AgentRegistration agent,
        TimeSpan leaseDuration,
        CancellationToken ct = default);
    Task<SwarmTask> CompleteSwarmTaskAsync(
        string taskId,
        string agentId,
        SwarmTaskState finalState,
        string resultSummary,
        IReadOnlyList<string> resultArtifactIds,
        CancellationToken ct = default);
    Task<SwarmTask?> UpdateSwarmTaskWorktreeAsync(
        string taskId,
        string worktreePath,
        string branchName,
        CancellationToken ct = default);
    Task<IReadOnlyList<SwarmTask>> ListSwarmTasksAsync(string? threadId = null, CancellationToken ct = default);

    // Advisory File Leases
    Task<(bool Acquired, IReadOnlyList<FileLease> Conflicts, IReadOnlyList<FileLease> Granted)> TryAcquireFileLeasesAsync(
        string ownerAgentId,
        string? taskId,
        IReadOnlyList<string> pathPatterns,
        TimeSpan ttl,
        CancellationToken ct = default);
    Task ReleaseFileLeasesAsync(string ownerAgentId, string? taskId = null, CancellationToken ct = default);
    Task<IReadOnlyList<FileLease>> ListActiveFileLeasesAsync(CancellationToken ct = default);

    // Deduplication Cache & Token Cost Ledger
    Task<CachedInferenceEntry?> TryGetCachedInferenceAsync(string cacheKey, CancellationToken ct = default);
    Task PutCachedInferenceAsync(CachedInferenceEntry entry, CancellationToken ct = default);
    Task RecordTokenUsageAsync(TokenUsageEntry usage, CancellationToken ct = default);
    Task<CostTelemetryReport> GetCostTelemetryReportAsync(string? threadId = null, CancellationToken ct = default);
}

public interface IRelayEventNotifier : IAsyncDisposable
{
    Task PublishAsync(RelayBusEvent busEvent, CancellationToken ct = default);
    Task<bool> WaitForSignalAsync(long knownSeqId, TimeSpan timeout, CancellationToken ct = default);
}

public sealed record ModelExecutionResult(
    bool Success,
    bool IsRateLimited,
    string OutputText,
    int UncachedInputTokens,
    int CachedReadTokens,
    int CacheWriteTokens,
    int OutputTokens,
    string? ProviderSessionId = null,
    string? ErrorMessage = null)
{
    public bool OutputTruncated { get; init; }
    public string OutputLimitSupport { get; init; } = "unsupported";
    public string UsageSource { get; init; } = "unknown";
    public string? RawProviderUsage { get; init; }
    public string? ProviderRequestId { get; init; }
}

public interface IModelBackend
{
    string Kind { get; }
    Task<ModelExecutionResult> ExecuteAsync(
        ModelBackendProfile profile,
        CompiledPrompt prompt,
        string? workingDirectory = null,
        CancellationToken ct = default);
}

public sealed record PreflightResult(bool Passed, int ExitCode, string Output);

public interface IPreflightRunner
{
    Task<PreflightResult> RunAsync(
        IReadOnlyList<string> commands,
        string workingDirectory,
        CancellationToken ct = default);
}

public sealed record WorktreeInfo(string TaskId, string BranchName, string WorktreePath);

public interface IWorktreeManager
{
    Task<WorktreeInfo?> TryCreateWorktreeAsync(string repoRoot, string taskId, CancellationToken ct = default);
    Task<string> CaptureGitDiffAsync(string workingDirectory, string? baseRef = null, CancellationToken ct = default);
    Task RemoveWorktreeAsync(string repoRoot, string worktreePath, CancellationToken ct = default);
}

/// <summary>Optional store capability. Acquisition and publication must be atomic across all clients of the store.
/// An expired/replaced owner must never publish or release another owner's reservation.
/// Stores without this capability safely bypass relay inference caching.</summary>
public interface IInferenceCacheCoordinator
{
    Task<bool> TryAcquireInferenceAsync(string cacheKey, string ownerToken, TimeSpan ttl, CancellationToken ct = default);
    Task<bool> RenewInferenceAsync(string cacheKey, string ownerToken, TimeSpan ttl, CancellationToken ct = default);
    Task<bool> CompleteInferenceAsync(CachedInferenceEntry entry, string ownerToken, CancellationToken ct = default);
    Task ReleaseInferenceAsync(string cacheKey, string ownerToken, CancellationToken ct = default);
}

public sealed record InferenceReservationRequest(string CacheKey, string OwnerToken, double TtlSeconds);
public sealed record InferenceCompletionRequest(CachedInferenceEntry Entry, string OwnerToken);

/// <summary>Optional extension for providers whose effective decoding/configuration is not represented in the profile.
/// Fingerprints must exclude secrets and change whenever effective model behavior changes.</summary>
public interface IModelBackendCacheIdentity
{
    string GetCacheFingerprint(ModelBackendProfile profile);
}
