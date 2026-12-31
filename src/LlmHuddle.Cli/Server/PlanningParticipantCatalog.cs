using System.Security.Cryptography;
using LlmHuddle.Infrastructure.Collaboration;
using System.Text.Json;
using LlmHuddle.Cli.McpTools;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.ManagedSessions;

namespace LlmHuddle.Cli.Server;

internal sealed record PlanningParticipant(string AgentId, string DisplayName, bool Registered, bool Listening,
    string? ManagedProviderId, bool CanLaunch, bool Metered, decimal MaxCallReserveUsd,
    string? NativeHost = null, bool CanConnectPlanning = false)
{
    /// <summary>The computer this agent runs on when it is not this one, and the projects in which it has a folder there.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? Computer { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? Projects { get; init; }
    /// <summary>What the owner has to do before this tool can answer.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? Missing { get; init; }
}

internal sealed class PlanningParticipantCatalog(WorkspaceConfig config, AgentRegistry bus, IManagedSessionManager sessions,
    PlanningListenerPresence presence, NativeDestinationStore? destinations = null, AntigravityApp? antigravity = null)
{
    internal const int MaxCalls = 12;
    internal const int OutputCap = 512;
    internal const int MaxInputBytes = 24_000;

    internal sealed record Route(string AgentId, ModelBackendProfile Profile, string Binding, decimal Reserve);

    internal IEnumerable<Route> Routes()
    {
        foreach (var (agent, key) in config.PlanningApiProfiles)
        {
            if (!agent.StartsWith("api-", StringComparison.Ordinal) || !config.Profiles.TryGetValue(key, out var profile) ||
                profile.Billing != BillingMode.MeteredApi || profile.Kind is not ("anthropic" or "openai-compatible" or "gemini") ||
                string.IsNullOrEmpty(profile.ApiKeyEnvVar) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(profile.ApiKeyEnvVar)) ||
                profile.InputUsdPerMillion <= 0 || profile.OutputUsdPerMillion <= 0) continue;
            var rate = new[] { profile.InputUsdPerMillion, profile.CachedInputUsdPerMillion, profile.CacheWriteUsdPerMillion }.Max();
            var reserve = decimal.Ceiling((MaxInputBytes + 1024) * rate + OutputCap * profile.OutputUsdPerMillion) / 1_000_000m;
            var hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                key,
                profile.ModelId,
                profile.Kind,
                profile.EndpointUrl,
                profile.ApiKeyEnvVar,
                profile.CacheRevision,
                reserve,
                profile.InputUsdPerMillion,
                profile.CachedInputUsdPerMillion,
                profile.CacheWriteUsdPerMillion,
                profile.OutputUsdPerMillion
            })));
            yield return new(agent, profile, key + "@" + hash, reserve);
        }
    }

    internal async Task<IReadOnlyList<PlanningParticipant>> ListAsync(CancellationToken ct)
    {
        var registrations = await bus.ListAgentsAsync(ct);
        var providers = await sessions.ListProvidersAsync(Environment.UserName, ct);
        var root = Path.GetFullPath(config.ResolvedWorkspaceRoot ?? Environment.CurrentDirectory);
        var items = new List<PlanningParticipant>();
        var defaults = new (string Id, string Name, ModelFamily Family)[]
        {
            ("codex", "Codex", ModelFamily.CodexGpt),
            ("claude", "Claude", ModelFamily.Claude),
            ("antigravity", "Antigravity", ModelFamily.Gemini),
            ("gemini", "Gemini CLI", ModelFamily.Gemini)
        };
        var claudeCliAvailable = InstalledCliNativeAdapter.ResolveInstalled("claude") is not null;
        var agyCliAvailable = PtyManagedSessionManager.ResolveExecutable("agy") is not null || antigravity?.Installed == true;
        var agyMissing = !agyCliAvailable && LocalHostDiscovery.HasDesktop("antigravity");

        void Add(string id, string name, string? provider, bool registered, string? nativeHost = null, bool canConnectPlanning = false)
        {
            if (string.IsNullOrWhiteSpace(id) || id.StartsWith("api-", StringComparison.OrdinalIgnoreCase) ||
                items.Any(x => x.AgentId.Equals(id, StringComparison.OrdinalIgnoreCase))) return;
            var launcher = providers.FirstOrDefault(p => p.ProviderId.Equals(provider, StringComparison.OrdinalIgnoreCase));
            var canLaunch = launcher?.Available == true || (nativeHost == "antigravity" && agyCliAvailable);
            items.Add(new(id, name, registered, presence.IsListening(id), launcher?.ProviderId, canLaunch, false, 0, nativeHost, canConnectPlanning)
                { Missing = nativeHost == "antigravity" && agyMissing ? AntigravityApp.Missing : null });
        }

        var places = destinations?.RemoteAgents() ?? new Dictionary<string, string>();
        var computers = destinations?.Computers().Select(c => c.Name).ToHashSet(StringComparer.Ordinal) ?? [];
        foreach (var (id, name, family) in defaults)
        {
            var nativeHost = id;
            var matches = registrations.Where(r => ProjectTeam.HostOf(r.AgentId, r.Family) == id && !places.ContainsKey(r.AgentId)).ToArray();
            if (matches.Length == 0) Add(id, name, id, false, nativeHost);
            foreach (var r in matches)
            {
                var supportsPlanning = (nativeHost is "codex" or "antigravity" or "gemini" || (nativeHost == "claude" && claudeCliAvailable)) &&
                    NativeDestinationService.SameFolder(r.WorkspaceRoot, root);
                Add(r.AgentId, r.DisplayName == id ? name : r.DisplayName, id, true, nativeHost, supportsPlanning);
            }
        }
        foreach (var r in registrations.Where(r => places.ContainsKey(r.AgentId)))
        {
            var host = defaults.LastOrDefault(d => d.Family == r.Family).Id;
            items.Add(new(r.AgentId, r.DisplayName, true, presence.IsListening(r.AgentId), host, computers.Contains(places[r.AgentId]), false, 0, host, true)
                { Computer = places[r.AgentId], Projects = destinations!.RemoteProjects(r.AgentId) });
        }
        foreach (var r in registrations) Add(r.AgentId, r.DisplayName, r.AgentId, true);
        foreach (var p in providers.Where(p => !defaults.Any(d => d.Id == p.ProviderId))) Add(p.ProviderId, p.DisplayName, p.ProviderId, false);
        foreach (var route in Routes())
            items.Add(new(route.AgentId, route.Profile.ModelId + " · API", false, false, null, false, true, route.Reserve));
        return items;
    }
}
