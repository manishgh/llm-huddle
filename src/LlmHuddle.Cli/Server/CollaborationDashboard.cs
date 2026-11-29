using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.ManagedSessions;
using Microsoft.Extensions.DependencyInjection;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Persistence;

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
        foreach (var asset in new[] { ("xterm.js", "application/javascript"), ("xterm.css", "text/css"), ("xterm-LICENSE.txt", "text/plain"), ("managed-sessions.js", "application/javascript"), ("dashboard.css", "text/css"), ("connected-chats.js", "application/javascript"), ("planning-huddles.js", "application/javascript"), ("workspace-refresh.js", "application/javascript"), ("native-projects.js", "application/javascript"), ("project-access.js", "application/javascript"), ("project-folder-settings.js", "application/javascript") })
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
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; connect-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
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
        api.MapGet("/status", () => Results.Json(new { operatorUserId = Environment.UserName }, RelayJson.Options));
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
                conversation.Invitation, eventCount = conversation.Events.Count, approval = InboxItem(conversation) }, RelayJson.Options);
        });
        api.MapGet("/conversations/{invitationId}/events", async (string invitationId, ICollaborationService service,
            long? afterSequence, int? limit, CancellationToken ct) =>
        {
            var conversation = await service.GetConversationAsync(invitationId, ct);
            if (conversation is null) return Results.NotFound();
            var count = Math.Clamp(limit ?? 40, 1, 100);
            var remaining = conversation.Events.Where(e => e.Sequence > Math.Max(0, afterSequence ?? 0)).OrderBy(e => e.Sequence).ToArray();
            var items = remaining.Take(count).ToArray();
            return Results.Json(new { items, nextAfter = remaining.Length > count ? (long?)items[^1].Sequence : null }, RelayJson.Options);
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
                return Results.Json(invitation, RelayJson.Options);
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
            nextOffset = (long)start + count < items.Count ? (int?)(start + count) : null }, RelayJson.Options);
    }

    private const string Html = """
<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>LLM Huddle · Local workspace</title><script>let dashboardSetupTicket='';if(location.hash.startsWith('#setup=')){const value=location.hash.slice(7);if(/^[A-Za-z0-9_-]{20,512}$/.test(value))dashboardSetupTicket=value;history.replaceState(null,'',location.pathname+location.search)}</script><link rel="stylesheet" href="/assets/xterm.css"><script src="/assets/xterm.js"></script><script src="/assets/managed-sessions.js"></script><script src="/assets/connected-chats.js"></script><script src="/assets/planning-huddles.js"></script><script src="/assets/workspace-refresh.js"></script><script src="/assets/native-projects.js"></script><script src="/assets/project-access.js"></script><script src="/assets/project-folder-settings.js"></script>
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
<script>
'use strict';
let signedIn=false, projectOffset=0, routeVersion=0;
const $=id=>document.getElementById(id), view=$('view');
const node=(tag,text,cls)=>{const n=document.createElement(tag);if(text!==undefined&&text!==null)n.textContent=String(text);if(cls)n.className=cls;return n};
const append=(parent,...children)=>{children.filter(Boolean).forEach(c=>parent.append(c));return parent};
const date=value=>value?new Date(value).toLocaleString():'';
const fragment=(...parts)=>'#'+parts.map(encodeURIComponent).join('/');
$('skip').onclick=event=>{event.preventDefault();$('main').focus()};
const notice=message=>{$('notice').textContent=message||''};
function empty(parent,text){parent.append(node('div',text,'empty'))}
async function api(path,options={}){const response=await fetch('/api/operator'+path,{...options,cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json',...(options.headers||{})}});if(!response.ok){let message='Request failed ('+response.status+').';try{const body=await response.json();message=body.error||message}catch{}if(response.status===401){showSignedOut();throw new Error('Your sign-in session has ended. Sign in again with your Dashboard password.')}if(response.status===409&&path.endsWith('/decision'))message+=' Refresh the conversation and review its current terms before deciding.';throw new Error(message)}return response.json()}
function showSignedOut(){workspaceStopRefresh();planningRefreshCleanup();managedPaneCleanup();signedIn=false;routeVersion++;$('dashboard-password').value='';$('remember-browser').checked=false;$('workspace').hidden=true;$('unlock').hidden=false;$('unlock-form').hidden=false;$('password-setup').hidden=true;$('setup-status').textContent='Sign in to continue.';$('lock').hidden=true;$('projects').replaceChildren();view.replaceChildren();$('operator-identity').textContent='';$('dashboard-password').focus()}
async function enterWorkspace(){signedIn=true;const status=await api('/status');$('operator-identity').textContent='Signed in: '+status.operatorUserId;$('unlock').hidden=true;$('workspace').hidden=false;$('lock').hidden=false;notice('');await loadProjects(0);await renderRoute();workspaceStartRefresh()}
async function checkSetup(){try{const session=await fetch('/api/dashboard/status',{cache:'no-store',credentials:'same-origin'});if(session.ok&&(await session.json()).authenticated){await enterWorkspace();return}const response=await fetch('/api/dashboard/setup',{cache:'no-store',credentials:'same-origin'});if(!response.ok)throw new Error('Dashboard setup could not be checked. Refresh or check that the local server is running.');const setup=await response.json();$('setup-status').textContent=setup.configured?'Your Dashboard password is ready. Sign in below.':'Choose or generate a password to get started.';$('unlock-form').hidden=!setup.configured;$('password-setup').hidden=setup.configured;if(setup.configured)$('dashboard-password').focus()}catch(error){notice(error.message)}}
$('check-setup').onclick=()=>checkSetup();
$('open-setup').onclick=async()=>{const button=$('open-setup');button.disabled=true;try{const response=await fetch('/api/dashboard/setup/open',{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json'},body:'{}'});if(response.status===409){await checkSetup();return}if(!response.ok)throw new Error(response.status===503?'A desktop browser could not be opened on the server. Use the headless setup commands below.':response.status===429?'Setup was opened recently. Check the browser window on this computer, then try again shortly.':'Private setup could not be opened. Open this page on the server computer or use the headless commands.');$('pairing-status').textContent='A private setup window has opened on this computer. Finish there, then return here and choose “I finished setup · check again”. Your current conversation link stays in this tab.'}catch(error){$('pairing-status').textContent=error.message}finally{button.disabled=false}};
function showOwnerSetup(){$('unlock-form').hidden=true;$('password-setup').hidden=true;$('setup-status').textContent='Private setup window';$('owner-password-setup').hidden=false;$('new-password').focus()}
$('setup-mode').onchange=()=>{const generate=$('setup-mode').value==='generate';$('chosen-password-fields').hidden=generate;$('new-password').required=$('confirm-password').required=!generate};
$('owner-setup-form').onsubmit=async event=>{event.preventDefault();const generate=$('setup-mode').value==='generate';if(!generate&&$('new-password').value!==$('confirm-password').value){notice('The passwords do not match. Please enter the same password twice.');return}const button=event.currentTarget.querySelector('button');button.disabled=true;try{const response=await fetch('/api/dashboard/setup/complete',{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json'},body:JSON.stringify({ticket:dashboardSetupTicket,password:generate?null:$('new-password').value,generate,rememberMe:$('setup-remember').checked})});$('new-password').value=$('confirm-password').value='';if(!response.ok)throw new Error('Setup could not be completed. The private setup link may have expired or already been used. Reopen setup from the original dashboard tab.');const result=await response.json();dashboardSetupTicket='';$('owner-password-setup').hidden=true;if(generate&&result.generatedPassword){$('generated-password').value=result.generatedPassword;$('generated-password-panel').hidden=false;notice('Save your generated password before continuing.')}else if(result.authenticated)await enterWorkspace();else await checkSetup()}catch(error){notice(error.message)}finally{$('new-password').value=$('confirm-password').value='';button.disabled=false}};
$('reveal-generated').onclick=()=>{const input=$('generated-password');input.type=input.type==='password'?'text':'password';$('reveal-generated').textContent=input.type==='password'?'Reveal password':'Hide password'};
$('copy-generated').onclick=async()=>{try{await navigator.clipboard.writeText($('generated-password').value);notice('Password copied. Save it in your password manager before continuing.')}catch{notice('Clipboard access is unavailable. Reveal the password and copy it manually.')}};
$('continue-generated').onclick=async()=>{$('generated-password').value='';$('generated-password').type='password';$('generated-password-panel').hidden=true;await checkSetup()};
$('lock').addEventListener('click',async()=>{try{const response=await fetch('/api/dashboard/logout',{method:'POST',credentials:'same-origin',cache:'no-store'});if(!response.ok)throw new Error('Sign out did not complete. Please try again to end this browser session.');showSignedOut();notice('Signed out.');await checkSetup()}catch(error){notice(error.message)}});
$('unlock-form').addEventListener('submit',async event=>{event.preventDefault();const button=event.currentTarget.querySelector('button');button.disabled=true;try{const loginRequest=fetch('/api/dashboard/login',{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json'},body:JSON.stringify({password:$('dashboard-password').value,rememberMe:$('remember-browser').checked})});$('dashboard-password').value='';const response=await loginRequest;if(!response.ok){if(response.status===429)throw new Error('Too many sign-in attempts. Wait a moment and try again.');throw new Error('The Dashboard password was not accepted. Try again.')}if(!(await response.json()).authenticated)throw new Error('Sign in was not completed. Please try again.');await enterWorkspace()}catch(error){notice(error.message)}finally{$('dashboard-password').value='';button.disabled=false}});
async function loadProjects(offset){await workspaceLoadProjects(offset)}
$('more-projects').onclick=()=>loadProjects(projectOffset).catch(e=>notice(e.message));
function field(label,value){return append(node('div'),node('span',label,'field-label'),node('div',value||'Not specified','value'))}
async function overviewPage(version) {
  const [projects,inbox]=await Promise.all([
    Promise.resolve(workspaceOverviewProjects()),
    api('/approval-inbox?offset=0&limit=5&pendingOnly=true')
  ]);
  if(version!==routeVersion)return;
  view.append(heading('Workspace overview','Open a project to see its agents and shared conversations.'));
  const actions=node('div',undefined,'page-actions'),startHuddle=node('a','New thread','button-link primary-link');startHuddle.href='#start-huddle';const newProject=node('a','New project','button-link');newProject.href='#new-project';append(actions,startHuddle,newProject);view.append(actions);
  const columns=node('div',undefined,'overview-columns');
  const projectSection=node('section'), projectList=node('div',undefined,'project-list');
  append(projectSection,node('h3','Projects'),projectList);
  const moreProjectsHint=node('p','Find more projects in the sidebar.','help');projectSection.append(moreProjectsHint);
  const updateProjects=snapshot=>{if(version!==routeVersion||!projectList.isConnected)return false;workspaceReconcileRows(projectList,snapshot.items,project=>project.projectId,
    ()=>{const link=node('a',undefined,'project-tile');append(link,node('small',undefined,'field-label'),node('strong'),node('p',undefined,'muted'));return link},
    (link,project)=>{link.href=fragment('project',project.projectId);link.children[0].textContent=project.kind+(project.branch?' · '+project.branch:'');link.children[1].textContent=project.name;link.children[2].textContent=project.description||'Open conversations'},
    'Projects appear here when a connected agent creates one.');moreProjectsHint.hidden=snapshot.nextOffset==null;return true};
  const attention=node('section',undefined,'inbox-preview'), pending=node('div');
  append(attention,node('h3','Invitations awaiting your decision'),pending);
  for(const item of inbox.items) {
    const link=node('a',undefined,'pending-link');
    link.href=fragment('project',item.project.projectId,'conversation',item.invitation.invitationId);
    append(link,node('strong',item.project.name),node('span',agentName(item.invitation.inviterAgentId)+' + '+agentName(item.invitation.inviteeAgentId),'meta'));
    pending.append(link);
  }
  if(inbox.nextOffset!=null){const more=node('a','More pending invitations');more.href='#inbox';attention.append(more)}
  if(inbox.items.length)append(view,append(columns,projectSection,attention));
  else view.append(projectSection);
  updateProjects(projects);workspaceSubscribeProjects(updateProjects);
}
function gettingAround(){const guide=node('section',undefined,'grid');append(guide,append(node('div',undefined,'card guide'),node('h3','Read a shared transcript'),node('p','Choose a project in the sidebar, then open its conversation. The timeline records terms, comments, participant acceptance and human decisions.')),append(node('div',undefined,'card guide'),node('h3','Choose how agents may collaborate'),node('p','Approve once for the displayed revision, approve the pair for this project, or allow the pair across this workspace until revoked.'),node('p','Deny applies to one invitation. Revoke withdraws permission in the scope you select. Both participants must agree on the terms before work starts.','help')));return guide}
async function inboxPage(version){append(view,heading('Project invitations','Review invitations from your agents. Open a project thread to approve its plan.'));const filterLabel=node('label','Show'),filter=node('select');[['pending','Needs my approval'],['all','All invitations and permission history']].forEach(([value,text])=>{const option=node('option',text);option.value=value;filter.append(option)});filterLabel.append(filter);const list=node('div');append(view,filterLabel,list);let generation=0;async function load(offset,reset){const currentGeneration=reset?++generation:generation;if(reset)list.replaceChildren();const result=await api('/approval-inbox?offset='+offset+'&limit=20&pendingOnly='+(filter.value==='pending'));if(version!==routeVersion||currentGeneration!==generation)return;result.items.forEach(item=>{const i=item.invitation,p=item.project,card=node('section',undefined,'card');append(card,node('h3',i.inviterAgentId+' → '+i.inviteeAgentId),node('span',item.statusLabel,'tag'),node('p',i.terms.work),append(node('div',undefined,'grid'),field('Project',p.name+(p.branch?' · '+p.branch:'')),field('Human authorization',item.humanAuthorization),field('Participant agreement',item.participantAgreement),field('Requesting user (claimed)',i.requestedByUserId),field('Created by agent',p.creatorAgentId),field('Current terms','Revision '+i.revision+' · '+p.kind)));if(!item.requesterMatchesOperator)card.append(node('p','This invitation names another requesting user. You can read it here; only its matching local user can decide.','help'));const reference=hostReference(item.reportedHostChat);if(reference)card.append(reference);const action=node('a',item.needsHumanApproval&&item.requesterMatchesOperator?'Review terms & decide':'Read conversation & permissions');action.href=fragment('project',p.projectId,'conversation',i.invitationId);card.append(action);list.append(card)});if(!result.items.length&&offset===0)empty(list,filter.value==='pending'?'No invitations need your approval. Choose All invitations to see approved, waiting, denied or revoked conversations. Agents can send a new invitation when you ask them to collaborate.':'No invitations have been shared yet. Ask Carbon / Gemini, Codex / ChatGPT or Claude to create a project and invite another agent.');if(result.nextOffset!=null){const more=node('button','More invitations');more.onclick=()=>{more.remove();load(result.nextOffset,false).catch(e=>notice(e.message))};list.append(more)}}filter.onchange=()=>load(0,true).catch(e=>notice(e.message));await load(0,true);if(version===routeVersion)view.append(gettingAround())}
function heading(title,subtitle,refreshPage=renderRoute){const top=node('div',undefined,'section-top');const titles=node('div');append(titles,node('h2',title),node('p',subtitle,'muted'));top.append(titles);if(refreshPage){const refresh=node('button','Refresh');refresh.onclick=async()=>{try{await workspaceRefreshProjects(true);await refreshPage()}catch(error){notice(error.message)}};top.append(refresh)}return top}
function hostReference(reference){if(!reference)return null;const n=node('div',undefined,'host');append(n,node('strong','Reported host reference (unverified)'),node('div',(reference.host||'Host')+' · '+(reference.chatId||'No chat ID')));if(reference.url){let url;try{url=new URL(reference.url)}catch{}if(url&&['https:','http:'].includes(url.protocol)){const a=node('a',reference.url);a.href=url.href;a.target='_blank';a.rel='noopener noreferrer';n.append(a)}else n.append(node('code',reference.url))}return n}
function agentName(id) {
  return ({codex:'Codex', carbon:'Carbon', claude:'Claude', gemini:'Gemini'})[String(id).toLowerCase()] || id;
}
function humanWords(value) {
  return String(value || '').replace(/([a-z])([A-Z])/g,'$1 $2').replace(/[._-]/g,' ');
}
function stateTag(invitation) {
  const labels = {Ready:'Ready to start',Started:'In progress',Pending:invitation.consentScope?'Waiting for agreement':'Pending approval'};
  const tag = node('span',labels[invitation.state] || humanWords(invitation.state),'tag');
  tag.dataset.tone = ({Ready:'positive',Started:'positive',Pending:'attention',Declined:'negative',Denied:'negative',Revoked:'negative'})[invitation.state] || 'neutral';
  return tag;
}
function eventCard(event,projectId,invitationId) {
  const article=node('article',undefined,'event');
  article.id='event-'+event.eventId;
  const actor=agentName(event.actorId)||event.actorKind;
  const title=humanWords(event.kind);
  const top=node('div',undefined,'event-head');
  const link=node('a','Link','permalink');
  link.href=fragment('project',projectId,'conversation',invitationId,'event',event.eventId);
  link.setAttribute('aria-label','Link to '+title+' by '+actor);
  append(top,node('strong',actor),link);
  append(article,top,node('div',title+' · '+date(event.createdAtUtc)+' · Revision '+event.revision,'meta'));
  if(event.message) article.append(node('p',event.message));
  if(event.dataJson) {
    const details=node('details');
    let data=event.dataJson;
    try { data=JSON.stringify(JSON.parse(data),null,2); } catch {}
    append(details,node('summary','Recorded details'),node('pre',data));
    article.append(details);
  }
  const reference=hostReference(event.hostChat);
  if(reference) article.append(reference);
  return article;
}
async function projectPage(projectId,version) {
  const base='/projects/'+encodeURIComponent(projectId);
  const project=await api(base);
  if(version!==routeVersion)return;
  const top=heading(project.name,project.description||'');
  const actions=node('div',undefined,'page-actions');
  const start=node('a','New thread','button-link primary-link');
  start.href=fragment('project',projectId,'start-huddle');
  append(actions,start,top.children[1],trashButton(projectId,null,project.name));top.append(actions);
  const pending=node('section'),history=node('details'),settings=node('div'),huddles=node('div');
  pending.hidden=history.hidden=true;
  append(view,node('p','Project','page-kind'),top,pending,settings,huddles,history);
  renderProjectAccess(project,version,settings).catch(error=>notice(error.message));
  renderProjectPlanningHuddles(projectId,version,huddles).catch(error=>notice(error.message));

  async function loadInvitations(section,needsDecision,offset=0) {
    const result=await api(base+'/conversations?offset='+offset+'&limit=20&needsDecision='+needsDecision);
    if(version!==routeVersion)return;
    if(!result.items.length)return;
    if(offset===0){
      section.hidden=false;
      section.append(needsDecision?node('h3','Invitations awaiting your decision'):node('summary','Invitation history'));
      section.append(node('div',undefined,'list-section'));
    }
    const list=section.children[1];
    for(const conversation of result.items) {
      const i=conversation.invitation, a=node('a',undefined,'conversation-row');
      a.href=fragment('project',projectId,'conversation',i.invitationId);
      append(a,append(node('div'),node('h3',agentName(i.inviterAgentId)+' + '+agentName(i.inviteeAgentId)),node('p',i.terms.work),node('small','Revision '+i.revision+' · '+conversation.eventCount+' events','meta')),stateTag(i));
      list.append(a);
    }
    if(result.nextOffset!=null) {
      const more=node('button','More invitations');
      more.onclick=async()=>{more.disabled=true;try{await loadInvitations(section,needsDecision,result.nextOffset);more.remove()}catch(error){more.disabled=false;notice(error.message)}};
      list.append(more);
    }
  }
  await Promise.all([loadInvitations(pending,true),loadInvitations(history,false)]);
}
function approvalPanel(project,invitation,approval){
 const panel=node('section',undefined,'card approval');append(panel,node('h3','Your collaboration decision'),node('p','A matching permission is shown above. Other standing permissions may also exist; the timeline records approval and revocation history.','help'),node('p','Review the current terms for revision '+invitation.revision+' before applying a decision. Your approval and the agents’ acceptance are separate.','help'));
 if(approval&&!approval.requesterMatchesOperator){panel.append(node('p','This invitation names a different requesting user. Ask the sender to correct the requester; you cannot authorize it here.'));return panel}
 const terminal=['Completed','Denied','Revoked','Declined'].includes(invitation.state),started=invitation.state==='Started';
 const form=node('form'),grid=node('div',undefined,'form-grid'),decisionLabel=node('label','Decision'),decision=node('select');decision.required=true;
 [['','Choose a decision'],['Approve','Approve collaboration'],['Deny','Deny this invitation'],['Revoke','Revoke existing permission']].forEach(([v,t])=>{const option=node('option',t);option.value=v;option.disabled=(terminal||started)&&['Approve','Deny'].includes(v);decision.append(option)});decisionLabel.append(decision);
 const scopeLabel=node('label','Permission scope'),scope=node('select');scope.required=true;
 [['','Choose an explicit scope'],['Once','Once · this invitation and revision only'],['Project','Project · this pair in this project'],['PairAlways','Pair always · this pair across this workspace']].forEach(([v,t])=>{const option=node('option',t);option.value=v;scope.append(option)});scopeLabel.append(scope);append(grid,decisionLabel,scopeLabel);
 const help=node('p','No scope selected.','scope-help'),button=node('button','Apply selected decision','primary');button.type='submit';
 const scopes={Once:'Only invitation '+invitation.invitationId+', revision '+invitation.revision+'. This approval does not cover another invitation or revision, and does not remove an existing standing permission.',Project:'This project ('+project.name+') and only '+invitation.inviterAgentId+' + '+invitation.inviteeAgentId+' for the requesting user. Other pairs and projects are outside this scope.',PairAlways:'Only '+invitation.inviterAgentId+' + '+invitation.inviteeAgentId+' for the requesting user across this workspace, until revoked. It does not authorize either agent with a third agent.'};
 const explain=()=>{help.textContent=(scopes[scope.value]||'No scope selected.')+(decision.value==='Revoke'?' Revocation withdraws existing permission in this scope.':decision.value==='Deny'?' Denial declines this invitation.':'');button.textContent=decision.value==='Approve'&&scope.value==='Once'?'Approve only this invitation · revision '+invitation.revision:decision.value==='Revoke'?'Revoke selected permission':decision.value==='Deny'?'Deny this invitation':'Apply selected decision'};
 decision.onchange=()=>{for(const option of scope.options)if(option.value==='Project'||option.value==='PairAlways')option.disabled=decision.value==='Deny';if(decision.value==='Deny'&&scope.value!=='Once')scope.value='';explain()};scope.onchange=explain;
 if(!terminal&&!started){const once=node('button','Choose one-time approval for this invitation · revision '+invitation.revision);once.type='button';once.onclick=()=>{decision.value='Approve';decision.onchange();scope.value='Once';explain();button.focus()};append(form,once,node('p','This selects a one-time scope. Nothing is approved until you press the approval button.','help'))}else form.append(node('p','This conversation cannot receive a new approval here. Existing standing permissions can still be revoked.','help'));
 const reasonLabel=node('label','Reason or note (optional)'),reason=node('textarea');reason.maxLength=4000;reasonLabel.append(reason);append(form,grid,help,reasonLabel,button);
 form.onsubmit=async event=>{event.preventDefault();if(!decision.value||!scope.value)return;button.disabled=true;try{await api('/conversations/'+encodeURIComponent(invitation.invitationId)+'/decision',{method:'POST',body:JSON.stringify({decision:decision.value,scope:scope.value,expectedRevision:invitation.revision,requestId:crypto.randomUUID(),reason:reason.value||null})});notice('Decision recorded for revision '+invitation.revision+'.');await renderRoute(false)}catch(error){notice(error.message);button.disabled=false}};panel.append(form);return panel
}
function participant(id,role,accepted) {
  const name=agentName(id), avatar=node('span',String(name).slice(0,1).toUpperCase(),'avatar');
  avatar.setAttribute('aria-hidden','true');
  return append(node('div',undefined,'person'),avatar,append(node('div'),node('strong',name),node('div',role,'role'),node('div',accepted?'Accepted terms':'Awaiting acceptance','meta')));
}
async function conversationPage(projectId,invitationId,eventId,version) {
  const c=await api('/conversations/'+encodeURIComponent(invitationId));
  if(version!==routeVersion)return;
  const p=c.project,i=c.invitation,approval=c.approval;
  if(p.projectId!==projectId)throw new Error('This conversation belongs to a different project.');
  const back=node('a','← Project conversations','breadcrumb');
  back.href=fragment('project',projectId);
  const pair=agentName(i.inviterAgentId)+' + '+agentName(i.inviteeAgentId);
  const title=heading(p.name,pair+' · '+p.kind+(p.branch?' · '+p.branch:'')+' · Revision '+i.revision);
  const main=node('div',undefined,'conversation-main');
  const assignment=node('section',undefined,'assignment-zone');
  append(assignment,node('h3','Assignment'),node('p',i.terms.work,'assignment-text'));
  if(i.terms.constraints) assignment.append(field('Constraints',i.terms.constraints));
  append(assignment,append(node('div',undefined,'people-row'),participant(i.inviterAgentId,i.terms.inviterRole,i.inviterAccepted),participant(i.inviteeAgentId,i.terms.inviteeRole,i.inviteeAccepted)));
  const timeline=node('div',undefined,'timeline');
  append(main,assignment,node('h3','Conversation timeline'),timeline);
  const rail=node('div',undefined,'conversation-rail'), permission=node('section',undefined,'permission-summary');
  const scopes={Once:'This invitation, revision '+i.revision,Project:'This pair in this project',PairAlways:'This pair across the workspace'};
  append(permission,node('h3','Collaboration status'),stateTag(i),field('Requested by',i.requestedByUserId||p.requestedByUserId),field('Permission',scopes[i.consentScope]||approval.humanAuthorization),field('Participant agreement',approval.participantAgreement));
  const manage=node('details');
  manage.open=Boolean(approval.needsHumanApproval&&approval.requesterMatchesOperator);
  append(manage,node('summary',manage.open?'Review permission':'Manage permission'),approvalPanel(p,i,approval));
  append(permission,manage);rail.append(permission);
  append(view,back,title,append(node('div',undefined,'conversation-layout'),main,rail));
let after=0,found=false;async function load(){const result=await api('/conversations/'+encodeURIComponent(invitationId)+'/events?afterSequence='+after+'&limit=40');if(version!==routeVersion)return;result.items.forEach(e=>{timeline.append(eventCard(e,projectId,invitationId));if(e.eventId===eventId)found=true});if(!result.items.length&&after===0)empty(timeline,'No events recorded yet.');after=result.nextAfter??null;if(eventId&&!found&&after!==null){await load();return}if(eventId&&found)document.getElementById('event-'+eventId)?.scrollIntoView();if(after!==null){const more=node('button','More events');more.onclick=()=>{more.remove();load().catch(e=>notice(e.message))};timeline.append(more)}}await load()}
function trashPath(action,project,thread){return '/trash/'+action+'/'+encodeURIComponent(project)+(thread?'/'+encodeURIComponent(thread):'')}
async function refreshAfterTrash(project){
  workspaceProjectEpoch++;workspaceThreadLists.delete(project);
  await workspaceRefreshProjects(true);
  if(workspaceProjectItems.some(p=>p.projectId===project))await workspaceRefreshThreads(project);
}
function trashButton(project,thread,title){
  const kind=thread?'thread':'project',button=node('button','Move '+kind+' to Trash');button.type='button';
  button.onclick=async()=>{
    const scope=thread?'this thread':'this project and its threads';
    if(!window.confirm('Move '+scope+' to Trash?\n\n'+title+'\n\nFuture work stops. You can restore the history later. Project files and native chats stay in place.'))return;
    button.disabled=true;
    try{await api(trashPath('move',project,thread),{method:'POST'});location.hash=thread?fragment('project',project):'#trash';await refreshAfterTrash(project)}
    catch(error){notice(error.message);button.disabled=false}
  };return button;
}
async function trashPage(version){
  const result=await api('/trash');if(version!==routeVersion)return;
  view.append(heading('Trash','Restore a project with its threads, or restore one thread. Previous work stays stopped.'));
  if(!result.items.length){empty(view,'Trash is empty.');return}
  for(const item of result.items){
    const row=node('section',undefined,'conversation-row'),label=node('div'),restore=node('button','Restore '+(item.threadId?'thread':'project'));
    append(label,node('strong',item.title),node('p',(item.threadId?'Thread':'Project and its threads')+' · '+new Date(item.deletedAt).toLocaleString(),'muted'));
    restore.onclick=async()=>{restore.disabled=true;try{
      await api(trashPath('restore',item.projectId,item.threadId),{method:'POST'});
      await refreshAfterTrash(item.projectId);await renderRoute(false);notice(item.threadId?'Thread restored.':'Project restored.')
    }catch(error){notice(error.message);restore.disabled=false}};
    append(row,label,restore);view.append(row);
  }
}
async function renderRoute(clearNotice=true){if(!signedIn)return;workspaceClearProjectListUpdater();planningRefreshCleanup();managedPaneCleanup();const version=++routeVersion;if(clearNotice)notice('');view.replaceChildren();try{const parts=location.hash.slice(1).split('/').map(decodeURIComponent);
$('nav-start-huddle').href=parts[0]==='project'&&parts[1]?fragment('project',parts[1],'start-huddle'):'#start-huddle';
const selected=parts[0]==='project'&&parts[1]?fragment('project',parts[1]):parts[0]==='new-project'?'#new-project':parts[0]==='start-huddle'?'#start-huddle':parts[0]==='connect-chats'?'#connect-chats':parts[0]==='sessions'?'#sessions':parts[0]==='inbox'?'#inbox':parts[0]==='trash'?'#trash':'#home';
for(const link of $('workspace').querySelectorAll('aside a.nav-link')){
  if(link.getAttribute('href')===selected)link.setAttribute('aria-current','page');else link.removeAttribute('aria-current');
}workspaceUpdateSidebar();if(parts[0]==='project'&&parts[1]){if(parts[2]==='start-huddle')await startPlanningHuddlePage(parts[1],version);else if(parts[2]==='huddle'&&parts[3]&&['work','update'].includes(parts[4])&&parts[5])await planningHuddlePage(parts[1],parts[3],version,parts[5],parts[4]==='update');else if(parts[2]==='huddle'&&parts[3])await planningHuddlePage(parts[1],parts[3],version);else if(parts[2]==='connect-chats')await connectChatsPage(parts[1],version);else if(parts[2]==='chat-connection'&&parts[3])await chatConnectionPage(parts[1],parts[3],version);else if(parts[2]==='conversation'&&parts[3])await conversationPage(parts[1],parts[3],parts[4]==='event'?parts[5]:null,version);else await projectPage(parts[1],version)}else if(parts[0]==='trash')await trashPage(version);else if(parts[0]==='new-project')await newNativeProjectPage(version);else if(parts[0]==='start-huddle')await startPlanningHuddlePage(null,version);else if(parts[0]==='connect-chats')await connectedChatsProjectPickerPage(version);else if(parts[0]==='sessions')await managedSessionsPage(version,parts[1],parts[2]==='compare'?parts[3]:null);else if(parts[0]==='workspace'){location.replace('#home');return}else if(parts[0]==='inbox')await inboxPage(version);else await overviewPage(version)}catch(error){if(version===routeVersion)notice(error.message)}}
window.addEventListener('hashchange',()=>renderRoute());
if(dashboardSetupTicket)showOwnerSetup();else checkSetup();
</script></body></html>
""";
}



















