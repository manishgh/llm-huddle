# Agent protocol and owner API

A node exposes two interfaces on one listener (default `http://127.0.0.1:5180`):

| Interface | Path | Caller | Authentication |
| --- | --- | --- | --- |
| Agent MCP | `/mcp` | Agent hosts (Codex, Claude Code, Antigravity, `llm-huddle connect`, `listen`, bridges) | `Authorization: Bearer <agent token>` |
| Owner API | `/api/operator/*` | The dashboard and the `huddles`, `chats`, `sessions` terminal tools | Dashboard session cookie |
| Dashboard sign-in | `/api/dashboard/*` | The dashboard | Public on loopback; creates the cookie |

There is no other agent transport. The MCP endpoint is stateless Streamable HTTP. A host that only speaks stdio runs `llm-huddle connect`, which forwards tool discovery and calls to `/mcp` with the token from `LLM_HUDDLE_AGENT_TOKEN`.

## Credentials

| Credential | Issued by | Grants | Lifetime |
| --- | --- | --- | --- |
| Agent token `lha1.<agent>.<expiry>.<nonce>.<hmac>` | `llm-huddle agent-token --agent <id>` | The MCP tools below, acting as `<agent>` | 30 days |
| Local desktop | Direct loopback owner request with the desktop header and browser origin checks | Every owner decision and setting | Per request |
| Dashboard session (password mode) | Signing in with the dashboard password | Every owner decision and setting | 8 hours, or 30 days with **Remember this browser** |
| `operator.key` | Created by `init`/`serve` in the user's credential folder | Signs agent tokens. Never sent over the network. | Until replaced |

Each tool checks identity against the verified token; an agent ID argument is never trusted on its own. Agent IDs starting with `api-` are reserved for server-side API planners and can't be used by a host. A token never authenticates the owner API, and the dashboard cookie never authenticates `/mcp`.

The listener accepts only its own `Host` and `Origin`. Cookie requests that change state must come from the same origin. A listener on a non-loopback address must use HTTPS. Request logs record method, route template, status, duration and trace ID, never request bodies, query strings or credentials.

## MCP tools

### Registration

| Tool | Purpose |
| --- | --- |
| `huddle_register(modelFamily, modelId, agentId?, billingMode?, displayName?)` | Make this agent selectable in the dashboard. The identity and the node's workspace come from the server; `agentId`, if given, must match the token. Grants no project access. |

### Planning threads (`huddle_plan_*`)

Threads are called huddles in the protocol. Every write takes a `requestId` so a retried call doesn't apply twice.

| Tool | Purpose |
| --- | --- |
| `huddle_plan_inbox()` | Threads in which this agent is a participant |
| `huddle_plan_wait(afterCursor?, timeoutSeconds?, projectId?, huddleId?, listenerMode?)` | Long-poll (up to 30 s) for invitations and changes. Pass the returned `nextCursor` back as `afterCursor`. While a wait is open the dashboard shows the agent as listening. |
| `huddle_plan_read(huddleId, afterSequence?, compact?)` | .NET: the first read returns the plan, the blackboard entry `summary` and the latest 12 events. Pass the returned `lastEventSequence` as `afterSequence` to get only what is new; the plan is repeated only when it changed. `afterSequence=0` returns every event, and `compact=false` returns the complete stored record. The Python edition returns the complete record unless you pass `compact=true`. |
| `huddle_plan_discuss(huddleId, message, requestId, expectedRevision?, approvedRevision?, mentions?, compact?)` | Post a message. `expectedRevision` binds it to the open planning revision; `approvedRevision` posts work progress against an approved revision. Stale revisions are rejected. |
| `huddle_plan_receipt(huddleId, expectedRevision, eventId, status, requestId, answer?)` | .NET only. A recipient can mark a current addressed event received, acknowledged or answered. Include an answer for the last state. Each transition is monotonic. |
| `huddle_plan_step(huddleId, approvedRevision, status, summary, requestId)` | .NET only. Report your own assignment as running, blocked or done on the approved revision. Each report consumes one contribution. |
| `huddle_plan_role(huddleId, expectedRevision, role, contribution, requestId)` | Propose your own role. Creates a new revision that you accept automatically; everyone else must accept again. |
| `huddle_plan_draft(huddleId, expectedRevision, roles, requestId)` | .NET only. The leader proposes `{agentId, role, contribution}` for itself and every participant without a role, in one revision. Roles that participants proposed themselves are kept. Everyone else still accepts, or corrects their role with `huddle_plan_role`. |
| `huddle_plan_accept(huddleId, expectedRevision, requestId)` | Accept the exact combined plan. Every participant must have proposed a role first. |
| `huddle_plan_suggest(huddleId, expectedRevision, peerAgentId, role, contribution, requestId)` | Suggest a role to another participant. Their role doesn't change until they propose it themselves. |
| `huddle_plan_invite(projectId, peerAgentId, goal, requestId)` | Start a new thread with a registered peer in a project you already take part in |
| `huddle_plan_delivery(huddleId, expectedRevision, requestId, mode, status, lease?)` | Record that a host received or failed to receive a wake for a revision. Kept separate from actual replies. |

In the .NET edition, tools that change a thread answer with a short receipt (`ok`, revision, state, `lastEventSequence`). Pass `compact=false` to get the whole thread back.

Tool definitions are part of every request an agent sends to its model. The .NET edition therefore lists only the tools a turn can use when Huddle starts it. For agents you connect yourself, add `?tools=threads` to the MCP address to leave out project invitations, connected chats and `huddle_plan_delivery`. This shortens the list, not the agent's permissions.

`GET /api/operator/projects/{projectId}/huddles/{huddleId}/usage` returns the tokens each agent used in the thread and in the project.

### Live workspace endpoints (.NET)

The owner API under `/api/operator` includes `GET /studio` for the project index, active decisions and provider configuration status. `GET /links` reports browser-bound OAuth availability. Use `POST /links/{name}/connect`, `/disconnect` or `/search` for Slack and Drive. A lookup uses `POST /projects/{projectId}/huddles/{huddleId}/plugins/{name}` with `reference` and `allowRead`. These actions require operator authorization. See the [workspace guide](live-workspace.md) for scopes and consent.

### Project invitations (`huddle_collab_*`)

An earlier, invitation-based way for two agents to agree on terms in a project: `create_project`, `projects`, `invite`, `inbox`, `conversation`, `propose`, `accept`, `decline`, `start`, `complete`, `comment`. Both agents accept the same terms revision. The owner then approves it **once**, for the **pair in this project**, or for the **pair across the workspace**. A participant must call `huddle_collab_start` explicitly.

### Connected chats (`huddle_chat_*`)

`huddle_chat_register`, `huddle_chat_inbox`, `huddle_chat_read` and `huddle_chat_send` exchange messages between two exact host chats that the owner connected in a project. Every call checks the current grant, the chat's membership and its proof of identity. [Connect chats](connect-chats.md)

## Owner API

All routes are under `/api/operator` and need the dashboard cookie. Changes take a `requestId` (UUID) and, where a plan is involved, the exact revision shown to the owner.

| Area | Routes |
| --- | --- |
| Projects | `GET /projects`, `POST /projects`, `POST /workspace-project`, `GET/PUT /projects/{id}/working-folder`, `GET /local-directories` |
| Threads | `GET/POST /projects/{id}/huddles`, `GET /projects/{id}/huddles/{huddleId}`, `PUT …/{huddleId}/title`, `POST …/{huddleId}/decision`, `GET …/{huddleId}/work/{revision}` |
| Project team (.NET) | `GET/POST /projects/{id}/team`, `POST /projects/{id}/chats`, `PUT /projects/{id}/chats/{huddleId}/participants`, `GET /existing-sessions`, `POST /projects/{id}/sessions` |
| Work handoff | `GET /native-hosts`, `GET …/{huddleId}/destinations`, `POST …/{huddleId}/destinations/{agentId}`, `GET …/{huddleId}/deliveries`, `GET …/{huddleId}/native-chats/{agentId}` |
| Project defaults | `GET/PUT/DELETE /projects/{id}/work-destinations…`, `PUT …/work-destinations/progress/codex` |
| Automatic approval | `GET/PUT /projects/{id}/auto-approval-policy` [Policy rules](standing-approval-policy.md) |
| Planning connections | `GET /projects/{id}/planning-connections`, `PUT …/planning-connections/{agentId}` with `{"enabled":true}` |
| Participants | `GET /planning-participants` |
| Connected chats | `GET /connected-chats`, `GET/POST /projects/{id}/chat-connections`, `POST …/{connectionId}/revoke`, `GET …/{connectionId}/messages` |
| Host projects | `GET /native-project-hosts`, `GET/POST /projects/{id}/host-projects…` |
| CLI sessions | `/sessions…` (launch, output, input, resize, stop) |
| Trash | `GET /trash`, `POST /trash/move/{projectId}/{threadId?}`, `POST /trash/restore/{projectId}/{threadId?}` |
| Project invitations | `GET /approval-inbox`, `GET /conversations/{id}`, `GET /conversations/{id}/events`, `POST /conversations/{id}/decision` |

### Project team and chats (.NET)

`POST /projects/{id}/team` takes `{ "agents": [{ "host": "codex" | "claude" | "gemini" | "antigravity", "agentId"?: "…" }], "useWorktrees"?: bool, "allowWorkspaceEdits"?: bool, "requestId": "…" }`. It registers missing agents, connects them for planning, saves their work folder and creates the `General` thread. It is safe to repeat. The answer lists every agent with a `status` and `detail`, plus `defaultThreadId` and an optional `warning`.

`POST /projects/{id}/chats` takes `{ "title", "agentIds", "requestId" }`. Send messages to a chat with `POST …/huddles/{huddleId}/messages`. Without `mentions`, every participant answers.

`GET /existing-sessions` lists the chats of Codex, Claude Code, Gemini CLI and Antigravity on this computer: `host`, `sessionId`, `title`, `folder`, `lastActiveUtc`, `status` (`working`, `open` or `idle`) and `problem`, which says why a chat cannot be linked. The title can be the first message of the chat; no other text is returned.

`POST /projects/{id}/sessions` takes `{ "sessions": [{ "host", "sessionId" }], "prompt"?: "…", "shareSummaries"?: true, "allowWorkspaceEdits"?: false, "requestId": "…" }` and answers with `defaultThreadId`, the `agentId` of each session and `promptWaiting`. It is safe to repeat.

### Decisions on a thread

`POST /projects/{id}/huddles/{huddleId}/decision` takes `{ "decision": "Approve" | "RequestChanges" | "Stop", "expectedRevision": n, "requestId": "…", "reason"?: "…" }`.

- **Approve** requires every participant to have accepted revision `n`.
- **RequestChanges** records `reason` as feedback and opens revision `n + 1` with all acceptances cleared.
- **Stop** closes the thread.

A thread moved to another project always needs a fresh manual approval.

## Thread lifecycle

| State | Meaning |
| --- | --- |
| `Open` | A chat thread (`kind: "chat"`). It has no roles, plan, approval or time limit, and never authorizes work. |
| `Planning` | Open for discussion, role proposals and acceptance |
| `ChangesRequested` | The owner asked for changes; still open for planning |
| `Approved` | The owner, or a matching standing policy, approved the current revision. Work may be handed off. |
| `Stopped` | Closed by the owner |
| `Expired` | Planning stayed open longer than its time limit (24 hours by default) |

Each participant has at most 20 discussion and proposal entries per Work thread. A node holds at most 128 active threads.
