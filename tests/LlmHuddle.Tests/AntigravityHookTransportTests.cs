using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using LlmHuddle.Cli;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LlmHuddle.Tests;

public sealed class AntigravityHookTransportTests
{
    [Fact]
    public async Task CompiledHookAndSharedBridgeUseNativeContextsWithoutGrantsAndRejectReplay()
    {
        var root = Directory.CreateTempSubdirectory("huddle-hook-transport-");
        var before = HostConfigFingerprints();
        try { await Exercise(root.FullName); }
        finally
        {
            Assert.Equal(before, HostConfigFingerprints());
            using var pool = new SqliteConnection(new SqliteConnectionStringBuilder {
                DataSource = Path.Combine(root.FullName, "workspace", ".llm-huddle", "collaboration.db"),
                Mode = SqliteOpenMode.ReadWriteCreate, Pooling = true, DefaultTimeout = 5 }.ToString());
            SqliteConnection.ClearPool(pool);
            root.Delete(recursive: true);
        }
    }

    private static async Task Exercise(string root)
    {
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);
        var config = new RelayWorkspaceConfig { ResolvedWorkspaceRoot = workspace };
        const string ownerKey = "disposable-hook-test-owner-credential";
        await using var app = RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse("memory://hook-" + Guid.NewGuid().ToString("N")),
            config, "http://127.0.0.1:0", securityOptions: new("disposable-hook-bus-key", ownerKey));
        await app.StartAsync();
        var origin = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        environment["LLM_HUDDLE_AGENT_TOKEN"] = CollaborationActor.IssueAgentToken("hook-host", ownerKey);
        environment["LLM_HUDDLE_HOOK_TICKET_ROOT"] = Path.Combine(root, "private-tickets");
        environment["LLM_HUDDLE_CHAT_ADAPTER_KEY_DIR"] = Path.Combine(root, "private-adapter");
        var (command, prefix) = CliCommand();
        await using var bridge = await McpClient.CreateAsync(new StdioClientTransport(new() {
            Name = "disposable-antigravity-hook-test", Command = command,
            Arguments = [.. prefix, "connect", "--url", new Uri(origin, "/mcp").AbsoluteUri, "--antigravity-hook"],
            WorkingDirectory = workspace, InheritEnvironmentVariables = false, EnvironmentVariables = environment }));
        var original = Args(new { host = "Antigravity", title = "Identical synthetic title", projectHint = "Disposable hook test" });
        var firstConversation = Guid.NewGuid().ToString("D");
        var firstArgs = await Hook(original, firstConversation, "mcp_llm_huddle_carbon_huddle_chat_register", environment, workspace);
        var first = await bridge.CallToolAsync(new CallToolRequestParams { Name = "huddle_chat_register", Arguments = firstArgs });
        Assert.False(first.IsError ?? false);
        var firstId = Body(first).GetProperty("chatId").GetString();
        Assert.DoesNotContain(firstConversation, JsonSerializer.Serialize(first));
        Assert.DoesNotContain(firstArgs[ChatHookTicket.ArgumentName].GetString()!, JsonSerializer.Serialize(first));
        await Rejected(bridge, "huddle_chat_register", firstArgs);
        await Rejected(bridge, "huddle_chat_register", original);

        var tampered = await Hook(original, firstConversation, "huddle_chat_register", environment, workspace);
        tampered["title"] = JsonSerializer.SerializeToElement("changed after hook");
        await Rejected(bridge, "huddle_chat_register", tampered);
        var secondArgs = await Hook(original, Guid.NewGuid().ToString("D"), "mcp__llm-huddle-carbon__huddle_chat_register", environment, workspace);
        var second = await bridge.CallToolAsync(new CallToolRequestParams { Name = "huddle_chat_register", Arguments = secondArgs });
        Assert.False(second.IsError ?? false);
        Assert.NotEqual(firstId, Body(second).GetProperty("chatId").GetString());

        var inboxArgs = await Hook([], firstConversation, "huddle_chat_inbox", environment, workspace);
        var inbox = await bridge.CallToolAsync(new CallToolRequestParams { Name = "huddle_chat_inbox", Arguments = inboxArgs });
        Assert.False(inbox.IsError ?? false);
        Assert.Empty(Body(inbox).GetProperty("items").EnumerateArray());
        using var owner = new HttpClient { BaseAddress = origin };
        owner.DefaultRequestHeaders.Authorization = new("Bearer", ownerKey);
        var registered = await owner.GetFromJsonAsync<JsonElement>("/api/operator/connected-chats");
        Assert.Equal(2, registered.GetProperty("items").GetArrayLength());
        var projects = await owner.GetFromJsonAsync<JsonElement>("/api/operator/projects");
        Assert.Empty(projects.GetProperty("items").EnumerateArray());
        Assert.Empty(Directory.EnumerateFiles(environment["LLM_HUDDLE_HOOK_TICKET_ROOT"]!));
        await app.StopAsync();
    }

    private static async Task<Dictionary<string, JsonElement>> Hook(Dictionary<string, JsonElement> arguments, string conversation,
        string tool, IDictionary<string, string?> environment, string workspace)
    {
        var (command, prefix) = CliCommand();
        var start = new ProcessStartInfo(command) { WorkingDirectory = workspace, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in prefix) start.ArgumentList.Add(arg);
        start.ArgumentList.Add("antigravity-chat-hook");
        start.Environment.Clear();
        foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new { conversationId = conversation,
                workspacePaths = new[] { workspace }, toolCall = new { name = tool, args = arguments }, stepIdx = 1 }));
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Empty(await stderr);
            var result = JsonSerializer.Deserialize<JsonElement>(await stdout);
            Assert.Equal("allow", result.GetProperty("decision").GetString());
            var copy = new Dictionary<string, JsonElement>(arguments);
            copy[ChatHookTicket.ArgumentName] = result.GetProperty("overwrite").GetProperty(ChatHookTicket.ArgumentName).Clone();
            return copy;
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    private static async Task Rejected(McpClient bridge, string tool, Dictionary<string, JsonElement> arguments)
    {
        try { Assert.True((await bridge.CallToolAsync(new CallToolRequestParams { Name = tool, Arguments = arguments })).IsError); }
        catch (McpException) { }
    }
    private static JsonElement Body(CallToolResult result) => JsonSerializer.Deserialize<JsonElement>(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    private static Dictionary<string, JsonElement> Args(object value) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(value))!;
    private static (string Command, string[] Prefix) CliCommand()
    {
        var standalone = Environment.GetEnvironmentVariable("LLM_HUDDLE_TEST_HOOK_CLI");
        return string.IsNullOrWhiteSpace(standalone) ? ("dotnet", [typeof(ServiceRegistration).Assembly.Location]) : (standalone, []);
    }
    private static string[] HostConfigFingerprints()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new[] { ".gemini/config/hooks.json", ".gemini/config/mcp_config.json", ".gemini/antigravity/mcp_config.json", ".gemini/antigravity-ide/mcp_config.json" }
            .Select(relative => Path.Combine(home, relative)).Select(path => File.Exists(path)
                ? path + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : path + ":absent").ToArray();
    }
}
