using LlmHuddle.Core.Collaboration;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Mvc;

namespace LlmHuddle.Cli.Server;

internal static class ProjectAccessEndpoints
{
    internal sealed record WorkDestination(string Host,string Mode,string? NativeId,string WorkspacePath,string RequestId,bool AllowWorkspaceEdits=false,bool AcknowledgeProjectScope=false);
    internal sealed record Revoke(string RequestId);
    internal sealed record ProgressChange(string AgentId,string WorkspacePath,bool? Enabled);
    internal static void Map(WebApplication app)
    {
        var api=app.MapGroup("/api/operator/projects/{projectId}/work-destinations");
        api.AddEndpointFilter(async(ctx,next)=>
        {
            var id=(string)ctx.HttpContext.Request.RouteValues["projectId"]!;
            var projects=ctx.HttpContext.RequestServices.GetRequiredService<ICollaborationService>();
            var project=(await projects.ListProjectsAsync(ct:ctx.HttpContext.RequestAborted)).FirstOrDefault(item=>item.ProjectId==id);
            if(project is null)return Results.NotFound();
            if(project.RequestedByUserId!=Environment.UserName)return Results.StatusCode(403);
            try{return await next(ctx);}
            catch(ArgumentException error){return Results.BadRequest(new{error=error.Message});}
            catch(InvalidOperationException error){return Results.Conflict(new{error=error.Message});}
            catch(KeyNotFoundException){return Results.NotFound();}
        });
        api.MapGet("",(string projectId,NativeDestinationService service,NativeDestinationStore store)=>Results.Ok(new{
            items=service.ProjectWorkDestinations(projectId),progressPermissions=store.ListCodexProgress(projectId)}));
        api.MapPut("/progress/codex",(string projectId,ProgressChange change,NativeDestinationStore store)=>
            change.Enabled is bool enabled
                ? Results.Ok(store.SetCodexProgress(projectId,change.AgentId,change.WorkspacePath,enabled))
                : Results.BadRequest(new{error="Choose whether to allow progress posts."}));
        api.MapGet("/chats",async(string projectId,string agentId,string host,string workspacePath,NativeDestinationService service,CancellationToken ct)=>Results.Ok(new{items=await service.ProjectWorkChatsAsync(projectId,agentId,host,workspacePath,ct)}));
        api.MapPut("/{agentId}",async(string projectId,string agentId,WorkDestination body,NativeDestinationService service,CancellationToken ct)=>
        {
            if(!body.AcknowledgeProjectScope)return Results.BadRequest(new{error="Confirm that this destination applies to future huddles in this project."});
            return Results.Ok(await service.SetProjectWorkDestinationAsync(projectId,agentId,body.Host,body.Mode,body.NativeId,body.WorkspacePath,body.RequestId,body.AllowWorkspaceEdits,ct));
        });
        api.MapDelete("/{agentId}",(string projectId,string agentId,[FromBody] Revoke body,NativeDestinationService service)=>{service.RevokeProjectWorkDestination(projectId,agentId,body.RequestId);return Results.Ok(new{revoked=true});});
    }
}
