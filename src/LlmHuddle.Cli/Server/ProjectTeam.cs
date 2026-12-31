using System.Security.Cryptography;
using System.Text;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Cli.Server;

/// <summary><paramref name="Computer"/> and <paramref name="Folder"/> are set for a new agent on another computer. <paramref name="Folder"/> alone gives an agent on this computer its own folder.</summary>
internal sealed record TeamAgent(string Host, string? AgentId = null, string? Computer = null, string? Folder = null);
internal sealed record TeamSetup(TeamAgent[] Agents, string RequestId, bool UseWorktrees = false, bool AllowWorkspaceEdits = false);
internal sealed record TeamMember(string AgentId, string DisplayName, string Host, string Status, string Detail, string? Place = null);
internal sealed record ProjectTeamState(string? WorkspacePath, string WorkspaceMode, string? DefaultThreadId, IReadOnlyList<TeamMember> Agents, string? Warning = null);

/// <summary>Puts the chosen LLMs into one project in a single step: agent identity, planning route, work folder and the "General" thread.
/// Every part is safe to repeat, so a failed agent can be set up again without touching the others.</summary>
internal sealed partial class ProjectTeam(NativeDestinationService native, NativeDestinationStore destinations, PlanningHuddleStore plans,
    ProjectPlanningConnectionStore connections, AgentRegistry registry, WorkspaceConfig config, RemoteComputers? computers = null, ProjectContext? context = null)
{
    private static readonly Dictionary<string, (string AgentId, string Name, ModelFamily Family)> Known = new(StringComparer.Ordinal)
    {
        ["codex"] = ("codex", "Codex", ModelFamily.CodexGpt),
        ["claude"] = ("claude", "Claude", ModelFamily.Claude),
        ["gemini"] = ("gemini", "Gemini", ModelFamily.Gemini),
        ["antigravity"] = ("antigravity", "Antigravity", ModelFamily.Gemini)
    };

    /// <summary>The tool of an agent on this computer. Gemini CLI and Antigravity use the same models, so only the name tells them apart.</summary>
    internal static string? HostOf(string agentId, ModelFamily? family) => family switch
    {
        ModelFamily.CodexGpt => "codex",
        ModelFamily.Claude => "claude",
        ModelFamily.Gemini => agentId == "gemini" || agentId.StartsWith("gemini-", StringComparison.Ordinal) ? "gemini" : "antigravity",
        _ => null
    };
    /// <summary>The name of the command that answers for this tool.</summary>
    internal static string? CommandOf(string? host) => host == "antigravity" ? "agy" : host;
    private string Root => Path.GetFullPath(config.ResolvedWorkspaceRoot ?? Environment.CurrentDirectory);

    internal async Task<ProjectTeamState> SetUpAsync(string project, TeamSetup setup, CancellationToken ct)
    {
        if (!Guid.TryParse(setup.RequestId, out _)) throw new ArgumentException("Use a UUID request ID.");
        if (setup.Agents is not { Length: >= 1 and <= PlanningHuddleStore.MaxParticipants }) throw new ArgumentException("Choose between one and eight agents.");
        var folder = destinations.GetProjectWorkingFolder(project) ?? destinations.SetProjectWorkingFolder(project, Root)!;
        string? warning = null;
        if (setup.UseWorktrees && GitWorktrees.RepositoryRoot(folder) is null)
            warning = "This folder is not a Git repository, so all agents share it. Run git init and make a first commit to use worktrees.";
        destinations.SetProjectWorkspaceMode(project, setup.UseWorktrees && warning is null ? "worktree" : "auto");

        var failures = new Dictionary<string, TeamMember>(StringComparer.Ordinal);
        var members = new List<string>();
        foreach (var choice in setup.Agents)
        {
            var id = choice.AgentId ?? (Known.TryGetValue(choice.Host, out var known) ? known.AgentId : choice.Host);
            if (choice.Computer is not null) id += "-" + choice.Computer;
            try
            {
                var agent = choice.Computer is null ? await RegisterAsync(choice, ct) : await RegisterRemoteAsync(project, choice, ct);
                id = agent.AgentId;
                if (members.Contains(id)) continue;
                var own = choice.Computer is null && choice.Folder is { } separate ? separate : folder;
                if (choice.Computer is null && choice.Folder is not null) context?.Store.SetFolder(project, id, own);
                if (computers?.Place(project, id) is { } place)
                {
                    // Its tool runs on the other computer. Nothing is needed here.
                    if (place.Problem is { } problem) throw new InvalidOperationException(problem);
                    var host = choice.Host;
                    Connect(project, id, host);
                    if (destinations.CurrentProjectDefaults(project, [id]).Count == 0)
                        await native.SetProjectWorkDestinationAsync(project, id, host, "new", null, folder, StepId(setup.RequestId, id), setup.AllowWorkspaceEdits, ct);
                    members.Add(id);
                    continue;
                }
                var cli = native.Hosts().FirstOrDefault(h => h.Host == CommandOf(choice.Host));
                if (cli is not { Available: true })
                {
                    failures[id] = new(id, agent.DisplayName, choice.Host, "waiting-for-host",
                        choice.Host == "antigravity" ? AntigravityApp.Missing : "Its command-line tool is not installed on this computer.");
                    if (choice.Host != "antigravity") continue;
                }
                Connect(project, id, choice.Host);
                if (cli is { Available: true } && destinations.CurrentProjectDefaults(project, [id]).Count == 0)
                    await native.SetProjectWorkDestinationAsync(project, id, cli.Host, "new", null, own, StepId(setup.RequestId, id), setup.AllowWorkspaceEdits, ct);
                members.Add(id);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                failures[id] = new(id, id, choice.Host, "failed", e.Message);
            }
        }
        if (members.Count > 0)
        {
            var general = plans.EnsureDefaultThread(project, members);
            var everyone = general.Participants.Select(p => p.AgentId).Union(members, StringComparer.Ordinal).Take(PlanningHuddleStore.MaxParticipants).ToArray();
            if (everyone.Length > general.Participants.Count)
                plans.SetChatParticipants(project, general.HuddleId, everyone, StepId(setup.RequestId, "general"));
        }
        var state = await ReadAsync(project, ct);
        return state with { Warning = warning, Agents = state.Agents.Where(a => !failures.ContainsKey(a.AgentId)).Concat(failures.Values).ToArray() };
    }

    internal async Task<ProjectTeamState> ReadAsync(string project, CancellationToken ct)
    {
        var general = plans.FindDefaultThread(project);
        var names = (await registry.ListAgentsAsync(ct)).ToDictionary(a => a.AgentId, a => a.DisplayName, StringComparer.Ordinal);
        var status = general is null ? [] : await native.ListAsync(project, general.HuddleId, ct);
        return new(destinations.GetProjectWorkingFolder(project), destinations.GetProjectWorkspaceMode(project), general?.HuddleId,
            status.Select(d => new TeamMember(d.AgentId, names.GetValueOrDefault(d.AgentId) ?? d.AgentId, d.Host == "agy" ? "antigravity" : d.Host, d.Status, d.Detail, d.Place)).ToArray());
    }

    /// <summary>Lets the owner add an installed CLI as an agent. The CLI does not have to register itself first.</summary>
    internal async Task<IReadOnlyList<string>> RegisterInstalledAsync(string project, IReadOnlyList<string> agentIds, CancellationToken ct)
    {
        foreach (var id in agentIds)
            if (computers?.Place(project, id)?.Problem is { } problem) throw new ArgumentException(problem);
        var registered = (await registry.ListAgentsAsync(ct)).Select(a => a.AgentId).ToHashSet(StringComparer.Ordinal);
        foreach (var id in agentIds.Distinct(StringComparer.Ordinal).Where(id => !registered.Contains(id)))
            await RegisterAsync(new(id, id), ct);
        return agentIds;
    }

    /// <summary>Adds one more agent of this host to the project under a free name, such as "codex" and then "codex-2".</summary>
    internal async Task<string> JoinAsync(string project, string host, IReadOnlySet<string> taken, CancellationToken ct)
    {
        var id = (await RegisterAsync(new(host), ct)).AgentId;
        for (var n = 2; taken.Contains(id); n++) id = Known[host].AgentId + "-" + n;
        await RegisterAsync(new(host, id), ct);
        Connect(project, id, host);
        return id;
    }

    private void Connect(string project, string agentId, string host)
    {
        var planning = computers?.IsRemote(agentId) == true ? host : PlanningHost(host);
        if (connections.List(project).FirstOrDefault(c => c.AgentId == agentId) is not { } old ||
            old is { Host: "antigravity", Enabled: true, NativeId: null, LastHeartbeatUtc: null } && planning == "agy")
            connections.Set(project, agentId, planning, Root, true, onlyIfMissing: true);
    }

    private async Task<AgentRegistration> RegisterAsync(TeamAgent choice, CancellationToken ct)
    {
        if (!Known.TryGetValue(choice.Host, out var known))
            throw new ArgumentException("Huddle cannot start this tool. Connect it through MCP and let it register itself.");
        var id = choice.AgentId ?? known.AgentId;
        var agents = await registry.ListAgentsAsync(ct);
        var existing = agents.FirstOrDefault(a => a.AgentId == id);
        if (existing is null && choice.AgentId is null)
            existing = agents.Where(a => HostOf(a.AgentId, a.Family) == choice.Host && computers?.IsRemote(a.AgentId) != true && NativeDestinationService.SameFolder(a.WorkspaceRoot, Root)).ToArray() is [var only] ? only : null;
        if (existing is not null)
            return existing.Family == known.Family && NativeDestinationService.SameFolder(existing.WorkspaceRoot, Root) ? existing
                : throw new InvalidOperationException("Another agent already uses this name.");
        var number = id.StartsWith(known.AgentId + "-", StringComparison.Ordinal) && int.TryParse(id.AsSpan(known.AgentId.Length + 1), out var n) && n is > 1 and < 100 ? " " + n : null;
        if (id != known.AgentId && number is null) throw new ArgumentException("This agent is not registered.");
        var now = DateTimeOffset.UtcNow;
        return await registry.UpsertAgentAsync(new(id, known.Name + number, known.Family, "default", BillingMode.SubscriptionCli, Root, now, now), ct);
    }

    /// <summary>Adds an agent that runs on another computer. It gets its own name, because an agent never changes its computer.
    /// The connection, the folder and the tool are checked first.</summary>
    private async Task<AgentRegistration> RegisterRemoteAsync(string project, TeamAgent choice, CancellationToken ct)
    {
        var host = choice.Host;
        if (computers is null || !RemoteComputers.Hosts.Contains(host)) throw new ArgumentException("This tool cannot run on another computer.");
        var folder = RemoteComputers.Folder(choice.Folder);
        var computer = destinations.Computers().FirstOrDefault(c => c.Name == choice.Computer) ?? throw new ArgumentException("Add this computer first.");
        var known = Known[host];
        var check = await computers.CheckAsync(computer, folder, ct);
        if (!check.Connected) throw new InvalidOperationException(check.Detail);
        if (!check.Found.Contains(host)) throw new InvalidOperationException($"{known.Name} is not installed on \"{computer.Name}\".");
        if (check.Tools != computer.Tools) destinations.SaveComputer(computer with { Tools = check.Tools });

        var agents = await registry.ListAgentsAsync(ct);
        var there = destinations.RemoteAgents().Where(a => a.Value == computer.Name).Select(a => a.Key).ToHashSet(StringComparer.Ordinal);
        var same = agents.Where(a => there.Contains(a.AgentId) && a.Family == known.Family)
            .Select(a => (Agent: a, destinations.PlaceOf(project, a.AgentId)?.Folder)).ToArray();
        var agent = same.FirstOrDefault(a => a.Folder == folder).Agent ?? same.FirstOrDefault(a => a.Folder is null).Agent;
        if (agent is null)
        {
            var taken = agents.Select(a => a.AgentId).Concat(destinations.RemoteAgents().Keys).ToHashSet(StringComparer.Ordinal);
            string id = known.AgentId + "-" + computer.Name, name = known.Name;
            for (var n = 2; taken.Contains(id); n++) (id, name) = ($"{known.AgentId}-{computer.Name}-{n}", known.Name + " " + n);
            var now = DateTimeOffset.UtcNow;
            agent = new(id, $"{name} ({computer.Name})", known.Family, "default", BillingMode.SubscriptionCli, Root, now, now);
        }
        // The place comes first: an agent that is known without its place would start on this computer.
        destinations.PlaceRemoteAgent(project, agent.AgentId, computer.Name, folder);
        return await registry.UpsertAgentAsync(agent, ct);
    }

    // Without the app or its command, Antigravity can still take part through a sidecar that the owner set up.
    private string PlanningHost(string host) => host == "antigravity" && native.Hosts().Any(h => h.Host == "agy" && h.Available) ? "agy" : host;

    internal static string StepId(string requestId, string step) =>
        new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("team:" + requestId + ":" + step))[..16]).ToString("D");
}

internal static class ProjectTeamEndpoints
{
    internal sealed record NewChat(string Title, string[] AgentIds, string RequestId);
    internal sealed record ChatMembers(string[] AgentIds, string RequestId);

    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/operator/projects/{projectId}");
        group.AddEndpointFilter(async (ctx, next) =>
        {
            var id = (string)ctx.HttpContext.Request.RouteValues["projectId"]!;
            var projects = ctx.HttpContext.RequestServices.GetRequiredService<ICollaborationService>();
            var project = (await projects.ListProjectsAsync(ct: ctx.HttpContext.RequestAborted)).FirstOrDefault(p => p.ProjectId == id);
            if (project is null) return Results.NotFound(new { error = "Project not found." });
            if (project.RequestedByUserId != Environment.UserName)
                return Results.Json(new { error = "Only the requesting local owner can manage this project's agents." }, statusCode: 403);
            try { return await next(ctx); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "Thread not found." }); }
            catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message }); }
        });
        SessionLinks.Map(app, group);
        ProjectContext.Map(group);
        group.MapGet("/work-mode", (string projectId, ProjectTeam team) => Results.Ok(team.ReadWorkMode(projectId)));
        group.MapPut("/work-mode", async (string projectId, WorkModeChange body, ProjectTeam team, CancellationToken ct) => Results.Ok(await team.SetWorkModeAsync(projectId, body, ct)));
        group.MapPost("/chats/{threadId}/plans", async (string projectId, string threadId, NewPlan body, ProjectTeam team, CancellationToken ct) =>
            Results.Ok(await team.StartPlanAsync(projectId, threadId, body, null, ct)));
        group.MapPost("/chats/{threadId}/plans/{planId}/approve", (string projectId, string threadId, string planId, PlanApproval body, ProjectTeam team) =>
            Results.Ok(team.ApprovePlan(projectId, planId, body)));
        group.MapGet("/team", async (string projectId, ProjectTeam team, CancellationToken ct) => Results.Ok(await team.ReadAsync(projectId, ct)));
        group.MapPost("/team", async (string projectId, TeamSetup body, ProjectTeam team, CancellationToken ct) => Results.Ok(await team.SetUpAsync(projectId, body, ct)));
        group.MapPost("/chats", async (string projectId, NewChat body, ProjectTeam team, PlanningHuddleStore plans, CancellationToken ct) =>
            Results.Ok(plans.CreateChat(projectId, body.Title, await team.RegisterInstalledAsync(projectId, body.AgentIds, ct), body.RequestId)));
        group.MapPut("/chats/{threadId}/participants", async (string projectId, string threadId, ChatMembers body, ProjectTeam team, PlanningHuddleStore plans, CancellationToken ct) =>
            Results.Ok(plans.SetChatParticipants(projectId, threadId, await team.RegisterInstalledAsync(projectId, body.AgentIds, ct), body.RequestId)));
    }
}
