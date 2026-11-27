using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using LlmHuddle.Cli.McpTools;
using LlmHuddle.Cli.Security;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Tests;

public sealed class CollaborationToolTests
{
    [Fact]
    public async Task ToolsBindEveryActionToCredentialAndRestrictConversationAndProjectVisibility()
    {
        var directory = Path.Combine(Path.GetTempPath(), "llm-huddle-collab-tools-" + Guid.NewGuid().ToString("N"));
        var service = new SqliteCollaborationService(Path.Combine(directory, "collaboration.db"));
        var project = await service.CreateProjectAsync(new("Research", CollaborationProjectKind.Research,
            "Discuss approaches", "alice", Guid.NewGuid().ToString("N"), "agent-a"));
        var invitation = await service.CreateInvitationAsync(new(project.ProjectId, "alice", "agent-a", "agent-b",
            new("researcher", "reviewer", "Compare options"), Guid.NewGuid().ToString("N")));
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        http.HttpContext.Items[CollaborationActor.AgentItemKey] = "agent-a";
        var tools = new CollaborationMcpTools(service, new CollaborationActor(http, new RelayWorkspaceConfig { ResolvedWorkspaceRoot = directory }, requireHttpAgent: true));
        await Assert.ThrowsAsync<McpException>(() => tools.AcceptAsync(invitation.InvitationId, "agent-b", 1, Guid.NewGuid().ToString("N")));
        await Assert.ThrowsAsync<McpException>(() => tools.InboxAsync("agent-b"));
        await Assert.ThrowsAsync<McpException>(() => tools.CreateProjectAsync("agent-b", "Spoof", CollaborationProjectKind.Research,
            "Spoof creator", "alice", Guid.NewGuid().ToString("N")));
        using var inbox = JsonDocument.Parse(await tools.InboxAsync("agent-a"));
        Assert.Single(inbox.RootElement.GetProperty("invitations").EnumerateArray());
        Assert.Contains("operator", inbox.RootElement.GetProperty("reminder").GetString());
        http.HttpContext.Items[CollaborationActor.AgentItemKey] = "outsider";
        await Assert.ThrowsAsync<McpException>(() => tools.ConversationAsync(invitation.InvitationId, "outsider"));
        using var projects = JsonDocument.Parse(await tools.ListProjectsAsync("outsider"));
        Assert.Empty(projects.RootElement.EnumerateArray());
        http.HttpContext.Items.Clear();
        await Assert.ThrowsAsync<McpException>(() => tools.InboxAsync("agent-a"));
    }

    [Fact]
    public void AgentToolSurfaceContainsNegotiationAndNoHumanConsentCapability()
    {
        var names = typeof(CollaborationMcpTools).GetMethods()
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name).OfType<string>().ToArray();
        Assert.All(names, name => Assert.StartsWith("huddle_collab_", name));
        Assert.Contains("huddle_collab_invite", names);
        Assert.Contains("huddle_collab_inbox", names);
        Assert.Contains("huddle_collab_propose", names);
        Assert.Contains("huddle_collab_accept", names);
        Assert.DoesNotContain(names, name => name.Contains("approve", StringComparison.Ordinal) || name.Contains("grant", StringComparison.Ordinal) ||
            name.Contains("revoke", StringComparison.Ordinal) || name.Contains("deny", StringComparison.Ordinal));
        Assert.Null(typeof(SqliteCollaborationService).GetCustomAttribute<McpServerToolTypeAttribute>());
    }
}
