using System.Text.Json;
using LlmHuddle.Cli.McpTools;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Worker;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;

namespace LlmHuddle.Tests;

public sealed class NativePlanningListenerTests
{
    [Fact]
    public async Task WaitingConfiguredParticipantRepliesToNewGoalAndAcceptsPeerRevisionWithoutHumanPing()
    {
        using var fixture = new Fixture();
        var model = new Model(prompt => {
            using var json = JsonDocument.Parse(prompt);
            var own = json.RootElement.GetProperty("huddle").GetProperty("participants").EnumerateArray().Single(p => p.GetProperty("agentId").GetString() == "alpha");
            return !own.TryGetProperty("role", out var role) || role.ValueKind == JsonValueKind.Null
                ? """{"action":"role","role":"Reviewer","contribution":"Check edge cases","message":"I propose reviewing edge cases."}"""
                : """{"action":"accept"}""";
        });
        using var state = fixture.State("project-a");
        var worker = fixture.Worker(model, state, "project-a");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var run = worker.RunAsync(stop.Token);
        try
        {
            await Until(() => fixture.Presence.IsListening("alpha"), stop.Token);
            Assert.True(fixture.Presence.IsListening("alpha","project-a"));
            Assert.False(fixture.Presence.IsListening("alpha","project-b"));
            var ignored = fixture.Store.Create("project-b", "OTHER_PROJECT_PRIVATE_GOAL", ["alpha", "beta"], Id());
            var plan = fixture.Store.Create("project-a", "Compare the implementation approaches", ["alpha", "beta"], Id());
            await Until(() => fixture.Store.Read("alpha", plan.HuddleId).Huddle.Participants.Single(p => p.AgentId == "alpha").Role is not null, stop.Token);
            var current = fixture.Store.Read("alpha", plan.HuddleId).Huddle;
            fixture.Store.ProposeRole("beta", plan.HuddleId, current.Revision, "Builder", "Implement the chosen approach", Id());
            await Until(() => fixture.Store.Read("alpha", plan.HuddleId).Huddle.AllAccepted, stop.Token);
            Assert.Equal(2, model.Calls);
            Assert.Equal(2,fixture.Store.WakeReceipts("project-a",plan.HuddleId).Count(r=>r.Mode=="text"&&r.Status=="accepted"));
            Assert.DoesNotContain(ignored.HuddleId, fixture.ReadIds);
            Assert.DoesNotContain(model.Prompts, prompt => prompt.Contains("OTHER_PROJECT_PRIVATE_GOAL", StringComparison.Ordinal));
            current = fixture.Store.Read("alpha", plan.HuddleId).Huddle;
            Assert.False(current.WorkAuthorized);
            Assert.Contains(fixture.Store.Read("alpha", plan.HuddleId).Events, e => e.Message == "I propose reviewing edge cases.");
            fixture.Store.Discuss("beta", plan.HuddleId, "More discussion on the same revision", Id());
            await Until(() => fixture.Presence.IsListening("alpha"), stop.Token);
            await Task.Delay(350, stop.Token);
            Assert.Equal(2, model.Calls);
            var actionsBeforeApproval = fixture.Actions;
            fixture.Store.Approve("project-a", plan.HuddleId, current.Revision, Id());
            await Task.Delay(350, stop.Token);
            fixture.Store.Stop("project-a", plan.HuddleId, current.Revision, Id());
            await Task.Delay(350, stop.Token);
            Assert.Equal(2, model.Calls);
            Assert.Equal(actionsBeforeApproval, fixture.Actions);
        }
        finally
        {
            stop.Cancel();
            try { await run; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task SameRevisionAndRepeatedDiscussionNeverLoopAcrossRestartAndBudgetPersists()
    {
        using var fixture = new Fixture();
        var plan = fixture.Store.Create("project-a", "KEEP_GOAL_OFF_DISK", ["alpha", "beta"], Id());
        var model = new Model(_ => """{"action":"discuss","message":"One concise reply"}""");
        var config = Config() with { MaxModelCallsPerHuddle = 2 };
        using (var first = fixture.State("project-a"))
        {
            var worker = fixture.Worker(model, first, "project-a", config);
            await worker.ProcessAsync(fixture.Items(), default);
            await worker.ProcessAsync(fixture.Items(), default);
            Assert.Equal(1, model.Calls);
        }
        using (var restarted = fixture.State("project-a"))
        {
            var worker = fixture.Worker(model, restarted, "project-a", config);
            await worker.ProcessAsync(fixture.Items(), default);
            Assert.Equal(1, model.Calls);
            fixture.Store.RequestChanges("project-a", plan.HuddleId, plan.Revision, "A revised goal", Id());
            await worker.ProcessAsync(fixture.Items(), default);
            Assert.Equal(2, model.Calls);
            Assert.Single(fixture.Store.Read("alpha", plan.HuddleId).Events, e => e.Message == "One concise reply");
            var latest = fixture.Store.Read("alpha", plan.HuddleId).Huddle;
            fixture.Store.RequestChanges("project-a", plan.HuddleId, latest.Revision, "Another revision", Id());
            await worker.ProcessAsync(fixture.Items(), default);
            Assert.Equal(2, model.Calls);
        }
        var serialized = string.Join('\n', Directory.EnumerateFiles(fixture.Root, "attempts.json", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.DoesNotContain("KEEP_GOAL_OFF_DISK", serialized);
        Assert.DoesNotContain("One concise reply", serialized);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopOrApprovalDuringGenerationDiscardsResponseWithoutAnyWorkerContribution(bool approve)
    {
        using var fixture = new Fixture();
        var plan = fixture.Store.Create("project-a", "Test approval race", ["alpha", "beta"], Id());
        plan = fixture.Store.ProposeRole("alpha", plan.HuddleId, plan.Revision, "Reviewer", "Review", Id());
        plan = fixture.Store.ProposeRole("beta", plan.HuddleId, plan.Revision, "Builder", "Build", Id());
        var model = new Model(_ => {
            if (approve)
            {
                fixture.Store.Accept("alpha", plan.HuddleId, plan.Revision, Id());
                fixture.Store.Approve("project-a", plan.HuddleId, plan.Revision, Id());
            }
            else fixture.Store.Stop("project-a", plan.HuddleId, plan.Revision, Id());
            return """{"action":"accept","message":"Must not be sent after the decision"}""";
        });
        using var state = fixture.State("project-a");
        var worker = fixture.Worker(model, state, "project-a");
        await worker.ProcessAsync(fixture.Items(), default);
        await worker.ProcessAsync(fixture.Items(), default);
        Assert.Equal(1, model.Calls);
        Assert.Equal(0, fixture.Actions);
        Assert.DoesNotContain(fixture.Store.Read("alpha", plan.HuddleId).Events, e => e.Message == "Must not be sent after the decision");
    }

    [Fact]
    public async Task FailedOrMalformedGenerationIsCountedBeforeExecutionAndNeverRepeatedAfterRestart()
    {
        using var fixture = new Fixture();
        fixture.Store.Create("project-a", "Test uncertain generation", ["alpha", "beta"], Id());
        var failed = new Model(_ => throw new IOException("DO_NOT_LOG_MODEL_DETAIL"));
        using (var first = fixture.State("project-a")) await fixture.Worker(failed, first, "project-a").ProcessAsync(fixture.Items(), default);
        var next = new Model(_ => """{"action":"role","role":"Reviewer","contribution":"Repeated"}""");
        using (var second = fixture.State("project-a")) await fixture.Worker(next, second, "project-a").ProcessAsync(fixture.Items(), default);
        Assert.Equal(1, failed.Calls);
        Assert.Equal(0, next.Calls);
        Assert.Equal(0, fixture.Actions);
        Assert.DoesNotContain("DO_NOT_LOG_MODEL_DETAIL", fixture.Diagnostics.ToString());
    }

    [Fact]
    public void StateLockPreventsDuplicateWorkerAndActionsRejectExecutionOrModelChosenIdentity()
    {
        using var fixture = new Fixture();
        using var state = fixture.State("project-a");
        Assert.Throws<IOException>(() => fixture.State("project-a"));
        Assert.Throws<InvalidDataException>(() => PlanningModelAction.Parse("""{"action":"execute","command":"anything"}""", Config()));
        Assert.Throws<InvalidDataException>(() => PlanningModelAction.Parse("""{"action":"accept","agentId":"someone-else"}""", Config()));
        Assert.Throws<InvalidDataException>(() => PlanningModelAction.Parse("""{"action":"accept","action":"wait"}""", Config()));
        Assert.Throws<InvalidDataException>(() => NativePlanningListener.Principal("lha1.api-openai.0.nonce.signature"));
    }

    private static PlanningListenerConfig Config() => new() { TextOnly = true };
    private static string Id() => Guid.NewGuid().ToString("N");
    private static async Task Until(Func<bool> condition, CancellationToken ct) { while (!condition()) await Task.Delay(10, ct); }
    private sealed class Model(Func<string, string> generate) : IPlanningTextModel
    {
        public int Calls;
        public List<string> Prompts { get; } = [];
        public Task<string> GenerateAsync(string prompt, CancellationToken ct)
        { Calls++; Prompts.Add(prompt); return Task.FromResult(generate(prompt)); }
    }
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("native-plan-listener-").FullName;
        public PlanningHuddleStore Store { get; }
        public PlanningListenerPresence Presence { get; } = new();
        public List<string> ReadIds { get; } = [];
        public int Actions;
        public StringWriter Diagnostics { get; } = new();
        private PlanningHuddleTools Tools { get; }
        public Fixture()
        {
            Store = new(Path.Combine(Root, "planning.db"));
            var context = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
            context.HttpContext.Items[CollaborationActor.AgentItemKey] = "alpha";
            Tools = new(Store, new CollaborationActor(context, new(), requireHttpAgent: true), Presence);
        }
        public PlanningListenerState State(string? project) => new(Root, new Uri("http://127.0.0.1:5180/mcp"), "alpha", project);
        public JsonElement Items() => JsonSerializer.SerializeToElement(Store.Inbox("alpha"), HuddleJson.Options);
        public PlanningParticipantListener Worker(IPlanningTextModel model, PlanningListenerState state, string? project, PlanningListenerConfig? config = null) =>
            new("alpha", project, config ?? Config(), state, model, Call, Diagnostics);
        private async Task<JsonElement> Call(string name, object args, CancellationToken ct)
        {
            var input = JsonSerializer.SerializeToElement(args);
            string IdValue() => input.GetProperty("huddleId").GetString()!;
            string Text(string key) => input.GetProperty(key).GetString()!;
            try
            {
                string json;
                switch (name)
                {
                    case "huddle_plan_inbox": json = Tools.Inbox(); break;
                    case "huddle_plan_delivery":json=Tools.Delivery(IdValue(),input.GetProperty("expectedRevision").GetInt32(),Text("requestId"),Text("mode"),Text("status"),input.TryGetProperty("lease",out var lease)?lease.GetString():null);break;
                    case "huddle_plan_wait": json = await Tools.WaitAsync(input.GetProperty("afterCursor").GetString(), input.GetProperty("timeoutSeconds").GetInt32(), ct,
                        input.TryGetProperty("projectId",out var project)?project.GetString():null,listenerMode:input.TryGetProperty("listenerMode",out var mode)?mode.GetString():null); break;
                    case "huddle_plan_read": ReadIds.Add(IdValue()); json = Tools.Read(IdValue(), compact: input.GetProperty("compact").GetBoolean()); break;
                    case "huddle_plan_discuss": Actions++; json = Tools.Discuss(IdValue(), Text("message"), Text("requestId"), input.GetProperty("expectedRevision").GetInt32()); break;
                    case "huddle_plan_role": Actions++; json = Tools.Role(IdValue(), input.GetProperty("expectedRevision").GetInt32(), Text("role"), Text("contribution"), Text("requestId")); break;
                    case "huddle_plan_accept": Actions++; json = Tools.Accept(IdValue(), input.GetProperty("expectedRevision").GetInt32(), Text("requestId")); break;
                    default: throw new InvalidOperationException("Unexpected tool.");
                }
                return JsonSerializer.Deserialize<JsonElement>(json);
            }
            catch (McpException) { throw new InvalidOperationException("Planning operation rejected."); }
        }
        public void Dispose() { Diagnostics.Dispose(); Directory.Delete(Root, recursive: true); }
    }
}
