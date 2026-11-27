using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Persistence;

namespace LlmHuddle.Tests;

public sealed class SwarmCancellationTests
{
    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task QueuedCancellation_IsAtomicAgainstClaimAndCannotBeOverwritten(string provider)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mr-cancel-{Guid.NewGuid():N}.db");
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse(
            provider == "memory" ? $"memory://{Guid.NewGuid():N}" : $"sqlite://{path}"));
        await using (store)
        await using (notifier)
        {
            await store.InitializeAsync();
            await VerifyRaceAsync(store);
        }
        if (provider == "sqlite")
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    internal static async Task VerifyRaceAsync(IRelayStore store)
    {
        var now = DateTimeOffset.UtcNow;
        var agent = new AgentRegistration("racer", "Racer", ModelFamily.Custom, "model", AgentRole.Coder,
            BillingMode.SubscriptionCli, [], Environment.CurrentDirectory, now, now);
        var canceledId = $"queued-cancel-{Guid.NewGuid():N}";
        await store.CreateSwarmTasksAsync([new SwarmTask(canceledId, "cancel-race", "Queued", "Queued", AgentRole.Coder,
            null, [], [], SwarmTaskState.Ready, null, null, null, [], null, now, now)]);
        await store.CompleteSwarmTaskAsync(canceledId, "cancel", SwarmTaskState.Canceled, "cancel", []);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompleteSwarmTaskAsync(canceledId, agent.AgentId, SwarmTaskState.Completed, "late completion", []));
        for (var iteration = 0; iteration < 10; iteration++)
        {
            var id = $"cancel-race-{Guid.NewGuid():N}";
            await store.CreateSwarmTasksAsync([new SwarmTask(id, "cancel-race", "Race", "Race", AgentRole.Coder,
                null, [], [], SwarmTaskState.Ready, null, null, null, [], null, now, now)]);
            var claim = store.ClaimNextReadySwarmTaskAsync(agent, TimeSpan.FromMinutes(1));
            async Task<bool> Cancel()
            {
                try { await store.CompleteSwarmTaskAsync(id, "cancel", SwarmTaskState.Canceled, "cancel", []); return true; }
                catch (InvalidOperationException) { return false; }
            }
            var cancel = Cancel();
            await Task.WhenAll(claim, cancel);
            Assert.Equal(await cancel, (await claim) is null);
            var state = Assert.Single(await store.ListSwarmTasksAsync("cancel-race"), task => task.TaskId == id).State;
            Assert.Equal(await cancel ? SwarmTaskState.Canceled : SwarmTaskState.Leased, state);
            if (await cancel)
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompleteSwarmTaskAsync(id, agent.AgentId, SwarmTaskState.Completed, "late completion", []));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompleteSwarmTaskAsync(id, "cancel", SwarmTaskState.Canceled, "too late", []));
        }
    }
}
