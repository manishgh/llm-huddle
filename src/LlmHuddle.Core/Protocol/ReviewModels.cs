namespace LlmHuddle.Core.Protocol;

public sealed record ReviewFinding(
    string FindingId,
    FindingSeverity Severity,
    string Category,
    string? FilePath,
    int? StartLine,
    int? EndLine,
    string Description,
    string? SuggestedFix);

public sealed record ReviewRoundRecord(
    int RoundNumber,
    string ReviewerAgentId,
    ModelFamily ReviewerFamily,
    ReviewState ResultingState,
    string Summary,
    IReadOnlyList<ReviewFinding> Findings,
    DateTimeOffset CreatedAtUtc);

public sealed record ReviewSession(
    string ReviewId,
    string ThreadId,
    string? TaskId,
    string AuthorAgentId,
    ModelFamily AuthorFamily,
    string AssignedReviewerSelector,
    string DiffArtifactId,
    string AdrSummary,
    IReadOnlyList<string> ChangedFiles,
    int CurrentRound,
    int MaxRounds,
    bool EnforceCrossFamily,
    ReviewState State,
    string? PreflightOutput,
    IReadOnlyList<ReviewRoundRecord> Rounds,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc)
{
    public string? EvidenceBaseRevision { get; init; }
    public string? EvidenceHeadRevision { get; init; }
    public int BlockingOrMajorCount =>
        Rounds.Count == 0
            ? 0
            : Rounds[^1].Findings.Count(f => f.Severity is FindingSeverity.Blocking or FindingSeverity.Major);
}

public static class ReviewStateMachine
{
    public static ReviewSession ApplyPreflightResult(
        ReviewSession session,
        bool passed,
        string? output,
        DateTimeOffset nowUtc)
    {
        var nextState = passed ? ReviewState.AwaitingReview : ReviewState.PreflightFailed;
        return session with
        {
            State = nextState,
            PreflightOutput = output,
            UpdatedAtUtc = nowUtc
        };
    }

    public static ReviewSession ResubmitPatch(
        ReviewSession session,
        string newDiffArtifactId,
        IReadOnlyList<string> changedFiles,
        bool preflightPassed,
        string? preflightOutput,
        DateTimeOffset nowUtc)
    {
        if (session.State is ReviewState.Approved or ReviewState.EscalatedToHuman)
        {
            throw new InvalidOperationException(
                $"Cannot resubmit patch for review '{session.ReviewId}' in terminal state '{session.State}'.");
        }

        return session with
        {
            DiffArtifactId = newDiffArtifactId,
            ChangedFiles = changedFiles,
            State = preflightPassed ? ReviewState.AwaitingReview : ReviewState.PreflightFailed,
            PreflightOutput = preflightOutput,
            UpdatedAtUtc = nowUtc
        };
    }

    public static ReviewSession ApplyVerdict(
        ReviewSession session,
        string reviewerAgentId,
        ModelFamily reviewerFamily,
        IReadOnlyList<ReviewFinding> findings,
        string summary,
        bool disputeArchitecture,
        DateTimeOffset nowUtc,
        bool invalidAutomatedResponse = false)
    {
        if (session.State != ReviewState.AwaitingReview)
        {
            throw new InvalidOperationException(
                $"Review '{session.ReviewId}' is in state '{session.State}', expected '{ReviewState.AwaitingReview}'.");
        }

        if (string.Equals(session.AuthorAgentId, reviewerAgentId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Self-review prohibited: author '{session.AuthorAgentId}' cannot review its own submission.");
        }

        if (session.EnforceCrossFamily &&
            session.AuthorFamily != ModelFamily.Unknown &&
            reviewerFamily != ModelFamily.Unknown &&
            session.AuthorFamily == reviewerFamily)
        {
            throw new InvalidOperationException(
                $"Cross-family review required: author family '{session.AuthorFamily}' must be reviewed by a different model family.");
        }

        var roundNumber = session.CurrentRound + 1;
        var hasBlockingOrMajor = findings.Any(
            f => f.Severity is FindingSeverity.Blocking or FindingSeverity.Major);

        ReviewState nextState;
        if (invalidAutomatedResponse || disputeArchitecture)
        {
            nextState = ReviewState.EscalatedToHuman;
        }
        else if (!hasBlockingOrMajor)
        {
            nextState = ReviewState.Approved;
        }
        else if (roundNumber >= session.MaxRounds)
        {
            nextState = ReviewState.EscalatedToHuman;
        }
        else
        {
            nextState = ReviewState.ChangesRequested;
        }

        var round = new ReviewRoundRecord(
            roundNumber,
            reviewerAgentId,
            reviewerFamily,
            nextState,
            summary,
            findings,
            nowUtc);

        var updatedRounds = new List<ReviewRoundRecord>(session.Rounds) { round };
        return session with
        {
            CurrentRound = roundNumber,
            State = nextState,
            Rounds = updatedRounds,
            UpdatedAtUtc = nowUtc
        };
    }
}
