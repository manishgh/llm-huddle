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
    private const string HumanKey = "test-human-key-very-secret-9876543210";

    [Theory]
    [InlineData("codex", "", "codex", AgentToolSet.All)]
    [InlineData("", "?agent=claude-2&tools=threads", "claude-2", AgentToolSet.Threads)]
    [InlineData("Codex.work", "?agent=claude", "codex", AgentToolSet.Work)]
    [InlineData("", "?agent=@role:Reviewer", null, AgentToolSet.All)]
    [InlineData("a.b.c", "", null, AgentToolSet.All)]
    [InlineData("", "", null, AgentToolSet.All)]
    public void AnAgentSaysItsNameInTheAddressOrAHeader(string header, string query, string? agent, AgentToolSet tools)
    {
        var context = new DefaultHttpContext();
        if (header.Length > 0) context.Request.Headers["X-Huddle-Agent"] = header;
        context.Request.QueryString = new(query);
        Assert.Equal(agent is null ? null : (agent, tools), AgentIdentity.Read(context.Request));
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
    public async Task NodeWithoutAKeyServesNoMcpOrOwnerApi()
    {
        await using var app = HuddleServer.BuildWebApplication(new(), "http://127.0.0.1:0");
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync("/mcp?agent=codex", new StringContent("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/operator/status")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task HttpNodeSeparatesOwnerAndAgentsAndRedactsLogs()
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
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var deniedBody = await denied.Content.ReadAsStringAsync();
        Assert.DoesNotContain(HumanKey, deniedBody);
        using (var metadata = System.Text.Json.JsonDocument.Parse(deniedBody))
            Assert.False(string.IsNullOrWhiteSpace(metadata.RootElement.GetProperty("traceId").GetString()));
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync("/mcp", new StringContent("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/operator/security-probe?agent=agent-one")).StatusCode);
        // A website in the owner's browser cannot speak as an agent.
        foreach (var (name, value) in new[] { ("Origin", "https://attacker.invalid"), ("Sec-Fetch-Site", "cross-site"), ("Sec-Fetch-Site", "same-site"), ("X-Forwarded-For", "192.0.2.1") })
        {
            using var website = new HttpRequestMessage(HttpMethod.Post, "/mcp?agent=agent-one") { Content = new StringContent("{}") };
            website.Headers.Add(name, value);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(website)).StatusCode);
        }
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
            Endpoint = new Uri(address + "/mcp?agent=agent-one") }));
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
        Assert.Contains("Status=400", logs);
        Assert.DoesNotContain(HumanKey, logs);
        Assert.DoesNotContain("never-log-this", logs);
    }

    [Fact]
    public async Task TheOwnerIsWhoeverUsesThisComputerWithoutSigningIn()
    {
        await using var app = HuddleServer.BuildWebApplication(new(), "http://127.0.0.1:0", securityOptions: new(HumanKey));
        app.MapMethods("/api/operator/security-probe", ["GET", "POST"], () => Results.Ok());
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var owner = new HttpClient { BaseAddress = new Uri(address) };
        async Task<HttpStatusCode> Send(string method, params (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(new(method), "/api/operator/security-probe");
            foreach (var (name, value) in headers) request.Headers.Add(name, value);
            using var response = await owner.SendAsync(request);
            return response.StatusCode;
        }
        var desktop = ("X-Huddle-Desktop", "1");
        Assert.Equal(HttpStatusCode.OK, await Send("GET", desktop));
        Assert.Equal(HttpStatusCode.OK, await Send("POST", desktop, ("Origin", address)));
        Assert.Equal(HttpStatusCode.Forbidden, await Send("GET"));
        Assert.Equal(HttpStatusCode.Forbidden, await Send("POST", desktop));
        Assert.Equal(HttpStatusCode.Forbidden, await Send("GET", desktop, ("Origin", "https://attacker.invalid")));
        Assert.Equal(HttpStatusCode.Forbidden, await Send("GET", desktop, ("Sec-Fetch-Site", "cross-site")));
        Assert.Equal(HttpStatusCode.Forbidden, await Send("GET", desktop, ("X-Forwarded-For", "192.0.2.1")));
        Assert.Equal(HttpStatusCode.Forbidden, await Send("GET", desktop, ("Forwarded", "for=192.0.2.1")));
        Assert.Equal(HttpStatusCode.Forbidden, await Send("GET", desktop, ("Authorization", "Bearer " + HumanKey)));
        await app.StopAsync();
    }

    [Theory]
    [InlineData("https://192.0.2.10:5180", "192.0.2.10", "192.0.2.10", true)]
    [InlineData("https://192.0.2.10:5180", "192.0.2.10", "192.0.2.77", false)]
    [InlineData("https://192.0.2.10:5180", "attacker.invalid", "192.0.2.10", false)]
    [InlineData("http://127.0.0.1:5180", "localhost", "127.0.0.1", true)]
    [InlineData("http://127.0.0.1:5180", "localhost", "::ffff:127.0.0.1", true)]
    [InlineData("http://127.0.0.1:5180", "192.0.2.10", "127.0.0.1", false)]
    public void OnlyThisComputerIsTheOwnerOnANetworkAddress(string listener, string host, string peer, bool owner)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = new Uri(listener).Scheme; context.Request.Host = new(host, 5180);
        context.Request.Headers["X-Huddle-Desktop"] = "1";
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer); context.Connection.LocalIpAddress = IPAddress.Parse(new Uri(listener).Host); context.Connection.LocalPort = 5180;
        Assert.Equal(owner, HubSecurityOptions.IsOwner(context, new(listener)));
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
