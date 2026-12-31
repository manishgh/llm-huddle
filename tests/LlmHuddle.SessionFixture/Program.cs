using System.Text;
using System.Text.Json;

// A stand-in for ssh and kubectl: the "other computer" is the folder next to this copy, with its own home and tools.
if (Path.Combine(AppContext.BaseDirectory, "remote-home") is var home && Directory.Exists(home))
{
    for (var attempt = 0; ; attempt++)
        try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "connections.log"), JsonSerializer.Serialize(args) + "\n"); break; }
        catch (IOException) when (attempt < 100) { Thread.Sleep(20); } // Another connection writes at the same moment.
    if (File.Exists(Path.Combine(AppContext.BaseDirectory, "offline"))) { Console.Error.WriteLine("ssh: connect to host devbox port 22: Connection refused"); return 255; }
    if (args.Contains("-R") && File.Exists(Path.Combine(AppContext.BaseDirectory, "no-forwarding"))) return 255;
    var shell = new System.Diagnostics.ProcessStartInfo(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "shell"))) { UseShellExecute = false };
    // ssh gives the words to the login shell of the user as one line; kubectl starts the program itself.
    var command = args[(Array.IndexOf(args, "--") + 1)..];
    foreach (var argument in args[0] is "-T" or "-tt" ? ["-c", command[1]] : command[1..]) shell.ArgumentList.Add(argument);
    shell.Environment["HOME"] = home;
    foreach (var name in new[] { "CODEX_HOME", "CLAUDE_CONFIG_DIR" }) shell.Environment.Remove(name);
    using var remote = System.Diagnostics.Process.Start(shell)!;
    remote.WaitForExit();
    return remote.ExitCode;
}
// The cross-edition contract installs a renamed copy of this test host on its private PATH.
if (args.FirstOrDefault() == "new-conversation" && File.Exists(".fixture-host"))
{
    File.AppendAllText("fixture-antigravity.log", JsonSerializer.Serialize(args) + "\n");
    // Simulate a host that accepted creation and later publishes the ID only in a sidecar event.
    return 0;
}
if (args.FirstOrDefault() == "--claude-project-fixture")
{
    File.AppendAllText("claude-calls.log", JsonSerializer.Serialize(args[1..]) + "\n");
    // Like the real command, it opens the app only from a terminal.
    if (args.Contains("--desktop")) return Console.IsOutputRedirected ? 1 : 0;
    var signedOut = File.Exists("claude-signed-out");
    Console.WriteLine(JsonSerializer.Serialize(new { type = "result", is_error = signedOut, session_id = args[Array.IndexOf(args, "--session-id") + 1], result = Console.In.ReadToEnd() }));
    return signedOut ? 1 : 0;
}
if (args.FirstOrDefault() == "app-server" && File.Exists(".fixture-host"))
{
    const string project = "fixture-native-project";
    const string chat = "4894e750-27b0-411d-80e9-e471f85cdf34";
    while (Console.ReadLine() is { } line)
    {
        using var request = JsonDocument.Parse(line);
        var root = request.RootElement;
        if (!root.TryGetProperty("id", out var id)) continue;
        var method = root.GetProperty("method").GetString();
        File.AppendAllText("fixture-project.log", method + "\n");
        object response = method switch
        {
            "project/create" => new { project = new { id = project } },
            "thread/start" or "thread/read" or "thread/metadata/update" => new { thread = new { id = chat, projectId = project } },
            _ => new { }
        };
        Console.WriteLine(JsonSerializer.Serialize(new { id, result = response }));
    }
    return 0;
}
if (args.FirstOrDefault() == "exec" && File.Exists(".fixture-host"))
{
    File.AppendAllText("fixture-starts.log", "started\n");
    // Let the test kill the server between the external send and the reply.
    for (var i = 0; i < 200 && File.Exists("fixture-hold"); i++) Thread.Sleep(100);
    Console.WriteLine("""{"type":"thread.started","thread_id":"4894e750-27b0-411d-80e9-e471f85cdf34"}""");
    // Steps to watch in the Live tab, one JSON event per line.
    if (File.Exists("fixture-steps.jsonl"))
        foreach (var step in File.ReadLines("fixture-steps.jsonl")) { Console.WriteLine(step); Thread.Sleep(700); }
    Console.WriteLine("""{"type":"item.completed","item":{"type":"agent_message","phase":"final_answer","text":"Verified fixture reply"}}""");
    Console.WriteLine("""{"type":"turn.completed"}""");
    return 0;
}
// Writes raw UTF-8 like the Codex and Claude CLIs do, regardless of the console code page.
if(args.FirstOrDefault()=="--utf8-echo-fixture")
{
    var received=new MemoryStream();Console.OpenStandardInput().CopyTo(received);
    using var output=Console.OpenStandardOutput();
    output.Write(Encoding.UTF8.GetBytes("I’ll check “dates” ✓ | "));output.Write(received.ToArray());
    return 0;
}
if (args.FirstOrDefault() == "--agy-fixture")
{
    // Speaks the documented stream-json protocol of agy and ends when its input ends.
    using var asked = System.Text.Json.JsonDocument.Parse(Console.In.ReadToEnd());
    File.WriteAllText(args[1], System.Text.Json.JsonSerializer.Serialize(new { arguments = args[2..], prompt = asked.RootElement.GetProperty("message").GetProperty("content").GetString() }));
    var chat = args.FirstOrDefault(a => a.StartsWith("--conversation="))?["--conversation=".Length..] ?? "055a398f-db14-4c5f-abbb-1bf03f8120a7";
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { @event = "init", conversation_id = chat }));
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { @event = "result", result = new { conversation_id = chat, status = "SUCCESS", response = "Hello from Antigravity",
        usage = new { input_tokens = 100, output_tokens = 9, cache_read_tokens = 60 } } }));
    return 0;
}
if(args.FirstOrDefault()=="--native-chat-fixture"){    Console.WriteLine("NATIVE_ARGS="+System.Text.Json.JsonSerializer.Serialize(args.Skip(1).ToArray()));    Console.WriteLine("NATIVE_CWD="+Directory.GetCurrentDirectory());    while(Console.ReadLine() is {} input)if(input=="exit")break;    return 0;}if(args.FirstOrDefault()=="--native-planning-fixture"){    using var input=System.Text.Json.JsonDocument.Parse(Console.In.ReadToEnd());var root=input.RootElement;    var agent=root.GetProperty("participantAgentId").GetString()!;    var own=root.GetProperty("huddle").GetProperty("participants").EnumerateArray().Single(p=>p.GetProperty("AgentId").GetString()==agent);    Directory.CreateDirectory(args[1]);    var target=Path.Combine(args[1],Guid.NewGuid().ToString("N")+".json");
    var staging=Path.Combine(Directory.GetParent(args[1])!.FullName,Path.GetFileName(target)+".tmp");
    File.WriteAllText(staging,System.Text.Json.JsonSerializer.Serialize(new{agent,pid=Environment.ProcessId,cwd=Directory.GetCurrentDirectory(),arguments=args.Skip(2).ToArray(),token=Environment.GetEnvironmentVariable("LLM_HUDDLE_AGENT_TOKEN") is not null,apiKey=Environment.GetEnvironmentVariable("OPENAI_API_KEY") is not null}));
    File.Move(staging,target);    var reply=System.Text.Json.JsonSerializer.Serialize(new{action=own.GetProperty("Role").ValueKind==System.Text.Json.JsonValueKind.Null?"propose":"accept",role=agent+" independent role",contribution="Independently consider the bounded goal",message=""});    if(root.GetProperty("task").ValueKind==System.Text.Json.JsonValueKind.String)reply=System.Text.Json.JsonSerializer.Serialize(new{action="draft",role="",contribution="",message="",roles=root.GetProperty("huddle").GetProperty("participants").EnumerateArray().Select(p=>p.GetProperty("AgentId").GetString()).Select(id=>new{agentId=id,role=id+" independent role",contribution="Independently consider the bounded goal"}).ToArray()});    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new{type="thread.started",thread_id=Guid.NewGuid().ToString("D")}));    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new{type="item.completed",item=new{type="agent_message",phase="final_answer",text=reply}}));    Console.WriteLine("{\"type\":\"turn.completed\"}");return 0;}if(args.FirstOrDefault()=="--antigravity-planning-fixture"){    File.AppendAllText(args[1],System.Text.Json.JsonSerializer.Serialize(new {arguments=args.Skip(2).ToArray(),cwd=Directory.GetCurrentDirectory(),        tokenPresent=Environment.GetEnvironmentVariable("LLM_HUDDLE_AGENT_TOKEN") is not null})+"\n");    if(args.Skip(2).FirstOrDefault()=="new-conversation")Console.WriteLine("{\"conversationId\":\"f3bd92dd-e3a9-4385-98f1-f49690bf07dd\"}");    return 0;}if (args.FirstOrDefault()=="--native-reply-fixture"){    var host=args[1];var scenario=args[2];var sessionIndex=Array.IndexOf(args,"--session-id");    var id=sessionIndex>=0?args[sessionIndex+1]:"561b3716-d644-4d06-b4cc-a152f3a2968b";    if(scenario=="mismatch")id="b61b3716-d644-4d06-b4cc-a152f3a2968b";    if(host=="codex")    {        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new{type="thread.started",thread_id=id}));        Console.WriteLine("{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"phase\":\"commentary\",\"text\":\"Not a final reply\"}}");        Console.WriteLine("{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"phase\":\"final_answer\",\"text\":\"Verified fixture final reply\"}}");        Console.WriteLine(scenario=="failure"?"{\"type\":\"turn.failed\"}":"{\"type\":\"turn.completed\"}");    }    else    {        var result=new Dictionary<string,object>{["type"]="result",["subtype"]=scenario=="failure"?"error_during_execution":"success",["result"]="Verified fixture final reply"};        if(scenario!="missing-id")result["session_id"]=id;        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result));    }    return 0;}

if (args.FirstOrDefault() == "--wake-fixture")
{
    File.AppendAllText(args[1], System.Text.Json.JsonSerializer.Serialize(new { arguments = args.Skip(2).ToArray(),
        tokenPresent = Environment.GetEnvironmentVariable("LLM_HUDDLE_AGENT_TOKEN") is not null,
        apiKeyPresent = Environment.GetEnvironmentVariable("OPENAI_API_KEY") is not null }) + "\n");
    return 0;
}

// "codex exec" that keeps a log of its turns. Like the real one, it refuses a chat that another window has open.
if (args.FirstOrDefault() == "--codex-chat-fixture")
{
    Console.InputEncoding = Encoding.UTF8;
    var resumed = Array.IndexOf(args, "resume") is > 0 and var at ? args[at + 1] : null;
    if (File.Exists("open-" + resumed)) { Console.Error.WriteLine($"Error: thread/resume failed: thread {resumed} already has an active writer (code -32600)"); return 1; }
    File.AppendAllText(args[1], JsonSerializer.Serialize(new { resumed, prompt = args[^1] == "-" ? Console.In.ReadToEnd() : args[^1] }) + "\n");
    Console.WriteLine(JsonSerializer.Serialize(new { type = "thread.started", thread_id = resumed ?? Guid.NewGuid().ToString("D") }));
    Console.WriteLine("{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"Fixture answer\"}}");
    Console.WriteLine("{\"type\":\"turn.completed\"}");
    return 0;
}
if (args.FirstOrDefault() == "--native-destination-fixture")
{
    Console.InputEncoding = Encoding.UTF8;
    File.WriteAllText(args[1], System.Text.Json.JsonSerializer.Serialize(new { prompt=args[^1]=="-"?Console.In.ReadToEnd():null,arguments=args.Skip(2).ToArray(),cwd=Directory.GetCurrentDirectory(),
        tokenPresent=Environment.GetEnvironmentVariable("LLM_HUDDLE_AGENT_TOKEN") is not null }));
    Console.WriteLine("{\"type\":\"thread.started\",\"thread_id\":\"561b3716-d644-4d06-b4cc-a152f3a2968b\"}");
    Console.WriteLine("{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"Fixture verified assistant reply.\"}}");    Console.WriteLine("{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":1000,\"cached_input_tokens\":400,\"output_tokens\":10}}");
    return 0;
}

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;
if (args.Contains("--planning-fixture"))
{
    if (args.Contains("--planning-idle")) { Thread.Sleep(Timeout.Infinite); return 0; }
    if (args.Contains("--planning-overflow")) { Console.Write(new string('x', 40000)); return 0; }
    if (args.Contains("--planning-stderr")) { Console.Error.Write(new string('x', 10000)); return 0; }
    using var prompt = System.Text.Json.JsonDocument.Parse(Console.In.ReadToEnd());
    if (args.Contains("--planning-probe"))
    {
        Console.Write(System.Text.Json.JsonSerializer.Serialize(new { cwd = Directory.GetCurrentDirectory(),
            files = Directory.GetFileSystemEntries(Directory.GetCurrentDirectory()).Length,
            credentialVisible = Environment.GetEnvironmentVariable("LLM_HUDDLE_AGENT_TOKEN") is not null }));
        return 0;
    }
    var root = prompt.RootElement;
    var own = root.GetProperty("huddle").GetProperty("participants").EnumerateArray()
        .Single(p => p.GetProperty("agentId").GetString() == root.GetProperty("participantAgentId").GetString());
    Console.Write(!own.TryGetProperty("role", out var role) || role.ValueKind == System.Text.Json.JsonValueKind.Null
        ? "{\"action\":\"role\",\"role\":\"Reviewer\",\"contribution\":\"Check edge cases\",\"message\":\"I propose reviewing edge cases.\"}"
        : "{\"action\":\"accept\"}");
    return 0;
}
if (args.Contains("--idle")) { Thread.Sleep(Timeout.Infinite); return 0; }
Console.WriteLine($"READY TTY={!Console.IsInputRedirected} CWD={Directory.GetCurrentDirectory()}");
string? memory = null;
var turn = 0;
while (Console.ReadLine() is { } line)
{
    if (line == "exit") { Console.WriteLine("EXITING"); break; }
    if (line.StartsWith("remember ", StringComparison.Ordinal)) memory = line[9..];
    if (line == "env") Console.WriteLine("ISOLATED=" + new[] { "LLM_HUDDLE_AGENT_TOKEN", "LLM_HUDDLE_API_KEY", "ANTHROPIC_API_KEY", "OPENAI_API_KEY", "GEMINI_API_KEY", "BASH_ENV", "ENV", "NODE_OPTIONS", "MANAGED_TEST_SECRET" }
        .All(key => string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key))));
    if (line == "whoami") Console.WriteLine("SPEAKS_AS=" + string.Join(",", new[] { "AGENT", "FIXTURE", "TERMINAL_ONE" }
        .Select(name => Environment.GetEnvironmentVariable("LLM_HUDDLE_" + name + "_TOKEN")?.Split('.')[1] ?? "nobody")));
    if (line == "flood") Console.WriteLine(new string('λ', 20000));
    if (line == "child")
    {
        var start = new System.Diagnostics.ProcessStartInfo("dotnet") { UseShellExecute = false };
        start.ArgumentList.Add(typeof(LlmHuddle.SessionFixture.FixtureAnchor).Assembly.Location);
        start.ArgumentList.Add("--idle");
        using var child = System.Diagnostics.Process.Start(start)!;
        Console.WriteLine("CHILD_PID=" + child.Id);
    }
    Console.WriteLine($"TURN={++turn} MEMORY={memory ?? "none"} INPUT={line}");
}

return 0;

namespace LlmHuddle.SessionFixture { public sealed class FixtureAnchor; }
