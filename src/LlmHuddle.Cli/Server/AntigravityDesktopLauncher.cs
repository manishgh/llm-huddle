using System.Diagnostics;

namespace LlmHuddle.Cli.Server;

internal enum AntigravityLaunchState { Starting, AlreadyRunning, Unavailable, Failed }
internal sealed record AntigravityLaunchResult(AntigravityLaunchState State, string Detail);
internal interface IAntigravityDesktopLauncher
{
    AntigravityLaunchResult EnsureRunning();
}

/// <summary>Opens only the installed desktop application, with no chat or workspace arguments.</summary>
internal sealed class AntigravityDesktopLauncher : IAntigravityDesktopLauncher
{
    private readonly Func<IEnumerable<string>> _installationPaths;
    private readonly Func<string, bool> _exists;
    private readonly Func<IEnumerable<string>> _runningPaths;
    private readonly Func<ProcessStartInfo, bool> _start;
    private readonly StringComparer _pathComparer;

    public AntigravityDesktopLauncher() : this(InstalledPaths, File.Exists, RunningPaths,
        info => { using var process = Process.Start(info); return process is not null; },
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) { }

    internal AntigravityDesktopLauncher(Func<IEnumerable<string>> installationPaths, Func<string, bool> exists,
        Func<IEnumerable<string>> runningPaths, Func<ProcessStartInfo, bool> start, StringComparer? pathComparer = null)
    {
        _installationPaths = installationPaths;
        _exists = exists;
        _runningPaths = runningPaths;
        _start = start;
        _pathComparer = pathComparer ?? StringComparer.Ordinal;
    }

    public AntigravityLaunchResult EnsureRunning()
    {
        try
        {
            var installed = _installationPaths().Where(_exists).ToArray();
            if (installed.Length == 0)
                return new(AntigravityLaunchState.Unavailable, "Antigravity desktop installation was not found.");
            if (_runningPaths().Any(running => installed.Contains(running, _pathComparer)))
                return new(AntigravityLaunchState.AlreadyRunning, "Antigravity desktop is already running.");
            var info = new ProcessStartInfo(installed[0])
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(installed[0]) ?? ""
            };
            foreach (var key in info.Environment.Keys.Where(key =>
                key.StartsWith("LLM_HUDDLE_", StringComparison.OrdinalIgnoreCase) ||
                key.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase) ||
                key is "NODE_OPTIONS" or "ELECTRON_RUN_AS_NODE" or "BASH_ENV" or "ENV").ToArray())
                info.Environment.Remove(key);
            return _start(info)
                ? new(AntigravityLaunchState.Starting, "Antigravity desktop launch requested; native chat connection is still pending.")
                : new(AntigravityLaunchState.Failed, "Antigravity desktop could not be started.");
        }
        catch (Exception)
        {
            // OS exception text can contain local paths or other sensitive host details.
            return new(AntigravityLaunchState.Failed, "Antigravity desktop launch failed.");
        }
    }

    internal static IEnumerable<string> InstallationPathsFor(string platform, string localAppData, string programFiles,
        string programFilesX86, string userProfile)
    {
        if (platform == "windows")
        {
            if (!string.IsNullOrWhiteSpace(localAppData))
                yield return Path.Combine(localAppData, "Programs", "Antigravity", "Antigravity.exe");
            foreach (var root in new[] { programFiles, programFilesX86 }.Distinct(StringComparer.OrdinalIgnoreCase))
                if (!string.IsNullOrWhiteSpace(root)) yield return Path.Combine(root, "Antigravity", "Antigravity.exe");
        }
        else if (platform == "macos")
        {
            yield return "/Applications/Antigravity.app/Contents/MacOS/Electron";
            if (!string.IsNullOrWhiteSpace(userProfile))
                yield return Path.Combine(userProfile, "Applications", "Antigravity.app", "Contents", "MacOS", "Electron");
        }
        else if (platform == "linux")
        {
            yield return "/usr/share/antigravity/antigravity";
            yield return "/opt/Antigravity/antigravity";
            yield return "/opt/antigravity/antigravity";
        }
    }

    private static IEnumerable<string> InstalledPaths() => InstallationPathsFor(
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : "unknown",
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    private static IEnumerable<string> RunningPaths()
    {
        var processes = Process.GetProcesses();
        try
        {
            foreach (var process in processes)
            {
                string? path = null;
                try { path = process.MainModule?.FileName; }
                catch (Exception) { /* Other-user and exited processes may be inaccessible. */ }
                if (path is not null) yield return path;
            }
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }
}
