using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.ManagedSessions;
using Microsoft.Extensions.DependencyInjection;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure;

namespace LlmHuddle.Cli.Server;

/// <summary>The public shell contains no workspace data. The host protects /api/operator with a human dashboard session.</summary>
public static class CollaborationDashboard
{
    public sealed record DecisionRequest(HumanDecision? Decision, ConsentScope? Scope, int? ExpectedRevision,
        string? RequestId, string? Reason);
    public sealed record ApprovalInboxItem(CollaborationProject Project, CollaborationInvitation Invitation, int EventCount,
        string StatusLabel, string HumanAuthorization, string ParticipantAgreement, bool NeedsHumanApproval,
        bool RequesterMatchesOperator, HostChatReference? ReportedHostChat);

    private static ApprovalInboxItem InboxItem(CollaborationConversation conversation)
    {
        var invitation = conversation.Invitation;
        var granted = invitation.ConsentGrantId is not null && invitation.ConsentScope is not null;
        var terminal = invitation.State is CollaborationState.Completed or CollaborationState.Declined or CollaborationState.Denied or CollaborationState.Revoked;
        var agreement = invitation.InviterAccepted && invitation.InviteeAccepted ? "Both agents accepted this revision" :
            !invitation.InviterAccepted && !invitation.InviteeAccepted ? "Both agents still need to accept this revision" :
            "Waiting for " + (invitation.InviterAccepted ? invitation.InviteeAgentId : invitation.InviterAgentId) + " to accept this revision";
        var label = invitation.State switch
        {
            CollaborationState.Denied => "Denied by the human operator",
            CollaborationState.Revoked => "Permission revoked",
            CollaborationState.Declined => "Declined by a participant",
            CollaborationState.Completed => "Completed — review permission history",
            CollaborationState.Started => "Work started",
            CollaborationState.Ready => "Approved — ready for a participant to start",
            _ when granted => "Approved — waiting for participant acceptance",
            _ => "Needs human approval"
        };
        var authorization = invitation.State switch
        {
            CollaborationState.Denied => "Denied for this invitation",
            CollaborationState.Revoked => "Revoked",
            CollaborationState.Completed or CollaborationState.Declined => "See the timeline for grant and revocation history",
            _ when granted => "Authorized — matching scope: " + invitation.ConsentScope,
            _ => "Not granted"
        };
        return new(conversation.Project, invitation, conversation.Events.Count, label, authorization, agreement,
            !terminal && !granted && invitation.State != CollaborationState.Started,
            invitation.RequestedByUserId == Environment.UserName,
            conversation.Events.LastOrDefault(e => e.HostChat is not null)?.HostChat);
    }

    public static void Map(WebApplication app)
    {
        if (app.Services.GetService<IServiceProviderIsService>()?.IsService(typeof(IManagedSessionManager)) == true) { ManagedSessionEndpoints.Map(app); LiveEndpoints.Map(app); }
        foreach (var asset in new[] { ("studio.js", "application/javascript"), ("studio.css", "text/css"), ("xterm.js", "application/javascript"), ("xterm.css", "text/css"), ("xterm-LICENSE.txt", "text/plain"), ("managed-sessions.js", "application/javascript"), ("live.js", "application/javascript"), ("plans.js", "application/javascript"), ("frame.js", "application/javascript"), ("pages.js", "application/javascript"), ("project-context.js", "application/javascript"), ("start-pages.js", "application/javascript"), ("dashboard.css", "text/css"), ("dashboard.js", "application/javascript"), ("connected-chats.js", "application/javascript"), ("planning-huddles.js", "application/javascript"), ("workspace-refresh.js", "application/javascript"), ("native-projects.js", "application/javascript"), ("project-access.js", "application/javascript"), ("project-folder-settings.js", "application/javascript") })
        {
            var (name, contentType) = asset;
            app.MapGet("/assets/" + name, (HttpContext context) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var stream = typeof(CollaborationDashboard).Assembly.GetManifestResourceStream("LlmHuddle.Cli.Server.DashboardAssets." + name);
                return stream is null ? Results.NotFound() : Results.Stream(stream, contentType);
            });
        }
        app.MapGet("/", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.Stream(typeof(CollaborationDashboard).Assembly.GetManifestResourceStream("LlmHuddle.Cli.Server.DashboardAssets.index.html")!, "text/html; charset=utf-8");
        });

        var api = app.MapGroup("/api/operator");
        api.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
        api.MapGet("/status", (HttpContext context) => Results.Json(new { studio = true, operatorUserId = Environment.UserName, projectsFolder = Directory.GetParent(Path.TrimEndingDirectorySeparator((context.RequestServices.GetService(typeof(LlmHuddle.Core.Configuration.WorkspaceConfig)) as LlmHuddle.Core.Configuration.WorkspaceConfig)?.ResolvedWorkspaceRoot ?? Environment.CurrentDirectory))?.FullName }, HuddleJson.Options));
        api.MapGet("/approval-inbox", async (ICollaborationService service, int? offset, int? limit, bool? pendingOnly, CancellationToken ct) =>
        {
            var projects = await service.ListProjectsAsync(ct: ct);
            var items = new List<ApprovalInboxItem>();
            foreach (var project in projects)
                items.AddRange((await service.ListConversationsAsync(project.ProjectId, ct)).Select(InboxItem));
            return Page(items.Where(i => pendingOnly != true || i.NeedsHumanApproval && i.RequesterMatchesOperator)
                .OrderByDescending(i => i.NeedsHumanApproval && i.RequesterMatchesOperator)
                .ThenByDescending(i => i.NeedsHumanApproval).ThenByDescending(i => i.Invitation.UpdatedAtUtc)
                .ThenBy(i => i.Invitation.InvitationId).ToArray(), offset, limit);
        });
        api.MapGet("/projects", async (ICollaborationService service, int? offset, int? limit, CancellationToken ct) =>
        {
            var projects = await service.ListProjectsAsync(ct: ct);
            return Page(projects.OrderByDescending(p => p.CreatedAtUtc).ThenBy(p => p.ProjectId).ToArray(), offset, limit);
        });
        api.MapGet("/projects/{projectId}/conversations", async (string projectId, ICollaborationService service,
            int? offset, int? limit, bool? needsDecision, CancellationToken ct) =>
        {
            var conversations = await service.ListConversationsAsync(projectId, ct);
            return Page(conversations.Select(InboxItem)
                .Where(i => needsDecision is null || (i.NeedsHumanApproval && i.RequesterMatchesOperator) == needsDecision)
                .OrderByDescending(i => i.Invitation.UpdatedAtUtc).ThenBy(i => i.Invitation.InvitationId)
                .Select(i => new { i.Project, i.Invitation, i.EventCount }).ToArray(), offset, limit);
        });
        api.MapGet("/conversations/{invitationId}", async (string invitationId, ICollaborationService service, CancellationToken ct) =>
        {
            var conversation = await service.GetConversationAsync(invitationId, ct);
            return conversation is null ? Results.NotFound() : Results.Json(new { conversation.Project,
                conversation.Invitation, eventCount = conversation.Events.Count, approval = InboxItem(conversation) }, HuddleJson.Options);
        });
        api.MapGet("/conversations/{invitationId}/events", async (string invitationId, ICollaborationService service,
            long? afterSequence, int? limit, CancellationToken ct) =>
        {
            var conversation = await service.GetConversationAsync(invitationId, ct);
            if (conversation is null) return Results.NotFound();
            var count = Math.Clamp(limit ?? 40, 1, 100);
            var remaining = conversation.Events.Where(e => e.Sequence > Math.Max(0, afterSequence ?? 0)).OrderBy(e => e.Sequence).ToArray();
            var items = remaining.Take(count).ToArray();
            return Results.Json(new { items, nextAfter = remaining.Length > count ? (long?)items[^1].Sequence : null }, HuddleJson.Options);
        });
        api.MapPost("/conversations/{invitationId}/decision", async (string invitationId, DecisionRequest request,
            ICollaborationOperator service, HttpContext context, ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            if (request.Decision is null || request.Scope is null || request.ExpectedRevision is null ||
                request.ExpectedRevision < 1 || string.IsNullOrWhiteSpace(request.RequestId) ||
                !Enum.IsDefined(request.Decision.Value) || !Enum.IsDefined(request.Scope.Value))
                return Results.BadRequest(new { error = "Choose a decision and explicit scope, provide the displayed revision and a request ID." });
            if (request.Decision == HumanDecision.Deny && request.Scope != ConsentScope.Once)
                return Results.BadRequest(new { error = "Denial applies only to this invitation. Choose the invitation-only scope, or revoke an existing project/pair permission." });
            try
            {
                var invitation = await service.DecideAsync(invitationId, request.ExpectedRevision.Value, request.Decision.Value, request.Scope.Value,
                    Environment.UserName, request.RequestId, request.Reason, ct);
                loggerFactory.CreateLogger("LlmHuddle.Operations.OperatorDecision").LogInformation(
                    "Operator decision committed decision={Decision} scope={Scope} revision={Revision} traceId={TraceId}",
                    request.Decision.Value, request.Scope.Value, request.ExpectedRevision.Value, context.TraceIdentifier);
                return Results.Json(invitation, HuddleJson.Options);
            }
            catch (InvalidOperationException ex)
            {
                loggerFactory.CreateLogger("LlmHuddle.Operations.OperatorDecision").LogWarning(
                    "Operator decision conflict decision={Decision} scope={Scope} revision={Revision} traceId={TraceId}",
                    request.Decision.Value, request.Scope.Value, request.ExpectedRevision.Value, context.TraceIdentifier);
                return Results.Conflict(new { error = ex.Message });
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (UnauthorizedAccessException)
            {
                loggerFactory.CreateLogger("LlmHuddle.Operations.OperatorDecision").LogWarning(
                    "Operator decision denied decision={Decision} scope={Scope} revision={Revision} traceId={TraceId}",
                    request.Decision.Value, request.Scope.Value, request.ExpectedRevision.Value, context.TraceIdentifier);
                return Results.Json(new { error = "This invitation is not owned by the authenticated local operator." }, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
        });
    }

    private static IResult Page<T>(IReadOnlyList<T> items, int? offset, int? limit)
    {
        var start = Math.Max(0, offset ?? 0);
        var count = Math.Clamp(limit ?? 30, 1, 100);
        return Results.Json(new { items = items.Skip(start).Take(count), total = items.Count,
            nextOffset = (long)start + count < items.Count ? (int?)(start + count) : null }, HuddleJson.Options);
    }


}



















