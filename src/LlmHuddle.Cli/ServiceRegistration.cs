using Microsoft.Extensions.DependencyInjection;

using LlmHuddle.Cli.Security;

using LlmHuddle.Cli.Server;

using LlmHuddle.Core.Configuration;

using LlmHuddle.Core.Interfaces;

using LlmHuddle.Core.Services;

using LlmHuddle.Infrastructure.Connectors;

using LlmHuddle.Infrastructure.Execution;

using LlmHuddle.Infrastructure.Persistence;

using LlmHuddle.Core.Collaboration;

using LlmHuddle.Infrastructure.Collaboration;

using LlmHuddle.Core.ManagedSessions;

using LlmHuddle.Infrastructure.ManagedSessions;



namespace LlmHuddle.Cli;



public static class ServiceRegistration

{

    public static IServiceCollection AddLlmHuddleCore(

        this IServiceCollection services,

        BusConnectionOptions busOptions,

        RelayWorkspaceConfig config)

    {

        var (store, notifier) = RelayBusFactory.Create(busOptions);



        services.AddSingleton(busOptions);

        services.AddSingleton(config);

        services.AddSingleton<IManagedSessionManager>(_ => new PtyManagedSessionManager(

            config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory(), Environment.UserName, config.ManagedCliProviders));

        // Collaboration belongs to this local node/workspace, independent of the pluggable chat bus.

        services.AddSingleton(sp => new SqliteCollaborationService(Path.Combine(

            config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory(), ".llm-huddle", "collaboration.db"), sp.GetRequiredService<PlanningHuddleStore>()));

        services.AddSingleton(_ => new ChatConnectionStore(Path.Combine(

            config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory(), ".llm-huddle", "chat-connections.db")));

        var planningDatabase = Path.Combine(config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory(), ".llm-huddle", "planning.db");

        services.AddSingleton(_ => new PlanningHuddleStore(planningDatabase));

        services.AddSingleton(_ => new PlanningCallLedger(planningDatabase));

        services.AddSingleton(_ => new NativeDestinationStore(Path.Combine(config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory(), ".llm-huddle", "native-destinations.db"), configuredProgress: config.CodexProgressGrants));
        services.AddSingleton(_ => new HostProjectStore(Path.Combine(config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory(), ".llm-huddle", "native-destinations.db")));
        services.AddSingleton<ICodexDesktopLauncher,CodexDesktopLauncher>();
        services.AddSingleton<IHostProjectAdapter,CodexHostProjectAdapter>();
        services.AddSingleton<IHostProjectAdapter>(_ => new FolderHostProjectAdapter("claude","Claude Code","claude"));
        services.AddSingleton<IHostProjectAdapter,AntigravityHostProjectAdapter>();
        services.AddSingleton<HostProjectService>();
        services.AddSingleton(_ => new ProjectPlanningConnectionStore(Path.Combine(config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory(), ".llm-huddle", "project-planning.db")));
        services.AddSingleton<INativePlanningCaller,CodexPlanningCaller>();

        services.AddSingleton<INativeHostAdapter>(provider => new InstalledCliNativeAdapter("codex", InstalledCliNativeAdapter.ResolveInstalled("codex"),

            Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"), "sessions"),
            allowsProgress: provider.GetRequiredService<NativeDestinationStore>().AllowsCodexProgress));

        services.AddSingleton<INativeHostAdapter>(_ => new InstalledCliNativeAdapter("claude", InstalledCliNativeAdapter.ResolveInstalled("claude"),

            Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"), "projects")));

        services.AddSingleton<INativeHostAdapter>(_ => new AntigravityDestinationHost(config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory()));

        services.AddSingleton<IAntigravityDesktopLauncher,AntigravityDesktopLauncher>();
        services.AddSingleton<NativeDestinationService>();
        services.AddSingleton<ProjectApprovalPolicyService>();

        services.AddSingleton<McpTools.PlanningListenerPresence>();

        services.AddSingleton<PlanningParticipantCatalog>();

        services.AddSingleton<ICollaborationService>(provider => provider.GetRequiredService<SqliteCollaborationService>());

        services.AddSingleton<ICollaborationOperator>(provider => provider.GetRequiredService<SqliteCollaborationService>());

        services.AddHttpContextAccessor();

        services.AddScoped<CollaborationActor>();

        services.AddSingleton<IRelayStore>(store);

        services.AddSingleton<IRelayEventNotifier>(notifier);



        services.AddSingleton<IModelBackend, CliSubprocessBackend>();

        services.AddSingleton<IModelBackend, AnthropicApiBackend>();

        services.AddSingleton<IModelBackend, OpenAiCompatibleBackend>();

        services.AddSingleton<IModelBackend, GeminiApiBackend>();



        services.AddSingleton<IPreflightRunner, ProcessPreflightRunner>();

        services.AddSingleton<IWorktreeManager, GitWorktreeManager>();

        services.AddSingleton<RelayCoordinatorService>();



        return services;

    }

}

