using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using LlmHuddle.Cli.Security;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LlmHuddle.Cli.McpTools;

[McpServerToolType]
public sealed class ConnectedChatTools(ChatConnectionStore store, CollaborationActor actor, IHttpContextAccessor http)
{
    internal const string EndpointKey = "llm-huddle/chat-id";
    internal const string ProofKey = "llm-huddle/chat-proof";
    internal const string SetupHelp = "Use the llm-huddle connect adapter with a host-provided per-chat metadata key or a dedicated process for just this chat. Register from the intended chat first.";

    [McpServerTool(Name = "huddle_chat_register")]
    [Description("Enroll this chat in the owner's Connect chats picker. Host and title are display labels. Only a trusted local chat adapter can enroll. No conversation history or permissions are shared.")]
    public string Register(string host, string title, RequestContext<CallToolRequestParams> request, string? projectHint = null, [Description("Reserved for the host adapter. Leave unset.")] string? huddleHostTicket = null) =>
        Use(request, (agent, id, proof) =>
        {
            store.Inbox(agent, id, proof);
            return new { chatId = id };
        });

    [McpServerTool(Name = "huddle_chat_inbox")]
    [Description("List the active assignments approved for this enrolled chat. The agent name alone cannot open them.")]
    public string Inbox(RequestContext<CallToolRequestParams> request, [Description("Reserved for the host adapter. Leave unset.")] string? huddleHostTicket = null) =>
        Use(request, (agent, id, proof) => new { items = store.Inbox(agent, id, proof) });

    [McpServerTool(Name = "huddle_chat_read")]
    [Description("Read the assignment and messages shared on this exact chat connection.")]
    public string Read(string connectionId, RequestContext<CallToolRequestParams> request, [Description("Reserved for the host adapter. Leave unset.")] string? huddleHostTicket = null) =>
        Use(request, (agent, id, proof) => store.Read(agent, id, proof, connectionId));

    [McpServerTool(Name = "huddle_chat_send")]
    [Description("Send a message to the other enrolled chat for an approved assignment. Only the submitted message is shared.")]
    public string Send(string connectionId, string message, RequestContext<CallToolRequestParams> request, [Description("Reserved for the host adapter. Leave unset.")] string? huddleHostTicket = null) =>
        Use(request, (agent, id, proof) => store.Send(agent, id, proof, connectionId, message));

    private string Use<T>(RequestContext<CallToolRequestParams> request, Func<string,string,string,T> action)
    {
        var agent = actor.CurrentAgent() ?? throw new McpException("An authenticated agent connection is required.");
        var meta = request.Params?.Meta;
        var id = Value(meta, EndpointKey) ?? http.HttpContext?.Request.Headers["X-Huddle-Chat-Id"].FirstOrDefault();
        var proof = Value(meta, ProofKey) ?? http.HttpContext?.Request.Headers["X-Huddle-Chat-Proof"].FirstOrDefault();
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(proof)) throw new McpException(SetupHelp);
        try { return JsonSerializer.Serialize(action(agent, id, proof), HuddleJson.Options); }
        catch (UnauthorizedAccessException) { throw actor.Denied("chat_scope", "This chat does not have an active grant for that connection."); }
        catch (ArgumentException) { throw new McpException("Invalid chat connection or message."); }
        catch (KeyNotFoundException) { throw new McpException("This connection is unavailable."); }
    }

    internal static string? Value(JsonObject? meta, string key) =>
        meta?[key] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}
