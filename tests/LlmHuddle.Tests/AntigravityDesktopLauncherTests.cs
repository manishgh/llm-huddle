using System.Diagnostics;
using LlmHuddle.Cli.Server;

namespace LlmHuddle.Tests;

public sealed class AntigravityDesktopLauncherTests
{
    [Fact]
    public void MissingInstallationDoesNotStartAnything()
    {
        var launcher = new AntigravityDesktopLauncher(() => ["installed"], _ => false,
            () => throw new Exception("must not enumerate"), _ => throw new Exception("must not start"));
        Assert.Equal(AntigravityLaunchState.Unavailable, launcher.EnsureRunning().State);
    }

    [Fact]
    public void RunningInstalledExecutableIsRecognizedWithoutStarting()
    {
        var launcher = new AntigravityDesktopLauncher(() => ["C:/Apps/Antigravity.exe"], _ => true,
            () => ["c:/apps/antigravity.exe"], _ => throw new Exception("must not start"), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(AntigravityLaunchState.AlreadyRunning, launcher.EnsureRunning().State);
    }

    [Fact]
    public void SameProcessNameElsewhereDoesNotCountAndLaunchHasNoArguments()
    {
        ProcessStartInfo? actual = null;
        var launcher = new AntigravityDesktopLauncher(() => ["/opt/antigravity/antigravity"], _ => true,
            () => ["/workspace/antigravity"], info => { actual = info; return true; });
        Assert.Equal(AntigravityLaunchState.Starting, launcher.EnsureRunning().State);
        Assert.NotNull(actual);
        Assert.Equal("/opt/antigravity/antigravity", actual.FileName);
        Assert.False(actual.UseShellExecute);
        Assert.Empty(actual.ArgumentList);
        Assert.Empty(actual.Arguments);
        Assert.Equal(Path.GetDirectoryName(actual.FileName), actual.WorkingDirectory);
        Assert.DoesNotContain(actual.Environment.Keys, key =>
            key.StartsWith("LLM_HUDDLE_", StringComparison.OrdinalIgnoreCase) ||
            key.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailureIsReportedWithoutHostExceptionDetails(bool throws)
    {
        var launcher = new AntigravityDesktopLauncher(() => ["installed"], _ => true, () => [],
            _ => throws ? throw new InvalidOperationException("secret host details") : false);
        var result = launcher.EnsureRunning();
        Assert.Equal(AntigravityLaunchState.Failed, result.State);
        Assert.DoesNotContain("secret", result.Detail);
    }

    [Theory]
    [InlineData("windows", 3)]
    [InlineData("macos", 2)]
    [InlineData("linux", 3)]
    [InlineData("unknown", 0)]
    public void DiscoveryUsesOnlyKnownInstallationLocations(string platform, int expected)
    {
        var paths = AntigravityDesktopLauncher.InstallationPathsFor(platform, "local", "programs", "programs86", "home").ToArray();
        Assert.Equal(expected, paths.Length);
        Assert.All(paths, path => Assert.Contains("antigravity", path.ToLowerInvariant()));
    }
}
