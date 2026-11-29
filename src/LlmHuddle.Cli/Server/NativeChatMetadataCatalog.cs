using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Cli.Server;

/// <summary>Metadata-only view, joined to native session UUID and exact recorded working folder.</summary>
internal static class NativeChatMetadataCatalog
{
    internal static IReadOnlyList<NativeChatChoice> List(string host,string root,string workspace)
    {
        if(host is not ("codex" or "claude"))return [];
        var result=new Dictionary<string,NativeChatChoice>(StringComparer.Ordinal);
        var options=new EnumerationOptions{RecurseSubdirectories=true,IgnoreInaccessible=true,AttributesToSkip=FileAttributes.ReparsePoint};
        foreach(var path in (Directory.Exists(root)?Directory.EnumerateFiles(root,"*.jsonl",options):[]).Take(20000))
        {
            try
            {
                var info=new FileInfo(path);if(info.LinkTarget is not null)continue;
                string? id=null,title=null,summary=null;var verified=false;
                using var reader=new StreamReader(path);var left=65536;
                for(var n=0;n<32&&left>0;n++)
                {
                    var line=Line(reader,left);if(line is null)break;left-=line.Length;
                    using var json=JsonDocument.Parse(line);var data=json.RootElement;
                    if(data.ValueKind!=JsonValueKind.Object)continue;
                    var metadata=data;
                    if(host=="codex")
                    {if(!data.TryGetProperty("type",out var type)||type.GetString()!="session_meta"||!data.TryGetProperty("payload",out metadata))continue;}
                    var sid=Text(metadata,host=="codex"?"id":"sessionId",64);
                    if(sid is not null&&Guid.TryParse(sid,out var uuid)&&Text(metadata,"cwd",4096) is {} folder&&NativeDestinationService.SameFolder(folder,workspace))
                    {id=uuid.ToString("D");verified=true;title=Text(metadata,"title",256)??Text(metadata,"thread_name",256);summary=Text(metadata,"summary",512);}
                    // Claude's explicit title event is metadata; do not derive a title or summary from messages.
                    if(host=="claude"&&Text(data,"type",64)=="custom-title")title=Text(data,"customTitle",256)??title;
                }
                if(verified&&id is not null)
                {
                    if(host=="claude")ReadClaudeTail(path,id,ref title,ref summary);
                    result[id]=new(id,title??(host=="codex"?"Codex":"Claude")+" · "+id,title,summary,info.LastWriteTimeUtc,host+"-session-file-metadata");
                }
            }
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException){}
        }
        if(host=="codex")
        {
            var index=Path.Combine(Directory.GetParent(Path.GetFullPath(root))!.FullName,"session_index.jsonl");
            if(File.Exists(index))try
            {
                using var reader=new StreamReader(index);var left=2097152;
                for(var n=0;n<10000&&left>0;n++)
                {
                    var line=Line(reader,Math.Min(left,8192));if(line is null)break;left-=line.Length;
                    using var json=JsonDocument.Parse(line);Apply(json.RootElement,"id","thread_name","updated_at","codex-session-index",result);
                }
            }catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or JsonException){}
            ReadCodexDatabase(Path.Combine(Directory.GetParent(Path.GetFullPath(root))!.FullName,"state_5.sqlite"),workspace,result);
        }
        else foreach(var index in (Directory.Exists(root)?Directory.EnumerateFiles(root,"sessions-index.json",options):[]).Take(512))
        {
            try
            {
                if(new FileInfo(index).Length>2097152)continue;
                using var stream=File.OpenRead(index);using var json=JsonDocument.Parse(stream);
                if(json.RootElement.TryGetProperty("entries",out var entries)&&entries.ValueKind==JsonValueKind.Array)
                    foreach(var item in entries.EnumerateArray().Take(1000))Apply(item,"sessionId","summary","modified","claude-session-index",result,summaryAsTitle:true);
            }catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or JsonException){}
        }
        return result.Values.OrderByDescending(c=>c.LastActiveUtc).ThenBy(c=>c.NativeId,StringComparer.Ordinal).Take(100).ToArray();
    }
    private static void Apply(JsonElement data,string idKey,string titleKey,string timeKey,string provenance,Dictionary<string,NativeChatChoice> result,bool summaryAsTitle=false)
    {
        if(data.ValueKind!=JsonValueKind.Object||Text(data,idKey,64) is not {} sid||!Guid.TryParse(sid,out var uuid)||!result.TryGetValue(uuid.ToString("D"),out var old))return;
        var title=summaryAsTitle?Text(data,"customTitle",256)??old.Title:Text(data,titleKey,256)??old.Title;var summary=Text(data,"summary",512)??old.Summary;
        var active=Text(data,timeKey,64) is {} timestamp&&DateTimeOffset.TryParse(timestamp,System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.RoundtripKind,out var time)?time:old.LastActiveUtc;
        var preview=summaryAsTitle?Text(data,"firstPrompt",180):old.Preview;
        result[old.NativeId]=old with {Title=title,Label=title??summary??old.Label,Summary=summary,LastActiveUtc=active,Provenance=provenance,
            Preview=summary is null?preview:null,DescriptionKind=summary is not null?"host-summary":preview is not null?"metadata-preview":null};
    }
    private static void ReadCodexDatabase(string path,string workspace,Dictionary<string,NativeChatChoice> result)
    {
        if(!File.Exists(path)||new FileInfo(path).LinkTarget is not null)return;
        try
        {
            using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Mode=SqliteOpenMode.ReadOnly,Pooling=false,DefaultTimeout=1}.ToString());db.Open();
            using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT id,title,updated_at,first_user_message FROM threads WHERE archived=0 AND rtrim(cwd,'/\\') "+
                (OperatingSystem.IsWindows()?"COLLATE NOCASE ":"")+"= $cwd ORDER BY updated_at DESC LIMIT 100";
            cmd.Parameters.AddWithValue("$cwd",Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)));
            using var rows=cmd.ExecuteReader();while(rows.Read())
            {
                if(!Guid.TryParse(rows.GetString(0),out var id))continue;
                var sid=id.ToString("D");var title=rows.IsDBNull(1)?null:Clean(rows.GetString(1),256);
                var epoch=rows.IsDBNull(2)?0:rows.GetInt64(2);var active=epoch>100000000000?DateTimeOffset.FromUnixTimeMilliseconds(epoch):DateTimeOffset.FromUnixTimeSeconds(epoch);
                var preview=rows.IsDBNull(3)?null:Clean(rows.GetString(3),180);
                result[sid]=new(sid,title??"Codex · "+sid,title,null,active,"codex-native-state-database",preview,preview is null?null:"metadata-preview");
            }
        }catch(Exception ex)when(ex is SqliteException or IOException or UnauthorizedAccessException or ArgumentOutOfRangeException or InvalidCastException){}
    }
    private static void ReadClaudeTail(string path,string id,ref string? title,ref string? summary)
    {
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);var offset=Math.Max(0,stream.Length-65536);stream.Position=offset;
        using var reader=new StreamReader(stream);if(offset>0)_=Line(reader,65536);
        var left=65536;
        for(var n=0;n<256&&left>0;n++)
        {
            var line=Line(reader,left);if(line is null)break;left-=line.Length;
            try
            {
                using var json=JsonDocument.Parse(line);var record=json.RootElement;
                if(record.ValueKind!=JsonValueKind.Object)continue;
                if(Text(record,"sessionId",64) is {} sid&&(!Guid.TryParse(sid,out var uuid)||uuid.ToString("D")!=id))continue;
                if(Text(record,"type",64)=="custom-title")title=Text(record,"customTitle",256)??title;
                if(Text(record,"type",64)=="summary")summary=Text(record,"summary",512)??summary;
            }catch(JsonException){}
        }
    }
    private static string? Clean(string value,int limit)
    {var text=new string(value.Take(limit).Where(c=>!char.IsControl(c)||c=='\n').ToArray()).Trim();return text.Length==0?null:text;}
    private static string? Text(JsonElement data,string key,int limit)=>data.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String&&value.GetString() is {} text&&!string.IsNullOrWhiteSpace(text)
        ?new string(text.Take(limit).Where(c=>!char.IsControl(c)||c=='\n').ToArray()):null;
    private static string? Line(StreamReader reader,int limit)
    {var text=new System.Text.StringBuilder();while(text.Length<limit){var c=reader.Read();if(c<0)return text.Length==0?null:text.ToString();if(c=='\n')return text.ToString();text.Append((char)c);}return null;}
}
