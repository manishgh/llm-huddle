using LlmHuddle.Cli.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;

namespace LlmHuddle.Cli.Server;

/// <summary>For hosts that can start a program but cannot open an HTTP connection.</summary>
internal static class LocalMcpConnection
{
    internal static async Task<int> RunAsync(string address, string? agent, string? metadataKey = null, string? environmentKey = null, bool dedicated = false, bool antigravityHook = false)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint) || !endpoint.IsLoopback ||
            endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length != 0 ||
            endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.AbsolutePath != "/mcp")
        {
            Console.Error.WriteLine("Use the loopback /mcp endpoint of your local llm-huddle node.");
            return 1;
        }
        ChatEndpointAdapter adapter;
        try { adapter = new ChatEndpointAdapter(endpoint, AgentIdentity.Require(agent), metadataKey, environmentKey, dedicated, antigravityHook: antigravityHook); }
        catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 1; }
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        var transport = new HttpClientTransport(new()
        {
            Endpoint = new(AgentIdentity.Address(address, agent!)),
            TransportMode = HttpTransportMode.StreamableHttp
        }, http);
        await using var client = await McpClient.CreateAsync(transport);
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders(); // stdout carries protocol frames only.
        builder.Services.AddMcpServer().WithStdioServerTransport()
            .WithListToolsHandler((req, ct) => client.ListToolsAsync(req.Params ?? new(), ct))
            .WithCallToolHandler((req, ct) => new ValueTask<ModelContextProtocol.Protocol.CallToolResult>(adapter.CallAsync(req.Params!, http, (p, token) => client.CallToolAsync(p, token).AsTask(), ct)));
        using var host = builder.Build();
        await host.RunAsync();
        return 0;
    }
}
