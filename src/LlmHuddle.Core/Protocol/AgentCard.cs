namespace LlmHuddle.Core.Protocol;

public sealed record AgentRegistration(
    string AgentId,
    string DisplayName,
    ModelFamily Family,
    string ModelId,
    AgentRole Roles,
    BillingMode Billing,
    IReadOnlyList<string> Capabilities,
    string WorkspaceRoot,
    DateTimeOffset RegisteredAtUtc,
    DateTimeOffset LastHeartbeatUtc,
    DateTimeOffset? RateLimitedUntilUtc = null)
{
    public bool IsRateLimited(DateTimeOffset nowUtc) =>
        RateLimitedUntilUtc.HasValue && RateLimitedUntilUtc.Value > nowUtc;

    /// <summary>
    /// Evaluates recipient selectors such as:
    /// - "*" or "@all"
    /// - direct AgentId ("claude-coder")
    /// - "@role:reviewer"
    /// - "@family:!claude" or "@role:reviewer&!claude" (guarantees cross-model collaboration)
    /// </summary>
    public bool MatchesSelector(string selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
        {
            return false;
        }

        var trimmed = selector.Trim();
        if (trimmed is "*" or "@all")
        {
            return true;
        }

        if (!trimmed.StartsWith('@'))
        {
            return string.Equals(AgentId, trimmed, StringComparison.OrdinalIgnoreCase);
        }

        var clauses = trimmed[1..].Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var clause in clauses)
        {
            if (clause.StartsWith("role:", StringComparison.OrdinalIgnoreCase))
            {
                var roleName = clause["role:".Length..];
                if (!Enum.TryParse<AgentRole>(roleName, ignoreCase: true, out var role) || !Roles.HasFlag(role))
                {
                    return false;
                }
            }
            else if (clause.StartsWith("family:!", StringComparison.OrdinalIgnoreCase))
            {
                var excludedName = clause["family:!".Length..];
                if (TryParseFamily(excludedName, out var excluded) && Family == excluded)
                {
                    return false;
                }
            }
            else if (clause.StartsWith('!'))
            {
                var excludedName = clause[1..];
                if (TryParseFamily(excludedName, out var excluded) && Family == excluded)
                {
                    return false;
                }
            }
            else if (clause.StartsWith("family:", StringComparison.OrdinalIgnoreCase))
            {
                var targetName = clause["family:".Length..];
                if (!TryParseFamily(targetName, out var required) || Family != required)
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
        }

        return clauses.Length > 0;
    }

    public static bool TryParseFamily(string value, out ModelFamily family)
    {
        if (Enum.TryParse(value, ignoreCase: true, out family))
        {
            return true;
        }

        var normalized = value.Trim().ToLowerInvariant();
        family = normalized switch
        {
            "anthropic" => ModelFamily.Claude,
            "openai" or "gpt" or "codex" => ModelFamily.CodexGpt,
            "google" => ModelFamily.Gemini,
            "ollama" or "local" => ModelFamily.OllamaLocal,
            _ => ModelFamily.Unknown
        };
        return family != ModelFamily.Unknown;
    }
}
