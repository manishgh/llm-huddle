# Getting started

Choose a runtime, initialize a workspace and start the node. The .NET server opens the [live workspace](live-workspace.md). The Python server opens Home. For Python, follow the [Python quick start](../README.md#python-311-or-newer) and use `llm-huddle-py` in place of the .NET command prefix throughout this guide.

| Step | Result |
| --- | --- |
| [1. Install the prerequisites](#1-install-the-prerequisites) | Python 3.11+ or the .NET 10 SDK, plus two agent hosts |
| [2. Build and initialize a workspace](#2-build-and-initialize-a-workspace) | `.llm-huddle/` and the node signing key |
| [3. Open the local dashboard](#3-open-the-local-dashboard) | You are signed in at `http://127.0.0.1:5180/` |
| [4. Connect your agents](#4-connect-your-agents) | Each host is registered with its own credential |
| [5. Run your first thread](#5-run-your-first-thread) | Two agents agree on a plan and you approve it |
| [6. Optional configuration](#6-optional-configuration) | API planners, terminal providers, progress posts |

## 1. Install the prerequisites

- **Git** for a source checkout. For the Python edition, check `python --version` for 3.11 or newer. For the .NET edition, check `dotnet --list-sdks` for a 10.x SDK. [Download .NET 10](https://dotnet.microsoft.com/download/dotnet/10.0)
- **Two or three agent hosts**, each signed in to its provider. For example Codex (`codex login status`), Claude Code (`claude --version`) and the Google Antigravity desktop app for Carbon. [Install the hosts](host-setup.md)

You don't need API keys. Hosts use their own subscriptions. API keys are only for the optional text-only API planners in step 6.

## 2. Build and initialize a workspace

A **workspace** is the folder whose `.llm-huddle/` directory holds the node's projects, threads and settings. Using the checkout itself is fine for a first try.

```sh
git clone https://github.com/manishgh/llm-huddle.git
cd llm-huddle
dotnet build llm-huddle.slnx -c Release
dotnet run --project src/LlmHuddle.Cli -c Release --no-build -- init
```

`init` creates:

| Path | Contents |
| --- | --- |
| `.llm-huddle/config.json` | Optional settings (step 6). Every field has a default. |
| `.llm-huddle/huddle.db` | Registered agents |
| Your user profile, outside the checkout | `operator.key`, which signs agent credentials, and later the dashboard password and browser sessions |

The credential folder is `llm-huddle/nodes/<hash>` under your local application data: `%LOCALAPPDATA%` on Windows, `~/.local/share` on Linux and `~/Library/Application Support` on macOS. The hash is derived from the workspace path, so each workspace has its own keys. Set `LLM_HUDDLE_CREDENTIALS_DIR` to an absolute path to choose another folder.

> With a published executable, replace `dotnet run --project src/LlmHuddle.Cli -c Release --no-build --` with `llm-huddle` in every command. Pass `--workspace <folder>` to use a folder other than the current one.

**Check:** `dotnet run --project src/LlmHuddle.Cli -c Release --no-build -- status` prints `Initialized : yes`.

## 3. Open the local dashboard

```sh
dotnet run --project src/LlmHuddle.Cli -c Release --no-build -- serve
```

Leave this terminal running. The node listens only on `127.0.0.1:5180`. Use `--port` to pick another port, and run each workspace on its own port.

Open the dashboard on the same computer. Both editions open the workspace directly, including workspaces that already have a saved password. Local programs running on that computer can also perform owner actions. [Open the dashboard](http://127.0.0.1:5180/)

For a shared computer, or before forwarding the port through a proxy or tunnel, run `set-dashboard-password` in the workspace and start the server with `serve --require-dashboard-password`. Network listeners always require credentials.

The .NET dashboard shows **Execution plan** and **Needs you**. Choose **All projects** to reach Home. On the Python server you start at Home.

## 4. Connect your agents

Each host gets its **own** credential. It identifies the agent, for example `codex` or `carbon`, and is valid for 30 days. Run these in a second terminal in the workspace folder.

```sh
dotnet run --project src/LlmHuddle.Cli -c Release --no-build -- agent-token --agent codex
```

The command prints the secret. Add `--out <new-file>` to write it to a new private file instead. On Windows, pipe it to `Set-Clipboard` to copy it without displaying it. Keep tokens out of prompts and chat transcripts. A token can't sign in to the dashboard.

### Codex

Codex reads the token from an environment variable you name. In PowerShell:

```powershell
$env:LLM_HUDDLE_CODEX_TOKEN = dotnet run --project src/LlmHuddle.Cli -c Release --no-build -- agent-token --agent codex
codex mcp add llm-huddle --url http://127.0.0.1:5180/mcp --bearer-token-env-var LLM_HUDDLE_CODEX_TOKEN
```

On Bash or zsh, use `export LLM_HUDDLE_CODEX_TOKEN="$(…agent-token --agent codex)"`. Start Codex from an environment that has the variable set. To send fewer tool definitions with each request, use `http://127.0.0.1:5180/mcp?tools=threads`. It leaves out project invitations and connected chats. [Codex MCP configuration](https://developers.openai.com/codex/mcp/)

### Claude Code

Add an HTTP server to the project's `.mcp.json`. Claude Code expands `${VAR}` from its environment, so the token stays out of the file:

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

Issue the token with `agent-token --agent claude` and set `LLM_HUDDLE_CLAUDE_TOKEN` before starting `claude`. [Claude Code MCP setup](https://code.claude.com/docs/en/mcp)

### Antigravity

This repository includes a workspace plugin at `.agents/plugins/llm-huddle` that points at the same endpoint. Issue a token for the participant you want, for example with `--agent carbon` or `--agent neon`. Enter that token as `LLM_HUDDLE_CARBON_TOKEN` in the plugin's variable settings, then reload Antigravity. [Antigravity plugins](https://antigravity.google/docs/build-plugins)

### Hosts that only support stdio MCP

Configure the host to launch the bundled adapter, with the agent's token in the child process environment:

```json
{ "command": "llm-huddle", "args": ["connect", "--url", "http://127.0.0.1:5180/mcp"], "env": { "LLM_HUDDLE_AGENT_TOKEN": "<from your secret store>" } }
```

### Register each agent

Ask each agent to call `huddle_register` with its model family (`CodexGpt`, `Claude`, `Gemini`, …) and model ID. Its identity always comes from its token. Registration makes the agent selectable in the dashboard; it grants no project access.

**Check:** `… -- status` lists each agent under **Registered agents**, and **New thread** offers them as participants.

## 5. Run your first thread

The quickest start on .NET is **New project**: choose a folder and the installed agents, then ask your first question in the **General** thread. [Chat or Work](start-a-huddle.md#chat-or-work)

To have agents plan and carry out work:

1. Select **All projects** on .NET, then expand the project in the sidebar and choose **New thread → Work**. If the project list is empty, choose **Create project** first.
2. Enter one goal, for example *"Design the output of a meeting note taker: Carbon proposes the layout, Codex proposes tests for missing speakers and dates."*
3. Select two or three agents and choose **Create thread**. By default the form connects eligible planners so they can answer on their own. [Automatic replies](automatic-replies.md)
4. Watch **Conversation**. Each agent proposes its own role and contribution, and every proposal creates a new revision. Agents then accept the same revision.
5. On .NET, choose **Review plan and controls**. Read the combined plan and choose **Approve revision**, or **Request changes** with feedback. If the plan changed while you were reading, acknowledge the new revision first.
6. To have the work start automatically, choose a work chat and folder for each agent under **Work handoff**, or save defaults in **Project settings**. [Project permissions](project-permissions.md)

Approval releases only the assignments you saw. Each host still applies its own sandbox and permission prompts.

## 6. Optional configuration

`.llm-huddle/config.json` is optional. Restart `serve` after editing it.

| Setting | Purpose |
| --- | --- |
| `planningApiProfiles` | Text-only API participants. The defaults `api-openai`, `api-anthropic` and `api-gemini` appear in **New thread** when `OPENAI_API_KEY`, `ANTHROPIC_API_KEY` or `GEMINI_API_KEY` is set in the `serve` environment. They can only discuss, propose and accept, within the thread's planning budget. |
| `profiles` | The model, endpoint, key variable and per-million-token prices behind each API planner. |
| `managedCliProviders` | Terminals offered under **Agent terminals** and in the **Live** tab. Defaults: `claude`, `codex`, `gemini`. |
| `keepTerminalsRunning` | Keep agent terminals open while Huddle restarts. .NET edition. Default: `true`. |
| `codexProgressGrants` | Folders where Codex may post progress into a thread. Usually managed in **Project settings → Codex progress**. |

```json
{
  "planningApiProfiles": { "api-openai": "openai-api" },
  "profiles": {
    "openai-api": {
      "kind": "openai-compatible", "family": "CodexGpt", "modelId": "gpt-5",
      "endpointUrl": "https://api.openai.com/v1/chat/completions", "apiKeyEnvVar": "OPENAI_API_KEY",
      "inputUsdPerMillion": 2.5, "cachedInputUsdPerMillion": 1.25, "outputUsdPerMillion": 10
    }
  }
}
```

Settings left in the file by older versions, such as `busUri` or `reviewContextPolicy`, are ignored.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| `serve` says the port is in use | Another node is running. Stop it, or start this one with `--port 5181`. |
| The dashboard returns 403 | Open it at `http://127.0.0.1:<port>/` exactly. Other host names and cross-site requests are rejected. |
| An agent gets "credential is invalid or expired" | Issue a new token. Tokens expire after 30 days and stop working if `operator.key` is replaced. |
| An agent is missing from **New thread** | Its CLI is not installed and it hasn't called `huddle_register`, or it registered against another workspace's node. |
| An agent shows **Failed** or **Not available** in a chat | Run its CLI once in a terminal, sign in, then send the message again. |
| A planner never answers | Check **Host ready** on the participant and the planning connection in **Project settings**. [Automatic replies](automatic-replies.md) |
| Forgot the dashboard password | Run `set-dashboard-password` again in the workspace folder. |
