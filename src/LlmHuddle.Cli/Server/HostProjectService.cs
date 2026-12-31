using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;

namespace LlmHuddle.Cli.Server;

internal sealed record HostProjectCapability(string Host,string Label,bool Available,bool CanCreateNativeProject,bool CanBindFolder,string Detail,string? NativeActionLabel=null,
    string? Vendor=null,bool DesktopInstalled=false,bool CliInstalled=false,string? SurfaceSummary=null)
{
    public bool DesktopChatSetup => Host == "codex" && CanCreateNativeProject;
}
internal static class LocalHostDiscovery
{
    internal static bool HasCli(string command)
    {
        if (InstalledCliNativeAdapter.ResolveInstalled(command) is not null) return true;
        if (PtyManagedSessionManager.ResolveExecutable(command) is not null) return true;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (OperatingSystem.IsWindows())
        {
            foreach (var ext in new[] { ".cmd", ".exe", ".bat" })
            {
                if (!string.IsNullOrWhiteSpace(appData) && File.Exists(Path.Combine(appData, "npm", command + ext))) return true;
                if (!string.IsNullOrWhiteSpace(profile) && File.Exists(Path.Combine(profile, ".local", "bin", command + ext))) return true;
                if (command.Equals("agy", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(local) && File.Exists(Path.Combine(local, "Programs", "Antigravity", "bin", "agy" + ext))) return true;
                    if (!string.IsNullOrWhiteSpace(appData) && File.Exists(Path.Combine(appData, "Antigravity", "bin", "agy" + ext))) return true;
                }
                if (command.Equals("cursor", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(local) &&
                    File.Exists(Path.Combine(local, "Programs", "cursor", "resources", "app", "bin", "cursor" + ext))) return true;
            }
        }
        else if (!string.IsNullOrWhiteSpace(profile))
        {
            if (File.Exists(Path.Combine(profile, ".local", "bin", command)) ||
                File.Exists(Path.Combine(profile, ".npm-global", "bin", command))) return true;
        }
        return false;
    }

    internal static bool HasDesktop(string host)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var prog = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var prog86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : "unknown";
        if (host == "antigravity")
            return AntigravityDesktopLauncher.InstallationPathsFor(platform, local, prog, prog86, profile).Any(File.Exists);
        if (OperatingSystem.IsWindows())
        {
            var winApps = string.IsNullOrWhiteSpace(local) ? "" : Path.Combine(local, "Microsoft", "WindowsApps");
            var packages = string.IsNullOrWhiteSpace(local) ? "" : Path.Combine(local, "Packages");
            if (host == "codex")
            {
                if (!string.IsNullOrWhiteSpace(winApps) && (File.Exists(Path.Combine(winApps, "chatgpt-desktop.exe")) || File.Exists(Path.Combine(winApps, "Codex.exe")))) return true;
                if (!string.IsNullOrWhiteSpace(profile) && File.Exists(Path.Combine(profile, ".codex", ".codex-global-state.sqlite"))) return true;
                if (!string.IsNullOrWhiteSpace(packages) && Directory.Exists(packages) &&
                    Directory.EnumerateDirectories(packages, "OpenAI.*").Any()) return true;
            }
            if (host == "claude")
            {
                if (!string.IsNullOrWhiteSpace(winApps) && File.Exists(Path.Combine(winApps, "claude-desktop.exe"))) return true;
                if (!string.IsNullOrWhiteSpace(local) && (File.Exists(Path.Combine(local, "AnthropicClaude", "claude.exe")) ||
                    File.Exists(Path.Combine(local, "Programs", "Claude", "Claude.exe")))) return true;
                if (!string.IsNullOrWhiteSpace(packages) && Directory.Exists(packages) &&
                    Directory.EnumerateDirectories(packages, "Claude_*").Any()) return true;
            }
            if (host == "cursor")
                return !string.IsNullOrWhiteSpace(local) && File.Exists(Path.Combine(local, "Programs", "cursor", "Cursor.exe"));
            if (host == "ollama")
                return !string.IsNullOrWhiteSpace(local) && File.Exists(Path.Combine(local, "Programs", "Ollama", "ollama app.exe"));
        }
        else if (OperatingSystem.IsMacOS())
        {
            bool MacApp(string app) => Directory.Exists("/Applications/" + app) ||
                (!string.IsNullOrWhiteSpace(profile) && Directory.Exists(Path.Combine(profile, "Applications", app)));
            return host switch
            {
                "codex" => MacApp("ChatGPT.app") || MacApp("Codex.app"),
                "claude" => MacApp("Claude.app"),
                "cursor" => MacApp("Cursor.app"),
                "ollama" => MacApp("Ollama.app"),
                _ => false
            };
        }
        return false;
    }

    internal static string SurfaceLabel(bool desktop, bool cli) =>
        desktop && cli ? "Desktop & CLI" : desktop ? "Desktop app" : cli ? "CLI installed" : "Via MCP";
}
internal sealed record NativeHostProjectResult(string Status,string Detail,string? NativeProjectId=null,string? ManagedSessionId=null,string? DefaultThreadId=null);
internal interface IHostProjectAdapter
{
    HostProjectCapability Capability {get;}
    Task<NativeHostProjectResult> CreateNativeAsync(HostProjectBinding binding,string displayName,CancellationToken ct);
}
internal sealed class FolderHostProjectAdapter(string host,string label,string command,string? vendor=null):IHostProjectAdapter
{
    public HostProjectCapability Capability
    {
        get
        {
            var desktop = LocalHostDiscovery.HasDesktop(host);
            var cli = LocalHostDiscovery.HasCli(command);
            return new(host,label,desktop || cli,false,true,"Bind folder for this host.",
                Vendor:vendor,DesktopInstalled:desktop,CliInstalled:cli,SurfaceSummary:LocalHostDiscovery.SurfaceLabel(desktop,cli));
        }
    }
    public Task<NativeHostProjectResult> CreateNativeAsync(HostProjectBinding binding,string displayName,CancellationToken ct)=>throw new InvalidOperationException("This host supports a folder-backed CLI project context, not automatic desktop project creation.");
}
internal sealed class AntigravityHostProjectAdapter(IManagedSessionManager sessions, bool? installedOverride=null, AgentRegistry? agents=null, RemoteComputers? computers=null, AntigravityApp? app=null):IHostProjectAdapter
{
    /// <summary>The Antigravity project for a new chat. A project that is being created right now gets a moment to appear.</summary>
    internal static async Task<string?> ProjectForChatAsync(HostProjectStore projects, string project, string workspace, CancellationToken ct)
    {
        for (var tries = 0; ; tries++)
        {
            var binding = projects.List(project).FirstOrDefault(b => b.Host == "antigravity");
            if (binding is null || !NativeDestinationService.SameFolder(binding.WorkspacePath, workspace)) return null;
            if (binding.NativeProjectId is { } known) return known;
            if (AntigravityDesktopIndex.ProjectOf(workspace) is { } found) return found;
            if (binding is not { Kind: "native", Status: "requested" or "opened" } || DateTimeOffset.UtcNow - binding.CreatedAtUtc > TimeSpan.FromMinutes(1) || tries >= 15) return null;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    public HostProjectCapability Capability
    {
        get
        {
            var agyCli = installedOverride ?? (PtyManagedSessionManager.ResolveExecutable("agy") is not null || LocalHostDiscovery.HasCli("agy"));
            var desktop = installedOverride ?? LocalHostDiscovery.HasDesktop("antigravity");
            var available = desktop || agyCli;
            var connected = app?.Installed == true;
            return new("antigravity","Antigravity",available,agyCli||connected,true,
                desktop && !agyCli && !connected ? AntigravityApp.Missing : available ? "Works in this project folder." : "Install Antigravity.",
                "Create project and chat",Vendor:"Google",DesktopInstalled:desktop,CliInstalled:agyCli,
                SurfaceSummary:LocalHostDiscovery.SurfaceLabel(desktop,agyCli));
        }
    }
    public async Task<NativeHostProjectResult> CreateNativeAsync(HostProjectBinding binding,string displayName,CancellationToken ct)
    {
        if(app?.Installed==true)
        {
            app.AddProject(binding.ProjectId,binding.WorkspacePath);
            return binding.Kind=="existing"?new("confirmed","Antigravity chat linked.",DefaultThreadId:binding.SelectedThreadId):
                new("opened","Antigravity adds the project by itself. Its chat appears with your first message.");
        }
        var name="Antigravity project · "+displayName;if(name.Length>100)name=name[..100];
        var existing = binding.Kind == "existing";
        var purpose = existing ? NativeManagedLaunch.AntigravityChatResume : NativeManagedLaunch.AntigravityProjectNew;
        var projectId = existing ? null : AntigravityDesktopIndex.ExistingProject(binding.WorkspacePath, displayName);
        if (projectId != null) purpose = NativeManagedLaunch.AntigravityChatNew;
        var session=await sessions.StartNativeAsync(Environment.UserName,purpose,binding.WorkspacePath,projectId ?? binding.SelectedThreadId,name,"host-project-"+binding.BindingId,ct:ct,
            agentId:agents is null?null:await TerminalAgent.ResolveAsync(agents,"antigravity",null,ct,computers));
        return new("opened",existing ? "Open the terminal to continue the selected chat." : "Antigravity CLI opened. Waiting for the default chat in Antigravity Desktop.",NativeProjectId:projectId,ManagedSessionId:session.SessionId);
    }
}
internal sealed class HostProjectService(HostProjectStore store,NativeDestinationStore folders,IEnumerable<IHostProjectAdapter> adapters,WorkspaceConfig config)
{
    internal IReadOnlyList<HostProjectCapability> Capabilities()=>adapters.Select(a=>a.Capability).ToArray();
    internal IReadOnlyList<HostProjectBinding> List(string project)=>store.List(project).Select(binding =>
    {
        if (binding is { Host: "antigravity", Kind: "native", Status: "opened", DefaultThreadId: null }
            && AntigravityDesktopIndex.FindDefault(binding) is {} match)
            return store.LinkDesktopChat(binding, match.Project, match.Chat);
        return binding;
    }).ToArray();
    internal async Task<HostProjectBinding> CreateAsync(CollaborationProject project,string host,string mode,string? workspacePath,string requestId,CancellationToken ct,bool createFolder=false,string? threadId=null)
    {
        var adapter=adapters.SingleOrDefault(a=>a.Capability.Host==host)??throw new ArgumentException("Choose a supported native host.");
        var reuse = mode is "existing" or "move";
        if (reuse)
        {
            if (host is not ("codex" or "antigravity") || (mode == "move" && host != "codex") || !Guid.TryParse(threadId, out var selected))
                throw new ArgumentException("Select a supported action and an existing chat ID.");
            threadId = selected.ToString("D");
        }
        else if (threadId is not null || (mode is not ("native" or "folder") && !(mode == "desktop" && host == "codex")))
            throw new ArgumentException("Choose a project action.");
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            workspacePath = folders.GetProjectWorkingFolder(project.ProjectId);
            // A linked chat retains its host project. Only a launch directory is needed.
            if (workspacePath is null && mode == "existing")
                workspacePath = config.ResolvedWorkspaceRoot ?? Environment.CurrentDirectory;
        }
        if(string.IsNullOrWhiteSpace(workspacePath)&&createFolder)
        {
            var slug=new string(project.Name.Select(c=>char.IsAsciiLetterOrDigit(c)?char.ToLowerInvariant(c):'-').ToArray()).Trim('-');
            if(slug.Length==0)slug="project";if(slug.Length>48)slug=slug[..48];
            workspacePath=Path.Combine(Path.GetFullPath(config.ResolvedWorkspaceRoot??Environment.CurrentDirectory),slug+"-"+project.ProjectId[..Math.Min(8,project.ProjectId.Length)]);
        }
        if(workspacePath is null||workspacePath.Length is 0 or >4096||workspacePath.Any(char.IsControl)||!Path.IsPathFullyQualified(workspacePath)||workspacePath.StartsWith("\\\\",StringComparison.Ordinal)||workspacePath.StartsWith("//",StringComparison.Ordinal))
            throw new ArgumentException("Choose an existing absolute local project folder, or first save the project's working folder.");
        workspacePath=Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspacePath));
        // Existing claims/receipts remain queryable even if the original executable or folder is offline.
        if(store.List(project.ProjectId).Any(p=>p.Host==host))return store.Begin(project.ProjectId,host,mode,workspacePath,requestId,createFolder,threadId).Binding;
        var exists=Directory.Exists(workspacePath);
        if(!exists&&(!createFolder||!Directory.Exists(Path.GetDirectoryName(workspacePath)))||OperatingSystem.IsWindows()&&new DriveInfo(Path.GetPathRoot(workspacePath)!).DriveType==DriveType.Network)
            throw new ArgumentException("Use an existing local directory, or explicitly allow creating one final folder under an existing local parent.");
        var capability=adapter.Capability;
        if(mode!="folder"&&(!capability.Available||!capability.CanCreateNativeProject))throw new InvalidOperationException(capability.Detail);
        if(mode=="folder"&&!capability.CanBindFolder)throw new InvalidOperationException(capability.Detail);
        var claim=store.Begin(project.ProjectId,host,mode,workspacePath,requestId,createFolder,threadId);if(claim.Claim is null)return claim.Binding;
        if(!exists)
        {
            try{Directory.CreateDirectory(workspacePath);}
            catch(Exception e)when(e is IOException or UnauthorizedAccessException)
            {return store.Complete(claim,"failed","The explicitly requested final project folder could not be created; no native host was launched.");}
        }
        if(mode=="folder")return store.Complete(claim,"folder-bound","Project folder linked.");
        if(mode=="desktop")return store.Complete(claim,"awaiting-chat","Open the project in Codex Desktop and send the prefilled first message.");
        return await FinishNativeAsync(project, adapter, claim, ct);
    }

    internal Task<HostProjectBinding> UpgradeCodexAsync(CollaborationProject project, CancellationToken ct)
    {
        var adapter = adapters.Single(a => a.Capability.Host == "codex");
        if (!adapter.Capability.Available) throw new InvalidOperationException("Install the Codex CLI.");
        var binding = store.List(project.ProjectId).SingleOrDefault(b => b.Host == "codex");
        if (binding is null || !Directory.Exists(binding.WorkspacePath)) throw new InvalidOperationException("Choose an existing Codex project folder.");
        if (binding.Kind == "desktop" || (binding.Kind is "native" or "move" && binding.DefaultThreadId is not null))
            return SyncDesktopAsync(binding, project.Name, adapter, ct);
        var claim = store.ClaimCodexUpgrade(project.ProjectId);
        return claim.Claim is null ? Task.FromResult(claim.Binding) : FinishNativeAsync(project, adapter, claim, ct);
    }

    private async Task<HostProjectBinding> SyncDesktopAsync(HostProjectBinding binding, string name, IHostProjectAdapter adapter, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var result = await adapter.CreateNativeAsync(binding with { Kind = "desktop" }, name, timeout.Token);
        if (result.Status != "confirmed" || result.NativeProjectId is null || result.DefaultThreadId is null)
            throw new InvalidOperationException(result.Detail);
        return store.LinkDesktopChat(binding, result.NativeProjectId, result.DefaultThreadId);
    }

    private async Task<HostProjectBinding> FinishNativeAsync(CollaborationProject project, IHostProjectAdapter adapter,
        HostProjectClaim claim, CancellationToken ct)
    {
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var result=await adapter.CreateNativeAsync(claim.Binding,project.Name,timeout.Token);
            return store.Complete(claim,result.Status,result.Detail,result.NativeProjectId,result.ManagedSessionId,result.DefaultThreadId);
        }
        catch(Exception e)when(e is IOException or InvalidOperationException or NotSupportedException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            var outcome=store.Complete(claim,"uncertain","Native project startup did not produce a confirmed result. Inspect the host before any manual retry; Huddle will not automatically create another project.");
            if(ct.IsCancellationRequested)ct.ThrowIfCancellationRequested();return outcome;
        }
    }
}
