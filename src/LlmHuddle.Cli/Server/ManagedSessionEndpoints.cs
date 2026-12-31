using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

public static class ManagedSessionEndpoints
{
    public sealed record StartRequest(string ProviderId, string Name, string RequestId, int Columns = 100, int Rows = 30, string? AgentId = null, string? ProjectId = null);
    public sealed record InputRequest(string Input, string RequestId);
    public sealed record StopRequest(string RequestId);
    public sealed record ResizeRequest(int Columns, int Rows);
    private static object View(ManagedSessionInfo session) => new { session.SessionId, session.ProviderId,
        session.ProviderName, session.Name, session.AgentId, session.ProjectId, session.State, session.Columns, session.Rows, session.ExitCode,
        session.CreatedAtUtc, session.ExitedAtUtc, session.FirstCursor, session.NextCursor };

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api/operator/sessions");
        api.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "Managed session not found." }); }
            catch (UnauthorizedAccessException) { return Results.StatusCode(StatusCodes.Status403Forbidden); }
            catch (RemoteComputerException e) { return Results.Conflict(new { error = e.Message }); }
            catch (ArgumentException) { return Results.BadRequest(new { error = "Check the provider, session name, request ID, input or terminal dimensions." }); }
            catch (Exception e) when (e is IOException or TimeoutException) { return Results.Json(new { error = "The agent terminals are not reachable. Try again." }, statusCode: StatusCodes.Status503ServiceUnavailable); }
            catch (InvalidOperationException) { return Results.Conflict(new { error = "This session action is unavailable. Check the provider installation and current session state." }); }
        });
        api.MapGet("/providers", async (IManagedSessionManager manager, CancellationToken ct) =>
            Results.Json(new { items = await manager.ListProvidersAsync(Environment.UserName, ct) }, HuddleJson.Options));
        api.MapGet("", async (IManagedSessionManager manager, int? offset, int? limit, CancellationToken ct) =>
        {
            var sessions = (await manager.ListAsync(Environment.UserName, ct)).OrderByDescending(s => s.CreatedAtUtc).ThenBy(s => s.SessionId).ToArray();
            var start = Math.Max(0, offset ?? 0); var count = Math.Clamp(limit ?? 30, 1, 100);
            return Results.Json(new { items = sessions.Skip(start).Take(count).Select(View), total = sessions.Length,
                nextOffset = (long)start + count < sessions.Length ? (int?)(start + count) : null }, HuddleJson.Options);
        });
        api.MapPost("", async (StartRequest request, IServiceProvider services, HttpContext context, ILoggerFactory logs, CancellationToken ct) =>
        {
            var session = await TerminalAgent.StartAsync(services, request, ct);
            Log(logs, context, "start", session.State);
            return Results.Json(View(session), HuddleJson.Options, statusCode: StatusCodes.Status201Created);
        });
        api.MapGet("/{sessionId}", async (string sessionId, IManagedSessionManager manager, CancellationToken ct) =>
        {
            var session = await manager.GetAsync(Environment.UserName, sessionId, ct);
            return session is null ? Results.NotFound() : Results.Json(View(session), HuddleJson.Options);
        });
        api.MapGet("/{sessionId}/output", async (string sessionId, IManagedSessionManager manager, long? afterCursor, int? maxCharacters, CancellationToken ct) =>
            Results.Json(await manager.ReadOutputAsync(Environment.UserName, sessionId, Math.Max(0, afterCursor ?? 0),
                Math.Clamp(maxCharacters ?? 32768, 1, 65536), ct), HuddleJson.Options));
        api.MapPost("/{sessionId}/input", async (string sessionId, InputRequest request, IManagedSessionManager manager,
            HttpContext context, ILoggerFactory logs, CancellationToken ct) =>
        {
            var session = await manager.WriteInputAsync(Environment.UserName, sessionId, request.Input, request.RequestId, ct);
            Log(logs, context, "input", session.State);
            return Results.Json(View(session), HuddleJson.Options);
        });
        api.MapPost("/{sessionId}/resize", async (string sessionId, ResizeRequest request, IManagedSessionManager manager,
            HttpContext context, ILoggerFactory logs, CancellationToken ct) =>
        {
            var session = await manager.ResizeAsync(Environment.UserName, sessionId, request.Columns, request.Rows, ct);
            Log(logs, context, "resize", session.State);
            return Results.Json(View(session), HuddleJson.Options);
        });
        api.MapPost("/{sessionId}/stop", async (string sessionId, StopRequest request, IManagedSessionManager manager,
            HttpContext context, ILoggerFactory logs, CancellationToken ct) =>
        {
            var session = await manager.StopAsync(Environment.UserName, sessionId, request.RequestId, ct);
            Log(logs, context, "stop", session.State);
            return Results.Json(View(session), HuddleJson.Options);
        });
    }

    private static void Log(ILoggerFactory logs, HttpContext context, string action, ManagedSessionState state) =>
        logs.CreateLogger("LlmHuddle.Operations.ManagedSessions").LogInformation(
            "Managed session action={Action} state={State} traceId={TraceId}", action, state, context.TraceIdentifier);
}

/// <summary>Chooses which registered agent a terminal speaks as.</summary>
internal static class TerminalAgent
{
    /// <summary>Opens the agent's tool in the project folder, on the computer where the agent runs.</summary>
    internal static async Task<ManagedSessionInfo> StartAsync(IServiceProvider services, ManagedSessionEndpoints.StartRequest request, CancellationToken ct)
    {
        var manager = services.GetRequiredService<IManagedSessionManager>();
        var remote = services.GetService<RemoteComputers>();
        if (request.AgentId is { } id && remote?.IsRemote(id) == true)
        {
            if (request.ProjectId is null) throw new RemoteComputerException("Open this agent's terminal from its project.");
            var place = remote.Place(request.ProjectId, id)!;
            var credentials = services.GetService<LlmHuddle.Cli.Security.AgentLaunchCredentials>()?.For(request.ProviderId, id, LlmHuddle.Cli.Security.AgentLaunchCredentials.Terminal);
            var command = await remote.TerminalAsync(place, request.ProviderId, request.RequestId, credentials ?? new Dictionary<string, string>(), ct);
            return await manager.StartConnectionAsync(Environment.UserName, command, request.Name, request.RequestId, request.Columns, request.Rows, id, request.ProjectId, ct);
        }
        var agent = await ResolveAsync(services.GetRequiredService<AgentRegistry>(), request.ProviderId, request.AgentId, ct, remote);
        return await manager.StartAsync(Environment.UserName, request.ProviderId, request.Name, request.RequestId, request.Columns, request.Rows, ct, agent,
            request.ProjectId, request.ProjectId is null ? null : services.GetService<NativeDestinationStore>()?.GetProjectWorkingFolder(request.ProjectId));
    }

    /// <summary>Uses the requested agent, or the only registered agent of that CLI's family on this computer. Null leaves the terminal without a Huddle credential.</summary>
    internal static async Task<string?> ResolveAsync(AgentRegistry agents, string providerId, string? requested, CancellationToken ct, RemoteComputers? remote = null)
    {
        ModelFamily? family = providerId switch
        {
            "codex" => ModelFamily.CodexGpt, "claude" => ModelFamily.Claude,
            "gemini" or "agy" or "antigravity" => ModelFamily.Gemini, _ => null
        };
        var matches = (await agents.ListAgentsAsync(ct)).Where(a => a.Family == family && remote?.IsRemote(a.AgentId) != true).Select(a => a.AgentId).ToArray();
        // Gemini CLI and Antigravity share a family. An agent of the tool itself comes first.
        var tool = providerId == "agy" ? "antigravity" : providerId;
        if (string.IsNullOrWhiteSpace(requested) && matches.Where(id => ProjectTeam.HostOf(id, family) == tool).ToArray() is { Length: > 0 } own) matches = own;
        if (string.IsNullOrWhiteSpace(requested)) return matches.Length == 1 ? matches[0] : null;
        return matches.FirstOrDefault(id => id.Equals(requested.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("Choose a registered agent that uses this CLI.");
    }
}
