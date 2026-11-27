using System.Net;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Infrastructure.Connectors;

namespace LlmHuddle.Tests;

public sealed class ReviewContextPolicyTests
{
    [Fact]
    public void ManifestNamesAdditionsDeletionsAndBothRenameSides()
    {
        var prompt = PromptCacheCompiler.Compile(new PromptCompilationRequest {
            CurrentInstruction = "review", ContextPolicy = new(), DiffOrArtifactDelta =
                "--- /dev/null\n+++ b/new\n--- a/deleted\n+++ /dev/null\n--- a/old-name\n+++ b/new-name\n--- a/same\n+++ b/same" });
        Assert.Equal(new[] { "a/deleted", "a/old-name", "b/new", "b/new-name", "b/same" }, prompt.EvidenceManifest!.ChangedPaths);
    }

    [Theory]
    [InlineData("{\"stop_reason\":\"max_tokens\"}")]
    [InlineData("{\"candidates\":[{\"finishReason\":\"MAX_TOKENS\"}]}")]
    public void NativeTruncationWithoutUsageStillFailsClosed(string body)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        var result = AnthropicApiBackend.WithProviderUsage(
            new(true, false, "{\"findings\":[]}", 0, 0, 0, 0), body, response);
        Assert.False(result.Success);
        Assert.True(result.OutputTruncated);
    }

    [Fact]
    public void CliPostflightBudgetIsHonestAndCannotApproveOversizeJson()
    {
        var raw = new LlmHuddle.Core.Interfaces.ModelExecutionResult(true, false,
            "{\"findings\":[]}", 0, 0, 0, 100);
        var rejected = CliSubprocessBackend.EnforceOutputLimit(raw, 100, false);
        Assert.False(rejected.Success);
        Assert.True(rejected.OutputTruncated);
        Assert.Equal("postflight-only", rejected.OutputLimitSupport);
        var configured = CliSubprocessBackend.EnforceOutputLimit(raw, 200, true);
        Assert.True(configured.Success);
        Assert.Equal("configured-cli-argument", configured.OutputLimitSupport);
    }

    [Fact]
    public void OptionalHistoryIsReducedBelowCapacityAndSelectorIsReplaceable()
    {
        var request = new PromptCompilationRequest { CurrentInstruction = "review", DiffOrArtifactDelta = "@@ -1 +1 @@\n+a",
            AppendOnlyTurnSummaries = ["old", "[ReviewRequest] duplicate", "recent", "[ReviewVerdict] duplicate"],
            ContextPolicy = new() { MaxHistoryTurns = 1 } };
        var prompt = PromptCacheCompiler.Compile(request);
        Assert.Equal(3, prompt.EvidenceManifest!.OmittedHistoryTurns);
        Assert.Contains("recent", prompt.RenderUserPrompt());
        Assert.DoesNotContain("duplicate", prompt.RenderUserPrompt());
        Assert.Equal(1, prompt.EvidenceManifest.IncludedHunks);
        var custom = PromptCacheCompiler.Compile(request with { ContextPolicy = new() { HistorySelector = new NoHistory() } });
        Assert.Equal(4, custom.EvidenceManifest!.OmittedHistoryTurns);
        Assert.Equal(prompt.EvidenceManifest.MandatoryContextHash, custom.EvidenceManifest.MandatoryContextHash);
    }

    private sealed class NoHistory : IReviewHistorySelector
    {
        public IReadOnlyList<string> Select(IReadOnlyList<string> history, ReviewContextPolicy policy) => [];
    }

    [Fact]
    public void TrimmingIsDeterministicAndRetainsAtomicEvidence()
    {
        var request = new PromptCompilationRequest { CurrentInstruction = "Revalidate prior unresolved security finding",
            PinnedAdrText = "Never drop constraints", DiffOrArtifactDelta = "@@ -1 +1 @@\n-old\n+new",
            AppendOnlyTurnSummaries = [new string('x', 6000), "recent"],
            ContextPolicy = new() { MaxInputTokens = 900 } };
        var first = PromptCacheCompiler.Compile(request);
        var second = PromptCacheCompiler.Compile(request);
        Assert.Equal(first.RenderUserPrompt(), second.RenderUserPrompt());
        Assert.Contains(request.DiffOrArtifactDelta, first.RenderUserPrompt());
        Assert.Contains(request.CurrentInstruction, first.RenderUserPrompt());
        Assert.Contains(request.PinnedAdrText, first.RenderSystemPrompt());
        Assert.True(first.EvidenceManifest!.FullEvidenceCoverage);
        Assert.Equal(1, first.EvidenceManifest.OmittedHistoryTurns);
        Assert.Equal(2048, first.OutputTokenLimit);
    }

    [Fact]
    public void OversizeEvidenceFailsClosedAndNewlinesAreCanonical()
    {
        var request = new PromptCompilationRequest { CurrentInstruction = "review", DiffOrArtifactDelta = new string('+', 9000),
            ContextPolicy = new() { MaxInputTokens = 500 } };
        Assert.Throws<ReviewContextCapacityException>(() => PromptCacheCompiler.Compile(request));
        var a = PromptCacheCompiler.Compile(request with { DiffOrArtifactDelta = "+a\r\n+b", ContextPolicy = new() });
        var b = PromptCacheCompiler.Compile(request with { DiffOrArtifactDelta = "+a\n+b", ContextPolicy = new() });
        Assert.Equal(a.EvidenceManifest!.EvidenceHash, b.EvidenceManifest!.EvidenceHash);
        Assert.Equal(a.RenderUserPrompt(), b.RenderUserPrompt());
    }

    [Fact]
    public void MandatoryEvidenceRetainsMeaningfulWhitespace()
    {
        var patch = "@@ -1 +1 @@\r\n-old\r\n+new  ";
        var reference = "constraint  \r\nlast  ";
        var prompt = PromptCacheCompiler.Compile(new PromptCompilationRequest {
            CurrentInstruction = "review", DiffOrArtifactDelta = patch,
            PinnedReferenceFiles = new Dictionary<string, string> { ["file"] = reference }, ContextPolicy = new() });
        Assert.Contains(patch.Replace("\r\n", "\n"), prompt.RenderUserPrompt());
        Assert.Contains(reference.Replace("\r\n", "\n"), prompt.RenderSystemPrompt());
    }

    [Fact]
    public async Task NativeOutputCapAndTruncationRejectEvenValidApprovalJson()
    {
        var handler = new Handler();
        var backend = new OpenAiCompatibleBackend(new HttpClient(handler));
        var prompt = PromptCacheCompiler.Compile(new PromptCompilationRequest { CurrentInstruction = "review", ContextPolicy = new() { MaxOutputTokens = 123 } });
        var result = await backend.ExecuteAsync(new ModelBackendProfile { Billing = LlmHuddle.Core.Protocol.BillingMode.SubscriptionCli }, prompt);
        Assert.Contains("\"max_completion_tokens\":123", handler.Body);
        Assert.False(result.Success);
        Assert.True(result.OutputTruncated);
        Assert.Equal("native", result.OutputLimitSupport);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public string Body = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"choices":[{"message":{"content":"{\"summary\":\"ok\",\"findings\":[]}"},"finish_reason":"length"}],"usage":{"prompt_tokens":2,"completion_tokens":123}}""") };
        }
    }
}
