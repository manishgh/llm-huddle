using System.Text.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.SessionFixture;
using LlmHuddle.Cli.McpTools;
using LlmHuddle.Cli.Security;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Interfaces;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Tests;

[Collection("Managed terminal environment")]
public sealed class AntigravityPlanningWakeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llm-huddle-wake-test-" + Guid.NewGuid().ToString("N"));
    private const string NativeId = "a0c4726b-c491-4d08-bdf6-074351851a7c";
    private sealed class Clock : TimeProvider
    { public DateTimeOffset Now = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }
    private PlanningHuddleStore Planning() => new(Path.Combine(_root, "planning.db"));
    private WakeLedger Ledger(Clock? clock = null, string origin = "http://127.0.0.1:5180", string conversation = NativeId, string project = "project") =>
        new(Path.Combine(_root, "wakes.db"), origin, "carbon", conversation, project, clock);

    [Fact]
    public void ApprovalRetriesAreBoundedAndIndependentOfPlanningCapsAndOtherRevisions()
    {
        var clock = new Clock(); var h = Guid.NewGuid().ToString("N"); var planning = Ledger(clock);
        for (var i = 0; i < 8; i++)
        {
            var lease = planning.Claim(h, "planning:" + i); Assert.NotNull(lease);
            planning.Complete(h, lease!, true, false); clock.Now = clock.Now.AddHours(1);
        }
        Assert.Null(planning.Claim(h, "planning:exhausted"));
        var approval = new WakeLedger(Path.Combine(_root, "wakes.db"), "http://127.0.0.1:5180", "carbon", NativeId, "project", clock, "approval");
        var row = h + ":approved:3";
        for (var i = 0; i < 12; i++)
        {
            var lease = approval.Claim(row, "approved"); Assert.NotNull(lease);
            approval.Complete(row, lease!, false, true);
            Assert.Null(approval.Claim(row, "approved")); clock.Now = clock.Now.AddHours(1);
        }
        Assert.Null(approval.Claim(row, "approved"));
        var fresh = approval.Claim(h + ":approved:4", "approved"); Assert.NotNull(fresh);
        approval.Complete(h + ":approved:4", fresh!, true, false);
        clock.Now = clock.Now.AddDays(10);
        Assert.Null(approval.Claim(h + ":approved:4", "approved"));
    }

    [Fact]
    public async Task ApprovedRevisionIsDurableConcurrentAndRecheckedBeforeDelivery()
    {
        var store = Planning();
        var h = store.Create("project", "Private goal", ["carbon", "codex"], Guid.NewGuid().ToString("N"));
        h = store.ProposeRole("carbon", h.HuddleId, h.Revision, "Research", "Private contribution", Guid.NewGuid().ToString("N"));
        h = store.ProposeRole("codex", h.HuddleId, h.Revision, "Review", "Evaluate", Guid.NewGuid().ToString("N"));
        h = store.Accept("carbon", h.HuddleId, h.Revision, Guid.NewGuid().ToString("N"));
        h = store.Approve("project", h.HuddleId, h.Revision, Guid.NewGuid().ToString("N"));
        WakeLedger ApprovalLedger() => new(Path.Combine(_root, "wakes.db"), "http://localhost", "carbon", NativeId, "project", purpose: "approval");
        Task<PlanningHuddleConversation> Read(CancellationToken _) => Task.FromResult(store.Read("carbon", h.HuddleId));
        var sends = 0;
        Task<bool> Send(string message, CancellationToken _) { Interlocked.Increment(ref sends); Assert.Equal(AntigravityPlanningWake.ApprovalInvitation(h.HuddleId, h.Revision), message); Assert.DoesNotContain("Private", message); return Task.FromResult(true); }
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => AntigravityPlanningWake.ProcessApprovalOnceAsync("carbon", "project", h.HuddleId, ApprovalLedger(), Read, Send))));
        Assert.Single(results, result => result); Assert.Equal(1, sends);
        Assert.False(await AntigravityPlanningWake.ProcessApprovalOnceAsync("carbon", "project", h.HuddleId, ApprovalLedger(), Read, Send));
        Assert.False(await AntigravityPlanningWake.ProcessApprovalOnceAsync("carbon", "wrong-project", h.HuddleId, ApprovalLedger(), Read, Send));
        h = store.RequestChanges("project", h.HuddleId, h.Revision, "Reconsider", Guid.NewGuid().ToString("N"));
        h = store.Accept("carbon", h.HuddleId, h.Revision, Guid.NewGuid().ToString("N"));
        h = store.Accept("codex", h.HuddleId, h.Revision, Guid.NewGuid().ToString("N"));
        h = store.Approve("project", h.HuddleId, h.Revision, Guid.NewGuid().ToString("N"));
        var reads = 0;
        Assert.False(await AntigravityPlanningWake.ProcessApprovalOnceAsync("carbon", "project", h.HuddleId, ApprovalLedger(), _ =>
        {
            if (++reads == 2) store.Stop("project", h.HuddleId, h.Revision, Guid.NewGuid().ToString("N"));
            return Read(_);
        }, Send));
        Assert.Equal(1, sends);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealAuthenticatedMcpWaitAutomaticallyWakesOnlyBoundProjectAndShutsDownBoundedly(bool approved)
    {
        var workspace = Path.Combine(_root, "workspace"); Directory.CreateDirectory(workspace);
        const string signingKey = "wake-fixture-node-signing-key-not-production";
        await using var app = RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse("memory://wake-integration-" + Guid.NewGuid().ToString("N")),
            new RelayWorkspaceConfig { ResolvedWorkspaceRoot = workspace }, "http://127.0.0.1:0", securityOptions: new("fixture-agent-key", signingKey));
        await app.StartAsync();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<int>? listener = null;
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var collaboration = app.Services.GetRequiredService<ICollaborationService>();
            var project = await collaboration.CreateProjectAsync(new("Wake test", CollaborationProjectKind.Research, "Disposable integration", Environment.UserName,
                Guid.NewGuid().ToString("N"), "carbon"));
            var planning = app.Services.GetRequiredService<PlanningHuddleStore>();
            var presence = app.Services.GetRequiredService<PlanningListenerPresence>();
            var output = Path.Combine(_root, "automatic-host-argv.json");
            var command = new AntigravityPlanningWake.AgentApiCommand(PtyManagedSessionManager.ResolveExecutable("dotnet")!,
                [typeof(FixtureAnchor).Assembly.Location, "--wake-fixture", output]);
            PlanningHuddle? existing = null;
            if (approved)
            {
                existing = planning.Create(project.ProjectId, "Private approved goal", ["carbon", "codex"], Guid.NewGuid().ToString("N"));
                existing = planning.ProposeRole("carbon", existing.HuddleId, existing.Revision, "Research", "Investigate", Guid.NewGuid().ToString("N"));
                existing = planning.ProposeRole("codex", existing.HuddleId, existing.Revision, "Review", "Evaluate", Guid.NewGuid().ToString("N"));
                existing = planning.Accept("carbon", existing.HuddleId, existing.Revision, Guid.NewGuid().ToString("N"));
                existing = planning.Approve(project.ProjectId, existing.HuddleId, existing.Revision, Guid.NewGuid().ToString("N"));
            }
            listener = AntigravityPlanningWake.RunAsync(NativeId, workspace, address + "/mcp", project.ProjectId, cancellation.Token,
                new(CollaborationActor.IssueAgentToken("carbon", signingKey), Path.Combine(_root, "sidecar-data"), command), huddleId: existing?.HuddleId, wakeOnApproval: approved);
            await Until(() => presence.IsListening("carbon"));
            planning.Create("other-project", "Must never reach this native conversation", ["carbon", "codex"], Guid.NewGuid().ToString("N"));
            await Task.Delay(800);
            if (!approved) Assert.False(File.Exists(output));
            var group = existing ?? planning.Create(project.ProjectId, "Private goal must not be copied into the native wake", ["carbon", "codex"], Guid.NewGuid().ToString("N"));
            await Until(() =>
            {
                if (!File.Exists(output)) return false;
                try { using var valid = JsonDocument.Parse(File.ReadAllText(output)); return true; }
                catch (Exception ex) when (ex is IOException or JsonException) { return false; }
            });
            using (var capture = JsonDocument.Parse(File.ReadAllText(output)))
            {
                var argv = capture.RootElement.GetProperty("arguments").EnumerateArray().Select(v => v.GetString()).ToArray();
                Assert.Equal(new[] { "send-message", NativeId, (approved ? AntigravityPlanningWake.ApprovalInvitation(group.HuddleId, group.Revision) : AntigravityPlanningWake.Invitation(group.HuddleId, group.Revision)) }, argv);
                Assert.DoesNotContain("Private goal", argv[2]);
                Assert.False(capture.RootElement.GetProperty("tokenPresent").GetBoolean());
            }
            var lastWrite = File.GetLastWriteTimeUtc(output);
            await Until(()=>planning.WakeReceipts(project.ProjectId,group.HuddleId).Any(r=>r.AgentId=="carbon"&&r.Status=="accepted"&&r.Mode==(approved?"antigravity-approved":"antigravity")));
            planning.Discuss("carbon", group.HuddleId, "Own event must not trigger another invocation", Guid.NewGuid().ToString("N"));
            await Task.Delay(800); Assert.Equal(lastWrite, File.GetLastWriteTimeUtc(output));
            Assert.Single(File.ReadAllLines(output));
            cancellation.Cancel();
            Assert.Equal(0, await listener.WaitAsync(TimeSpan.FromSeconds(5)));
            // Client completion precedes cancellation delivery to the outstanding HTTP tool call.
            // Require the server's presence lease to clear within a bound, rather than in the same tick.
            await Until(() => !presence.IsListening("carbon"), TimeSpan.FromSeconds(5));
            Assert.False(presence.IsListening("carbon"));
        }
        finally { cancellation.Cancel(); if (listener is not null) await listener.WaitAsync(TimeSpan.FromSeconds(5)); await app.StopAsync(); }

        async Task Until(Func<bool> condition, TimeSpan? timeout = null)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!condition() && timer.Elapsed < (timeout ?? TimeSpan.FromSeconds(10))) await Task.Delay(25);
            Assert.True(condition(), "Wake listener did not reach expected integration state.");
        }
    }

    [Fact]
    public async Task DurableNotificationUsesOnlyFixedPlanningReferenceAndDoesNotRepeatAfterRestart()
    {
        var store = Planning(); var h = store.Create("project", "UNTRUSTED project goal $(run) \" & user text", ["carbon", "codex"], Guid.NewGuid().ToString("N"));
        var sent = new List<string>();
        Task<PlanningHuddleConversation> Read(CancellationToken _) => Task.FromResult(store.Read("carbon", h.HuddleId));
        Task<bool> Send(string text, CancellationToken _) { sent.Add(text); return Task.FromResult(true); }
        Assert.True(await AntigravityPlanningWake.ProcessOnceAsync("carbon", NativeId, "project", h, Ledger(), Read, Send));
        Assert.False(await AntigravityPlanningWake.ProcessOnceAsync("carbon", NativeId, "project", h, Ledger(), Read, Send));
        var message = Assert.Single(sent);
        Assert.Contains(h.HuddleId, message); Assert.Contains("revision 1", message);
        Assert.DoesNotContain("UNTRUSTED", message); Assert.DoesNotContain("$(run)", message);
        Assert.Contains("Do not start work", message);
    }

    [Fact]
    public async Task CrossProjectInvitationNeverCausesEvenATranscriptRead()
    {
        var store = Planning(); var other = store.Create("other-project", "Other goal", ["carbon", "codex"], Guid.NewGuid().ToString("N"));
        Assert.False(await AntigravityPlanningWake.ProcessOnceAsync("carbon", NativeId, "project", other, Ledger(),
            _ => throw new InvalidOperationException("Cross-project read must never run"),
            (_, _) => throw new InvalidOperationException("Cross-project wake must never run")));
    }

    [Fact]
    public async Task ExactHuddleBindingSkipsOtherGroupInSameProjectBeforeReadingAndKeepsProjectGuard()
    {
        var store = Planning();
        var target = store.Create("project", "Target", ["carbon", "codex"], Guid.NewGuid().ToString("N"));
        var other = store.Create("project", "Other group", ["carbon", "codex"], Guid.NewGuid().ToString("N"));
        var reads = 0; var sends = 0;
        Task<PlanningHuddleConversation> Read(CancellationToken _) { reads++; return Task.FromResult(store.Read("carbon", target.HuddleId)); }
        Task<bool> Send(string _, CancellationToken __) { sends++; return Task.FromResult(true); }
        Assert.False(await AntigravityPlanningWake.ProcessOnceAsync("carbon", NativeId, "project", other, Ledger(), Read, Send, boundHuddleId: target.HuddleId));
        Assert.False(await AntigravityPlanningWake.ProcessOnceAsync("carbon", NativeId, "wrong-project", target, Ledger(), Read, Send, boundHuddleId: target.HuddleId));
        Assert.Equal(0, reads); Assert.Equal(0, sends);
        Assert.True(await AntigravityPlanningWake.ProcessOnceAsync("carbon", NativeId, "project", target, Ledger(), Read, Send, boundHuddleId: target.HuddleId));
        Assert.Equal(1, sends);
        Assert.False(await AntigravityPlanningWake.ProcessOnceAsync("carbon", NativeId, "project", other, Ledger(),
            _ => Task.FromResult(store.Read("carbon", other.HuddleId)), Send, boundHuddleId: target.HuddleId));
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task OwnChangesAcceptedApprovedAndStoppedStatesDoNotWake()
    {
        var store = Planning(); var h = store.Create("project", "Goal", ["carbon", "codex"], Guid.NewGuid().ToString("N"));
        var clock = new Clock(); var sends = 0;
        async Task<bool> Run() => await AntigravityPlanningWake.ProcessOnceAsync("carbon", NativeId, "project", h, Ledger(clock),
            _ => Task.FromResult(store.Read("carbon", h.HuddleId)), (_, _) => { sends++; return Task.FromResult(true); });
        Assert.True(await Run());
        store.Discuss("carbon", h.HuddleId, "Own planning contribution", Guid.NewGuid().ToString("N")); clock.Now = clock.Now.AddMinutes(2);
        Assert.False(await Run());
        h = store.ProposeRole("carbon", h.HuddleId, h.Revision, "Research", "Investigate", Guid.NewGuid().ToString("N"));
        Assert.False(await Run());
        h = store.ProposeRole("codex", h.HuddleId, h.Revision, "Review", "Evaluate", Guid.NewGuid().ToString("N")); clock.Now = clock.Now.AddMinutes(2);
        Assert.True(await Run());
        h = store.Accept("carbon", h.HuddleId, h.Revision, Guid.NewGuid().ToString("N"));
        store.Discuss("codex", h.HuddleId, "Peer discussion after carbon already accepted", Guid.NewGuid().ToString("N")); clock.Now = clock.Now.AddMinutes(2);
        Assert.False(await Run());
        h = store.Approve("project", h.HuddleId, h.Revision, Guid.NewGuid().ToString("N")); Assert.False(await Run());
        h = store.Stop("project", h.HuddleId, h.Revision, Guid.NewGuid().ToString("N")); Assert.False(await Run());
        Assert.Equal(2, sends);
    }

    [Fact]
    public async Task RecheckSuppressesOwnerStopBetweenClaimAndHostInvocation()
    {
        var store = Planning(); var h = store.Create("project", "Goal", ["carbon", "codex"], Guid.NewGuid().ToString("N"));
        var reads = 0;
        Assert.False(await AntigravityPlanningWake.ProcessOnceAsync("carbon", NativeId, "project", h, Ledger(), _ =>
        {
            if (++reads == 2) store.Stop("project", h.HuddleId, h.Revision, Guid.NewGuid().ToString("N"));
            return Task.FromResult(store.Read("carbon", h.HuddleId));
        }, (_, _) => throw new InvalidOperationException("Stopped huddle must not wake")));
    }

    [Fact]
    public async Task ConcurrentClaimsFailureBackoffAndLifetimeCapsPersist()
    {
        var clock = new Clock(); var ledger = Ledger(clock); var h = Guid.NewGuid().ToString("N");
        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Ledger(clock).Claim(h, "1:0"))));
        var lease = Assert.Single(claims.OfType<string>());
        ledger.Complete(h, lease, false, true);
        Assert.Null(Ledger(clock).Claim(h, "1:0")); clock.Now = clock.Now.AddMinutes(2);
        var retry = Ledger(clock).Claim(h, "1:0"); Assert.NotNull(retry); ledger.Complete(h, retry!, true, false);
        clock.Now = clock.Now.AddMinutes(2); Assert.Null(Ledger(clock).Claim(h, "1:0"));
        for (var i = 1; i < 8; i++)
        {
            var next = ledger.Claim(h, "1:" + i); Assert.NotNull(next); ledger.Complete(h, next!, true, false); clock.Now = clock.Now.AddMinutes(2);
        }
        Assert.Null(ledger.Claim(h, "2:99"));
        Assert.NotNull(Ledger(clock, conversation: "b0c4726bc4914d08bdf6074351851a7c").Claim(h, "2:99"));
        Assert.NotNull(Ledger(clock, project: "other-project").Claim(h, "2:99"));
    }

    [Theory]
    [InlineData("../../other")]
    [InlineData("--new-conversation")]
    [InlineData("native id & commands")]
    public void InvalidConversationBindingIsRejected(string id) => Assert.Throws<ArgumentException>(() => AntigravityPlanningWake.ValidateId(id));

    [Fact]
    public void StrictOfficialWindowsShimIsRecognizedWithoutExecutingBatchOrAcceptingExtraCommands()
    {
        var bin = Path.Combine(_root, "host-bin"); var workspace = Path.Combine(_root, "workspace"); Directory.CreateDirectory(bin); Directory.CreateDirectory(workspace);
        var executable = Path.Combine(bin, "language_server.exe"); File.WriteAllText(executable, "fixture placeholder; never executed");
        var shim = Path.Combine(bin, "agentapi.bat");
        File.WriteAllText(shim, "@echo off\n\"" + executable + "\" agentapi %*\n");
        var accepted = AntigravityPlanningWake.RecognizeWindowsShim(shim, workspace);
        Assert.NotNull(accepted); Assert.Equal(executable, accepted.Executable); Assert.Equal(new[] { "agentapi" }, accepted.PrefixArguments);
        foreach (var bad in new[] { "@echo off\n\"" + executable + "\" agentapi %* & calc\n", "@echo off\ncmd /c \"" + executable + "\" agentapi %*\n",
            "@echo off\n\"relative/language_server.exe\" agentapi %*\n", "@echo off\n\"" + executable + "\" agentapi %*\necho extra\n" })
        { File.WriteAllText(shim, bad); Assert.Null(AntigravityPlanningWake.RecognizeWindowsShim(shim, workspace)); }
        Assert.Null(AntigravityPlanningWake.ResolveAgentApi(workspace, workspace));
    }

    [Fact]
    public async Task ActualSubprocessReceivesSeparateArgvAndNoScopedOrApiSecrets()
    {
        Directory.CreateDirectory(_root); var output = Path.Combine(_root, "argv.json");
        var before = Environment.GetEnvironmentVariable("LLM_HUDDLE_AGENT_TOKEN"); var api = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("LLM_HUDDLE_AGENT_TOKEN", "must-not-reach-native-host"); Environment.SetEnvironmentVariable("OPENAI_API_KEY", "must-not-reach-native-host");
            var command = new AntigravityPlanningWake.AgentApiCommand(PtyManagedSessionManager.ResolveExecutable("dotnet")!,
                [typeof(FixtureAnchor).Assembly.Location, "--wake-fixture", output]);
            var notice = AntigravityPlanningWake.Invitation(Guid.NewGuid().ToString("N"), 4);
            Assert.True(await AntigravityPlanningWake.SendAsync(command, _root, NativeId, notice, CancellationToken.None));
            using var captured = JsonDocument.Parse(File.ReadAllText(output));
            Assert.Equal(new[] { "send-message", NativeId, notice }, captured.RootElement.GetProperty("arguments").EnumerateArray().Select(v => v.GetString()));
            Assert.False(captured.RootElement.GetProperty("tokenPresent").GetBoolean()); Assert.False(captured.RootElement.GetProperty("apiKeyPresent").GetBoolean());
        }
        finally { Environment.SetEnvironmentVariable("LLM_HUDDLE_AGENT_TOKEN", before); Environment.SetEnvironmentVariable("OPENAI_API_KEY", api); }
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var file in Directory.GetFiles(_root, "*.db", SearchOption.AllDirectories))
        {
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = Path.GetFullPath(file), Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate, Pooling = true, DefaultTimeout = 5 }.ToString());
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
        }
        Directory.Delete(_root, true);
    }
}
