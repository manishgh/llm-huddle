using System.Text.Json.Serialization;

namespace LlmHuddle.Core.Protocol;

/// <summary>
/// Google / Linux Foundation Agent2Agent (A2A) protocol interoperability models.
/// </summary>
public sealed record A2aAgentCardDocument(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("capabilities")] A2aCapabilities Capabilities,
    [property: JsonPropertyName("defaultInputModes")] IReadOnlyList<string> DefaultInputModes,
    [property: JsonPropertyName("defaultOutputModes")] IReadOnlyList<string> DefaultOutputModes,
    [property: JsonPropertyName("skills")] IReadOnlyList<A2aSkill> Skills);

public sealed record A2aCapabilities(
    [property: JsonPropertyName("streaming")] bool Streaming,
    [property: JsonPropertyName("pushNotifications")] bool PushNotifications,
    [property: JsonPropertyName("stateTransitionHistory")] bool StateTransitionHistory);

public sealed record A2aSkill(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("tags")] IReadOnlyList<string> Tags);

public sealed record A2aJsonRpcRequest(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] System.Text.Json.JsonElement? Id,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params")] System.Text.Json.JsonElement? Params);

public sealed record A2aJsonRpcResponse(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] System.Text.Json.JsonElement? Id,
    [property: JsonPropertyName("result")] object? Result = null,
    [property: JsonPropertyName("error")] A2aJsonRpcError? Error = null);

public sealed record A2aJsonRpcError(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("message")] string Message);

public sealed record A2aPart(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("text")] string? Text = null);

public sealed record A2aMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("parts")] IReadOnlyList<A2aPart> Parts);

public sealed record A2aTaskStatus(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("message")] A2aMessage? Message,
    [property: JsonPropertyName("timestamp")] DateTimeOffset Timestamp);

public sealed record A2aArtifact(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("parts")] IReadOnlyList<A2aPart> Parts);

public sealed record A2aTask(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("status")] A2aTaskStatus Status,
    [property: JsonPropertyName("artifacts")] IReadOnlyList<A2aArtifact> Artifacts);

public static class A2aStateMapper
{
    public static string FromSwarmTaskState(SwarmTaskState state) => state switch
    {
        SwarmTaskState.Pending or SwarmTaskState.Ready => "submitted",
        SwarmTaskState.Leased or SwarmTaskState.InReview => "working",
        SwarmTaskState.Completed => "completed",
        SwarmTaskState.Failed => "failed",
        SwarmTaskState.Canceled => "canceled",
        _ => "unknown"
    };

    public static string FromReviewState(ReviewState state) => state switch
    {
        ReviewState.Draft or ReviewState.AwaitingReview => "working",
        ReviewState.PreflightFailed or ReviewState.ChangesRequested or ReviewState.EscalatedToHuman => "input-required",
        ReviewState.Approved => "completed",
        _ => "unknown"
    };
}
