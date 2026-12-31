using System.Text.Json;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Cli.Server;

internal static class AntigravityDesktopIndex
{
    internal static string? ExistingProject(string workspace, string name, string? root = null)
    {
        root ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini");
        var configs = Path.Combine(root, "config", "projects");
        if (!Directory.Exists(configs)) return null;
        string? found = null;
        foreach (var file in Directory.EnumerateFiles(configs, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out var id)
                || !ContainsWorkspace(file, id, workspace, name)) continue;
            if (found != null) throw new InvalidOperationException("Several Antigravity projects have this name and folder.");
            found = id.ToString();
        }
        return found;
    }

    internal static (string Project, string Chat)? FindDefault(HostProjectBinding binding, string? root = null)
    {
        root ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini");
        // The command-line tool keeps its own list of chats. The app adds them to its list later.
        return FindDefault(binding, root, "antigravity") ?? FindDefault(binding, root, "antigravity-cli");
    }

    /// <summary>The Antigravity project of this folder, when there is exactly one.</summary>
    internal static string? ProjectOf(string workspace, string? root = null)
    {
        root ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini");
        var configs = Path.Combine(root, "config", "projects");
        if (!Directory.Exists(configs)) return null;
        var found = Directory.EnumerateFiles(configs, "*.json").Where(file => Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out var id)
            && ContainsWorkspace(file, id, workspace)).Select(file => Path.GetFileNameWithoutExtension(file)).Take(2).ToArray();
        return found is [var only] ? only : null;
    }

    private static (string Project, string Chat)? FindDefault(HostProjectBinding binding, string root, string app)
    {
        var index = Path.Combine(root, app, "conversation_summaries.db");
        var configs = Path.Combine(root, "config", "projects");
        if (!File.Exists(index) || !Directory.Exists(configs)) return null;
        (string Project, string Chat)? match = null;
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = index, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1 }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT DISTINCT s.conversation_id FROM conversation_summaries s
                JOIN conversations_fts f ON f.conversation_id=s.conversation_id
                WHERE s.project_id=$project AND instr(f.user_body,$marker)>0
                LIMIT 2
                """;
            cmd.Parameters.AddWithValue("$marker", "Huddle setup " + binding.BindingId + ".");
            var project = cmd.Parameters.Add("$project", SqliteType.Text);
            foreach (var file in Directory.EnumerateFiles(configs, "*.json"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out var id)
                    || (binding.NativeProjectId != null && id.ToString() != binding.NativeProjectId)
                    || !ContainsWorkspace(file, id, binding.WorkspacePath)) continue;
                project.Value = id.ToString();
                using var rows = cmd.ExecuteReader();
                while (rows.Read())
                {
                    if (match.HasValue || !Guid.TryParse(rows.GetString(0), out var chat)) return null;
                    match = (id.ToString(), chat.ToString());
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException) { return null; }
        return match;
    }

    private static bool ContainsWorkspace(string file, Guid id, string workspace, string? name = null)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(file));
            var config = json.RootElement;
            if (config.TryGetProperty("sidecar", out _) || config.GetProperty("id").GetString() != id.ToString())
                return false;
            if (name != null && config.GetProperty("name").GetString() != name) return false;
            foreach (var resource in config.GetProperty("projectResources").GetProperty("resources").EnumerateArray())
            {
                var folder = resource.TryGetProperty("gitFolder", out var gitFolder) ? gitFolder : resource;
                if (folder.ValueKind != JsonValueKind.Object || !folder.TryGetProperty("folderUri", out var value) || value.GetString() is not {} uri
                    || !uri.StartsWith("file://", StringComparison.Ordinal)) continue;
                var path = Uri.UnescapeDataString(uri[7..]);
                if (path.Length > 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':') path = path[1..];
                if (Path.IsPathFullyQualified(path) && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)),
                        Path.TrimEndingDirectorySeparator(workspace), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException
            or InvalidOperationException or ArgumentException or FormatException) { }
        return false;
    }
}
