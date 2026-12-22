using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Cli.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace LlmHuddle.Cli.Security;

public sealed class CollaborationActor(IHttpContextAccessor http, WorkspaceConfig config, bool requireHttpAgent = false)
{
    public const string AgentItemKey = "LlmHuddle.VerifiedAgent";

    public static string IssueAgentToken(string agentId, string operatorKey, TimeSpan? lifetime = null)
    {
        agentId = agentId.Trim().ToLowerInvariant();
        if (!ValidAgentId(agentId)) throw new ArgumentException("Use 1–64 lowercase letters, digits, hyphens or underscores for the agent ID.");
        var expiry = DateTimeOffset.UtcNow.Add(lifetime ?? TimeSpan.FromDays(30)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var payload = $"lha1.{agentId}.{expiry}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}";
        return payload + "." + Convert.ToHexString(Sign(payload, operatorKey));
    }

    public static string? VerifyAgentToken(string token, string operatorKey)
    {
        if (token.Length > 256 || operatorKey.Length == 0) return null;
        var parts = token.Split('.');
        if (parts.Length != 5 || parts[0] != "lha1" || !ValidAgentId(parts[1]) ||
            !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var expiry) ||
            expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() || parts[3].Length != 32 || parts[4].Length != 64)
            return null;
        Span<byte> signature = stackalloc byte[32];
        if (Convert.FromHexString(parts[4], signature, out _, out _) != System.Buffers.OperationStatus.Done) return null;
        var expected = Sign(token[..token.LastIndexOf('.')], operatorKey);
        return CryptographicOperations.FixedTimeEquals(signature, expected) ? parts[1] : null;
    }

    private static bool ValidAgentId(string id) => id.Length is >= 1 and <= 64 &&
        id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');

    private static byte[] Sign(string payload, string key) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(payload));

    internal string? CurrentAgent()
    {
        if (http.HttpContext?.Items[AgentItemKey] is string verified) return verified;
        if (requireHttpAgent) throw new McpException("A verified HTTP agent credential is required.");
        var token = Environment.GetEnvironmentVariable("LLM_HUDDLE_AGENT_TOKEN");
        if (string.IsNullOrEmpty(token)) return null;
        var keyPath = Path.Combine(LocalHubCredentials.GetDirectory(config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory()), "operator.key");
        if (File.Exists(keyPath) && VerifyAgentToken(token, File.ReadAllText(keyPath).Trim()) is { } agentId) return agentId;
        throw new McpException("The local agent credential is invalid or expired.");
    }

    public string RequireAgent(string claimedAgentId)
    {
        var actual = CurrentAgent();
        if (actual is null || !string.Equals(actual, claimedAgentId, StringComparison.OrdinalIgnoreCase))
            throw Denied("identity_mismatch", "Use the operator-issued credential for this agent.");
        return actual;
    }

    internal McpException Denied(string reason, string message)
    {
        if (http.HttpContext is { } context)
            context.RequestServices?.GetService<ILoggerFactory>()?.CreateLogger("LlmHuddle.Operations.Mcp")
                .LogWarning("MCP access denied Reason={Reason} TraceId={TraceId}", reason, context.TraceIdentifier);
        return new McpException(message);
    }
}

public static class AgentToolPolicy
{
    // Each tool checks identity itself against the verified credential (CurrentAgent/RequireAgent);
    // an agent ID argument is never trusted on its own. Owner decisions are not MCP tools at all.
    private static bool Allowed(string name) => name == "huddle_register" ||
        name.StartsWith("huddle_collab_", StringComparison.Ordinal) ||
        name.StartsWith("huddle_chat_", StringComparison.Ordinal) ||
        name.StartsWith("huddle_plan_", StringComparison.Ordinal) ||
        name is "huddle_blackboard_put" or "huddle_blackboard_get";

    /// <summary>Tools for a turn on approved work that Huddle starts.</summary>
    internal static readonly string[] WorkTools = ["huddle_plan_inbox", "huddle_plan_read", "huddle_plan_discuss", "huddle_plan_step", "huddle_plan_receipt",
        "huddle_plan_review", "huddle_plan_checkpoint", "huddle_blackboard_get", "huddle_blackboard_put"];

    internal static bool Listed(string name, AgentToolSet tools) => tools switch
    {
        // Huddle posts the final answer of a chat turn, so the agent only ever needs to look something up.
        AgentToolSet.Chat => name is "huddle_plan_read" or "huddle_blackboard_get",
        AgentToolSet.Work => WorkTools.Contains(name),
        // Without project invitations, connected chats and the delivery receipts of host bridges.
        AgentToolSet.Threads => name is "huddle_register" || name.StartsWith("huddle_blackboard_", StringComparison.Ordinal) ||
            name.StartsWith("huddle_plan_", StringComparison.Ordinal) && name != "huddle_plan_delivery",
        _ => true
    };

    private static AgentToolSet ToolSet(IServiceProvider services)
    {
        if (services.GetService<IHttpContextAccessor>()?.HttpContext?.Request is not { } request) return AgentToolSet.All;
        var auth = request.Headers.Authorization.ToString();
        var issued = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && services.GetService<AgentLaunchCredentials>() is { } credentials
            ? credentials.ToolsFor(auth[7..]) : AgentToolSet.All;
        return issued == AgentToolSet.All && request.Query["tools"] == "threads" ? AgentToolSet.Threads : issued;
    }

    public static IMcpServerBuilder WithHuddleAgentPolicy(this IMcpServerBuilder server) =>
        server.WithRequestFilters(filters =>
        {
            filters.AddListToolsFilter(next => async (request, ct) =>
            {
                var actor = request.Services!.GetRequiredService<CollaborationActor>();
                var id = actor.CurrentAgent();
                var result = await next(request, ct);
                if (id is null) return result;
                var tools = ToolSet(request.Services!);
                return new ListToolsResult { Tools = result.Tools.Where(t => Allowed(t.Name) && Listed(t.Name, tools)).ToList(), NextCursor = result.NextCursor };
            });
            filters.AddCallToolFilter(next => async (request, ct) =>
            {
                var actor = request.Services!.GetRequiredService<CollaborationActor>();
                if (actor.CurrentAgent() is not null)
                {
                    var parameters = request.Params ?? throw new McpException("A tool name is required.");
                    if (!Allowed(parameters.Name)) throw actor.Denied("tool_scope", "The agent credential does not grant this tool.");
                }
                return await next(request, ct);
            });
        });
}
