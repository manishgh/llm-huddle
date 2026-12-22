namespace LlmHuddle.Core.ManagedSessions;

public enum ManagedSessionState { Starting, Running, Stopping, Exited, Stopped, Failed, Interrupted }
public enum NativeManagedLaunch { CodexChatNew, CodexChatResume, ClaudeChatNew, ClaudeChatResume, AntigravityProjectNew, AntigravityChatNew, AntigravityChatResume }
public sealed record ManagedCliProvider(string ProviderId, string DisplayName, string Command, IReadOnlyList<string> Arguments);
public sealed record ManagedProviderInfo(string ProviderId, string DisplayName, string Transport, bool Available);
public sealed record ManagedSessionInfo(string SessionId, string OwnerUserId, string ProviderId, string ProviderName,
    string Name, string Workspace, ManagedSessionState State, int Columns, int Rows, int? ProcessId, int? ExitCode,
    DateTimeOffset CreatedAtUtc, DateTimeOffset? ExitedAtUtc, long FirstCursor, long NextCursor)
{
    public string? NativeChatId {get;init;}
    /// <summary>Agent whose Huddle credential this terminal received, when one was chosen.</summary>
    public string? AgentId {get;init;}
    /// <summary>Huddle project this terminal was opened for.</summary>
    public string? ProjectId {get;init;}
}
public sealed record ManagedSessionOutput(string SessionId, string Text, long FirstCursor, long NextCursor,
    bool Truncated, bool HasMore, ManagedSessionState State);
/// <summary>What a viewer has already received from one terminal. A null state asks for the current state at once.</summary>
public sealed record ManagedSessionPosition(long Cursor, ManagedSessionState? State = null);

/// <summary>Owner-scoped live PTY processes. Input is terminal input, including explicit Enter/control keys;
/// accepting input does not assert a completed model turn. An ended process is never relaunched.</summary>
public interface IManagedSessionManager : IAsyncDisposable
{
    Task<IReadOnlyList<ManagedProviderInfo>> ListProvidersAsync(string ownerUserId, CancellationToken ct = default);
    Task<IReadOnlyList<ManagedSessionInfo>> ListAsync(string ownerUserId, CancellationToken ct = default);
    Task<ManagedSessionInfo> StartAsync(string ownerUserId, string providerId, string name, string requestId,
        int columns = 100, int rows = 30, CancellationToken ct = default, string? agentId = null, string? projectId = null, string? workspace = null);
    Task<ManagedSessionInfo> StartNativeAsync(string ownerUserId,NativeManagedLaunch purpose,string workspace,string? nativeId,
        string name,string requestId,int columns=100,int rows=30,CancellationToken ct=default,string? agentId=null,string? projectId=null)=>
        throw new NotSupportedException("This managed session provider does not support native chat launch.");
    /// <summary>Starts a connection to an agent on another computer. The command comes from the node, never from a request. It keeps the owner's
    /// environment, because ssh and kubectl need their agents and settings, but gets no Huddle credential here.</summary>
    Task<ManagedSessionInfo> StartConnectionAsync(string ownerUserId, ManagedCliProvider command, string name, string requestId,
        int columns, int rows, string agentId, string projectId, CancellationToken ct = default) => throw new NotSupportedException("This terminal provider starts no connections.");
    Task<ManagedSessionInfo?> GetAsync(string ownerUserId, string sessionId, CancellationToken ct = default);
    Task<ManagedSessionOutput> ReadOutputAsync(string ownerUserId, string sessionId, long afterCursor = 0,
        int maxCharacters = 32768, CancellationToken ct = default);
    /// <summary>Returns the new output or state of the given terminals as soon as there is any. Empty after <paramref name="wait"/>.</summary>
    Task<IReadOnlyList<ManagedSessionOutput>> WaitForOutputAsync(string ownerUserId, IReadOnlyDictionary<string, ManagedSessionPosition> seen,
        TimeSpan wait, CancellationToken ct = default) => throw new NotSupportedException("This terminal provider has no live output.");
    Task<ManagedSessionInfo> WriteInputAsync(string ownerUserId, string sessionId, string input, string requestId, CancellationToken ct = default);
    Task<ManagedSessionInfo> ResizeAsync(string ownerUserId, string sessionId, int columns, int rows, CancellationToken ct = default);
    Task<ManagedSessionInfo> StopAsync(string ownerUserId, string sessionId, string requestId, CancellationToken ct = default);
}
