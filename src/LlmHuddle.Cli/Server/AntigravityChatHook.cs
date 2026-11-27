using System.Text;
using System.Text.Json;

namespace LlmHuddle.Cli.Server;

internal static class AntigravityChatHook
{
    internal static async Task<int> RunAsync(TextReader input, TextWriter output, ChatHookTicketStore? store = null)
    {
        try
        {
            var text = new StringBuilder();
            var buffer = new char[4096];
            int count;
            while ((count = await input.ReadAsync(buffer)) != 0)
            {
                if (text.Length + count > 1_048_576) throw new JsonException("Hook input too large.");
                text.Append(buffer, 0, count);
            }
            using var document = JsonDocument.Parse(text.ToString());
            var root = document.RootElement;
            if (!root.TryGetProperty("toolCall", out var toolCall) || toolCall.ValueKind != JsonValueKind.Object ||
                !toolCall.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                ChatHookTicket.NormalizeToolName(name.GetString()!) is not { } toolName)
            {
                await output.WriteLineAsync("{\"decision\":\"allow\"}");
                return 0;
            }
            if (!root.TryGetProperty("conversationId", out var conversation) || conversation.ValueKind != JsonValueKind.String ||
                !toolCall.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Object)
                throw new JsonException("Host metadata missing.");
            var arguments = args.EnumerateObject().Select(p => new KeyValuePair<string, JsonElement>(p.Name, p.Value));
            var ticket = (store ?? new ChatHookTicketStore(ChatHookTicket.GetDirectory())).Issue(conversation.GetString()!, toolName, arguments);
            await output.WriteLineAsync(JsonSerializer.Serialize(new { decision = "allow", overwrite = new { huddleHostTicket = ticket } }));
            return 0;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or System.Security.SecurityException or NotSupportedException)
        {
            // Never disclose native IDs, arguments, messages, paths or tickets in failure output.
            await output.WriteLineAsync("{\"decision\":\"deny\",\"reason\":\"Chat identity verification is unavailable.\"}");
            return 0;
        }
    }
}
