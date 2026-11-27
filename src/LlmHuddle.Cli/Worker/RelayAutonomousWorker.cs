using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;

namespace LlmHuddle.Cli.Worker;

public sealed class RelayAutonomousWorker(
    RelayCoordinatorService coordinator,
    string agentId,
    ModelBackendProfile profile,
    AgentRole roles,
    bool createWorktrees)
{
    public async Task RunLoopAsync(CancellationToken ct)
    {
        var agent = await coordinator.RegisterAgentAsync(
            agentId: agentId,
            displayName: $"{agentId} ({profile.ProfileId})",
            family: profile.Family,
            modelId: profile.ModelId,
            roles: roles,
            billing: profile.Billing,
            ct: ct);

        long lastProcessedSeq = 0;

        while (!ct.IsCancellationRequested)
        {
            var didWork = false;

            // 1. Handle awaiting cross-model code reviews matching this worker
            if (roles.HasFlag(AgentRole.Reviewer))
            {
                var pendingReviews = await coordinator.Store.ListReviewSessionsAsync(stateFilter: ReviewState.AwaitingReview, ct: ct);
                foreach (var rev in pendingReviews)
                {
                    if (string.Equals(rev.AuthorAgentId, agent.AgentId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (rev.EnforceCrossFamily &&
                        rev.AuthorFamily != ModelFamily.Unknown &&
                        agent.Family != ModelFamily.Unknown &&
                        rev.AuthorFamily == agent.Family)
                    {
                        continue;
                    }

                    if (!agent.MatchesSelector(rev.AssignedReviewerSelector))
                    {
                        continue;
                    }

                    var diffArtifact = await coordinator.Store.GetArtifactAsync(rev.DiffArtifactId, ct);
                    var diffText = diffArtifact?.Content ?? string.Empty;

                    try
                    {
                        await coordinator.ExecuteAutomatedBackendReviewAsync(rev, diffText, profile.ProfileId,
                            workingDirectory: null, ct: ct, reviewerAgentId: agent.AgentId);
                        didWork = true;
                    }
                    catch (InferenceReservationWaitTimeoutException)
                    {
                        // The owner is still working. Leave this review pending and continue with others;
                        // a later polling pass can reuse the completed response or acquire a new reservation.
                    }
                }
            }

            // 2. Claim and execute ready Swarm DAG tasks matching this worker
            if (roles.HasFlag(AgentRole.Coder) || roles.HasFlag(AgentRole.Tester) || roles.HasFlag(AgentRole.Architect))
            {
                var claimed = await coordinator.ClaimNextSwarmTaskAsync(agent, createWorktrees, ct);
                if (claimed is not null)
                {
                    var workDir = claimed.WorktreePath ?? agent.WorkspaceRoot;
                    try
                    {
                        var (respText, _, _) = await coordinator.AskModelWithCachingAsync(
                            threadId: claimed.ThreadId,
                            operationKind: "swarm-task",
                            instruction: $"Task: {claimed.Title}\n\n{claimed.Description}\n\nLeased file globs: {string.Join(", ", claimed.FileGlobs)}",
                            requiredRole: claimed.RequiredRole == AgentRole.None ? AgentRole.Coder : claimed.RequiredRole,
                            complexity: TaskComplexity.StandardCoding,
                            explicitProfileId: profile.ProfileId,
                            workingDirectory: workDir,
                            ct: ct,
                            logicalTaskId: claimed.TaskId);

                        await coordinator.CompleteSwarmTaskAsync(
                            taskId: claimed.TaskId,
                            agentId: agent.AgentId,
                            succeeded: true,
                            resultSummary: respText.Length <= 500 ? respText : respText[..500],
                            ct: ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        await coordinator.CompleteSwarmTaskAsync(
                            taskId: claimed.TaskId,
                            agentId: agent.AgentId,
                            succeeded: false,
                            resultSummary: $"Worker error: {ex.Message}",
                            ct: ct);
                    }

                    didWork = true;
                }
            }

            if (!didWork)
            {
                lastProcessedSeq = await coordinator.Store.GetLatestSequenceAsync(ct);
                await coordinator.Notifier.WaitForSignalAsync(lastProcessedSeq, TimeSpan.FromSeconds(5), ct);
            }
        }
    }
}
