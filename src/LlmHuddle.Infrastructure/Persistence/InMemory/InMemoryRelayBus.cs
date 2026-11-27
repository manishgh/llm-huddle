using System.Collections.Concurrent;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;

namespace LlmHuddle.Infrastructure.Persistence.InMemory;

public sealed class InMemoryBusHub
{
    private static readonly ConcurrentDictionary<string, InMemoryBusHub> NamedHubs = new(StringComparer.OrdinalIgnoreCase);

    public static InMemoryBusHub GetOrCreate(string name) =>
        NamedHubs.GetOrAdd(name, static _ => new InMemoryBusHub());

    public SemaphoreSlim Gate { get; } = new(1, 1);
    public long Sequence;
    public Dictionary<string, AgentRegistration> Agents { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, RelayThread> Threads { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<RelayMessage> Messages { get; } = [];
    public Dictionary<string, ArtifactRecord> Artifacts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ReviewSession> Reviews { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, SwarmTask> SwarmTasks { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<FileLease> FileLeases { get; } = [];
    public Dictionary<string, CachedInferenceEntry> InferenceCache { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, (string Owner, DateTimeOffset Expires)> InferenceReservations { get; } = new(StringComparer.Ordinal);
    public List<TokenUsageEntry> TokenLedger { get; } = [];

    private readonly Lock _waitersLock = new();
    private readonly List<TaskCompletionSource<bool>> _waiters = [];

    public void SignalWaiters()
    {
        List<TaskCompletionSource<bool>> snapshot;
        lock (_waitersLock)
        {
            if (_waiters.Count == 0)
            {
                return;
            }

            snapshot = [.. _waiters];
            _waiters.Clear();
        }

        foreach (var tcs in snapshot)
        {
            tcs.TrySetResult(true);
        }
    }

    public async Task<bool> WaitAsync(long knownSeqId, TimeSpan timeout, CancellationToken ct)
    {
        if (Interlocked.Read(ref Sequence) > knownSeqId)
        {
            return true;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waitersLock)
        {
            if (Interlocked.Read(ref Sequence) > knownSeqId)
            {
                return true;
            }

            _waiters.Add(tcs);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(timeout);
        try
        {
            return await tcs.Task.WaitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }
}

public sealed class InMemoryRelayEventNotifier(InMemoryBusHub hub) : IRelayEventNotifier
{
    public Task PublishAsync(RelayBusEvent busEvent, CancellationToken ct = default)
    {
        Interlocked.Increment(ref hub.Sequence);
        hub.SignalWaiters();
        return Task.CompletedTask;
    }

    public Task<bool> WaitForSignalAsync(long knownSeqId, TimeSpan timeout, CancellationToken ct = default) =>
        hub.WaitAsync(knownSeqId, timeout, ct);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class InMemoryRelayStore(InMemoryBusHub hub) : IRelayStore, IReviewSessionCompareExchange, IInferenceCacheCoordinator
{
    public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<long> GetLatestSequenceAsync(CancellationToken ct = default) =>
        Task.FromResult(Interlocked.Read(ref hub.Sequence));

    public async Task<AgentRegistration> UpsertAgentAsync(AgentRegistration agent, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            hub.Agents[agent.AgentId] = agent;
            Interlocked.Increment(ref hub.Sequence);
            return agent;
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<AgentRegistration>> ListAgentsAsync(CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            return hub.Agents.Values.OrderBy(a => a.AgentId, StringComparer.OrdinalIgnoreCase).ToList();
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task MarkAgentRateLimitedAsync(string agentId, DateTimeOffset rateLimitedUntilUtc, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            if (hub.Agents.TryGetValue(agentId, out var existing))
            {
                hub.Agents[agentId] = existing with { RateLimitedUntilUtc = rateLimitedUntilUtc };
            }
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<RelayThread> CreateOrUpdateThreadAsync(RelayThread thread, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            hub.Threads[thread.ThreadId] = thread;
            return thread;
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<RelayThread?> GetThreadAsync(string threadId, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            return hub.Threads.TryGetValue(threadId, out var t) ? t : null;
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<RelayThread>> ListThreadsAsync(int limit = 50, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            return hub.Threads.Values
                .OrderByDescending(t => t.UpdatedAtUtc)
                .Take(limit)
                .ToList();
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<RelayMessage> AppendMessageAsync(RelayMessage message, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            var seq = Interlocked.Increment(ref hub.Sequence);
            var persisted = message with { SeqId = seq };
            hub.Messages.Add(persisted);
            hub.SignalWaiters();
            return persisted;
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<RelayMessage>> QueryMessagesAsync(
        string? threadId = null,
        string? forAgentOrSelector = null,
        long afterSeqId = 0,
        int limit = 100,
        CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            AgentRegistration? targetAgent = null;
            if (!string.IsNullOrWhiteSpace(forAgentOrSelector))
            {
                hub.Agents.TryGetValue(forAgentOrSelector, out targetAgent);
            }

            var query = hub.Messages.Where(m => m.SeqId > afterSeqId);
            if (!string.IsNullOrWhiteSpace(threadId))
            {
                query = query.Where(m => string.Equals(m.ThreadId, threadId, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(forAgentOrSelector))
            {
                query = query.Where(m => MatchesRecipient(m.RecipientSelector, forAgentOrSelector, targetAgent));
            }

            return query.OrderBy(m => m.SeqId).Take(limit).ToList();
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<RelayMessage>> QueryRecentMessagesAsync(
        string threadId, long afterSeqId = 0, int limit = 30, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            return hub.Messages.AsEnumerable().Reverse().Where(m => m.SeqId > afterSeqId &&
                    string.Equals(m.ThreadId, threadId, StringComparison.OrdinalIgnoreCase))
                .Take(Math.Max(0, limit)).Reverse().ToArray();
        }
        finally { hub.Gate.Release(); }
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
        var byteLen = System.Text.Encoding.UTF8.GetByteCount(content);
        var record = new ArtifactRecord(
            ArtifactId: hash,
            Kind: kind,
            Title: title,
            MimeType: mimeType,
            Content: content,
            ByteLength: byteLen,
            EstimatedTokens: TokenEstimator.EstimateTokens(content),
            GitRef: gitRef,
            CreatedAtUtc: DateTimeOffset.UtcNow);

        await hub.Gate.WaitAsync(ct);
        try
        {
            if (!hub.Artifacts.TryGetValue(hash, out var existing))
            {
                hub.Artifacts[hash] = record;
                return record;
            }

            return existing;
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<ArtifactRecord?> GetArtifactAsync(string artifactId, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            return hub.Artifacts.TryGetValue(artifactId, out var art) ? art : null;
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<bool> TrySaveReviewSessionAsync(ReviewSession expected, ReviewSession updated, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            if (expected.ReviewId != updated.ReviewId || !hub.Reviews.TryGetValue(expected.ReviewId, out var current) ||
                RelayJson.Serialize(current) != RelayJson.Serialize(expected)) return false;
            hub.Reviews[updated.ReviewId] = updated;
            Interlocked.Increment(ref hub.Sequence);
            hub.SignalWaiters();
            return true;
        }
        finally { hub.Gate.Release(); }
    }

    public async Task<ReviewSession> SaveReviewSessionAsync(ReviewSession session, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            hub.Reviews[session.ReviewId] = session;
            Interlocked.Increment(ref hub.Sequence);
            hub.SignalWaiters();
            return session;
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<ReviewSession?> GetReviewSessionAsync(string reviewId, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            return hub.Reviews.TryGetValue(reviewId, out var r) ? r : null;
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<ReviewSession>> ListReviewSessionsAsync(
        string? threadId = null,
        ReviewState? stateFilter = null,
        CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            var q = hub.Reviews.Values.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(threadId))
            {
                q = q.Where(r => string.Equals(r.ThreadId, threadId, StringComparison.OrdinalIgnoreCase));
            }

            if (stateFilter.HasValue)
            {
                q = q.Where(r => r.State == stateFilter.Value);
            }

            return q.OrderByDescending(r => r.UpdatedAtUtc).ToList();
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<SwarmTask>> CreateSwarmTasksAsync(IReadOnlyList<SwarmTask> tasks, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            foreach (var t in tasks)
            {
                hub.SwarmTasks[t.TaskId] = t;
            }

            RefreshReadySwarmTasksUnsafe();
            Interlocked.Increment(ref hub.Sequence);
            hub.SignalWaiters();
            return tasks.Select(t => hub.SwarmTasks[t.TaskId]).ToList();
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<SwarmTask?> ClaimNextReadySwarmTaskAsync(
        AgentRegistration agent,
        TimeSpan leaseDuration,
        CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            PurgeExpiredLeasesUnsafe(now);
            RefreshReadySwarmTasksUnsafe();

            var candidates = hub.SwarmTasks.Values
                .Where(t => t.State == SwarmTaskState.Ready)
                .Where(t => t.RequiredRole == AgentRole.None || agent.Roles.HasFlag(t.RequiredRole))
                .OrderBy(t => t.PreferredFamily.HasValue && t.PreferredFamily.Value == agent.Family ? 0 : 1)
                .ThenBy(t => t.CreatedAtUtc)
                .ToList();

            foreach (var candidate in candidates)
            {
                if (HasConflictingLeaseUnsafe(agent.AgentId, candidate.FileGlobs))
                {
                    continue;
                }

                GrantLeasesUnsafe(agent.AgentId, candidate.TaskId, candidate.FileGlobs, now, now + leaseDuration);
                var claimed = candidate with
                {
                    State = SwarmTaskState.Leased,
                    AssignedAgentId = agent.AgentId,
                    UpdatedAtUtc = now
                };
                hub.SwarmTasks[claimed.TaskId] = claimed;
                Interlocked.Increment(ref hub.Sequence);
                hub.SignalWaiters();
                return claimed;
            }

            return null;
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<SwarmTask> CompleteSwarmTaskAsync(
        string taskId,
        string agentId,
        SwarmTaskState finalState,
        string resultSummary,
        IReadOnlyList<string> resultArtifactIds,
        CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            if (!hub.SwarmTasks.TryGetValue(taskId, out var existing))
            {
                throw new InvalidOperationException($"Swarm task '{taskId}' not found.");
            }

            SwarmTaskTransitions.ValidateCompletion(existing, finalState);

            var updated = existing with
            {
                State = finalState,
                ResultSummary = resultSummary,
                ResultArtifactIds = resultArtifactIds,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            hub.SwarmTasks[taskId] = updated;
            hub.FileLeases.RemoveAll(l => string.Equals(l.TaskId, taskId, StringComparison.OrdinalIgnoreCase));
            RefreshReadySwarmTasksUnsafe();
            Interlocked.Increment(ref hub.Sequence);
            hub.SignalWaiters();
            return updated;
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<SwarmTask?> UpdateSwarmTaskWorktreeAsync(
        string taskId,
        string worktreePath,
        string branchName,
        CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            if (!hub.SwarmTasks.TryGetValue(taskId, out var existing))
            {
                return null;
            }

            var updated = existing with
            {
                WorktreePath = worktreePath,
                BranchName = branchName,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            hub.SwarmTasks[taskId] = updated;
            return updated;
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<SwarmTask>> ListSwarmTasksAsync(string? threadId = null, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            RefreshReadySwarmTasksUnsafe();
            var q = hub.SwarmTasks.Values.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(threadId))
            {
                q = q.Where(t => string.Equals(t.ThreadId, threadId, StringComparison.OrdinalIgnoreCase));
            }

            return q.OrderBy(t => t.CreatedAtUtc).ToList();
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<(bool Acquired, IReadOnlyList<FileLease> Conflicts, IReadOnlyList<FileLease> Granted)> TryAcquireFileLeasesAsync(
        string ownerAgentId,
        string? taskId,
        IReadOnlyList<string> pathPatterns,
        TimeSpan ttl,
        CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            PurgeExpiredLeasesUnsafe(now);

            var conflicts = hub.FileLeases
                .Where(l => !string.Equals(l.OwnerAgentId, ownerAgentId, StringComparison.OrdinalIgnoreCase))
                .Where(l => pathPatterns.Any(p => FileGlobMatcher.PatternsOverlap(l.PathPattern, p)))
                .ToList();

            if (conflicts.Count > 0)
            {
                return (false, conflicts, []);
            }

            var granted = GrantLeasesUnsafe(ownerAgentId, taskId, pathPatterns, now, now + ttl);
            return (true, [], granted);
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task ReleaseFileLeasesAsync(string ownerAgentId, string? taskId = null, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            hub.FileLeases.RemoveAll(l =>
                string.Equals(l.OwnerAgentId, ownerAgentId, StringComparison.OrdinalIgnoreCase) &&
                (taskId is null || string.Equals(l.TaskId, taskId, StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<FileLease>> ListActiveFileLeasesAsync(CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            PurgeExpiredLeasesUnsafe(DateTimeOffset.UtcNow);
            return [.. hub.FileLeases];
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<CachedInferenceEntry?> TryGetCachedInferenceAsync(string cacheKey, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            if (hub.InferenceCache.TryGetValue(cacheKey, out var entry))
            {
                if (entry.ExpiresAtUtc > DateTimeOffset.UtcNow)
                {
                    return entry;
                }

                hub.InferenceCache.Remove(cacheKey);
            }

            return null;
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task PutCachedInferenceAsync(CachedInferenceEntry entry, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            hub.InferenceCache[entry.CacheKey] = entry;
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<bool> TryAcquireInferenceAsync(string cacheKey, string ownerToken, TimeSpan ttl, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        await hub.Gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (hub.InferenceReservations.TryGetValue(cacheKey, out var lease) && lease.Expires > now) return false;
            hub.InferenceReservations[cacheKey] = (ownerToken, now.Add(ttl));
            return true;
        }
        finally { hub.Gate.Release(); }
    }

    public async Task<bool> RenewInferenceAsync(string cacheKey, string ownerToken, TimeSpan ttl, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        await hub.Gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (!hub.InferenceReservations.TryGetValue(cacheKey, out var lease) || lease.Owner != ownerToken || lease.Expires <= now) return false;
            hub.InferenceReservations[cacheKey] = (ownerToken, now.Add(ttl)); return true;
        }
        finally { hub.Gate.Release(); }
    }

    public async Task<bool> CompleteInferenceAsync(CachedInferenceEntry entry, string ownerToken, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            if (!hub.InferenceReservations.TryGetValue(entry.CacheKey, out var lease) ||
                lease.Owner != ownerToken || lease.Expires <= DateTimeOffset.UtcNow) return false;
            hub.InferenceCache[entry.CacheKey] = entry;
            hub.InferenceReservations.Remove(entry.CacheKey);
            return true;
        }
        finally { hub.Gate.Release(); }
    }

    public async Task ReleaseInferenceAsync(string cacheKey, string ownerToken, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            if (hub.InferenceReservations.TryGetValue(cacheKey, out var lease) && lease.Owner == ownerToken)
                hub.InferenceReservations.Remove(cacheKey);
        }
        finally { hub.Gate.Release(); }
    }

    public async Task RecordTokenUsageAsync(TokenUsageEntry usage, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            hub.TokenLedger.Add(usage);
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public async Task<CostTelemetryReport> GetCostTelemetryReportAsync(string? threadId = null, CancellationToken ct = default)
    {
        await hub.Gate.WaitAsync(ct);
        try
        {
            var entries = string.IsNullOrWhiteSpace(threadId)
                ? hub.TokenLedger
                : hub.TokenLedger.Where(e => string.Equals(e.ThreadId, threadId, StringComparison.OrdinalIgnoreCase)).ToList();

            return BuildTelemetryReport(entries, hub.Reviews.Values.Where(r => string.IsNullOrWhiteSpace(threadId) || string.Equals(r.ThreadId, threadId, StringComparison.OrdinalIgnoreCase)).ToList());
        }
        finally
        {
            hub.Gate.Release();
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static bool MatchesRecipient(string selector, string targetAgentId, AgentRegistration? registeredAgent)
    {
        if (selector is "*" or "@all" ||
            string.Equals(selector, targetAgentId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return registeredAgent is not null && registeredAgent.MatchesSelector(selector);
    }

    public static CostTelemetryReport BuildTelemetryReport(
        IReadOnlyList<TokenUsageEntry> entries, IReadOnlyList<ReviewSession>? reviews = null)
    {
        reviews ??= [];
        // Only provider counters demonstrate a provider prefix-cache hit.
        var provider = entries.Where(e => e.UsageSource == "provider_reported" && !e.DeduplicatedHit).ToList();
        var providerInput = provider.Sum(e => (long)e.UncachedInputTokens + e.CachedReadTokens + e.CacheWriteTokens);
        var metered = entries.Where(e => e.Billing == BillingMode.MeteredApi && !e.DeduplicatedHit).ToList();
        var missing = metered.Count(e => e.UsageSource != "provider_reported");
        var unpriced = metered.Count(e => !e.EstimatedMeteredCostUsd.HasValue);
        var cohort = entries.Where(e => !string.IsNullOrWhiteSpace(e.ReviewId)).ToList();
        var cohortIds = cohort.Select(e => e.ReviewId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var outcomes = reviews.Where(r => cohortIds.Contains(r.ReviewId)).GroupBy(r => r.ReviewId, StringComparer.OrdinalIgnoreCase).Select(g => g.OrderBy(r => r.UpdatedAtUtc).Last()).ToList();
        var approved = outcomes.Count(r => r.State == ReviewState.Approved);
        var cohortMetered = cohort.Where(e => e.Billing == BillingMode.MeteredApi && !e.DeduplicatedHit).ToList();
        var cohortComplete = cohortMetered.All(e => e.UsageSource == "provider_reported" && e.EstimatedMeteredCostUsd.HasValue);
        var cohortTokensComplete = cohort.All(e => e.DeduplicatedHit || e.UsageSource is "provider_reported" or "local_estimate");
        var tasks = entries.Where(e => !string.IsNullOrWhiteSpace(e.TaskId)).GroupBy(e => e.TaskId).ToList();
        var latencies = tasks.Where(g => g.All(e => e.StartedAtUtc.HasValue && e.CompletedAtUtc.HasValue))
            .Select(g => Math.Max(0, (g.Max(e => e.CompletedAtUtc!.Value) - g.Min(e => e.StartedAtUtc!.Value)).TotalMilliseconds)).Order().ToList();
        double? Percentile(double p) => latencies.Count == 0 ? null : latencies[Math.Max(0, (int)Math.Ceiling(latencies.Count * p) - 1)];
        var actual = entries.Sum(e => e.ActualMeteredCostUsd);
        var pricedMetered = entries.Where(e => e.Billing == BillingMode.MeteredApi && e.EstimatedMeteredCostUsd.HasValue && (e.UsageSource == "provider_reported" || e.UsageSource == "relay_cache")).ToList();
        var baseline = pricedMetered.Sum(e => e.BaselineCostWithoutOptimizationUsd);
        var pricedActual = pricedMetered.Sum(e => e.EstimatedMeteredCostUsd!.Value);
        return new CostTelemetryReport(entries.Count, entries.Count(e => e.DeduplicatedHit),
            entries.Sum(e => (long)e.UncachedInputTokens), entries.Sum(e => (long)e.CachedReadTokens),
            entries.Sum(e => (long)e.CacheWriteTokens), entries.Sum(e => (long)e.OutputTokens),
            providerInput == 0 ? 0 : Math.Round((double)provider.Sum(e => (long)e.CachedReadTokens) / providerInput, 4),
            actual, baseline, Math.Max(0, baseline - pricedActual))
        {
            ProviderReportedInputTokens = provider.Sum(e => (long)e.UncachedInputTokens + e.CachedReadTokens + e.CacheWriteTokens),
            ProviderReportedOutputTokens = provider.Sum(e => (long)e.OutputTokens),
            CliEstimatedInputTokens = entries.Where(e => e.UsageSource == "local_estimate" && !e.DeduplicatedHit).Sum(e => (long)e.UncachedInputTokens + e.CachedReadTokens + e.CacheWriteTokens),
            CliEstimatedOutputTokens = entries.Where(e => e.UsageSource == "local_estimate" && !e.DeduplicatedHit).Sum(e => (long)e.OutputTokens),
            LegacyEstimatedInputTokens = entries.Where(e => e.UsageSource == "legacy_estimate" && !e.DeduplicatedHit).Sum(e => (long)e.UncachedInputTokens + e.CachedReadTokens + e.CacheWriteTokens),
            LegacyEstimatedOutputTokens = entries.Where(e => e.UsageSource == "legacy_estimate" && !e.DeduplicatedHit).Sum(e => (long)e.OutputTokens),
            UnknownUsageAttempts = entries.Count(e => e.UsageSource == "unknown"),
            BackendCalls = entries.Where(e => !e.DeduplicatedHit).Sum(e => e.BackendCalls),
            RetryAttempts = entries.Where(e => !string.IsNullOrWhiteSpace(e.InvocationId)).GroupBy(e => e.InvocationId).Sum(g => Math.Max(0, g.Where(e => !e.DeduplicatedHit).Sum(e => e.BackendCalls) - 1)),
            InvalidVerdicts = entries.Count(e => e.Outcome == "invalid_verdict"),
            HumanEscalations = outcomes.Count(r => r.State == ReviewState.EscalatedToHuman),
            AcceptedAutomatedReviews = approved,
            MissingMeteredUsageAttempts = missing, UnpricedMeteredAttempts = unpriced,
            AvoidedInputTokens = entries.Sum(e => (long)e.AvoidedInputTokens),
            AvoidedOutputTokens = entries.Sum(e => (long)e.AvoidedOutputTokens),
            EstimatedMeteredCostUsd = missing == 0 && unpriced == 0 ? metered.Sum(e => e.EstimatedMeteredCostUsd!.Value) : null,
            MeteredCostPerAcceptedReviewUsd = approved > 0 && cohortComplete ? cohortMetered.Sum(e => e.EstimatedMeteredCostUsd!.Value) / approved : null,
            TotalInputTokensPerAcceptedReview = approved > 0 && cohortTokensComplete ? (double)cohort.Where(e => !e.DeduplicatedHit).Sum(e => (long)e.UncachedInputTokens + e.CachedReadTokens + e.CacheWriteTokens) / approved : null,
            TotalOutputTokensPerAcceptedReview = approved > 0 && cohortTokensComplete ? (double)cohort.Where(e => !e.DeduplicatedHit).Sum(e => (long)e.OutputTokens) / approved : null,
            P50TaskLatencyMs = Percentile(.5), P95TaskLatencyMs = Percentile(.95),
            Attempts = entries.ToList(), ReviewOutcomes = outcomes
        };
    }

    private void RefreshReadySwarmTasksUnsafe()
    {
        var keys = hub.SwarmTasks.Keys.ToList();
        foreach (var id in keys)
        {
            var task = hub.SwarmTasks[id];
            if (task.State != SwarmTaskState.Pending)
            {
                continue;
            }

            var depsDone = task.DependsOnTaskIds.All(depId =>
                hub.SwarmTasks.TryGetValue(depId, out var dep) && dep.State == SwarmTaskState.Completed);

            if (depsDone)
            {
                hub.SwarmTasks[id] = task with { State = SwarmTaskState.Ready };
            }
        }
    }

    private void PurgeExpiredLeasesUnsafe(DateTimeOffset nowUtc) =>
        hub.FileLeases.RemoveAll(l => l.IsExpired(nowUtc));

    private bool HasConflictingLeaseUnsafe(string ownerAgentId, IReadOnlyList<string> globs) =>
        globs.Count > 0 &&
        hub.FileLeases.Any(l =>
            !string.Equals(l.OwnerAgentId, ownerAgentId, StringComparison.OrdinalIgnoreCase) &&
            globs.Any(g => FileGlobMatcher.PatternsOverlap(l.PathPattern, g)));

    private List<FileLease> GrantLeasesUnsafe(
        string ownerAgentId,
        string? taskId,
        IReadOnlyList<string> globs,
        DateTimeOffset acquiredAt,
        DateTimeOffset expiresAt)
    {
        var granted = new List<FileLease>(globs.Count);
        foreach (var pattern in globs)
        {
            var lease = new FileLease(
                LeaseId: $"lse-{Guid.NewGuid():N}"[..14],
                PathPattern: FileGlobMatcher.NormalizePattern(pattern),
                OwnerAgentId: ownerAgentId,
                TaskId: taskId,
                AcquiredAtUtc: acquiredAt,
                ExpiresAtUtc: expiresAt);
            hub.FileLeases.Add(lease);
            granted.Add(lease);
        }

        return granted;
    }
}

