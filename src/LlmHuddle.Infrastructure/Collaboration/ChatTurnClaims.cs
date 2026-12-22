using System.Security.Cryptography;
using System.Text.Json;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed partial class NativeDestinationStore
{
    /// <summary>Claims one chat turn at most once. The first turn stores the agent's destination, because a chat has no approval step that would.
    /// Unlike an approved work kickoff, a chat turn is read-only, so a failed or interrupted one does not block the next message.</summary>
    public (string Generation, NativeDestination Destination)? ClaimChatTurn(string project, string huddle, NativeDestination proposed, int revision, long target)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$p", project);
        cmd.Parameters.AddWithValue("$h", huddle);
        cmd.Parameters.AddWithValue("$a", proposed.AgentId);
        cmd.Parameters.AddWithValue("$rev", revision);
        cmd.Parameters.AddWithValue("$seq", target);
        cmd.CommandText = "SELECT generation,value FROM native_destinations WHERE project=$p AND huddle=$h AND agent=$a";
        var generation = Guid.NewGuid().ToString("N");
        var value = proposed;
        using (var r = cmd.ExecuteReader())
            if (r.Read()) { generation = r.GetString(0); value = JsonSerializer.Deserialize<NativeDestination>(r.GetString(1))!; }
        if (value.Status == "dispatching") return null;
        if (value.NativeId is not null)
        {
            cmd.CommandText = "SELECT count(*) FROM native_destinations WHERE json_extract(value,'$.Status')='dispatching' AND json_extract(value,'$.Host')=$host AND json_extract(value,'$.NativeId')=$native";
            cmd.Parameters.AddWithValue("$host", value.Host);
            cmd.Parameters.AddWithValue("$native", value.NativeId);
            if (Convert.ToInt64(cmd.ExecuteScalar()) > 0) return null;
        }
        cmd.CommandText = "SELECT coalesce(max(target_sequence),0) FROM native_followup_dispatches WHERE project=$p AND huddle=$h AND agent=$a AND revision=$rev";
        if (Convert.ToInt64(cmd.ExecuteScalar()) >= target) return null;

        // CompleteFollowUp checks this same receipt ID.
        var receiptId = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { project, huddle, agent = proposed.AgentId, revision, targetSequence = target, generation })));
        var receipt = new NativeDelivery(project, huddle, proposed.AgentId, value.Host, revision, "claimed", "Working on an answer.",
            value.NativeId, DateTimeOffset.UtcNow, null, false, null, false, receiptId, TargetSequence: target);
        cmd.CommandText = """
            INSERT INTO native_followup_dispatches(project,huddle,agent,revision,target_sequence,value) VALUES($p,$h,$a,$rev,$seq,$receipt);
            INSERT INTO native_destinations(project,huddle,agent,value,generation) VALUES($p,$h,$a,$v,$g)
            ON CONFLICT(project,huddle,agent) DO UPDATE SET value=$v;
            """;
        cmd.Parameters.AddWithValue("$receipt", JsonSerializer.Serialize(receipt));
        cmd.Parameters.AddWithValue("$g", generation);
        cmd.Parameters.AddWithValue("$v", JsonSerializer.Serialize(value with { Status = "dispatching", Detail = "Working on an answer.", DispatchedRevision = revision }));
        cmd.ExecuteNonQuery();
        tx.Commit();
        return (generation, value);
    }

    /// <summary>Remembers what the agent's session has read. Called only after a completed turn.</summary>
    public void MarkChatRead(string project, string huddle, string agent, string generation, long through)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE native_destinations SET value=json_set(value,'$.DispatchedSequence',$seq) WHERE project=$p AND huddle=$h AND agent=$a AND generation=$g";
        cmd.Parameters.AddWithValue("$seq", through);
        cmd.Parameters.AddWithValue("$p", project);
        cmd.Parameters.AddWithValue("$h", huddle);
        cmd.Parameters.AddWithValue("$a", agent);
        cmd.Parameters.AddWithValue("$g", generation);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Ends chat turns that a previous run of the node left open.</summary>
    public void EndInterruptedChatTurns(string project, string huddle)
    {
        foreach (var turn in History(project, huddle).Where(d => d.TargetSequence is not null && d.CompletedAtUtc is null))
            if (Generation(project, huddle, turn.AgentId) is { } generation)
                CompleteFollowUp(project, huddle, turn.AgentId, turn.Revision, turn.TargetSequence!.Value, generation, "failed",
                    "Huddle stopped before this answer arrived. Send the message again.");
    }

    private string? Generation(string project, string huddle, string agent)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT generation FROM native_destinations WHERE project=$p AND huddle=$h AND agent=$a";
        cmd.Parameters.AddWithValue("$p", project);
        cmd.Parameters.AddWithValue("$h", huddle);
        cmd.Parameters.AddWithValue("$a", agent);
        return cmd.ExecuteScalar() as string;
    }
}
