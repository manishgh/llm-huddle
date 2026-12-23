using System.Text;
using System.Text.Json;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

/// <summary>Codex reports a running total for the whole chat, and a copied chat starts at the total of its original.
/// The total stored in the chat's file before a turn is therefore needed to know what the turn itself used.</summary>
internal static class CodexSessionUsage
{
    private const int MaxTail = 64 * 1024 * 1024;

    /// <summary>The chat's total so far, or null when it cannot be read.</summary>
    internal static TurnUsage? Total(string sessionRoot, string sessionId)
    {
        try
        {
            if (Find(sessionRoot, sessionId) is not { } path) return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // The last total is close to the end; older parts of a long chat are read only when it is not.
            for (long tail = 256 * 1024; ; tail *= 16)
            {
                var whole = tail >= file.Length;
                if (Last(file, whole ? 0 : file.Length - tail) is { } total) return total;
                if (whole) return new(0, 0, 0, 0);
                if (tail >= MaxTail) return null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? Find(string sessionRoot, string sessionId) => Guid.TryParse(sessionId, out var id) && Directory.Exists(sessionRoot)
        ? Directory.EnumerateFiles(sessionRoot, $"*{id:D}.jsonl", SearchOption.AllDirectories).FirstOrDefault() : null;

    /// <summary>True for a chat made by "codex exec". The Codex app never shows those, whatever project they are in.</summary>
    internal static bool IsHidden(string sessionRoot, string sessionId)
    {
        try
        {
            if (Find(sessionRoot, sessionId) is not { } path) return false;
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            using var first = JsonDocument.Parse(reader.ReadLine() ?? "{}");
            return first.RootElement.TryGetProperty("payload", out var meta) && meta.ValueKind == JsonValueKind.Object &&
                meta.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.String && source.GetString() == "exec";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    private static TurnUsage? Last(FileStream file, long start)
    {
        file.Position = start;
        using var reader = new StreamReader(file, Encoding.UTF8, false, 65536, leaveOpen: true);
        TurnUsage? last = null;
        while (reader.ReadLine() is { } line)
        {
            if (!line.Contains("\"token_count\"", StringComparison.Ordinal)) continue;
            try
            {
                using var json = JsonDocument.Parse(line);
                if (json.RootElement.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object &&
                    payload.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "token_count" &&
                    payload.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object &&
                    info.TryGetProperty("total_token_usage", out var usage)) last = Read(usage) ?? last;
            }
            catch (JsonException) { /* The first line may start in the middle. */ }
        }
        return last;
    }

    /// <summary>Reads the usage object that Codex writes both to its output and to the chat's file.</summary>
    internal static TurnUsage? Read(JsonElement usage) =>
        NativeCliReplyCapture.Tokens(usage, "input_tokens") is { } input && NativeCliReplyCapture.Tokens(usage, "output_tokens") is { } output
            ? new(input, NativeCliReplyCapture.Tokens(usage, "cached_input_tokens") ?? 0, NativeCliReplyCapture.Tokens(usage, "cache_write_input_tokens") ?? 0, output) : null;
}
