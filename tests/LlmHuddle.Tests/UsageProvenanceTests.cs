using System.Net;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Infrastructure.Connectors;

namespace LlmHuddle.Tests;

public class UsageProvenanceTests
{
    [Fact]
    public void CodexJson_AggregatesCompletedTurnsAndExtractsFinalMessage()
    {
        const string json = """
        {"type":"item.completed","item":{"type":"agent_message","text":"working"}}
        {"type":"turn.completed","usage":{"input_tokens":100,"cached_input_tokens":60,"output_tokens":5}}
        {"type":"item.completed","item":{"type":"agent_message","text":"final verdict"}}
        {"type":"turn.completed","usage":{"input_tokens":200,"cached_input_tokens":100,"output_tokens":10}}
        """;
        Assert.True(CliSubprocessBackend.TryParseCodexJson(json, out var result));
        Assert.Equal("final verdict", result.OutputText);
        Assert.Equal(140, result.UncachedInputTokens);
        Assert.Equal(160, result.CachedReadTokens);
        Assert.Equal(15, result.OutputTokens);
        Assert.Equal("provider_reported", result.UsageSource);
        Assert.Contains("input_tokens", result.RawProviderUsage);
    }

    [Theory]
    [InlineData("plain output")]
    [InlineData("{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":10}}")]
    [InlineData("{\"type\":\"turn.failed\"}")]
    public void CodexJson_DoesNotInventReportedUsage(string json)
        => Assert.False(CliSubprocessBackend.TryParseCodexJson(json, out _));

    [Fact]
    public void CodexJson_PreservesCompletedUsageBeforeFailure()
    {
        const string json = """
        {"type":"turn.completed","usage":{"input_tokens":100,"cached_input_tokens":60,"output_tokens":5}}
        {"type":"turn.failed","error":{"message":"quota reached"}}
        """;
        Assert.True(CliSubprocessBackend.TryParseCodexJson(json, out var result));
        Assert.False(result.Success);
        Assert.Equal("provider_partial", result.UsageSource);
        Assert.Equal(40, result.UncachedInputTokens);
        Assert.Equal(60, result.CachedReadTokens);
        Assert.Equal(5, result.OutputTokens);
    }

    [Theory]
    [InlineData("{}", "unknown")]
    [InlineData("{\"usage\":{\"prompt_tokens\":0,\"completion_tokens\":0}}", "provider_reported")]
    [InlineData("{\"usage\":{\"prompt_tokens\":20}}", "provider_partial")]
    public void MissingPartialAndZeroUsageAreDistinct(string json, string expected)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.Add("x-request-id", "fixture-request");
        var result = AnthropicApiBackend.WithProviderUsage(new ModelExecutionResult(true, false, "ok", 0, 0, 0, 0), json, response);
        Assert.Equal(expected, result.UsageSource);
        Assert.Equal("fixture-request", result.ProviderRequestId);
        if (expected == "provider_partial") Assert.Equal(20, result.UncachedInputTokens);
    }

    [Fact]
    public void GeminiUsageCountsReasoningAndSubtractsInclusiveCache()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        var result = AnthropicApiBackend.WithProviderUsage(new ModelExecutionResult(true, false, "ok", 0, 0, 0, 0),
            """{"usageMetadata":{"promptTokenCount":100,"cachedContentTokenCount":80,"candidatesTokenCount":5,"thoughtsTokenCount":25}}""", response);
        Assert.Equal(20, result.UncachedInputTokens);
        Assert.Equal(80, result.CachedReadTokens);
        Assert.Equal(30, result.OutputTokens);
    }
}
