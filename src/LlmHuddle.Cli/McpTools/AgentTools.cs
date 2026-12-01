using System.ComponentModel;
using System.Text.Json;
using LlmHuddle.Cli.Security;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure;
using LlmHuddle.Infrastructure.Collaboration;
using ModelContextProtocol.Server;

namespace LlmHuddle.Cli.McpTools;

[McpServerToolType]
public sealed class AgentTools(AgentRegistry agents, CollaborationActor actor, WorkspaceConfig config)
{
    [McpServerTool(Name = "huddle_register")]
    [Description("Register this agent host with the node so the owner can select it for project planning. The identity comes from your agent credential. Registration grants no project access.")]
    public async Task<string> RegisterAsync(
        [Description("Model family: Claude, CodexGpt, Gemini, DeepSeek, OpenRouter, OllamaLocal or Custom.")] string modelFamily,
        [Description("Model identifier, for example 'gpt-5-codex' or 'gemini-2.5-pro'.")] string modelId,
        [Description("Optional. When supplied it must equal the agent ID in your credential.")] string? agentId = null,
        [Description("Billing mode: SubscriptionInteractive, SubscriptionCli, MeteredApi or LocalFree.")] string billingMode = "SubscriptionInteractive",
        [Description("Optional human-friendly display name.")] string? displayName = null,
        CancellationToken ct = default)
    {
        var verified = actor.CurrentAgent() ?? throw actor.Denied("identity_required", "A verified agent credential is required to register.");
        if (agentId is not null) actor.RequireAgent(agentId);
        if (!AgentRegistration.TryParseFamily(modelFamily, out var family)) family = ModelFamily.Custom;
        if (!Enum.TryParse<BillingMode>(billingMode, ignoreCase: true, out var billing) || !Enum.IsDefined(billing))
            billing = BillingMode.SubscriptionInteractive;
        var now = DateTimeOffset.UtcNow;
        var saved = await agents.UpsertAgentAsync(new AgentRegistration(verified,
            string.IsNullOrWhiteSpace(displayName) ? verified : displayName.Trim(), family, modelId.Trim(), billing,
            config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory(), now, now), ct);
        return JsonSerializer.Serialize(saved, HuddleJson.IndentedOptions);
    }
}
