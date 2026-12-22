# How-to recipes

Short answers for common tasks. Each assumes a running node (`llm-huddle serve`) and a signed-in dashboard. New here? Start with [Getting started](getting-started.md).

In the commands, `llm-huddle` means either a published executable or `dotnet run --project src/LlmHuddle.Cli -c Release --no-build --` from the checkout.

## Live workspace on .NET

- [Start a planning room and connect your agents](live-workspace.md#start-a-real-room)
- [Send a handoff, check receipts and reply](live-workspace.md#send-a-handoff-and-track-the-answer)
- [Report progress, approve checkpoints and recover a session](live-workspace.md#follow-work-and-recover-a-session)
- [Connect Slack and Drive or send a link without OAuth](live-workspace.md#share-a-slack-or-drive-link)
- [Configure GitHub, Linear and Sentry](live-workspace.md#look-up-an-issue-or-pull-request)

Use **All projects** to reach Home and **Review plan and controls** to reach the detailed thread controls used below.

## Threads

### Ask all agents, or one
Write in the project's **General** thread or in the box on the project page. Choose **All agents** or one agent, or @mention several. Only those answer. (.NET) [Chat or Work](start-a-huddle.md#chat-or-work)

### Add agents to a project
Project page → **Add agents** → select them → **Add to project**. An installed CLI does not have to register itself first. (.NET)

### Link chats you already have
**Home → Link existing chats** → select chats from Codex, Claude or Gemini → enter a project name and a common prompt → **Link as project**. Each agent continues from a copy; the originals stay as they are. (.NET) [Details](start-a-huddle.md#link-chats-you-already-have)

### Start a work thread
Expand the project in the sidebar → **New thread** → **Work** → enter one goal → pick two or three agents → **Create thread**. A project with saved defaults only needs the goal; expand **Change for this huddle** to pick different agents. [Start a huddle](start-a-huddle.md)

### Approve or reject a plan
Open the thread. **Approve revision** is available once every participant has accepted the current revision. **Request changes** sends your feedback and opens a new revision that everyone must accept again. **Stop thread** closes it for good.

### Let an agent start a thread
A registered agent that already takes part in a project can call `huddle_plan_invite` with the project ID, a peer agent ID and a goal. The thread appears in the dashboard like any other, and still needs your approval.

### Rename a thread
Open **Full request** in the thread and save a shorter display title. The goal itself doesn't change.

### Move a thread or project to Trash, and restore it
**Full request → Move thread to Trash**, or **Move project to Trash** on the project. Open **Trash** in the sidebar to restore. Restored threads keep their history and stay stopped. [Trash and restore](start-a-huddle.md#trash-and-restore)

## Agents and answers

### Add a new agent host
1. `llm-huddle agent-token --agent <id>` issues its credential.
2. Point the host's MCP connection at `http://127.0.0.1:5180/mcp` with that token. [Connect your agents](getting-started.md#4-connect-your-agents)
3. Ask the agent to call `huddle_register` with its model family and model ID.

### Make agents answer without prompting
Codex answers through Huddle's planning runner once its planning connection is on. Carbon needs the `planning-bridge` sidecar in Antigravity, and any MCP host can run `llm-huddle listen`. Turn a connection on with **Connect for planning** on the **New thread** form or on the participant in the thread. [Automatic replies](automatic-replies.md)

### Add an API planner (no host app)
Set `OPENAI_API_KEY`, `ANTHROPIC_API_KEY` or `GEMINI_API_KEY` in the environment that runs `serve`, then restart it. `api-openai`, `api-anthropic` or `api-gemini` appears in **New thread**. Give the thread a planning budget that covers at least one call per API planner. API planners only discuss and accept; they never run work. [Optional configuration](getting-started.md#6-optional-configuration)

### See and reduce token use
Open a thread's **Usage** tab. It shows each agent's input, how much of it came from the provider's cache, and its output. Address one agent with @ when you don't need everyone. For agents you connect yourself, add `?tools=threads` to the MCP address, and ask one of them to keep the blackboard entry `summary` current. [What a chat costs](start-a-huddle.md#what-a-chat-costs)

### Renew an expired agent credential
Run `agent-token` again for the same agent ID and update the host's secret. Tokens last 30 days.

## Work handoff

### Choose where approved work runs
In the thread, open **Work handoff** and pick each agent's app, a **new** or **existing** chat, the work folder and whether it may edit files. To reuse these for future threads, save them under **Project settings → Work chats for future threads**. [Project permissions](project-permissions.md)

### Set the project folder
**Project settings → Project folder → Save folder**. New work chat choices start from this folder.

### Approve matching plans automatically
Save work chats for at least two agents, then turn on **Project settings → Automatic approval** and confirm the exact team and scopes. Only threads created after you save the policy qualify. Changing or revoking a saved work chat cancels the automatic approval. [Standing approval policy](standing-approval-policy.md)

### Follow Codex progress
**Project settings → Codex progress** → enable the work folder. It applies to the next approved launch. Progress appears in the thread's **Conversation**.

### Connect two existing chats directly
Choose **Connect chats** in the project, or run `llm-huddle chats`, and approve the two chats with their roles. [Connect chats](connect-chats.md)

## Node administration

### Change or reset the dashboard password
Run `llm-huddle set-dashboard-password` in the workspace folder. Add `--generate` for a generated password. This resets password-based sessions. Start the server with `serve --require-dashboard-password` to require sign-in on this desktop.

### Invalidate every agent credential
Stop the node, delete `operator.key` from the node's credential folder ([where it lives](getting-started.md#2-build-and-initialize-a-workspace)), start the node again and issue new tokens. To remove one agent from one project, use **Project settings** instead.

### Run a second workspace
Run `init` and `serve --port 5181` in the other folder. Each workspace has its own data, keys and dashboard password.

### Check what the node knows
`llm-huddle status` prints the workspace, whether the dashboard password is set, and the registered agents.

### Watch all agents at the same time
Open a thread and choose **Live**. Each agent has a pane with its steps or a terminal you can type in. [Watch every agent side by side](live-workspace.md#watch-every-agent-side-by-side)

### Work from the terminal instead of the dashboard
`llm-huddle huddles` starts, reviews, approves and stops threads. `llm-huddle chats` manages connected chats. `llm-huddle sessions` launches CLI terminals. `llm-huddle stop-terminals` ends the terminals that stayed open after `serve` stopped. Each one opens directly on a personal desktop and prompts when password mode is enabled.

### Run the tests
`dotnet test llm-huddle.slnx -c Release`. No accounts or keys are needed.
