using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;

namespace LlmHuddle.Cli.Server;

/// <summary>What to start on another computer. <paramref name="Folder"/> null means a new empty folder that is deleted afterwards.</summary>
internal sealed record RemoteCommand(string Tool, IReadOnlyList<string> Arguments, string? Folder)
{
    /// <summary>Travels over the connection's input, so it never appears on a command line.</summary>
    internal IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    /// <summary>The session to continue. A rebuilt pod or workspace no longer has it.</summary>
    internal string? Session { get; init; }
    internal (string Path, string Branch)? Worktree { get; init; }
    internal IReadOnlyDictionary<string, string> Files { get; init; } = new Dictionary<string, string>();
}

/// <summary>A started ssh or kubectl. Write <see cref="Script"/> as the first line of its input, then what the tool should read.</summary>
internal sealed record RemoteStart(ProcessStartInfo Process, string Script);

/// <summary>A message for the owner about another computer.</summary>
internal sealed class RemoteComputerException(string message) : InvalidOperationException(message);

internal sealed record RemoteCheck(bool Connected, string Detail, IReadOnlyList<string> Found, bool Tools = false);

/// <summary>Starts agent tools on other computers through the owner's own ssh or kubectl. Nothing has to be installed there except the tool itself.
/// The remote side needs a POSIX shell.</summary>
internal sealed class RemoteComputers(NativeDestinationStore store, int? agentPort = null)
{
    /// <summary>Lines the remote script writes before the tool starts. Without one, the connection itself failed.</summary>
    private const string Mark = "huddle-remote:";
    /// <summary>Set by tests. Otherwise the installed programs of the owner are used.</summary>
    internal string? Ssh { get; set; }
    internal string? Kubectl { get; set; }
    internal static readonly string[] Hosts = ["codex", "claude", "gemini"];

    internal RemotePlace? Place(string project, string agent) => store.PlaceOf(project, agent);
    // Codex reports the total of a session. Its session files are on the other computer, so the last total is remembered here.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TurnUsage> _totals = new(StringComparer.OrdinalIgnoreCase);
    internal TurnUsage? TurnUsage(string? continued, string? session, TurnUsage? total)
    {
        var before = continued is null ? new TurnUsage(0, 0, 0, 0) : _totals.GetValueOrDefault(continued);
        if (total is null || session is null) return null;
        _totals[session] = total;
        return before is null ? null : total.Since(before);
    }

    internal bool IsRemote(string agent) => store.RemoteAgents().ContainsKey(agent);

    /// <summary>Whether a turn there can use Huddle's MCP tools. They travel back through the SSH connection, which kubectl cannot do,
    /// and Gemini CLI has no option that names an MCP server.</summary>
    internal bool HasTools(RemotePlace place, string host) => agentPort is not null && place.Computer is { Kind: Computer.Ssh, Tools: true } && host is "codex" or "claude";

    /// <summary>The port on the other computer that leads to Huddle's agent address. Random, because other users of that computer could wait on a known one.</summary>
    internal static int NewPort() => RandomNumberGenerator.GetInt32(20_000, 60_000);

    internal static IReadOnlyList<string> ToolArguments(string host, int port)
    {
        var url = $"http://127.0.0.1:{port}/mcp";
        return host == "codex"
            ? ["-c", $"mcp_servers.llm-huddle.url=\"{url}\"", "-c", "mcp_servers.llm-huddle.bearer_token_env_var=\"LLM_HUDDLE_AGENT_TOKEN\""]
            : ["--mcp-config", JsonSerializer.Serialize(new { mcpServers = new Dictionary<string, object> { ["llm-huddle"] = new { type = "http", url,
                headers = new { Authorization = "Bearer ${LLM_HUDDLE_AGENT_TOKEN}" } } } })];
    }

    /// <summary>A folder on the other computer: absolute, or below the home folder as "~/name".</summary>
    internal static string Folder(string? folder)
    {
        folder = folder?.Trim() ?? "";
        if (folder.Length > 1) folder = folder.TrimEnd('/');
        if (folder.Length is 0 or > 1024 || folder.Any(char.IsControl) || folder[0] != '/' && folder != "~" && !folder.StartsWith("~/", StringComparison.Ordinal))
            throw new ArgumentException("Use the full folder on that computer, such as /home/me/app or ~/app.");
        return folder;
    }

    internal RemoteStart Start(Computer computer, RemoteCommand command, int? toolsPort = null) =>
        Connect(computer, OneLine(Setup(command, Marked) + $"printf '%s\\n' {Mark}started; " + Run(command)), toolsPort);

    private RemoteStart Connect(Computer computer, string script, int? toolsPort)
    {
        // The command line holds only this fixed text. "read" leaves the rest of the input to the tool.
        var (program, arguments) = Program(computer, "sh -lc 'IFS= read -r s; eval \"$s\"'", false, toolsPort);
        var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true }.WithUtf8Streams();
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        // ssh and kubectl belong to the owner and need the owner's settings, but never this node's keys.
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("LLM_HUDDLE_", StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(name);
        return new(start, script + "\n");
    }

    private (string Program, IReadOnlyList<string> Arguments) Program(Computer computer, string shell, bool terminal, int? toolsPort)
    {
        computer = computer.Validated();
        if (computer.Kind == Computer.Kubernetes)
        {
            var command = new List<string>();
            if (computer.Context is not null) command.Add("--context=" + computer.Context);
            if (computer.Namespace is not null) command.Add("--namespace=" + computer.Namespace);
            command.AddRange(["exec", terminal ? "-it" : "-i", computer.Target]);
            if (computer.Container is not null) command.Add("--container=" + computer.Container);
            command.AddRange(["--", "sh", "-lc", shell["sh -lc '".Length..^1]]);
            return (Installed(Kubectl, "kubectl"), command);
        }
        var arguments = new List<string> { terminal ? "-tt" : "-T" };
        void Option(string value) { arguments.Add("-o"); arguments.Add(value); }
        // Never ask here: an unknown computer or a missing key must end with an error the owner can read.
        Option("BatchMode=yes"); Option("ConnectTimeout=15"); Option("ServerAliveInterval=15"); Option("ServerAliveCountMax=4");
        Option("ForwardAgent=no"); Option("ForwardX11=no"); Option("RemoteCommand=none");
        if (toolsPort is { } port && agentPort is { } own)
        {
            // Without the forwarding the agent would send its credential to whoever listens there.
            Option("ExitOnForwardFailure=yes"); Option("ControlPath=none");
            arguments.AddRange(["-R", $"127.0.0.1:{port}:127.0.0.1:{own}"]);
        }
        else Option("ClearAllForwardings=yes");
        var address = computer.Target; var colon = address.LastIndexOf(':');
        if (colon > 0) { arguments.AddRange(["-p", address[(colon + 1)..]]); address = address[..colon]; }
        arguments.AddRange(["--", address, shell]);
        return (Installed(Ssh, "ssh"), arguments);
    }

    private static string Installed(string? configured, string name) => configured ?? InstalledCliNativeAdapter.ResolveInstalled(name)
        ?? throw new RemoteComputerException($"{name} is not installed on this computer.");

    // Script text. Every value is quoted and every script is a single line.
    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    private static string OneLine(string script) => script.AsSpan().IndexOfAny('\n', '\r', '\0') < 0 ? script
        : throw new ArgumentException("Values for another computer cannot contain line breaks.");
    private static string Path(string folder) => folder == "~" ? "\"$HOME\"" : folder.StartsWith("~/", StringComparison.Ordinal) ? "\"$HOME\"/" + Quote(folder[2..]) : Quote(folder);
    private static string Marked(string code, string message) => $"{{ printf '%s\\n' {Mark}{code}; exit 90; }}";
    private static string Shown(string code, string message) => $"{{ printf '%s\\n' {Quote(message)}; exit 90; }}";
    // A login shell often misses the folders where these tools install themselves.
    private const string FindTools = "for d in \"$HOME\"/.nvm/versions/node/*/bin /opt/homebrew/bin /usr/local/bin \"$HOME/.npm-global/bin\" \"$HOME/bin\" \"$HOME/.local/bin\"; do [ -d \"$d\" ] && PATH=\"$d:$PATH\"; done; export PATH; ";

    private static string Setup(RemoteCommand c, Func<string, string, string> stop)
    {
        var script = new StringBuilder(FindTools);
        if (c.Folder is null) script.Append("t=$(mktemp -d) && cd \"$t\" || ").Append(stop("no-folder", "No temporary folder could be made.")).Append("; ");
        else script.Append("cd ").Append(Path(c.Folder)).Append(" 2>/dev/null || ").Append(stop("no-folder", $"The folder {c.Folder} does not exist.")).Append("; ");
        script.Append("command -v ").Append(Quote(c.Tool)).Append(" >/dev/null 2>&1 || ").Append(stop("no-tool", $"{c.Tool} is not installed.")).Append("; ");
        if (c.Session is { } id)
        {
            var name = Quote("*" + (c.Tool == "gemini" ? id[..8] : id) + "*");
            var home = c.Tool switch { "codex" => "\"${CODEX_HOME:-$HOME/.codex}/sessions\"", "claude" => "\"${CLAUDE_CONFIG_DIR:-$HOME/.claude}/projects\"", _ => "\"$HOME/.gemini/tmp\"" };
            script.Append($"[ -n \"$(find {home} -name {name} 2>/dev/null | head -n 1)\" ] || ").Append(stop("no-session", "The session no longer exists.")).Append("; ");
        }
        if (c.Worktree is var (path, branch))
            // The same place and branch as a worktree on this computer. The folder stays shared when it is not a Git repository.
            script.Append("if git rev-parse --git-dir >/dev/null 2>&1; then w=").Append(Quote(path)).Append("; b=").Append(Quote(branch))
                .Append("; if [ ! -e \"$w/.git\" ]; then { mkdir -p \"$(dirname \"$w\")\" && { [ -e .llm-huddle/.gitignore ] || echo '*' > .llm-huddle/.gitignore; } && ")
                .Append("if git show-ref --verify --quiet \"refs/heads/$b\"; then git worktree add \"$w\" \"$b\"; else git worktree add -b \"$b\" \"$w\"; fi; } >/dev/null 2>&1 || ")
                .Append(stop("no-worktree", "Git could not create a worktree.")).Append("; fi; p=$(git rev-parse --show-prefix); cd \"$w\"; if [ -n \"$p\" ] && [ -d \"$p\" ]; then cd \"$p\"; fi; fi; ");
        foreach (var (name, text) in c.Files) script.Append("printf %s ").Append(Quote(text)).Append(" > ").Append(Quote(name)).Append("; ");
        foreach (var (name, value) in c.Environment) script.Append("export ").Append(name).Append('=').Append(Quote(value)).Append("; ");
        return script.ToString();
    }

    private static string Run(RemoteCommand c)
    {
        var line = string.Join(' ', c.Arguments.Prepend(c.Tool).Select(Quote));
        return c.Folder is null ? line + "; r=$?; cd /; rm -rf \"$t\"; exit $r" : "exec " + line;
    }

    /// <summary>Reads the marks in front of the tool's own output.</summary>
    internal sealed class Progress(string computer, string tool, string? folder)
    {
        private string? _state;
        internal bool Observe(string line)
        {
            if (!line.StartsWith(Mark, StringComparison.Ordinal)) return false;
            if (_state != "started") _state = line[Mark.Length..].Trim();
            return true;
        }
        internal bool SessionLost => _state == "no-session";
        /// <summary>Null when the tool was started.</summary>
        internal string? Problem => _state switch
        {
            "started" => null,
            "no-folder" => $"The folder {folder} does not exist on \"{computer}\".",
            "no-tool" => $"{tool} is not installed on \"{computer}\".",
            "no-session" => $"The agent's session no longer exists on \"{computer}\".",
            "no-worktree" => $"Git could not create this agent's worktree on \"{computer}\".",
            _ => $"Huddle could not connect to \"{computer}\"."
        };
    }

    /// <summary>Connects once and reports what is there. For SSH it also finds out whether Huddle's tools can travel back.</summary>
    internal async Task<RemoteCheck> CheckAsync(Computer computer, string? folder, CancellationToken ct)
    {
        var script = FindTools + "for t in " + string.Join(' ', Hosts) + $"; do command -v \"$t\" >/dev/null 2>&1 && printf '%s\\n' \"{Mark}has $t\"; done; " +
            (folder is null ? "" : $"cd {Path(Folder(folder))} 2>/dev/null || {Marked("no-folder", "")}; ") + $"printf '%s\\n' {Mark}started";
        var withTools = computer.Kind == Computer.Ssh && agentPort is not null;
        var (lines, error) = await RunAsync(Connect(computer, OneLine(script), withTools ? NewPort() : null), ct);
        if (withTools && lines.Count == 0) { withTools = false; (lines, error) = await RunAsync(Connect(computer, OneLine(script), null), ct); }
        var found = lines.Where(l => l.StartsWith("has ", StringComparison.Ordinal)).Select(l => l[4..]).Where(Hosts.Contains).ToArray();
        if (lines.Count == 0) return new(false, $"Huddle could not connect to \"{computer.Name}\"." + (error.Length == 0 ? "" : " " + error.TrimEnd('.') + ".") +
            (computer.Kind == Computer.Ssh ? " Check that ssh connects from a terminal without asking anything." : " Check that kubectl exec works from a terminal."), []);
        if (lines.Contains("no-folder")) return new(false, $"The folder {folder} does not exist on \"{computer.Name}\".", found, withTools);
        return new(true, found.Length == 0 ? "Connected. No agent tool was found there. Install Codex, Claude Code or Gemini CLI." : "Connected.", found, withTools);
    }

    private static async Task<(IReadOnlyList<string> Lines, string Error)> RunAsync(RemoteStart remote, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var process = Process.Start(remote.Process) ?? throw new IOException("The connection could not start.");
        var lines = new List<string>(); var error = "";
        async Task Output()
        {
            while (await process.StandardOutput.ReadLineAsync(limit.Token) is { } line)
                if (line.StartsWith(Mark, StringComparison.Ordinal) && lines.Count < 32) lines.Add(line[Mark.Length..].Trim());
        }
        async Task Error()
        {
            // The last line says why ssh or kubectl gave up.
            while (await process.StandardError.ReadLineAsync(limit.Token) is { } line)
                if (line.Trim() is { Length: > 0 } text) error = new string(text.Where(c => !char.IsControl(c)).Take(300).ToArray());
        }
        async Task Input()
        {
            try { await process.StandardInput.WriteAsync(remote.Script.AsMemory(), limit.Token); process.StandardInput.Close(); }
            catch (IOException) { /* The connection ended early; its output says why. */ }
        }
        try { await Task.WhenAll(Input(), Output(), Error(), process.WaitForExitAsync(limit.Token)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { error = "It did not answer in time."; }
        finally { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } }
        return (lines, error);
    }

    /// <summary>Prepares an interactive terminal. A terminal shows its input, so the script with the credential goes ahead through a separate
    /// connection into a private file, which the terminal reads and deletes. The same request gives the same command.</summary>
    internal async Task<ManagedCliProvider> TerminalAsync(RemotePlace place, string host, string requestId, IReadOnlyDictionary<string, string> credentials, CancellationToken ct)
    {
        if (place.Problem is { } problem) throw new RemoteComputerException(problem);
        if (!Hosts.Contains(host)) throw new RemoteComputerException("This tool cannot run on another computer.");
        var computer = place.Computer!;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(requestId));
        var file = "~/.llm-huddle/start-" + Convert.ToHexStringLower(hash)[..32];
        int? port = HasTools(place, host) ? 20_000 + BitConverter.ToUInt16(hash, 30) % 40_000 : null;
        var command = new RemoteCommand(host, port is { } p ? ToolArguments(host, p) : [], Folder(place.Folder)) { Environment = credentials };
        var script = OneLine($"rm -f {file}; " + Setup(command, Shown) + Run(command));
        var save = $"umask 077; mkdir -p \"$HOME/.llm-huddle\" && {{ find \"$HOME/.llm-huddle\" -name 'start-*' -mmin +10 -exec rm -f {{}} \\; ; cat > {file}; }} && printf '%s\\n' {Mark}started";
        var start = Connect(computer, OneLine(save), null);
        var (lines, error) = await RunAsync(start with { Script = start.Script + script + "\n" }, ct);
        if (!lines.Contains("started")) throw new RemoteComputerException($"Huddle could not connect to \"{computer.Name}\". " + error);
        var (program, arguments) = Program(computer, $"sh -lc '. {file}'", true, port);
        return new(host, host switch { "codex" => "Codex", "claude" => "Claude Code", _ => "Gemini CLI" }, program, arguments);
    }
}
