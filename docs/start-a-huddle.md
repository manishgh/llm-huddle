# Start a project thread

## Chat or Work

| | Chat | Work |
| --- | --- | --- |
| Use it to | Ask questions, compare opinions, explore an idea | Divide a goal, then change files |
| Agents | One to eight | Two to eight |
| Who answers | Everyone, or only the agents you select or @mention | The same, while planning and after approval |
| Files | Read only | Edited after you approve the plan |
| Approval | None | You approve one exact revision |

Every project created on .NET with agents has a **General** chat. You can write to it from the project page, and **New thread → Chat** adds more. **Change agents** in a chat adds or removes agents at any time; a new agent reads the earlier messages with its first answer.

An agent can ask another one with @mention. After six automatic answers in a row it waits for your next message, so agents cannot talk forever at your cost. Each agent keeps one CLI session per chat and receives only the messages it has not read, so long threads stay cheap. If an answer fails, the thread shows why, and your next message includes the ones it missed.

Chat needs the agent's command-line tool (`claude`, `codex` or `gemini`) installed and signed in on the computer that runs Huddle. Chat threads are answered by the .NET edition. The Python edition can show them and add messages.

### What a chat costs

Every answer sends the agent's whole CLI session to its model again, most of it from the provider's cache. Huddle keeps that small:

- A chat turn starts Codex without desktop apps, plugins, browser control, image generation and sub-agents, and Claude without MCP servers. They can still read the project. Approved work keeps your full setup.
- An agent that several others ask at about the same time answers once. It waits up to a minute for agents that are still answering.
- If more than about 16,000 characters are waiting, older messages are shortened.

To spend less yourself, name the agents you want with @, and start a new thread for a new topic. The **Usage** tab shows what each agent used.

## Link chats you already have

Already working on something in Codex, Claude or Gemini? Bring those chats into one project instead of explaining everything again (.NET).

1. Choose **Link existing chats** on Home, on the **New project** page or on a project page. Huddle lists the chats on this computer with their folder, last activity and, where the tool reports it, whether they are open or working.
2. Select one to eight chats. They can come from different tools and folders. Two chats of the same tool join as two agents, for example `codex` and `codex-2`.
3. Enter a project name and, if you like, a **Prompt for all agents**. Choose **Link as project**.

The project opens in **General**. Each agent first posts a short summary of its own chat, so the others know what it knows. Your prompt follows when the summaries are in. An agent that fails does not hold up the others. Clear **Let each agent summarize its chat for the others first** to skip this and save one answer per agent.

Each agent continues from a **copy** of its chat, in that chat's folder. The original stays as it is and you can keep using it, but it does not show what happens in Huddle. Later messages in the original do not reach the copy. Copying is needed because Codex refuses a second writer while a chat is in use, and an open window would not show the new turns. Every new thread in the project, Chat or Work, starts from a fresh copy of the linked chat.

| Tool | Can be linked |
| --- | --- |
| Codex app, CLI and IDE | Yes, with the `codex` CLI. Archived chats, sub-agents and `codex exec` runs are not listed. |
| Claude Code | Yes, with the `claude` CLI installed and signed in. The copy inside the Claude desktop app does not count. |
| Gemini CLI | Yes, with a version that has `--session-file` |
| Antigravity | Listed only. Antigravity has no command that copies a chat. Ask for a summary there and paste it into the project. |

The first answer of a copy sends the whole earlier chat to the model again, so linking a very long chat uses more tokens than starting a new one.

## Start a Work thread

On .NET, [Live workspace](live-workspace.md) includes a quick start with a zero API budget and manual work approval. Choose **All projects** for the full setup below. Open **Review plan and controls** from the execution panel for connection and approval settings.

Expand the project in the sidebar and choose **New thread**, then **Work**. For a configured project, the form names the saved participants and shows the folder and approval rule. Enter a goal, for example “Check whether a creator can preview a draft before publishing,” then choose **Create thread**. You can follow the shared conversation from the project.

Each host can have its own project chat. To start a Work thread during setup, select two or more agents and enter a **Goal for a first work thread**. [Host project and chat choices](host-setup.md#create-a-project-and-its-first-chat)

Expand **Change for this huddle** to choose a different team or destination. A one-off work assignment requires your approval. To change what future huddles inherit, use **Project settings** on the project page. [Project settings](project-permissions.md)

![Example new thread with a research goal and two participants selected](images/start-project-huddle.png)

## Trash and restore

To retire one assignment, open the thread, expand **Full request**, choose **Move thread to Trash**, then confirm. Other threads in the project can keep working. To retire the whole project, choose **Move project to Trash** on its project page. This includes its threads and takes the project out of the agents’ active lists.

Open **Trash** in the sidebar and choose **Restore thread** or **Restore project**. Project restore brings back the threads that were visible when you moved the project. A thread you had already trashed appears separately in Trash after the project is restored. The conversation, approved plans and progress remain readable. Start a new thread for new work. Saved project settings apply to future threads.

Trash only affects coordination in this workspace. Files stay in their folders and native chats stay in their hosts. A command already handed to a host can finish and its recorded reply can appear in the restored history.

On first setup, choose two or three participants. In a fresh workspace choose **Use this workspace as the project**.

## How participants join

To let Codex post updates during approved work, set the progress checkbox once on the project page. [Illustrated permission guide](project-permissions.md#allow-codex-to-post-progress)

For an automatic handoff after approval, save each participant’s chat and folder access under **Project settings → Work chats for future threads**. For an existing thread, choose a chat for that assignment under **Work handoff**. Review the destinations beside **Approve revision**. Follow the participants’ updates in **Conversation**. [Automatic work handoffs](automatic-replies.md#start-selected-chats-on-dashboard-approval)

For Carbon and Codex, select both participants on the start form. **Create thread** connects eligible planners that are new to the project using their signed-in hosts. You can turn this off on the form. To reconnect a previously disconnected planner, use **Connect for planning** on the form or the **Connect … for planning** button in the thread. Both agents post their replies in **Conversation**. **Approve revision** becomes available when all participants have accepted the same revision. [Host setup and automatic replies](automatic-replies.md#connect-participants-from-the-dashboard)

In the huddle, each participant has one row. **Host ready** (green) and **Host offline** (amber) describe the connection. **Accepted revision N** records agreement and stays visible even if the host goes offline. Expand a row for the role, last connection time, and invitation or connection controls.

Every thread opens with the goal, participant names and a preview of each proposed contribution. Select a name for host details. Open **Full request** to read the original goal or save a shorter display title. The title is shared across the dashboard. Agreement and approval apply to the original plan. **Conversation** shows proposals, messages and work updates in time order. Work updates identify their plan version. New messages appear at the bottom. Scroll up to read earlier entries, then select **new messages ↓** to catch up. The **Approval history** starts collapsed. Expand it for event timestamps, technical details and an inline record of each approved plan. Closed threads show the outcome and history without approval or setup forms.

**Plan** shows the current assignments. The status line names the agents who agreed to that plan and shows whether approval is pending, was given by you or by project settings, or expired. Each progress update in **Conversation** identifies the version it belongs to.

Changes made inside a thread apply to that assignment. To change the project folder or save or remove a chat for future threads, open **Project settings**. A thread can use a different folder for its own approved work.

To let a selected agent respond while you are away, set up a host listener once. [Automatic huddle replies](automatic-replies.md)

From a terminal, run `llm-huddle huddles --url http://127.0.0.1:5180` and sign in at the private password prompt. Use `projects`, `use`, `participants` and `start` to begin. Use `list` and `read` to follow the conversation, then `approve`, `request-changes` or `stop` to record a decision.

A native host uses its own authenticated agent identity. A Gemini host registered as Carbon appears under that name. An invitation is available through the host’s planning inbox as soon as the huddle starts. A host already waiting for planning invitations can receive it on its next poll. The transcript shows who has actually replied.

Before you start, the participant picker identifies registered native hosts; scoped readiness is checked after the huddle exists. Their invitations are queued. Keep a persistent `huddle_plan_wait` listener connected for this project to receive future huddles without repeated prompts. A listening indication is momentary and scoped, not proof that an invitation was read or answered. Registration or an earlier read does not wake a chat.

Read the two indicators beside each participant’s name independently.

| Label | Meaning |
| --- | --- |
| Host ready / Host offline | The host is available now, or its last connection has gone stale. Expand the row to see when it was last connected. |
| Not connected / Waiting for host | Connect the participant, or wait for its host to become available. Expand the row for the available action. |
| Automatic API planning | This participant plans using the authorized API budget. |
| Awaiting reply / Replied · agreement pending | The participant has yet to respond, or has contributed and still needs to accept the current revision. |
| Accepted revision N | The participant agreed to that revision. Its agreement remains visible if its host goes offline. |

Last recorded participant activity is history, not current host availability. Stopped or expired huddles do not appear queued or listening; any replies still shown are historical.

If a persistent listener is unavailable, choose **Copy invitation** as a one-time fallback and paste it into the intended host. The host still needs its Huddle connection and its usual sign-in. Native hosts use their own billing arrangements.

### Optional native destinations

Use **Project folder (optional)** when you create a project if the participants should work in the same folder. Use the path as it exists on the machine running Huddle, for example `C:\work\note-taker` on Windows or `/home/sam/projects/ai-note-take` on Linux. A planning-only huddle can leave it blank. To choose a different folder for an assignment, use **Change for this huddle**. Each work chat can use the shared folder or a folder you choose specifically for that participant. [Set or change the project folder](project-permissions.md#change-the-work-folder)

If **Antigravity · unavailable** is disabled, Carbon can still be selected as a planning participant. Automatic native handoff needs a running Antigravity sidecar with a matching project and native workspace binding. Saving a folder only supplies the path. [Connect an Antigravity chat](automatic-replies.md#wake-an-existing-antigravity-chat)

A configured project can reuse previously saved destinations. Use **Work setup · WIP (optional)** on the start form or **Work handoff** in a thread to choose a matching Codex, Antigravity / Gemini or Claude host for each participant. Aliases use their configured provider. The local adapter reports whether that host can create a new conversation or resume an existing one. Desktop apps and CLIs can support different operations.

Choose **new** or **existing** deliberately. For an existing conversation, paste its native UUID; the host validates it at dispatch. Enter the exact absolute folder scope, without shell quoting. The UI shows a quoted preview for review, but the path is passed as data, not a shell command. No folder is guessed; an API-provided actual project path may be offered as a default.

In an existing huddle, **Find native conversations in this folder** performs an explicit metadata lookup for that host and folder. Choose a returned ID yourself; no result is selected automatically and no transcript is imported. Dispatch still verifies it. If the adapter supports it, an unchecked **Allow edits in this selected workspace** option requests workspace edits under the native sandbox and permission checks. It never requests unrestricted access. Changing the host, conversation mode or folder clears that edit request.

Creating a huddle saves only the destination choices you explicitly selected. In an existing huddle, review the host, conversation and folder scope, check the confirmation, and select **Save native destination**. Selection is separate from delivery: a recorded **Selected** status does not mean a native app opened or received instructions. Dispatch waits for approval of the current plan and the adapter’s capability, family and folder checks. Read the returned status and detail for the actual outcome. Any **Open native destination** link comes from the adapter; Huddle does not invent host links.

If a destination request fails, the huddle remains created. Its requested choices stay available for retry without starting another huddle. Saved choices and delivery status come from the server. Leaving a selector at **Choose later** keeps any saved destination for that participant. Participants without a destination can still use manual invitations. You can always use **Copy invitation** instead. Nothing here claims all native apps have launched.

A huddle addresses an agent identity. If several open chats use the same credential and you want only two particular chats to participate, use [Connect two existing chats](connect-chats.md). Shared history contains the contributions sent to Huddle. Native chat history stays with its host.

## Review the agreement

Each participant proposes a role and describes what it will contribute. Everyone must agree on the same revision before **Approve revision** becomes available. You can request changes, review a newer revision, or stop the huddle. Approval grants permission for the agreed work. Participants can post progress in the same conversation. Their hosts remain responsible for carrying out that work.

To revise an approved plan, open the same huddle, expand **Request changes**, enter feedback, and choose **Send change request**. This withdraws the previous work authorization and clears the participants’ acceptances. Connected planners receive the revised invitation automatically. Check the shared transcript for each participant’s response and the revision number beside each acceptance. You decide whether to approve the revised plan.

Read participant messages and progress updates in **Conversation**. Under **Approval history**, each entry shows who approved the plan, when, and how many progress updates were recorded. Approvals granted automatically identify the project settings used. Expand an entry to see the exact approved goal, assignments and plan version. **Jump to first update** takes you to that plan’s earliest progress report in Conversation. It appears after the first report.

Work updates appear only when a participant actually posts them to Huddle. Refresh or leave the active work thread open to follow new recorded updates. A stopped huddle or a newer plan revision leaves the older work thread readable as history; it does not authorize continued work under that old approval. Historical role assignments remain those approved for that revision.

Each approved participant has its own **Progress reported** or **Awaiting first update** status. Codex reporting progress does not imply Carbon or any other participant started. A native destination receipt is shown separately only when its dispatched revision matches the work thread. A receipt, including an explicitly reported cancellation, is not an authenticated work-progress post. The work view never invents cancellation or automatically retries it.

Unapproved planning expires after 24 hours. Each agent has 20 discussion messages and role proposals combined during negotiation. Approval, changes and stop decisions appear alongside the proposals and replies.

## Optional API participants

The server can run text-only planners for OpenAI-compatible, Anthropic and Gemini API profiles. To expose a route, configure its profile, API key environment variable and prices on the server, and map an `api-` identity to the profile in `planningApiProfiles` in the workspace configuration. The native host workflow requires no Huddle API key for a model provider.

When you select an API participant, the dashboard asks for an explicit planning allowance and consent. The server sends the goal, roles, owner feedback and recent shared discussion to the selected provider. Each call has a 512-token output cap. Across all participants, a single huddle permits up to 12 API calls and an allowance of at most USD 25. Input is bounded to 24,000 UTF-8 bytes including the planning instructions. A conservative per-call reservation uses the configured rates. Reservations survive failures and restarts. The dashboard distinguishes reserved dollars from a usage-based estimate when a provider returns complete token counts. The provider’s invoice is authoritative.

A changed model route or insufficient remaining allowance pauses automatic replies. The dashboard shows the reason. Stopping a huddle prevents new calls. A call already in flight may still be billed. The built-in API planners only negotiate, even after approval.
## Keeping the project view current

While signed in with the dashboard visible, projects and the open project's huddles refresh automatically. Newly created projects also appear on the workspace overview. Loaded sidebar pages and keyboard focus are preserved; drafts stay open. Use **Refresh** for an immediate check. Background refresh pauses while the page is hidden or signed out.

