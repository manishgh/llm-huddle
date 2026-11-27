using System.Text.Json;
using ModelContextProtocol.Client;
using LlmHuddle.Cli;
using LlmHuddle.Cli.McpTools;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Execution;
using LlmHuddle.Infrastructure.Persistence;

namespace LlmHuddle.Tests;

public sealed class McpEndToEndTests
{
    [Fact]
    public async Task LiveStdioMcpServer_TwoDistinctModelClientsCollaborateOverSharedSqliteWalBus()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"mr-mcp-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "huddle.db");
        // The project reference supplies the CLI built for this test configuration.
        // Launch its normal entry point instead of searching another configuration's output.
        var cliDll = typeof(ServiceRegistration).Assembly.Location;
        Assert.True(File.Exists(cliDll), $"CLI assembly is missing: {cliDll}");
        var runtimeConfig = Path.ChangeExtension(cliDll, ".runtimeconfig.json");
        var dependencies = Path.ChangeExtension(cliDll, ".deps.json");
        Assert.True(File.Exists(runtimeConfig), $"CLI runtime configuration is missing: {runtimeConfig}");
        Assert.True(File.Exists(dependencies), $"CLI dependency manifest is missing: {dependencies}");

        try
        {
            // Spawn TWO independent OS processes running `llm-huddle mcp` over stdio against the SAME SQLite WAL file!
            var transportClaude = new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "claude-code-host",
                Command = "dotnet",
                Arguments = [cliDll, "mcp", "--bus", $"sqlite://{dbPath}", "--workspace", tempDir]
            });

            var transportGemini = new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "gemini-antigravity-host",
                Command = "dotnet",
                Arguments = [cliDll, "mcp", "--bus", $"sqlite://{dbPath}", "--workspace", tempDir]
            });

            await using var claudeClient = await McpClient.CreateAsync(transportClaude);
            await using var geminiClient = await McpClient.CreateAsync(transportGemini);

            // 1. Discover all 11 MCP tools over live JSON-RPC stdio
            var tools = await claudeClient.ListToolsAsync();
            var toolNames = tools.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.All(toolNames, name => Assert.StartsWith("huddle_", name));
            Assert.Contains("huddle_register", toolNames);
            Assert.Contains("huddle_send", toolNames);
            Assert.Contains("huddle_wait", toolNames);
            Assert.Contains("huddle_handover", toolNames);
            Assert.Contains("huddle_request_review", toolNames);
            Assert.Contains("huddle_submit_review", toolNames);
            Assert.Contains("huddle_swarm_create", toolNames);
            Assert.Contains("huddle_swarm_claim", toolNames);
            Assert.Contains("huddle_swarm_complete", toolNames);
            Assert.Contains("huddle_ask_model", toolNames);
            Assert.Contains("huddle_status", toolNames);

            // 2. Register Claude Coder (Process 1) and Gemini Reviewer (Process 2)
            await claudeClient.CallToolAsync("huddle_register", new Dictionary<string, object?>
            {
                ["agentId"] = "claude-coder",
                ["modelFamily"] = "Claude",
                ["modelId"] = "claude-sonnet-4-5",
                ["roles"] = "Coder"
            });

            await geminiClient.CallToolAsync("huddle_register", new Dictionary<string, object?>
            {
                ["agentId"] = "gemini-reviewer",
                ["modelFamily"] = "Gemini",
                ["modelId"] = "gemini-2.5-pro",
                ["roles"] = "Reviewer"
            });

            // 3. Claude publishes a Swarm Task, claims it, and submits a blocking Cross-Model Review Request
            //    while Gemini polls via huddle_wait, reads the diff artifact, and submits an Approved verdict!
            await claudeClient.CallToolAsync("huddle_swarm_create", new Dictionary<string, object?>
            {
                ["threadId"] = "epic-auth",
                ["epicGoal"] = "Harden JWT validation",
                ["tasksJson"] = """[{"taskId":"jwt-1","title":"Validate audience","description":"Check aud claim","requiredRole":"Coder","fileGlobs":["src/Auth/**"]}]"""
            });

            var claimRes = await claudeClient.CallToolAsync("huddle_swarm_claim", new Dictionary<string, object?>
            {
                ["agentId"] = "claude-coder"
            });
            var claimText = ExtractFirstText(claimRes);
            Assert.Contains("\"claimed\": true", claimText);

            var reviewerLoop = Task.Run(async () =>
            {
                var inboxRes = await geminiClient.CallToolAsync("huddle_wait", new Dictionary<string, object?>
                {
                    ["agentId"] = "gemini-reviewer",
                    ["threadId"] = "epic-auth",
                    ["timeoutSeconds"] = 15
                });

                using var inboxDoc = JsonDocument.Parse(ExtractFirstText(inboxRes));
                var firstMsg = inboxDoc.RootElement.GetProperty("messages")[0];
                var reviewId = firstMsg.GetProperty("reviewId").GetString()!;
                var diffArtId = firstMsg.GetProperty("artifacts")[0].GetProperty("artifactId").GetString()!;

                var artRes = await geminiClient.CallToolAsync("huddle_read_artifact", new Dictionary<string, object?>
                {
                    ["artifactId"] = diffArtId
                });
                Assert.Contains("ValidateAudience = true", ExtractFirstText(artRes));

                await geminiClient.CallToolAsync("huddle_submit_review", new Dictionary<string, object?>
                {
                    ["reviewId"] = reviewId,
                    ["reviewerAgentId"] = "gemini-reviewer",
                    ["reviewerFamily"] = "Gemini",
                    ["summary"] = "Audience validation looks rock solid.",
                    ["findingsJson"] = "[]"
                });
            });

            var reviewCallResult = await claudeClient.CallToolAsync("huddle_request_review", new Dictionary<string, object?>
            {
                ["threadId"] = "epic-auth",
                ["authorAgentId"] = "claude-coder",
                ["authorFamily"] = "Claude",
                ["adrSummary"] = "Enforce strict JWT Audience validation",
                ["diffContent"] = "+ options.TokenValidationParameters.ValidateAudience = true;",
                ["changedFilesJson"] = """["src/Auth/JwtConfig.cs"]""",
                ["runPreflight"] = false,
                ["waitForPeerReview"] = true,
                ["timeoutSeconds"] = 20
            });

            await reviewerLoop;

            using var reviewDoc = JsonDocument.Parse(ExtractFirstText(reviewCallResult));
            Assert.Equal("Approved", reviewDoc.RootElement.GetProperty("state").GetString());
            Assert.Equal("gemini-reviewer", reviewDoc.RootElement.GetProperty("rounds")[0].GetProperty("reviewerAgentId").GetString());

            // 4. Complete Swarm Task & verify huddle_status across processes
            await claudeClient.CallToolAsync("huddle_swarm_complete", new Dictionary<string, object?>
            {
                ["taskId"] = "jwt-1",
                ["agentId"] = "claude-coder",
                ["succeeded"] = true,
                ["resultSummary"] = "Implemented and approved by Gemini."
            });

            var statusRes = await geminiClient.CallToolAsync("huddle_status", new Dictionary<string, object?>
            {
                ["threadId"] = "epic-auth"
            });
            var statusJson = ExtractFirstText(statusRes);
            Assert.Contains("claude-coder", statusJson);
            Assert.Contains("gemini-reviewer", statusJson);
            Assert.Contains("Completed", statusJson);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* OS handle release delay */ }
        }
    }

    private static string ExtractFirstText(ModelContextProtocol.Protocol.CallToolResult result)
    {
        foreach (var block in result.Content)
        {
            if (block is ModelContextProtocol.Protocol.TextContentBlock tb)
            {
                return tb.Text;
            }
        }

        return string.Empty;
    }
}
