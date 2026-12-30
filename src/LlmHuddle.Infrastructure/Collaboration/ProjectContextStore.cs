using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed record ProjectBrief(int Version, string Text, string Author, DateTimeOffset At);
public sealed record BriefProposal(string Id, string AgentId, string Text, DateTimeOffset At);
/// <param name="Mode">"none": every agent does everything. "agents": they agree on the roles. "chosen": <paramref name="Roles"/> holds the owner's choice.</param>
public sealed record ProjectRoles(string Mode, IReadOnlyDictionary<string, string> Roles)
{
    public static readonly ProjectRoles None = new("none", new Dictionary<string, string>());
}

/// <summary>What all agents of a project know: its brief, who has which role, where each one works, and the projects it is linked to.</summary>
public sealed class ProjectContextStore
{
    public const int MaxWords = 600, MaxCharacters = 6000;
    public static readonly IReadOnlyList<string> RoleNames = ["manager", "reviewer", "builder"];
    private readonly string _connection;

    public ProjectContextStore(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 5 }.ToString();
        Run("""
            CREATE TABLE IF NOT EXISTS project_briefs(project TEXT NOT NULL,version INTEGER NOT NULL,text TEXT NOT NULL,author TEXT NOT NULL,at TEXT NOT NULL,PRIMARY KEY(project,version));
            CREATE TABLE IF NOT EXISTS project_brief_proposals(id TEXT PRIMARY KEY,project TEXT NOT NULL,agent TEXT NOT NULL,text TEXT NOT NULL,at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS project_links(a TEXT NOT NULL,b TEXT NOT NULL,PRIMARY KEY(a,b));
            CREATE TABLE IF NOT EXISTS project_roles(project TEXT PRIMARY KEY,value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS project_agent_folders(project TEXT NOT NULL,agent TEXT NOT NULL,folder TEXT NOT NULL,PRIMARY KEY(project,agent));
            CREATE TABLE IF NOT EXISTS project_thread_chats(project TEXT NOT NULL,thread TEXT NOT NULL,agent TEXT NOT NULL,session TEXT NOT NULL,PRIMARY KEY(project,thread,agent));
            CREATE TABLE IF NOT EXISTS project_context_seen(project TEXT NOT NULL,thread TEXT NOT NULL,agent TEXT NOT NULL,stamp TEXT NOT NULL,PRIMARY KEY(project,thread,agent));
            """);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public static int Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>All versions, the newest first.</summary>
    public IReadOnlyList<ProjectBrief> Briefs(string project, int limit = 20) =>
        Read("SELECT version,text,author,at FROM project_briefs WHERE project=$0 ORDER BY version DESC LIMIT $1", r => new ProjectBrief(r.GetInt32(0), r.GetString(1), r.GetString(2), When(r.GetString(3))), project, limit);
    public ProjectBrief? Brief(string project) => Briefs(project, 1).FirstOrDefault();

    /// <param name="expectedVersion">The version the change is based on, so that a change made elsewhere meanwhile is not lost.</param>
    public ProjectBrief SaveBrief(string project, string text, string author, int expectedVersion)
    {
        text = Checked(text);
        if (Run("INSERT INTO project_briefs SELECT $0,$1+1,$2,$3,$4 WHERE (SELECT COALESCE(MAX(version),0) FROM project_briefs WHERE project=$0)=$1", project, expectedVersion, text, author, Now()) == 0)
            throw new InvalidOperationException("The brief changed meanwhile. Load it again.");
        return Brief(project)!;
    }

    /// <summary>Adds one line. A line that is already there is not added twice.</summary>
    public ProjectBrief AddNote(string project, string note, string author)
    {
        note = "- " + string.Join(' ', note.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        while (true)
        {
            var current = Brief(project);
            if (current is not null && current.Text.Split('\n').Contains(note, StringComparer.OrdinalIgnoreCase)) return current;
            var text = Checked(string.IsNullOrEmpty(current?.Text) ? note : current.Text + "\n" + note);
            try { return SaveBrief(project, text, author, current?.Version ?? 0); }
            catch (InvalidOperationException) { /* Another agent added a line at the same moment. */ }
        }
    }

    public void Propose(string project, string agent, string note) =>
        Run("INSERT INTO project_brief_proposals SELECT $0,$1,$2,$3,$4 WHERE (SELECT COUNT(*) FROM project_brief_proposals WHERE project=$1)<20 AND NOT EXISTS(SELECT 1 FROM project_brief_proposals WHERE project=$1 AND text=$3)",
            Guid.NewGuid().ToString("N"), project, agent, note, Now());
    public IReadOnlyList<BriefProposal> Proposals(string project) =>
        Read("SELECT id,agent,text,at FROM project_brief_proposals WHERE project=$0 ORDER BY at", r => new BriefProposal(r.GetString(0), r.GetString(1), r.GetString(2), When(r.GetString(3))), project);
    public void Decide(string project, string id, bool keep)
    {
        var proposal = Proposals(project).FirstOrDefault(p => p.Id == id) ?? throw new KeyNotFoundException();
        if (keep) AddNote(project, proposal.Text, proposal.AgentId);
        Run("DELETE FROM project_brief_proposals WHERE id=$0", id);
    }

    public IReadOnlyList<string> Links(string project) => Read("SELECT CASE a WHEN $0 THEN b ELSE a END FROM project_links WHERE a=$0 OR b=$0 ORDER BY 1", r => r.GetString(0), project);
    public void Link(string project, string other)
    {
        if (project == other) throw new ArgumentException("Choose another project.");
        var (a, b) = Pair(project, other);
        Run("INSERT OR IGNORE INTO project_links VALUES($0,$1)", a, b);
    }
    public void Unlink(string project, string other) { var (a, b) = Pair(project, other); Run("DELETE FROM project_links WHERE a=$0 AND b=$1", a, b); }

    public ProjectRoles Roles(string project) =>
        Read("SELECT value FROM project_roles WHERE project=$0", r => JsonSerializer.Deserialize<ProjectRoles>(r.GetString(0))!, project).FirstOrDefault() ?? ProjectRoles.None;
    public void SetRoles(string project, ProjectRoles roles)
    {
        if (roles.Mode is not ("none" or "agents" or "chosen")) throw new ArgumentException("Choose none, agents or chosen.");
        var chosen = roles.Mode == "chosen" ? roles.Roles ?? new Dictionary<string, string>() : new Dictionary<string, string>();
        if (chosen.Values.Any(r => !RoleNames.Contains(r))) throw new ArgumentException("Choose manager, reviewer or builder.");
        if (chosen.Values.Count(r => r == "manager") > 1) throw new ArgumentException("Choose one project manager.");
        if (roles.Mode == "chosen" && chosen.Count == 0) throw new ArgumentException("Give at least one agent a role.");
        Run("INSERT INTO project_roles VALUES($0,$1) ON CONFLICT(project) DO UPDATE SET value=$1", project, JsonSerializer.Serialize(new ProjectRoles(roles.Mode, chosen)));
    }

    /// <summary>Agents with a folder of their own. The others use the project folder.</summary>
    public IReadOnlyDictionary<string, string> Folders(string project) =>
        Read("SELECT agent,folder FROM project_agent_folders WHERE project=$0 ORDER BY agent", r => (r.GetString(0), r.GetString(1)), project).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
    public void SetFolder(string project, string agent, string folder) => Run("INSERT INTO project_agent_folders VALUES($0,$1,$2) ON CONFLICT(project,agent) DO UPDATE SET folder=$2", project, agent, folder);

    /// <summary>The owner's earlier chat that an agent continues, from a copy, in this thread.</summary>
    public string? ThreadChat(string project, string thread, string agent) => Read("SELECT session FROM project_thread_chats WHERE project=$0 AND thread=$1 AND agent=$2", r => r.GetString(0), project, thread, agent).FirstOrDefault();
    public void SetThreadChat(string project, string thread, string agent, string session) => Run("INSERT INTO project_thread_chats VALUES($0,$1,$2,$3) ON CONFLICT(project,thread,agent) DO UPDATE SET session=$3", project, thread, agent, session);

    /// <summary>What an agent's session already knows. It is told again only when something changed.</summary>
    public string? Seen(string project, string thread, string agent) => Read("SELECT stamp FROM project_context_seen WHERE project=$0 AND thread=$1 AND agent=$2", r => r.GetString(0), project, thread, agent).FirstOrDefault();
    public void SetSeen(string project, string thread, string agent, string stamp) =>
        Run("INSERT INTO project_context_seen VALUES($0,$1,$2,$3) ON CONFLICT(project,thread,agent) DO UPDATE SET stamp=$3", project, thread, agent, stamp);

    /// <summary>For "Delete forever".</summary>
    public void Delete(string project) => Run("""
        DELETE FROM project_briefs WHERE project=$0;DELETE FROM project_brief_proposals WHERE project=$0;DELETE FROM project_links WHERE a=$0 OR b=$0;
        DELETE FROM project_roles WHERE project=$0;DELETE FROM project_agent_folders WHERE project=$0;DELETE FROM project_context_seen WHERE project=$0;DELETE FROM project_thread_chats WHERE project=$0;
        """, project);

    private static string Checked(string text)
    {
        text = (text ?? "").Replace("\r\n", "\n").Trim();
        return Words(text) <= MaxWords && text.Length <= MaxCharacters ? text : throw new ArgumentException($"Keep the brief within {MaxWords} words and {MaxCharacters} characters.");
    }
    private static (string, string) Pair(string a, string b) => string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private static DateTimeOffset When(string text) => DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
    private SqliteCommand Command(SqliteConnection db, string sql, object[] values)
    {
        db.Open();
        var command = db.CreateCommand();
        command.CommandText = sql;
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + i, values[i]);
        return command;
    }
    private int Run(string sql, params object[] values)
    {
        using var db = new SqliteConnection(_connection);
        using var command = Command(db, sql, values);
        return command.ExecuteNonQuery();
    }
    private List<T> Read<T>(string sql, Func<SqliteDataReader, T> row, params object[] values)
    {
        using var db = new SqliteConnection(_connection);
        using var command = Command(db, sql, values);
        using var reader = command.ExecuteReader();
        var result = new List<T>();
        while (reader.Read()) result.Add(row(reader));
        return result;
    }
}
