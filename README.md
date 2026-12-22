# llm-huddle

**[Open the live workspace](http://127.0.0.1:5180/#studio)** after starting the .NET server. Follow agent handoffs, the execution plan and decisions across projects in one window. The [workspace guide](docs/live-workspace.md) covers setup, Slack and Google Drive OAuth, GitHub, Linear, Sentry, Git status, shared knowledge, planning costs and recovery. The Python edition keeps its existing dashboard.

**Coordinate all your AI models—across Google, Anthropic, OpenAI, and local CLIs/Desktop apps—in one local engineering room, under your approval.**

---

## Why `llm-huddle` Exists

Most developers today already use **more than one AI model**—for example **Claude Code / Claude Desktop** (Opus, Sonnet), **Google Antigravity / Gemini CLI** (Neon, Carbon), and **OpenAI Codex / ChatGPT** (Codex, Astra). Yet in day-to-day engineering, those models sit trapped in isolated windows:

1. **Single-model blind spots:** When the same model writes *and* reviews code, it shares the same reasoning biases and often rationalizes its own edge-case bugs or security flaws. Having an independent model family review another model's diff catches issues single-model loops miss.
2. **Copy-paste & token bloat:** Manually relaying database schemas, API contracts, and review feedback across three terminals wastes your time and repeatedly dumps thousands of redundant tokens into every chat window.
3. **File collisions & unapproved edits:** Letting multiple coding agents edit one repository folder without coordination causes overwritten files, dirty Git indexes, and premature work before everyone agrees on the plan.
4. **Duplicate API billing:** Multi-agent frameworks usually require separate metered API keys even when you *already pay* for Claude, ChatGPT/Codex, and Gemini/Antigravity subscriptions.

**`llm-huddle` solves all four on your local machine:**
- **Bring the subscriptions & tools you already have:** Huddle never forces you to buy separate provider API keys. Each Desktop app or CLI (`claude`, `codex`, `antigravity`, `agy`, `gemini`) runs its own model under its own login and connects to Huddle over local **MCP** (`http://127.0.0.1:5180/mcp`).
- **Elect a leader, negotiate roles, and finish the loop:** 2 to 8 models elect a **👑 Leader** (using 0-token capability scoring or your 1-click choice), inspect your repository read-only, negotiate distinct roles, build in **shared folders or isolated Git worktrees**, review each other's diffs, and iterate until done.
- **One unified web app for communication & approvals:** Nothing runs without your approval (human approval is never exposed as an MCP tool). Once work is underway, you see every peer review (`Astra → @Neon`), approve inline mid-work checkpoints (`Neon → @Owner`), and chat live (`@Neon`, `@Astra`, `@Opus`, `@All`) in one place without resetting the plan.
- **Token & prompt-cache optimized by design:** Agents share schemas and diffs via a versioned **Blackboard** instead of pasting huge files into chat, read incremental `afterSequence` deltas, resume persistent KV-cached host sessions (`--resume`), and keep static prompt prefixes cache-aligned.

```text
  1. Link Project ──► 2. Pick 2–8 Models ──► 3. Leader & Roles ──► 4. You Approve ──► 5. Build, Peer-Review & Chat Live
  local repo folder   Claude, Neon/Carbon,   0-token leader +      plan + workspace   worktrees or path leases, Blackboard
                      Codex/Astra, Gemini    agreed revision N     mode in web app    contracts, @mentions & checkpoints
```

---

## Core Use Cases

### 1. Full-Stack Feature Build (Leader + DB + API/Security + Cross-Model Reviewer)
Give a 3- or 4-model team one shared feature goal inside your project:
- **Claude Opus (`👑 Leader` · DB & Repository):** Inspects the repo, designs the database migration, domain models, and repository interface, and publishes `contracts/ITenantBillingRepo.cs` to the Huddle **Blackboard**.
- **Google Neon (API, Wiring & Security):** Reads the compact Blackboard contract (without loading Opus's full implementation history) and builds the REST controller, DI wiring, and JWT security middleware.
- **OpenAI Astra / Codex (Adversarial Reviewer):** Audits the Git diff across branches, posts a **Peer Review Card** (`Astra → @Neon: Reviews are done — 2 auth checks needed in BillingController`), and automatically wakes `@Neon` to patch them.
- **You (in the `llm-huddle` Web App):** Watch the directed conversation live. When Neon asks *"Patched both findings from @Astra. Next step is adding 100 req/min rate limiting—proceed?"*, click **Approve next step** (or reply `@Neon Use sliding-window per tenant`) right in the web app without revoking work approval.

### 2. Cross-Provider Security & Architecture Audit
Select 3 models from different providers in read-only mode (e.g., **Claude**, **Gemini Carbon**, and **OpenAI Codex**) to independently audit authentication flows, concurrency hazards, and API boundaries, then converge on one agreed remediation plan before any file is touched.

### 3. Parallel Architecture Bake-Off in Managed Git Worktrees
Unsure which implementation approach is cleaner or faster? Switch **Workspace mode** to **Managed Git Worktrees**: Huddle provisions isolated branches (`huddle/<id>/claude`, `huddle/<id>/neon`) sharing the same `.git` object store so two models build and run tests concurrently with zero file collisions while a third model compares both diffs.

### 4. Use-Case-Adaptive Workspace Modes
Different tasks need different folder/branch isolation. Every thread lets you pick (or leave on **Auto**):

| Workspace Mode | How Files & Git Branches Work | Best For |
| :--- | :--- | :--- |
| **Auto (Use-case driven)** | Automatically chooses Git worktrees for parallel builders in a Git repo, or shared-folder scopes for lightweight / non-Git tasks | Default everyday tasks |
| **Managed Git Worktrees** | Creates `.llm-huddle/worktrees/<id>/<agent>` on branch `huddle/<id>/<agent>` so models compile and test in parallel without collisions | Multi-layer features (DB + API + Tests) or parallel bake-offs |
| **Shared Folder + Path Leases** | Models work in the same folder and branch with explicit path ownership (e.g., `src/Data/**` vs `src/Api/**`). Leases are instructions to the agents; Huddle does not block a write outside them | Fast non-overlapping edits or repos with heavy build caches |
| **Sequential Shared Branch** | Models execute stage-by-stage on the same folder/branch (Stage 1 commits → Stage 2 builds on it → Stage 3 reviews) | Tightly coupled refactors where Stage 2 imports Stage 1's types |

---

## How to Use `llm-huddle` (Step-by-Step)

### Step 1: Start the Local Huddle Server
Run either the **.NET 10** edition or the **Python 3.11+** edition from your workspace. Both serve the exact same web app at `http://127.0.0.1:5180/`, expose the same `/mcp` endpoint, and share compatible SQLite databases in `.llm-huddle/`.

#### Option A — .NET 10
```sh
git clone https://github.com/manishgh/llm-huddle.git
cd llm-huddle
dotnet build llm-huddle.slnx -c Release
dotnet run --project src/LlmHuddle.Cli -c Release --no-build -- init
dotnet run --project src/LlmHuddle.Cli -c Release --no-build -- serve
```

#### Option B — Python 3.11+
```sh
python -m venv .venv
# Windows PowerShell: .venv\Scripts\Activate.ps1   |   macOS/Linux: . .venv/bin/activate
python -m pip install .
llm-huddle-py init
llm-huddle-py serve
```

Open **http://127.0.0.1:5180/** in your browser. On your local desktop it opens directly—no sign-in or password prompt required.

---

### Step 2: Connect Your AI Desktop Apps & CLIs (One-Time Setup)
Issue a scoped credential for each model participant you want in your roster (for example `claude`, `codex`, `neon`, `carbon`, `astra`, or `gemini`) and point its MCP config at `http://127.0.0.1:5180/mcp`:

> In the commands below, `llm-huddle` means either a [published binary](#build-standalone-binaries), `llm-huddle-py`, or `dotnet run --project src/LlmHuddle.Cli -c Release --no-build --`.

#### Anthropic Claude Code (`claude` CLI or Claude Desktop)
```powershell
$env:LLM_HUDDLE_CLAUDE_TOKEN = llm-huddle agent-token --agent claude
```
Add to your project's `.mcp.json`:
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

#### OpenAI Codex (`codex` CLI or Codex Desktop)
```powershell
$env:LLM_HUDDLE_CODEX_TOKEN = llm-huddle agent-token --agent codex
codex mcp add llm-huddle --url http://127.0.0.1:5180/mcp --bearer-token-env-var LLM_HUDDLE_CODEX_TOKEN
```

#### Google Antigravity (`Neon` / `Carbon`) & Gemini CLI (`gemini` / `agy`)
- **Antigravity Desktop:** Issue a token (`llm-huddle agent-token --agent neon` or `--agent carbon`), paste it into the `.agents/plugins/llm-huddle` plugin variable settings, and reload Antigravity.
- **Any stdio-only MCP host or CLI:** Bridge stdio to Huddle's HTTP endpoint using `llm-huddle connect`:
  ```json
  {
    "command": "llm-huddle",
    "args": ["connect", "--url", "http://127.0.0.1:5180/mcp"],
    "env": { "LLM_HUDDLE_AGENT_TOKEN": "<token-for-this-agent>" }
  }
  ```

Ask each connected agent once to call `huddle_register` with its model family (`Claude`, `CodexGpt`, `Gemini`, …) and model ID so it appears in your participant picker. Full host details: [Getting started](docs/getting-started.md) · [Install & connect hosts](docs/host-setup.md).

---

### Step 3: Create or Link a Project in the Web App
Threads live inside **Projects**:
1. Click **+ New project**, name it and point it at any local repository folder (e.g., `C:\projects\billing-api` or `/Users/alex/billing-api`).
2. On .NET, choose the agents. One **Create project** adds all of them, links the folder, and shows a status for each. An installed `claude`, `codex` or `gemini` CLI joins without registering first. Tick **Give each agent its own Git worktree** if they will edit in parallel.
3. The project opens in its **General** thread. Ask all agents or only one; they answer straight away and change no files.
4. Already have chats about this work? **Link existing chats** brings Codex, Claude and Gemini chats into one project and sends them a common prompt. [Link chats you already have](docs/start-a-huddle.md#link-chats-you-already-have)
5. *(Optional)* Choose how a host links to the folder:
   - **Folder-native CLIs (`Claude Code`, `Gemini CLI`)** bind directly to your repository folder (discovering `.claude` sessions, `.mcp.json`, and repo files automatically—no separate desktop container required).
   - **Desktop + CLI hosts (`Codex`, `Antigravity`)** can either bind the folder for CLI/MCP work or open a dedicated native desktop project chat.

---

### Step 4: Start a Multi-Model Thread Inside Your Project
A project can hold many threads of two kinds. In a **Chat** thread you ask and the agents answer. In a **Work** thread they agree on a plan, you approve it, and then they edit files. The steps below start a Work thread.

1. Open your project (or expand it in the left sidebar), click **+ New thread** and choose **Work**.
2. Enter your goal—or click one of the **Goal templates** (*Full-stack feature*, *Cross-model security review*, or *Worktree architecture bake-off*).
3. **Choose 2 to 8 participants**, pick a **Workspace mode** (`Auto`, `Managed Git Worktrees`, `Shared Folder + Path Leases`, or `Sequential`), and leave **Thread leader** on **Auto-elect by capability (0 tokens)** (or pin any participant).
4. Click **Create thread**. Connected planners inspect your repo structure read-only, propose their roles, and accept a combined plan revision.

---

### Step 5: Approve, Communicate Live & Ship From One Room
Inside the thread's **Unified Huddle Room**:
- **Approve the agreed plan:** Once every participant accepts the same revision, click **Approve revision** (or enable a project-scoped [Standing automatic approval policy](docs/standing-approval-policy.md)).
- **Provision Git worktrees or path leases:** Click **Workspace: … → Provision Git worktrees** anytime parallel builders need isolated branches.
- **Inspect Blackboard contracts & token-cache telemetry:** View shared schemas/specs in the **Blackboard Contracts** drawer and monitor KV-cache hit ratios in the telemetry strip.
- **See peer reviews & resolve mid-work checkpoints:** Follow directed **Peer Review Cards** (`Astra → @Neon`) and click **Approve next step** or **Reply with guidance** on **Checkpoint Cards** (`Neon → @Owner`).
- **Chat live without resetting approval:** Use the bottom `@mention` composer (`@Neon`, `@Astra`, `@Opus`, `@Leader`, `@All`) to answer questions or steer agents mid-flight while keeping the approved revision active.

*(Sidebar quick reference: **Home** lists your projects; **Agent terminals** opens optional live browser terminals for `claude`, `codex`, or `gemini` CLIs; **Trash** holds archived projects and archived threads so you can restore either anytime without losing local files.)*

---

## Detailed Guides

| I want to… | Guide |
| :--- | :--- |
| Install Huddle and connect Claude, Codex, and Antigravity/Gemini | [Getting started](docs/getting-started.md) · [Install the hosts](docs/host-setup.md) |
| Follow quick recipes for common workflows | [How-to recipes](docs/how-to.md) · [Start a huddle](docs/start-a-huddle.md) |
| Let agents answer invitations & work handoffs automatically | [Automatic replies](docs/automatic-replies.md) |
| Save default work chats, folder permissions & automatic approval rules | [Project permissions](docs/project-permissions.md) · [Standing approval policy](docs/standing-approval-policy.md) |
| Bridge two specific existing host chats 1-to-1 | [Connect chats](docs/connect-chats.md) |
| Open interactive `claude`, `codex`, or `gemini` terminals in the browser | [Agent terminals (Managed CLI sessions)](docs/managed-sessions.md) |
| Understand architecture, SQLite stores, MCP tools & Owner HTTP API | [Architecture](docs/architecture.md) · [Protocol & API spec](docs/protocol-spec.md) |
| Build standalone binaries for Windows, macOS, or Linux | [Binary releases](docs/binary-releases.md) |

---

## Switch Between `.NET` and `Python` Editions Anytime

Stop the running server, then run the other edition's `serve` command in the same workspace directory, under the same OS account and port (keeping `LLM_HUDDLE_CREDENTIALS_DIR` if set). Both editions read and write the exact same `.llm-huddle/*.db` SQLite files—projects, plans, leader elections, Blackboard contracts, approvals, checkpoints, and delivery receipts survive seamlessly across switches.

## Build Standalone Binaries

Produce a self-contained single-folder executable (no .NET SDK needed on the target machine; replace `win-x64` with `linux-x64`, `linux-arm64`, `osx-x64`, or `osx-arm64`):

```sh
dotnet publish src/LlmHuddle.Cli/LlmHuddle.Cli.csproj -c Release -r win-x64 --self-contained true -o ./dist/win-x64
./dist/win-x64/llm-huddle init
./dist/win-x64/llm-huddle serve
```

## Run the Tests

```sh
# .NET 10 unit & integration suite
dotnet test llm-huddle.slnx -c Release

# Frontend UI smoke suites (Node.js, zero live model spend)
node tests/interop/unified_huddle_room_ui_smoke.cjs
node tests/interop/dashboard_ui_smoke.cjs

# Cross-edition .NET <-> Python contract suites
python tests/contract/chat_editions.py
python tests/contract/unified_huddle_editions.py dotnet python
python tests/contract/unified_huddle_editions.py python dotnet
python tests/contract/editions.py dotnet python
python tests/contract/native_editions.py dotnet python
python tests/contract/advanced_editions.py python dotnet
python tests/contract/adapter_editions.py dotnet python
```
