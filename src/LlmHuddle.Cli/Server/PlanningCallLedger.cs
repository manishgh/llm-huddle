using Microsoft.Data.Sqlite;
using System.Text.Json;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure;

namespace LlmHuddle.Cli.Server;

internal sealed record PlanningAttempt(string AgentId, string Status, decimal ReservedUsd, decimal? EstimatedUsageUsd);
internal sealed record PlanningBudget(decimal LimitUsd, decimal ReservedUsd, int Calls, int MaxCalls, int OutputCap,
    IReadOnlyList<PlanningAttempt> Attempts)
{
    public IReadOnlyList<string> Notices { get; init; } = [];
}

internal sealed record PlanningTokenTelemetry(int UncachedInputTokens, int CachedReadTokens, int CacheWriteTokens, int OutputTokens);

/// <summary>Reserve before network I/O. Ambiguous attempts count against the limit across retries and restarts.</summary>
internal sealed class PlanningCallLedger
{
    private readonly string connectionString;
    internal PlanningCallLedger(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        connectionString = new SqliteConnectionStringBuilder { DataSource=file, DefaultTimeout=10, Pooling=false }.ToString();
        using var db = Open();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS planning_calls(
                  huddle TEXT NOT NULL, agent TEXT NOT NULL, turn TEXT NOT NULL, micros INTEGER NOT NULL,
                  status TEXT NOT NULL, usage_micros INTEGER,
                  uncached_tokens INTEGER NOT NULL DEFAULT 0,
                  cached_tokens INTEGER NOT NULL DEFAULT 0,
                  cache_write_tokens INTEGER NOT NULL DEFAULT 0,
                  output_tokens INTEGER NOT NULL DEFAULT 0,
                  PRIMARY KEY(huddle,agent,turn))
                """;
            cmd.ExecuteNonQuery();
        }
        EnsureColumns(db);
    }

    private static void EnsureColumns(SqliteConnection db)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = db.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(planning_calls);";
            using var reader = info.ExecuteReader();
            while (reader.Read()) existing.Add(reader.GetString(1));
        }
        foreach (var column in new[] { "uncached_tokens", "cached_tokens", "cache_write_tokens", "output_tokens" })
        {
            if (existing.Contains(column)) continue;
            using var alter = db.CreateCommand();
            alter.CommandText = $"ALTER TABLE planning_calls ADD COLUMN {column} INTEGER NOT NULL DEFAULT 0;";
            alter.ExecuteNonQuery();
        }
    }

    internal bool Reserve(string huddle,string agent,string turn,decimal amount,decimal limit, PlanningHuddle? expectedPlan = null)
    {
        if(amount<=0 || amount>limit) return false;
        using var db=Open();
        using var tx=db.BeginTransaction(deferred:false);
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        if (expectedPlan is not null)
        {
            cmd.CommandText = "SELECT payload_json FROM planning_huddles WHERE huddle_id=$h";
            cmd.Parameters.AddWithValue("$h", huddle);
            if (cmd.ExecuteScalar() is not string json) return false;
            var current = JsonSerializer.Deserialize<PlanningHuddle>(json, HuddleJson.Options);
            if (current is null || current.State is not (PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested)
                || current.PlanningExpiresAtUtc <= DateTimeOffset.UtcNow || current.Revision != expectedPlan.Revision
                || current.LastEventSequence != expectedPlan.LastEventSequence || current.PlanningBudgetUsd != limit
                || !current.ModelProfiles.TryGetValue(agent, out var binding) || binding != expectedPlan.ModelProfiles.GetValueOrDefault(agent))
                return false;
            cmd.Parameters.Clear();
        }
        cmd.CommandText="""
            INSERT OR IGNORE INTO planning_calls(huddle,agent,turn,micros,status)
            SELECT $h,$a,$t,$m,'Reserved' WHERE
            (SELECT count(*) FROM planning_calls WHERE huddle=$h)<$max AND
            (SELECT coalesce(sum(micros),0) FROM planning_calls WHERE huddle=$h)+$m <= $limit
            """;
        cmd.Parameters.AddWithValue("$h",huddle);cmd.Parameters.AddWithValue("$a",agent);cmd.Parameters.AddWithValue("$t",turn);
        cmd.Parameters.AddWithValue("$m",(long)decimal.Ceiling(amount*1_000_000));
        cmd.Parameters.AddWithValue("$limit",(long)decimal.Floor(limit*1_000_000));
        cmd.Parameters.AddWithValue("$max",PlanningParticipantCatalog.MaxCalls);
        var added=cmd.ExecuteNonQuery()==1;
        tx.Commit();
        return added;
    }

    internal void Finish(string huddle,string agent,string turn,string status,decimal? usage,
        int uncachedTokens = 0, int cachedTokens = 0, int cacheWriteTokens = 0, int outputTokens = 0)
    {
        using var db=Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            UPDATE planning_calls
            SET status=$s, usage_micros=$u,
                uncached_tokens=$uncached, cached_tokens=$cached,
                cache_write_tokens=$writes, output_tokens=$output
            WHERE huddle=$h AND agent=$a AND turn=$t
            """;
        cmd.Parameters.AddWithValue("$h",huddle);cmd.Parameters.AddWithValue("$a",agent);cmd.Parameters.AddWithValue("$t",turn);
        cmd.Parameters.AddWithValue("$s",status);
        cmd.Parameters.AddWithValue("$u",usage is {} dollars ? (object)(long)decimal.Ceiling(dollars*1_000_000) : DBNull.Value);
        cmd.Parameters.AddWithValue("$uncached", Math.Max(0, uncachedTokens));
        cmd.Parameters.AddWithValue("$cached", Math.Max(0, cachedTokens));
        cmd.Parameters.AddWithValue("$writes", Math.Max(0, cacheWriteTokens));
        cmd.Parameters.AddWithValue("$output", Math.Max(0, outputTokens));
        cmd.ExecuteNonQuery();
    }

    internal PlanningBudget Read(string huddle,decimal limit)
    {
        using var db=Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT agent,status,micros,usage_micros FROM planning_calls WHERE huddle=$h ORDER BY rowid";
        cmd.Parameters.AddWithValue("$h",huddle);
        using var r=cmd.ExecuteReader();
        var attempts=new List<PlanningAttempt>();
        while(r.Read()) attempts.Add(new(r.GetString(0),r.GetString(1),r.GetInt64(2)/1_000_000m,r.IsDBNull(3)?null:r.GetInt64(3)/1_000_000m));
        return new(limit,attempts.Sum(a=>a.ReservedUsd),attempts.Count,PlanningParticipantCatalog.MaxCalls,PlanningParticipantCatalog.OutputCap,attempts);
    }

    internal PlanningTokenTelemetry ReadTelemetry(string huddle)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT coalesce(sum(uncached_tokens), 0),
                   coalesce(sum(cached_tokens), 0),
                   coalesce(sum(cache_write_tokens), 0),
                   coalesce(sum(output_tokens), 0)
            FROM planning_calls
            WHERE huddle = $h
            """;
        cmd.Parameters.AddWithValue("$h", huddle);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new PlanningTokenTelemetry(
                (int)Math.Clamp(r.GetInt64(0), 0, int.MaxValue),
                (int)Math.Clamp(r.GetInt64(1), 0, int.MaxValue),
                (int)Math.Clamp(r.GetInt64(2), 0, int.MaxValue),
                (int)Math.Clamp(r.GetInt64(3), 0, int.MaxValue))
            : new PlanningTokenTelemetry(0, 0, 0, 0);
    }

    private SqliteConnection Open() { var db=new SqliteConnection(connectionString); db.Open(); return db; }
}
