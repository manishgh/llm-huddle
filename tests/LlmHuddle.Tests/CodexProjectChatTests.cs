using System.Text.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;

namespace LlmHuddle.Tests;

/// <summary>Codex answers in chats of its own project, where the Codex app shows them.</summary>
public sealed class CodexProjectChatTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "huddle-codex-chats-" + Guid.NewGuid().ToString("N"))).FullName;
    private static string Id() => Guid.NewGuid().ToString("D");
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private sealed class Chats : IProjectChats
    {
        public string? Next { get; set; }
        public int Opened { get; private set; }
        public int Copied { get; private set; }
        public Task<string?> OpenAsync(NativeDispatchScope scope, NativeDestination d, CancellationToken ct) { Opened++; return Task.FromResult(Next); }
        public Task<string?> CopyAsync(NativeDispatchScope scope, NativeDestination d, CancellationToken ct) { Copied++; return Task.FromResult(Next); }
    }

    private InstalledCliNativeAdapter Codex(Chats chats) => new("codex", PtyManagedSessionManager.ResolveExecutable("dotnet"), _root,
        [typeof(FixtureAnchor).Assembly.Location, "--codex-chat-fixture", Path.Combine(_root, "turns.log")], projectChats: chats);
    private JsonElement[] Turns() => File.ReadAllLines(Path.Combine(_root, "turns.log")).Select(l => JsonSerializer.Deserialize<JsonElement>(l)).ToArray();

    private async Task<(PlanningHuddleStore Plans, NativeDestinationStore Destinations, NativeDestinationService Service, PlanningHuddle General)> Room(Chats chats)
    {
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var destinations = new NativeDestinationStore(Path.Combine(_root, "destinations.db"));
        destinations.SetProjectWorkingFolder("project", _root);
        var agents = TestAgents.Create();
        var now = DateTimeOffset.UtcNow;
        await agents.UpsertAgentAsync(new("codex", "Codex", ModelFamily.CodexGpt, "fixture", BillingMode.SubscriptionCli, _root, now, now));
        return (plans, destinations, new(destinations, plans, agents, new WorkspaceConfig { ResolvedWorkspaceRoot = _root }, [Codex(chats)]), plans.EnsureDefaultThread("project", ["codex"]));
    }

    private async Task<NativeDelivery> Ask((PlanningHuddleStore Plans, NativeDestinationStore Destinations, NativeDestinationService Service, PlanningHuddle General) room, string text)
    {
        room.Plans.OwnerMessage("project", room.General.HuddleId, text, Id());
        for (var i = 0; i < 5; i++) await room.Service.RunOnce(CancellationToken.None);
        return room.Destinations.History("project", room.General.HuddleId).MaxBy(t => t.TargetSequence)!;
    }

    [Fact]
    public async Task AThreadStartsInItsProjectChatAndStaysThere()
    {
        var chats = new Chats { Next = Id() };
        var room = await Room(chats);
        var first = await Ask(room, "First question");
        Assert.Equal(("completed", chats.Next), (first.Status, first.NativeId));
        Assert.Equal(chats.Next, (await Ask(room, "Second question")).NativeId);
        Assert.Equal(1, chats.Opened);
        var turns = Turns();
        Assert.All(turns, t => Assert.Equal(chats.Next, t.GetProperty("resumed").GetString()));
        // The prepared chat is empty, so the first turn still brings the rules.
        Assert.Contains("You are \"codex\"", turns[0].GetProperty("prompt").GetString());
        Assert.DoesNotContain("You are \"codex\"", turns[1].GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task AHiddenChatIsReplacedOnceAndTheNewOneReadsTheWholeThread()
    {
        var chats = new Chats();
        var room = await Room(chats);
        var hidden = (await Ask(room, "The code name is Heron")).NativeId!;
        File.WriteAllText(Path.Combine(_root, $"rollout-{hidden}.jsonl"), """{"type":"session_meta","payload":{"source":"exec"}}""");
        // Codex refuses for now: the old chat goes on.
        Assert.Equal(hidden, (await Ask(room, "Still there?")).NativeId);
        chats.Next = Id();
        File.WriteAllText(Path.Combine(_root, $"rollout-{chats.Next}.jsonl"), """{"type":"session_meta","payload":{"source":"vscode"}}""");
        Assert.Equal(chats.Next, (await Ask(room, "And now?")).NativeId);
        Assert.Contains("Heron", Turns()[^1].GetProperty("prompt").GetString());
        var opened = chats.Opened;
        Assert.Equal(chats.Next, (await Ask(room, "Again?")).NativeId);
        Assert.Equal(opened, chats.Opened);
        Assert.DoesNotContain("Heron", Turns()[^1].GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task AChatThatIsOpenInTheCodexAppGoesOnInACopy()
    {
        var chats = new Chats { Next = Id() };
        var room = await Room(chats);
        var original = (await Ask(room, "First question")).NativeId!;
        File.WriteAllText(Path.Combine(_root, "open-" + original), "");
        chats.Next = null;
        var refused = await Ask(room, "Second question");
        Assert.Equal(("failed", original), (refused.Status, refused.NativeId));
        Assert.Contains("open in the Codex app", refused.Detail);
        chats.Next = Id();
        var copied = await Ask(room, "Third question");
        Assert.Equal(("completed", chats.Next), (copied.Status, copied.NativeId));
        Assert.Equal(2, chats.Copied);
        // A chat the owner chose for work is never replaced by a copy.
        var work = await Codex(chats).DispatchAsync(new("project", "work", "codex", 1), new("codex", "codex", "existing", original, _root, "ready", ""), "Go", CancellationToken.None);
        Assert.False(work.Success);
        Assert.Equal(2, chats.Copied);
    }

    private static async Task<(string Id, string[] Methods, JsonElement[] Calls)> Talk(Func<CodexConnection, Task<string>> work, params object?[] results)
    {
        var lines = results.Select((r, i) => r is null ? JsonSerializer.Serialize(new { id = i + 1, error = new { message = "no" } }) : JsonSerializer.Serialize(new { id = i + 1, result = r }));
        using var sent = new StringWriter();
        var id = await work(new(new StringReader(string.Join('\n', lines)), sent, CancellationToken.None));
        var calls = sent.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(l => JsonSerializer.Deserialize<JsonElement>(l)).Where(c => c.TryGetProperty("id", out _)).ToArray();
        return (id, calls.Select(c => c.GetProperty("method").GetString()!).ToArray(), calls);
    }

    [Fact]
    public async Task GeneralUsesTheDefaultChatAndOtherThreadsGetTheirOwnInTheSameProject()
    {
        string standard = Id(), other = Id();
        object Chat(string id) => new { thread = new { id, projectId = "p" } };
        var general = await Talk(c => CodexProjectChats.OpenAsync(c, "p", _root, "General", standard), new { }, Chat(standard));
        Assert.Equal(standard, general.Id);
        Assert.Equal(["initialize", "thread/read"], general.Methods);
        var topic = await Talk(c => CodexProjectChats.OpenAsync(c, "p", _root, "Database", null), new { }, Chat(other), new { });
        Assert.Equal(other, topic.Id);
        Assert.Equal(["initialize", "thread/start", "thread/name/set"], topic.Methods);
        Assert.Equal("p", topic.Calls[1].GetProperty("params").GetProperty("projectId").GetString());
        Assert.Equal("Database", topic.Calls[2].GetProperty("params").GetProperty("name").GetString());
        // The owner deleted the default chat in Codex.
        Assert.Equal(other, (await Talk(c => CodexProjectChats.OpenAsync(c, "p", _root, "General", standard), new { }, null, Chat(other), new { })).Id);

        var copy = await Talk(c => CodexProjectChats.CopyAsync(c, "p", _root, "General", standard, isFirstTurn: false), new { }, Chat(other), new { });
        Assert.Equal(["initialize", "thread/fork", "thread/name/set"], copy.Methods);
        Assert.Equal(other, copy.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Talk(c => CodexProjectChats.CopyAsync(c, "p", _root, "General", standard, isFirstTurn: false), new { }, null));
        Assert.Equal(other, (await Talk(c => CodexProjectChats.CopyAsync(c, "p", _root, "General", standard, isFirstTurn: true), new { }, null, Chat(other), new { })).Id);
    }
}
