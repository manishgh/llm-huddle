using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Infrastructure;
using LlmHuddle.Infrastructure.ManagedSessions;

namespace LlmHuddle.Cli.Server;

/// <summary>The node's side of <see cref="TerminalHost"/>. Starts that process with the first terminal and finds it again after a restart.
/// While no such process exists, only the saved history is available, and this node reads it directly.</summary>
internal sealed class TerminalHostClient(string workspace, string key, IReadOnlyList<ManagedCliProvider> providers,
    Func<string, string, IReadOnlyDictionary<string, string>>? agentEnvironment = null) : IManagedSessionManager
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PtyManagedSessionManager? _history;
    private NamedPipeClientStream? _attached;
    private volatile bool _disposed;

    internal static bool IsLive(ManagedSessionState state) => state is ManagedSessionState.Starting or ManagedSessionState.Running or ManagedSessionState.Stopping;

    /// <summary>Null while the terminal process runs. Otherwise a manager without any live terminal.</summary>
    private async Task<IManagedSessionManager?> HistoryAsync(bool start, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_attached is not null) return null;
            // The lock decides, not the pipe: a busy pipe must never make running terminals look interrupted.
            using (var free = TerminalHost.TryLock(workspace))
                if (free is not null && !start)
                    return _history ??= new(workspace, Environment.UserName, providers);
            _history = null;
            for (var attempt = 0; ; attempt++)
            {
                bool running;
                using (var free = TerminalHost.TryLock(workspace)) running = free is null;
                if (!running && !start) return _history = new(workspace, Environment.UserName, providers);
                if (!running) await LaunchAsync(ct);
                try { await AttachAsync(ct); return null; }
                catch (Exception e) when (attempt < 2 && e is IOException or TimeoutException) { await Task.Delay(200, ct); }
            }
        }
        finally { _gate.Release(); }
    }

    private async Task AttachAsync(CancellationToken ct)
    {
        var pipe = await SendAsync(new("attach", Environment.UserName) { Providers = providers.ToArray() }, ct);
        try
        {
            var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            if (await reader.ReadLineAsync(ct) is null) throw new IOException("Agent terminals from another Huddle installation are using this workspace.");
            _attached = pipe;
            // This read ends only when the terminal process does.
            _ = Task.Run(async () =>
            {
                try { await reader.ReadLineAsync(CancellationToken.None); } catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
                await _gate.WaitAsync();
                try { if (_attached == pipe) _attached = null; } finally { _gate.Release(); }
                await pipe.DisposeAsync();
            }, CancellationToken.None);
        }
        catch { if (_attached != pipe) await pipe.DisposeAsync(); throw; }
    }

    private async Task<NamedPipeClientStream> SendAsync(TerminalRequest request, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", TerminalHost.PipeName(workspace), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(5000, ct);
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(key + "\n" + JsonSerializer.Serialize(request, HuddleJson.Options) + "\n"), ct);
            await pipe.FlushAsync(ct);
            return pipe;
        }
        catch { await pipe.DisposeAsync(); throw; }
    }

    private async Task<T> AskAsync<T>(TerminalRequest request, CancellationToken ct)
    {
        await using var pipe = await SendAsync(request, ct);
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 32768, leaveOpen: true);
        var line = await reader.ReadLineAsync(ct) ?? throw new IOException("The terminal process ended.");
        using var reply = JsonDocument.Parse(line);
        if (reply.RootElement.TryGetProperty("error", out var error))
        {
            var message = reply.RootElement.GetProperty("message").GetString();
            throw error.GetString() switch
            {
                nameof(ArgumentException) => new ArgumentException(message),
                nameof(KeyNotFoundException) => new KeyNotFoundException(message),
                nameof(UnauthorizedAccessException) => new UnauthorizedAccessException(message),
                nameof(TimeoutException) => new TimeoutException(message),
                nameof(NotSupportedException) => new NotSupportedException(message),
                nameof(InvalidOperationException) => new InvalidOperationException(message),
                _ => new IOException(message)
            };
        }
        return reply.RootElement.GetProperty("result").Deserialize<T>(HuddleJson.Options)!;
    }

    private async Task LaunchAsync(CancellationToken ct)
    {
        var start = HostProcess(workspace);
        start.UseShellExecute = false; start.CreateNoWindow = true; start.WorkingDirectory = workspace;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        using var process = StandardHandles.WithoutInheritance(() => Process.Start(start)) ?? throw new InvalidOperationException("The terminal process could not start.");
        await process.StandardInput.WriteLineAsync(key.AsMemory(), ct); process.StandardInput.Close();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(TimeSpan.FromSeconds(20));
        string? answer;
        try { answer = await process.StandardOutput.ReadLineAsync(limit.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { process.Kill(); throw new InvalidOperationException("The terminal process did not start in time."); }
        // "busy": another node started one first. Attaching decides whether it can be used.
        if (answer is not ("ready" or "busy")) throw new InvalidOperationException("The terminal process could not start.");
    }

    private static ProcessStartInfo HostProcess(string workspace)
    {
        var app = Path.Combine(RunFolder(workspace), "llm-huddle.dll");
        var own = Environment.ProcessPath;
        var dotnet = own is not null && Path.GetFileNameWithoutExtension(own).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? own : PtyManagedSessionManager.ResolveExecutable("dotnet");
        var native = Path.ChangeExtension(app, OperatingSystem.IsWindows() ? ".exe" : null);
        var start = own is not null && Path.GetFileName(own).Equals(Path.GetFileName(native), StringComparison.OrdinalIgnoreCase) || dotnet is null
            ? new ProcessStartInfo(native) : new ProcessStartInfo(dotnet) { ArgumentList = { app } };
        start.ArgumentList.Add(TerminalHost.Command); start.ArgumentList.Add("--workspace"); start.ArgumentList.Add(workspace);
        return start;
    }

    /// <summary>Windows locks the files of a running program. A copy lets you rebuild or update Huddle while terminals stay open.</summary>
    private static string RunFolder(string workspace)
    {
        var source = AppContext.BaseDirectory;
        if (!OperatingSystem.IsWindows()) return source;
        var files = ProgramFiles(source);
        var stamp = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            files.Select(f => $"{Path.GetRelativePath(source, f.FullName)}|{f.Length}|{f.LastWriteTimeUtc.Ticks}").Order(StringComparer.Ordinal)))))[..16];
        var root = Path.Combine(workspace, WorkspaceConfigLoader.StateDirectoryName, "terminal-host");
        var target = Path.Combine(root, stamp);
        if (Directory.Exists(target)) return target;
        var partial = target + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        foreach (var file in files)
        {
            var copy = Path.Combine(partial, Path.GetRelativePath(source, file.FullName));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!); file.CopyTo(copy);
        }
        try { Directory.Move(partial, target); } catch (IOException) when (Directory.Exists(target)) { }
        foreach (var old in Directory.GetDirectories(root).Where(d => d != target))
            try { Directory.Delete(old, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Still in use. The next start removes it. */ }
        return target;
    }

    /// <summary>A published build keeps the Windows terminal program in a folder per processor type, a normal build under "runtimes".</summary>
    internal static FileInfo[] ProgramFiles(string source)
    {
        var folders = new[] { "x64", "x86", "arm64" }.Select(d => Path.Combine(source, d)).Where(Directory.Exists).Concat(Directory.Exists(Path.Combine(source, "runtimes"))
            ? Directory.GetDirectories(Path.Combine(source, "runtimes"), "win*") : []);
        return Directory.GetFiles(source).Concat(folders.SelectMany(d => Directory.GetFiles(d, "*", SearchOption.AllDirectories)))
            .Select(f => new FileInfo(f)).Where(f => f.Extension != ".pdb").ToArray();
    }

    public Task<IReadOnlyList<ManagedProviderInfo>> ListProvidersAsync(string ownerUserId, CancellationToken ct = default)
    {
        Owner(ownerUserId);
        return Task.FromResult<IReadOnlyList<ManagedProviderInfo>>(providers.Select(p => new ManagedProviderInfo(p.ProviderId, p.DisplayName, "pty", PtyManagedSessionManager.ResolveExecutable(p.Command) is not null)).ToArray());
    }
    public async Task<IReadOnlyList<ManagedSessionInfo>> ListAsync(string ownerUserId, CancellationToken ct = default) =>
        await HistoryAsync(false, ct) is { } history ? await history.ListAsync(ownerUserId, ct) : await AskAsync<ManagedSessionInfo[]>(new("list", ownerUserId), ct);
    public async Task<ManagedSessionInfo?> GetAsync(string ownerUserId, string sessionId, CancellationToken ct = default) =>
        await HistoryAsync(false, ct) is { } history ? await history.GetAsync(ownerUserId, sessionId, ct) : await AskAsync<ManagedSessionInfo?>(new("get", ownerUserId) { Id = sessionId }, ct);
    public Task<ManagedSessionInfo> StartAsync(string ownerUserId, string providerId, string name, string requestId, int columns = 100, int rows = 30,
        CancellationToken ct = default, string? agentId = null, string? projectId = null, string? workspace = null) =>
        LaunchTerminalAsync(new("start", ownerUserId) { Provider = providerId, Name = name, RequestId = requestId, Columns = columns, Rows = rows,
            AgentId = agentId, ProjectId = projectId, Workspace = workspace }, providerId, ct);
    public Task<ManagedSessionInfo> StartNativeAsync(string ownerUserId, NativeManagedLaunch purpose, string workspace, string? nativeId, string name, string requestId,
        int columns = 100, int rows = 30, CancellationToken ct = default, string? agentId = null, string? projectId = null) =>
        LaunchTerminalAsync(new("start", ownerUserId) { Purpose = purpose, Workspace = workspace, NativeId = nativeId, Name = name, RequestId = requestId, Columns = columns, Rows = rows,
            AgentId = agentId, ProjectId = projectId }, purpose.ToString() is var p && p.StartsWith("Codex", StringComparison.Ordinal) ? "codex" : p.StartsWith("Claude", StringComparison.Ordinal) ? "claude" : "antigravity", ct);
    public async Task<ManagedSessionInfo> StartConnectionAsync(string ownerUserId, ManagedCliProvider command, string name, string requestId,
        int columns, int rows, string agentId, string projectId, CancellationToken ct = default)
    {
        Owner(ownerUserId);
        await HistoryAsync(true, ct);
        return await AskAsync<ManagedSessionInfo>(new("connect", ownerUserId) { Connection = command, Name = name, RequestId = requestId, Columns = columns, Rows = rows,
            AgentId = agentId, ProjectId = projectId }, ct);
    }
    private async Task<ManagedSessionInfo> LaunchTerminalAsync(TerminalRequest request, string host, CancellationToken ct)
    {
        Owner(request.Owner);
        await HistoryAsync(true, ct);
        return await AskAsync<ManagedSessionInfo>(request with { AgentEnvironment = request.AgentId is null ? null : agentEnvironment?.Invoke(host, request.AgentId).ToDictionary() }, ct);
    }
    public async Task<ManagedSessionOutput> ReadOutputAsync(string ownerUserId, string sessionId, long afterCursor = 0, int maxCharacters = 32768, CancellationToken ct = default) =>
        await HistoryAsync(false, ct) is { } history ? await history.ReadOutputAsync(ownerUserId, sessionId, afterCursor, maxCharacters, ct)
            : await AskAsync<ManagedSessionOutput>(new("output", ownerUserId) { Id = sessionId, After = afterCursor, Max = maxCharacters }, ct);
    public async Task<IReadOnlyList<ManagedSessionOutput>> WaitForOutputAsync(string ownerUserId, IReadOnlyDictionary<string, ManagedSessionPosition> seen, TimeSpan wait, CancellationToken ct = default) =>
        await HistoryAsync(false, ct) is { } history ? await history.WaitForOutputAsync(ownerUserId, seen, wait, ct)
            : await AskAsync<ManagedSessionOutput[]>(new("wait", ownerUserId) { Seen = seen.ToDictionary(), Max = (int)Math.Ceiling(wait.TotalSeconds) }, ct);
    public async Task<ManagedSessionInfo> WriteInputAsync(string ownerUserId, string sessionId, string input, string requestId, CancellationToken ct = default) =>
        await HistoryAsync(false, ct) is { } history ? await history.WriteInputAsync(ownerUserId, sessionId, input, requestId, ct)
            : await AskAsync<ManagedSessionInfo>(new("input", ownerUserId) { Id = sessionId, Input = input, RequestId = requestId }, ct);
    public async Task<ManagedSessionInfo> ResizeAsync(string ownerUserId, string sessionId, int columns, int rows, CancellationToken ct = default) =>
        await HistoryAsync(false, ct) is { } history ? await history.ResizeAsync(ownerUserId, sessionId, columns, rows, ct)
            : await AskAsync<ManagedSessionInfo>(new("resize", ownerUserId) { Id = sessionId, Columns = columns, Rows = rows }, ct);
    public async Task<ManagedSessionInfo> StopAsync(string ownerUserId, string sessionId, string requestId, CancellationToken ct = default) =>
        await HistoryAsync(false, ct) is { } history ? await history.StopAsync(ownerUserId, sessionId, requestId, ct)
            : await AskAsync<ManagedSessionInfo>(new("stop", ownerUserId) { Id = sessionId, RequestId = requestId }, ct);

    /// <summary>Ends every terminal and their process. Returns how many were running.</summary>
    internal async Task<int> EndAllAsync(CancellationToken ct = default)
    {
        if (await HistoryAsync(false, ct) is not null) return 0;
        var running = await AskAsync<int>(new("shutdown", Environment.UserName), ct);
        for (var i = 0; i < 150; i++)
        {
            using (var free = TerminalHost.TryLock(workspace)) if (free is not null) return running;
            await Task.Delay(100, ct);
        }
        throw new IOException("The terminal process did not end.");
    }

    private static void Owner(string owner)
    { if (owner != Environment.UserName) throw new UnauthorizedAccessException("Session belongs to another local owner."); }

    /// <summary>Leaves the terminals running.</summary>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            if (_history is not null) await _history.DisposeAsync();
            if (_attached is { } pipe) { _attached = null; await pipe.DisposeAsync(); }
        }
        finally { _gate.Release(); }
    }

    /// <summary>A started process inherits this one's standard handles on Windows. A terminal process that outlives the node would then
    /// hold them open, and whoever reads the node's output would wait forever.</summary>
    private static class StandardHandles
    {
        [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int which);
        [DllImport("kernel32.dll")] private static extern bool GetHandleInformation(IntPtr handle, out uint flags);
        [DllImport("kernel32.dll")] private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

        internal static T WithoutInheritance<T>(Func<T> start)
        {
            if (!OperatingSystem.IsWindows()) return start();
            var inherited = new[] { -10, -11, -12 }.Select(GetStdHandle).Where(h => GetHandleInformation(h, out var flags) && (flags & 1) != 0).Distinct().ToArray();
            foreach (var handle in inherited) SetHandleInformation(handle, 1, 0);
            try { return start(); }
            finally { foreach (var handle in inherited) SetHandleInformation(handle, 1, 1); }
        }
    }
}
