using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LlmHuddle.Cli.Server;

namespace LlmHuddle.Cli.Worker;

/// <summary>A conservative, non-secret attempt journal. Started generations are never replayed after a crash.</summary>
internal sealed class PlanningListenerState : IDisposable
{
    private sealed record Checkpoint(int ModelCalls, HashSet<string> Triggers, HashSet<string> Messages);
    private sealed record StateData(int Format, string Scope, Dictionary<string, Checkpoint> Huddles);
    private readonly string _path;
    private readonly FileStream _lease;
    private readonly StateData _data;
    internal const int MaxTrackedHuddles = 512;

    internal PlanningListenerState(string workspace, Uri node, string agent, string? project)
    {
        var scope = Hash(JsonSerializer.Serialize(new[] { node.AbsoluteUri, agent, project }));
        var directory = Path.Combine(Path.GetFullPath(workspace), ".llm-huddle", "listener-state", scope);
        ChatHookTicketStore.EnsurePrivateDirectory(directory, create: true);
        _path = Path.Combine(directory, "attempts.json");
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        _lease = new FileStream(Path.Combine(directory, "worker.lock"), options);
        try
        {
            if (File.Exists(_path))
            {
                var info = new FileInfo(_path);
                if (info.LinkTarget is not null || info.Length > 2_097_152) throw new InvalidDataException("Invalid listener state.");
                _data = JsonSerializer.Deserialize<StateData>(File.ReadAllText(_path)) ?? throw new InvalidDataException("Invalid listener state.");
                if (_data.Format != 1 || _data.Scope != scope || _data.Huddles is null || _data.Huddles.Count > MaxTrackedHuddles ||
                    _data.Huddles.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > 256 || pair.Value is null ||
                        pair.Value.ModelCalls is < 1 or > 12 || pair.Value.Triggers is null || pair.Value.Messages is null ||
                        pair.Value.ModelCalls != pair.Value.Triggers.Count || pair.Value.Messages.Count > pair.Value.ModelCalls ||
                        pair.Value.Triggers.Concat(pair.Value.Messages).Any(hash => !ValidHash(hash))))
                    throw new InvalidDataException("Invalid listener state.");
            }
            else _data = new(1, scope, new(StringComparer.Ordinal));
        }
        catch { _lease.Dispose(); throw; }
    }

    internal bool TryBegin(string huddleId, int revision, int limit)
    {
        var trigger = Hash(huddleId + "\n" + revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!_data.Huddles.TryGetValue(huddleId, out var checkpoint))
        {
            if (_data.Huddles.Count >= MaxTrackedHuddles) return false;
            checkpoint = new(0, [], []);
        }
        if (checkpoint.ModelCalls >= limit || checkpoint.Triggers.Contains(trigger)) return false;
        checkpoint.Triggers.Add(trigger);
        _data.Huddles[huddleId] = checkpoint with { ModelCalls = checkpoint.ModelCalls + 1 };
        Save(); // Commit budget and dedup before starting a model or sending any contribution.
        return true;
    }

    internal bool TryMessage(string huddleId, string message)
    {
        var checkpoint = _data.Huddles[huddleId];
        if (!checkpoint.Messages.Add(Hash(message))) return false;
        Save();
        return true;
    }
    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool ValidHash(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private void Save()
    {
        var temporary = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options)) { JsonSerializer.Serialize(file, _data); file.Flush(true); }
            File.Move(temporary, _path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public void Dispose() => _lease.Dispose();
}
