using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Cli.Security;
using LlmHuddle.Infrastructure.Persistence;

namespace LlmHuddle.Cli.McpTools;

/// <summary>Agent negotiation only. Human consent and grant management are never MCP capabilities.</summary>
[McpServerToolType]
public sealed class CollaborationMcpTools(ICollaborationService collaboration, CollaborationActor actor)
{
    [McpServerTool(Name = "huddle_collab_create_project")]
    [Description("Create an implementation, research, or branch project attributed to a named requesting user. This records a request, not human authorization.")]
    public async Task<string> CreateProjectAsync(string agentId, string name, CollaborationProjectKind kind,
        string description, string requestedByUserId, string requestId, string? branch = null, CancellationToken ct = default)
    {
        var authenticatedAgent = actor.RequireAgent(agentId);
        return Serialize(await collaboration.CreateProjectAsync(new(name, kind, description, requestedByUserId, requestId, authenticatedAgent, branch), ct));
    }

    [McpServerTool(Name = "huddle_collab_projects")]
    [Description("List projects created by or involving this authenticated agent. Other projects are not disclosed.")]
    public async Task<string> ListProjectsAsync(string agentId, CancellationToken ct = default)
    {
        actor.RequireAgent(agentId);
        return Serialize(await collaboration.ListAccessibleProjectsAsync(agentId, ct));
    }

    [McpServerTool(Name = "huddle_collab_invite")]
    [Description("Invite a named agent to negotiate roles and work for a named user's project. Invitation does not authorize work. Both agents must explicitly accept the current terms and the human operator must grant consent before start.")]
    public async Task<string> InviteAsync(string projectId, string requestedByUserId, string inviterAgentId,
        string inviteeAgentId, string inviterRole, string inviteeRole, string work, string requestId,
        string? constraints = null, HostChatReference? hostChat = null, CancellationToken ct = default)
    {
        var authenticatedAgent = actor.RequireAgent(inviterAgentId);
        return Status(await collaboration.CreateInvitationAsync(new(projectId, requestedByUserId, authenticatedAgent,
            inviteeAgentId, new(inviterRole, inviteeRole, work, constraints), requestId, hostChat), ct));
    }

    [McpServerTool(Name = "huddle_collab_inbox")]
    [Description("Typed pending collaboration inbox for this authenticated agent. Discover invitations and counterproposals here; ordinary chat waiting remains independent. Pending means negotiation only, never work permission.")]
    public async Task<string> InboxAsync(string agentId, CancellationToken ct = default)
    {
        actor.RequireAgent(agentId);
        var invitations = await collaboration.ListInboxAsync(agentId, ct);
        return Serialize(new { invitations, reminder = ApprovalReminder });
    }

    [McpServerTool(Name = "huddle_collab_conversation")]
    [Description("Read this agent's invitation, exact terms revision, acceptance/consent state, event timeline and optional host chat references.")]
    public async Task<string> ConversationAsync(string invitationId, string agentId, CancellationToken ct = default)
    {
        actor.RequireAgent(agentId);
        var conversation = await collaboration.GetConversationAsync(invitationId, ct) ?? throw new McpException("Invitation not found.");
        if (!string.Equals(conversation.Invitation.InviterAgentId, agentId, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(conversation.Invitation.InviteeAgentId, agentId, StringComparison.OrdinalIgnoreCase))
            throw new McpException("This agent is not a party to this conversation.");
        return Serialize(new { conversation, reminder = ApprovalReminder });
    }

    [McpServerTool(Name = "huddle_collab_propose")]
    [Description("Counterpropose roles/work before start. Requires the latest revision; resets both acceptances. Once consent on older terms does not authorize revised terms.")]
    public async Task<string> ProposeAsync(string invitationId, string agentId, int expectedRevision, string inviterRole,
        string inviteeRole, string work, string requestId, string? constraints = null, string? message = null, CancellationToken ct = default)
    {
        actor.RequireAgent(agentId);
        return Status(await collaboration.ProposeTermsAsync(invitationId, agentId, expectedRevision,
            new(inviterRole, inviteeRole, work, constraints), requestId, message, ct));
    }

    [McpServerTool(Name = "huddle_collab_accept")]
    [Description("Explicitly agree to this exact terms revision as the authenticated agent. This is agent agreement, not human consent, and does not start work.")]
    public async Task<string> AcceptAsync(string invitationId, string agentId, int expectedRevision, string requestId, CancellationToken ct = default)
    {
        actor.RequireAgent(agentId);
        return Status(await collaboration.AcceptAsync(invitationId, agentId, expectedRevision, requestId, ct));
    }

    [McpServerTool(Name = "huddle_collab_decline")]
    [Description("Decline an open invitation as a participating authenticated agent. Declined invitations are terminal.")]
    public async Task<string> DeclineAsync(string invitationId, string agentId, int expectedRevision, string requestId, string? reason = null, CancellationToken ct = default)
    {
        actor.RequireAgent(agentId);
        return Status(await collaboration.DeclineAsync(invitationId, agentId, expectedRevision, requestId, reason, ct));
    }

    [McpServerTool(Name = "huddle_collab_start")]
    [Description("Start agreed collaboration only after both authenticated participants accept the current revision and valid human consent is present. Fails closed otherwise. No work is launched automatically.")]
    public async Task<string> StartAsync(string invitationId, string agentId, int expectedRevision, string requestId, CancellationToken ct = default)
    {
        actor.RequireAgent(agentId);
        return Status(await collaboration.StartAsync(invitationId, agentId, expectedRevision, requestId, ct));
    }

    [McpServerTool(Name = "huddle_collab_complete")]
    [Description("Mark a started collaboration complete. Completed invitations are terminal; additional work needs a new invitation.")]
    public async Task<string> CompleteAsync(string invitationId, string agentId, int expectedRevision, string requestId, CancellationToken ct = default)
    {
        actor.RequireAgent(agentId);
        return Status(await collaboration.CompleteAsync(invitationId, agentId, expectedRevision, requestId, ct));
    }

    [McpServerTool(Name = "huddle_collab_comment")]
    [Description("Discuss an invitation or attach an optional host chat reference as a participating authenticated agent. A comment never changes terms, acceptance, consent, or work permission.")]
    public async Task<string> CommentAsync(string invitationId, string agentId, string requestId, string message,
        HostChatReference? hostChat = null, CancellationToken ct = default)
    {
        actor.RequireAgent(agentId);
        return Status(await collaboration.AddCommentAsync(invitationId, agentId, requestId, message, hostChat, ct));
    }

    private const string ApprovalReminder = "Ask the named requesting user to review and approve the exact terms in the local operator dashboard URL shown by llm-huddle serve (or operator CLI). Never submit human consent through an agent tool. Invitations and negotiation do not authorize work.";
    private static string Status(CollaborationInvitation invitation) => Serialize(new { invitation,
        workAuthorized = invitation.State == CollaborationState.Started,
        reminder = invitation.ConsentGrantId is null ? ApprovalReminder : "Both agents must accept current terms before an explicit start. Revoked or terminal invitations never authorize further work." });
    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, RelayJson.IndentedOptions);
}
