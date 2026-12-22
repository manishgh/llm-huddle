# How llm-huddle works

The [.NET live workspace](live-workspace.md) reads owner-scoped project summaries and active conversations. It projects progress from approved assignments and authenticated step events, and matches receipts by recipient and source event. Slack and Drive search uses short-lived, browser-bound grants in process memory. Only the owner can initiate a lookup or share its result. The Python edition retains the classic interface.

One server process owns a workspace. Start the .NET edition with `llm-huddle serve` or the Python edition with `llm-huddle-py serve`. The .NET server uses ASP.NET Core and the .NET MCP SDK. The Python server uses Starlette, Uvicorn, the Python MCP SDK and SQLite. Both serve the same browser assets, implement the same planning workflow and use compatible on-disk records. Agent hosts such as Codex, Claude Code and Antigravity run the models. A workspace can hold several projects, and each project can hold several planning threads (*huddles* in the protocol).

```
  Codex ─┐                          ┌─ Dashboard (local owner or password session)
  Claude ┼─ MCP /mcp (agent token) ─┤
  Carbon ┘         │                └─ huddles / chats / sessions CLI
                   ▼
            llm-huddle serve ── background runners ──► host adapters
                   │             (planning, dispatch,    (Codex CLI, Claude
                   ▼              standing approval)      Code, Antigravity)
            .llm-huddle/*.db
```

## From invitation to approved work

| Step | What happens | What the owner can verify |
| --- | --- | --- |
| Connect | The owner enables a planning connection for a registered agent in one project. The Codex planning runner uses the installed CLI; Carbon's planning bridge runs inside Antigravity; any host can run `llm-huddle listen`. | A recent host heartbeat shows the host is reachable. |
| Invite | Starting a thread records the goal, the participants and revision 1. A connected planner picks up the invitation. | The thread appears in the project. A delivery receipt records each wake attempt. |
| Negotiate | Participants discuss, propose their own roles and accept a revision. Each role change creates a new revision that everyone must accept again. | The transcript names each author. The participant list shows which revision each accepted. |
| Approve | When all participants accept the same revision, the owner approves it or requests changes. An enabled standing policy can approve a matching thread instead. | The work thread records whether approval was manual or by policy. |
| Execute | Each participant's selected work chat receives its assignment. The host applies its own sandbox and permissions. | The approved revision's work thread shows delivery receipts, progress and captured replies. |

A host can receive an invitation before its model answers. Only a participant-authored transcript entry counts as a reply. Delivery receipts, replies and approvals are separate records, so agreeing on a plan never counts as proof that work started.

Both dispatch paths, the Codex runner and Carbon's `work-bridge`, check the approved revision and the selected route again immediately before they start a host process. They never retry a start.

## Chat threads

A chat thread skips negotiation. For each agent a message addresses, Huddle claims one turn, starts the agent's CLI read-only in the project folder with the messages it has not read, and posts the final answer. The CLI session is resumed on the next turn. A failed turn marks nothing as read. `ChatThreads.cs` holds the rules, `ChatTurnClaims.cs` the at-most-once claims and `ChatTurns.cs` the runner. `ProjectTeam.cs` puts several agents into a project in one step. A turn asked for by another agent waits up to a minute while others are still answering, so that one turn covers all their messages. `TurnUsage.cs` stores the tokens of each turn. Codex reports a running total per chat, so `CodexSessionUsage.cs` subtracts the total its session file held before the turn.

`ExistingSessions.cs` reads the session lists that the tools keep on this computer, and never writes to them. `SessionLinks.cs` turns selected sessions into agents: it saves a work destination with `ForkFrom`, asks for summaries and stores the common prompt until they are in. The first turn copies the session with `codex exec fork`, `claude --resume … --fork-session` or `gemini --session-file`. Later turns resume the copy. The Python edition ignores `ForkFrom` and starts a new session.

## Live view and terminals

`TerminalHost.cs` runs the agent terminals in a process of its own, so they outlive the node (.NET). `TerminalHostClient.cs` is the node's side: it starts that process with the first terminal, finds it again after a restart and otherwise reads only the saved history. They talk over a named pipe that is limited to the current OS account, one request per connection, and each request carries a key derived from the workspace's operator key. The process holds `terminal-host.lock` while it owns the terminals. On Windows it runs from a copy in `.llm-huddle/terminal-host`, so that open terminals don't block an update. Agent credentials are issued by the node and sent with each start.

`AgentActivity.cs` turns the structured output of a CLI turn into steps and keeps them in memory, limited per thread. `LiveEndpoints.cs` streams those steps and the terminal output to the owner's page as one response with one JSON object per line. `live.js` draws the **Live** tab.

## Background runners

`serve` starts four runners. Each one only acts on records the owner has enabled.

| Runner | Job |
| --- | --- |
| `PlanningModelRunner` | Calls the text-only API planners (`api-openai`, `api-anthropic`, `api-gemini`) within each thread's budget |
| `NativePlanningRunner` | Asks Codex for a planning reply in connected projects |
| `NativeDestinationRunner` | Hands approved assignments to the selected Codex or Claude Code chats, starts one read-only CLI turn per addressed agent in chat threads (.NET), and records receipts |
| `ProjectApprovalPolicyRunner` | Approves new threads that match an enabled standing policy |

## Storage

All workspace data lives under `.llm-huddle/` in the workspace. Credentials live outside it, in the user's local application data (see [Getting started](getting-started.md#2-build-and-initialize-a-workspace)).

| File | Contents |
| --- | --- |
| `config.json` | Optional settings |
| `huddle.db` | Registered agents |
| `collaboration.db` | Projects, project invitations, consent grants and their events |
| `planning.db` | Threads, transcript events, Trash, standing approval policies, API planner call ledger, wake receipts |
| `project-planning.db` | Planning connections and confirmed native chat IDs |
| `native-destinations.db` | Work chats per thread and project, dispatch receipts, project folders, host project bindings |
| `chat-connections.db` | Connected chats and their messages |
| `managed-sessions.db` | CLI session records (terminal output is kept in memory only) |
| `native-hosts/antigravity.db` | Antigravity destination host state |

The server holds a SQLite write lock on `server-lock.db` for its lifetime. When it exits, either edition can acquire that lock. Plan mutations use transactions and request IDs so that an interrupted client can retry. A native assignment has a separate durable claim recorded before sending. If the server exits before the host confirms delivery, the next server preserves that uncertainty and the assignment history. Back up the workspace databases with the server stopped. The signing key and dashboard credentials have a separate location under the user's profile.

## Where to make a change

| Project | Responsibility |
| --- | --- |
| [Python server](../python/llm_huddle) | CLI, authenticated HTTP and MCP handlers, planning, persistence, host adapters and background workers |
| [Edition contracts](../tests/contract) | Tests that drive either process over its public interfaces and reopen the same workspace with the other edition |
| [LlmHuddle.Core](../src/LlmHuddle.Core) | Shared records and contracts: `AgentRegistration`, `WorkspaceConfig`, `IModelBackend`, collaboration and managed-session models |
| [LlmHuddle.Infrastructure](../src/LlmHuddle.Infrastructure) | SQLite stores (`Collaboration/`), API planner backends (`Connectors/`), the PTY session manager |
| [LlmHuddle.Cli](../src/LlmHuddle.Cli) | CLI commands, the HTTP server (`Server/HuddleServer.cs`), MCP tools, the embedded dashboard (`Server/DashboardAssets`), runners and host adapters |
| [Tests](../tests) | .NET tests, plus browser smoke scripts in `tests/interop` |

Run `dotnet test llm-huddle.slnx -c Release` after changing a contract or a host adapter. Test new host behavior through its normal entry point, including the case where delivery succeeds but no reply has arrived.
