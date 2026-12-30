using LlmHuddle.Core.Collaboration;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Cli.Server;

/// <summary>A thread in which agents continue the owner's earlier chats, each from a copy. <paramref name="Chats"/> maps a tool to a chat ID. A tool without one starts fresh.</summary>
internal sealed record StartThread(string Title, IReadOnlyDictionary<string, string> Chats);
/// <param name="WorkspacePath">With <see cref="TeamAgent.Folder"/> set for every agent, this is only the place for repositories that Huddle gets from a Git address.</param>
/// <param name="Agents">A folder of its own can also be a Git address.</param>
/// <param name="Roles">Uses the tool names, because the agents have no names yet.</param>
/// <param name="Message">The owner's request. Null sets the project up without starting work.</param>
/// <param name="Approval">"auto": work starts when the agents agree on a plan. "ask": every plan waits for the owner.</param>
internal sealed record StartProject(string Name, string? WorkspacePath, bool CreateFolder, TeamAgent[] Agents, string RequestId, string? Message = null,
    string Approval = "auto", bool AllowEdits = true, bool UseWorktrees = false, string? Description = null,
    ProjectRoles? Roles = null, StartThread[]? Threads = null);
internal sealed record StartedProject(string ProjectId, string? ThreadId, IReadOnlyList<string> Problems);

/// <summary>Everything that "Create project" does, in one request. It runs to its end when the owner leaves the page, so no choice has to be made twice.
/// Every step has a fixed ID, so repeating the request repeats nothing that is done.</summary>
internal static class ProjectStart
{
    internal static async Task<StartedProject> RunAsync(StartProject start, ICollaborationService projects, HostProjectService hosts, NativeDestinationStore destinations,
        ProjectTeam team, PlanningHuddleStore plans, ProjectContextStore context, ExistingSessionCatalog sessions, CancellationToken ct)
    {
        if (!Guid.TryParse(start.RequestId, out _)) throw new ArgumentException("Use a UUID request ID.");
        if (string.IsNullOrWhiteSpace(start.Name)) throw new ArgumentException("Enter a project name.");
        if (start.Approval is not ("ask" or "auto")) throw new ArgumentException("Choose ask or auto.");
        if (start.Agents is not { Length: >= 1 and <= PlanningHuddleStore.MaxParticipants }) throw new ArgumentException("Choose between one and eight agents.");
        if (start.Message?.Length > 8000) throw new ArgumentException("Shorten the request to 8000 characters.");
        string Step(string name) => ProjectTeam.StepId(start.RequestId, "start:" + name);
        var agents = start.Agents;
        var separate = agents.Any(a => a.Folder is not null);
        if (separate && (agents.Any(a => string.IsNullOrWhiteSpace(a.Folder) || a.Computer is not null) || agents.DistinctBy(a => a.Host).Count() != agents.Length))
            throw new ArgumentException("Choose a different agent and a folder or Git address for each project.");
        var threads = start.Threads ?? [];
        if (threads.Length > 20) throw new ArgumentException("Pair at most 20 threads at a time.");
        if (threads.Length > 0)
        {
            var known = sessions.List();
            foreach (var pair in threads)
            {
                if (string.IsNullOrWhiteSpace(pair.Title) || pair.Chats is not { Count: > 0 }) throw new ArgumentException("Choose at least one chat for each thread.");
                foreach (var (host, id) in pair.Chats)
                {
                    if (agents.All(a => a.Host != host)) throw new ArgumentException("Choose chats of the chosen agents.");
                    var chat = known.FirstOrDefault(s => s.Host == host && s.SessionId.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException("A selected chat was not found on this computer. Refresh the list.");
                    if (chat.Problem is not null) throw new InvalidOperationException($"\"{chat.Title}\" cannot be linked. {chat.Problem}");
                    // A copy starts only in the folder of its original.
                    if (!NativeDestinationService.SameFolder(chat.Folder, agents.First(a => a.Host == host).Folder ?? start.WorkspacePath ?? "")) throw new ArgumentException($"\"{chat.Title}\" belongs to another folder.");
                }
            }
        }
        // The folders are checked before anything is created.
        if (separate)
        {
            var parent = start.WorkspacePath;
            if (agents.Any(a => GitWorktrees.IsAddress(a.Folder!.Trim())) && (parent is null || !Path.IsPathFullyQualified(parent) || parent.StartsWith(@"\\", StringComparison.Ordinal)))
                throw new ArgumentException("Choose a folder on this computer for the Git copy.");
            var places = new List<TeamAgent>();
            foreach (var a in agents)
                places.Add(a with { Folder = NativeDestinationStore.NormalizeProjectWorkingFolder(GitWorktrees.IsAddress(a.Folder!.Trim()) ? await GitWorktrees.CloneAsync(a.Folder, parent!, ct) : a.Folder.Trim(), false) });
            agents = [.. places];
        }
        var wanted = separate ? agents[0].Folder : start.WorkspacePath;
        var isNew = !Directory.Exists(wanted);
        var path = NativeDestinationStore.NormalizeProjectWorkingFolder(wanted, start.CreateFolder) ?? throw new ArgumentException("Choose a project folder.");

        var project = await projects.CreateProjectAsync(new(start.Name.Trim(), CollaborationProjectKind.Implementation,
            string.IsNullOrWhiteSpace(start.Description) ? "Project created by the local owner." : start.Description.Trim(), Environment.UserName, start.RequestId, "llm-huddle"), ct);
        var folder = destinations.SetProjectWorkingFolder(project.ProjectId, path)!;
        if (isNew) await GitWorktrees.InitAsync(folder, ct);

        var can = hosts.Capabilities().ToDictionary(c => c.Host, StringComparer.Ordinal);
        var problems = (await Task.WhenAll(agents.DistinctBy(a => a.Host).Where(a => can.ContainsKey(a.Host)).Select(async agent =>
        {
            var host = agent.Host;
            try
            {
                // Claude keeps chats by folder, so its earlier chats already have their project there. A new one would only cost a turn.
                var native = can[host].CanCreateNativeProject && !(threads.Length > 0 && host == "claude" && can[host].CanBindFolder);
                var bound = await hosts.CreateAsync(project, host, native ? "native" : "folder", agent.Folder ?? folder, Step("host:" + host), ct);
                return bound.Status is "requested" or "failed" or "uncertain" || native && bound.Status == "folder-bound" ? can[host].Label + ": " + bound.Detail : null;
            }
            // The agents can work in the folder without a project of their own tool.
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return can[host].Label + ": " + e.Message; }
        }))).OfType<string>().ToList();

        var state = await team.SetUpAsync(project.ProjectId, new(agents, Step("team"), start.UseWorktrees, start.AllowEdits), ct);
        problems.AddRange(state.Agents.Where(a => a.Status is "failed" or "waiting-for-host").Select(a => a.DisplayName + ": " + a.Detail));
        if (state.Warning is { } warning) problems.Add(warning);
        if (state.DefaultThreadId is not { } thread) return new(project.ProjectId, null, problems);
        try { await team.SetWorkModeAsync(project.ProjectId, new(start.Approval, start.AllowEdits, Step("mode")), ct); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { problems.Add("Plans wait for your approval: " + e.Message); }
        string? Agent(string host) => state.Agents.FirstOrDefault(a => a.Host == host)?.AgentId;
        if (start.Roles is { } roles)
            try { context.SetRoles(project.ProjectId, new(roles.Mode, (roles.Roles ?? new Dictionary<string, string>()).Where(r => Agent(r.Key) is not null).ToDictionary(r => Agent(r.Key)!, r => r.Value))); }
            catch (ArgumentException e) { problems.Add("No roles were set: " + e.Message); }
        var members = plans.FindDefaultThread(project.ProjectId)!.Participants.Select(p => p.AgentId).ToArray();
        for (var i = threads.Length - 1; i >= 0; i--)
        {
            var paired = plans.CreateChat(project.ProjectId, threads[i].Title.Trim(), members, Step("thread:" + i)).HuddleId;
            foreach (var (host, id) in threads[i].Chats) if (Agent(host) is { } agent) context.SetThreadChat(project.ProjectId, paired, agent, id);
            thread = paired;
        }
        if (!string.IsNullOrWhiteSpace(start.Message)) plans.OwnerMessage(project.ProjectId, thread, start.Message.Trim(), Step("message"));
        return new(project.ProjectId, thread, problems);
    }

    internal static void Map(WebApplication app) => app.MapPost("/api/operator/start-project", async (StartProject body, ICollaborationService projects,
        HostProjectService hosts, NativeDestinationStore destinations, ProjectTeam team, PlanningHuddleStore plans, ProjectContextStore context, ExistingSessionCatalog sessions, Microsoft.Extensions.Hosting.IHostApplicationLifetime life) =>
    {
        // Not the request's own token: a closed page must not leave half a project.
        try { return Results.Ok(await RunAsync(body, projects, hosts, destinations, team, plans, context, sessions, life.ApplicationStopping)); }
        catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Results.BadRequest(new { error = "This folder is unavailable." }); }
    });
}
