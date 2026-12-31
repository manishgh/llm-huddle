using System.Text.RegularExpressions;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

/// <param name="AgentIds">Null: every agent of the thread that can work.</param>
/// <param name="NeedsApproval">The plan waits for the owner, even when the project approves plans automatically.</param>
internal sealed record NewPlan(string Goal, string RequestId, string[]? AgentIds = null, bool NeedsApproval = false);
internal sealed record PlanApproval(int ExpectedRevision, bool AllowEdits, string RequestId);
/// <param name="Approval">"ask": every plan waits for the owner. "auto": work starts when the agents agree.</param>
/// <param name="NeedsGit">The folder that must become a Git repository before Codex can edit files in it.</param>
/// <param name="Since">Automatic approval covers plans made after this time.</param>
internal sealed record WorkMode(string Approval, bool AllowEdits, string? Folder, IReadOnlyList<string> AgentIds, DateTimeOffset? Since, string? NeedsGit);
internal sealed record WorkModeChange(string Approval, bool AllowEdits, string RequestId);

/// <summary>What a chat agent is told about plans, how its suggestion is read, and what the thread page gets to draw a plan.</summary>
internal static partial class ThreadPlans
{
    internal const string Marker = "HUDDLE_PLAN:";
    internal const string ApprovalMarker = "HUDDLE_APPROVAL:";
    internal const string NoteMarker = "HUDDLE_NOTE:";
    internal const string NoteRule = "If your answer settles something that every agent of this project must know later, such as a decision or a constraint, add a last line \"" + NoteMarker +
        " \" with it in one sentence. Huddle puts it in the project brief. Do this rarely, and never for something the brief already says. ";
    internal const string Rule = " If the owner asks for work that changes files or runs commands with an effect, do not do it here. Say in one or two sentences what you suggest, and end with one line \"" + Marker +
        " \" followed by the goal in one or two sentences. Huddle then lets the agents agree on a plan, and the work starts after approval. Use this line only for work the owner asked for, never for a question. " +
        "If the owner must first approve a design or a decision of yours, describe it in your answer and begin that line with \"" + ApprovalMarker + "\" instead. The work then waits for the owner. Do this only for choices that are the owner's to make, not for ordinary steps. ";

    [GeneratedRegex(@"^[\s>*_`-]*HUDDLE_(?<kind>PLAN|APPROVAL):[*_`]*[ \t]*(?<goal>[^\r\n]*?)[*_`\s]*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex MarkerLine();

    [GeneratedRegex(@"^[\s>*_`-]*HUDDLE_NOTE:[*_`]*[ \t]*(?<note>[^\r\n]*?)[*_`\s]*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex NoteLine();

    /// <summary>Takes the lines for the project brief out of an answer.</summary>
    internal static (string? Answer, IReadOnlyList<string> Notes) TakeNotes(string? reply)
    {
        if (reply is null || NoteLine().Matches(reply) is not { Count: > 0 } found) return (reply, []);
        var notes = found.Select(m => m.Groups["note"].Value.Trim()).Where(n => n.Length is > 0 and <= 500).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
        var answer = NoteLine().Replace(reply, "").Trim();
        return (answer.Length > 0 ? answer : notes.Length > 0 ? "Noted: " + string.Join(" ", notes) : reply, notes);
    }

    /// <summary>The agent says that the owner must approve this before work starts.</summary>
    internal static bool AsksApproval(string? reply) => reply is not null && MarkerLine().Matches(reply).Any(m => m.Groups["kind"].Value == "APPROVAL");

    /// <summary>Takes the line that suggests a plan out of an answer.</summary>
    internal static (string? Answer, string? Goal) TakeGoal(string? reply)
    {
        if (reply is null || MarkerLine().Matches(reply) is not { Count: > 0 } found) return (reply, null);
        var goal = found[^1].Groups["goal"].Value.Trim();
        var answer = MarkerLine().Replace(reply, "").Trim();
        return (answer.Length > 0 ? answer : goal.Length > 0 ? "I suggest a plan: " + goal : reply, goal.Length is > 0 and <= 4000 ? goal : null);
    }

    /// <summary>The folder in which Codex could not edit: it starts with edit permission only inside a Git repository.</summary>
    internal static string? NeedsGit(IEnumerable<NativeDestination> work) =>
        work.FirstOrDefault(d => d.Host == "codex" && d.Place is null && Directory.Exists(d.WorkspacePath) && GitWorktrees.RepositoryRoot(d.WorkspacePath) is null)?.WorkspacePath;

    /// <summary>The newest plans of a chat thread with everything their cards show.</summary>
    internal static async Task<IReadOnlyList<object>> DescribeAsync(PlanningHuddleStore plans, NativeDestinationService native, PlanningHuddle thread, Func<string, bool> connected, CancellationToken ct)
    {
        if (!thread.IsChat) return [];
        var result = new List<object>();
        foreach (var plan in plans.PlansOf(thread.ProjectId, thread.HuddleId).TakeLast(20))
        {
            var work = await native.ListAsync(thread.ProjectId, plan.Huddle.HuddleId, ct);
            result.Add(new
            {
                plan.Huddle,
                events = plan.Events.Where(e => e.Kind != "huddle.created" && !string.IsNullOrEmpty(e.Message) || e.Kind == "work.approved").TakeLast(40),
                work = work.Select(d => new { d.AgentId, d.Status, d.Detail, d.WorkspacePath, d.AllowWorkspaceEdits, d.Place, started = d.DispatchedRevision == plan.Huddle.Revision, everStarted = d.DispatchedRevision is not null }),
                needsGit = plan.Huddle.WorkAuthorized ? null : NeedsGit(work),
                notConnected = plan.Huddle.Participants.Select(p => p.AgentId).Where(id => !connected(id))
            });
        }
        return result;
    }
}

internal sealed partial class ProjectTeam
{
    /// <summary>Starts a plan in a chat thread. <paramref name="suggestedBy"/> is the agent that suggested it after a request of the owner.</summary>
    internal async Task<PlanningHuddle> StartPlanAsync(string project, string thread, NewPlan plan, string? suggestedBy, CancellationToken ct)
    {
        if (plans.Get(project, thread)?.Huddle is not { IsChat: true } chat) throw new KeyNotFoundException();
        var members = plan.AgentIds is { Length: > 0 } chosen ? chosen : chat.Participants.Select(p => p.AgentId).Where(id => CanWork(project, id)).ToArray();
        if (members.Any(id => chat.Participants.All(p => p.AgentId != id))) throw new ArgumentException("Choose agents of this thread.");
        if (members.Length == 0) throw new InvalidOperationException("No agent of this thread can work now. Its command-line tool is not installed.");
        await PrepareAsync(project, members, plan.RequestId, ct);
        if (plans.GetApprovalPolicy(project) is { Enabled: true, WholeProject: true }) plans.ExtendApprovalPolicy(project, Environment.UserName, Scopes(project, members));
        return plans.Create(project, plan.Goal, members, plan.RequestId, workspaceMode: destinations.GetProjectWorkspaceMode(project), initiatingAgentId: suggestedBy, requireManualApproval: plan.NeedsApproval, parentId: thread,
            leaderAgentId: context?.Manager(project) is { } manager && members.Contains(manager) ? manager : null);
    }

    /// <summary>An agent answered that a request of the owner needs a plan. When several agents say so, the first one counts.</summary>
    internal async Task StartAskedPlanAsync(PlanningHuddle chat, string agent, string goal, bool needsApproval, PlanningHuddleEvent request, CancellationToken ct)
    {
        if (AlreadyAsked()) return;
        var members = chat.Participants.Select(p => p.AgentId).Where(id => CanWork(chat.ProjectId, id)).ToArray();
        try { await StartPlanAsync(chat.ProjectId, chat.HuddleId, new(goal, StepId(request.EventId, "asked-plan"), members, needsApproval), members.Contains(agent) ? agent : null, ct); }
        // Another agent was faster, or a plan is still open. The owner sees the answer and can press "Make a plan".
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KeyNotFoundException) { AlreadyAsked(); }

        // One agent that wants the owner's approval is enough, also when another agent's plan came first.
        bool AlreadyAsked()
        {
            if (plans.PlansOf(chat.ProjectId, chat.HuddleId).LastOrDefault(p => p.Huddle.CreatedAtUtc > request.CreatedAtUtc) is not { } known) return false;
            if (needsApproval) plans.HoldForOwner(chat.ProjectId, known.Huddle.HuddleId, StepId(request.EventId, "hold:" + agent));
            return true;
        }
    }

    internal PlanningHuddle ApprovePlan(string project, string plan, PlanApproval approval)
    {
        if (!Guid.TryParse(approval.RequestId, out _)) throw new ArgumentException("Use a UUID request ID.");
        native.SetPlanEdits(project, plan, approval.ExpectedRevision, approval.AllowEdits, agent => StepId(approval.RequestId, agent));
        return native.ApproveWithDefaults(project, plan, approval.ExpectedRevision, approval.RequestId);
    }

    internal WorkMode ReadWorkMode(string project)
    {
        var work = destinations.ListProjectDestinations(project);
        var policy = plans.GetApprovalPolicy(project) is { Enabled: true } enabled ? enabled : null;
        return new(policy is null ? "ask" : "auto", work.Any(d => d.AllowWorkspaceEdits), destinations.GetProjectWorkingFolder(project), work.Select(d => d.AgentId).ToArray(), policy?.EffectiveFromUtc, ThreadPlans.NeedsGit(work));
    }

    /// <summary>The switch at the top of a project. It applies to plans made from now on.</summary>
    internal async Task<WorkMode> SetWorkModeAsync(string project, WorkModeChange change, CancellationToken ct)
    {
        if (!Guid.TryParse(change.RequestId, out _)) throw new ArgumentException("Use a UUID request ID.");
        if (change.Approval is not ("ask" or "auto")) throw new ArgumentException("Choose ask or auto.");
        var policy = plans.GetApprovalPolicy(project);
        // Withdraw the permission first. It must work even when an agent's tool cannot be reached.
        if (change.Approval == "ask" && policy is { Enabled: true }) plans.SetApprovalPolicy(project, Environment.UserName, policy.Version, false, null, change.RequestId);
        var members = destinations.ListProjectDestinations(project).Select(d => d.AgentId)
            .Union((plans.FindDefaultThread(project)?.Participants ?? []).Select(p => p.AgentId).Where(id => CanWork(project, id)), StringComparer.Ordinal).Take(PlanningHuddleStore.MaxParticipants).ToArray();
        if (members.Length == 0)
            return change.Approval == "ask" && !change.AllowEdits ? ReadWorkMode(project) : throw new InvalidOperationException("Add an agent to the project first.");
        await PrepareAsync(project, members, change.RequestId, ct);
        foreach (var d in destinations.CurrentProjectDefaults(project, members).Where(d => d.AllowWorkspaceEdits != change.AllowEdits && (!change.AllowEdits || CanEdit(d.Host))))
            await native.SetProjectWorkDestinationAsync(project, d.AgentId, d.Host, d.Mode, d.NativeId, d.WorkspacePath, StepId(change.RequestId, "edits:" + d.AgentId), change.AllowEdits, ct, forkFrom: d.ForkFrom);
        if (change.Approval == "auto")
        {
            var scopes = Scopes(project, members);
            policy = plans.GetApprovalPolicy(project);
            if (policy is not { Enabled: true, WholeProject: true } || !policy.Participants.OrderBy(p => p.AgentId, StringComparer.Ordinal).SequenceEqual(scopes.OrderBy(p => p.AgentId, StringComparer.Ordinal)))
                plans.SetApprovalPolicy(project, Environment.UserName, policy?.Version ?? 0, true, scopes, change.RequestId, wholeProject: true);
        }
        return ReadWorkMode(project);
    }

    private bool CanEdit(string host) => native.Hosts().Any(h => h.Host == host && h.CanRequestWorkspaceEdits);
    private bool CanWork(string project, string agent) => !agent.StartsWith("api-", StringComparison.Ordinal) && native.CanWork(project, agent);

    private ProjectApprovalParticipantScope[] Scopes(string project, IReadOnlyList<string> agents) => destinations.CurrentProjectDefaults(project, agents)
        .Select(d => new ProjectApprovalParticipantScope(d.AgentId, d.Host, Path.TrimEndingDirectorySeparator(Path.GetFullPath(d.WorkspacePath)), d.Mode, d.NativeId, d.AllowWorkspaceEdits)).ToArray();

    /// <summary>Gives each agent what a plan needs: a way to be asked for its part, and a place to work. What the owner chose before is kept.</summary>
    private async Task PrepareAsync(string project, IReadOnlyList<string> agents, string requestId, CancellationToken ct)
    {
        if (!Guid.TryParse(requestId, out _)) throw new ArgumentException("Use a UUID request ID.");
        var known = (await registry.ListAgentsAsync(ct)).ToDictionary(a => a.AgentId, StringComparer.Ordinal);
        var allowEdits = destinations.ListProjectDestinations(project).Any(d => d.AllowWorkspaceEdits);
        foreach (var id in agents)
        {
            if (computers?.Place(project, id)?.Problem is { } problem) throw new InvalidOperationException(problem);
            var tool = HostOf(id, known.GetValueOrDefault(id)?.Family) ?? throw new InvalidOperationException("Add " + id + " to the workspace again.");
            if (tool == "antigravity" && computers?.IsRemote(id) == true) tool = "gemini";
            Connect(project, id, tool);
            var host = CommandOf(tool)!;
            if (destinations.CurrentProjectDefaults(project, [id]).Count > 0) continue;
            var folder = context?.Store.Folders(project).GetValueOrDefault(id) ?? destinations.GetProjectWorkingFolder(project) ?? destinations.SetProjectWorkingFolder(project, Root)!;
            await native.SetProjectWorkDestinationAsync(project, id, host, "new", null, folder, StepId(requestId, "work:" + id), allowEdits && CanEdit(host), ct);
        }
    }
}

internal sealed partial class NativeDestinationService
{
    /// <summary>Whether this agent's tool can be started, here or on the agent's computer.</summary>
    internal bool CanWork(string project, string agent)
    {
        if (remote?.Place(project, agent) is { } place) return place.Problem is null;
        var saved = destinations.CurrentProjectDefaults(project, [agent]).FirstOrDefault()?.Host;
        var family = bus.ListAgentsAsync(CancellationToken.None).GetAwaiter().GetResult().FirstOrDefault(a => a.AgentId == agent)?.Family;
        return adapters.Any(a => a.Family == family && a.Info.Available && (saved is not null ? a.Info.Host == saved : a is not AntigravityDestinationHost));
    }

    /// <summary>Applies the owner's choice on the plan card before the approval. It never changes a plan whose work already began.</summary>
    internal void SetPlanEdits(string project, string huddle, int expectedRevision, bool allow, Func<string, string> requestId)
    {
        var plan = plans.Get(project, huddle)?.Huddle ?? throw new KeyNotFoundException();
        if (plan.Revision != expectedRevision || !plan.AllAccepted || plan.State is not (PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested)) return;
        foreach (var d in List(project, huddle))
        {
            if (d.AllowWorkspaceEdits == allow || d.DispatchedRevision is not null || allow && !adapters.Any(a => a.Info.Host == d.Host && a.Info.CanRequestWorkspaceEdits)) continue;
            var chosen = d with { AllowWorkspaceEdits = allow, Status = "pending", Detail = "Waiting for owner approval of an accepted current revision.", Place = null };
            destinations.Save(project, huddle, chosen, requestId(d.AgentId), false, () => plans.InvalidateAutomaticApprovalForRoute(project, huddle, chosen));
        }
    }
}
