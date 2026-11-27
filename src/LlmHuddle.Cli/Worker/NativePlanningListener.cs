using System.Text.Json;
using LlmHuddle.Infrastructure.Persistence;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LlmHuddle.Cli.Worker;

internal static class NativePlanningListener
{
    internal static async Task<int> RunAsync(string address, string workspace, string? modelConfig, string? projectId = null)
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, args) => { args.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var node) || !node.IsLoopback || node.Scheme is not ("http" or "https") ||
                node.AbsolutePath != "/mcp" || node.Query.Length > 0 || node.Fragment.Length > 0 || node.UserInfo.Length > 0)
                throw new InvalidDataException("Use the loopback /mcp endpoint of your local node.");
            if (string.IsNullOrWhiteSpace(modelConfig) || !Path.IsPathFullyQualified(modelConfig) || !File.Exists(modelConfig))
                throw new InvalidDataException("Supply --model-config with an absolute trusted text-only command configuration file.");
            if (new FileInfo(modelConfig).Length > 65536) throw new InvalidDataException("Model configuration exceeds its bound.");
            var config = JsonSerializer.Deserialize<PlanningListenerConfig>(await File.ReadAllTextAsync(modelConfig, stop.Token), RelayJson.Options)
                ?? throw new InvalidDataException("Invalid model configuration.");
            config.Validate();
            if (projectId is not null && config.ProjectId is not null && projectId != config.ProjectId)
                throw new InvalidDataException("--project must match the project in the trusted model configuration.");
            var project = projectId ?? config.ProjectId;
            if (project is not null && (string.IsNullOrWhiteSpace(project) || project.Length > 256 || project.Any(char.IsControl)))
                throw new InvalidDataException("Supply a valid planning project ID.");
            var workspaceRoot = Path.GetFullPath(workspace);
            if (!Directory.Exists(workspaceRoot)) throw new InvalidDataException("Supply an existing workspace directory.");
            var token = Environment.GetEnvironmentVariable("LLM_HUDDLE_AGENT_TOKEN");
            var agent = Principal(token);
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(45) };
            await using var client = await McpClient.CreateAsync(new HttpClientTransport(new() {
                Endpoint = node, TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token }
            }, http), cancellationToken: stop.Token);
            var tools = await client.ListToolsAsync(cancellationToken: stop.Token);
            foreach (var name in new[] { "huddle_plan_wait", "huddle_plan_inbox", "huddle_plan_read", "huddle_plan_role", "huddle_plan_accept", "huddle_plan_discuss","huddle_plan_delivery" })
                if (!tools.Any(tool => tool.Name == name)) throw new InvalidDataException("The node does not support participant planning tools.");
            var discuss = tools.Single(tool => tool.Name == "huddle_plan_discuss").JsonSchema;
            if (!discuss.TryGetProperty("properties", out var properties) || !properties.TryGetProperty("expectedRevision", out _))
                throw new InvalidDataException("The node must support revision-bound planning discussion before automatic replies are enabled.");
            using var state = new PlanningListenerState(workspaceRoot, node, agent, project);
            async Task<JsonElement> Call(string name, object args, CancellationToken ct)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(45));
                var result = await client.CallToolAsync(new CallToolRequestParams { Name = name,
                    Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args)) }, deadline.Token);
                if (result.IsError == true) throw new InvalidOperationException("The node declined a planning operation.");
                if (result.Content.Count != 1 || result.Content[0] is not TextContentBlock text) throw new InvalidDataException("Invalid planning reply.");
                return JsonSerializer.Deserialize<JsonElement>(text.Text);
            }
            Console.WriteLine("Planning listener active. Only selected unapproved plans can receive bounded text contributions; Ctrl+C stops listening.");
            await new PlanningParticipantListener(agent, project, config, state, new PlanningTextCommand(config, workspaceRoot), Call, Console.Error).RunAsync(stop.Token);
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or HttpRequestException or ModelContextProtocol.McpException or OperationCanceledException)
        {
            Console.Error.WriteLine("Planning listener stopped. Check the local node, scoped credential, trusted model configuration and private listener state. No uncertain generation is retried automatically.");
            return 1;
        }
        finally { Console.CancelKeyPress -= handler; }
    }

    internal static string Principal(string? token)
    {
        var parts = token?.Split('.');
        if (parts is not { Length: 5 } || parts[0] != "lha1" || parts[1].Length is < 1 or > 64 ||
            parts[1].StartsWith("api-", StringComparison.OrdinalIgnoreCase) || parts[1].Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')))
            throw new InvalidDataException("Supply this native participant's scoped agent credential through its environment.");
        return parts[1]; // The HTTP MCP handshake verifies the signature and expiry before any model call.
    }
}
