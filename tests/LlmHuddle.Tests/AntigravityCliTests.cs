using System.Text.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;

namespace LlmHuddle.Tests;

/// <summary>Antigravity answers through its own command, agy. It is not Gemini CLI: its options, its output and its agent are different.</summary>
public sealed class AntigravityCliTests : IDisposable
{
    private const string Chat = "055a398f-db14-4c5f-abbb-1bf03f8120a7";
    private readonly string _root = Directory.CreateTempSubdirectory("huddle-agy-").FullName;
    public void Dispose() => Directory.Delete(_root, true);
    private NativeDestination Work(string? chat = null, bool edits = false) => new("antigravity", "agy", chat is null ? "new" : "existing", chat, _root, "ready", "", AllowWorkspaceEdits: edits);

    private sealed class Tool(string host, ModelFamily family, bool available) : INativeHostAdapter
    {
        public NativeHostInfo Info => new(host, host, available, available, available, "Fixture", true);
        public ModelFamily Family => family;
        public bool VerifyExisting(string nativeId, string workspace) => true;
        public Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope, NativeDestination destination, string instruction, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ATurnUsesTheOptionsOfAgyAndStartsInTheProject()
    {
        var output = Path.Combine(_root, "call.json");
        var adapter = new InstalledCliNativeAdapter("agy", PtyManagedSessionManager.ResolveExecutable("dotnet"), _root, [typeof(FixtureAnchor).Assembly.Location, "--agy-fixture", output],
            nativeProject: (_, _, _) => Task.FromResult<string?>("project-1"));
        async Task<(string[] Arguments, string Prompt, NativeDispatchResult Result)> Turn(NativeDestination d, string text)
        {
            var result = await adapter.DispatchAsync(new("p", "h", "antigravity", 1, "default", Chat: true), d, text, default);
            using var call = JsonDocument.Parse(File.ReadAllText(output));
            return (call.RootElement.GetProperty("arguments").EnumerateArray().Select(a => a.GetString()!).ToArray(), call.RootElement.GetProperty("prompt").GetString()!, result);
        }
        var text = "First line\n\"quoted\" “x” " + new string('y', 60_000);
        var (arguments, prompt, first) = await Turn(Work(), text);
        Assert.Equal(["--input-format", "stream-json", "--output-format", "stream-json", "--mode", "plan", "--project=project-1"], arguments);
        Assert.Equal(text, prompt);
        Assert.Equal((true, Chat, "Hello from Antigravity", new TurnUsage(100, 60, 0, 9)), (first.Success, first.NativeId, first.Reply, first.Usage));

        var (next, _, second) = await Turn(Work(Chat, edits: true), "More");
        Assert.Equal(["--input-format", "stream-json", "--output-format", "stream-json", "--mode", "accept-edits", "--conversation=" + Chat], next);
        Assert.True(second.Success);
    }

    [Fact]
    public void OnlyASuccessfulResultOfTheSameChatIsAnAnswer()
    {
        static NativeDispatchResult Ended(string? expected, params string[] lines)
        {
            var capture = new NativeCliReplyCapture("agy", expected);
            foreach (var line in lines) capture.Observe(line);
            return capture.Complete(0);
        }
        static string Result(string status, string id = Chat) => $$$"""{"event":"result","result":{"conversation_id":"{{{id}}}","status":"{{{status}}}","response":"Hi"}}""";
        Assert.Equal("Hi", Ended(null, Result("SUCCESS")).Reply);
        Assert.Equal((false, null), (Ended(null, Result("WAITING")).Success, Ended(null, Result("WAITING")).Reply));
        Assert.False(Ended(null, Result("ERROR", "")).Success);
        Assert.False(Ended("11111111-db14-4c5f-abbb-1bf03f8120a7", Result("SUCCESS")).Success);
        Assert.False(Ended(null, """{"event":"step_update","step_update":{"step_type":"agent_response","state":"DONE","text_delta":"Hi"}}""").Success);
    }

    [Fact]
    public void ItsStepsAppearWhileItWorks()
    {
        static string Step(int index, string state, string type, string more) => $$$"""{"event":"step_update","step_update":{"step_index":{{{index}}},"state":"{{{state}}}","step_type":"{{{type}}}",{{{more}}}}}""";
        var log = new AgentActivityLog();
        var turn = new AgentTurnActivity(log, "p", "h", "a", "agy");
        turn.Observe(Step(1, "DONE", "user_input", "\"x\":1"));
        turn.Observe(Step(2, "ACTIVE", "agent_response", "\"text_delta\":\"Let me \""));
        turn.Observe(Step(2, "DONE", "agent_response", "\"text_delta\":\"look\""));
        turn.Observe(Step(3, "ACTIVE", "tool", "\"tool_name\":\"run_command\",\"tool_info\":{\"parameters\":{\"CommandLine\":\"dir\"}}"));
        turn.Observe(Step(3, "DONE", "tool", "\"tool_name\":\"run_command\",\"tool_info\":{\"parameters\":{\"CommandLine\":\"dir\"},\"output\":\"a.txt\"}"));
        turn.Observe(Step(4, "DONE", "tool", "\"tool_name\":\"run_command\",\"tool_info\":{\"parameters\":{\"CommandLine\":\"del\"},\"error\":{\"message\":\"denied\"}}"));
        turn.End(true, "Finished");
        Assert.Equal(["turn|Finished|", "say|Let me look|", "run|dir|a.txt", "run|del|Failed. denied"], log.Read("p", "h", 0).Entries.Select(e => $"{e.Kind}|{e.Text}|{e.Detail}"));
    }

    [Theory]
    [InlineData("gemini", "gemini")]
    [InlineData("gemini-2", "gemini")]
    [InlineData("antigravity", "antigravity")]
    [InlineData("carbon", "antigravity")]
    public void GeminiCliAndAntigravityAreDifferentAgents(string agent, string host) => Assert.Equal(host, ProjectTeam.HostOf(agent, ModelFamily.Gemini));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AProjectSaysWhenTheAntigravityCommandIsMissingEvenIfGeminiCliIsThere(bool installed)
    {
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var destinations = new NativeDestinationStore(Path.Combine(_root, "destinations.db"));
        var config = new WorkspaceConfig { ResolvedWorkspaceRoot = _root };
        var agents = TestAgents.Create();
        var native = new NativeDestinationService(destinations, plans, agents, config, [new Tool("gemini", ModelFamily.Gemini, true), new Tool("agy", ModelFamily.Gemini, installed)]);
        var team = new ProjectTeam(native, destinations, plans, new ProjectPlanningConnectionStore(Path.Combine(_root, "connections.db")), agents, config);
        var state = await team.SetUpAsync("p", new([new("antigravity"), new("gemini")], Guid.NewGuid().ToString()), default);
        Assert.Equal(["antigravity", "gemini"], state.Agents.Select(a => a.AgentId).Order());
        var antigravity = state.Agents.Single(a => a.AgentId == "antigravity");
        Assert.Equal(("Antigravity", "antigravity", installed ? "ready" : "waiting-for-host"), (antigravity.DisplayName, antigravity.Host, antigravity.Status));
        if (!installed) Assert.Contains("Antigravity is not installed", antigravity.Detail);
        Assert.Equal("ready", state.Agents.Single(a => a.AgentId == "gemini").Status);
        // The thread keeps saying it, also after the page is closed.
        var later = (await team.ReadAsync("p", default)).Agents.Single(a => a.AgentId == "antigravity");
        Assert.Equal((antigravity.Status, antigravity.Host), (later.Status, later.Host));
    }

    [Fact]
    public void InstallingAgyLaterReplacesTheUnusedRoute()
    {
        var connections = new ProjectPlanningConnectionStore(Path.Combine(_root, "connections.db"));
        connections.Set("p", "antigravity", "antigravity", _root, true, onlyIfMissing: true);
        var moved = connections.Set("p", "antigravity", "agy", _root, true, onlyIfMissing: true);
        Assert.Equal(("agy", true, false), (moved.Host, moved.Enabled, moved.RequiresProjectBoundHost));
        Assert.Throws<InvalidOperationException>(() => connections.Set("p", "antigravity", "antigravity", _root, true));
    }

    [Fact]
    public void TheProjectOfAFolderMustBeTheOnlyOne()
    {
        var projects = Directory.CreateDirectory(Path.Combine(_root, "config", "projects")).FullName;
        string Add()
        {
            var id = Guid.NewGuid().ToString();
            File.WriteAllText(Path.Combine(projects, id + ".json"), JsonSerializer.Serialize(new { id, name = "x", projectResources = new { resources = new[] { new { folderUri = new Uri(_root).AbsoluteUri } } } }));
            return id;
        }
        Assert.Null(AntigravityDesktopIndex.ProjectOf(_root, _root));
        Assert.Equal(Add(), AntigravityDesktopIndex.ProjectOf(_root, _root));
        Add();
        Assert.Null(AntigravityDesktopIndex.ProjectOf(_root, _root));
    }
}
