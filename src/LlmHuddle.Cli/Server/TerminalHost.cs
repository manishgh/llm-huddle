using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Infrastructure;
using LlmHuddle.Infrastructure.ManagedSessions;

namespace LlmHuddle.Cli.Server;

/// <summary>One request to the terminal process. <see cref="Op"/> names the <see cref="IManagedSessionManager"/> method.</summary>
internal sealed record TerminalRequest(string Op, string Owner)
{
    public string? Id { get; init; }
    public string? Provider { get; init; }
    public string? Name { get; init; }
    public string? RequestId { get; init; }
    public string? AgentId { get; init; }
    public string? ProjectId { get; init; }
    public string? Workspace { get; init; }
    public NativeManagedLaunch? Purpose { get; init; }
    /// <summary>The ssh or kubectl command for an agent on another computer.</summary>
    public ManagedCliProvider? Connection { get; init; }
    public string? NativeId { get; init; }
    public string? Input { get; init; }
    public int Columns { get; init; }
    public int Rows { get; init; }
    public long After { get; init; }
    public int Max { get; init; }
    public Dictionary<string, ManagedSessionPosition>? Seen { get; init; }
    /// <summary>The CLIs this node may start, sent when it connects. Its settings can be newer than this process.</summary>
    public ManagedCliProvider[]? Providers { get; init; }
    /// <summary>Tells the terminal's tool which agent it is.</summary>
    public Dictionary<string, string>? AgentEnvironment { get; init; }
}

/// <summary>Owns the agent terminals of one workspace in a process of its own, so they stay open while the node restarts.
/// It serves only this user, over a named pipe, and only callers that know the workspace's key. It ends when no terminal is
/// running and no node is connected.</summary>
internal static class TerminalHost
{
    internal const string Command = "terminal-host";
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);
    private static readonly AsyncLocal<Dictionary<string, string>?> AgentEnvironment = new();

    internal static string PipeName(string workspace)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if (OperatingSystem.IsWindows()) root = root.ToUpperInvariant();
        // .NET makes this a socket in the temporary folder. macOS allows 104 bytes for the path, and its temporary folder takes half.
        return (OperatingSystem.IsMacOS() ? "huddle-" : "llm-huddle-terminals-") + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserName + "\n" + root)))[..24];
    }

    internal static string KeyFor(string operatorKey) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(operatorKey), "terminal-host"u8.ToArray()));

    /// <summary>Held for as long as the process owns the terminals. Null when another process holds it.</summary>
    internal static FileStream? TryLock(string workspace)
    {
        var path = Path.Combine(workspace, WorkspaceConfigLoader.StateDirectoryName, "terminal-host.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    /// <summary>Runs the process. The node writes the key to standard input and waits for "ready".</summary>
    internal static async Task<int> RunAsync(string workspace, TextReader input, TextWriter output)
    {
        // Ctrl+C or closing the window of the node must not end the terminals.
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, signal => signal.Cancel = true);
        using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, signal => signal.Cancel = true);
        var key = await input.ReadLineAsync();
        if (string.IsNullOrEmpty(key)) { await Console.Error.WriteLineAsync("Huddle starts this process itself when you open a terminal."); return 1; }
        // Another process may hold the lock for a moment while it checks whether terminals are running.
        FileStream? held = null;
        for (var i = 0; i < 20 && (held = TryLock(workspace)) is null; i++) await Task.Delay(100);
        using var owned = held;
        if (held is null) { await output.WriteLineAsync("busy"); return 1; }
        await using var sessions = new PtyManagedSessionManager(workspace, Environment.UserName, [],
            agentEnvironment: (_, _) => AgentEnvironment.Value ?? []);
        using var stop = new CancellationTokenSource();
        await ServeAsync(workspace, key, sessions, stop, () => { output.WriteLine("ready"); output.Flush(); });
        return 0;
    }

    internal static async Task ServeAsync(string workspace, string key, PtyManagedSessionManager sessions, CancellationTokenSource stop, Action ready)
    {
        var name = PipeName(workspace);
        var nodes = 0; var announced = false;
        var idleSince = DateTimeOffset.UtcNow;
        async Task WatchIdle()
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(1000, stop.Token);
                if (Volatile.Read(ref nodes) > 0 || (await sessions.ListAsync(Environment.UserName, stop.Token)).Any(s => TerminalHostClient.IsLive(s.State))) idleSince = DateTimeOffset.UtcNow;
                else if (DateTimeOffset.UtcNow - idleSince > Grace) stop.Cancel();
            }
        }
        async Task Connection(NamedPipeServerStream pipe)
        {
            await using (pipe)
                try
                {
                    var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                    if (await reader.ReadLineAsync(stop.Token) is not { } sent || !LocalHubCredentials.FixedEquals(sent, key) ||
                        await reader.ReadLineAsync(stop.Token) is not { } line) return;
                    var request = HuddleJson.Deserialize<TerminalRequest>(line);
                    // The caller sends one request per connection. Its next read ends when the caller goes away, which cancels the work.
                    using var gone = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    var left = Watch();
                    async Task Watch() { try { await reader.ReadLineAsync(stop.Token); } catch (Exception e) when (e is IOException or OperationCanceledException) { } gone.Cancel(); }
                    if (request.Op == "attach")
                    {
                        sessions.UseProviders(request.Providers ?? []);
                        Interlocked.Increment(ref nodes);
                        try { await Reply(pipe, true); await left; } finally { Interlocked.Decrement(ref nodes); }
                        return;
                    }
                    object? reply;
                    try { reply = await RunAsync(sessions, request, gone.Token); }
                    catch (Exception e) { reply = e; }
                    await Reply(pipe, reply);
                    // Closing first could discard what the caller has not read yet.
                    try { await left.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
                    if (request.Op == "shutdown") stop.Cancel();
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or JsonException or ObjectDisposedException) { }
        }
        async Task Accept()
        {
            while (true)
            {
                var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                if (!announced) { announced = true; ready(); }
                try { await pipe.WaitForConnectionAsync(stop.Token); }
                catch (IOException) { await pipe.DisposeAsync(); continue; }
                catch (OperationCanceledException) { await pipe.DisposeAsync(); throw; }
                _ = Task.Run(() => Connection(pipe));
            }
        }
        try { await await Task.WhenAny(Accept(), WatchIdle()); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { stop.Cancel(); }
    }

    private static async Task Reply(Stream pipe, object? value)
    {
        var kind = value switch
        {
            ArgumentException => nameof(ArgumentException), InvalidOperationException => nameof(InvalidOperationException),
            Exception other => other.GetType().Name, _ => null
        };
        var json = value is Exception e ? JsonSerializer.Serialize(new { error = kind, message = e.Message }, HuddleJson.Options)
            : JsonSerializer.Serialize(new { result = value }, HuddleJson.Options);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(json + "\n"));
        await pipe.FlushAsync();
    }

    private static async Task<object?> RunAsync(IManagedSessionManager sessions, TerminalRequest r, CancellationToken ct)
    {
        AgentEnvironment.Value = r.AgentEnvironment;
        string Id() => r.Id ?? throw new ArgumentException("A terminal ID is required.");
        string RequestId() => r.RequestId ?? throw new ArgumentException("A request ID is required.");
        return r.Op switch
        {
            "list" => await sessions.ListAsync(r.Owner, ct),
            "get" => await sessions.GetAsync(r.Owner, Id(), ct),
            "start" when r.Purpose is { } purpose => await sessions.StartNativeAsync(r.Owner, purpose, r.Workspace!, r.NativeId, r.Name!, RequestId(), r.Columns, r.Rows, ct, r.AgentId, r.ProjectId),
            "start" => await sessions.StartAsync(r.Owner, r.Provider!, r.Name!, RequestId(), r.Columns, r.Rows, ct, r.AgentId, r.ProjectId, r.Workspace),
            "connect" => await sessions.StartConnectionAsync(r.Owner, r.Connection!, r.Name!, RequestId(), r.Columns, r.Rows, r.AgentId!, r.ProjectId!, ct),
            "output" => await sessions.ReadOutputAsync(r.Owner, Id(), r.After, r.Max, ct),
            "wait" => await sessions.WaitForOutputAsync(r.Owner, r.Seen ?? [], TimeSpan.FromSeconds(r.Max), ct),
            "input" => await sessions.WriteInputAsync(r.Owner, Id(), r.Input!, RequestId(), ct),
            "resize" => await sessions.ResizeAsync(r.Owner, Id(), r.Columns, r.Rows, ct),
            "stop" => await sessions.StopAsync(r.Owner, Id(), RequestId(), ct),
            "shutdown" => (await sessions.ListAsync(r.Owner, ct)).Count(s => TerminalHostClient.IsLive(s.State)),
            _ => throw new NotSupportedException("The running terminal process does not know this request.")
        };
    }
}
