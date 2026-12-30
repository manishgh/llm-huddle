using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Tests;

/// <summary>"Create project" is one request: the owner chooses the agents and the approval once.</summary>
public sealed class ProjectStartTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("huddle-start-").FullName;
    private static string Id() => Guid.NewGuid().ToString("D");
    public void Dispose()
    {
        try { foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal); Directory.Delete(_root, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private sealed class Tool(string host, ModelFamily family) : INativeHostAdapter, IHostProjectAdapter
    {
        public int Created;
        public string Status { get; init; } = "confirmed";
        public NativeHostInfo Info => new(host, host, true, true, true, "Fixture", true);
        public ModelFamily Family => family;
        public HostProjectCapability Capability => new(host, host, true, true, true, "Fixture");
        public bool VerifyExisting(string nativeId, string workspace) => true;
        public Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope, NativeDestination destination, string instruction, CancellationToken ct) => throw new NotSupportedException();
        public Task<NativeHostProjectResult> CreateNativeAsync(HostProjectBinding binding, string displayName, CancellationToken ct)
        { Interlocked.Increment(ref Created); return Task.FromResult(new NativeHostProjectResult(Status, "Detail", "native-" + host, DefaultThreadId: Id())); }
    }

    [Theory]
    [InlineData("auto", "confirmed")]
    [InlineData("ask", "uncertain")]
    public async Task OneRequestSetsUpEveryAgentAndSendsTheMessageOnce(string approval, string codexStatus)
    {
        var (codex, claude) = (new Tool("codex", ModelFamily.CodexGpt) { Status = codexStatus }, new Tool("claude", ModelFamily.Claude));
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var destinations = new NativeDestinationStore(Path.Combine(_root, "destinations.db"));
        var bindings = new HostProjectStore(Path.Combine(_root, "destinations.db"));
        var config = new WorkspaceConfig { ResolvedWorkspaceRoot = _root };
        var agents = TestAgents.Create();
        var native = new NativeDestinationService(destinations, plans, agents, config, [codex, claude]);
        var team = new ProjectTeam(native, destinations, plans, new ProjectPlanningConnectionStore(Path.Combine(_root, "connections.db")), agents, config);
        var hosts = new HostProjectService(bindings, destinations, [codex, claude], config);
        var projects = new SqliteCollaborationService(Path.Combine(_root, "projects.db"));
        var folder = Path.Combine(_root, "app");
        var start = new StartProject("App", folder, true, [new("codex"), new("claude")], Id(), "Build it", approval);
        Task<StartedProject> Run(StartProject s) => ProjectStart.RunAsync(s, projects, hosts, destinations, team, plans, default);

        await Assert.ThrowsAsync<ArgumentException>(() => Run(start with { WorkspacePath = Path.Combine(_root, "no", "parent") }));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(start with { Agents = [] }));
        Assert.Empty(await projects.ListProjectsAsync());

        var made = await Run(start);
        var again = await Run(start);
        Assert.Equal((made.ProjectId, made.ThreadId), (again.ProjectId, again.ThreadId));
        Assert.Single(await projects.ListProjectsAsync());
        Assert.Equal((1, 1), (codex.Created, claude.Created));
        Assert.Equal(["claude", "codex"], bindings.List(made.ProjectId).Select(b => b.Host).Order());
        Assert.Equal(codexStatus == "confirmed" ? [] : ["codex: Detail"], made.Problems);
        Assert.True(GitWorktrees.Exists(folder));

        var thread = plans.Get(made.ProjectId, made.ThreadId!)!;
        Assert.Equal(["claude", "codex"], thread.Huddle.Participants.Select(p => p.AgentId).Order());
        Assert.Equal("Build it", Assert.Single(thread.Events, e => e.Kind == "owner.message").Message);
        Assert.True(team.ReadWorkMode(made.ProjectId) is { AllowEdits: true } mode && mode.Approval == approval && mode.Folder == folder);
    }
}
