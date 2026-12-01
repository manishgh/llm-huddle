namespace LlmHuddle.Core.Protocol;

/// <summary>An agent host that called <c>huddle_register</c> with its own credential.
/// The node matches <see cref="Family"/> and <see cref="WorkspaceRoot"/> before it connects a host for planning or work.</summary>
public sealed record AgentRegistration(
    string AgentId,
    string DisplayName,
    ModelFamily Family,
    string ModelId,
    BillingMode Billing,
    string WorkspaceRoot,
    DateTimeOffset RegisteredAtUtc,
    DateTimeOffset LastHeartbeatUtc)
{
    public static bool TryParseFamily(string value, out ModelFamily family)
    {
        if (Enum.TryParse(value, ignoreCase: true, out family) && Enum.IsDefined(family)) return true;
        family = value.Trim().ToLowerInvariant() switch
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
