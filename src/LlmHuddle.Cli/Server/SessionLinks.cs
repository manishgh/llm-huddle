using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace LlmHuddle.Cli.Server;

internal sealed record SessionChoice(string Host, string SessionId);
internal sealed record LinkSessions(SessionChoice[] Sessions, string RequestId, string? Prompt = null, bool ShareSummaries = true, bool AllowWorkspaceEdits = false);
internal sealed record LinkedSession(string Host, string SessionId, string Title, string AgentId, string Folder);
internal sealed record LinkedSessions(string DefaultThreadId, IReadOnlyList<LinkedSession> Sessions, bool PromptWaiting);

/// <summary>Brings chats the owner already has into one project. Each becomes an agent that continues from a copy, because the tools refuse
/// or hide a second writer in a chat that is open in another window. The original chat stays as it is.</summary>
internal sealed class SessionLinks(ExistingSessionCatalog catalog, ProjectTeam team, NativeDestinationService native, NativeDestinationStore destinations, PlanningHuddleStore plans)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal async Task<LinkedSessions> LinkAsync(string project, LinkSessions body, CancellationToken ct)
    {
        if (!Guid.TryParse(body.RequestId, out _)) throw new ArgumentException("Use a UUID request ID.");
        if (body.Prompt?.Length > 8000) throw new ArgumentException("Use a prompt of at most 8,000 characters.");
        var chosen = body.Sessions?.Distinct().ToArray() ?? [];
        if (chosen.Length is < 1 or > PlanningHuddleStore.MaxParticipants) throw new ArgumentException("Choose between one and eight chats.");
        await _gate.WaitAsync(ct); // Two requests must not give the same agent name to different chats.
        try
        {
            var known = catalog.List();
            var sessions = chosen.Select(c => known.FirstOrDefault(s => s.Host == c.Host && s.SessionId.Equals(c.SessionId, StringComparison.OrdinalIgnoreCase)) ??
                throw new ArgumentException("A selected chat was not found on this computer. Refresh the list.")).ToArray();
            if (sessions.FirstOrDefault(s => s.Problem is not null) is { } blocked) throw new InvalidOperationException($"\"{blocked.Title}\" cannot be linked. {blocked.Problem}");

            var saved = destinations.ListProjectDestinations(project);
            var general = plans.FindDefaultThread(project);
            var taken = saved.Select(d => d.AgentId).Concat(general?.Participants.Select(p => p.AgentId) ?? []).ToHashSet(StringComparer.Ordinal);
            var added = sessions.Count(s => !saved.Any(d => IsCopyOf(d, s)));
            if (taken.Count + added > PlanningHuddleStore.MaxParticipants) throw new InvalidOperationException("A project can hold at most eight agents.");
            if (destinations.GetProjectWorkingFolder(project) is null)
                destinations.SetProjectWorkingFolder(project, sessions.GroupBy(s => s.Folder, StringComparer.OrdinalIgnoreCase).MaxBy(g => g.Count())!.First().Folder);

            var linked = new List<LinkedSession>();
            foreach (var session in sessions)
            {
                // Linking the same chat again keeps its agent.
                var agent = saved.FirstOrDefault(d => IsCopyOf(d, session))?.AgentId;
                if (agent is null)
                {
                    agent = await team.JoinAsync(project, session.Host, taken, ct);
                    await native.SetProjectWorkDestinationAsync(project, agent, session.Host, "new", null, session.Folder,
                        ProjectTeam.StepId(body.RequestId, session.Host + session.SessionId), body.AllowWorkspaceEdits, ct, forkFrom: session.SessionId);
                    taken.Add(agent);
                }
                linked.Add(new(session.Host, session.SessionId, session.Title, agent, session.Folder));
            }

            var agents = linked.Select(l => l.AgentId).ToArray();
            general = plans.EnsureDefaultThread(project, agents);
            var everyone = general.Participants.Select(p => p.AgentId).Union(agents, StringComparer.Ordinal).ToArray();
            if (everyone.Length > general.Participants.Count) plans.SetChatParticipants(project, general.HuddleId, everyone, ProjectTeam.StepId(body.RequestId, "general"));

            var prompt = string.IsNullOrWhiteSpace(body.Prompt) ? null : body.Prompt.Trim();
            var promptId = ProjectTeam.StepId(body.RequestId, "prompt");
            // A summary is only useful to someone who does not know the chat yet.
            if (!body.ShareSummaries || everyone.Length == 1)
            {
                if (prompt is not null) plans.OwnerMessage(project, general.HuddleId, prompt, promptId);
                return new(general.HuddleId, linked, false);
            }
            var asked = plans.OwnerMessage(project, general.HuddleId,
                "Summarize your earlier chat for the other agents in at most 200 words: the goal, what is done, decisions, open questions and the files that matter. Leave out secrets." +
                (prompt is null ? "" : " My request to everyone follows after these summaries."), ProjectTeam.StepId(body.RequestId, "summaries"), agents);
            if (prompt is not null) destinations.SaveWaitingPrompt(new(project, general.HuddleId, prompt, asked.LastEventSequence, agents, promptId));
            return new(general.HuddleId, linked, prompt is not null);
        }
        finally { _gate.Release(); }
    }

    private static bool IsCopyOf(NativeDestination d, ExistingSession s) => d.Host == s.Host && s.SessionId.Equals(d.ForkFrom, StringComparison.OrdinalIgnoreCase);

    internal static void Map(WebApplication app, RouteGroupBuilder project)
    {
        app.MapGet("/api/operator/existing-sessions", (ExistingSessionCatalog catalog) => Results.Ok(new { items = catalog.List() }));
        project.MapPost("/sessions", async (string projectId, LinkSessions body, SessionLinks links, CancellationToken ct) => Results.Ok(await links.LinkAsync(projectId, body, ct)));
    }
}
