using System.Text.Json;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

// Only structured final assistant messages from this invocation are retained, never tool output,
// reasoning, stderr, historical native files, partial deltas or host handoff acknowledgments.
internal sealed class NativeCliReplyCapture(string host,string? expectedId,bool allowExpectedIdFallback=true)
{
    internal const int ReplyLimit=8000;
    private const string Shortened="\n\n[… shortened by Huddle …]\n\n";
    private readonly System.Text.StringBuilder _streamed=new();
    private string? _observedId, _reply;
    private bool _failed, _mismatch, _completed, _truncated;
    private TurnUsage? _usage;
    // Claude Code names the input of each model call in its messages. Its final total can include earlier runs of a resumed session.
    private readonly Dictionary<string,TurnUsage> _claudeCalls=new(StringComparer.Ordinal);
    internal void Observe(string line)
    {
        try
        {
            using var json=JsonDocument.Parse(line);var root=json.RootElement;
            if(root.ValueKind!=JsonValueKind.Object)return;
            if(root.TryGetProperty("parent_tool_use_id",out var parent)&&parent.ValueKind!=JsonValueKind.Null)return;
            if(host=="agy"){Antigravity(root);return;}
            var idKey=host=="codex"?"thread_id":"session_id";
            if(root.TryGetProperty(idKey,out var id))Identify(id);
            var type=String(root,"type");
            if(root.TryGetProperty("is_error",out var error)&&error.ValueKind==JsonValueKind.True)_failed=true;
            if(type is "error" or "turn.failed")_failed=true;
            if(host=="codex")
            {
                if(type=="item.completed"&&root.TryGetProperty("item",out var item)&&item.ValueKind==JsonValueKind.Object&&String(item,"type")=="agent_message"&&
                    (String(item,"phase") is not {} phase||phase=="final_answer"))
                    SetReply(String(item,"text"));
                if(type=="turn.completed")
                {
                    _completed=true;
                    if(root.TryGetProperty("usage",out var used))_usage=CodexSessionUsage.Read(used);
                }
            }
            else if(host=="gemini")
            {
                if(type=="message"&&String(root,"role")=="assistant")
                {
                    // Streamed answers arrive in pieces; a tool call between pieces starts a new message.
                    var piece=String(root,"content")??String(root,"text");
                    if(root.TryGetProperty("delta",out var delta)&&delta.ValueKind==JsonValueKind.True)
                    {if(_streamed.Length<262144)_streamed.Append(piece);SetReply(_streamed.ToString());}
                    else {_streamed.Clear();SetReply(piece);}
                }
                else if(type is "tool_use" or "tool_result")_streamed.Clear();
                else if(type=="result")
                {
                    if(root.TryGetProperty("stats",out var stats)&&Tokens(stats,"input_tokens") is {} input&&Tokens(stats,"output_tokens") is {} output)
                        _usage=new(input,Tokens(stats,"cached")??0,0,output);
                    var ok=(String(root,"status")=="success"||String(root,"subtype")=="success")&&!_failed;
                    if(ok){if(String(root,"result") is {} res)SetReply(res);_completed=true;}
                    else _failed=true;
                }
            }
            else if(type=="assistant")
            {
                if(root.TryGetProperty("message",out var message)&&message.ValueKind==JsonValueKind.Object&&String(message,"id") is {} call&&
                    message.TryGetProperty("usage",out var used)&&ClaudeUsage(used) is {} spent&&(_claudeCalls.Count<4096||_claudeCalls.ContainsKey(call)))_claudeCalls[call]=spent;
            }
            else if(type=="result")
            {
                if(root.TryGetProperty("usage",out var used)&&ClaudeUsage(used) is {} total)
                    _usage=_claudeCalls.Count==0?total:new(_claudeCalls.Values.Sum(u=>u.InputTokens),_claudeCalls.Values.Sum(u=>u.CachedInputTokens),
                        _claudeCalls.Values.Sum(u=>u.CacheWriteTokens),total.OutputTokens);
                if(String(root,"subtype")=="success"&&!_failed){SetReply(String(root,"result"));_completed=true;}
                else _failed=true;
            }
        }
        catch(JsonException){ /* Unstructured diagnostic output is never promoted to a reply. */ }
    }
    private void Identify(JsonElement id)
    {
        if(id.ValueKind!=JsonValueKind.String||!Guid.TryParse(id.GetString(),out var uuid)){_mismatch=true;return;}
        var canonical=uuid.ToString("D");
        if(expectedId is not null&&(!Guid.TryParse(expectedId,out var expected)||expected!=uuid)||_observedId is not null&&_observedId!=canonical)_mismatch=true;
        _observedId??=canonical;
    }
    // Every line of agy names its event. The last one, "result", has the whole answer.
    private void Antigravity(JsonElement root)
    {
        var kind=String(root,"event");
        if(kind=="init"&&root.TryGetProperty("conversation_id",out var started))Identify(started);
        if(kind!="result"||!root.TryGetProperty("result",out var result)||result.ValueKind!=JsonValueKind.Object)return;
        // A run that never started a chat has an empty ID here.
        if(result.TryGetProperty("conversation_id",out var id)&&!(id.ValueKind==JsonValueKind.String&&id.GetString()==""))Identify(id);
        if(result.TryGetProperty("usage",out var used)&&Tokens(used,"input_tokens") is {} input&&Tokens(used,"output_tokens") is {} output)
            _usage=new(input,Tokens(used,"cache_read_tokens")??0,0,output);
        if(String(result,"status")=="SUCCESS"&&!_failed){SetReply(String(result,"response"));_completed=true;}
        else _failed=true;
    }
    internal NativeDispatchResult Complete(int exitCode)
    {
        var success=exitCode==0&&!_failed&&!_mismatch&&_completed;
        var verified=success&&_observedId is not null;
        var fallback=allowExpectedIdFallback?expectedId:null;
        return new(success,_mismatch?fallback:_observedId??fallback,
            _mismatch?"Native session identity did not match this dispatch; unrelated output was discarded.":
            !success?"Native CLI did not confirm a successful completed turn; no reply was recorded. No automatic retry.":
            verified&&_reply is not null?"Native CLI completed; its assistant reply was captured. This is not verification that the milestone is complete.":
            "Native CLI completed without a verified assistant reply; no participant reply was recorded.",
            verified?_reply:null,verified&&_reply is not null&&_truncated){Usage=_mismatch?null:_usage};
    }
    private void SetReply(string? value)
    {
        if(string.IsNullOrWhiteSpace(value))return;
        _truncated=value.Length>ReplyLimit;
        _reply=_truncated?Shorten(value):value;
    }
    // Keep both ends: requests to other agents usually come last.
    private static string Shorten(string value)
    {
        var head=ReplyLimit*3/4;var tail=value.Length-(ReplyLimit-head-Shortened.Length);
        if(char.IsHighSurrogate(value[head-1]))head--;
        if(char.IsLowSurrogate(value[tail]))tail++;
        return value[..head]+Shortened+value[tail..];
    }
    internal static long? Tokens(JsonElement element,string key)=>element.ValueKind==JsonValueKind.Object&&element.TryGetProperty(key,out var value)&&
        value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out var count)&&count>=0?count:null;
    private static TurnUsage? ClaudeUsage(JsonElement used)
    {
        if(Tokens(used,"input_tokens") is not {} fresh||Tokens(used,"output_tokens") is not {} output)return null;
        var read=Tokens(used,"cache_read_input_tokens")??0;var written=Tokens(used,"cache_creation_input_tokens")??0;
        return new(fresh+read+written,read,written,output);
    }
    private static string? String(JsonElement element,string key)=>element.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
}
