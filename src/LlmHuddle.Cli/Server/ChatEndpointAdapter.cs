using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LlmHuddle.Cli.McpTools;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace LlmHuddle.Cli.Server;

/// <summary>Binds host-generated chat context to a private endpoint. Neither endpoint proof nor host key is a tool argument/result.</summary>
internal sealed class ChatEndpointAdapter
{
    private readonly Uri _node;
    private readonly string _agentToken;
    private readonly string _metadataKey;
    private readonly string? _isolatedId;
    private readonly string _source;
    private readonly Lazy<byte[]> _key;
    private readonly bool _antigravityHook;

    internal ChatEndpointAdapter(Uri node, string agentToken, string? metadataKey, string? environmentKey,
        bool dedicated, Func<byte[]>? keyLoader = null, bool antigravityHook = false)
    {
        if ((metadataKey is null ? 0 : 1) + (environmentKey is null ? 0 : 1) + (dedicated ? 1 : 0) + (antigravityHook ? 1 : 0) > 1)
            throw new ArgumentException("Choose one chat identity source.");
        _node = node;
        _agentToken = agentToken;
        _metadataKey = metadataKey ?? "openai/session";
        if (_metadataKey.StartsWith("llm-huddle/", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(_metadataKey))
            throw new ArgumentException("Use a metadata key supplied by the host.");
        _antigravityHook = antigravityHook;
        _source = antigravityHook ? "antigravity-hook" : environmentKey is not null ? "env:"+environmentKey : dedicated ? "isolated-process" : "metadata:"+_metadataKey;
        _isolatedId = environmentKey is not null ? Environment.GetEnvironmentVariable(environmentKey) : dedicated ? Guid.NewGuid().ToString("N") : null;
        if (environmentKey is not null && string.IsNullOrWhiteSpace(_isolatedId))
            throw new ArgumentException("The host did not supply the configured chat identity variable.");
        _key = new Lazy<byte[]>(keyLoader ?? LoadBridgeKey);
    }

    internal async Task<CallToolResult> CallAsync(CallToolRequestParams request, HttpClient http,
        Func<CallToolRequestParams,CancellationToken,Task<CallToolResult>> forward, CancellationToken ct)
    {
        if (request.Name is not ("huddle_chat_register" or "huddle_chat_inbox" or "huddle_chat_read" or "huddle_chat_send"))
            return await forward(request, ct);

        string? nativeId;
        if (_antigravityHook)
        {
            var ticket = request.Arguments?.TryGetValue("huddleHostTicket", out var value) == true && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            nativeId = ChatHookTicket.Consume(ticket, request.Name, request.Arguments);
            if (nativeId is null) throw new McpException("Antigravity must supply a fresh chat binding from its PreToolUse hook.");
        }
        else nativeId = _isolatedId ?? ConnectedChatTools.Value(request.Meta, _metadataKey);
        if (string.IsNullOrWhiteSpace(nativeId) || nativeId.Length > 1024)
            throw new McpException("The host did not supply a per-chat identity. Use a verified host metadata key, or launch a separate llm-huddle connect --dedicated-chat process exclusively for this chat.");
        var agent = _agentToken.Split('.');
        if (agent.Length != 5 || agent[0] != "lha1") throw new McpException("A scoped agent credential is required.");
        var subject = !_antigravityHook && _isolatedId is null ? ConnectedChatTools.Value(request.Meta,"openai/subject") : null;
        string Derive(string purpose) => Convert.ToHexStringLower(HMACSHA256.HashData(_key.Value,
            JsonSerializer.SerializeToUtf8Bytes(new[] { purpose, _node.AbsoluteUri, agent[1], _source, subject, nativeId })));
        var id = Derive("huddle-chat-id-v1")[..32];
        var proof = Derive("huddle-chat-proof-v1");

        if (request.Name == "huddle_chat_register")
        {
            string? Argument(string name) => request.Arguments?.TryGetValue(name, out var value) == true
                && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            using var enroll = new HttpRequestMessage(HttpMethod.Post, new Uri(_node, ConnectedChatEndpoints.EnrollmentPath));
            enroll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
            enroll.Content = JsonContent.Create(new { host = Argument("host"), title = Argument("title"),
                projectHint = Argument("projectHint"), chatId = id, proof });
            using var result = await http.SendAsync(enroll, ct);
            if (!result.IsSuccessStatusCode) throw new McpException($"Chat enrollment failed ({(int)result.StatusCode}). Check the labels and local node configuration.");
        }
        var meta = request.Meta?.DeepClone().AsObject() ?? new JsonObject();
        meta[ConnectedChatTools.EndpointKey] = id;
        meta[ConnectedChatTools.ProofKey] = proof;
        return await forward(new CallToolRequestParams { Name = request.Name, Arguments = request.Arguments?.Where(a => a.Key != "huddleHostTicket").ToDictionary(), Meta = meta }, ct);
    }

    private static byte[] LoadBridgeKey()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(local)) throw new InvalidOperationException("User-local application data is unavailable.");
        var configured = Environment.GetEnvironmentVariable("LLM_HUDDLE_CHAT_ADAPTER_KEY_DIR");
        if (configured is not null && !Path.IsPathFullyQualified(configured))
            throw new IOException("The configured adapter key directory must be absolute.");
        var dir = Path.Combine(configured ?? Path.Combine(local,"llm-huddle"), "chat-adapter");
        ChatHookTicketStore.EnsurePrivateDirectory(dir, create: true);
        var path = Path.Combine(dir, "binding.key");
        if (!File.Exists(path))
        {
            var part = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var file = new FileStream(part, options)) { file.Write(RandomNumberGenerator.GetBytes(32)); file.Flush(true); }
                try { LocalHubCredentials.PublishOnce(part, path); } catch (IOException) when (File.Exists(path)) { }
            }
            finally { if (File.Exists(part)) File.Delete(part); }
        }
        if (new FileInfo(path).LinkTarget is not null) throw new IOException("Invalid adapter key file.");
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new IOException("The adapter key must be private to its OS user.");
        var key = File.ReadAllBytes(path);
        return key.Length == 32 ? key : throw new IOException("Invalid adapter key length.");
    }
}
