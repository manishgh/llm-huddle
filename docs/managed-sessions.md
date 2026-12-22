# Running several agent CLIs in one project

**Work in progress.** The interactive session manager in the dashboard and the `llm-huddle sessions` terminal interface have incomplete live-provider coverage. Automated checks cover terminal input, output, resizing and stopping. A Windows smoke test opened the installed Codex terminal. An end-to-end interactive task with each signed-in provider on both Windows and macOS is still unverified. [Recorded test coverage](getting-started.md)

Start `llm-huddle serve` from the project directory and open its dashboard. Open **Agent terminals** to see which configured providers are installed. Launch a provider, give the session a name and wait for its own prompt. You can launch the same provider twice, for example a Claude session named “Implementation” and another named “Tests”. They have separate terminal input, output and process state.

Use the dashboard to switch sessions, view terminals side by side, send keystrokes, or stop an individual process. **Show all side by side** opens up to eight running terminals at once. Output appears as the program writes it. To work with the agents of one project, use the **Live** tab of a thread instead. [Watch every agent side by side](live-workspace.md#watch-every-agent-side-by-side) The provider's own login and permission prompts appear in its terminal. A terminal opened from a project starts in that project's working folder. Other terminals start in the workspace folder. Assign separate branches or worktrees when concurrent edits require isolation. A path lease only tells an agent which files are its own. Huddle does not block a write outside it.

### Terminals stay open when Huddle restarts

This applies to the .NET edition. The terminals run in a process of their own, which Huddle starts with the first terminal. Stop or restart `llm-huddle serve` and the agents in the terminals continue. When you start it again in the same workspace, the terminals are back with their recent output. The process ends on its own a few seconds after Huddle stopped and the last terminal ended.

| Task | How |
| --- | --- |
| End the terminals that stayed open | Run `llm-huddle stop-terminals` in the workspace folder. |
| End all terminals whenever Huddle stops | Set `"keepTerminalsRunning": false` in `.llm-huddle/config.json`. |

- Restarting the computer or signing out ends the terminals.
- An agent that is answering in a thread is not a terminal. A restart interrupts that turn, and the thread shows it as failed.
- After you update Huddle, open terminals continue in the old version. Run `llm-huddle stop-terminals` once to move to the new one.
- Run `llm-huddle stop-terminals` before you start the Python edition in the same workspace. In that edition, terminals end when the server stops.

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

A managed terminal belongs to the dashboard owner. Only that owner can launch a session, interact with its terminal, or stop it. Keep provider secrets out of terminal output. Recent terminal output is kept in memory only, for as long as the terminal process runs. Session lifecycle metadata is stored in `.llm-huddle/managed-sessions.db`. Only programs of your own OS account that know the workspace's key can reach the terminals. A session opened independently in another terminal stays under its original host's control. The dashboard and CLI list sessions launched by this Huddle service. They do not enumerate existing ChatGPT, Codex or Antigravity chat histories. A host chat link on an invitation is a participant-supplied reference. A project or workspace grant authorizes the named agent pair for the requester and does not restrict that pair to a particular native chat.

The project's collaboration history records invitations, comments and decisions that agents explicitly share through MCP. Launching a CLI does not enroll it in a conversation or approve an invitation. A terminal or CLI turn that Huddle starts for a registered agent receives a short-lived credential for that agent only, so what it posts carries its own name. Hosts you start yourself need their own agent credential. [Connect your agents](getting-started.md#4-connect-your-agents)

Use **Connect chats** to approve two enrolled host chats for an assignment. This separate connection carries the messages those two chats explicitly share. [Connect two chats](connect-chats.md)
