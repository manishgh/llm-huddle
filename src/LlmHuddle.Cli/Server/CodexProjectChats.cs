using System.Text.Json;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

internal interface IProjectChats
{
    /// <summary>The chat for a new turn, or null when this Huddle project has no Codex project or Codex refuses. The turn then starts its own chat.</summary>
    Task<string?> OpenAsync(NativeDispatchScope scope, NativeDestination d, CancellationToken ct);
    /// <summary>A copy of the chat in <paramref name="d"/>, used while the owner has the chat open in the Codex app. Null when Codex refuses.</summary>
    Task<string?> CopyAsync(NativeDispatchScope scope, NativeDestination d, CancellationToken ct);
}

/// <summary>Gives every Huddle thread its own chat in the Codex project of the Huddle project. The General thread uses the project's default chat.
/// "codex exec" cannot do this by itself: the chats it creates belong to no project, and the Codex app hides them.</summary>
internal sealed class CodexProjectChats(HostProjectStore projects, PlanningHuddleStore plans, Func<string?> executable) : IProjectChats
{
    private const int MaxName = 80;

    public Task<string?> OpenAsync(NativeDispatchScope scope, NativeDestination d, CancellationToken ct) => ConnectAsync(scope, d, (connection, binding, name) =>
    {
        // A second Codex agent in the same thread needs a chat of its own.
        var isDefault = scope.Chat && d.AgentId == "codex" && plans.FindDefaultThread(scope.ProjectId)?.HuddleId == scope.HuddleId;
        return OpenAsync(connection, binding.NativeProjectId!, d.SessionFolder, name, isDefault ? binding.DefaultThreadId : null);
    }, ct);

    public Task<string?> CopyAsync(NativeDispatchScope scope, NativeDestination d, CancellationToken ct) => ConnectAsync(scope, d, (connection, binding, name) =>
        CopyAsync(connection, binding.NativeProjectId!, d.SessionFolder, name, d.NativeId!, isFirstTurn: scope.StartIn is not null), ct);

    private async Task<string?> ConnectAsync(NativeDispatchScope scope, NativeDestination d, Func<CodexConnection, HostProjectBinding, string, Task<string>> work, CancellationToken ct)
    {
        if (projects.List(scope.ProjectId).FirstOrDefault(b => b.Host == "codex") is not { NativeProjectId: not null } binding ||
            executable() is not { } codex || plans.Get(scope.ProjectId, scope.HuddleId)?.Huddle is not { } thread) return null;
        var name = thread.IsChat ? thread.Title ?? thread.Goal : "Plan: " + thread.Goal;
        if (d.AgentId != "codex") name += " (" + d.AgentId + ")";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            return await CodexConnection.RunAsync(codex, d.SessionFolder,
                connection => work(connection, binding, ShortName(name)), timeout.Token);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or JsonException or KeyNotFoundException or FormatException or System.ComponentModel.Win32Exception
            || e is OperationCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    internal static async Task<string> OpenAsync(CodexConnection connection, string project, string folder, string name, string? defaultChat)
    {
        await connection.InitializeAsync();
        if (defaultChat is not null)
            try
            {
                var chat = (await connection.CallAsync("thread/read", new { threadId = defaultChat, includeTurns = false })).GetProperty("thread");
                if (chat.GetProperty("id").GetGuid() == Guid.Parse(defaultChat)) return defaultChat;
            }
            catch (InvalidOperationException) { /* The owner deleted it in Codex. A new one takes its place. */ }
        return await connection.StartChatAsync(project, folder, name);
    }

    internal static async Task<string> CopyAsync(CodexConnection connection, string projectId, string folder, string name, string original, bool isFirstTurn)
    {
        await connection.InitializeAsync();
        name += " (continued)";
        string threadId;
        try { threadId = (await connection.CallAsync("thread/fork", new { threadId = original, cwd = folder, projectId })).GetProperty("thread").GetProperty("id").GetGuid().ToString(); }
        // Nothing is lost with an empty chat: the first turn brings the whole thread along.
        catch (InvalidOperationException) when (isFirstTurn) { return await connection.StartChatAsync(projectId, folder, name); }
        await connection.CallAsync("thread/name/set", new { threadId, name });
        return threadId;
    }

    private static string ShortName(string name)
    {
        name = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return name.Length <= MaxName ? name : name[..(char.IsHighSurrogate(name[MaxName - 2]) ? MaxName - 2 : MaxName - 1)] + "…";
    }
}
