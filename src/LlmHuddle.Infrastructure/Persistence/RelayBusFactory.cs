using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Persistence.Http;
using LlmHuddle.Infrastructure.Persistence.InMemory;
using LlmHuddle.Infrastructure.Persistence.Postgres;
using LlmHuddle.Infrastructure.Persistence.Sqlite;

namespace LlmHuddle.Infrastructure.Persistence;

public static class RelayBusFactory
{
    public static (IRelayStore Store, IRelayEventNotifier Notifier) Create(BusConnectionOptions options)
    {
        return options.Kind switch
        {
            BusProviderKind.Memory => CreateMemory(options.NormalizedTarget),
            BusProviderKind.Sqlite => (
                new SqliteRelayStore(options.NormalizedTarget),
                new SqliteRelayEventNotifier(options.NormalizedTarget)),
            BusProviderKind.Postgres => (
                new PostgresRelayStore(options.NormalizedTarget),
                new PostgresRelayEventNotifier(options.NormalizedTarget)),
            BusProviderKind.Http => (
                new HttpRelayStore(options.NormalizedTarget, options.ApiBearerToken),
                new SseRelayEventNotifier(options.NormalizedTarget, options.ApiBearerToken)),
            _ => throw new ArgumentOutOfRangeException(nameof(options), $"Unsupported bus provider '{options.Kind}'.")
        };
    }

    private static (IRelayStore Store, IRelayEventNotifier Notifier) CreateMemory(string hubName)
    {
        var hub = InMemoryBusHub.GetOrCreate(hubName);
        return (new InMemoryRelayStore(hub), new InMemoryRelayEventNotifier(hub));
    }
}
