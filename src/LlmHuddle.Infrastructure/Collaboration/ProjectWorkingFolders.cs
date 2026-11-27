namespace LlmHuddle.Infrastructure.Collaboration;

public sealed partial class NativeDestinationStore
{
    // Owner metadata only. Nothing in the native dispatcher or participant catalog consumes this value.
    public string? GetProjectWorkingFolder(string project)
    {
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT workspace_path FROM project_working_folders WHERE project=$p";
        cmd.Parameters.AddWithValue("$p",project);return cmd.ExecuteScalar() as string;
    }
    public string? SetProjectWorkingFolder(string project,string? workspacePath)
    {
        string? normalized=null;
        if(workspacePath is not null)
        {
            if(workspacePath.Length is 0 or >4096||workspacePath.Any(char.IsControl)||!Path.IsPathFullyQualified(workspacePath)||
                workspacePath.StartsWith("\\\\",StringComparison.Ordinal)||workspacePath.StartsWith("//",StringComparison.Ordinal))
                throw new ArgumentException("Choose an existing absolute local directory, or null to clear the working folder.");
            normalized=Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspacePath));
            if(!Directory.Exists(normalized)||OperatingSystem.IsWindows()&&new DriveInfo(Path.GetPathRoot(normalized)!).DriveType==DriveType.Network)
                throw new ArgumentException("The project working folder must be an existing local directory.");
        }
        using var db=Open();using var tx=db.BeginTransaction(deferred:false);using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=normalized is null?"DELETE FROM project_working_folders WHERE project=$p":
            "INSERT INTO project_working_folders(project,workspace_path) VALUES($p,$w) ON CONFLICT(project) DO UPDATE SET workspace_path=$w";
        cmd.Parameters.AddWithValue("$p",project);if(normalized is not null)cmd.Parameters.AddWithValue("$w",normalized);
        cmd.ExecuteNonQuery();tx.Commit();return normalized;
    }
}
