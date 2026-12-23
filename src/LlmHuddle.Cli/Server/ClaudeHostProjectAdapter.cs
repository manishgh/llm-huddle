using System.Diagnostics;
using System.Text.Json;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;

namespace LlmHuddle.Cli.Server;

/// <summary>Claude groups chats by folder, so a project in Claude is a first chat in the project's folder.
/// The chat is created with the claude command and then opened in the Claude app, if that is installed.</summary>
internal sealed class ClaudeHostProjectAdapter(Func<string?> executable, Func<bool> hasDesktop, IReadOnlyList<string>? prefixArguments = null) : IHostProjectAdapter
{
    private const string FirstMessage = "This is the default Huddle project chat. Reply Ready and wait for an assignment.";

    public ClaudeHostProjectAdapter() : this(() => InstalledCliNativeAdapter.ResolveInstalled("claude"), () => LocalHostDiscovery.HasDesktop("claude")) { }

    public HostProjectCapability Capability
    {
        get
        {
            var ready = executable() is not null;
            var cli = ready || LocalHostDiscovery.HasCli("claude");
            var desktop = hasDesktop();
            return new("claude", "Claude / Claude CLI", desktop || cli, ready, true, "Connect Claude to this project folder.", "Create project and chat",
                Vendor: "Anthropic", DesktopInstalled: desktop, CliInstalled: cli, SurfaceSummary: LocalHostDiscovery.SurfaceLabel(desktop, cli));
        }
    }

    public async Task<NativeHostProjectResult> CreateNativeAsync(HostProjectBinding binding, string displayName, CancellationToken ct)
    {
        var claude = executable() ?? throw new InvalidOperationException("Install Claude Code.");
        // The setup's own ID is the chat's ID, so a repeated setup can never make a second chat.
        var chat = Guid.Parse(binding.BindingId).ToString("D");
        if (!await CreateChatAsync(claude, binding.WorkspacePath, chat, displayName, ct))
            return new("folder-bound", "Project folder linked. Claude could not start a chat there. Run claude once in a terminal to check that it works; agents can still use the folder.");
        var opened = hasDesktop() && await TerminalCommand.RunAsync(claude, [.. prefixArguments ?? [], "--desktop", "--resume", chat],
            binding.WorkspacePath, TimeSpan.FromSeconds(20), ct) == 0;
        return new("confirmed", opened ? "Claude project chat ready and open in the Claude app." : "Claude project chat ready.", DefaultThreadId: chat);
    }

    private async Task<bool> CreateChatAsync(string claude, string folder, string chat, string name, CancellationToken ct)
    {
        var start = new ProcessStartInfo(claude)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        }.WithUtf8Streams();
        foreach (var argument in (string[])[.. prefixArguments ?? [], "--print", "--session-id", chat, "--name", name, "--strict-mcp-config", "--tools", "", "--output-format", "json"])
            start.ArgumentList.Add(argument);
        TerminalCommand.LimitEnvironment(start.Environment);
        using var process = Process.Start(start) ?? throw new IOException("Could not start Claude Code.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            try { await process.StandardInput.WriteAsync(FirstMessage.AsMemory(), ct); process.StandardInput.Close(); }
            catch (IOException) { /* It ended early. Its answer decides. */ }
            await Task.WhenAll(output, errors, process.WaitForExitAsync(ct));
            if (process.ExitCode != 0) return false;
            using var answer = JsonDocument.Parse(await output);
            return answer.RootElement is { ValueKind: JsonValueKind.Object } result
                && result.TryGetProperty("session_id", out var id) && id.GetString() == chat
                && !(result.TryGetProperty("is_error", out var failed) && failed.ValueKind == JsonValueKind.True);
        }
        catch (JsonException) { return false; }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }
}
