using System.Collections.Concurrent;
using System.Text.Json;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;

namespace LlmHuddle.Core.Services;

public sealed class RelayCoordinatorService
{
    private readonly IRelayStore _store;
    private readonly IRelayEventNotifier _notifier;
    private readonly IReadOnlyDictionary<string, IModelBackend> _backends;
    private readonly IPreflightRunner _preflightRunner;
    private readonly IWorktreeManager _worktreeManager;
    private readonly RelayWorkspaceConfig _config;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _rateLimitedProfiles = new(StringComparer.OrdinalIgnoreCase);

    public RelayCoordinatorService(
        IRelayStore store,
        IRelayEventNotifier notifier,
        IEnumerable<IModelBackend> backends,
        IPreflightRunner preflightRunner,
        IWorktreeManager worktreeManager,
        RelayWorkspaceConfig config)
    {
        _store = store;
        _notifier = notifier;
        _backends = backends.ToDictionary(b => b.Kind, StringComparer.OrdinalIgnoreCase);
        _preflightRunner = preflightRunner;
        _worktreeManager = worktreeManager;
        _config = config;
    }

    public IRelayStore Store => _store;
    public IRelayEventNotifier Notifier => _notifier;
    public RelayWorkspaceConfig Config => _config;

    public async Task<AgentRegistration> RegisterAgentAsync(
        string agentId,
        string displayName,
        ModelFamily family,
        string modelId,
        AgentRole roles,
        BillingMode billing,
        IReadOnlyList<string>? capabilities = null,
        string? workspaceRoot = null,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var registration = new AgentRegistration(
            AgentId: agentId.Trim(),
            DisplayName: string.IsNullOrWhiteSpace(displayName) ? agentId.Trim() : displayName.Trim(),
            Family: family,
            ModelId: modelId.Trim(),
            Roles: roles == AgentRole.None ? AgentRole.All : roles,
            Billing: billing,
            Capabilities: capabilities ?? [],
            WorkspaceRoot: workspaceRoot ?? Directory.GetCurrentDirectory(),
            RegisteredAtUtc: now,
            LastHeartbeatUtc: now);

        var saved = await _store.UpsertAgentAsync(registration, ct);
        var seq = await _store.GetLatestSequenceAsync(ct);
        await _notifier.PublishAsync(
            new RelayBusEvent(seq, "agent.registered", null, "*", saved.AgentId, now),
            ct);
        return saved;
    }

    public async Task<RelayThread> EnsureThreadAsync(
        string threadId,
        string? title = null,
        string? epicGoal = null,
        string? adrMarkdown = null,
        CancellationToken ct = default)
    {
        var existing = await _store.GetThreadAsync(threadId, ct);
        var now = DateTimeOffset.UtcNow;
        string? adrArtifactId = existing?.PinnedAdrArtifactId;

        if (!string.IsNullOrWhiteSpace(adrMarkdown))
        {
            var adrArtifact = await _store.PutArtifactAsync(
                kind: "adr",
                title: $"ADR for {threadId}",
                mimeType: "text/markdown",
                content: adrMarkdown,
                ct: ct);
            adrArtifactId = adrArtifact.ArtifactId;
        }

        if (existing is not null)
        {
            if (adrArtifactId == existing.PinnedAdrArtifactId &&
                string.IsNullOrWhiteSpace(title) &&
                string.IsNullOrWhiteSpace(epicGoal))
            {
                return existing;
            }

            var updated = existing with
            {
                Title = string.IsNullOrWhiteSpace(title) ? existing.Title : title,
                EpicGoal = string.IsNullOrWhiteSpace(epicGoal) ? existing.EpicGoal : epicGoal,
                PinnedAdrArtifactId = adrArtifactId,
                UpdatedAtUtc = now
            };
            return await _store.CreateOrUpdateThreadAsync(updated, ct);
        }

        var created = new RelayThread(
            ThreadId: threadId,
            Title: string.IsNullOrWhiteSpace(title) ? threadId : title,
            EpicGoal: epicGoal ?? string.Empty,
            PinnedAdrArtifactId: adrArtifactId,
            PinnedContextArtifactIds: [],
            CompactedEpochSummary: null,
            CompactedUpToSeqId: 0,
            CreatedAtUtc: now,
            UpdatedAtUtc: now);

        return await _store.CreateOrUpdateThreadAsync(created, ct);
    }

    public async Task<(RelayMessage Sent, IReadOnlyList<RelayMessage> Replies)> SendMessageAsync(
        string threadId,
        string senderId,
        ModelFamily senderFamily,
        string recipientSelector,
        MessageIntent intent,
        string summary,
        string body,
        DebateMove debateMove = DebateMove.None,
        string? taskId = null,
        string? reviewId = null,
        IReadOnlyList<ArtifactPointer>? artifacts = null,
        bool waitForReply = false,
        TimeSpan? waitTimeout = null,
        CancellationToken ct = default)
    {
        var thread = await EnsureThreadAsync(threadId, ct: ct);
        var now = DateTimeOffset.UtcNow;

        var msg = new RelayMessage(
            MessageId: Guid.NewGuid().ToString("N")[..16],
            SeqId: 0,
            ThreadId: thread.ThreadId,
            TaskId: taskId,
            ReviewId: reviewId,
            SenderId: senderId,
            SenderFamily: senderFamily,
            RecipientSelector: string.IsNullOrWhiteSpace(recipientSelector) ? "*" : recipientSelector,
            Intent: intent,
            DebateMove: debateMove,
            Summary: string.IsNullOrWhiteSpace(summary) ? TruncateSummary(body) : summary,
            Body: body,
            Artifacts: artifacts ?? [],
            CreatedAtUtc: now);

        var persisted = await _store.AppendMessageAsync(msg, ct);
        await TryCompactThreadIfNeededAsync(thread, ct);

        await _notifier.PublishAsync(
            new RelayBusEvent(
                persisted.SeqId,
                "message.appended",
                persisted.ThreadId,
                persisted.RecipientSelector,
                persisted.MessageId,
                now),
            ct);

        if (!waitForReply)
        {
            return (persisted, []);
        }

        var replies = await WaitForMessagesAsync(
            forAgentId: senderId,
            threadId: thread.ThreadId,
            afterSeqId: persisted.SeqId,
            timeout: waitTimeout ?? TimeSpan.FromSeconds(60),
            excludeSenderId: senderId,
            ct: ct);

        return (persisted, replies);
    }

    public async Task<IReadOnlyList<RelayMessage>> WaitForMessagesAsync(
        string? forAgentId,
        string? threadId,
        long afterSeqId,
        TimeSpan timeout,
        string? excludeSenderId = null,
        CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            var candidates = await _store.QueryMessagesAsync(
                threadId: threadId,
                forAgentOrSelector: forAgentId,
                afterSeqId: afterSeqId,
                limit: 50,
                ct: ct);

            var filtered = string.IsNullOrWhiteSpace(excludeSenderId)
                ? candidates
                : candidates.Where(m => !string.Equals(m.SenderId, excludeSenderId, StringComparison.OrdinalIgnoreCase)).ToList();

            if (filtered.Count > 0)
            {
                return filtered;
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return [];
            }

            var currentSeq = await _store.GetLatestSequenceAsync(ct);
            await _notifier.WaitForSignalAsync(
                Math.Max(afterSeqId, currentSeq),
                remaining < TimeSpan.FromSeconds(2) ? remaining : TimeSpan.FromSeconds(2),
                ct);
        }
    }

    public async Task<(CheckpointCapsule Capsule, ArtifactRecord Artifact, RelayMessage Message)> CreateHandoverAsync(
        string threadId,
        string? taskId,
        string fromAgentId,
        ModelFamily fromFamily,
        string toRecipientSelector,
        string goal,
        IReadOnlyList<string> completedSteps,
        IReadOnlyList<string> pendingSteps,
        IReadOnlyList<string> touchedFiles,
        IReadOnlyList<string>? failingChecks = null,
        string? activeBranchOrWorktree = null,
        string? diffContent = null,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var artifactIds = new List<string>();
        var pointers = new List<ArtifactPointer>();

        if (!string.IsNullOrWhiteSpace(diffContent))
        {
            var diffArtifact = await _store.PutArtifactAsync(
                kind: "git-diff",
                title: $"Handover diff from {fromAgentId}",
                mimeType: "text/x-patch",
                content: diffContent,
                ct: ct);
            artifactIds.Add(diffArtifact.ArtifactId);
            pointers.Add(diffArtifact.ToPointer());
        }

        var capsule = new CheckpointCapsule(
            CheckpointId: $"chk-{Guid.NewGuid():N}"[..16],
            ThreadId: threadId,
            TaskId: taskId,
            FromAgentId: fromAgentId,
            FromFamily: fromFamily,
            Goal: goal,
            CompletedSteps: completedSteps,
            PendingSteps: pendingSteps,
            ActiveBranchOrWorktree: activeBranchOrWorktree,
            TouchedFiles: touchedFiles,
            FailingChecks: failingChecks ?? [],
            ArtifactIds: artifactIds,
            CreatedAtUtc: now);

        var capsuleJson = JsonSerializer.Serialize(capsule, new JsonSerializerOptions { WriteIndented = true });
        var capsuleArtifact = await _store.PutArtifactAsync(
            kind: "checkpoint",
            title: $"Checkpoint {capsule.CheckpointId}: {goal}",
            mimeType: "application/json",
            content: capsuleJson,
            ct: ct);
        pointers.Add(capsuleArtifact.ToPointer());

        var summary = $"Handover [{capsule.CheckpointId}] from {fromAgentId}: {completedSteps.Count} done, {pendingSteps.Count} remaining.";
        var body =
            $"""
            Goal: {goal}
            Branch/Worktree: {activeBranchOrWorktree ?? "(workspace root)"}
            Completed: {string.Join("; ", completedSteps)}
            Next Steps: {string.Join("; ", pendingSteps)}
            Touched Files ({touchedFiles.Count}): {string.Join(", ", touchedFiles)}
            Checkpoint Artifact: artifact://{capsuleArtifact.ArtifactId}
            """;

        var (sent, _) = await SendMessageAsync(
            threadId: threadId,
            senderId: fromAgentId,
            senderFamily: fromFamily,
            recipientSelector: toRecipientSelector,
            intent: MessageIntent.Handover,
            summary: summary,
            body: body,
            taskId: taskId,
            artifacts: pointers,
            waitForReply: false,
            ct: ct);

        return (capsule, capsuleArtifact, sent);
    }

    public async Task<ReviewSession> RequestCrossModelReviewAsync(
        string threadId,
        string? taskId,
        string authorAgentId,
        ModelFamily authorFamily,
        string adrSummary,
        string diffContent,
        IReadOnlyList<string> changedFiles,
        string? existingReviewId = null,
        string? reviewerSelector = null,
        int? maxRounds = null,
        bool runPreflight = true,
        string? workingDirectory = null,
        bool autoInvokeBackendIfAvailable = false,
        string? preferredBackendProfile = null,
        bool waitForPeerReview = false,
        TimeSpan? waitTimeout = null,
        CancellationToken ct = default,
        string? evidenceBaseRevision = null,
        string? evidenceHeadRevision = null)
    {
        await EnsureThreadAsync(threadId, adrMarkdown: adrSummary, ct: ct);
        var now = DateTimeOffset.UtcNow;

        PreflightResult preflight = new(true, 0, "Skipped or no preflight commands configured.");
        if (runPreflight && _config.PreflightCommands.Count > 0)
        {
            preflight = await _preflightRunner.RunAsync(
                _config.PreflightCommands,
                workingDirectory ?? Directory.GetCurrentDirectory(),
                ct);
        }

        var diffArtifact = await _store.PutArtifactAsync(
            kind: "git-diff",
            title: $"Review patch by {authorAgentId}",
            mimeType: "text/x-patch",
            content: diffContent,
            ct: ct);

        var enforceCross = _config.EnforceCrossFamilyReview && authorFamily != ModelFamily.Unknown;
        var effectiveSelector = !string.IsNullOrWhiteSpace(reviewerSelector)
            ? reviewerSelector
            : enforceCross
                ? $"@role:Reviewer&!{authorFamily}"
                : "@role:Reviewer";

        ReviewSession session;
        ReviewSession? expectedPrior = null;
        if (!string.IsNullOrWhiteSpace(existingReviewId))
        {
            var prior = await _store.GetReviewSessionAsync(existingReviewId, ct)
                        ?? throw new InvalidOperationException($"Review session '{existingReviewId}' not found.");
            expectedPrior = prior;
            session = ReviewStateMachine.ResubmitPatch(
                prior,
                diffArtifact.ArtifactId,
                changedFiles,
                preflight.Passed,
                preflight.Output,
                now);
        }
        else
        {
            var draft = new ReviewSession(
                ReviewId: $"rev-{Guid.NewGuid():N}"[..16],
                ThreadId: threadId,
                TaskId: taskId,
                AuthorAgentId: authorAgentId,
                AuthorFamily: authorFamily,
                AssignedReviewerSelector: effectiveSelector,
                DiffArtifactId: diffArtifact.ArtifactId,
                AdrSummary: adrSummary,
                ChangedFiles: changedFiles,
                CurrentRound: 0,
                MaxRounds: maxRounds ?? _config.DefaultMaxReviewRounds,
                EnforceCrossFamily: enforceCross,
                State: ReviewState.Draft,
                PreflightOutput: null,
                Rounds: [],
                CreatedAtUtc: now,
                UpdatedAtUtc: now);

            session = ReviewStateMachine.ApplyPreflightResult(draft, preflight.Passed, preflight.Output, now);
        }

        session = session with { EvidenceBaseRevision = evidenceBaseRevision, EvidenceHeadRevision = evidenceHeadRevision };
        if (expectedPrior is not null && _store is IReviewSessionCompareExchange conditional)
        {
            if (!await conditional.TrySaveReviewSessionAsync(expectedPrior, session, ct))
                return await _store.GetReviewSessionAsync(session.ReviewId, ct) ?? expectedPrior;
        }
        else session = await _store.SaveReviewSessionAsync(session, ct);

        if (!preflight.Passed)
        {
            // Short-circuit: 0 reviewer LLM tokens burned on broken builds/tests!
            return session;
        }

        var (requestMsg, _) = await SendMessageAsync(
            threadId: threadId,
            senderId: authorAgentId,
            senderFamily: authorFamily,
            recipientSelector: effectiveSelector,
            intent: MessageIntent.ReviewRequest,
            summary: $"Review requested [{session.ReviewId}] round {session.CurrentRound + 1}/{session.MaxRounds} ({changedFiles.Count} files)",
            body: $"ADR: {adrSummary}\nChanged files: {string.Join(", ", changedFiles)}\nDiff artifact: artifact://{diffArtifact.ArtifactId}",
            taskId: taskId,
            reviewId: session.ReviewId,
            artifacts: [diffArtifact.ToPointer()],
            waitForReply: false,
            ct: ct);

        if (autoInvokeBackendIfAvailable)
        {
            return await ExecuteAutomatedBackendReviewAsync(
                session,
                diffContent,
                preferredBackendProfile,
                workingDirectory,
                ct);
        }

        if (waitForPeerReview)
        {
            return await WaitForReviewTransitionAsync(
                session.ReviewId,
                requestMsg.SeqId,
                waitTimeout ?? TimeSpan.FromSeconds(90),
                ct);
        }

        return session;
    }

    public async Task<ReviewSession> SubmitReviewVerdictAsync(
        string reviewId,
        string reviewerAgentId,
        ModelFamily reviewerFamily,
        IReadOnlyList<ReviewFinding> findings,
        string summary,
        bool disputeArchitecture = false,
        CancellationToken ct = default,
        bool invalidAutomatedResponse = false,
        ReviewSession? expectedSession = null)
    {
        var session = await _store.GetReviewSessionAsync(reviewId, ct)
                      ?? throw new InvalidOperationException($"Review '{reviewId}' not found.");

        // An automated response belongs to the exact review snapshot it evaluated.
        // Another worker may already have committed, or the author may have revised the patch.
        if (expectedSession is not null && JsonSerializer.Serialize(session) != JsonSerializer.Serialize(expectedSession))
            return session;

        var now = DateTimeOffset.UtcNow;
        var updated = ReviewStateMachine.ApplyVerdict(
            session,
            reviewerAgentId,
            reviewerFamily,
            findings,
            summary,
            disputeArchitecture,
            now,
            invalidAutomatedResponse);

        if (_store is IReviewSessionCompareExchange conditional)
        {
            if (!await conditional.TrySaveReviewSessionAsync(session, updated, ct))
                return await _store.GetReviewSessionAsync(reviewId, ct) ?? session;
        }
        else
        {
            // Preserve existing custom store contracts; built-in stores provide the atomic capability.
            updated = await _store.SaveReviewSessionAsync(updated, ct);
        }

        await SendMessageAsync(
            threadId: updated.ThreadId,
            senderId: reviewerAgentId,
            senderFamily: reviewerFamily,
            recipientSelector: updated.AuthorAgentId,
            intent: MessageIntent.ReviewVerdict,
            summary: $"Review [{updated.ReviewId}] Round {updated.CurrentRound} -> {updated.State}: {summary}",
            body: FormatFindingsMarkdown(updated.Rounds[^1]),
            taskId: updated.TaskId,
            reviewId: updated.ReviewId,
            waitForReply: false,
            ct: ct);

        return updated;
    }

    public async Task<IReadOnlyList<SwarmTask>> PublishSwarmPlanAsync(
        string threadId,
        string epicGoal,
        IReadOnlyList<SwarmTask> tasks,
        CancellationToken ct = default)
    {
        await EnsureThreadAsync(threadId, title: epicGoal, epicGoal: epicGoal, ct: ct);
        var saved = await _store.CreateSwarmTasksAsync(tasks, ct);
        var seq = await _store.GetLatestSequenceAsync(ct);
        await _notifier.PublishAsync(
            new RelayBusEvent(seq, "swarm.created", threadId, "@all", threadId, DateTimeOffset.UtcNow),
            ct);
        return saved;
    }

    public async Task<SwarmTask?> ClaimNextSwarmTaskAsync(
        AgentRegistration agent,
        bool createGitWorktree = false,
        CancellationToken ct = default)
    {
        var leaseDuration = TimeSpan.FromMinutes(_config.DefaultLeaseMinutes);
        var claimed = await _store.ClaimNextReadySwarmTaskAsync(agent, leaseDuration, ct);
        if (claimed is null)
        {
            return null;
        }

        if (createGitWorktree)
        {
            var wt = await _worktreeManager.TryCreateWorktreeAsync(agent.WorkspaceRoot, claimed.TaskId, ct);
            if (wt is not null)
            {
                claimed = await _store.UpdateSwarmTaskWorktreeAsync(
                              claimed.TaskId,
                              wt.WorktreePath,
                              wt.BranchName,
                              ct) ?? claimed;
            }
        }

        var seq = await _store.GetLatestSequenceAsync(ct);
        await _notifier.PublishAsync(
            new RelayBusEvent(seq, "swarm.task.claimed", claimed.ThreadId, agent.AgentId, claimed.TaskId, DateTimeOffset.UtcNow),
            ct);
        return claimed;
    }

    public async Task<SwarmTask> CompleteSwarmTaskAsync(
        string taskId,
        string agentId,
        bool succeeded,
        string resultSummary,
        string? diffContent = null,
        CancellationToken ct = default)
    {
        var artifactIds = new List<string>();
        if (!string.IsNullOrWhiteSpace(diffContent))
        {
            var art = await _store.PutArtifactAsync(
                kind: "git-diff",
                title: $"Task {taskId} diff",
                mimeType: "text/x-patch",
                content: diffContent,
                ct: ct);
            artifactIds.Add(art.ArtifactId);
        }

        var finalState = succeeded ? SwarmTaskState.Completed : SwarmTaskState.Failed;
        var updated = await _store.CompleteSwarmTaskAsync(
            taskId,
            agentId,
            finalState,
            resultSummary,
            artifactIds,
            ct);

        await _store.ReleaseFileLeasesAsync(agentId, taskId, ct);
        var seq = await _store.GetLatestSequenceAsync(ct);
        await _notifier.PublishAsync(
            new RelayBusEvent(seq, "swarm.task.completed", updated.ThreadId, "*", updated.TaskId, DateTimeOffset.UtcNow),
            ct);
        return updated;
    }

    public async Task<(string ResponseText, TokenUsageEntry Usage, CompiledPrompt Compiled)> AskModelWithCachingAsync(
        string? threadId,
        string operationKind,
        string instruction,
        string? diffOrPayload = null,
        AgentRole requiredRole = AgentRole.Reviewer,
        TaskComplexity complexity = TaskComplexity.AdversarialReview,
        ModelFamily? excludeFamily = null,
        string? explicitProfileId = null,
        string? workingDirectory = null,
        CancellationToken ct = default,
        bool requireStructuredReview = false,
        string? logicalTaskId = null,
        string? reviewId = null,
        string? evidenceBaseRevision = null,
        string? evidenceHeadRevision = null)
    {
        workingDirectory ??= _config.ResolvedWorkspaceRoot;
        logicalTaskId ??= Guid.NewGuid().ToString("N");
        var invocationId = Guid.NewGuid().ToString("N");
        RelayThread? thread = null;
        string? adrText = null;
        var pinnedReferences = new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyList<string> turnSummaries = [];

        if (!string.IsNullOrWhiteSpace(threadId))
        {
            thread = await _store.GetThreadAsync(threadId, ct);
            foreach (var artifactId in (requireStructuredReview ? thread?.PinnedContextArtifactIds ?? [] : []).Order(StringComparer.Ordinal))
            {
                var pinned = await _store.GetArtifactAsync(artifactId, ct);
                if (pinned is null)
                    throw new ReviewContextCapacityException($"Pinned context artifact '{artifactId}' is unavailable; review evidence is incomplete.");
                pinnedReferences[artifactId.Replace('\\', '/')] = pinned.Content;
            }
            if (thread?.PinnedAdrArtifactId is not null)
            {
                var adrArtifact = await _store.GetArtifactAsync(thread.PinnedAdrArtifactId, ct);
                adrText = adrArtifact?.Content;
                if (requireStructuredReview && adrArtifact is null)
                    throw new ReviewContextCapacityException("Pinned ADR is unavailable; review evidence is incomplete.");
            }

            var history = requireStructuredReview ? await _store.QueryRecentMessagesAsync(
                threadId: threadId,
                afterSeqId: thread?.CompactedUpToSeqId ?? 0,
                limit: 30,
                ct: ct) : await _store.QueryMessagesAsync(
                threadId: threadId,
                afterSeqId: thread?.CompactedUpToSeqId ?? 0,
                limit: 30,
                ct: ct);
            turnSummaries = history.Select(m => $"[{m.Intent}] {m.SenderId} ({m.SenderFamily}): {m.Summary}").ToList();
        }

        var compiled = PromptCacheCompiler.Compile(new PromptCompilationRequest
        {
            PinnedAdrText = adrText,
            PinnedReferenceFiles = pinnedReferences,
            EvidenceBaseRevision = evidenceBaseRevision,
            EvidenceHeadRevision = evidenceHeadRevision,
            CompactedEpochSummary = thread?.CompactedEpochSummary,
            AppendOnlyTurnSummaries = turnSummaries,
            CurrentInstruction = instruction,
            DiffOrArtifactDelta = diffOrPayload,
            ContextPolicy = requireStructuredReview ? _config.ReviewContextPolicy : null,
            VolatileMetadataFooter = $"operation={operationKind}"
        });

        var now = DateTimeOffset.UtcNow;
        var profile = ResolveProfile(explicitProfileId, requiredRole, complexity, excludeFamily, now)
                      ?? throw new InvalidOperationException("No eligible model backend profile available (all matching profiles are missing or rate-limited).");

        // Layers 4 & 5: Per-profile Content-Addressed Deduplication Cache + Subscription-First 429 Failover Routing
        var attemptedProfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (profile is not null && attemptedProfiles.Add(profile.ProfileId))
        {
            // Only explicitly read-only operations participate. Custom stores without atomic coordination bypass.
            var cacheCoordinator = _store as IInferenceCacheCoordinator;
            var readOnly = (requiredRole & AgentRole.Coder) == 0 && operationKind is
                "code-review" or "worker-review" or "security-audit" or "architecture-check" or "analysis" or "consultation";
            var workspaceIdentity = !string.IsNullOrWhiteSpace(_config.CacheWorkspaceId)
                ? "logical:" + _config.CacheWorkspaceId
                : "local:" + Environment.MachineName + ":" + Path.GetFullPath(workingDirectory ?? _config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory());
            var dedupKey = readOnly && cacheCoordinator is not null
                ? DeduplicationKeyBuilder.BuildCompleteKey(operationKind, compiled, profile, workspaceIdentity, requireStructuredReview,
                    _backends.TryGetValue(profile.Kind, out var identityBackend) && identityBackend is IModelBackendCacheIdentity identity
                        ? identity.GetCacheFingerprint(profile) : null)
                : null;
            var ownerToken = Guid.NewGuid().ToString("N");
            var ownsReservation = false;
            try
            {
                CachedInferenceEntry? cached = null;
                if (dedupKey is not null)
                {
                    var wait = System.Diagnostics.Stopwatch.StartNew();
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            ownsReservation = await cacheCoordinator!.TryAcquireInferenceAsync(dedupKey, ownerToken, TimeSpan.FromMinutes(15), ct);
                        }
                        catch (NotSupportedException)
                        {
                            // Legacy HTTP hub: execute safely without cache publication.
                            dedupKey = null;
                            break;
                        }
                        cached = await _store.TryGetCachedInferenceAsync(dedupKey, ct);
                        if ((cached is not null && CanCacheResponse(cached.ResponseText)) || ownsReservation) break;
                        if (wait.Elapsed >= TimeSpan.FromSeconds(30))
                            throw new InferenceReservationWaitTimeoutException("An equivalent inference is still running; retry after its reservation completes or expires.");
                        await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                    }
                }
                if (cached is not null && CanCacheResponse(cached.ResponseText))
                {
                    var hitUsage = CostCalculator.ComputeUsage(
                        entryId: Guid.NewGuid().ToString("N")[..16],
                        threadId: threadId,
                        profile: profile,
                        uncachedInputTokens: 0,
                        cachedReadTokens: 0,
                        cacheWriteTokens: 0,
                        outputTokens: 0,
                        deduplicatedHit: true,
                        nowUtc: DateTimeOffset.UtcNow) with
                    {
                        TaskId = logicalTaskId, InvocationId = invocationId, ReviewId = reviewId, OperationKind = operationKind,
                        Outcome = "cache_hit", UsageSource = "relay_cache", BackendCalls = 0,
                        AvoidedInputTokens = cached.SavedInputTokens, AvoidedOutputTokens = cached.SavedOutputTokens,
                        StartedAtUtc = now, CompletedAtUtc = DateTimeOffset.UtcNow,
                        EstimatedMeteredCostUsd = 0m, PromptHash = PromptHash(),
                        EvidenceHash = TokenEstimator.ComputeSha256Hex(diffOrPayload ?? ""),
                        RateCardVersion = RateHash(profile),
                        InputRateUsdPerMillion = profile.InputUsdPerMillion,
                        CachedReadRateUsdPerMillion = profile.CachedInputUsdPerMillion,
                        CacheWriteRateUsdPerMillion = profile.CacheWriteUsdPerMillion,
                        OutputRateUsdPerMillion = profile.OutputUsdPerMillion
                    };
                    await _store.RecordTokenUsageAsync(hitUsage, ct);
                    return (cached.ResponseText, hitUsage, compiled);
                }

                if (!_backends.TryGetValue(profile.Kind, out var backend))
                {
                    throw new InvalidOperationException($"No registered IModelBackend for kind '{profile.Kind}'.");
                }

                await using var renewingLease = ownsReservation
                    ? new InferenceReservationLease(cacheCoordinator!, dedupKey!, ownerToken, TimeSpan.FromMinutes(15), ct) : null;
                var started = DateTimeOffset.UtcNow;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                ModelExecutionResult execResult;
                try
                {
                    execResult = await backend.ExecuteAsync(profile, compiled, workingDirectory, renewingLease?.Token ?? ct);
                    renewingLease?.ThrowIfLost();
                    if (execResult.OutputTruncated || (compiled.OutputTokenLimit is { } outputLimit &&
                        (execResult.OutputTokens >= outputLimit || TokenEstimator.EstimateTokens(execResult.OutputText) >= outputLimit)))
                        execResult = execResult with { Success = false, OutputTruncated = true, ErrorMessage = "Review output reached its configured capacity; human review is required." };
                }
                catch (Exception ex)
                {
                    timer.Stop();
                    await _store.RecordTokenUsageAsync(BuildAttempt(
                        new ModelExecutionResult(false, false, "", 0, 0, 0, 0),
                        ex is OperationCanceledException ? "cancelled" : "exception"), CancellationToken.None);
                    throw;
                }
                timer.Stop();
                var usage = BuildAttempt(execResult, execResult.IsRateLimited ? "rate_limited" :
                    !execResult.Success ? "failed" : !CanCacheResponse(execResult.OutputText) ? "invalid_verdict" : "success");
                await _store.RecordTokenUsageAsync(usage, CancellationToken.None);

                TokenUsageEntry BuildAttempt(ModelExecutionResult result, string outcome)
                {
                    // Missing provider usage must remain unknown, including on failures.
                    var counted = result.UsageSource is "provider_reported" or "provider_partial" or "local_estimate";
                    var entry = CostCalculator.ComputeUsage(Guid.NewGuid().ToString("N")[..16], threadId, profile,
                        counted ? result.UncachedInputTokens : 0, counted ? result.CachedReadTokens : 0,
                        counted ? result.CacheWriteTokens : 0, counted ? result.OutputTokens : 0, false, started);
                    return entry with
                    {
                        TaskId = logicalTaskId, InvocationId = invocationId, ReviewId = reviewId, OperationKind = operationKind,
                        Outcome = outcome, UsageSource = result.UsageSource, BackendCalls = 1,
                        BackendLatencyMs = timer.Elapsed.TotalMilliseconds, StartedAtUtc = started,
                        CompletedAtUtc = DateTimeOffset.UtcNow,
                        EstimatedMeteredCostUsd = profile.Billing != BillingMode.MeteredApi ? 0m :
                            result.UsageSource == "provider_reported" ?
                            (result.UncachedInputTokens * profile.InputUsdPerMillion + result.CachedReadTokens * profile.CachedInputUsdPerMillion +
                             result.CacheWriteTokens * profile.CacheWriteUsdPerMillion + result.OutputTokens * profile.OutputUsdPerMillion) / 1_000_000m : null,
                        RawProviderUsage = result.RawProviderUsage, ProviderRequestId = result.ProviderRequestId,
                        PromptHash = PromptHash(), EvidenceHash = TokenEstimator.ComputeSha256Hex(diffOrPayload ?? ""),
                        BaselineCostWithoutOptimizationUsd = profile.Billing == BillingMode.MeteredApi && result.UsageSource == "provider_reported"
                            ? entry.BaselineCostWithoutOptimizationUsd : 0m,
                        RateCardVersion = RateHash(profile),
                        InputRateUsdPerMillion = profile.InputUsdPerMillion,
                        CachedReadRateUsdPerMillion = profile.CachedInputUsdPerMillion,
                        CacheWriteRateUsdPerMillion = profile.CacheWriteUsdPerMillion,
                        OutputRateUsdPerMillion = profile.OutputUsdPerMillion
                    };
                }
                if (execResult.IsRateLimited)
                {
                    _rateLimitedProfiles[profile.ProfileId] = DateTimeOffset.UtcNow.AddMinutes(15);
                    if (!string.IsNullOrWhiteSpace(explicitProfileId))
                    {
                        throw new InvalidOperationException($"Profile '{profile.ProfileId}' is currently rate-limited: {execResult.ErrorMessage}");
                    }

                    profile = ResolveProfile(null, requiredRole, complexity, excludeFamily, DateTimeOffset.UtcNow);
                    continue;
                }

                if (!execResult.Success)
                {
                    if (execResult.OutputTruncated)
                        throw new ReviewContextCapacityException(execResult.ErrorMessage ?? "Review output was truncated; human review is required.");
                    throw new InvalidOperationException(
                        $"Model execution failed on profile '{profile.ProfileId}': {execResult.ErrorMessage}");
                }

                if (dedupKey is not null && ownsReservation && !execResult.OutputTruncated && CanCacheResponse(execResult.OutputText))
                {
                    var published = await cacheCoordinator!.CompleteInferenceAsync(
                        new CachedInferenceEntry(
                            CacheKey: dedupKey,
                            OperationKind: operationKind,
                            ModelFamily: profile.Family,
                            ModelId: profile.ModelId,
                            ResponseText: execResult.OutputText,
                            SavedInputTokens: execResult.UsageSource is "provider_reported" or "local_estimate"
                                ? execResult.UncachedInputTokens + execResult.CachedReadTokens + execResult.CacheWriteTokens
                                : compiled.TotalEstimatedTokens,
                            SavedOutputTokens: execResult.UsageSource is "provider_reported" or "local_estimate"
                                ? execResult.OutputTokens : TokenEstimator.EstimateTokens(execResult.OutputText),
                            CreatedAtUtc: DateTimeOffset.UtcNow,
                            ExpiresAtUtc: DateTimeOffset.UtcNow.AddHours(12)),
                        ownerToken, ct);
                    if (!published) throw new InvalidOperationException("Inference reservation expired before publication; retry the review.");
                }

                return (execResult.OutputText, usage, compiled);
            }
            finally
            {
                if (ownsReservation && dedupKey is not null)
                    await cacheCoordinator!.ReleaseInferenceAsync(dedupKey, ownerToken, CancellationToken.None);
            }
        }

        throw new InvalidOperationException("All matching model profiles exhausted or rate-limited.");

        string PromptHash() => TokenEstimator.ComputeSha256Hex(compiled.RenderSystemPrompt() + "\n" + compiled.RenderUserPrompt());
        static string RateHash(ModelBackendProfile p) => TokenEstimator.ComputeSha256Hex(FormattableString.Invariant($"{p.InputUsdPerMillion}|{p.CachedInputUsdPerMillion}|{p.CacheWriteUsdPerMillion}|{p.OutputUsdPerMillion}"));
        bool CanCacheResponse(string text) => !requireStructuredReview || AutomatedReviewResponse.Parse(text) is not null;
    }

    public async Task<ReviewSession> ExecuteAutomatedBackendReviewAsync(
        ReviewSession session,
        string diffContent,
        string? preferredBackendProfile,
        string? workingDirectory,
        CancellationToken ct,
        string? reviewerAgentId = null)
    {
        const string reviewPrompt =
            """
            Perform an adversarial code review of the patch below against the Pinned ADR.
            Respond strictly in JSON matching this schema:
            {
              "summary": "1-2 sentence overall verdict",
              "disputeArchitecture": false,
              "findings": [
                {
                  "severity": "Blocking|Major|Minor|Nit",
                  "category": "security|correctness|performance|architecture|style",
                  "filePath": "path/to/file",
                  "startLine": 10,
                  "endLine": 15,
                  "description": "What is wrong and why",
                  "suggestedFix": "Concrete fix"
                }
              ]
            }
            """;

        string responseText;
        TokenUsageEntry usage;
        try
        {
        var submittedPatch = await _store.GetArtifactAsync(session.DiffArtifactId, ct);
        if (submittedPatch is null || string.IsNullOrWhiteSpace(submittedPatch.Content) || string.IsNullOrWhiteSpace(diffContent))
            throw new ReviewContextCapacityException("Submitted patch evidence is missing or empty; human review is required.");
        if (submittedPatch.Content.Replace("\r\n", "\n", StringComparison.Ordinal) != diffContent.Replace("\r\n", "\n", StringComparison.Ordinal))
            throw new ReviewContextCapacityException("Submitted patch evidence differs from the review snapshot; human review is required.");
        var priorInstruction = session.Rounds.Count == 0 ? "" :
            "\nPrior findings to revalidate against the current patch: check each finding and omit resolved findings from the new verdict. Base findings on demonstrated behavior and explicit contracts; do not assume unspecified contracts.\n" +
            JsonSerializer.Serialize(new {
                PriorVerdict = session.Rounds.LastOrDefault()?.ResultingState,
                Findings = session.Rounds.LastOrDefault()?.Findings.Select(f => new {
                    f.Severity, f.Category, FilePath = f.FilePath?.Replace('\\', '/'),
                    f.StartLine, f.EndLine, f.Description, f.SuggestedFix
                }).OrderBy(f => f.FilePath, StringComparer.Ordinal).ThenBy(f => f.StartLine)
                  .ThenBy(f => f.Description, StringComparer.Ordinal).ToArray()
            });
        (responseText, usage, _) = await AskModelWithCachingAsync(
            threadId: session.ThreadId,
            operationKind: "code-review",
            instruction: reviewPrompt + "\nPinned review constraints:\n" + session.AdrSummary + priorInstruction,
            diffOrPayload: diffContent,
            requiredRole: AgentRole.Reviewer,
            complexity: TaskComplexity.AdversarialReview,
            excludeFamily: session.EnforceCrossFamily ? session.AuthorFamily : null,
            explicitProfileId: preferredBackendProfile,
            workingDirectory: workingDirectory,
            ct: ct,
            requireStructuredReview: true,
            logicalTaskId: session.ReviewId,
            reviewId: session.ReviewId,
            evidenceBaseRevision: session.EvidenceBaseRevision,
            evidenceHeadRevision: session.EvidenceHeadRevision);
        }
        catch (ReviewContextCapacityException ex)
        {
            return await SubmitReviewVerdictAsync(session.ReviewId,
                reviewerAgentId ?? "auto:context-policy", ModelFamily.Unknown, [], ex.Message,
                false, ct, invalidAutomatedResponse: true, expectedSession: session);
        }

        var response = AutomatedReviewResponse.Parse(responseText);
        return await SubmitReviewVerdictAsync(
            reviewId: session.ReviewId,
            reviewerAgentId: reviewerAgentId ?? $"auto:{usage.AgentOrProfileId}",
            reviewerFamily: usage.Family,
            findings: response?.ToFindings() ?? [],
            summary: response is null ? "Invalid automated review response. A human review is required."
                : response.Summary ?? "Automated review completed.",
            disputeArchitecture: response?.DisputeArchitecture ?? false,
            ct: ct,
            invalidAutomatedResponse: response is null,
            expectedSession: session);
    }

    private async Task<ReviewSession> WaitForReviewTransitionAsync(
        string reviewId,
        long afterSeqId,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            var current = await _store.GetReviewSessionAsync(reviewId, ct);
            if (current is null || current.State != ReviewState.AwaitingReview)
            {
                return current ?? throw new InvalidOperationException($"Review '{reviewId}' disappeared.");
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return current;
            }

            var seq = await _store.GetLatestSequenceAsync(ct);
            await _notifier.WaitForSignalAsync(
                Math.Max(afterSeqId, seq),
                remaining < TimeSpan.FromSeconds(2) ? remaining : TimeSpan.FromSeconds(2),
                ct);
        }
    }

    private async Task TryCompactThreadIfNeededAsync(RelayThread thread, CancellationToken ct)
    {
        var uncompacted = await _store.QueryMessagesAsync(
            threadId: thread.ThreadId,
            afterSeqId: thread.CompactedUpToSeqId,
            limit: 200,
            ct: ct);

        var compaction = ContextCompactor.CompactIfNeeded(
            thread.CompactedEpochSummary,
            uncompacted,
            _config.ContextCompactionTokenThreshold);

        if (compaction.WasCompacted)
        {
            await _store.CreateOrUpdateThreadAsync(
                thread with
                {
                    CompactedEpochSummary = compaction.NewEpochSummary,
                    CompactedUpToSeqId = compaction.NewCompactedUpToSeqId,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                },
                ct);
        }
    }

    private ModelBackendProfile? ResolveProfile(
        string? explicitProfileId,
        AgentRole requiredRole,
        TaskComplexity complexity,
        ModelFamily? excludeFamily,
        DateTimeOffset nowUtc)
    {
        if (!string.IsNullOrWhiteSpace(explicitProfileId))
        {
            return _config.Profiles.TryGetValue(explicitProfileId, out var found) ? found : null;
        }

        return ModelRoutingPolicy.SelectBestProfile(
            _config.Profiles.Values,
            _rateLimitedProfiles,
            requiredRole,
            complexity,
            excludeFamily,
            nowUtc);
    }

    public static (IReadOnlyList<ReviewFinding> Findings, string Summary, bool Disputed) TryParseStructuredReviewResponse(string raw)
    {
        var response = AutomatedReviewResponse.Parse(raw) ?? throw new FormatException("Invalid automated review response.");
        return (response.ToFindings(), response.Summary ?? "Automated review completed.", response.DisputeArchitecture);
    }

    private static string FormatFindingsMarkdown(ReviewRoundRecord round)
    {
        if (round.Findings.Count == 0)
        {
            return $"Verdict: **{round.ResultingState}** — {round.Summary} (0 findings)";
        }

        var lines = new List<string>
        {
            $"Verdict: **{round.ResultingState}** — {round.Summary}",
            string.Empty
        };

        foreach (var f in round.Findings)
        {
            var loc = string.IsNullOrWhiteSpace(f.FilePath)
                ? "(general)"
                : f.StartLine.HasValue
                    ? $"{f.FilePath}:{f.StartLine}"
                    : f.FilePath;
            lines.Add($"- **[{f.Severity}]** `{loc}` ({f.Category}): {f.Description}" +
                      (string.IsNullOrWhiteSpace(f.SuggestedFix) ? string.Empty : $" | Fix: {f.SuggestedFix}"));
        }

        return string.Join('\n', lines);
    }

    private static string TruncateSummary(string text)
    {
        var singleLine = text.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        return singleLine.Length <= 180 ? singleLine : $"{singleLine[..177]}...";
    }
}

