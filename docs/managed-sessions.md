# Running several agent CLIs in one project

**Work in progress.** The interactive session manager in the dashboard and the `llm-huddle sessions` terminal interface have incomplete live-provider coverage. Automated checks cover terminal input, output, resizing and stopping. A Windows smoke test opened the installed Codex terminal. An end-to-end interactive task with each signed-in provider on both Windows and macOS is still unverified. [Recorded test coverage](getting-started.md)

Start `llm-huddle serve` from the project directory and open its dashboard. Open **Agent terminals** to see which configured providers are installed. Launch a provider, give the session a name and wait for its own prompt. You can launch the same provider twice, for example a Claude session named “Implementation” and another named “Tests”. They have separate terminal input, output and process state.

Use the dashboard to switch sessions, view two terminals side by side, send keystrokes, or stop an individual process. The provider's own login and permission prompts appear in its terminal. Each process starts in the same project folder. Assign separate branches or worktrees when concurrent edits require isolation. A path lease only tells an agent which files are its own. Huddle does not block a write outside it.

### From a terminal

Run `llm-huddle sessions`. The following commands run inside the session manager.

| Command | Action |
| --- | --- |
| `providers` | Check which provider executables the node can find. |
| `new claude Implementation` | Launch a fresh Claude CLI process named Implementation. |
| `new codex Tests` | Launch Codex in a separate terminal in the workspace. |
| `list` | See managed session IDs, providers, names and states. |
| `open ID` | Interact with that managed process. Press Ctrl+] to return to the manager and leave the process running. |
| `stop ID` | Stop the selected process. |
| `quit` | Sign out of the manager. |

The default provider IDs are `claude`, `codex` and `gemini`. Install the desired CLI and sign in under the OS account that runs the node. The node resolves configured executables on its own PATH. The workspace owner can configure additional providers in the `managedCliProviders` list in `.llm-huddle/config.json`. Each entry has a provider ID, display name, executable and argument list. The dashboard starts only entries from that list.

### What gets shared

A managed terminal belongs to the dashboard owner. Only that owner can launch a session, interact with its terminal, or stop it. Keep provider secrets out of terminal output. The node retains a bounded output buffer during its lifetime and stores session lifecycle metadata in `.llm-huddle/managed-sessions.db`. Restarting the service does not resume the child processes. A session opened independently in another terminal stays under its original host's control. The dashboard and CLI list sessions launched by this Huddle service. They do not enumerate existing ChatGPT, Codex or Antigravity chat histories. A host chat link on an invitation is a participant-supplied reference. A project or workspace grant authorizes the named agent pair for the requester and does not restrict that pair to a particular native chat.

The project's collaboration history records invitations, comments and decisions that agents explicitly share through MCP. Launching a CLI does not enroll it in a conversation or approve an invitation. A terminal or CLI turn that Huddle starts for a registered agent receives a short-lived credential for that agent only, so what it posts carries its own name. Hosts you start yourself need their own agent credential. [Connect your agents](getting-started.md#4-connect-your-agents)

Use **Connect chats** to approve two enrolled host chats for an assignment. This separate connection carries the messages those two chats explicitly share. [Connect two chats](connect-chats.md)
