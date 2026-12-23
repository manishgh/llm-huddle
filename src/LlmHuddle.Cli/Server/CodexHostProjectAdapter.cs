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

    public Task<NativeHostProjectResult> CreateNativeAsync(HostProjectBinding binding, string displayName, CancellationToken ct) =>
        CodexConnection.RunAsync(Executable ?? throw new InvalidOperationException("Install the Codex CLI."), binding.WorkspacePath,
            connection => ConfigureAsync(binding, displayName, connection), ct);

    internal static async Task<NativeHostProjectResult> ConfigureAsync(HostProjectBinding binding, string name, CodexConnection connection)
    {
        Task<JsonElement> Call(string method, object parameters) => connection.CallAsync(method, parameters);
        string? projectId = null, threadId = null;
        try
        {
            await connection.InitializeAsync();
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
                threadId = await connection.StartChatAsync(projectId, binding.WorkspacePath, name);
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
