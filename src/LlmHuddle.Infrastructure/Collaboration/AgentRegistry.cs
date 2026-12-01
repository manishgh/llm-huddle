using LlmHuddle.Core.Protocol;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

/// <summary>Agent hosts registered on this node. Registrations live in the <c>agents</c> table of
/// <c>.llm-huddle/huddle.db</c>, so registrations made by earlier versions remain valid.</summary>
public sealed class AgentRegistry
{
    public const string DefaultFileName = "huddle.db";
    private readonly string _connectionString;

    public AgentRegistry(string dbPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        var path = Path.GetFullPath(dbPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 5 }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS agents(agent_id TEXT PRIMARY KEY COLLATE NOCASE, payload_json TEXT NOT NULL, updated_at_utc TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    public Task<AgentRegistration> UpsertAgentAsync(AgentRegistration agent, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO agents(agent_id,payload_json,updated_at_utc) VALUES($id,$json,$ts)
            ON CONFLICT(agent_id) DO UPDATE SET payload_json=excluded.payload_json, updated_at_utc=excluded.updated_at_utc;
            """;
        command.Parameters.AddWithValue("$id", agent.AgentId);
        command.Parameters.AddWithValue("$json", HuddleJson.Serialize(agent));
        command.Parameters.AddWithValue("$ts", agent.LastHeartbeatUtc.ToString("O"));
        command.ExecuteNonQuery();
        return Task.FromResult(agent);
    }

    public Task<IReadOnlyList<AgentRegistration>> ListAgentsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT payload_json FROM agents ORDER BY agent_id;";
        using var reader = command.ExecuteReader();
        var agents = new List<AgentRegistration>();
        while (reader.Read()) agents.Add(HuddleJson.Deserialize<AgentRegistration>(reader.GetString(0)));
        return Task.FromResult<IReadOnlyList<AgentRegistration>>(agents);
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        try { db.Open(); return db; } catch { db.Dispose(); throw; }
    }
}
