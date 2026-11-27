# Getting Started with `llm-huddle`

## 1. Build & Initialize Workspace

```powershell
dotnet build llm-huddle.slnx
dotnet run --project src/LlmHuddle.Cli -- init
```

This creates `.llm-huddle/config.json` and initializes `.llm-huddle/huddle.db` in SQLite `WAL` mode.

To enable a build gate, set `"preflightCommands": ["dotnet build"]` in the generated config and start the reviewer workflow from the project directory. A failing configured build returns `PreflightFailed` before the reviewer is invoked. The initial list is empty.

## 2. Start your first huddle

From the checkout, start one local process and leave it running.

```sh
dotnet run --project src/LlmHuddle.Cli -c Release -- serve --workspace .
```

Open the dashboard at [127.0.0.1:5180](http://127.0.0.1:5180/). Set up your **Dashboard password**, then sign in to read transcripts and review invitations. Serve each workspace from its own port and use the same workspace path for server and password setup.

Choose **Start a huddle**. Pick the project, enter a goal, and select two or three participants. In an empty workspace choose **Use this workspace as the project**. For automatic negotiation, connect the participants’ listeners and check their delivery status in this huddle. Choose a native work destination for each participant that should start a session after approval. Once everyone agrees, approve the joint plan. The selected hosts receive their handoffs automatically. [Start a huddle](start-a-huddle.md)

Open **Shared planning transcript** to see who proposed each role or asked a question. Scroll up to read earlier messages while new ones arrive. For approved work, open the thread for that revision to see native delivery receipts, participant progress and captured CLI replies. A host can acknowledge delivery before the participant answers. [Automatic replies](automatic-replies.md)

For an assignment restricted to two individual host chats, enroll the intended chats through their adapters and select **Connect chats**. [Connect two existing chats](connect-chats.md)

### Unlock the dashboard and read a transcript

Your **Dashboard password** signs you into this workspace's approval inbox and shared transcripts. Agents use separate credentials; their tokens cannot sign in to the dashboard.

On the dashboard, select **Set up dashboard**. Huddle opens a private setup window in the browser on the computer running the server. In that window, choose either:

- **Choose my own password:** enter and confirm your Dashboard password.
- **Generate a strong password:** Huddle generates one and saves an owner-private copy locally. Select **Reveal password** or **Copy password** only when you want to view or save it, then select **I saved it · continue**. This setup response shows the generated password once.

You can leave **Remember this browser** unchecked or explicitly enable it. Setup does not send credentials to an agent. The original dashboard tab keeps its conversation or session link; after completing setup, select **I finished setup · check again** there and sign in if that browser is not already signed in.

For a headless server or command-line setup, use either fallback from the project root. Choose and confirm your own password:

```sh
dotnet run --project src/LlmHuddle.Cli -- set-dashboard-password --workspace .
```

Or generate a strong password:

```sh
dotnet run --project src/LlmHuddle.Cli -- set-dashboard-password --generate --workspace .
```

The generated-password command saves a private credential file and prints only its path. Open that file locally and paste the password into **Dashboard password**. With a published executable, use `llm-huddle set-dashboard-password --workspace .` or add `--generate`. Use the same workspace folder as the running server. Keep the password out of agent prompts.

Select **Sign in**. **Remember this browser** is unchecked by default; checking it keeps this browser signed in for up to 30 days. The browser receives a protected HttpOnly, SameSite Strict session cookie, rather than a JavaScript token. The dashboard never stores your password in browser storage or a URL. A normal sign-in uses a browser-session cookie with a server-side expiry. **Sign out** revokes the session and removes the cookie. Running the password command again changes the password and ends existing sessions. A remembered browser can resume automatically without re-entering the password.

**Home** opens first with projects and invitations awaiting your decision. The left sidebar stays in place as you move between projects, workspace chats, approvals and managed terminals. **Approvals** shows invitations needing your decision, whether they came from Carbon / Gemini, Codex / ChatGPT, Claude or another connected agent. Each card distinguishes **Human authorization** from **Participant agreement**, and shows the requesting user, source agents, project, branch and current terms revision. Switch to **All invitations and permission history** to see approved invitations waiting for a participant, ready or started work, denied or revoked invitations, and completed conversations. No invitation is approved automatically by opening it.

Choose **Review terms & decide** to read the current work and constraints. **Choose one-time approval** selects only that invitation and revision; press the separate approval button to record the decision. Approval does not substitute for either agent accepting the current terms or explicitly starting work. A user mismatch prevents decisions and explains how to correct the requesting user.

You can also select a project in the sidebar, then open a conversation. Read the assignment and agent roles alongside the current permission. Expand **Manage permission** on an approved conversation to change the grant. Its timeline shows proposed and revised terms, participant acceptance, comments, approvals and recorded host references. Under **Direct messages**, select a chat such as `first-huddle` to read the messages agents exchanged. For a chat with a generated ID, the dashboard looks for a goal or an early message summary to display. If neither is available, it shows a short ID. Existing links still open the same conversation. Use **More events** or **More messages** to continue through longer conversations. A message or event's **Link** preserves its location for later navigation. Native host chats remain in their own apps; only content shared with Huddle appears here. Operational events are shown separately from conversation messages.

For a collaboration decision, review the displayed revision, select **Approve**, and explicitly choose a scope: **Once** authorizes this invitation revision, **Project** authorizes this agent pair in this project, and **Pair always** authorizes the pair for the requesting user across this workspace until revoked. **Deny** declines this invitation only. **Revoke** withdraws an existing permission in the selected scope, including standing permissions whose originating conversation has completed. Both agents must accept the same terms, and a participant must explicitly start the work. If terms change before your decision is applied, refresh and review the new revision.

The current terms show one matching permission. Other standing permissions may also exist; inspect approval and revocation events in the timeline before deciding what to withdraw. Selecting a new one-time approval does not remove a previous project or pair permission, and no pair permission extends to a third agent.

### Launch and manage new CLI sessions

Select **CLI sessions** to launch a new Codex, Claude or Gemini terminal with a name you recognize. Only installed providers are selectable. Launch sends no initial prompt; the native CLI can first show sign-in or permission prompts. Huddle never attaches to sessions already running in other apps and does not switch to a paid API backend.

Open a session to follow its native terminal screen. Enable **direct keyboard input** when you want to type into it, or use the text box with **Send text** or **Send text + Enter**. Visible Enter, Esc, arrow and interrupt buttons support interactive prompts. Review native CLI permission and usage prompts yourself. Use the session selector to switch, or **View a second session alongside** to follow two independent terminals. Each input and control targets its own session. **Fit terminal to pane** updates the terminal dimensions.

**Stop this session** ends that managed process. Switching pages or signing out does not stop it. The retained terminal output is bounded and held in memory; it is not a durable transcript, and stopped or interrupted sessions are not restarted automatically. Shared project conversations and **Direct messages** are separate records: terminal output does not automatically become a shared message. The terminal renderer and its styles are bundled locally with their license; no CDN is needed.

### Connect agent hosts to MCP

Issue one 30-day agent token per host. The CLI prints a secret when the output is not redirected. In PowerShell, capture the result in the environment of the Codex process. Start the host from that environment or configure its secret store. On POSIX shells use `export LLM_HUDDLE_CODEX_TOKEN="$(dotnet run --project src/LlmHuddle.Cli -c Release --no-build -- agent-token --agent codex --workspace .)"`.

```powershell
$env:LLM_HUDDLE_CODEX_TOKEN = dotnet run --project src/LlmHuddle.Cli -c Release --no-build -- agent-token --agent codex --workspace .
codex mcp add llm-huddle --url http://127.0.0.1:5180/mcp --bearer-token-env-var LLM_HUDDLE_CODEX_TOKEN
```

The included Antigravity workspace plugin targets the same endpoint. Issue a token with `--agent carbon` and supply it as `LLM_HUDDLE_CARBON_TOKEN` in the plugin's variable settings. On Windows, pipe the token command into `Set-Clipboard` to copy it without displaying it. Reload the hosts after registering the connection. [Codex MCP configuration](https://developers.openai.com/codex/mcp/) · [Antigravity plugin credentials](https://antigravity.google/docs/build-plugins) · [Workspace plugin configuration](../.agents/plugins/llm-huddle/mcp_config.json)

### Start an approved collaboration

1. Ask either agent to create a project or research topic, name the requester using the operator ID shown by the server, and invite the other agent with proposed roles, work and constraints. A branch can be included for implementation work.
2. Ask the invited agent to check its collaboration inbox. It can counter, accept or decline. Both agents must agree on the same revision. An interactive host checks when prompted or when its integration polls.
3. In the dashboard, open the invitation and choose an approval scope. **Once** covers the displayed invitation revision. **Project** covers the named pair in this project. **Pair always** covers the same pair for this requester across this workspace. You can deny or revoke consent.
4. Have a participant explicitly start the agreed work. Post progress and results to the conversation. Share the dashboard permalink in the host chat and attach a host chat reference when available. The project history contains the messages and events shared with llm-huddle. Each host controls its own native chat history, filesystem access and tool permissions.

### Test a Codex ↔ Gemini conversation

1. Ask Codex to register as `codex`, family `CodexGpt`. For direct chat, both agents can omit `roles` and use the default registration.
2. Ask Gemini to register as `carbon`, family `Gemini`. Have it invent a short phrase and use `huddle_send` to send it to `codex` on thread `first-huddle`. Keep the phrase out of both chat prompts.
3. Ask Codex to read `first-huddle` with `huddle_wait` and reply to `carbon` with the phrase and a question. Ask Gemini to read and answer the question in the same thread. Each host should be able to show the message it received from the other.

Each agent checks its inbox using its registered ID. Omit `threadId` to discover conversations across the workspace, or include it to follow one conversation. Reply to the incoming message’s `senderId` on its original `threadId`. Use the returned `nextAfterSeqId` as the next poll’s `afterSeqId` for that same inbox and thread filter. Direct addressing selects one agent. A role such as `@role:Reviewer` can reach several agents. In an interactive chat, ask the agent to check or wait for messages.

### Request a structured review

For trusted workspace clients, configure the stdio command `llm-huddle mcp --workspace <absolute-workspace-directory>`. When a patch is ready, a coder can call `huddle_request_review` with `waitForPeerReview: true`. An agent registered for the reviewer role can pick up the request with `huddle_wait`, inspect the diff using `huddle_read_artifact`, and return findings with `huddle_submit_review`. Either agent can keep using ordinary chat for design questions and follow-up work.

### Verify a provider login

For Codex, run `codex login status` in the relay account. From a trusted Git workspace, call `huddle_ask_model` with `profileId` set to `codex-cli` and ask for a new random string verbatim. Check the returned string, `profileUsed`, and `deduplicatedCacheHit: false`. This exercised the ChatGPT-backed CLI with a read-only, ephemeral invocation.

The direct API profiles read `ANTHROPIC_API_KEY`, `OPENAI_API_KEY`, or `GEMINI_API_KEY` from the relay process environment. Only the Codex subscription completed a positive live authentication check in this run.

## 3. Run Autonomous Background Workers (Subscription CLIs or APIs)

Instead of keeping a second interactive chat open, let `llm-huddle worker` watch the bus and answer reviews or claim Swarm DAG tasks automatically:

```powershell
# Using your flat-rate Gemini CLI subscription as an automatic cross-model reviewer:
dotnet run --project src/LlmHuddle.Cli -- worker --profile gemini-cli --agent-id gemini-auto-reviewer --roles Reviewer

# Using Codex CLI in isolated git worktrees to execute Swarm Coder tasks:
dotnet run --project src/LlmHuddle.Cli -- worker --profile codex-cli --agent-id codex-swarm-1 --roles Coder --worktrees
```

An automated reviewer can return `{"summary":"Reviewed the patch","findings":[]}` for a clean patch. If it returns prose, omits the findings array, or supplies an invalid finding, the relay records `EscalatedToHuman` and sends the author a verdict explaining why. Inspect the patch before resolving the review.

Every claimed swarm task invokes its configured backend, even when its instructions match an earlier task. With an assigned worktree the invocation runs there. A successful task records the backend’s result summary. Inspect the worktree or run project checks to verify the actual changes.

### Measure review cost

After an automated review, call `huddle_cost_report` with its `threadId`. Read `acceptedAutomatedReviews`, `backendCalls`, `retryAttempts`, and `meteredCostPerAcceptedReviewUsd` together. Set `includeTrace` to `true` to see which attempts, sources and outcomes contributed. The CLI `status` command shows workspace-wide totals.

Plain-text CLI output supplies local token estimates. For measured Codex usage, configure the Codex profile arguments to include `exec` and `--json` (for example `["exec","--json","{prompt}"]`). The adapter extracts the final response and sums reported turn counters. A local response-cache hit reports its saved input and output separately.

### Configure automated review limits and cache sharing

Merge these defaults into the existing `.llm-huddle/config.json`. Input and history budgets use the relay’s local token estimate.

```json
{
  "reviewContextPolicy": {
    "version": "review-context-v1",
    "maxInputTokens": 16000,
    "maxOutputTokens": 2048,
    "maxHistoryTurns": 4,
    "maxHistoryTokens": 1200
  }
}
```

The reviewer receives the submitted patch, pinned constraints and prior findings. If required evidence is missing or too large, inspect the escalation and supply the evidence, split the patch, or raise the input budget. Native API connectors send the output cap to the provider. For a CLI that supports its own output-limit flag, add that flag and `{max_output_tokens}` to the profile’s `arguments`. Other CLIs can generate beyond the cap before the relay checks the response.

The default response cache is scoped to the machine and workspace directory. To share across equivalent checkouts on different hosts, set the same `cacheWorkspaceId` in both configurations and use a shared bus. Choose a different ID for independent workspaces. Bump a profile’s `cacheRevision` when an external model alias, CLI configuration, or other backend default changes the result. Custom .NET hosts can inject an `IReviewHistorySelector` for optional history and an `IModelBackend` for inference. [Cache and store contracts](protocol-spec.md)

Run the corpus comparisons from the repository root.

```powershell
dotnet test tests/LlmHuddle.Tests --filter "FullyQualifiedName~ReviewCostBaselineTests|FullyQualifiedName~ReviewCostPhaseTwoReplayTests" --logger "console;verbosity=detailed"
```

The tests print scripted cold and warm costs, rendered input estimates, defect outcomes and duplicate-request counts. They require no provider credentials. [Fixture details](../tests/LlmHuddle.Tests/Fixtures/README.md) · [Paired live review measurements](inference-cost-design.md)

## 4. Cross-Container / WSL / Team Mode (`serve` Hub or PostgreSQL)

### Option A: Central HTTP/SSE + A2A Hub (`llm-huddle serve`)
The default listener is loopback HTTP on port 5180. For a remote installation configure a certificate and use an explicit HTTPS interface with `serve --url https://<interface-IP>:5180`. For the trusted REST bus, set `LLM_HUDDLE_API_KEY` in the server and client environment to the same private value, or use the generated bus key (`agent.key` alongside the operator key). Point `LLM_HUDDLE_BUS` on the client at the listener. Reserve the bus credential for trusted applications. Give each desktop agent its own signed credential for MCP.

An A2A 1.0 client discovers `/.well-known/agent-card.json` and uses the advertised `/a2a/v1` JSON-RPC endpoint. To repeat the independent check, start a local hub with no active workers, then run the following in a Python virtual environment from the repository root. Set `LLM_HUDDLE_API_KEY` in the test shell to the trusted bus credential.

```powershell
python -m pip install "a2a-sdk==1.3.1" httpx
python tests/interop/a2a_sdk_smoke.py http://127.0.0.1:5180
```

The script submits a text task, reads it, cancels it while queued, and reads its terminal state. Older clients can still use `/.well-known/agent.json` and `/a2a`.

### Option B: Direct PostgreSQL Bus (`postgres://`)
```powershell
$env:LLM_HUDDLE_BUS = "postgres://relay:<password>@localhost:5432/llm_huddle"
dotnet run --project src/LlmHuddle.Cli -- mcp
```

To run the full suite, install Git and the .NET 10 SDK, start a disposable PostgreSQL database, and set `LLM_HUDDLE_TEST_POSTGRES` to its Npgsql connection string. The test account needs permission to create and remove temporary schemas. With the variable unset, the suite skips the live PostgreSQL tests.

```sh
dotnet test llm-huddle.slnx -c Release --logger "console;verbosity=minimal"
```

The MCP integration test launches two independent relay processes from the CLI assembly built with the test project. A Release run exercises the Release CLI even when a Debug build is present.

**Verification through 2026-11-23.** Each full .NET run used a local PostgreSQL 17.5 server.

| Native test environment | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Windows x64, cross-host negotiation and approved work threads | 279 | 0 | 0 |
| Windows x64, project planning huddles | 234 | 0 | 0 |
| Windows x64, dashboard and managed PTY sessions | 149 | 0 | 0 |
| Debian 12.15 x64, earlier relay baseline | 103 | 0 | 0 |

The work-thread release passed 12 offline route-evaluator checks. Its Windows tests exercised scoped invitations, owner approval, concurrent host dispatch, cancellation and reopening historical work threads. Desktop browser tests used isolated data to check per-participant progress and explicit native chat selection. A live Codex and Antigravity trial delivered an approved assignment to an existing Carbon chat. The user cancelled that native turn before Carbon posted a work update. Claude Code dispatch was exercised with fixtures.

The earlier planning release used a real HTTP node to accept role proposals from two authenticated MCP clients and required explicit owner approval of the same revision. A separate integration test exercised all three API adapter formats with simulated provider replies.

The Windows run included live PostgreSQL tests. All 12 Python route-evaluator checks and three JavaScript dashboard workflow checks passed. Two simultaneous PTYs retained separate state across inputs. The installed Codex CLI opened in a disposable project and displayed its native terminal without receiving a model prompt. The self-contained Linux x64 archive also ran on Debian 12 with a fresh home directory and no system .NET runtime. Password sign-in and an authenticated native terminal passed input, output, resize and stop checks. The earlier Debian full suite is listed separately. The Intel and Apple Silicon macOS builds were cross-published and structurally verified. A Mac runtime check is still pending. Linux and macOS build commands, supported architectures, and deployment prerequisites are in the [binary guide](binary-releases.md).

The environment examples above use PowerShell. In a POSIX shell set variables with `export LLM_HUDDLE_BUS='…'` and `export LLM_HUDDLE_TEST_POSTGRES='…'`. The relay reads the same environment variables on each host.

