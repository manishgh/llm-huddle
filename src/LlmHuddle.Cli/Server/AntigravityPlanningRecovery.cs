using System.Globalization;
using System.Text.Json;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

internal sealed record RecoveredPlanningChat(string NativeId,PlanningWakeReceipt Receipt);

/// <summary>Reads only bounded regular files in the host's dedicated sidecar events directory.</summary>
internal static class AntigravityPlanningRecovery
{
    private const int MaxFiles=512,MaxFileBytes=262144,MaxTotalBytes=8388608;
    internal static RecoveredPlanningChat? Find(string runtimeData,ProjectPlanningConnection binding,string claim,
        IReadOnlyList<PlanningWakeReceipt> receipts,DateTimeOffset now,bool allowLegacy=false)
    {
        try
        {
            if(!Path.IsPathFullyQualified(runtimeData))return null;
            var data=new DirectoryInfo(Path.GetFullPath(runtimeData));
            if(!data.Name.Equals("data",OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)||data.Parent is null||!RegularAncestors(data))return null;
            var events=new DirectoryInfo(Path.Combine(data.Parent.FullName,"events"));
            if(!events.Exists||!RegularAncestors(events))return null;
            var files=events.EnumerateFiles("*.json",SearchOption.TopDirectoryOnly).Take(MaxFiles+1).ToArray();
            if(files.Length>MaxFiles)return null;
            var candidates=new List<RecoveredPlanningChat>();long total=0;
            var scoped=receipts.Where(r=>r.AgentId==binding.AgentId&&r.Mode=="antigravity"&&r.Status=="accepted"&&r.Revision>0).Take(129).ToArray();
            if(scoped.Length>128)return null;
            foreach(var file in files.OrderBy(f=>f.Name,StringComparer.Ordinal))
            {
                if(!RegularFile(file)||file.Length is <=0 or >MaxFileBytes||(total+=file.Length)>MaxTotalBytes)return null;
                using var stream=new FileStream(file.FullName,FileMode.Open,FileAccess.Read,FileShare.Read);
                if(stream.Length!=file.Length||!RegularFile(new FileInfo(file.FullName)))return null;
                using var json=JsonDocument.Parse(stream,new JsonDocumentOptions{MaxDepth=24});
                var root=json.RootElement;
                if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("payload",out var payload)||payload.ValueKind!=JsonValueKind.Object||
                    !payload.TryGetProperty("newConversation",out var created))continue;
                if(created.ValueKind!=JsonValueKind.Object||!created.TryGetProperty("prompt",out var prompt)||prompt.ValueKind!=JsonValueKind.String)return null;
                var matching=scoped.Where(r=>(allowLegacy&&prompt.GetString()==LegacyPrompt(binding.ProjectId,r.HuddleId,r.Revision))||
                    prompt.GetString()==AntigravityPlanningBridge.CreationPrompt(binding,claim,r.HuddleId,r.Revision)).ToArray();
                if(matching.Length==0)continue;
                if(!root.TryGetProperty("error",out var error)||error.ValueKind!=JsonValueKind.String||error.GetString()!=""||
                    !Milliseconds(root,"timestampMs",out var completed)||!Milliseconds(root,"commandInvocationTimestampMs",out var invoked)||
                    completed<invoked||completed>now.AddSeconds(30)||
                    !created.TryGetProperty("conversationId",out var id)||id.ValueKind!=JsonValueKind.String||
                    !(Guid.TryParseExact(id.GetString(),"D",out var uuid)||Guid.TryParseExact(id.GetString(),"N",out uuid)))return null;
                foreach(var receipt in matching.Where(r=>(completed-r.UpdatedAtUtc).Duration()<=TimeSpan.FromMinutes(2)))
                    candidates.Add(new(uuid.ToString("D"),receipt));
            }
            // Duplicate host copies of the same confirmation are harmless; distinct IDs or scopes are ambiguous.
            var unique=candidates.DistinctBy(c=>(c.NativeId,c.Receipt.HuddleId,c.Receipt.Revision,c.Receipt.RequestId)).ToArray();
            return unique.Length==1?unique[0]:null;
        }
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or OverflowException){return null;}
    }
    internal static string LegacyPrompt(string project,string huddle,int revision)=>AntigravityPlanningBridge.CreationInstruction(project)+" "+AntigravityPlanningWake.Invitation(huddle,revision);
    private static bool Milliseconds(JsonElement root,string name,out DateTimeOffset time)
    {
        time=default;if(!root.TryGetProperty(name,out var value))return false;
        long ms;
        if(value.ValueKind==JsonValueKind.String){if(!long.TryParse(value.GetString(),NumberStyles.None,CultureInfo.InvariantCulture,out ms))return false;}
        else if(value.ValueKind!=JsonValueKind.Number||!value.TryGetInt64(out ms))return false;
        try{time=DateTimeOffset.FromUnixTimeMilliseconds(ms);return true;}catch(ArgumentOutOfRangeException){return false;}
    }
    private static bool RegularAncestors(DirectoryInfo directory)
    {for(DirectoryInfo? current=directory;current is not null;current=current.Parent)if(!current.Exists||current.LinkTarget is not null||(current.Attributes&FileAttributes.ReparsePoint)!=0)return false;return true;}
    private static bool RegularFile(FileInfo file)=>file.Exists&&file.LinkTarget is null&&(file.Attributes&(FileAttributes.ReparsePoint|FileAttributes.Directory|FileAttributes.Device))==0;
}
