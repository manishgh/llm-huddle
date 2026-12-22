namespace LlmHuddle.Infrastructure.Collaboration;

/// <summary>A prompt that is sent once every agent in <paramref name="Agents"/> has answered the message at <paramref name="After"/>.</summary>
public sealed record WaitingPrompt(string ProjectId, string HuddleId, string Prompt, long After, IReadOnlyList<string> Agents, string RequestId);

public sealed partial class NativeDestinationStore
{
    public void SaveWaitingPrompt(WaitingPrompt prompt)
    {
        ValidateRequest(prompt.RequestId);
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO waiting_prompts(request,value) VALUES($r,$v)";
        cmd.Parameters.AddWithValue("$r", prompt.RequestId);
        cmd.Parameters.AddWithValue("$v", System.Text.Json.JsonSerializer.Serialize(prompt));
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<WaitingPrompt> WaitingPrompts()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT value FROM waiting_prompts WHERE value IS NOT NULL LIMIT 100";
        using var row = cmd.ExecuteReader();
        var items = new List<WaitingPrompt>();
        while (row.Read()) items.Add(System.Text.Json.JsonSerializer.Deserialize<WaitingPrompt>(row.GetString(0))!);
        return items;
    }

    /// <summary>Keeps the request ID, so repeating the same link request does not send the prompt again.</summary>
    public void EndWaitingPrompt(string requestId)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE waiting_prompts SET value=NULL WHERE request=$r";
        cmd.Parameters.AddWithValue("$r", requestId);
        cmd.ExecuteNonQuery();
    }
}
