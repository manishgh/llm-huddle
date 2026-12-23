using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed record ProjectApprovalParticipantScope(string AgentId,string Host,string WorkspacePath,string Mode,string? NativeId,bool AllowWorkspaceEdits);
public sealed record ProjectApprovalPolicy(string PolicyId,string ProjectId,int Version,bool Enabled,string OwnerUserId,
    DateTimeOffset EffectiveFromUtc,DateTimeOffset UpdatedAtUtc,IReadOnlyList<ProjectApprovalParticipantScope> Participants,long EffectiveAfterSequence=0)
{
    /// <summary>The owner allowed it for the project, so it also covers agents the owner adds later. It is set by the switch on the thread page.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] public bool WholeProject{get;init;}
}

public sealed partial class PlanningHuddleStore
{
    private static void ApprovalSchema(SqliteConnection db,SqliteTransaction tx)
    {
        using var cmd=Command(db,tx,"""
            CREATE TABLE IF NOT EXISTS project_approval_policies(project TEXT PRIMARY KEY,value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS project_approval_policy_versions(policy TEXT NOT NULL,version INTEGER NOT NULL,value TEXT NOT NULL,PRIMARY KEY(policy,version));
            CREATE TABLE IF NOT EXISTS project_approval_policy_requests(request TEXT PRIMARY KEY,project TEXT NOT NULL,fingerprint TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS project_automatic_approvals(huddle TEXT NOT NULL,revision INTEGER NOT NULL,policy TEXT NOT NULL,version INTEGER NOT NULL,PRIMARY KEY(huddle,revision));
            """);cmd.ExecuteNonQuery();
    }
    private static ProjectApprovalPolicy? Policy(SqliteConnection db,SqliteTransaction tx,string project)
    {using var cmd=Command(db,tx,"SELECT value FROM project_approval_policies WHERE project=$p",("$p",project));return cmd.ExecuteScalar() is string json?JsonSerializer.Deserialize<ProjectApprovalPolicy>(json):null;}
    public ProjectApprovalPolicy? GetApprovalPolicy(string project)=>Transaction((db,tx)=>{ApprovalSchema(db,tx);return Policy(db,tx,project);});
    public IReadOnlyList<ProjectApprovalPolicy> EnabledApprovalPolicies(string? afterProject=null,int limit=128)=>Transaction<IReadOnlyList<ProjectApprovalPolicy>>((db,tx)=>
    {
        ApprovalSchema(db,tx);using var cmd=Command(db,tx,"SELECT value FROM project_approval_policies WHERE json_extract(value,'$.Enabled')=1 AND project>$after ORDER BY project LIMIT $limit",("$after",afterProject??""),("$limit",Math.Clamp(limit,1,128)));
        using var r=cmd.ExecuteReader();var result=new List<ProjectApprovalPolicy>();while(r.Read())result.Add(JsonSerializer.Deserialize<ProjectApprovalPolicy>(r.GetString(0))!);return result;
    });
    public ProjectApprovalPolicy SetApprovalPolicy(string project,string owner,int expectedVersion,bool enabled,
        IReadOnlyList<ProjectApprovalParticipantScope>? participants,string requestId,bool wholeProject=false)
    {
        Text(project,256);Text(owner,256);Text(requestId,256);if(expectedVersion<0)throw new ArgumentException("A current policy version is required.");
        var minimum=wholeProject?1:MinParticipants;var scopes=participants is null?null:NormalizeApprovalScopes(participants,minimum);
        return Transaction((db,tx)=>
        {
            ApprovalSchema(db,tx);var current=Policy(db,tx,project);
            var fingerprint=Hash(wholeProject?Json(new{project,owner,expectedVersion,enabled,scopes,wholeProject}):Json(new{project,owner,expectedVersion,enabled,scopes}));
            using(var request=Command(db,tx,"SELECT project,fingerprint FROM project_approval_policy_requests WHERE request=$r",("$r",requestId)))
            using(var r=request.ExecuteReader())if(r.Read())
            {if(r.GetString(0)!=project||r.GetString(1)!=fingerprint)throw new InvalidOperationException("Policy request ID was used with different consent terms.");return current??throw new InvalidOperationException("Policy no longer exists.");}
            if((current?.Version??0)!=expectedVersion)throw new InvalidOperationException("The standing policy changed; review its current version before saving.");
            var selected=scopes??current?.Participants??[];
            if(enabled&&selected.Count<minimum||selected.Count>MaxParticipants)throw new ArgumentException("Choose between two and eight participants and native scopes to authorize.");
            if(current is not null&&current.OwnerUserId!=owner)throw new InvalidOperationException("This standing policy belongs to another local owner.");
            if(current is not null)RevokePolicyApprovals(db,tx,current,"The owner changed or revoked the standing approval policy. Fresh manual approval is required.");
            using var cutoff=Command(db,tx,"SELECT coalesce(max(sequence),0) FROM planning_huddle_events");var sequence=Convert.ToInt64(cutoff.ExecuteScalar());
            var now=_clock.GetUtcNow();var policy=new ProjectApprovalPolicy(current?.PolicyId??NewId(),project,checked(expectedVersion+1),enabled,owner,now,now,selected,sequence){WholeProject=wholeProject};
            using var save=Command(db,tx,"""
                INSERT INTO project_approval_policies VALUES($p,$v) ON CONFLICT(project) DO UPDATE SET value=$v;
                INSERT INTO project_approval_policy_versions VALUES($id,$version,$v);
                INSERT INTO project_approval_policy_requests VALUES($r,$p,$fingerprint);
                """,("$p",project),("$v",JsonSerializer.Serialize(policy)),("$id",policy.PolicyId),("$version",policy.Version),("$r",requestId),("$fingerprint",fingerprint));save.ExecuteNonQuery();return policy;
        });
    }
    private static IReadOnlyList<ProjectApprovalParticipantScope> NormalizeApprovalScopes(IReadOnlyList<ProjectApprovalParticipantScope> scopes,int minimum=MinParticipants)
    {
        if(scopes.Count<minimum||scopes.Count>MaxParticipants)throw new ArgumentException("Choose between two and eight distinct participants.");
        var normalized=scopes.Select(p=>
        {
            var agent=Agent(p.AgentId);Text(p.Host,64);
            if(p.Mode is not ("new" or "existing")||!Path.IsPathFullyQualified(p.WorkspacePath))throw new ArgumentException("Each participant needs an exact host, absolute folder and destination mode.");
            var id=p.Mode=="existing"?(Guid.TryParse(p.NativeId,out var uuid)?uuid.ToString("D"):throw new ArgumentException("An existing conversation UUID is required.")):p.NativeId is null?null:throw new ArgumentException("New conversation scopes cannot claim an existing ID.");
            return p with{AgentId=agent,WorkspacePath=Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.WorkspacePath)),NativeId=id};
        }).OrderBy(p=>p.AgentId,StringComparer.Ordinal).ToArray();
        if(normalized.Select(p=>p.AgentId).Distinct(StringComparer.Ordinal).Count()!=normalized.Length)throw new ArgumentException("Participant IDs must be distinct.");return normalized;
    }
    public static bool WithinApprovalScope(ProjectApprovalParticipantScope scope,NativeDestination destination)=>
        scope.AgentId==destination.AgentId&&scope.Host==destination.Host&&scope.Mode==destination.Mode&&
        scope.WorkspacePath.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination.WorkspacePath)),OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)&&
        (!destination.AllowWorkspaceEdits||scope.AllowWorkspaceEdits)&&(scope.Mode=="new"||Guid.TryParse(scope.NativeId,out var expected)&&Guid.TryParse(destination.NativeId,out var actual)&&expected==actual);
    // A plan in a chat thread may need only some of the approved agents. A work thread needs exactly the approved team.
    private static IReadOnlyList<ProjectApprovalParticipantScope> ScopesFor(PlanningHuddle h,ProjectApprovalPolicy policy)=>
        h.ParentId is null?policy.Participants:policy.Participants.Where(s=>h.Participants.Any(p=>p.AgentId==s.AgentId)).ToArray();
    private static bool SameApprovalParticipants(PlanningHuddle h,ProjectApprovalPolicy policy)=>h.Participants.Select(p=>p.AgentId).Order(StringComparer.Ordinal).SequenceEqual(ScopesFor(h,policy).Select(p=>p.AgentId).Order(StringComparer.Ordinal));
    private bool MovedWithoutManualApproval(SqliteConnection db,SqliteTransaction tx,PlanningHuddle h)
    {
        var events=Conversation(db,tx,h).Events;var move=events.LastOrDefault(e=>e.Kind=="huddle.project_moved");
        return move is not null&&!events.Any(e=>e.Sequence>move.Sequence&&e.Kind=="work.approved"&&e.ActorKind==PlanningActorKind.Owner&&ManualApprovalSource(e.DataJson));
    }
    private static bool ManualApprovalSource(string? json)
    {
        try{using var data=JsonDocument.Parse(json??"null");return data.RootElement.ValueKind==JsonValueKind.Object&&
            (!data.RootElement.TryGetProperty("approvalSource",out var source)||source.ValueKind==JsonValueKind.String&&source.GetString()=="manual-owner");}
        catch(JsonException){return false;}
    }
    public PlanningHuddle? ApproveUnderPolicy(string project,string huddleId,int revision,string policyId,int policyVersion,IReadOnlyList<NativeDestination> routing,IReadOnlyList<NativeDestination>? currentDefaults=null)=>Transaction((db,tx)=>
    {
        ApprovalSchema(db,tx);var policy=Policy(db,tx,project);var h=Owner(db,tx,project,huddleId);
        if(policy is not {Enabled:true}||policy.PolicyId!=policyId||policy.Version!=policyVersion||policy.OwnerUserId!=Environment.UserName||h.Revision!=revision||
            h.State is not (PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested)||h.PlanningExpiresAtUtc<=_clock.GetUtcNow()||!h.AllAccepted||h.RequireManualApproval||h.RequiresFreshApproval||MovedWithoutManualApproval(db,tx,h)||
            h.CreatedAtUtc<=policy.EffectiveFromUtc||Conversation(db,tx,h).Events.FirstOrDefault(e=>e.Kind=="huddle.created") is not {} creation||creation.Sequence<=policy.EffectiveAfterSequence||!SameApprovalParticipants(h,policy)||routing.Count!=h.Participants.Count||
            !ScopesFor(h,policy).All(scope=>routing.Any(d=>WithinApprovalScope(scope,d)))||currentDefaults is not null&&!ScopesFor(h,policy).All(scope=>currentDefaults.Any(d=>WithinApprovalScope(scope,d))))return null;
        h=h with{State=PlanningHuddleState.Approved,UpdatedAtUtc=_clock.GetUtcNow()};Save(db,tx,h);
        using var terms=JsonDocument.Parse(PlanData(h));var payload=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(terms.RootElement.GetRawText())!;
        payload["approvalSource"]=JsonSerializer.SerializeToElement("project-standing-policy");payload["policyId"]=JsonSerializer.SerializeToElement(policy.PolicyId);payload["policyVersion"]=JsonSerializer.SerializeToElement(policy.Version);
        h=Event(db,tx,h,PlanningActorKind.Owner,policy.OwnerUserId,"work.approved",null,Json(payload));
        using var remember=Command(db,tx,"INSERT INTO project_automatic_approvals VALUES($h,$r,$p,$v)",("$h",h.HuddleId),("$r",h.Revision),("$p",policy.PolicyId),("$v",policy.Version));remember.ExecuteNonQuery();return h;
    });
    /// <summary>Adds agents that the owner put into the project after switching automatic approval on. Work that was approved before goes on.</summary>
    public void ExtendApprovalPolicy(string project,string owner,IReadOnlyList<ProjectApprovalParticipantScope> added)=>Transaction((db,tx)=>
    {
        ApprovalSchema(db,tx);
        if(Policy(db,tx,project) is not {Enabled:true,WholeProject:true} current||current.OwnerUserId!=owner)return false;
        var missing=added.Where(s=>current.Participants.All(p=>p.AgentId!=s.AgentId)).ToArray();
        if(missing.Length==0||current.Participants.Count+missing.Length>MaxParticipants)return false;
        var policy=current with{Version=checked(current.Version+1),UpdatedAtUtc=_clock.GetUtcNow(),Participants=NormalizeApprovalScopes([..current.Participants,..missing],1)};
        using var save=Command(db,tx,"""
            UPDATE project_approval_policies SET value=$v WHERE project=$p;
            INSERT INTO project_approval_policy_versions VALUES($id,$version,$v);
            UPDATE project_automatic_approvals SET version=$version WHERE policy=$id AND version=$old;
            """,("$p",project),("$v",JsonSerializer.Serialize(policy)),("$id",policy.PolicyId),("$version",policy.Version),("$old",current.Version));save.ExecuteNonQuery();return true;
    });
    private static (string Id,int Version)? AutomaticApproval(SqliteConnection db,SqliteTransaction tx,PlanningHuddle h)
    {
        using var cmd=Command(db,tx,"SELECT policy,version FROM project_automatic_approvals WHERE huddle=$h AND revision=$r",("$h",h.HuddleId),("$r",h.Revision));using var reader=cmd.ExecuteReader();return reader.Read()?(reader.GetString(0),reader.GetInt32(1)):null;
    }
    private void RevokePolicyApprovals(SqliteConnection db,SqliteTransaction tx,ProjectApprovalPolicy policy,string reason)
    {
        // A finished plan in a thread stays as it is. Nothing more may start under the withdrawn permission, and planning it again would only cost turns.
        foreach(var h in All(db,tx).Where(h=>h.ProjectId==policy.ProjectId&&h.WorkAuthorized&&!(h.ParentId is not null&&EveryoneReported(db,tx,h))))
            if(AutomaticApproval(db,tx,h) is {} grant&&grant.Id==policy.PolicyId&&grant.Version==policy.Version)InvalidateAutomatic(db,tx,h,reason);
    }
    private bool EveryoneReported(SqliteConnection db,SqliteTransaction tx,PlanningHuddle h)
    {
        var reported=Conversation(db,tx,h).Events.Where(e=>e.Kind=="work.native_reply"&&e.Revision==h.Revision).Select(e=>e.ActorId).ToHashSet(StringComparer.Ordinal);
        return h.Participants.All(p=>reported.Contains(p.AgentId));
    }
    private void InvalidateAutomatic(SqliteConnection db,SqliteTransaction tx,PlanningHuddle h,string reason)
    {
        h=NewRevision(h) with{State=PlanningHuddleState.ChangesRequested,RequiresFreshApproval=true,OwnerFeedback=reason,PlanningExpiresAtUtc=_clock.GetUtcNow().Add(_planningTtl)};
        Save(db,tx,h);Event(db,tx,h,PlanningActorKind.Owner,Environment.UserName,"policy.approval_revoked",reason,null);
    }
    public void InvalidateAutomaticApprovalForRoute(string project,string huddleId,NativeDestination route)=>Transaction((db,tx)=>
    {
        ApprovalSchema(db,tx);var h=Expire(db,tx,Owner(db,tx,project,huddleId));RequireOpen(h);
        if(!h.WorkAuthorized||AutomaticApproval(db,tx,h) is null)return false;
        var policy=Policy(db,tx,project);
        if(policy is not {Enabled:true}||!policy.Participants.Any(s=>WithinApprovalScope(s,route)))InvalidateAutomatic(db,tx,h,"A work destination moved outside its standing approval scope. Fresh manual approval is required.");return true;
    });
    public void InvalidateAutomaticApprovalsForProjectDefault(string project,string agent,NativeDestination? value)=>Transaction((db,tx)=>
    {
        ApprovalSchema(db,tx);var policy=Policy(db,tx,project);if(policy is null)return false;
        var scope=policy.Participants.FirstOrDefault(p=>p.AgentId==agent);if(scope is null||value is not null&&WithinApprovalScope(scope,value))return false;
        RevokePolicyApprovals(db,tx,policy,"A reusable work destination was revoked or moved outside the standing policy. Fresh manual approval is required.");return true;
    });
    public bool HasAutomaticApproval(string huddle,int revision)=>Transaction((db,tx)=>
    {ApprovalSchema(db,tx);using var cmd=Command(db,tx,"SELECT count(*) FROM project_automatic_approvals WHERE huddle=$h AND revision=$r",("$h",huddle),("$r",revision));return Convert.ToInt64(cmd.ExecuteScalar())>0;});
    public T WithAuthorizedWorkStart<T>(string project,string huddleId,int revision,NativeDestination route,Func<T> start,IReadOnlyList<NativeDestination>? currentDefaults=null)
    {
        // Never wrap process startup in Transaction's retry helper: an uncertain commit
        // after starting a host must not start a second native process.
        using var db=Open();using var tx=db.BeginTransaction(deferred:false);
        ApprovalSchema(db,tx);var h=Owner(db,tx,project,huddleId);Revision(h,revision);
        if(!h.WorkAuthorized)throw new InvalidOperationException("This revision is no longer authorized for work.");
        if(AutomaticApproval(db,tx,h) is {} grant)
        {
            var policy=Policy(db,tx,project);
            if(policy is not {Enabled:true}||policy.PolicyId!=grant.Id||policy.Version!=grant.Version||policy.OwnerUserId!=Environment.UserName||h.RequiresFreshApproval||
                !SameApprovalParticipants(h,policy)||!policy.Participants.Any(s=>WithinApprovalScope(s,route))||currentDefaults is not null&&!ScopesFor(h,policy).All(scope=>currentDefaults.Any(d=>WithinApprovalScope(scope,d))))throw new InvalidOperationException("Standing approval is no longer valid for this work destination.");
        }
        var result=start();tx.Commit();return result;
    }
}
