using Microsoft.AspNetCore.Http;

namespace LlmHuddle.Cli.Security;

/// <summary>How a tool on this computer says which agent it is: by name, in the address or in a header. The node serves this computer only.
/// The name can carry the list of tools worth showing, such as "codex.work".</summary>
internal static class AgentIdentity
{
    internal const string Header = "X-Huddle-Agent", Variable = "LLM_HUDDLE_AGENT";

    internal static bool Valid(string id) => id.Length is >= 1 and <= 64 && id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');

    internal static string Value(string agent, AgentToolSet tools = AgentToolSet.All) => tools == AgentToolSet.All ? agent : agent + "." + tools.ToString().ToLowerInvariant();

    /// <summary>For a tool that this node starts. Its own MCP settings can read the name from there.</summary>
    internal static IReadOnlyDictionary<string, string> Environment(string agent, AgentToolSet tools = AgentToolSet.All) =>
        new Dictionary<string, string>(StringComparer.Ordinal) { [Variable] = Value(agent, tools) };

    internal static string Address(string node, string value) => node + "?agent=" + value;

    internal static (string Agent, AgentToolSet Tools)? Read(HttpRequest request)
    {
        var value = request.Headers[Header].ToString();
        if (value.Length == 0) value = request.Query["agent"].ToString();
        var parts = value.Trim().ToLowerInvariant().Split('.');
        if (parts.Length > 2 || !Valid(parts[0])) return null;
        var list = parts.Length == 2 ? parts[1] : request.Query["tools"].ToString();
        return (parts[0], Enum.TryParse<AgentToolSet>(list, true, out var tools) && Enum.IsDefined(tools) ? tools : AgentToolSet.All);
    }

    /// <summary>The agent of a helper process: the one that Huddle started it for, or the one on its command line.</summary>
    internal static string? Current(string? option) =>
        (System.Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } started ? started : option)?.Trim().ToLowerInvariant();

    internal static string Require(string? value) => value is not null && Valid(value.Split('.')[0]) && !value.StartsWith("api-", StringComparison.Ordinal) ? value
        : throw new ArgumentException("Name the agent with --agent, for example --agent codex.");
}

/// <summary>Which Huddle tools a tool list contains. This limits what is listed, not what is allowed.</summary>
public enum AgentToolSet { All, Threads, Work, Chat }
