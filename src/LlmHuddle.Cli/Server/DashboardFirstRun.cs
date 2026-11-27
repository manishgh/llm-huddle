using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace LlmHuddle.Cli.Server;

/// <summary>The first browser to find the port must not be able to choose the owner's password.
/// An expiring capability is delivered through a private file opened on the node owner's desktop.</summary>
internal sealed class DashboardFirstRun(LocalDashboardPassword passwords, TimeProvider clock)
{
    private readonly object _gate = new();
    private byte[]? _ticketHash;
    private DateTimeOffset _validUntil, _nextOpen;

    internal int Open(Uri node, Action<string> launch)
    {
        lock (_gate)
        {
            if (passwords.IsConfigured) return 409;
            if (!node.IsLoopback) return 403;
            var now = clock.GetUtcNow();
            if (now < _nextOpen) return 429;
            _nextOpen = now.AddMinutes(1);
            var ticket = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var link = WebUtility.HtmlEncode(new Uri(node, "/#setup=" + ticket).AbsoluteUri);
            var html = $"""
                <!doctype html><html lang="en"><head><meta charset="utf-8"><title>Set up llm-huddle</title>
                <meta name="referrer" content="no-referrer"><meta http-equiv="refresh" content="0;url={link}"></head>
                <body><a href="{link}" rel="noreferrer">Set up your dashboard password</a></body></html>
                """;
            try
            {
                var path = passwords.WriteSetupLauncher(html);
                _ticketHash = Hash(ticket);
                _validUntil = now.AddMinutes(10);
                launch(path);
                return 200;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _ticketHash = null;
                return 503;
            }
        }
    }

    internal int Complete(string? ticket, string? password, bool generate, out string? chosen)
    {
        chosen = null;
        lock (_gate)
        {
            if (passwords.IsConfigured) return 409;
            if (_ticketHash is null || clock.GetUtcNow() >= _validUntil || ticket?.Length != 64 ||
                !CryptographicOperations.FixedTimeEquals(_ticketHash, Hash(ticket))) return 403;
            var candidate = generate ? LocalDashboardPassword.GeneratePassword() : password;
            if (candidate is null || candidate.Length is < 12 or > 256 || (generate && password is not null)) return 400;
            if (!passwords.TrySetFirstPassword(candidate, generate)) return 409;
            _ticketHash = null;
            chosen = candidate;
            return 200;
        }
    }

    internal static void OpenDesktop(string path)
    {
        if (OperatingSystem.IsLinux() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            throw new InvalidOperationException("No desktop is available.");
        using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.ASCII.GetBytes(value));
}
