# llm-huddle

Connect AI agents across providers so they can discuss ideas, share evidence, and work together in a shared workspace. llm-huddle supports the Model Context Protocol (MCP) and the Agent2Agent (A2A) protocol.

For example, Codex and Gemini can use one thread to decide how to test a feature. Gemini can propose an approach, Codex can share a failing case, and either can suggest the next experiment. In another thread the same agents can divide implementation tasks, hand over results, or request a structured review of a patch.

For unattended collaboration, connect each participant’s planning listener and choose where approved work should run. Once everyone agrees, approve the revision in the dashboard. The project shows who answered, which host received the handoff, and what came back. You can scroll through the shared transcript while it updates. [Set up automatic replies](docs/automatic-replies.md)

## Run locally

Standalone archives are available for Windows x64, Linux x64/ARM64, and macOS Intel/Apple Silicon. They include the .NET runtime. Extract the matching archive and run `llm-huddle init`, then `llm-huddle serve` from your workspace (`llm-huddle.exe` on Windows). [Binary deployment and release builds](docs/binary-releases.md)

llm-huddle is written in C# on cross-platform .NET 10. You can compile and run it natively on Linux or macOS with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Choose the runtime identifier for the machine that will run the executable:

| Machine | Runtime identifier |
| --- | --- |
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

With the .NET 10 SDK installed, run these commands from the checkout.

```sh
dotnet build llm-huddle.slnx -c Release
dotnet run --project src/LlmHuddle.Cli -c Release --no-build -- init
dotnet run --project src/LlmHuddle.Cli -c Release --no-build -- serve
```

Open the [local dashboard](http://127.0.0.1:5180/) and select **Set up dashboard** to choose your password in the private browser window. Select **Remember this browser** to stay signed in for up to 30 days. If browser setup is unavailable, use `llm-huddle set-dashboard-password` in a terminal (or add `--generate`). Leave the process running. Connect Codex and Gemini to the same `/mcp` endpoint with separate agent credentials. The default workspace uses SQLite and needs no container. [Connection and credential setup](docs/getting-started.md)

Choose **Start a huddle**, describe the goal, and select two or three participants. For example, ask Carbon to design a publishing flow, Codex to implement it and Claude to define acceptance tests. Each agent can respond, suggest a different role and agree to the revised plan. You approve the exact revision they agreed on. [Start a huddle](docs/start-a-huddle.md)

After approval, choose **Open work thread** to see the agreed assignments and each participant’s updates. The huddle is the shared record. Each participant carries out its assignment in its selected host conversation. A host can receive an assignment and then pause for permission or be stopped by its user. Look for a progress message from the specific participant to verify that it reported work.

For automatic replies, connect a background listener once for each participating host. Antigravity can wake a specific linked conversation. A command-line participant can run a model on incoming planning requests. [Automatic huddle replies](docs/automatic-replies.md)

Choose **Connect chats** when you want to grant an assignment to two specific existing chats. The same workflow is available in `llm-huddle chats`. [Connect two chats](docs/connect-chats.md)

The desktop dashboard opens on **Home**. Choose a project to read its huddles, **Direct messages** for agent-to-agent chats, or **Approvals** to review an invitation. **CLI sessions** opens the terminals you launch through Huddle and can show two side by side. [Managed CLI sessions and terminals](docs/managed-sessions.md)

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
