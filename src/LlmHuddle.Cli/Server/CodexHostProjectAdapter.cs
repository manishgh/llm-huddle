using System.Diagnostics;
using System.Text.Json;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

internal sealed class CodexHostProjectAdapter : IHostProjectAdapter
{
    private static string? Executable => InstalledCliNativeAdapter.ResolveInstalled("codex");
    public HostProjectCapability Capability
    {
        get
        {
            var cliExe = Executable is not null;
            var cliAny = cliExe || LocalHostDiscovery.HasCli("codex");
            var desktop = LocalHostDiscovery.HasDesktop("codex");
            return new("codex", "ChatGPT / Codex", desktop || cliAny,
                cliExe, true, "Connect ChatGPT / Codex to this project folder.", "Create project and chat",
                Vendor: "OpenAI", DesktopInstalled: desktop, CliInstalled: cliAny,
                SurfaceSummary: LocalHostDiscovery.SurfaceLabel(desktop, cliAny));
        }
    }

    public async Task<NativeHostProjectResult> CreateNativeAsync(HostProjectBinding binding, string displayName, CancellationToken ct)
    {
        var start = new ProcessStartInfo(Executable ?? throw new InvalidOperationException("Install the Codex CLI."))
        {
            WorkingDirectory = binding.WorkspacePath, UseShellExecute = false, CreateNoWindow = true,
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
            return await ConfigureAsync(binding, displayName, process.StandardOutput, process.StandardInput, ct);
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

    internal static async Task<NativeHostProjectResult> ConfigureAsync(HostProjectBinding binding, string name,
        TextReader output, TextWriter input, CancellationToken ct)
    {
        var sequence = 0;
        async Task<JsonElement> Call(string method, object parameters)
        {
            var id = ++sequence;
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

        string? projectId = null, threadId = null;
        try
        {
            await Call("initialize", new { clientInfo = new { name = "llm_huddle", version = "1" }, capabilities = new { experimentalApi = true } });
            await input.WriteLineAsync("""{"method":"initialized"}""".AsMemory(), ct);
            if (binding.Kind == "desktop")
            {
                var id = binding.DefaultThreadId;
                var members = CodexDesktopProjects.Chats(binding.WorkspacePath);
                if (id is null)
                {
                    var marker = "Huddle setup " + binding.BindingId + ".";
                    foreach (var member in members.Keys)
                    {
                        var item = (await Call("thread/read", new { threadId=member, includeTurns=false })).GetProperty("thread");
                        if (item.GetProperty("preview").GetString()?.StartsWith(marker,StringComparison.Ordinal)!=true) continue;
                        if (id is not null) throw new InvalidOperationException("Several chats contain this setup message. Select a unique default chat.");
                        id = member;
                    }
                }
                if (id is null) throw new InvalidOperationException("Send the prefilled message in Codex, then link the chat.");
                var thread = (await Call("thread/read", new { threadId = id, includeTurns = false })).GetProperty("thread");
                if (thread.GetProperty("id").GetGuid().ToString() != id || !members.TryGetValue(id,out var assigned))
                    throw new InvalidOperationException("Move the chat into the project in Codex, then link it again.");
                var project = (await Call("project/read", new { projectId = assigned })).GetProperty("project");
                if (project.GetProperty("id").GetString() != assigned || !project.GetProperty("roots").EnumerateArray().Any(root =>
                    NativeDestinationService.SameFolder(root.GetProperty("path").GetString()!, binding.WorkspacePath)))
                    throw new InvalidOperationException("The selected Codex project uses a different folder.");
                if (thread.GetProperty("projectId").GetString() != assigned)
                {
                    var moved=(await Call("thread/metadata/update",new {threadId=id,projectId=assigned})).GetProperty("thread");
                    if(moved.GetProperty("id").GetGuid().ToString()!=id || moved.GetProperty("projectId").GetString()!=assigned)
                        throw new InvalidOperationException("Codex did not confirm the project assignment.");
                }
                if (binding.DefaultThreadId is null) await Call("thread/name/set", new { threadId = id, name });
                return new("confirmed", "Codex project chat linked.", assigned, DefaultThreadId: id);
            }
            if (binding.SelectedThreadId is {} selected)
            {
                var read = await Call("thread/read", new { threadId = selected, includeTurns = false });
                threadId = read.GetProperty("thread").GetProperty("id").GetGuid().ToString();
                if (threadId != selected) throw new InvalidOperationException("Codex returned a different chat.");
                if (binding.Kind == "existing") return new("confirmed", "Existing Codex chat linked.", DefaultThreadId: threadId);
            }
            var created = await Call("project/create", new { name, roots = new[] { new { path = binding.WorkspacePath } }, idempotencyKey = binding.BindingId });
            projectId = created.GetProperty("project").GetProperty("id").GetString();
            if (string.IsNullOrEmpty(projectId)) throw new InvalidOperationException("Codex did not return a project ID.");
            if (threadId is null)
            {
                var result = await Call("thread/start", new { cwd = binding.WorkspacePath, projectId, ephemeral = false });
                var thread = result.GetProperty("thread");
                if (thread.GetProperty("projectId").GetString() != projectId) throw new InvalidOperationException("Codex did not confirm the chat's project.");
                threadId = thread.GetProperty("id").GetGuid().ToString();
                await Call("thread/name/set", new { threadId, name });
            }
            else
            {
                var moved = (await Call("thread/metadata/update", new { threadId, projectId })).GetProperty("thread");
                if (moved.GetProperty("id").GetGuid().ToString() != threadId || moved.GetProperty("projectId").GetString() != projectId)
                    throw new InvalidOperationException("Codex did not confirm the requested move.");
            }
            return new("confirmed", "Codex project chat ready.", projectId, DefaultThreadId: threadId);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or JsonException or KeyNotFoundException or FormatException or OperationCanceledException)
        {
            var detail = e is InvalidOperationException ? e.Message : "Codex setup was interrupted. Check the project and chat in Codex.";
            return new("uncertain", detail, projectId, DefaultThreadId: threadId);
        }
    }
}
