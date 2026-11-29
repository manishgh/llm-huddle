using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Persistence;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Tests;

public sealed class CollaborationDashboardTests
{
    [Fact]
    public async Task TrashEndpointsRequireOwnerAndRestoreSameIdsWithoutStartingWork()
    {
        var root = Directory.CreateTempSubdirectory("huddle-trash-http-").FullName;
        try
        {
            var workspace = Directory.CreateDirectory(Path.Combine(root, "checkout")).FullName;
            var password = new LocalDashboardPassword(workspace, credentialDirectory: Path.Combine(root, "credentials"));
            password.SetPassword("disposable trash test password");
            await using var app = RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse("memory://trash-" + Guid.NewGuid()),
                new RelayWorkspaceConfig { ResolvedWorkspaceRoot = workspace }, "http://127.0.0.1:0",
                securityOptions: new("test-agent-secret-12345", "test-operator-secret-67890") { DashboardPassword = password });
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new(address) };
            http.DefaultRequestHeaders.Add("Origin", address);
            var catalog = app.Services.GetRequiredService<ICollaborationService>();
            var project = await catalog.CreateProjectAsync(new("Example", CollaborationProjectKind.Research, "Example", Environment.UserName, "create", "codex"));
            var foreign = await catalog.CreateProjectAsync(new("Separate", CollaborationProjectKind.Research, "Separate", "another-owner", "separate", "codex"));
            var plans = app.Services.GetRequiredService<PlanningHuddleStore>();
            var thread = plans.Create(project.ProjectId, "Review the preview", ["codex", "carbon"], "start");
            var file = Path.Combine(workspace, "example.md");
            await File.WriteAllTextAsync(file, "work product");
            var projectUrl = "/api/operator/projects/" + project.ProjectId;
            var move = "/api/operator/trash/move/" + project.ProjectId;
            var restore = "/api/operator/trash/restore/" + project.ProjectId;
            var child = "/" + thread.HuddleId;
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync(move, null)).StatusCode);
            (await http.PostAsJsonAsync("/api/dashboard/login", new { password = "disposable trash test password" })).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("/api/operator/trash/move/" + foreign.ProjectId, null)).StatusCode);
            (await http.PostAsync(move + child, null)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(projectUrl + "/huddles" + child)).StatusCode);
            (await http.PostAsync(move, null)).EnsureSuccessStatusCode();
            Assert.DoesNotContain(project.ProjectId, await http.GetStringAsync("/api/operator/projects"));
            Assert.Contains("Example", await http.GetStringAsync("/api/operator/trash"));
            (await http.PostAsync(restore, null)).EnsureSuccessStatusCode();
            Assert.DoesNotContain(thread.HuddleId, await http.GetStringAsync(projectUrl + "/huddles"));
            (await http.PostAsync(restore + child, null)).EnsureSuccessStatusCode();
            Assert.Equal(PlanningHuddleState.Stopped, plans.Get(project.ProjectId, thread.HuddleId)!.Huddle.State);
            Assert.Equal("work product", await File.ReadAllTextAsync(file));
            await app.StopAsync();
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("carbon", "codex")]
    [InlineData("codex", "claude")]
    [InlineData("claude", "carbon")]
    public async Task ApprovalInbox_RequiresPasswordCookie_AndMatchesActualConsentAndPeerStates(string inviter, string invitee)
    {
        var directory = Path.Combine(Path.GetTempPath(), "huddle-dashboard-inbox-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(directory, "workspace");
        Directory.CreateDirectory(workspace);
        try
        {
            var password = new LocalDashboardPassword(workspace, credentialDirectory: Path.Combine(directory, "credentials"));
            password.SetPassword("test-only dashboard password 9473");
            await using var app = RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse($"memory://inbox-{Guid.NewGuid():N}"),
                new RelayWorkspaceConfig { ResolvedWorkspaceRoot = workspace }, "http://127.0.0.1:0",
                securityOptions: new("test-agent-secret-12345", "test-operator-secret-67890") { DashboardPassword = password });
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = new(address) };
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/operator/approval-inbox")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/operator/sessions")).StatusCode);
            foreach (var credential in new[] { "test-agent-secret-12345", "test-operator-secret-67890" })
            {
                http.DefaultRequestHeaders.Authorization = new("Bearer", credential);
                Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/operator/approval-inbox")).StatusCode);
                Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/operator/sessions")).StatusCode);
            }
            http.DefaultRequestHeaders.Authorization = null;
            http.DefaultRequestHeaders.Add("Origin", address);
            var login = await http.PostAsJsonAsync("/api/dashboard/login", new { password = "test-only dashboard password 9473", rememberMe = false });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            using (var loginBody = JsonDocument.Parse(await login.Content.ReadAsStringAsync()))
            {
                Assert.True(loginBody.RootElement.GetProperty("authenticated").GetBoolean());
                Assert.False(loginBody.RootElement.TryGetProperty("token", out _));
            }
            var cookie = string.Join(' ', login.Headers.GetValues("Set-Cookie"));
            Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("max-age", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/operator/sessions")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/operator/workspace-chats")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/operator/workspace-chats/first-huddle/messages")).StatusCode);
            var service = app.Services.GetRequiredService<ICollaborationService>();
            var project = await service.CreateProjectAsync(new("Provider invitation", CollaborationProjectKind.Research,
                "Compare approaches", Environment.UserName, Guid.NewGuid().ToString("N"), inviter));
            var terms = new CollaborationTerms("Researcher", "Reviewer", "Compare evidence", "Read-only");
            Task<CollaborationInvitation> Invite() => service.CreateInvitationAsync(new(project.ProjectId, Environment.UserName,
                inviter, invitee, terms, Guid.NewGuid().ToString("N"), new(inviter, "claimed-host-chat", "https://example.invalid/chat")));
            async Task<JsonDocument> Inbox(bool pendingOnly = false) => JsonDocument.Parse(await http.GetStringAsync("/api/operator/approval-inbox?pendingOnly=" + pendingOnly.ToString().ToLowerInvariant()));
            async Task AssertStatus(string id, string label, bool needsApproval, CollaborationState expectedState)
            {
                using var inbox = await Inbox();
                var item = inbox.RootElement.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("invitation").GetProperty("invitationId").GetString() == id);
                Assert.Equal(label, item.GetProperty("statusLabel").GetString());
                Assert.Equal(needsApproval, item.GetProperty("needsHumanApproval").GetBoolean());
                Assert.True(item.GetProperty("requesterMatchesOperator").GetBoolean());
                Assert.Equal(expectedState.ToString(), item.GetProperty("invitation").GetProperty("state").GetString());
                Assert.Equal(expectedState, (await service.GetConversationAsync(id))!.Invitation.State);
            }
            async Task<HttpResponseMessage> Decide(string id, HumanDecision decision, ConsentScope scope, int revision = 1) =>
                await http.PostAsJsonAsync("/api/operator/conversations/" + id + "/decision", new { decision = decision.ToString(), scope = scope.ToString(), expectedRevision = revision, requestId = Guid.NewGuid().ToString("N") });
            using (var empty = await Inbox(true)) Assert.Empty(empty.RootElement.GetProperty("items").EnumerateArray());
            var first = await Invite();
            await AssertStatus(first.InvitationId, "Needs human approval", true, CollaborationState.Pending);
            Assert.Equal(HttpStatusCode.OK, (await Decide(first.InvitationId, HumanDecision.Approve, ConsentScope.Once)).StatusCode);
            await AssertStatus(first.InvitationId, "Approved — waiting for participant acceptance", false, CollaborationState.Pending);
            await service.AcceptAsync(first.InvitationId, inviter, 1, Guid.NewGuid().ToString("N"));
            await service.AcceptAsync(first.InvitationId, invitee, 1, Guid.NewGuid().ToString("N"));
            await AssertStatus(first.InvitationId, "Approved — ready for a participant to start", false, CollaborationState.Ready);
            var second = await Invite();
            await AssertStatus(second.InvitationId, "Needs human approval", true, CollaborationState.Pending);
            Assert.Equal(HttpStatusCode.OK, (await Decide(second.InvitationId, HumanDecision.Deny, ConsentScope.Once)).StatusCode);
            await AssertStatus(second.InvitationId, "Denied by the human operator", false, CollaborationState.Denied);
            var third = await Invite();
            Assert.Equal(HttpStatusCode.OK, (await Decide(third.InvitationId, HumanDecision.Approve, ConsentScope.Once)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Decide(third.InvitationId, HumanDecision.Revoke, ConsentScope.Once)).StatusCode);
            await AssertStatus(third.InvitationId, "Permission revoked", false, CollaborationState.Revoked);
            var revised = await service.ProposeTermsAsync(first.InvitationId, inviter, 1, terms with { Work = "Revised research" }, Guid.NewGuid().ToString("N"));
            Assert.Equal(2, revised.Revision);
            await AssertStatus(first.InvitationId, "Needs human approval", true, CollaborationState.Pending);
            Assert.Equal(HttpStatusCode.Conflict, (await Decide(first.InvitationId, HumanDecision.Approve, ConsentScope.Once, revision: 1)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/api/dashboard/logout", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/operator/approval-inbox")).StatusCode);
            await app.StopAsync();
        }
        finally
        {
            // Close only this disposable collaboration DB's idle pool before Windows cleanup.
            using var pooled = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(workspace, ".llm-huddle", "collaboration.db"),
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate, Pooling = true, DefaultTimeout = 5
            }.ToString());
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(pooled);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class DecisionLogs : ILoggerProvider
    {
        public ConcurrentQueue<Dictionary<string, object?>> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Capture(this, categoryName);
        public void Dispose() { }
        private sealed class Capture(DecisionLogs owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (category == "LlmHuddle.Operations.OperatorDecision" && state is IEnumerable<KeyValuePair<string, object?>> fields)
                    owner.Entries.Enqueue(fields.ToDictionary(f => f.Key, f => f.Value));
            }
        }
    }
    private sealed class DashboardFixture : ICollaborationService, ICollaborationOperator
    {
        public CollaborationProject Project { get; } = new("project-id", "<script>private title</script>", CollaborationProjectKind.Research,
            "Research description", "research/branch", "claimed-user", "agent-one", DateTimeOffset.UtcNow);
        public CollaborationInvitation Invitation { get; private set; } = new("invite-id", "project-id", "claimed-user", "agent-one", "agent-two",
            new("Researcher", "Reviewer", "Read and compare", "Do not modify files"), 2, true, true, CollaborationState.Pending,
            null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        public string? DecidedBy { get; private set; }
        public int? DecidedRevision { get; private set; }
        public Task<IReadOnlyList<CollaborationProject>> ListProjectsAsync(string? requestedByUserId = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CollaborationProject>>([Project]);
        public Task<IReadOnlyList<CollaborationProject>> ListAccessibleProjectsAsync(string agentId, CancellationToken ct = default) => ListProjectsAsync(ct: ct);
        public Task<IReadOnlyList<CollaborationConversation>> ListConversationsAsync(string projectId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CollaborationConversation>>([Conversation()]);
        private CollaborationConversation Conversation() => new(Project, Invitation, Enumerable.Range(1, 3).Select(n =>
            new CollaborationEvent(n, "event-" + n, Project.ProjectId, Invitation.InvitationId, "comment", CollaborationActorKind.Agent,
                "agent-one", 2, "<img src=x onerror=alert(1)>", null, new("Codex", "host-chat", "javascript:alert(1)"), DateTimeOffset.UtcNow)).ToArray());
        public Task<CollaborationConversation?> GetConversationAsync(string invitationId, CancellationToken ct = default) => Task.FromResult<CollaborationConversation?>(Conversation());
        public Task<CollaborationInvitation> DecideAsync(string invitationId, int expectedRevision, HumanDecision decision, ConsentScope scope,
            string authenticatedUserId, string requestId, string? reason = null, CancellationToken ct = default)
        {
            if (expectedRevision != Invitation.Revision) throw new InvalidOperationException("Terms changed.");
            DecidedBy = authenticatedUserId;
            DecidedRevision = expectedRevision;
            return Task.FromResult(Invitation);
        }
        public Task<CollaborationProject> CreateProjectAsync(CreateProjectRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CollaborationInvitation> CreateInvitationAsync(CreateInvitationRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<CollaborationInvitation>> ListInboxAsync(string agentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CollaborationInvitation> ProposeTermsAsync(string invitationId, string agentId, int expectedRevision, CollaborationTerms terms, string requestId, string? message = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CollaborationInvitation> AcceptAsync(string invitationId, string agentId, int expectedRevision, string requestId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CollaborationInvitation> DeclineAsync(string invitationId, string agentId, int expectedRevision, string requestId, string? reason = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CollaborationInvitation> StartAsync(string invitationId, string agentId, int expectedRevision, string requestId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CollaborationInvitation> CompleteAsync(string invitationId, string agentId, int expectedRevision, string requestId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CollaborationInvitation> AddCommentAsync(string invitationId, string agentId, string requestId, string message, HostChatReference? hostChat = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task DashboardShellAndPagedTranscript_DoNotEmbedData_AndDecisionsBindDisplayedRevisionAndLocalHuman()
    {
        var fixture = new DashboardFixture();
        var builder = WebApplication.CreateBuilder();
        var logs = new DecisionLogs();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(options =>
        {
            foreach (var converter in RelayJson.Options.Converters) options.SerializerOptions.Converters.Add(converter);
        });
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse($"memory://dashboard-{Guid.NewGuid():N}"));
        await using var ownedStore = store;
        await using var ownedNotifier = notifier;
        builder.Services.AddSingleton<IRelayStore>(store);
        builder.Services.AddSingleton<ICollaborationService>(fixture);
        builder.Services.AddSingleton<ICollaborationOperator>(fixture);
        await using var app = builder.Build();
        CollaborationDashboard.Map(app);
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        var shell = await http.GetAsync("/");
        var html = await shell.Content.ReadAsStringAsync();
        Assert.Equal("no-store", shell.Headers.CacheControl?.ToString());
        Assert.Contains("frame-ancestors 'none'", shell.Content.Headers.TryGetValues("Content-Security-Policy", out var csp) ? string.Join(' ', csp) : string.Join(' ', shell.Headers.GetValues("Content-Security-Policy")));
        Assert.Contains("type=\"password\"", html);
        Assert.Contains("Dashboard password", html);
        Assert.Contains("dotnet run --project src/LlmHuddle.Cli -- set-dashboard-password --workspace .", html);
        Assert.Contains("dotnet run --project src/LlmHuddle.Cli -- set-dashboard-password --generate --workspace .", html);
        Assert.Contains("same workspace folder", html);
        Assert.Contains("Set up dashboard", html);
        Assert.Contains("/api/dashboard/setup/open", html);
        Assert.Contains("/api/dashboard/setup/complete", html);
        Assert.Contains("history.replaceState(null,'',location.pathname+location.search)", html);
        Assert.Contains("Save your generated password", html);
        Assert.Contains("Read a shared transcript", html);
        Assert.Contains("Approve once for the displayed revision", html);
        Assert.Contains("Deny applies to one invitation", html);
        Assert.Contains("Remember this browser", html);
        Assert.DoesNotContain("id=\"remember-browser\" type=\"checkbox\" checked", html);
        Assert.Contains("fetch('/api/dashboard/login'", html);
        Assert.Contains("rememberMe:$('remember-browser').checked", html);
        Assert.Contains("credentials:'same-origin'", html);
        Assert.DoesNotContain("'Authorization':'Bearer '", html);
        Assert.DoesNotContain("Dashboard access key", html);
        Assert.DoesNotContain("dashboard-key-path", html);
        Assert.Contains("Project invitations", html);
        Assert.Contains("Open a project thread to approve its plan.", html);
        Assert.Contains("Nothing is approved until you press the approval button", html);
        Assert.Contains("/assets/xterm.js", html);
        Assert.Contains("/assets/managed-sessions.js", html);
        Assert.Contains("/assets/connected-chats.js", html);
        Assert.Contains("/assets/planning-huddles.js", html);
        Assert.Contains("/assets/workspace-refresh.js", html);
        Assert.Contains("/assets/native-projects.js", html);
        Assert.DoesNotContain("Direct messages", html);
        Assert.Contains("renderProjectAccess", await http.GetStringAsync("/assets/project-access.js"));
        var nativeProjectScript = await http.GetStringAsync("/assets/native-projects.js");
        Assert.Contains("newNativeProjectPage", nativeProjectScript);
        Assert.DoesNotContain("innerHTML", nativeProjectScript);
        var refreshScript = await http.GetStringAsync("/assets/workspace-refresh.js");
        Assert.Contains("workspaceRefreshProjects", refreshScript);
        Assert.DoesNotContain("innerHTML", refreshScript);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/assets/xterm.js")).StatusCode);
        Assert.Contains("MIT", await http.GetStringAsync("/assets/xterm-LICENSE.txt"));
        var sessionsScript = await http.GetStringAsync("/assets/managed-sessions.js");
        var connectedChatsScript = await http.GetStringAsync("/assets/connected-chats.js");
        Assert.Contains("huddle_chat_register", connectedChatsScript);
        Assert.Contains("I authorize only these two chats for this project and assignment.", connectedChatsScript);
        Assert.DoesNotContain("innerHTML", connectedChatsScript);
        var planningScript = await http.GetStringAsync("/assets/planning-huddles.js");
        Assert.Contains("New thread", planningScript);
        Assert.Contains("planningBudgetUsd", planningScript);
        Assert.Contains("expectedRevision", planningScript);
        Assert.DoesNotContain("innerHTML", planningScript);
        Assert.Contains("new Terminal(", sessionsScript);
        Assert.Contains("No prompt is sent at launch", sessionsScript);
        Assert.Contains("View a second session alongside", sessionsScript);
        Assert.Contains("terminal.write(output.text)", sessionsScript);
        Assert.Contains("textContent", html);
        Assert.DoesNotContain("innerHTML", html);
        Assert.DoesNotContain("localStorage", html);
        Assert.DoesNotContain("sessionStorage", html);
        Assert.DoesNotContain(fixture.Project.Name, html);
        using var projects = JsonDocument.Parse(await http.GetStringAsync("/api/operator/projects?limit=1&offset=0"));
        Assert.Equal(fixture.Project.Name, projects.RootElement.GetProperty("items")[0].GetProperty("name").GetString());
        using var events = JsonDocument.Parse(await http.GetStringAsync("/api/operator/conversations/invite-id/events?limit=1&afterSequence=1"));
        Assert.Equal(2, events.RootElement.GetProperty("items")[0].GetProperty("sequence").GetInt64());
        Assert.Equal(2, events.RootElement.GetProperty("nextAfter").GetInt64());
        var incomplete = await http.PostAsJsonAsync("/api/operator/conversations/invite-id/decision", new { decision = "Approve", expectedRevision = 2, requestId = "one" });
        Assert.Equal(HttpStatusCode.BadRequest, incomplete.StatusCode);
        var stale = await http.PostAsJsonAsync("/api/operator/conversations/invite-id/decision", new { decision = "Approve", scope = "Once", expectedRevision = 1, requestId = "two" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var decision = await http.PostAsJsonAsync("/api/operator/conversations/invite-id/decision", new { decision = "Approve", scope = "Once", expectedRevision = 2, requestId = "three", authenticatedUserId = "spoofed-user", reason = "private operator reason" });
        Assert.Equal(HttpStatusCode.OK, decision.StatusCode);
        Assert.Equal(Environment.UserName, fixture.DecidedBy);
        Assert.Equal(2, fixture.DecidedRevision);
        Assert.Equal(2, logs.Entries.Count);
        Assert.All(logs.Entries, fields =>
        {
            Assert.Equal(new[] { "Decision", "Revision", "Scope", "TraceId", "{OriginalFormat}" }.Order(), fields.Keys.Order());
            Assert.DoesNotContain("private operator reason", string.Join(' ', fields.Values));
            Assert.DoesNotContain("spoofed-user", string.Join(' ', fields.Values));
            Assert.DoesNotContain(fixture.Invitation.InvitationId, string.Join(' ', fields.Values));
        });
        await app.StopAsync();
    }
}

