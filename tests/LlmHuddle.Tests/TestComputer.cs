using System.Runtime.CompilerServices;

namespace LlmHuddle.Tests;

internal static class TestComputer
{
    /// <summary>The tests never find, and so never start, the Claude app's own command on this computer.</summary>
    [ModuleInitializer]
    internal static void HideInstalledClaude()
    {
        if (OperatingSystem.IsWindows())
            Environment.SetEnvironmentVariable("LOCALAPPDATA", Path.Combine(Path.GetTempPath(), "llm-huddle-tests", "local"));
    }
}
