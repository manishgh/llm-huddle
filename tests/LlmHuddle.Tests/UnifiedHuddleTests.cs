using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LlmHuddle.Cli.McpTools;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.Connectors;
using LlmHuddle.Infrastructure.ManagedSessions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LlmHuddle.Tests;

public sealed class UnifiedHuddleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llm-huddle-unified-tests-" + Guid.NewGuid().ToString("N"));
    private static string Id() => Guid.NewGuid().ToString("N");

    public UnifiedHuddleTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void MultiModelRostersFourToEightLeaderElectionLegacyDeserializationAndIdempotencyWork()
    {
        var dbPath = Path.Combine(_root, "roster.db");
        var store = new PlanningHuddleStore(dbPath);

        // 8-model roster succeeds and deterministically elects highest-tier native leader with 0 tokens.
        var eightAgents = new[] { "neon", "astra", "codex", "gemini", "sonnet", "opus", "carbon", "api-o3" };
        var profiles = new Dictionary<string, string> { ["api-o3"] = "o3-profile@hash" };
        var huddle8 = store.Create("proj", "Architect unified distributed cache", eightAgents, "req-8", 0.5m, profiles);
        Assert.Equal(8, huddle8.Participants.Count);
        // Both "carbon" (+100+40=140) and "opus" (+100+40=140) tie on score 140; lexicographical tie-break picks "carbon"!
        // Metered "api-o3" gets 0+40=40 so native always beats metered api-*.
        Assert.Equal("carbon", huddle8.LeaderAgentId);
        Assert.Equal("auto", huddle8.WorkspaceMode);

        // Explicit leader validation: native overrides auto-election; metered leader rejected when native exists.
        var explicitLeader = store.Create("proj", "Explicit opus lead", ["carbon", "opus", "astra", "neon"], Id(), leaderAgentId: "opus",
            workspaceMode: "shared-leases", pathLeases: new Dictionary<string, string[]> { ["opus"] = ["src/Core/**"], ["astra"] = ["src/Api/**"] });
        Assert.Equal("opus", explicitLeader.LeaderAgentId);
        Assert.Equal("shared-leases", explicitLeader.WorkspaceMode);
        Assert.Equal(new[] { "src/Core/**" }, explicitLeader.PathLeases!["opus"]);
        Assert.Throws<ArgumentException>(() => store.Create("proj", "Bad metered leader", ["carbon", "api-o3"], Id(), 0.5m, profiles, leaderAgentId: "api-o3"));
        Assert.Throws<ArgumentException>(() => store.Create("proj", "Outsider leader", ["carbon", "astra"], Id(), leaderAgentId: "neon"));
        Assert.Throws<ArgumentException>(() => store.Create("proj", "Nine models", ["a1", "a2", "a3", "a4", "a5", "a6", "a7", "a8", "a9"], Id()));

        // Standing approval policy also supports 4..8 participants.
        var scopes4 = new[]
        {
            new ProjectApprovalParticipantScope("carbon", "antigravity", _root, "existing", Guid.NewGuid().ToString("D"), false),
            new ProjectApprovalParticipantScope("opus", "claude", _root, "new", null, false),
            new ProjectApprovalParticipantScope("astra", "codex", _root, "new", null, false),
            new ProjectApprovalParticipantScope("neon", "claude", _root, "new", null, false)
        };
        var policy = store.SetApprovalPolicy("proj", Environment.UserName, 0, true, scopes4, Id());
        Assert.Equal(4, policy.Participants.Count);

        // Legacy SQLite row without leaderAgentId, workspaceMode, or pathLeases deserializes cleanly with WorkspaceMode == "auto".
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE planning_huddles SET payload_json = json_remove(payload_json, '$.leaderAgentId', '$.workspaceMode', '$.pathLeases') WHERE huddle_id = $id;";
            cmd.Parameters.AddWithValue("$id", huddle8.HuddleId);
            cmd.ExecuteNonQuery();
        }
        var legacyLoaded = store.Get("proj", huddle8.HuddleId)!.Huddle;
        Assert.Null(legacyLoaded.LeaderAgentId);
        Assert.Equal("auto", legacyLoaded.WorkspaceMode);
        Assert.Null(legacyLoaded.PathLeases);

        // Legacy idempotency retry with default omitted parameters produces identical fingerprint hash.
        var retry = store.Create("proj", "Architect unified distributed cache", eightAgents.Reverse().ToArray(), "req-8", 0.5m, profiles);
        Assert.Equal(huddle8.HuddleId, retry.HuddleId);
    }

    [Fact]
    public async Task FullHttpAndMcpUnifiedRoomFlow_OwnerChatLeaderCrownReviewsCheckpointsBlackboardDeltaCompactAndWorktrees()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_root, "node")).FullName;
        var gitRepo = Directory.CreateDirectory(Path.Combine(_root, "git-project")).FullName;
        var plainFolder = Directory.CreateDirectory(Path.Combine(_root, "plain-project")).FullName;

        var config = await WorkspaceConfigLoader.LoadOrDefaultAsync(workspace);
        config.PlanningApiProfiles.Clear();
        const string ownerKey = "unified-owner-test-key";
        await using var app = HuddleServer.BuildWebApplication(config, "http://127.0.0.1:0", securityOptions: new(ownerKey));
        await app.StartAsync();

        try
        {
            var origin = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            using var owner = new HttpClient { BaseAddress = origin };
            owner.DefaultRequestHeaders.Authorization = new("Bearer", ownerKey);

            // Register 4 native agents across Claude, OpenAI/Codex, and Gemini/Antigravity.
            var bus = app.Services.GetRequiredService<AgentRegistry>();
            var now = DateTimeOffset.UtcNow;
            await bus.UpsertAgentAsync(new("carbon", "Carbon Gemini", ModelFamily.Gemini, "gemini-2.5-pro", BillingMode.SubscriptionCli, workspace, now, now));
            await bus.UpsertAgentAsync(new("opus", "Claude Opus", ModelFamily.Claude, "claude-opus-4-6", BillingMode.SubscriptionCli, workspace, now, now));
            await bus.UpsertAgentAsync(new("astra", "OpenAI Astra", ModelFamily.CodexGpt, "gpt-5.4", BillingMode.SubscriptionCli, workspace, now, now));
            await bus.UpsertAgentAsync(new("neon", "Claude Neon", ModelFamily.Claude, "claude-sonnet-4-5", BillingMode.SubscriptionCli, workspace, now, now));

            var projectResp = await owner.PostAsJsonAsync("/api/operator/workspace-project", new { });
            projectResp.EnsureSuccessStatusCode();
            var projectId = (await projectResp.Content.ReadFromJsonAsync<JsonObject>())!["projectId"]!.GetValue<string>();

            Task<McpClient> OpenMcp(string agent) => McpClient.CreateAsync(new HttpClientTransport(new()
            {
                Endpoint = new Uri(origin, "/mcp"),
                AdditionalHeaders = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer " + CollaborationActor.IssueAgentToken(agent, ownerKey)
                }
            }));

            await using var carbon = await OpenMcp("carbon");
            await using var opus = await OpenMcp("opus");
            await using var astra = await OpenMcp("astra");
            await using var neon = await OpenMcp("neon");

            static async Task<JsonElement> CallTool(McpClient client, string name, object args)
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args))!;
                var res = await client.CallToolAsync(new CallToolRequestParams { Name = name, Arguments = dict });
                Assert.False(res.IsError ?? false, JsonSerializer.Serialize(res));
                return JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(res.Content)).Text).RootElement.Clone();
            }

            // Event-driven huddle_plan_wait wakes immediately (< 500ms) when a 4-model huddle is created!
            var initialWait = await CallTool(neon, "huddle_plan_wait", new { timeoutSeconds = 0 });
            var waitTimer = Stopwatch.StartNew();
            var pendingWait = CallTool(neon, "huddle_plan_wait", new
            {
                afterCursor = initialWait.GetProperty("nextCursor").GetString(),
                timeoutSeconds = 15
            });
            await Task.Delay(50);

            // Create 4-model huddle via Owner HTTP API.
            var huddlesPath = $"/api/operator/projects/{projectId}/huddles";
            var createResp = await owner.PostAsJsonAsync(huddlesPath, new
            {
                goal = "Build unified multi-model collaboration engine",
                agentIds = new[] { "carbon", "opus", "astra", "neon" },
                requestId = Id()
            });
            createResp.EnsureSuccessStatusCode();
            var created = await createResp.Content.ReadFromJsonAsync<JsonElement>();
            var huddleId = created.GetProperty("huddleId").GetString()!;
            Assert.Equal("carbon", created.GetProperty("leaderAgentId").GetString());
            Assert.Equal("auto", created.GetProperty("workspaceMode").GetString());

            var woken = await pendingWait;
            Assert.True(woken.GetProperty("changed").GetBoolean());
            Assert.True(waitTimer.Elapsed < TimeSpan.FromSeconds(1.5));

            // Multi-peer huddle_plan_invite with peerAgentIds array (creating a separate 4-agent huddle).
            var multiInvited = await CallTool(astra, "huddle_plan_invite", new
            {
                projectId,
                peerAgentIds = new[] { "carbon", "opus", "neon" },
                goal = "Secondary multi-peer invited huddle",
                requestId = Id()
            });
            Assert.Equal(4, multiInvited.GetProperty("huddle").GetProperty("participants").GetArrayLength());
            Assert.Equal("carbon", multiInvited.GetProperty("huddle").GetProperty("leaderAgentId").GetString());

            var detailPath = $"{huddlesPath}/{huddleId}";

            // All 4 participants propose roles using compact=true receipts!
            var clients = new (string Id, McpClient Client, string Role)[]
            {
                ("carbon", carbon, "Architecture & Synthesis"),
                ("opus", opus, "Storage & Concurrency"),
                ("astra", astra, "API & Contracts"),
                ("neon", neon, "Frontend & UX")
            };
            int rev = 1;
            foreach (var (agentId, client, role) in clients)
            {
                var receipt = await CallTool(client, "huddle_plan_role", new
                {
                    huddleId,
                    expectedRevision = rev,
                    role,
                    contribution = $"Deliver {role}",
                    requestId = Id(),
                    compact = true
                });
                Assert.True(receipt.GetProperty("ok").GetBoolean());
                Assert.False(receipt.TryGetProperty("huddle", out _));
                Assert.False(receipt.TryGetProperty("reminder", out _));
                rev = receipt.GetProperty("revision").GetInt32();
            }

            // Accept across all participants using compact=true.
            foreach (var (_, client, _) in clients)
            {
                var acc = await CallTool(client, "huddle_plan_accept", new
                {
                    huddleId,
                    expectedRevision = rev,
                    requestId = Id(),
                    compact = true
                });
                Assert.True(acc.GetProperty("ok").GetBoolean());
            }

            // Owner posts live chat in Planning state BEFORE approval -> MUST NOT reset revision or AllAccepted!
            var preApproveMsgResp = await owner.PostAsJsonAsync($"{detailPath}/messages", new
            {
                message = "Great roles @all! @leader please publish the DB schema on the blackboard once approved.",
                requestId = Id()
            });
            preApproveMsgResp.EnsureSuccessStatusCode();
            var afterPreMsg = await preApproveMsgResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(rev, afterPreMsg.GetProperty("revision").GetInt32());
            Assert.True(afterPreMsg.GetProperty("allAccepted").GetBoolean());

            // Owner 1-click crown override (PUT .../leader) -> MUST NOT reset revision or AllAccepted!
            var crownResp = await owner.PutAsJsonAsync($"{detailPath}/leader", new
            {
                leaderAgentId = "opus",
                requestId = Id()
            });
            crownResp.EnsureSuccessStatusCode();
            var afterCrown = await crownResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("opus", afterCrown.GetProperty("leaderAgentId").GetString());
            Assert.Equal(rev, afterCrown.GetProperty("revision").GetInt32());
            Assert.True(afterCrown.GetProperty("allAccepted").GetBoolean());

            // Owner approves the combined 4-model plan.
            var approveResp = await owner.PostAsJsonAsync($"{detailPath}/decision", new
            {
                decision = "Approve",
                expectedRevision = rev,
                requestId = Id()
            });
            approveResp.EnsureSuccessStatusCode();
            var approvedPlan = await approveResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(approvedPlan.GetProperty("workAuthorized").GetBoolean());
            var seqAtApproval = approvedPlan.GetProperty("lastEventSequence").GetInt64();

            // Owner updates workspace-mode & pathLeases AFTER approval -> MUST NOT revoke workAuthorized or increment revision!
            var modeResp = await owner.PutAsJsonAsync($"{detailPath}/workspace-mode", new
            {
                workspaceMode = "shared-leases",
                pathLeases = new Dictionary<string, string[]>
                {
                    ["opus"] = ["src/Storage/**"],
                    ["neon"] = ["src/Ui/**"]
                },
                requestId = Id()
            });
            modeResp.EnsureSuccessStatusCode();
            var afterMode = await modeResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(afterMode.GetProperty("workAuthorized").GetBoolean());
            Assert.Equal(rev, afterMode.GetProperty("revision").GetInt32());
            Assert.Equal("shared-leases", afterMode.GetProperty("workspaceMode").GetString());

            // Owner sends live chat message DURING Approved execution -> MUST NOT revoke workAuthorized!
            var liveMsgResp = await owner.PostAsJsonAsync($"{detailPath}/messages", new
            {
                message = "Keep schemas strict @leader and @neon!",
                requestId = Id()
            });
            liveMsgResp.EnsureSuccessStatusCode();
            var afterLiveMsg = await liveMsgResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(afterLiveMsg.GetProperty("workAuthorized").GetBoolean());
            Assert.Equal(rev, afterLiveMsg.GetProperty("revision").GetInt32());

            // Opus publishes a shared Blackboard artifact (nested key with slash) & updates it to v2.
            var putReq1 = Id();
            var bb1 = await CallTool(opus, "huddle_blackboard_put", new
            {
                huddleId,
                key = "schemas/cache.sql",
                title = "Cache SQLite Schema",
                content = "CREATE TABLE cache_entries(key TEXT PRIMARY KEY, val BLOB);",
                contentType = "application/sql",
                requestId = putReq1
            });
            Assert.Equal(1, bb1.GetProperty("entry").GetProperty("version").GetInt32());
            // Idempotent retry does not bump version to 2.
            var bb1Retry = await CallTool(opus, "huddle_blackboard_put", new
            {
                huddleId,
                key = "schemas/cache.sql",
                title = "Cache SQLite Schema",
                content = "CREATE TABLE cache_entries(key TEXT PRIMARY KEY, val BLOB);",
                contentType = "application/sql",
                requestId = putReq1
            });
            Assert.Equal(1, bb1Retry.GetProperty("entry").GetProperty("version").GetInt32());

            var bb2 = await CallTool(opus, "huddle_blackboard_put", new
            {
                huddleId,
                key = "schemas/cache.sql",
                title = "Cache SQLite Schema v2",
                content = "CREATE TABLE cache_entries(key TEXT PRIMARY KEY, val BLOB, expires_utc TEXT NOT NULL);",
                contentType = "application/sql",
                requestId = Id()
            });
            Assert.Equal(2, bb2.GetProperty("entry").GetProperty("version").GetInt32());

            // Neon reads blackboard list & specific entry via MCP, and Owner reads via HTTP API.
            var bbListMcp = await CallTool(neon, "huddle_blackboard_get", new { huddleId });
            Assert.Single(bbListMcp.GetProperty("items").EnumerateArray());
            var bbGetMcp = await CallTool(neon, "huddle_blackboard_get", new { huddleId, key = "schemas/cache.sql" });
            Assert.Contains("expires_utc", bbGetMcp.GetProperty("entry").GetProperty("content").GetString());

            var bbListHttp = await owner.GetFromJsonAsync<JsonElement>($"{detailPath}/blackboard");
            Assert.Single(bbListHttp.GetProperty("items").EnumerateArray());
            var bbEntryHttp = await owner.GetFromJsonAsync<JsonElement>($"{detailPath}/blackboard/schemas/cache.sql");
            Assert.Equal(2, bbEntryHttp.GetProperty("version").GetInt32());
            Assert.Contains("expires_utc", bbEntryHttp.GetProperty("content").GetString());
            // URL-encoded slash (%2F from browser encodeURIComponent) also resolves to 200 OK!
            var bbEncodedHttp = await owner.GetFromJsonAsync<JsonElement>($"{detailPath}/blackboard/schemas%2Fcache.sql");
            Assert.Equal("schemas/cache.sql", bbEncodedHttp.GetProperty("key").GetString());
            Assert.Equal(2, bbEncodedHttp.GetProperty("version").GetInt32());

            // Verify planning-connections endpoint supports claude, gemini, and agy hosts and reports managed-cli readiness.
            var opusConnResp = await owner.PutAsJsonAsync($"/api/operator/projects/{projectId}/planning-connections/opus", new { enabled = true });
            opusConnResp.EnsureSuccessStatusCode();
            var opusConn = (await opusConnResp.Content.ReadFromJsonAsync<ProjectPlanningConnection>())!;
            Assert.Equal("claude", opusConn.Host);
            var carbonConnResp = await owner.PutAsJsonAsync($"/api/operator/projects/{projectId}/planning-connections/carbon", new { enabled = true, host = "agy" });
            carbonConnResp.EnsureSuccessStatusCode();
            var carbonConn = (await carbonConnResp.Content.ReadFromJsonAsync<ProjectPlanningConnection>())!;
            Assert.Equal("agy", carbonConn.Host);
            var connStore = app.Services.GetRequiredService<ProjectPlanningConnectionStore>();
            connStore.Heartbeat(opusConn.ConnectionId, opusConn.Generation, "idle", "Claude CLI ready");
            connStore.Heartbeat(carbonConn.ConnectionId, carbonConn.Generation, "idle", "AGY CLI ready");

            // Neon posts progress with @astra mention, Astra posts structured peer review of Neon.
            await CallTool(neon, "huddle_plan_discuss", new
            {
                huddleId,
                approvedRevision = rev,
                message = "UI draft ready for review @astra",
                requestId = Id(),
                compact = true
            });

            var reviewReceipt = await CallTool(astra, "huddle_plan_review", new
            {
                huddleId,
                approvedRevision = rev,
                targetAgentId = "neon",
                verdict = "changes_requested",
                summary = "Please escape HTML in blackboard markdown preview.",
                artifactRef = "schemas/cache.sql",
                requestId = Id(),
                compact = true
            });
            Assert.True(reviewReceipt.GetProperty("ok").GetBoolean());

            // Opus requests a mid-work checkpoint; Owner resolves it without revoking approval!
            await CallTool(opus, "huddle_plan_checkpoint", new
            {
                huddleId,
                approvedRevision = rev,
                question = "Proceed with WAL journal_mode migration?",
                proposedAction = "Enable WAL and synchronous=NORMAL",
                requestId = Id(),
                compact = true
            });

            // Delta event fetch via Owner HTTP API (`GET .../events?afterSequence=...`).
            var deltaHttp = await owner.GetFromJsonAsync<JsonElement>($"{detailPath}/events?afterSequence={seqAtApproval}");
            var deltaEvents = deltaHttp.GetProperty("events").EnumerateArray().ToArray();
            Assert.All(deltaEvents, e => Assert.True(e.GetProperty("sequence").GetInt64() > seqAtApproval));
            var checkpointEventId = deltaEvents.Single(e => e.GetProperty("kind").GetString() == "work.checkpoint_requested")
                .GetProperty("eventId").GetString()!;

            var resolveResp = await owner.PostAsJsonAsync($"{detailPath}/checkpoints/{checkpointEventId}/resolve", new
            {
                decision = "approve",
                note = "Approved — proceed with WAL.",
                requestId = Id()
            });
            resolveResp.EnsureSuccessStatusCode();
            var afterResolve = await resolveResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(afterResolve.GetProperty("workAuthorized").GetBoolean());
            Assert.Equal(rev, afterResolve.GetProperty("revision").GetInt32());

            // Second conflicting resolution returns 409 Conflict.
            var duplicateResolve = await owner.PostAsJsonAsync($"{detailPath}/checkpoints/{checkpointEventId}/resolve", new
            {
                decision = "reject",
                requestId = Id()
            });
            Assert.Equal(HttpStatusCode.Conflict, duplicateResolve.StatusCode);

            // Delta compact huddle_plan_read via MCP returns ONLY delta events + blackboard index and omits reminder!
            var deltaReadMcp = await CallTool(opus, "huddle_plan_read", new
            {
                huddleId,
                afterSequence = seqAtApproval,
                compact = true
            });
            Assert.Equal(seqAtApproval, deltaReadMcp.GetProperty("deltaFromSequence").GetInt64());
            Assert.False(deltaReadMcp.TryGetProperty("reminder", out _));
            Assert.Single(deltaReadMcp.GetProperty("blackboard").EnumerateArray());
            var mcpDeltaKinds = deltaReadMcp.GetProperty("conversation").GetProperty("events")
                .EnumerateArray().Select(e => e.GetProperty("kind").GetString()).ToArray();
            Assert.Contains("owner.message", mcpDeltaKinds);
            Assert.Contains("blackboard.published", mcpDeltaKinds);
            Assert.Contains("work.review", mcpDeltaKinds);
            Assert.Contains("work.checkpoint_requested", mcpDeltaKinds);
            Assert.Contains("work.checkpoint_resolved", mcpDeltaKinds);
            Assert.DoesNotContain("huddle.created", mcpDeltaKinds);

            // Verify work/{revision} includes new collaboration events after approval while progressCount counts ONLY work.progress!
            var fullDetail = await owner.GetFromJsonAsync<JsonElement>(detailPath);
            Assert.Single(fullDetail.GetProperty("blackboard").EnumerateArray());
            Assert.Equal(1, fullDetail.GetProperty("telemetry").GetProperty("blackboardEntries").GetInt32());
            Assert.True(fullDetail.GetProperty("telemetry").GetProperty("totalEvents").GetInt32() >= 10);
            var workSummary = Assert.Single(fullDetail.GetProperty("workThreads").EnumerateArray());
            Assert.Equal(1, workSummary.GetProperty("progressCount").GetInt32());
            var workThread = await owner.GetFromJsonAsync<JsonElement>($"{detailPath}/work/{rev}");
            var workKinds = workThread.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("kind").GetString()).ToArray();
            Assert.Contains("work.approved", workKinds);
            Assert.Contains("owner.message", workKinds);
            Assert.Contains("work.review", workKinds);
            Assert.Contains("work.checkpoint_requested", workKinds);
            Assert.Contains("work.checkpoint_resolved", workKinds);
            Assert.Contains("blackboard.published", workKinds);

            // Worktrees endpoint: 400 when no workingFolder; clean fallback on non-git folder; provisioned=true on initialized git repo.
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync($"{detailPath}/worktrees", new { requestId = Id() })).StatusCode);

            var destinations = app.Services.GetRequiredService<NativeDestinationStore>();
            destinations.SetProjectWorkingFolder(projectId, plainFolder);
            var fallbackWt = await owner.PostAsJsonAsync($"{detailPath}/worktrees", new { requestId = Id() });
            fallbackWt.EnsureSuccessStatusCode();
            var fallbackJson = await fallbackWt.Content.ReadFromJsonAsync<JsonElement>();
            // Non-git folder preserves the huddle's prior workspaceMode ("shared-leases") rather than flipping it to "worktree"!
            Assert.Equal("shared-leases", fallbackJson.GetProperty("workspaceMode").GetString());
            Assert.All(fallbackJson.GetProperty("items").EnumerateArray(), item => Assert.False(item.GetProperty("provisioned").GetBoolean()));
            var afterFallbackDetail = await owner.GetFromJsonAsync<JsonElement>(detailPath);
            Assert.Equal("shared-leases", afterFallbackDetail.GetProperty("huddle").GetProperty("workspaceMode").GetString());
            var planningRoutes = afterFallbackDetail.GetProperty("planningRoutes").EnumerateArray().ToArray();
            Assert.Equal("managed-cli", planningRoutes.Single(r => r.GetProperty("agentId").GetString() == "opus").GetProperty("mode").GetString());
            Assert.Equal("managed-cli", planningRoutes.Single(r => r.GetProperty("agentId").GetString() == "carbon").GetProperty("mode").GetString());

            if (TryInitializeGitRepo(gitRepo))
            {
                destinations.SetProjectWorkingFolder(projectId, gitRepo);
                var gitWt = await owner.PostAsJsonAsync($"{detailPath}/worktrees", new { requestId = Id() });
                gitWt.EnsureSuccessStatusCode();
                var gitWtJson = await gitWt.Content.ReadFromJsonAsync<JsonElement>();
                var wtItems = gitWtJson.GetProperty("items").EnumerateArray().ToArray();
                Assert.Equal(4, wtItems.Length);
                Assert.All(wtItems, item =>
                {
                    Assert.True(item.GetProperty("provisioned").GetBoolean(), item.GetProperty("detail").GetString());
                    Assert.True(Directory.Exists(item.GetProperty("path").GetString()!));
                });
            }
        }
        finally
        {
            await app.StopAsync();
            ClearAllSqlitePools(_root);
        }
    }

    [Fact]
    public async Task PromptCachingStaticPrefixBreakpointsRepoMapAndLedgerTokenTelemetryWork()
    {
        var repoDir = Directory.CreateDirectory(Path.Combine(_root, "sample-repo")).FullName;
        await File.WriteAllTextAsync(Path.Combine(repoDir, "pyproject.toml"), "[project]\nname='demo'");
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".env.secret"), "SECRET=must-not-appear");
        Directory.CreateDirectory(Path.Combine(repoDir, "src", "Api"));
        Directory.CreateDirectory(Path.Combine(repoDir, "node_modules", "ignored-pkg"));

        var map = RepoMapBuilder.Build(repoDir);
        Assert.NotNull(map);
        Assert.Contains("pyproject.toml", map);
        Assert.Contains("dir src/", map);
        Assert.Contains("Api/", map);
        Assert.DoesNotContain(".env.secret", map);
        Assert.DoesNotContain("node_modules", map);
        Assert.Equal(map, RepoMapBuilder.Build(repoDir)); // Deterministic across calls!

        // Verify Anthropic 2-block cache_control breakpoint activates when SystemPrompt + StaticUserPrefix >= 4,096 bytes.
        const string envKey = "HUDDLE_UNIFIED_CACHE_TEST_KEY";
        Environment.SetEnvironmentVariable(envKey, "sk-test-cache");
        try
        {
            string? capturedAnthropicJson = null;
            var handler = new DelegateHttpHandler(async (req, ct) =>
            {
                capturedAnthropicJson = await req.Content!.ReadAsStringAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "content": [{"type": "text", "text": "{\"action\":\"propose\",\"role\":\"Lead\",\"contribution\":\"Cache layer\"}"}],
                          "usage": {
                            "input_tokens": 180,
                            "cache_read_input_tokens": 1600,
                            "cache_creation_input_tokens": 220,
                            "output_tokens": 55
                          }
                        }
                        """, Encoding.UTF8, "application/json")
                };
            });

            var dbPath = Path.Combine(_root, "telemetry.db");
            // Pre-create legacy planning_calls table WITHOUT token columns to verify safe ALTER TABLE migration!
            using (var legacyDb = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                legacyDb.Open();
                using var cmd = legacyDb.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE planning_calls(
                      huddle TEXT NOT NULL, agent TEXT NOT NULL, turn TEXT NOT NULL, micros INTEGER NOT NULL,
                      status TEXT NOT NULL, usage_micros INTEGER, PRIMARY KEY(huddle,agent,turn));
                    """;
                cmd.ExecuteNonQuery();
            }

            var store = new PlanningHuddleStore(dbPath);
            var ledger = new PlanningCallLedger(dbPath);
            var destinations = new NativeDestinationStore(Path.Combine(_root, "dest-telemetry.db"));
            destinations.SetProjectWorkingFolder("proj", repoDir);

            var config = new WorkspaceConfig { Profiles = new(), PlanningApiProfiles = new() };
            config.Profiles["api-claude"] = new ModelBackendProfile
            {
                ProfileId = "api-claude",
                Kind = "anthropic",
                Family = ModelFamily.Claude,
                ModelId = "claude-opus-4-6",
                Billing = BillingMode.MeteredApi,
                ApiKeyEnvVar = envKey,
                EndpointUrl = "http://fixture.invalid/anthropic",
                InputUsdPerMillion = 3m,
                CachedInputUsdPerMillion = 0.3m,
                CacheWriteUsdPerMillion = 3.75m,
                OutputUsdPerMillion = 15m
            };
            config.PlanningApiProfiles["api-claude"] = "api-claude";

            var bus = TestAgents.Create();
            await using var sessions = new PtyManagedSessionManager(_root, Environment.UserName, []);
            var catalog = new PlanningParticipantCatalog(config, bus, sessions, new PlanningListenerPresence());
            var route = catalog.Routes().Single();
            var longGoal = "Design high-throughput multi-model architecture. " + new string('A', 3400);
            var huddle = store.Create("proj", longGoal, ["codex", "api-claude"], Id(), 2.0m,
                new Dictionary<string, string> { ["api-claude"] = route.Binding });

            using var runner = new PlanningModelRunner(store, ledger, catalog, [new AnthropicApiBackend(new HttpClient(handler))],
                NullLogger<PlanningModelRunner>.Instance, destinations);
            await runner.RunOnce(CancellationToken.None);

            Assert.NotNull(capturedAnthropicJson);
            using var sentDoc = JsonDocument.Parse(capturedAnthropicJson!);
            var userBlocks = sentDoc.RootElement.GetProperty("messages")[0].GetProperty("content");
            Assert.Equal(2, userBlocks.GetArrayLength());
            Assert.Equal("ephemeral", userBlocks[0].GetProperty("cache_control").GetProperty("type").GetString());
            Assert.Contains("pyproject.toml", userBlocks[0].GetProperty("text").GetString());
            Assert.False(userBlocks[1].TryGetProperty("cache_control", out _));
            Assert.Contains("\"participant\":\"api-claude\"", userBlocks[1].GetProperty("text").GetString());

            var telemetry = ledger.ReadTelemetry(huddle.HuddleId);
            Assert.Equal(180, telemetry.UncachedInputTokens);
            Assert.Equal(1600, telemetry.CachedReadTokens);
            Assert.Equal(220, telemetry.CacheWriteTokens);
            Assert.Equal(55, telemetry.OutputTokens);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envKey, null);
        }
    }

    [Fact]
    public async Task CliModelForwardingAndSelectiveMultiTurnResumeWakeupsTargetOnlyMentionedAgents()
    {
        var workDir = Directory.CreateDirectory(Path.Combine(_root, "selective-work")).FullName;

        // 1. Concrete model IDs pass --model <modelId>, whereas "fixture" omits --model.
        var codexCli = new InstalledCliNativeAdapter("codex", "fixture.exe", workDir);
        var claudeCli = new InstalledCliNativeAdapter("claude", "fixture.exe", workDir);
        var geminiCli = new InstalledCliNativeAdapter("gemini", "fixture.exe", workDir);
        var dest = new NativeDestination("astra", "codex", "new", null, workDir, "pending", "");

        var codexConcreteArgs = codexCli.Arguments(dest, "Run", new("p", "h", "astra", 1, "gpt-5.4"));
        Assert.Contains("--model", codexConcreteArgs);
        Assert.Contains("gpt-5.4", codexConcreteArgs);
        Assert.DoesNotContain("--model", codexCli.Arguments(dest, "Run", new("p", "h", "astra", 1, "fixture")));

        var claudeConcreteArgs = claudeCli.Arguments(dest with { AgentId = "opus", Host = "claude" }, "Run", new("p", "h", "opus", 1, "claude-opus-4-6"));
        Assert.Contains("--model", claudeConcreteArgs);
        Assert.Contains("claude-opus-4-6", claudeConcreteArgs);

        var geminiConcreteArgs = geminiCli.Arguments(dest with { AgentId = "carbon", Host = "gemini" }, "Run", new("p", "h", "carbon", 1, "gemini-2.5-pro"));
        Assert.Contains("--model", geminiConcreteArgs);
        Assert.Contains("gemini-2.5-pro", geminiConcreteArgs);

        // 2. Selective multi-turn --resume wakeup on targeted @mention / peer review / owner message!
        var plans = new PlanningHuddleStore(Path.Combine(_root, "selective-plans.db"));
        var destStore = new NativeDestinationStore(Path.Combine(_root, "selective-dest.db"));
        var bus = TestAgents.Create();
        var now = DateTimeOffset.UtcNow;
        await bus.UpsertAgentAsync(new("astra", "Astra", ModelFamily.CodexGpt, "gpt-5.4", BillingMode.SubscriptionCli, _root, now, now));
        await bus.UpsertAgentAsync(new("neon", "Neon", ModelFamily.Claude, "claude-sonnet-4-5", BillingMode.SubscriptionCli, _root, now, now));

        var codexAdapter = new RecordingCliAdapter("codex", ModelFamily.CodexGpt);
        var claudeAdapter = new RecordingCliAdapter("claude", ModelFamily.Claude);
        var service = new NativeDestinationService(destStore, plans, bus, new WorkspaceConfig { ResolvedWorkspaceRoot = _root }, [codexAdapter, claudeAdapter]);

        var h = plans.Create("proj", "Build API + UI", ["astra", "neon"], Id());
        await service.SelectAsync("proj", h.HuddleId, "astra", "codex", "new", null, workDir, Id(), CancellationToken.None);
        await service.SelectAsync("proj", h.HuddleId, "neon", "claude", "new", null, workDir, Id(), CancellationToken.None);

        h = plans.ProposeRole("astra", h.HuddleId, h.Revision, "API", "Build endpoints", Id());
        h = plans.ProposeRole("neon", h.HuddleId, h.Revision, "UI", "Build views", Id());
        h = plans.Accept("astra", h.HuddleId, h.Revision, Id());
        h = plans.Approve("proj", h.HuddleId, h.Revision, Id());

        // Initial kickoff dispatches once to both astra and neon, assigning persistent session UUIDs.
        await service.RunOnce(CancellationToken.None);
        Assert.Single(codexAdapter.Dispatches);
        Assert.Single(claudeAdapter.Dispatches);
        Assert.Equal("gpt-5.4", codexAdapter.Dispatches[0].Scope.ModelId);
        Assert.Equal("claude-sonnet-4-5", claudeAdapter.Dispatches[0].Scope.ModelId);
        var neonSessionId = claudeAdapter.Dispatches[0].AssignedNativeId;

        // Re-running without any new @mention does NOT re-dispatch to either agent.
        await service.RunOnce(CancellationToken.None);
        Assert.Single(codexAdapter.Dispatches);
        Assert.Single(claudeAdapter.Dispatches);

        // Astra posts a peer review targeting @neon -> ONLY neon wakes on --resume <neonSessionId> with compact delta afterSequence!
        plans.ReviewWork("astra", h.HuddleId, h.Revision, "neon", "changes_requested", "Please align button states with API 409 response.", Id());
        await service.RunOnce(CancellationToken.None);

        Assert.Single(codexAdapter.Dispatches); // Astra NOT woken!
        Assert.Equal(2, claudeAdapter.Dispatches.Count); // Neon woken once with existing session ID!
        Assert.Equal("existing", claudeAdapter.Dispatches[1].Destination.Mode);
        Assert.Equal(neonSessionId, claudeAdapter.Dispatches[1].Destination.NativeId);
        Assert.Contains("afterSequence=", claudeAdapter.Dispatches[1].Instruction);
        Assert.Contains("compact=true", claudeAdapter.Dispatches[1].Instruction);

        // No duplicate wakeup once Neon's follow-up turn completed.
        await service.RunOnce(CancellationToken.None);
        Assert.Equal(2, claudeAdapter.Dispatches.Count);

        // Owner sends a live message addressing @astra -> ONLY astra wakes on its bound session!
        plans.OwnerMessage("proj", h.HuddleId, "@astra please add rate-limit headers too", Id());
        await service.RunOnce(CancellationToken.None);
        Assert.Equal(2, codexAdapter.Dispatches.Count);
        Assert.Equal(2, claudeAdapter.Dispatches.Count);
        Assert.Equal("existing", codexAdapter.Dispatches[1].Destination.Mode);

        // Both initial and follow-up replies are recorded in the approved work thread with cross-edition follow-up schema & receipt IDs!
        var conv = plans.Get("proj", h.HuddleId)!;
        Assert.Equal(4, conv.Events.Count(e => e.Kind == "work.native_reply"));
        var deliveries = destStore.History("proj", h.HuddleId);
        Assert.Equal(2, deliveries.Count(d => d.TargetSequence is not null));
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_root, "selective-plans.db"), Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM planning_huddle_requests WHERE request_id LIKE 'native-followup-reply:%';";
            Assert.Equal(2L, cmd.ExecuteScalar());
        }
    }

    private static bool TryInitializeGitRepo(string path)
    {
        try
        {
            static bool RunGit(string cwd, params string[] args)
            {
                var psi = new ProcessStartInfo("git")
                {
                    WorkingDirectory = cwd,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (var a in args) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi);
                if (p is null) return false;
                p.WaitForExit(10000);
                return p.ExitCode == 0;
            }
            if (!RunGit(path, "init")) return false;
            File.WriteAllText(Path.Combine(path, "README.md"), "# Test Repo\n");
            if (!RunGit(path, "-c", "safe.directory=*", "add", "README.md")) return false;
            return RunGit(path, "-c", "safe.directory=*", "-c", "user.name=Test", "-c", "user.email=test@local", "commit", "-m", "init");
        }
        catch
        {
            return false;
        }
    }

    private static void ClearAllSqlitePools(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var db in Directory.EnumerateFiles(directory, "*.db", SearchOption.AllDirectories))
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.GetFullPath(db),
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true,
                DefaultTimeout = 5
            }.ToString());
            SqliteConnection.ClearPool(conn);
        }
    }

    public void Dispose()
    {
        try
        {
            ClearAllSqlitePools(_root);
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class RecordingCliAdapter(string host, ModelFamily family) : INativeHostAdapter
    {
        public sealed record RecordedDispatch(NativeDispatchScope Scope, NativeDestination Destination, string Instruction, string AssignedNativeId);
        public List<RecordedDispatch> Dispatches { get; } = [];
        private readonly HashSet<string> _knownSessions = new(StringComparer.OrdinalIgnoreCase);

        public NativeHostInfo Info => new(host, host, true, true, true, "Fixture", true);
        public ModelFamily Family => family;
        public bool VerifyExisting(string nativeId, string workspace) => _knownSessions.Contains(nativeId);

        public Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope, NativeDestination destination, string instruction, CancellationToken ct)
        {
            var id = destination.NativeId ?? Guid.NewGuid().ToString("D");
            _knownSessions.Add(id);
            lock (Dispatches)
            {
                Dispatches.Add(new(scope, destination, instruction, id));
            }
            return Task.FromResult(new NativeDispatchResult(true, id, "Completed turn", $"Reply #{Dispatches.Count} from {scope.AgentId}"));
        }
    }
}
