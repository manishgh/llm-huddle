using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.ManagedSessions;

namespace LlmHuddle.Cli.Server;

internal sealed record HostProjectCapability(string Host,string Label,bool Available,bool CanCreateNativeProject,bool CanBindFolder,string Detail,string? NativeActionLabel=null);
internal sealed record NativeHostProjectResult(string Status,string Detail,string? NativeProjectId=null,string? ManagedSessionId=null);
internal interface IHostProjectAdapter
{
    HostProjectCapability Capability {get;}
    Task<NativeHostProjectResult> CreateNativeAsync(HostProjectBinding binding,string displayName,CancellationToken ct);
}
internal sealed class FolderHostProjectAdapter(string host,string label,string command):IHostProjectAdapter
{
    public HostProjectCapability Capability=>new(host,label,InstalledCliNativeAdapter.ResolveInstalled(command) is not null,false,true,
        "Folder-backed native CLI context: configure an existing project folder here; it opens only when you explicitly start a chat. No desktop project object or conversation is created by binding the folder.");
    public Task<NativeHostProjectResult> CreateNativeAsync(HostProjectBinding binding,string displayName,CancellationToken ct)=>throw new InvalidOperationException("This host supports a folder-backed CLI project context, not automatic desktop project creation.");
}
internal sealed class AntigravityHostProjectAdapter(IManagedSessionManager sessions,bool? installedOverride=null):IHostProjectAdapter
{
    public HostProjectCapability Capability
    {
        get{var installed=installedOverride??(PtyManagedSessionManager.ResolveExecutable("agy") is not null);return new("antigravity","Antigravity",installed,installed,true,
            installed?"Native project startup uses installed agy --new-project in a managed interactive terminal, with no prompt or model turn. A launched session is not confirmation of a native project ID.":
                "Native project startup requires the genuine installed agy CLI. No gemini or agentapi substitute is used. Folder context can be configured for later chat startup.","Open new Antigravity project");}
    }
    public async Task<NativeHostProjectResult> CreateNativeAsync(HostProjectBinding binding,string displayName,CancellationToken ct)
    {
        var name="Antigravity project · "+displayName;if(name.Length>100)name=name[..100];
        var session=await sessions.StartNativeAsync(Environment.UserName,NativeManagedLaunch.AntigravityProjectNew,binding.WorkspacePath,null,name,"host-project-"+binding.BindingId,ct:ct);
        return new("opened","Opened an agy --new-project interactive session without submitting a prompt. Finish any native startup questions in the terminal. Native project ID remains unconfirmed.",ManagedSessionId:session.SessionId);
    }
}
internal sealed class HostProjectService(HostProjectStore store,NativeDestinationStore folders,IEnumerable<IHostProjectAdapter> adapters,RelayWorkspaceConfig config)
{
    internal IReadOnlyList<HostProjectCapability> Capabilities()=>adapters.Select(a=>a.Capability).ToArray();
    internal IReadOnlyList<HostProjectBinding> List(string project)=>store.List(project);
    internal async Task<HostProjectBinding> CreateAsync(CollaborationProject project,string host,string mode,string? workspacePath,string requestId,CancellationToken ct,bool createFolder=false)
    {
        var adapter=adapters.SingleOrDefault(a=>a.Capability.Host==host)??throw new ArgumentException("Choose a supported native host.");
        if(mode is not ("native" or "folder"))throw new ArgumentException("Choose native project startup or folder binding explicitly.");
        workspacePath??=folders.GetProjectWorkingFolder(project.ProjectId);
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
        if(store.List(project.ProjectId).Any(p=>p.Host==host))return store.Begin(project.ProjectId,host,mode,workspacePath,requestId,createFolder).Binding;
        var exists=Directory.Exists(workspacePath);
        if(!exists&&(!createFolder||!Directory.Exists(Path.GetDirectoryName(workspacePath)))||OperatingSystem.IsWindows()&&new DriveInfo(Path.GetPathRoot(workspacePath)!).DriveType==DriveType.Network)
            throw new ArgumentException("Use an existing local directory, or explicitly allow creating one final folder under an existing local parent.");
        var capability=adapter.Capability;
        if(mode=="native"&&(!capability.Available||!capability.CanCreateNativeProject))throw new InvalidOperationException(capability.Detail);
        if(mode=="folder"&&!capability.CanBindFolder)throw new InvalidOperationException(capability.Detail);
        var claim=store.Begin(project.ProjectId,host,mode,workspacePath,requestId,createFolder);if(claim.Claim is null)return claim.Binding;
        if(!exists)
        {
            try{Directory.CreateDirectory(workspacePath);}
            catch(Exception e)when(e is IOException or UnauthorizedAccessException)
            {return store.Complete(claim,"failed","The explicitly requested final project folder could not be created; no native host was launched.");}
        }
        if(mode=="folder")return store.Complete(claim,"folder-bound","Existing project folder configured for this host. It opens on explicit chat start; no desktop project object, conversation, planning connection or work permission was created.");
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var result=await adapter.CreateNativeAsync(claim.Binding,project.Name,timeout.Token);
            return store.Complete(claim,result.Status,result.Detail,result.NativeProjectId,result.ManagedSessionId);
        }
        catch(Exception e)when(e is IOException or InvalidOperationException or NotSupportedException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            var outcome=store.Complete(claim,"uncertain","Native project startup did not produce a confirmed result. Inspect the host before any manual retry; Huddle will not automatically create another project.");
            if(ct.IsCancellationRequested)ct.ThrowIfCancellationRequested();return outcome;
        }
    }
}
