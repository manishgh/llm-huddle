using System.Text.Json;

namespace LlmHuddle.Cli.Server;

// Only structured final assistant messages from this invocation are retained, never tool output,
// reasoning, stderr, historical native files, partial deltas or host handoff acknowledgments.
internal sealed class NativeCliReplyCapture(string host,string? expectedId,bool allowExpectedIdFallback=true)
{
    private string? _observedId, _reply;
    private bool _failed, _mismatch, _completed, _truncated;
    internal void Observe(string line)
    {
        try
        {
            using var json=JsonDocument.Parse(line);var root=json.RootElement;
            if(root.ValueKind!=JsonValueKind.Object)return;
            if(root.TryGetProperty("parent_tool_use_id",out var parent)&&parent.ValueKind!=JsonValueKind.Null)return;
            var idKey=host=="codex"?"thread_id":"session_id";
            if(root.TryGetProperty(idKey,out var id))
            {
                if(id.ValueKind!=JsonValueKind.String||!Guid.TryParse(id.GetString(),out var uuid))_mismatch=true;
                else
                {
                    var canonical=uuid.ToString("D");
                    if(expectedId is not null&&(!Guid.TryParse(expectedId,out var expected)||expected!=uuid)||_observedId is not null&&_observedId!=canonical)_mismatch=true;
                    _observedId??=canonical;
                }
            }
            var type=String(root,"type");
            if(root.TryGetProperty("is_error",out var error)&&error.ValueKind==JsonValueKind.True)_failed=true;
            if(type is "error" or "turn.failed")_failed=true;
            if(host=="codex")
            {
                if(type=="item.completed"&&root.TryGetProperty("item",out var item)&&item.ValueKind==JsonValueKind.Object&&String(item,"type")=="agent_message"&&
                    (String(item,"phase") is not {} phase||phase=="final_answer"))
                    SetReply(String(item,"text"));
                if(type=="turn.completed")_completed=true;
            }
            else if(host is "gemini" or "agy")
            {
                if(type=="message"&&String(root,"role")=="assistant")SetReply(String(root,"content")??String(root,"text"));
                else if(type=="result")
                {
                    var ok=(String(root,"status")=="success"||String(root,"subtype")=="success")&&!_failed;
                    if(ok){if(String(root,"result") is {} res)SetReply(res);_completed=true;}
                    else _failed=true;
                }
            }
            else if(type=="result")
            {
                if(String(root,"subtype")=="success"&&!_failed){SetReply(String(root,"result"));_completed=true;}
                else _failed=true;
            }
        }
        catch(JsonException){ /* Unstructured diagnostic output is never promoted to a reply. */ }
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
            verified?_reply:null,verified&&_reply is not null&&_truncated);
    }
    private void SetReply(string? value)
    {
        if(string.IsNullOrWhiteSpace(value))return;
        _truncated=value.Length>8000;
        var length=Math.Min(value.Length,8000);
        if(length<value.Length&&char.IsHighSurrogate(value[length-1]))length--;
        _reply=value[..length];
    }
    private static string? String(JsonElement element,string key)=>element.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
}
