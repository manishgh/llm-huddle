using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed record HostProjectBinding(string BindingId,string ProjectId,string Host,string Kind,string Status,string? NativeProjectId,
    string WorkspacePath,string Detail,DateTimeOffset CreatedAtUtc,DateTimeOffset UpdatedAtUtc,string? ManagedSessionId=null)
{
    public string? DefaultChatSessionId { get; init; }
}
public sealed record HostProjectClaim(HostProjectBinding Binding,string? Claim);

/// <summary>Owner-selected project context and at-most-once host creation receipts. Does not authorize agents or copy host history.</summary>
public sealed class HostProjectStore
{
    private readonly string _connection;
    public HostProjectStore(string path)
    {
        path=Path.GetFullPath(path);Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connection=new SqliteConnectionStringBuilder{DataSource=path,Pooling=false,DefaultTimeout=5}.ToString();
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="""
            CREATE TABLE IF NOT EXISTS host_project_bindings(id TEXT PRIMARY KEY,project TEXT NOT NULL,host TEXT NOT NULL,fingerprint TEXT NOT NULL,claim TEXT NOT NULL,value TEXT NOT NULL,UNIQUE(project,host));
            CREATE TABLE IF NOT EXISTS host_project_requests(request TEXT PRIMARY KEY,fingerprint TEXT NOT NULL,binding TEXT NOT NULL);
            """;cmd.ExecuteNonQuery();if(!OperatingSystem.IsWindows())File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
    }
    public IReadOnlyList<HostProjectBinding> List(string project)
    {
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT value FROM host_project_bindings WHERE project=$p ORDER BY host";cmd.Parameters.AddWithValue("$p",project);
        using var r=cmd.ExecuteReader();var result=new List<HostProjectBinding>();while(r.Read())result.Add(JsonSerializer.Deserialize<HostProjectBinding>(r.GetString(0))!);return result;
    }
    public HostProjectClaim Begin(string project,string host,string kind,string workspace,string requestId,bool createFolder=false)
    {
        if(!Guid.TryParse(requestId,out _))throw new ArgumentException("Use a UUID request ID.");
        var canonical=OperatingSystem.IsWindows()?workspace.ToUpperInvariant():workspace;
        var fingerprint=Convert.ToHexStringLower(SHA256.HashData(createFolder?JsonSerializer.SerializeToUtf8Bytes(new{project,host,kind,workspace=canonical,createFolder}):JsonSerializer.SerializeToUtf8Bytes(new{project,host,kind,workspace=canonical})));
        using var db=Open();using var tx=db.BeginTransaction(deferred:false);using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT fingerprint,binding FROM host_project_requests WHERE request=$r";cmd.Parameters.AddWithValue("$r",requestId);
        string? priorId=null;
        using(var r=cmd.ExecuteReader())if(r.Read()){if(r.GetString(0)!=fingerprint)throw new InvalidOperationException("Request ID was already used with different host-project terms.");priorId=r.GetString(1);}
        cmd.CommandText="SELECT fingerprint,value FROM host_project_bindings WHERE project=$p AND host=$h";cmd.Parameters.AddWithValue("$p",project);cmd.Parameters.AddWithValue("$h",host);
        HostProjectBinding? previous=null;
        using(var r=cmd.ExecuteReader())if(r.Read()){if(r.GetString(0)!=fingerprint)throw new InvalidOperationException("This project already has a different binding for this host; it will not be silently recreated or rebound.");previous=JsonSerializer.Deserialize<HostProjectBinding>(r.GetString(1))!;}
        if(previous is not null)
        {
            if(priorId is null){cmd.CommandText="INSERT INTO host_project_requests VALUES($r,$f,$id)";cmd.Parameters.AddWithValue("$f",fingerprint);cmd.Parameters.AddWithValue("$id",previous.BindingId);cmd.ExecuteNonQuery();}
            tx.Commit();return new(previous,null);
        }
        var claim=Guid.NewGuid().ToString("N");var now=DateTimeOffset.UtcNow;
        var value=new HostProjectBinding(Guid.NewGuid().ToString("N"),project,host,kind,"requested",null,workspace,"Host project creation requested; no native project ID is confirmed.",now,now);
        cmd.CommandText="INSERT INTO host_project_bindings VALUES($id,$p,$h,$f,$claim,$v);INSERT INTO host_project_requests VALUES($r,$f,$id)";
        cmd.Parameters.AddWithValue("$id",value.BindingId);cmd.Parameters.AddWithValue("$f",fingerprint);cmd.Parameters.AddWithValue("$claim",claim);cmd.Parameters.AddWithValue("$v",JsonSerializer.Serialize(value));cmd.ExecuteNonQuery();tx.Commit();return new(value,claim);
    }
    public void RecordDefaultChat(HostProjectBinding binding,string sessionId)
    {
        using var db=Open();using var tx=db.BeginTransaction(deferred:false);using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT value FROM host_project_bindings WHERE id=$id";
        cmd.Parameters.AddWithValue("$id",binding.BindingId);
        if(cmd.ExecuteScalar() is not string json)throw new InvalidOperationException("The host project binding is unavailable.");
        var current=JsonSerializer.Deserialize<HostProjectBinding>(json)!;
        if(current.DefaultChatSessionId is null)
        {
            cmd.CommandText="UPDATE host_project_bindings SET value=$v WHERE id=$id";
            cmd.Parameters.AddWithValue("$v",JsonSerializer.Serialize(current with {DefaultChatSessionId=sessionId,UpdatedAtUtc=DateTimeOffset.UtcNow}));
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
    public HostProjectBinding Complete(HostProjectClaim claim,string status,string detail,string? nativeProjectId=null,string? managedSessionId=null)
    {
        using var db=Open();using var tx=db.BeginTransaction(deferred:false);using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT value FROM host_project_bindings WHERE id=$id AND claim=$c";cmd.Parameters.AddWithValue("$id",claim.Binding.BindingId);cmd.Parameters.AddWithValue("$c",claim.Claim??"");
        if(cmd.ExecuteScalar() is not string json)throw new InvalidOperationException("Host project creation claim does not match.");
        var current=JsonSerializer.Deserialize<HostProjectBinding>(json)!;
        if(current.Status!="requested")return current;
        var updated=current with{Status=status,Detail=detail,NativeProjectId=nativeProjectId,ManagedSessionId=managedSessionId,UpdatedAtUtc=DateTimeOffset.UtcNow};
        cmd.CommandText="UPDATE host_project_bindings SET value=$v WHERE id=$id AND claim=$c";cmd.Parameters.AddWithValue("$v",JsonSerializer.Serialize(updated));cmd.ExecuteNonQuery();tx.Commit();return updated;
    }
    private SqliteConnection Open(){var db=new SqliteConnection(_connection);try{db.Open();return db;}catch{db.Dispose();throw;}}
}
