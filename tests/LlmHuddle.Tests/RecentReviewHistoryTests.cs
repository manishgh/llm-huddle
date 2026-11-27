using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Execution;
using LlmHuddle.Infrastructure.Persistence;

namespace LlmHuddle.Tests;

public sealed class RecentReviewHistoryTests
{
    [Fact]
    public async Task MissingPinnedReferenceBlocksReviewWithoutChangingUnrelatedOperations()
    {
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse($"memory://pinned-{Guid.NewGuid():N}"));
        await using var s = store; await using var n = notifier;
        var backend = new CaptureBackend();
        var coordinator = new RelayCoordinatorService(s, n, [backend], new ProcessPreflightRunner(), new GitWorktreeManager(), new());
        var thread = await coordinator.EnsureThreadAsync("target");
        await s.CreateOrUpdateThreadAsync(thread with { PinnedContextArtifactIds = ["missing-reference"] });
        var review = await coordinator.RequestCrossModelReviewAsync("target", null, "author", ModelFamily.Claude,
            "constraints", "+change", [], autoInvokeBackendIfAvailable: true, preferredBackendProfile: "gemini-cli");
        Assert.Equal(ReviewState.EscalatedToHuman, review.State);
        Assert.Null(backend.Prompt);
        Assert.Contains("missing-reference", Assert.Single(review.Rounds).Summary);
        await coordinator.AskModelWithCachingAsync("target", "analysis", "Analyze", explicitProfileId: "gemini-cli");
        Assert.NotNull(backend.Prompt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrEmptyPatchEscalatesWithoutModelCall(bool missing)
    {
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse($"memory://missing-{Guid.NewGuid():N}"));
        await using var s = store; await using var n = notifier;
        var backend = new CaptureBackend();
        var coordinator = new RelayCoordinatorService(s, n, [backend], new ProcessPreflightRunner(), new GitWorktreeManager(), new());
        var review = await coordinator.RequestCrossModelReviewAsync("target", null, "author", ModelFamily.Claude,
            "constraints", missing ? "+change" : "", [], autoInvokeBackendIfAvailable: !missing, preferredBackendProfile: "gemini-cli");
        if (missing)
        {
            review = await s.SaveReviewSessionAsync(review with { DiffArtifactId = "unavailable-artifact" });
            review = await coordinator.ExecuteAutomatedBackendReviewAsync(review, "", "gemini-cli", null, CancellationToken.None);
        }
        Assert.Null(backend.Prompt);
        Assert.Equal(ReviewState.EscalatedToHuman, review.State);
        Assert.Contains("evidence", Assert.Single(review.Rounds).Summary);
    }

    [Fact]
    public async Task LegacyHttpTailFallbackPagesBoundedlyAndKeepsNewestThreadMessages()
    {
        var handler = new LegacyHistoryHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://relay.invalid") };
        await using var store = new LlmHuddle.Infrastructure.Persistence.Http.HttpRelayStore("http://relay.invalid", customClient: http);
        var tail = await store.QueryRecentMessagesAsync("target", afterSeqId: 10, limit: 30);
        Assert.Equal(30, tail.Count);
        Assert.Equal(571, tail[0].SeqId);
        Assert.Equal(600, tail[^1].SeqId);
        Assert.Equal(4, handler.Pages); // final empty page: unrelated threads advanced the global snapshot
        Assert.All(tail, m => Assert.Equal("target", m.ThreadId));
    }

    private sealed class LegacyHistoryHandler : HttpMessageHandler
    {
        public int Pages;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            object payload;
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/recent", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
            if (path.EndsWith("/sequence", StringComparison.Ordinal)) payload = new { Sequence = 1000 };
            else
            {
                Pages++;
                var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query);
                Assert.Equal("target", query["threadId"]);
                Assert.Equal("256", query["limit"]);
                var after = long.Parse(query["afterSeqId"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
                payload = Enumerable.Range(1, 600).Where(i => i > after).Take(256)
                    .Select(i => Message("target", $"target-{i}") with { SeqId = i }).ToArray();
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) {
                Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload, RelayJson.Options), System.Text.Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task ThreadTailExcludesOtherThreadsAndHonorsWaterline(string provider)
    {
        var uri = provider == "memory" ? $"memory://tail-{Guid.NewGuid():N}" :
            $"sqlite://{Path.Combine(Path.GetTempPath(), $"tail-{Guid.NewGuid():N}.db")}";
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse(uri));
        await using var s = store; await using var n = notifier;
        await s.InitializeAsync();
        var backend = new CaptureBackend();
        var coordinator = new RelayCoordinatorService(s, n, [backend], new ProcessPreflightRunner(), new GitWorktreeManager(), new());
        await coordinator.EnsureThreadAsync("target");
        await coordinator.EnsureThreadAsync("other");
        long waterline = 0;
        for (var i = 0; i < 65; i++)
        {
            var target = await s.AppendMessageAsync(Message("target", $"target-{i:D2}"));
            if (i == 60) waterline = target.SeqId;
            await s.AppendMessageAsync(Message("other", $"other-{i:D2}"));
        }
        var tail = await s.QueryRecentMessagesAsync("target", limit: 30);
        Assert.Equal(30, tail.Count);
        Assert.Equal("target-35", tail[0].Summary);
        Assert.Equal("target-64", tail[^1].Summary);
        Assert.True(tail.Zip(tail.Skip(1)).All(pair => pair.First.SeqId < pair.Second.SeqId));
        Assert.All(tail, m => Assert.Equal("target", m.ThreadId));
        var recent = await s.QueryRecentMessagesAsync("target", waterline, 30);
        Assert.Equal(4, recent.Count);
        await coordinator.AskModelWithCachingAsync("target", "code-review", "review", "+code", explicitProfileId: "gemini-cli", requireStructuredReview: true);
        Assert.Contains("target-64", backend.Prompt!.RenderUserPrompt());
        Assert.DoesNotContain("target-00", backend.Prompt.RenderUserPrompt());
        Assert.DoesNotContain("other-", backend.Prompt.RenderUserPrompt());
    }

    [Fact]
    public async Task NormalReviewCarriesRevisionsAndPersistsTruncationEscalation()
    {
        var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse($"memory://output-{Guid.NewGuid():N}"));
        await using var s = store; await using var n = notifier;
        var backend = new CaptureBackend { Truncated = true };
        var coordinator = new RelayCoordinatorService(s, n, [backend], new ProcessPreflightRunner(), new GitWorktreeManager(), new());
        var review = await coordinator.RequestCrossModelReviewAsync("target", null, "author", ModelFamily.Claude,
            "constraints", "@@ -1 +1 @@\n+code  ", ["code"], autoInvokeBackendIfAvailable: true,
            preferredBackendProfile: "gemini-cli", evidenceBaseRevision: "base-sha", evidenceHeadRevision: "head-sha");
        Assert.Equal("base-sha", backend.Prompt!.EvidenceManifest!.BaseRevision);
        Assert.Equal("head-sha", backend.Prompt.EvidenceManifest.HeadRevision);
        Assert.Contains("+code  \n</delta_payload>", backend.Prompt.RenderUserPrompt());
        var saved = await s.GetReviewSessionAsync(review.ReviewId);
        Assert.Equal(ReviewState.EscalatedToHuman, saved!.State);
        Assert.Contains("human", Assert.Single(saved.Rounds).Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("head-sha", saved.EvidenceHeadRevision);
    }

    private static RelayMessage Message(string thread, string summary) => new(Guid.NewGuid().ToString("N"), 0, thread,
        null, null, "author", ModelFamily.Claude, "@all", MessageIntent.Chat, DebateMove.None,
        summary, summary, [], DateTimeOffset.UtcNow);

    private sealed class CaptureBackend : IModelBackend
    {
        public string Kind => "cli";
        public CompiledPrompt? Prompt;
        public bool Truncated;
        public Task<ModelExecutionResult> ExecuteAsync(ModelBackendProfile profile, CompiledPrompt prompt, string? workingDirectory, CancellationToken ct)
        {
            Prompt = prompt;
            return Task.FromResult(new ModelExecutionResult(true, false, "{\"findings\":[]}", 10, 0, 0, 3)
            { OutputTruncated = Truncated, ErrorMessage = Truncated ? "Output truncated; human review is required." : null });
        }
    }
}
