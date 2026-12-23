using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Tests;

/// <summary>Agents on other computers. A stand-in for ssh and kubectl runs the real scripts in a real shell, with another folder as the other computer.</summary>
public sealed class RemoteComputerTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "huddle-remote-" + Guid.NewGuid().ToString("N"))).FullName;
    private readonly string _tools, _home, _ssh;
    private readonly NativeDestinationStore _store;
    private static readonly Computer Devbox = new("devbox", Computer.Ssh, "me@devbox.example.com:2222"), Pod = new("cluster", Computer.Kubernetes, "deploy/agents") { Namespace = "work" };
    private static string Id() => Guid.NewGuid().ToString("D");

    public RemoteComputerTests()
    {
        _tools = Directory.CreateDirectory(Path.Combine(_root, "tools")).FullName;
        var fixture = Path.GetDirectoryName(typeof(FixtureAnchor).Assembly.Location)!;
        foreach (var file in Directory.GetFiles(fixture, "LlmHuddle.SessionFixture*")) File.Copy(file, Path.Combine(_tools, Path.GetFileName(file)));
        _ssh = Path.Combine(_tools, "LlmHuddle.SessionFixture" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        File.WriteAllText(Path.Combine(_tools, "shell"), Shell());
        _home = Directory.CreateDirectory(Path.Combine(_tools, "remote-home")).FullName;
        Directory.CreateDirectory(Path.Combine(_home, "my app"));
        // Each tool records how it was started and answers like the real one.
        const string record = """
            #!/bin/sh
            tool=$(basename "$0")
            input=$(cat)
            { echo "tool=$tool"; echo "cwd=$(pwd)"; echo "token=$LLM_HUDDLE_AGENT_TOKEN"; for a in "$@"; do echo "arg=$a"; done; echo "input=$input"; echo "files=$(ls | tr '\n' ' ')"; } >> "$HOME/calls-$tool.log"
            """;
        Tool("codex", record + "\n" + """
            id=11111111-1111-4111-8111-111111111111
            mkdir -p "$HOME/.codex/sessions"; : > "$HOME/.codex/sessions/rollout-$id.jsonl"
            echo "{\"type\":\"thread.started\",\"thread_id\":\"$id\"}"
            echo '{"type":"item.completed","item":{"type":"agent_message","text":"Codex over there"}}'
            echo '{"type":"turn.completed","usage":{"input_tokens":100,"cached_input_tokens":40,"output_tokens":10}}'
            """);
        Tool("claude", record + "\n" + """
            while [ $# -gt 0 ]; do case "$1" in --session-id|--resume) id=$2;; esac; shift; done
            echo "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"session_id\":\"$id\",\"result\":\"Claude over there\"}"
            """);
        _store = new(Path.Combine(_root, "destinations.db"));
    }
    public void Dispose() { try { Directory.Delete(_root, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }

    private static string Shell()
    {
        if (!OperatingSystem.IsWindows()) return "/bin/sh";
        var git = Environment.GetEnvironmentVariable("PATH")!.Split(';').Select(p => p.Trim('"')).Where(p => p.Length > 0).Append(@"C:\Program Files\Git\cmd")
            .SelectMany(p => new[] { Path.Combine(p, "..", "bin", "sh.exe"), Path.Combine(p, "..", "..", "bin", "sh.exe") });
        return Path.GetFullPath(git.First(File.Exists));
    }
    private void Tool(string name, string script)
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(_home, ".local", "bin")).FullName, name);
        File.WriteAllText(path, script.ReplaceLineEndings("\n") + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, (UnixFileMode)0b111_101_101);
    }
    // One file per tool, because two tools can run at the same moment.
    private string Calls => string.Concat(Directory.GetFiles(_home, "calls-*.log").Order(StringComparer.Ordinal).Select(path => { var text = File.ReadAllText(path); File.Delete(path); return text; }));
    private string Connections { get { var path = Path.Combine(_tools, "connections.log"); if (!File.Exists(path)) return ""; var text = File.ReadAllText(path); File.Delete(path); return text; } }
    private void Set(string flag, bool on) { if (on) File.WriteAllText(Path.Combine(_tools, flag), ""); else File.Delete(Path.Combine(_tools, flag)); }
    private RemoteComputers Remote(int? agentPort = 4321) => new(_store, agentPort) { Ssh = _ssh, Kubectl = _ssh };

    private InstalledCliNativeAdapter Agent(string host, Computer? computer, string folder = "~/my app", RemoteComputers? remote = null) =>
        // The local tool does not exist, so an agent that fell back to this computer would fail loudly.
        new InstalledCliNativeAdapter(host, null, _root, credentials: new("key")).At(new(host + "-there", computer?.Name ?? "devbox", computer, folder), remote ?? Remote());
    private NativeDestination Destination(string host, string? session = null, bool edits = false) =>
        new(host + "-there", host, session is null ? "new" : "existing", session, _root, "ready", "") { AllowWorkspaceEdits = edits };
    private static NativeDispatchScope Chat(string agent) => new("project", "thread", agent, 1, Chat: true);

    [Fact]
    public async Task AChatTurnRunsThereAndContinuesItsSession()
    {
        var remote = Remote();
        var text = "It's \"$HOME\" `x` \\ ✓\nsecond line";
        var codex = await Agent("codex", Devbox, remote: remote).DispatchAsync(Chat("codex-there"), Destination("codex"), text, CancellationToken.None);
        Assert.True(codex is { Success: true, Reply: "Codex over there", Usage.InputTokens: 100 }, codex.Detail);
        var call = Calls;
        Assert.Contains("remote-home/my app\n", call);
        Assert.Contains("input=" + text + "\n", call);
        Assert.Contains("token=\n", call);
        // The message is not on the command line, and nothing is forwarded for a chat.
        var connection = Connections;
        Assert.DoesNotContain("second line", connection);
        Assert.DoesNotContain("-R", connection);
        Assert.Contains("\"-p\",\"2222\",\"--\",\"me@devbox.example.com\"", connection);

        var again = await Agent("codex", Devbox, remote: remote).DispatchAsync(Chat("codex-there"), Destination("codex", codex.NativeId), "More", CancellationToken.None);
        Assert.True(again is { Success: true, Usage.InputTokens: 0 });
        Assert.Contains("arg=resume\narg=" + codex.NativeId, Calls);

        // A rebuilt workspace forgot the session. The tool is not started with it.
        Directory.Delete(Path.Combine(_home, ".codex"), true);
        var lost = await Agent("codex", Devbox).DispatchAsync(Chat("codex-there"), Destination("codex", codex.NativeId), "More", CancellationToken.None);
        Assert.True(lost is { Success: false, SessionLost: true });
        Assert.Equal("", Calls);

        var claude = await Agent("claude", Pod).DispatchAsync(Chat("claude-there"), Destination("claude"), "Hi", CancellationToken.None);
        Assert.True(claude is { Success: true, Reply: "Claude over there", NativeId: not null }, claude.Detail);
        Assert.Contains("\"--namespace=work\",\"exec\",\"-i\",\"deploy/agents\",\"--\",\"sh\",\"-lc\"", Connections);
    }

    [Fact]
    public async Task EveryProblemNamesTheComputerAndNothingRunsHere()
    {
        async Task Fails(string expected, string host, Computer? computer, string folder = "~/my app")
        {
            var result = await Agent(host, computer, folder).DispatchAsync(Chat(host + "-there"), Destination(host), "Hi", CancellationToken.None);
            Assert.False(result.Success);
            Assert.Equal(expected, result.Problem);
            Assert.Equal("", Calls);
        }
        await Fails("The folder ~/other does not exist on \"devbox\".", "codex", Devbox, "~/other");
        await Fails("gemini is not installed on \"devbox\".", "gemini", Devbox);
        await Fails("The computer \"devbox\" was removed from Huddle.", "codex", null);
        Set("offline", true);
        await Fails("Huddle could not connect to \"devbox\".", "codex", Devbox);
        var check = await Remote().CheckAsync(Devbox, null, CancellationToken.None);
        Assert.False(check.Connected);
        Assert.Contains("Connection refused", check.Detail);
    }

    [Fact]
    public async Task ApprovedWorkGetsAWorktreeAndHuddlesToolsThroughTheConnection()
    {
        Assert.True(await Remote().CheckAsync(Devbox, "~/my app", CancellationToken.None) is { Connected: true, Tools: true, Found: ["codex", "claude"] });
        Set("no-forwarding", true);
        Assert.True(await Remote().CheckAsync(Devbox, null, CancellationToken.None) is { Connected: true, Tools: false });
        Assert.True(await Remote().CheckAsync(Pod, null, CancellationToken.None) is { Connected: true, Tools: false });
        Set("no-forwarding", false);
        _ = Connections;

        var project = Path.Combine(_home, "my app");
        Git(project, "init", "-q"); File.WriteAllText(Path.Combine(project, "a.txt"), "a"); Git(project, "add", "."); Git(project, "commit", "-qm", "first");
        var worktree = (Path: ".llm-huddle/worktrees/thread/codex-there", Branch: GitWorktrees.Branch("thread", "codex-there"));
        var work = new NativeDispatchScope("project", "thread", "codex-there", 1) { RemoteWorktree = worktree };
        for (var turn = 0; turn < 2; turn++)
        {
            var result = await Agent("codex", Devbox with { Tools = true }).DispatchAsync(work, Destination("codex", edits: true), "Build it", CancellationToken.None);
            Assert.True(result.Success, result.Problem ?? result.Detail);
            var call = Calls;
            Assert.Contains("my app/" + worktree.Path + "\n", call);
            Assert.Contains("a.txt", call);
            Assert.Contains("input=Build it\n", call);
            var token = call.Split('\n').Single(l => l.StartsWith("token=", StringComparison.Ordinal))[6..];
            Assert.NotEmpty(token);
            var connection = Connections;
            Assert.DoesNotContain(token, connection);
            Assert.Contains(":127.0.0.1:4321", connection);
            var port = System.Text.RegularExpressions.Regex.Match(connection, @"127\.0\.0\.1:(\d+):127").Groups[1].Value;
            Assert.Contains($"arg=mcp_servers.llm-huddle.url=\"http://127.0.0.1:{port}/mcp\"", call);
        }
        Assert.Equal("", Git(project, "status", "--porcelain"));
        Assert.Contains(worktree.Branch, Git(project, "branch"));

        // Without a way back the agent gets no credential.
        await Agent("codex", Devbox).DispatchAsync(work with { RemoteWorktree = null }, Destination("codex"), "Build it", CancellationToken.None);
        Assert.Contains("token=\n", Calls);
        Assert.DoesNotContain("-R", Connections);
    }

    [Fact]
    public async Task AnApprovedPlanReachesAPodAsTextAndItsAnswerReturnsToTheThread()
    {
        _store.SaveComputer(Pod); _store.SaveComputer(Devbox with { Tools = true });
        _store.PlaceRemoteAgent("project", "claude-pod", Pod.Name, "~/my app"); _store.PlaceRemoteAgent("project", "codex-devbox", Devbox.Name, "~/my app");
        _store.SetProjectWorkingFolder("project", _root);
        var plans = new PlanningHuddleStore(Path.Combine(_root, "plans.db"));
        var agents = TestAgents.Create(); var now = DateTimeOffset.UtcNow;
        await agents.UpsertAgentAsync(new("claude-pod", "Claude", ModelFamily.Claude, "default", BillingMode.SubscriptionCli, _root, now, now));
        await agents.UpsertAgentAsync(new("codex-devbox", "Codex", ModelFamily.CodexGpt, "default", BillingMode.SubscriptionCli, _root, now, now));
        var service = new NativeDestinationService(_store, plans, agents, new WorkspaceConfig { ResolvedWorkspaceRoot = _root },
            [new InstalledCliNativeAdapter("codex", null, _root, credentials: new("key")), new InstalledCliNativeAdapter("claude", null, _root, credentials: new("key"))], remote: Remote());
        var plan = plans.Create("project", "Add a contact form", ["claude-pod", "codex-devbox"], Id());
        plan = plans.ProposeRole("claude-pod", plan.HuddleId, plan.Revision, "Form", "Build the form", Id());
        plan = plans.ProposeRole("codex-devbox", plan.HuddleId, plan.Revision, "Tests", "Test the form", Id());
        plan = plans.Accept("claude-pod", plan.HuddleId, plan.Revision, Id());
        await service.SelectAsync("project", plan.HuddleId, "claude-pod", "claude", "new", null, _root, Id(), CancellationToken.None);
        await service.SelectAsync("project", plan.HuddleId, "codex-devbox", "codex", "new", null, _root, Id(), CancellationToken.None);
        plan = plans.Approve("project", plan.HuddleId, plan.Revision, Id());
        await service.RunOnce(CancellationToken.None);

        var calls = Calls.Split("tool=", StringSplitOptions.RemoveEmptyEntries).ToDictionary(c => c.Split('\n')[0]);
        Assert.Contains("Build the form", calls["claude"]);
        Assert.Contains("You cannot call Huddle's tools", calls["claude"]);
        Assert.Contains("token=\n", calls["claude"]);
        Assert.Contains("huddle_plan_read", calls["codex"]);
        Assert.DoesNotContain("token=\n", calls["codex"]);
        Assert.All(await service.ListAsync("project", plan.HuddleId, CancellationToken.None), d => Assert.Equal("completed", d.Status));
        Assert.Equal(["Claude over there", "Codex over there"], plans.Get("project", plan.HuddleId)!.Events.Where(e => e.Kind == "work.native_reply").Select(e => e.Message!).Order());
    }

    private static string Git(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in (string[])["-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "core.autocrlf=false", .. arguments]) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync(); var output = process.StandardOutput.ReadToEnd(); process.WaitForExit();
        Assert.True(process.ExitCode == 0, error.Result);
        return output;
    }

    [Fact]
    public async Task PlanningRunsThereInAnEmptyFolderThatIsRemoved()
    {
        var caller = new CodexPlanningCaller(null, []).At(new("codex-there", "devbox", Devbox, "~/my app"), Remote());
        Assert.True(caller.Available);
        var reply = await caller.CallAsync("Plan this", CancellationToken.None);
        Assert.True(reply is { Success: true, Json: "Codex over there" }, reply.Detail);
        var call = Calls;
        Assert.Contains("files=reply.schema.json \n", call);
        Assert.Contains("input=Plan this\n", call);
        Assert.DoesNotContain("my app", call);
    }

    [Fact]
    public async Task ATerminalReadsItsCredentialFromAPrivateFileOnce()
    {
        Tool("claude", "#!/bin/sh\necho \"CWD=$(pwd) TOKEN=$LLM_HUDDLE_AGENT_TOKEN\"; echo \"$@\"");
        var place = new RemotePlace("claude-there", "devbox", Devbox with { Tools = true }, "~/my app");
        var request = Id();
        var credentials = new Dictionary<string, string> { ["LLM_HUDDLE_AGENT_TOKEN"] = "sec'ret" };
        var command = await Remote().TerminalAsync(place, "claude", request, credentials, CancellationToken.None);
        Assert.Equal(command.Arguments, (await Remote().TerminalAsync(place, "claude", request, credentials, CancellationToken.None)).Arguments);
        Assert.DoesNotContain("sec", Connections);
        string Run()
        {
            var start = new ProcessStartInfo(command.Command) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var argument in command.Arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            _ = process.StandardError.ReadToEndAsync();
            return process.StandardOutput.ReadToEnd();
        }
        var output = Run();
        Assert.Contains("my app TOKEN=sec'ret", output);
        Assert.Contains("--mcp-config", output);
        Assert.Empty(Directory.GetFiles(Path.Combine(_home, ".llm-huddle")));
        Assert.DoesNotContain("TOKEN", Run());
        await Assert.ThrowsAsync<RemoteComputerException>(() => Remote().TerminalAsync(place with { Computer = null }, "claude", request, credentials, CancellationToken.None));
    }

    [Theory]
    [InlineData("devbox", "ssh", "-oProxyCommand=calc")]
    [InlineData("devbox", "ssh", "me@host; rm")]
    [InlineData("devbox", "kubernetes", "--all")]
    [InlineData("Dev box", "ssh", "host")]
    [InlineData("devbox", "telnet", "host")]
    public void AnAddressCannotBecomeAnOption(string name, string kind, string target) => Assert.Throws<ArgumentException>(() => new Computer(name, kind, target).Validated());

    [Fact]
    public void AnAgentNeverMovesToAnotherPlace()
    {
        _store.SaveComputer(Devbox); _store.SaveComputer(Pod);
        Assert.Null(_store.PlaceOf("p", "codex"));
        _store.PlaceRemoteAgent("p", "codex-devbox", "devbox", "~/app");
        _store.PlaceRemoteAgent("p", "codex-devbox", "devbox", "~/app");
        Assert.Throws<InvalidOperationException>(() => _store.PlaceRemoteAgent("p", "codex-devbox", "devbox", "~/other"));
        Assert.Throws<InvalidOperationException>(() => _store.PlaceRemoteAgent("q", "codex-devbox", "cluster", "~/app"));
        Assert.Throws<InvalidOperationException>(() => _store.SaveComputer(Devbox with { Target = "elsewhere" }));
        Assert.Null(_store.PlaceOf("p", "codex-devbox")!.Problem);
        Assert.NotNull(_store.PlaceOf("other", "codex-devbox")!.Problem);
        Assert.True(_store.RemoveComputer("devbox"));
        Assert.Contains("was removed", _store.PlaceOf("p", "codex-devbox")!.Problem);
        _store.SaveComputer(Devbox);
        Assert.Null(_store.PlaceOf("p", "codex-devbox")!.Problem);
        Assert.Equal(["p"], _store.RemoteProjects("codex-devbox"));
        Assert.Throws<ArgumentException>(() => RemoteComputers.Folder("relative"));
        Assert.Throws<ArgumentException>(() => RemoteComputers.Folder("/a\nb"));
    }

    [Fact]
    public async Task TheOwnerAddsAComputerAndAnAgentAnswersFromThere()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_root, "node")).FullName;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            _port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        await using var app = HuddleServer.BuildWebApplication(new WorkspaceConfig { ResolvedWorkspaceRoot = workspace, Profiles = [], KeepTerminalsRunning = false }, "http://127.0.0.1:0",
            securityOptions: new("fixture-signing") { DashboardPassword = new(workspace, credentialDirectory: Path.Combine(_root, "credentials")), AllowLocalDesktop = true }, agentPort: _port);
        var remote = app.Services.GetRequiredService<RemoteComputers>();
        remote.Ssh = remote.Kubectl = _ssh;
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First(a => !a.EndsWith(":" + _port, StringComparison.Ordinal));
        using var http = new HttpClient { BaseAddress = new(address), Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.Add("X-Huddle-Desktop", "1"); http.DefaultRequestHeaders.Add("Origin", address.TrimEnd('/'));
        async Task<(HttpStatusCode Status, JsonElement Body)> Send(HttpMethod method, string path, object? body = null)
        {
            using var response = await http.SendAsync(new(method, "/api/operator" + path) { Content = body is null ? null : JsonContent.Create(body) });
            return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
        }
        Set("offline", true);
        var refused = await Send(HttpMethod.Post, "/computers", new { name = "devbox", kind = "ssh", target = "devbox" });
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("Connection refused", refused.Body.GetProperty("error").GetString());
        Set("offline", false);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/computers", new { name = "devbox", kind = "ssh", target = "devbox" })).Status);

        var project = (await Send(HttpMethod.Post, "/projects", new { name = "Remote", description = "", requestId = Id() })).Body.GetProperty("projectId").GetString();
        var team = "/projects/" + project + "/team";
        object Setup(string host, string folder) => new { agents = new[] { new { host, computer = "devbox", folder } }, requestId = Id() };
        var wrong = await Send(HttpMethod.Post, team, Setup("codex", "~/missing"));
        Assert.Equal(("failed", "The folder ~/missing does not exist on \"devbox\"."), State(wrong.Body, "codex-devbox"));
        Assert.Contains("not installed", State((await Send(HttpMethod.Post, team, Setup("gemini", "~/my app"))).Body, "gemini-devbox").Detail);
        var added = await Send(HttpMethod.Post, team, Setup("codex", "~/my app"));
        Assert.Equal("ready", State(added.Body, "codex-devbox").Status);
        Assert.Equal("devbox:~/my app", added.Body.GetProperty("agents")[0].GetProperty("place").GetString());
        Assert.Equal("codex-devbox", (await Send(HttpMethod.Get, "/computers")).Body.GetProperty("items")[0].GetProperty("agents")[0].GetString());

        var thread = added.Body.GetProperty("defaultThreadId").GetString()!;
        var plans = app.Services.GetRequiredService<PlanningHuddleStore>();
        plans.OwnerMessage(project!, thread, "Where are you?", Id());
        for (var i = 0; i < 100 && !plans.Get(project!, thread)!.Events.Any(e => e.Kind == "work.native_reply"); i++) await Task.Delay(200);
        Assert.Equal("Codex over there", plans.Get(project!, thread)!.Events.Single(e => e.Kind == "work.native_reply").Message);
        // Without the computer the agent waits. It has no folder in other projects.
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, "/computers/devbox")).Status);
        Assert.Equal("waiting-for-host", State((await Send(HttpMethod.Get, team)).Body, "codex-devbox").Status);
        var other = (await Send(HttpMethod.Post, "/projects", new { name = "Other", description = "", requestId = Id() })).Body.GetProperty("projectId").GetString();
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, $"/projects/{other}/chats", new { title = "x", agentIds = new[] { "codex-devbox" }, requestId = Id() })).Status);

        // The address for other computers leads to the agents' tools and nothing else.
        using var agents = new HttpClient { BaseAddress = new($"http://127.0.0.1:{_port}") };
        agents.DefaultRequestHeaders.Add("X-Huddle-Desktop", "1");
        foreach (var path in new[] { "/", "/status", "/api/operator/computers", "/api/dashboard/session", "/assets/pages.js" }) Assert.Equal(HttpStatusCode.NotFound, (await agents.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agents.PostAsJsonAsync("/mcp", new { })).StatusCode);
        await app.StopAsync();
    }
    private int _port;
    private static (string? Status, string? Detail) State(JsonElement team, string agent)
    {
        var member = team.GetProperty("agents").EnumerateArray().Single(a => a.GetProperty("agentId").GetString() == agent);
        return (member.GetProperty("status").GetString(), member.GetProperty("detail").GetString());
    }
}
