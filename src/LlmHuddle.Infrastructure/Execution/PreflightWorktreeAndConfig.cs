using System.Diagnostics;
using System.Text;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Infrastructure.Persistence;

namespace LlmHuddle.Infrastructure.Execution;

public sealed class ProcessPreflightRunner : IPreflightRunner
{
    public async Task<PreflightResult> RunAsync(
        IReadOnlyList<string> commands,
        string workingDirectory,
        CancellationToken ct = default)
    {
        if (commands.Count == 0)
        {
            return new PreflightResult(true, 0, "No preflight commands configured.");
        }

        var outputSb = new StringBuilder();
        var isWindows = OperatingSystem.IsWindows();

        foreach (var command in commands)
        {
            var psi = new ProcessStartInfo
            {
                FileName = isWindows ? "cmd.exe" : "/bin/sh",
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            if (isWindows)
            {
                psi.ArgumentList.Add("/c");
                psi.ArgumentList.Add(command);
            }
            else
            {
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(command);
            }

            using var proc = Process.Start(psi)
                             ?? throw new InvalidOperationException($"Failed to launch preflight shell for '{command}'.");

            var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
            var stderr = await proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            outputSb.AppendLine($"$ {command} (exit {proc.ExitCode})");
            if (!string.IsNullOrWhiteSpace(stdout))
            {
                outputSb.AppendLine(stdout.Trim());
            }

            if (!string.IsNullOrWhiteSpace(stderr))
            {
                outputSb.AppendLine(stderr.Trim());
            }

            if (proc.ExitCode != 0)
            {
                return new PreflightResult(false, proc.ExitCode, outputSb.ToString().Trim());
            }
        }

        return new PreflightResult(true, 0, outputSb.ToString().Trim());
    }
}

public sealed class GitWorktreeManager : IWorktreeManager
{
    public async Task<WorktreeInfo?> TryCreateWorktreeAsync(
        string repoRoot,
        string taskId,
        CancellationToken ct = default)
    {
        var check = await RunGitAsync(repoRoot, ["rev-parse", "--is-inside-work-tree"], ct);
        if (check.ExitCode != 0)
        {
            return null;
        }

        var safeId = new string(taskId.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        var branchName = $"relay/{safeId}";
        var worktreePath = Path.GetFullPath(Path.Combine(repoRoot, ".llm-huddle", "worktrees", safeId));
        Directory.CreateDirectory(Path.GetDirectoryName(worktreePath)!);

        if (Directory.Exists(worktreePath))
        {
            return new WorktreeInfo(taskId, branchName, worktreePath);
        }

        var add = await RunGitAsync(repoRoot, ["worktree", "add", "-B", branchName, worktreePath], ct);
        return add.ExitCode == 0 ? new WorktreeInfo(taskId, branchName, worktreePath) : null;
    }

    public async Task<string> CaptureGitDiffAsync(
        string workingDirectory,
        string? baseRef = null,
        CancellationToken ct = default)
    {
        var args = string.IsNullOrWhiteSpace(baseRef)
            ? new[] { "diff", "HEAD" }
            : new[] { "diff", baseRef };
        var res = await RunGitAsync(workingDirectory, args, ct);
        return res.ExitCode == 0 ? res.Stdout : string.Empty;
    }

    public async Task RemoveWorktreeAsync(
        string repoRoot,
        string worktreePath,
        CancellationToken ct = default)
    {
        await RunGitAsync(repoRoot, ["worktree", "remove", "--force", worktreePath], ct);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return (-1, string.Empty, "Could not start git.");
            }

            var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
            var stderr = await proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return (proc.ExitCode, stdout, stderr);
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }
    }
}

public static class WorkspaceConfigLoader
{
    public const string DefaultConfigRelativePath = ".llm-huddle/config.json";

    public static string GetConfigPath(string? workspaceRoot = null)
    {
        var root = string.IsNullOrWhiteSpace(workspaceRoot)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(workspaceRoot);
        return Path.Combine(root, DefaultConfigRelativePath);
    }

    public static async Task<RelayWorkspaceConfig> LoadOrDefaultAsync(
        string? workspaceRoot = null,
        CancellationToken ct = default)
    {
        var path = GetConfigPath(workspaceRoot);
        if (!File.Exists(path))
        {
            return new RelayWorkspaceConfig { ResolvedWorkspaceRoot = Path.GetDirectoryName(Path.GetDirectoryName(path)) };
        }

        var json = await File.ReadAllTextAsync(path, ct);
        var config = RelayJson.Deserialize<RelayWorkspaceConfig>(json);
        config.ResolvedWorkspaceRoot = Path.GetDirectoryName(Path.GetDirectoryName(path));
        return config;
    }

    public static async Task<string> SaveAsync(
        RelayWorkspaceConfig config,
        string? workspaceRoot = null,
        CancellationToken ct = default)
    {
        var path = GetConfigPath(workspaceRoot);
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var json = System.Text.Json.JsonSerializer.Serialize(config, RelayJson.IndentedOptions);
        await File.WriteAllTextAsync(path, json, ct);
        return path;
    }
}
