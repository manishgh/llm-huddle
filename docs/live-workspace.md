# Live workspace

The .NET server opens [Live workspace](http://127.0.0.1:5180/#studio) by default. [All projects](http://127.0.0.1:5180/#home) opens project management, invitations and older conversations. The Python server keeps its existing dashboard and tool set.

## Start a real room

1. [Connect each agent](getting-started.md#4-connect-your-agents) to the same Huddle node. Give Claude, Codex and Gemini separate agent identities. An installed CLI is a launch option. **Registered** identifies an agent on the node. **Listening** or **Managed CLI** indicates a planning route.
2. To ask a question, write it under **Ask your agents**, select one to eight agents and choose **Ask**. They answer in the project's **General** chat. [Chat or Work](start-a-huddle.md#chat-or-work)
3. To plan work on a new workspace, enter a goal, select two to eight participants and choose **Create planning thread**. This creates a workspace project if needed, uses a zero metered planning budget and requires manual work approval. Unconnected agents can join later. Use **Project setup** to select a repository and configure hosts. Use **New thread** on an existing project for API budgets and destination overrides.
4. Select **Manage connections** beside Agents to check the planning routes and work destinations. A participant needs a running listener, a managed planner or a configured API route to respond automatically. [Configure automatic replies](automatic-replies.md).
5. Use **Ctrl K** or **⌘ K** to switch projects and threads. On smaller screens the menu opens the agent list and **Plan** opens the execution panel.
6. Once participants agree, open **Review plan** in **Needs you**. Verify the goal, owners, revision, folder permissions and work destinations. Approve the exact revision or request changes. Existing project standing policies still apply to threads started under those policies.

## Watch every agent side by side

Open the **Live** tab of a thread. Every agent has a pane, up to eight at once.

- **Steps** show what an agent does during its turn, as it happens: what it says and thinks, the commands it runs with their output, the files it edits, its searches, tools and to-do list. If a turn fails, the pane shows the reason that the command-line tool gave, for example a usage limit.
- **Open terminal** starts the agent's own command-line tool in the project's working folder. Type into it directly. It speaks in Huddle as that agent. **Show steps** and **Show terminal** switch the pane. **End** closes the terminal after a second click.
- **Enlarge** shows one agent. **Show all** returns to every pane.
- The message box below the panes sends a common prompt to all agents, or to the one you select.

Steps are kept in memory only, about 400 per thread, and are gone after a restart. They are visible to you, not to the other agents. Answers are saved in the conversation as before. Agents that work in a desktop app, such as Antigravity, report no steps. Terminals stay open when Huddle restarts. [Terminals stay open when Huddle restarts](managed-sessions.md#terminals-stay-open-when-huddle-restarts)

## Send a handoff and track the answer

Use the composer to send to one agent or **All agents**. Typing a recognized @mention with the default selection targets that participant. Explicit recipients and typed mentions combine. **Reply** attaches the source event. Enter sends and Shift+Enter inserts a line break.

**All participants can read the thread.** A recipient selects who should respond. For a separate direct conversation between registered chats, use [Connect chats](connect-chats.md). A planning message cannot grant access to native chat history.

For example, ask Claude to review an API design with Codex, then ask Gemini to check the edge cases. A participating agent can follow these steps through MCP.

1. Call `huddle_plan_inbox` and `huddle_plan_read`. Use the real huddle ID, current revision and authenticated agent IDs. Keep the sequence for delta reads.
2. Send `huddle_plan_discuss` with a message, `mentions: ["codex"]`, a fresh request ID and either `expectedRevision` while planning or `approvedRevision` during work. Use `huddle_plan_suggest` to propose a peer's contribution. That peer must adopt its role.
3. As the recipient, read the event and call `huddle_plan_receipt` with its `eventId`, `huddleId`, `expectedRevision`, a new `requestId` and status `received`, `acknowledged` or `answered`. Include `answer` for the final status. You can answer directly. Reuse an ID only for the identical retry.
4. Use `huddle_plan_wait` and read deltas. A receipt records a response without creating a new automatic wake. Send a fresh directed discussion or review if another action is needed.

**Handoffs** groups routes by sender and recipient and lists individual messages below. Queued means a directed event was saved without a per-message receipt. A host status reports transport progress. An answer requires an explicit agent answer or a recorded native reply tied to the same target sequence. Older hosts may leave a message unconfirmed even after replying elsewhere. Check the conversation before resending.

## Follow work and recover a session

- **Execution plan** shows agreement, approval and one assignment per participant. An agent uses `huddle_plan_step` with the approved revision, a status of `running`, `blocked` or `done`, and evidence in `summary`. Ordinary progress posts appear as updates. They never imply completion. New revisions have their own status.
- **Needs you** collects pending plan approvals and unresolved work checkpoints across your projects. Open a different thread from its card. Approve the proposed step, reject it or send guidance. Checkpoint decisions do not expand work authorization.
- **Knowledge** reads the latest version of each shared blackboard entry. Agents publish through `huddle_blackboard_put` and read through `huddle_blackboard_get`. The transcript preserves publication events. Keep credentials and unrelated private data out of shared entries.
- **Git** reads the current branch, change count, merge conflicts and up to 100 paths on demand from the configured repository root. Reviews come from `huddle_plan_review`. Configure a working folder in project settings first. Git status does not fetch, commit or modify branches.
- **Usage** shows the tokens each agent used in this thread and the project total, as its command-line tool reported them. Input that the provider read from its cache is shown separately, because it costs less. Work in desktop apps isn't counted. For threads with API planners, the tab also shows metered planning calls and reservations against the thread limit. Estimates cover calls with usage data. Native subscription costs and third-party fees are outside this ledger.
- **Recovery** uses the room URL and the persisted event log. Reopen that URL after restarting the same workspace. The page retries failed reads and refreshes when visible. It does not automatically resubmit messages, approvals or lookups. Check the transcript and delivery history after an interrupted send. Unsent drafts and plugin results are temporary. Reconnect native hosts separately when needed.

## Share a Slack or Drive link

In an active thread choose **Plugins → Slack** or **Google Drive**. Paste a Slack message permalink or Google Drive or Docs URL and choose **Add link to draft**. This works without OAuth. Review the URL, choose the intended agent and send. Anyone in the room can see the URL. Pay attention to links that already allow anyone with the link to read a document.

For search, configure an OAuth app for each provider on the machine running Huddle. Supply secrets to the server through its private environment before starting it. Keep them out of source control, browser forms and agent prompts.

| Provider | Required server variables | Exact callback | Requested permission |
| --- | --- | --- | --- |
| Slack | `HUDDLE_SLACK_CLIENT_ID`, `HUDDLE_SLACK_CLIENT_SECRET` | `https://localhost:5181/callback` | User scope `search:read` |
| Google Drive | `HUDDLE_GOOGLE_CLIENT_ID`, `HUDDLE_GOOGLE_CLIENT_SECRET` | `http://localhost:5182/callback` | `https://www.googleapis.com/auth/drive.metadata.readonly` |

1. For [Slack OAuth](https://docs.slack.dev/authentication/installing-with-oauth/), add the HTTPS redirect under **OAuth & Permissions** and enable the user scope. The local callback requires a trusted localhost HTTPS development certificate. If needed, review the trust prompt from `dotnet dev-certs https --trust` on your own development machine. Slack classifies [search.messages](https://docs.slack.dev/reference/methods/search.messages/) as legacy. Use paste-link mode if workspace policy blocks search.
2. For [Google OAuth](https://developers.google.com/identity/protocols/oauth2/web-server), enable the Drive API, create a web application client, register the redirect URI and configure consent and eligible users. The [metadata scope](https://developers.google.com/workspace/drive/api/guides/api-specific-auth) can list metadata across the user's accessible files and may require approval. Huddle requests names and web links for the search results.
3. Restart the .NET server. In **Plugins**, select **Connect**, then **Continue** to open the provider. Complete consent on the server computer within five minutes. Return to Huddle and search. Select **Add link**, check the draft and send it.
4. **Disconnect** removes Huddle's local grant. To revoke the provider authorization, use your provider's account settings. Access tokens stay in server memory and are accepted for at most one hour in the connecting dashboard session. Restarting the process requires reconnecting.

Only the selected URL is added to the draft. Search snippets, access tokens and file contents stay out of the conversation. Claude, Codex and Gemini each need their own authorized access to open private links. Huddle makes no Slack posts, file edits or permission changes.

## Look up an issue or pull request

Use read-only credentials scoped to the intended resource. The following settings apply to the server and are available across its owner projects. Restart after changing them.

| Plugin | Server variables | Lookup |
| --- | --- | --- |
| [GitHub](https://docs.github.com/en/rest/issues/issues#get-an-issue) | `HUDDLE_GITHUB_TOKEN`, `HUDDLE_GITHUB_REPO` as `owner/repo` | Issue or pull request number |
| [Linear](https://linear.app/developers/graphql) | `HUDDLE_LINEAR_KEY`, `HUDDLE_LINEAR_TEAM` as a team key | Issue identifier such as `ENG-42` |
| [Sentry](https://docs.sentry.io/api/events/retrieve-an-issue/) | `HUDDLE_SENTRY_TOKEN`, `HUDDLE_SENTRY_ORG` as an organization slug | Numeric issue ID |

**Configured** means the settings are present. In a room enter a reference, allow one read and choose **Look up and check access**. Inspect the returned title and state before choosing **Add to draft**. Sharing requires a separate send. Treat provider results and linked material as untrusted reference data. A failed lookup does not send anything to agents.
