using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using ModelContextProtocol;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Persistence;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Cli.Security;

namespace LlmHuddle.Cli.McpTools;

[McpServerToolType]
public sealed class RelayMcpTools(RelayCoordinatorService coordinator, PlanningHuddleStore? planning = null,
    CollaborationActor? actor = null, PlanningListenerPresence? listeners = null)
{
    [McpServerTool(Name = "huddle_register")]
    [Description("Register this coding agent for project planning, structured architecture debates, cross-model reviews and swarm tasks. Standalone direct messaging is not supported.")]
    public async Task<string> RegisterAgentAsync(
        [Description("Unique identifier for this agent session (e.g. 'claude-coder', 'gemini-reviewer', 'codex-tester').")] string agentId,
        [Description("Model family: Claude, CodexGpt, Gemini, DeepSeek, OpenRouter, OllamaLocal, or Custom.")] string modelFamily,
        [Description("Model identifier (e.g. 'claude-sonnet-4-5', 'gpt-5-codex', 'gemini-2.5-pro').")] string modelId,
        [Description("Comma-separated roles: Coder, Reviewer, Architect, Tester, Coordinator, or All.")] string roles = "All",
        [Description("Billing mode: SubscriptionInteractive, SubscriptionCli, MeteredApi, or LocalFree.")] string billingMode = "SubscriptionInteractive",
        [Description("Optional human-friendly display name.")] string? displayName = null,
        CancellationToken ct = default)
    {
        if (!AgentRegistration.TryParseFamily(modelFamily, out var family))
        {
            family = ModelFamily.Custom;
        }

        var parsedRoles = ParseRoles(roles);
        if (!Enum.TryParse<BillingMode>(billingMode, ignoreCase: true, out var billing))
        {
            billing = BillingMode.SubscriptionInteractive;
        }

        var reg = await coordinator.RegisterAgentAsync(
            agentId: agentId,
            displayName: displayName ?? agentId,
            family: family,
            modelId: modelId,
            roles: parsedRoles,
            billing: billing,
            ct: ct);

        return JsonSerializer.Serialize(reg, RelayJson.IndentedOptions);
    }

    [McpServerTool(Name = "huddle_send")]
    [Description("Publish an explicit structured architecture debate, handover or swarm task to the relay bus. Standalone Chat/direct messages are retired; use project-connected chat tools or planning huddles for project conversations.")]
    public async Task<string> SendMessageAsync(
        [Description("Conversation or epic thread ID (e.g. 'auth-refactor').")] string threadId,
        [Description("Sender agent ID.")] string senderId,
        [Description("Recipient agent ID, '*' for broadcast, or selector like '@role:Reviewer' or '@role:Reviewer&!Claude'.")] string recipient,
        [Description("Detailed message body or prompt.")] string body,
        [Description("Short <200 char summary used in compact prefix-cached thread history.")] string? summary = null,
        [Description("Sender model family (Claude, CodexGpt, Gemini, etc.).")] string senderFamily = "Unknown",
        [Description("Required structured intent: DebateTurn, Handover or SwarmTask. Chat is not supported.")] string intent = "",
        [Description("Optional debate move when intent is DebateTurn: None, Propose, Challenge, Evidence, Concede, Synthesize.")] string debateMove = "None",
        [Description("If true, blocks until a reply arrives in this thread or timeout elapses.")] bool waitForReply = false,
        [Description("Max seconds to wait when waitForReply is true (default 60).")] int timeoutSeconds = 60,
        CancellationToken ct = default)
    {
        AgentRegistration.TryParseFamily(senderFamily, out var family);
        if(!Enum.TryParse<MessageIntent>(intent,ignoreCase:true,out var parsedIntent)||!Enum.IsDefined(parsedIntent)||parsedIntent==MessageIntent.Chat)
            throw new McpException("Standalone Chat/direct messaging has been retired. Use project-connected chats or huddle_plan_*; relay sends require an explicit structured intent.");
        if(!Enum.TryParse<DebateMove>(debateMove,ignoreCase:true,out var parsedMove)||!Enum.IsDefined(parsedMove)||
            parsedIntent==MessageIntent.DebateTurn&&parsedMove==DebateMove.None)
            throw new McpException("A structured debate requires an explicit Propose, Challenge, Evidence, Concede or Synthesize move.");

        var (sent, replies) = await coordinator.SendMessageAsync(
            threadId: threadId,
            senderId: senderId,
            senderFamily: family,
            recipientSelector: recipient,
            intent: parsedIntent,
            summary: summary ?? string.Empty,
            body: body,
            debateMove: parsedMove,
            waitForReply: waitForReply,
            waitTimeout: TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 300)),
            ct: ct);

        return JsonSerializer.Serialize(new { sent, replies }, RelayJson.IndentedOptions);
    }

    [McpServerTool(Name = "huddle_wait")]
    [Description("Poll or long-poll for incoming messages, handovers, or cross-model review requests addressed to this agent. Authenticated unfiltered waits also discover selected planning huddles through additive planningInvitations/planningCursor fields; use huddle_plan_wait for dedicated planning change cursors.")]
    public async Task<string> WaitForMessagesAsync(
        [Description("Registered agent ID to check inbox for (matches direct ID, '*', and matching @role/@family selectors).")] string agentId,
        [Description("Only return messages with SeqId greater than this cursor (0 for all).")] long afterSeqId = 0,
        [Description("Optional thread ID filter.")] string? threadId = null,
        [Description("Seconds to long-poll if inbox is currently empty (0 for immediate non-blocking check).")] int timeoutSeconds = 15,
        CancellationToken ct = default)
    {
        async Task<IReadOnlyList<RelayMessage>> ReadInbox(CancellationToken token)
        {
            var inbox = await coordinator.Store.QueryMessagesAsync(
                threadId: threadId,
                forAgentOrSelector: agentId,
                afterSeqId: afterSeqId,
                limit: 50,
                ct: token);
            return inbox.Where(m => !string.Equals(m.SenderId, agentId, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        Task<IReadOnlyList<RelayMessage>> WaitInbox(CancellationToken token) => coordinator.WaitForMessagesAsync(
                forAgentId: agentId,
                threadId: threadId,
                afterSeqId: afterSeqId,
                timeout: TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 300)),
                excludeSenderId: agentId,
                ct: token);
        var verified = threadId is null && planning is not null && listeners is not null ? actor?.CurrentAgent() : null;
        var planningAgent = string.Equals(verified, agentId, StringComparison.OrdinalIgnoreCase) &&
            verified is not null && !PlanningHuddleTools.IsManagedIdentity(verified) ? verified : null;
        PlanningInboxSnapshot? planningSnapshot = null;
        var planningWake = false;
        IReadOnlyList<RelayMessage> messages;
        if (timeoutSeconds <= 0) messages = await ReadInbox(ct);
        else if (planningAgent is not null)
            (messages, planningSnapshot, planningWake) = await PlanningInboxPolling.WaitWithMessages(planning!, listeners!, planningAgent, WaitInbox, ReadInbox, ct);
        else messages = await WaitInbox(ct);
        if (planningAgent is not null && planningSnapshot is null) planningSnapshot = PlanningInboxPolling.Read(planning!, planningAgent);

        var nextCursor = messages.Count > 0
            ? messages[^1].SeqId
            : planningWake ? afterSeqId : await coordinator.Store.GetLatestSequenceAsync(ct);

        if (planningSnapshot is not null)
            return JsonSerializer.Serialize(new { nextAfterSeqId = nextCursor, count = messages.Count, messages,
                planningInvitations = planningSnapshot.Items, planningCursor = planningSnapshot.Cursor }, RelayJson.IndentedOptions);
        return JsonSerializer.Serialize(new { nextAfterSeqId = nextCursor, count = messages.Count, messages }, RelayJson.IndentedOptions);
    }

    [McpServerTool(Name = "huddle_read_artifact")]
    [Description("Fetch the full content of a content-addressed artifact (git diff, ADR, checkpoint capsule, log) by its artifactId.")]
    public async Task<string> ReadArtifactAsync(
        [Description("SHA-256 artifactId (strip any 'artifact://' prefix if present).")] string artifactId,
        CancellationToken ct = default)
    {
        var cleanId = artifactId.StartsWith("artifact://", StringComparison.OrdinalIgnoreCase)
            ? artifactId["artifact://".Length..]
            : artifactId;
        var art = await coordinator.Store.GetArtifactAsync(cleanId.Trim(), ct);
        return art is null
            ? JsonSerializer.Serialize(new { found = false, artifactId = cleanId }, RelayJson.IndentedOptions)
            : JsonSerializer.Serialize(new { found = true, artifact = art }, RelayJson.IndentedOptions);
    }

    [McpServerTool(Name = "huddle_handover")]
    [Description("Create a compact Checkpoint Capsule and handover message so another model/subscription can seamlessly continue work without re-reading the whole repository.")]
    public async Task<string> CreateHandoverAsync(
        [Description("Thread ID.")] string threadId,
        [Description("Current agent ID handing over work.")] string fromAgentId,
        [Description("Recipient agent ID or selector (e.g. '@role:Coder&!Claude').")] string toRecipient,
        [Description("High-level goal being pursued.")] string goal,
        [Description("JSON array of completed steps, e.g. '[\"Added domain types\",\"Updated SQLite store\"]'.")] string completedStepsJson,
        [Description("JSON array of remaining steps to finish.")] string pendingStepsJson,
        [Description("JSON array of touched file paths.")] string touchedFilesJson = "[]",
        [Description("Sender model family.")] string fromFamily = "Unknown",
        [Description("Optional git branch or worktree path.")] string? activeBranchOrWorktree = null,
        [Description("Optional unified git diff to store as a content-addressed artifact.")] string? diffContent = null,
        [Description("Optional swarm taskId.")] string? taskId = null,
        CancellationToken ct = default)
    {
        AgentRegistration.TryParseFamily(fromFamily, out var family);
        var completed = ParseStringList(completedStepsJson);
        var pending = ParseStringList(pendingStepsJson);
        var touched = ParseStringList(touchedFilesJson);

        var (capsule, artifact, message) = await coordinator.CreateHandoverAsync(
            threadId: threadId,
            taskId: taskId,
            fromAgentId: fromAgentId,
            fromFamily: family,
            toRecipientSelector: toRecipient,
            goal: goal,
            completedSteps: completed,
            pendingSteps: pending,
            touchedFiles: touched,
            activeBranchOrWorktree: activeBranchOrWorktree,
            diffContent: diffContent,
            ct: ct);

        return JsonSerializer.Serialize(
            new { capsule, artifactId = artifact.ArtifactId, messageId = message.MessageId, seqId = message.SeqId },
            RelayJson.IndentedOptions);
    }

    [McpServerTool(Name = "huddle_request_review")]
    [Description("Request a bounded adversarial cross-model code review. Runs preflight checks first (0 LLM tokens on broken builds), stores the diff as an artifact, and either notifies a live peer reviewer or invokes a configured CLI/API reviewer.")]
    public async Task<string> RequestReviewAsync(
        [Description("Thread ID.")] string threadId,
        [Description("Author agent ID.")] string authorAgentId,
        [Description("Author model family (e.g. Claude, CodexGpt, Gemini) to enforce cross-family review.")] string authorFamily,
        [Description("Architectural Decision Record (ADR) summary explaining intent, constraints, and tradeoffs.")] string adrSummary,
        [Description("Unified git diff of the changes to review.")] string diffContent,
        [Description("JSON array of changed file paths.")] string changedFilesJson = "[]",
        [Description("Existing reviewId when resubmitting fixes for a subsequent review round.")] string? existingReviewId = null,
        [Description("Optional reviewer selector override (defaults to '@role:Reviewer&!<authorFamily>').")] string? reviewerSelector = null,
        [Description("Maximum review rounds before escalating disputes to human (default 3).")] int maxRounds = 3,
        [Description("Run configured preflight build/test commands before waking reviewer.")] bool runPreflight = true,
        [Description("Automatically invoke a configured secondary CLI/API backend immediately instead of waiting for an interactive peer.")] bool autoInvokeBackend = false,
        [Description("Optional explicit backend profile ID when autoInvokeBackend is true.")] string? preferredBackendProfile = null,
        [Description("Block and wait for an interactive peer reviewer to submit a verdict.")] bool waitForPeerReview = false,
        [Description("Timeout seconds when waitForPeerReview is true.")] int timeoutSeconds = 90,
        CancellationToken ct = default,
        [Description("Optional base revision identifying the exact reviewed patch.")] string? evidenceBaseRevision = null,
        [Description("Optional head revision identifying the exact reviewed patch.")] string? evidenceHeadRevision = null)
    {
        AgentRegistration.TryParseFamily(authorFamily, out var family);
        var changedFiles = ParseStringList(changedFilesJson);

        var session = await coordinator.RequestCrossModelReviewAsync(
            threadId: threadId,
            taskId: null,
            authorAgentId: authorAgentId,
            authorFamily: family,
            adrSummary: adrSummary,
            diffContent: diffContent,
            changedFiles: changedFiles,
            existingReviewId: existingReviewId,
            reviewerSelector: reviewerSelector,
            maxRounds: Math.Clamp(maxRounds, 1, 10),
            runPreflight: runPreflight,
            autoInvokeBackendIfAvailable: autoInvokeBackend,
            preferredBackendProfile: preferredBackendProfile,
            waitForPeerReview: waitForPeerReview,
            waitTimeout: TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 300)),
            ct: ct,
            evidenceBaseRevision: evidenceBaseRevision,
            evidenceHeadRevision: evidenceHeadRevision);

        return JsonSerializer.Serialize(session, RelayJson.IndentedOptions);
    }

    [McpServerTool(Name = "huddle_submit_review")]
    [Description("Submit structured code review findings (Blocking/Major/Minor/Nit) for an awaiting ReviewSession and advance the bounded convergence state machine.")]
    public async Task<string> SubmitReviewAsync(
        [Description("Target reviewId.")] string reviewId,
        [Description("Reviewer agent ID (must differ from author).")] string reviewerAgentId,
        [Description("Reviewer model family (must differ from author family when cross-family review is enabled).")] string reviewerFamily,
        [Description("Concise overall review verdict summary.")] string summary,
        [Description("JSON array of findings: '[{\"severity\":\"Blocking|Major|Minor|Nit\",\"category\":\"security|correctness|performance|architecture|style\",\"filePath\":\"...\",\"startLine\":10,\"description\":\"...\",\"suggestedFix\":\"...\"}]'. Pass '[]' if clean.")] string findingsJson = "[]",
        [Description("Set true if fundamental architecture/ADR is disputed and requires human tie-breaking.")] bool disputeArchitecture = false,
        CancellationToken ct = default)
    {
        AgentRegistration.TryParseFamily(reviewerFamily, out var family);
        var findings = ParseFindings(findingsJson);

        var updated = await coordinator.SubmitReviewVerdictAsync(
            reviewId: reviewId,
            reviewerAgentId: reviewerAgentId,
            reviewerFamily: family,
            findings: findings,
            summary: summary,
            disputeArchitecture: disputeArchitecture,
            ct: ct);

        return JsonSerializer.Serialize(updated, RelayJson.IndentedOptions);
    }

    [McpServerTool(Name = "huddle_swarm_create")]
    [Description("Publish a multi-agent Swarm Task DAG with dependency edges and advisory file-glob scopes so agents across subscriptions can divide and conquer safely.")]
    public async Task<string> CreateSwarmAsync(
        [Description("Thread ID for this epic.")] string threadId,
        [Description("Epic goal description.")] string epicGoal,
        [Description("JSON array of tasks: '[{\"taskId\":\"t1\",\"title\":\"...\",\"description\":\"...\",\"requiredRole\":\"Coder\",\"preferredFamily\":\"Claude\",\"dependsOnTaskIds\":[],\"fileGlobs\":[\"src/Core/**\"]}]'.")] string tasksJson,
        CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(tasksJson);
        var now = DateTimeOffset.UtcNow;
        var tasks = new List<SwarmTask>();

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var taskId = el.TryGetProperty("taskId", out var idP) && !string.IsNullOrWhiteSpace(idP.GetString())
                ? idP.GetString()!
                : $"tsk-{Guid.NewGuid():N}"[..12];
            var title = el.TryGetProperty("title", out var tP) ? tP.GetString() ?? taskId : taskId;
            var desc = el.TryGetProperty("description", out var dP) ? dP.GetString() ?? string.Empty : string.Empty;
            var role = el.TryGetProperty("requiredRole", out var rP) && Enum.TryParse<AgentRole>(rP.GetString(), true, out var rVal)
                ? rVal
                : AgentRole.Coder;
            ModelFamily? prefFamily = null;
            if (el.TryGetProperty("preferredFamily", out var pfP) &&
                !string.IsNullOrWhiteSpace(pfP.GetString()) &&
                AgentRegistration.TryParseFamily(pfP.GetString()!, out var pf))
            {
                prefFamily = pf;
            }

            var deps = el.TryGetProperty("dependsOnTaskIds", out var depArr) && depArr.ValueKind == JsonValueKind.Array
                ? depArr.EnumerateArray().Select(x => x.GetString()!).Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                : [];
            var globs = el.TryGetProperty("fileGlobs", out var globArr) && globArr.ValueKind == JsonValueKind.Array
                ? globArr.EnumerateArray().Select(x => x.GetString()!).Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                : [];

            tasks.Add(new SwarmTask(
                TaskId: taskId,
                ThreadId: threadId,
                Title: title,
                Description: desc,
                RequiredRole: role,
                PreferredFamily: prefFamily,
                DependsOnTaskIds: deps,
                FileGlobs: globs,
                State: deps.Count == 0 ? SwarmTaskState.Ready : SwarmTaskState.Pending,
                AssignedAgentId: null,
                WorktreePath: null,
                BranchName: null,
                ResultArtifactIds: [],
                ResultSummary: null,
                CreatedAtUtc: now,
                UpdatedAtUtc: now));
        }

        var created = await coordinator.PublishSwarmPlanAsync(threadId, epicGoal, tasks, ct);
        return JsonSerializer.Serialize(created, RelayJson.IndentedOptions);
    }

    [McpServerTool(Name = "huddle_swarm_claim")]
    [Description("Atomically claim the next Ready swarm task whose file globs do not conflict with active leases, acquiring advisory file locks and optionally creating an isolated git worktree.")]
    public async Task<string> ClaimSwarmTaskAsync(
        [Description("Registered agentId claiming work.")] string agentId,
        [Description("If true and inside a git repo, creates an isolated git worktree (.llm-huddle/worktrees/<taskId>).")] bool createGitWorktree = false,
        CancellationToken ct = default)
    {
        var agents = await coordinator.Store.ListAgentsAsync(ct);
        var agent = agents.FirstOrDefault(a => string.Equals(a.AgentId, agentId, StringComparison.OrdinalIgnoreCase))
                    ?? await coordinator.RegisterAgentAsync(
                        agentId,
                        agentId,
                        ModelFamily.Unknown,
                        "unknown",
                        AgentRole.All,
                        BillingMode.SubscriptionInteractive,
                        ct: ct);

        var claimed = await coordinator.ClaimNextSwarmTaskAsync(agent, createGitWorktree, ct);
        return claimed is null
            ? JsonSerializer.Serialize(new { claimed = false, message = "No non-conflicting Ready tasks available." }, RelayJson.IndentedOptions)
            : JsonSerializer.Serialize(new { claimed = true, task = claimed }, RelayJson.IndentedOptions);
    }

    [McpServerTool(Name = "huddle_swarm_complete")]
    [Description("Complete or fail a leased swarm task, release its advisory file leases, store optional git diff artifact, and unlock dependent downstream DAG tasks.")]
    public async Task<string> CompleteSwarmTaskAsync(
        [Description("Swarm taskId.")] string taskId,
        [Description("Assigned agentId.")] string agentId,
        [Description("True if completed successfully; false if failed.")] bool succeeded,
        [Description("Concise summary of changes and verification.")] string resultSummary,
        [Description("Optional unified git diff produced by this task.")] string? diffContent = null,
        CancellationToken ct = default)
    {
        var completed = await coordinator.CompleteSwarmTaskAsync(taskId, agentId, succeeded, resultSummary, diffContent, ct);
        return JsonSerializer.Serialize(completed, RelayJson.IndentedOptions);
    }

    [McpServerTool(Name = "huddle_lease_files")]
    [Description("Acquire, release, or list advisory file-path/glob leases to prevent merge conflicts across parallel agents.")]
    public async Task<string> ManageFileLeasesAsync(
        [Description("Action: 'acquire', 'release', or 'list'.")] string action,
        [Description("Agent ID (required for acquire/release).")] string? agentId = null,
        [Description("JSON array of file paths or globs (e.g. '[\"src/Auth/**\"]') when action is 'acquire'.")] string pathPatternsJson = "[]",
        [Description("Optional taskId tag.")] string? taskId = null,
        [Description("Lease TTL in minutes (default 30).")] int ttlMinutes = 30,
        CancellationToken ct = default)
    {
        switch (action.Trim().ToLowerInvariant())
        {
            case "acquire":
                if (string.IsNullOrWhiteSpace(agentId))
                {
                    throw new ArgumentException("agentId is required for acquire.");
                }

                var patterns = ParseStringList(pathPatternsJson);
                var (acquired, conflicts, granted) = await coordinator.Store.TryAcquireFileLeasesAsync(
                    agentId,
                    taskId,
                    patterns,
                    TimeSpan.FromMinutes(Math.Clamp(ttlMinutes, 1, 240)),
                    ct);
                return JsonSerializer.Serialize(new { acquired, conflicts, granted }, RelayJson.IndentedOptions);

            case "release":
                if (string.IsNullOrWhiteSpace(agentId))
                {
                    throw new ArgumentException("agentId is required for release.");
                }

                await coordinator.Store.ReleaseFileLeasesAsync(agentId, taskId, ct);
                return JsonSerializer.Serialize(new { released = true, agentId, taskId }, RelayJson.IndentedOptions);

            default:
                var active = await coordinator.Store.ListActiveFileLeasesAsync(ct);
                return JsonSerializer.Serialize(active, RelayJson.IndentedOptions);
        }
    }

    [McpServerTool(Name = "huddle_ask_model")]
    [Description("Directly invoke a secondary model (subscription CLI or metered API) using the 4-zone Prefix Cache Compiler, Content-Addressed Deduplication Cache, and Subscription-First Failover Router.")]
    public async Task<string> AskModelAsync(
        [Description("Specific question, review prompt, or sub-task instruction.")] string instruction,
        [Description("Optional code diff or payload delta (placed in volatile Zone 3 to preserve prefix cache).")] string? diffOrPayload = null,
        [Description("Optional threadId to automatically attach Pinned ADR (Zone 1) and Append-Only Spine (Zone 2).")] string? threadId = null,
        [Description("Operation category for deduplication key (e.g. 'code-review', 'security-audit', 'architecture-check').")] string operationKind = "consultation",
        [Description("Required role: Reviewer, Coder, Architect, Tester.")] string requiredRole = "Reviewer",
        [Description("Optional model family to exclude (e.g. pass 'Claude' when calling from Claude to guarantee a second opinion from Gemini/Codex).")] string? excludeFamily = null,
        [Description("Optional explicit profile ID from .llm-huddle/config.json (e.g. 'gemini-cli', 'codex-cli', 'anthropic-api', 'openai-api', 'gemini-api', 'ollama-local').")] string? profileId = null,
        CancellationToken ct = default)
    {
        Enum.TryParse<AgentRole>(requiredRole, ignoreCase: true, out var role);
        ModelFamily? excluded = null;
        if (!string.IsNullOrWhiteSpace(excludeFamily) && AgentRegistration.TryParseFamily(excludeFamily, out var parsedEx))
        {
            excluded = parsedEx;
        }

        var (responseText, usage, compiled) = await coordinator.AskModelWithCachingAsync(
            threadId: threadId,
            operationKind: operationKind,
            instruction: instruction,
            diffOrPayload: diffOrPayload,
            requiredRole: role == AgentRole.None ? AgentRole.Reviewer : role,
            complexity: TaskComplexity.AdversarialReview,
            excludeFamily: excluded,
            explicitProfileId: profileId,
            ct: ct);

        return JsonSerializer.Serialize(
            new
            {
                response = responseText,
                profileUsed = usage.AgentOrProfileId,
                modelFamily = usage.Family,
                deduplicatedCacheHit = usage.DeduplicatedHit,
                stablePrefixHash = compiled.StablePrefixHash,
                cacheablePrefixTokens = compiled.TotalCacheableTokens,
                volatileDeltaTokens = compiled.VolatileDeltaTokens,
                actualMeteredCostUsd = usage.ActualMeteredCostUsd,
                estimatedSavingsUsd = usage.EstimatedSavingsUsd
            },
            RelayJson.IndentedOptions);
    }

    [McpServerTool(Name = "huddle_status")]
    [Description("Inspect overall LLM Huddle bus health: registered agents, threads, open cross-model reviews, swarm DAG progress, active file leases, and prompt-caching cost telemetry.")]
    public async Task<string> GetStatusAsync(
        [Description("Optional threadId filter.")] string? threadId = null,
        CancellationToken ct = default)
    {
        var seq = await coordinator.Store.GetLatestSequenceAsync(ct);
        var agents = await coordinator.Store.ListAgentsAsync(ct);
        var threads = await coordinator.Store.ListThreadsAsync(20, ct);
        var reviews = await coordinator.Store.ListReviewSessionsAsync(threadId, null, ct);
        var swarmTasks = await coordinator.Store.ListSwarmTasksAsync(threadId, ct);
        var leases = await coordinator.Store.ListActiveFileLeasesAsync(ct);
        var telemetry = await coordinator.Store.GetCostTelemetryReportAsync(threadId, ct);

        return JsonSerializer.Serialize(
            new
            {
                latestSeqId = seq,
                agents,
                threads,
                reviews,
                swarmTasks,
                activeFileLeases = leases,
                costAndCacheTelemetry = telemetry with { Attempts = [], ReviewOutcomes = [] }
            },
            RelayJson.IndentedOptions);
    }

    [McpServerTool(Name = "huddle_cost_report")]
    [Description("Retrieve cost coverage and optionally the complete linked inference attempt trace for a thread. Dollar amounts are estimates, not reconciled billing.")]
    public async Task<string> GetCostReportAsync(
        [Description("Optional thread filter.")] string? threadId = null,
        [Description("Include full attempt records and linked review outcomes; defaults to summary only.")] bool includeTrace = false,
        CancellationToken ct = default)
    {
        var report = await coordinator.Store.GetCostTelemetryReportAsync(threadId, ct);
        return JsonSerializer.Serialize(includeTrace ? report : report with { Attempts = [], ReviewOutcomes = [] }, RelayJson.IndentedOptions);
    }

    private static AgentRole ParseRoles(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return AgentRole.All;
        }

        var result = AgentRole.None;
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<AgentRole>(part, ignoreCase: true, out var r))
            {
                result |= r;
            }
        }

        return result == AgentRole.None ? AgentRole.All : result;
    }

    private static List<string> ParseStringList(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, RelayJson.Options) ?? [];
        }
        catch
        {
            return [json];
        }
    }

    private static List<ReviewFinding> ParseFindings(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "[]")
        {
            return [];
        }

        using var doc = JsonDocument.Parse(json);
        var list = new List<ReviewFinding>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var sevStr = item.TryGetProperty("severity", out var sP) ? sP.GetString() : "Minor";
            if (!Enum.TryParse<FindingSeverity>(sevStr, ignoreCase: true, out var sev))
            {
                sev = FindingSeverity.Minor;
            }

            list.Add(new ReviewFinding(
                FindingId: Guid.NewGuid().ToString("N")[..10],
                Severity: sev,
                Category: item.TryGetProperty("category", out var cP) ? cP.GetString() ?? "general" : "general",
                FilePath: item.TryGetProperty("filePath", out var fP) ? fP.GetString() : null,
                StartLine: item.TryGetProperty("startLine", out var slP) && slP.TryGetInt32(out var sl) ? sl : null,
                EndLine: item.TryGetProperty("endLine", out var elP) && elP.TryGetInt32(out var el) ? el : null,
                Description: item.TryGetProperty("description", out var dP) ? dP.GetString() ?? string.Empty : string.Empty,
                SuggestedFix: item.TryGetProperty("suggestedFix", out var sfP) ? sfP.GetString() : null));
        }

        return list;
    }
}
