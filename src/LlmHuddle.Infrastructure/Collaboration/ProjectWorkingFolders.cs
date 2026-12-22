namespace LlmHuddle.Infrastructure.Collaboration;

public sealed partial class NativeDestinationStore
{
    // The default folder is stored independently from each authorized work destination.
    public string? GetProjectWorkingFolder(string project)
    {
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT workspace_path FROM project_working_folders WHERE project=$p";
        cmd.Parameters.AddWithValue("$p",project);return cmd.ExecuteScalar() as string;
    }
    /// <summary>Whether new work threads of this project share the folder ("auto") or give each agent a Git worktree ("worktree").</summary>
    public string GetProjectWorkspaceMode(string project)
    {
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT mode FROM project_workspace_modes WHERE project=$p";
        cmd.Parameters.AddWithValue("$p",project);return cmd.ExecuteScalar() as string??"auto";
    }
    public void SetProjectWorkspaceMode(string project,string mode)
    {
        mode=PlanningHuddleStore.NormalizeWorkspaceMode(mode);
        using var db=Open();using var cmd=db.CreateCommand();
        cmd.CommandText="INSERT INTO project_workspace_modes(project,mode) VALUES($p,$m) ON CONFLICT(project) DO UPDATE SET mode=$m";
        cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$m",mode);cmd.ExecuteNonQuery();
    }
    public static string? NormalizeProjectWorkingFolder(string? workspacePath, bool createFolder = false)
    {
        string? normalized=null;
        if(workspacePath is not null)
        {
            if(workspacePath.Length is 0 or >4096||workspacePath.Any(char.IsControl)||!Path.IsPathFullyQualified(workspacePath)||
                workspacePath.StartsWith("\\\\",StringComparison.Ordinal)||workspacePath.StartsWith("//",StringComparison.Ordinal))
                throw new ArgumentException("Choose an existing absolute local directory, or null to clear the working folder.");
            normalized=Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspacePath));
            if(OperatingSystem.IsWindows()&&new DriveInfo(Path.GetPathRoot(normalized)!).DriveType==DriveType.Network)
                throw new ArgumentException("The project working folder must be an existing local directory.");
            if(!Directory.Exists(normalized))
            {
                if(!createFolder||!Directory.Exists(Path.GetDirectoryName(normalized)))
                    throw new ArgumentException("Choose an existing local directory, or create a folder under an existing parent.");
                Directory.CreateDirectory(normalized);
            }
        }
        return normalized;
    }
    public string? SetProjectWorkingFolder(string project,string? workspacePath,bool createFolder=false)
    {
        var normalized=NormalizeProjectWorkingFolder(workspacePath,createFolder);
        using var db=Open();using var tx=db.BeginTransaction(deferred:false);using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=normalized is null?"DELETE FROM project_working_folders WHERE project=$p":
            "INSERT INTO project_working_folders(project,workspace_path) VALUES($p,$w) ON CONFLICT(project) DO UPDATE SET workspace_path=$w";
        cmd.Parameters.AddWithValue("$p",project);if(normalized is not null)cmd.Parameters.AddWithValue("$w",normalized);
        cmd.ExecuteNonQuery();tx.Commit();return normalized;
    }
    public void ChangeProjectWorkingFolder(string project,string? expectedFolder,string? folder,IReadOnlyList<NativeDestination> expected,IReadOnlyList<NativeDestination> moved,Action beforeCommit)
    {
        folder=NormalizeProjectWorkingFolder(folder);
        using var db=Open();
        using var tx=db.BeginTransaction(deferred:false);
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="SELECT workspace_path FROM project_working_folders WHERE project=$p";
        cmd.Parameters.AddWithValue("$p",project);
        if((cmd.ExecuteScalar() as string)!=expectedFolder)
            throw new InvalidOperationException("The project folder changed. Reload and review it again.");
        foreach(var old in expected)
        {
            var current=ReadProjectDefaults(db,tx,project,[old.AgentId],_defaultClock.GetUtcNow()).SingleOrDefault();
            if(current is null||current.AgentId!=old.AgentId||current.Host!=old.Host||current.Mode!=old.Mode||current.NativeId!=old.NativeId||current.WorkspacePath!=old.WorkspacePath||current.AllowWorkspaceEdits!=old.AllowWorkspaceEdits)
                throw new InvalidOperationException("A participant destination changed. Reload and review it again.");
        }
        foreach(var value in moved)
            AppendProjectDefault(db,tx,project,value.AgentId,value,Guid.NewGuid().ToString("D"),ProjectDestinationFingerprint(project,value));
        cmd.CommandText=folder is null?"DELETE FROM project_working_folders WHERE project=$p":"INSERT INTO project_working_folders(project,workspace_path) VALUES($p,$w) ON CONFLICT(project) DO UPDATE SET workspace_path=$w";
        if(folder is not null)cmd.Parameters.AddWithValue("$w",folder);
        cmd.ExecuteNonQuery();
        beforeCommit();
        tx.Commit();
    }
}
