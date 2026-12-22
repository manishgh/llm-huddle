using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using LlmHuddle.Core.ManagedSessions;
using LlmHuddle.Infrastructure;

namespace LlmHuddle.Cli.Server;

/// <summary>One open response with everything the owner's page watches: agent steps of a thread and the screens of its terminals.
/// A browser allows few connections to one address, so terminals do not get one each.</summary>
internal static class LiveEndpoints
{
    private const int MaxTerminals = 32;
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(15);
    /// <summary>Output that arrives within this time goes out together.</summary>
    private static readonly TimeSpan Collect = TimeSpan.FromMilliseconds(25);

    /// <summary><c>GET /api/operator/live?projectId=&amp;huddleId=&amp;terminals=ID:CURSOR,…</c> answers with one JSON object per line.</summary>
    internal static void Map(WebApplication app) => app.MapGet("/api/operator/live", async (HttpContext context, IManagedSessionManager sessions, AgentActivityLog log,
        IHostApplicationLifetime lifetime, string? projectId, string? huddleId, string? terminals) =>
    {
        var seen = new Dictionary<string, ManagedSessionPosition>(StringComparer.Ordinal);
        foreach (var part in (terminals ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = part.Split(':');
            if (split.Length != 2 || split[0].Length is 0 or > 64 || !long.TryParse(split[1], out var cursor) || cursor < 0 || seen.Count >= MaxTerminals)
                return Results.BadRequest(new { error = "Name each terminal as ID:CURSOR." });
            seen[split[0]] = new(cursor);
        }
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
        var ct = ended.Token;
        context.Response.ContentType = "application/x-ndjson; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        using var writing = new SemaphoreSlim(1, 1);
        async Task Send(IEnumerable<object> lines)
        {
            var text = string.Concat(lines.Select(line => JsonSerializer.Serialize(line, HuddleJson.Options) + "\n"));
            await writing.WaitAsync(ct);
            try { await context.Response.WriteAsync(text, Encoding.UTF8, ct); await context.Response.Body.FlushAsync(ct); }
            finally { writing.Release(); }
        }
        async Task Terminals()
        {
            while (seen.Count > 0)
            {
                var news = await sessions.WaitForOutputAsync(Environment.UserName, seen, Heartbeat, ct);
                if (news.Count == 0) continue;
                await Send(news.Select(o => new { type = "terminal", o.SessionId, o.Text, o.NextCursor, o.Truncated, o.State }));
                foreach (var o in news) seen[o.SessionId] = new(o.NextCursor, o.State);
                if (!news.Any(o => o.HasMore)) await Task.Delay(Collect, ct);
            }
        }
        async Task Activity()
        {
            long version = 0;
            while (true)
            {
                var (entries, next, changed) = log.Read(projectId ?? "", huddleId ?? "", version);
                version = next;
                if (entries.Count > 0) await Send(entries.Select(e => new { type = "activity", entry = e }));
                try { await changed.WaitAsync(Heartbeat, ct); await Task.Delay(Collect, ct); }
                catch (TimeoutException) { await Send([new { type = "alive" }]); }
            }
        }
        try
        {
            // The page forgets the steps it had: this answer starts with all of them.
            await Send([new { type = "start" }]);
            var both = new[] { Terminals(), Activity() };
            var first = await Task.WhenAny(both);
            if (first == both[0] && first.IsCompletedSuccessfully) await both[1];
            ended.Cancel();
            await first;
        }
        catch (OperationCanceledException) { }
        // The terminal process ended or was just started. The page connects again and sees the new state.
        catch (Exception e) when (e is IOException or InvalidOperationException) { }
        return Results.Empty;
    });
}
