using LlmHuddle.Core.Collaboration;

using LlmHuddle.Cli.McpTools;

using LlmHuddle.Core.Configuration;

using LlmHuddle.Core.ManagedSessions;

using LlmHuddle.Infrastructure.Collaboration;

using Microsoft.AspNetCore.Builder;

using Microsoft.AspNetCore.Http;

using Microsoft.Extensions.DependencyInjection;

using Microsoft.Extensions.Logging;



namespace LlmHuddle.Cli.Server;



internal static class PlanningHuddleEndpoints

{

    internal sealed record Start(string Goal, string[] AgentIds, string RequestId, decimal PlanningBudgetUsd=0, bool RequireManualApproval=false);

    internal sealed record PlanDecision(string Decision, int ExpectedRevision, string? Reason, string RequestId);

    internal sealed record Launch(string RequestId);

    internal sealed record DestinationSelection(string Host,string Mode,string? NativeId,string WorkspacePath,string RequestId,bool AllowWorkspaceEdits=false,bool UseForFutureHuddles=false);
    internal sealed record ClearDestinationDefault(string RequestId);



    internal static void Map(WebApplication app)

    {
        ProjectWorkingFolderEndpoints.Map(app);
        ProjectApprovalPolicyEndpoints.Map(app);
        HostProjectEndpoints.Map(app);
        NativeProjectChatEndpoints.Map(app);
        ProjectPlanningConnectionEndpoints.Map(app);

        var owner=app.MapGroup("/api/operator");

        owner.MapPost("/workspace-project", async (ICollaborationService projects, RelayWorkspaceConfig config, CancellationToken ct) =>

        {

            var root = Path.GetFullPath(config.ResolvedWorkspaceRoot ?? Environment.CurrentDirectory);

            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));

            var user = Environment.UserName;

            var fingerprint = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(root + "\n" + user));

            var request = new CreateProjectRequest(string.IsNullOrWhiteSpace(name) ? "Local workspace" : name,

                CollaborationProjectKind.Implementation, "Collaboration in the local workspace.", user,

                "workspace-" + Convert.ToHexStringLower(fingerprint), "llm-huddle");

            return Results.Ok(await projects.CreateProjectAsync(request, ct));

        });

        owner.MapGet("/planning-participants",async (PlanningParticipantCatalog catalog,CancellationToken ct)=>

            Results.Ok(new {items=await catalog.ListAsync(ct),maxCalls=PlanningParticipantCatalog.MaxCalls,outputCap=PlanningParticipantCatalog.OutputCap}));

        owner.MapGet("/native-hosts",(NativeDestinationService service)=>Results.Ok(new {items=service.Hosts()}));

        var project=owner.MapGroup("/projects/{projectId}/huddles");

        project.AddEndpointFilter(async (ctx,next)=>

        {

            var id=ctx.HttpContext.Request.RouteValues["projectId"] as string;

            var svc=ctx.HttpContext.RequestServices.GetRequiredService<ICollaborationService>();

            var target=(await svc.ListProjectsAsync(ct:ctx.HttpContext.RequestAborted)).FirstOrDefault(p=>p.ProjectId==id);

            if(target is null) return Results.NotFound(new {error="Project not found."});

            if((ctx.HttpContext.Request.Method!="GET" || ctx.HttpContext.Request.Path.Value?.Contains("/destinations",StringComparison.Ordinal)==true || ctx.HttpContext.Request.Path.Value?.Contains("/deliveries",StringComparison.Ordinal)==true || ctx.HttpContext.Request.Path.Value?.Contains("/native-chats/",StringComparison.Ordinal)==true) && target.RequestedByUserId!=Environment.UserName)

                return Results.Json(new {error="Only the requesting local user can manage this huddle."},statusCode:403);

            try { return await next(ctx); }

            catch(ArgumentException e) { return Results.BadRequest(new {error=e.Message}); }

            catch(KeyNotFoundException) { return Results.NotFound(new {error="Huddle or participant not found."}); }

            catch(InvalidOperationException e) { return Results.Conflict(new {error=e.Message}); }

        });

        project.MapGet("/{huddleId}/native-chats/{agentId}",async (string projectId,string huddleId,string agentId,string host,string workspacePath,NativeDestinationService service,CancellationToken ct)=>

            Results.Ok(new {items=await service.ChatsAsync(projectId,huddleId,agentId,host,workspacePath,ct)}));

        project.MapGet("/{huddleId}/deliveries",(string projectId,string huddleId,PlanningHuddleStore plans,NativeDestinationStore store)=>
            plans.Get(projectId,huddleId) is null?Results.NotFound():Results.Ok(new {items=store.History(projectId,huddleId)}));
        project.MapGet("/{huddleId}/destinations",async (string projectId,string huddleId,PlanningHuddleStore plans,NativeDestinationService service,CancellationToken ct)=>

            plans.Get(projectId,huddleId) is null?Results.NotFound():Results.Ok(new {items=await service.ListAsync(projectId,huddleId,ct),projectDefaults=service.ProjectDefaults(projectId,huddleId)}));

        project.MapPost("/{huddleId}/destinations/{agentId}",async (string projectId,string huddleId,string agentId,DestinationSelection body,NativeDestinationService service,CancellationToken ct)=>

            Results.Ok(await service.SelectAsync(projectId,huddleId,agentId,body.Host,body.Mode,body.NativeId,body.WorkspacePath,body.RequestId,ct,body.AllowWorkspaceEdits,body.UseForFutureHuddles)));
        project.MapDelete("/{huddleId}/destinations/{agentId}/project-default",(string projectId,string huddleId,string agentId,
            [Microsoft.AspNetCore.Mvc.FromBody] ClearDestinationDefault body,NativeDestinationService service)=>
        {service.ClearProjectDefault(projectId,huddleId,agentId,body.RequestId);return Results.Ok(new {cleared=true});});

        project.MapGet("",(string projectId,PlanningHuddleStore store)=> Results.Ok(new {items=store.List(projectId)}));

        project.MapPost("",async (string projectId,Start body,PlanningHuddleStore store,PlanningParticipantCatalog catalog,HttpContext ctx,CancellationToken ct)=>

        {

            if(body.AgentIds is not {Length:2 or 3}) return Results.BadRequest(new {error="Choose two or three distinct participants."});

            var available=await catalog.ListAsync(ct);

            if(body.AgentIds.Any(id=>!available.Any(p=>p.AgentId==id)))

                return Results.BadRequest(new {error="A selected participant is unavailable. Refresh the participant list."});

            var routes=catalog.Routes().Where(r=>body.AgentIds.Contains(r.AgentId,StringComparer.Ordinal)).ToArray();

            if(routes.Length!=available.Count(p=>p.Metered&&body.AgentIds.Contains(p.AgentId)))

                return Results.Conflict(new {error="The API configuration changed. Refresh the participant list."});

            if(body.PlanningBudgetUsd<0 || body.PlanningBudgetUsd>25 || (routes.Length==0 && body.PlanningBudgetUsd!=0) ||

                (routes.Length>0 && body.PlanningBudgetUsd<routes.Sum(r=>r.Reserve)))

                return Results.BadRequest(new {error=routes.Length==0?"Native hosts use a zero Huddle API budget.":"Choose a budget covering the first call for each selected API planner, up to $25."});

            if(routes.Length>0 && System.Text.Encoding.UTF8.GetByteCount(body.Goal??"")>8000)

                return Results.BadRequest(new {error="Use a shorter goal for API planning (up to 8,000 UTF-8 bytes)."});

            var result=store.Create(projectId,body.Goal!,body.AgentIds,body.RequestId,body.PlanningBudgetUsd,routes.ToDictionary(r=>r.AgentId,r=>r.Binding),requireManualApproval:body.RequireManualApproval);

            Log(ctx,"start"); return Results.Ok(result);

        });

        project.MapGet("/{huddleId}",async (string projectId,string huddleId,PlanningHuddleStore store,PlanningCallLedger ledger,PlanningParticipantCatalog catalog,PlanningListenerPresence presence,
            ICollaborationService projects,CancellationToken ct)=>

        {
            var target=(await projects.ListProjectsAsync(ct:ct)).FirstOrDefault(p=>p.ProjectId==projectId);
            if(target?.RequestedByUserId!=Environment.UserName)
                return Results.Json(new {error="Only the requesting local user can read this huddle."},statusCode:403);
            var item=store.Get(projectId,huddleId);

            if (item is null) return Results.NotFound();

            var budget = ledger.Read(huddleId, item.Huddle.PlanningBudgetUsd);

            var listeningAgentIds = item.Huddle.Participants.Select(p => p.AgentId).Where(id=>presence.IsListening(id,projectId,huddleId)).ToArray();
            var receipts=store.WakeReceipts(projectId,huddleId);
            var managed=app.Services.GetRequiredService<ProjectPlanningConnectionStore>().List(projectId).Where(c=>c.Enabled&&c.Ready&&c.Host=="codex").Select(c=>c.AgentId).ToHashSet(StringComparer.Ordinal);
            var planningRoutes=item.Huddle.Participants.Select(p=>new {p.AgentId,projectId,huddleId,
                ready=managed.Contains(p.AgentId)||presence.IsListening(p.AgentId,projectId,huddleId),mode=managed.Contains(p.AgentId)?"managed-cli":presence.Mode(p.AgentId,projectId,huddleId)??"unknown",
                lastDelivery=receipts.FirstOrDefault(r=>r.AgentId==p.AgentId)}).ToArray();

            return Results.Ok(new { item.Huddle, item.Events, planningRoutes, planningDeliveries=receipts, workThreads = PlanningWorkThreads.List(item), listeningAgentIds, budget = budget with { Notices = PlanningModelRunner.Notices(item, budget, catalog) } });

        });

        project.MapGet("/{huddleId}/work/{revision:int}", async (string projectId,string huddleId,int revision,

            PlanningHuddleStore store,ICollaborationService projects,CancellationToken ct)=>

        {

            var target=(await projects.ListProjectsAsync(ct:ct)).FirstOrDefault(p=>p.ProjectId==projectId);

            if(target?.RequestedByUserId!=Environment.UserName)

                return Results.Json(new {error="Only the requesting local user can read this work thread."},statusCode:403);

            var item=store.Get(projectId,huddleId);

            var thread=item is null ? null : PlanningWorkThreads.Read(item,revision);

            return thread is null ? Results.NotFound() : Results.Ok(thread);

        });

        project.MapPost("/{huddleId}/decision",(string projectId,string huddleId,PlanDecision body,PlanningHuddleStore store,NativeDestinationService destinations,HttpContext context)=>

        {

            var plan=body.Decision switch {

                "Approve"=>destinations.ApproveWithDefaults(projectId,huddleId,body.ExpectedRevision,body.RequestId),

                "RequestChanges"=>store.RequestChanges(projectId,huddleId,body.ExpectedRevision,body.Reason??"",body.RequestId),

                "Stop"=>store.Stop(projectId,huddleId,body.ExpectedRevision,body.RequestId,body.Reason),

                _=>throw new ArgumentException("Choose Approve, RequestChanges, or Stop.") };

            Log(context,body.Decision); return Results.Ok(plan);

        });

        project.MapPost("/{huddleId}/participants/{agentId}/launch",async (string projectId,string huddleId,string agentId,Launch body,

            PlanningHuddleStore store,PlanningParticipantCatalog catalog,IManagedSessionManager sessions,CancellationToken ct)=>

        {

            var plan=store.Get(projectId,huddleId)?.Huddle;

            if(plan is null || !plan.Participants.Any(p=>p.AgentId==agentId)) return Results.NotFound();

            if(plan.State is not (PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested))

                return Results.Conflict(new {error="This huddle is no longer negotiating."});

            var participant=(await catalog.ListAsync(ct)).FirstOrDefault(p=>p.AgentId==agentId);

            if(participant?.ManagedProviderId is null || !participant.CanLaunch || participant.Metered)

                return Results.Conflict(new {error="This participant has no available local CLI."});

            if(!Guid.TryParse(body.RequestId,out var launchId))return Results.BadRequest(new {error="A launch request ID is required."});

            var session=await sessions.StartAsync(Environment.UserName,participant.ManagedProviderId,

                "Huddle "+huddleId[..8]+" · "+agentId,"plan-"+huddleId[..8]+"-"+agentId+"-"+launchId.ToString("N"),100,30,ct);

            var invitationText=$"Open planning huddle {huddleId} using huddle_plan_read. Discuss the goal with the invited agents, propose your own role, and accept the agreed revision. Wait for the owner's approval before doing the work.";

            return Results.Ok(new {session.SessionId,invitationText});

        });

    }



    private static void Log(HttpContext ctx,string action) =>

        ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("LlmHuddle.Operations.Planning")

            .LogInformation("Planning huddle action={Action} traceId={TraceId}",action,ctx.TraceIdentifier);

}

