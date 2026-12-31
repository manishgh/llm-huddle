using System.Text.Json;

namespace LlmHuddle.Cli.Server;

/// <summary>One visible step of an agent's turn. A later entry with the same ID replaces it.</summary>
/// <param name="Kind">turn, say, think, run, edit, search, tool, plan or error.</param>
internal sealed record AgentActivity(string AgentId, string Id, string Kind, string Text, string? Detail = null, bool Running = false)
{
    public DateTimeOffset AtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAtUtc { get; init; }
}

/// <summary>What agents are doing right now, for the owner's Live tab. Kept in memory only and limited per thread: it can hold
/// command output and reasoning, which never belong in the shared conversation or in a file.</summary>
internal sealed class AgentActivityLog
{
    private const int PerThread = 400, Threads = 64;
    private sealed class ThreadLog { public readonly List<(long Version, AgentActivity Entry)> Entries = []; public long Used; }
    private readonly Dictionary<(string Project, string Huddle), ThreadLog> _threads = [];
    private long _version;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void Set(string project, string huddle, AgentActivity entry)
    {
        TaskCompletionSource changed;
        lock (_threads)
        {
            if (!_threads.TryGetValue((project, huddle), out var thread))
            {
                if (_threads.Count >= Threads) _threads.Remove(_threads.MinBy(t => t.Value.Used).Key);
                _threads.Add((project, huddle), thread = new());
            }
            thread.Used = ++_version;
            var index = thread.Entries.FindIndex(e => e.Entry.Id == entry.Id && e.Entry.AgentId == entry.AgentId);
            if (index >= 0) thread.Entries[index] = (_version, entry with { AtUtc = thread.Entries[index].Entry.AtUtc });
            else
            {
                thread.Entries.Add((_version, entry));
                if (thread.Entries.Count > PerThread) thread.Entries.RemoveAt(0);
            }
            changed = _changed; _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    /// <summary>Entries that are new or changed since <paramref name="after"/>, and a task that ends with the next change anywhere.</summary>
    internal (IReadOnlyList<AgentActivity> Entries, long Version, Task Changed) Read(string project, string huddle, long after)
    {
        lock (_threads)
            return (_threads.TryGetValue((project, huddle), out var thread) ? thread.Entries.Where(e => e.Version > after).Select(e => e.Entry).ToArray() : [],
                _version, _changed.Task);
    }
}

/// <summary>Follows one turn of a command-line tool and reports its steps. It reads the same structured output as the reply capture.</summary>
internal sealed class AgentTurnActivity
{
    private const int TextLimit = 4000, CommandLimit = 400;
    private readonly AgentActivityLog? _log;
    private readonly string _project, _huddle, _agent, _host, _turn = Guid.NewGuid().ToString("N")[..12];
    private readonly Dictionary<string, AgentActivity> _open = new(StringComparer.Ordinal);
    private readonly System.Text.StringBuilder _said = new();
    private readonly AgentActivity _start;
    private int _steps;
    private string? _error;

    internal AgentTurnActivity(AgentActivityLog? log, string project, string huddle, string agent, string host, string text = "Working")
    {
        (_log, _project, _huddle, _agent, _host) = (log, project, huddle, agent, host);
        _start = new(agent, _turn, "turn", text, Running: true);
        _log?.Set(project, huddle, _start);
    }

    internal void End(bool success, string text)
    {
        foreach (var entry in _open.Values.ToArray()) Set(entry with { Running = false, EndedAtUtc = DateTimeOffset.UtcNow });
        _log?.Set(_project, _huddle, _start with { Running = false, Text = text, Kind = success ? "turn" : "error", EndedAtUtc = DateTimeOffset.UtcNow });
    }

    internal void Observe(string line)
    {
        if (_log is null) return;
        try
        {
            using var json = JsonDocument.Parse(line);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return;
            if (_host == "codex") Codex(json.RootElement);
            else if (_host == "agy") Antigravity(json.RootElement);
            else if (_host == "gemini") Gemini(json.RootElement);
            else Claude(json.RootElement);
        }
        catch (JsonException) { /* Diagnostic text is not a step. */ }
    }

    private void Set(AgentActivity entry)
    {
        if (entry.Running) _open[entry.Id] = entry; else _open.Remove(entry.Id);
        _log!.Set(_project, _huddle, entry);
    }
    private string Step(string? id = null) => _turn + ":" + (id ?? "n" + ++_steps);
    private void Say(string kind, string? text, string? id = null)
    { if (!string.IsNullOrWhiteSpace(text)) Set(new(_agent, id ?? Step(), kind, End(text.Trim(), TextLimit))); }

    private void Codex(JsonElement root)
    {
        var type = String(root, "type");
        if (type is "error" or "turn.failed")
        {
            // Codex reports the same problem as an error and as the reason why the turn failed.
            var text = String(root, "message") ?? (root.TryGetProperty("error", out var error) ? String(error, "message") : null) ?? "The turn failed.";
            if (text != _error) Say("error", _error = text);
            return;
        }
        if (type is not ("item.started" or "item.updated" or "item.completed") || !root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object) return;
        var id = Step(String(item, "id"));
        var running = type != "item.completed";
        AgentActivity Entry(string kind, string text, string? detail = null) => new(_agent, id, kind, text, detail, running);
        switch (String(item, "type"))
        {
            case "agent_message": Say("say", String(item, "text"), id); break;
            case "reasoning": Say("think", String(item, "text"), id); break;
            case "error": Say("error", String(item, "message"), id); break;
            case "command_execution":
                var exit = item.TryGetProperty("exit_code", out var code) && code.ValueKind == JsonValueKind.Number ? code.GetInt32() : 0;
                Set(Entry("run", Start(String(item, "command"), CommandLimit), Output(String(item, "aggregated_output"), exit))); break;
            case "file_change":
                Set(Entry("edit", item.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array
                    ? string.Join(", ", changes.EnumerateArray().Take(12).Select(c => String(c, "path")).Where(p => p is not null)) : "files")); break;
            case "web_search": Set(Entry("search", Start(String(item, "query"), CommandLimit))); break;
            case "mcp_tool_call": Set(Entry("tool", $"{String(item, "server")} · {String(item, "tool")}")); break;
            case "todo_list" when item.TryGetProperty("items", out var todo) && todo.ValueKind == JsonValueKind.Array:
                Set(Entry("plan", string.Join('\n', todo.EnumerateArray().Take(30).Select(t =>
                    (t.TryGetProperty("completed", out var done) && done.ValueKind == JsonValueKind.True ? "✓ " : "○ ") + String(t, "text"))))); break;
        }
    }

    private void Claude(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return;
        foreach (var block in content.EnumerateArray().Where(b => b.ValueKind == JsonValueKind.Object))
            switch (String(block, "type"))
            {
                case "text" when String(root, "type") == "assistant": Say("say", String(block, "text")); break;
                case "thinking": Say("think", String(block, "thinking")); break;
                case "tool_use" when String(block, "id") is { } id: Tool(id, String(block, "name"), block.TryGetProperty("input", out var input) ? input : default); break;
                case "tool_result" when String(block, "tool_use_id") is { } id:
                    Result(id, Text(block.TryGetProperty("content", out var result) ? result : default), block.TryGetProperty("is_error", out var failed) && failed.ValueKind == JsonValueKind.True); break;
            }
    }

    private void Gemini(JsonElement root)
    {
        switch (String(root, "type"))
        {
            case "message" when String(root, "role") == "assistant":
                var piece = String(root, "content") ?? String(root, "text");
                var partial = root.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.True;
                if (!partial || _said.Length == 0) { _said.Clear(); _steps++; }
                if (_said.Length < 262144) _said.Append(piece);
                Say("say", _said.ToString(), Step("say" + _steps));
                if (!partial) _said.Clear();
                break;
            case "tool_use" when String(root, "tool_id") is { } id:
                _said.Clear(); Tool(id, String(root, "tool_name"), root.TryGetProperty("parameters", out var parameters) ? parameters : default); break;
            case "tool_result" when String(root, "tool_id") is { } id:
                _said.Clear(); Result(id, String(root, "output"), String(root, "status") == "error"); break;
            case "error": Say("error", String(root, "message")); break;
        }
    }

    private void Antigravity(JsonElement root)
    {
        if (String(root, "event") == "result" && root.TryGetProperty("result", out var result)) { Say("error", String(result, "error")); return; }
        if (String(root, "event") != "step_update" || !root.TryGetProperty("step_update", out var step) || step.ValueKind != JsonValueKind.Object ||
            !step.TryGetProperty("step_index", out var index)) return;
        var id = index.GetRawText();
        var done = String(step, "state") == "DONE";
        if (String(step, "step_type") == "agent_response")
        {
            // The text comes in pieces.
            if (_said.Length < 262144) _said.Append(String(step, "text_delta"));
            Say("say", _said.ToString(), Step("say" + id));
            if (done) _said.Clear();
        }
        else if (String(step, "step_type") == "tool")
        {
            var info = step.TryGetProperty("tool_info", out var found) ? found : default;
            var known = info.ValueKind == JsonValueKind.Object;
            if (!_open.ContainsKey(Step(id))) Tool(id, String(step, "tool_name"), known && info.TryGetProperty("parameters", out var input) ? input : default);
            if (done) { var failed = known && info.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object; Result(id, failed ? String(info.GetProperty("error"), "message") : String(info, "output"), failed); }
        }
    }

    private void Tool(string id, string? name, JsonElement input)
    {
        string? Input(params string[] keys) => input.ValueKind == JsonValueKind.Object ? keys.Select(k => String(input, k)).FirstOrDefault(v => v is not null) : null;
        var (kind, text) = name switch
        {
            "Bash" or "PowerShell" or "run_shell_command" or "run_command" => ("run", Input("command", "CommandLine")),
            "Edit" or "Write" or "MultiEdit" or "NotebookEdit" or "write_file" or "replace" => ("edit", Input("file_path", "notebook_path", "path")),
            "WebSearch" or "WebFetch" or "google_web_search" or "web_fetch" => ("search", Input("query", "url", "prompt")),
            _ => ("tool", string.Join(" · ", new[] { name, Input("file_path", "path", "absolute_path", "dir_path", "pattern", "description") }.Where(p => p is not null)))
        };
        Set(new(_agent, Step(id), kind, Start(text ?? name, CommandLimit), Running: true));
    }

    private void Result(string id, string? output, bool failed)
    {
        if (!_open.TryGetValue(Step(id), out var entry)) return;
        // The content of a file that was only read says little and fills the pane.
        var shown = failed || entry.Kind == "run" ? output : null;
        Set(entry with { Running = false, Detail = string.IsNullOrWhiteSpace(shown) ? failed ? "Failed." : null : (failed ? "Failed. " : "") + End(shown.TrimEnd(), TextLimit), EndedAtUtc = DateTimeOffset.UtcNow });
    }

    private static string? Output(string? output, int exit)
    {
        var tail = string.IsNullOrWhiteSpace(output) ? null : End(output.TrimEnd(), TextLimit);
        return exit == 0 ? tail : $"{(tail is null ? "" : tail + "\n")}Exit code {exit}";
    }
    private static string? Text(JsonElement content) => content.ValueKind switch
    {
        JsonValueKind.String => content.GetString(),
        JsonValueKind.Array => string.Join('\n', content.EnumerateArray().Where(b => b.ValueKind == JsonValueKind.Object).Select(b => String(b, "text")).Where(t => t is not null)),
        _ => null
    };
    private static string Start(string? value, int limit) => value is null ? "" : value.Length <= limit ? value : value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)] + " …";
    private static string End(string value, int limit) => value.Length <= limit ? value : "… " + value[(char.IsLowSurrogate(value[^limit]) ? ^(limit - 1) : ^limit)..];
    private static string? String(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
