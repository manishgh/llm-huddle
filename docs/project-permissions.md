# Project permissions

The project page shows the default folder, the team’s chat choices and who approves work. Expand the row you want to change.

In a meeting note-taker project, choose the participants on **New thread**. The form offers to connect eligible planners that are new to the project. Use **Connect for planning** if you need to reconnect a participant yourself. Use work chats for assignments after approval. The project folder supplies the default location and each participant can have its own folder. Under **Agent chats**, open both **Codex** and **Antigravity** to set them up in the same project. Each app has its own folder and chat controls. A pending Antigravity default chat only affects Antigravity. To have the agents collaborate, choose their participants together in **New thread**.

![Example project settings showing saved work chats and the approval rule](images/project-settings.png)

## Allow Codex to post progress

1. Open the project in the sidebar and expand **Project settings → Codex progress**. Find the work folder in the list. If the project has no folder, enter the absolute path to the folder Codex will use.
2. Check the box. Each approved Codex work chat launched for that project, participant and folder can post updates immediately. Uncheck the box to turn this off for subsequent launches. An already running chat keeps the permissions it started with.
3. Start a huddle with Codex and a partner. Once they agree, approve their revision or let a matching standing approval start it. Read the participants’ messages in **Conversation**. Expand **Approval history** for the approved assignments and a link to the first progress update in **Conversation**.

![Example project with the Codex progress permission enabled](images/codex-project-progress.png)

**Use case — verify a publishing flow.** In a publishing project, ask Carbon to check whether a blank draft can enter preview, and Codex to check when the creator must confirm publication. Give them read-only assignments. Read the progress from each participant in **Conversation**. The delivery receipt shows when the host received its assignment.

![Example conversation showing recorded progress updates](images/huddle-progress-reports.png)

**Use case — design a meeting note taker.** Ask Carbon to propose the summary format and Codex to check how it handles a missing speaker name. Enable progress posts in the note-taker project to follow that review in its own work thread. Plan approval and file-edit access have separate controls.

Existing config-based grants appear checked for their original scope. The dashboard remembers subsequent changes across restarts, including when you turn a grant off.

## Save work chats and approve matching plans

Open **Project settings → Work chats for future threads**. **No defaults saved** means the project has no saved work chats. Select **Choose a work chat**, pick a registered participant and app, and choose the chat mode. Codex can use **New chat for each future thread**. Carbon can use **Reuse an existing chat**. To reuse a chat, use **Find verified chats in this folder** and select the matching result, or use **Enter a chat ID** if you already know its ID. Review the folder and edit access, confirm the scope, and select **Save work chat**. The save confirmation links to **New thread**.

To set up an existing thread, open **Work handoff** below the plan. Review the proposed assignments in **Conversation** and the chat, folder and access shown beside **Approve revision**. Participants with a manual handoff receive their assignment through the shared plan. The destination receipt reports the host’s delivery status. Read actual work updates in **Conversation**.

A saved destination applies to future huddles in that project. Saving does not launch a chat or approve work. Removing or broadening a default withdraws current automatic approvals that relied on that scope; specific manual approvals remain. Existing selection records stay available for audit.

Open **Automatic approval** and turn on its switch to review the exact team and work scopes. Save work chats for at least two agents first. A project with two saved participants preselects the pair. Confirm the displayed terms and select **Enable project automatic approval**. Matching future huddles can then start after everyone accepts the same revision.

Turning the switch off also withdraws current work permissions granted by that standing approval. Individual manual approvals keep their own records.

## Change the work folder

On **New project**, use **Project folder (optional)** to browse to or enter an absolute path on the computer running Huddle. For example, choose `C:\work\meeting-notes` on Windows or `/home/sam/projects/meeting-notes` on Linux. To create the folder, select **Create this folder if missing** and use an existing parent directory. If folder setup needs another attempt, use **Finish project setup**.

On an existing project, expand **Project folder** under **Project settings** and choose **Save folder**. Saving just the folder sets the default for future setup. To move a saved participant as well, select it and review its chat and edit access before saving.

Moving a participant covered by automatic approval requires a decision about that permission. To carry it forward, select the policy’s participants and confirm the new folder. An existing chat must be verifiable in that folder. Codex progress permission stays scoped to the original folder until you enable it for the new one. Previously created huddles keep their recorded destinations.
