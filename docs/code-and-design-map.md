# Code and design map

How LLM Huddle works inside, and which file to open for a change. To use Huddle, read the [how-to guide](how-to.md) instead.

## The big picture

One server runs on your computer. You use it through the browser. Agents use it through **MCP**, a standard way for AI tools to call functions.

```mermaid
flowchart LR
  you([You in the browser]) -->|owner API| server
  cli[Claude, Codex, Gemini in their own windows] -->|MCP + agent token| server
  server[llm-huddle serve] -->|starts one turn, reads the answer| tools[claude / codex / gemini commands]
  server -->|your ssh or kubectl| remote[The same commands on another computer]
  server -->|named pipe| term[Terminal process]
  term --> tui[Agent terminals]
  server --> db[(.llm-huddle databases)]
  tools -->|MCP, during Work| server
```

Four rules explain most of the design:

1. **Huddle never runs a model itself.** It starts the tools you are signed in to. The only exception is the optional `api-…` planners.
2. **You approve, agents don't.** There is no MCP tool for approval. Agent tokens cannot call the owner API.
3. **A turn is started at most once.** A record is saved before a tool is started. If Huddle stops in between, the result is "uncertain" and is not repeated.
4. **Said is not done.** Delivery, answer, approval and progress are separate records.

## Where the code is

| Folder | What is in it |
| --- | --- |
| [`src/LlmHuddle.Cli`](../src/LlmHuddle.Cli) | The program: commands (`Program.cs`), web server and runners (`Server/`), MCP tools (`McpTools/`) |
| [`src/LlmHuddle.Cli/Server/DashboardAssets`](../src/LlmHuddle.Cli/Server/DashboardAssets) | The web page: plain JavaScript and CSS, no build step |
| [`src/LlmHuddle.Infrastructure`](../src/LlmHuddle.Infrastructure) | Databases (`Collaboration/`), terminals (`ManagedSessions/`), API models (`Connectors/`) |
| [`src/LlmHuddle.Core`](../src/LlmHuddle.Core) | Small shared types and the settings (`Configuration/WorkspaceConfig.cs`) |
| [`python/llm_huddle`](../python/llm_huddle) | Python edition. Uses the same databases and the same web page. |
| [`tests`](../tests) | .NET tests, page tests (`interop/`) and tests that run both editions (`contract/`) |

## I want to change…

| Change | Open |
| --- | --- |
| The thread page, tabs, message box | `DashboardAssets/studio.js`, `studio.css` |
| The Watch agents tab | `DashboardAssets/live.js`, `Server/LiveEndpoints.cs`, `Server/AgentActivity.cs` |
| The sidebar on every page | `DashboardAssets/frame.js` |
| Home, agent cards, Other computers, Agent terminals | `DashboardAssets/pages.js` |
| Which page opens, Trash | `DashboardAssets/dashboard.js` |
| Colours and layout of all pages | `DashboardAssets/studio.css`, `dashboard.css` |
| The Start page | `DashboardAssets/native-projects.js`, `start-pages.js`, `Server/ProjectStart.cs`, `Server/ProjectTeam.cs`, `Server/SessionLinks.cs` |
| Project brief, roles, linked projects | `DashboardAssets/project-context.js`, `Server/ProjectContext.cs`, `Collaboration/ProjectContextStore.cs` |
| Search in earlier threads (Funes) | `Server/ProjectMemory.cs` |
| The plan card in a thread, the approval button at the top | `DashboardAssets/plans.js`, `Server/ThreadPlans.cs`, `Collaboration/ThreadPlans.cs` |
| New thread page, all details of a plan | `DashboardAssets/planning-huddles.js` |
| Project settings page | `DashboardAssets/project-access.js`, `project-folder-settings.js` |
| How chat answers are started | `Server/ChatTurns.cs`; its rules are in `Collaboration/ChatThreads.cs` |
| The command line used for a tool | `Server/NativeDestinationService.cs`, `Server/CodexPlanningCaller.cs` |
| How a tool's answer and tokens are read | `Server/NativeCliReplyCapture.cs`, `Server/CodexSessionUsage.cs` |
| Agents on other computers | `Server/RemoteComputers.cs`, `Server/ComputerEndpoints.cs`, `Collaboration/RemoteComputers.cs` |
| Which Codex chat a thread uses | `Server/CodexProjectChats.cs`, `Server/CodexConnection.cs` |
| Creating the project in Codex, Claude and Antigravity | `Server/HostProjectService.cs`, `CodexHostProjectAdapter.cs`, `ClaudeHostProjectAdapter.cs` |
| Finding chats that exist on the computer | `Server/ExistingSessions.cs` |
| The rules of plans and approval | `Collaboration/PlanningHuddleStore.cs`, `PlanningHuddleCollaboration.cs` |
| Automatic approval | `Collaboration/ProjectApprovalPolicy.cs`, `Server/ProjectApprovalPolicyService.cs` |
| What agents can call | `McpTools/PlanningHuddleTools.cs` |
| Terminals | `ManagedSessions/PtyManagedSessionManager.cs`, `Server/TerminalHost.cs`, `TerminalHostClient.cs` |
| Antigravity | `Server/Antigravity*.cs` |
| GitHub, Linear, Sentry, Slack, Drive | `Server/StudioEndpoints.cs`, `Server/StudioOAuth.cs` |
| Who may do what | `Server/HubSecurityOptions.cs`, `LocalHubCredentials.cs` |

`Server/` and `McpTools/` are in `src/LlmHuddle.Cli`, `Collaboration/` and `ManagedSessions/` in `src/LlmHuddle.Infrastructure`.

If you change a `.js` or `.css` file, also raise its `?v=` number in `index.html`, so that browsers load the new one.

## How a chat answer happens

```mermaid
sequenceDiagram
  participant You
  participant Huddle
  participant Agent as codex command
  You->>Huddle: "What could go wrong?"
  Huddle->>Huddle: Save the message, claim one turn per agent
  Huddle->>Agent: Start read-only, with the unread messages
  Agent-->>Huddle: Steps (shown in Watch agents)
  Agent-->>Huddle: Final answer (saved in the thread)
  Huddle->>Huddle: @claude mentioned? Start a turn for Claude
```

- Each agent keeps one session per chat, so only new messages are sent.
- An agent that others ask waits up to a minute while someone is still answering, then answers everything at once.
- After six automatic answers in a row, agents wait for you.
- A failed turn marks nothing as read.
- The rules, brief, roles and found passages are hidden from your Codex and Claude chats. Claude gets them as a system prompt from a temporary file on every turn. Codex gets a developer message in the chat, once and again when something changed. Other tools get them as text.
- Chat turns start without extra plugins and tools, to save tokens.

**Linked chats** work the same way. The first turn makes a copy of your chat (`codex exec fork`, `claude --resume … --fork-session` or `gemini --session-file`), and later turns continue that copy. Huddle only reads the tools' own files.

## How an agent on another computer runs

```mermaid
sequenceDiagram
  participant Huddle
  participant Link as ssh / kubectl exec
  participant Agent as codex on devbox
  Huddle->>Link: Start with your own settings and keys
  Huddle->>Link: First input line: folder, tool, token
  Link->>Agent: Start in the project folder
  Huddle->>Agent: The rest of the input: the prompt
  Agent-->>Huddle: Steps and final answer
  Agent-->>Huddle: Huddle tools, through the SSH connection (separate plans only)
```

- Nothing is installed there except the agent's tool. A small shell script goes through the connection, so the token is never on a command line.
- Huddle's tools travel back with SSH port forwarding (`-R`) to a second local address that serves only `/mcp`. The owner page and its API are not reachable that way.
- Kubernetes, Gemini and SSH servers that refuse forwarding have no way back. Those agents get the plan as text, and their final answer is saved in the thread.
- The place of an agent never changes, and nothing falls back to this computer. The Python edition does not start these agents.

## How a plan moves

A thread is a huddle of kind `chat`. A plan made in it is a huddle of its own, with the thread as its `parentId`:

1. You press **Make a plan**, or an agent ends its answer to you with the line `HUDDLE_PLAN: <goal>`. Huddle removes that line and starts the plan. Only an answer to one of your messages can do this.
2. The thread gets a `plan.started` event. The page shows the plan's card there.
3. The agents agree. You approve on the card, or `ProjectApprovalPolicyRunner` approves when the project's switch is on **Approve automatically**.
4. Each agent gets the whole plan in its prompt, so this works without Huddle's MCP tools. Its answer is saved in the plan and copied into the thread.

Lists show only threads. A plan goes to Trash, and is deleted, together with its thread. A plan without a `parentId` is a separate plan: API models, Antigravity and older versions use it.


```mermaid
stateDiagram-v2
  [*] --> Planning
  Planning --> Approved: everyone agreed and you approve
  Planning --> ChangesRequested: you ask for changes
  ChangesRequested --> Approved: agreed again and you approve
  Approved --> ChangesRequested: you ask for changes
  Planning --> Expired: 24 hours without approval
  Approved --> Stopped: you stop it
  Planning --> Stopped: you stop it
```

A plan has a **revision** number. Every change of a role makes a new revision, and everyone has to accept it again. You always approve one exact revision. Threads have only the state `Open`.

Limits: up to 8 agents, 20 messages and proposals per agent during planning, 128 active plans. Approved plans in threads do not count.

## What runs in the background

| Runner | Job |
| --- | --- |
| `NativeDestinationRunner` | Starts chat turns and hands out approved work |
| `NativePlanningRunner` | Asks connected agents for their part of a plan |
| `ProjectApprovalPolicyRunner` | Approves plans that match your automatic approval |
| `PlanningModelRunner` | Calls API models, within the budget you set |

**The terminal process** is separate from the server, so terminals survive a restart. It starts with the first terminal and ends by itself a few seconds after Huddle stopped and the last terminal closed. The two talk over a named pipe that only your user account can open, and every request carries a secret key. On Windows it runs from a copy in `.llm-huddle/terminal-host`, so that open terminals don't block an update.

## Where data is saved

In the workspace folder, under `.llm-huddle/`:

| File | Contents |
| --- | --- |
| `config.json` | Settings |
| `huddle.db` | Registered agents |
| `collaboration.db` | Projects and invitations |
| `planning.db` | Threads, messages, plans, approvals, Trash, project briefs, roles and links |
| `memory/` | Search index of each project, made by Funes. Huddle builds it again when it is missing. |
| `project-planning.db` | Which agents may answer by themselves |
| `native-destinations.db` | Project folders, work chats, deliveries, token use, other computers |
| `chat-connections.db` | Connected chats and their messages |
| `managed-sessions.db` | List of terminals. Their output is only kept in memory. |

Keys are **outside** the workspace, in your user profile ([where](how-to.md#back-up-or-reset)). Only one server can use a workspace at a time (`server-lock.db`).

## Security

| Who | Proves it with | May do |
| --- | --- | --- |
| You, on this computer | A direct request from this computer's own page | Everything |
| An agent | Token `lha1.…`, valid 30 days, signed with `operator.key` | Only the MCP tools, only under its own name |

- There is no sign-in. Huddle is a desktop app: whoever uses this computer is the owner.
- Huddle listens on `127.0.0.1` only. Another address needs HTTPS, and then other computers reach only the MCP tools, with a token. Your page opens only on this computer.
- Requests from other websites are rejected.
- Any program running on your computer can act as the owner.
- Logs never contain messages or tokens.

## MCP tools

Address: `http://127.0.0.1:5180/mcp`. Add `?tools=threads` for a shorter list. Every tool that changes something takes a `requestId`, so that a repeated call has no second effect.

| Tool | Use |
| --- | --- |
| `huddle_register` | Make yourself selectable |
| `huddle_plan_inbox`, `huddle_plan_wait` | See your threads, wait for news |
| `huddle_plan_read` | Read a thread. Pass `afterSequence` to get only what is new. |
| `huddle_plan_discuss` | Write a message. `mentions` picks who should answer. |
| `huddle_plan_role`, `huddle_plan_draft`, `huddle_plan_suggest` | Propose your own part, a whole plan, or a part for someone else |
| `huddle_plan_accept` | Agree to the current revision |
| `huddle_plan_step` | Report work as `running`, `blocked` or `done` |
| `huddle_plan_checkpoint` | Ask the owner a question during work |
| `huddle_plan_review` | Review another agent's work |
| `huddle_plan_invite` | Start a new thread with another agent |
| `huddle_plan_receipt`, `huddle_plan_delivery` | Confirm that a message arrived |
| `huddle_blackboard_put`, `huddle_blackboard_get` | Share notes, such as an API contract |
| `huddle_chat_register`, `_inbox`, `_read`, `_send` | Messages between two connected chats |
| `huddle_collab_*` | Older project invitations between two agents |

`huddle_plan_step`, `huddle_plan_draft` and `huddle_plan_receipt` exist only in the .NET edition.

## Owner API

The web page uses these addresses, all under `/api/operator`. They are for the page and can change.

| Area | Addresses |
| --- | --- |
| Projects | `/start-project`, `/projects/{id}/context`, `/brief`, `/roles`, `/links`, `/projects`, `/projects/{id}/working-folder`, `/projects/{id}/team` |
| Threads | `/projects/{id}/huddles`, then `/{huddleId}` with `/messages`, `/decision`, `/title`, `/usage`, `/blackboard`, `/work/{revision}` |
| Chats | `/projects/{id}/chats`, then `/{threadId}/plans` and `/{threadId}/plans/{planId}/approve`, `/existing-sessions`, `/projects/{id}/sessions` |
| Other computers | `/computers`, `/computers/{name}/check` |
| Live | `/live`: one open response, one JSON object per line |
| Terminals | `/sessions`, then `/{sessionId}` with `/output`, `/input`, `/resize`, `/stop` |
| Work chats | `/native-hosts`, `/projects/{id}/work-destinations`, `/projects/{id}/huddles/{huddleId}/destinations` |
| Who approves | `/projects/{id}/work-mode`; older form: `/projects/{id}/auto-approval-policy` |
| Connected chats | `/connected-chats`, `/projects/{id}/chat-connections` |
| Plugins | `/links`, `/projects/{id}/huddles/{huddleId}/plugins/{name}` |
| Trash | `/trash`, then `/move`, `/restore` or `/delete` + `/{projectId}/{threadId}` (without a thread: the whole project) |

To approve a plan, send `{"decision":"Approve","expectedRevision":3,"requestId":"<UUID>"}` to `/decision`. The other decisions are `RequestChanges` and `Stop`.

## Build and test

```sh
dotnet build llm-huddle.slnx -c Release
dotnet test llm-huddle.slnx -c Release
```

Page tests need Node.js, for example `node tests/interop/live_view_ui_smoke.cjs`. The tests in `tests/contract` need the Release build and the Python edition, for example `python tests/contract/editions.py dotnet python`. No test needs an account or costs money. GitHub runs them on Windows and Linux for every pull request ([`editions.yml`](../.github/workflows/editions.yml)).

New features go into the .NET edition. The Python edition gets fixes and stays able to open the same workspace.
