using System.Text.Json.Nodes;
using LlmHuddle.Cli.McpTools;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;

namespace LlmHuddle.Tests;

/// <summary>Antigravity takes part through its own app: Huddle adds what it needs there, and a helper inside the app opens the chats.</summary>
public sealed class AntigravityAppTests : IDisposable
{
    /// <summary>The chat that the fixture opens.</summary>
    private const string NewChat = "f3bd92dd-e3a9-4385-98f1-f49690bf07dd";
    private const string Project = "0123456789abcdef";
    private readonly string _root = Directory.CreateTempSubdirectory("huddle-antigravity-").FullName;
    private readonly string _home, _folder, _program;
    private readonly AntigravityCallStore _calls;
    private readonly AntigravityApp _app;

    public AntigravityAppTests()
    {
        _home = Directory.CreateDirectory(Path.Combine(_root, "gemini")).FullName;
        _folder = Directory.CreateDirectory(Path.Combine(_root, "My App")).FullName;
        _program = Directory.CreateDirectory(Path.Combine(_root, "program")).FullName;
        File.WriteAllText(Path.Combine(_program, "llm-huddle.dll"), "fixture");
        _calls = new(Path.Combine(_root, ".llm-huddle", "antigravity-calls.db"));
        _app = new(_home, _root, () => "http://127.0.0.1:5180", () => true, _program);
    }

    public void Dispose() => Directory.Delete(_root, true);
    private string Settings(string name) => Path.Combine(_home, "config", name);
    private static JsonNode Json(string file) => JsonNode.Parse(File.ReadAllText(file))!;
    private string[] Backups => Directory.GetFiles(Path.Combine(_home, "config"), "*.bak");

    private sealed class NoCommand : INativeHostAdapter
    {
        public NativeHostInfo Info => new("agy", "Antigravity", false, false, false, "Not installed", true);
        public ModelFamily Family => ModelFamily.Gemini;
        public bool VerifyExisting(string nativeId, string workspace) => false;
        public Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope, NativeDestination destination, string instruction, CancellationToken ct) => throw new NotSupportedException();
    }

    private AntigravityAdapter Adapter(TimeSpan? start = null, TimeSpan? answer = null) =>
        new(_app, _calls, new NoCommand()) { StartWait = start ?? TimeSpan.FromSeconds(20), AnswerWait = answer ?? TimeSpan.FromSeconds(20) };
    private NativeDestination Work(string? chat = null) => new("antigravity", "agy", chat is null ? "new" : "existing", chat, _folder, "ready", "");
    private Task<NativeDispatchResult> Send(AntigravityAdapter adapter, string text, string? chat = null) =>
        adapter.DispatchAsync(new(Project, "h", "antigravity", 1, Chat: true) { Rules = "Be brief." }, Work(chat), text, default);

    [Fact]
    public void AProjectAddsWhatAntigravityNeedsAndKeepsEverythingElse()
    {
        Directory.CreateDirectory(Path.Combine(_home, "config"));
        const string own = """{"mcpServers":{"mine":{"command":"x"}},"other":1}""";
        File.WriteAllText(Settings("mcp_config.json"), own);
        File.WriteAllText(Settings("config.json"), """{"sidecars":{"mine":{"enabled":true}}}""");

        _app.AddProject(Project, _folder);
        var id = AntigravityApp.HelperId(Project, _folder);
        Assert.Equal("huddle-my-app-01234567", id);
        var servers = Json(Settings("mcp_config.json"));
        Assert.Equal(("x", 1), (servers["mcpServers"]!["mine"]!["command"]!.GetValue<string>(), servers["other"]!.GetValue<int>()));
        var arguments = servers["mcpServers"]!["huddle"]!["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToArray();
        Assert.Equal(["connect", "--agent", "antigravity", "--workspace", _root, "--url", "http://127.0.0.1:5180/mcp"], arguments[1..]);
        Assert.True(File.Exists(arguments[0]));
        Assert.True(Json(Settings("config.json"))["sidecars"]![id]!["enabled"]!.GetValue<bool>());
        var helper = Json(Path.Combine(_home, "config", "sidecars", id, "sidecar.json"));
        Assert.Contains(helper["agent_permissions"]!["access_grants"]!.AsArray(), g => g!.GetValue<string>() == "mcp(huddle/huddle_answer)");
        Assert.DoesNotContain(helper["agent_permissions"]!["access_grants"]!.AsArray(), g => g!.GetValue<string>().StartsWith("write", StringComparison.Ordinal));
        Assert.Equal(2, Backups.Length);
        Assert.EndsWith(" " + AntigravityHook.Command, Json(Settings("hooks.json"))["huddle"]!["PreInvocation"]![0]!["command"]!.GetValue<string>());
        Assert.Contains(Backups, b => File.ReadAllText(b) == own);

        // Again: nothing to do. What the owner turned off stays off.
        File.WriteAllText(Settings("config.json"), File.ReadAllText(Settings("config.json")).Replace("true", "false"));
        _app.AddProject(Project, _folder);
        Assert.False(Json(Settings("config.json"))["sidecars"]![id]!["enabled"]!.GetValue<bool>());
        Assert.Equal(2, Backups.Length);
    }

    [Fact]
    public async Task ASettingsFileThatCannotBeReadIsNotTouched()
    {
        Directory.CreateDirectory(Path.Combine(_home, "config"));
        File.WriteAllText(Settings("mcp_config.json"), "{ not json");
        var result = await Send(Adapter(), "Hi");
        Assert.False(result.Success);
        Assert.Contains("did not change it", result.Problem);
        Assert.Equal("{ not json", File.ReadAllText(Settings("mcp_config.json")));
    }

    [Fact]
    public async Task AMessageReachesTheAppAndTheAgentHandsInItsAnswer()
    {
        var output = Path.Combine(_root, "argv.jsonl");
        var command = new AntigravityPlanningWake.AgentApiCommand(PtyManagedSessionManager.ResolveExecutable("dotnet")!, [typeof(FixtureAnchor).Assembly.Location, "--antigravity-planning-fixture", output]);
        var context = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var tools = new AntigravityTools(_calls, new CollaborationActor(context, requireHttpAgent: true));
        async Task<NativeDispatchResult> Turn(string text, string? chat, string answer)
        {
            var turn = Send(Adapter(), text, chat);
            string[] sent = [];
            for (var tries = 0; sent.Length == 0 && tries < 100; tries++)
            {
                await AntigravityHelper.HandOverAsync(_calls, Project, command, Path.Combine(_root, "events"), default);
                if (File.Exists(output)) sent = File.ReadAllLines(output);
                else await Task.Delay(50);
            }
            var arguments = JsonNode.Parse(Assert.Single(sent))!["arguments"]!.AsArray().Select(a => a!.GetValue<string>()).ToArray();
            File.Delete(output);
            var told = arguments[^1];
            if (text.Length <= 20_000)
            {
                // The chat shows the message as it was written. The agent gets the rest from the hook, once.
                Assert.Equal(text, told);
                Assert.Equal("{}", await Hook(Guid.NewGuid().ToString("D"), "Something else"));
                if (chat is not null) Assert.Equal("{}", await Hook(chat, text, invocation: 3));
                var injected = await Hook(chat ?? NewChat, text);
                told = JsonNode.Parse(injected)!["injectSteps"]![0]!["systemMessage"]!["systemMessage"]!.GetValue<string>();
                Assert.StartsWith("Be brief.", told);
                Assert.Equal("{}", await Hook(chat ?? NewChat, text));
            }
            var call = System.Text.RegularExpressions.Regex.Match(told, "callId \"([0-9a-f]{32})\"").Groups[1].Value;
            context.HttpContext!.Items[CollaborationActor.AgentItemKey] = "codex";
            Assert.Throws<McpException>(() => tools.Answer(call, "Not mine"));
            context.HttpContext.Items[CollaborationActor.AgentItemKey] = "antigravity";
            if (text.Length > 20_000) { Assert.DoesNotContain(text, arguments[^1]); Assert.StartsWith(text, tools.Read(call)); }
            Assert.Equal(chat is null ? "new-conversation" : "send-message", arguments[0]);
            Assert.Equal("Delivered.", tools.Answer(call, answer));
            Assert.NotEqual("Delivered.", tools.Answer(call, "Twice"));
            return await turn;
        }
        var first = await Turn("Hello", null, "Hello back");
        Assert.Equal((true, "Hello back"), (first.Success, first.Reply));
        Assert.True(Guid.TryParse(first.NativeId, out _));
        var next = await Turn("And ä?", first.NativeId, "Fine");
        Assert.Equal((true, "Fine", first.NativeId), (next.Success, next.Reply, next.NativeId));
        var second = await Turn(new string('x', 30_000), first.NativeId, "Long answer");
        Assert.Equal((true, "Long answer", first.NativeId), (second.Success, second.Reply, second.NativeId));
    }

    private async Task<string> Hook(string chat, string text, int invocation = 0)
    {
        var output = new StringWriter();
        var input = new JsonObject { ["conversationId"] = chat, ["invocationNum"] = invocation, ["lastUserInput"] = text, ["workspacePaths"] = new JsonArray(_folder) };
        Assert.Equal(0, await AntigravityHook.RunAsync(new StringReader(input.ToJsonString()), output, Path.Combine(_root, ".llm-huddle", "antigravity-helper-0") + Path.DirectorySeparatorChar));
        return output.ToString().Trim();
    }

    [Fact]
    public void RulesThatNobodyAskedForAreGivenInTheOpenOnce()
    {
        var id = _calls.Queue(Project, AntigravityCallStore.Chat, Guid.NewGuid().ToString("D"), _folder, "t", _ => "Hi", i => "rules " + i, i => "all " + i);
        _calls.Take(Project); _calls.Sent(id, null);
        Assert.Null(_calls.Unasked(Project, TimeSpan.FromSeconds(45)));
        Assert.Equal(id, _calls.Unasked(Project, TimeSpan.Zero)!.Id);
        Assert.Null(_calls.Unasked(Project, TimeSpan.Zero));
        Assert.Equal("all " + id, _calls.Task(id));
    }

    [Fact]
    public async Task WithoutTheAppRunningTheMessageIsWithdrawn()
    {
        var result = await Send(Adapter(start: TimeSpan.Zero), "Hi");
        Assert.Contains("Open Antigravity", result.Problem);
        Assert.Null(_calls.Take(Project));
    }

    [Fact]
    public void AMessageIsHandedOverOnceAndALateAnswerIsRefused()
    {
        var id = _calls.Queue(Project, AntigravityCallStore.Chat, null, _folder, "t", i => "text " + i);
        Assert.Null(_calls.Take("another"));
        Assert.Equal("text " + id, _calls.Take(Project)!.Prompt);
        Assert.Null(_calls.Take(Project));
        Assert.False(_calls.Withdraw(id));
        Assert.False(_calls.Answer(id, "Too late"));
        Assert.False(_calls.HelperRuns(Project));
        _calls.Beat(Project);
        Assert.True(_calls.HelperRuns(Project));
    }

    [Fact]
    public void ANewChatIsFoundByItsFirstMessage()
    {
        var events = Directory.CreateDirectory(Path.Combine(_root, "events")).FullName;
        var chat = Guid.NewGuid().ToString("D");
        File.WriteAllText(Path.Combine(events, "1.json"), new JsonObject { ["payload"] = new JsonObject { ["newConversation"] = new JsonObject { ["prompt"] = "Hi", ["conversationId"] = chat } } }.ToJsonString());
        File.WriteAllText(Path.Combine(events, "2.json"), "broken");
        Assert.Equal(chat, AntigravityHelper.ChatOf(events, "Hi", DateTime.UtcNow));
        Assert.Null(AntigravityHelper.ChatOf(events, "Hi there", DateTime.UtcNow));
        Assert.Null(AntigravityHelper.ChatOf(events, "Hi", DateTime.UtcNow.AddMinutes(1)));
    }
}
