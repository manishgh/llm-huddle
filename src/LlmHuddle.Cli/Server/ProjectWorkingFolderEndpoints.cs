using LlmHuddle.Core.Collaboration;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Cli.Server;

internal static class ProjectWorkingFolderEndpoints
{
    internal sealed record WorkingFolder([property:System.Text.Json.Serialization.JsonRequired] string? WorkspacePath);
    internal sealed record SaveWorkingFolder([property:System.Text.Json.Serialization.JsonRequired] string? WorkspacePath,bool CreateFolder=false);
    internal sealed record FolderChange(string? WorkspacePath,string? ExpectedWorkspacePath,NativeDestination[] Participants,int ExpectedPolicyVersion,bool CarryAutomaticApproval=false);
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
            catch(InvalidOperationException e){return Results.Conflict(new{error=e.Message});}
            catch(UnauthorizedAccessException){return Results.BadRequest(new{error="This directory cannot be read."});}
            catch(IOException){return Results.BadRequest(new{error="This directory is unavailable."});}
        });
        endpoint.MapGet("",(string projectId,NativeDestinationStore store)=>Results.Ok(new WorkingFolder(store.GetProjectWorkingFolder(projectId))));
        endpoint.MapPut("",async(string projectId,SaveWorkingFolder body,NativeDestinationStore store,CancellationToken ct)=>
        {
            var isNew=body.CreateFolder&&!Directory.Exists(body.WorkspacePath);
            var folder=store.SetProjectWorkingFolder(projectId,body.WorkspacePath,body.CreateFolder);
            if(isNew&&folder is not null)await GitWorktrees.InitAsync(folder,ct);
            return Results.Ok(new WorkingFolder(folder));
        });
        endpoint.MapGet("/directories",ListDirectories);
        app.MapGet("/api/operator/local-directories",ListDirectories);
        endpoint.MapPut("/change",async(string projectId,FolderChange body,NativeDestinationStore store,NativeDestinationService native,PlanningHuddleStore plans,ProjectApprovalPolicyService policies,CancellationToken ct)=>
        {
            var folder=NativeDestinationStore.NormalizeProjectWorkingFolder(body.WorkspacePath);
            if(body.Participants is null||body.Participants.Length>3||body.Participants.Select(p=>p.AgentId).Distinct().Count()!=body.Participants.Length)throw new ArgumentException("Choose up to three distinct saved participants.");
            if(body.Participants.Length>0&&folder is null)throw new ArgumentException("Choose a folder before moving saved participants.");
            if(body.CarryAutomaticApproval&&body.Participants.Length==0)throw new ArgumentException("Select the participants whose automatic approval scope should move.");
            var oldPolicy=plans.GetApprovalPolicy(projectId);
            if(body.Participants.Length>0&&(oldPolicy?.Version??0)!=body.ExpectedPolicyVersion)throw new InvalidOperationException("The automatic approval policy changed. Reload and review it again.");
            if(body.CarryAutomaticApproval&&(oldPolicy is not {Enabled:true}||oldPolicy.Participants.Any(p=>!body.Participants.Any(d=>d.AgentId==p.AgentId))))throw new ArgumentException("To carry automatic approval, move every participant in the enabled policy.");
            var moved=new List<NativeDestination>();
            foreach(var participant in body.Participants)
            {
                if(NativeDestinationService.SameFolder(participant.WorkspacePath,folder!))continue;
                moved.Add(await native.SetProjectWorkDestinationAsync(projectId,participant.AgentId,participant.Host,participant.Mode,participant.NativeId,folder!,Guid.NewGuid().ToString("D"),participant.AllowWorkspaceEdits,ct,validateOnly:true));
            }
            ProjectApprovalPolicy? disabled=null;
            store.ChangeProjectWorkingFolder(projectId,body.ExpectedWorkspacePath,folder,body.Participants,moved,()=>
            {
                // Fail closed across the two databases: revocation precedes the destination commit.
                if(oldPolicy is {Enabled:true}&&moved.Any(d=>oldPolicy.Participants.Any(p=>p.AgentId==d.AgentId)))
                    disabled=plans.SetApprovalPolicy(projectId,Environment.UserName,body.ExpectedPolicyVersion,false,null,Guid.NewGuid().ToString("D"));
            });
            string? warning=null;
            if(body.CarryAutomaticApproval&&disabled is not null)
            {
                var scopes=oldPolicy!.Participants.Select(p=>
                {
                    var current=body.Participants.Single(d=>d.AgentId==p.AgentId);
                    return new ProjectApprovalParticipantScope(current.AgentId,current.Host,folder!,current.Mode,current.NativeId,current.AllowWorkspaceEdits&&p.AllowWorkspaceEdits);
                }).ToArray();
                try{await policies.SetAsync(projectId,disabled.Version,true,scopes,true,Guid.NewGuid().ToString("D"),ct);}
                catch(Exception e)when(e is ArgumentException or InvalidOperationException){warning="Folder and saved destinations changed. Automatic approval remains off: "+e.Message;}
            }
            return Results.Ok(new{workspacePath=folder,warning});
        });
    }

    private static IResult ListDirectories(string? path)
    {
        try
        {
            if(string.IsNullOrEmpty(path))
                return Results.Ok(new{path=(string?)null,parent=(string?)null,items=DriveInfo.GetDrives().Where(d=>d.IsReady&&d.DriveType!=DriveType.Network).Select(d=>d.RootDirectory.FullName).ToArray()});
            var normalized=NativeDestinationStore.NormalizeProjectWorkingFolder(path)!;
            return Results.Ok(new{path=normalized,parent=Directory.GetParent(normalized)?.FullName,items=Directory.EnumerateDirectories(normalized).Order(StringComparer.OrdinalIgnoreCase).Take(200).ToArray()});
        }
        catch(ArgumentException e){return Results.BadRequest(new{error=e.Message});}
        catch(UnauthorizedAccessException){return Results.BadRequest(new{error="This directory cannot be read."});}
        catch(IOException){return Results.BadRequest(new{error="This directory is unavailable."});}
    }
}
