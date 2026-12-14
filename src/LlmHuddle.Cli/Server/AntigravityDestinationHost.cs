using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Cli.Server;

internal sealed class AntigravityDestinationHost : INativeHostAdapter
{
    private readonly string _connection;
    private readonly string _file;
    private readonly TimeProvider _clock;
    private readonly string _planningFile;
    internal AntigravityDestinationHost(string root,TimeProvider? clock=null)
    {
        var directory=Path.Combine(Path.GetFullPath(root),".llm-huddle","native-hosts");
        var file=Path.Combine(directory,"antigravity.db");
        _file=file;
        _planningFile=Path.Combine(Path.GetFullPath(root),".llm-huddle","planning.db");
        _connection=new SqliteConnectionStringBuilder {DataSource=file,Mode=SqliteOpenMode.ReadWrite,Pooling=false,DefaultTimeout=5}.ToString();
        _clock=clock??TimeProvider.System;
    }
    private void InitializePresence()
    {
        var directory=Path.GetDirectoryName(_file)!;
        if(!Directory.Exists(directory)&&!ChatHookTicketStore.EnsurePrivateDirectory(directory,true))throw new IOException("Private native host storage unavailable.");
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder {DataSource=_file,Pooling=false,DefaultTimeout=5}.ToString());db.Open();using var cmd=db.CreateCommand();cmd.CommandText="""
            CREATE TABLE IF NOT EXISTS antigravity_destination_hosts(
            project TEXT NOT NULL,huddle TEXT NOT NULL,agent TEXT NOT NULL,workspace TEXT NOT NULL,
            native_id TEXT NOT NULL,allow_new INTEGER NOT NULL,expires INTEGER NOT NULL,
            PRIMARY KEY(project,huddle,agent));
            """;cmd.ExecuteNonQuery();
        if(!OperatingSystem.IsWindows())File.SetUnixFileMode(_file,UnixFileMode.UserRead|UnixFileMode.UserWrite);
    }
    public ModelFamily Family=>ModelFamily.Gemini;
    public NativeHostInfo Info
    {
        get
        {
            if(!File.Exists(_file))return new("antigravity","Antigravity",false,false,false,"Configure an Antigravity sidecar with --native-workspace and a project binding.");
            using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT count(*),coalesce(max(allow_new),0) FROM antigravity_destination_hosts WHERE expires>$now";
            cmd.Parameters.AddWithValue("$now",_clock.GetUtcNow().ToUnixTimeSeconds());using var r=cmd.ExecuteReader();r.Read();
            var available=r.GetInt64(0)>0;
            return new("antigravity","Antigravity",available,available&&r.GetInt64(1)>0,available,
                available?"Approved work goes to the selected chat. Folder edits also require permission in Antigravity.":"Start Antigravity and its Huddle work bridge.",available);
        }
    }
    internal void Heartbeat(string project,string huddle,string agent,string workspace,string nativeId,bool allowNew)
        =>WriteHeartbeat(project,huddle,agent,workspace,nativeId,allowNew,false);
    internal void LinkedHeartbeat(string project,string agent,string workspace,string nativeId)
        =>WriteHeartbeat(project,"linked",agent,workspace,nativeId,false,true);
    private void WriteHeartbeat(string project,string huddle,string agent,string workspace,string nativeId,bool allowNew,bool linked)
    {
        if(string.IsNullOrWhiteSpace(project)||(!linked&&huddle!=""&&!Guid.TryParseExact(huddle,"N",out _))||string.IsNullOrWhiteSpace(agent)||
            !Path.IsPathFullyQualified(workspace)||!Directory.Exists(workspace))throw new ArgumentException("Explicit native binding required.");
        nativeId=AntigravityPlanningWake.ValidateId(nativeId);workspace=Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        InitializePresence();
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="""
            INSERT INTO antigravity_destination_hosts VALUES($p,$h,$a,$w,$id,$new,$expiry)
            ON CONFLICT(project,huddle,agent) DO UPDATE SET workspace=$w,native_id=$id,allow_new=$new,expires=$expiry;
            """;
        cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$h",huddle);cmd.Parameters.AddWithValue("$a",agent);
        cmd.Parameters.AddWithValue("$w",workspace);cmd.Parameters.AddWithValue("$id",nativeId);cmd.Parameters.AddWithValue("$new",allowNew?1:0);
        cmd.Parameters.AddWithValue("$expiry",_clock.GetUtcNow().AddSeconds(75).ToUnixTimeSeconds());cmd.ExecuteNonQuery();
    }
    internal void ValidateBinding(string project,string huddle,string agent,string mode,string? nativeId,string workspace,bool requireProjectBinding=false)
    {
        if(!File.Exists(_file))throw new InvalidOperationException("No fresh Antigravity sidecar is listening.");
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT workspace,native_id,allow_new FROM antigravity_destination_hosts WHERE project=$p AND (huddle=$h OR huddle IN ('','linked')) AND ($broad=0 OR huddle IN ('','linked')) AND agent=$a AND expires>$now ORDER BY CASE WHEN huddle=$h THEN 0 WHEN huddle='' THEN 1 ELSE 2 END LIMIT 1";
        cmd.Parameters.AddWithValue("$broad",requireProjectBinding?1:0);
        cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$h",huddle);cmd.Parameters.AddWithValue("$a",agent);cmd.Parameters.AddWithValue("$now",_clock.GetUtcNow().ToUnixTimeSeconds());
        using var r=cmd.ExecuteReader();
        if(!r.Read()||!NativeDestinationService.SameFolder(r.GetString(0),workspace)||
            (mode=="new"?r.GetInt64(2)!=1 || nativeId is not null:mode!="existing"||nativeId is null||!SameId(r.GetString(1),nativeId)))
            throw new InvalidOperationException("No fresh Antigravity sidecar matches this exact project, huddle, agent, native chat and workspace binding.");
    }
    public bool VerifyExisting(string nativeId,string workspace)
    {
        if(!File.Exists(_file))return false;
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT workspace,native_id FROM antigravity_destination_hosts WHERE expires>$now";
        cmd.Parameters.AddWithValue("$now",_clock.GetUtcNow().ToUnixTimeSeconds());using var r=cmd.ExecuteReader();
        while(r.Read())if(SameId(r.GetString(1),nativeId)&&NativeDestinationService.SameFolder(r.GetString(0),workspace))return true;
        return false;
    }
    internal IReadOnlyList<NativeChatChoice> ListChats(string project,string huddle,string agent,string workspace)
    {
        if(!File.Exists(_file))return [];
        using var db=Open();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT workspace,native_id FROM antigravity_destination_hosts WHERE project=$p AND (huddle=$h OR huddle IN ('','linked')) AND agent=$a AND expires>$now ORDER BY CASE WHEN huddle=$h THEN 0 WHEN huddle='' THEN 1 ELSE 2 END LIMIT 1";
        cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$h",huddle);cmd.Parameters.AddWithValue("$a",agent);cmd.Parameters.AddWithValue("$now",_clock.GetUtcNow().ToUnixTimeSeconds());
        using var r=cmd.ExecuteReader();
        return r.Read()&&NativeDestinationService.SameFolder(r.GetString(0),workspace)
            ? [new(r.GetString(1),"Bound Antigravity conversation")]:[];
    }
    public Task<NativeDispatchResult> DispatchAsync(NativeDispatchScope scope,NativeDestination destination,string instruction,CancellationToken ct)=>
        Task.FromResult(new NativeDispatchResult(false,null,"Dispatch is performed only inside the explicitly bound Antigravity sidecar."));

    internal async Task<bool> ProcessOnceAsync(string project,string huddle,string agent,string workspace,
        NativeDestinationStore destinations,Func<CancellationToken,Task<PlanningHuddleConversation>> read,
        Func<NativeDispatchScope,NativeDestination,string,CancellationToken,Task<NativeDispatchResult>> dispatch,CancellationToken ct,
        Func<NativeDestination,bool>? bindingIsCurrent=null)
    {
        var destination=destinations.List(project,huddle).SingleOrDefault(d=>d.AgentId==agent);
        if(destination is null||destination.Host!="antigravity"||bindingIsCurrent?.Invoke(destination)==false)return false;
        if(!NativeDestinationService.SameFolder(destination.WorkspacePath,workspace))return false;
        // An accepted creation with no confirmed ID is terminal: never guess a chat or create another.
        if(destination.Mode=="new" && destination.DispatchedRevision is not null && destination.NativeId is null)return false;
        try{ValidateBinding(project,huddle,agent,destination.Mode,destination.Mode=="new"?null:destination.NativeId,workspace);}
        catch(InvalidOperationException){return false;}
        bool Eligible(PlanningHuddle p)=>p.ProjectId==project&&p.HuddleId==huddle&&p.WorkAuthorized&&p.AllAccepted&&
            p.Participants.Any(member=>member.AgentId==agent&&member.AcceptedRevision==p.Revision);
        var current=await read(ct);if(!Eligible(current.Huddle))return false;
        var revision=current.Huddle.Revision;
        if(destination.DispatchedRevision==revision)
        {
            if(destination.Status!="completed"||destination.NativeId is null)return false;
            if(PlanningHuddleStore.LatestTargetedFollowUp(current,agent) is not {} followUp||
               followUp.TargetSequence<=destinations.LastFollowUpSequence(project,huddle,agent,revision))return false;
            if(destinations.ClaimFollowUp(project,huddle,agent,revision,followUp.TargetSequence,destination) is not {} followClaim)return false;
            try
            {
                var latest=await read(ct);
                if(!Eligible(latest.Huddle)||latest.Huddle.Revision!=revision||bindingIsCurrent?.Invoke(destination)==false)
                {destinations.CompleteFollowUp(project,huddle,agent,revision,followUp.TargetSequence,followClaim,"cancelled","Approval changed before follow-up dispatch; no native turn started.");return false;}
                ValidateBinding(project,huddle,agent,"existing",destination.NativeId,workspace);
                var effective=destination with {Mode="existing"};
                var instruction=AntigravityPlanningWake.FollowUpInvitation(huddle,revision,agent,followUp.TargetSequence,followUp.DeltaFromSequence)+
                    " Act only as participant "+agent+". Your selected project folder is "+JsonSerializer.Serialize(destination.WorkspacePath)+".";
                Task<NativeDispatchResult> StartFollowUp()=>dispatch(new(project,huddle,agent,revision),effective,instruction,ct);
                var automatic=latest.Events.Any(e=>e.Revision==revision&&e.Kind=="work.approved"&&StandingApproval(e.DataJson));
                var authority=File.Exists(_planningFile)?new PlanningHuddleStore(_planningFile):null;
                if(automatic&&(authority is null||!authority.HasAutomaticApproval(huddle,revision)))throw new InvalidOperationException("Standing approval authority is unavailable; no native call was started.");
                Task<NativeDispatchResult> pendingFollowUp;
                if(automatic||authority?.HasAutomaticApproval(huddle,revision)==true)
                    pendingFollowUp=destinations.WithApprovalRouting(latest.Huddle,(routing,curr)=>
                    {
                        if(!routing.Any(d=>d.AgentId==destination.AgentId&&d.Host==destination.Host&&d.AllowWorkspaceEdits==destination.AllowWorkspaceEdits&&NativeDestinationService.SameFolder(d.WorkspacePath,destination.WorkspacePath)))
                            throw new InvalidOperationException("Destination changed before standing-policy follow-up dispatch.");
                        return authority!.WithAuthorizedWorkStart(project,huddle,revision,destination,StartFollowUp,curr);
                    });
                else pendingFollowUp=StartFollowUp();
                var followResult=await pendingFollowUp;
                destinations.CompleteFollowUp(project,huddle,agent,revision,followUp.TargetSequence,followClaim,followResult.Success?"completed":"uncertain",followResult.Detail,destination.NativeId);
                return followResult.Success;
            }
            catch(Exception ex) when(ex is IOException or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception)
            {destinations.CompleteFollowUp(project,huddle,agent,revision,followUp.TargetSequence,followClaim,"uncertain","Native follow-up dispatch could not be confirmed; inspect the host.");if(ex is OperationCanceledException)throw;return false;}
        }
        if(destinations.Claim(project,huddle,agent,revision,destination) is not {} claim)return false;
        try
        {
            var latest=await read(ct);
            if(!Eligible(latest.Huddle)||latest.Huddle.Revision!=revision||bindingIsCurrent?.Invoke(destination)==false)
            {destinations.Complete(project,huddle,agent,revision,claim,"cancelled","Approval changed before dispatch; no native turn started.");return false;}
            ValidateBinding(project,huddle,agent,destination.Mode,destination.Mode=="new"?null:destination.NativeId,workspace);
            var effective=destination.Mode=="new"&&destination.NativeId is not null?destination with {Mode="existing"}:destination;
            var instruction=
                AntigravityPlanningWake.ApprovalInvitation(huddle,revision)+" Act only as participant "+agent+
                ". Your selected project folder is "+JsonSerializer.Serialize(destination.WorkspacePath)+". "+
                (destination.AllowWorkspaceEdits?"The owner approved edits only inside that folder. Use existing native permissions; report a blocked edit in this huddle.":
                "This is a read-only assignment. Do not edit files. Post your findings in this huddle.");
            Task<NativeDispatchResult> Start()=>dispatch(new(project,huddle,agent,revision),effective,instruction,ct);
            var automatic=latest.Events.Any(e=>e.Revision==revision&&e.Kind=="work.approved"&&StandingApproval(e.DataJson));
            var authority=File.Exists(_planningFile)?new PlanningHuddleStore(_planningFile):null;
            if(automatic&&(authority is null||!authority.HasAutomaticApproval(huddle,revision)))throw new InvalidOperationException("Standing approval authority is unavailable; no native call was started.");
            Task<NativeDispatchResult> pending;
            if(automatic||authority?.HasAutomaticApproval(huddle,revision)==true)
                pending=destinations.WithApprovalRouting(latest.Huddle,(routing,current)=>
                {
                    if(!routing.Any(d=>NativeDestinationStore.SameWorkDestination(d,destination)))throw new InvalidOperationException("Destination changed before standing-policy dispatch.");
                    return authority!.WithAuthorizedWorkStart(project,huddle,revision,destination,Start,current);
                });
            else pending=Start();
            var result=await pending;
            destinations.Complete(project,huddle,agent,revision,claim,result.Success?"completed":"uncertain",result.Detail,result.NativeId);
            return result.Success;
        }
        catch(Exception ex) when(ex is IOException or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {destinations.Complete(project,huddle,agent,revision,claim,"uncertain","Native dispatch could not be confirmed; inspect the host. No automatic retry.");if(ex is OperationCanceledException)throw;return false;}
    }
    private static bool StandingApproval(string? json)
    {
        try{using var data=JsonDocument.Parse(json??"null");return data.RootElement.ValueKind==JsonValueKind.Object&&data.RootElement.TryGetProperty("approvalSource",out var source)&&source.GetString()=="project-standing-policy";}
        catch(JsonException){return false;}
    }
    internal static IReadOnlyList<string> Arguments(NativeDestination destination,string instruction,string title="Huddle approved milestone") => destination.Mode=="new"
        ? ["new-conversation","--title="+title,instruction]
        : ["send-message",AntigravityPlanningWake.ValidateId(destination.NativeId??""),instruction];

    internal static async Task<NativeDispatchResult> SendAsync(AntigravityPlanningWake.AgentApiCommand command,
        NativeDestination destination,string instruction,CancellationToken ct,string title="Huddle approved milestone")
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var start=new ProcessStartInfo(command.Executable){WorkingDirectory=destination.WorkspacePath,UseShellExecute=false,
            CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true}.WithUtf8Streams();
        foreach(var arg in command.PrefixArguments.Concat(Arguments(destination,instruction,title)))start.ArgumentList.Add(arg);
        foreach(var key in start.Environment.Keys.Where(k=>k.StartsWith("LLM_HUDDLE_",StringComparison.OrdinalIgnoreCase)||k.EndsWith("_API_KEY",StringComparison.OrdinalIgnoreCase)||k is "NODE_OPTIONS" or "BASH_ENV" or "ENV").ToArray())start.Environment.Remove(key);
        using var process=Process.Start(start)??throw new IOException("Native host unavailable.");process.StandardInput.Close();
        async Task<string> Drain(StreamReader stream,bool retain)
        {var buffer=new char[4096];var text=new StringBuilder();int count;while((count=await stream.ReadAsync(buffer,timeout.Token))>0)if(retain&&text.Length<16384)text.Append(buffer,0,Math.Min(count,16384-text.Length));return text.ToString();}
        var output=Drain(process.StandardOutput,true);var errors=Drain(process.StandardError,false);
        try
        {
            await process.WaitForExitAsync(timeout.Token);var text=await output;await errors;
            if(process.ExitCode!=0)return new(false,null,"Native host did not confirm dispatch. Inspect the host; no automatic retry.");
            if(destination.Mode=="existing")return new(true,destination.NativeId,"Instruction delivered to the selected existing native chat.");
            var id=ReturnedId(text);
            return new(true,id,id is null?"Native host accepted creation without a confirmed chat ID. Inspect Antigravity; no duplicate creation will be attempted.":"Native host confirmed the new chat ID.");
        }
        catch{try{if(!process.HasExited)process.Kill(true);}catch(InvalidOperationException){}throw;}
    }
    internal static string? ReturnedId(string output)
    {
        var text=output.Trim();if(Guid.TryParseExact(text,"D",out var id)||Guid.TryParseExact(text,"N",out id))return id.ToString("D");
        try
        {
            using var json=JsonDocument.Parse(text);
            if(json.RootElement.ValueKind!=JsonValueKind.Object)return null;
            foreach(var name in new[]{"conversationId","conversation_id"})
                if(json.RootElement.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String&&Guid.TryParse(value.GetString(),out id))return id.ToString("D");
        }
        catch(JsonException){}return null;
    }
    private static bool SameId(string a,string b)=>Guid.TryParse(a,out var left)&&Guid.TryParse(b,out var right)&&left==right;
    private SqliteConnection Open(){var db=new SqliteConnection(_connection);db.Open();return db;}
}
