using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Cli.Server;

internal static class CodexDesktopProjects
{
    // Desktop maintains its own project IDs and chat membership alongside the CLI state.
    internal static IReadOnlyDictionary<string,string> Chats(string workspace)
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        var path = Path.Combine(home, ".codex-global-state.sqlite");
        if (!File.Exists(path)) throw new InvalidOperationException("Open the project in Codex Desktop first.");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=path, Mode=SqliteOpenMode.ReadOnly, Pooling=false }.ToString());
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT p.key, root.value, a.key, mapping.value
                FROM settings projects, json_each(projects.value) p, json_each(p.value,'$.rootPaths') root,
                     settings assignments, json_each(assignments.value) a,
                     settings mappings, json_each(mappings.value) host, json_each(host.value) mapping
                WHERE projects.scope='global' AND projects.key='local-projects'
                  AND assignments.scope='global' AND assignments.key='thread-project-assignments'
                  AND mappings.scope='global' AND mappings.key='app-server-project-id-by-legacy-project-id-by-host'
                  AND host.key=$host AND mapping.key=p.key
                  AND json_extract(a.value,'$.projectKind')='local' AND json_extract(a.value,'$.projectId')=p.key
                """;
            cmd.Parameters.AddWithValue("$host","local:"+Path.GetFullPath(home));
            using var rows = cmd.ExecuteReader();
            var matches = new Dictionary<string,string>();
            while (rows.Read())
                if (NativeDestinationService.SameFolder(rows.GetString(1),workspace) && Guid.TryParse(rows.GetString(2),out var id))
                    matches[id.ToString()] = rows.GetString(3);
            return matches;
        }
        catch(SqliteException ex){throw new InvalidOperationException("Could not read the Codex Desktop project index.",ex);}
    }
}
