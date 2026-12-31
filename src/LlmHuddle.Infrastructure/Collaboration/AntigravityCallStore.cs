using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed record AntigravityCall(string Id, string ProjectId, string Kind, string? NativeId, string Folder, string Title, string Prompt, string Status, string? Reply, string? Detail);

/// <summary>Messages for Antigravity. The server writes them, Huddle's helper inside Antigravity hands them over, and the agent answers with a Huddle tool.
/// A message is handed over at most once.</summary>
public sealed class AntigravityCallStore
{
    public const string Chat = "chat", Planning = "planning";
    private readonly string _connection;
    private readonly TimeProvider _clock;

    public AntigravityCallStore(string path, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 5 }.ToString();
        Run("""
            CREATE TABLE IF NOT EXISTS antigravity_calls(id TEXT PRIMARY KEY,project TEXT NOT NULL,kind TEXT NOT NULL,native_id TEXT,folder TEXT NOT NULL,
                title TEXT NOT NULL,prompt TEXT NOT NULL,task TEXT,status TEXT NOT NULL,reply TEXT,detail TEXT,created INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS antigravity_rules(id TEXT PRIMARY KEY,text TEXT NOT NULL,sent INTEGER);
            CREATE TABLE IF NOT EXISTS antigravity_helpers(project TEXT PRIMARY KEY,seen INTEGER NOT NULL);
            """);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private long Now => _clock.GetUtcNow().ToUnixTimeSeconds();

    /// <param name="prompt">What the chat shows. It gets the ID of the call.</param>
    /// <param name="rules">What the agent gets out of sight, or null when the message says it all.</param>
    /// <param name="task">Everything together, for an agent that has to ask for it.</param>
    public string Queue(string project, string kind, string? nativeId, string folder, string title, Func<string, string> prompt, Func<string, string>? rules = null, Func<string, string>? task = null)
    {
        var id = Guid.NewGuid().ToString("N");
        Run("DELETE FROM antigravity_calls WHERE created<$old; DELETE FROM antigravity_rules WHERE id NOT IN (SELECT id FROM antigravity_calls)", ("$old", Now - 7 * 86400));
        if (rules is not null) Run("INSERT INTO antigravity_rules VALUES($id,$t,NULL)", ("$id", id), ("$t", rules(id)));
        Run("INSERT INTO antigravity_calls VALUES($id,$p,$k,$n,$f,$t,$text,$task,'queued',NULL,NULL,$now)",
            ("$id", id), ("$p", project), ("$k", kind), ("$n", nativeId), ("$f", folder), ("$t", title), ("$text", prompt(id)), ("$task", task?.Invoke(id)), ("$now", Now));
        return id;
    }

    /// <summary>The rules for the message that a chat is about to answer. They are given once. Tells Huddle the ID of a new chat too.</summary>
    /// <param name="message">What the owner's side wrote last. Antigravity does not count messages that Huddle sends to an existing chat, so only a new chat is known by it.</param>
    public string? Rules(string chat, string message, IReadOnlyList<string> folders)
    {
        foreach (var call in Read("""
            SELECT id,project,kind,native_id,folder,title,prompt,status,reply,detail FROM antigravity_calls
            WHERE status IN ('sending','sent') AND id IN (SELECT id FROM antigravity_rules) ORDER BY created,rowid
            """, Call))
        {
            var its = call.NativeId is { } known ? known.Equals(chat, StringComparison.OrdinalIgnoreCase) : Plain(call.Prompt) == Plain(message) && folders.Any(f => SameFolder(f, call.Folder));
            if (!its || TakeRules(call.Id) is not { } rules) continue;
            Run("UPDATE antigravity_calls SET native_id=coalesce(native_id,$n) WHERE id=$id", ("$id", call.Id), ("$n", chat));
            return rules;
        }
        return null;
        static string Plain(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        static bool SameFolder(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A message whose chat has not asked for its rules for a while. They are then no longer given out of sight.</summary>
    public AntigravityCall? Unasked(string project, TimeSpan wait)
    {
        var call = Read("""
            SELECT id,project,kind,native_id,folder,title,prompt,status,reply,detail FROM antigravity_calls
            WHERE project=$p AND status='sent' AND native_id IS NOT NULL AND id IN (SELECT id FROM antigravity_rules WHERE sent<=$then) ORDER BY created,rowid LIMIT 1
            """, Call, ("$p", project), ("$then", Now - (long)wait.TotalSeconds)).FirstOrDefault();
        return call is not null && TakeRules(call.Id) is not null ? call : null;
    }

    private string? TakeRules(string id) => Read("DELETE FROM antigravity_rules WHERE id=$id RETURNING text", r => r.GetString(0), ("$id", id)).FirstOrDefault();

    public string? Task(string id) => Read("SELECT task FROM antigravity_calls WHERE id=$id AND task IS NOT NULL AND status IN ('sending','sent')", r => r.GetString(0), ("$id", id)).FirstOrDefault();

    public void Beat(string project) => Run("INSERT INTO antigravity_helpers VALUES($p,$now) ON CONFLICT(project) DO UPDATE SET seen=$now", ("$p", project), ("$now", Now));

    /// <summary>Whether the project's helper ran a moment ago.</summary>
    public bool HelperRuns(string project) => Read("SELECT seen FROM antigravity_helpers WHERE project=$p", r => r.GetInt64(0), ("$p", project)) is [var seen] && Now - seen <= 20;

    /// <summary>The next message of this project. It is no longer waiting, so nobody hands it over a second time.</summary>
    public AntigravityCall? Take(string project) => Read("""
        UPDATE antigravity_calls SET status='sending' WHERE id=(SELECT id FROM antigravity_calls WHERE project=$p AND status='queued' ORDER BY created,rowid LIMIT 1) AND status='queued'
        RETURNING id,project,kind,native_id,folder,title,prompt,status,reply,detail
        """, Call, ("$p", project)).FirstOrDefault();

    public AntigravityCall? Find(string id) =>
        Read("SELECT id,project,kind,native_id,folder,title,prompt,status,reply,detail FROM antigravity_calls WHERE id=$id", Call, ("$id", id)).FirstOrDefault();

    /// <summary>The chat may answer before its ID is known, so an answer that is there stays.</summary>
    public void Sent(string id, string? nativeId) =>
        Run("""
            UPDATE antigravity_calls SET native_id=coalesce($n,native_id),status=CASE status WHEN 'sending' THEN 'sent' ELSE status END WHERE id=$id;
            UPDATE antigravity_rules SET sent=$now WHERE id=$id;
            """, ("$id", id), ("$n", nativeId), ("$now", Now));

    public void Fail(string id, string detail) =>
        Run("UPDATE antigravity_calls SET status='failed',detail=$d WHERE id=$id AND status IN ('sending','sent')", ("$id", id), ("$d", detail));

    /// <summary>False: nobody waits for this answer any more.</summary>
    public bool Answer(string id, string text) =>
        Run("UPDATE antigravity_calls SET status='answered',reply=$t WHERE id=$id AND status IN ('sending','sent')", ("$id", id), ("$t", text)) == 1;

    /// <summary>Stops waiting. True: the message was never handed over.</summary>
    public bool Withdraw(string id)
    {
        if (Run("UPDATE antigravity_calls SET status='withdrawn' WHERE id=$id AND status='queued'", ("$id", id)) == 1) return true;
        Run("UPDATE antigravity_calls SET status='expired' WHERE id=$id AND status IN ('sending','sent')", ("$id", id));
        return false;
    }

    /// <summary>The chat that answered this project's last planning question.</summary>
    public string? PlanningChat(string project) => Read(
        "SELECT native_id FROM antigravity_calls WHERE project=$p AND kind='planning' AND status='answered' AND native_id IS NOT NULL ORDER BY created DESC,rowid DESC LIMIT 1",
        r => r.GetString(0), ("$p", project)).FirstOrDefault();

    private static AntigravityCall Call(SqliteDataReader r)
    {
        string? Text(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        return new(r.GetString(0), r.GetString(1), r.GetString(2), Text(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), Text(8), Text(9));
    }

    private int Run(string sql, params (string Name, object? Value)[] values)
    {
        using var db = new SqliteConnection(_connection);
        db.Open();
        using var cmd = Command(db, sql, values);
        return cmd.ExecuteNonQuery();
    }

    private List<T> Read<T>(string sql, Func<SqliteDataReader, T> row, params (string Name, object? Value)[] values)
    {
        using var db = new SqliteConnection(_connection);
        db.Open();
        using var cmd = Command(db, sql, values);
        using var reader = cmd.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(row(reader));
        return rows;
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, (string Name, object? Value)[] values)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }
}
