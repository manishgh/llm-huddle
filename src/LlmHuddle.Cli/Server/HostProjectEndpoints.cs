using LlmHuddle.Core.Collaboration;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Cli.Server;

internal static class HostProjectEndpoints
{
    internal sealed record CreateProject(string Name,string? Description,string RequestId,CollaborationProjectKind Kind=CollaborationProjectKind.Implementation,string? Branch=null);
    internal sealed record CreateHostProject(string Mode,string? WorkspacePath,string RequestId,bool CreateFolder=false,string? ThreadId=null);
    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/operator/native-project-hosts",(HostProjectService service)=>Results.Ok(new{items=service.Capabilities()}));
        app.MapGet("/api/operator/native-project-hosts/{host}/mapped-chats", async (string host,
            ICollaborationService projects, HostProjectStore bindings, NativeDestinationStore destinations,
            ProjectPlanningConnectionStore connections, CancellationToken ct) =>
        {
            if (host is not ("codex" or "antigravity")) return Results.BadRequest();
            var items = new Dictionary<Guid,string>();
            foreach (var project in await projects.ListProjectsAsync(Environment.UserName, ct))
            {
                var ids = bindings.List(project.ProjectId).Where(b => b.Host == host && b.Status is "confirmed" or "opened")
                    .Select(b => b.DefaultThreadId ?? b.SelectedThreadId)
                    .Concat(destinations.ListProjectDestinations(project.ProjectId).Where(d => d.Host == host).Select(d => d.NativeId))
                    .Concat(connections.List(project.ProjectId).Where(c => c.Enabled && c.Host == host).Select(c => c.NativeId));
                foreach (var id in ids)
                    if (Guid.TryParse(id, out var chat)) items.TryAdd(chat, project.Name);
            }
            return Results.Ok(new { items = items.Select(entry => new { threadId = entry.Key, projectName = entry.Value }) });
        });
        app.MapPost("/api/operator/projects",async(CreateProject body,ICollaborationService projects,CancellationToken ct)=>
        {
            if(!Guid.TryParse(body.RequestId,out _))return Results.BadRequest(new{error="Use a UUID request ID."});
            if(!Enum.IsDefined(body.Kind))return Results.BadRequest(new{error="Choose a supported project kind."});
            try{return Results.Ok(await projects.CreateProjectAsync(new(body.Name,body.Kind,string.IsNullOrWhiteSpace(body.Description)?"Project created by the local owner.":body.Description,Environment.UserName,body.RequestId,"llm-huddle",body.Branch),ct));}
            catch(ArgumentException e){return Results.BadRequest(new{error=e.Message});}
            catch(InvalidOperationException e){return Results.Conflict(new{error=e.Message});}
        });
        var group=app.MapGroup("/api/operator/projects/{projectId}/host-projects");
        group.AddEndpointFilter(async(ctx,next)=>
        {
            var id=(string)ctx.HttpContext.Request.RouteValues["projectId"]!;
            var projects=ctx.HttpContext.RequestServices.GetRequiredService<ICollaborationService>();
            var project=(await projects.ListProjectsAsync(ct:ctx.HttpContext.RequestAborted)).FirstOrDefault(p=>p.ProjectId==id);
            if(project is null)return Results.NotFound();
            if(project.RequestedByUserId!=Environment.UserName)return Results.Json(new{error="Only the requesting local owner can bind host projects."},statusCode:403);
            ctx.HttpContext.Items[typeof(CollaborationProject)]=project;
            try{return await next(ctx);}catch(ArgumentException e){return Results.BadRequest(new{error=e.Message});}catch(InvalidOperationException e){return Results.Conflict(new{error=e.Message});}
        });
        group.MapGet("",(string projectId,HostProjectService service)=>Results.Ok(new{items=service.List(projectId)}));
        group.MapPost("/codex/default-thread",(HostProjectService service,HttpContext context,CancellationToken ct)=>
            service.UpgradeCodexAsync((CollaborationProject)context.Items[typeof(CollaborationProject)]!,ct));
        group.MapPost("/{host}",async(string host,CreateHostProject body,HostProjectService service,HttpContext context,CancellationToken ct)=>
            Results.Ok(await service.CreateAsync((CollaborationProject)context.Items[typeof(CollaborationProject)]!,host,body.Mode,body.WorkspacePath,body.RequestId,ct,body.CreateFolder,body.ThreadId)));
    }
}
