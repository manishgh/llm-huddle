using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

internal sealed partial class NativeDestinationService
{
    internal IReadOnlyList<NativeDestination> ProjectWorkDestinations(string project)=>destinations.ListProjectDestinations(project).Select(d=>Placed(project,d)).ToArray();
    internal async Task<IReadOnlyList<NativeChatChoice>> ProjectWorkChatsAsync(string project,string agent,string host,string workspace,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(workspace)||workspace.Length>4096||workspace.StartsWith("\\\\",StringComparison.Ordinal)||workspace.StartsWith("//",StringComparison.Ordinal)||!Path.IsPathFullyQualified(workspace)||!Directory.Exists(workspace))throw new ArgumentException("Choose an existing absolute work folder first.");
        var adapter=Adapter(project,agent,host)??throw new ArgumentException("Choose a supported host.");
        await VerifyParticipant(agent,adapter,config.ResolvedWorkspaceRoot??Environment.CurrentDirectory,ct);
        return adapter switch{InstalledCliNativeAdapter cli=>cli.ListChats(workspace),AntigravityDestinationHost ag=>ag.ListChats(project,"",agent,workspace),_=>[]};
    }
    internal void RevokeProjectWorkDestination(string project,string agent,string requestId)=>destinations.ClearProjectDefault(project,agent,requestId,()=>plans.InvalidateAutomaticApprovalsForProjectDefault(project,agent,null));
    internal async Task<NativeDestination> SetProjectWorkDestinationAsync(string project,string agent,string host,string mode,string? nativeId,string workspace,string requestId,bool allowWorkspaceEdits,CancellationToken ct,bool validateOnly=false,string? forkFrom=null)
    {
        if(string.IsNullOrWhiteSpace(agent)||agent.StartsWith("api-",StringComparison.Ordinal))throw new ArgumentException("Choose a registered native participant.");
        var adapter=Adapter(project,agent,host)??throw new ArgumentException("Choose a supported native host.");
        if(mode is not("new" or "existing"))throw new ArgumentException("Choose new or existing.");
        if(mode=="existing"&&adapter.IsRemote)throw new ArgumentException("An agent on another computer starts with a new chat.");
        if(string.IsNullOrWhiteSpace(workspace)||workspace.Length>4096||workspace.StartsWith("\\\\",StringComparison.Ordinal)||workspace.StartsWith("//",StringComparison.Ordinal)||!Path.IsPathFullyQualified(workspace)||!Directory.Exists(workspace))throw new ArgumentException("Choose an existing absolute project folder.");
        workspace=Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if(mode=="existing")nativeId=Guid.TryParse(nativeId,out var id)?id.ToString("D"):throw new ArgumentException("Choose an explicit native session UUID.");
        else if(!string.IsNullOrEmpty(nativeId))throw new ArgumentException("A new destination cannot name an existing session.");
        var value=new NativeDestination(agent,host,mode,nativeId,workspace,"project-default","Reusable work destination for future huddles in this project.",AllowWorkspaceEdits:allowWorkspaceEdits){ForkFrom=forkFrom};
        if(destinations.ReplayProjectDestination(project,value,requestId) is {} replay)return replay;
        if(!adapter.Info.Available||!(mode=="new"?adapter.Info.CanCreate:adapter.Info.CanResume))throw new InvalidOperationException(adapter.Info.Detail);
        if(allowWorkspaceEdits&&!adapter.Info.CanRequestWorkspaceEdits)throw new ArgumentException("This host does not support requesting workspace edits through Huddle.");
        await VerifyParticipant(agent,adapter,config.ResolvedWorkspaceRoot??Environment.CurrentDirectory,ct);
        if(adapter is AntigravityDestinationHost ag)ag.ValidateBinding(project,"",agent,mode,nativeId,workspace,requireProjectBinding:true);
        else if(mode=="existing"&&!adapter.VerifyExisting(nativeId!,workspace))throw new InvalidOperationException("Native session or folder could not be verified. The previous destination was retained.");
        if(validateOnly)return value;
        return destinations.SetProjectDestination(project,value,requestId,()=>plans.InvalidateAutomaticApprovalsForProjectDefault(project,agent,value));
    }
}
