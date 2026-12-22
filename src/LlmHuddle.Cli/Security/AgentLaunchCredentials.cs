namespace LlmHuddle.Cli.Security;

/// <summary>Issues the credential for a CLI that this node starts for one agent. The CLI's own MCP settings read it from its
/// environment, so the process speaks as that agent and never receives the node's keys or another agent's credential.</summary>
public sealed class AgentLaunchCredentials(string? operatorKey)
{
    /// <summary>A handoff turn may run for 15 minutes, so its credential ends soon after.</summary>
    public static readonly TimeSpan Turn = TimeSpan.FromMinutes(20);
    /// <summary>Matches a credential issued with <c>agent-token</c>.</summary>
    public static readonly TimeSpan Terminal = TimeSpan.FromDays(30);

    public IReadOnlyDictionary<string, string> For(string host, string agentId, TimeSpan lifetime)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(operatorKey)) return result;
        var token = CollaborationActor.IssueAgentToken(agentId, operatorKey, lifetime);
        // The documented Claude and Codex settings name either the host or the agent.
        foreach (var name in new[] { "AGENT", host, agentId })
            result["LLM_HUDDLE_" + name.Replace('-', '_').ToUpperInvariant() + "_TOKEN"] = token;
        return result;
    }
}
