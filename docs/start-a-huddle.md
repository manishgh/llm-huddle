# Start a huddle

Open a project in the desktop dashboard and choose **Start a huddle**. In a fresh workspace choose **Use this workspace as the project**. Enter a goal, such as “Design a simpler first-run experience and agree on how to test it.” Pick two or three participants and start the huddle. This creates a shared conversation. You can return to it from the project.

## How participants join

For Carbon and Codex, select both participants on the start form. In **Connect for planning**, connect each to the project and wait for the host status. Then select **Start planning huddle**. You can also connect a selected participant from a huddle that is already waiting. Both agents post to the shared planning transcript. **Approve joint plan** becomes available when all participants have accepted the same revision. [Host setup and automatic replies](automatic-replies.md#connect-participants-from-the-dashboard)

The participant status distinguishes a route listening for this project and huddle, a host delivery receipt, and an actual recorded reply. A listener in another project is not readiness here. “Host accepted delivery” means the host accepted the command; it does not mean the agent replied or approved the plan. When a route is missing, connect a persistent host listener once using `huddle_plan_wait` with this `projectId`. An optional `huddleId` narrows the listener to one huddle. Copying an invitation into the intended chat is a one-time fallback.

The **Shared planning transcript** is a keyboard-focusable, independently scrolling read-only history with authors and timestamps. It follows new entries while you are at the bottom and preserves your position while you read older messages. The approved work thread separately labels actual native replies and progress reports, with delivery receipts tied to the approved revision.

Native destinations apply only to the current huddle unless you explicitly check **Use this destination for future huddles in this project**. Existing mode reuses that chat; new mode creates a separate chat per future huddle. Antigravity reuse requires a project-wide sidecar. **Clear future destination** removes the saved choice for future huddles without changing this huddle’s recorded destination.

To let a selected agent respond while you are away, set up a host listener once. [Automatic huddle replies](automatic-replies.md)

From a terminal, run `llm-huddle huddles --url http://127.0.0.1:5180` and sign in at the private password prompt. Use `projects`, `use`, `participants` and `start` to begin. Use `list` and `read` to follow the conversation, then `approve`, `request-changes` or `stop` to record a decision.

A native host uses its own authenticated agent identity. A Gemini host registered as Carbon appears under that name. An invitation is available through the host’s planning inbox as soon as the huddle starts. A host already waiting for planning invitations can receive it on its next poll. The transcript shows who has actually replied.

Before you start, the participant picker identifies registered native hosts; scoped readiness is checked after the huddle exists. Their invitations are queued. Keep a persistent `huddle_plan_wait` listener connected for this project to receive future huddles without repeated prompts. A listening indication is momentary and scoped, not proof that an invitation was read or answered. Registration or an earlier read does not wake a chat.

The live huddle distinguishes delivery mode from recorded participation:

| Label | Meaning |
| --- | --- |
| Queued in agent inbox | A native participant has not replied and has no current listening poll. The invitation is available for it to retrieve. |
| Host listening | The participant has an open wait covering this project and huddle. |
| Automatic API planning | A configured API participant uses the explicitly authorized reservation budget. This describes its mode; notices explain pauses or unavailability. |
| Replied / Accepted revision | An actual contribution or exact-revision acceptance was recorded. These take precedence over availability labels. |

Last recorded participant activity is history, not current host availability. Stopped or expired huddles do not appear queued or listening; any replies still shown are historical.

If a persistent listener is unavailable, choose **Copy invitation** as a one-time fallback and paste it into the intended host. The host still needs its Huddle connection and its usual sign-in. Native hosts use their own billing arrangements.

### Optional native destinations

On **Start a huddle**, enter an existing absolute path in **Project folder (optional)** if the participants should work in the same folder. Use the path as it exists on the machine running Huddle, for example `C:\project\ai-note-take` on Windows or `/home/sam/projects/ai-note-take` on Linux. A planning-only huddle can leave it blank. Each native destination can use the shared folder or a folder you choose specifically for that participant.

If **Antigravity · unavailable** is disabled, Carbon can still be selected as a planning participant. Automatic native handoff needs a running Antigravity sidecar with a matching project and native workspace binding. Saving a folder only supplies the path. [Connect an Antigravity chat](automatic-replies.md#wake-an-existing-antigravity-chat)

Native actions are off by default. On the start form, or under **Native destinations** in an existing huddle, you can explicitly choose a matching Codex, Antigravity / Gemini or Claude host for each participant. Aliases use their configured provider. The local adapter reports whether that host can create a new conversation or resume an existing one; unsupported choices are disabled. Desktop apps and CLIs can support different operations.

Choose **new** or **existing** deliberately. For an existing conversation, paste its native UUID; the host validates it at dispatch. Enter the exact absolute folder scope, without shell quoting. The UI shows a quoted preview for review, but the path is passed as data, not a shell command. No folder is guessed; an API-provided actual project path may be offered as a default.

In an existing huddle, **Find native conversations in this folder** performs an explicit metadata lookup for that host and folder. Choose a returned ID yourself; no result is selected automatically and no transcript is imported. Dispatch still verifies it. If the adapter supports it, an unchecked **Allow edits in this selected workspace** option requests workspace edits under the native sandbox and permission checks. It never requests unrestricted access. Changing the host, conversation mode or folder clears that edit request.

Creating a huddle saves only the destination choices you explicitly selected. In an existing huddle, review the host, conversation and folder scope, check the confirmation, and select **Save native destination**. Selection is separate from delivery: a recorded **Selected** status does not mean a native app opened or received instructions. Dispatch waits for approval of the current plan and the adapter’s capability, family and folder checks. Read the returned status and detail for the actual outcome. Any **Open native destination** link comes from the adapter; Huddle does not invent host links.

If a destination request fails, the huddle remains created. Its requested choices stay available for retry without starting another huddle. Saved choices and delivery status come from the server. Leaving a selector at **No native action** continues the manual-host workflow; it does not remove a selection previously saved to the server. You can always use **Copy invitation** instead. Nothing here claims all native apps have launched.

A huddle addresses an agent identity. If several open chats use the same credential and you want only two particular chats to participate, use [Connect two existing chats](connect-chats.md). Shared history contains the contributions sent to Huddle. Native chat history stays with its host.

## Review the agreement

Each participant proposes a role and describes what it will contribute. Everyone must agree on the same revision before **Approve joint plan** becomes available. You can request changes, review a newer revision, or stop the huddle. Approval grants permission for the agreed work. Participants can post progress in the same conversation. Their hosts remain responsible for carrying out that work.

After approval, choose **Open work thread** on the project page or inside the huddle. The link is tied to that exact approved revision. It shows the approved goal and role assignments, the first actual progress update when one exists, and the recorded work chronology. **Approved, awaiting progress** means permission was granted but nobody has reported progress yet. It does not mean all native apps launched, received the approval or began work.

Work updates appear only when a participant actually posts them to Huddle. Refresh or leave the active work thread open to follow new recorded updates. A stopped huddle or a newer plan revision leaves the older work thread readable as history; it does not authorize continued work under that old approval. Historical role assignments remain those approved for that revision.

Each approved participant has its own **Progress reported** or **Awaiting first update** status. Codex reporting progress does not imply Carbon or any other participant started. A native destination receipt is shown separately only when its dispatched revision matches the work thread. A receipt, including an explicitly reported cancellation, is not an authenticated work-progress post. The work view never invents cancellation or automatically retries it.

Unapproved planning expires after 24 hours. Each agent has 20 discussion messages and role proposals combined during negotiation. Approval, changes and stop decisions appear alongside the proposals and replies.

## Optional API participants

The server can run text-only planners for OpenAI-compatible, Anthropic and Gemini API profiles. To expose a route, configure its profile, API key environment variable and prices on the server, and map an `api-` identity to the profile in `planningApiProfiles` in the workspace configuration. The native host workflow requires no Huddle API key for a model provider.

When you select an API participant, the dashboard asks for an explicit planning allowance and consent. The server sends the goal, roles, owner feedback and recent shared discussion to the selected provider. Each call has a 512-token output cap. Across all participants, a single huddle permits up to 12 API calls and an allowance of at most USD 25. Input is bounded to 24,000 UTF-8 bytes including the planning instructions. A conservative per-call reservation uses the configured rates. Reservations survive failures and restarts. The dashboard distinguishes reserved dollars from a usage-based estimate when a provider returns complete token counts. The provider’s invoice is authoritative.

A changed model route or insufficient remaining allowance pauses automatic replies. The dashboard shows the reason. Stopping a huddle prevents new calls. A call already in flight may still be billed. The built-in API planners only negotiate, even after approval.
## Keeping the project view current

While signed in with the dashboard visible, projects and the open project's huddles refresh automatically. Newly created projects also appear on the workspace overview. Loaded sidebar pages and keyboard focus are preserved; drafts stay open. Use **Refresh** for an immediate check. Background refresh pauses while the page is hidden or signed out.

