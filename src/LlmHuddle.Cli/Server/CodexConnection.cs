using System.Diagnostics;
using System.Text.Json;

namespace LlmHuddle.Cli.Server;

/// <summary>Codex's own interface for projects and chats ("codex app-server"). Nothing here starts a model turn, so it uses no tokens.</summary>
internal sealed class CodexConnection(TextReader output, TextWriter input, CancellationToken ct)
{
    private int _sequence;

    internal static async Task<T> RunAsync<T>(string executable, string folder, Func<CodexConnection, Task<T>> work, CancellationToken ct)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        }.WithUtf8Streams();
        start.ArgumentList.Add("app-server");
        start.ArgumentList.Add("--stdio");
        var allowed = new HashSet<string>(["PATH", "SystemRoot", "WINDIR", "COMSPEC", "PATHEXT", "TEMP", "TMP", "TMPDIR",
            "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME",
            "LANG", "LC_ALL", "USER", "LOGNAME", "CODEX_HOME"], StringComparer.OrdinalIgnoreCase);
        foreach (var key in start.Environment.Keys.Where(key => !allowed.Contains(key)).ToArray()) start.Environment.Remove(key);
        using var process = Process.Start(start) ?? throw new IOException("Could not start Codex.");
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            return await work(new(process.StandardOutput, process.StandardInput, ct));
        }
        finally
        {
            process.StandardInput.Close();
            try { if (!ct.IsCancellationRequested) await process.WaitForExitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await stderr;
            }
        }
    }

    internal async Task InitializeAsync()
    {
        await CallAsync("initialize", new { clientInfo = new { name = "llm_huddle", version = "1" }, capabilities = new { experimentalApi = true } });
        await input.WriteLineAsync("""{"method":"initialized"}""".AsMemory(), ct);
    }

    internal async Task<JsonElement> CallAsync(string method, object parameters)
    {
        var id = ++_sequence;
        await input.WriteLineAsync(JsonSerializer.Serialize(new { id, method, @params = parameters }).AsMemory(), ct);
        await input.FlushAsync(ct);
        while (await output.ReadLineAsync(ct) is {} line)
        {
            using var response = JsonDocument.Parse(line);
            var root = response.RootElement;
            if (!root.TryGetProperty("id", out var responseId) || !responseId.TryGetInt32(out var value) || value != id) continue;
            if (root.TryGetProperty("error", out _))
                throw new InvalidOperationException($"Codex rejected {method}. Check the selected chat and CLI version.");
            return root.GetProperty("result").Clone();
        }
        throw new IOException("Codex closed the project connection.");
    }

    /// <summary>Adds a developer message to a chat. The model reads it, and the Codex app does not show it.</summary>
    internal async Task<bool> TellAsync(string threadId, string text)
    {
        await InitializeAsync();
        await CallAsync("thread/resume", new { threadId });
        await CallAsync("thread/inject_items", new { threadId, items = new[] { new { type = "message", role = "developer", content = new[] { new { type = "input_text", text } } } } });
        return true;
    }

    /// <summary>Starts an empty chat in a Codex project and returns its ID.</summary>
    internal async Task<string> StartChatAsync(string projectId, string folder, string name)
    {
        var thread = (await CallAsync("thread/start", new { cwd = folder, projectId, ephemeral = false })).GetProperty("thread");
        if (thread.GetProperty("projectId").GetString() != projectId) throw new InvalidOperationException("Codex did not confirm the chat's project.");
        var threadId = thread.GetProperty("id").GetGuid().ToString();
        await CallAsync("thread/name/set", new { threadId, name });
        return threadId;
    }
}
