using LlmHuddle.Core.Configuration;

namespace LlmHuddle.Infrastructure;

public static class WorkspaceConfigLoader
{
    public const string StateDirectoryName = ".llm-huddle";
    public const string DefaultConfigRelativePath = StateDirectoryName + "/config.json";

    public static string GetConfigPath(string? workspaceRoot = null) =>
        Path.Combine(ResolveRoot(workspaceRoot), StateDirectoryName, "config.json");

    /// <summary>Path of a node database or state file under <c>.llm-huddle/</c>.</summary>
    public static string StatePath(WorkspaceConfig config, string fileName) =>
        Path.Combine(config.ResolvedWorkspaceRoot ?? Directory.GetCurrentDirectory(), StateDirectoryName, fileName);

    public static async Task<WorkspaceConfig> LoadOrDefaultAsync(string? workspaceRoot = null, CancellationToken ct = default)
    {
        var root = ResolveRoot(workspaceRoot);
        var path = GetConfigPath(root);
        var config = File.Exists(path)
            ? HuddleJson.Deserialize<WorkspaceConfig>(await File.ReadAllTextAsync(path, ct))
            : new WorkspaceConfig();
        config.ResolvedWorkspaceRoot = root;
        return config;
    }

    public static async Task<string> SaveAsync(WorkspaceConfig config, string? workspaceRoot = null, CancellationToken ct = default)
    {
        var path = GetConfigPath(workspaceRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(config, HuddleJson.IndentedOptions), ct);
        return path;
    }

    private static string ResolveRoot(string? workspaceRoot) =>
        string.IsNullOrWhiteSpace(workspaceRoot) ? Directory.GetCurrentDirectory() : Path.GetFullPath(workspaceRoot);
}
