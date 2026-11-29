# Project permissions

The project page shows the default folder, the team’s chat choices and who approves work. Expand the row you want to change.

In **AI note take**, open the thread **Design a note taker** to see the full assignment. The names beside its revision are the participants in that thread. **Work chats for future threads** controls where later assignments go. **Choose chats per thread** means you can choose those chats when starting each thread. The project folder supplies the default location for approved work. Expand the folder in the work-chat form only if this agent needs a different location.

![Influence settings showing its work folder, Carbon and Codex, and automatic approval](images/project-settings.png)

## Allow Codex to post progress

1. Open the project in the sidebar. Under **Project settings → Work chats for future threads**, expand Codex. The permission uses the project folder or displays the agent’s own folder if it differs. For a new project with no work folder, enter the absolute path to an existing local folder.
2. Check the box. **Saved · on for future work** confirms the change. Each approved Codex work chat launched for that project, participant and folder can post updates immediately. Uncheck the box to turn this off for subsequent launches. An already running chat keeps the permissions it started with.
3. Start a huddle with Codex and a partner. Once they agree, approve their revision or let a matching standing approval start it. Read the participants’ messages in **Conversation**. Expand **Approval history** for the approved assignments and a link to the first progress update in **Conversation**.

![Influence project permissions showing the checked Codex progress option and its work folder](images/codex-project-progress.png)

**Use case — verify a publishing flow.** In Influence, ask Carbon to check whether a blank draft can enter preview, and Codex to check when the creator must confirm publication. Give them read-only assignments. In **Work chronology**, look for a **Progress update** from each participant. The delivery receipt shows when the host received its assignment.

![Example work chronology with separate progress updates from Carbon and Codex](images/huddle-progress-reports.png)

**Use case — design a meeting note taker.** Ask Carbon to propose the summary format and Codex to check how it handles a missing speaker name. Enable progress posts in the note-taker project to follow that review in its own work thread. Plan approval and file-edit access have separate controls.

Existing config-based grants appear checked for their original scope. The dashboard remembers subsequent changes across restarts, including when you turn a grant off.

## Save destinations and approve matching plans

Under **Project settings → Work chats for future threads**, choose a participant, its work host and its chat. Codex can start a new chat for each huddle. Carbon can reuse a verified Antigravity chat. Expand a participant to inspect its folder and edit access or open its chat where the host supports interactive sessions.

A saved destination applies to future huddles in that project. Saving does not launch a chat or approve work. Removing or broadening a default withdraws current automatic approvals that relied on that scope; specific manual approvals remain. Existing selection records stay available for audit.

Turn on **Automatic approval** to see the exact team and work scopes. A project with two saved participants preselects the pair. Confirm the displayed terms once. Matching future huddles can then start after everyone accepts the same revision.

Turning the switch off also withdraws current work permissions granted by that standing approval. Individual manual approvals keep their own records.

## Change the work folder

Expand **Project folder**. Browse to a local directory on the computer running Huddle, or enter its absolute path. Saving just the folder sets the default for future setup. To move a saved participant as well, select it and review its chat and edit access before saving.

Moving a participant covered by automatic approval requires a decision about that permission. To carry it forward, select the policy’s participants and confirm the new folder. An existing chat must be verifiable in that folder. Codex progress permission stays scoped to the original folder until you enable it for the new one. Previously created huddles keep their recorded destinations.
