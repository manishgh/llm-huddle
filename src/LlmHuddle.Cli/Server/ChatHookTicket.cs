using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace LlmHuddle.Cli.Server;

/// <summary>Local host-hook attestations. These are never a substitute for the scoped agent credential.</summary>
internal static class ChatHookTicket
{
    internal const string ArgumentName = "huddleHostTicket";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private static readonly string[] Tools = ["huddle_chat_register", "huddle_chat_inbox", "huddle_chat_read", "huddle_chat_send"];
    private static readonly string[] Prefixes = ["", "mcp_llm_huddle_", "mcp_llm-huddle_", "mcp__llm_huddle__", "mcp__llm-huddle__",
        "mcp_llm-huddle-carbon_", "mcp_llm_huddle_carbon_", "mcp__llm-huddle-carbon__", "mcp__llm_huddle_carbon__",
        "mcp_llm_huddle_bus_", "mcp__llm_huddle_bus__"];

    internal static string? NormalizeToolName(string name)
    {
        foreach (var prefix in Prefixes)
            foreach (var tool in Tools)
                if (name.Equals(prefix + tool, StringComparison.Ordinal)) return tool;
        return null;
    }

    internal static string? Consume(string? ticket, string toolName, IEnumerable<KeyValuePair<string, JsonElement>>? arguments) =>
        new ChatHookTicketStore(GetDirectory()).Consume(ticket, toolName, arguments);

    internal static string GetDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("LLM_HUDDLE_HOOK_TICKET_ROOT");
        if (configured is not null)
        {
            if (!Path.IsPathFullyQualified(configured)) throw new IOException("The adapter ticket directory must be absolute.");
            return Path.GetFullPath(configured);
        }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrWhiteSpace(local)) throw new InvalidOperationException("Local adapter storage is unavailable.");
        return Path.Combine(local, "llm-huddle", "adapters", "antigravity", "hook-tickets");
    }

    internal static string ArgumentsHash(IEnumerable<KeyValuePair<string, JsonElement>>? arguments)
    {
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in (arguments ?? []).OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!names.Add(pair.Key)) throw new JsonException("Duplicate argument.");
                if (pair.Key == ArgumentName) continue;
                writer.WritePropertyName(pair.Key);
                WriteCanonical(writer, pair.Value);
            }
            writer.WriteEndObject();
        }
        return Convert.ToHexStringLower(SHA256.HashData(bytes.ToArray()));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (!names.Add(property.Name)) throw new JsonException("Duplicate argument property.");
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String: writer.WriteStringValue(value.GetString()); break;
            case JsonValueKind.Number: writer.WriteRawValue(value.GetRawText()); break;
            case JsonValueKind.True: writer.WriteBooleanValue(true); break;
            case JsonValueKind.False: writer.WriteBooleanValue(false); break;
            case JsonValueKind.Null: writer.WriteNullValue(); break;
            default: throw new JsonException("Invalid argument value.");
        }
    }
}

internal sealed class ChatHookTicketStore(string directory, TimeProvider? clock = null)
{
    private sealed record TicketRecord(int Format, string ConversationId, string ToolName, string ArgumentsHash,
        DateTimeOffset CreatedAtUtc, DateTimeOffset ExpiresAtUtc);
    private readonly string _directory = Path.GetFullPath(directory);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    internal string Issue(string conversationId, string toolName, IEnumerable<KeyValuePair<string, JsonElement>>? arguments)
    {
        var canonical = ChatHookTicket.NormalizeToolName(toolName) ?? throw new ArgumentException("Unsupported chat tool.");
        if (!Guid.TryParseExact(conversationId, "D", out var conversation)) throw new ArgumentException("Invalid host conversation identity.");
        var hash = ChatHookTicket.ArgumentsHash(arguments);
        EnsurePrivateDirectory(create: true);
        PruneExpired();
        var now = _clock.GetUtcNow();
        var record = new TicketRecord(1, conversation.ToString("D"), canonical, hash, now, now + ChatHookTicket.Lifetime);
        var ticket = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var temporary = Path.Combine(_directory, ".writing-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(file, record);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, TicketPath(ticket), overwrite: false);
            return ticket;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    /// <summary>On Windows another consumer that lost the race can still hold a handle from its own move attempt for a moment.
    /// Waiting for it keeps the ticket single-use without losing it.</summary>
    private static FileStream OpenExclusive(string path)
    {
        for (var attempt = 0; ; attempt++)
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); }
            catch (IOException e) when (e is not (FileNotFoundException or DirectoryNotFoundException) && attempt < 100) { Thread.Sleep(5); }
    }

    internal string? Consume(string? ticket, string toolName, IEnumerable<KeyValuePair<string, JsonElement>>? arguments)
    {
        if (!ValidTicket(ticket) || ChatHookTicket.NormalizeToolName(toolName) is not { } canonical) return null;
        string? claimed = null;
        try
        {
            if (!EnsurePrivateDirectory(create: false)) return null;
            // The move is the cross-process claim: only one consumer can own this ticket, including failed verification.
            claimed = Path.Combine(_directory, ".consumed-" + Guid.NewGuid().ToString("N"));
            File.Move(TicketPath(ticket!), claimed, overwrite: false);
            var info = new FileInfo(claimed);
            if (info.LinkTarget is not null || info.Length is <= 0 or > 16_384) return null;
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(claimed) &
                (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0) return null;
            using var file = OpenExclusive(claimed);
            var record = JsonSerializer.Deserialize<TicketRecord>(file);
            var now = _clock.GetUtcNow();
            if (record is null || record.Format != 1 || record.ToolName != canonical || record.CreatedAtUtc > now ||
                record.ExpiresAtUtc <= now || record.ExpiresAtUtc - record.CreatedAtUtc != ChatHookTicket.Lifetime ||
                !Guid.TryParseExact(record.ConversationId, "D", out _)) return null;
            var actual = ChatHookTicket.ArgumentsHash(arguments);
            return LocalHubCredentials.FixedEquals(actual, record.ArgumentsHash) ? record.ConversationId : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or System.Security.SecurityException)
        { return null; }
        finally
        {
            if (claimed is not null)
            {
                try { File.Delete(claimed); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private string TicketPath(string ticket) => Path.Combine(_directory, ticket + ".json");
    private static bool ValidTicket(string? ticket) => ticket is { Length: 64 } && ticket.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private bool EnsurePrivateDirectory(bool create) => EnsurePrivateDirectory(_directory, create);

    internal static bool EnsurePrivateDirectory(string directory, bool create)
    {
        var path = Path.GetFullPath(directory);
        var info = new DirectoryInfo(path);
        if (info.LinkTarget is not null) throw new IOException("Adapter directory must not be a symbolic link.");
        if (!info.Exists && !create) return false;
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            RestrictWindowsDirectory(new DirectoryInfo(path));
        }
        else
        {
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(path, mode);
            if (File.GetUnixFileMode(path) != mode) File.SetUnixFileMode(path, mode);
        }
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictWindowsDirectory(DirectoryInfo directory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new UnauthorizedAccessException("No local user identity.");
        var security = new DirectorySecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    private void PruneExpired()
    {
        var before = _clock.GetUtcNow() - ChatHookTicket.Lifetime - ChatHookTicket.Lifetime;
        foreach (var path in Directory.EnumerateFiles(_directory, "*.json").Take(128))
        {
            try
            {
                var info = new FileInfo(path);
                if (info.LinkTarget is null && info.LastWriteTimeUtc < before.UtcDateTime) File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
