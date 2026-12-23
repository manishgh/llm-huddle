using LlmHuddle.Cli.Server;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Worker;
using LlmHuddle.Infrastructure;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Core.ManagedSessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var command = args.Length > 0 && !args[0].StartsWith('-') ? args[0].ToLowerInvariant() : "help";
var workspace = Path.GetFullPath(GetOption(args, "--workspace") ?? Directory.GetCurrentDirectory());
var nodeUrl = GetOption(args, "--url") ?? "http://127.0.0.1:5180";
var mcpUrl = GetOption(args, "--url") ?? "http://127.0.0.1:5180/mcp";

switch (command)
{
    case "init": return await InitAsync(workspace);
    case "serve": return await ServeAsync(args, workspace);
    case "status": return await StatusAsync(workspace);
    case "agent-token": return WriteAgentToken(args, workspace);

    // Agent host connections
    case "connect":
        return await LocalMcpConnection.RunAsync(mcpUrl,
            GetOption(args, "--chat-meta-key") ?? Environment.GetEnvironmentVariable("LLM_HUDDLE_CHAT_META_KEY"),
            GetOption(args, "--chat-env"), HasFlag(args, "--dedicated-chat"),
            HasFlag(args, "--antigravity-hook") || Environment.GetEnvironmentVariable("LLM_HUDDLE_CHAT_HOOK") == "antigravity");
    case "listen":
        return await NativePlanningListener.RunAsync(mcpUrl, workspace, GetOption(args, "--model-config"), GetOption(args, "--project"));
    case "planning-bridge":
        return await AntigravityPlanningBridge.RunAsync(workspace, mcpUrl, GetOption(args, "--project"));
    case "work-bridge":
        return await AntigravityPlanningBridge.RunAsync(workspace, mcpUrl, workOnly: true);
    case "wake-chat":
        return await AntigravityPlanningWake.RunAsync(GetOption(args, "--conversation") ?? "", workspace, mcpUrl,
            GetOption(args, "--project") ?? "", huddleId: GetOption(args, "--huddle"), wakeOnApproval: HasFlag(args, "--wake-on-approval"),
            nativeWorkspace: GetOption(args, "--native-workspace"), allowNewChats: HasFlag(args, "--allow-new-chats"));
    case "antigravity-chat-hook":
        return await AntigravityChatHook.RunAsync(Console.In, Console.Out);

    // Owner terminal tools (talk to a running node)
    case "huddles": return await PlanningHuddlesCli.RunAsync(nodeUrl);
    case "chats" or "chat-connections": return await ConnectedChatsCli.RunAsync(nodeUrl);
    case "sessions": return await ManagedSessionsCli.RunAsync(nodeUrl);

    case "stop-terminals": return await StopTerminalsAsync(workspace);
    case TerminalHost.Command: return await TerminalHost.RunAsync(workspace, Console.In, Console.Out);

    case "help" or "--help" or "-h":
        PrintHelp();
        return 0;
    default:
        Console.Error.WriteLine($"Unknown command '{command}'.");
        PrintHelp();
        return 1;
}

static async Task<int> InitAsync(string workspace)
{
    var config = await WorkspaceConfigLoader.LoadOrDefaultAsync(workspace);
    var path = await WorkspaceConfigLoader.SaveAsync(config, workspace);
    _ = new AgentRegistry(WorkspaceConfigLoader.StatePath(config, AgentRegistry.DefaultFileName));
    LocalHubCredentials.LoadOrCreate(workspace);
    Console.WriteLine($"Workspace ready: {workspace}");
    Console.WriteLine($"  Configuration: {path}");
    Console.WriteLine($"  Node state:    {Path.Combine(workspace, WorkspaceConfigLoader.StateDirectoryName)}");
    Console.WriteLine();
    Console.WriteLine("Next steps:");
    Console.WriteLine("  1. llm-huddle serve                      start the node and dashboard on http://127.0.0.1:5180/");
    Console.WriteLine("  2. Open the local dashboard in your browser.");
    Console.WriteLine("  3. llm-huddle agent-token --agent codex  issue a credential for each agent host, then connect it (docs/how-to.md).");
    return 0;
}

static async Task<int> ServeAsync(string[] args, string workspace)
{
    var config = await WorkspaceConfigLoader.LoadOrDefaultAsync(workspace);
    var bind = GetOption(args, "--bind") ?? "127.0.0.1";
    if (!int.TryParse(GetOption(args, "--port") ?? "5180", out var port) || port is < 1 or > 65535)
    {
        Console.Error.WriteLine("--port must be between 1 and 65535.");
        return 1;
    }
    var listenUrl = GetOption(args, "--url") ?? new UriBuilder("http", bind, port).Uri.GetLeftPart(UriPartial.Authority);
    var nodeLockPath = WorkspaceConfigLoader.StatePath(config, "server-lock.db");
    Directory.CreateDirectory(Path.GetDirectoryName(nodeLockPath)!);
    using var nodeLock = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        { DataSource = nodeLockPath, Pooling = false, DefaultTimeout = 1 }.ToString());
    nodeLock.Open();
    try
    {
        using var acquire = nodeLock.CreateCommand();
        acquire.CommandText = "BEGIN IMMEDIATE";
        acquire.ExecuteNonQuery();
    }
    catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode is 5 or 6)
    {
        Console.Error.WriteLine("A Huddle server is already running in this workspace.");
        return 1;
    }
    var credentials = LocalHubCredentials.LoadOrCreate(workspace);
    await using var app = HuddleServer.BuildWebApplication(config, listenUrl, new HubSecurityOptions(credentials.OperatorKey), AgentPort(config));

    Console.WriteLine($"LLM Huddle node for {workspace}");
    Console.WriteLine($"  Dashboard     : {listenUrl}/");
    Console.WriteLine($"  MCP endpoint  : {listenUrl}/mcp");
    Console.WriteLine($"  Owner account : {Environment.UserName}");
    Console.WriteLine("  Open the dashboard on this computer. There is no sign-in.");
    var terminals = app.Services.GetRequiredService<IManagedSessionManager>();
    if (await OpenTerminals(terminals) is > 0 and var kept) Console.WriteLine($"  Terminals     : {kept} still open from before");
    await app.StartAsync();
    await app.WaitForShutdownAsync();
    if (config.KeepTerminalsRunning && await OpenTerminals(terminals) is > 0 and var open)
        Console.WriteLine($"{open} agent terminal{(open == 1 ? " keeps" : "s keep")} running. Start Huddle again to return to {(open == 1 ? "it" : "them")}, or run: llm-huddle stop-terminals");
    return 0;

    // Open terminals on other computers keep using this port after a restart, so it stays the same while it is free.
    static int AgentPort(LlmHuddle.Core.Configuration.WorkspaceConfig config)
    {
        var file = WorkspaceConfigLoader.StatePath(config, "agent-port");
        var known = File.Exists(file) && int.TryParse(File.ReadAllText(file), out var saved) && saved is > 1023 and < 65536 ? saved : 0;
        foreach (var candidate in new[] { known, 0 })
            try
            {
                using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, candidate);
                probe.Start();
                var free = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
                if (free != known) File.WriteAllText(file, free.ToString());
                return free;
            }
            catch (System.Net.Sockets.SocketException) when (candidate != 0) { }
        throw new IOException("No local port is free.");
    }

    static async Task<int> OpenTerminals(IManagedSessionManager terminals)
    {
        try { return (await terminals.ListAsync(Environment.UserName)).Count(s => TerminalHostClient.IsLive(s.State)); }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { return 0; }
    }
}

static async Task<int> StopTerminalsAsync(string workspace)
{
    if (!Directory.Exists(Path.Combine(workspace, WorkspaceConfigLoader.StateDirectoryName))) { Console.Error.WriteLine("This folder is not a Huddle workspace. Use --workspace."); return 1; }
    await using var terminals = new TerminalHostClient(workspace, TerminalHost.KeyFor(LocalHubCredentials.LoadOrCreate(workspace).OperatorKey), []);
    try { Console.WriteLine($"Stopped {await terminals.EndAllAsync()} agent terminal(s)."); return 0; }
    catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { Console.Error.WriteLine("The terminals could not be stopped. " + e.Message); return 1; }
}

static async Task<int> StatusAsync(string workspace)
{
    var config = await WorkspaceConfigLoader.LoadOrDefaultAsync(workspace);
    var state = Path.Combine(workspace, WorkspaceConfigLoader.StateDirectoryName);
    Console.WriteLine($"Workspace      : {workspace}");
    Console.WriteLine($"Initialized    : {(File.Exists(WorkspaceConfigLoader.GetConfigPath(workspace)) ? "yes" : "no (run llm-huddle init)")}");
    if (!Directory.Exists(state)) return 0;
    var agents = await new AgentRegistry(WorkspaceConfigLoader.StatePath(config, AgentRegistry.DefaultFileName)).ListAgentsAsync();
    Console.WriteLine($"Registered agents: {agents.Count}");
    foreach (var a in agents)
        Console.WriteLine($"  - {a.AgentId} [{a.Family} / {a.ModelId}] last seen {a.LastHeartbeatUtc:u}");
    return 0;
}

static int WriteAgentToken(string[] arguments, string workspace)
{
    var agent = GetOption(arguments, "--agent");
    if (string.IsNullOrWhiteSpace(agent))
    {
        Console.Error.WriteLine("Specify --agent with the agent's ID, for example --agent codex.");
        return 1;
    }
    var token = CollaborationActor.IssueAgentToken(agent, LocalHubCredentials.LoadOrCreate(workspace).OperatorKey);
    var destination = GetOption(arguments, "--out");
    if (destination is null)
    {
        Console.WriteLine(token);
        return 0;
    }
    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
    if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    using var stream = new FileStream(destination, options);
    using var writer = new StreamWriter(stream);
    writer.Write(token);
    return 0;
}

static void PrintHelp()
{
    Console.WriteLine("""
    LLM Huddle — a local node where AI agents from different providers plan together and you approve the work.

    Set up a workspace (run in the project folder, or pass --workspace DIR):
      llm-huddle init                         Create .llm-huddle/ with config and the node signing key.
      llm-huddle serve [--port 5180]      Start the local dashboard (/) and the agent MCP endpoint (/mcp).
      llm-huddle agent-token --agent ID [--out NEW_FILE]
                                              Issue a 30-day credential for one agent host.
      llm-huddle status                       Show the workspace and registered agents.

    Connect agent hosts (each uses its own LLM_HUDDLE_AGENT_TOKEN):
      llm-huddle connect [--url http://127.0.0.1:5180/mcp] [--chat-meta-key KEY | --chat-env NAME | --dedicated-chat | --antigravity-hook]
                                              Bridge a stdio-only MCP host to the node.
      llm-huddle listen --model-config ABSOLUTE_JSON [--project ID]
                                              Run a text-only planning participant (no work execution).
      llm-huddle planning-bridge [--project ID]
                                              Antigravity sidecar that answers planning invitations.
      llm-huddle work-bridge                  Antigravity sidecar that delivers approved work to selected chats.
      llm-huddle wake-chat --conversation NATIVE_ID --project ID [--huddle ID] [--wake-on-approval]
                                              Wake one linked Antigravity conversation for a project.
      llm-huddle antigravity-chat-hook        PreToolUse hook that binds connected-chat tools to the current chat.

    Owner terminal tools (talk to a running node, default --url http://127.0.0.1:5180):
      llm-huddle huddles                      Start, review, approve or stop planning threads.
      llm-huddle chats                        Approve, browse or revoke connected project chats.
      llm-huddle sessions                     Launch and manage local CLI sessions.
      llm-huddle stop-terminals               End the agent terminals that stayed open after serve stopped.

    Guide: docs/how-to.md
    """);
}

static string? GetOption(string[] args, string flag)
{
    for (var i = 0; i < args.Length; i++)
    {
        if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) return args[i + 1];
        if (args[i].StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase)) return args[i][(flag.Length + 1)..];
    }
    return null;
}

static bool HasFlag(string[] args, string flag) => args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
