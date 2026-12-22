using System.Diagnostics;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;

namespace LlmHuddle.Tests;

[CollectionDefinition("Managed terminal environment", DisableParallelization = true)]
public sealed class ManagedTerminalEnvironmentCollection;

[Collection("Managed terminal environment")]
public sealed class ManagedSessionTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "llm-huddle-managed-test-" + Guid.NewGuid().ToString("N"));
    private static string Request() => Guid.NewGuid().ToString("N");
    private PtyManagedSessionManager Manager(int capacity = 4096, int maxLive = 2, int history = 4) => new(_workspace, "owner",
        [new("fixture", "Real PTY test subprocess", PtyManagedSessionManager.ResolveExecutable("dotnet")!, [typeof(FixtureAnchor).Assembly.Location])], maxLive, capacity, history);
    private static async Task<string> WaitFor(IManagedSessionManager manager, string id, string expected)
    {
        var deadline = Stopwatch.StartNew();
        string text = "";
        while (deadline.Elapsed < TimeSpan.FromSeconds(15))
        {
            text = (await manager.ReadOutputAsync("owner", id)).Text;
            if (text.Contains(expected, StringComparison.Ordinal)) return text;
            await Task.Delay(25);
        }
        Assert.Fail("PTY output did not reach expected marker: " + expected + "; last output: " + text);
        return text;
    }

    [Fact]
    public async Task RealPtyPreservesInteractiveContextAndSupportsResizeStopAndMultipleSameProvider()
    {
        await using var manager = Manager();
        var first = await manager.StartAsync("owner", "fixture", "Research", Request());
        var second = await manager.StartAsync("owner", "fixture", "Review", Request());
        Assert.NotEqual(first.SessionId, second.SessionId);
        var ready = await WaitFor(manager, first.SessionId, "READY TTY=True");
        Assert.Contains(_workspace, ready);
        await manager.WriteInputAsync("owner", first.SessionId, "remember BLUE\r", Request());
        await WaitFor(manager, first.SessionId, "TURN=1 MEMORY=BLUE");
        await manager.WriteInputAsync("owner", first.SessionId, "recall\r", Request());
        await WaitFor(manager, first.SessionId, "TURN=2 MEMORY=BLUE");
        var resized = await manager.ResizeAsync("owner", first.SessionId, 120, 40);
        Assert.Equal(120, resized.Columns); Assert.Equal(40, resized.Rows);
        var stopped = await manager.StopAsync("owner", first.SessionId, Request());
        Assert.Equal(ManagedSessionState.Stopped, stopped.State);
        Assert.True((await manager.GetAsync("owner", second.SessionId))!.State == ManagedSessionState.Running);
        await manager.WriteInputAsync("owner", second.SessionId, "exit\r", Request());
        var timer = Stopwatch.StartNew();
        while ((await manager.GetAsync("owner", second.SessionId))!.State == ManagedSessionState.Running && timer.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(25);
        Assert.Equal(ManagedSessionState.Exited, (await manager.GetAsync("owner", second.SessionId))!.State);
    }

    [Fact]
    public async Task OutputIsBoundedCursorBasedAndRetriesDoNotRetriggerInputOrLaunch()
    {
        await using var manager = Manager();
        var launchKey = Request(); var session = await manager.StartAsync("owner", "fixture", "Bounded", launchKey);
        Assert.Equal(session.SessionId, (await manager.StartAsync("owner", "fixture", "Bounded", launchKey)).SessionId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartAsync("owner", "fixture", "Different", launchKey));
        await WaitFor(manager, session.SessionId, "READY");
        var inputKey = Request();
        await manager.WriteInputAsync("owner", session.SessionId, "remember ONCE\r", inputKey);
        await manager.WriteInputAsync("owner", session.SessionId, "remember ONCE\r", inputKey);
        await WaitFor(manager, session.SessionId, "TURN=1 MEMORY=ONCE");
        await manager.WriteInputAsync("owner", session.SessionId, "recall\r", Request());
        await WaitFor(manager, session.SessionId, "TURN=2 MEMORY=ONCE");
        await manager.WriteInputAsync("owner", session.SessionId, "flood\r", Request());
        await WaitFor(manager, session.SessionId, "TURN=3 MEMORY=ONCE");
        var output = await manager.ReadOutputAsync("owner", session.SessionId);
        Assert.True(output.Truncated); Assert.True(output.FirstCursor > 0); Assert.True(output.Text.Length <= 4096);
        var firstChunk = await manager.ReadOutputAsync("owner", session.SessionId, output.FirstCursor, 100);
        Assert.Equal(100, firstChunk.Text.Length); Assert.True(firstChunk.HasMore);
        var next = await manager.ReadOutputAsync("owner", session.SessionId, firstChunk.NextCursor, 100);
        Assert.Equal(firstChunk.NextCursor, next.FirstCursor);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => manager.ReadOutputAsync("other-owner", session.SessionId));
        await Assert.ThrowsAsync<ArgumentException>(() => manager.StartAsync("owner", "arbitrary-executable", "No", Request()));
        await manager.StartAsync("owner", "fixture", "Second", Request());
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartAsync("owner", "fixture", "Too many", Request()));
    }

    [Fact]
    public async Task ChildEnvironmentDropsNodeApiAndStartupSecretsAndAuditContainsNoTranscript()
    {
        var keys = new[] { "LLM_HUDDLE_AGENT_TOKEN", "LLM_HUDDLE_API_KEY", "ANTHROPIC_API_KEY", "OPENAI_API_KEY", "GEMINI_API_KEY", "BASH_ENV", "ENV", "NODE_OPTIONS", "MANAGED_TEST_SECRET" };
        var previous = keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var key in keys) Environment.SetEnvironmentVariable(key, "DO_NOT_INHERIT_SECRET");
            await using var manager = Manager();
            var session = await manager.StartAsync("owner", "fixture", "Environment", Request());
            await WaitFor(manager, session.SessionId, "READY");
            await manager.WriteInputAsync("owner", session.SessionId, "env\r", Request());
            await WaitFor(manager, session.SessionId, "ISOLATED=True");
            await manager.WriteInputAsync("owner", session.SessionId, "remember PRIVATE_TRANSCRIPT_123\r", Request());
            await WaitFor(manager, session.SessionId, "PRIVATE_TRANSCRIPT_123");
            await manager.StopAsync("owner", session.SessionId, Request());
            foreach (var file in Directory.GetFiles(Path.Combine(_workspace, ".llm-huddle")))
                Assert.DoesNotContain("PRIVATE_TRANSCRIPT_123", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(file)));
        }
        finally { foreach (var key in keys) Environment.SetEnvironmentVariable(key, previous[key]); }
    }

    [Fact]
    public async Task ATerminalReceivesOnlyTheCredentialOfItsOwnAgent()
    {
        var issued = new LlmHuddle.Cli.Security.AgentLaunchCredentials(new string('k', 64));
        await using var manager = new PtyManagedSessionManager(_workspace, "owner",
            [new("fixture", "Fixture", PtyManagedSessionManager.ResolveExecutable("dotnet")!, [typeof(FixtureAnchor).Assembly.Location])], 3,
            credentials: (host, agent) => issued.For(host, agent, TimeSpan.FromMinutes(1)));
        async Task<string> Ask(ManagedSessionInfo session)
        {
            await WaitFor(manager, session.SessionId, "READY");
            await manager.WriteInputAsync("owner", session.SessionId, "whoami\r", Request());
            return await WaitFor(manager, session.SessionId, "TURN=1");
        }
        var launch = Request();
        var one = await manager.StartAsync("owner", "fixture", "One", launch, agentId: "terminal-one");
        Assert.Equal("terminal-one", one.AgentId);
        Assert.Contains("SPEAKS_AS=terminal-one,terminal-one,terminal-one", await Ask(one));
        Assert.Equal(one.SessionId, (await manager.StartAsync("owner", "fixture", "One", launch, agentId: "terminal-one")).SessionId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartAsync("owner", "fixture", "One", launch, agentId: "someone-else"));
        Assert.Contains("SPEAKS_AS=nobody,nobody,nobody", await Ask(await manager.StartAsync("owner", "fixture", "Two", Request())));
        // The node's own key signs credentials and must stay in the node.
        foreach (var file in Directory.GetFiles(Path.Combine(_workspace, ".llm-huddle")))
            Assert.DoesNotContain("lha1.", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(file)));
    }

    [Fact]
    public async Task TypingIsNotRecordedAndOldInputRecordsNeverBlockATerminal()
    {
        var launch = Request();
        string database = Path.Combine(_workspace, ".llm-huddle", "managed-sessions.db"), id;
        long Commands(string? setup = null)
        {
            using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + database + ";Pooling=False"); db.Open();
            using var command = db.CreateCommand(); command.CommandText = setup + "SELECT count(*) FROM managed_session_commands;";
            return (long)command.ExecuteScalar()!;
        }
        await using (var manager = Manager())
        {
            var session = await manager.StartAsync("owner", "fixture", "Typing", launch); id = session.SessionId;
            await WaitFor(manager, id, "READY");
            var before = Commands(); var once = Request();
            for (var i = 0; i < 2; i++) await manager.WriteInputAsync("owner", id, "remember GREEN\r", once);
            await WaitFor(manager, id, "TURN=1 MEMORY=GREEN");
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.WriteInputAsync("owner", id, "other\r", once));
            foreach (var key in "recall\r") await manager.WriteInputAsync("owner", id, key.ToString(), Request());
            await WaitFor(manager, id, "TURN=2 MEMORY=GREEN");
            Assert.Equal(before, Commands());
        }
        // A workspace used with an earlier version can hold hundreds of thousands of input rows.
        Commands("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<200500) " +
            $"INSERT INTO managed_session_commands SELECT 'old-'||i,'x','{id}' FROM n;");
        await using var restarted = Manager();
        Assert.Equal(id, (await restarted.StartAsync("owner", "fixture", "Typing", launch)).SessionId);
        Assert.InRange(Commands(), 1, 2100);
        Assert.Equal(ManagedSessionState.Running, (await restarted.StartAsync("owner", "fixture", "Again", Request())).State);
    }

    [Fact]
    public async Task ShutdownKillsOwnedProcessAndRestartKeepsMetadataWithoutResumingWork()
    {
        var manager = Manager(); var launchKey = Request();
        var session = await manager.StartAsync("owner", "fixture", "Shutdown", launchKey);
        await WaitFor(manager, session.SessionId, "READY");
        var pid = session.ProcessId!.Value;
        await manager.DisposeAsync();
        Assert.True(ProcessExited(pid));
        await using var restarted = Manager();
        var retry = await restarted.StartAsync("owner", "fixture", "Shutdown", launchKey);
        Assert.Equal(session.SessionId, retry.SessionId);
        Assert.Equal(ManagedSessionState.Stopped, retry.State);
        Assert.Equal("", (await restarted.ReadOutputAsync("owner", session.SessionId, retry.FirstCursor)).Text);
        Assert.Single(await restarted.ListAsync("owner"));
    }

    [Fact]
    public async Task StopKillsDescendantsAndCancelledRequestsDoNotLaunchOrWrite()
    {
        await using var manager = Manager();
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.StartAsync("owner", "fixture", "Cancelled", Request(), ct: cancelled.Token));
        Assert.Empty(await manager.ListAsync("owner"));
        var session = await manager.StartAsync("owner", "fixture", "Tree cleanup", Request());
        await WaitFor(manager, session.SessionId, "READY");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.WriteInputAsync("owner", session.SessionId, "remember NOT_SENT\r", Request(), cancelled.Token));
        await manager.WriteInputAsync("owner", session.SessionId, "child\r", Request());
        var text = await WaitFor(manager, session.SessionId, "CHILD_PID=");
        var child = int.Parse(System.Text.RegularExpressions.Regex.Match(text, @"CHILD_PID=(\d+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        await manager.StopAsync("owner", session.SessionId, Request());
        var timer = Stopwatch.StartNew();
        while (!ProcessExited(child) && timer.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(25);
        Assert.True(ProcessExited(child));
    }

    [Fact]
    public async Task BoundedHistoryNeverRelaunchesAnExpiredLaunchRequest()
    {
        await using var manager = Manager(maxLive: 1, history: 2);
        var firstRequest = Request();
        for (var i = 0; i < 4; i++)
        {
            var session = await manager.StartAsync("owner", "fixture", "History " + i, i == 0 ? firstRequest : Request());
            await manager.StopAsync("owner", session.SessionId, Request());
        }
        Assert.True((await manager.ListAsync("owner")).Count <= 2);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => manager.StartAsync("owner", "fixture", "History 0", firstRequest));
    }

    [Fact]
    public async Task BackpressuredInputDoesNotPreventStopOrShutdown()
    {
        await using var manager = new PtyManagedSessionManager(_workspace, "owner", [new("idle", "Unread PTY input fixture",
            PtyManagedSessionManager.ResolveExecutable("dotnet")!, [typeof(FixtureAnchor).Assembly.Location, "--idle"])]);
        var session = await manager.StartAsync("owner", "idle", "Backpressure", Request());
        var input = manager.WriteInputAsync("owner", session.SessionId, new string('x', 65536), Request());
        var stopped = await manager.StopAsync("owner", session.SessionId, Request()).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ManagedSessionState.Stopped, stopped.State);
        try { await input.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException or OperationCanceledException) { }
    }

    private static bool ProcessExited(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return process.HasExited; }
        catch (ArgumentException) { return true; }
    }
    public void Dispose()
    {
        try { if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
