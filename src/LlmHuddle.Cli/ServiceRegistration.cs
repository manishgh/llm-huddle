using Microsoft.Extensions.DependencyInjection;
using LlmHuddle.Cli.Security;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Infrastructure;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.Connectors;
using LlmHuddle.Infrastructure.ManagedSessions;

namespace LlmHuddle.Cli;

public static class ServiceRegistration
{
    /// <summary>Registers the node's stores, host adapters and planning services. All state lives under <c>.llm-huddle/</c>.</summary>
    public static IServiceCollection AddLlmHuddleCore(this IServiceCollection services, WorkspaceConfig config, string? operatorKey = null, int? agentPort = null)
    {
        var root = config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory();
        string State(string file) => WorkspaceConfigLoader.StatePath(config, file);

        services.AddSingleton(config);
        services.AddSingleton(_ => new AgentRegistry(State(AgentRegistry.DefaultFileName)));
        services.AddSingleton<AgentActivityLog>();
        static IReadOnlyDictionary<string, string> TerminalAgent(string host, string agent) => AgentIdentity.Environment(agent);
        services.AddSingleton<IManagedSessionManager>(_ => config.KeepTerminalsRunning && !string.IsNullOrEmpty(operatorKey)
            ? new TerminalHostClient(root, TerminalHost.KeyFor(operatorKey), config.ManagedCliProviders, TerminalAgent)
            : new PtyManagedSessionManager(root, Environment.UserName, config.ManagedCliProviders, agentEnvironment: TerminalAgent));

        var planningDatabase = State("planning.db");
        services.AddSingleton(_ => new PlanningHuddleStore(planningDatabase));
        services.AddSingleton(_ => new PlanningCallLedger(planningDatabase));
        services.AddSingleton(_ => new ProjectContextStore(planningDatabase));
        services.AddSingleton<ProjectContext>();
        services.AddSingleton(sp => new ProjectMemory(sp.GetRequiredService<PlanningHuddleStore>(), State("memory"), ProjectMemory.Find()));
        services.AddSingleton(sp => new SqliteCollaborationService(State("collaboration.db"), sp.GetRequiredService<PlanningHuddleStore>()));
        services.AddSingleton<ICollaborationService>(sp => sp.GetRequiredService<SqliteCollaborationService>());
        services.AddSingleton<ICollaborationOperator>(sp => sp.GetRequiredService<SqliteCollaborationService>());
        services.AddSingleton(_ => new ChatConnectionStore(State("chat-connections.db")));
        services.AddSingleton(_ => new NativeDestinationStore(State("native-destinations.db"), configuredProgress: config.CodexProgressGrants));
        services.AddSingleton(sp => new RemoteComputers(sp.GetRequiredService<NativeDestinationStore>(), agentPort));
        services.AddSingleton(_ => new HostProjectStore(State("native-destinations.db")));
        services.AddSingleton(_ => new ProjectPlanningConnectionStore(State("project-planning.db")));

        services.AddSingleton<IHostProjectAdapter, AntigravityHostProjectAdapter>();
        services.AddSingleton<IHostProjectAdapter>(_ => new FolderHostProjectAdapter("gemini", "Gemini CLI", "gemini", "Google"));
        services.AddSingleton<IHostProjectAdapter, CodexHostProjectAdapter>();
        services.AddSingleton<IHostProjectAdapter>(_ => new ClaudeHostProjectAdapter());
        foreach (var extra in new[] { ("cursor", "Cursor", "cursor", "Cursor"), ("ollama", "Ollama", "ollama", "Local") })
        {
            var (hostId, hostLabel, cmd, vendor) = extra;
            if (LocalHostDiscovery.HasDesktop(hostId) || LocalHostDiscovery.HasCli(cmd))
                services.AddSingleton<IHostProjectAdapter>(_ => new FolderHostProjectAdapter(hostId, hostLabel, cmd, vendor));
        }
        foreach (var custom in config.ManagedCliProviders)
        {
            if (custom.ProviderId is "codex" or "claude" or "gemini" or "antigravity" or "agy" or "cursor" or "ollama") continue;
            var customId = custom.ProviderId;
            var customName = custom.DisplayName;
            var customCmd = custom.Command;
            services.AddSingleton<IHostProjectAdapter>(_ => new FolderHostProjectAdapter(customId, customName, customCmd, "Custom"));
        }
        services.AddSingleton<HostProjectService>();
        services.AddSingleton<INativePlanningCaller, CodexPlanningCaller>();
        services.AddSingleton<INativePlanningCaller, ClaudePlanningCaller>();
        services.AddSingleton<INativePlanningCaller>(_ => new GeminiCliPlanningCaller());
        services.AddSingleton<INativePlanningCaller>(provider => new AntigravityAppPlanningCaller(provider.GetRequiredService<AntigravityApp>(), provider.GetRequiredService<AntigravityCallStore>(),
            provider.GetRequiredService<AntigravityAdapter>, provider.GetRequiredService<NativeDestinationStore>(), new AntigravityPlanningCaller()));
        static string ToolHome(string variable, string folder) =>
            Environment.GetEnvironmentVariable(variable) ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), folder);
        services.AddSingleton(new ExistingSessionCatalog(ToolHome("CODEX_HOME", ".codex"), ToolHome("CLAUDE_CONFIG_DIR", ".claude"), ToolHome("GEMINI_CONFIG_DIR", ".gemini"),
            host => InstalledCliNativeAdapter.ResolveInstalled(host) is not null));
        services.AddSingleton<SessionLinks>();
        services.AddSingleton<INativeHostAdapter>(provider => new InstalledCliNativeAdapter("codex", InstalledCliNativeAdapter.ResolveInstalled("codex"),
            Path.Combine(ToolHome("CODEX_HOME", ".codex"), "sessions"),
            allowsProgress: provider.GetRequiredService<NativeDestinationStore>().AllowsCodexProgress,
            activity: provider.GetRequiredService<AgentActivityLog>(),
            projectChats: new CodexProjectChats(provider.GetRequiredService<HostProjectStore>(), provider.GetRequiredService<PlanningHuddleStore>(),
                () => InstalledCliNativeAdapter.ResolveInstalled("codex"))));
        services.AddSingleton<INativeHostAdapter>(provider => new InstalledCliNativeAdapter("claude", InstalledCliNativeAdapter.ResolveInstalled("claude"),
            Path.Combine(ToolHome("CLAUDE_CONFIG_DIR", ".claude"), "projects"),
            activity: provider.GetRequiredService<AgentActivityLog>(),
            projectChats: new ClaudeProjectChats(provider.GetRequiredService<HostProjectStore>(), provider.GetRequiredService<PlanningHuddleStore>(),
                Path.Combine(ToolHome("CLAUDE_CONFIG_DIR", ".claude"), "projects"))));
        services.AddSingleton<INativeHostAdapter>(provider => new InstalledCliNativeAdapter("gemini",
            InstalledCliNativeAdapter.ResolveInstalled("gemini"),
            Path.Combine(ToolHome("GEMINI_CONFIG_DIR", ".gemini"), "sessions"),
            sessionFile: provider.GetRequiredService<ExistingSessionCatalog>().GeminiFile, activity: provider.GetRequiredService<AgentActivityLog>()));
        services.AddSingleton(provider => new AntigravityApp(ToolHome("GEMINI_CONFIG_DIR", ".gemini"), root, () => provider.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault() ?? "http://127.0.0.1:5180"));
        services.AddSingleton(_ => new AntigravityCallStore(State("antigravity-calls.db")));
        services.AddSingleton(provider => new AntigravityAdapter(provider.GetRequiredService<AntigravityApp>(), provider.GetRequiredService<AntigravityCallStore>(),
            new InstalledCliNativeAdapter("agy", InstalledCliNativeAdapter.ResolveInstalled("agy"), Path.Combine(ToolHome("GEMINI_CONFIG_DIR", ".gemini"), "antigravity-cli"),
                activity: provider.GetRequiredService<AgentActivityLog>(),
                nativeProject: (scope, d, ct) => AntigravityHostProjectAdapter.ProjectForChatAsync(provider.GetRequiredService<HostProjectStore>(), scope.ProjectId, d.WorkspacePath, ct)),
            provider.GetRequiredService<HostProjectStore>(), provider.GetRequiredService<AgentActivityLog>()));
        services.AddSingleton<INativeHostAdapter>(provider => provider.GetRequiredService<AntigravityAdapter>());
        services.AddSingleton<INativeHostAdapter>(_ => new AntigravityDestinationHost(root));
        services.AddSingleton<IAntigravityDesktopLauncher, AntigravityDesktopLauncher>();
        services.AddSingleton<NativeDestinationService>();
        services.AddSingleton<ProjectApprovalPolicyService>();
        services.AddSingleton<ProjectTeam>();
        services.AddSingleton<Func<ProjectTeam>>(provider => provider.GetRequiredService<ProjectTeam>);
        services.AddSingleton<McpTools.PlanningListenerPresence>();
        services.AddSingleton<PlanningParticipantCatalog>();

        // Text-only API planners. They have no shell, file or work execution path.
        services.AddSingleton<IModelBackend, AnthropicApiBackend>();
        services.AddSingleton<IModelBackend, OpenAiCompatibleBackend>();
        services.AddSingleton<IModelBackend, GeminiApiBackend>();

        services.AddHttpContextAccessor();
        services.AddScoped<CollaborationActor>();
        return services;
    }
}
