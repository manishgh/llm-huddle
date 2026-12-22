using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LlmHuddle.Cli.Server;

namespace LlmHuddle.Cli.Worker;

internal sealed record PlanningListenerConfig
{
    public string Command { get; init; } = "";
    public string[] Arguments { get; init; } = [];
    public bool TextOnly { get; init; }
    public string? ProjectId { get; init; }
    public int MaxModelCallsPerHuddle { get; init; } = 6;
    public int MaxModelCallsPerRun { get; init; } = 24;
    public int ModelTimeoutSeconds { get; init; } = 60;
    public int MaxReplyCharacters { get; init; } = 4000;
    public int MaxOutputCharacters { get; init; } = 16384;
    public int MaxPromptCharacters { get; init; } = 64000;

    internal void Validate()
    {
        if (!TextOnly || !Path.IsPathFullyQualified(Command) || !File.Exists(Command) || Arguments is null ||
            Arguments.Length > 64 || Arguments.Any(arg => arg is null || arg.Length > 8192 || arg.Contains('\0')) ||
            MaxModelCallsPerHuddle is < 1 or > 12 || MaxModelCallsPerRun is < 1 or > 128 ||
            ModelTimeoutSeconds is < 1 or > 300 || MaxReplyCharacters is < 1 or > 8000 ||
            MaxOutputCharacters is < 512 or > 32768 || MaxPromptCharacters is < 4096 or > 256000 ||
            ProjectId is { Length: > 256 })
            throw new InvalidDataException("Supply a trusted absolute text-only model executable and bounded listener settings.");
    }
}

internal interface IPlanningTextModel
{
    Task<string> GenerateAsync(string prompt, CancellationToken ct);
}

internal sealed class PlanningTextCommand(PlanningListenerConfig config, string workspace) : IPlanningTextModel
{
    internal ProcessStartInfo StartInfo(string privateDirectory)
    {
        var start = new ProcessStartInfo(config.Command) { WorkingDirectory = privateDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var arg in config.Arguments) start.ArgumentList.Add(arg);
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("LLM_HUDDLE_", StringComparison.OrdinalIgnoreCase) ||
            key is "BASH_ENV" or "ENV" or "NODE_OPTIONS").ToArray()) start.Environment.Remove(key);
        return start;
    }

    public async Task<string> GenerateAsync(string prompt, CancellationToken ct)
    {
        if (prompt.Length > config.MaxPromptCharacters) throw new InvalidDataException("Planning prompt exceeds the configured bound.");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(local)) throw new InvalidDataException("Private model working storage is unavailable.");
        var runsRoot = Path.GetFullPath(Path.Combine(local, "llm-huddle", "listener-model-runs"));
        var projectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (runsRoot.Equals(projectRoot, comparison) || runsRoot.StartsWith(projectRoot + Path.DirectorySeparatorChar, comparison))
            throw new InvalidDataException("Model working storage must be outside the project.");
        ChatHookTicketStore.EnsurePrivateDirectory(runsRoot, create: true);
        var privateDirectory = Path.Combine(runsRoot, Guid.NewGuid().ToString("N"));
        ChatHookTicketStore.EnsurePrivateDirectory(privateDirectory, create: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(config.ModelTimeoutSeconds));
        Process? process = null;
        try
        {
            process = Process.Start(StartInfo(privateDirectory)) ?? throw new IOException("Could not start the configured text model.");
            var stdout = ReadBounded(process.StandardOutput, config.MaxOutputCharacters);
            var stderr = ReadBounded(process.StandardError, 4096);
            var write = WritePrompt();
            await Task.WhenAll(stdout, stderr, write, process.WaitForExitAsync(timeout.Token));
            if (process.ExitCode != 0) throw new InvalidDataException("The configured text model failed.");
            return await stdout;

            async Task WritePrompt()
            {
                // A program that ends without reading its prompt closes the pipe. Its exit code and output say why it ended.
                try { await process.StandardInput.WriteAsync(prompt.AsMemory(), timeout.Token); process.StandardInput.Close(); }
                catch (IOException) { }
            }
            async Task<string> ReadBounded(StreamReader reader, int maximum)
            {
                var text = new StringBuilder();
                var buffer = new char[2048];
                int count;
                while ((count = await reader.ReadAsync(buffer.AsMemory(), timeout.Token)) != 0)
                {
                    if (text.Length + count > maximum) { timeout.Cancel(); throw new InvalidDataException("Model output exceeded its bound."); }
                    text.Append(buffer, 0, count);
                }
                return text.ToString();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("The text model timed out or exceeded its output bound."); }
        finally
        {
            if (process is not null && !process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(CancellationToken.None); }
                catch (InvalidOperationException) { }
            }
            process?.Dispose();
            // This is the exact private directory created above, outside the project. Never follow a replacement link.
            var cleanup = new DirectoryInfo(privateDirectory);
            if (cleanup.Exists) cleanup.Delete(recursive: cleanup.LinkTarget is null);
        }
    }
}

internal sealed record PlanningModelAction(string Action, string? Role, string? Contribution, string? Message)
{
    internal static PlanningModelAction Parse(string json, PlanningListenerConfig config)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Return one JSON action.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            if (!names.Add(property.Name) || property.Name is not ("action" or "role" or "contribution" or "message"))
                throw new InvalidDataException("Unsupported model action field.");
        string? Value(string name) => root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        var action = Value("action");
        var role = Value("role"); var contribution = Value("contribution"); var message = Value("message");
        if (action is not ("role" or "accept" or "discuss" or "wait") || role?.Length > 256 ||
            contribution?.Length > config.MaxReplyCharacters || message?.Length > config.MaxReplyCharacters ||
            action == "role" && (string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(contribution)) ||
            action == "discuss" && string.IsNullOrWhiteSpace(message) ||
            action != "role" && (role is not null || contribution is not null) || action == "wait" && message is not null)
            throw new InvalidDataException("Invalid bounded planning action.");
        return new(action, role, contribution, message);
    }
}
