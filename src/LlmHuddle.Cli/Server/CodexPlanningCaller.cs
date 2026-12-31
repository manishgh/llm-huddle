using System.Diagnostics;
using System.Text;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

/// <summary>One short planning call to an installed CLI with its stored login. It runs in an empty temporary folder and never sees the project.
/// For an agent on another computer the same call runs there.</summary>
internal abstract class CliPlanningCaller(string host, string name, string? executable, IReadOnlyList<string> prefix) : INativePlanningCaller
{
    protected const string SchemaFile = "reply.schema.json";
    private RemotePlace? _place;
    private RemoteComputers? _remote;

    public string Host => host;
    public bool Available => _place is null ? executable is not null : _place.Problem is null;
    /// <summary>The variable that names the tool's own settings folder.</summary>
    protected virtual string? HomeVariable => null;
    protected virtual string? Schema => null;
    protected abstract IReadOnlyList<string> Command(string schemaPath, string? modelId);
    protected virtual string Prompt(string input) => input;

    internal INativePlanningCaller At(RemotePlace place, RemoteComputers remote)
    {
        var copy = (CliPlanningCaller)MemberwiseClone();
        (copy._place, copy._remote) = (place, remote);
        return copy;
    }

    public Task<NativePlanningReply> CallAsync(string input, CancellationToken ct) => CallAsync(input, ct, null);

    public async Task<NativePlanningReply> CallAsync(string input, CancellationToken ct, string? modelId)
    {
        if (!Available) return new(false, null, _place?.Problem ?? $"Installed {name} CLI is unavailable.");
        if (Encoding.UTF8.GetByteCount(input) > 24000) return new(false, null, "Planning input limit exceeded.");
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(ct);
        execution.CancelAfter(TimeSpan.FromSeconds(60));
        if (_place is not null)
        {
            var remote = _remote!.Start(_place.Computer!, new(host, Command(SchemaFile, modelId), null)
                { Files = Schema is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [SchemaFile] = Schema } });
            return await RunAsync(remote.Process, remote.Script + input, new(_place.ComputerName, host, null), execution);
        }
        var neutral = Directory.CreateTempSubdirectory("llm-huddle-planner-");
        try
        {
            var schema = Path.Combine(neutral.FullName, SchemaFile);
            if (Schema is not null) await File.WriteAllTextAsync(schema, Schema, execution.Token);
            var start = new ProcessStartInfo(executable!) { WorkingDirectory = neutral.FullName, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true }.WithUtf8Streams();
            foreach (var arg in prefix.Concat(Command(schema, modelId))) start.ArgumentList.Add(arg);
            var allowed = new HashSet<string>(["PATH", "SystemRoot", "WINDIR", "COMSPEC", "PATHEXT", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "LANG", "LC_ALL", "LC_CTYPE", "USER", "LOGNAME", HomeVariable ?? "HOME"], StringComparer.OrdinalIgnoreCase);
            foreach (var key in start.Environment.Keys.Where(k => !allowed.Contains(k)).ToArray()) start.Environment.Remove(key);
            return await RunAsync(start, Prompt(input), null, execution);
        }
        finally { neutral.Delete(recursive: true); }
    }

    private async Task<NativePlanningReply> RunAsync(ProcessStartInfo start, string input, RemoteComputers.Progress? progress, CancellationTokenSource execution)
    {
        var ct = execution.Token;
        using var process = Process.Start(start) ?? throw new IOException($"Native {name} planner unavailable.");
        var capture = new NativeCliReplyCapture(host, null, allowExpectedIdFallback: false);
        void Observe(string line) { if (progress?.Observe(line) != true) capture.Observe(line); }
        async Task ReadOutput()
        {
            var buffer = new char[2048]; var line = new StringBuilder(); var total = 0; int count;
            while ((count = await process.StandardOutput.ReadAsync(buffer, ct)) != 0)
            {
                total += count; if (total > 128000) { execution.Cancel(); throw new IOException("Native planner output limit exceeded."); }
                for (var i = 0; i < count; i++) { if (buffer[i] == '\n') { Observe(line.ToString()); line.Clear(); } else { if (line.Length >= 32000) { execution.Cancel(); throw new IOException("Native planner reply limit exceeded."); } line.Append(buffer[i]); } }
            }
            if (line.Length > 0) Observe(line.ToString());
        }
        async Task DiscardError() { var buffer = new char[2048]; while (await process.StandardError.ReadAsync(buffer, ct) != 0) { } }
        async Task Send()
        {
            try { await process.StandardInput.WriteAsync(input.AsMemory(), ct); process.StandardInput.Close(); }
            catch (IOException) when (progress is not null) { /* The connection ended early; its output says why. */ }
        }
        try
        {
            await Task.WhenAll(Send(), ReadOutput(), DiscardError(), process.WaitForExitAsync(ct));
            if (progress?.Problem is { } problem) return new(false, null, problem);
            var result = capture.Complete(process.ExitCode);
            return result.Success && !result.ReplyTruncated && result.Reply is not null
                ? new NativePlanningReply(true, result.Reply, "Native structured planning reply received.") { Usage = result.Usage }
                : new(false, null, "Native CLI did not return a confirmed bounded final planning reply; no fallback account/provider was used.") { Usage = result.Usage };
        }
        catch { try { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); } } catch (InvalidOperationException) { } throw; }
    }
}

/// <summary>Uses the native ChatGPT login. User and project configuration, MCP, plugins, apps and execution tools are excluded.</summary>
internal sealed class CodexPlanningCaller(string? executable, IReadOnlyList<string> prefix) : CliPlanningCaller("codex", "Codex", executable, prefix)
{
    public CodexPlanningCaller() : this(InstalledCliNativeAdapter.ResolveInstalled("codex"), []) { }
    protected override string HomeVariable => "CODEX_HOME";
    protected override string Schema => """{"type":"object","properties":{"action":{"type":"string","enum":["propose","draft","accept","discuss"]},"role":{"type":"string"},"contribution":{"type":"string"},"message":{"type":"string"},"roles":{"type":"array","items":{"type":"object","properties":{"agentId":{"type":"string"},"role":{"type":"string"},"contribution":{"type":"string"}},"required":["agentId","role","contribution"],"additionalProperties":false}}},"required":["action","role","contribution","message","roles"],"additionalProperties":false}""";
    protected override IReadOnlyList<string> Command(string schemaPath, string? modelId) => Arguments(schemaPath, modelId);

    internal static IReadOnlyList<string> Arguments(string schema, string? modelId = null)
    {
        var args = new List<string>
        {
            "exec", "--json", "--ephemeral", "--ignore-user-config", "--ignore-rules", "--strict-config",
            "--skip-git-repo-check", "--sandbox", "read-only"
        };
        if (InstalledCliNativeAdapter.IsConcreteModelId(modelId))
            args.AddRange(["--model", modelId!]);
        args.AddRange([
            "--disable", "shell_tool", "--disable", "apps", "--disable", "plugins", "--disable", "hooks",
            "--disable", "browser_use", "--disable", "computer_use", "--disable", "code_mode", "--disable", "code_mode_host",
            "--disable", "multi_agent", "--disable", "multi_agent_v2", "--disable", "skill_mcp_dependency_install",
            "--disable", "skill_search", "--disable", "workspace_dependencies", "--disable", "tool_suggest",
            "-c", "plugins._default.enabled=false", "-c", "web_search=\"disabled\"", "-c", "project_doc_max_bytes=0",
            "-c", "forced_login_method=\"chatgpt\"", "--output-schema", schema, "-"
        ]);
        return args;
    }
}

internal sealed class ClaudePlanningCaller(string? executable, IReadOnlyList<string> prefix) : CliPlanningCaller("claude", "Claude", executable, prefix)
{
    public ClaudePlanningCaller() : this(InstalledCliNativeAdapter.ResolveInstalled("claude"), []) { }
    protected override string HomeVariable => "CLAUDE_CONFIG_DIR";
    protected override IReadOnlyList<string> Command(string schemaPath, string? modelId) => Arguments(modelId);

    internal static IReadOnlyList<string> Arguments(string? modelId = null)
    {
        var args = new List<string> { "--permission-mode", "plan", "--print", "--output-format", "stream-json", "--verbose" };
        if (InstalledCliNativeAdapter.IsConcreteModelId(modelId))
            args.AddRange(["--model", modelId!]);
        return args;
    }
}

/// <summary>Antigravity's command-line tool. It is a different product from Gemini CLI, with its own options and output.</summary>
internal sealed class AntigravityPlanningCaller(string? executable, IReadOnlyList<string> prefix) : CliPlanningCaller("agy", "Antigravity", executable, prefix)
{
    public AntigravityPlanningCaller() : this(InstalledCliNativeAdapter.ResolveInstalled("agy"), []) { }
    protected override string Prompt(string input) => InstalledCliNativeAdapter.AgyPrompt(input);
    protected override IReadOnlyList<string> Command(string schemaPath, string? modelId)
    {
        var args = new List<string> { "--input-format", "stream-json", "--output-format", "stream-json", "--mode", "plan" };
        if (InstalledCliNativeAdapter.IsConcreteModelId(modelId)) args.AddRange(["--model", modelId!]);
        return args;
    }
}

internal sealed class GeminiCliPlanningCaller(string? executable, IReadOnlyList<string> prefix) : CliPlanningCaller("gemini", "Gemini", executable, prefix)
{
    public GeminiCliPlanningCaller() : this(InstalledCliNativeAdapter.ResolveInstalled("gemini"), []) { }
    protected override IReadOnlyList<string> Command(string schemaPath, string? modelId) => Arguments(modelId);

    internal static IReadOnlyList<string> Arguments(string? modelId = null)
    {
        var args = new List<string> { "--approval-mode", "plan", "--output-format", "stream-json" };
        if (InstalledCliNativeAdapter.IsConcreteModelId(modelId))
            args.AddRange(["--model", modelId!]);
        return args;
    }
}
