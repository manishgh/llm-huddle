using System.Text.RegularExpressions;

namespace LlmHuddle.Core.Protocol;

public sealed record SwarmTask(
    string TaskId,
    string ThreadId,
    string Title,
    string Description,
    AgentRole RequiredRole,
    ModelFamily? PreferredFamily,
    IReadOnlyList<string> DependsOnTaskIds,
    IReadOnlyList<string> FileGlobs,
    SwarmTaskState State,
    string? AssignedAgentId,
    string? WorktreePath,
    string? BranchName,
    IReadOnlyList<string> ResultArtifactIds,
    string? ResultSummary,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record FileLease(
    string LeaseId,
    string PathPattern,
    string OwnerAgentId,
    string? TaskId,
    DateTimeOffset AcquiredAtUtc,
    DateTimeOffset ExpiresAtUtc)
{
    public bool IsExpired(DateTimeOffset nowUtc) => ExpiresAtUtc <= nowUtc;
}

public static class SwarmTaskTransitions
{
    public static void ValidateCompletion(SwarmTask existing, SwarmTaskState finalState)
    {
        if (existing.State == SwarmTaskState.Canceled ||
            (finalState == SwarmTaskState.Canceled && existing.State is not (SwarmTaskState.Ready or SwarmTaskState.Pending)))
            throw new InvalidOperationException("Task cannot be canceled or completed from its current state.");
    }
}

public static class FileGlobMatcher
{
    public static string NormalizePattern(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return "**";
        }

        var normalized = pattern.Trim().Replace('\\', '/').TrimStart('/');
        if (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized;
    }

    public static bool IsMatch(string pattern, string candidatePath)
    {
        var normPattern = NormalizePattern(pattern);
        var normPath = NormalizePattern(candidatePath);

        if (normPattern == "**" || normPattern == "*")
        {
            return true;
        }

        var regexPattern = "^" + Regex.Escape(normPattern)
            .Replace(@"\*\*/", "(?:.+/)?")
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*")
            .Replace(@"\?", "[^/]") + "$";

        return Regex.IsMatch(normPath, regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Detects whether two file path/glob scopes overlap so parallel swarm workers cannot edit overlapping files.
    /// </summary>
    public static bool PatternsOverlap(string patternA, string patternB)
    {
        var a = NormalizePattern(patternA);
        var b = NormalizePattern(patternB);

        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || a == "**" || b == "**")
        {
            return true;
        }

        var prefixA = GetLiteralDirectoryPrefix(a);
        var prefixB = GetLiteralDirectoryPrefix(b);

        if (HasWildcard(a) && HasWildcard(b))
        {
            return prefixA.StartsWith(prefixB, StringComparison.OrdinalIgnoreCase) ||
                   prefixB.StartsWith(prefixA, StringComparison.OrdinalIgnoreCase);
        }

        if (HasWildcard(a))
        {
            return IsMatch(a, b);
        }

        if (HasWildcard(b))
        {
            return IsMatch(b, a);
        }

        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasWildcard(string s) =>
        s.Contains('*', StringComparison.Ordinal) || s.Contains('?', StringComparison.Ordinal);

    private static string GetLiteralDirectoryPrefix(string pattern)
    {
        var wildcardIdx = pattern.IndexOfAny(['*', '?']);
        if (wildcardIdx < 0)
        {
            return pattern;
        }

        return pattern[..wildcardIdx];
    }
}
