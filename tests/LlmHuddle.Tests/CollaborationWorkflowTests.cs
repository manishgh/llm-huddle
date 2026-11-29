using LlmHuddle.Core.Collaboration;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Tests;

public sealed class CollaborationWorkflowTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "llm-huddle-collab-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_directory, "collaboration.db");
    private SqliteCollaborationService Service() => new(Database);
    private static string Request() => Guid.NewGuid().ToString("N");
    private static readonly CollaborationTerms Terms = new("research lead", "adversarial reviewer", "Research alternatives and review the proposed design", "Read-only analysis until agreed.");
    private static Task<CollaborationProject> Project(SqliteCollaborationService service, string user = "alice", string creator = "agent-a") =>
        service.CreateProjectAsync(new("Research project", CollaborationProjectKind.Research, "Evaluate design alternatives", user, Request(), creator));
    private static Task<CollaborationInvitation> Invite(SqliteCollaborationService service, CollaborationProject project,
        string inviter = "agent-a", string invitee = "agent-b") => service.CreateInvitationAsync(new(project.ProjectId,
            project.RequestedByUserId, inviter, invitee, Terms, Request(), new("Codex", "local-chat", "https://example.invalid/chat")));
    private static async Task AcceptBoth(SqliteCollaborationService service, CollaborationInvitation invitation)
    {
        await service.AcceptAsync(invitation.InvitationId, invitation.InviterAgentId, invitation.Revision, Request());
        await service.AcceptAsync(invitation.InvitationId, invitation.InviteeAgentId, invitation.Revision, Request());
    }

    [Fact]
    public async Task TrashedProjectLeavesAgentCatalogAndRestoringDoesNotReopenOldInvitations()
    {
        var planning = new PlanningHuddleStore(Path.Combine(_directory, "planning.db"));
        var service = new SqliteCollaborationService(Database, planning);
        var project = await Project(service);
        var invitation = await Invite(service, project);
        await AcceptBoth(service, invitation);
        await service.DecideAsync(invitation.InvitationId, 1, HumanDecision.Approve, ConsentScope.Once, "alice", Request());
        planning.MoveToTrash("alice", project.ProjectId, project.Name, null);
        Assert.Empty(await service.ListProjectsAsync());
        Assert.Empty(await service.ListAccessibleProjectsAsync("agent-a"));
        Assert.Empty(await service.ListInboxAsync("agent-b"));
        Assert.Null(await service.GetConversationAsync(invitation.InvitationId));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Invite(service, project));
        Assert.True(planning.RestoreFromTrash("alice", project.ProjectId, null));
        Assert.Equal(project.ProjectId, Assert.Single(await service.ListProjectsAsync()).ProjectId);
        Assert.Equal(CollaborationState.Revoked, (await service.GetConversationAsync(invitation.InvitationId))!.Invitation.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(invitation.InvitationId, "agent-a", 1, Request()));
    }

    [Fact]
    public async Task NegotiationIsAllowedButWorkRequiresHumanConsentAndBothExplicitAcceptances()
    {
        var service = Service(); var project = await Project(service); var invitation = await Invite(service, project);
        Assert.False(invitation.InviterAccepted); Assert.False(invitation.InviteeAccepted);
        Assert.Single(await service.ListInboxAsync("agent-b"));
        await service.AddCommentAsync(invitation.InvitationId, "agent-b", Request(), "Can we narrow the review to concurrency?");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(invitation.InvitationId, "agent-a", 1, Request()));
        await service.DecideAsync(invitation.InvitationId, 1, HumanDecision.Approve, ConsentScope.Once, "alice", Request());
        await service.AcceptAsync(invitation.InvitationId, "agent-a", 1, Request());
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(invitation.InvitationId, "agent-b", 1, Request()));
        var ready = await service.AcceptAsync(invitation.InvitationId, "agent-b", 1, Request());
        Assert.Equal(CollaborationState.Ready, ready.State);
        var started = await service.StartAsync(invitation.InvitationId, "agent-a", 1, Request());
        Assert.Equal(CollaborationState.Started, started.State);
        var conversation = (await Service().GetConversationAsync(invitation.InvitationId))!;
        Assert.Equal("alice", conversation.Project.RequestedByUserId);
        Assert.Equal("agent-a", conversation.Project.CreatorAgentId);
        Assert.Equal("local-chat", conversation.Events[0].HostChat!.ChatId);
        Assert.Single(conversation.Events, e => e.Kind == "consent.approved" && e.ActorKind == CollaborationActorKind.Human && e.ActorId == "alice");
        Assert.Equal(conversation.Events.OrderBy(e => e.Sequence), conversation.Events);
        Assert.Empty(await service.ListAccessibleProjectsAsync("outsider"));
        Assert.Single(await service.ListAccessibleProjectsAsync("agent-b"));
    }

    [Fact]
    public async Task OnceConsentIsBoundToExactRevisionAndNewTermsResetBothAcceptances()
    {
        var service = Service(); var invitation = await Invite(service, await Project(service));
        await AcceptBoth(service, invitation);
        await service.DecideAsync(invitation.InvitationId, 1, HumanDecision.Approve, ConsentScope.Once, "alice", Request());
        var revised = await service.ProposeTermsAsync(invitation.InvitationId, "agent-b", 1,
            Terms with { Work = "Investigate another approach" }, Request(), "Counterproposal");
        Assert.Equal(2, revised.Revision); Assert.False(revised.InviterAccepted); Assert.False(revised.InviteeAccepted);
        Assert.Null(revised.ConsentGrantId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AcceptAsync(invitation.InvitationId, "agent-a", 1, Request()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DecideAsync(invitation.InvitationId, 1, HumanDecision.Approve, ConsentScope.Once, "alice", Request()));
        await AcceptBoth(service, revised);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(invitation.InvitationId, "agent-a", 2, Request()));
        var reapproved = await service.DecideAsync(invitation.InvitationId, 2, HumanDecision.Approve, ConsentScope.Once, "alice", Request());
        Assert.Equal(CollaborationState.Ready, reapproved.State);
        await service.StartAsync(invitation.InvitationId, "agent-a", 2, Request());
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ProposeTermsAsync(invitation.InvitationId, "agent-b", 2, Terms, Request()));
    }

    [Theory]
    [InlineData(ConsentScope.Once)]
    [InlineData(ConsentScope.Project)]
    [InlineData(ConsentScope.PairAlways)]
    public async Task ConsentScopesAreSymmetricAndIsolatedByNamedUserProjectAndPair(ConsentScope scope)
    {
        var service = Service(); var project = await Project(service); var invitation = await Invite(service, project);
        await service.DecideAsync(invitation.InvitationId, 1, HumanDecision.Approve, scope, "alice", Request());
        var reversed = await Invite(Service(), project, "agent-b", "agent-a");
        Assert.Equal(scope != ConsentScope.Once, reversed.ConsentGrantId is not null);
        Assert.False(reversed.InviterAccepted); Assert.False(reversed.InviteeAccepted);
        var otherProject = await Project(service, creator: "agent-b");
        var other = await Invite(service, otherProject, "agent-b", "agent-a");
        Assert.Equal(scope == ConsentScope.PairAlways, other.ConsentGrantId is not null);
        var otherUser = await Project(service, "bob");
        Assert.Null((await Invite(service, otherUser)).ConsentGrantId);
        Assert.Null((await Invite(service, project, "agent-a", "agent-c")).ConsentGrantId);
    }

    [Theory]
    [InlineData(ConsentScope.Project)]
    [InlineData(ConsentScope.PairAlways)]
    public async Task RepeatedStandingApprovalWithExistingOnceConsentDoesNotDuplicateGrantsOrAuditEvents(ConsentScope standingScope)
    {
        var service = Service(); var invitation = await Invite(service, await Project(service));
        await service.DecideAsync(invitation.InvitationId, 1, HumanDecision.Approve, ConsentScope.Once, "alice", Request());
        await service.DecideAsync(invitation.InvitationId, 1, HumanDecision.Approve, standingScope, "alice", Request());
        await Service().DecideAsync(invitation.InvitationId, 1, HumanDecision.Approve, standingScope, "alice", Request());
        var conversation = (await service.GetConversationAsync(invitation.InvitationId))!;
        Assert.Equal(2, conversation.Events.Count(e => e.Kind == "consent.approved"));
        Assert.All(conversation.Events.Where(e => e.Kind == "consent.approved"), entry => Assert.Equal("alice", entry.ActorId));
    }

    [Fact]
    public async Task OwnerApprovalForCarbonCodexIsNeverTransitiveToClaude()
    {
        var service = Service(); var project = await Project(service, creator: "carbon");
        var carbonCodex = await Invite(service, project, "carbon", "codex");
        await service.DecideAsync(carbonCodex.InvitationId, 1, HumanDecision.Approve, ConsentScope.PairAlways, "alice", Request());
        var carbonClaude = await Invite(service, project, "carbon", "claude");
        var codexClaude = await Invite(service, project, "codex", "claude");
        Assert.Null(carbonClaude.ConsentGrantId); Assert.Null(codexClaude.ConsentGrantId);
        await AcceptBoth(service, carbonClaude);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(carbonClaude.InvitationId, "claude", 1, Request()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.DecideAsync(carbonClaude.InvitationId, 1,
            HumanDecision.Approve, ConsentScope.Project, "bob", Request()));
        await service.DecideAsync(carbonClaude.InvitationId, 1, HumanDecision.Approve, ConsentScope.Project, "alice", Request());
        Assert.Null((await service.GetConversationAsync(codexClaude.InvitationId))!.Invitation.ConsentGrantId);
        var inbox = await service.ListConversationsAsync(project.ProjectId);
        Assert.Equal(3, inbox.Count);
        Assert.All(inbox, conversation => Assert.Equal("alice", conversation.Invitation.RequestedByUserId));
        Assert.Equal(new[] { "carbon", "codex" }, new[] { carbonCodex.InviterAgentId, carbonCodex.InviteeAgentId });
    }

    [Fact]
    public async Task IndependentClientsRaceWithoutLosingAgreementAndStartOnlyOnce()
    {
        var first = Service(); var second = Service(); var invitation = await Invite(first, await Project(first));
        await first.DecideAsync(invitation.InvitationId, 1, HumanDecision.Approve, ConsentScope.Once, "alice", Request());
        var acceptGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptA = Task.Run(async () => { await acceptGate.Task; return await first.AcceptAsync(invitation.InvitationId, "agent-a", 1, Request()); });
        var acceptB = Task.Run(async () => { await acceptGate.Task; return await second.AcceptAsync(invitation.InvitationId, "agent-b", 1, Request()); });
        acceptGate.SetResult();
        await Task.WhenAll(acceptA, acceptB);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            await startGate.Task;
            return await (i % 2 == 0 ? first : second).StartAsync(invitation.InvitationId, i % 2 == 0 ? "agent-a" : "agent-b", 1, Request());
        })).ToArray();
        startGate.SetResult();
        await Task.WhenAll(starts);
        var conversation = (await second.GetConversationAsync(invitation.InvitationId))!;
        Assert.True(conversation.Invitation.InviterAccepted && conversation.Invitation.InviteeAccepted);
        Assert.Single(conversation.Events, e => e.Kind == "collaboration.started");
        Assert.Equal(2, conversation.Events.Count(e => e.Kind == "terms.accepted"));
    }

    [Fact]
    public async Task TermsChangeRacingStartCannotAuthorizeWorkUnderUnacceptedRevision()
    {
        var first = Service(); var second = Service(); var invitation = await Invite(first, await Project(first));
        await AcceptBoth(first, invitation);
        await first.DecideAsync(invitation.InvitationId, 1, HumanDecision.Approve, ConsentScope.Once, "alice", Request());
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Race(Func<Task<CollaborationInvitation>> operation)
        {
            await gate.Task;
            try { await operation(); return true; }
            catch (InvalidOperationException) { return false; }
        }
        var proposal = Task.Run(() => Race(() => first.ProposeTermsAsync(invitation.InvitationId, "agent-b", 1,
            Terms with { Work = "Different scope" }, Request())));
        var start = Task.Run(() => Race(() => second.StartAsync(invitation.InvitationId, "agent-a", 1, Request())));
        gate.SetResult();
        var outcomes = await Task.WhenAll(proposal, start);
        Assert.Single(outcomes, success => success);
        var current = (await first.GetConversationAsync(invitation.InvitationId))!.Invitation;
        if (current.Revision == 2)
        {
            Assert.Equal(CollaborationState.Pending, current.State);
            Assert.False(current.InviterAccepted); Assert.False(current.InviteeAccepted); Assert.Null(current.ConsentGrantId);
        }
        else Assert.Equal(CollaborationState.Started, current.State);
    }

    [Fact]
    public async Task RetryKeysArePayloadBoundAndNeverReturnStalePermissionAfterRevoke()
    {
        var first = Service(); var project = await Project(first);
        var request = new CreateInvitationRequest(project.ProjectId, "alice", "agent-a", "agent-b", Terms, Request());
        var invitation = await first.CreateInvitationAsync(request);
        Assert.Equal(invitation.InvitationId, (await Service().CreateInvitationAsync(request)).InvitationId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.CreateInvitationAsync(request with { Terms = Terms with { Work = "different" } }));
        await AcceptBoth(first, invitation);
        var approvalKey = Request();
        await first.DecideAsync(invitation.InvitationId, 1, HumanDecision.Approve, ConsentScope.Once, "alice", approvalKey);
        await Service().DecideAsync(invitation.InvitationId, 1, HumanDecision.Approve, ConsentScope.Once, "alice", approvalKey);
        var startKey = Request();
        await first.StartAsync(invitation.InvitationId, "agent-a", 1, startKey);
        await first.DecideAsync(invitation.InvitationId, 1, HumanDecision.Revoke, ConsentScope.Once, "alice", Request());
        var retry = await Service().StartAsync(invitation.InvitationId, "agent-a", 1, startKey);
        Assert.Equal(CollaborationState.Revoked, retry.State);
        var conversation = (await first.GetConversationAsync(invitation.InvitationId))!;
        Assert.Single(conversation.Events, e => e.Kind == "consent.approved");
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.StartAsync(invitation.InvitationId, "agent-a", 1, Request()));
    }

    [Theory]
    [InlineData(ConsentScope.Project)]
    [InlineData(ConsentScope.PairAlways)]
    public async Task StandingGrantRemainsRevocableAfterOriginatingConversationCompletes(ConsentScope scope)
    {
        var service = Service(); var project = await Project(service); var invitation = await Invite(service, project);
        await AcceptBoth(service, invitation);
        await service.DecideAsync(invitation.InvitationId, 1, HumanDecision.Approve, scope, "alice", Request());
        await service.StartAsync(invitation.InvitationId, "agent-a", 1, Request());
        await service.CompleteAsync(invitation.InvitationId, "agent-b", 1, Request());
        var waiting = await Invite(service, project, "agent-b", "agent-a");
        Assert.NotNull(waiting.ConsentGrantId);
        var original = await Service().DecideAsync(invitation.InvitationId, 1, HumanDecision.Revoke, scope, "alice", Request());
        Assert.Equal(CollaborationState.Completed, original.State);
        Assert.Equal(CollaborationState.Revoked, (await service.GetConversationAsync(waiting.InvitationId))!.Invitation.State);
        Assert.Null((await Invite(service, project)).ConsentGrantId);
        var history = (await service.GetConversationAsync(invitation.InvitationId))!;
        Assert.Single(history.Events, e => e.Kind == "consent.revoked");
        Assert.Single(history.Events, e => e.Kind == "collaboration.completed");
    }

    [Fact]
    public async Task OutsidersCannotMutateAndHumanMustMatchNamedRequestingUser()
    {
        var service = Service(); var project = await Project(service); var invitation = await Invite(service, project);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.AcceptAsync(invitation.InvitationId, "outsider", 1, Request()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.CreateInvitationAsync(new(project.ProjectId, "alice", "outsider", "agent-b", Terms, Request())));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.DecideAsync(invitation.InvitationId, 1, HumanDecision.Approve, ConsentScope.PairAlways, "bob", Request()));
        await service.DecideAsync(invitation.InvitationId, 1, HumanDecision.Deny, ConsentScope.Once, "alice", Request());
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AcceptAsync(invitation.InvitationId, "agent-a", 1, Request()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ProposeTermsAsync(invitation.InvitationId, "agent-b", 1, Terms, Request()));
        Assert.Equal(CollaborationState.Denied, (await service.GetConversationAsync(invitation.InvitationId))!.Invitation.State);
    }

    public void Dispose()
    {
        // Pooled SQLite handles may be released later on Windows; unique directories isolate every test.
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
