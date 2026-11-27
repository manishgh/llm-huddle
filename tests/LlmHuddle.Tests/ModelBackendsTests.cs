using System.Net;
using System.Text;
using System.Text.Json;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Connectors;

namespace LlmHuddle.Tests;

public sealed class ModelBackendsTests
{
    private sealed class CapturingHttpMessageHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public string? LastRequestBody { get; private set; }
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastRequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request, LastRequestBody ?? string.Empty);
        }
    }

    private static CompiledPrompt BuildSamplePrompt() =>
        PromptCacheCompiler.Compile(new PromptCompilationRequest
        {
            PinnedAdrText = "ADR: Strict hexagonal boundaries",
            AppendOnlyTurnSummaries = ["Turn 1 summary"],
            CurrentInstruction = "Check concurrency safety",
            DiffOrArtifactDelta = "+ lock (_sync) { count++; }"
        });

    [Fact]
    public async Task AnthropicApiBackend_PlacesExplicitCacheControlOnZones0To2AndParsesCacheTokens()
    {
        const string envName = "MR_TEST_ANTHROPIC_KEY";
        Environment.SetEnvironmentVariable(envName, "sk-ant-test");
        try
        {
            var handler = new CapturingHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                {
                  "content": [{"type": "text", "text": "Concurrency lock is valid."}],
                  "usage": {
                    "input_tokens": 120,
                    "cache_read_input_tokens": 2400,
                    "cache_creation_input_tokens": 0,
                    "output_tokens": 45
                  }
                }
                """, Encoding.UTF8, "application/json")
            });

            var backend = new AnthropicApiBackend(new HttpClient(handler));
            var profile = new ModelBackendProfile
            {
                ProfileId = "anthropic-test",
                Kind = "anthropic",
                Family = ModelFamily.Claude,
                ModelId = "claude-sonnet-4-5",
                Billing = BillingMode.MeteredApi,
                ApiKeyEnvVar = envName
            };

            var result = await backend.ExecuteAsync(profile, BuildSamplePrompt());

            Assert.True(result.Success);
            Assert.Equal("Concurrency lock is valid.", result.OutputText);
            Assert.Equal(120, result.UncachedInputTokens);
            Assert.Equal(2400, result.CachedReadTokens);
            Assert.Equal(45, result.OutputTokens);

            using var sentDoc = JsonDocument.Parse(handler.LastRequestBody!);
            var systemBlocks = sentDoc.RootElement.GetProperty("system");
            Assert.Equal(2, systemBlocks.GetArrayLength()); // Zone 0 + Zone 1 both marked ephemeral
            Assert.Equal("ephemeral", systemBlocks[0].GetProperty("cache_control").GetProperty("type").GetString());
            Assert.Equal("ephemeral", systemBlocks[1].GetProperty("cache_control").GetProperty("type").GetString());

            var userContent = sentDoc.RootElement.GetProperty("messages")[0].GetProperty("content");
            Assert.Equal(2, userContent.GetArrayLength()); // Zone 2 (cached) + Zone 3 (uncached!)
            Assert.True(userContent[0].TryGetProperty("cache_control", out _));
            Assert.False(userContent[1].TryGetProperty("cache_control", out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    [Fact]
    public async Task OpenAiCompatibleBackend_ParsesPromptCachedTokensAndHandlesLocalOllamaWithoutKey()
    {
        var handler = new CapturingHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
            {
              "choices": [{"message": {"content": "Reviewed via OpenAI-compatible endpoint."}}],
              "usage": {
                "prompt_tokens": 2000,
                "completion_tokens": 80,
                "prompt_tokens_details": { "cached_tokens": 1536 }
              }
            }
            """, Encoding.UTF8, "application/json")
        });

        var backend = new OpenAiCompatibleBackend(new HttpClient(handler));
        var profile = new ModelBackendProfile
        {
            ProfileId = "ollama-local",
            Kind = "openai-compatible",
            Family = ModelFamily.OllamaLocal,
            ModelId = "qwen2.5-coder",
            Billing = BillingMode.LocalFree,
            EndpointUrl = "http://localhost:11434/v1/chat/completions"
        };

        var result = await backend.ExecuteAsync(profile, BuildSamplePrompt());

        Assert.True(result.Success);
        Assert.Equal(464, result.UncachedInputTokens); // 2000 - 1536
        Assert.Equal(1536, result.CachedReadTokens);
        Assert.Equal(80, result.OutputTokens);
    }

    [Fact]
    public async Task GeminiApiBackend_SendsSystemInstructionAndParsesCachedContentTokenCount()
    {
        const string envName = "MR_TEST_GEMINI_KEY";
        Environment.SetEnvironmentVariable(envName, "AIza-test");
        try
        {
            var handler = new CapturingHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                {
                  "candidates": [{"content": {"parts": [{"text": "Gemini audit complete."}]}}],
                  "usageMetadata": {
                    "promptTokenCount": 3000,
                    "cachedContentTokenCount": 2700,
                    "candidatesTokenCount": 60
                  }
                }
                """, Encoding.UTF8, "application/json")
            });

            var backend = new GeminiApiBackend(new HttpClient(handler));
            var profile = new ModelBackendProfile
            {
                ProfileId = "gemini-test",
                Kind = "gemini",
                Family = ModelFamily.Gemini,
                ModelId = "gemini-2.5-pro",
                Billing = BillingMode.MeteredApi,
                ApiKeyEnvVar = envName
            };

            var result = await backend.ExecuteAsync(profile, BuildSamplePrompt());

            Assert.True(result.Success);
            Assert.Equal("Gemini audit complete.", result.OutputText);
            Assert.Equal(300, result.UncachedInputTokens);
            Assert.Equal(2700, result.CachedReadTokens);
            Assert.Equal(60, result.OutputTokens);
            Assert.Contains("gemini-2.5-pro:generateContent", handler.LastRequest!.RequestUri!.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    [Fact]
    public async Task CliSubprocessBackend_ExecutesLocalProcessAndCapturesOutput()
    {
        var backend = new CliSubprocessBackend();
        var profile = new ModelBackendProfile
        {
            ProfileId = "dotnet-cli-smoke",
            Kind = "cli",
            Family = ModelFamily.Custom,
            ModelId = "local-cli",
            Billing = BillingMode.SubscriptionCli,
            Command = "dotnet",
            Arguments = ["--version"]
        };

        var result = await backend.ExecuteAsync(profile, BuildSamplePrompt());

        Assert.True(result.Success);
        Assert.StartsWith("10.", result.OutputText);
    }
}
