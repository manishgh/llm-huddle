using LlmHuddle.Core.Collaboration;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace LlmHuddle.Cli.Server;

internal static class WorkspaceTrashEndpoints
{
    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/operator/trash");
        group.MapGet("", (PlanningHuddleStore store) => Results.Ok(new { items = store.ListTrash(Environment.UserName) }));
        group.MapPost("/move/{projectId}/{threadId?}", async (string projectId, string? threadId,
            ICollaborationService projects, PlanningHuddleStore store, CancellationToken ct) =>
        {
            var owner = Environment.UserName;
            var project = (await projects.ListProjectsAsync(owner, ct)).FirstOrDefault(p => p.ProjectId == projectId);
            if (project is null) return Results.NotFound();
            try { store.MoveToTrash(owner, projectId, project.Name, threadId); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            return Results.Ok(new { moved = true });
        });
        group.MapPost("/restore/{projectId}/{threadId?}", (string projectId, string? threadId, PlanningHuddleStore store) =>
        {
            try { return store.RestoreFromTrash(Environment.UserName, projectId, threadId)
                ? Results.Ok(new { restored = true }) : Results.NotFound(); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
        });
        group.MapPost("/delete/{projectId}/{threadId?}", async (string projectId, string? threadId, PlanningHuddleStore store, ProjectContextStore context, ProjectMemory memory) =>
        {
            try
            {
                if (!store.DeleteFromTrash(Environment.UserName, projectId, threadId)) return Results.NotFound();
                await memory.ForgetAsync(projectId);
                if (threadId is null) context.Delete(projectId);
                return Results.Ok(new { deleted = true });
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
        });
    }
}
