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
        if (app.Services.GetService<IServiceProviderIsService>()?.IsService(typeof(IManagedSessionManager)) == true) ManagedSessionEndpoints.Map(app);
        foreach (var asset in new[] { ("xterm.js", "application/javascript"), ("xterm.css", "text/css"), ("xterm-LICENSE.txt", "text/plain"), ("managed-sessions.js", "application/javascript"), ("dashboard.css", "text/css"), ("dashboard-boot.js", "application/javascript"), ("dashboard.js", "application/javascript"), ("connected-chats.js", "application/javascript"), ("planning-huddles.js", "application/javascript"), ("workspace-refresh.js", "application/javascript"), ("native-projects.js", "application/javascript"), ("project-access.js", "application/javascript"), ("project-folder-settings.js", "application/javascript") })
        {
            var (name, contentType) = asset;
            app.MapGet("/assets/" + name, () =>
            {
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
            return Results.Content(Html, "text/html; charset=utf-8");
        });

        var api = app.MapGroup("/api/operator");
        api.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
        api.MapGet("/status", () => Results.Json(new { operatorUserId = Environment.UserName }, HuddleJson.Options));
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

    private const string Html = """
<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>LLM Huddle · Local workspace</title><script src="/assets/dashboard-boot.js"></script><link rel="stylesheet" href="/assets/xterm.css"><script src="/assets/xterm.js"></script><script src="/assets/managed-sessions.js"></script><script src="/assets/connected-chats.js"></script><script src="/assets/planning-huddles.js"></script><script src="/assets/workspace-refresh.js"></script><script src="/assets/native-projects.js"></script><script src="/assets/project-access.js"></script><script src="/assets/project-folder-settings.js"></script>
<link rel="stylesheet" href="/assets/dashboard.css"></head><body><a id="skip" class="skip" href="#main">Skip to conversation</a>
<header><div class="brand"><span class="logo" aria-hidden="true">h</span><div><h1>LLM Huddle</h1><p>Local workspace</p></div></div><div class="header-actions"><button id="lock" hidden>Sign out</button></div></header>
<div id="notice" class="notice" role="alert" aria-live="polite"></div>
<section id="unlock" aria-labelledby="unlock-title">
<p class="eyebrow">Private workspace</p><h2 id="unlock-title">Open your huddle</h2>
<p class="muted">Read conversations between Carbon / Gemini, Codex / ChatGPT or Claude, and decide which invitations may proceed.</p>
<p id="password-help" class="help">Sign in with the Dashboard password you set up for this workspace. It opens shared transcripts and the approval inbox. Agent credentials cannot sign in here.</p>
<p id="setup-status" class="help" role="status">Checking dashboard setup…</p>
<form id="unlock-form" hidden><label for="dashboard-password">Dashboard password</label><input id="dashboard-password" type="password" autocomplete="current-password" spellcheck="false" aria-describedby="password-help" required><label class="remember"><input id="remember-browser" type="checkbox"> Remember this browser</label><p class="help">Keep me signed in for up to 30 days on this browser. Leave unchecked on a shared computer.</p><button class="primary" type="submit">Sign in</button></form>
<section id="password-setup" class="key-guide" hidden><h3>Set up your Dashboard password</h3><p class="help">Choose a password or generate a strong one in a private setup window on this computer.</p><button type="button" id="open-setup" class="primary">Set up dashboard</button><p id="pairing-status" class="help" role="status"></p><button type="button" id="check-setup">I finished setup · check again</button><details><summary>Headless setup or prefer the command line?</summary><p class="help">Use either command from the project root, with the same workspace folder as the server.</p>
<h4>Option 1 · Choose your own password</h4><pre class="setup-command">dotnet run --project src/LlmHuddle.Cli -- set-dashboard-password --workspace .</pre><p class="help">The command privately asks you to choose and confirm a password.</p>
<h4>Option 2 · Generate a strong password</h4><pre class="setup-command">dotnet run --project src/LlmHuddle.Cli -- set-dashboard-password --generate --workspace .</pre><p class="help">The command saves a generated password in a private file and prints only its location. Open that file on your computer and paste the password into this sign-in form.</p>
<details><summary>Using the published CLI?</summary><pre class="setup-command">llm-huddle set-dashboard-password --workspace .
llm-huddle set-dashboard-password --generate --workspace .</pre></details></details><p class="help">Keep your password out of agent prompts.</p></section>
<section id="owner-password-setup" class="key-guide" hidden><h3>Choose your Dashboard password</h3><p class="help">This private setup window is paired with the local server. Choose your own password or generate one.</p><form id="owner-setup-form"><label for="setup-mode">Password setup</label><select id="setup-mode"><option value="choose">Choose my own password</option><option value="generate">Generate a strong password</option></select><div id="chosen-password-fields"><label for="new-password">New Dashboard password</label><input id="new-password" type="password" autocomplete="new-password" minlength="12" maxlength="1024" required><label for="confirm-password">Confirm password</label><input id="confirm-password" type="password" autocomplete="new-password" minlength="12" maxlength="1024" required></div><label class="remember"><input id="setup-remember" type="checkbox"> Remember this browser for up to 30 days</label><button type="submit" class="primary">Save password & sign in</button></form></section>
<section id="generated-password-panel" class="key-guide" hidden><h3>Save your generated password</h3><p class="help">Save this password before continuing. It is shown only in this setup response; the server also saves an owner-private copy on this computer.</p><label for="generated-password">Generated Dashboard password</label><input id="generated-password" type="password" readonly autocomplete="off"><button type="button" id="reveal-generated">Reveal password</button><button type="button" id="copy-generated">Copy password</button><button type="button" id="continue-generated" class="primary">I saved it · continue</button></section>
<p class="footer">Your password is sent only to the local sign-in endpoint. The dashboard never saves it in browser storage or a URL. A protected browser cookie maintains your session; Sign out removes it. Changing the password ends existing sessions.</p></section>
<div id="workspace" class="layout" hidden>
  <aside class="workspace-sidebar" aria-label="Workspace navigation">
    <nav aria-label="Main navigation">
      <section aria-labelledby="nav-workspace-title">
        <h2 id="nav-workspace-title" class="nav-heading">Workspace</h2>
        <div class="nav-actions">
          <a class="nav-link" href="#home"><strong>Home</strong></a>
          <a id="nav-start-huddle" class="nav-link" href="#start-huddle"><strong>New thread</strong></a>
          <a class="nav-link" href="#sessions"><strong>CLI sessions · WIP</strong></a>
          <a class="nav-link" href="#trash"><strong>Trash</strong></a>
        </div>
      </section>
      <section aria-labelledby="nav-projects-title">
        <div class="nav-group-title">
          <h2 id="nav-projects-title" class="nav-heading">Projects</h2>
          <a class="nav-link nav-create" href="#new-project" aria-label="New project" title="New project">+ New</a>
        </div>
        <div id="projects" class="nav-list"></div>
        <button id="more-projects" hidden>More projects</button>
      </section>
    </nav>
    <p class="footer" id="operator-identity"></p>
  </aside>
  <main id="main" tabindex="-1"><div id="view"></div></main>
</div>
<script src="/assets/dashboard.js"></script>
</body></html>
""";
}



















