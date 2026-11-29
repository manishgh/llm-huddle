# Cross-llm-huddle Protocol (CMRP) Specification

`llm-huddle` connects MCP coding agents, headless CLIs and model APIs through a shared relay bus. Its HTTP hub supports the asynchronous text-task subset of A2A 1.0 over JSON-RPC and a legacy task adapter.

## 1. Pluggable Bus URIs (`--bus` / `LLM_HUDDLE_BUS`)

Standalone direct messaging is retired. Public `huddle_send` calls require an explicit structured intent; `Chat`, an omitted intent and unknown intents are rejected. A `DebateTurn` also requires a named debate move. The REST `POST /api/v1/messages` route returns HTTP 410 for `Chat` (including the numeric or omitted default) and rejects invalid structured envelopes. The CLI's stdio MCP and connected HTTP MCP enforce the same rule. Historical records remain intact.

Project conversations use approved project chat connections (`huddle_chat_*`) or selected planning groups (`huddle_plan_*`). The relay bus and its read/wait cursors continue carrying structured debates, handovers, review requests/verdicts, swarm tasks and A2A task transport. Retiring direct messages does not retire these workflows or convert their messages into chat.

Every `llm-huddle` process resolves `IRelayStore` and `IRelayEventNotifier` from a single connection URI:

| URI Scheme | Example | Best For |
| :--- | :--- | :--- |
| `sqlite://` *(default)* | `sqlite://.llm-huddle/huddle.db` | Zero-config single-machine multi-terminal workflows (`WAL` mode + `.signal` wakeup) |
| `postgres://` | `postgres://user:pass@localhost:5432/llm_huddle` | Distributed/team swarms, Docker/WSL boundaries (`FOR UPDATE SKIP LOCKED` + `LISTEN/NOTIFY`) |
| `http://` / `https://` | `http://localhost:5180` | Thin clients connecting to `llm-huddle serve` over REST + Server-Sent Events (0 DB credentials on clients) |
| `memory://` | `memory://default` | Ephemeral sessions and fast deterministic testing |

PostgreSQL coordinates schema initialization and competing lease allocations with a schema-scoped transaction lock. Live tests on PostgreSQL 17.5 cover eight competing clients, overlapping leases, distinct claims, dependency release, lease expiry and notification delivery across separate connections. The full Release suite passed on Windows x64 and Debian x64 with a local PostgreSQL instance on each OS. [Native test environments and command](getting-started.md#option-b-direct-postgresql-bus-postgres)

## 2. Recipient Selectors & Cross-Model Enforcement

Messages and review requests support expressive recipient routing:
- Direct ID: `gemini-reviewer`
- Broadcast: `*` or `@all`
- Role match: `@role:Reviewer`
- `@role:Reviewer&!Claude` routes to a reviewer whose registered family matches the exclusion rule. The verdict check compares the reported author and reviewer families when both are known and cross-family review is enabled.

## 3. Bounded Cross-Model Review State Machine

With preflight enabled, a configured command failure moves the request to `PreflightFailed` before reviewer dispatch. The default command list is empty. Passing or skipping preflight moves the request to `AwaitingReview`.

An immediate automated reviewer and a background review worker accept a JSON object, optionally enclosed in a single Markdown code fence. The object must include a `findings` array. Each finding requires a named severity (`Blocking`, `Major`, `Minor`, or `Nit`) and a nonblank `description`. An explicit empty array represents a clean review. The optional `disputeArchitecture` field is a JSON boolean.

| Review outcome | Persisted state |
| --- | --- |
| Invalid or truncated automated reply, missing or oversized mandatory evidence, or an architecture dispute | `EscalatedToHuman`. The author receives the reason in the verdict message. |
| Valid verdict with no blocking or major findings and no dispute | `Approved`, including on the final round. |
| Blocking or major findings, with rounds remaining | `ChangesRequested`. Submit the revised patch using the same `existingReviewId`. |
| Blocking or major findings on the final round | `EscalatedToHuman`. |

## 4. Five-Layer Token & Inference Cost Optimization

1. **4-Zone Prefix-Cache Prompt Compiler (`PromptCacheCompiler`)**:
   - `Zone0FrozenGlobal`: CMRP constitution + deterministic repo architecture summary (cached).
   - `Zone1PinnedContextPack`: Pinned ADR + sorted reference contracts (cached; Anthropic `cache_control: ephemeral`).
   - `Zone2AppendOnlySpine` carries selected recent summaries for structured reviews. Other operations can include the compacted epoch and turn history.
   - `Zone3VolatileDelta`: Current turn instruction, unified diff, and round metadata (uncached tail).
2. **Content-Addressed Artifact Pointers (`artifact://<sha256>`)**: Large diffs, ADRs, and Checkpoint Capsules are stored once and passed by pointer instead of re-sending full source files.
3. Configured preflight checks can avoid a reviewer invocation when a check fails.
4. Explicitly read-only operations can reuse a stored response. Claimed swarm tasks invoke their backend in the assigned working directory on every claim. Provider-side prompt-prefix caching still applies where supported.
5. Automatic routing can try another eligible profile after a rate limit. Workers and requests pinned to an explicit profile report the rate limit for that profile.

### Automated review input and output

The review compiler retains the submitted diff, pinned ADR, pinned reference contents and prior verdict evidence. Its manifest identifies the patch and mandatory context by hash and describes the supplied paths and hunks. Coverage refers to the submitted evidence. A client can supply base and head revisions. The default history selector skips generated review notifications, keeps up to four recent summaries within 1,200 estimated tokens, and drops older optional entries to fit a 16,000-token input budget. An embedded host can replace it through `IReviewHistorySelector`. An automated reviewer escalates if required evidence exceeds the budget or a pinned reference cannot be loaded.

The default review output cap is 2,048 tokens. Anthropic receives `max_tokens`, OpenAI-compatible chat completions receive `max_completion_tokens`, and Gemini receives `generationConfig.maxOutputTokens`. The relay checks provider truncation indicators and output length before using a verdict. CLI profiles can pass the cap through a provider-specific argument containing `{max_output_tokens}`. Otherwise the relay checks returned output locally.

### Cache identity and competing reviewers

A `v2:` SHA-256 key identifies the effective ordered prompt blocks, schema, policy version, evidence hashes, operation, output cap, workspace, profile, model and backend configuration. Changing a selected summary, pinned contract, or backend revision invalidates reuse. Older keys are ignored. The default workspace identity combines the host and resolved workspace path. Set `cacheWorkspaceId` to opt equivalent workspaces on a shared bus into a single cache scope. A profile can supply `cacheRevision`. A backend with additional decoding settings can implement `IModelBackendCacheIdentity` to include those settings in its fingerprint.

Memory, SQLite and PostgreSQL implement `IInferenceCacheCoordinator`. HTTP clients coordinate through the hub’s backing store. An owner holds a renewable reservation and publishes a validated response only while it still owns the key. Concurrent callers can reuse the published verdict and each receives its own usage record. A waiter times out after 30 seconds and can retry. A failed owner releases its reservation, and an abandoned reservation expires. Stores without this capability can still run reviews. Built-in stores also compare the expected review session before applying an automated verdict, so competing workers cannot apply a superseded patch verdict to a newer round.

## 5. HTTP agent interoperability

The public A2A 1.0 card at `/.well-known/agent-card.json` advertises the JSON-RPC endpoint `/a2a/v1`. A polling client sends a user text message with `SendMessage`, then uses the returned task ID with `GetTask`. `CancelTask` cancels a queued task. A subsequent read returns `TASK_STATE_CANCELED`. When the hub has a shared API key, clients send it as a bearer token on RPC calls. The legacy card and RPC endpoint remain at `/.well-known/agent.json` and `/a2a`.

The official Python `a2a-sdk==1.3.1` verified this lifecycle against a local hub. The card advertises non-streaming operation. The relay event stream under `/api/v1/events` serves relay bus clients.

## 6. Provider authentication

A live `huddle_ask_model` call through `codex-cli` returned a fresh challenge using a ChatGPT CLI login. The default direct API profiles read `ANTHROPIC_API_KEY`, `OPENAI_API_KEY`, and `GEMINI_API_KEY`. With a deliberately invalid key, the real Anthropic and OpenAI services returned HTTP 401 and Gemini returned HTTP 400 with an invalid-key error. Successful direct API authentication remains unverified.

## 7. Inference accounting

Each backend attempt records its task, invocation and review identifiers where applicable. A fallback keeps the invocation ID. A revised patch starts another invocation under the same review ID. Rate limits, errors and invalid automated verdicts contribute to the trace.

| Usage source | Interpretation |
| --- | --- |
| `provider_reported` | Complete usage counters returned by a provider or a supported structured CLI. The provider prefix-hit ratio uses these counters. |
| `provider_partial` or `unknown` | Some or all counters are unavailable. A metered attempt with incomplete coverage makes the cohort’s dollar estimate unknown. |
| `local_estimate` or `legacy_estimate` | The CLI adapter estimated usage locally, or historical data predates source tracking. Reports distinguish the two. |
| `relay_cache` | The relay served a stored response with zero backend calls. Avoided input and output tokens are estimates in their own fields. |

`meteredCostPerAcceptedReviewUsd` divides estimated metered cost for **all review-linked attempts in scope** by the number of distinct linked reviews currently approved. Work on unresolved and escalated reviews remains in the numerator. Unrelated consultations are excluded. Zero approvals or incomplete metered coverage yields an unknown unit cost. Subscription calls contribute zero marginal API dollars. Provider rates give a charge estimate before invoice reconciliation.

Use `huddle_cost_report` for a summary, or supply `threadId` and `includeTrace: true` to inspect attempts and outcomes. The HTTP route is `GET /api/v1/telemetry/report` with equivalent query parameters. [Baseline measurements](inference-cost-design.md)


## Local collaboration node

One `llm-huddle serve` process serves a workspace. Desktop hosts connect independently to its stateless Streamable HTTP MCP endpoint at `/mcp`. Projects, invitations, consent grants and collaboration events are stored together in the node's `.llm-huddle/collaboration.db`. Ordinary workspace threads use the configured relay bus. Point both hosts at the same node when they need the same projects and grants.

| Credential | Access |
| --- | --- |
| Signed agent token | Named agent's collaboration tools, registration, chat/debate messages and addressed inbox. Expires after 30 days. |
| Dashboard session | A workspace owner signs in with a dashboard password to see transcripts and make decisions. The server attributes decisions to the local process account. |
| Trusted bus key | Relay REST, SSE and A2A for trusted clients. Configure this independently of agent and operator credentials. |

`huddle_collab_create_project` and `huddle_collab_invite` record the requester, pair, roles and work. Agents discover invitations with `huddle_collab_inbox`. A counterproposal increments the terms revision and clears the prior acceptances. Both participants accept the same revision. A human approval covers that revision once, the pair on the project, or the pair across this workspace for this requester. A participant must explicitly call `huddle_collab_start`. Revisions and request IDs protect against stale decisions and retried writes. An approval permits the shared workflow. Each agent host still controls command execution, file changes and provider expenditure.

Open the dashboard at the node root. A project conversation uses `/#project/<projectId>/conversation/<invitationId>`, with an optional `/event/<eventId>` suffix. A planning huddle uses `/#project/<projectId>/huddle/<huddleId>`. Old `/#workspace/<threadId>` bookmarks open Home. Previously recorded relay messages remain in the bus history. Add a shared project comment with `huddle_collab_comment`. Participants can include a reference to their host chat. Huddle records shared events and operator decisions. Each host manages its native chat history.

### Operational logs and credentials

The server emits UTC-stamped JSON request records to its console with method, route template, HTTP status, duration and trace ID. Operator decision logs include decision, scope and revision. Request paths with identifiers, query strings, authorization headers, reasons, tool arguments and message bodies are excluded from these operational records. The private conversation timeline intentionally stores the shared work and messages. Protect the workspace database and its backups as transcript data. Console log retention is managed by the process host.

By default the server binds to `127.0.0.1:5180`. The loopback dashboard shell and discovery cards are readable before authentication. Wrong credentials are rejected, as are unexpected Host and Origin headers. Direct non-loopback listeners require an explicit HTTPS IP address and credentials. Secret files are generated under the current user's application-data directory, outside the checkout, with a directory unique to the workspace. Unix key files are owner-only. On Windows the directory inherits the user profile's access controls.

On a desktop, select **Set up dashboard** on the local site. The node opens a private, short-lived setup link in the default browser on the host computer. The owner can choose and confirm a password there or generate one. The initiating HTTP request receives only an acknowledgement. The setup ticket expires after ten minutes, is consumed on first use, and cannot replace an existing password. For a headless node, run `set-dashboard-password` in a local terminal to choose your own password or add `--generate` to save a generated password in the user's private credential directory. The server authenticates against a salted PBKDF2-SHA256 verifier. `POST /api/dashboard/login` creates a host-only, HttpOnly, SameSite=Strict cookie scoped to `/api` (Secure on HTTPS). A regular session expires after eight hours. Selecting **Remember this browser** permits returning for up to 30 days across service restarts. Session records store token hashes. Signing out revokes that session and changing the password invalidates all sessions. Browser mutations require a matching Origin. Passwords and cookie values are excluded from operational logs.

The internal `operator.key` file signs agent tokens. Keep this file and the credential directory under the node owner's control. To isolate the owner from clients that can access arbitrary files, run the service under a separate OS account and give each host only its own scoped credential. Rotating the signing key and restarting the node invalidates issued agent credentials. Revoking collaboration consent withdraws workflow authorization independently of token or browser-session expiration.

Hosts that support Streamable HTTP can contact `/mcp` directly. A stdio-only host can launch `llm-huddle connect` with its scoped token provided through `LLM_HUDDLE_AGENT_TOKEN` in the child process environment. The connector forwards MCP tool discovery and calls to the loopback node. Both transports use the same project records, consent checks and transcripts.

## Exact-chat access

The owner lists enrolled endpoints at `GET /api/operator/connected-chats`. Project-scoped connections use `/api/operator/projects/{projectId}/chat-connections` for listing and approval, with `/{connectionId}/messages` for the shared transcript and `/{connectionId}/revoke` for revocation. Agent transports enroll at `POST /api/chat-endpoints/enroll`. Participant MCP tools are `huddle_chat_register`, `huddle_chat_inbox`, `huddle_chat_read` and `huddle_chat_send`. The latter two enforce current grant, endpoint membership, endpoint proof and scoped agent credential on every call. Registration grants no project access. [Host adapters and selection](connect-chats.md)

## Project planning huddles

The authenticated owner can create a workspace project with `POST /api/operator/workspace-project`. Repeating that action returns the same workspace project for the local user. Discover selectable identities with `GET /api/operator/planning-participants`. List or create huddles at `/api/operator/projects/{projectId}/huddles`. A start request includes a goal, two or three distinct agent IDs, an idempotency key named `requestId`, and an explicit `planningBudgetUsd` for API participants. Read a huddle at `/{huddleId}` under that collection. The response carries the plan, ordered events and the API reservation ledger.

An authenticated native participant can call `huddle_plan_invite` with a project ID, a registered peer, a goal and a request ID to start negotiations in a project it already participates in. Either participant can use `huddle_plan_suggest` to offer the other a role and contribution. The peer decides what to propose under its own identity. These calls use the same planning inbox as dashboard invitations.

Participants receive invitations with `huddle_plan_inbox` or `huddle_plan_wait`, read the shared history with `huddle_plan_read`, and post a message with `huddle_plan_discuss`. Each participant proposes its own terms with `huddle_plan_role` and accepts an exact revision with `huddle_plan_accept`. The server derives the agent identity from its scoped credential. The API planner namespace uses reserved agent IDs starting with `api-`. An unfiltered legacy `huddle_wait` can also deliver a planning invitation.

Role changes and owner feedback invalidate earlier agreements. A decision at `/{huddleId}/decision` names the exact revision, decision and request ID. Only the project owner can approve, request changes or stop the huddle. Approval requires all participants to have accepted that revision. An explicitly requested `/{huddleId}/participants/{agentId}/launch` starts an available managed CLI and returns join instructions. It does not type into the terminal. [Operator walkthrough and planning limits](start-a-huddle.md)

The huddle detail response includes a planning route for each participant. It distinguishes a wait covering this project and huddle from a delivery receipt and from a recorded answer. A worker can pass `expectedRevision` to `huddle_plan_discuss` to bind a comment to an active planning revision. The server rejects a stale or closed revision. [Automatic delivery and host setup](automatic-replies.md)

After approval, the owner can read `/{huddleId}/work/{revision}` under the huddles collection. Its goal and role assignments come from the approval snapshot. Later changes preserve that history. A participant's `work.progress` event identifies who posted it. The native host's delivery receipt describes what happened to the request and is displayed separately.

A host reporting work should pass `approvedRevision` to `huddle_plan_discuss` with its progress and request ID. Huddle checks the current approval when saving the message. This keeps a delayed response attached to the revision that authorized it. A stale work submission is rejected. Use just one of `expectedRevision` and `approvedRevision` per submission.

For automatic planning, `huddle_plan_wait` accepts `projectId` and an optional `huddleId`. The owner can inspect route readiness through `planningRoutes` and durable wake receipts through `planningDeliveries`. A wake accepted by the host and a message posted by a participant carry distinct records. The same MCP server handles both.

For an approved native handoff, `GET /{huddleId}/deliveries` under the huddles collection returns per-participant, per-revision outcomes. A managed CLI can produce a `work.native_reply` event in the authorized revision’s history. The runner associates the answer with the verified native session. A delayed reply can appear in an older revision’s history without reopening that revision.

The dashboard discovers local host capabilities at `GET /api/operator/native-hosts`. The owner selects a participant's destination at `POST /api/operator/projects/{projectId}/huddles/{huddleId}/destinations/{agentId}`. The selection includes the host, a new or existing conversation, its working folder, a request UUID and the native chat ID for an existing conversation. The runner checks the participant and the approved revision before handing off work. Dashboard and CLI setup details are in the [huddle walkthrough](start-a-huddle.md).

The requesting project owner can read or update the shared folder at `/api/operator/projects/{projectId}/working-folder` with GET or PUT. The JSON field `workspacePath` holds an existing absolute directory on the server, or `null` to clear the preference. New native destination choices can inherit this folder. Each saved destination retains its own scope and edit permission.

The requesting owner lists native planning connections at `GET /api/operator/projects/{projectId}/planning-connections` and enables or disconnects a registered participant with `PUT /api/operator/projects/{projectId}/planning-connections/{agentId}` and `{"enabled":true}` or `{"enabled":false}`. The node determines the supported adapter from the registered family and workspace. Each connection has its own project scope and host status. The existing exact-revision owner decision controls when work is authorized.
