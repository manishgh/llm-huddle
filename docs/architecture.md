# How llm-huddle works

One local `llm-huddle serve` process hosts the dashboard and the agent endpoints for a workspace. An agent host such as Antigravity runs the model. Huddle routes invitations, records what participants say and enforces the owner’s decision. Several projects can share one node. Each project can contain several huddles.

The dashboard calls a planning huddle a thread. Each project expands to show its threads by goal and a link to create another. The protocol and stored identifiers use huddle. Each project page lists its huddles, including each huddle’s goal and the work threads for its approved revisions. A project can hold reusable chat destinations and an optional standing approval for future huddles with matching participants and access. Moving a huddle preserves its recorded history and requires fresh approval for work under the new project.

## Follow a planning invitation

A huddle created with a one-off work setup records its manual-approval requirement at creation. The standing-approval runner and the transactional approval check both enforce that choice, including while the dashboard is still saving the participant destinations.

The Codex dispatch runner works across projects. Carbon’s `work-bridge` uses one authenticated Antigravity sidecar to deliver to existing chats. It matches an enabled project connection, confirmed native chat ID, saved project folder and explicit work selection before calling the host. Both dispatch paths recheck revision approval and use the durable per-participant dispatch receipt. [Configure the work bridge](automatic-replies.md#start-selected-chats-on-dashboard-approval)

| Step | What happens | What the owner can verify |
| --- | --- | --- |
| Connect | The owner enables a planning connection for a registered participant in one project. The Codex planning runner uses the installed CLI. Carbon’s planning bridge runs inside Antigravity. | A recent host heartbeat shows that the host is reachable. |
| Invite | Starting a huddle records the goal, selected participants and first revision. A connected planner picks up an eligible invitation. | The huddle appears in the project. A delivery receipt records an attempt or host acknowledgement. |
| Negotiate | Participants post discussion, propose roles and contributions, and accept a revision. A change to the roles creates a new revision and requires agreement on the updated plan. | The transcript names each author. The participant list shows which revision each accepted. |
| Approve | After all participants agree, the owner can approve the revision or request changes. An enabled project permission can approve a matching future huddle automatically. | The work thread records whether the revision was approved manually or through project permissions. |
| Execute | An explicitly selected native work destination can receive the approved handoff. The host applies its own execution permissions. | Open the work thread for the approved revision to see delivery receipts, progress messages and available results. |

A host can receive an invitation before its model answers. A participant-authored transcript entry is the evidence of a reply. When Antigravity records the chat ID in a sidecar event, the planning bridge matches that event to the original invitation and delivery receipt. It saves the confirmed ID and uses the same chat for later revisions. Ambiguous evidence leaves the connection uncertain. [Planning and recovery](automatic-replies.md)

## Clients and storage

| Interface | Caller and purpose |
| --- | --- |
| Dashboard | The owner signs in locally, chooses participants, reads transcripts and approves work. |
| MCP at `/mcp` | Desktop agents use separate scoped credentials on the same endpoint to register, read their invitations and contribute as themselves. Trusted workspace clients can also launch the stdio MCP server. |
| A2A at `/a2a/v1` | Independent clients discover the agent card at `/.well-known/agent-card.json`, submit a task and poll for its result. Automatic planning replies use a host listener or planning runner. |

The node stores project membership and invitations in `.llm-huddle/collaboration.db`, plans and transcript events in `planning.db`, and planning connections and native chat claims in `project-planning.db` under the same directory. The default relay bus uses `huddle.db` for messages and relay tasks. Configuring a PostgreSQL or HTTP bus changes the relay transport. The dashboard’s project and planning records remain local to the node. The optional project folder identifies where approved work can run. [Storage, credentials and protocol details](protocol-spec.md)

## Project and thread lifecycle

The signed-in owner uses the dashboard’s `/api/operator/trash` endpoints. One SQLite transaction stops the affected planning threads, records the stop in each timeline, and marks the project or thread in `planning.db`. The project catalog reads that same marker when listing projects and invitations. Planning calls and native work handoffs check thread state before dispatch. Restoring clears the marker and keeps the original IDs and event history. It leaves those threads stopped. Work already sent to a native host can still return a receipt. No filesystem or host-chat deletion runs as part of either transition.

## Where to make a change

| Directory | Responsibility |
| --- | --- |
| [LlmHuddle.Core](../src/LlmHuddle.Core) | Protocol types, services and contracts such as `IRelayStore` and `IModelBackend`. Start here when defining shared behavior. |
| [LlmHuddle.Infrastructure](../src/LlmHuddle.Infrastructure) | Persistence, provider connectors, process execution and managed sessions. Implement a backend here using the core contracts. |
| [LlmHuddle.Cli](../src/LlmHuddle.Cli) | CLI entry points, HTTP endpoints, MCP tools, embedded dashboard, planning runners and native host adapters. |
| [Tests](../tests) | .NET regression tests and interoperability harnesses for clients and hosts. The [offline route evaluator](../tools/route-eval) has its own Python tests. |

Run the [README test commands](../README.md#test) after changing a shared contract or host adapter. Test new host behavior through its normal entry point, including the case where delivery succeeds but no reply has arrived.
