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
    internal sealed record OpenChat(string Mode,string? NativeId,string RequestId,bool ProjectDefault=false,string? AgentId=null);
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
        group.MapGet("",async(string projectId,string host,HostProjectService projects,HostProjectStore bindings,NativeDestinationStore destinations,
            NativeDestinationService native,ProjectPlanningConnectionStore connections,IManagedSessionManager sessions,CancellationToken ct)=>
        {
            var folder=Folder(projectId,host,bindings,destinations);
            var available=host=="antigravity"?PtyManagedSessionManager.ResolveExecutable("agy") is not null:
                host is "codex" or "claude"&&(await sessions.ListProvidersAsync(Environment.UserName,ct)).Any(p=>p.ProviderId==host&&p.Available);
            var binding = host == "antigravity" ? projects.List(projectId).FirstOrDefault(b => b.Host == host) : null;
            var items=folder is null?[]:native.ProjectChats(projectId,host,folder,connections).ToList();
            if (binding?.DefaultThreadId is {} chat && items.All(item => item.NativeId != chat))
                items.Add(new NativeChatChoice(chat,"Project chat"));
            var pending = binding is { Kind: "native", DefaultThreadId: null };
            return Results.Ok(new {host,workspacePath=folder,items,canStartNew=available&&folder is not null&&!pending,canOpenExisting=available&&folder is not null,
                detail=pending?PendingDefault:host=="antigravity"?available?"Open an Antigravity chat in this folder.":"Install agy to open an Antigravity chat.":
                    folder is null?"Bind this host to the project's working folder before opening a chat.":!available?"The configured native interactive CLI is unavailable.":
                    "Open a chat in this folder."});
        });
        group.MapPost("",async(string projectId,string host,OpenChat body,HostProjectService projects,HostProjectStore bindings,NativeDestinationStore destinations,
            NativeDestinationService native,ProjectPlanningConnectionStore connections,IManagedSessionManager sessions,AgentRegistry agents,RemoteComputers computers,CancellationToken ct)=>
        {
            if(host is not ("codex" or "claude" or "antigravity"))throw new NotSupportedException("This host has no supported interactive chat launch route. Its planning connection has not been changed.");
            if(body.Mode is not ("new" or "existing"))throw new ArgumentException("Choose new or existing.");
            HostProjectBinding? defaultBinding=null;
            if(body.ProjectDefault)
            {
                if(host!="codex"||body.Mode!="new"||body.NativeId is not null)throw new ArgumentException("The project default terminal requires a new Codex chat.");
                defaultBinding=bindings.List(projectId).SingleOrDefault(b=>b.Host==host&&b.Kind=="native"&&b.Status is "opened" or "confirmed")
                    ??throw new InvalidOperationException("Set up the Codex project before opening its terminal.");
                if(defaultBinding.DefaultChatSessionId is {} saved)
                    return Results.Ok(new {workflow="interactive-chat",sessionId=saved,host,nativeId=(string?)null,status="terminal-recorded"});
            }
            var folder=(defaultBinding?.WorkspacePath??Folder(projectId,host,bindings,destinations))??throw new InvalidOperationException("Bind an existing project working folder first.");
            string? id=null;
            var binding = host == "antigravity" ? projects.List(projectId).FirstOrDefault(b => b.Host == host) : null;
            if(body.Mode=="existing")
            {
                if(!Guid.TryParse(body.NativeId,out var uuid))throw new ArgumentException("Select a verified native chat UUID.");id=uuid.ToString("D");
                if(binding?.DefaultThreadId!=id && !native.ProjectChats(projectId,host,folder,connections).Any(c=>c.NativeId==id))throw new InvalidOperationException("The selected native chat is not verified in this project's exact folder. Refresh the picker.");
            }
            else if(body.NativeId is not null)throw new ArgumentException("A new chat cannot claim an existing UUID.");
            string? nativeProjectId=null;
            if(host=="antigravity")
            {
                nativeProjectId=binding?.NativeProjectId;
                if (body.Mode=="new" && binding is { Kind: "native", DefaultThreadId: null })
                    throw new InvalidOperationException(PendingDefault);
                if(PtyManagedSessionManager.ResolveExecutable("agy") is null)throw new InvalidOperationException("Antigravity interactive launch needs installed agy; its planning chat has not changed.");
            }
            // Older dashboard clients can still request the project terminal. Resume the
            // confirmed default thread when this project uses the native project API.
            id ??= defaultBinding?.DefaultThreadId;
            var purpose=(host,id is null ? "new" : "existing") switch {("codex","new")=>NativeManagedLaunch.CodexChatNew,("codex",_)=>NativeManagedLaunch.CodexChatResume,
                ("claude","new")=>NativeManagedLaunch.ClaudeChatNew,("claude",_)=>NativeManagedLaunch.ClaudeChatResume,
                ("antigravity","new")=>NativeManagedLaunch.AntigravityChatNew,_=>NativeManagedLaunch.AntigravityChatResume};
            var requestId=defaultBinding is null?body.RequestId:"host-project-default-"+defaultBinding.BindingId;
            var name=defaultBinding is null?host+(id is null?" new chat":" chat "+id):"Codex project chat";
            var session=await sessions.StartNativeAsync(Environment.UserName,purpose,folder,host=="antigravity"&&body.Mode=="new"?nativeProjectId:id,name,requestId,ct:ct,agentId:await TerminalAgent.ResolveAsync(agents,host,body.AgentId,ct,computers),projectId:projectId);
            if(defaultBinding is not null)bindings.RecordDefaultChat(defaultBinding,session.SessionId);
            return Results.Ok(new {workflow="interactive-chat",session.SessionId,host,nativeId=id,
                status=session.State==ManagedSessionState.Running?"terminal-started":"terminal-recorded"});
        });
    }
    private const string PendingDefault = "Finish the default chat in Antigravity, then refresh this project.";
    private static string? Folder(string project,string host,HostProjectStore bindings,NativeDestinationStore destinations)
    {
        if(host is not ("codex" or "claude" or "antigravity"))throw new ArgumentException("Choose a supported native host.");
        var folder=bindings.List(project).FirstOrDefault(b=>b.Host==host&&b.Status is "folder-bound" or "opened" or "confirmed")?.WorkspacePath??destinations.GetProjectWorkingFolder(project);
        return folder is not null&&Path.IsPathFullyQualified(folder)&&Directory.Exists(folder)?Path.GetFullPath(folder):null;
    }
}
