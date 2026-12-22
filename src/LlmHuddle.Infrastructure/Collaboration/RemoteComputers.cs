using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

/// <summary>Another computer that can run agents: an SSH address (DevPod workspaces have one) or a Kubernetes pod.</summary>
public sealed partial record Computer(string Name, string Kind, string Target)
{
    public const string Ssh = "ssh", Kubernetes = "kubernetes";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Namespace { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Container { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Context { get; init; }
    /// <summary>Whether agents there can reach Huddle's tools through the SSH connection. Found out by the connection check.</summary>
    public bool Tools { get; init; }

    /// <summary>Everything here ends up as an argument of ssh or kubectl, so nothing may look like an option.</summary>
    public Computer Validated()
    {
        if (Name is null || !NamePattern().IsMatch(Name)) throw new ArgumentException("Use a name of up to 32 lowercase letters, digits and hyphens that starts with a letter.");
        if (Kind == Ssh)
        {
            if (Target is null || !SshPattern().IsMatch(Target)) throw new ArgumentException("Use an SSH address such as devbox, me@server.example.com or me@server.example.com:2222.");
            return this with { Namespace = null, Container = null, Context = null };
        }
        if (Kind != Kubernetes) throw new ArgumentException("Choose SSH or Kubernetes.");
        if (Target is null || !PodPattern().IsMatch(Target)) throw new ArgumentException("Use a pod name, or deploy/NAME for a deployment.");
        string? Optional(string? value, string what) => string.IsNullOrWhiteSpace(value) ? null
            : ContextPattern().IsMatch(value = value.Trim()) ? value : throw new ArgumentException($"The {what} contains characters that are not allowed.");
        return this with { Namespace = Optional(Namespace, "namespace"), Container = Optional(Container, "container"), Context = Optional(Context, "context"), Tools = false };
    }

    public bool SamePlace(Computer other) => (this with { Tools = false }) == (other with { Tools = false });

    [GeneratedRegex(@"\A[a-z][a-z0-9-]{0,31}\z", RegexOptions.CultureInvariant)] private static partial Regex NamePattern();
    [GeneratedRegex(@"\A(?:[A-Za-z0-9_][A-Za-z0-9_.+-]{0,63}@)?[A-Za-z0-9_][A-Za-z0-9_.-]{0,252}(?::[0-9]{1,5})?\z", RegexOptions.CultureInvariant)] private static partial Regex SshPattern();
    [GeneratedRegex(@"\A(?:(?:pod|deploy|deployment|statefulset|sts)/)?[a-z0-9][a-z0-9.-]{0,252}\z", RegexOptions.CultureInvariant)] private static partial Regex PodPattern();
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_.:/@-]{0,252}\z", RegexOptions.CultureInvariant)] private static partial Regex ContextPattern();
}

/// <summary>Where one agent of one project runs when that is not this computer.</summary>
public sealed record RemotePlace(string AgentId, string ComputerName, Computer? Computer, string? Folder)
{
    /// <summary>Why the agent cannot start. It then waits; it is never started on this computer instead.</summary>
    public string? Problem => Computer is null ? $"The computer \"{ComputerName}\" was removed from Huddle."
        : Folder is null ? $"Add this agent to the project with its folder on \"{ComputerName}\"." : null;
    public string Label => ComputerName + ":" + Folder;
}

public sealed partial class NativeDestinationStore
{
    private const string RemoteSchema = """
        CREATE TABLE IF NOT EXISTS computers(name TEXT PRIMARY KEY,value TEXT NOT NULL,removed INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS remote_agents(agent TEXT PRIMARY KEY,computer TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS remote_folders(project TEXT NOT NULL,agent TEXT NOT NULL,folder TEXT NOT NULL,PRIMARY KEY(project,agent));
        """;

    public IReadOnlyList<Computer> Computers()
    {
        using var db = Open(); using var cmd = Query(db, "SELECT value FROM computers WHERE removed=0 ORDER BY name");
        using var reader = cmd.ExecuteReader(); var items = new List<Computer>();
        while (reader.Read()) items.Add(JsonSerializer.Deserialize<Computer>(reader.GetString(0))!);
        return items;
    }

    /// <summary>Adds a computer or records what a check found. A name never moves to another address while agents use it.</summary>
    public Computer SaveComputer(Computer computer)
    {
        computer = computer.Validated();
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        using (var known = Query(db, "SELECT value FROM computers WHERE name=$n AND EXISTS(SELECT 1 FROM remote_agents WHERE computer=$n)", ("$n", computer.Name)))
        {
            known.Transaction = tx;
            if (known.ExecuteScalar() is string json && !JsonSerializer.Deserialize<Computer>(json)!.SamePlace(computer))
                throw new InvalidOperationException("Agents already use this name for another address. Choose another name.");
        }
        using var save = Query(db, "INSERT INTO computers(name,value,removed) VALUES($n,$v,0) ON CONFLICT(name) DO UPDATE SET value=$v,removed=0", ("$n", computer.Name), ("$v", JsonSerializer.Serialize(computer)));
        save.Transaction = tx; save.ExecuteNonQuery(); tx.Commit();
        return computer;
    }

    /// <summary>Its agents stay in their threads and wait until the same computer is added again.</summary>
    public bool RemoveComputer(string name)
    {
        using var db = Open(); using var cmd = Query(db, "UPDATE computers SET removed=1 WHERE name=$n AND removed=0", ("$n", name));
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>Agents that run on another computer, with the name of that computer. An agent never changes its computer.</summary>
    public IReadOnlyDictionary<string, string> RemoteAgents()
    {
        using var db = Open(); using var cmd = Query(db, "SELECT agent,computer FROM remote_agents");
        using var reader = cmd.ExecuteReader(); var items = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read()) items[reader.GetString(0)] = reader.GetString(1);
        return items;
    }

    /// <summary>The projects in which this agent has a folder.</summary>
    public IReadOnlyList<string> RemoteProjects(string agent)
    {
        using var db = Open(); using var cmd = Query(db, "SELECT project FROM remote_folders WHERE agent=$a ORDER BY project", ("$a", agent));
        using var reader = cmd.ExecuteReader(); var items = new List<string>();
        while (reader.Read()) items.Add(reader.GetString(0));
        return items;
    }

    /// <summary>Fixes the computer of an agent and its folder in one project. Its sessions and approvals belong to that folder, so neither changes later.</summary>
    public void PlaceRemoteAgent(string project, string agent, string computer, string folder)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        using var cmd = Query(db, """
            INSERT OR IGNORE INTO remote_agents(agent,computer) VALUES($a,$c);
            INSERT OR IGNORE INTO remote_folders(project,agent,folder) VALUES($p,$a,$f);
            SELECT count(*) FROM remote_agents a JOIN remote_folders f ON f.agent=a.agent WHERE a.agent=$a AND a.computer=$c AND f.project=$p AND f.folder=$f;
            """, ("$a", agent), ("$c", computer), ("$p", project), ("$f", folder));
        cmd.Transaction = tx;
        if (Convert.ToInt64(cmd.ExecuteScalar()) != 1) throw new InvalidOperationException("This agent already works in another place.");
        tx.Commit();
    }

    /// <summary>Null for an agent that runs on this computer.</summary>
    public RemotePlace? PlaceOf(string project, string agent)
    {
        using var db = Open();
        using var cmd = Query(db, """
            SELECT a.computer,c.value,f.folder FROM remote_agents a LEFT JOIN computers c ON c.name=a.computer AND c.removed=0
            LEFT JOIN remote_folders f ON f.agent=a.agent AND f.project=$p WHERE a.agent=$a
            """, ("$p", project), ("$a", agent));
        using var reader = cmd.ExecuteReader();
        return !reader.Read() ? null : new(agent, reader.GetString(0), reader.IsDBNull(1) ? null : JsonSerializer.Deserialize<Computer>(reader.GetString(1)),
            reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private static SqliteCommand Query(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = db.CreateCommand(); cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
}
