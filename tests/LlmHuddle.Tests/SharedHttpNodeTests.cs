using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;

namespace LlmHuddle.Tests;

[CollectionDefinition("Local hub credentials", DisableParallelization = true)]
public sealed class LocalHubCredentialCollection;

[Collection("Local hub credentials")]
public sealed class SharedHttpNodeTests
{
    private const string OtherNodeKey = "other-node-key-very-secret-1234567890";
    private const string HumanKey = "test-human-key-very-secret-9876543210";

    [Fact]
    public void AgentCredentialsAreUniqueAndBoundToIssuerAndIdentity()
    {
        var token = CollaborationActor.IssueAgentToken("agent-one", HumanKey);
        Assert.Equal("agent-one", CollaborationActor.VerifyAgentToken(token, HumanKey));
        Assert.NotEqual(token, CollaborationActor.IssueAgentToken("agent-one", HumanKey));
        Assert.Null(CollaborationActor.VerifyAgentToken(token, OtherNodeKey));
        Assert.Null(CollaborationActor.VerifyAgentToken(token.Replace("agent-one", "agent-two"), HumanKey));
        Assert.Throws<ArgumentException>(() => CollaborationActor.IssueAgentToken("@role:Reviewer", HumanKey));
    }

    [Fact]
    public async Task PersistentCredentialsPublishAtomicallyAndRemainOutsideWorkspace()
    {
        var previousDirectory = Environment.GetEnvironmentVariable("LLM_HUDDLE_CREDENTIALS_DIR");
        var temporary = Path.Combine(Path.GetTempPath(), $"huddle-credentials-{Guid.NewGuid():N}");
        try
        {
            Environment.SetEnvironmentVariable("LLM_HUDDLE_CREDENTIALS_DIR", null);
            var workspace = Path.Combine(Path.GetTempPath(), "huddle-workspace");
            Assert.False(LocalHubCredentials.GetDirectory(workspace).StartsWith(workspace, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(LocalHubCredentials.GetDirectory(workspace), LocalHubCredentials.GetDirectory(workspace + Path.DirectorySeparatorChar));
            Environment.SetEnvironmentVariable("LLM_HUDDLE_CREDENTIALS_DIR", temporary);
            for (var round = 0; round < 12; round++)
            {
                var directory = Path.Combine(temporary, round.ToString());
                Environment.SetEnvironmentVariable("LLM_HUDDLE_CREDENTIALS_DIR", directory);
                var created = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => LocalHubCredentials.LoadOrCreate(workspace))));
                Assert.Single(created.Select(c => c.OperatorKey).Distinct());
                Assert.DoesNotContain(created[0].OperatorKey, created[0].ToString());
                Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
                if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(created[0].OperatorKeyPath));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("LLM_HUDDLE_CREDENTIALS_DIR", previousDirectory);
            if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
        }
    }

    [Fact]
    public async Task WindowsTransientExclusiveReaderDoesNotRotateOrRejectExistingCredential()
    {
        if (!OperatingSystem.IsWindows()) return;
        var oldDirectory = Environment.GetEnvironmentVariable("LLM_HUDDLE_CREDENTIALS_DIR");
        var root = Path.Combine(Path.GetTempPath(), "huddle-key-sharing-" + Guid.NewGuid().ToString("N"));
        try
        {
            Environment.SetEnvironmentVariable("LLM_HUDDLE_CREDENTIALS_DIR", root);
            var original = LocalHubCredentials.LoadOrCreate(root);
            Task<LocalHubCredentials> reader;
            using (var locked = new FileStream(original.OperatorKeyPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                using var entered = new ManualResetEventSlim();
                reader = Task.Factory.StartNew(() => { entered.Set(); return LocalHubCredentials.LoadOrCreate(root); },
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                await Task.Delay(100);
                Assert.False(reader.IsCompleted);
            }
            var actual = await reader.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(original.OperatorKey, actual.OperatorKey);
            Assert.Equal(original.OperatorKey, File.ReadAllText(original.OperatorKeyPath));
            Assert.Empty(Directory.EnumerateFiles(root, "*.tmp"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LLM_HUDDLE_CREDENTIALS_DIR", oldDirectory);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("http://0.0.0.0:5180")]
    [InlineData("http://192.0.2.1:5180")]
    [InlineData("http://*:5180")]
    [InlineData("https://[::]:5180")]
    [InlineData("https://example.com:5180")]
    public void InsecureNetworkListenersAreRejected(string address) => Assert.Throws<InvalidOperationException>(() =>
        HuddleServer.BuildWebApplication(new(), address, securityOptions: new(HumanKey)));

    [Fact]
    public async Task NodeWithoutCredentialsServesNoMcpOrOwnerApi()
    {
        await using var app = HuddleServer.BuildWebApplication(new(), "http://127.0.0.1:0");
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync("/mcp", new StringContent("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/operator/status")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/dashboard/setup")).StatusCode);
    }

    [Fact]
    public async Task HttpNodeSeparatesOwnerAndScopedAgentIdentityAndRedactsLogs()
    {
        await using var app = HuddleServer.BuildWebApplication(new(), "http://127.0.0.1:0", securityOptions: new(HumanKey));
        app.MapGet("/api/operator/security-probe", () => Results.Ok(new { secure = true }));
        var captured = new CapturedLogs();
        app.Services.GetRequiredService<ILoggerFactory>().AddProvider(captured);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/")).StatusCode);
        var denied = await http.GetAsync("/api/operator/security-probe?private=never-log-this");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        var deniedBody = await denied.Content.ReadAsStringAsync();
        Assert.DoesNotContain(HumanKey, deniedBody);
        using (var metadata = System.Text.Json.JsonDocument.Parse(deniedBody))
            Assert.False(string.IsNullOrWhiteSpace(metadata.RootElement.GetProperty("traceId").GetString()));
        http.DefaultRequestHeaders.Authorization = new("Bearer", HumanKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync("/mcp", new StringContent("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/operator/security-probe")).StatusCode);
        var scoped = CollaborationActor.IssueAgentToken("agent-one", HumanKey);
        http.DefaultRequestHeaders.Authorization = new("Bearer", scoped);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/operator/security-probe")).StatusCode);
        using (var wrongHost = new HttpRequestMessage(HttpMethod.Get, "/"))
        {
            wrongHost.Headers.Host = "rebinding.invalid";
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(wrongHost)).StatusCode);
        }
        using (var wrongOrigin = new HttpRequestMessage(HttpMethod.Get, "/"))
        {
            wrongOrigin.Headers.Add("Origin", "https://attacker.invalid");
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(wrongOrigin)).StatusCode);
        }
        await using var mcp = await McpClient.CreateAsync(new HttpClientTransport(new() {
            Endpoint = new Uri(address + "/mcp"), AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + scoped } }));
        var tools = await mcp.ListToolsAsync();
        Assert.Contains(tools, t => t.Name == "huddle_register");
        Assert.DoesNotContain(tools, t => t.Name == "huddle_ask_model");
        Assert.All(tools, t => Assert.Matches("^huddle_(register$|collab_|chat_|plan_|blackboard_)", t.Name));
        Assert.DoesNotContain(tools, t => t.Name is "huddle_send" or "huddle_wait");
        var registered = await mcp.CallToolAsync("huddle_register", new Dictionary<string, object?> {
            ["agentId"] = "agent-one", ["modelFamily"] = "Claude", ["modelId"] = "test-model", ["roles"] = "Coder" });
        Assert.False(registered.IsError ?? false);
        await app.StopAsync();
        var logs = string.Join('\n', captured.Messages);
        Assert.Contains("Status=401", logs);
        Assert.DoesNotContain(OtherNodeKey, logs);
        Assert.DoesNotContain(HumanKey, logs);
        Assert.DoesNotContain(scoped, logs);
        Assert.DoesNotContain("never-log-this", logs);
    }

    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CapturedLogger(Messages);
        public void Dispose() { }
        private sealed class CapturedLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => messages.Enqueue(formatter(state, exception));
        }
    }
}
