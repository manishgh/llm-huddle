using Porta.Pty;

namespace LlmHuddle.Infrastructure.ManagedSessions;

/// <summary>Runs a command that needs a terminal but asks nothing, and waits for its end.</summary>
public static class TerminalCommand
{
    private static readonly HashSet<string> Allowed = new(["PATH", "SystemRoot", "WINDIR", "COMSPEC", "PATHEXT", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE",
        "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "LANG", "LC_ALL", "LC_CTYPE", "USER", "LOGNAME",
        "CODEX_HOME", "CLAUDE_CONFIG_DIR", "GEMINI_CONFIG_DIR"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Keeps the node's own secrets away from programs that Huddle starts.</summary>
    public static bool IsAllowed(string variable) => Allowed.Contains(variable);

    public static void LimitEnvironment(IDictionary<string, string?> environment)
    {
        foreach (var name in environment.Keys.Where(name => !IsAllowed(name)).ToArray()) environment.Remove(name);
    }

    /// <returns>The exit code, or null when the command could not be started or did not end in time.</returns>
    public static async Task<int?> RunAsync(string program, IReadOnlyList<string> arguments, string folder, TimeSpan limit, CancellationToken ct)
    {
        IPtyConnection terminal;
        try
        {
            terminal = await PtyProvider.SpawnAsync(new PtyOptions
            {
                App = program, CommandLine = [.. arguments], Cwd = folder, Name = "xterm-256color", Cols = 100, Rows = 30,
                Environment = PtyManagedSessionManager.ChildEnvironment(null), UseAsyncIo = !OperatingSystem.IsLinux() || Environment.OSVersion.Version >= new Version(5, 3)
            }, ct);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
        var ended = false;
        try
        {
            // A full output buffer would block the command.
            _ = Task.Run(async () =>
            {
                try { await terminal.ReaderStream.CopyToAsync(Stream.Null, ct); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { }
            }, CancellationToken.None);
            var wait = Task.Run(() => terminal.WaitForExit((int)limit.TotalMilliseconds), CancellationToken.None);
            ended = await wait.WaitAsync(ct);
            return ended ? terminal.ExitCode : null;
        }
        finally
        {
            if (!ended) try { terminal.Kill(); } catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            terminal.Dispose();
        }
    }
}
