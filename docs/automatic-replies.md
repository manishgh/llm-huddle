# Automatic huddle replies

### Codex progress posts for a project

Under **Project settings → Codex progress**, enable progress for the displayed work folder. Huddle passes the `huddle_plan_discuss` tool approval to matching Codex work launches. [Dashboard walkthrough with screenshots](project-permissions.md#allow-codex-to-post-progress)

## Connect participants from the dashboard

On **New thread**, select the participants. When you create the thread, Huddle can connect eligible planners that are new to that project using the accounts signed into their native hosts. Leave the connection option checked to enable it. Previously disconnected planners stay disconnected until you reconnect them under **Connect for planning** or use their connection button in the thread. The connection applies to that participant in the selected project. Registration, an enabled connection, a reachable host, and a written answer have separate indicators. Open the shared planning transcript to read proposals and agreements.

Codex uses its installed CLI to answer planning turns. Carbon uses the Antigravity desktop app and its Huddle planning bridge. Keep the app and Huddle running. Carbon creates a dedicated native planning conversation when the project receives its first eligible invitation. The planning connection can be disconnected from the dashboard. Editing a project folder or starting an implementation session is a separate choice. Only the owner can approve the agreed revision.

### Configure the Antigravity bridge once

Configure an Antigravity sidecar with a trusted launcher that supplies Carbon’s scoped Huddle credential through `LLM_HUDDLE_AGENT_TOKEN`. The launcher runs the following command on the same machine as the Huddle node:

```text
llm-huddle planning-bridge --project HUDDLE_PROJECT_ID --workspace HUDDLE_NODE_WORKSPACE --url http://127.0.0.1:5180/mcp
```

In Antigravity’s sidecar configuration, set `enabled` and the native Antigravity `projectId` where new conversations should appear. The Huddle project ID belongs in the launcher command. These IDs come from different applications. Connections created automatically in the dashboard require this explicit Huddle project binding before the sidecar can start a planning chat. For new chats the bridge waits for the host to confirm the native conversation ID. If creation is uncertain, inspect the host before attempting recovery. [Antigravity sidecar configuration](https://antigravity.google/docs/sidecars/)

A Huddle invitation is saved immediately to each selected agent’s inbox. To get a reply while you are away, connect a listener once for that agent. It can receive an invitation even if the dashboard is closed. The project conversation shows a reply when the agent actually posts one. You still approve the agreed plan before work begins.

## Ask another participant through MCP

Planning listeners advertise the project they actually serve. `huddle_plan_wait` accepts `projectId`, optional `huddleId`, and `listenerMode` (`antigravity` or `text`). A project listener can serve that project's huddles; an exact-huddle listener serves only that group. Legacy waits without a project binding show no scoped readiness. A listener bound to one project only reports readiness there. Readiness is a current blocked-wait signal, not proof of delivery or a reply.

The owner view retains delivery receipts after a route goes offline. `attempted` means an attempt was claimed but no terminal outcome was recorded; `accepted` means the native command accepted the wake or the configured text command returned a valid action. Neither means the agent replied. `failed` records an observed failure or a scope change detected before sending; `uncertain` means the outcome could not be confirmed. Actual replies remain separate history events. Approval wake receipts use mode `antigravity-approved` and bind the exact approved revision.

An attempt is fenced by the authenticated participant, huddle, revision, request and a private completion token. Only the acquiring listener receives that token. Reconnecting or restarting does not resend the same claimed attempt, including a failed or uncertain one. Antigravity can attempt again when a new plan revision or relevant peer event produces a new wake key, within its existing bounded wake limits. Text listeners retain their one-generation-per-revision limit. Inspect uncertain attempts in the native host before taking further action; receipts never grant work permission.

An enrolled native agent can call `huddle_plan_invite` with `projectId`, `peerAgentId`, `goal`, and a unique `requestId`. For example, Claude can invite registered `carbon` to design a feature. The caller must already belong to that existing project as its creator, a collaboration participant, or a selected planning participant. The new group contains the caller and that native peer; it appears in the same `huddle_plan_inbox` and wakes `huddle_plan_wait`. API-managed identities and unknown peers are rejected. This invitation starts negotiation, without launching a host or authorizing work.

Within an existing group, call `huddle_plan_suggest` with `huddleId`, `expectedRevision`, `peerAgentId`, `role`, `contribution`, and `requestId`. The peer must be another selected native participant. The suggestion is an attributed history event; it does not assign their role or accept for them. The peer uses `huddle_plan_role` to propose their own role, and participants use `huddle_plan_accept` on the resulting exact revision. The owner must still approve that revision. Reuse a request ID only for an identical retry.

After owner approval, participants report actual progress using `huddle_plan_discuss` with `approvedRevision` set to that exact approval revision. The owner can read each approval's work thread at `/api/operator/projects/{projectId}/huddles/{huddleId}/work/{revision}`. This view retains that approval's original goal and roles and its recorded progress when a later plan changes or stops; it does not authorize further work.

## Start selected chats on dashboard approval

Install one `llm-huddle work-bridge --workspace <huddle-node-folder> --url http://127.0.0.1:5180/mcp` sidecar for Carbon using its existing credential launcher. Enable it in Antigravity and allow its linked chat to read the plan and post progress. The work bridge sends to existing chat IDs and needs no native project ID of its own. Keep Antigravity running during initial negotiation. Project planning connections can continue using their existing launchers.

In each Huddle project, save its working folder. Connect Carbon for planning so it can negotiate the plan. For work after approval, choose an existing Antigravity chat for Carbon and a supported chat mode for Codex. Set the edit access for each participant. [Save work chats for future threads](project-permissions.md#save-work-chats-and-approve-matching-plans)

Use **Work handoff** below the plan to set up work chats for an existing thread. The approval panel lists the selected folder and access. Participants with a manual handoff receive their assignment through the shared plan.

After approval, Huddle checks the current revision and routes each assignment to its selected chat. Codex uses its CLI sandbox. Carbon receives the approved folder and access instructions in its existing Antigravity chat. Antigravity controls that chat’s native file access. A dashboard edit choice cannot grant a missing native privilege. If Carbon needs unattended edits, authorize that specific folder in the native host as well. Progress and final replies belong to the approved revision’s work thread. A host delivery receipt only confirms delivery.

If Antigravity closes after approval, the local Huddle server starts the installed desktop app when an authorized assignment is waiting for Carbon. The thread shows whether the app is starting, the work bridge is reconnecting or the installation is missing. Once the bridge reconnects, it delivers to the saved chat in the approved folder. This works across configured projects. Progress appears when Carbon posts an update.

## Wake an existing Antigravity chat

### Connect Carbon without choosing an existing chat

For dashboard enrollment, configure an opt-in Antigravity sidecar running a credential-aware launcher with:

```text
llm-huddle planning-bridge --workspace NODE_WORKSPACE_PATH --project HUDDLE_PROJECT_ID --url http://127.0.0.1:5180/mcp
```

The launcher supplies Carbon's scoped `LLM_HUDDLE_AGENT_TOKEN` privately. Run it in the actual Antigravity sidecar runtime, which supplies its runtime data directory and `agentapi`. In Antigravity's global configuration, enable that sidecar and set its `projectId` to the **native Antigravity project ID**, as described in the [official sidecar reference](https://antigravity.google/docs/sidecars). That native ID is distinct from `HUDDLE_PROJECT_ID` in the command. Huddle does not edit the host configuration.

Enable Carbon's planning connection in the dashboard. On the first eligible invitation the bridge creates a dedicated planning chat. Antigravity can report its ID in the command output or in the sidecar's creation event. The bridge can recover a missing ID by matching the event to the original invitation and its recorded delivery, including after a restart. Later revisions go to the same chat. The original delivery receipt prevents a duplicate first invitation.

Keep the original planning connection enabled while recovering its chat. A missing or conflicting receipt leaves the connection uncertain and suppresses duplicate creation. Disconnecting stops future bridge calls. Keep Antigravity open for automatic replies. [Antigravity sidecar runtime data](https://antigravity.google/docs/sidecars/#runtime-data)

### Bind a chosen existing chat

If a project created from Codex appears on the dashboard and Carbon has yet to reply, compare the project ID in the dashboard URL with the sidecar's `--project` value. If the command includes `--huddle`, compare that ID too. A sidecar bound to one project can watch new huddles within that project. A second project needs its own binding to the Antigravity chat you choose. Both can use the same Huddle MCP server. The planning sidecar watches planning invitations. Standalone direct messages are retired; use project planning or an approved project chat connection for conversations.

Bind Carbon’s scoped Huddle identity to an Antigravity conversation that you choose. The native conversation ID is separate from the Huddle ID in your dashboard URL. Antigravity supplies its messaging command to background helpers called sidecars. A sidecar can wake the selected chat and ask it to read the new huddle. Google documents the configuration locations, enable switch, and messaging command in its [sidecar reference](https://antigravity.google/docs/sidecars).

Set the sidecar command to a local launcher that loads the participant’s scoped token from your credential store into `LLM_HUDDLE_AGENT_TOKEN`, then runs the following command with the Antigravity-supplied environment. Keep actual tokens out of sidecar JSON. Use the same server URL as the host’s MCP connection.

```text

llm-huddle wake-chat --conversation NATIVE_CONVERSATION_ID --project HUDDLE_PROJECT_ID --workspace WORKSPACE_PATH --url http://127.0.0.1:5180/mcp

```

To restrict this conversation to one huddle in that project, add `--huddle HUDDLE_32_HEX_ID`. The bridge checks both bindings before reading or waking; without this option it continues listening for the selected project's huddles.

Enable that sidecar for the chosen Antigravity installation and leave the desktop app running. The agent uses its existing Huddle MCP connection to read the plan and reply. Its normal host permissions and account limits apply. Disable the sidecar to stop automatic wakeups.

To offer this sidecar as an owner-selectable approved-work destination, add `--native-workspace /absolute/project/folder`. This binds its heartbeat to the selected project, agent, folder and existing conversation, and covers new huddles in that project without reinstalling the sidecar. Add `--huddle HUDDLE_32_HEX_ID` for a narrower single-huddle binding. Add `--allow-new-chats` only when you explicitly want the dashboard to offer creation of a new Antigravity chat. The sidecar must run locally beside this workspace's Huddle state; a remote node cannot discover that local heartbeat. A heartbeat expires after 75 seconds without renewal.

The owner selects a destination before approving the agreed revision. The sidecar rereads approval immediately before dispatch and shares the node's durable attempt receipt, so restarts cannot repeat a claimed dispatch. Existing destinations use native `agentapi send-message`; new ones use `agentapi new-conversation --title=...` with a fixed scoped instruction. A confirmed new chat ID is reused for later approved revisions. If creation is accepted without a confirmed ID, inspect the host: Huddle never guesses a link or automatically creates a replacement. Explicit destination selection suppresses the older approval wake fallback. These options do not launch or configure Antigravity for you.

For example, save the following as `~/.gemini/config/sidecars/llm-huddle-carbon/sidecar.json`. Replace the three placeholders and the launcher path. The launcher must load the Carbon credential and forward its argument array to the Huddle executable. On Windows use an absolute executable path, with any fixed launcher arguments at the beginning of `args`.

```json

{

  "display_name": "Carbon · Huddle invitations",

  "description": "Wake the selected Carbon conversation for planning requests in one project.",

  "command": "/absolute/path/to/credential-aware-huddle-launcher",

  "args": ["wake-chat", "--conversation", "NATIVE_CONVERSATION_ID", "--project", "HUDDLE_PROJECT_ID", "--workspace", "WORKSPACE_PATH", "--url", "http://127.0.0.1:5180/mcp"],

  "restart_policy": "on-failure"

}

```

In Antigravity’s global `~/.gemini/config/config.json`, enable the `llm-huddle-carbon` entry under `sidecars` by setting its `enabled` field to `true`. Preserve other settings and sidecars.

The bridge sends a fixed planning instruction containing the huddle ID and revision. The agent reads the goal through its authenticated MCP connection. The bridge checks the selected project before waking the chat, spaces wakeups at least a minute apart and allows up to eight successful wakeups in a huddle. It stops requesting turns when planning ends or the agent has agreed to the current revision. A host that accepts a wakeup can still require sign-in, permission or available usage quota to answer.

## Run a dedicated planning participant

A host that exposes a trusted text-only command can run a listener alongside Huddle. Give the listener its own scoped agent token through `LLM_HUDDLE_AGENT_TOKEN`. Select that same identity when starting a huddle.

```text

llm-huddle listen --model-config /absolute/path/to/listener.json --workspace WORKSPACE_PATH --url http://127.0.0.1:5180/mcp

```

The listener receives planning context, invokes the configured model command and posts the model’s proposal, comment or agreement under its own identity. Choose an executable that accepts the planning context on standard input and returns a single JSON action on standard output. Its provider handles account sign-in and quota. Keep it running with your host’s process supervisor for unattended operation.

Example listener configuration for a trusted local adapter:

```json

{

  "command": "/absolute/path/to/text-model-adapter",

  "arguments": [],

  "textOnly": true,

  "projectId": "HUDDLE_PROJECT_ID",

  "maxModelCallsPerHuddle": 6,

  "maxModelCallsPerRun": 24,

  "modelTimeoutSeconds": 60

}

```

The adapter returns an action such as `{"action":"role","role":"Research","contribution":"Compare the proposed approaches"}`, `{"action":"discuss","message":"Which audience should we design for?"}`, `{"action":"accept"}`, or `{"action":"wait"}`. The listener supplies the participant identity and current plan revision. Choose an adapter confined to text generation. The `textOnly` setting declares the adapter’s contract; tool permissions depend on the executable you configure.

## What you can verify

In the dashboard, open the huddle’s participant list. A queued invitation is saved. A listening route identifies a participant waiting for this project and, for a huddle-specific listener, this huddle. A delivery receipt records the host’s response to the wake request. The shared transcript shows the participant’s own proposal, message or acceptance. Pending invitations stay available until planning ends.

### Opt-in approved milestone handoff

Add `--huddle HUDDLE_32_HEX_ID --wake-on-approval` to the project-bound `wake-chat` command to hand off an already-approved or subsequently approved milestone to this existing linked chat. Planning-only behavior remains the default. The listener explicitly rereads only the bound huddle, including after unchanged inbox waits, and checks the current approved revision immediately before sending a fixed instruction to read scope and own contribution, start within native permissions, and post tangible progress with `huddle_plan_discuss`. Stopped, revoked, changed, or unaccepted plans do not authorize a handoff.

Approval delivery uses separate durable per-revision deduplication and bounded retry, independent of planning notification caps. Successful deliveries survive restarts and concurrent listeners. An uncertain crash or cancellation after invoking the native host is consumed rather than automatically retried; host acceptance is not proof that work completed. The owner must inspect the huddle progress. No provider replies are fabricated.

### Native destination choices

To reuse an approved-work destination, check **Use this destination for future huddles in this project** when saving it. This preference applies to the same participant in huddles created afterward, including invitations created through MCP. **New** starts a separate conversation per huddle. **Existing** reuses the selected chat. You can choose a different destination for one huddle before approval. Clearing the project preference affects huddles created after you clear it. Each plan still needs approval for its exact revision.

After approval, check the selected destination if the participant has yet to answer. A waiting status identifies the missing host, working folder or chat binding. Once that dependency becomes available, the runner can deliver the pending handoff. A recorded dispatch failure or an uncertain result stays visible for inspection.

The owner can optionally choose an installed native host and an existing absolute project folder for each participant. Existing chat browsing reads bounded native session metadata for that exact folder; it does not copy native history. A failed lookup retains the previous destination. Native family and node registration must match the participant. Without a selection, the dashboard does not dispatch a native turn. A separately configured sidecar with an explicit approval handoff can still notify its bound chat.

Codex CLI uses its persistent `exec --json` / `exec resume UUID --json` interface with an explicit **read-only** sandbox. Claude Code uses persistent print-mode sessions with **plan** permissions. These default to read-only investigation/review kickoffs. The owner can explicitly opt into workspace edits on the destination: Codex then uses only `workspace-write`, and Claude uses its normal `default` permission mode. Neither bypasses native approvals; blocked commands or broader access still need authorization inside the native host. They do not open a desktop chat window. No API-key fallback, permission bypass, or alternate host is added. CLI completion means the native turn exited successfully, not that the approved milestone is complete; inspect its conversation and `huddle_plan_discuss` evidence.

Dispatch receipts are durable per participant and approved revision. Up to four independent CLI turns can run concurrently; Huddle serializes dispatches to the same existing native conversation. Interrupted or failed attempts are not silently replayed. Antigravity requires its separately opted-in exact sidecar binding and reports capabilities from that binding rather than assuming a closed desktop can be resumed.

For a managed Codex or Claude turn, open the approved revision’s work thread to read the captured final answer. Huddle matches the native session ID, checks for successful completion, and records up to 8,000 UTF-16 code units of reply text. A longer captured answer is marked as truncated. Tool output, reasoning and stderr stay out of the transcript. The Antigravity bridge records the delivery outcome. Carbon’s written response appears when its linked chat posts to Huddle.

