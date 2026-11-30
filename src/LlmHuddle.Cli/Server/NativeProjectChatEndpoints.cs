using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using LlmHuddle.Infrastructure.ManagedSessions;

namespace LlmHuddle.Cli.Server;

internal static class NativeProjectChatEndpoints
{
    internal sealed record OpenChat(string Mode,string? NativeId,string RequestId,bool ProjectDefault=false);
    internal static void Map(WebApplication app)
    {
        var group=app.MapGroup("/api/operator/projects/{projectId}/host-projects/{host}/chats");
        group.AddEndpointFilter(async(ctx,next)=>
        {
            var projectId=(string)ctx.HttpContext.Request.RouteValues["projectId"]!;
            var projects=ctx.HttpContext.RequestServices.GetRequiredService<ICollaborationService>();
            var project=(await projects.ListProjectsAsync(ct:ctx.HttpContext.RequestAborted)).FirstOrDefault(p=>p.ProjectId==projectId);
            if(project is null)return Results.NotFound();
            if(project.RequestedByUserId!=Environment.UserName)return Results.Json(new {error="Only the requesting local owner can open this project's native chats."},statusCode:403);
            try{return await next(ctx);}catch(ArgumentException e){return Results.BadRequest(new {error=e.Message});}
            catch(InvalidOperationException e){return Results.Conflict(new {error=e.Message});}
            catch(NotSupportedException e){return Results.Conflict(new {error=e.Message});}
        });
        group.MapGet("",async(string projectId,string host,HostProjectStore bindings,NativeDestinationStore destinations,
            NativeDestinationService native,ProjectPlanningConnectionStore connections,IManagedSessionManager sessions,CancellationToken ct)=>
        {
            var folder=Folder(projectId,host,bindings,destinations);
            var available=host=="antigravity"?PtyManagedSessionManager.ResolveExecutable("agy") is not null:
                host is "codex" or "claude"&&(await sessions.ListProvidersAsync(Environment.UserName,ct)).Any(p=>p.ProviderId==host&&p.Available);
            var items=folder is null?[]:native.ProjectChats(projectId,host,folder,connections);
            return Results.Ok(new {host,workspacePath=folder,items,canStartNew=available&&folder is not null,canOpenExisting=available&&folder is not null,
                detail=host=="antigravity"?available?"Starts interactive agy in the verified folder, or resumes a project-proven native chat UUID. A new session does not confirm a native project ID. Carbon's planning binding is unchanged.":"Antigravity interactive launch requires installed agy. Carbon's existing planning connection remains independent.":
                    folder is null?"Bind this host to the project's working folder before opening a chat.":!available?"The configured native interactive CLI is unavailable.":
                    "Open a normal interactive native CLI terminal in this exact project folder. No prompt is sent; planning and approved-work destinations remain unchanged."});
        });
        group.MapPost("",async(string projectId,string host,OpenChat body,HostProjectStore bindings,NativeDestinationStore destinations,
            NativeDestinationService native,ProjectPlanningConnectionStore connections,IManagedSessionManager sessions,CancellationToken ct)=>
        {
            if(host is not ("codex" or "claude" or "antigravity"))throw new NotSupportedException("This host has no supported interactive chat launch route. Its planning connection has not been changed.");
            if(body.Mode is not ("new" or "existing"))throw new ArgumentException("Choose new or existing.");
            HostProjectBinding? defaultBinding=null;
            if(body.ProjectDefault)
            {
                if(host!="codex"||body.Mode!="new"||body.NativeId is not null)throw new ArgumentException("The project default terminal requires a new Codex chat.");
                defaultBinding=bindings.List(projectId).SingleOrDefault(b=>b.Host==host&&b.Kind=="native"&&b.Status is "opened" or "confirmed")
                    ??throw new InvalidOperationException("Open the Codex project folder in the desktop app before starting the default terminal.");
                if(defaultBinding.DefaultChatSessionId is {} saved)
                    return Results.Ok(new {workflow="interactive-chat",sessionId=saved,host,nativeId=(string?)null,status="terminal-recorded"});
            }
            var folder=(defaultBinding?.WorkspacePath??Folder(projectId,host,bindings,destinations))??throw new InvalidOperationException("Bind an existing project working folder first.");
            string? id=null;
            if(body.Mode=="existing")
            {
                if(!Guid.TryParse(body.NativeId,out var uuid))throw new ArgumentException("Select a verified native chat UUID.");id=uuid.ToString("D");
                if(!native.ProjectChats(projectId,host,folder,connections).Any(c=>c.NativeId==id))throw new InvalidOperationException("The selected native chat is not verified in this project's exact folder. Refresh the picker.");
            }
            else if(body.NativeId is not null)throw new ArgumentException("A new chat cannot claim an existing UUID.");
            string? nativeProjectId=null;
            if(host=="antigravity")
            {
                nativeProjectId=bindings.List(projectId).FirstOrDefault(b=>b.Host==host&&b.Status=="confirmed")?.NativeProjectId;
                if(PtyManagedSessionManager.ResolveExecutable("agy") is null)throw new InvalidOperationException("Antigravity interactive launch needs installed agy; its planning chat has not changed.");
            }
            var purpose=(host,body.Mode) switch {("codex","new")=>NativeManagedLaunch.CodexChatNew,("codex",_)=>NativeManagedLaunch.CodexChatResume,
                ("claude","new")=>NativeManagedLaunch.ClaudeChatNew,("claude",_)=>NativeManagedLaunch.ClaudeChatResume,
                ("antigravity","new")=>NativeManagedLaunch.AntigravityChatNew,_=>NativeManagedLaunch.AntigravityChatResume};
            var requestId=defaultBinding is null?body.RequestId:"host-project-default-"+defaultBinding.BindingId;
            var name=defaultBinding is null?host+(id is null?" new chat":" chat "+id):"Codex project chat";
            var session=await sessions.StartNativeAsync(Environment.UserName,purpose,folder,host=="antigravity"&&body.Mode=="new"?nativeProjectId:id,name,requestId,ct:ct);
            if(defaultBinding is not null)bindings.RecordDefaultChat(defaultBinding,session.SessionId);
            return Results.Ok(new {workflow="interactive-chat",session.SessionId,host,nativeId=id,
                status=session.State==ManagedSessionState.Running?"terminal-started":"terminal-recorded"});
        });
    }
    private static string? Folder(string project,string host,HostProjectStore bindings,NativeDestinationStore destinations)
    {
        if(host is not ("codex" or "claude" or "antigravity"))throw new ArgumentException("Choose a supported native host.");
        var folder=bindings.List(project).FirstOrDefault(b=>b.Host==host&&b.Status is "folder-bound" or "opened" or "confirmed")?.WorkspacePath??destinations.GetProjectWorkingFolder(project);
        return folder is not null&&Path.IsPathFullyQualified(folder)&&Directory.Exists(folder)?Path.GetFullPath(folder):null;
    }
}
