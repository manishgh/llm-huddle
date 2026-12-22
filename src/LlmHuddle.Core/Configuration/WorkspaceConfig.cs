using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Core.Protocol;

namespace LlmHuddle.Core.Configuration;

/// <summary>A server-side model route used by text-only API planners. Prices are USD per one million tokens.</summary>
public sealed class ModelBackendProfile
{
    public string ProfileId { get; init; } = string.Empty;
    /// <summary>Bump when an external alias or provider default changes. It is part of a planner's pinned route.</summary>
    public string CacheRevision { get; init; } = "1";
    public string Kind { get; init; } = "openai-compatible"; // anthropic | openai-compatible | gemini
    public ModelFamily Family { get; init; } = ModelFamily.Unknown;
    public string ModelId { get; init; } = string.Empty;
    public BillingMode Billing { get; init; } = BillingMode.MeteredApi;
    public string? EndpointUrl { get; init; }
    public string? ApiKeyEnvVar { get; init; }
    public decimal InputUsdPerMillion { get; init; }
    public decimal CachedInputUsdPerMillion { get; init; }
    public decimal CacheWriteUsdPerMillion { get; init; }
    public decimal OutputUsdPerMillion { get; init; }
}

public sealed record CodexProgressGrant(string ProjectId, string AgentId, string WorkspacePath);

/// <summary>Contents of <c>.llm-huddle/config.json</c>. Every field is optional; missing fields use these defaults.</summary>
public sealed class WorkspaceConfig
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ResolvedWorkspaceRoot { get; set; }

    public List<CodexProgressGrant> CodexProgressGrants { get; set; } = [];

    // Interactive terminal launch entries are server configuration, never request-supplied commands.
    public List<ManagedCliProvider> ManagedCliProviders { get; set; } =
    [
        new("claude", "Claude CLI", "claude", []),
        new("codex", "Codex CLI", "codex", []),
        new("gemini", "Gemini CLI", "gemini", [])
    ];

    /// <summary>Agent terminals run in a small separate process, so they stay open while Huddle restarts. False ends them with the server.</summary>
    public bool KeepTerminalsRunning { get; set; } = true;

    // These text-only participants appear when their server-side API credentials and prices are configured.
    public Dictionary<string, string> PlanningApiProfiles { get; set; } = new(StringComparer.Ordinal)
    {
        ["api-openai"] = "openai-api", ["api-anthropic"] = "anthropic-api", ["api-gemini"] = "gemini-api"
    };

    public Dictionary<string, ModelBackendProfile> Profiles { get; set; } = CreateDefaultProfiles();

    public static Dictionary<string, ModelBackendProfile> CreateDefaultProfiles() =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["anthropic-api"] = new()
            {
                ProfileId = "anthropic-api", Kind = "anthropic", Family = ModelFamily.Claude, ModelId = "claude-sonnet-4-5",
                EndpointUrl = "https://api.anthropic.com/v1/messages", ApiKeyEnvVar = "ANTHROPIC_API_KEY",
                InputUsdPerMillion = 3.00m, CachedInputUsdPerMillion = 0.30m, CacheWriteUsdPerMillion = 3.75m, OutputUsdPerMillion = 15.00m
            },
            ["openai-api"] = new()
            {
                ProfileId = "openai-api", Kind = "openai-compatible", Family = ModelFamily.CodexGpt, ModelId = "gpt-5",
                EndpointUrl = "https://api.openai.com/v1/chat/completions", ApiKeyEnvVar = "OPENAI_API_KEY",
                InputUsdPerMillion = 2.50m, CachedInputUsdPerMillion = 1.25m, CacheWriteUsdPerMillion = 2.50m, OutputUsdPerMillion = 10.00m
            },
            ["gemini-api"] = new()
            {
                ProfileId = "gemini-api", Kind = "gemini", Family = ModelFamily.Gemini, ModelId = "gemini-2.5-pro",
                EndpointUrl = "https://generativelanguage.googleapis.com/v1beta", ApiKeyEnvVar = "GEMINI_API_KEY",
                InputUsdPerMillion = 1.25m, CachedInputUsdPerMillion = 0.125m, CacheWriteUsdPerMillion = 1.25m, OutputUsdPerMillion = 10.00m
            }
        };
}
