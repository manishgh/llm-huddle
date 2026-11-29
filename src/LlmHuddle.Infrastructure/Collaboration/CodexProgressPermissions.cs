using LlmHuddle.Core.Configuration;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed record CodexProgressPermission(string AgentId, string WorkspacePath, bool Enabled);

public sealed partial class NativeDestinationStore
{
    private readonly IReadOnlyList<CodexProgressGrant> _configuredProgress;

    private static string FolderKey(string folder)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
    }

    public bool AllowsCodexProgress(string project, string agent, string folder)
    {
        var key = FolderKey(folder);
        using var db = Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT enabled FROM codex_progress_permissions WHERE project=$p AND agent=$a AND folder_key=$k";
        query.Parameters.AddWithValue("$p", project);
        query.Parameters.AddWithValue("$a", agent);
        query.Parameters.AddWithValue("$k", key);
        if (query.ExecuteScalar() is long enabled) return enabled != 0;
        return _configuredProgress.Any(g => g.ProjectId == project && g.AgentId == agent &&
            Path.IsPathFullyQualified(g.WorkspacePath) && FolderKey(g.WorkspacePath) == key);
    }

    public IReadOnlyList<CodexProgressPermission> ListCodexProgress(string project)
    {
        var scopes = new Dictionary<(string Agent, string Folder), CodexProgressPermission>();
        void Include(string agent, string folder, bool enabled) =>
            scopes[(agent, FolderKey(folder))] = new(agent, folder, enabled);

        var destinations = ListProjectDestinations(project);
        foreach (var d in destinations.Where(d => d.Host == "codex")) Include(d.AgentId, d.WorkspacePath, false);
        if (!destinations.Any(d => d.AgentId == "codex") && GetProjectWorkingFolder(project) is {} folder)
            Include("codex", folder, false);
        foreach (var g in _configuredProgress.Where(g => g.ProjectId == project && Path.IsPathFullyQualified(g.WorkspacePath)))
            Include(g.AgentId, g.WorkspacePath, true);

        using var db = Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT agent,folder,enabled FROM codex_progress_permissions WHERE project=$p ORDER BY agent,folder";
        query.Parameters.AddWithValue("$p", project);
        using var reader = query.ExecuteReader();
        while (reader.Read()) Include(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2));
        return scopes.Values.ToList();
    }

    public CodexProgressPermission SetCodexProgress(string project, string agent, string folder, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(agent) || agent.Length > 128 || string.IsNullOrWhiteSpace(folder) ||
            folder.Length > 4096 || folder.Any(char.IsControl) || !Path.IsPathFullyQualified(folder) ||
            folder.StartsWith(@"\\") || folder.StartsWith("//"))
            throw new ArgumentException("Choose a Codex participant and an absolute local work folder.");
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (enabled && !Directory.Exists(folder)) throw new ArgumentException("The work folder must exist.");
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO codex_progress_permissions(project,agent,folder_key,folder,enabled) VALUES($p,$a,$k,$f,$e)
            ON CONFLICT(project,agent,folder_key) DO UPDATE SET enabled=excluded.enabled;
            """;
        cmd.Parameters.AddWithValue("$p", project);
        cmd.Parameters.AddWithValue("$a", agent);
        cmd.Parameters.AddWithValue("$k", FolderKey(folder));
        cmd.Parameters.AddWithValue("$f", folder);
        cmd.Parameters.AddWithValue("$e", enabled);
        cmd.ExecuteNonQuery();
        return new(agent, folder, enabled);
    }
}
