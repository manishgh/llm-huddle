namespace LlmHuddle.Core.Collaboration;

public enum CollaborationProjectKind { Implementation, Research, Branch }
public enum CollaborationState { Pending, Ready, Started, Completed, Declined, Denied, Revoked }
public enum ConsentScope { Once, Project, PairAlways }
public enum HumanDecision { Approve, Deny, Revoke }
public enum CollaborationActorKind { Agent, Human, System }

public sealed record CollaborationProject(string ProjectId, string Name, CollaborationProjectKind Kind,
    string Description, string? Branch, string RequestedByUserId, string CreatorAgentId, DateTimeOffset CreatedAtUtc);
public sealed record CollaborationTerms(string InviterRole, string InviteeRole, string Work, string? Constraints = null);
public sealed record HostChatReference(string Host, string ChatId, string? Url = null);
public sealed record CollaborationInvitation(string InvitationId, string ProjectId, string RequestedByUserId,
    string InviterAgentId, string InviteeAgentId, CollaborationTerms Terms, int Revision,
    bool InviterAccepted, bool InviteeAccepted, CollaborationState State, string? ConsentGrantId,
    ConsentScope? ConsentScope, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc);
public sealed record CollaborationEvent(long Sequence, string EventId, string ProjectId, string InvitationId,
    string Kind, CollaborationActorKind ActorKind, string ActorId, int Revision, string? Message,
    string? DataJson, HostChatReference? HostChat, DateTimeOffset CreatedAtUtc);
public sealed record CollaborationConversation(CollaborationProject Project, CollaborationInvitation Invitation,
    IReadOnlyList<CollaborationEvent> Events);
public sealed record CreateProjectRequest(string Name, CollaborationProjectKind Kind, string Description,
    string RequestedByUserId, string RequestId, string CreatorAgentId, string? Branch = null);
public sealed record CreateInvitationRequest(string ProjectId, string RequestedByUserId, string InviterAgentId,
    string InviteeAgentId, CollaborationTerms Terms, string RequestId, HostChatReference? HostChat = null);

/// <summary>Local durable invitation workflow. Hosts establish which agent speaks before calling agent operations.
/// Human authorization is deliberately absent from this interface.</summary>
public interface ICollaborationService
{
    Task<CollaborationProject> CreateProjectAsync(CreateProjectRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<CollaborationProject>> ListProjectsAsync(string? requestedByUserId = null, CancellationToken ct = default);
    Task<IReadOnlyList<CollaborationProject>> ListAccessibleProjectsAsync(string agentId, CancellationToken ct = default);
    Task<IReadOnlyList<CollaborationConversation>> ListConversationsAsync(string projectId, CancellationToken ct = default);
    Task<CollaborationInvitation> CreateInvitationAsync(CreateInvitationRequest request, CancellationToken ct = default);
    Task<CollaborationConversation?> GetConversationAsync(string invitationId, CancellationToken ct = default);
    Task<IReadOnlyList<CollaborationInvitation>> ListInboxAsync(string agentId, CancellationToken ct = default);
    Task<CollaborationInvitation> ProposeTermsAsync(string invitationId, string agentId, int expectedRevision,
        CollaborationTerms terms, string requestId, string? message = null, CancellationToken ct = default);
    Task<CollaborationInvitation> AcceptAsync(string invitationId, string agentId, int expectedRevision,
        string requestId, CancellationToken ct = default);
    Task<CollaborationInvitation> DeclineAsync(string invitationId, string agentId, int expectedRevision,
        string requestId, string? reason = null, CancellationToken ct = default);
    Task<CollaborationInvitation> StartAsync(string invitationId, string agentId, int expectedRevision,
        string requestId, CancellationToken ct = default);
    Task<CollaborationInvitation> CompleteAsync(string invitationId, string agentId, int expectedRevision,
        string requestId, CancellationToken ct = default);
    Task<CollaborationInvitation> AddCommentAsync(string invitationId, string agentId, string requestId,
        string message, HostChatReference? hostChat = null, CancellationToken ct = default);
}

/// <summary>Operator-only capability. Never register as an MCP tool or expose as an agent-accessible HTTP route.
/// The host must derive authenticatedUserId from its authenticated human operator, not model input.</summary>
public interface ICollaborationOperator
{
    Task<CollaborationInvitation> DecideAsync(string invitationId, int expectedRevision, HumanDecision decision, ConsentScope scope,
        string authenticatedUserId, string requestId, string? reason = null, CancellationToken ct = default);
}
