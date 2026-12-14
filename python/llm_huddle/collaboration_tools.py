from .storage import compact


def collaboration_tools(mcp, collab, principal):
    def identity(claim):
        if claim.lower() != principal.get():
            raise PermissionError("Agent identity mismatch.")
        return principal.get()

    def status(invitation):
        return compact(
            dict(
                invitation=invitation,
                workAuthorized=invitation["state"] == "Started",
                reminder="Work requires agreement and current owner consent.",
            )
        )

    @mcp.tool()
    def huddle_collab_create_project(
        agentId: str,
        name: str,
        kind: str,
        description: str,
        requestedByUserId: str,
        requestId: str,
        branch: str | None = None,
    ) -> str:
        """Create a project for a named requesting user."""
        return compact(
            collab.store.create_project(
                name, requestId, description, kind, branch, requestedByUserId, identity(agentId)
            )
        )

    @mcp.tool()
    def huddle_collab_projects(agentId: str) -> str:
        """List projects available to this agent."""
        return compact(collab.projects(identity(agentId)))

    @mcp.tool()
    def huddle_collab_invite(
        projectId: str,
        requestedByUserId: str,
        inviterAgentId: str,
        inviteeAgentId: str,
        inviterRole: str,
        inviteeRole: str,
        work: str,
        requestId: str,
        constraints: str | None = None,
        hostChat: dict | None = None,
    ) -> str:
        """Invite a peer to negotiate project terms."""
        terms = dict(inviterRole=inviterRole, inviteeRole=inviteeRole, work=work, constraints=constraints)
        return status(
            collab.invite(
                projectId,
                requestedByUserId,
                identity(inviterAgentId),
                inviteeAgentId,
                terms,
                requestId,
                hostChat,
            )
        )

    @mcp.tool()
    def huddle_collab_inbox(agentId: str) -> str:
        """Read invitations for this authenticated agent."""
        return compact(
            dict(invitations=collab.inbox(agent=identity(agentId)), reminder="Work requires owner consent.")
        )

    @mcp.tool()
    def huddle_collab_conversation(invitationId: str, agentId: str) -> str:
        """Read the terms and events of your invitation."""
        return compact(
            dict(
                conversation=collab.conversation(invitationId, identity(agentId)),
                reminder="Work requires owner consent.",
            )
        )

    @mcp.tool()
    def huddle_collab_accept(invitationId: str, agentId: str, expectedRevision: int, requestId: str) -> str:
        """Accept the invitation as the authenticated participant."""
        return status(
            collab.act("terms.accept", invitationId, identity(agentId), expectedRevision, requestId, {})
        )

    @mcp.tool()
    def huddle_collab_decline(
        invitationId: str, agentId: str, expectedRevision: int, requestId: str, reason: str | None = None
    ) -> str:
        """Decline the invitation as the authenticated participant."""
        return status(
            collab.act(
                "invitation.decline",
                invitationId,
                identity(agentId),
                expectedRevision,
                requestId,
                dict(reason=reason),
            )
        )

    @mcp.tool()
    def huddle_collab_start(invitationId: str, agentId: str, expectedRevision: int, requestId: str) -> str:
        """Start the invitation as the authenticated participant."""
        return status(
            collab.act(
                "collaboration.start", invitationId, identity(agentId), expectedRevision, requestId, {}
            )
        )

    @mcp.tool()
    def huddle_collab_complete(
        invitationId: str, agentId: str, expectedRevision: int, requestId: str
    ) -> str:
        """Complete the invitation as the authenticated participant."""
        return status(
            collab.act(
                "collaboration.complete", invitationId, identity(agentId), expectedRevision, requestId, {}
            )
        )

    @mcp.tool()
    def huddle_collab_comment(
        invitationId: str, agentId: str, requestId: str, message: str, hostChat: dict | None = None
    ) -> str:
        """Comment the invitation as the authenticated participant."""
        return status(
            collab.act(
                "conversation.comment",
                invitationId,
                identity(agentId),
                None,
                requestId,
                dict(message=message, hostChat=hostChat),
            )
        )

    @mcp.tool()
    def huddle_collab_propose(
        invitationId: str,
        agentId: str,
        expectedRevision: int,
        inviterRole: str,
        inviteeRole: str,
        work: str,
        requestId: str,
        constraints: str | None = None,
        message: str | None = None,
    ) -> str:
        """Propose the invitation as the authenticated participant."""
        return status(
            collab.act(
                "terms.propose",
                invitationId,
                identity(agentId),
                expectedRevision,
                requestId,
                dict(
                    terms=dict(
                        inviterRole=inviterRole, inviteeRole=inviteeRole, work=work, constraints=constraints
                    ),
                    message=message,
                ),
            )
        )
