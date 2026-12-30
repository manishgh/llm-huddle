using LlmHuddle.Core.Collaboration;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Cli.Server;

/// <param name="Message">The owner's request. Null sets the project up without starting work.</param>
/// <param name="Approval">"auto": work starts when the agents agree on a plan. "ask": every plan waits for the owner.</param>
internal sealed record StartProject(string Name, string? WorkspacePath, bool CreateFolder, TeamAgent[] Agents, string RequestId, string? Message = null,
    string Approval = "auto", bool AllowEdits = true, bool UseWorktrees = false, string? Description = null);
internal sealed record StartedProject(string ProjectId, string? ThreadId, IReadOnlyList<string> Problems);

/// <summary>Everything that "Create project" does, in one request. It runs to its end when the owner leaves the page, so no choice has to be made twice.
/// Every step has a fixed ID, so repeating the request repeats nothing that is done.</summary>
internal static class ProjectStart
{
    internal static async Task<StartedProject> RunAsync(StartProject start, ICollaborationService projects, HostProjectService hosts, NativeDestinationStore destinations,
        ProjectTeam team, PlanningHuddleStore plans, CancellationToken ct)
    {
        if (!Guid.TryParse(start.RequestId, out _)) throw new ArgumentException("Use a UUID request ID.");
        if (string.IsNullOrWhiteSpace(start.Name)) throw new ArgumentException("Enter a project name.");
        if (start.Approval is not ("ask" or "auto")) throw new ArgumentException("Choose ask or auto.");
        if (start.Agents is not { Length: >= 1 and <= PlanningHuddleStore.MaxParticipants }) throw new ArgumentException("Choose between one and eight agents.");
        if (start.Message?.Length > 8000) throw new ArgumentException("Shorten the request to 8000 characters.");
        string Step(string name) => ProjectTeam.StepId(start.RequestId, "start:" + name);
        // The folder is checked before anything is created.
        var isNew = !Directory.Exists(start.WorkspacePath);
        var path = NativeDestinationStore.NormalizeProjectWorkingFolder(start.WorkspacePath, start.CreateFolder) ?? throw new ArgumentException("Choose a project folder.");

        var project = await projects.CreateProjectAsync(new(start.Name.Trim(), CollaborationProjectKind.Implementation,
            string.IsNullOrWhiteSpace(start.Description) ? "Project created by the local owner." : start.Description.Trim(), Environment.UserName, start.RequestId, "llm-huddle"), ct);
        var folder = destinations.SetProjectWorkingFolder(project.ProjectId, path)!;
        if (isNew) await GitWorktrees.InitAsync(folder, ct);

        var can = hosts.Capabilities().ToDictionary(c => c.Host, StringComparer.Ordinal);
        var problems = (await Task.WhenAll(start.Agents.Select(a => a.Host).Distinct(StringComparer.Ordinal).Where(can.ContainsKey).Select(async host =>
        {
            try
            {
                var bound = await hosts.CreateAsync(project, host, can[host].CanCreateNativeProject ? "native" : "folder", folder, Step("host:" + host), ct);
                return bound.Status is "requested" or "failed" or "uncertain" || can[host].CanCreateNativeProject && bound.Status == "folder-bound" ? can[host].Label + ": " + bound.Detail : null;
            }
            // The agents can work in the folder without a project of their own tool.
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return can[host].Label + ": " + e.Message; }
        }))).OfType<string>().ToList();

        var state = await team.SetUpAsync(project.ProjectId, new(start.Agents, Step("team"), start.UseWorktrees, start.AllowEdits), ct);
        problems.AddRange(state.Agents.Where(a => a.Status is "failed" or "waiting-for-host").Select(a => a.DisplayName + ": " + a.Detail));
        if (state.Warning is { } warning) problems.Add(warning);
        if (state.DefaultThreadId is not { } thread) return new(project.ProjectId, null, problems);
        try { await team.SetWorkModeAsync(project.ProjectId, new(start.Approval, start.AllowEdits, Step("mode")), ct); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { problems.Add("Plans wait for your approval: " + e.Message); }
        if (!string.IsNullOrWhiteSpace(start.Message)) plans.OwnerMessage(project.ProjectId, thread, start.Message.Trim(), Step("message"));
        return new(project.ProjectId, thread, problems);
    }

    internal static void Map(WebApplication app) => app.MapPost("/api/operator/start-project", async (StartProject body, ICollaborationService projects,
        HostProjectService hosts, NativeDestinationStore destinations, ProjectTeam team, PlanningHuddleStore plans, Microsoft.Extensions.Hosting.IHostApplicationLifetime life) =>
    {
        // Not the request's own token: a closed page must not leave half a project.
        try { return Results.Ok(await RunAsync(body, projects, hosts, destinations, team, plans, life.ApplicationStopping)); }
        catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Results.BadRequest(new { error = "This folder is unavailable." }); }
    });
}
