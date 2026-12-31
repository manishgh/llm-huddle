using LlmHuddle.Cli.Security;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Cli.Server;

internal static class ConnectedChatEndpoints
{
    internal const string EnrollmentPath = "/api/chat-endpoints/enroll";
    internal sealed record Enrollment(string Host, string Title, string? ProjectHint, string ChatId, string Proof);
    internal sealed record Approval(string LeftChatId, string RightChatId, string LeftRole, string RightRole, string Assignment);

    internal static void Map(WebApplication app)
    {
        // The agent names itself like on the MCP address. This cannot confer project access.
        app.MapPost(EnrollmentPath, (Enrollment request, HttpContext context, ChatConnectionStore store) =>
        {
            if (context.Items[CollaborationActor.AgentItemKey] is not string agent) return Results.Unauthorized();
            return Result(() => store.RegisterEndpoint(agent, request.Host, request.Title, request.ProjectHint, request.ChatId, request.Proof));
        });

        var owner = app.MapGroup("/api/operator");
        owner.MapGet("/projects/{projectId}", async (string projectId, ICollaborationService collaboration, CancellationToken ct) =>
        {
            var projects = await collaboration.ListProjectsAsync(ct: ct);
            return projects.FirstOrDefault(project => project.ProjectId == projectId) is { } project ? Results.Ok(project) : Results.NotFound();
        });
        owner.MapGet("/connected-chats", (ChatConnectionStore store) => Results.Ok(new { items = store.ListChats() }));
        var project = owner.MapGroup("/projects/{projectId}/chat-connections");
        project.AddEndpointFilter(async (context, next) =>
        {
            var id = context.HttpContext.Request.RouteValues["projectId"] as string;
            var collaboration = context.HttpContext.RequestServices.GetRequiredService<ICollaborationService>();
            var projects = await collaboration.ListProjectsAsync(ct: context.HttpContext.RequestAborted);
            var target = projects.FirstOrDefault(p => p.ProjectId == id);
            if (target is null) return Results.NotFound();
            if (context.HttpContext.Request.Method == "POST" && target.RequestedByUserId != Environment.UserName)
                return Results.Json(new { error = "Only the project's requesting user can manage its chat connections." }, statusCode: 403);
            return await next(context);
        });
        project.MapGet("", (string projectId, ChatConnectionStore store) => Results.Ok(new { items = store.ListConnections(projectId) }));
        project.MapPost("", (string projectId, Approval request, ChatConnectionStore store, HttpContext context) =>
            Result(() =>
            {
                var grant = store.Allow(projectId, request.LeftChatId, request.RightChatId, request.LeftRole, request.RightRole, request.Assignment);
                RecordDecision(context, "allow");
                return grant;
            }));
        project.MapPost("/{connectionId}/revoke", (string projectId, string connectionId, ChatConnectionStore store, HttpContext context) =>
            Result(() =>
            {
                var revoked = store.Revoke(projectId, connectionId);
                RecordDecision(context, "revoke");
                return revoked;
            }));
        project.MapGet("/{connectionId}/messages", (string projectId, string connectionId, ChatConnectionStore store) =>
            Result(() => new { items = store.Transcript(projectId, connectionId).Messages }));
    }

    private static void RecordDecision(HttpContext context, string decision) =>
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("LlmHuddle.Operations.ChatConnections")
            .LogInformation("Chat connection decision Decision={Decision} TraceId={TraceId}", decision, context.TraceIdentifier);

    private static IResult Result<T>(Func<T> action)
    {
        try { return Results.Ok(action()); }
        catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        catch (UnauthorizedAccessException) { return Results.Json(new { error = "Endpoint authentication failed." }, statusCode: 403); }
        catch (KeyNotFoundException) { return Results.NotFound(new { error = "The selected chat or connection was not found." }); }
        catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message }); }
    }
}
