using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;
using System.Text.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Tests;

/// <summary>Chats the owner already has can join a project. Each agent continues from a copy; the original is never written to.</summary>
public sealed class ExistingSessionTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "existing-sessions-" + Guid.NewGuid().ToString("N"))).FullName;
    private readonly string _api, _web;
    private static string Id() => Guid.NewGuid().ToString("D");
    public ExistingSessionTests()
    {
        _api = Directory.CreateDirectory(Path.Combine(_root, "api")).FullName;
        _web = Directory.CreateDirectory(Path.Combine(_root, "web")).FullName;
    }
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private string Home(string tool) => Path.Combine(_root, tool);
    private ExistingSessionCatalog Catalog(params string[] installed) => new(Home("codex"), Home("claude"), Home("gemini"), installed.Contains);
    private static string Write(string path, params object[] lines)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join('\n', lines.Select(l => l as string ?? JsonSerializer.Serialize(l))) + "\n");
        return path;
    }
    private string CodexFile(string folder, object source, params object[] more)
    {
        var id = Id();
        Write(Path.Combine(Home("codex"), "sessions", "2026", $"rollout-{id}.jsonl"),
            [new { type = "session_meta", payload = new { id, cwd = folder, source, thread_name = "Codex chat" } }, .. more]);
        return id;
    }
    private string ClaudeFile(string folder, string entrypoint, string first)
    {
        var id = Id();
        Write(Path.Combine(Home("claude"), "projects", "x", id + ".jsonl"), "not json",
            new { type = "user", cwd = folder, sessionId = id, entrypoint, message = new { role = "user", content = first } });
        return id;
    }

    [Fact]
    public void ChatsOfEveryToolAreListedWithoutScriptedRunsAndSubAgents()
    {
        var working = CodexFile(_api, "vscode", new { type = "event_msg", payload = new { type = "task_started" } });
        CodexFile(_api, "exec");
        CodexFile(_api, new { subagent = "review" });
        var gone = CodexFile(Path.Combine(_root, "deleted"), "cli", new { type = "event_msg", payload = new { type = "task_started" } }, new { type = "event_msg", payload = new { type = "task_complete" } });
        var claude = ClaudeFile(_web, "cli", "Build the   checkout page\n" + new string('x', 300));
        ClaudeFile(_web, "sdk-cli", "Scripted");
        Write(Path.Combine(Home("claude"), "sessions", "1.json"), new { pid = Environment.ProcessId, sessionId = claude, status = "idle" });
        var gemini = Id();
        Write(Path.Combine(Home("gemini"), "tmp", "web", ".project_root"), _web);
        var geminiFile = Write(Path.Combine(Home("gemini"), "tmp", "web", "chats", "session-1.jsonl"), new { sessionId = gemini, projectHash = "x", kind = "main" }, new { summary = "Gemini chat" });
        Write(Path.Combine(Home("gemini"), "tmp", "web", "chats", "session-2.jsonl"), new { sessionId = Id(), projectHash = "x", kind = "subagent" });
        var antigravity = Id();
        Directory.CreateDirectory(Path.Combine(Home("gemini"), "antigravity"));
        Execute(Path.Combine(Home("gemini"), "antigravity", "conversation_summaries.db"), $$"""
            CREATE TABLE conversation_summaries(conversation_id,title,preview,last_modified_time,workspace_uris,status,not_fully_idle,nesting_depth,parent_conversation_id,killed);
            INSERT INTO conversation_summaries VALUES('{{antigravity}}','Design','','2026-12-20 10:00:00+00:00','["{{new Uri(_web).AbsoluteUri}}"]','CASCADE_RUN_STATUS_IDLE',0,0,'',0);
            INSERT INTO conversation_summaries VALUES('{{Id()}}','Child','','2026-12-20 10:00:00+00:00','["{{new Uri(_web).AbsoluteUri}}"]','',0,1,'x',0);
            """);

        var items = Catalog("codex", "claude", "gemini").List().ToDictionary(s => s.SessionId);
        Assert.Equal(new[] { working, gone, claude, gemini, antigravity }.Order(), items.Keys.Order());
        Assert.True(items[working] is { Status: "working", Problem: null, Title: "Codex chat" } && items[working].Folder == _api);
        Assert.Equal(("idle", "Its folder no longer exists."), (items[gone].Status, items[gone].Problem));
        Assert.True(items[claude] is { Status: "open", Problem: null } && items[claude].Title.StartsWith("Build the checkout page xx", StringComparison.Ordinal) && items[claude].Title.Length <= 120);
        Assert.Equal("Gemini chat", items[gemini].Title);
        Assert.Equal(geminiFile, Catalog().GeminiFile(gemini));
        Assert.NotNull(items[antigravity].Problem);
        Assert.Equal(_web, items[antigravity].Folder, ignoreCase: OperatingSystem.IsWindows());
        Assert.All(Catalog().List(), s => Assert.NotNull(s.Problem));
        Assert.Empty(new ExistingSessionCatalog(Home("none"), Home("none"), Home("none"), _ => true).List());

        // Codex's own index wins over its files.
        var indexed = Id();
        Execute(Path.Combine(Home("codex"), "state_5.sqlite"), $"""
            CREATE TABLE threads(id,rollout_path,updated_at,source,cwd,title,archived,first_user_message);
            INSERT INTO threads VALUES('{indexed}','',{DateTimeOffset.UtcNow.ToUnixTimeSeconds()},'cli','{_api}','Indexed',0,'');
            INSERT INTO threads VALUES('{Id()}','',1,'cli','{_api}','Archived',1,'');
            """);
        Assert.Equal("Indexed", Assert.Single(Catalog("codex").List(), s => s.Host == "codex").Title);
    }

    private static void Execute(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void ALinkedChatStartsAsACopyAndThenContinuesItself()
    {
        var chat = new NativeDispatchScope("p", "h", "a", 1, Chat: true);
        NativeDestination First(string host) => new("a", host, "new", null, _root, "ready", "") { ForkFrom = "source" };
        string Command(string host, NativeDestination d) => string.Join(' ', new InstalledCliNativeAdapter(host, "fixture", _root, sessionFile: id => id + ".json").Arguments(d, "TEXT", chat));
        var unused = string.Concat(InstalledCliNativeAdapter.UnusedInChat.Select(f => $" -c features.{f}=false"));
        Assert.Equal($"exec --sandbox read-only --skip-git-repo-check{unused} fork source --json -", Command("codex", First("codex")));
        Assert.Contains("--resume source --fork-session --session-id ", Command("claude", First("claude")));
        Assert.Contains("--session-file source.json", Command("gemini", First("gemini")));
        Assert.DoesNotContain("--session-id", Command("gemini", First("gemini")));
        foreach (var host in new[] { "codex", "claude", "gemini" })
        {
            var later = Command(host, First(host) with { NativeId = "copy" });
            Assert.Contains("resume copy", later);
            Assert.DoesNotContain("source", later);
        }
        Assert.Throws<InvalidOperationException>(() => new InstalledCliNativeAdapter("gemini", "fixture", _root).Arguments(First("gemini"), "TEXT", chat));
    }

    [Fact]
    public async Task AToolThatDidNotCopyTheChatFails()
    {
        const string fixtureId = "561b3716-d644-4d06-b4cc-a152f3a2968b";
        var adapter = new InstalledCliNativeAdapter("codex", PtyManagedSessionManager.ResolveExecutable("dotnet"), _root,
            [typeof(FixtureAnchor).Assembly.Location, "--native-destination-fixture", Path.Combine(_root, "call.json")]);
        Task<NativeDispatchResult> Run(string source) => adapter.DispatchAsync(new("p", "h", "a", 1, Chat: true),
            new("a", "codex", "new", null, _root, "ready", "") { ForkFrom = source }, "Hello", CancellationToken.None);
        Assert.True(await Run(Id()) is { Success: true, NativeId: fixtureId });
        Assert.True(await Run(fixtureId) is { Success: false, NativeId: null });
    }

    private sealed class Agent(string host, ModelFamily family) : INativeHostAdapter
    {
        public List<(NativeDestination Destination, string Prompt)> Turns { get; } = [];
        public Func<string, string?> Answer { get; set; } = _ => "Summary";
        public NativeHostInfo Info => new(host, host, true, true, true, "Fixture", true);
        public ModelFamily Family => family;
        public bool VerifyExisting(string nativeId, string workspace) => true;
        public Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope, NativeDestination destination, string instruction, CancellationToken ct)
        {
            lock (Turns) Turns.Add((destination, instruction));
            return Task.FromResult(Answer(instruction) is { } answer ? new NativeDispatchResult(true, destination.NativeId ?? Id(), "Done", answer) : new(false, null, "Failed"));
        }
    }

    [Fact]
    public async Task LinkedAgentsSummarizeTheirChatsAndThenAllReceiveTheCommonPrompt()
    {
        var (one, two, three) = (CodexFile(_api, "cli"), CodexFile(_web, "cli"), ClaudeFile(_api, "cli", "Hi"));
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var destinations = new NativeDestinationStore(Path.Combine(_root, "destinations.db"));
        var config = new WorkspaceConfig { ResolvedWorkspaceRoot = _root };
        var agents = TestAgents.Create();
        var (codex, claude) = (new Agent("codex", ModelFamily.CodexGpt), new Agent("claude", ModelFamily.Claude) { Answer = _ => null });
        var service = new NativeDestinationService(destinations, plans, agents, config, [codex, claude]);
        var team = new ProjectTeam(service, destinations, plans, new ProjectPlanningConnectionStore(Path.Combine(_root, "connections.db")), agents, config);
        var links = new SessionLinks(Catalog("codex", "claude"), team, service, destinations, plans);
        async Task Settle() { for (var i = 0; i < 12; i++) await service.RunOnce(CancellationToken.None); }

        await Assert.ThrowsAsync<ArgumentException>(() => links.LinkAsync("project", new([new("codex", Id())], Id()), default));
        Assert.Null(plans.FindDefaultThread("project"));

        var request = new LinkSessions([new("codex", one), new("codex", two), new("claude", three)], Id(), "Agree on the API", AllowWorkspaceEdits: true);
        var linked = await links.LinkAsync("project", request, default);
        Assert.Equal(["codex", "codex-2", "claude"], linked.Sessions.Select(s => s.AgentId));
        Assert.Equal(_api, destinations.GetProjectWorkingFolder("project"));
        Assert.True(linked.PromptWaiting);
        await Settle();

        PlanningHuddleEvent[] Messages() => plans.Get("project", linked.DefaultThreadId)!.Events.Where(e => e.Kind is "owner.message" or "work.native_reply").ToArray();
        // Claude fails every time and does not hold the prompt back.
        Assert.Equal(["owner.message", "work.native_reply", "work.native_reply", "owner.message", "work.native_reply", "work.native_reply"], Messages().Select(e => e.Kind));
        Assert.Equal("Agree on the API", Messages()[3].Message);
        Assert.Equal(2, claude.Turns.Count);
        var first = codex.Turns.Where(t => t.Destination.NativeId is null).ToArray();
        Assert.Equal(new[] { (one, _api), (two, _web) }.Order(), first.Select(t => (t.Destination.ForkFrom!, t.Destination.WorkspacePath)).Order());
        Assert.All(first, t => { Assert.Contains("copy of your earlier chat", t.Prompt); Assert.False(t.Destination.AllowWorkspaceEdits); });
        Assert.All(codex.Turns.Where(t => t.Destination.NativeId is not null), t => { Assert.Contains("Agree on the API", t.Prompt); Assert.Contains("Summary", t.Prompt); });

        // Repeating the request, or linking the same chat again, adds nothing.
        await links.LinkAsync("project", request, default);
        await Settle();
        Assert.Equal(6, Messages().Length);
        var again = await links.LinkAsync("project", new([new("codex", two)], Id(), ShareSummaries: false), default);
        Assert.Equal("codex-2", Assert.Single(again.Sessions).AgentId);
        Assert.Equal(3, plans.FindDefaultThread("project")!.Participants.Count);

        // A work thread also starts from the copy, with the edit permission the owner chose.
        Assert.All(destinations.ListProjectDestinations("project"), d => Assert.True(d is { ForkFrom: not null, AllowWorkspaceEdits: true }));
    }
}
