using System.Diagnostics;
using System.Text;

namespace LlmHuddle.Cli.Server;

/// <summary>Agent CLIs (Codex, Claude Code, Antigravity) read and write UTF-8. Without an explicit encoding,
/// .NET decodes redirected streams on Windows with the console code page, turning "I’ll" into "IΓÇÖll".</summary>
internal static class AgentProcessText
{
    internal static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    internal static ProcessStartInfo WithUtf8Streams(this ProcessStartInfo start)
    {
        if (start.RedirectStandardOutput) start.StandardOutputEncoding = Utf8;
        if (start.RedirectStandardError) start.StandardErrorEncoding = Utf8;
        if (start.RedirectStandardInput) start.StandardInputEncoding = Utf8;
        return start;
    }
}
