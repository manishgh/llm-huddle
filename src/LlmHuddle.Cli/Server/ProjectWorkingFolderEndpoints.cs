using LlmHuddle.Core.Collaboration;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Cli.Server;

internal static class ProjectWorkingFolderEndpoints
{
    internal sealed record WorkingFolder([property:System.Text.Json.Serialization.JsonRequired] string? WorkspacePath);
    internal static void Map(WebApplication app)
    {
        var endpoint=app.MapGroup("/api/operator/projects/{projectId}/working-folder");
        endpoint.AddEndpointFilter(async(ctx,next)=>
        {
            var projectId=(string)ctx.HttpContext.Request.RouteValues["projectId"]!;
            var projects=ctx.HttpContext.RequestServices.GetRequiredService<ICollaborationService>();
            var project=(await projects.ListProjectsAsync(ct:ctx.HttpContext.RequestAborted)).FirstOrDefault(p=>p.ProjectId==projectId);
            if(project is null)return Results.NotFound(new{error="Project not found."});
            if(project.RequestedByUserId!=Environment.UserName)return Results.Json(new{error="Only the requesting local owner can manage this project's working folder."},statusCode:403);
            try{return await next(ctx);}
            catch(ArgumentException e){return Results.BadRequest(new{error=e.Message});}
        });
        endpoint.MapGet("",(string projectId,NativeDestinationStore store)=>Results.Ok(new WorkingFolder(store.GetProjectWorkingFolder(projectId))));
        endpoint.MapPut("",(string projectId,WorkingFolder body,NativeDestinationStore store)=>Results.Ok(new WorkingFolder(store.SetProjectWorkingFolder(projectId,body.WorkspacePath))));
    }
}
