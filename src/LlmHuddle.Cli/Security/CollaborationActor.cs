using System.Text.Json;
using LlmHuddle.Cli.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace LlmHuddle.Cli.Security;

public sealed class CollaborationActor(IHttpContextAccessor http, bool requireHttpAgent = false)
{
    public const string AgentItemKey = "LlmHuddle.VerifiedAgent";

    internal string? CurrentAgent()
    {
        if (http.HttpContext?.Items[AgentItemKey] is string named) return named;
        if (requireHttpAgent) throw new McpException("Add your agent name to Huddle's address, such as /mcp?agent=codex.");
        return AgentIdentity.Current(null) is { } agent ? AgentIdentity.Require(agent).Split('.')[0] : null;
    }

    public string RequireAgent(string claimedAgentId)
    {
        var actual = CurrentAgent();
        if (actual is null || !string.Equals(actual, claimedAgentId, StringComparison.OrdinalIgnoreCase))
            throw Denied("identity_mismatch", "This connection belongs to another agent.");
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
    // Each tool checks which agent the connection belongs to (CurrentAgent/RequireAgent);
    // an agent ID argument is never trusted on its own. Owner decisions are not MCP tools at all.
    private static bool Allowed(string name) => name == "huddle_register" ||
        name.StartsWith("huddle_collab_", StringComparison.Ordinal) ||
        name.StartsWith("huddle_chat_", StringComparison.Ordinal) ||
        name.StartsWith("huddle_plan_", StringComparison.Ordinal) ||
        name is "huddle_blackboard_put" or "huddle_blackboard_get" or AntigravityApp.TaskTool or AntigravityApp.AnswerTool;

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
        return services.GetService<IHttpContextAccessor>()?.HttpContext?.Request is { } request ? AgentIdentity.Read(request)?.Tools ?? AgentToolSet.All : AgentToolSet.All;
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
                return new ListToolsResult { Tools = result.Tools.Where(t => Allowed(t.Name) && Listed(t.Name, tools) && (id == AntigravityApp.Identity || t.Name is not (AntigravityApp.TaskTool or AntigravityApp.AnswerTool))).ToList(), NextCursor = result.NextCursor };
            });
            filters.AddCallToolFilter(next => async (request, ct) =>
            {
                var actor = request.Services!.GetRequiredService<CollaborationActor>();
                if (actor.CurrentAgent() is not null)
                {
                    var parameters = request.Params ?? throw new McpException("A tool name is required.");
                    if (!Allowed(parameters.Name)) throw actor.Denied("tool_scope", "This connection cannot use this tool.");
                }
                return await next(request, ct);
            });
        });
}
