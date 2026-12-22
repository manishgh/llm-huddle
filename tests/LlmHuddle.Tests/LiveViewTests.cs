using System.Net;
using System.Text.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Tests;

/// <summary>The owner sees what each agent does while it does it.</summary>
[Collection("Managed terminal environment")]
public sealed class LiveViewTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "huddle-live-" + Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() { try { Directory.Delete(_root, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }

    private static string[] Steps(string host, bool success, params string[] lines)
    {
        var log = new AgentActivityLog();
        var turn = new AgentTurnActivity(log, "p", "h", "a", host);
        foreach (var line in lines) turn.Observe(line);
        turn.End(success, success ? "Finished" : "Ended without an answer");
        return log.Read("p", "h", 0).Entries.Select(e => $"{e.Kind}|{e.Text}|{e.Detail}|{(e.Running ? "running" : "done")}").ToArray();
    }

    [Fact]
    public void EachCommandLineToolsOwnOutputBecomesTheSameKindsOfSteps()
    {
        Assert.Equal(["turn|Finished||done", "think|Look first||done", "run|ls|a.txt\nExit code 2|done", "edit|a.txt, b.txt||done", "search|huddle||done", "tool|files · read||done", "plan|✓ One\n○ Two||done", "say|Done.||done"],
            Steps("codex", true,
                """{"type":"item.completed","item":{"id":"1","type":"reasoning","text":"Look first"}}""",
                """{"type":"item.started","item":{"id":"2","type":"command_execution","command":"ls","aggregated_output":"","exit_code":null,"status":"in_progress"}}""",
                """{"type":"item.completed","item":{"id":"2","type":"command_execution","command":"ls","aggregated_output":"a.txt\n","exit_code":2,"status":"failed"}}""",
                """{"type":"item.completed","item":{"id":"3","type":"file_change","changes":[{"path":"a.txt","kind":"add"},{"path":"b.txt","kind":"update"}],"status":"completed"}}""",
                """{"type":"item.completed","item":{"id":"4","type":"web_search","query":"huddle"}}""",
                """{"type":"item.completed","item":{"id":"5","type":"mcp_tool_call","server":"files","tool":"read"}}""",
                """{"type":"item.updated","item":{"id":"6","type":"todo_list","items":[{"text":"One","completed":true},{"text":"Two","completed":false}]}}""",
                "warning: not JSON", "[1]", """{"type":"item.completed","item":7}""",
                """{"type":"item.completed","item":{"id":"7","type":"agent_message","text":"Done."}}"""));
        Assert.Equal(["error|Ended without an answer||done", "error|Usage limit||done"],
            Steps("codex", false, """{"type":"error","message":"Usage limit"}""", """{"type":"turn.failed","error":{"message":"Usage limit"}}"""));
        Assert.Equal(["turn|Finished||done", "think|Hm||done", "run|dir|Failed. denied|done", "tool|Read · a.txt||done", "say|Done.||done"],
            Steps("claude", true,
                """{"type":"assistant","message":{"content":[{"type":"thinking","thinking":"Hm"},{"type":"tool_use","id":"t1","name":"Bash","input":{"command":"dir"}},{"type":"tool_use","id":"t2","name":"Read","input":{"file_path":"a.txt"}}]}}""",
                """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","is_error":true,"content":[{"type":"text","text":"denied"}]},{"type":"tool_result","tool_use_id":"t2","content":"the whole file"}]}}""",
                """{"type":"user","message":{"content":"plain text"}}""",
                """{"type":"assistant","message":{"content":[{"type":"text","text":"Done."}]}}"""));
        Assert.Equal(["turn|Finished||done", "say|Let me look||done", "run|dir|a.txt|done", "say|Done.||done"],
            Steps("gemini", true,
                """{"type":"message","role":"user","content":"ignored"}""",
                """{"type":"message","role":"assistant","content":"Let me ","delta":true}""", """{"type":"message","role":"assistant","content":"look","delta":true}""",
                """{"type":"tool_use","tool_name":"run_shell_command","tool_id":"g1","parameters":{"command":"dir"}}""",
                """{"type":"tool_result","tool_id":"g1","status":"success","output":"a.txt"}""",
                """{"type":"message","role":"assistant","content":"Done.","delta":true}"""));
    }

    [Fact]
    public void TheLogIsLimitedAndSendsOnlyWhatChanged()
    {
        var log = new AgentActivityLog();
        for (var i = 0; i < 1000; i++) log.Set("p", "h", new("a", "s" + i, "say", "x"));
        var (entries, version, changed) = log.Read("p", "h", 0);
        Assert.Equal((400, "s999"), (entries.Count, entries[^1].Id));
        Assert.False(changed.IsCompleted);
        log.Set("p", "h", entries[5] with { Text = "changed" });
        Assert.True(changed.IsCompleted);
        Assert.Equal("changed", Assert.Single(log.Read("p", "h", version).Entries).Text);
        for (var i = 0; i < 100; i++) log.Set("p", "other" + i, new("a", "s", "say", new string('x', 10)));
        Assert.Empty(log.Read("p", "h", 0).Entries);
        // A long output keeps its end, where the result is.
        var steps = Steps("codex", true, JsonSerializer.Serialize(new { type = "item.completed", item = new { id = "1", type = "command_execution", command = "build", aggregated_output = new string('x', 90_000) + "END" } }));
        Assert.InRange(steps[1].Length, 4000, 4100);
        Assert.Contains("END|", steps[1]);
    }

    [Fact]
    public async Task OneConnectionCarriesStepsAndTerminalsOnlyForTheOwner()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_root, "node")).FullName;
        var dotnet = PtyManagedSessionManager.ResolveExecutable("dotnet")!;
        await using var app = HuddleServer.BuildWebApplication(new WorkspaceConfig { ResolvedWorkspaceRoot = workspace, Profiles = [], KeepTerminalsRunning = false,
                ManagedCliProviders = [new("fixture", "Fixture", dotnet, [typeof(FixtureAnchor).Assembly.Location])] }, "http://127.0.0.1:0",
            securityOptions: new("fixture-signing") { DashboardPassword = new(workspace, credentialDirectory: Path.Combine(_root, "credentials")), AllowLocalDesktop = true });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var http = new HttpClient { BaseAddress = new(address), Timeout = TimeSpan.FromSeconds(30) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/operator/live")).StatusCode);
        http.DefaultRequestHeaders.Add("X-Huddle-Desktop", "1");
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/api/operator/live?terminals=nonsense")).StatusCode);

        var terminals = app.Services.GetRequiredService<IManagedSessionManager>();
        var session = await terminals.StartAsync(Environment.UserName, "fixture", "Live", Guid.NewGuid().ToString("N"));
        using var stream = new StreamReader(await http.GetStreamAsync($"/api/operator/live?projectId=p&huddleId=h&terminals={session.SessionId}:0,gone:0"));
        async Task<JsonElement> Until(Func<JsonElement, bool> wanted)
        {
            while (true) { using var line = JsonDocument.Parse((await stream.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)))!); if (wanted(line.RootElement)) return line.RootElement.Clone(); }
        }
        static bool Is(JsonElement line, string type) => line.GetProperty("type").GetString() == type;
        await Until(l => Is(l, "start"));
        await Until(l => Is(l, "terminal") && l.GetProperty("text").GetString()!.Contains("READY"));

        // The adapter that runs a turn reports it to the same log.
        app.Services.GetRequiredService<AgentActivityLog>().Set("p", "elsewhere", new("codex", "x", "say", "Not for this thread"));
        var adapter = new InstalledCliNativeAdapter("codex", dotnet, _root, [typeof(FixtureAnchor).Assembly.Location, "--native-destination-fixture", Path.Combine(_root, "call.json")],
            activity: app.Services.GetRequiredService<AgentActivityLog>());
        await adapter.DispatchAsync(new("p", "h", "codex", 1, Chat: true), new("codex", "codex", "new", null, _root, "ready", ""), "Hello", CancellationToken.None);
        var said = await Until(l => Is(l, "activity") && l.GetProperty("entry").GetProperty("kind").GetString() == "say");
        Assert.Equal(("codex", "Fixture verified assistant reply."), (said.GetProperty("entry").GetProperty("agentId").GetString(), said.GetProperty("entry").GetProperty("text").GetString()));

        await terminals.StopAsync(Environment.UserName, session.SessionId, Guid.NewGuid().ToString("N"));
        await Until(l => Is(l, "terminal") && l.GetProperty("state").GetString() == "Stopped");
        // An open page must not delay stopping the server.
        var stopping = app.StopAsync();
        while (await stream.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) is not null) { }
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
