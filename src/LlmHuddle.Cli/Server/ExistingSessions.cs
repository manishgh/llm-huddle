using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Cli.Server;

/// <summary>A chat the owner already has with an LLM on this computer.</summary>
/// <param name="Status">working, open or idle.</param>
/// <param name="Problem">Why Huddle cannot copy this chat into a project; null when it can.</param>
internal sealed record ExistingSession(string Host, string SessionId, string Title, string Folder, DateTimeOffset LastActiveUtc, string Status = "idle",
    string? Problem = null);

/// <summary>Reads the session lists that Codex, Claude Code, Gemini CLI and Antigravity keep on this computer. It never writes to them.
/// Titles come from the tool's own title, or from the first message when there is none. No other message text is returned.</summary>
internal sealed class ExistingSessionCatalog(string codexHome, string claudeHome, string geminiHome, Func<string, bool> installed)
{
    private const int PerHost = 200, EndBytes = 131072;
    private static readonly TimeSpan WorkingWindow = TimeSpan.FromMinutes(30);

    internal IReadOnlyList<ExistingSession> List() =>
        new Func<IEnumerable<ExistingSession>>[] { Codex, Claude, Gemini, Antigravity }.SelectMany(Read)
            .Where(s => !s.Folder.StartsWith(Path.Combine(Path.GetTempPath(), "llm-huddle-"), StringComparison.OrdinalIgnoreCase)) // Huddle's own planning turns.
            .GroupBy(s => (s.Host, s.SessionId)).Select(g => g.MaxBy(s => s.LastActiveUtc)!)
            .Select(s => s with { Problem = s.Problem ?? Blocker(s) })
            .OrderByDescending(s => s.LastActiveUtc).ToArray();

    internal ExistingSession? Find(string host, string sessionId) =>
        List().FirstOrDefault(s => s.Host == host && s.SessionId.Equals(sessionId, StringComparison.OrdinalIgnoreCase));

    private string? Blocker(ExistingSession s) =>
        !installed(s.Host) ? $"Install the {Label(s.Host)} command-line tool and sign in to it first." :
        !Directory.Exists(s.Folder) ? "Its folder no longer exists." : null;

    internal static string Label(string host) => host switch { "codex" => "Codex", "claude" => "Claude Code", "gemini" => "Gemini", _ => "Antigravity" };

    // One unreadable store must not hide the others.
    private static ExistingSession[] Read(Func<IEnumerable<ExistingSession>> source)
    {
        try { return source().ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException or JsonException or InvalidOperationException or ArgumentException or FormatException)
        { return []; }
    }

    private const string HuddleClient = "llm_huddle"; // The name CodexConnection gives when it creates a chat.

    private IEnumerable<ExistingSession> Codex()
    {
        var database = Directory.Exists(codexHome)
            ? Directory.EnumerateFiles(codexHome, "state_*.sqlite").MaxBy(f => int.TryParse(Path.GetFileNameWithoutExtension(f).AsSpan(6), out var n) ? n : 0) : null;
        return database is not null && Read(() => CodexDatabase(database)) is { Length: > 0 } rows ? rows : CodexFiles();
    }

    private static IEnumerable<ExistingSession> CodexDatabase(string path)
    {
        using var db = OpenReadOnly(path);
        using var cmd = db.CreateCommand();
        // Leaves out archived threads, sub-agents, scripted "codex exec" runs and the chats of Huddle's own threads.
        cmd.CommandText = "SELECT * FROM threads WHERE archived=0 AND source NOT LIKE '{%' AND source<>'exec' ORDER BY updated_at DESC LIMIT " + PerHost;
        using var row = cmd.ExecuteReader();
        var columns = Enumerable.Range(0, row.FieldCount).ToDictionary(row.GetName, i => i, StringComparer.Ordinal);
        string? Value(string name) => columns.TryGetValue(name, out var i) && !row.IsDBNull(i) ? row.GetValue(i).ToString() : null;
        while (row.Read())
        {
            if (!Guid.TryParse(Value("id"), out var id) || Folder(Value("cwd")) is not { } folder || Value("thread_source") is not (null or "" or "user") || Value("originator") == HuddleClient) continue;
            var seconds = long.TryParse(Value("updated_at"), out var at) ? at : 0;
            var active = seconds > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(seconds) : DateTimeOffset.FromUnixTimeSeconds(seconds);
            yield return new("codex", id.ToString("D"), Title(Value("name"), Value("title"), Value("first_user_message")), folder, active, CodexStatus(Value("rollout_path"), active));
        }
    }

    private IEnumerable<ExistingSession> CodexFiles()
    {
        foreach (var file in Recent(Path.Combine(codexHome, "sessions"), "*.jsonl", SearchOption.AllDirectories))
        {
            foreach (var line in Ends(file.FullName).Head)
            {
                if (Parse(line) is not { } entry) continue;
                using (entry)
                {
                    if (Text(entry.RootElement, "type") != "session_meta" || !entry.RootElement.TryGetProperty("payload", out var meta)) continue;
                    if (Guid.TryParse(Text(meta, "id"), out var id) && Folder(Text(meta, "cwd")) is { } folder &&
                        !(meta.TryGetProperty("source", out var source) && (source.ValueKind == JsonValueKind.Object || source.ToString() == "exec")) &&
                        Text(meta, "originator") != HuddleClient)
                        yield return new("codex", id.ToString("D"), Title(Text(meta, "thread_name")), folder, file.LastWriteTimeUtc, CodexStatus(file.FullName, file.LastWriteTimeUtc));
                    break;
                }
            }
        }
    }

    private static string CodexStatus(string? rollout, DateTimeOffset active)
    {
        if (rollout is null || DateTimeOffset.UtcNow - active > WorkingWindow || !File.Exists(rollout)) return "idle";
        var working = false;
        foreach (var line in Ends(rollout).Tail)
            if (line.Contains("\"task_started\"", StringComparison.Ordinal)) working = true;
            else if (line.Contains("\"task_complete\"", StringComparison.Ordinal) || line.Contains("\"turn_aborted\"", StringComparison.Ordinal)) working = false;
        return working ? "working" : "idle";
    }

    private IEnumerable<ExistingSession> Claude()
    {
        var running = ClaudeProcesses();
        foreach (var file in Recent(Path.Combine(claudeHome, "projects"), "*.jsonl", SearchOption.AllDirectories))
        {
            // Sub-agent transcripts live in folders below the session and are not named after a session.
            if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file.Name), out var id)) continue;
            string? folder = null, title = null, generated = null, first = null;
            var scripted = false;
            var (head, tail) = Ends(file.FullName);
            foreach (var line in head.Concat(tail))
            {
                if (Parse(line) is not { } entry) continue;
                using (entry)
                {
                    var data = entry.RootElement;
                    folder = Folder(Text(data, "cwd")) ?? folder;
                    scripted |= Text(data, "entrypoint")?.StartsWith("sdk", StringComparison.Ordinal) == true;
                    switch (Text(data, "type"))
                    {
                        case "custom-title": title = Text(data, "customTitle") ?? title; break;
                        case "ai-title": generated = Text(data, "aiTitle") ?? generated; break;
                        case "summary": generated ??= Text(data, "summary"); break;
                        case "user" when first is null && !data.TryGetProperty("isMeta", out _) && data.TryGetProperty("message", out var message):
                            first = Text(message, "content"); break;
                    }
                }
            }
            if (folder is null || scripted) continue;
            yield return new("claude", id.ToString("D"), Title(title, generated, first), folder, file.LastWriteTimeUtc, running.GetValueOrDefault(id, "idle"));
        }
    }

    // Claude Code keeps one small record per running process.
    private Dictionary<Guid, string> ClaudeProcesses()
    {
        var result = new Dictionary<Guid, string>();
        var folder = Path.Combine(claudeHome, "sessions");
        foreach (var file in Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.json").Take(200) : [])
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllBytes(file));
                if (!Guid.TryParse(Text(json.RootElement, "sessionId"), out var id) || !json.RootElement.TryGetProperty("pid", out var pid) || !pid.TryGetInt32(out var process)) continue;
                using var alive = Process.GetProcessById(process);
                result[id] = Text(json.RootElement, "status") == "busy" ? "working" : "open";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException) { }
        return result;
    }

    private IEnumerable<ExistingSession> Gemini()
    {
        foreach (var (file, folder) in GeminiFiles())
        {
            var (head, tail) = Ends(file.FullName);
            var text = string.Join('\n', head);
            if (GeminiId(text) is not { } id || text.Contains("\"kind\":\"subagent\"", StringComparison.Ordinal) || text.Contains("\"kind\": \"subagent\"", StringComparison.Ordinal)) continue;
            var summary = head.Concat(tail).Select(Parse).Where(e => e is not null).Select(e => { using (e) return Text(e!.RootElement, "summary"); }).LastOrDefault(s => s is not null);
            yield return new("gemini", id, Title(summary), folder, file.LastWriteTimeUtc);
        }
    }

    /// <summary>Gemini CLI copies a session from its file, not from its ID.</summary>
    internal string? GeminiFile(string sessionId) => GeminiFiles().Select(f => f.File.FullName)
        .FirstOrDefault(path => GeminiId(string.Join('\n', Ends(path).Head))?.Equals(sessionId, StringComparison.OrdinalIgnoreCase) == true);

    private IEnumerable<(FileInfo File, string Folder)> GeminiFiles()
    {
        var projects = Path.Combine(geminiHome, "tmp");
        foreach (var project in Directory.Exists(projects) ? Directory.EnumerateDirectories(projects) : [])
        {
            var marker = Path.Combine(project, ".project_root");
            if (!File.Exists(marker) || Folder(File.ReadAllText(marker).Trim()) is not { } folder) continue;
            foreach (var file in Recent(Path.Combine(project, "chats"), "session-*.json*", SearchOption.TopDirectoryOnly)) yield return (file, folder);
        }
    }

    private static string? GeminiId(string head)
    {
        var match = System.Text.RegularExpressions.Regex.Match(head, "\"sessionId\"\\s*:\\s*\"([0-9a-fA-F-]{36})\"");
        return match.Success && Guid.TryParse(match.Groups[1].Value, out var id) ? id.ToString("D") : null;
    }

    private IEnumerable<ExistingSession> Antigravity() => new[] { "antigravity", "antigravity-cli" }
        .Select(app => Path.Combine(geminiHome, app, "conversation_summaries.db")).Where(File.Exists).SelectMany(path => Read(() => AntigravityDatabase(path)));

    private static IEnumerable<ExistingSession> AntigravityDatabase(string path)
    {
        using var db = OpenReadOnly(path);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT conversation_id,title,preview,last_modified_time,workspace_uris,status,not_fully_idle FROM conversation_summaries " +
            "WHERE nesting_depth=0 AND parent_conversation_id='' AND killed=0 ORDER BY last_modified_time DESC LIMIT " + PerHost;
        using var row = cmd.ExecuteReader();
        while (row.Read())
        {
            if (!Guid.TryParse(row.GetString(0), out var id) || !DateTimeOffset.TryParse(row.GetValue(3).ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var active)) continue;
            using var uris = JsonDocument.Parse(row.GetString(4) is { Length: > 0 } json ? json : "[]");
            var folder = uris.RootElement.ValueKind == JsonValueKind.Array && uris.RootElement.GetArrayLength() > 0 ? FileUri(uris.RootElement[0].GetString()) : null;
            if (folder is null) continue;
            var working = row.GetValue(6).ToString() is "1" or "true" || row.GetString(5).EndsWith("_RUNNING", StringComparison.Ordinal);
            yield return new("antigravity", id.ToString("D"), Title(row.GetString(1), row.GetString(2)), folder, active, working ? "working" : "idle",
                "Antigravity has no command that copies a chat. Ask for a summary there and paste it into the project.");
        }
    }

    private static string? FileUri(string? uri)
    {
        if (uri?.StartsWith("file://", StringComparison.Ordinal) != true) return null;
        var path = Uri.UnescapeDataString(uri[7..]);
        if (path.Length > 2 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':') path = char.ToUpperInvariant(path[1]) + path[2..];
        return Folder(path);
    }

    private static SqliteConnection OpenReadOnly(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1 }.ToString());
        db.Open();
        return db;
    }

    private static IEnumerable<FileInfo> Recent(string folder, string pattern, SearchOption depth) => !Directory.Exists(folder) ? [] :
        new DirectoryInfo(folder).EnumerateFiles(pattern, new EnumerationOptions { RecurseSubdirectories = depth == SearchOption.AllDirectories, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Take(20000).OrderByDescending(f => f.LastWriteTimeUtc).Take(PerHost);

    /// <summary>First and last lines of a transcript. The tool can still be writing to it, and it can be very large.</summary>
    private static (string[] Head, string[] Tail) Ends(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            string[] Lines(long offset)
            {
                stream.Position = offset;
                var buffer = new byte[(int)Math.Min(EndBytes, stream.Length - offset)];
                return Encoding.UTF8.GetString(buffer, 0, stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)).Split('\n');
            }
            var head = Lines(0);
            return stream.Length <= EndBytes ? (head, head) : (head, Lines(Math.Max(EndBytes, stream.Length - EndBytes)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ([], []); }
    }

    private static JsonDocument? Parse(string line)
    {
        if (!line.StartsWith('{')) return null;
        try { return JsonDocument.Parse(line); }
        catch (JsonException) { return null; } // Cut off by the size limit.
    }

    private static string? Text(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Folder(string? path)
    {
        if (path?.StartsWith(@"\\?\", StringComparison.Ordinal) == true) path = path[4..];
        return string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static string Title(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            var text = string.Join(' ', (candidate ?? "").Split((char[]?)null, 60, StringSplitOptions.RemoveEmptyEntries));
            text = new string(text.Where(c => !char.IsControl(c)).ToArray());
            if (text.Length > 0) return text.Length <= 120 ? text : text[..(char.IsHighSurrogate(text[118]) ? 118 : 119)] + "…";
        }
        return "Untitled chat";
    }
}
