using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Persistence.Postgres;
using Npgsql;

namespace LlmHuddle.Tests;

public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LLM_HUDDLE_TEST_POSTGRES")))
            Skip = "Set LLM_HUDDLE_TEST_POSTGRES to run live PostgreSQL integration tests.";
    }
}

public sealed class PostgresConcurrencyTests
{
    [PostgresFact]
    public async Task IndependentConnections_LeaseAllocationAndSwarmClaims_AreExclusive()
    {
        var connectionString = Environment.GetEnvironmentVariable("LLM_HUDDLE_TEST_POSTGRES")!;
        var schema = $"mr_test_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin))
            await create.ExecuteNonQueryAsync();

        var scoped = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
            {
                await using var initializer = new PostgresRelayStore(scoped);
                await initializer.InitializeAsync();
            }));
            await using var store = new PostgresRelayStore(scoped);
            await store.InitializeAsync();
            await using (var reader = new PostgresRelayStore(scoped))
            {
                await ReviewCostReportTests.VerifyRoundTripAsync(store, reader);
                await ReviewVerdictConcurrencyTests.VerifyCompareExchangeAsync(store, reader);
            }
            await using (var listener = new PostgresRelayEventNotifier(scoped))
            await using (var publisher = new PostgresRelayEventNotifier(scoped))
            {
                var knownSequence = await store.GetLatestSequenceAsync();
                var signal = listener.WaitForSignalAsync(knownSequence, TimeSpan.FromSeconds(5));
                // No persisted sequence is advanced: success requires LISTEN/NOTIFY across connections.
                for (var attempt = 0; attempt < 40 && !signal.IsCompleted; attempt++)
                {
                    await publisher.PublishAsync(new RelayBusEvent(knownSequence + 100, "integration.signal", null, "*", null, DateTimeOffset.UtcNow));
                    await Task.Delay(50);
                }
                Assert.True(await signal);
            }
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var racers = Enumerable.Range(0, 8).Select(async i =>
            {
                await using var worker = new PostgresRelayStore(scoped);
                await start.Task;
                return await worker.TryAcquireFileLeasesAsync($"worker-{i}", null,
                    [i % 2 == 0 ? "src/Auth/**" : "src/Auth/Login.cs"], TimeSpan.FromMinutes(5));
            }).ToArray();
            start.SetResult();
            var allocations = await Task.WhenAll(racers);
            Assert.Single(allocations, x => x.Acquired);
            Assert.Single(await store.ListActiveFileLeasesAsync());
            for (var i = 0; i < 8; i++) await store.ReleaseFileLeasesAsync($"worker-{i}");

            var now = DateTimeOffset.UtcNow;
            SwarmTask NewTask(string id, string glob, params string[] dependencies) => new(
                id, "concurrency", id, id, AgentRole.Coder, null, dependencies, [glob],
                dependencies.Length == 0 ? SwarmTaskState.Ready : SwarmTaskState.Pending,
                null, null, null, [], Environment.CurrentDirectory, now, now);
            await store.CreateSwarmTasksAsync([
                NewTask("auth-1", "src/Auth/**"), NewTask("auth-2", "src/Auth/Login.cs"),
                NewTask("billing", "src/Billing/**"), NewTask("dependent", "tests/**", "billing")]);
            var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
            {
                await using var worker = new PostgresRelayStore(scoped);
                var agent = new AgentRegistration($"worker-{i}", "Worker", ModelFamily.Custom, "model",
                    AgentRole.Coder, BillingMode.SubscriptionCli, [], Environment.CurrentDirectory, now, now);
                return await worker.ClaimNextReadySwarmTaskAsync(agent, TimeSpan.FromMinutes(5));
            }));
            var claimed = claims.OfType<SwarmTask>().ToArray();
            Assert.Equal(2, claimed.Length);
            Assert.Equal(2, claimed.Select(x => x.TaskId).Distinct().Count());
            var billing = Assert.Single(claimed, x => x.TaskId == "billing");
            await store.CompleteSwarmTaskAsync(billing.TaskId, billing.AssignedAgentId!, SwarmTaskState.Completed, "done", []);
            var next = await store.ClaimNextReadySwarmTaskAsync(new AgentRegistration(
                "next", "Next", ModelFamily.Custom, "model", AgentRole.Coder, BillingMode.SubscriptionCli, [], Environment.CurrentDirectory, now, now), TimeSpan.FromMinutes(5));
            Assert.Equal("dependent", next?.TaskId);

            var winningLease = Assert.Single(await store.ListActiveFileLeasesAsync(), x => x.TaskId!.StartsWith("auth-"));
            await store.ReleaseFileLeasesAsync(winningLease.OwnerAgentId, winningLease.TaskId);
            Assert.DoesNotContain(await store.ListActiveFileLeasesAsync(), x => x.TaskId == winningLease.TaskId);
            var shortLease = await store.TryAcquireFileLeasesAsync("expiring", null, ["expiry/**"], TimeSpan.FromMilliseconds(50));
            Assert.True(shortLease.Acquired);
            await Task.Delay(100);
            Assert.True((await store.TryAcquireFileLeasesAsync("replacement", null, ["expiry/file.cs"], TimeSpan.FromMinutes(1))).Acquired);
            // Leave no unrelated ready candidates for the claim/cancel race contract.
            foreach (var pending in (await store.ListSwarmTasksAsync()).Where(x => x.State == SwarmTaskState.Ready))
                await store.CompleteSwarmTaskAsync(pending.TaskId, "cancel", SwarmTaskState.Canceled, "test cleanup", []);
            await SwarmCancellationTests.VerifyRaceAsync(store);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}

