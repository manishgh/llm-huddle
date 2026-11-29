using LlmHuddle.Core.Collaboration;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Cli.Server;

internal static class ProjectApprovalPolicyEndpoints
{
    internal sealed record PolicyRequest([property:System.Text.Json.Serialization.JsonRequired] bool Enabled,
        [property:System.Text.Json.Serialization.JsonRequired] int ExpectedVersion,IReadOnlyList<ProjectApprovalParticipantScope>? Participants,
        bool AcknowledgeAutomaticApproval,string RequestId);
    internal static void Map(WebApplication app)
    {
        var api=app.MapGroup("/api/operator/projects/{projectId}/auto-approval-policy");
        api.AddEndpointFilter(async(ctx,next)=>
        {
            var projectId=(string)ctx.HttpContext.Request.RouteValues["projectId"]!;
            var projects=ctx.HttpContext.RequestServices.GetRequiredService<ICollaborationService>();
            var project=(await projects.ListProjectsAsync(ct:ctx.HttpContext.RequestAborted)).FirstOrDefault(p=>p.ProjectId==projectId);
            if(project is null)return Results.NotFound();
            if(project.RequestedByUserId!=Environment.UserName)return Results.StatusCode(403);
            try{return await next(ctx);}catch(ArgumentException e){return Results.BadRequest(new{error=e.Message});}catch(InvalidOperationException e){return Results.Conflict(new{error=e.Message});}
        });
        api.MapGet("",(string projectId,PlanningHuddleStore plans)=>Results.Ok(new{policy=plans.GetApprovalPolicy(projectId)}));
        api.MapPut("",async(string projectId,PolicyRequest body,ProjectApprovalPolicyService service,CancellationToken ct)=>
            Results.Ok(new{policy=await service.SetAsync(projectId,body.ExpectedVersion,body.Enabled,body.Participants,body.AcknowledgeAutomaticApproval,body.RequestId,ct)}));
    }
}
