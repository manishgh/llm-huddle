using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;

namespace LlmHuddle.Core.Services;

/// <summary>Compatibility reader for stores and remote servers without indexed tail queries.</summary>
public static class RecentMessageReader
{
    public static async Task<IReadOnlyList<RelayMessage>> ReadFallbackAsync(IRelayStore store,
        string threadId, long afterSeqId = 0, int limit = 30, CancellationToken ct = default)
    {
        if (limit <= 0) return [];
        var snapshot = await store.GetLatestSequenceAsync(ct);
        var tail = new Queue<RelayMessage>();
        var cursor = afterSeqId;
        while (cursor < snapshot)
        {
            var page = await store.QueryMessagesAsync(threadId: threadId, afterSeqId: cursor, limit: 256, ct: ct);
            if (page.Count == 0) break;
            var next = page.Max(m => m.SeqId);
            if (next <= cursor) throw new InvalidOperationException("History pagination did not advance.");
            foreach (var message in page.Where(m => m.SeqId <= snapshot).OrderBy(m => m.SeqId))
            {
                tail.Enqueue(message);
                if (tail.Count > limit) tail.Dequeue();
            }
            cursor = next;
        }
        return tail.ToArray();
    }
}
