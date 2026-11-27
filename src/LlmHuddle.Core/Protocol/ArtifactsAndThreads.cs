namespace LlmHuddle.Core.Protocol;

public sealed record ArtifactRecord(
    string ArtifactId,
    string Kind,
    string Title,
    string MimeType,
    string Content,
    int ByteLength,
    int EstimatedTokens,
    string? GitRef,
    DateTimeOffset CreatedAtUtc)
{
    public ArtifactPointer ToPointer() =>
        new(ArtifactId, Kind, Title, EstimatedTokens, GitRef);
}

public sealed record ArtifactPointer(
    string ArtifactId,
    string Kind,
    string Title,
    int EstimatedTokens,
    string? GitRef = null);

public sealed record RelayThread(
    string ThreadId,
    string Title,
    string EpicGoal,
    string? PinnedAdrArtifactId,
    IReadOnlyList<string> PinnedContextArtifactIds,
    string? CompactedEpochSummary,
    long CompactedUpToSeqId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record RelayMessage(
    string MessageId,
    long SeqId,
    string ThreadId,
    string? TaskId,
    string? ReviewId,
    string SenderId,
    ModelFamily SenderFamily,
    string RecipientSelector,
    MessageIntent Intent,
    DebateMove DebateMove,
    string Summary,
    string Body,
    IReadOnlyList<ArtifactPointer> Artifacts,
    DateTimeOffset CreatedAtUtc);

public sealed record CheckpointCapsule(
    string CheckpointId,
    string ThreadId,
    string? TaskId,
    string FromAgentId,
    ModelFamily FromFamily,
    string Goal,
    IReadOnlyList<string> CompletedSteps,
    IReadOnlyList<string> PendingSteps,
    string? ActiveBranchOrWorktree,
    IReadOnlyList<string> TouchedFiles,
    IReadOnlyList<string> FailingChecks,
    IReadOnlyList<string> ArtifactIds,
    DateTimeOffset CreatedAtUtc);

public sealed record RelayBusEvent(
    long SeqId,
    string EventType,
    string? ThreadId,
    string? TargetSelector,
    string? ReferenceId,
    DateTimeOffset OccurredAtUtc);
