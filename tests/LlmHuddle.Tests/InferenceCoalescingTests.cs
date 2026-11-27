using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using LlmHuddle.Cli.Server;
using LlmHuddle.Infrastructure.Persistence.Postgres;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Execution;
using LlmHuddle.Infrastructure.Persistence;

namespace LlmHuddle.Tests;

public sealed class InferenceCoalescingTests
{
    private const string Verdict = """{"summary":"Reviewed","findings":[]}""";
    private sealed class Backend : IModelBackend
    {
        public string Kind => "test-cache";
        public int Calls;
        public Func<CancellationToken, Task<ModelExecutionResult>> Run = _ => Task.FromResult(Result());
        public Task<ModelExecutionResult> ExecuteAsync(ModelBackendProfile profile, CompiledPrompt prompt, string? workingDirectory, CancellationToken ct)
        { Interlocked.Increment(ref Calls); return Run(ct); }
    }
    private static ModelExecutionResult Result() => new(true, false, Verdict, 30, 0, 0, 10) { UsageSource = "provider_reported" };
    private static ModelBackendProfile Profile(string id = "review", string model = "model-v1", string endpoint = "https://one.invalid") => new()
    { ProfileId = id, Kind = "test-cache", Family = ModelFamily.CodexGpt, ModelId = model, EndpointUrl = endpoint };
    private static RelayCoordinatorService Coordinator(IRelayStore store, IRelayEventNotifier notifier, Backend backend) => new(store, notifier,
        [backend], new ProcessPreflightRunner(), new GitWorktreeManager(), new RelayWorkspaceConfig { Profiles = new() { ["review"] = Profile() } });
    private static string UriFor(string provider) => provider == "memory" ? $"memory://cache-{Guid.NewGuid():N}" :
        $"sqlite://{Path.Combine(Path.GetTempPath(), $"cache-{Guid.NewGuid():N}.db")}";

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task IndependentCoordinators_CoalesceAndKeepPerReviewLedger(string provider)
    {
        var options = BusConnectionOptions.Parse(UriFor(provider));
        var (first, firstNotifier) = RelayBusFactory.Create(options);
        var (second, secondNotifier) = RelayBusFactory.Create(options);
        await using var a = first; await using var b = second;
        await using var an = firstNotifier; await using var bn = secondNotifier;
        await a.InitializeAsync(); await b.InitializeAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new Backend { Run = async ct => { entered.TrySetResult(); await finish.Task.WaitAsync(ct); return Result(); } };
        var one = Coordinator(a, an, backend).AskModelWithCachingAsync(null, "code-review", "review", "+code", requireStructuredReview: true, reviewId: "one");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var two = Coordinator(b, bn, backend).AskModelWithCachingAsync(null, "code-review", "review", "+code", requireStructuredReview: true, reviewId: "two");
        await Task.Delay(100);
        Assert.Equal(1, backend.Calls);
        finish.SetResult();
        var results = await Task.WhenAll(one, two).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, backend.Calls);
        Assert.Single(results, r => r.Usage.DeduplicatedHit);
        Assert.Equal(new[] { "one", "two" }, results.Select(r => r.Usage.ReviewId).Order().ToArray());
        Assert.Equal(2, (await a.GetCostTelemetryReportAsync()).TotalInvocations);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task Reservations_ExpiredOwnerCannotPublishOrReleaseReplacement(string provider)
    {
        var options = BusConnectionOptions.Parse(UriFor(provider));
        var (store, notifier) = RelayBusFactory.Create(options);
        var (other, otherNotifier) = RelayBusFactory.Create(options);
        await using var a = store; await using var b = other;
        await using var an = notifier; await using var bn = otherNotifier;
        await a.InitializeAsync(); await b.InitializeAsync();
        var first = Assert.IsAssignableFrom<IInferenceCacheCoordinator>(a);
        var second = Assert.IsAssignableFrom<IInferenceCacheCoordinator>(b);
        Assert.True(await first.TryAcquireInferenceAsync("key", "old", TimeSpan.FromSeconds(30)));
        Assert.False(await second.TryAcquireInferenceAsync("key", "new", TimeSpan.FromSeconds(30)));
        Assert.True(await first.RenewInferenceAsync("key", "old", TimeSpan.FromMilliseconds(40)));
        await Task.Delay(80);
        Assert.True(await second.TryAcquireInferenceAsync("key", "new", TimeSpan.FromSeconds(30)));
        var entry = new CachedInferenceEntry("key", "code-review", ModelFamily.CodexGpt, "model", Verdict, 1, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.False(await first.CompleteInferenceAsync(entry with { ResponseText = "stale" }, "old"));
        await first.ReleaseInferenceAsync("key", "old");
        Assert.False(await first.TryAcquireInferenceAsync("key", "third", TimeSpan.FromMinutes(1)));
        Assert.True(await second.CompleteInferenceAsync(entry, "new"));
        Assert.Equal(Verdict, (await a.TryGetCachedInferenceAsync("key"))!.ResponseText);
    }

    [Theory]
    [InlineData("exception")]
    [InlineData("cancelled")]
    [InlineData("invalid")]
    [InlineData("truncated")]
    public async Task FailedOwnerReleasesReservationAndNeverPoisonsCache(string mode)
    {
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse(UriFor("memory")));
        await using var a = store; await using var n = notifier;
        await a.InitializeAsync();
        var backend = new Backend { Run = _ => mode switch
        {
            "exception" => throw new InvalidOperationException("broken"),
            "cancelled" => throw new OperationCanceledException(),
            "invalid" => Task.FromResult(Result() with { OutputText = "not a verdict" }),
            _ => Task.FromResult(Result() with { OutputTruncated = true })
        }};
        var coordinator = Coordinator(a, n, backend);
        try { await coordinator.AskModelWithCachingAsync(null, "code-review", "same", requireStructuredReview: true); }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException) { }
        backend.Run = _ => Task.FromResult(Result());
        var retry = await coordinator.AskModelWithCachingAsync(null, "code-review", "same", requireStructuredReview: true);
        Assert.False(retry.Usage.DeduplicatedHit);
        Assert.Equal(2, backend.Calls);
    }

    [Fact]
    public async Task UnrelatedInferencesOverlapAndSideEffectfulOperationsBypassCache()
    {
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse(UriFor("memory")));
        await using var a = store; await using var n = notifier;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var backend = new Backend { Run = async ct => { if (Interlocked.Increment(ref entered) == 2) both.TrySetResult(); await both.Task.WaitAsync(ct); return Result(); } };
        var coordinator = Coordinator(a, n, backend);
        await Task.WhenAll(coordinator.AskModelWithCachingAsync(null, "code-review", "one"), coordinator.AskModelWithCachingAsync(null, "code-review", "two")).WaitAsync(TimeSpan.FromSeconds(5));
        backend.Run = _ => Task.FromResult(Result());
        await coordinator.AskModelWithCachingAsync(null, "swarm-task", "one");
        await coordinator.AskModelWithCachingAsync(null, "swarm-task", "one");
        Assert.Equal(4, backend.Calls);
    }

    internal static async Task VerifyReservationContractAsync(IRelayStore a, IRelayStore b)
    {
        var key = "contract-" + Guid.NewGuid().ToString("N");
        var first = Assert.IsAssignableFrom<IInferenceCacheCoordinator>(a);
        var second = Assert.IsAssignableFrom<IInferenceCacheCoordinator>(b);
        var allocations = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            (i % 2 == 0 ? first : second).TryAcquireInferenceAsync(key, "owner-" + i, TimeSpan.FromSeconds(5))));
        Assert.Single(allocations, result => result);
        var owner = "owner-" + Array.FindIndex(allocations, x => x);
        Assert.False(await second.RenewInferenceAsync(key, "wrong", TimeSpan.FromSeconds(5)));
        Assert.True(await second.RenewInferenceAsync(key, owner, TimeSpan.FromSeconds(5)));
        var entry = new CachedInferenceEntry(key, "code-review", ModelFamily.CodexGpt, "model", Verdict, 1, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.False(await first.CompleteInferenceAsync(entry, "wrong"));
        Assert.True(await second.CompleteInferenceAsync(entry, owner));
        Assert.Equal(Verdict, (await a.TryGetCachedInferenceAsync(key))!.ResponseText);
        var expiredKey = key + "-expiry";
        Assert.True(await first.TryAcquireInferenceAsync(expiredKey, "expired", TimeSpan.FromMilliseconds(100)));
        await Task.Delay(180);
        Assert.False(await first.RenewInferenceAsync(expiredKey, "expired", TimeSpan.FromSeconds(5)));
        Assert.True(await second.TryAcquireInferenceAsync(expiredKey, "replacement", TimeSpan.FromSeconds(5)));
        await first.ReleaseInferenceAsync(expiredKey, "expired");
        Assert.False(await first.CompleteInferenceAsync(entry with { CacheKey = expiredKey, ResponseText = "stale" }, "expired"));
        Assert.True(await second.CompleteInferenceAsync(entry with { CacheKey = expiredKey }, "replacement"));
    }

    [PostgresFact]
    public async Task PostgresIndependentClients_AtomicInferenceReservations()
    {
        var connection = Environment.GetEnvironmentVariable("LLM_HUDDLE_TEST_POSTGRES")!;
        await using var a = new PostgresRelayStore(connection);
        await using var b = new PostgresRelayStore(connection);
        await a.InitializeAsync(); await b.InitializeAsync();
        await VerifyReservationContractAsync(a, b);
    }

    [Fact]
    public async Task HttpIndependentClients_AtomicInferenceReservations()
    {
        await using var app = RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse(UriFor("memory")), new RelayWorkspaceConfig(), "http://127.0.0.1:0");
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var (a, an) = RelayBusFactory.Create(BusConnectionOptions.Parse(address));
            var (b, bn) = RelayBusFactory.Create(BusConnectionOptions.Parse(address));
            await using (a) await using (b) await using (an) await using (bn)
                await VerifyReservationContractAsync(a, b);
        }
        finally { await app.StopAsync(); }
    }

    [Fact]
    public async Task ReservationHeartbeatKeepsOwnerAliveBeyondOriginalTtl()
    {
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse(UriFor("memory")));
        await using var a = store; await using var n = notifier;
        var coordinator = Assert.IsAssignableFrom<IInferenceCacheCoordinator>(a);
        // Keep a real store and real renewal timer, but leave seconds of scheduling headroom
        // during parallel cross-platform publishing instead of a 100 ms expiry margin.
        var ttl = TimeSpan.FromSeconds(3);
        Assert.True(await coordinator.TryAcquireInferenceAsync("heartbeat", "owner", ttl));
        await using (var lease = new InferenceReservationLease(coordinator, "heartbeat", "owner", ttl, CancellationToken.None))
        {
            await Task.Delay(ttl + TimeSpan.FromMilliseconds(500));
            lease.ThrowIfLost();
            Assert.False(await coordinator.TryAcquireInferenceAsync("heartbeat", "replacement", TimeSpan.FromMinutes(1)));
        }
        // Once renewal is disposed, expiry must permit takeover. Poll the real contract
        // rather than assuming the final heartbeat happened at one exact instant.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await coordinator.TryAcquireInferenceAsync("heartbeat", "replacement", TimeSpan.FromMinutes(1), deadline.Token))
            await Task.Delay(50, deadline.Token);
    }

    [Fact]
    public async Task WaiterCancellationDoesNotCancelOwnerOrPoisonCache()
    {
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse(UriFor("memory")));
        await using var a = store; await using var n = notifier;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new Backend { Run = async ct => { entered.TrySetResult(); await finish.Task.WaitAsync(ct); return Result(); } };
        var coordinator = Coordinator(a, n, backend);
        var owner = coordinator.AskModelWithCachingAsync(null, "code-review", "same");
        await entered.Task;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.AskModelWithCachingAsync(null, "code-review", "same", ct: cancellation.Token));
        finish.SetResult(); await owner;
        var hit = await coordinator.AskModelWithCachingAsync(null, "code-review", "same");
        Assert.True(hit.Usage.DeduplicatedHit); Assert.Equal(1, backend.Calls);
    }

    [Fact]
    public async Task CustomBackendExceedingOutputBudgetCannotReturnOrCacheVerdict()
    {
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse(UriFor("memory")));
        await using var a = store; await using var n = notifier;
        var backend = new Backend { Run = _ => Task.FromResult(Result() with { OutputTokens = 2048 }) };
        var coordinator = Coordinator(a, n, backend);
        await Assert.ThrowsAsync<ReviewContextCapacityException>(() => coordinator.AskModelWithCachingAsync(null, "code-review", "same", requireStructuredReview: true));
        backend.Run = _ => Task.FromResult(Result());
        var retry = await coordinator.AskModelWithCachingAsync(null, "code-review", "same", requireStructuredReview: true);
        Assert.False(retry.Usage.DeduplicatedHit); Assert.Equal(2, backend.Calls);
    }

    public class LegacyStoreProxy : System.Reflection.DispatchProxy
    {
        public IRelayStore Target = null!;
        public int CacheReads;
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IRelayStore.TryGetCachedInferenceAsync)) Interlocked.Increment(ref CacheReads);
            return method.Invoke(Target, args);
        }
    }

    [Fact]
    public async Task LegacyCustomStoreWithoutCoordinationBypassesCache()
    {
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse(UriFor("memory")));
        await using var a = store; await using var n = notifier;
        var proxy = System.Reflection.DispatchProxy.Create<IRelayStore, LegacyStoreProxy>();
        var tracking = (LegacyStoreProxy)(object)proxy; tracking.Target = a;
        var backend = new Backend();
        var coordinator = Coordinator(proxy, n, backend);
        await coordinator.AskModelWithCachingAsync(null, "code-review", "same");
        await coordinator.AskModelWithCachingAsync(null, "code-review", "same");
        Assert.Equal(2, backend.Calls); Assert.Equal(0, tracking.CacheReads);
    }

    private sealed class LegacyHubHandler : HttpMessageHandler
    {
        public int CacheReads;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.StartsWith("/api/v1/cache/", StringComparison.Ordinal))
                Interlocked.Increment(ref CacheReads);
            return Task.FromResult(new HttpResponseMessage(request.RequestUri!.AbsolutePath.Contains("reservations", StringComparison.Ordinal)
                ? System.Net.HttpStatusCode.NotFound : System.Net.HttpStatusCode.OK));
        }
    }

    [Fact]
    public async Task LegacyHttpHubWithoutCoordinationExecutesWithoutCacheReadsOrPublication()
    {
        var handler = new LegacyHubHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://legacy.invalid") };
        await using var store = new LlmHuddle.Infrastructure.Persistence.Http.HttpRelayStore("https://legacy.invalid", customClient: client);
        var (_, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse(UriFor("memory")));
        await using var n = notifier;
        var backend = new Backend(); var coordinator = Coordinator(store, n, backend);
        await coordinator.AskModelWithCachingAsync(null, "code-review", "same");
        await coordinator.AskModelWithCachingAsync(null, "code-review", "same");
        Assert.Equal(2, backend.Calls); Assert.Equal(0, handler.CacheReads);
    }

    [Fact]
    public async Task WorkspaceScopeDefaultsToResolvedRootAndExplicitLogicalIdentityIsPortable()
    {
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse(UriFor("memory")));
        await using var a = store; await using var n = notifier;
        var backend = new Backend(); var coordinator = Coordinator(a, n, backend);
        coordinator.Config.ResolvedWorkspaceRoot = Path.Combine(Path.GetTempPath(), "repo-one");
        await coordinator.AskModelWithCachingAsync(null, "code-review", "same");
        coordinator.Config.ResolvedWorkspaceRoot = Path.Combine(Path.GetTempPath(), "repo-two");
        var other = await coordinator.AskModelWithCachingAsync(null, "code-review", "same");
        Assert.False(other.Usage.DeduplicatedHit);
        coordinator.Config.CacheWorkspaceId = "portable-repo";
        await coordinator.AskModelWithCachingAsync(null, "code-review", "same");
        coordinator.Config.ResolvedWorkspaceRoot = Path.Combine(Path.GetTempPath(), "another-host-path");
        var portable = await coordinator.AskModelWithCachingAsync(null, "code-review", "same");
        Assert.True(portable.Usage.DeduplicatedHit); Assert.Equal(3, backend.Calls);
    }

    [Fact]
    public void CompleteKeySeparatesEffectiveContextBackendScopeAndSchema()
    {
        CompiledPrompt Compile(string history = "history", string epoch = "epoch", string adr = "adr", string instruction = "instruction", string delta = "delta") =>
            PromptCacheCompiler.Compile(new PromptCompilationRequest { AppendOnlyTurnSummaries = [history], CompactedEpochSummary = epoch,
                PinnedAdrText = adr, CurrentInstruction = instruction, DiffOrArtifactDelta = delta });
        string Key(CompiledPrompt? prompt = null, ModelBackendProfile? profile = null, string workspace = "repo", bool structured = true) =>
            DeduplicationKeyBuilder.BuildCompleteKey("code-review", prompt ?? Compile(), profile ?? Profile(), workspace, structured);
        var baseline = Key();
        Assert.StartsWith("v2:", baseline);
        Assert.Equal(baseline, Key());
        Assert.NotEqual(baseline, Key(Compile(history: "changed")));
        Assert.NotEqual(baseline, Key(Compile(epoch: "changed")));
        Assert.NotEqual(baseline, Key(Compile(adr: "changed")));
        Assert.NotEqual(baseline, Key(Compile(instruction: "changed")));
        Assert.NotEqual(baseline, Key(Compile(delta: "changed")));
        Assert.NotEqual(baseline, Key(profile: Profile(id: "other")));
        Assert.NotEqual(baseline, Key(profile: Profile(model: "other")));
        Assert.NotEqual(baseline, Key(profile: Profile(endpoint: "https://two.invalid")));
        Assert.NotEqual(baseline, Key(workspace: "other"));
        Assert.NotEqual(baseline, Key(structured: false));
        Assert.NotEqual(baseline, Key(Compile() with { OutputTokenLimit = 1024 }));
        var changedFlags = Compile() with { Blocks = Compile().Blocks.Select((block, i) => i == 0 ? block with { Cacheable = !block.Cacheable } : block).ToArray() };
        Assert.NotEqual(baseline, Key(changedFlags));
        Assert.NotEqual(baseline, DeduplicationKeyBuilder.BuildCompleteKey("code-review", Compile(), Profile(), "repo", true, "custom-backend-revision"));
        Assert.NotEqual(baseline, Key(profile: new ModelBackendProfile { ProfileId = "review", Kind = "test-cache", Family = ModelFamily.CodexGpt, ModelId = "model-v1", EndpointUrl = "https://one.invalid", CacheRevision = "2" }));
    }
}
