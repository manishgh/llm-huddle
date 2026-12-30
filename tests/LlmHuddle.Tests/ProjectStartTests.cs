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
        var context = new ProjectContextStore(Path.Combine(_root, "plans.db"));
        var none = new ExistingSessionCatalog(_root, _root, _root, _ => true);
        var folder = Path.Combine(_root, "app");
        var start = new StartProject("App", folder, true, [new("codex"), new("claude")], Id(), "Build it", approval);
        Task<StartedProject> Run(StartProject s) => ProjectStart.RunAsync(s, projects, hosts, destinations, team, plans, context, none, default);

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

    [Fact]
    public async Task RelatedRepositoriesGetOneAgentEachAndPairsKeepTheirChats()
    {
        var (codex, claude) = (new Tool("codex", ModelFamily.CodexGpt), new Tool("claude", ModelFamily.Claude));
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var context = new ProjectContextStore(Path.Combine(_root, "plans.db"));
        var destinations = new NativeDestinationStore(Path.Combine(_root, "destinations.db"));
        var bindings = new HostProjectStore(Path.Combine(_root, "destinations.db"));
        var config = new WorkspaceConfig { ResolvedWorkspaceRoot = _root };
        var agents = TestAgents.Create();
        var projects = new SqliteCollaborationService(Path.Combine(_root, "projects.db"));
        var shared = new ProjectContext(context, plans, projects);
        var native = new NativeDestinationService(destinations, plans, agents, config, [codex, claude], context: shared);
        var team = new ProjectTeam(native, destinations, plans, new ProjectPlanningConnectionStore(Path.Combine(_root, "connections.db")), agents, config, context: shared);
        var hosts = new HostProjectService(bindings, destinations, [codex, claude], config);
        var (api, app) = (Directory.CreateDirectory(Path.Combine(_root, "api")).FullName, Directory.CreateDirectory(Path.Combine(_root, "app")).FullName);
        var chat = Id();
        var home = Directory.CreateDirectory(Path.Combine(_root, "claude-home", "projects", "app")).FullName;
        File.WriteAllText(Path.Combine(home, chat + ".jsonl"), System.Text.Json.JsonSerializer.Serialize(new { type = "user", sessionId = chat, cwd = app, timestamp = "2026-12-01T10:00:00Z", message = new { role = "user", content = "Fix the menu" } }) + "\n");
        var sessions = new ExistingSessionCatalog(Path.Combine(_root, "none"), Path.Combine(_root, "claude-home"), Path.Combine(_root, "none"), _ => true);
        Task<StartedProject> Run(StartProject s) => ProjectStart.RunAsync(s, projects, hosts, destinations, team, plans, context, sessions, default);
        var start = new StartProject("Both", null, false, [new("codex", Folder: api), new("claude", Folder: app)], Id(), null,
            Roles: new("chosen", new Dictionary<string, string> { ["claude"] = "manager", ["codex"] = "reviewer" }), Threads: [new("Menu", new Dictionary<string, string> { ["claude"] = chat })]);

        await Assert.ThrowsAsync<ArgumentException>(() => Run(start with { Agents = [new("codex", Folder: api), new("claude", Folder: "https://me:secret@example.com/a/b.git")], WorkspacePath = _root }));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(start with { Threads = [new("Menu", new Dictionary<string, string> { ["codex"] = chat })] }));
        Assert.Empty(await projects.ListProjectsAsync());

        var made = await Run(start);
        Assert.Empty(made.Problems);
        Assert.Equal((made.ProjectId, made.ThreadId), ((await Run(start)).ProjectId, (await Run(start)).ThreadId));
        Assert.Equal("Menu", plans.Get(made.ProjectId, made.ThreadId!)!.Huddle.Title);
        Assert.Equal((api, app), (context.Folders(made.ProjectId)["codex"], context.Folders(made.ProjectId)["claude"]));
        Assert.Equal("claude", shared.Manager(made.ProjectId));
        var status = await native.ChatStatusAsync(plans.Get(made.ProjectId, made.ThreadId!)!, default);
        Assert.Equal((app, chat), (status.Single(d => d.AgentId == "claude").WorkspacePath, status.Single(d => d.AgentId == "claude").ForkFrom));
        Assert.Equal((api, null), (status.Single(d => d.AgentId == "codex").WorkspacePath, status.Single(d => d.AgentId == "codex").ForkFrom));
        Assert.Null((await native.ChatStatusAsync(plans.FindDefaultThread(made.ProjectId) is { } general ? plans.Get(made.ProjectId, general.HuddleId)! : null!, default))[0].ForkFrom);
        await team.SetWorkModeAsync(made.ProjectId, new("ask", true, Id()), default);
        Assert.Equal([api, app], destinations.CurrentProjectDefaults(made.ProjectId, ["claude", "codex"]).Select(d => d.WorkspacePath).Order());
    }

    [Fact]
    public async Task AGitAddressIsCopiedOnceAndAnotherFolderIsNeverTouched()
    {
        var origin = Directory.CreateDirectory(Path.Combine(_root, "origin", "shop.git")).FullName;
        await GitWorktrees.InitAsync(origin, default);
        // Git reads this address from a folder on this computer, so the test needs no network.
        Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", "2");
        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", $"url.{new Uri(Path.Combine(_root, "origin")).AbsoluteUri}/.insteadOf");
        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", "https://git.huddle.test/");
        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_1", "protocol.file.allow");
        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_1", "always");
        try
        {
            var parent = Path.Combine(_root, "copies");
            var copy = await GitWorktrees.CloneAsync("https://git.huddle.test/shop.git", parent, default);
            Assert.Equal(Path.Combine(parent, "shop"), copy);
            Assert.True(GitWorktrees.Exists(copy));
            Assert.Equal(copy, await GitWorktrees.CloneAsync("https://git.huddle.test/shop.git", parent, default));
            await Assert.ThrowsAsync<ArgumentException>(() => GitWorktrees.CloneAsync("https://git.huddle.test/other/shop.git", parent, default));
            await Assert.ThrowsAsync<ArgumentException>(() => GitWorktrees.CloneAsync("ext::sh -c calc", parent, default));
            await Assert.ThrowsAsync<ArgumentException>(() => GitWorktrees.CloneAsync("https://token@git.huddle.test/shop.git", parent, default));
        }
        finally { foreach (var name in new[] { "GIT_CONFIG_COUNT", "GIT_CONFIG_KEY_0", "GIT_CONFIG_VALUE_0", "GIT_CONFIG_KEY_1", "GIT_CONFIG_VALUE_1" }) Environment.SetEnvironmentVariable(name, null); }
    }
}
