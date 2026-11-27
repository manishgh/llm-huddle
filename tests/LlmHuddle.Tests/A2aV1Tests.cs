using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;

namespace LlmHuddle.Tests;

public sealed class A2aV1Tests
{
    [Fact]
    public async Task JsonRpcV1_DiscoverySendGetCancelAndErrors_PreserveProtocolAndState()
    {
        await using var app = RelayHttpHub.BuildWebApplication(
            BusConnectionOptions.Parse($"memory://v1-{Guid.NewGuid():N}"), new RelayWorkspaceConfig(), "http://127.0.0.1:0", "test-token");
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        using var card = JsonDocument.Parse(await http.GetStringAsync("/.well-known/agent-card.json"));
        var contract = card.RootElement;
        Assert.Equal("1.0", contract.GetProperty("supportedInterfaces")[0].GetProperty("protocolVersion").GetString());
        Assert.Equal("JSONRPC", contract.GetProperty("supportedInterfaces")[0].GetProperty("protocolBinding").GetString());
        Assert.False(contract.GetProperty("capabilities").GetProperty("streaming").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/a2a/v1", new { })).StatusCode);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");

        async Task<JsonDocument> Rpc(string method, object parameters, int id = 7)
        {
            var response = await http.PostAsJsonAsync("/a2a/v1", new { jsonrpc = "2.0", id, method, @params = parameters });
            response.EnsureSuccessStatusCode();
            var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(id, document.RootElement.GetProperty("id").GetInt32());
            return document;
        }
        using var sent = await Rpc("SendMessage", new { message = new { messageId = "message-1", role = "ROLE_USER", contextId = "context-1", parts = new[] { new { text = "Implement retry middleware" } } }, configuration = new { returnImmediately = true } });
        var task = sent.RootElement.GetProperty("result").GetProperty("task");
        var taskId = task.GetProperty("id").GetString()!;
        Assert.Equal("context-1", task.GetProperty("contextId").GetString());
        Assert.Equal("TASK_STATE_SUBMITTED", task.GetProperty("status").GetProperty("state").GetString());
        using var fetched = await Rpc("GetTask", new { id = taskId });
        Assert.Equal(taskId, fetched.RootElement.GetProperty("result").GetProperty("id").GetString());
        using var canceled = await Rpc("CancelTask", new { id = taskId });
        Assert.Equal("TASK_STATE_CANCELED", canceled.RootElement.GetProperty("result").GetProperty("status").GetProperty("state").GetString());
        using var reread = await Rpc("GetTask", new { id = taskId });
        Assert.Equal("TASK_STATE_CANCELED", reread.RootElement.GetProperty("result").GetProperty("status").GetProperty("state").GetString());
        using var repeated = await Rpc("CancelTask", new { id = taskId });
        Assert.Equal(-32002, repeated.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        using var missing = await Rpc("GetTask", new { id = "missing" });
        Assert.Equal(-32001, missing.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        using var invalid = await Rpc("SendMessage", new { message = new { } });
        Assert.Equal(-32602, invalid.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        using var unsupported = await Rpc("SendStreamingMessage", new { });
        Assert.Equal(-32601, unsupported.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        using var sentToWorker = await Rpc("SendMessage", new { message = new { messageId = "message-2", role = "ROLE_USER", parts = new[] { new { text = "Task for active worker" } } } });
        var activeTaskId = sentToWorker.RootElement.GetProperty("result").GetProperty("task").GetProperty("id").GetString()!;
        var store = app.Services.GetRequiredService<IRelayStore>();
        var now = DateTimeOffset.UtcNow;
        var claimed = await store.ClaimNextReadySwarmTaskAsync(new AgentRegistration("worker", "Worker", ModelFamily.Custom, "model",
            AgentRole.Coder, BillingMode.SubscriptionCli, [], Environment.CurrentDirectory, now, now), TimeSpan.FromMinutes(1));
        Assert.Equal(activeTaskId, claimed?.TaskId);
        using var activeCancellation = await Rpc("CancelTask", new { id = activeTaskId });
        Assert.Equal(-32002, activeCancellation.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        using var stillWorking = await Rpc("GetTask", new { id = activeTaskId });
        Assert.Equal("TASK_STATE_WORKING", stillWorking.RootElement.GetProperty("result").GetProperty("status").GetProperty("state").GetString());
        await app.StopAsync();
    }
}
