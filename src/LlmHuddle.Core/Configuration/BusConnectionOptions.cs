using LlmHuddle.Core.Protocol;
using System.Data.Common;

namespace LlmHuddle.Core.Configuration;

public sealed record BusConnectionOptions(
    BusProviderKind Kind,
    string RawValue,
    string NormalizedTarget,
    string? ApiBearerToken = null)
{
    public const string DefaultRelativeSqlitePath = ".llm-huddle/huddle.db";
    public const string EnvironmentVariableName = "LLM_HUDDLE_BUS";
    public const string ApiKeyEnvironmentVariableName = "LLM_HUDDLE_API_KEY";

    public string DisplayTarget
    {
        get
        {
            if (Kind != BusProviderKind.Postgres) return NormalizedTarget;
            try
            {
                var connection = new DbConnectionStringBuilder { ConnectionString = NormalizedTarget };
                var display = new DbConnectionStringBuilder();
                foreach (var key in new[] { "Host", "Port", "Database" })
                    if (connection.TryGetValue(key, out var value)) display[key] = value;
                return display.ConnectionString;
            }
            catch (ArgumentException) { return "PostgreSQL (connection details hidden)"; }
        }
    }

    public override string ToString() => $"{Kind}: {DisplayTarget}";

    public static BusConnectionOptions Resolve(
        string? explicitBusUri = null,
        string? configuredBusUri = null,
        string? workspaceRoot = null)
    {
        var raw = !string.IsNullOrWhiteSpace(explicitBusUri)
            ? explicitBusUri
            : !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvironmentVariableName))
                ? Environment.GetEnvironmentVariable(EnvironmentVariableName)
                : configuredBusUri;

        return Parse(raw, workspaceRoot);
    }

    public static BusConnectionOptions Parse(string? rawUriOrPath, string? workspaceRoot = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(workspaceRoot)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(workspaceRoot);

        if (string.IsNullOrWhiteSpace(rawUriOrPath))
        {
            var defaultPath = Path.GetFullPath(Path.Combine(baseDir, DefaultRelativeSqlitePath));
            return new BusConnectionOptions(
                BusProviderKind.Sqlite,
                $"sqlite://{DefaultRelativeSqlitePath}",
                defaultPath);
        }

        var trimmed = rawUriOrPath.Trim();

        if (trimmed.StartsWith("memory://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("inmemory://", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "memory", StringComparison.OrdinalIgnoreCase))
        {
            var name = trimmed.Contains("://", StringComparison.Ordinal)
                ? trimmed[(trimmed.IndexOf("://", StringComparison.Ordinal) + 3)..].Trim('/')
                : "default";
            if (string.IsNullOrWhiteSpace(name))
            {
                name = "default";
            }

            return new BusConnectionOptions(BusProviderKind.Memory, trimmed, name);
        }

        if (trimmed.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            var connString = ConvertPostgresUriToConnectionString(trimmed);
            return new BusConnectionOptions(BusProviderKind.Postgres, trimmed, connString);
        }

        if (trimmed.Contains("Host=", StringComparison.OrdinalIgnoreCase) &&
            trimmed.Contains("Database=", StringComparison.OrdinalIgnoreCase))
        {
            return new BusConnectionOptions(BusProviderKind.Postgres, trimmed, trimmed);
        }

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(trimmed, UriKind.Absolute);
            string? token = Environment.GetEnvironmentVariable(ApiKeyEnvironmentVariableName);
            if (!string.IsNullOrEmpty(uri.Query))
            {
                foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = part.Split('=', 2);
                    if (kv.Length == 2 && string.Equals(kv[0], "token", StringComparison.OrdinalIgnoreCase))
                    {
                        token = Uri.UnescapeDataString(kv[1]);
                    }
                }
            }

            var cleanBase = $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}".TrimEnd('/');
            return new BusConnectionOptions(BusProviderKind.Http, trimmed, cleanBase, token);
        }

        var sqlitePath = trimmed.StartsWith("sqlite://", StringComparison.OrdinalIgnoreCase)
            ? trimmed["sqlite://".Length..]
            : trimmed;

        if (sqlitePath.StartsWith("~/", StringComparison.Ordinal) ||
            sqlitePath.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            sqlitePath = Path.Combine(home, sqlitePath[2..]);
        }
        else if (!Path.IsPathRooted(sqlitePath))
        {
            sqlitePath = Path.Combine(baseDir, sqlitePath);
        }

        var fullSqlitePath = Path.GetFullPath(sqlitePath);
        return new BusConnectionOptions(BusProviderKind.Sqlite, trimmed, fullSqlitePath);
    }

    private static string ConvertPostgresUriToConnectionString(string uriText)
    {
        var uri = new Uri(uriText, UriKind.Absolute);
        var host = uri.Host;
        var port = uri.Port > 0 ? uri.Port : 5432;
        var database = uri.AbsolutePath.Trim('/');
        if (string.IsNullOrWhiteSpace(database))
        {
            database = "llm_huddle";
        }

        string? username = null;
        string? password = null;
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            username = Uri.UnescapeDataString(parts[0]);
            if (parts.Length > 1)
            {
                password = Uri.UnescapeDataString(parts[1]);
            }
        }

        var segments = new List<string>
        {
            $"Host={host}",
            $"Port={port}",
            $"Database={database}"
        };

        if (!string.IsNullOrEmpty(username))
        {
            segments.Add($"Username={username}");
        }

        if (!string.IsNullOrEmpty(password))
        {
            segments.Add($"Password={password}");
        }

        if (!string.IsNullOrEmpty(uri.Query))
        {
            foreach (var param in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = param.Split('=', 2);
                var key = Uri.UnescapeDataString(kv[0]);
                var val = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : string.Empty;
                if (string.Equals(key, "sslmode", StringComparison.OrdinalIgnoreCase))
                {
                    segments.Add($"Ssl Mode={val}");
                }
                else
                {
                    segments.Add($"{key}={val}");
                }
            }
        }

        return string.Join(';', segments);
    }
}

public sealed class ModelBackendProfile
{
    public string ProfileId { get; init; } = string.Empty;
    // Bump when aliases, provider defaults, or external backend configuration changes.
    public string CacheRevision { get; init; } = "1";
    public string Kind { get; init; } = "cli"; // cli | anthropic | openai-compatible | gemini
    public ModelFamily Family { get; init; } = ModelFamily.Unknown;
    public string ModelId { get; init; } = string.Empty;
    public BillingMode Billing { get; init; } = BillingMode.SubscriptionCli;
    public AgentRole SupportedRoles { get; init; } = AgentRole.All;
    public bool IsLowCostTier { get; init; }

    // For CLI profiles (e.g. claude, codex, gemini)
    public string? Command { get; init; }
    public IReadOnlyList<string> Arguments { get; init; } = [];

    // For HTTP API profiles
    public string? EndpointUrl { get; init; }
    public string? ApiKeyEnvVar { get; init; }

    // Pricing per 1M tokens (used for metered spend & subscription savings telemetry)
    public decimal InputUsdPerMillion { get; init; } = 3.00m;
    public decimal CachedInputUsdPerMillion { get; init; } = 0.30m;
    public decimal CacheWriteUsdPerMillion { get; init; } = 3.75m;
    public decimal OutputUsdPerMillion { get; init; } = 15.00m;
}

public sealed record CodexProgressGrant(string ProjectId, string AgentId, string WorkspacePath);

public sealed class RelayWorkspaceConfig
{
    public List<CodexProgressGrant> CodexProgressGrants { get; set; } = [];
    public LlmHuddle.Core.Caching.ReviewContextPolicy ReviewContextPolicy { get; set; } = new();
    public string BusUri { get; set; } = $"sqlite://{BusConnectionOptions.DefaultRelativeSqlitePath}";
    // Set the same logical ID only for workspaces permitted to share read-only inference results.
    public string? CacheWorkspaceId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ResolvedWorkspaceRoot { get; set; }
    public int DefaultMaxReviewRounds { get; set; } = 3;
    public bool EnforceCrossFamilyReview { get; set; } = true;
    public int ContextCompactionTokenThreshold { get; set; } = 16_000;
    public int DefaultLeaseMinutes { get; set; } = 30;
    public List<string> PreflightCommands { get; set; } = [];
    // Interactive terminal launch entries are server configuration, never request-supplied commands.
    public List<LlmHuddle.Core.ManagedSessions.ManagedCliProvider> ManagedCliProviders { get; set; } =
    [
        new("claude", "Claude CLI", "claude", []),
        new("codex", "Codex CLI", "codex", []),
        new("gemini", "Gemini CLI", "gemini", [])
    ];
    // These text-only participants appear when their server-side API credentials and prices are configured.
    public Dictionary<string,string> PlanningApiProfiles { get; set; } = new(StringComparer.Ordinal) {
        ["api-openai"]="openai-api", ["api-anthropic"]="anthropic-api", ["api-gemini"]="gemini-api"
    };
    public Dictionary<string, ModelBackendProfile> Profiles { get; set; } = CreateDefaultProfiles();

    public static Dictionary<string, ModelBackendProfile> CreateDefaultProfiles() =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-cli"] = new ModelBackendProfile
            {
                ProfileId = "claude-cli",
                Kind = "cli",
                Family = ModelFamily.Claude,
                ModelId = "claude-sonnet-subscription",
                Billing = BillingMode.SubscriptionCli,
                Command = "claude",
                Arguments = ["-p", "{prompt}", "--output-format", "text"]
            },
            ["codex-cli"] = new ModelBackendProfile
            {
                ProfileId = "codex-cli",
                Kind = "cli",
                Family = ModelFamily.CodexGpt,
                ModelId = "codex-subscription",
                Billing = BillingMode.SubscriptionCli,
                Command = "codex",
                Arguments = ["exec", "{prompt}"]
            },
            ["gemini-cli"] = new ModelBackendProfile
            {
                ProfileId = "gemini-cli",
                Kind = "cli",
                Family = ModelFamily.Gemini,
                ModelId = "gemini-pro-subscription",
                Billing = BillingMode.SubscriptionCli,
                Command = "gemini",
                Arguments = ["-p", "{prompt}"]
            },
            ["anthropic-api"] = new ModelBackendProfile
            {
                ProfileId = "anthropic-api",
                Kind = "anthropic",
                Family = ModelFamily.Claude,
                ModelId = "claude-sonnet-4-5",
                Billing = BillingMode.MeteredApi,
                EndpointUrl = "https://api.anthropic.com/v1/messages",
                ApiKeyEnvVar = "ANTHROPIC_API_KEY",
                InputUsdPerMillion = 3.00m,
                CachedInputUsdPerMillion = 0.30m,
                CacheWriteUsdPerMillion = 3.75m,
                OutputUsdPerMillion = 15.00m
            },
            ["openai-api"] = new ModelBackendProfile
            {
                ProfileId = "openai-api",
                Kind = "openai-compatible",
                Family = ModelFamily.CodexGpt,
                ModelId = "gpt-5",
                Billing = BillingMode.MeteredApi,
                EndpointUrl = "https://api.openai.com/v1/chat/completions",
                ApiKeyEnvVar = "OPENAI_API_KEY",
                InputUsdPerMillion = 2.50m,
                CachedInputUsdPerMillion = 1.25m,
                CacheWriteUsdPerMillion = 2.50m,
                OutputUsdPerMillion = 10.00m
            },
            ["gemini-api"] = new ModelBackendProfile
            {
                ProfileId = "gemini-api",
                Kind = "gemini",
                Family = ModelFamily.Gemini,
                ModelId = "gemini-2.5-pro",
                Billing = BillingMode.MeteredApi,
                EndpointUrl = "https://generativelanguage.googleapis.com/v1beta",
                ApiKeyEnvVar = "GEMINI_API_KEY",
                InputUsdPerMillion = 1.25m,
                CachedInputUsdPerMillion = 0.125m,
                CacheWriteUsdPerMillion = 1.25m,
                OutputUsdPerMillion = 10.00m
            },
            ["gemini-flash-api"] = new ModelBackendProfile
            {
                ProfileId = "gemini-flash-api",
                Kind = "gemini",
                Family = ModelFamily.Gemini,
                ModelId = "gemini-2.5-flash",
                Billing = BillingMode.MeteredApi,
                IsLowCostTier = true,
                EndpointUrl = "https://generativelanguage.googleapis.com/v1beta",
                ApiKeyEnvVar = "GEMINI_API_KEY",
                InputUsdPerMillion = 0.15m,
                CachedInputUsdPerMillion = 0.0375m,
                CacheWriteUsdPerMillion = 0.15m,
                OutputUsdPerMillion = 0.60m
            },
            ["ollama-local"] = new ModelBackendProfile
            {
                ProfileId = "ollama-local",
                Kind = "openai-compatible",
                Family = ModelFamily.OllamaLocal,
                ModelId = "qwen2.5-coder:14b",
                Billing = BillingMode.LocalFree,
                IsLowCostTier = true,
                EndpointUrl = "http://localhost:11434/v1/chat/completions",
                InputUsdPerMillion = 0m,
                CachedInputUsdPerMillion = 0m,
                CacheWriteUsdPerMillion = 0m,
                OutputUsdPerMillion = 0m
            }
        };
}
