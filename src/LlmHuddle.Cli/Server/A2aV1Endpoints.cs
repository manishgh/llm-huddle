using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Persistence;

namespace LlmHuddle.Cli.Server;

/// <summary>The supported, non-streaming A2A 1.0 JSON-RPC surface.</summary>
public static class A2aV1Endpoints
{
    public static void Map(WebApplication app, bool requiresBearer)
    {
        app.MapGet("/.well-known/agent-card.json", (HttpContext ctx) =>
        {
            var legacy = RelayHttpHub.BuildAgentCard($"{ctx.Request.Scheme}://{ctx.Request.Host}");
            return Results.Json(new
            {
                legacy.Name, legacy.Description, legacy.Version,
                supportedInterfaces = new[] { new { url = $"{ctx.Request.Scheme}://{ctx.Request.Host}/a2a/v1", protocolBinding = "JSONRPC", protocolVersion = "1.0" } },
                capabilities = new { streaming = false, pushNotifications = false, extendedAgentCard = false },
                defaultInputModes = new[] { "text/plain" }, defaultOutputModes = new[] { "text/plain" },
                legacy.Skills,
                securitySchemes = requiresBearer ? new Dictionary<string, object> { ["bearer"] = new { httpAuthSecurityScheme = new { scheme = "Bearer" } } } : [],
                securityRequirements = requiresBearer ? new[] { new { schemes = new Dictionary<string, object> { ["bearer"] = new { list = Array.Empty<string>() } } } } : []
            }, RelayJson.Options);
        });

        app.MapPost("/a2a/v1", async (JsonElement request, RelayCoordinatorService coordinator, CancellationToken ct) =>
        {
            JsonElement? id = request.ValueKind == JsonValueKind.Object && request.TryGetProperty("id", out var identifier) ? identifier : null;
            IResult Error(int code, string message) => Results.Json(new A2aJsonRpcResponse("2.0", id, Error: new A2aJsonRpcError(code, message)), RelayJson.Options);
            if (request.ValueKind != JsonValueKind.Object || String(request, "jsonrpc") != "2.0" ||
                id is null || id.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) || String(request, "method") is not { } method)
                return Error(-32600, "Invalid Request");
            if (!request.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object)
                return Error(-32602, "params must be an object");
            if (!string.IsNullOrEmpty(String(p, "tenant"))) return Error(-32602, "Tenant routing is not supported");

            try
            {
                object result;
                switch (method)
                {
                    case "SendMessage":
                    {
                        if (!p.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
                            string.IsNullOrWhiteSpace(String(message, "messageId")) || String(message, "role") != "ROLE_USER" ||
                            !message.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array || parts.GetArrayLength() == 0)
                            return Error(-32602, "A user message with messageId and text parts is required");
                        if (!string.IsNullOrEmpty(String(message, "taskId")))
                            return Error(-32004, "Continuing existing tasks is not supported");
                        var text = new List<string>();
                        foreach (var part in parts.EnumerateArray())
                        {
                            if (part.ValueKind != JsonValueKind.Object || String(part, "text") is not { } content ||
                                part.TryGetProperty("raw", out _) || part.TryGetProperty("url", out _) || part.TryGetProperty("data", out _))
                                return Error(-32005, "Only text parts are supported");
                            text.Add(content);
                        }
                        if (p.TryGetProperty("configuration", out var configuration))
                        {
                            if (configuration.ValueKind != JsonValueKind.Object) return Error(-32602, "configuration must be an object");
                            if (configuration.TryGetProperty("taskPushNotificationConfig", out _)) return Error(-32003, "Push notifications are not supported");
                        }
                        var prompt = string.Join("\n", text);
                        if (string.IsNullOrWhiteSpace(prompt)) return Error(-32602, "Message text must not be empty");
                        var now = DateTimeOffset.UtcNow;
                        var taskId = $"a2a-{Guid.NewGuid():N}";
                        var contextId = String(message, "contextId");
                        if (string.IsNullOrWhiteSpace(contextId)) contextId = $"a2a-context-{Guid.NewGuid():N}";
                        var task = new SwarmTask(taskId, contextId, prompt.Length <= 80 ? prompt : prompt[..80], prompt,
                            AgentRole.Coder, null, [], [], SwarmTaskState.Ready, null, null, null, [], null, now, now);
                        await coordinator.PublishSwarmPlanAsync(contextId, "A2A Delegated Task", [task], ct);
                        await coordinator.SendMessageAsync(contextId, "a2a-remote-peer", ModelFamily.Custom, "@all", MessageIntent.SwarmTask,
                            task.Title, prompt, taskId: taskId, ct: ct);
                        result = new { task = await TaskDocument(task, coordinator.Store, ct) };
                        break;
                    }
                    case "GetTask":
                    case "CancelTask":
                    {
                        var taskId = String(p, "id");
                        if (string.IsNullOrWhiteSpace(taskId)) return Error(-32602, "Missing params.id");
                        var task = (await coordinator.Store.ListSwarmTasksAsync(null, ct)).FirstOrDefault(t => t.TaskId.Equals(taskId, StringComparison.OrdinalIgnoreCase));
                        if (task is null) return Error(-32001, "Task not found");
                        if (method == "CancelTask")
                        {
                            if (task.State is not (SwarmTaskState.Ready or SwarmTaskState.Pending))
                                return Error(-32002, "Task cannot be canceled");
                            try
                            {
                                task = await coordinator.Store.CompleteSwarmTaskAsync(taskId, "a2a-cancel", SwarmTaskState.Canceled, "Canceled via A2A RPC", [], ct);
                            }
                            catch (InvalidOperationException) { return Error(-32002, "Task cannot be canceled"); }
                        }
                        result = await TaskDocument(task, coordinator.Store, ct);
                        break;
                    }
                    default: return Error(-32601, "Method not found");
                }
                return Results.Json(new A2aJsonRpcResponse("2.0", id, result), RelayJson.Options);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return Error(-32603, "Internal error"); }
        });
    }

    private static string? String(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private static async Task<object> TaskDocument(SwarmTask task, IRelayStore store, CancellationToken ct)
    {
        var artifacts = new List<object>();
        foreach (var id in task.ResultArtifactIds)
        {
            if (await store.GetArtifactAsync(id, ct) is { } artifact)
                artifacts.Add(new { artifactId = artifact.ArtifactId, name = artifact.Title, parts = new[] { new { text = artifact.Content } } });
        }
        return new
        {
            id = task.TaskId, contextId = task.ThreadId,
            status = new { state = $"TASK_STATE_{A2aStateMapper.FromSwarmTaskState(task.State).Replace('-', '_').ToUpperInvariant()}", timestamp = task.UpdatedAtUtc },
            artifacts
        };
    }
}
