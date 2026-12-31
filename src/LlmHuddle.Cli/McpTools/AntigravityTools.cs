using System.ComponentModel;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Infrastructure.Collaboration;
using ModelContextProtocol.Server;

namespace LlmHuddle.Cli.McpTools;

/// <summary>How a chat in the Antigravity app answers a message from Huddle. The ID of the call is only in that message.</summary>
[McpServerToolType]
public sealed class AntigravityTools(AntigravityCallStore calls, CollaborationActor actor)
{
    private const int Limit = 100_000;

    [McpServerTool(Name = AntigravityApp.TaskTool)]
    [Description("Read the full text of a Huddle message that was too long to send.")]
    public string Read(string callId)
    {
        actor.RequireAgent(AntigravityApp.Identity);
        return calls.Task(callId) ?? "Huddle no longer waits for this. Stop here.";
    }

    [McpServerTool(Name = AntigravityApp.AnswerTool)]
    [Description("Hand in your complete final answer to a Huddle message.")]
    public string Answer(string callId, string answer)
    {
        actor.RequireAgent(AntigravityApp.Identity);
        if (string.IsNullOrWhiteSpace(answer)) return "Write the answer first.";
        if (answer.Length > Limit) return $"Shorten the answer to {Limit} characters.";
        return calls.Answer(callId, answer) ? "Delivered." : "Huddle no longer waits for this answer. Do not send it again.";
    }
}
