using System.Text.Json;
using LlmHuddle.Cli.Worker;
using LlmHuddle.SessionFixture;

namespace LlmHuddle.Tests;

public sealed class PlanningTextCommandTests
{
    [Fact]
    public async Task TextOnlyCommandReceivesStdinInEmptyPrivateDirectoryOutsideProjectAndIsCleaned()
    {
        var project = Directory.CreateTempSubdirectory("planning-command-project-");
        try
        {
            File.WriteAllText(Path.Combine(project.FullName, "AGENTS.md"), "Must not be loaded by the model wrapper.");
            var config = Config("--planning-probe");
            config.Validate();
            var model = new PlanningTextCommand(config, project.FullName);
            var output = await model.GenerateAsync("{}", default);
            using var probe = JsonDocument.Parse(output);
            var cwd = probe.RootElement.GetProperty("cwd").GetString()!;
            Assert.False(cwd.StartsWith(project.FullName, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            Assert.Equal(0, probe.RootElement.GetProperty("files").GetInt32());
            Assert.False(probe.RootElement.GetProperty("credentialVisible").GetBoolean());
            Assert.False(Directory.Exists(cwd));
            var start = model.StartInfo(project.FullName);
            Assert.False(start.UseShellExecute);
            Assert.DoesNotContain(start.Environment.Keys, key => key.StartsWith("LLM_HUDDLE_", StringComparison.OrdinalIgnoreCase));
        }
        finally { project.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("--planning-idle")]
    [InlineData("--planning-overflow")]
    [InlineData("--planning-stderr")]
    public async Task HungOrExcessiveOutputCommandsFailWithinConfiguredBound(string mode)
    {
        var project = Directory.CreateTempSubdirectory("planning-command-limit-");
        try
        {
            var model = new PlanningTextCommand(Config(mode) with { ModelTimeoutSeconds = 1, MaxOutputCharacters = 512 }, project.FullName);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var error = await Record.ExceptionAsync(() => model.GenerateAsync("{}", deadline.Token));
            Assert.NotNull(error);
            Assert.True(error is TimeoutException or InvalidDataException or OperationCanceledException);
            Assert.False(deadline.IsCancellationRequested);
        }
        finally { project.Delete(recursive: true); }
    }

    [Fact]
    public void ConfigurationMustExplicitlyAssertTextOnlyAndUseAbsoluteTrustedExecutable()
    {
        Assert.Throws<InvalidDataException>(() => (Config("--planning-probe") with { TextOnly = false }).Validate());
        Assert.Throws<InvalidDataException>(() => (Config("--planning-probe") with { Command = "some-model" }).Validate());
        Assert.Throws<InvalidDataException>(() => (Config("--planning-probe") with { MaxModelCallsPerHuddle = 13 }).Validate());
    }

    private static PlanningListenerConfig Config(string mode) => new() { Command = Dotnet(),
        Arguments = [typeof(FixtureAnchor).Assembly.Location, "--planning-fixture", mode], TextOnly = true };
    private static string Dotnet()
    {
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        return Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator).Select(path => Path.Combine(path, executable)).First(File.Exists);
    }
}
