using System.Diagnostics;
using System.Text;
using LlmHuddle.Infrastructure.ManagedSessions;

namespace LlmHuddle.Cli.Server;

/// <summary>Short stateless CLI planning, using native ChatGPT login, not an authenticated live chat.
/// User/project configuration, MCP/plugins/apps and execution tools are excluded; no work-directory access is granted.</summary>
internal sealed class CodexPlanningCaller : INativePlanningCaller
{
    private readonly string? _executable;
    private readonly IReadOnlyList<string> _prefix;
    public CodexPlanningCaller() : this(InstalledCliNativeAdapter.ResolveInstalled("codex"), []) { }
    internal CodexPlanningCaller(string? executable, IReadOnlyList<string> prefix) { _executable = executable; _prefix = prefix; }
    public string Host => "codex";
    public bool Available => _executable is not null;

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

    public Task<NativePlanningReply> CallAsync(string input, CancellationToken ct) => CallAsync(input, ct, null);

    public async Task<NativePlanningReply> CallAsync(string input, CancellationToken ct, string? modelId)
    {
        if (_executable is null) return new(false, null, "Installed Codex CLI is unavailable.");
        if (Encoding.UTF8.GetByteCount(input) > 24000) return new(false, null, "Planning input limit exceeded.");
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(ct); execution.CancelAfter(TimeSpan.FromSeconds(60)); ct = execution.Token;
        var neutral = Directory.CreateTempSubdirectory("llm-huddle-native-planner-");
        try
        {
            var schema = Path.Combine(neutral.FullName, "reply.schema.json");
            await File.WriteAllTextAsync(schema, """{"type":"object","properties":{"action":{"type":"string","enum":["propose","draft","accept","discuss"]},"role":{"type":"string"},"contribution":{"type":"string"},"message":{"type":"string"},"roles":{"type":"array","items":{"type":"object","properties":{"agentId":{"type":"string"},"role":{"type":"string"},"contribution":{"type":"string"}},"required":["agentId","role","contribution"],"additionalProperties":false}}},"required":["action","role","contribution","message","roles"],"additionalProperties":false}""", ct);
            var start = new ProcessStartInfo(_executable) { WorkingDirectory = neutral.FullName, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true }.WithUtf8Streams();
            foreach (var arg in _prefix.Concat(Arguments(schema, modelId))) start.ArgumentList.Add(arg);
            var allowed = new HashSet<string>(["PATH", "SystemRoot", "WINDIR", "COMSPEC", "PATHEXT", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "LANG", "LC_ALL", "LC_CTYPE", "USER", "LOGNAME", "CODEX_HOME"], StringComparer.OrdinalIgnoreCase);
            foreach (var key in start.Environment.Keys.Where(k => !allowed.Contains(k)).ToArray()) start.Environment.Remove(key);
            using var process = Process.Start(start) ?? throw new IOException("Native planner unavailable.");
            var capture = new NativeCliReplyCapture("codex", null, allowExpectedIdFallback: false);
            async Task ReadOutput()
            {
                var buffer = new char[2048]; var line = new StringBuilder(); var total = 0; int count;
                while ((count = await process.StandardOutput.ReadAsync(buffer, ct)) != 0)
                {
                    total += count; if (total > 128000) { execution.Cancel(); throw new IOException("Native planner output limit exceeded."); }
                    for (var i = 0; i < count; i++) { if (buffer[i] == '\n') { capture.Observe(line.ToString()); line.Clear(); } else { if (line.Length >= 32000) { execution.Cancel(); throw new IOException("Native planner reply limit exceeded."); } line.Append(buffer[i]); } }
                }
                if (line.Length > 0) capture.Observe(line.ToString());
            }
            async Task DiscardError() { var buffer = new char[2048]; while (await process.StandardError.ReadAsync(buffer, ct) != 0) { } }
            var output = ReadOutput(); var error = DiscardError();
            try
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), ct); process.StandardInput.Close();
                await Task.WhenAll(output, error, process.WaitForExitAsync(ct)); var result = capture.Complete(process.ExitCode);
                return result.Success && !result.ReplyTruncated && result.Reply is not null
                    ? new NativePlanningReply(true, result.Reply, "Native structured planning reply received.") { Usage = result.Usage }
                    : new(false, null, "Native CLI did not return a confirmed bounded final planning reply; no fallback account/provider was used.") { Usage = result.Usage };
            }
            catch { try { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); } } catch (InvalidOperationException) { } throw; }
        }
        finally { neutral.Delete(recursive: true); }
    }
}

/// <summary>Stateless read-only Claude Code CLI planner using stored CLI login in an isolated temp directory.</summary>
internal sealed class ClaudePlanningCaller : INativePlanningCaller
{
    private readonly string? _executable;
    private readonly IReadOnlyList<string> _prefix;
    public ClaudePlanningCaller() : this(InstalledCliNativeAdapter.ResolveInstalled("claude"), []) { }
    internal ClaudePlanningCaller(string? executable, IReadOnlyList<string> prefix) { _executable = executable; _prefix = prefix; }
    public string Host => "claude";
    public bool Available => _executable is not null;

    internal static IReadOnlyList<string> Arguments(string? modelId = null)
    {
        var args = new List<string> { "--permission-mode", "plan", "--print", "--output-format", "stream-json", "--verbose" };
        if (InstalledCliNativeAdapter.IsConcreteModelId(modelId))
            args.AddRange(["--model", modelId!]);
        return args;
    }

    public Task<NativePlanningReply> CallAsync(string input, CancellationToken ct) => CallAsync(input, ct, null);

    public async Task<NativePlanningReply> CallAsync(string input, CancellationToken ct, string? modelId)
    {
        if (_executable is null) return new(false, null, "Installed Claude CLI is unavailable.");
        if (Encoding.UTF8.GetByteCount(input) > 24000) return new(false, null, "Planning input limit exceeded.");
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(ct); execution.CancelAfter(TimeSpan.FromSeconds(60)); ct = execution.Token;
        var neutral = Directory.CreateTempSubdirectory("llm-huddle-claude-planner-");
        try
        {
            var start = new ProcessStartInfo(_executable) { WorkingDirectory = neutral.FullName, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true }.WithUtf8Streams();
            foreach (var arg in _prefix.Concat(Arguments(modelId))) start.ArgumentList.Add(arg);
            var allowed = new HashSet<string>(["PATH", "SystemRoot", "WINDIR", "COMSPEC", "PATHEXT", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "LANG", "LC_ALL", "LC_CTYPE", "USER", "LOGNAME", "CLAUDE_CONFIG_DIR"], StringComparer.OrdinalIgnoreCase);
            foreach (var key in start.Environment.Keys.Where(k => !allowed.Contains(k)).ToArray()) start.Environment.Remove(key);
            using var process = Process.Start(start) ?? throw new IOException("Native Claude planner unavailable.");
            var capture = new NativeCliReplyCapture("claude", null, allowExpectedIdFallback: false);
            async Task ReadOutput()
            {
                var buffer = new char[2048]; var line = new StringBuilder(); var total = 0; int count;
                while ((count = await process.StandardOutput.ReadAsync(buffer, ct)) != 0)
                {
                    total += count; if (total > 128000) { execution.Cancel(); throw new IOException("Native planner output limit exceeded."); }
                    for (var i = 0; i < count; i++) { if (buffer[i] == '\n') { capture.Observe(line.ToString()); line.Clear(); } else { if (line.Length >= 32000) { execution.Cancel(); throw new IOException("Native planner reply limit exceeded."); } line.Append(buffer[i]); } }
                }
                if (line.Length > 0) capture.Observe(line.ToString());
            }
            async Task DiscardError() { var buffer = new char[2048]; while (await process.StandardError.ReadAsync(buffer, ct) != 0) { } }
            var output = ReadOutput(); var error = DiscardError();
            try
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), ct); process.StandardInput.Close();
                await Task.WhenAll(output, error, process.WaitForExitAsync(ct));
                var result = capture.Complete(process.ExitCode);
                return result.Success && !result.ReplyTruncated && result.Reply is not null
                    ? new NativePlanningReply(true, result.Reply, "Native structured planning reply received.") { Usage = result.Usage }
                    : new(false, null, "Native CLI did not return a confirmed bounded final planning reply.") { Usage = result.Usage };
            }
            catch { try { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); } } catch (InvalidOperationException) { } throw; }
        }
        finally { neutral.Delete(recursive: true); }
    }
}

/// <summary>Stateless read-only Gemini/Antigravity CLI planner using stored CLI login in an isolated temp directory.</summary>
internal sealed class GeminiCliPlanningCaller : INativePlanningCaller
{
    private readonly string _host;
    private readonly string? _executable;
    private readonly IReadOnlyList<string> _prefix;
    public GeminiCliPlanningCaller(string host = "gemini")
        : this(host, host == "agy"
            ? (InstalledCliNativeAdapter.ResolveInstalled("agy") ?? InstalledCliNativeAdapter.ResolveInstalled("gemini"))
            : (InstalledCliNativeAdapter.ResolveInstalled("gemini") ?? InstalledCliNativeAdapter.ResolveInstalled("agy")), [])
    {
    }
    internal GeminiCliPlanningCaller(string host, string? executable, IReadOnlyList<string> prefix)
    {
        _host = host;
        _executable = executable;
        _prefix = prefix;
    }
    public string Host => _host;
    public bool Available => _executable is not null;

    internal static IReadOnlyList<string> Arguments(string? modelId = null)
    {
        var args = new List<string> { "--approval-mode", "plan", "--output-format", "stream-json" };
        if (InstalledCliNativeAdapter.IsConcreteModelId(modelId))
            args.AddRange(["--model", modelId!]);
        return args;
    }

    public Task<NativePlanningReply> CallAsync(string input, CancellationToken ct) => CallAsync(input, ct, null);

    public async Task<NativePlanningReply> CallAsync(string input, CancellationToken ct, string? modelId)
    {
        if (_executable is null) return new(false, null, "Installed Gemini CLI is unavailable.");
        if (Encoding.UTF8.GetByteCount(input) > 24000) return new(false, null, "Planning input limit exceeded.");
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(ct); execution.CancelAfter(TimeSpan.FromSeconds(60)); ct = execution.Token;
        var neutral = Directory.CreateTempSubdirectory("llm-huddle-gemini-planner-");
        try
        {
            var start = new ProcessStartInfo(_executable) { WorkingDirectory = neutral.FullName, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true }.WithUtf8Streams();
            foreach (var arg in _prefix.Concat(Arguments(modelId))) start.ArgumentList.Add(arg);
            var allowed = new HashSet<string>(["PATH", "SystemRoot", "WINDIR", "COMSPEC", "PATHEXT", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "LANG", "LC_ALL", "LC_CTYPE", "USER", "LOGNAME"], StringComparer.OrdinalIgnoreCase);
            foreach (var key in start.Environment.Keys.Where(k => !allowed.Contains(k)).ToArray()) start.Environment.Remove(key);
            using var process = Process.Start(start) ?? throw new IOException("Native Gemini planner unavailable.");
            var capture = new NativeCliReplyCapture("gemini", null, allowExpectedIdFallback: false);
            async Task ReadOutput()
            {
                var buffer = new char[2048]; var line = new StringBuilder(); var total = 0; int count;
                while ((count = await process.StandardOutput.ReadAsync(buffer, ct)) != 0)
                {
                    total += count; if (total > 128000) { execution.Cancel(); throw new IOException("Native planner output limit exceeded."); }
                    for (var i = 0; i < count; i++) { if (buffer[i] == '\n') { capture.Observe(line.ToString()); line.Clear(); } else { if (line.Length >= 32000) { execution.Cancel(); throw new IOException("Native planner reply limit exceeded."); } line.Append(buffer[i]); } }
                }
                if (line.Length > 0) capture.Observe(line.ToString());
            }
            async Task DiscardError() { var buffer = new char[2048]; while (await process.StandardError.ReadAsync(buffer, ct) != 0) { } }
            var output = ReadOutput(); var error = DiscardError();
            try
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), ct); process.StandardInput.Close();
                await Task.WhenAll(output, error, process.WaitForExitAsync(ct));
                var result = capture.Complete(process.ExitCode);
                return result.Success && !result.ReplyTruncated && result.Reply is not null
                    ? new NativePlanningReply(true, result.Reply, "Native structured planning reply received.") { Usage = result.Usage }
                    : new(false, null, "Native CLI did not return a confirmed bounded final planning reply.") { Usage = result.Usage };
            }
            catch { try { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); } } catch (InvalidOperationException) { } throw; }
        }
        finally { neutral.Delete(recursive: true); }
    }
}
