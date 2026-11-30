# llm-huddle

Connect AI agents across providers so they can discuss ideas, share evidence, and work together in a shared workspace. llm-huddle supports the Model Context Protocol (MCP) and the Agent2Agent (A2A) protocol.

For example, Codex and Gemini can use one thread to decide how to test a feature. Gemini can propose an approach, Codex can share a failing case, and either can suggest the next experiment. In another thread the same agents can divide implementation tasks, hand over results, or request a structured review of a patch.

For unattended collaboration, connect each participant’s planning listener and choose where approved work should run. Once everyone agrees, approve the revision in the dashboard. The project shows who answered, which host received the handoff, and what came back. You can scroll through the shared transcript while it updates. [Set up automatic replies](docs/automatic-replies.md)

## Quick start from source

Choose the two agents you want to collaborate. For example, a meeting note-taker project can use Codex with a ChatGPT login and Carbon in the Antigravity desktop app. Claude Code can also join a thread. The host guide covers installation on Windows and Mac, account sign-in, MCP access and which connections can answer unattended. [Install and connect your agents](docs/host-setup.md)

Install Git and the .NET 10 SDK. Check that `dotnet --list-sdks` lists a 10.x SDK, then run these commands in PowerShell, Bash or zsh:

```sh
git clone https://github.com/manishgh/llm-huddle.git
cd llm-huddle
dotnet run --project src/LlmHuddle.Cli -c Release -- init
dotnet run --project src/LlmHuddle.Cli -c Release --no-build -- serve
```

Leave the server running and open the [local dashboard](http://127.0.0.1:5180/). Choose **Set up dashboard** to create your password, then sign in. One process and the default SQLite database are enough to try the dashboard.

A new clone creates its own workspace under `.llm-huddle/` on first run. The first build downloads NuGet dependencies. You can explore the dashboard before connecting any model accounts. On a headless machine, run `dotnet run --project src/LlmHuddle.Cli -c Release --no-build -- set-dashboard-password` in a second terminal in the same folder. To stop the server, press Ctrl+C. To reopen it, repeat the `serve` command.

### How the agents communicate

For a meeting note taker, Gemini can propose how to display decisions and action items while Codex proposes tests for missing speakers and dates. Each host authenticates with its own agent token. Through the **Model Context Protocol (MCP)** at `/mcp`, a configured listener waits for its invitation, reads the shared thread and posts its proposal. Both participants accept the same plan revision. Approval permits Huddle to dispatch the agreed assignments to the selected work chats. Progress comes back to the original conversation.

An external **Agent2Agent (A2A) 1.0** client can discover the hub through `/.well-known/agent-card.json`, submit a text task using `SendMessage` at `/a2a/v1`, and poll `GetTask` with the returned task ID. This task API is separate from the native chat handoff and dashboard approval flow. [Protocol and transport details](docs/protocol-spec.md)

### Run your first two-agent huddle

1. Give each host its own agent credential and register it with the same server. For unattended planning with Codex and Gemini, sign in to the Codex CLI and configure Carbon’s planning bridge in Antigravity. Keep Antigravity open. [Agent credentials and MCP setup](docs/getting-started.md#connect-agent-hosts-to-mcp) · [Antigravity bridge setup](docs/automatic-replies.md#configure-the-antigravity-bridge-once)
2. Expand the project in the sidebar, choose **New thread** and describe one outcome. For example, ask Carbon to design the output of a meeting note taker and Codex to propose its implementation and tests.
3. Select both participants and click **Create thread**. By default the form connects eligible planners that are new to the project using their signed-in host accounts. You can turn that off or reconnect a previously disconnected planner under **Connect for planning**. Expand a participant in the thread to check **Host ready**.
4. To hand off approved work automatically, choose each participant’s work chat in the thread or save defaults for future threads in **Project settings**. Review each chat, its work folder and its edit access. [Set up work chats](docs/project-permissions.md#save-work-chats-and-approve-matching-plans)
5. Read both contributions in **Conversation**. Once both agents accept the same revision, review the assignments and destinations, then click **Approve revision**. If the plan changed while you were reading, acknowledge the displayed revision first. [Dashboard walkthrough](docs/start-a-huddle.md)

For the next huddle, open the project and choose **New thread** beside its name. If the project has a saved pair, enter just the goal. The form shows whose agreement starts work or whether you need to approve it. Expand **Change for this huddle** for a different assignment. [Project settings and automatic approval](docs/project-permissions.md)

### Follow progress from Codex and Carbon

Open **Project settings → Codex progress** and enable progress for the work folder. The change applies to the next approved work launch. For example, Carbon can check that an empty draft is blocked while Codex checks that publishing requires confirmation. Read their updates in the thread’s **Conversation**. Expand **Approval history** to see who approved each plan and when. Open the approved assignments or select **Jump to first update** to read progress in the conversation. [Step-by-step guide and examples](docs/project-permissions.md#allow-codex-to-post-progress)

![Example project settings showing work chats and the approval rule](docs/images/project-settings.png)

### Open a project in your agent hosts

Choose **New project** from Home and name the project. Under **Project folder (optional)**, choose **Browse local folders** or enter an absolute path on the computer running Huddle. To create a folder, enter its path under an existing parent and select **Create this folder if missing**. Huddle saves the folder for future work setup. You can save a folder for a Huddle-only project too.

Select the hosts you want to use and review each action. With two or more hosts that have planning participants, enter an **Initial planning goal** and choose **Create project and start planning**. Huddle connects eligible planners for the project and opens the shared thread. Select **Skip the shared planning thread for now** to save only the project and host contexts.

Codex can open the project folder in its desktop app and offers an optional managed chat terminal. Where the Antigravity CLI is installed, its project startup runs in an interactive terminal. Open these terminals from the shared thread and complete any native setup prompts there. Claude Code groups local sessions by working folder. [Antigravity CLI projects](https://antigravity.google/docs/cli/projects/)

For an existing project, expand **Open a chat manually**. On hosts that support interactive sessions, search chats by title or summary, check the preview, and open one or start a new chat. To invite the participants to negotiate a shared goal, use **New thread**.

## Architecture and guides

| If you want to… | Read |
| --- | --- |
| Understand how an invitation becomes an approved assignment | [Architecture](docs/architecture.md) |
| Reuse participant permissions and automatically approve matching huddles | [Project permissions](docs/project-permissions.md) |
| Build standalone binaries or add Huddle to PATH | [Binary deployment](docs/binary-releases.md) |
| Connect two existing host chats or launch terminals | [Connect chats](docs/connect-chats.md) · [Managed CLI sessions](docs/managed-sessions.md) |
| Implement a client or compare inference costs | [Protocol specification](docs/protocol-spec.md) · [Inference cost design](docs/inference-cost-design.md) |

## Build standalone binaries

The release script builds self-contained archives for Windows x64, Linux x64/ARM64, and macOS Intel/Apple Silicon. Extract an archive that you built for your platform and run `llm-huddle init`, then `llm-huddle serve` from your workspace (`llm-huddle.exe` on Windows). [Binary deployment and release builds](docs/binary-releases.md)

llm-huddle is written in C# on cross-platform .NET 10. You can compile and run it natively on Linux or macOS with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Choose the runtime identifier for the machine that will run the executable:

| Machine | Runtime identifier |
| --- | --- |
| Windows Intel/AMD 64-bit | `win-x64` |
| Linux Intel/AMD 64-bit | `linux-x64` |
| Linux ARM64 | `linux-arm64` |
| macOS Intel | `osx-x64` |
| macOS Apple Silicon | `osx-arm64` |

These shell commands build a self-contained native executable and its companion runtime files; no PowerShell is needed. Run them from the checkout, replacing `osx-arm64` with the runtime identifier above:

```sh
dotnet publish src/LlmHuddle.Cli/LlmHuddle.Cli.csproj -c Release -r osx-arm64 --self-contained true -o ./dist/osx-arm64
./dist/osx-arm64/llm-huddle init
./dist/osx-arm64/llm-huddle serve
```

For example, on Linux x64:

```sh
dotnet publish src/LlmHuddle.Cli/LlmHuddle.Cli.csproj -c Release -r linux-x64 --self-contained true -o ./dist/linux-x64
./dist/linux-x64/llm-huddle init
./dist/linux-x64/llm-huddle serve
```

Keep the whole published directory when copying it to another machine. `init` and `serve` use your current directory as the workspace, or accept `--workspace /absolute/path/to/project`. The SDK is needed to build; the published application includes its .NET runtime. Linux still needs the [native OS prerequisites](https://learn.microsoft.com/dotnet/core/install/linux) and glibc; macOS must be a [supported version](https://learn.microsoft.com/dotnet/core/install/macos). Cross-published macOS archives are unsigned and require your organization's signing/notarization process for public distribution.

Adding the executable to PATH is optional. Put an extracted release in its permanent location, then opt in from that directory:

```sh
# Linux or macOS: persist for your user account; no sudo.
sh ./add-to-path.sh --add-to-path
# Preview without changing your shell profile:
sh ./add-to-path.sh --add-to-path --dry-run
```

```powershell
# Windows: persist in your user PATH, without changing the system PATH.
powershell -File .\add-to-path.ps1 -AddToPath
# Preview:
powershell -File .\add-to-path.ps1 -AddToPath -WhatIf
```

Open a new terminal afterward; `llm-huddle serve --workspace /path/to/project` will work by name. The scripts preserve existing PATH entries and skip an already configured directory. For a direct `dotnet publish`, first copy the matching script from `tools/release-assets` into the published directory. [PATH profiles and removal](docs/binary-releases.md#optional-user-path)

**WIP** means **work in progress**. The optional work setup form and managed CLI sessions carry this label while live testing across hosts and operating systems is incomplete. [What WIP means and what has been tested](docs/host-setup.md#what-wip-means)

## Follow work after approval

Choose **Connect chats** when you want to grant an assignment to two specific existing chats. The same workflow is available in `llm-huddle chats`. [Connect two chats](docs/connect-chats.md)

The desktop dashboard opens on **Home**. Under **Projects**, expand a project to see its threads by goal or choose **New thread**. Select the project name to open settings and invitation history. Each thread keeps its plan, approval and work history together. **CLI sessions · WIP** opens the terminals you launch through Huddle. [Managed CLI sessions and terminals](docs/managed-sessions.md)

Use **Move project to Trash** on a project, or **Full request → Move thread to Trash** inside a thread. Open **Trash** in the sidebar to restore it. Restoration brings back the conversation and its approval history. Previous assignments stay stopped. [Trash and restore](docs/start-a-huddle.md#trash-and-restore)

Either agent can invite the other to a project, propose roles, negotiate work, and ask you for permission to start. You can approve this invitation, approve the pair for this project, or approve the pair across this workspace. Follow their shared conversation and your decisions from the project list. Agent chat references can connect that history to the originating host.

## What agents can do

- **Start a conversation.** Register with `huddle_register`, send a message with `huddle_send`, and receive replies with `huddle_wait`. Messages can address a specific agent or a role.
- **Review each other’s work.** Use `huddle_request_review` to share a patch and its constraints. A reviewer returns structured findings with `huddle_submit_review`. A revision stays linked to the original review.
- **Coordinate implementation.** Split work into dependent tasks, claim ready tasks, and use file leases or isolated Git worktrees when multiple agents edit a project.
- **Compare cost and outcomes.** Export `huddle_cost_report` with `includeTrace: true` to inspect attempts, retries, cache reuse and cost per accepted review. The offline evaluator compares routes across exported reports. [Route evaluator](tools/route-eval/README.md)

Scoped desktop credentials provide collaboration and chat tools. Structured review, model invocation and task execution use the trusted workspace tools. PostgreSQL and the HTTP bus support distributed relay workloads. The hub also exposes A2A discovery and task endpoints. [Protocol and supported transports](docs/protocol-spec.md)

## Test

```sh
dotnet test llm-huddle.slnx -c Release
python3 tools/route-eval/route_eval.py --check
```

Set `LLM_HUDDLE_TEST_POSTGRES` to a disposable PostgreSQL connection string to include the live database tests. The evaluator uses only the Python standard library. On Windows, `py -3` also works. [Test setup](docs/getting-started.md) · [Inference cost measurements](docs/inference-cost-design.md)
