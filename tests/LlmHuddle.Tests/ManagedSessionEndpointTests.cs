using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Infrastructure;

namespace LlmHuddle.Tests;

public sealed class ManagedSessionEndpointTests
{
    private sealed class FakeSessions : IManagedSessionManager
    {
        public Dictionary<string, ManagedSessionInfo> Sessions { get; } = new();
        public List<(string SessionId, string Input)> Inputs { get; } = [];
        public List<string> Owners { get; } = [];
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<IReadOnlyList<ManagedProviderInfo>> ListProvidersAsync(string ownerUserId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ManagedProviderInfo>>([new("test", "Test CLI", "pty", true)]);
        public Task<IReadOnlyList<ManagedSessionInfo>> ListAsync(string ownerUserId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ManagedSessionInfo>>(Sessions.Values.ToArray());
        public Task<ManagedSessionInfo> StartAsync(string ownerUserId, string providerId, string name, string requestId, int columns = 100, int rows = 30, CancellationToken ct = default, string? agentId = null, string? projectId = null, string? workspace = null)
        {
            Owners.Add(ownerUserId);
            var info = new ManagedSessionInfo(Guid.NewGuid().ToString("N"), ownerUserId, providerId, "Test CLI", name,
                "/private/workspace", ManagedSessionState.Running, columns, rows, 123456789, null, DateTimeOffset.UtcNow, null, 0, 20);
            Sessions.Add(info.SessionId, info); return Task.FromResult(info);
        }
        public Task<ManagedSessionInfo?> GetAsync(string ownerUserId, string sessionId, CancellationToken ct = default) => Task.FromResult(Sessions.GetValueOrDefault(sessionId));
        public Task<ManagedSessionOutput> ReadOutputAsync(string ownerUserId, string sessionId, long afterCursor = 0, int maxCharacters = 32768, CancellationToken ct = default)
        {
            if (!Sessions.ContainsKey(sessionId)) throw new KeyNotFoundException();
            return Task.FromResult(new ManagedSessionOutput(sessionId, "\u001b[31mprivate output\u001b[0m", 0, 20, false, false, Sessions[sessionId].State));
        }
        public Task<ManagedSessionInfo> WriteInputAsync(string ownerUserId, string sessionId, string input, string requestId, CancellationToken ct = default)
        { Owners.Add(ownerUserId); Inputs.Add((sessionId, input)); return Task.FromResult(Sessions[sessionId]); }
        public Task<ManagedSessionInfo> ResizeAsync(string ownerUserId, string sessionId, int columns, int rows, CancellationToken ct = default)
        { Sessions[sessionId] = Sessions[sessionId] with { Columns = columns, Rows = rows }; return Task.FromResult(Sessions[sessionId]); }
        public Task<ManagedSessionInfo> StopAsync(string ownerUserId, string sessionId, string requestId, CancellationToken ct = default)
        { Sessions[sessionId] = Sessions[sessionId] with { State = ManagedSessionState.Stopped }; return Task.FromResult(Sessions[sessionId]); }
    }

    [Fact]
    public async Task SessionRoutes_KeepMetadataRedacted_AndExplicitInputResizeStopIsolateSession()
    {
        var manager = new FakeSessions();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IManagedSessionManager>(manager);
        builder.Services.AddSingleton(TestAgents.Create());
        await using var app = builder.Build();
        ManagedSessionEndpoints.Map(app);
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        async Task<string> Start(string name)
        {
            var response = await http.PostAsJsonAsync("/api/operator/sessions", new { providerId = "test", name, requestId = Guid.NewGuid().ToString("N"), columns = 100, rows = 30 });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var json = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("private/workspace", json);
            Assert.DoesNotContain("ownerUserId", json);
            Assert.DoesNotContain("processId", json);
            using var result = JsonDocument.Parse(json);
            return result.RootElement.GetProperty("sessionId").GetString()!;
        }
        var first = await Start("First"); var second = await Start("Second");
        Assert.Empty(manager.Inputs); // Launch does not send a prompt or press Enter.
        var listing = await http.GetStringAsync("/api/operator/sessions");
        Assert.DoesNotContain("private output", listing);
        Assert.DoesNotContain("private/workspace", listing);
        var raw = "hello\r\u001b[A";
        var sent = await http.PostAsJsonAsync($"/api/operator/sessions/{second}/input", new { input = raw, requestId = "input-1" });
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        Assert.Equal((second, raw), Assert.Single(manager.Inputs));
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync($"/api/operator/sessions/{second}/resize", new { columns = 120, rows = 40 })).StatusCode);
        Assert.Equal(120, manager.Sessions[second].Columns);
        Assert.Equal(100, manager.Sessions[first].Columns);
        using var output = JsonDocument.Parse(await http.GetStringAsync($"/api/operator/sessions/{second}/output?afterCursor=0&maxCharacters=100"));
        Assert.Contains("private output", output.RootElement.GetProperty("text").GetString());
        Assert.Equal(20, output.RootElement.GetProperty("nextCursor").GetInt64());
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync($"/api/operator/sessions/{second}/stop", new { requestId = "stop-1" })).StatusCode);
        Assert.Equal(ManagedSessionState.Stopped, manager.Sessions[second].State);
        Assert.Equal(ManagedSessionState.Running, manager.Sessions[first].State);
        Assert.All(manager.Owners, owner => Assert.Equal(Environment.UserName, owner));
        await app.StopAsync();
    }
}
