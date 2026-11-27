using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using LlmHuddle.Cli.Security;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.Persistence;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Interfaces;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace LlmHuddle.Cli.McpTools;

[McpServerToolType]
public sealed class PlanningHuddleTools(PlanningHuddleStore planning, CollaborationActor actor, PlanningListenerPresence listeners,
    ICollaborationService? projects=null, IRelayStore? bus=null, ChatConnectionStore? chats=null)
{
    private const string Reminder = "Discuss the shared goal and propose your own role. Agent acceptance is not human approval. Only the owner can approve the current combined plan; these tools never execute work. Exact-chat transcripts remain separate.";

    [McpServerTool(Name = "huddle_plan_inbox")]
    [Description("Discover planning huddles addressed to your authenticated agent identity. Returns only groups in which you are a selected participant; invitations do not authorize work.")]
    public string Inbox() => Use(agent => new { items = planning.Inbox(agent), reminder = Reminder });

    [McpServerTool(Name = "huddle_plan_read")]
    [Description("Read the shared planning and progress history of a group in which your authenticated agent is selected. Does not read native chat transcripts.")]
    public string Read(string huddleId) => Use(agent => new { conversation = planning.Read(agent, huddleId), reminder = Reminder });

    [McpServerTool(Name="huddle_plan_invite")]
    [Description("Invite one registered native peer into a fresh planning huddle in a project you already participate in. Uses the shared planning inbox; no roles, acceptance, API calls or work permission are granted. Both participants must propose their own roles and accept; only the owner approves work.")]
    public async Task<string> InviteAsync(string projectId,string peerAgentId,string goal,string requestId,CancellationToken ct=default)
    {
        var agent=Principal();
        if(projects is null || bus is null || chats is null) throw new McpException("Planning invitation discovery is unavailable.");
        if(IsManagedIdentity(peerAgentId) || peerAgentId==agent)
            throw new McpException("Choose a different registered native peer.");
        var accessible=await projects.ListAccessibleProjectsAsync(agent,ct);
        var selected=(await projects.ListProjectsAsync(ct:ct)).Any(p=>p.ProjectId==projectId) &&
            planning.List(projectId).Any(h=>h.Participants.Any(p=>p.AgentId==agent));
        if(!accessible.Any(p=>p.ProjectId==projectId) && !selected)
            throw actor.Denied("planning_project_scope","This project is not available to this authenticated agent.");
        var registrations=await bus.ListAgentsAsync(ct);
        if(!registrations.Any(p=>p.AgentId==peerAgentId) && !chats.ListChats().Any(c=>c.AgentId==peerAgentId))
            throw new McpException("Choose a registered native peer.");
        return Use(identity=>Status(planning.Create(projectId,goal,[identity,peerAgentId],requestId,initiatingAgentId:identity)));
    }

    [McpServerTool(Name="huddle_plan_suggest")]
    [Description("Suggest a role and contribution to another selected participant in the exact current planning revision. Records an attributed suggestion and wakes the planning inbox. Does not set that peer's role or accept for them; they must propose and accept themselves.")]
    public string Suggest(string huddleId,int expectedRevision,string peerAgentId,string role,string contribution,string requestId) =>
        Use(agent=> {
            if(IsManagedIdentity(peerAgentId)) throw new ArgumentException("Choose a native peer.");
            return Status(planning.SuggestRole(agent,huddleId,expectedRevision,peerAgentId,role,contribution,requestId));
        });

    [McpServerTool(Name = "huddle_plan_discuss")]
    [Description("Post to your group's transcript. Supply expectedRevision for an exact planning-only comment, or approvedRevision for progress bound to that exact currently approved revision. Do not combine them. Omit both for legacy general discussion. Reuse requestId only to retry an identical submission.")]
    public string Discuss(string huddleId, string message, string requestId, int? expectedRevision = null,int? approvedRevision=null) =>
        Use(agent => {
            if(expectedRevision is not null&&approvedRevision is not null)throw new ArgumentException("Choose one revision guard.");
            return Status(approvedRevision is int approved?planning.DiscussApproved(agent,huddleId,approved,message,requestId):expectedRevision is int revision
            ? planning.DiscussPlanning(agent, huddleId, revision, message, requestId)
            : planning.Discuss(agent, huddleId, message, requestId));
        });

    [McpServerTool(Name = "huddle_plan_role")]
    [Description("Propose your own role and contribution against the latest combined plan revision. This creates a new revision and accepts it for you; all other participants must accept the new revision. It grants no owner approval.")]
    public string Role(string huddleId, int expectedRevision, string role, string contribution, string requestId) =>
        Use(agent => Status(planning.ProposeRole(agent, huddleId, expectedRevision, role, contribution, requestId)));

    [McpServerTool(Name = "huddle_plan_accept")]
    [Description("Explicitly accept the exact combined plan revision as your authenticated participant. Every role must be proposed first. Agent acceptance never substitutes for owner approval and starts no work.")]
    public string Accept(string huddleId, int expectedRevision, string requestId) =>
        Use(agent => Status(planning.Accept(agent, huddleId, expectedRevision, requestId)));

    [McpServerTool(Name = "huddle_plan_wait")]
    [Description("Listen for planning invitations or changes addressed to your authenticated agent. First call without afterCursor to get a snapshot, then pass nextCursor as afterCursor. Waits at most 30 seconds, supports cancellation, and returns changed items only. No work is launched.")]
    public async Task<string> WaitAsync(string? afterCursor = null, int timeoutSeconds = 15, CancellationToken ct = default,
        string? projectId=null,string? huddleId=null,string? listenerMode=null)
    {
        var agent = Principal();
        if(huddleId is not null && projectId is null)throw new McpException("A huddle listener requires its project binding.");
        if(projectId?.Length>256||huddleId?.Length>256||listenerMode is not (null or "antigravity" or "text"))throw new McpException("Invalid listener binding.");
        PlanningInboxSnapshot Read()=>PlanningInboxPolling.Read(planning,agent,projectId,huddleId);
        if (!string.IsNullOrEmpty(afterCursor) && (afterCursor.Length != 64 || afterCursor.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))))
            throw new McpException("Use the nextCursor from a previous planning inbox wait.");
        var snapshot = Read();
        var changed = string.IsNullOrEmpty(afterCursor) || snapshot.Cursor != afterCursor;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 0, 30));
        if (!changed && timeout > TimeSpan.Zero)
        {
            using var presence = listeners.Listen(agent,projectId,huddleId,listenerMode);
            var timer = Stopwatch.StartNew();
            while (!changed && timer.Elapsed < timeout)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp((timeout - timer.Elapsed).TotalMilliseconds, 0, 250)), ct);
                snapshot = Read();
                changed = snapshot.Cursor != afterCursor;
            }
        }
        ct.ThrowIfCancellationRequested();
        return Serialize(new { nextCursor = snapshot.Cursor, changed,
            items = changed ? snapshot.Items : Array.Empty<PlanningHuddle>(), reminder = Reminder });
    }

    [McpServerTool(Name="huddle_plan_delivery")]
    [Description("Record a native planning delivery attempt and its observed result for your authenticated participant. Start with status=attempted and an exact planning revision; keep the returned lease to complete the same request as accepted, failed or uncertain. Accepted means the host accepted a wake or a text generation returned, never proof of a participant reply or owner approval.")]
    public string Delivery(string huddleId,int expectedRevision,string requestId,string mode,string status,string? lease=null)=>
        Use(agent=>status=="attempted" ? (object)planning.ClaimWake(agent,huddleId,expectedRevision,requestId,mode):
            planning.CompleteWake(agent,huddleId,expectedRevision,requestId,mode,lease??"",status));

    private string Principal()
    {
        var agent = actor.CurrentAgent() ?? throw actor.Denied("planning_identity", "A verified agent credential is required for planning huddles.");
        if (IsManagedIdentity(agent)) throw actor.Denied("planning_managed_identity", "API-managed planning participants cannot act through native agent credentials.");
        return agent;
    }
    internal static bool IsManagedIdentity(string agentId) => agentId.StartsWith("api-", StringComparison.OrdinalIgnoreCase);
    private string Use<T>(Func<string, T> action)
    {
        var agent = Principal();
        try { return Serialize(action(agent)); }
        catch (UnauthorizedAccessException) { throw actor.Denied("planning_scope", "This planning huddle is not available to this authenticated agent."); }
        catch (KeyNotFoundException) { throw new McpException("This planning huddle is unavailable."); }
        catch (ArgumentException) { throw new McpException("Check the planning huddle, revision, contribution and request ID."); }
        catch (InvalidOperationException) { throw new McpException("This action is unavailable. Read the current plan revision; only the owner can authorize work."); }
    }
    private static object Status(PlanningHuddle huddle) => new { huddle, workAuthorized = huddle.WorkAuthorized, reminder = Reminder };
    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, RelayJson.Options);
}

/// <summary>Process-local availability hint, true only while an authenticated participant wait is blocked.</summary>
public sealed class PlanningListenerPresence
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Agent,string? Project,string? Huddle,string? Mode), int> _waiters = new();
    public bool IsListening(string agentId) {lock(_gate)return _waiters.Keys.Any(k=>k.Agent.Equals(agentId,StringComparison.OrdinalIgnoreCase));}
    public bool IsListening(string agentId,string projectId,string? huddleId=null)
    {lock(_gate)return _waiters.Keys.Any(k=>k.Agent.Equals(agentId,StringComparison.OrdinalIgnoreCase)&&k.Project==projectId&&(k.Huddle is null||k.Huddle==huddleId));}
    public string? Mode(string agentId,string projectId,string huddleId)
    {lock(_gate)return _waiters.Keys.FirstOrDefault(k=>k.Agent.Equals(agentId,StringComparison.OrdinalIgnoreCase)&&k.Project==projectId&&(k.Huddle is null||k.Huddle==huddleId)).Mode;}
    internal IDisposable Listen(string agentId,string? projectId=null,string? huddleId=null,string? mode=null)
    {
        var key=(agentId.ToLowerInvariant(),projectId,huddleId,mode);
        lock (_gate) _waiters[key] = _waiters.GetValueOrDefault(key) + 1;
        return new Lease(this, key);
    }
    private sealed class Lease(PlanningListenerPresence owner, (string Agent,string? Project,string? Huddle,string? Mode) key) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (owner._gate)
            {
                var count = owner._waiters[key] - 1;
                if (count == 0) owner._waiters.Remove(key); else owner._waiters[key] = count;
            }
        }
    }
}

internal sealed record PlanningInboxSnapshot(IReadOnlyList<PlanningHuddle> Items, string Cursor);
internal static class PlanningInboxPolling
{
    internal static PlanningInboxSnapshot Read(PlanningHuddleStore planning, string agent,string? projectId=null,string? huddleId=null)
    {
        var items = planning.Inbox(agent).Where(h=>(projectId is null||h.ProjectId==projectId)&&(huddleId is null||h.HuddleId==huddleId)).ToArray();
        return new(items, Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(items, RelayJson.Options))));
    }

    internal static async Task<(T Messages, PlanningInboxSnapshot Snapshot, bool PlanningWake)> WaitWithMessages<T>(PlanningHuddleStore planning,
        PlanningListenerPresence listeners, string agent, Func<CancellationToken, Task<T>> waitMessages,
        Func<CancellationToken, Task<T>> readMessages, CancellationToken ct)
    {
        var initial = Read(planning, agent);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var messages = waitMessages(linked.Token);
        if (messages.IsCompleted) return (await messages, Read(planning, agent), false);
        using var presence = listeners.Listen(agent);
        try
        {
            while (true)
            {
                var completed = await Task.WhenAny(messages, Task.Delay(250, ct));
                ct.ThrowIfCancellationRequested();
                if (completed == messages)
                {
                    var atMessageCompletion = Read(planning, agent);
                    return (await messages, atMessageCompletion, atMessageCompletion.Cursor != initial.Cursor);
                }
                var current = Read(planning, agent);
                if (current.Cursor == initial.Cursor) continue;
                linked.Cancel();
                try { await messages; }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                return (await readMessages(ct), current, true);
            }
        }
        finally
        {
            linked.Cancel();
            if (!messages.IsCompleted)
            {
                try { await messages; }
                catch (OperationCanceledException) { }
            }
        }
    }
}
