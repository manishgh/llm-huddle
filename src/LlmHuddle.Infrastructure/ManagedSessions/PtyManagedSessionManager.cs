using System.Collections;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Porta.Pty;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Infrastructure;

namespace LlmHuddle.Infrastructure.ManagedSessions;

/// <summary>Human-owned, server-launched live PTYs. Durable audit contains metadata and request hashes only.
/// Raw terminal output is a bounded volatile ring and is never operational logging or a persisted transcript.</summary>
public sealed class PtyManagedSessionManager : IManagedSessionManager
{
    private readonly string _workspace, _owner, _connectionString;
    private volatile Dictionary<string, ManagedCliProvider> _providers = [];
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly int _maxLive, _outputCapacity, _historyCapacity;
    private readonly Func<string, string, IReadOnlyDictionary<string, string>>? _agentEnvironment;
    // Terminal input can arrive per key press. Its request IDs only guard retries to a live process, so they stay in memory.
    private const int RememberedInputs = 4096, RememberedCommands = 2000;
    private readonly Dictionary<string, (string Fingerprint, string SessionId)> _inputs = new(StringComparer.Ordinal);
    private readonly Queue<string> _inputOrder = new();
    private bool _initialized, _disposed;
    // Completed and replaced whenever a terminal has new output or a new state.
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Entry(ManagedSessionInfo info)
    {
        public ManagedSessionInfo Info = info;
        public IPtyConnection? Pty;
        public readonly object Sync = new();
        public readonly StringBuilder Output = new();
        public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Monitor;
        public readonly SemaphoreSlim InputGate = new(1, 1);
    }

    public PtyManagedSessionManager(string workspaceRoot, string ownerUserId, IEnumerable<ManagedCliProvider> providers,
        int maxLiveSessions = 8, int outputCapacity = 262144, int historyCapacity = 100,
        Func<string, string, IReadOnlyDictionary<string, string>>? agentEnvironment = null)
    {
        _agentEnvironment = agentEnvironment;
        _workspace = Path.GetFullPath(workspaceRoot); _owner = Required(ownerUserId, 256);
        UseProviders(providers);
        if (maxLiveSessions is < 1 or > 32 || outputCapacity is < 1024 or > 4_194_304 || historyCapacity < maxLiveSessions || historyCapacity > 1000)
            throw new ArgumentException("Invalid managed-session resource limits.");
        _maxLive = maxLiveSessions; _outputCapacity = outputCapacity; _historyCapacity = historyCapacity;
        Directory.CreateDirectory(Path.Combine(_workspace, ".llm-huddle"));
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(_workspace, ".llm-huddle", "managed-sessions.db"),
            Pooling = false, DefaultTimeout = 5 }.ToString();
    }

    /// <summary>Replaces the CLIs that new terminals can start. Running terminals are not affected.</summary>
    public void UseProviders(IEnumerable<ManagedCliProvider> providers)
    {
        var configured = providers.ToDictionary(p => Required(p.ProviderId, 64), p => p with { Arguments = p.Arguments.ToArray() }, StringComparer.Ordinal);
        foreach (var provider in configured.Values) { Required(provider.Command, 4096); Required(provider.DisplayName, 128); }
        _providers = configured;
    }

    private void Owner(string owner)
    {
        if (!string.Equals(owner, _owner, StringComparison.Ordinal)) throw new UnauthorizedAccessException("Session belongs to another local owner.");
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
    private SqliteConnection Database()
    {
        var connection = new SqliteConnection(_connectionString); connection.Open(); return connection;
    }
    private void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialized) return;
        using var connection = Database(); using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS managed_sessions(session_id TEXT PRIMARY KEY,owner_id TEXT NOT NULL,payload_json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS managed_session_events(sequence INTEGER PRIMARY KEY AUTOINCREMENT,session_id TEXT NOT NULL,kind TEXT NOT NULL,at_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS managed_session_commands(request_key TEXT PRIMARY KEY,fingerprint TEXT NOT NULL,session_id TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT payload_json FROM managed_sessions WHERE owner_id=$owner;";
        command.Parameters.AddWithValue("$owner", _owner);
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                var info = HuddleJson.Deserialize<ManagedSessionInfo>(reader.GetString(0));
                // Prior processes are never attached or automatically relaunched.
                if (Live(info.State)) info = info with { State = ManagedSessionState.Interrupted, ExitedAtUtc = DateTimeOffset.UtcNow, ProcessId = null };
                info = info with { FirstCursor = info.NextCursor };
                _entries[info.SessionId] = new(info);
            }
        foreach (var entry in _entries.Values) Save(entry, "server.observed");
        // Keep every launch record, so an old launch retry can never start a second process. Older versions also stored each input here.
        command.CommandText = $"""
            DELETE FROM managed_session_commands WHERE rowid NOT IN (SELECT min(rowid) FROM managed_session_commands GROUP BY session_id)
                AND rowid NOT IN (SELECT rowid FROM managed_session_commands ORDER BY rowid DESC LIMIT {RememberedCommands});
            """;
        command.ExecuteNonQuery();
        Prune(); _initialized = true;
    }
    private void Changed() => Interlocked.Exchange(ref _changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    private void Save(Entry entry, string kind)
    {
        Changed();
        ManagedSessionInfo info; lock (entry.Sync) info = entry.Info;
        using var connection = Database(); using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO managed_sessions(session_id,owner_id,payload_json) VALUES($id,$owner,$json)
            ON CONFLICT(session_id) DO UPDATE SET payload_json=excluded.payload_json;
            INSERT INTO managed_session_events(session_id,kind,at_utc) VALUES($id,$kind,$at);
            DELETE FROM managed_session_events WHERE session_id=$id AND sequence NOT IN
                (SELECT sequence FROM managed_session_events WHERE session_id=$id ORDER BY sequence DESC LIMIT 256);
            """;
        command.Parameters.AddWithValue("$id", info.SessionId); command.Parameters.AddWithValue("$owner", _owner);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(info, HuddleJson.Options));
        command.Parameters.AddWithValue("$kind", kind); command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery(); transaction.Commit();
    }
    private void Prune()
    {
        foreach (var old in _entries.Values.Where(e => !Live(e.Info.State)).OrderByDescending(e => e.Info.CreatedAtUtc)
            .Skip(Math.Max(0, _historyCapacity - _entries.Values.Count(e => Live(e.Info.State)))).ToArray())
        {
            _entries.Remove(old.Info.SessionId);
            using var connection = Database(); using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM managed_sessions WHERE session_id=$id; DELETE FROM managed_session_events WHERE session_id=$id;";
            command.Parameters.AddWithValue("$id", old.Info.SessionId); command.ExecuteNonQuery();
            // Request tombstones remain: a very old launch retry must fail closed, never relaunch.
        }
    }
    private Entry Find(string id) => _entries.TryGetValue(id, out var entry) ? entry : throw new KeyNotFoundException("Managed session not found or history expired.");
    private static ManagedSessionInfo Snapshot(Entry entry) { lock (entry.Sync) return entry.Info; }
    private Entry? CommandRetry(string operation, string requestId, object terms, string? target = null)
    {
        Required(requestId, 256);
        var key = Hash(_owner + "\n" + requestId); var fingerprint = Hash(JsonSerializer.Serialize(new { operation, terms }));
        using var connection = Database(); using var command = connection.CreateCommand();
        command.CommandText = "SELECT fingerprint,session_id FROM managed_session_commands WHERE request_key=$key;";
        command.Parameters.AddWithValue("$key", key);
        using (var reader = command.ExecuteReader())
            if (reader.Read())
            {
                if (reader.GetString(0) != fingerprint) throw new InvalidOperationException("Request ID already used with different session command.");
                return Find(reader.GetString(1));
            }
        if (target is null) return null;
        using var remember = connection.CreateCommand();
        remember.CommandText = """
            INSERT INTO managed_session_commands(request_key,fingerprint,session_id) VALUES($key,$fingerprint,$id);
            """;
        remember.Parameters.AddWithValue("$key", key); remember.Parameters.AddWithValue("$fingerprint", fingerprint); remember.Parameters.AddWithValue("$id", target);
        remember.ExecuteNonQuery();
        return null;
    }
    private Entry? InputRetry(string requestId, string sessionId, string input)
    {
        Required(requestId, 256); var fingerprint = Hash(sessionId + "\n" + input);
        if (_inputs.TryGetValue(requestId, out var seen))
            return seen.Fingerprint == fingerprint ? Find(seen.SessionId) : throw new InvalidOperationException("Request ID already used with different session command.");
        return null;
    }
    private void RememberInput(string requestId, string sessionId, string input)
    {
        _inputs[requestId] = (Hash(sessionId + "\n" + input), sessionId); _inputOrder.Enqueue(requestId);
        if (_inputOrder.Count > RememberedInputs) _inputs.Remove(_inputOrder.Dequeue());
    }

    public async Task<IReadOnlyList<ManagedProviderInfo>> ListProvidersAsync(string ownerUserId, CancellationToken ct = default)
    {
        Owner(ownerUserId); await _gate.WaitAsync(ct);
        try { Owner(ownerUserId); return _providers.Values.Select(p => new ManagedProviderInfo(p.ProviderId, p.DisplayName, "pty", ResolveExecutable(p.Command) is not null)).ToArray(); }
        finally { _gate.Release(); }
    }
    public async Task<IReadOnlyList<ManagedSessionInfo>> ListAsync(string ownerUserId, CancellationToken ct = default)
    {
        Owner(ownerUserId); await _gate.WaitAsync(ct);
        try { Initialize(); return _entries.Values.Select(Snapshot).OrderByDescending(i => i.CreatedAtUtc).ToArray(); }
        finally { _gate.Release(); }
    }
    public async Task<ManagedSessionInfo?> GetAsync(string ownerUserId, string sessionId, CancellationToken ct = default)
    {
        Owner(ownerUserId); await _gate.WaitAsync(ct);
        try { Initialize(); return _entries.TryGetValue(sessionId, out var entry) ? Snapshot(entry) : null; }
        finally { _gate.Release(); }
    }
    public Task<ManagedSessionInfo> StartAsync(string ownerUserId, string providerId, string name, string requestId,
        int columns = 100, int rows = 30, CancellationToken ct = default, string? agentId = null, string? projectId = null, string? workspace = null)=>
        StartCoreAsync(ownerUserId,providerId,name,requestId,columns,rows,ct,nativeWorkspace:workspace is null?null:Folder(workspace),nativeTerms:workspace is null?null:new{workspace},agentId:agentId,projectId:projectId);
    public Task<ManagedSessionInfo> StartConnectionAsync(string ownerUserId, ManagedCliProvider command, string name, string requestId,
        int columns, int rows, string agentId, string projectId, CancellationToken ct = default) =>
        StartCoreAsync(ownerUserId, command.ProviderId, name, requestId, columns, rows, ct, command, nativeTerms: new { command.Command, command.Arguments }, agentId: agentId, projectId: projectId, connection: true);
    private static string Folder(string workspace)=>Path.IsPathFullyQualified(workspace)&&Directory.Exists(workspace)
        ?Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)):throw new ArgumentException("Use an existing absolute project folder.");

    public Task<ManagedSessionInfo> StartNativeAsync(string ownerUserId,NativeManagedLaunch purpose,string workspace,string? nativeId,string name,string requestId,int columns=100,int rows=30,CancellationToken ct=default,string? agentId=null,string? projectId=null)
    {
        Owner(ownerUserId);
        workspace=Folder(workspace);
        if(purpose is NativeManagedLaunch.CodexChatResume or NativeManagedLaunch.ClaudeChatResume or NativeManagedLaunch.AntigravityChatResume&&Guid.TryParse(nativeId,out var parsedId))nativeId=parsedId.ToString("D");
        var host=purpose switch {NativeManagedLaunch.CodexChatNew or NativeManagedLaunch.CodexChatResume=>"codex",
            NativeManagedLaunch.ClaudeChatNew or NativeManagedLaunch.ClaudeChatResume=>"claude",NativeManagedLaunch.AntigravityProjectNew or NativeManagedLaunch.AntigravityChatNew or NativeManagedLaunch.AntigravityChatResume=>"antigravity",_=>throw new ArgumentException("Unsupported native launch.")};
        var arguments=NativeArguments(purpose,nativeId,requestId);
        ManagedCliProvider provider;
        if(host=="antigravity")provider=new("antigravity","Antigravity","agy",arguments);
        else
        {
            if(!_providers.TryGetValue(host,out var configured))throw new ArgumentException("The native CLI provider is not configured.");
            provider=configured with {Arguments=configured.Arguments.Concat(arguments).ToArray()};
        }
        var resumeId=purpose is NativeManagedLaunch.CodexChatResume or NativeManagedLaunch.ClaudeChatResume or NativeManagedLaunch.AntigravityChatResume?nativeId:null;
        return StartCoreAsync(ownerUserId,host,name,requestId,columns,rows,ct,provider,workspace,new {purpose,workspace,nativeId},resumeId,agentId,projectId);
    }
    internal static IReadOnlyList<string> NativeArguments(NativeManagedLaunch purpose,string? nativeId,string? requestId=null)
    {
        var resume=purpose is NativeManagedLaunch.CodexChatResume or NativeManagedLaunch.ClaudeChatResume or NativeManagedLaunch.AntigravityChatResume;
        if(resume){if(!Guid.TryParse(nativeId,out var uuid))throw new ArgumentException("Use a verified native chat UUID.");nativeId=uuid.ToString("D");}
        else if(purpose==NativeManagedLaunch.AntigravityChatNew)
        {if(nativeId is not null&&(string.IsNullOrWhiteSpace(nativeId)||nativeId.Length>128||nativeId.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not ('-' or '_'))))throw new ArgumentException("Use a confirmed native project ID.");}
        else if(nativeId is not null)throw new ArgumentException("New launches cannot select an existing chat.");
        var marker = requestId?.StartsWith("host-project-", StringComparison.Ordinal) == true
            && Guid.TryParseExact(requestId[13..], "N", out var bindingId) ? $"Huddle setup {bindingId:N}. " : "";
        return purpose switch {NativeManagedLaunch.CodexChatNew or NativeManagedLaunch.ClaudeChatNew=>[],
            NativeManagedLaunch.CodexChatResume=>["resume",nativeId!],NativeManagedLaunch.ClaudeChatResume=>["--resume",nativeId!],
            NativeManagedLaunch.AntigravityProjectNew=>["--new-project","--prompt-interactive",marker+"This is the default Huddle project chat. Reply Ready and wait for an approved assignment."],
            NativeManagedLaunch.AntigravityChatNew=>nativeId is null?[]:["--project="+nativeId,"--prompt-interactive",marker.Length > 0
                ? marker+"This is the default Huddle project chat. Reply Ready and wait for an approved assignment."
                : "This is a new Huddle project chat. Reply Ready and wait for an approved assignment."],
            NativeManagedLaunch.AntigravityChatResume=>["--conversation="+nativeId],_=>throw new ArgumentException("Unsupported native launch.")};
    }
    private async Task<ManagedSessionInfo> StartCoreAsync(string ownerUserId,string providerId,string name,string requestId,
        int columns,int rows,CancellationToken ct,ManagedCliProvider? nativeProvider=null,string? nativeWorkspace=null,object? nativeTerms=null,string? resumeId=null,string? agentId=null,string? projectId=null,bool connection=false)
    {
        Owner(ownerUserId); Required(name, 100); Dimensions(columns, rows);
        await _gate.WaitAsync(ct);
        try
        {
            Owner(ownerUserId); Initialize();
            object terms = nativeTerms is null ? new { providerId, name, columns, rows } : new {providerId,name,columns,rows,nativeTerms};
            if (agentId is not null) Required(agentId, 64);
            if (projectId is not null) Required(projectId, 128);
            if (CommandRetry("start", requestId, terms) is { } retry)
                return agentId is null || retry.Info.AgentId is null || retry.Info.AgentId == agentId ? Snapshot(retry)
                    : throw new InvalidOperationException("Request ID already used for a terminal of another agent.");
            if(resumeId is not null&&_entries.Values.FirstOrDefault(e=>e.Info.ProviderId==providerId&&e.Info.NativeChatId==resumeId&&
                e.Info.Workspace.Equals(nativeWorkspace,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)&&Live(e.Info.State)) is {} existing)
            {CommandRetry("start",requestId,terms,existing.Info.SessionId);return Snapshot(existing);}
            var provider=nativeProvider;
            if (provider is null&&!_providers.TryGetValue(providerId, out provider)) throw new ArgumentException("Choose a configured provider ID.");
            if (_entries.Values.Count(e => Live(e.Info.State)) >= _maxLive) throw new InvalidOperationException("Live managed session limit reached.");
            var app = ResolveExecutable(provider!.Command) ?? throw new InvalidOperationException("Configured CLI executable is not installed.");
            var launchWorkspace=nativeWorkspace??_workspace;
            var entry = new Entry(new(Guid.NewGuid().ToString("N"), _owner, providerId, provider.DisplayName, name, launchWorkspace,
                ManagedSessionState.Starting, columns, rows, null, null, DateTimeOffset.UtcNow, null, 0, 0){NativeChatId=resumeId,AgentId=agentId,ProjectId=projectId});
            _entries.Add(entry.Info.SessionId, entry);
            try
            {
                Save(entry, "session.launch_requested");
                CommandRetry("start", requestId, terms, entry.Info.SessionId);
                var options = new PtyOptions { App = app, CommandLine = provider.Arguments.ToArray(), Cwd = launchWorkspace,
                    Name = "xterm-256color", Cols = columns, Rows = rows, Environment = connection ? OwnerEnvironment() : ChildEnvironment(agentId is null ? null : _agentEnvironment?.Invoke(providerId, agentId)),
                    UseAsyncIo = !OperatingSystem.IsLinux() || Environment.OSVersion.Version >= new Version(5, 3) };
                if (OperatingSystem.IsWindows() && (Path.GetExtension(app).Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetExtension(app).Equals(".bat", StringComparison.OrdinalIgnoreCase)))
                {
                    // npm wrappers are server-resolved commands. /d disables cmd AutoRun startup injection.
                    options.App = Path.Combine(Environment.SystemDirectory, "cmd.exe"); options.VerbatimCommandLine = true;
                    options.CommandLine = ["/d", "/s", "/c", "\"" + CmdArgument(app) + " " + string.Join(" ", provider.Arguments.Select(CmdArgument)) + "\""];
                }
                entry.Pty = await PtyProvider.SpawnAsync(options, ct);
                ct.ThrowIfCancellationRequested();
                lock (entry.Sync) entry.Info = entry.Info with { ProcessId = entry.Pty.Pid, State = ManagedSessionState.Running };
                Save(entry, "session.started");
                entry.Monitor = MonitorAsync(entry); Prune(); return Snapshot(entry);
            }
            catch
            {
                if (entry.Pty is not null) { Kill(entry.Pty); entry.Pty.Dispose(); }
                lock (entry.Sync) entry.Info = entry.Info with { State = ct.IsCancellationRequested ? ManagedSessionState.Stopped : ManagedSessionState.Failed, ExitedAtUtc = DateTimeOffset.UtcNow };
                Save(entry, "session.launch_failed"); entry.Finished.TrySetResult(); Prune(); throw;
            }
        }
        finally { _gate.Release(); }
    }

    private async Task MonitorAsync(Entry entry)
    {
        var terminal = entry.Pty!;
        var pump = Task.Run(async () =>
        {
            var bytes = new byte[8192]; var chars = new char[8192]; var decoder = Encoding.UTF8.GetDecoder();
            try
            {
                while (true)
                {
                    var count = await terminal.ReaderStream.ReadAsync(bytes);
                    if (count == 0) break;
                    var length = decoder.GetChars(bytes, 0, count, chars, 0);
                    lock (entry.Sync)
                    {
                        entry.Output.Append(chars, 0, length);
                        var excess = entry.Output.Length - _outputCapacity;
                        if (excess > 0)
                        {
                            if (excess < entry.Output.Length && char.IsLowSurrogate(entry.Output[excess])) excess++;
                            entry.Output.Remove(0, excess);
                        }
                        entry.Info = entry.Info with { NextCursor = entry.Info.NextCursor + length,
                            FirstCursor = entry.Info.NextCursor + length - entry.Output.Length };
                    }
                    Changed();
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        });
        try
        {
            await Task.Run(() => terminal.WaitForExit(Timeout.Infinite));
            if (await Task.WhenAny(pump, Task.Delay(1500)) != pump) terminal.Dispose();
            await pump;
            await _gate.WaitAsync();
            try
            {
                lock (entry.Sync) entry.Info = entry.Info with { State = entry.Info.State == ManagedSessionState.Stopping ? ManagedSessionState.Stopped : ManagedSessionState.Exited,
                    ExitCode = terminal.ExitCode, ExitedAtUtc = DateTimeOffset.UtcNow };
                Save(entry, "session.exited"); Prune();
            }
            finally { _gate.Release(); }
        }
        catch (Exception)
        {
            // Transport/audit faults are lifecycle metadata, never terminal text in operational logs.
            Kill(terminal);
            await _gate.WaitAsync();
            try
            {
                lock (entry.Sync) entry.Info = entry.Info with { State = ManagedSessionState.Failed, ExitedAtUtc = DateTimeOffset.UtcNow };
                Save(entry, "session.monitor_failed");
            }
            finally { _gate.Release(); }
        }
        finally { terminal.Dispose(); entry.Finished.TrySetResult(); }
    }

    public async Task<ManagedSessionOutput> ReadOutputAsync(string ownerUserId, string sessionId, long afterCursor = 0,
        int maxCharacters = 32768, CancellationToken ct = default)
    {
        Owner(ownerUserId);
        if (afterCursor < 0 || maxCharacters is < 1 or > 65536) throw new ArgumentException("Invalid terminal output cursor or batch size.");
        await _gate.WaitAsync(ct);
        try
        {
            Initialize(); var entry = Find(sessionId);
            if (afterCursor > Snapshot(entry).NextCursor) throw new ArgumentException("Cursor is ahead of terminal output.");
            return Read(entry, afterCursor, maxCharacters);
        }
        finally { _gate.Release(); }
    }
    private static ManagedSessionOutput Read(Entry entry, long afterCursor, int maxCharacters)
    {
        lock (entry.Sync)
        {
            // A viewer from before a restart can be ahead of this output. It starts again from what is retained.
            var restarted = afterCursor > entry.Info.NextCursor;
            var start = restarted ? entry.Info.FirstCursor : Math.Max(afterCursor, entry.Info.FirstCursor);
            var count = (int)Math.Min(maxCharacters, entry.Info.NextCursor - start);
            var offset = (int)(start - entry.Info.FirstCursor);
            if (count > 0 && offset + count < entry.Output.Length && char.IsHighSurrogate(entry.Output[offset + count - 1]))
                count = count == 1 ? 2 : count - 1;
            return new(entry.Info.SessionId, entry.Output.ToString(offset, count), start,
                start + count, restarted || afterCursor < entry.Info.FirstCursor, start + count < entry.Info.NextCursor, entry.Info.State);
        }
    }
    public async Task<IReadOnlyList<ManagedSessionOutput>> WaitForOutputAsync(string ownerUserId, IReadOnlyDictionary<string, ManagedSessionPosition> seen,
        TimeSpan wait, CancellationToken ct = default)
    {
        Owner(ownerUserId);
        var until = DateTimeOffset.UtcNow + wait;
        while (true)
        {
            // Taken before reading, so a change during the read is not missed.
            var changed = Volatile.Read(ref _changed).Task;
            var news = new List<ManagedSessionOutput>();
            await _gate.WaitAsync(ct);
            try
            {
                Owner(ownerUserId); Initialize();
                foreach (var (id, position) in seen)
                    if (_entries.TryGetValue(id, out var entry) && Snapshot(entry) is var info && (info.NextCursor != position.Cursor || info.State != position.State))
                        news.Add(Read(entry, Math.Max(0, position.Cursor), 32768));
            }
            finally { _gate.Release(); }
            var left = until - DateTimeOffset.UtcNow;
            if (news.Count > 0 || left <= TimeSpan.Zero) return news;
            try { await changed.WaitAsync(left, ct); } catch (TimeoutException) { }
        }
    }
    public async Task<ManagedSessionInfo> WriteInputAsync(string ownerUserId, string sessionId, string input, string requestId, CancellationToken ct = default)
    {
        Owner(ownerUserId); if (string.IsNullOrEmpty(input) || input.Length > 65536) throw new ArgumentException("Input must contain 1–65536 characters.");
        Entry entry; await _gate.WaitAsync(ct);
        try
        {
            Initialize(); if (InputRetry(requestId, sessionId, input) is { } retry) return Snapshot(retry);
            entry = Find(sessionId); if (entry.Info.State != ManagedSessionState.Running || entry.Pty is null) throw new InvalidOperationException("Session is not running.");
            ct.ThrowIfCancellationRequested();
            // Reserve before I/O: an uncertain request is never automatically replayed into a live agent.
            RememberInput(requestId, sessionId, input);
        }
        finally { _gate.Release(); }
        // A terminal that stops reading must never hold the manager lock against stop or shutdown.
        await entry.InputGate.WaitAsync(ct);
        try
        {
            if (Snapshot(entry).State != ManagedSessionState.Running) throw new InvalidOperationException("Session is not running.");
            async Task Write()
            {
                await entry.Pty!.WriterStream.WriteAsync(Encoding.UTF8.GetBytes(input), ct);
                await entry.Pty.WriterStream.FlushAsync(ct);
            }
            var write = Write();
            try { await write.WaitAsync(TimeSpan.FromSeconds(5), ct); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // Partial input has uncertain acceptance. Terminate rather than deliver it later or replay it.
                if (entry.Pty is not null) Kill(entry.Pty);
                _ = write.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
            return Snapshot(entry);
        }
        finally { entry.InputGate.Release(); }
    }
    public async Task<ManagedSessionInfo> ResizeAsync(string ownerUserId, string sessionId, int columns, int rows, CancellationToken ct = default)
    {
        Owner(ownerUserId); Dimensions(columns, rows); await _gate.WaitAsync(ct);
        try
        {
            Initialize(); var entry = Find(sessionId);
            if (entry.Info.State != ManagedSessionState.Running || entry.Pty is null) throw new InvalidOperationException("Session is not running.");
            entry.Pty.Resize(columns, rows); lock (entry.Sync) entry.Info = entry.Info with { Columns = columns, Rows = rows };
            Save(entry, "session.resized"); return Snapshot(entry);
        }
        finally { _gate.Release(); }
    }
    public async Task<ManagedSessionInfo> StopAsync(string ownerUserId, string sessionId, string requestId, CancellationToken ct = default)
    {
        Owner(ownerUserId); Entry entry; await _gate.WaitAsync(ct);
        try
        {
            Initialize(); var terms = new { sessionId };
            if (CommandRetry("stop", requestId, terms) is { } retry) return Snapshot(retry);
            entry = Find(sessionId); CommandRetry("stop", requestId, terms, sessionId);
            if (!Live(entry.Info.State)) return Snapshot(entry);
            lock (entry.Sync) entry.Info = entry.Info with { State = ManagedSessionState.Stopping };
            Save(entry, "session.stop_requested"); if (entry.Pty is not null) Kill(entry.Pty);
        }
        finally { _gate.Release(); }
        await entry.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10), ct); return Snapshot(entry);
    }
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync(); Entry[] live;
        try
        {
            if (_disposed) return; _disposed = true;
            live = _entries.Values.Where(e => Live(e.Info.State)).ToArray();
            foreach (var entry in live)
            {
                lock (entry.Sync) entry.Info = entry.Info with { State = ManagedSessionState.Stopping };
                Save(entry, "server.shutdown"); if (entry.Pty is not null) Kill(entry.Pty);
            }
        }
        finally { _gate.Release(); }
        foreach (var entry in live) await entry.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
    private static void Kill(IPtyConnection terminal)
    {
        try
        {
            if (!terminal.WaitForExit(0))
            {
                using var process = Process.GetProcessById(terminal.Pid);
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        try { terminal.Kill(); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
    public static string? ResolveExecutable(string command)
    {
        if (Path.IsPathFullyQualified(command)) return File.Exists(command) ? Path.GetFullPath(command) : null;
        if (command.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0) return null;
        var extensions = OperatingSystem.IsWindows() && Path.GetExtension(command).Length == 0 ? new[] { ".exe", ".com", ".cmd" } : new[] { "" };
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory.Trim('"'), command + extension);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
        return InstalledElsewhere(command);
    }
    /// <summary>Finds a tool that its installer or its own app keeps outside PATH.</summary>
    public static string? InstalledElsewhere(string command)
    {
        if (!OperatingSystem.IsWindows()) return null;
        string Folder(string variable, Environment.SpecialFolder folder) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } set ? set : Environment.GetFolderPath(folder);
        var profile = Folder("USERPROFILE", Environment.SpecialFolder.UserProfile);
        var local = Folder("LOCALAPPDATA", Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<string> { Path.Combine(profile, ".local", "bin", command + ".exe"), Path.Combine(local, "Microsoft", "WinGet", "Links", command + ".exe") };
        if (command.Equals("codex", StringComparison.OrdinalIgnoreCase))
            candidates.AddRange([Path.Combine(profile, ".codex", "plugins", ".plugin-appserver", "codex.exe"), Path.Combine(profile, ".codex", ".sandbox-bin", "codex.exe")]);
        // Google's installer puts agy here and does not always add it to PATH.
        if (command.Equals("agy", StringComparison.OrdinalIgnoreCase)) candidates.Add(Path.Combine(local, "agy", "bin", "agy.exe"));
        if (command.Equals("claude", StringComparison.OrdinalIgnoreCase)) candidates.AddRange(ClaudeAppCopies(Path.Combine(local, "Claude-Data")));
        return candidates.FirstOrDefault(File.Exists) is { } found ? Path.GetFullPath(found) : null;
    }
    // The Claude app brings its own claude command: claude_ID/claude-code/VERSION/BUILD/claude.exe. The newest version wins.
    internal static IEnumerable<string> ClaudeAppCopies(string root)
    {
        static string[] Folders(string parent)
        {
            try { return Directory.GetDirectories(parent); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        }
        return Folders(root).SelectMany(account => Folders(Path.Combine(account, "claude-code")))
            .Select(folder => (Folder: folder, Version: Version.TryParse(Path.GetFileName(folder), out var version) ? version : null))
            .Where(copy => copy.Version is not null).OrderByDescending(copy => copy.Version)
            .SelectMany(copy => Folders(copy.Folder)).Select(build => Path.Combine(build, "claude.exe"));
    }
    // The node's own secrets never reach a terminal. A chosen agent is told its own name only.
    internal static Dictionary<string, string> ChildEnvironment(IReadOnlyDictionary<string, string>? agentEnvironment)
    {
        var environment = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
            environment[(string)variable.Key] = TerminalCommand.IsAllowed((string)variable.Key) ? variable.Value?.ToString() ?? "" : "";
        environment["TERM"] = "xterm-256color"; environment["COLORTERM"] = "truecolor";
        foreach (var (key, value) in agentEnvironment ?? new Dictionary<string, string>()) environment[key] = value;
        return environment;
    }
    private static Dictionary<string, string> OwnerEnvironment()
    {
        var environment = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
            environment[(string)variable.Key] = ((string)variable.Key).StartsWith("LLM_HUDDLE_", StringComparison.OrdinalIgnoreCase) ? "" : variable.Value?.ToString() ?? "";
        environment["TERM"] = "xterm-256color"; environment["COLORTERM"] = "truecolor";
        return environment;
    }
    private static string CmdArgument(string argument)
    {
        if (argument.IndexOfAny(['"', '%', '!', '\r', '\n']) >= 0) throw new ArgumentException("Configured batch-wrapper arguments contain unsupported shell expansion.");
        return "\"" + argument + "\"";
    }
    private static bool Live(ManagedSessionState state) => state is ManagedSessionState.Starting or ManagedSessionState.Running or ManagedSessionState.Stopping;
    private static string Required(string value, int maximum)
    { if (string.IsNullOrWhiteSpace(value) || value.Length > maximum || value.Any(char.IsControl)) throw new ArgumentException("Invalid managed session identifier or name."); return value; }
    private static void Dimensions(int columns, int rows)
    { if (columns is < 20 or > 400 || rows is < 5 or > 200) throw new ArgumentException("Terminal size must be 20–400 columns and 5–200 rows."); }
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
