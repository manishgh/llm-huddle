using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.Data.Sqlite;

string Required(string key)=>args.SkipWhile(a=>a!=key).Skip(1).FirstOrDefault()??throw new ArgumentException("Missing "+key);
var root=Path.GetFullPath(Required("--workspace"));var source=Required("--source");var target=Required("--target");
var huddleId=Required("--huddle");var backup=Path.GetFullPath(Required("--backup"));var owner=Required("--owner");
var revision=int.Parse(Required("--revision"));var sequence=long.Parse(Required("--sequence"));var request=Required("--request");
if(Environment.UserName!=owner)throw new UnauthorizedAccessException("Run as the requesting local owner.");
var state=Path.Combine(root,".llm-huddle");
SqliteConnection Open(string file,bool readOnly=false)
{var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=file,Mode=readOnly?SqliteOpenMode.ReadOnly:SqliteOpenMode.ReadWrite,Pooling=false,DefaultTimeout=5}.ToString());db.Open();return db;}
string Hash(string value)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
string[] Events(SqliteConnection db)
{using var cmd=db.CreateCommand();cmd.CommandText="SELECT payload_json FROM planning_huddle_events WHERE huddle_id=$h ORDER BY sequence";cmd.Parameters.AddWithValue("$h",huddleId);using var reader=cmd.ExecuteReader();var result=new List<string>();while(reader.Read())result.Add(reader.GetString(0));return result.ToArray();}
using var manifest=JsonDocument.Parse(File.ReadAllText(Path.Combine(backup,"backup-manifest.json")));
if(manifest.RootElement.GetProperty("huddleId").GetString()!=huddleId)throw new InvalidOperationException("Backup huddle binding differs.");
foreach(var entry in manifest.RootElement.GetProperty("databases").EnumerateArray())
    if(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(backup,entry.GetProperty("file").GetString()!))))!=entry.GetProperty("sha256").GetString())throw new InvalidOperationException("Backup hash mismatch.");
using var collab=Open(Path.Combine(state,"collaboration.db"),true);
foreach(var id in new[]{source,target})
{
    using var cmd=collab.CreateCommand();cmd.CommandText="SELECT payload_json FROM collaboration_projects WHERE project_id=$id";cmd.Parameters.AddWithValue("$id",id);
    if(cmd.ExecuteScalar() is not string json)throw new InvalidOperationException("Project does not exist.");
    using var project=JsonDocument.Parse(json);if(project.RootElement.GetProperty("requestedByUserId").GetString()!=owner)throw new UnauthorizedAccessException("Both projects must belong to this owner.");
}
using var old=Open(Path.Combine(backup,"planning.db"),true);var original=Events(old);
using var liveRead=Open(Path.Combine(state,"planning.db"),true);if(!original.SequenceEqual(Events(liveRead)))throw new InvalidOperationException("History changed after backup; inspect and back up again.");
var destinations=new NativeDestinationStore(Path.Combine(state,"native-destinations.db"));
destinations.SetProjectWorkingFolder(target,Required("--target-folder"));
// Same lock order as policy approval: native routing before planning. No native scope is moved.
using var native=Open(Path.Combine(state,"native-destinations.db"));using var nativeTx=native.BeginTransaction(deferred:false);
using var routes=Open(Path.Combine(state,"project-planning.db"));using var routeTx=routes.BeginTransaction(deferred:false);
foreach(var table in new[]{"native_destinations","native_dispatches","native_delivery_receipts"})
{
    using var cmd=native.CreateCommand();cmd.Transaction=nativeTx;cmd.CommandText="SELECT count(*) FROM "+table+" WHERE huddle=$h";cmd.Parameters.AddWithValue("$h",huddleId);
    if(Convert.ToInt64(cmd.ExecuteScalar())!=0)throw new InvalidOperationException("Existing native routing requires explicit archival before move.");
}
using(var cmd=routes.CreateCommand())
{
    cmd.Transaction=routeTx;cmd.CommandText="SELECT count(*) FROM project_planning_connections WHERE project IN ($source,$target) AND json_extract(value,'$.Enabled')=1";
    cmd.Parameters.AddWithValue("$source",source);cmd.Parameters.AddWithValue("$target",target);
    if(Convert.ToInt64(cmd.ExecuteScalar())!=0)throw new InvalidOperationException("Disable project native listeners before moving.");
}
var store=new PlanningHuddleStore(Path.Combine(state,"planning.db"));
var moved=store.MoveProject(source,target,huddleId,revision,sequence,request);
routeTx.Commit();nativeTx.Commit();
using var after=Open(Path.Combine(state,"planning.db"),true);var events=Events(after);
if(events.Length!=original.Length+1||!original.SequenceEqual(events.Take(original.Length)))throw new InvalidOperationException("Post-move history verification failed.");
var report=new {huddleId,sourceProjectId=source,targetProjectId=target,revision=moved.Revision,state=moved.State.ToString(),moved.RequiresFreshApproval,moved.WorkAuthorized,
    originalEventsPreserved=original.Length,totalEvents=events.Length,originalEventHashes=original.Select(Hash).ToArray(),progressUpdates=store.Read(moved.Participants[0].AgentId,huddleId).Events.Count(e=>e.Kind=="work.progress"),nativeScopesTransferred=false};
File.WriteAllText(Path.Combine(backup,"move-result.json"),JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
Console.WriteLine(JsonSerializer.Serialize(report));
