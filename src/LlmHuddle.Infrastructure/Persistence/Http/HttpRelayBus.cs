using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;

namespace LlmHuddle.Infrastructure.Persistence.Http;

public sealed record PutArtifactRequest(string Kind, string Title, string MimeType, string Content, string? GitRef);
public sealed record ClaimSwarmRequest(AgentRegistration Agent, double LeaseSeconds);
public sealed record CompleteSwarmRequest(string AgentId, SwarmTaskState FinalState, string ResultSummary, IReadOnlyList<string> ResultArtifactIds);
public sealed record UpdateWorktreeRequest(string WorktreePath, string BranchName);
public sealed record AcquireLeasesRequest(string OwnerAgentId, string? TaskId, IReadOnlyList<string> PathPatterns, double TtlSeconds);
public sealed record AcquireLeasesResponse(bool Acquired, IReadOnlyList<FileLease> Conflicts, IReadOnlyList<FileLease> Granted);
public sealed record SequenceResponse(long Sequence);
public sealed record RateLimitRequest(DateTimeOffset RateLimitedUntilUtc);

public sealed class SseRelayEventNotifier : IRelayEventNotifier
{
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private readonly CancellationTokenSource _cts = new();
    private Task? _sseLoop;
    private long _latestSseSeq;

    public SseRelayEventNotifier(string baseUrl, string? bearerToken = null, HttpClient? customClient = null)
    {
        _http = customClient ?? CreateClient(baseUrl, bearerToken, infiniteTimeout: true);
    }

    public async Task PublishAsync(RelayBusEvent busEvent, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/v1/events", busEvent, RelayJson.Options, ct);
        resp.EnsureSuccessStatusCode();
        Interlocked.Exchange(ref _latestSseSeq, Math.Max(_latestSseSeq, busEvent.SeqId));
        ReleaseWaiters();
    }

    public async Task<bool> WaitForSignalAsync(long knownSeqId, TimeSpan timeout, CancellationToken ct = default)
    {
        EnsureSseStarted();

        if (Interlocked.Read(ref _latestSseSeq) > knownSeqId)
        {
            return true;
        }

        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var seq = await FetchRemoteSeqSafeAsync(ct);
            if (seq > knownSeqId)
            {
                return true;
            }

            var rem = deadline - DateTimeOffset.UtcNow;
            if (rem <= TimeSpan.Zero)
            {
                break;
            }

            var slice = rem < TimeSpan.FromMilliseconds(250) ? rem : TimeSpan.FromMilliseconds(250);
            try
            {
                await _signal.WaitAsync(slice, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Slice timeout
            }

            if (Interlocked.Read(ref _latestSseSeq) > knownSeqId ||
                await FetchRemoteSeqSafeAsync(ct) > knownSeqId)
            {
                return true;
            }
        }

        return false;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        if (_sseLoop is not null)
        {
            try
            {
                await _sseLoop;
            }
            catch
            {
                // Stopped
            }
        }

        _cts.Dispose();
        _signal.Dispose();
        _http.Dispose();
    }

    private void EnsureSseStarted()
    {
        if (_sseLoop is not null)
        {
            return;
        }

        _sseLoop = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/events");
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                    using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, _cts.Token);
                    resp.EnsureSuccessStatusCode();

                    await using var stream = await resp.Content.ReadAsStreamAsync(_cts.Token);
                    using var reader = new StreamReader(stream);
                    while (!_cts.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(_cts.Token);
                        if (line is null)
                        {
                            break;
                        }

                        if (line.StartsWith("data:", StringComparison.Ordinal))
                        {
                            var json = line["data:".Length..].Trim();
                            if (!string.IsNullOrEmpty(json))
                            {
                                var evt = RelayJson.Deserialize<RelayBusEvent>(json);
                                Interlocked.Exchange(ref _latestSseSeq, Math.Max(_latestSseSeq, evt.SeqId));
                                ReleaseWaiters();
                            }
                        }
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
                        await Task.Delay(TimeSpan.FromMilliseconds(500), _cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        });
    }

    private async Task<long> FetchRemoteSeqSafeAsync(CancellationToken ct)
    {
        try
        {
            var resp = await _http.GetFromJsonAsync<SequenceResponse>("/api/v1/sequence", RelayJson.Options, ct);
            return resp?.Sequence ?? 0L;
        }
        catch
        {
            return 0L;
        }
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

    internal static HttpClient CreateClient(string baseUrl, string? bearerToken, bool infiniteTimeout)
    {
        var client = new HttpClient
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
            Timeout = infiniteTimeout ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(60)
        };
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        return client;
    }
}

public sealed class HttpRelayStore : IRelayStore, IReviewSessionCompareExchange, IInferenceCacheCoordinator
{
    private readonly HttpClient _http;

    public HttpRelayStore(string baseUrl, string? bearerToken = null, HttpClient? customClient = null)
    {
        _http = customClient ?? SseRelayEventNotifier.CreateClient(baseUrl, bearerToken, infiniteTimeout: false);
    }

    public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;

    public async Task<long> GetLatestSequenceAsync(CancellationToken ct = default)
    {
        var resp = await _http.GetFromJsonAsync<SequenceResponse>("/api/v1/sequence", RelayJson.Options, ct);
        return resp?.Sequence ?? 0L;
    }

    public async Task<AgentRegistration> UpsertAgentAsync(AgentRegistration agent, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/v1/agents", agent, RelayJson.Options, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<AgentRegistration>(RelayJson.Options, ct))!;
    }

    public async Task<IReadOnlyList<AgentRegistration>> ListAgentsAsync(CancellationToken ct = default) =>
        (await _http.GetFromJsonAsync<List<AgentRegistration>>("/api/v1/agents", RelayJson.Options, ct)) ?? [];

    public async Task MarkAgentRateLimitedAsync(string agentId, DateTimeOffset rateLimitedUntilUtc, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(
            $"/api/v1/agents/{Uri.EscapeDataString(agentId)}/rate-limit",
            new RateLimitRequest(rateLimitedUntilUtc),
            RelayJson.Options,
            ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<RelayThread> CreateOrUpdateThreadAsync(RelayThread thread, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/v1/threads", thread, RelayJson.Options, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<RelayThread>(RelayJson.Options, ct))!;
    }

    public async Task<RelayThread?> GetThreadAsync(string threadId, CancellationToken ct = default) =>
        await GetNullableAsync<RelayThread>($"/api/v1/threads/{Uri.EscapeDataString(threadId)}", ct);

    public async Task<IReadOnlyList<RelayThread>> ListThreadsAsync(int limit = 50, CancellationToken ct = default) =>
        (await _http.GetFromJsonAsync<List<RelayThread>>($"/api/v1/threads?limit={limit}", RelayJson.Options, ct)) ?? [];

    public async Task<RelayMessage> AppendMessageAsync(RelayMessage message, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/v1/messages", message, RelayJson.Options, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<RelayMessage>(RelayJson.Options, ct))!;
    }

    public async Task<IReadOnlyList<RelayMessage>> QueryMessagesAsync(
        string? threadId = null,
        string? forAgentOrSelector = null,
        long afterSeqId = 0,
        int limit = 100,
        CancellationToken ct = default)
    {
        var qs = new List<string> { $"afterSeqId={afterSeqId}", $"limit={limit}" };
        if (!string.IsNullOrWhiteSpace(threadId))
        {
            qs.Add($"threadId={Uri.EscapeDataString(threadId)}");
        }

        if (!string.IsNullOrWhiteSpace(forAgentOrSelector))
        {
            qs.Add($"forAgent={Uri.EscapeDataString(forAgentOrSelector)}");
        }

        return (await _http.GetFromJsonAsync<List<RelayMessage>>($"/api/v1/messages?{string.Join('&', qs)}", RelayJson.Options, ct)) ?? [];
    }

    public async Task<IReadOnlyList<RelayMessage>> QueryRecentMessagesAsync(
        string threadId, long afterSeqId = 0, int limit = 30, CancellationToken ct = default)
    {
        try
        {
            return await _http.GetFromJsonAsync<List<RelayMessage>>(
                $"/api/v1/messages/recent?threadId={Uri.EscapeDataString(threadId)}&afterSeqId={afterSeqId}&limit={limit}", RelayJson.Options, ct) ?? [];
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed)
        {
            return await LlmHuddle.Core.Services.RecentMessageReader.ReadFallbackAsync(this, threadId, afterSeqId, limit, ct);
        }
    }

    public async Task<ArtifactRecord> PutArtifactAsync(
        string kind,
        string title,
        string mimeType,
        string content,
        string? gitRef = null,
        CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(
            "/api/v1/artifacts",
            new PutArtifactRequest(kind, title, mimeType, content, gitRef),
            RelayJson.Options,
            ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<ArtifactRecord>(RelayJson.Options, ct))!;
    }

    public async Task<ArtifactRecord?> GetArtifactAsync(string artifactId, CancellationToken ct = default) =>
        await GetNullableAsync<ArtifactRecord>($"/api/v1/artifacts/{Uri.EscapeDataString(artifactId)}", ct);

    public async Task<bool> TrySaveReviewSessionAsync(ReviewSession expected, ReviewSession updated, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/v1/review-transitions",
            new ReviewSessionCompareExchangeRequest(expected, updated), RelayJson.Options, ct);
        // An older remote hub cannot safely apply this conditional transition.
        if (resp.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.NotImplemented) return false;
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<bool>(RelayJson.Options, ct);
    }

    public async Task<ReviewSession> SaveReviewSessionAsync(ReviewSession session, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/v1/reviews", session, RelayJson.Options, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<ReviewSession>(RelayJson.Options, ct))!;
    }

    public async Task<ReviewSession?> GetReviewSessionAsync(string reviewId, CancellationToken ct = default) =>
        await GetNullableAsync<ReviewSession>($"/api/v1/reviews/{Uri.EscapeDataString(reviewId)}", ct);

    public async Task<IReadOnlyList<ReviewSession>> ListReviewSessionsAsync(
        string? threadId = null,
        ReviewState? stateFilter = null,
        CancellationToken ct = default)
    {
        var qs = new List<string>();
        if (!string.IsNullOrWhiteSpace(threadId))
        {
            qs.Add($"threadId={Uri.EscapeDataString(threadId)}");
        }

        if (stateFilter.HasValue)
        {
            qs.Add($"state={stateFilter.Value}");
        }

        var suffix = qs.Count == 0 ? string.Empty : "?" + string.Join('&', qs);
        return (await _http.GetFromJsonAsync<List<ReviewSession>>($"/api/v1/reviews{suffix}", RelayJson.Options, ct)) ?? [];
    }

    public async Task<IReadOnlyList<SwarmTask>> CreateSwarmTasksAsync(IReadOnlyList<SwarmTask> tasks, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/v1/swarm/tasks", tasks, RelayJson.Options, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<List<SwarmTask>>(RelayJson.Options, ct)) ?? [];
    }

    public async Task<SwarmTask?> ClaimNextReadySwarmTaskAsync(
        AgentRegistration agent,
        TimeSpan leaseDuration,
        CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(
            "/api/v1/swarm/claim",
            new ClaimSwarmRequest(agent, leaseDuration.TotalSeconds),
            RelayJson.Options,
            ct);
        if (resp.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<SwarmTask>(RelayJson.Options, ct);
    }

    public async Task<SwarmTask> CompleteSwarmTaskAsync(
        string taskId,
        string agentId,
        SwarmTaskState finalState,
        string resultSummary,
        IReadOnlyList<string> resultArtifactIds,
        CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(
            $"/api/v1/swarm/tasks/{Uri.EscapeDataString(taskId)}/complete",
            new CompleteSwarmRequest(agentId, finalState, resultSummary, resultArtifactIds),
            RelayJson.Options,
            ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<SwarmTask>(RelayJson.Options, ct))!;
    }

    public async Task<SwarmTask?> UpdateSwarmTaskWorktreeAsync(
        string taskId,
        string worktreePath,
        string branchName,
        CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(
            $"/api/v1/swarm/tasks/{Uri.EscapeDataString(taskId)}/worktree",
            new UpdateWorktreeRequest(worktreePath, branchName),
            RelayJson.Options,
            ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<SwarmTask>(RelayJson.Options, ct);
    }

    public async Task<IReadOnlyList<SwarmTask>> ListSwarmTasksAsync(string? threadId = null, CancellationToken ct = default)
    {
        var suffix = string.IsNullOrWhiteSpace(threadId) ? string.Empty : $"?threadId={Uri.EscapeDataString(threadId)}";
        return (await _http.GetFromJsonAsync<List<SwarmTask>>($"/api/v1/swarm/tasks{suffix}", RelayJson.Options, ct)) ?? [];
    }

    public async Task<(bool Acquired, IReadOnlyList<FileLease> Conflicts, IReadOnlyList<FileLease> Granted)> TryAcquireFileLeasesAsync(
        string ownerAgentId,
        string? taskId,
        IReadOnlyList<string> pathPatterns,
        TimeSpan ttl,
        CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(
            "/api/v1/leases/acquire",
            new AcquireLeasesRequest(ownerAgentId, taskId, pathPatterns, ttl.TotalSeconds),
            RelayJson.Options,
            ct);
        resp.EnsureSuccessStatusCode();
        var body = (await resp.Content.ReadFromJsonAsync<AcquireLeasesResponse>(RelayJson.Options, ct))!;
        return (body.Acquired, body.Conflicts, body.Granted);
    }

    public async Task ReleaseFileLeasesAsync(string ownerAgentId, string? taskId = null, CancellationToken ct = default)
    {
        var qs = $"ownerAgentId={Uri.EscapeDataString(ownerAgentId)}" +
                 (taskId is null ? string.Empty : $"&taskId={Uri.EscapeDataString(taskId)}");
        using var resp = await _http.DeleteAsync($"/api/v1/leases?{qs}", ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<FileLease>> ListActiveFileLeasesAsync(CancellationToken ct = default) =>
        (await _http.GetFromJsonAsync<List<FileLease>>("/api/v1/leases", RelayJson.Options, ct)) ?? [];

    public async Task<CachedInferenceEntry?> TryGetCachedInferenceAsync(string cacheKey, CancellationToken ct = default) =>
        await GetNullableAsync<CachedInferenceEntry>($"/api/v1/cache/{Uri.EscapeDataString(cacheKey)}", ct);

    public async Task PutCachedInferenceAsync(CachedInferenceEntry entry, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/v1/cache", entry, RelayJson.Options, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<bool> TryAcquireInferenceAsync(string cacheKey, string ownerToken, TimeSpan ttl, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("/api/v1/cache/reservations/acquire", new InferenceReservationRequest(cacheKey, ownerToken, ttl.TotalSeconds), RelayJson.Options, ct);
        // A legacy hub cannot coordinate safely; callers may execute without caching.
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) throw new NotSupportedException("Hub does not support inference reservations.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<bool>(RelayJson.Options, ct);
    }

    public async Task<bool> RenewInferenceAsync(string cacheKey, string ownerToken, TimeSpan ttl, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("/api/v1/cache/reservations/renew", new InferenceReservationRequest(cacheKey, ownerToken, ttl.TotalSeconds), RelayJson.Options, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<bool>(RelayJson.Options, ct);
    }

    public async Task<bool> CompleteInferenceAsync(CachedInferenceEntry entry, string ownerToken, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("/api/v1/cache/reservations/complete", new InferenceCompletionRequest(entry, ownerToken), RelayJson.Options, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<bool>(RelayJson.Options, ct);
    }

    public async Task ReleaseInferenceAsync(string cacheKey, string ownerToken, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("/api/v1/cache/reservations/release", new InferenceReservationRequest(cacheKey, ownerToken, 0), RelayJson.Options, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task RecordTokenUsageAsync(TokenUsageEntry usage, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync("/api/v1/telemetry/usage", usage, RelayJson.Options, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<CostTelemetryReport> GetCostTelemetryReportAsync(string? threadId = null, CancellationToken ct = default)
    {
        var suffix = string.IsNullOrWhiteSpace(threadId) ? "?includeTrace=true" : $"?includeTrace=true&threadId={Uri.EscapeDataString(threadId)}";
        return (await _http.GetFromJsonAsync<CostTelemetryReport>($"/api/v1/telemetry/report{suffix}", RelayJson.Options, ct))!;
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<T?> GetNullableAsync<T>(string path, CancellationToken ct) where T : class
    {
        using var resp = await _http.GetAsync(path, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<T>(RelayJson.Options, ct);
    }
}

