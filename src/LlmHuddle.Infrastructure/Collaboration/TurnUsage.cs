using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

/// <summary>Tokens one agent turn used, as its command-line tool reported them. Input includes the cached part.</summary>
public sealed record TurnUsage(long InputTokens, long CachedInputTokens, long CacheWriteTokens, long OutputTokens)
{
    /// <summary>This running total without an earlier one, or null when the two do not belong together.</summary>
    public TurnUsage? Since(TurnUsage earlier)
    {
        var turn = new TurnUsage(InputTokens - earlier.InputTokens, CachedInputTokens - earlier.CachedInputTokens,
            CacheWriteTokens - earlier.CacheWriteTokens, OutputTokens - earlier.OutputTokens);
        return turn is { InputTokens: >= 0, CachedInputTokens: >= 0, CacheWriteTokens: >= 0, OutputTokens: >= 0 } ? turn : null;
    }
}

/// <summary>Token use of one agent. <paramref name="Reported"/> counts the turns whose tool reported usage; the sums cover only those.</summary>
public sealed record AgentUsage(string AgentId, long Turns, long Reported, long InputTokens, long CachedInputTokens, long CacheWriteTokens, long OutputTokens)
{
    public static IReadOnlyList<AgentUsage> Merge(params IEnumerable<AgentUsage>[] parts) => parts.SelectMany(p => p).GroupBy(u => u.AgentId, StringComparer.Ordinal)
        .Select(g => new AgentUsage(g.Key, g.Sum(u => u.Turns), g.Sum(u => u.Reported), g.Sum(u => u.InputTokens), g.Sum(u => u.CachedInputTokens),
            g.Sum(u => u.CacheWriteTokens), g.Sum(u => u.OutputTokens))).OrderBy(u => u.AgentId, StringComparer.Ordinal).ToArray();

    /// <summary>Sums the <c>Usage</c> of stored turns. <paramref name="turns"/> selects their <c>agent</c> and JSON <c>value</c>.</summary>
    internal static IReadOnlyList<AgentUsage> Sum(SqliteCommand cmd, string turns)
    {
        static string Total(string field) => $"coalesce(sum(json_extract(value,'$.Usage.{field}')),0)";
        cmd.CommandText = $"SELECT agent,count(*),count(json_extract(value,'$.Usage.InputTokens')),{Total("InputTokens")},{Total("CachedInputTokens")},{Total("CacheWriteTokens")},{Total("OutputTokens")} " +
            $"FROM ({turns}) WHERE json_extract(value,'$.CompletedAtUtc') IS NOT NULL GROUP BY agent";
        using var r = cmd.ExecuteReader();
        var result = new List<AgentUsage>();
        while (r.Read()) result.Add(new(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6)));
        return result;
    }
}

public sealed partial class NativeDestinationStore
{
    /// <summary>Token use of chat and work turns, for one thread or for the whole project.</summary>
    public IReadOnlyList<AgentUsage> Usage(string project, string? huddle)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$p", project);
        cmd.Parameters.AddWithValue("$h", (object?)huddle ?? DBNull.Value);
        return AgentUsage.Sum(cmd, """
            SELECT agent,value FROM native_followup_dispatches WHERE project=$p AND ($h IS NULL OR huddle=$h)
            UNION ALL SELECT agent,value FROM native_delivery_receipts WHERE project=$p AND ($h IS NULL OR huddle=$h)
            """);
    }
}
