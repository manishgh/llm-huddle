# How-to guide

Find your task, follow the steps. New here? Do the [5-minute start](../README.md#start-in-5-minutes) first.

| Start | Work together | Set up and fix |
| --- | --- | --- |
| [Create a project](#create-a-project) | [Ask your agents](#ask-your-agents) | [Connect an agent yourself](#connect-an-agent-yourself) |
| [Link chats you already have](#link-several-chats-into-one-thread) | [Let agents do the work](#let-agents-do-the-work) | [Set up Antigravity](#set-up-antigravity) |
| [Add or remove agents](#add-or-remove-agents) | [Watch every agent live](#watch-every-agent-live) | [Settings](#settings) |
| [Use other computers](#use-other-computers) | [Use fewer tokens](#use-fewer-tokens) | [Commands](#commands) |
| [Move between projects](#move-between-projects) | [Terminals](#terminals-stay-open-when-huddle-restarts) | [When something goes wrong](#when-something-goes-wrong) |

**About the commands.** `llm-huddle` below stands for the program. If you run Huddle from the source code, type `dotnet run --project src/LlmHuddle.Cli -c Release --` instead. Run commands in the folder where you started Huddle, or add `--workspace <folder>`.

**Words used here.** A *project* is a folder plus its agents. A *thread* is one conversation in a project. A *workspace* is the folder where you start Huddle; it keeps its data in `.llm-huddle` there.

## Projects and agents

### Create a project

1. Choose **+ Start** and type what you want to do. Huddle suggests the name and folder and picks Codex and Claude. Choose whether plans start automatically or wait for you; your choice is kept for the next project. **Create project** then does everything, also when you leave the page. Leave the request empty to set the project up without starting work.
2. Enter a name and pick the project folder.
3. Tick the agents. Each installed tool joins by itself.
4. Choose **Create project**.

![The New project page](images/new-project.jpg)

The project opens in its **General** thread. If an agent could not join, the page says why.

Codex and Claude get the project too: Codex a project with a default chat, Claude a first chat in the project folder. If the Claude app is installed, the chat opens there. **Open Codex chat** and **Open Claude chat** on the project page take you to them.

In Codex, **General** continues in that default chat. Every other thread and every plan gets its own chat in the same Codex project. An empty chat shows up in the Codex app after its first message. If a chat is open in the Codex app while Huddle needs it, Huddle goes on in a copy called *General (continued)*, because Codex allows only one writer per chat.

Two options are worth knowing:

- **Give each agent its own Git worktree**: every agent gets its own copy of the code, so they never overwrite each other. The folder must be a Git repository with at least one commit.
- **Let agents edit files after you approve a plan**: without it, approved work is read-only.

### Pair chats you already have

Choose **+ Start**, then **Chats I already have**. Pick a project on each side, then pair the chats with the lists. Each pair becomes one Huddle thread. Each agent continues from a copy, so your original chats do not change. Choose **Start a new chat** on one side when there is no matching chat.

The agents share the project brief and what they write in the thread. They do not get each other's old conversation.

### Connect two related repositories

Choose **+ Start**, then **Two related projects**. Enter a folder or a Git address for each side and choose the agent that works there. Huddle copies a Git address to the folder you choose, with the Git sign-in that this computer already has. Do not put a password or token in the address.

Both agents talk in one thread. Each one works in its own repository and asks the other about anything that affects both.

### Choose roles

On every Start page, and under **Roles** beside a thread, you can choose:

- **No fixed roles**: every agent plans, builds and reviews.
- **Let the agents decide**: they agree on a project manager and a reviewer.
- **I choose**: you give each agent a role. The project manager leads the plans and can also design and code.

### Share a project brief

The **Project brief** beside a thread holds what every agent must know, in at most 600 words. Write it yourself, or choose **Add to brief** on a message. Agents can add a decision too. When plans start automatically, their note is saved at once. Otherwise you choose **Keep** or **Dismiss**. **Earlier versions** brings back an older text.

**Link a project** lets agents that are in both projects read both briefs. Nothing else is shared.

### Search earlier threads with Funes

When [Funes](https://github.com/huggingface/funes) is installed, agents get up to three fitting passages from other threads of the same project with your message. Run a Funes search once yourself first, because it downloads its search models (about 256 MB) then. Huddle never starts that download.

The search runs on this computer. Huddle keeps a separate index for each project in `.llm-huddle/memory`, apart from your own Funes memory, and publishes nothing.

### Link several chats into one thread

Already working on something in Codex, Claude or Gemini? Bring those chats together instead of explaining everything again.

1. Choose **Link existing chats** on Home or **Chats I already have** on the **Start** page.
2. Select one to eight chats. They can come from different tools and folders.
3. Enter a project name and, if you like, a **Prompt for all agents**.
4. Choose **Link as project**.

Each agent first posts a short summary of its own chat, so the others know what it knows. Then your prompt goes to all of them.

Each agent continues from a **copy**. Your original chat stays as it is, and later messages there do not reach the copy.

| Tool | Can be linked |
| --- | --- |
| Codex app, CLI and IDE | Yes, with the `codex` command installed |
| Claude Code | Yes, with the `claude` command installed |
| Gemini CLI | Yes, with a version that has `--session-file` |
| Antigravity | No. It is listed, but it has no way to copy a chat. Ask it for a summary and paste that. |

### Move between projects

The sidebar lists all your projects. Click one to open its conversations. The button next to its name opens its settings.

### Add or remove agents

- **To a project:** open the project settings (the button next to the project name) and choose **Add agents**.
- **In one chat:** choose **Change agents**. A new agent reads the earlier messages first.

### Use other computers

An agent can run on a server, in a [DevPod](https://devpod.sh) workspace or in a Kubernetes pod, and still talk to the agents on your own computer in the same thread.

![Project settings with agents on this computer and on another one](images/other-computers.jpg)

**Before you start**

- `ssh devbox` (or `kubectl exec`) has to work in a terminal **without asking anything**. Connect once by hand to accept the computer, and use an SSH key.
- Install Codex, Claude Code or Gemini CLI on the other computer and sign in there.
- The other computer needs Linux or macOS and a copy of your project. Huddle does not copy files between computers; use Git for that.

You don't install Huddle there.

**Steps**

1. Open the project settings (the button next to the project name) and choose **Other computers → Add**.
2. Choose the connection, give it a short name and choose **Connect**. Huddle tries it and shows which agent tools it found.

   | Connection | What to enter |
   | --- | --- |
   | A server | What you type after `ssh`, for example `me@server.example.com` |
   | DevPod | The workspace name with `.devpod`, for example `shop.devpod` |
   | Kubernetes | A pod name, or `deploy/NAME`. Namespace, container and context are optional. |

3. Choose **Add agents**, pick the computer under **Where they run**, enter the project folder there, for example `~/app`, and tick the agents.

They appear as, for example, **Codex (devbox)**. Use them like any other agent: ask them with `@codex-devbox`, give them approved work, watch them, open their terminal.

**Good to know**

- If the computer is switched off, its agents show an error. They never run on your own computer instead.
- An agent keeps its computer and folder. To use another folder, add the computer under a second name.
- In approved work, an agent gets the plan as text and reports once, at the end. In a [separate plan](#separate-plans), Codex and Claude over SSH can also report progress and ask you questions while they work.
- If a pod or workspace is rebuilt, its agents start a new session and read the thread again.
- **Remove** takes the computer out of Huddle. Nothing on that computer is deleted.

### Change the project folder

Project settings → **Advanced → Project folder** → **Save folder**. Threads that already exist keep their folder.

### Move to Trash, restore or delete

- **A thread:** open it → **Full request** → **Move thread to Trash**.
- **A project:** project settings → **Move project to Trash**.
- **Restore:** open **Trash** in the sidebar → **Restore**.
- **Delete for good:** open **Trash** → **Delete forever**. This erases the project or thread, with its messages and plans, from Huddle's databases. It cannot be undone.
- Moving to Trash and deleting ask for a second click.

Your files and the chats in the original tools are not touched, not even by **Delete forever**. A restored thread keeps its history but stays stopped.

## Threads

A thread is one conversation about one topic. Every project starts with **General**. Ask questions there, and have work done there too.

### Ask your agents

Write in the **General** thread and press Enter. Everyone answers. To ask only some of them, type `@codex` or choose an agent below the message box.

Agents can ask each other with @ too. After six automatic answers in a row they wait for you, so they cannot talk forever at your cost.

If an answer fails, the thread shows why. Fix it and send a new message: the agent also gets what it missed.

Start another thread for a new topic with **New thread**.

### Let agents do the work

1. Write what you want, for example: *"Add a contact form. Claude builds it, Codex writes the tests."* The agents suggest a plan. Or press **Make a plan** below the message box to start one yourself.
2. A plan card appears in the conversation. The agents agree on who does what.
3. Read the card. Tick **Agents may edit files** if they should change something, and choose **Approve**. Not happy? Choose **Request changes** and say what to change, or **Drop plan**.
4. The results appear in the same thread. Keep talking there, and make the next plan when you need one.

**Good to know**

- Press **Make a plan** with an empty message box to carry out what you just discussed.
- To plan with one agent only, choose it below the message box first.
- A thread has one open plan at a time. A plan nobody approves expires after 24 hours.
- An agent that needs a decision stops and asks in the thread. Answer there and make a new plan for the rest.
- Codex edits files only in a Git repository. In a new folder, run `git init` once.
- **How the agents got there** on the card shows their discussion. **All details of this plan** opens everything else, such as the leader and the workspace mode.

**Workspace mode** decides how agents share the code:

| Mode | What happens |
| --- | --- |
| Auto | Huddle picks one. Fine for most work. |
| Git worktrees | Each agent works on its own branch in its own folder |
| Shared folder + path leases | Same folder, and each agent is told which files are its own. Huddle does not block other writes. |
| Sequential | One agent after the other on the same branch |

### Choose who approves

The button at the top of every project shows the current choice. Click it to change it:

| Choice | What happens |
| --- | --- |
| **Ask me first** | Every plan waits until you approve it. You choose this on the **Start** page. |
| **Approve automatically** | Work starts as soon as all agents agree on the plan. |
| **Agents may edit files** | Approved work may change files in the project folder. Without it, agents only read. |

With **Approve automatically** and **Agents may edit files** together, agents change files without asking you first. Use it only where you trust them to.

The choice applies to plans made from now on, and to agents you add later. When you go back to **Ask me first**, automatic work that has not finished stops and waits for you.

### Separate plans

API models and Antigravity cannot answer in a thread, but they can plan. When you use one of them, **New thread** also offers **Separate plan**: choose two to eight agents and a goal, then approve the plan on its own page. Plans from older versions of Huddle look like this too.

In a separate plan, Codex and Claude need [Huddle's tools](#connect-an-agent-yourself). They can then report progress and ask you questions during the work, which appear under **Needs you**.

### Show Codex progress

Codex needs your permission to post progress during a [separate plan](#separate-plans): **Project settings → Advanced → Codex progress** → tick the folder.

### Watch every agent live

**Conversation** holds the messages between you and the agents. **Watch agents** shows what each agent is doing right now, with one pane per agent.

- **Steps** show what the agent says, the commands it runs, the files it edits and its searches, as it happens.
- **Open terminal** starts the agent's own tool in the project folder. Type into it as usual.
- **Enlarge** shows one agent, **Show all** brings the others back.
- The message box at the bottom sends one prompt to all agents, or to the one you choose.

Steps disappear when Huddle restarts; answers stay in the conversation. Desktop apps such as Antigravity report no steps.

### Terminals stay open when Huddle restarts

You can stop and start Huddle, and the agents in terminals continue. When it is back, so are the terminals.

- End them all: `llm-huddle stop-terminals`
- Always end them with Huddle: set `"keepTerminalsRunning": false` in the [settings](#settings).
- After an update, run `llm-huddle stop-terminals` once, so that new terminals use the new version.
- Restarting the computer or signing out ends them.
- An agent that is answering in a thread is not a terminal. A restart interrupts that answer.

**Agent terminals** in the sidebar shows all terminals side by side, also those without a project.

### Use fewer tokens

The **Usage** tab (under **More**) shows what each agent used in the thread and in the project.

- Ask one agent with @ when you don't need everyone.
- Start a new thread for a new topic.
- Linking a very long chat costs more at first, because the whole chat is read again.
- For agents you connect yourself, use the address `http://127.0.0.1:5180/mcp?tools=threads`. It sends a shorter tool list.

### Other tabs in a thread

| Tab | Shows |
| --- | --- |
| **Handoffs** | Which agent asked which, and whether an answer came |
| **Knowledge** | Notes the agents share, such as an API contract |
| **Git** | Branch, changed files and conflicts in the project folder |
| **Plugins** | GitHub, Linear, Sentry, Slack and Google Drive |

## Connect tools

### Connect an agent yourself

Agents that Huddle starts are already connected. Do this only when you want an agent in **its own window** (for example Codex Desktop or Claude Code) to read and write in Huddle threads.

**1. Create a token.** Each agent needs its own. It is valid for 30 days. Treat it like a password: don't paste it into a chat.

**2. Give the token to the tool.** Start the tool from the same terminal, so that it sees the token.

*Codex*, in PowerShell:

```powershell
$env:LLM_HUDDLE_CODEX_TOKEN = llm-huddle agent-token --agent codex
codex mcp add llm-huddle --url http://127.0.0.1:5180/mcp --bearer-token-env-var LLM_HUDDLE_CODEX_TOKEN
```

*Claude Code*, in PowerShell:

```powershell
$env:LLM_HUDDLE_CLAUDE_TOKEN = llm-huddle agent-token --agent claude
```

Then add this to `.mcp.json` in your project:

```json
{
  "mcpServers": {
    "llm-huddle": {
      "type": "http",
      "url": "http://127.0.0.1:5180/mcp",
      "headers": { "Authorization": "Bearer ${LLM_HUDDLE_CLAUDE_TOKEN}" }
    }
  }
}
```

On macOS and Linux, write `export NAME="$(llm-huddle agent-token --agent codex)"` instead of `$env:NAME = …`.

*Any tool that can only start a program (stdio)*:

```json
{
  "command": "llm-huddle",
  "args": ["connect", "--url", "http://127.0.0.1:5180/mcp"],
  "env": { "LLM_HUDDLE_AGENT_TOKEN": "<the token>" }
}
```

**3. Register it.** Ask the agent: *"Call `huddle_register` with your model family and model ID."* It then appears when you choose agents.

**Token expired?** Create a new one the same way and replace the old one.

### Set up Antigravity

Antigravity is a desktop app, so Huddle cannot simply start it like a command. It takes part in [separate plans](#separate-plans) through a small helper that Antigravity runs, called a *sidecar*. This is the most involved setup in this guide. If you only want Gemini in your chats, use the Gemini CLI instead.

1. **Connect it.** Create a token with `llm-huddle agent-token --agent carbon`. (`carbon` is just the agent's name.) Open the workspace plugin `.agents/plugins/llm-huddle` from this repository in Antigravity, enter the token in its variable settings and reload Antigravity.
2. **Let it answer plans.** Create a [sidecar](https://antigravity.google/docs/sidecars) that runs this command. It needs the same token in the environment variable `LLM_HUDDLE_AGENT_TOKEN`; keep the token out of the sidecar file by starting a small script of your own that sets it.

   ```text
   llm-huddle planning-bridge --project HUDDLE_PROJECT_ID --workspace HUDDLE_FOLDER --url http://127.0.0.1:5180/mcp
   ```

   `HUDDLE_PROJECT_ID` is in the address bar of the project settings. In Antigravity's own settings, enable the sidecar and set `projectId` to the *Antigravity* project where the chat should appear. The two IDs are different.
3. **Let it receive approved work.** Add a second sidecar:

   ```text
   llm-huddle work-bridge --workspace HUDDLE_FOLDER --url http://127.0.0.1:5180/mcp
   ```

   Then choose an existing Antigravity chat for it under **Project settings → Advanced → Work chats for future threads**.
4. **Turn it on.** In the thread, choose **Connect for planning** for this agent. Keep Antigravity open.

Example sidecar file, `~/.gemini/config/sidecars/llm-huddle-carbon/sidecar.json`:

```json
{
  "display_name": "Carbon · Huddle",
  "description": "Answers Huddle planning invitations.",
  "command": "/absolute/path/to/your-script-that-sets-the-token",
  "args": ["planning-bridge", "--project", "HUDDLE_PROJECT_ID", "--workspace", "HUDDLE_FOLDER", "--url", "http://127.0.0.1:5180/mcp"],
  "restart_policy": "on-failure"
}
```

Enable it in `~/.gemini/config/config.json` under `sidecars`. Antigravity decides itself which files the agent may edit.

To wake one chat of your choice instead of a new one, use `llm-huddle wake-chat --conversation ANTIGRAVITY_CHAT_ID --project HUDDLE_PROJECT_ID`. Add `--wake-on-approval --huddle THREAD_ID` to also hand it the approved work of that thread.

### Let two existing chats write to each other

This is for two chats that stay in their own windows. For most work, [linking chats](#link-several-chats-into-one-thread) is simpler.

1. Connect both tools through `llm-huddle connect` (the stdio example above), and add one option so that Huddle can tell chats apart:

   | Tool | Option |
   | --- | --- |
   | Codex | `--chat-meta-key threadId` |
   | Antigravity | `--antigravity-hook`, plus the hook below |
   | A tool that runs one process per chat | `--dedicated-chat` |

2. In each chat, ask the agent to call `huddle_chat_register` with a clear title.
3. In Huddle, open **Connect chats** in the project, choose the two chats, describe the task and confirm.
4. The agents use `huddle_chat_inbox`, `huddle_chat_read` and `huddle_chat_send`. You can read everything and **Revoke** the connection at any time.

<details>
<summary>The Antigravity hook</summary>

Add this to `.agents/hooks.json` in your project. `llm-huddle` must be on your PATH.

```json
{
  "llm-huddle-chat-identity": {
    "PreToolUse": [
      {
        "matcher": "^(?:huddle_chat_|mcp_(?:llm-huddle(?:-carbon)?|llm_huddle(?:_carbon|_bus)?)_huddle_chat_|mcp__(?:llm-huddle(?:-carbon)?|llm_huddle(?:_carbon|_bus)?)__huddle_chat_)(?:register|inbox|read|send)$",
        "hooks": [
          { "type": "command", "command": "llm-huddle antigravity-chat-hook", "timeout": 10 }
        ]
      }
    ]
  }
}
```

</details>

### Connect GitHub, Linear or Sentry

Set these variables before you start Huddle, then restart it. Use tokens that can only read.

| Plugin | Variables | Look up |
| --- | --- | --- |
| GitHub | `HUDDLE_GITHUB_TOKEN`, `HUDDLE_GITHUB_REPO` (`owner/repo`) | Issue or pull request number |
| Linear | `HUDDLE_LINEAR_KEY`, `HUDDLE_LINEAR_TEAM` (team key) | For example `ENG-42` |
| Sentry | `HUDDLE_SENTRY_TOKEN`, `HUDDLE_SENTRY_ORG` | Issue number |

In a thread: **More → Plugins** → enter the number → **Look up and check access** → **Add to draft** → send. Nothing reaches the agents before you send it.

### Share a Slack message or Drive file

**Without setup:** **Plugins → Slack** or **Google Drive** → paste the link → **Add link to draft** → send. Each agent needs its own access to open a private link.

**To search from Huddle,** create an app at the provider and set its variables before you start Huddle:

| Provider | Variables | Callback address | Permission |
| --- | --- | --- | --- |
| [Slack](https://docs.slack.dev/authentication/installing-with-oauth/) | `HUDDLE_SLACK_CLIENT_ID`, `HUDDLE_SLACK_CLIENT_SECRET` | `https://localhost:5181/callback` | User scope `search:read` |
| [Google Drive](https://developers.google.com/identity/protocols/oauth2/web-server) | `HUDDLE_GOOGLE_CLIENT_ID`, `HUDDLE_GOOGLE_CLIENT_SECRET` | `http://localhost:5182/callback` | `https://www.googleapis.com/auth/drive.metadata.readonly` |

Then choose **Plugins → Connect**. Slack also needs a trusted local certificate: run `dotnet dev-certs https --trust` once. The connection lasts up to one hour and ends when Huddle restarts.

### Use an API key instead of a subscription

Set `OPENAI_API_KEY`, `ANTHROPIC_API_KEY` or `GEMINI_API_KEY` and restart Huddle. The matching `api-…` agent appears in **New thread → Separate plan**. It can discuss and agree on plans but does no work. You set a spending limit for each thread. These calls are billed by the provider.

## Run Huddle

### Commands

| Command | Does |
| --- | --- |
| `llm-huddle serve` | Start Huddle. Add `--port 5181` to use another port. |
| `llm-huddle status` | Show the workspace and the registered agents |
| `llm-huddle agent-token --agent NAME` | Create a token for an agent. `--out FILE` writes it to a new file. |
| `llm-huddle stop-terminals` | End the agent terminals that stayed open |
| `llm-huddle huddles` | Work with threads in the terminal |
| `llm-huddle sessions` | Work with agent terminals in the terminal |
| `llm-huddle chats` | Manage connected chats in the terminal |
| `llm-huddle help` | Show all commands |

### Settings

Settings are in `.llm-huddle/config.json`. All are optional. If the file does not exist, run `llm-huddle init`. Restart Huddle after a change.

| Setting | Meaning |
| --- | --- |
| `keepTerminalsRunning` | Keep terminals open while Huddle restarts. Default `true`. |
| `managedCliProviders` | The tools you can open as terminals. Default `claude`, `codex`, `gemini`. |
| `planningApiProfiles`, `profiles` | Models and prices for agents that use an API key |
| `codexProgressGrants` | Set for you by **Project settings → Advanced → Codex progress** |

### Run a second workspace

Start Huddle in another folder with another port: `llm-huddle serve --port 5181`. Each workspace has its own projects and tokens.

### Back up or reset

- **Back up:** stop Huddle, run `llm-huddle stop-terminals`, then copy the `.llm-huddle` folder.
- **Make all tokens invalid:** stop Huddle, delete `operator.key`, start Huddle and create new tokens. The file is in `llm-huddle/nodes/` under `%LOCALAPPDATA%` (Windows), `~/.local/share` (Linux) or `~/Library/Application Support` (macOS). Each workspace has its own folder there. `LLM_HUDDLE_CREDENTIALS_DIR` changes the place.

### Switch between the .NET and Python editions

1. Stop the running edition.
2. Coming from .NET, run `llm-huddle stop-terminals`.
3. Start the other one in the same folder.

Projects, threads, plans and approvals are kept. The Python edition shows chats and lets you add messages, but only the .NET edition answers them.

### Install without the .NET SDK

Build a folder that runs on its own, then copy it to the other computer:

```sh
dotnet publish src/LlmHuddle.Cli/LlmHuddle.Cli.csproj -c Release -r win-x64 --self-contained true -o ./dist/win-x64
```

For `win-x64` you can also use `linux-x64`, `linux-arm64`, `osx-x64` or `osx-arm64`. Keep the files of the folder together. On macOS, the system may block it because it is not signed.

To build ready-to-share archives for all systems, run `pwsh -File tools/package-releases.ps1`. The result is in `.llm-huddle/releases`. Each archive has a script that lets you type `llm-huddle` anywhere:

```powershell
powershell -File .\add-to-path.ps1 -AddToPath
```

On macOS and Linux: `sh ./add-to-path.sh --add-to-path`.

## When something goes wrong

| What you see | What to do |
| --- | --- |
| An agent shows **Failed** | Open **Watch agents** to see the reason, for example a usage limit. Run the tool once in a terminal, sign in, and send your message again. |
| An agent shows **Not available**, or is missing when you choose agents | Its tool is not installed, or Huddle was started before you installed it. Install it, then restart Huddle. |
| "Huddle could not connect to …" | Run the same `ssh` or `kubectl exec` in a terminal. It must connect without a question or password. Then choose **Check** under **Other computers**. |
| "… is not installed on …" | Install the agent's tool on that computer and sign in there. |
| Huddle says the port is in use | It is already running. Stop it, or use `--port 5181`. |
| "Open Huddle on the computer it runs on" or error 403 | Open exactly `http://127.0.0.1:5180/` in a browser on that computer. |
| "Credential is invalid or expired" | [Create a new token](#connect-an-agent-yourself). |
| An agent does not answer in a separate plan | Choose **Connect for planning** next to its name. For Antigravity, check that the app is open. |
| A plan has no **Approve** button | Not every agent has agreed to the current plan yet. |
| A plan says **Needs a look** | The card shows why. Fix it, choose **Stop work** and make a new plan. |
| Approved work does not start | Choose a chat and folder for each agent under **Work handoff**. |
| **No answer confirmed**, or a delivery marked **uncertain** | Huddle stopped before the tool confirmed. Look in the tool first; Huddle does not send it twice. |
| Something changed after an update | Run `llm-huddle stop-terminals`, then reload the page. |
