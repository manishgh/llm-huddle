using System.Diagnostics;
using LlmHuddle.Cli.Worker;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Execution;
using LlmHuddle.Infrastructure.Persistence;

namespace LlmHuddle.Tests;

public sealed class SwarmWorkerExecutionTests
{
    private sealed class FileWritingBackend : IModelBackend
    {
        public string Kind => "cli";
        public int Invocations { get; private set; }

        public async Task<ModelExecutionResult> ExecuteAsync(ModelBackendProfile profile, CompiledPrompt prompt,
            string? workingDirectory = null, CancellationToken ct = default)
        {
            Invocations++;
            await File.WriteAllTextAsync(Path.Combine(workingDirectory!, "result.txt"), "done", ct);
            return new ModelExecutionResult(true, false, "Created result.txt", 12, 0, 0, 3);
        }
    }

    [Fact]
    public async Task IdenticalSwarmTasks_ExecuteInBothAssignedGitWorktrees()
    {
        var repo = Directory.CreateTempSubdirectory("llm-huddle-swarm-");
        try
        {
            await RunGitAsync(repo.FullName, "init", "--quiet");
            await RunGitAsync(repo.FullName, "-c", "user.name=Test", "-c", "user.email=test@example.org",
                "commit", "--allow-empty", "--no-gpg-sign", "-m", "baseline");
            var manager = new GitWorktreeManager();
            var (store, notifier) = RelayBusFactory.Create(BusConnectionOptions.Parse($"memory://swarm-{Guid.NewGuid():N}"));
            var config = new RelayWorkspaceConfig();
            var backend = new FileWritingBackend();
            var coordinator = new RelayCoordinatorService(store, notifier, [backend], new ProcessPreflightRunner(), manager, config);
            var tasks = new List<SwarmTask>();
            foreach (var id in new[] { "task-a", "task-b" })
            {
                var worktree = Assert.IsType<WorktreeInfo>(await manager.TryCreateWorktreeAsync(repo.FullName, id));
                var now = DateTimeOffset.UtcNow;
                tasks.Add(new SwarmTask(id, "thread", "Write result", "Create result.txt", AgentRole.Coder, null,
                    [], ["result.txt"], SwarmTaskState.Ready, null, worktree.WorktreePath, worktree.BranchName,
                    [], null, now, now));
            }
            await coordinator.PublishSwarmPlanAsync("thread", "Repeat in separate worktrees", tasks);
            const string instruction = "Task: Write result\n\nCreate result.txt\n\nLeased file globs: result.txt";
            var legacyKey = DeduplicationKeyBuilder.BuildReviewOrAnalysisKey("swarm-task", instruction + "\n",
                null, "cmrp-v1", ModelFamily.CodexGpt);
            var cachedAt = DateTimeOffset.UtcNow;
            var legacyEntry = new CachedInferenceEntry(legacyKey, "swarm-task", ModelFamily.CodexGpt,
                config.Profiles["codex-cli"].ModelId, "Completed yesterday", 12, 3, cachedAt, cachedAt.AddHours(12));
            await store.PutCachedInferenceAsync(legacyEntry);
            var worker = new RelayAutonomousWorker(coordinator, "coder", config.Profiles["codex-cli"], AgentRole.Coder, false);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var running = worker.RunLoopAsync(stop.Token);
            try
            {
                while ((await store.ListSwarmTasksAsync("thread", stop.Token))
                       .Any(t => t.State is not (SwarmTaskState.Completed or SwarmTaskState.Failed)))
                {
                    await Task.Delay(10, stop.Token);
                }
                Assert.Equal(2, backend.Invocations);
                Assert.All(await store.ListSwarmTasksAsync("thread"), t => Assert.Equal(SwarmTaskState.Completed, t.State));
                foreach (var task in tasks)
                {
                    Assert.Equal("done", await File.ReadAllTextAsync(Path.Combine(task.WorktreePath!, "result.txt")));
                }
                var usage = await store.GetCostTelemetryReportAsync("thread");
                Assert.Equal(2, usage.TotalInvocations);
                Assert.Equal(0, usage.DeduplicatedHits);
                Assert.Equal(legacyEntry, await store.TryGetCachedInferenceAsync(legacyKey));
            }
            finally
            {
                await stop.CancelAsync();
                try { await running; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
        finally
        {
            foreach (var file in repo.EnumerateFiles("*", SearchOption.AllDirectories))
                file.IsReadOnly = false;
            repo.Delete(recursive: true);
        }
    }

    private static async Task RunGitAsync(string directory, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var git = Process.Start(start)!;
        await git.WaitForExitAsync();
        Assert.Equal(0, git.ExitCode);
    }
}
