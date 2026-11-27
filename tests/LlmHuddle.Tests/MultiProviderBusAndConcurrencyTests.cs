using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Execution;
using LlmHuddle.Infrastructure.Persistence;

namespace LlmHuddle.Tests;

public sealed class MultiProviderBusAndConcurrencyTests
{
    [Fact]
    public async Task InMemoryBus_FullSwarmDagAndCrossModelConversation_Succeeds()
    {
        var opts = BusConnectionOptions.Parse($"memory://contract-{Guid.NewGuid():N}");
        await VerifyStoreAndCoordinatorContractAsync(opts);
    }

    [Fact]
    public async Task SqliteWalBus_HighConcurrencySwarmClaimingAndFileLeases_ZeroConflictsOrBusyFailures()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"mr-sqlite-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "huddle.db");

        try
        {
            var opts = BusConnectionOptions.Parse($"sqlite://{dbPath}");
            await VerifyStoreAndCoordinatorContractAsync(opts);

            // Stress test: 8 concurrent workers racing to claim 4 tasks (where 2 tasks share overlapping file globs!)
            var (store, notifier) = RelayBusFactory.Create(opts);
            await using (store)
            await using (notifier)
            {
                await store.InitializeAsync();
                var now = DateTimeOffset.UtcNow;
                await store.CreateSwarmTasksAsync(
                [
                    new SwarmTask("race-1", "stress", "Edit Auth 1", "Desc", AgentRole.Coder, null, [], ["src/Auth/**"], SwarmTaskState.Ready, null, null, null, [], null, now, now),
                    new SwarmTask("race-2", "stress", "Edit Auth 2 (Overlaps!)", "Desc", AgentRole.Coder, null, [], ["src/Auth/Login.cs"], SwarmTaskState.Ready, null, null, null, [], null, now, now),
                    new SwarmTask("race-3", "stress", "Edit Billing", "Desc", AgentRole.Coder, null, [], ["src/Billing/**"], SwarmTaskState.Ready, null, null, null, [], null, now, now),
                    new SwarmTask("race-4", "stress", "Depends on Billing", "Desc", AgentRole.Tester, null, ["race-3"], ["tests/Billing/**"], SwarmTaskState.Pending, null, null, null, [], null, now, now)
                ]);

                var workers = Enumerable.Range(1, 8).Select(async i =>
                {
                    var (wStore, wNotifier) = RelayBusFactory.Create(opts);
                    await using (wStore)
                    await using (wNotifier)
                    {
                        var agent = await wStore.UpsertAgentAsync(new AgentRegistration(
                            $"worker-{i}", $"Worker {i}", i % 2 == 0 ? ModelFamily.Claude : ModelFamily.CodexGpt,
                            "model", AgentRole.All, BillingMode.SubscriptionCli, [], tempDir, now, now));
                        return await wStore.ClaimNextReadySwarmTaskAsync(agent, TimeSpan.FromMinutes(10));
                    }
                });

                var claimedResults = (await Task.WhenAll(workers)).Where(t => t is not null).ToList();

                // Exactly 2 tasks can be claimed initially: ONE of (race-1, race-2) due to overlapping src/Auth/** lease, PLUS race-3!
                // race-4 is still Pending because race-3 hasn't completed yet!
                Assert.Equal(2, claimedResults.Count);
                Assert.Equal(2, claimedResults.Select(c => c!.TaskId).Distinct().Count());
                Assert.Equal(2, claimedResults.Select(c => c!.AssignedAgentId).Distinct().Count());
                Assert.Contains(claimedResults, c => c!.TaskId == "race-3");
                Assert.DoesNotContain(claimedResults, c => c!.TaskId == "race-4");

                // Complete race-3 -> unlocks race-4 automatically!
                var race3Winner = claimedResults.Single(c => c!.TaskId == "race-3")!;
                await store.CompleteSwarmTaskAsync("race-3", race3Winner.AssignedAgentId!, SwarmTaskState.Completed, "Billing implemented", []);

                var tester = new AgentRegistration("gemini-tester", "Tester", ModelFamily.Gemini, "pro", AgentRole.Tester, BillingMode.SubscriptionInteractive, [], tempDir, now, now);
                var unlockedClaim = await store.ClaimNextReadySwarmTaskAsync(tester, TimeSpan.FromMinutes(10));
                Assert.NotNull(unlockedClaim);
                Assert.Equal("race-4", unlockedClaim!.TaskId);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* SQLite pool cleanup */ }
        }
    }

    [Fact]
    public async Task HttpSseHubAndA2aServer_EndToEndRemoteBusAndA2aInterop_Succeeds()
    {
        var backingOpts = BusConnectionOptions.Parse($"memory://hub-{Guid.NewGuid():N}");
        var config = new RelayWorkspaceConfig();
        const string apiKey = "test-relay-secret-token";

        await using var app = RelayHttpHub.BuildWebApplication(
            backingOpts,
            config,
            "http://127.0.0.1:0",
            requiredApiKey: apiKey);

        await app.StartAsync();
        try
        {
            var server = app.Services.GetRequiredService<IServer>();
            var address = server.Features.Get<IServerAddressesFeature>()!.Addresses.Single();

            // 1. Verify /.well-known/agent.json is publicly discoverable without auth per A2A spec
            using var anonHttp = new HttpClient { BaseAddress = new Uri(address) };
            var cardResp = await anonHttp.GetAsync("/.well-known/agent.json");
            Assert.Equal(HttpStatusCode.OK, cardResp.StatusCode);
            var card = await cardResp.Content.ReadFromJsonAsync<A2aAgentCardDocument>(RelayJson.Options);
            Assert.NotNull(card);
            Assert.Contains(card!.Skills, s => s.Id == "cross-model-review");

            // 2. Verify /api/v1 rejects unauthenticated requests with 401
            var unauthResp = await anonHttp.GetAsync("/api/v1/agents");
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

            // 3. Run full Store + SSE real-time wakeup contract over http:// client bus!
            var clientBusOpts = BusConnectionOptions.Parse($"{address}/?token={apiKey}");
            await VerifyStoreAndCoordinatorContractAsync(clientBusOpts);

            // 4. Verify Google/LF A2A JSON-RPC tasks/send -> tasks/get -> tasks/cancel lifecycle
            using var authedHttp = new HttpClient { BaseAddress = new Uri(address) };
            authedHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            var sendPayload = new
            {
                jsonrpc = "2.0",
                id = "rpc-1",
                method = "tasks/send",
                @params = new
                {
                    id = "a2a-task-99",
                    sessionId = "a2a-epic",
                    message = new
                    {
                        role = "user",
                        parts = new[] { new { type = "text", text = "Implement rate-limit retry middleware" } }
                    }
                }
            };

            var sendHttpResp = await authedHttp.PostAsJsonAsync("/a2a", sendPayload);
            sendHttpResp.EnsureSuccessStatusCode();
            using var sendDoc = JsonDocument.Parse(await sendHttpResp.Content.ReadAsStringAsync());
            Assert.Equal("submitted", sendDoc.RootElement.GetProperty("result").GetProperty("status").GetProperty("state").GetString());

            var getPayload = new { jsonrpc = "2.0", id = "rpc-2", method = "tasks/get", @params = new { id = "a2a-task-99" } };
            var getHttpResp = await authedHttp.PostAsJsonAsync("/a2a", getPayload);
            using var getDoc = JsonDocument.Parse(await getHttpResp.Content.ReadAsStringAsync());
            Assert.Equal("a2a-task-99", getDoc.RootElement.GetProperty("result").GetProperty("id").GetString());

            var cancelPayload = new { jsonrpc = "2.0", id = "rpc-3", method = "tasks/cancel", @params = new { id = "a2a-task-99" } };
            var cancelHttpResp = await authedHttp.PostAsJsonAsync("/a2a", cancelPayload);
            using var cancelDoc = JsonDocument.Parse(await cancelHttpResp.Content.ReadAsStringAsync());
            Assert.Equal("canceled", cancelDoc.RootElement.GetProperty("result").GetProperty("status").GetProperty("state").GetString());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static async Task VerifyStoreAndCoordinatorContractAsync(BusConnectionOptions busOptions)
    {
        var config = new RelayWorkspaceConfig();
        var (storeA, notifierA) = RelayBusFactory.Create(busOptions);
        var (storeB, notifierB) = RelayBusFactory.Create(busOptions);

        await using (storeA)
        await using (notifierA)
        await using (storeB)
        await using (notifierB)
        {
            await storeA.InitializeAsync();
            await ReviewCostReportTests.VerifyRoundTripAsync(storeA, storeB);

            var coordClaude = new RelayCoordinatorService(storeA, notifierA, [], new ProcessPreflightRunner(), new GitWorktreeManager(), config);
            var coordGemini = new RelayCoordinatorService(storeB, notifierB, [], new ProcessPreflightRunner(), new GitWorktreeManager(), config);

            await coordClaude.RegisterAgentAsync("claude-coder", "Claude Coder", ModelFamily.Claude, "claude-sonnet", AgentRole.Coder, BillingMode.SubscriptionInteractive);
            await coordGemini.RegisterAgentAsync("gemini-reviewer", "Gemini Reviewer", ModelFamily.Gemini, "gemini-pro", AgentRole.Reviewer, BillingMode.SubscriptionInteractive);

            // Real-time async conversational ping-pong: Claude sends with waitForReply=true while Gemini replies!
            var replyTask = Task.Run(async () =>
            {
                var incoming = await coordGemini.WaitForMessagesAsync("gemini-reviewer", "conv-1", 0, TimeSpan.FromSeconds(10), excludeSenderId: "gemini-reviewer");
                Assert.Single(incoming);
                await coordGemini.SendMessageAsync(
                    threadId: "conv-1",
                    senderId: "gemini-reviewer",
                    senderFamily: ModelFamily.Gemini,
                    recipientSelector: "claude-coder",
                    intent: MessageIntent.DebateTurn,
                    summary: "Synthesized consensus",
                    body: "Agreed: use Channels for SSE fanout.",
                    debateMove: DebateMove.Synthesize);
            });

            var (sent, replies) = await coordClaude.SendMessageAsync(
                threadId: "conv-1",
                senderId: "claude-coder",
                senderFamily: ModelFamily.Claude,
                recipientSelector: "@role:Reviewer&!Claude",
                intent: MessageIntent.DebateTurn,
                summary: "Propose SSE fanout",
                body: "Should we use System.Threading.Channels for SSE?",
                debateMove: DebateMove.Propose,
                waitForReply: true,
                waitTimeout: TimeSpan.FromSeconds(10));

            await replyTask;
            Assert.True(sent.SeqId > 0);
            Assert.Single(replies);
            Assert.Equal("gemini-reviewer", replies[0].SenderId);
            Assert.Equal(DebateMove.Synthesize, replies[0].DebateMove);

            // Checkpoint handover capsule verification
            var (capsule, artifact, _) = await coordClaude.CreateHandoverAsync(
                threadId: "conv-1",
                taskId: null,
                fromAgentId: "claude-coder",
                fromFamily: ModelFamily.Claude,
                toRecipientSelector: "gemini-reviewer",
                goal: "Finish SSE reconnect logic",
                completedSteps: ["Built SseClientBroadcaster"],
                pendingSteps: ["Add integration test"],
                touchedFiles: ["RelayHttpHub.cs"],
                diffContent: "+ broadcaster.Broadcast(evt);");

            Assert.StartsWith("chk-", capsule.CheckpointId);
            var loadedArtifact = await storeB.GetArtifactAsync(artifact.ArtifactId);
            Assert.NotNull(loadedArtifact);
            Assert.Contains("Finish SSE reconnect logic", loadedArtifact!.Content);
        }
    }
}
