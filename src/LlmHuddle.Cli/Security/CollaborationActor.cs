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

public sealed class CollaborationActor(IHttpContextAccessor http, RelayWorkspaceConfig config, bool requireHttpAgent = false)
{
    public const string AgentItemKey = "LlmHuddle.VerifiedAgent";

    public static string IssueAgentToken(string agentId, string operatorKey)
    {
        agentId = agentId.Trim().ToLowerInvariant();
        if (!ValidAgentId(agentId)) throw new ArgumentException("Use 1–64 lowercase letters, digits, hyphens or underscores for the agent ID.");
        var expiry = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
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
    private static bool Allowed(string name) => name.StartsWith("huddle_collab_", StringComparison.Ordinal) ||
        name is "huddle_register" or "huddle_send" or "huddle_wait" or "huddle_chat_register" or "huddle_chat_inbox" or "huddle_chat_read" or "huddle_chat_send"
            or "huddle_plan_inbox" or "huddle_plan_read" or "huddle_plan_discuss" or "huddle_plan_role" or "huddle_plan_accept" or "huddle_plan_wait" or "huddle_plan_invite" or "huddle_plan_suggest" or "huddle_plan_delivery";

    public static IMcpServerBuilder WithHuddleAgentPolicy(this IMcpServerBuilder server) =>
        server.WithRequestFilters(filters =>
        {
            filters.AddListToolsFilter(next => async (request, ct) =>
            {
                var actor = request.Services!.GetRequiredService<CollaborationActor>();
                var id = actor.CurrentAgent();
                var result = await next(request, ct);
                if (id is null) return result;
                return new ListToolsResult { Tools = result.Tools.Where(t => Allowed(t.Name)).ToList(), NextCursor = result.NextCursor };
            });
            filters.AddCallToolFilter(next => async (request, ct) =>
            {
                var actor = request.Services!.GetRequiredService<CollaborationActor>();
                if (actor.CurrentAgent() is not null)
                {
                    var parameters = request.Params ?? throw new McpException("A tool name is required.");
                    if (!Allowed(parameters.Name)) throw actor.Denied("tool_scope", "The agent credential does not grant this tool.");
                    if (parameters.Name == "huddle_send" && parameters.Arguments is { } arguments)
                    {
                        var intents = arguments.Where(x => x.Key.Equals("intent", StringComparison.OrdinalIgnoreCase)).ToArray();
                        if (intents.Length > 1 || intents.Any(x => x.Value.ValueKind != JsonValueKind.String ||
                            !(string.Equals(x.Value.GetString(), "Chat", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(x.Value.GetString(), "DebateTurn", StringComparison.OrdinalIgnoreCase))))
                            throw actor.Denied("message_intent", "Agent chat supports Chat and DebateTurn messages.");
                    }
                    var identityField = parameters.Name switch
                    {
                        "huddle_register" or "huddle_wait" => "agentId",
                        "huddle_send" => "senderId",
                        _ => null
                    };
                    if (identityField is not null)
                    {
                        var claimed = parameters.Arguments?.Where(x => x.Key.Equals(identityField, StringComparison.OrdinalIgnoreCase)).ToArray();
                        if (claimed is not { Length: 1 } || claimed[0].Value.ValueKind != JsonValueKind.String)
                            throw actor.Denied("identity_required", "A single agent identity is required.");
                        actor.RequireAgent(claimed[0].Value.GetString()!);
                    }
                }
                return await next(request, ct);
            });
        });
}
