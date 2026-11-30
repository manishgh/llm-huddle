using System.Diagnostics;
using System.Text.Json;
using LlmHuddle.Cli;
using LlmHuddle.Cli.McpTools;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Cli.Worker;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.Persistence;
using LlmHuddle.SessionFixture;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;

namespace LlmHuddle.Tests;

public sealed class NativePlanningListenerTransportTests
{
    [Fact]
    public async Task ActualListenCommandHandlesNewGoalAndAcceptsPeerRevisionUsingOnlyConfiguredFixture()
    {
        var root = Directory.CreateTempSubdirectory("listen-transport-");
        try { await Exercise(root.FullName); }
        finally
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root.FullName, ".llm-huddle", "collaboration.db"),
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true,
                DefaultTimeout = 5
            }.ToString());
            SqliteConnection.ClearPool(connection);
            root.Delete(recursive: true);
        }
    }

    private static async Task Exercise(string root)
    {
        const string ownerKey = "disposable-native-listener-owner-key";
        await using var app = RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse("memory://listen-" + Guid.NewGuid().ToString("N")),
            new() { ResolvedWorkspaceRoot = root, Profiles = [] }, "http://127.0.0.1:0", securityOptions: new("test-bus", ownerKey));
        await app.StartAsync();
        try { await ExerciseListener(app, root, ownerKey); }
        finally { await app.StopAsync(); }
    }

    private static async Task ExerciseListener(WebApplication app, string root, string ownerKey)
    {
        var origin = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var planning = app.Services.GetRequiredService<PlanningHuddleStore>();
        var presence = app.Services.GetRequiredService<PlanningListenerPresence>();
        var other = planning.Create("other-project", "Do not read or respond to this project", ["alpha", "beta"], Id());
        var dotnet = FindDotnet();
        var configuration = new PlanningListenerConfig { Command = dotnet, Arguments = [typeof(FixtureAnchor).Assembly.Location, "--planning-fixture"],
            TextOnly = true, ProjectId = "target-project", MaxModelCallsPerRun = 2, ModelTimeoutSeconds = 5 };
        var configPath = Path.Combine(root, "trusted-fixture-model.json");
        File.WriteAllText(configPath, JsonSerializer.Serialize(configuration, RelayJson.Options));
        var start = new ProcessStartInfo(dotnet) { WorkingDirectory = root, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { typeof(ServiceRegistration).Assembly.Location, "listen", "--model-config", configPath,
            "--workspace", root, "--project", "target-project", "--url", origin + "/mcp" }) start.ArgumentList.Add(arg);
        start.Environment.Clear();
        foreach (var pair in StdioClientTransportOptions.GetDefaultEnvironmentVariables()) start.Environment[pair.Key] = pair.Value;
        start.Environment["LLM_HUDDLE_AGENT_TOKEN"] = CollaborationActor.IssueAgentToken("alpha", ownerKey);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await Until(() => presence.IsListening("alpha"));
            var huddle = planning.Create("target-project", "Negotiate a concrete test plan", ["alpha", "beta"], Id());
            await Until(() => planning.Read("alpha", huddle.HuddleId).Huddle.Participants.Single(p => p.AgentId == "alpha").Role is not null);
            huddle = planning.Read("alpha", huddle.HuddleId).Huddle;
            planning.ProposeRole("beta", huddle.HuddleId, huddle.Revision, "Builder", "Implement the agreed test plan", Id());
            await process.WaitForExitAsync(deadline.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Empty(await stderr);
            Assert.Contains("Planning listener active", await stdout);
            var completed = planning.Read("alpha", huddle.HuddleId);
            Assert.True(completed.Huddle.AllAccepted);
            Assert.False(completed.Huddle.WorkAuthorized);
            Assert.Contains(completed.Events, item => item.Message == "I propose reviewing edge cases.");
            Assert.Null(planning.Read("alpha", other.HuddleId).Huddle.Participants.Single(p => p.AgentId == "alpha").Role);
            var statePath = Assert.Single(Directory.EnumerateFiles(root, "attempts.json", SearchOption.AllDirectories));
            using var state = JsonDocument.Parse(File.ReadAllText(statePath));
            var checkpoints = state.RootElement.GetProperty("Huddles");
            Assert.Single(checkpoints.EnumerateObject());
            Assert.Equal(2, checkpoints.GetProperty(huddle.HuddleId).GetProperty("ModelCalls").GetInt32());

            async Task Until(Func<bool> ready)
            {
                while (!ready())
                {
                    Assert.False(process.HasExited, "The listener exited before responding to the new planning goal.");
                    await Task.Delay(20, deadline.Token);
                }
            }
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
    }
    private static string Id() => Guid.NewGuid().ToString("N");
    private static string FindDotnet() => Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator)
        .Select(path => Path.Combine(path, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")).First(File.Exists);
}
