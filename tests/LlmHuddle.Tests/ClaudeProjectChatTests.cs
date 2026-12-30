using LlmHuddle.Cli.Server;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Tests;

/// <summary>Claude answers in General in the project's first chat, because its app hides the chats of scripted turns.</summary>
public sealed class ClaudeProjectChatTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("huddle-claude-chats-").FullName;
    private static string Id() => Guid.NewGuid().ToString("D");
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    [Fact]
    public async Task OnlyTheGeneralThreadUsesTheFirstChatAndOnlyWhileItExists()
    {
        var projects = new HostProjectStore(Path.Combine(_root, "hosts.db"));
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var sessions = Path.Combine(_root, "sessions");
        var general = plans.EnsureDefaultThread("p", ["claude"]);
        var other = plans.CreateChat("p", "Topic", ["claude"], Id());
        var chats = new ClaudeProjectChats(projects, plans, sessions);
        var destination = new NativeDestination("claude", "claude", "new", null, _root, "ready", "");
        Task<string?> Open(string thread, bool chat = true, string agent = "claude", string? folder = null) =>
            chats.OpenAsync(new("p", thread, agent, 1, Chat: chat), destination with { AgentId = agent, WorkspacePath = folder ?? _root }, default);

        Assert.Null(await Open(general.HuddleId));
        var chat = Id();
        projects.Complete(projects.Begin("p", "claude", "native", _root, Id()), "confirmed", "Ready", defaultThreadId: chat);
        Assert.Null(await Open(general.HuddleId));

        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(sessions, "folder")).FullName, chat + ".jsonl");
        File.WriteAllText(file, "{}");
        Assert.Equal(chat, await Open(general.HuddleId));
        Assert.Null(await Open(other.HuddleId));
        Assert.Null(await Open(general.HuddleId, chat: false));
        Assert.Null(await Open(general.HuddleId, agent: "claude-2"));
        Assert.Null(await Open(general.HuddleId, folder: sessions));
    }
}
