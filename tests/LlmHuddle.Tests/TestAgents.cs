using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Tests;

/// <summary>A fresh agent registry in its own temporary folder.</summary>
internal static class TestAgents
{
    internal static AgentRegistry Create() =>
        new(Path.Combine(Path.GetTempPath(), "llm-huddle-tests", Guid.NewGuid().ToString("N"), "huddle.db"));
}
