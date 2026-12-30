using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

/// <summary>Claude answers in the General thread in the first chat of the project, the one that was opened in the Claude app.
/// Chats that "claude --print" starts by itself are hidden there. Other threads and approved work still use chats of their own.</summary>
internal sealed class ClaudeProjectChats(HostProjectStore projects, PlanningHuddleStore plans, string sessionRoot) : IProjectChats
{
    public Task<string?> OpenAsync(NativeDispatchScope scope, NativeDestination d, CancellationToken ct) => Task.FromResult(
        // A second Claude agent needs a chat of its own.
        scope.Chat && d.AgentId == "claude" && plans.FindDefaultThread(scope.ProjectId)?.HuddleId == scope.HuddleId &&
        projects.List(scope.ProjectId).FirstOrDefault(b => b.Host == "claude") is { DefaultThreadId: { } chat } binding &&
        NativeDestinationService.SameFolder(binding.WorkspacePath, d.SessionFolder) &&
        Directory.Exists(sessionRoot) && Directory.EnumerateDirectories(sessionRoot).Any(folder => File.Exists(Path.Combine(folder, chat + ".jsonl"))) ? chat : null);

    public Task<string?> CopyAsync(NativeDispatchScope scope, NativeDestination d, CancellationToken ct) => Task.FromResult<string?>(null);
}
