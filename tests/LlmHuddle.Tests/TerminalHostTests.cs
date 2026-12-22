using System.Diagnostics;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;

namespace LlmHuddle.Tests;

[Collection("Managed terminal environment")]
public sealed class TerminalHostTests : IAsyncLifetime
{
    private static readonly string Me = Environment.UserName;
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "huddle-terminals-" + Guid.NewGuid().ToString("N"));
    private readonly string _operator = new('k', 64);
    private static string Request() => Guid.NewGuid().ToString("N");
    private TerminalHostClient Node(string? operatorKey = null, string provider = "fixture") => new(_workspace, TerminalHost.KeyFor(operatorKey ?? _operator),
        [new(provider, "Fixture", PtyManagedSessionManager.ResolveExecutable("dotnet")!, [typeof(FixtureAnchor).Assembly.Location])],
        (host, agent) => new AgentLaunchCredentials(_operator).For(host, agent, TimeSpan.FromMinutes(1)));

    private static async Task<string> Read(IManagedSessionManager node, string id, string expected)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var text = ""; var at = new ManagedSessionPosition(0);
        while (!text.Contains(expected, StringComparison.Ordinal))
            foreach (var news in await node.WaitForOutputAsync(Me, new Dictionary<string, ManagedSessionPosition> { [id] = at }, TimeSpan.FromSeconds(10), limit.Token))
            { text += news.Text; at = new(news.NextCursor, news.State); }
        return text;
    }

    [Fact]
    public void TheCopyForTerminalsIncludesTheTerminalProgramOfAPublishedBuild()
    {
        var app = Path.Combine(_workspace, "app");
        string[] needed = ["llm-huddle.dll", Path.Combine("x64", "OpenConsole.exe"), Path.Combine("runtimes", "win-x64", "native", "conpty.dll")];
        foreach (var file in needed.Append("llm-huddle.pdb").Append(Path.Combine("runtimes", "linux-x64", "native", "libe_sqlite3.so")))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(app, file))!);
            File.WriteAllText(Path.Combine(app, file), "");
        }
        Assert.Equal(needed.Order(), TerminalHostClient.ProgramFiles(app).Select(f => Path.GetRelativePath(app, f.FullName)).Order());
    }

    [Fact]
    public async Task ATerminalStaysOpenWhileHuddleRestarts()
    {
        string id; int pid; var launch = Request();
        await using (var first = Node())
        {
            Assert.Empty(await first.ListAsync(Me));
            var session = await first.StartAsync(Me, "fixture", "Stays", launch, agentId: "terminal-one", projectId: "p1");
            (id, pid) = (session.SessionId, session.ProcessId!.Value);
            Assert.Equal(("terminal-one", "p1", _workspace), (session.AgentId, session.ProjectId, session.Workspace));
            await Read(first, id, "READY");
            await first.WriteInputAsync(Me, id, "remember BLUE\r", Request());
            await Read(first, id, "MEMORY=BLUE");
            await first.WriteInputAsync(Me, id, "whoami\r", Request());
            Assert.Contains("SPEAKS_AS=terminal-one,terminal-one,terminal-one", await Read(first, id, "TURN=2"));
        }
        await using (var second = Node(provider: "added-later"))
        {
            var kept = Assert.Single(await second.ListAsync(Me));
            Assert.Equal((id, pid, ManagedSessionState.Running), (kept.SessionId, kept.ProcessId!.Value, kept.State));
            // The screen is still there, and so is the program's own memory.
            await Read(second, id, "MEMORY=BLUE");
            await second.WriteInputAsync(Me, id, "recall\r", Request());
            await Read(second, id, "TURN=3 MEMORY=BLUE");
            var other = await second.StartAsync(Me, "added-later", "New setting", Request());
            Assert.Equal(ManagedSessionState.Stopped, (await second.StopAsync(Me, other.SessionId, Request())).State);
            await Assert.ThrowsAsync<ArgumentException>(() => second.StartAsync(Me, "fixture", "Removed setting", Request()));
            await Assert.ThrowsAsync<KeyNotFoundException>(() => second.ReadOutputAsync(Me, "missing"));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => second.StartAsync("someone-else", "fixture", "No", Request()));
            Assert.Equal(1, await second.EndAllAsync());
        }
        Assert.True(Ended(pid));
        await using var third = Node();
        Assert.DoesNotContain(await third.ListAsync(Me), s => TerminalHostClient.IsLive(s.State));
        // A repeated launch request never starts a second process.
        Assert.Equal(id, (await third.StartAsync(Me, "fixture", "Stays", launch, agentId: "terminal-one", projectId: "p1")).SessionId);
    }

    [Fact]
    public async Task TheProcessServesOnlyItsOwnNodeAndEndsWhenNothingNeedsIt()
    {
        await using (var node = Node())
        {
            var session = await node.StartAsync(Me, "fixture", "Private", Request());
            await using (var stranger = Node(new('x', 64)))
                await Assert.ThrowsAnyAsync<IOException>(() => stranger.ListAsync(Me));
            await Read(node, session.SessionId, "READY");
            await node.StopAsync(Me, session.SessionId, Request());
            // While Huddle runs, the output of an ended terminal stays readable.
            Assert.Contains("READY", (await node.ReadOutputAsync(Me, session.SessionId)).Text);
        }
        var timer = Stopwatch.StartNew();
        while (!Free() && timer.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(200);
        Assert.True(Free());
    }

    [Fact]
    public async Task WaitingReturnsOutputAndStateAsTheyHappen()
    {
        await using var terminals = new PtyManagedSessionManager(_workspace, "owner",
            [new("fixture", "Fixture", PtyManagedSessionManager.ResolveExecutable("dotnet")!, [typeof(FixtureAnchor).Assembly.Location])]);
        var session = await terminals.StartAsync("owner", "fixture", "Live", Request());
        Task<IReadOnlyList<ManagedSessionOutput>> Wait(ManagedSessionPosition at, double seconds) =>
            terminals.WaitForOutputAsync("owner", new Dictionary<string, ManagedSessionPosition> { [session.SessionId] = at, ["missing"] = new(0) }, TimeSpan.FromSeconds(seconds));
        var at = new ManagedSessionPosition(0);
        for (IReadOnlyList<ManagedSessionOutput> news; (news = await Wait(at, 2)).Count > 0;) at = new(news[0].NextCursor, news[0].State);
        Assert.Equal(ManagedSessionState.Running, at.State);
        var waiting = Wait(at, 30);
        await terminals.WriteInputAsync("owner", session.SessionId, "x", Request());
        var typed = Assert.Single(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(typed.NextCursor > at.Cursor);
        // A viewer from before a restart asks for output that no longer exists and gets what is kept.
        Assert.True(Assert.Single(await Wait(new(1_000_000, ManagedSessionState.Running), 5)).Truncated);
        await terminals.StopAsync("owner", session.SessionId, Request());
        Assert.Equal(ManagedSessionState.Stopped, Assert.Single(await Wait(at, 5)).State);
    }

    private bool Free() { using var held = TerminalHost.TryLock(_workspace); return held is not null; }
    private static bool Ended(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return process.WaitForExit(5000); }
        catch (ArgumentException) { return true; }
    }
    public Task InitializeAsync() { Directory.CreateDirectory(_workspace); return Task.CompletedTask; }
    public async Task DisposeAsync()
    {
        if (!Free()) { await using var node = Node(); try { await node.EndAllAsync(); } catch (IOException) { } }
        try { Directory.Delete(_workspace, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
