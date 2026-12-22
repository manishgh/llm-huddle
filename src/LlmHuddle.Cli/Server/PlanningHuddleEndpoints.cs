using System.Diagnostics;
using System.Text;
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
    internal sealed record Start(string Goal, string[] AgentIds, string RequestId, decimal PlanningBudgetUsd = 0,
        bool RequireManualApproval = false, string? LeaderAgentId = null, string? WorkspaceMode = null,
        Dictionary<string, string[]>? PathLeases = null);

    internal sealed record PlanDecision(string Decision, int ExpectedRevision, string? Reason, string RequestId);

    internal sealed record Launch(string RequestId);
    internal sealed record ThreadTitle(string Title, int ExpectedRevision);

    internal sealed record DestinationSelection(string Host, string Mode, string? NativeId, string WorkspacePath, string RequestId,
        bool AllowWorkspaceEdits = false, bool UseForFutureHuddles = false);

    internal sealed record OwnerChatMessage(string Message, string RequestId, string[]? Mentions = null, string? ReplyToEventId = null);
    internal sealed record LeaderSelection(string LeaderAgentId, string RequestId);
    internal sealed record WorkspaceModeSelection(string WorkspaceMode, string RequestId, Dictionary<string, string[]>? PathLeases = null);
    internal sealed record CheckpointResolution(string Decision, string RequestId, string? Note = null);
    internal sealed record ProvisionWorktrees(string RequestId);

    internal static void Map(WebApplication app)
    {
        ProjectWorkingFolderEndpoints.Map(app);
        WorkspaceTrashEndpoints.Map(app);
        ProjectApprovalPolicyEndpoints.Map(app);
        HostProjectEndpoints.Map(app);
        NativeProjectChatEndpoints.Map(app);
        ProjectPlanningConnectionEndpoints.Map(app);

        var owner = app.MapGroup("/api/operator");

        owner.MapPost("/workspace-project", async (ICollaborationService projects, WorkspaceConfig config, CancellationToken ct) =>
        {
            var root = Path.GetFullPath(config.ResolvedWorkspaceRoot ?? Environment.CurrentDirectory);
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
            var user = Environment.UserName;
            var fingerprint = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(root + "\n" + user));
            var request = new CreateProjectRequest(string.IsNullOrWhiteSpace(name) ? "Local workspace" : name,
                CollaborationProjectKind.Implementation, "Collaboration in the local workspace.", user,
                "workspace-" + Convert.ToHexStringLower(fingerprint), "llm-huddle");
            return Results.Ok(await projects.CreateProjectAsync(request, ct));
        });

        owner.MapGet("/planning-participants", async (PlanningParticipantCatalog catalog, CancellationToken ct) =>
            Results.Ok(new { items = await catalog.ListAsync(ct), maxCalls = PlanningParticipantCatalog.MaxCalls, outputCap = PlanningParticipantCatalog.OutputCap }));

        owner.MapGet("/native-hosts", (NativeDestinationService service) => Results.Ok(new { items = service.Hosts() }));

        var project = owner.MapGroup("/projects/{projectId}/huddles");

        project.AddEndpointFilter(async (ctx, next) =>
        {
            var id = ctx.HttpContext.Request.RouteValues["projectId"] as string;
            var svc = ctx.HttpContext.RequestServices.GetRequiredService<ICollaborationService>();
            var target = (await svc.ListProjectsAsync(ct: ctx.HttpContext.RequestAborted)).FirstOrDefault(p => p.ProjectId == id);
            if (target is null) return Results.NotFound(new { error = "Project not found." });
            var reqPath = ctx.HttpContext.Request.Path.Value;
            if ((ctx.HttpContext.Request.Method != "GET" ||
                 reqPath?.Contains("/destinations", StringComparison.Ordinal) == true ||
                 reqPath?.Contains("/deliveries", StringComparison.Ordinal) == true ||
                 reqPath?.Contains("/native-chats/", StringComparison.Ordinal) == true ||
                 reqPath?.Contains("/events", StringComparison.Ordinal) == true ||
                 reqPath?.Contains("/blackboard", StringComparison.Ordinal) == true) &&
                target.RequestedByUserId != Environment.UserName)
            {
                return Results.Json(new { error = "Only the requesting local user can manage this huddle." }, statusCode: 403);
            }
            try { return await next(ctx); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "Huddle or participant not found." }); }
            catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message }); }
        });

        StudioEndpoints.Map(owner, project, app.Lifetime.ApplicationStopping);

        project.MapGet("/{huddleId}/native-chats/{agentId}", async (string projectId, string huddleId, string agentId, string host, string workspacePath, NativeDestinationService service, CancellationToken ct) =>
            Results.Ok(new { items = await service.ChatsAsync(projectId, huddleId, agentId, host, workspacePath, ct) }));

        project.MapGet("/{huddleId}/deliveries", (string projectId, string huddleId, PlanningHuddleStore plans, NativeDestinationStore store) =>
            plans.Get(projectId, huddleId) is null ? Results.NotFound() : Results.Ok(new { items = store.History(projectId, huddleId) }));

        project.MapGet("/{huddleId}/destinations", async (string projectId, string huddleId, PlanningHuddleStore plans, NativeDestinationService service, CancellationToken ct) =>
            plans.Get(projectId, huddleId) is null ? Results.NotFound() : Results.Ok(new { items = await service.ListAsync(projectId, huddleId, ct), projectDefaults = service.ProjectDefaults(projectId, huddleId) }));

        project.MapPost("/{huddleId}/destinations/{agentId}", async (string projectId, string huddleId, string agentId, DestinationSelection body, NativeDestinationService service, CancellationToken ct) =>
            Results.Ok(await service.SelectAsync(projectId, huddleId, agentId, body.Host, body.Mode, body.NativeId, body.WorkspacePath, body.RequestId, ct, body.AllowWorkspaceEdits, body.UseForFutureHuddles)));

        project.MapGet("", (string projectId, PlanningHuddleStore store) => Results.Ok(new { items = store.List(projectId) }));

        project.MapPut("/{huddleId}/title", (string projectId, string huddleId, ThreadTitle body, PlanningHuddleStore store) =>
            Results.Ok(store.SetTitle(projectId, huddleId, body.ExpectedRevision, body.Title)));

        project.MapPost("", async (string projectId, Start body, PlanningHuddleStore store, PlanningParticipantCatalog catalog, HttpContext ctx, CancellationToken ct) =>
        {
            if (body.AgentIds is not { Length: >= PlanningHuddleStore.MinParticipants and <= PlanningHuddleStore.MaxParticipants })
                return Results.BadRequest(new { error = "Choose between two and eight distinct participants." });
            var available = await catalog.ListAsync(ct);
            if (body.AgentIds.Any(id => !available.Any(p => p.AgentId == id)))
                return Results.BadRequest(new { error = "A selected participant is unavailable. Refresh the participant list." });
            var routes = catalog.Routes().Where(r => body.AgentIds.Contains(r.AgentId, StringComparer.Ordinal)).ToArray();
            if (routes.Length != available.Count(p => p.Metered && body.AgentIds.Contains(p.AgentId)))
                return Results.Conflict(new { error = "The API configuration changed. Refresh the participant list." });
            if (body.PlanningBudgetUsd < 0 || body.PlanningBudgetUsd > 25 || (routes.Length == 0 && body.PlanningBudgetUsd != 0) ||
                (routes.Length > 0 && body.PlanningBudgetUsd < routes.Sum(r => r.Reserve)))
                return Results.BadRequest(new { error = routes.Length == 0 ? "Native hosts use a zero Huddle API budget." : "Choose a budget covering the first call for each selected API planner, up to $25." });
            if (routes.Length > 0 && Encoding.UTF8.GetByteCount(body.Goal ?? "") > 8000)
                return Results.BadRequest(new { error = "Use a shorter goal for API planning (up to 8,000 UTF-8 bytes)." });
            var result = store.Create(projectId, body.Goal!, body.AgentIds, body.RequestId, body.PlanningBudgetUsd,
                routes.ToDictionary(r => r.AgentId, r => r.Binding),
                requireManualApproval: body.RequireManualApproval,
                leaderAgentId: body.LeaderAgentId,
                workspaceMode: body.WorkspaceMode,
                pathLeases: body.PathLeases);
            Log(ctx, "start");
            return Results.Ok(result);
        });

        project.MapGet("/{huddleId}", async (string projectId, string huddleId, PlanningHuddleStore store, PlanningCallLedger ledger,
            PlanningParticipantCatalog catalog, PlanningListenerPresence presence, ICollaborationService projects, CancellationToken ct) =>
        {
            var target = (await projects.ListProjectsAsync(ct: ct)).FirstOrDefault(p => p.ProjectId == projectId);
            if (target?.RequestedByUserId != Environment.UserName)
                return Results.Json(new { error = "Only the requesting local user can read this huddle." }, statusCode: 403);
            var item = store.Get(projectId, huddleId);
            if (item is null) return Results.NotFound();
            var budget = ledger.Read(huddleId, item.Huddle.PlanningBudgetUsd);
            var listeningAgentIds = item.Huddle.Participants.Select(p => p.AgentId).Where(id => presence.IsListening(id, projectId, huddleId)).ToArray();
            var receipts = store.WakeReceipts(projectId, huddleId);
            var managed = app.Services.GetRequiredService<ProjectPlanningConnectionStore>().List(projectId)
                .Where(c => c.Enabled && c.Ready && c.Host is "codex" or "claude" or "gemini" or "agy")
                .Select(c => c.AgentId).ToHashSet(StringComparer.Ordinal);
            var planningRoutes = item.Huddle.Participants.Select(p => new
            {
                p.AgentId,
                projectId,
                huddleId,
                ready = managed.Contains(p.AgentId) || presence.IsListening(p.AgentId, projectId, huddleId),
                mode = managed.Contains(p.AgentId) ? "managed-cli" : presence.Mode(p.AgentId, projectId, huddleId) ?? "unknown",
                lastDelivery = receipts.FirstOrDefault(r => r.AgentId == p.AgentId)
            }).ToArray();

            var blackboard = store.ListBlackboard(projectId, huddleId);
            var tokens = ledger.ReadTelemetry(huddleId);
            var totalPromptTokens = tokens.CachedReadTokens + tokens.UncachedInputTokens + tokens.CacheWriteTokens;
            var telemetry = new
            {
                cachedReadTokens = tokens.CachedReadTokens,
                uncachedInputTokens = tokens.UncachedInputTokens,
                cacheWriteTokens = tokens.CacheWriteTokens,
                outputTokens = tokens.OutputTokens,
                cacheHitRatio = totalPromptTokens > 0 ? Math.Round((double)tokens.CachedReadTokens / totalPromptTokens, 4) : 0.0,
                blackboardEntries = blackboard.Count,
                totalEvents = item.Events.Count
            };

            return Results.Ok(new
            {
                item.Huddle,
                item.Events,
                planningRoutes,
                planningDeliveries = receipts,
                workThreads = PlanningWorkThreads.List(item),
                listeningAgentIds,
                budget = budget with { Notices = PlanningModelRunner.Notices(item, budget, catalog) },
                blackboard,
                telemetry
            });
        });

        project.MapGet("/{huddleId}/events", (string projectId, string huddleId, long? afterSequence, PlanningHuddleStore store) =>
        {
            var item = store.Get(projectId, huddleId);
            if (item is null) return Results.NotFound();
            var threshold = afterSequence ?? 0;
            var delta = item.Events.Where(e => e.Sequence > threshold).ToArray();
            return Results.Ok(new { huddle = item.Huddle, events = delta, lastEventSequence = item.Huddle.LastEventSequence });
        });

        project.MapPost("/{huddleId}/messages", (string projectId, string huddleId, OwnerChatMessage body, PlanningHuddleStore store, HttpContext context) =>
        {
            var updated = store.OwnerMessage(projectId, huddleId, body.Message, body.RequestId, body.Mentions, body.ReplyToEventId);
            Log(context, "owner-message");
            return Results.Ok(updated);
        });

        project.MapPut("/{huddleId}/leader", (string projectId, string huddleId, LeaderSelection body, PlanningHuddleStore store, HttpContext context) =>
        {
            var updated = store.ElectLeader(projectId, huddleId, body.LeaderAgentId, body.RequestId);
            Log(context, "elect-leader");
            return Results.Ok(updated);
        });

        project.MapPut("/{huddleId}/workspace-mode", (string projectId, string huddleId, WorkspaceModeSelection body, PlanningHuddleStore store, HttpContext context) =>
        {
            var updated = store.SetWorkspaceMode(projectId, huddleId, body.WorkspaceMode, body.RequestId, body.PathLeases);
            Log(context, "workspace-mode");
            return Results.Ok(updated);
        });

        project.MapPost("/{huddleId}/checkpoints/{eventId}/resolve", (string projectId, string huddleId, string eventId, CheckpointResolution body, PlanningHuddleStore store, HttpContext context) =>
        {
            var updated = store.ResolveCheckpoint(projectId, huddleId, eventId, body.Decision, body.RequestId, body.Note);
            Log(context, "resolve-checkpoint");
            return Results.Ok(updated);
        });

        project.MapGet("/{huddleId}/blackboard", (string projectId, string huddleId, PlanningHuddleStore store) =>
            Results.Ok(new { items = store.ListBlackboard(projectId, huddleId) }));

        project.MapGet("/{huddleId}/blackboard/{*key}", (string projectId, string huddleId, string key, PlanningHuddleStore store) =>
        {
            var decodedKey = Uri.UnescapeDataString(key);
            return store.GetBlackboard(projectId, huddleId, decodedKey) is { } entry ? Results.Ok(entry) : Results.NotFound();
        });

        project.MapPost("/{huddleId}/worktrees", async (string projectId, string huddleId, ProvisionWorktrees body,
            PlanningHuddleStore store, NativeDestinationStore destinations, HttpContext context, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.RequestId))
                return Results.BadRequest(new { error = "A request ID is required." });
            var item = store.Get(projectId, huddleId);
            if (item is null) return Results.NotFound();
            var workingFolder = destinations.GetProjectWorkingFolder(projectId);
            if (string.IsNullOrWhiteSpace(workingFolder) || !Directory.Exists(workingFolder))
                return Results.BadRequest(new { error = "Configure an existing project working folder before provisioning worktrees." });

            var hasGit = HasGitRepository(workingFolder);
            var effectiveMode = item.Huddle.WorkspaceMode;
            if (hasGit && item.Huddle.State is not (PlanningHuddleState.Stopped or PlanningHuddleState.Expired))
            {
                effectiveMode = store.SetWorkspaceMode(projectId, huddleId, "worktree", "worktree-mode:" + body.RequestId).WorkspaceMode;
            }

            var shortId = huddleId.Length >= 8 ? huddleId[..8] : huddleId;
            var results = new List<object>();

            foreach (var participant in item.Huddle.Participants.Where(p => !p.AgentId.StartsWith("api-", StringComparison.Ordinal)))
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(participant.AgentId, "^[a-z0-9_-]{1,64}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                    throw new ArgumentException("Invalid participant agent ID for worktree path.");
                var branch = $"huddle/{shortId}/{participant.AgentId}";
                var worktreePath = Path.Combine(workingFolder, ".llm-huddle", "worktrees", shortId, participant.AgentId);
                if (!hasGit)
                {
                    results.Add(new { agentId = participant.AgentId, branch, path = worktreePath, provisioned = false, detail = "Project folder is not a Git repository; using shared folder fallback." });
                    continue;
                }
                if (Directory.Exists(worktreePath) && (File.Exists(Path.Combine(worktreePath, ".git")) || Directory.Exists(Path.Combine(worktreePath, ".git"))))
                {
                    results.Add(new { agentId = participant.AgentId, branch, path = worktreePath, provisioned = true, detail = "Existing git worktree ready." });
                    continue;
                }
                var (provisioned, detail) = await TryProvisionGitWorktreeAsync(workingFolder, branch, worktreePath, ct);
                results.Add(new { agentId = participant.AgentId, branch, path = worktreePath, provisioned, detail });
            }

            Log(context, "provision-worktrees");
            return Results.Ok(new { workspaceMode = hasGit ? "worktree" : effectiveMode, items = results });
        });

        project.MapGet("/{huddleId}/work/{revision:int}", async (string projectId, string huddleId, int revision,
            PlanningHuddleStore store, ICollaborationService projects, CancellationToken ct) =>
        {
            var target = (await projects.ListProjectsAsync(ct: ct)).FirstOrDefault(p => p.ProjectId == projectId);
            if (target?.RequestedByUserId != Environment.UserName)
                return Results.Json(new { error = "Only the requesting local user can read this work thread." }, statusCode: 403);
            var item = store.Get(projectId, huddleId);
            var thread = item is null ? null : PlanningWorkThreads.Read(item, revision);
            return thread is null ? Results.NotFound() : Results.Ok(thread);
        });

        project.MapPost("/{huddleId}/decision", (string projectId, string huddleId, PlanDecision body, PlanningHuddleStore store, NativeDestinationService destinations, HttpContext context) =>
        {
            var plan = body.Decision switch
            {
                "Approve" => destinations.ApproveWithDefaults(projectId, huddleId, body.ExpectedRevision, body.RequestId),
                "RequestChanges" => store.RequestChanges(projectId, huddleId, body.ExpectedRevision, body.Reason ?? "", body.RequestId),
                "Stop" => store.Stop(projectId, huddleId, body.ExpectedRevision, body.RequestId, body.Reason),
                _ => throw new ArgumentException("Choose Approve, RequestChanges, or Stop.")
            };
            Log(context, body.Decision);
            return Results.Ok(plan);
        });

        project.MapPost("/{huddleId}/participants/{agentId}/launch", async (string projectId, string huddleId, string agentId, Launch body,
            PlanningHuddleStore store, PlanningParticipantCatalog catalog, IManagedSessionManager sessions, CancellationToken ct) =>
        {
            var plan = store.Get(projectId, huddleId)?.Huddle;
            if (plan is null || !plan.Participants.Any(p => p.AgentId == agentId)) return Results.NotFound();
            if (plan.State is not (PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested))
                return Results.Conflict(new { error = "This huddle is no longer negotiating." });
            var participant = (await catalog.ListAsync(ct)).FirstOrDefault(p => p.AgentId == agentId);
            if (participant?.ManagedProviderId is null || !participant.CanLaunch || participant.Metered)
                return Results.Conflict(new { error = "This participant has no available local CLI." });
            if (!Guid.TryParse(body.RequestId, out var launchId)) return Results.BadRequest(new { error = "A launch request ID is required." });
            var session = await sessions.StartAsync(Environment.UserName, participant.ManagedProviderId,
                "Huddle " + huddleId[..8] + " · " + agentId, "plan-" + huddleId[..8] + "-" + agentId + "-" + launchId.ToString("N"), 100, 30, ct);
            var invitationText = $"Open planning huddle {huddleId} using huddle_plan_read. Discuss the goal with the invited agents, propose your own role, and accept the agreed revision. Wait for the owner's approval before doing the work.";
            return Results.Ok(new { session.SessionId, invitationText });
        });
    }

    private static bool HasGitRepository(string folder)
    {
        var current = new DirectoryInfo(Path.GetFullPath(folder));
        while (current is not null)
        {
            var gitPath = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(gitPath) || File.Exists(gitPath)) return true;
            current = current.Parent;
        }
        return false;
    }

    private static async Task<(bool Provisioned, string Detail)> TryProvisionGitWorktreeAsync(
        string workingFolder, string branch, string worktreePath, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(worktreePath)!);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = workingFolder,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }.WithUtf8Streams();
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("safe.directory=*");
            start.ArgumentList.Add("worktree");
            start.ArgumentList.Add("add");
            start.ArgumentList.Add("-B");
            start.ArgumentList.Add(branch);
            start.ArgumentList.Add(worktreePath);

            using var process = Process.Start(start);
            if (process is null) return (false, "Git executable could not be started.");
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            _ = await stdoutTask;
            var stderr = (await stderrTask).Trim();
            if (process.ExitCode == 0)
                return (true, "Git worktree provisioned.");
            var summary = string.IsNullOrWhiteSpace(stderr)
                ? $"git worktree add exited with code {process.ExitCode}."
                : stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0];
            return (false, summary.Length > 240 ? summary[..240] : summary);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            return (false, "Git worktree provisioning unavailable in this environment; using shared folder fallback.");
        }
    }

    private static void Log(HttpContext ctx, string action) =>
        ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("LlmHuddle.Operations.Planning")
            .LogInformation("Planning huddle action={Action} traceId={TraceId}", action, ctx.TraceIdentifier);
}
