using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Cli.Server;

internal static class ProjectPlanningConnectionEndpoints
{
    internal sealed record Toggle([property: System.Text.Json.Serialization.JsonRequired] bool Enabled, bool OnlyIfMissing = false, string? Host = null);
    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/operator/projects/{projectId}/planning-connections");
        group.AddEndpointFilter(async (ctx, next) =>
        {
            var projectId = (string)ctx.HttpContext.Request.RouteValues["projectId"]!;
            var projects = ctx.HttpContext.RequestServices.GetRequiredService<ICollaborationService>();
            var p = (await projects.ListProjectsAsync(ct: ctx.HttpContext.RequestAborted)).FirstOrDefault(p => p.ProjectId == projectId);
            if (p is null) return Results.NotFound();
            if (p.RequestedByUserId != Environment.UserName) return Results.Json(new { error = "Only the requesting local owner can connect project planners." }, statusCode: 403);
            try { return await next(ctx); } catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); } catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message }); }
        });
        group.MapGet("", (string projectId, ProjectPlanningConnectionStore store) => Results.Ok(new { items = store.List(projectId) }));
        group.MapPut("/{agentId}", async (string projectId, string agentId, Toggle body, ProjectPlanningConnectionStore store, AgentRegistry bus, WorkspaceConfig config, CancellationToken ct) =>
        {
            if (body.OnlyIfMissing && !body.Enabled) return Results.BadRequest(new { error = "Only an automatic enable can be limited to new planning connections." });
            var existing = store.List(projectId).FirstOrDefault(c => c.AgentId == agentId);
            if (!body.Enabled && existing is not null) return Results.Ok(store.Set(projectId, agentId, existing.Host, existing.WorkspacePath, false));
            var root = Path.GetFullPath(config.ResolvedWorkspaceRoot ?? Environment.CurrentDirectory);
            var registration = (await bus.ListAgentsAsync(ct)).FirstOrDefault(a => a.AgentId == agentId);
            if (registration is null || agentId.StartsWith("api-", StringComparison.Ordinal) || !NativeDestinationService.SameFolder(registration.WorkspaceRoot, root))
                return Results.BadRequest(new { error = "A registered native participant in this node workspace is required." });
            var requestedHost = body.Host?.Trim().ToLowerInvariant();
            var host = registration.Family switch
            {
                ModelFamily.CodexGpt => "codex",
                ModelFamily.Claude => "claude",
                ModelFamily.Gemini => requestedHost is "gemini" or "agy" or "antigravity" ? requestedHost : "antigravity",
                _ => null
            };
            if (host is null) return Results.BadRequest(new { error = "This native family has no supported automatic planning adapter." });
            return Results.Ok(store.Set(projectId, agentId, host, root, body.Enabled, body.OnlyIfMissing));
        });
    }
}
