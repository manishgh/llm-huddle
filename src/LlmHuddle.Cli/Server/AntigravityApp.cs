using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

/// <summary>Huddle's entries in the settings of the Antigravity app: one MCP server, through which its agents answer, and one helper ("sidecar") for each
/// Huddle project. Antigravity gives each sidecar a project of its own, and only a sidecar may create chats there.
/// Both appear by themselves with the first project that uses Antigravity. Other entries are never changed.</summary>
/// <param name="home">Antigravity's own folder, normally <c>~/.gemini</c>.</param>
/// <param name="node">The address of this node, such as http://127.0.0.1:5180.</param>
internal sealed class AntigravityApp(string home, string root, Func<string> node, Func<bool>? installed = null, string? programFolder = null)
{
    internal const string Server = "huddle", Identity = "antigravity", TaskTool = "huddle_task", AnswerTool = "huddle_answer";
    /// <summary>Raise this when the helper changes. Antigravity keeps the copy open, so it cannot be replaced in place.</summary>
    private const string HelperVersion = "3";
    internal const string Missing = "Antigravity is not installed on this computer, or was never opened.";

    private static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Lock _gate = new();
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    private string Config => Path.Combine(home, "config");
    private string McpFile => Path.Combine(Config, "mcp_config.json");
    private string HooksFile => Path.Combine(Config, "hooks.json");
    private string SettingsFile => Path.Combine(Config, "config.json");
    private string Helper => Path.Combine(_root, ".llm-huddle", "antigravity-helper-" + HelperVersion);

    internal bool Installed => Directory.Exists(home) && (installed?.Invoke() ?? LocalHostDiscovery.HasDesktop("antigravity"));

    /// <summary>What Antigravity needs before its agents can answer. What the owner turned off there stays off.</summary>
    private void Connect()
    {
        CopyHelper();
        var (command, args) = Program("connect", "--agent", Identity, "--workspace", _root, "--url", node().TrimEnd('/') + "/mcp");
        Change(McpFile, config =>
        {
            if (config["mcpServers"] is not JsonObject servers) config["mcpServers"] = servers = [];
            if (servers[Server] is not JsonObject entry) servers[Server] = entry = [];
            var before = entry.ToJsonString();
            entry["command"] = command;
            entry["args"] = args;
            entry["enabledTools"] = new JsonArray(TaskTool, AnswerTool);
            return entry.ToJsonString() != before;
        });
        // The hook gives an agent Huddle's instructions, so its chat shows only the message itself.
        var hook = HookCommand();
        Change(HooksFile, hooks =>
        {
            if (hooks[Server] is not JsonObject entry) hooks[Server] = entry = [];
            var before = entry.ToJsonString();
            entry["PreInvocation"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = hook, ["timeout"] = 10 });
            return entry.ToJsonString() != before;
        });
    }

    /// <summary>Only the program is in quotes: cmd.exe drops the outer ones of a line that has more. The program knows its workspace from its own folder.</summary>
    private string HookCommand()
    {
        var (command, args) = Program(AntigravityHook.Command);
        return string.Join(' ', args.Select(a => a!.GetValue<string>()).Prepend(command).Select(part => part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or '/' or '\\' or ':'))
            ? OperatingSystem.IsWindows() ? "\"" + part + "\"" : "'" + part.Replace("'", "'\\''") + "'" : part));
    }

    /// <summary>Adds the helper of a project. A helper that the owner turned off in Antigravity stays off.</summary>
    internal void AddProject(string project, string folder)
    {
        var id = HelperId(project, folder);
        lock (_gate)
        {
            Connect();
            var directory = Path.Combine(Config, "sidecars", id);
            var (command, args) = Program("antigravity-helper", "--project", project, "--workspace", _root);
            var manifest = new JsonObject
            {
                ["display_name"] = "Huddle: " + Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)),
                ["description"] = "Brings messages of this LLM Huddle project into Antigravity chats.",
                ["command"] = command,
                ["args"] = args,
                ["restart_policy"] = "always",
                // Reading and answering only. For anything else, such as changing a file, Antigravity asks the owner.
                ["agent_permissions"] = new JsonObject
                {
                    ["workspace_uris"] = new JsonArray(new Uri(folder).AbsoluteUri),
                    ["access_grants"] = new JsonArray($"mcp({Server}/{TaskTool})", $"mcp({Server}/{AnswerTool})", $"read_file({folder.Replace('\\', '/')})")
                }
            }.ToJsonString(Readable);
            var file = Path.Combine(directory, "sidecar.json");
            if (!File.Exists(file) || File.ReadAllText(file) != manifest)
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(file, manifest);
            }
            Change(SettingsFile, config =>
            {
                if (config["sidecars"] is not JsonObject sidecars) config["sidecars"] = sidecars = [];
                if (sidecars.ContainsKey(id)) return false;
                sidecars[id] = new JsonObject { ["enabled"] = true };
                return true;
            });
        }
    }

    /// <summary>The project that Antigravity made for this helper.</summary>
    internal string? ProjectOf(string project, string folder)
    {
        try { return Read(SettingsFile)["sidecars"]?[HelperId(project, folder)]?["projectId"]?.GetValue<string>(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Antigravity shows this as the name of the project.</summary>
    internal static string HelperId(string project, string folder)
    {
        var name = new string(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)).Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-').ToArray()).Trim('-');
        return "huddle-" + (name.Length == 0 ? "project" : name.Length > 40 ? name[..40].TrimEnd('-') : name) + "-" + project[..Math.Min(8, project.Length)];
    }

    /// <summary>The app keeps running this program, so it must not be the one that the owner rebuilds or updates.</summary>
    private void CopyHelper()
    {
        if (Directory.Exists(Helper)) return;
        var from = programFolder ?? AppContext.BaseDirectory;
        var part = Helper + "." + Guid.NewGuid().ToString("N") + ".tmp";
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(part, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
        }
        Directory.Move(part, Helper);
    }

    private (string Command, JsonArray Arguments) Program(params string[] arguments)
    {
        var own = Path.Combine(Helper, OperatingSystem.IsWindows() ? "llm-huddle.exe" : "llm-huddle");
        var args = new JsonArray();
        var command = own;
        if (!File.Exists(own))
        {
            command = Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? Environment.ProcessPath! : "dotnet";
            args.Add(Path.Combine(Helper, "llm-huddle.dll"));
        }
        foreach (var argument in arguments) args.Add(argument);
        return (command, args);
    }

    private static JsonObject Read(string file)
    {
        if (!File.Exists(file)) return [];
        var text = File.ReadAllText(file);
        return string.IsNullOrWhiteSpace(text) ? [] : JsonNode.Parse(text) as JsonObject ?? throw new InvalidOperationException(Path.GetFileName(file) + " of Antigravity has an unknown format.");
    }

    /// <summary>Keeps a copy of the file as it was, and gives up when Antigravity changed it in the meantime.</summary>
    private static void Change(string file, Func<JsonObject, bool> change)
    {
        var before = File.Exists(file) ? File.ReadAllBytes(file) : null;
        JsonObject config;
        try { config = Read(file); }
        catch (JsonException) { throw new InvalidOperationException(file + " cannot be read, so Huddle did not change it."); }
        if (!change(config)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if (before is not null) File.WriteAllBytes(file + ".before-huddle-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + ".bak", before);
        var next = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(next, config.ToJsonString(Readable) + "\n");
        if (!(File.Exists(file) ? File.ReadAllBytes(file) : []).AsSpan().SequenceEqual(before ?? []))
        {
            File.Delete(next);
            throw new InvalidOperationException("Antigravity changed its settings at the same moment. Try again.");
        }
        File.Move(next, file, overwrite: true);
    }
}

/// <summary>Antigravity as one LLM: through its app when it is installed, otherwise through its command <c>agy</c>.</summary>
internal sealed class AntigravityAdapter(AntigravityApp app, AntigravityCallStore calls, INativeHostAdapter command, HostProjectStore? projects = null, AgentActivityLog? activity = null) : INativeHostAdapter
{
    // agentapi takes the message as an argument, and Windows allows about 32,000 characters for all of them.
    private const int DirectLimit = 20_000;
    internal TimeSpan StartWait { get; init; } = TimeSpan.FromSeconds(90);
    internal TimeSpan AnswerWait { get; init; } = TimeSpan.FromMinutes(15);

    public NativeHostInfo Info => app.Installed ? new("agy", "Antigravity", true, true, true, "Chats appear in the Antigravity app. It asks you before it changes files.", true) : command.Info;
    public ModelFamily Family => ModelFamily.Gemini;
    public bool HidesRules => app.Installed;
    // Huddle gives the agent everything it needs, and its answer comes back through one tool.
    public bool HasTools => !app.Installed && command.HasTools;
    public bool VerifyExisting(string nativeId, string workspace) => app.Installed ? Guid.TryParse(nativeId, out _) : command.VerifyExisting(nativeId, workspace);

    public async Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope, NativeDestination d, string instruction, CancellationToken ct)
    {
        if (!app.Installed) return await command.DispatchAsync(scope, d, instruction, ct);
        if (d.NativeId is null && d.ForkFrom is not null) return Failed("Antigravity cannot copy a chat.");
        var binding = projects?.List(scope.ProjectId).FirstOrDefault(b => b.Host == "antigravity");
        var folder = binding?.WorkspacePath ?? d.WorkspacePath;
        var steps = new AgentTurnActivity(activity, scope.ProjectId, scope.ShownIn ?? scope.HuddleId, scope.AgentId, "agy");
        var result = Failed("The answer took too long or Huddle stopped. Send the message again.");
        try
        {
            var rules = scope.Rules ?? "";
            if (!NativeDestinationService.SameFolder(d.SessionFolder, folder)) rules = "Work in the folder " + d.SessionFolder + ".\n\n" + rules;
            result = await AskAsync(scope.ProjectId, AntigravityCallStore.Chat, scope.StartIn ?? d.NativeId, folder, "Huddle", instruction, rules, AnswerWait, ct);
        }
        finally { steps.End(result.Success, result.Success ? "Answered." : result.Detail); }
        if (result is { Success: true, NativeId: { } chat } && binding is { DefaultThreadId: null } && app.ProjectOf(scope.ProjectId, folder) is { } native) projects!.LinkDesktopChat(binding, native, chat);
        return result;
    }

    /// <summary>One message to a chat in the app, and the answer that its agent hands in.</summary>
    /// <param name="text">What the chat shows.</param>
    /// <param name="rules">What only the agent reads.</param>
    internal async Task<NativeDispatchResult> AskAsync(string project, string kind, string? chat, string folder, string title, string text, string rules, TimeSpan wait, CancellationToken ct)
    {
        try { app.AddProject(project, folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Failed("Huddle could not write Antigravity's settings."); }
        catch (InvalidOperationException e) { return Failed(e.Message); }
        string Hidden(string call) => (rules + "\n\n" + Ending(call)).TrimStart();
        var id = calls.Queue(project, kind, chat, folder, title, call => text.Length > DirectLimit ? Pointer(call) : text,
            text.Length > DirectLimit ? null : call => rules.Length > DirectLimit ? Pointer(call) : Hidden(call), call => text + "\n\n" + Hidden(call));
        var started = DateTimeOffset.UtcNow;
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400), ct);
                var call = calls.Find(id);
                var waited = DateTimeOffset.UtcNow - started;
                switch (call?.Status)
                {
                    // The answer can come before the helper knows the ID of a new chat.
                    case "answered" when call.NativeId is not null || waited > wait:
                        return new(true, call.NativeId, "Answered in the Antigravity app.", call.Reply);
                    case "answered": continue;
                    case "queued" when waited > StartWait && !calls.HelperRuns(project):
                        if (calls.Withdraw(id)) return Failed("Antigravity did not pick up the message. Open Antigravity, or restart it if it is open, then send the message again.");
                        continue;
                    case "failed" or null: return Failed(call?.Detail ?? "The message is no longer there.");
                }
                if (waited <= wait) continue;
                return Failed(calls.Withdraw(id) ? "Antigravity was busy. Send the message again."
                    : "Antigravity has not answered yet. Open its chat and check whether it waits for your permission, then send the message again.");
            }
        }
        catch (OperationCanceledException) { calls.Withdraw(id); throw; }
    }

    internal static string Pointer(string call) => $"Read your task with the tool {AntigravityApp.TaskTool} of the MCP server \"{AntigravityApp.Server}\", callId \"{call}\", and do it.";
    private static string Ending(string call) => $"When you are done, hand in your complete final answer with the tool {AntigravityApp.AnswerTool} of the MCP server \"{AntigravityApp.Server}\", callId \"{call}\". Only what you hand in reaches the sender. Do it once.";
    private static NativeDispatchResult Failed(string problem) => new(false, null, problem) { Problem = problem };
}

/// <summary>Planning questions for Antigravity go to one chat of the project.</summary>
internal sealed class AntigravityAppPlanningCaller(AntigravityApp app, AntigravityCallStore calls, Func<AntigravityAdapter> adapter, NativeDestinationStore destinations, INativePlanningCaller command) : INativePlanningCaller
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(150);
    public string Host => "agy";
    public bool Available => app.Installed || command.Available;
    public Task<NativePlanningReply> CallAsync(string input, CancellationToken ct) => CallAsync(input, ct, null);

    public async Task<NativePlanningReply> CallAsync(string input, CancellationToken ct, string? modelId)
    {
        if (!app.Installed) return await command.CallAsync(input, ct, modelId);
        using var question = JsonDocument.Parse(input);
        var project = question.RootElement.GetProperty("huddle").GetProperty("projectId").GetString()!;
        if (destinations.GetProjectWorkingFolder(project) is not { } folder) return new(false, null, "Choose the project folder first.");
        var result = await adapter().AskAsync(project, AntigravityCallStore.Planning, calls.PlanningChat(project), folder, "Huddle planning",
            "Planning question from LLM Huddle", input + "\n\nThis is a new question. Hand in the JSON object as your final answer.", Limit, ct);
        return result is { Success: true, Reply: { } reply } ? new(true, Json(reply), "Antigravity answered the planning question.") : new(false, null, result.Detail);
    }

    /// <summary>The object without the Markdown fence that models like to put around it.</summary>
    internal static string Json(string reply)
    {
        var (start, end) = (reply.IndexOf('{'), reply.LastIndexOf('}'));
        return start >= 0 && end > start ? reply[start..(end + 1)] : reply;
    }
}

/// <summary>Runs inside Antigravity, one for each project. It hands Huddle's messages to the app's chats.</summary>
internal static class AntigravityHelper
{
    internal static async Task<int> RunAsync(string root, string? project)
    {
        var data = Environment.GetEnvironmentVariable("ANTIGRAVITY_EXECUTABLE_DATA_DIR");
        if (string.IsNullOrEmpty(project) || string.IsNullOrEmpty(data) || AntigravityPlanningWake.ResolveAgentApi(Environment.GetEnvironmentVariable("PATH") ?? "", root) is not { } command)
        {
            Console.Error.WriteLine("Antigravity starts this command itself, for each Huddle project that uses it.");
            return 1;
        }
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        var calls = new AntigravityCallStore(Path.Combine(root, ".llm-huddle", "antigravity-calls.db"));
        var events = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(data))!, "events");
        try
        {
            while (true)
            {
                await HandOverAsync(calls, project, command, events, stop.Token);
                await Task.Delay(TimeSpan.FromSeconds(1), stop.Token);
            }
        }
        catch (OperationCanceledException) { return 0; }
    }

    internal static async Task HandOverAsync(AntigravityCallStore calls, string project, AntigravityPlanningWake.AgentApiCommand command, string events, CancellationToken ct)
    {
        calls.Beat(project);
        // The hook is off or not loaded yet. One short visible message replaces it.
        if (calls.Unasked(project, HookWait) is { } unasked)
            try { await SendAsync(command, unasked, AntigravityAdapter.Pointer(unasked.Id), ct); }
            catch (Exception e) when (Broken(e)) { if (ct.IsCancellationRequested) throw; }
        while (calls.Take(project) is { } call)
        {
            var taken = DateTime.UtcNow;
            NativeDispatchResult result;
            try
            {
                result = await SendAsync(command, call, call.Prompt, ct);
            }
            catch (Exception e) when (Broken(e))
            {
                calls.Fail(call.Id, "Antigravity could not start the chat. Look in Antigravity before you send the message again.");
                if (ct.IsCancellationRequested) throw;
                continue;
            }
            if (!result.Success) { calls.Fail(call.Id, "Antigravity did not accept the message. Check that you are signed in there."); continue; }
            var chat = result.NativeId;
            for (var tries = 0; chat is null && (chat = ChatOf(events, call.Prompt, taken) ?? calls.Find(call.Id)?.NativeId) is null && tries < 20; tries++) await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            calls.Sent(call.Id, chat);
            calls.Beat(project);
        }
    }

    internal static TimeSpan HookWait { get; set; } = TimeSpan.FromSeconds(45);
    private static bool Broken(Exception e) => e is IOException or InvalidOperationException or ArgumentException or OperationCanceledException or System.ComponentModel.Win32Exception;
    private static Task<NativeDispatchResult> SendAsync(AntigravityPlanningWake.AgentApiCommand command, AntigravityCall call, string text, CancellationToken ct) =>
        AntigravityDestinationHost.SendAsync(command, new("antigravity", "antigravity", call.NativeId is null ? "new" : "existing", call.NativeId, call.Folder, "ready", ""), text, ct, call.Title);

    /// <summary>Antigravity records every new chat with its first message.</summary>
    internal static string? ChatOf(string events, string message, DateTime since)
    {
        if (!Directory.Exists(events)) return null;
        foreach (var file in Directory.EnumerateFiles(events, "*.json").OrderDescending().Take(50))
            try
            {
                // An earlier chat can start with the same words.
                if (File.GetLastWriteTimeUtc(file) < since.AddSeconds(-1)) continue;
                var created = JsonNode.Parse(File.ReadAllText(file))?["payload"]?["newConversation"];
                if (created?["prompt"]?.GetValue<string>() == message && Guid.TryParse(created["conversationId"]?.GetValue<string>(), out var id)) return id.ToString("D");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        return null;
    }
}

/// <summary>Antigravity runs this before each call of a model, in every chat. A chat that is about to answer Huddle gets its rules here, as a system message
/// that is not part of the visible one. All other chats get nothing.</summary>
internal static class AntigravityHook
{
    internal const string Command = "antigravity-rules-hook";

    /// <param name="program">The folder of this program: the helper's copy in the workspace.</param>
    internal static async Task<int> RunAsync(TextReader input, TextWriter output, string program)
    {
        var answer = "{}";
        try
        {
            var state = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(program));
            var file = state is null ? "" : Path.Combine(state, "antigravity-calls.db");
            using var asked = JsonDocument.Parse(await input.ReadToEndAsync());
            string Text(string name) => asked.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
            var chat = Text("conversationId");
            var folders = asked.RootElement.TryGetProperty("workspacePaths", out var paths) && paths.ValueKind == JsonValueKind.Array
                ? paths.EnumerateArray().Select(p => p.GetString()).OfType<string>().Where(p => p.Length > 0).ToArray() : [];
            // A helper of the agent, with a chat of its own, does not answer Huddle.
            var own = Text("rootConversationId") is not { Length: > 0 } root || root == chat;
            // Later calls belong to a message that the chat is already working on.
            var first = !asked.RootElement.TryGetProperty("invocationNum", out var number) || number.ValueKind == JsonValueKind.Number && number.GetInt32() == 0;
            if (own && first && chat.Length > 0 && File.Exists(file) && new AntigravityCallStore(file).Rules(chat, Text("lastUserInput"), folders) is { } rules)
                answer = new JsonObject
                {
                    ["injectSteps"] = new JsonArray(new JsonObject { ["systemMessage"] = new JsonObject { ["systemMessage"] = rules, ["metadata"] = new JsonObject { ["source"] = "llm-huddle" } } })
                }.ToJsonString();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
        { /* The chat goes on. The helper notices that nobody asked for the rules. */ }
        await output.WriteLineAsync(answer);
        return 0;
    }
}
