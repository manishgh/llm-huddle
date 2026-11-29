using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using LlmHuddle.Cli;
using LlmHuddle.Cli.Server;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Worker;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Execution;
using LlmHuddle.Infrastructure.Persistence;

var command = args.Length > 0 && !args[0].StartsWith('-')
    ? args[0].ToLowerInvariant()
    : "mcp";

var workspaceOpt = GetOption(args, "--workspace") ?? Directory.GetCurrentDirectory();
var explicitBusOpt = GetOption(args, "--bus") ?? GetOption(args, "--db");
if (command == "antigravity-chat-hook")
    return await AntigravityChatHook.RunAsync(Console.In, Console.Out);
if (command == "listen")
    return await NativePlanningListener.RunAsync(GetOption(args, "--url") ?? "http://127.0.0.1:5180/mcp", workspaceOpt,
        GetOption(args, "--model-config"), GetOption(args, "--project"));
if (command == "wake-chat")
    return await AntigravityPlanningWake.RunAsync(GetOption(args, "--conversation") ?? "", workspaceOpt,
        GetOption(args, "--url") ?? "http://127.0.0.1:5180/mcp", GetOption(args, "--project") ?? "", huddleId: GetOption(args, "--huddle"), wakeOnApproval: HasFlag(args, "--wake-on-approval"),
        nativeWorkspace:GetOption(args,"--native-workspace"),allowNewChats:HasFlag(args,"--allow-new-chats"));
if(command=="planning-bridge")
    return await AntigravityPlanningBridge.RunAsync(workspaceOpt,GetOption(args,"--url")??"http://127.0.0.1:5180/mcp",GetOption(args,"--project"));
if(command=="work-bridge")
    return await AntigravityPlanningBridge.RunAsync(workspaceOpt,GetOption(args,"--url")??"http://127.0.0.1:5180/mcp",workOnly:true);

if (command == "connect")
{
    return await LocalMcpConnection.RunAsync(
        GetOption(args, "--url") ?? "http://127.0.0.1:5180/mcp",
        GetOption(args, "--chat-meta-key") ?? Environment.GetEnvironmentVariable("LLM_HUDDLE_CHAT_META_KEY"),
        GetOption(args, "--chat-env"),
        HasFlag(args, "--dedicated-chat"),
        HasFlag(args, "--antigravity-hook") || Environment.GetEnvironmentVariable("LLM_HUDDLE_CHAT_HOOK") == "antigravity");
}
if (command == "sessions")
    return await ManagedSessionsCli.RunAsync(GetOption(args, "--url") ?? "http://127.0.0.1:5180", ReadHidden);
if (command is "chats" or "chat-connections")
    return await ConnectedChatsCli.RunAsync(GetOption(args, "--url") ?? "http://127.0.0.1:5180", ReadHidden);
if (command == "huddles")
    return await PlanningHuddlesCli.RunAsync(GetOption(args, "--url") ?? "http://127.0.0.1:5180", ReadHidden);

var config = await WorkspaceConfigLoader.LoadOrDefaultAsync(workspaceOpt);
var busOptions = BusConnectionOptions.Resolve(explicitBusOpt, config.BusUri, workspaceOpt);

switch (command)
{
    case "mcp":
        await RunMcpStdioServerAsync(args, busOptions, config);
        return 0;

    case "serve":
        await RunHttpAndA2aHubAsync(args, busOptions, config);
        return 0;

    case "agent-token":
        return WriteAgentToken(args, workspaceOpt);

    case "set-dashboard-password":
        return ConfigureDashboardPassword(args, workspaceOpt);

    case "worker":
        return await RunAutonomousWorkerAsync(args, busOptions, config);

    case "init":
        await RunInitAsync(explicitBusOpt, workspaceOpt, config);
        return 0;

    case "status":
        await RunStatusAsync(busOptions, config);
        return 0;

    case "agent-card":
        var publicUrl = GetOption(args, "--url") ?? "http://localhost:5180";
        Console.WriteLine(JsonSerializer.Serialize(RelayHttpHub.BuildAgentCard(publicUrl), RelayJson.IndentedOptions));
        return 0;

    case "help":
    case "--help":
    case "-h":
        PrintHelp();
        return 0;

    default:
        Console.Error.WriteLine($"Unknown command '{command}'.");
        PrintHelp();
        return 1;
}

static async Task RunMcpStdioServerAsync(
    string[] rawArgs,
    BusConnectionOptions busOptions,
    RelayWorkspaceConfig config)
{
    var builder = Host.CreateApplicationBuilder(rawArgs);

    // CRITICAL: Keep stdout 100% pure JSON-RPC 2.0 by routing all logs to stderr
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(opts =>
    {
        opts.LogToStandardErrorThreshold = LogLevel.Trace;
    });
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

    builder.Services.AddLlmHuddleCore(busOptions, config);
    builder.Services
        .AddMcpServer()
        .WithStdioServerTransport()
        .WithHuddleAgentPolicy()
        .WithToolsFromAssembly();

    using var host = builder.Build();
    await host.Services.GetRequiredService<IRelayStore>().InitializeAsync();
    await host.RunAsync();
}

static async Task RunHttpAndA2aHubAsync(
    string[] rawArgs,
    BusConnectionOptions busOptions,
    RelayWorkspaceConfig config)
{
    var bind = GetOption(rawArgs, "--bind") ?? "127.0.0.1";
    var portStr = GetOption(rawArgs, "--port") ?? "5180";
    if (!int.TryParse(portStr, out var port) || port is < 1 or > 65535)
        throw new ArgumentException("--port must be between 1 and 65535.");

    var apiKey = GetOption(rawArgs, "--api-key") ?? Environment.GetEnvironmentVariable(BusConnectionOptions.ApiKeyEnvironmentVariableName);
    var listenUrl = GetOption(rawArgs, "--url") ?? new UriBuilder("http", bind, port).Uri.GetLeftPart(UriPartial.Authority);
    var credentials = LocalHubCredentials.LoadOrCreate(config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory(), apiKey);
    var password = new LocalDashboardPassword(config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory());
    var security = new HubSecurityOptions(credentials.AgentKey, credentials.OperatorKey) { DashboardPassword = password };

    await using var app = RelayHttpHub.BuildWebApplication(busOptions, config, listenUrl, securityOptions: security);
    await app.Services.GetRequiredService<IRelayStore>().InitializeAsync();

    Console.WriteLine($"LLM Huddle Hub listening on {listenUrl}");
    Console.WriteLine($"  Backing Bus : {busOptions.Kind}");
    Console.WriteLine($"  Projects    : {listenUrl}/");
    Console.WriteLine($"  MCP endpoint: {listenUrl}/mcp");
    Console.WriteLine($"  Dashboard owner: {Environment.UserName}");
    Console.WriteLine(password.IsConfigured ? "  Dashboard sign-in is configured." : "  First sign-in: open the dashboard and choose Set up dashboard, or run set-dashboard-password in your terminal.");
    Console.WriteLine($"  Bus API/SSE : {listenUrl}/api/v1/events");
    Console.WriteLine($"  A2A Card    : {listenUrl}/.well-known/agent-card.json");
    Console.WriteLine($"  A2A RPC     : {listenUrl}/a2a/v1");
    await app.RunAsync();
}

static int WriteAgentToken(string[] arguments, string workspace)
{
    var agent = GetOption(arguments, "--agent");
    if (string.IsNullOrWhiteSpace(agent))
    {
        Console.Error.WriteLine("Specify --agent with the agent's registered ID.");
        return 1;
    }
    var credentials = LocalHubCredentials.LoadOrCreate(workspace);
    var token = CollaborationActor.IssueAgentToken(agent, credentials.OperatorKey);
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

static int ConfigureDashboardPassword(string[] arguments, string workspace)
{
    var passwordStore = new LocalDashboardPassword(workspace);
    if (HasFlag(arguments, "--generate"))
    {
        Console.WriteLine(passwordStore.SetGeneratedPassword());
        return 0;
    }
    if (Console.IsInputRedirected)
    {
        Console.Error.WriteLine("Open an interactive terminal to choose your dashboard password, or use --generate.");
        return 1;
    }
    Console.Error.WriteLine("Choose a dashboard password (12–256 characters). Changing it signs out existing browsers.");
    var password = ReadHidden("New password: ");
    if (password != ReadHidden("Confirm password: "))
    {
        Console.Error.WriteLine("The entries differ. Run the command again.");
        return 1;
    }
    try { passwordStore.SetPassword(password); }
    catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 1; }
    Console.WriteLine("Dashboard password saved. Sign in at the workspace dashboard.");
    return 0;
}

static string ReadHidden(string prompt)
{
    Console.Error.Write(prompt);
    var input = new System.Text.StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace && input.Length > 0) input.Length--;
        else if (!char.IsControl(key.KeyChar)) input.Append(key.KeyChar);
    }
    Console.Error.WriteLine();
    return input.ToString();
}

static async Task<int> RunAutonomousWorkerAsync(
    string[] rawArgs,
    BusConnectionOptions busOptions,
    RelayWorkspaceConfig config)
{
    var profileId = GetOption(rawArgs, "--profile") ?? "claude-cli";
    if (!config.Profiles.TryGetValue(profileId, out var profile))
    {
        Console.Error.WriteLine($"Profile '{profileId}' not found in configuration. Available: {string.Join(", ", config.Profiles.Keys)}");
        return 1;
    }

    var agentId = GetOption(rawArgs, "--agent-id") ?? $"worker-{profileId}";
    var rolesStr = GetOption(rawArgs, "--roles") ?? "Reviewer,Coder";
    var roles = AgentRole.None;
    foreach (var part in rolesStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        if (Enum.TryParse<AgentRole>(part, true, out var r))
        {
            roles |= r;
        }
    }

    if (roles == AgentRole.None)
    {
        roles = AgentRole.All;
    }

    var useWorktrees = HasFlag(rawArgs, "--worktrees");

    var services = new ServiceCollection();
    services.AddLlmHuddleCore(busOptions, config);
    await using var sp = services.BuildServiceProvider();

    var store = sp.GetRequiredService<IRelayStore>();
    await store.InitializeAsync();

    var coordinator = sp.GetRequiredService<RelayCoordinatorService>();
    var worker = new RelayAutonomousWorker(coordinator, agentId, profile, roles, useWorktrees);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };

    Console.WriteLine($"LLM Huddle worker '{agentId}' started (profile={profileId}, family={profile.Family}, roles={roles}, bus={busOptions.Kind}).");
    await worker.RunLoopAsync(cts.Token);
    return 0;
}

static async Task RunInitAsync(
    string? explicitBus,
    string workspaceRoot,
    RelayWorkspaceConfig config)
{
    if (!string.IsNullOrWhiteSpace(explicitBus))
    {
        config.BusUri = explicitBus;
    }

    var savedPath = await WorkspaceConfigLoader.SaveAsync(config, workspaceRoot);
    var resolved = BusConnectionOptions.Parse(config.BusUri, workspaceRoot);
    if (resolved.Kind == BusProviderKind.Sqlite)
    {
        var (store, notifier) = RelayBusFactory.Create(resolved);
        await using (store)
        await using (notifier)
        {
            await store.InitializeAsync();
        }
    }

    Console.WriteLine($"Initialized LLM Huddle configuration at: {savedPath}");
    Console.WriteLine($"Active Bus: {resolved.Kind} -> {resolved.DisplayTarget}");
    Console.WriteLine();
    Console.WriteLine("Add LLM Huddle MCP to Claude Code / Gemini CLI / Codex / Cursor (.mcp.json):");
    Console.WriteLine("""
    {
      "mcpServers": {
        "llm-huddle": {
          "command": "llm-huddle",
          "args": ["mcp", "--workspace", "."]
        }
      }
    }
    """);
}

static async Task RunStatusAsync(
    BusConnectionOptions busOptions,
    RelayWorkspaceConfig config)
{
    var services = new ServiceCollection();
    services.AddLlmHuddleCore(busOptions, config);
    await using var sp = services.BuildServiceProvider();

    var store = sp.GetRequiredService<IRelayStore>();
    await store.InitializeAsync();

    var seq = await store.GetLatestSequenceAsync();
    var agents = await store.ListAgentsAsync();
    var threads = await store.ListThreadsAsync(10);
    var reviews = await store.ListReviewSessionsAsync();
    var swarm = await store.ListSwarmTasksAsync();
    var leases = await store.ListActiveFileLeasesAsync();
    var telemetry = await store.GetCostTelemetryReportAsync();

    Console.WriteLine($"=== LLM Huddle Status ({busOptions.Kind}: {busOptions.DisplayTarget}) ===");
    Console.WriteLine($"Sequence         : #{seq}");
    Console.WriteLine($"Registered Agents: {agents.Count}");
    foreach (var a in agents)
    {
        Console.WriteLine($"  - {a.AgentId} [{a.Family} / {a.ModelId}] roles={a.Roles} billing={a.Billing}");
    }

    Console.WriteLine($"Active Threads   : {threads.Count}");
    Console.WriteLine($"Review Sessions  : {reviews.Count} (Awaiting={reviews.Count(r => r.State == ReviewState.AwaitingReview)}, Approved={reviews.Count(r => r.State == ReviewState.Approved)}, Escalated={reviews.Count(r => r.State == ReviewState.EscalatedToHuman)})");
    Console.WriteLine($"Swarm DAG Tasks  : {swarm.Count} (Ready={swarm.Count(t => t.State == SwarmTaskState.Ready)}, Leased={swarm.Count(t => t.State == SwarmTaskState.Leased)}, Completed={swarm.Count(t => t.State == SwarmTaskState.Completed)})");
    Console.WriteLine($"Active Leases    : {leases.Count}");
    Console.WriteLine($"Cost & Cache     : Calls={telemetry.TotalInvocations}, DedupHits={telemetry.DeduplicatedHits}, PrefixHitRatio={telemetry.PrefixCacheHitRatio:P1}, EstimatedMeteredUsd={telemetry.EstimatedMeteredCostUsd?.ToString("F4") ?? "unknown"}, BackendCalls={telemetry.BackendCalls}, Retries={telemetry.RetryAttempts}");
    Console.WriteLine($"Usage provenance : Provider={telemetry.ProviderReportedInputTokens}/{telemetry.ProviderReportedOutputTokens}, CLI estimate={telemetry.CliEstimatedInputTokens}/{telemetry.CliEstimatedOutputTokens}, Legacy estimate={telemetry.LegacyEstimatedInputTokens}/{telemetry.LegacyEstimatedOutputTokens}, Avoided estimate={telemetry.AvoidedInputTokens}/{telemetry.AvoidedOutputTokens} (input/output tokens)");
    Console.WriteLine($"Accepted Reviews : {telemetry.AcceptedAutomatedReviews}, CostPerAcceptedUsd={telemetry.MeteredCostPerAcceptedReviewUsd?.ToString("F6") ?? "unknown"}, InvalidVerdicts={telemetry.InvalidVerdicts}, Escalations={telemetry.HumanEscalations}");
}

static void PrintHelp()
{
    Console.WriteLine("""
    LLM Huddle — Cross-Model MCP, A2A & Swarm Coordination Engine

    Usage:
      llm-huddle mcp [--bus <uri>] [--workspace <dir>]
          Start the MCP stdio server (for Claude Code, Codex, Gemini, Antigravity, Cursor).

      llm-huddle connect [--url http://127.0.0.1:5180/mcp] [--chat-meta-key KEY | --chat-env NAME | --dedicated-chat | --antigravity-hook]
          Connect a stdio MCP host to the local node using its own LLM_HUDDLE_AGENT_TOKEN.

      llm-huddle sessions [--url http://127.0.0.1:5180]
          Launch and manage local CLI sessions from an interactive terminal.

      llm-huddle huddles [--url http://127.0.0.1:5180]
          Plan project goals with two or three participants; review and explicitly approve or stop work.

      llm-huddle listen --model-config ABSOLUTE_JSON [--project PROJECT_ID] [--workspace DIR] [--url http://127.0.0.1:5180/mcp]
          Run an explicitly configured text-only participant for bounded planning replies; no work execution.

      llm-huddle wake-chat --conversation NATIVE_ID --project PROJECT_ID [--huddle HUDDLE_32_HEX_ID] [--wake-on-approval] [--native-workspace ABSOLUTE_DIR] [--allow-new-chats] [--workspace DIR] [--url http://127.0.0.1:5180/mcp]
      llm-huddle planning-bridge [--project PROJECT_ID] [--workspace DIR] [--url http://127.0.0.1:5180/mcp]
      llm-huddle work-bridge [--workspace DIR] [--url http://127.0.0.1:5180/mcp]
          Use an explicitly configured Antigravity host adapter to wake one selected native conversation.

      llm-huddle chats [--url http://127.0.0.1:5180]
          Select existing project chats, approve scoped connections, browse messages or revoke access.

      llm-huddle antigravity-chat-hook
          Process a configured Antigravity PreToolUse hook on stdin; does not change host configuration.

      llm-huddle serve [--workspace <dir>] [--port 5180] [--bus <sqlite|postgres|memory uri>]
          Start the local projects dashboard (/), Streamable HTTP MCP (/mcp), bus and A2A endpoints.

      llm-huddle agent-token --agent <id> [--workspace <dir>] [--out <new-private-file>]
          Issue a 30-day collaboration credential for one agent. The default output is the secret itself.

      llm-huddle set-dashboard-password [--workspace <dir>] [--generate]
          Choose a password privately in your terminal, or save a generated one and print its file location.

      llm-huddle worker --profile <id> [--agent-id <id>] [--roles Reviewer,Coder] [--worktrees] [--bus <uri>]
          Run an autonomous background worker backed by a subscription CLI or metered API.

      llm-huddle init [--bus <uri>] [--workspace <dir>]
          Create .llm-huddle/config.json and initialize local bus storage.

      llm-huddle status [--bus <uri>]
          Show active agents, threads, reviews, swarm tasks, file leases, and cache savings.

      llm-huddle agent-card [--url http://localhost:5180]
          Print the A2A Agent Card JSON descriptor.

    Supported --bus / LLM_HUDDLE_BUS URIs:
      sqlite://.llm-huddle/huddle.db                  (Default zero-config local WAL store)
      postgres://user:pass@localhost:5432/llm_huddle  (Distributed PostgreSQL SKIP LOCKED + LISTEN/NOTIFY)
      http://localhost:5180                           (Remote/container SSE client via llm-huddle serve)
      memory://default                                (Ephemeral in-memory store)
    """);
}

static string? GetOption(string[] args, string flag)
{
    for (var i = 0; i < args.Length; i++)
    {
        if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
        {
            return args[i + 1];
        }

        if (args[i].StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase))
        {
            return args[i][(flag.Length + 1)..];
        }
    }

    return null;
}

static bool HasFlag(string[] args, string flag) =>
    args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
