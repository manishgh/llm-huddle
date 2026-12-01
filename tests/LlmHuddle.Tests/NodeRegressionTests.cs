using LlmHuddle.Cli.McpTools;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;

namespace LlmHuddle.Tests;

public sealed class NodeRegressionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llm-huddle-regression-" + Guid.NewGuid().ToString("N"));

    public NodeRegressionTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task PlannerCallStartsOnceAfterTheRevisionCheckCommits()
    {
        var store = new PlanningHuddleStore(Path.Combine(_root, "planning.db"));
        var huddle = store.Create("project", "Plan the meeting note taker.", ["alpha", "beta"], Id());
        var calls = 0;

        // The call itself writes to the same database. That only succeeds when the revision check has already
        // committed: a call started inside the check's write transaction would block and then be retried.
        var revision = await store.StartPlanningCall(huddle, () =>
        {
            calls++;
            return Task.FromResult(store.DiscussPlanning("alpha", huddle.HuddleId, huddle.Revision, "Written while the call runs.", Id()).Revision);
        });

        Assert.Equal(1, calls);
        Assert.Equal(huddle.Revision, revision);

        store.ProposeRole("alpha", huddle.HuddleId, huddle.Revision, "Designer", "Decision layout", Id());
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.StartPlanningCall(huddle, () => { calls++; return Task.FromResult(0); }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RegistrationUsesTheCredentialIdentityAndTheNodeWorkspace()
    {
        var config = new WorkspaceConfig { ResolvedWorkspaceRoot = _root };
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        http.HttpContext.Items[CollaborationActor.AgentItemKey] = "codex";
        var registry = new AgentRegistry(Path.Combine(_root, "huddle.db"));
        var tools = new AgentTools(registry, new CollaborationActor(http, config, requireHttpAgent: true), config);

        await tools.RegisterAsync("codex", "gpt-5-codex");
        await Assert.ThrowsAsync<McpException>(() => tools.RegisterAsync("Claude", "impersonation", agentId: "claude"));

        var saved = Assert.Single(await registry.ListAgentsAsync());
        Assert.Equal("codex", saved.AgentId);
        Assert.Equal(ModelFamily.CodexGpt, saved.Family);
        Assert.Equal(_root, saved.WorkspaceRoot);
    }

    [Fact]
    public async Task RegistrationsWrittenByEarlierVersionsStillLoad()
    {
        var path = Path.Combine(_root, "huddle.db");
        var registry = new AgentRegistry(path);
        await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            await db.OpenAsync();
            await using var insert = db.CreateCommand();
            insert.CommandText = "INSERT INTO agents(agent_id,payload_json,updated_at_utc) VALUES('carbon',$json,'2026-11-01T00:00:00Z');";
            insert.Parameters.AddWithValue("$json", """
                {"agentId":"carbon","displayName":"Carbon","family":"Gemini","modelId":"gemini-2.5-pro","roles":"Coder, Reviewer",
                 "billing":"SubscriptionInteractive","capabilities":[],"workspaceRoot":"C:\\work","registeredAtUtc":"2026-11-01T00:00:00Z",
                 "lastHeartbeatUtc":"2026-11-01T00:00:00Z","rateLimitedUntilUtc":null}
                """);
            await insert.ExecuteNonQueryAsync();
        }

        var carbon = Assert.Single(await registry.ListAgentsAsync());
        Assert.Equal(ModelFamily.Gemini, carbon.Family);
        Assert.Equal("C:\\work", carbon.WorkspaceRoot);
    }

    [Fact]
    public async Task AgentProcessesExchangeUtf8RegardlessOfTheConsoleCodePage()
    {
        // A live Codex reply showed "I'll" as "IΓÇÖll": redirected streams were decoded with the Windows console code page.
        var start = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        }.WithUtf8Streams();
        start.ArgumentList.Add(typeof(LlmHuddle.SessionFixture.FixtureAnchor).Assembly.Location);
        start.ArgumentList.Add("--utf8-echo-fixture");

        using var process = System.Diagnostics.Process.Start(start)!;
        await process.StandardInput.WriteAsync("naïve café — 日本");
        process.StandardInput.Close();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();

        Assert.Equal("I’ll check “dates” ✓ | naïve café — 日本", output);
    }

    private static string Id() => Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
