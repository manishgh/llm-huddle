using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace LlmHuddle.Cli.Server;

internal static class StudioEndpoints
{
    internal sealed record Lookup(string Reference, bool AllowRead);
    private sealed record Plugin(string Name, string Scope, string? Token, string? Resource, string Setup, string Example)
    {
        public bool Configured => !string.IsNullOrWhiteSpace(Token) && !string.IsNullOrWhiteSpace(Resource);
    }

    private static string? Env(string name)
    {
        var key = "HUDDLE_" + name;
        var value = Environment.GetEnvironmentVariable(key)?.Trim();
        if (name.EndsWith("_SECRET") || name.EndsWith("_TOKEN") || name.EndsWith("_KEY"))
            Environment.SetEnvironmentVariable(key, null);
        return value;
    }
    private static Plugin[] Plugins() =>
    [
        new("GitHub", "Read issue or PR", Env("GITHUB_TOKEN"), Env("GITHUB_REPO"),
            "HUDDLE_GITHUB_TOKEN and HUDDLE_GITHUB_REPO (owner/repo)", "Issue or PR number"),
        new("Linear", "Read issue", Env("LINEAR_KEY"), Env("LINEAR_TEAM"),
            "HUDDLE_LINEAR_KEY and HUDDLE_LINEAR_TEAM (team key)", "Team key and number, e.g. ENG-42"),
        new("Sentry", "Read issue", Env("SENTRY_TOKEN"), Env("SENTRY_ORG"),
            "HUDDLE_SENTRY_TOKEN and HUDDLE_SENTRY_ORG (slug)", "Numeric issue ID")
    ];

    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 2_000_000
    };

    internal static void Map(RouteGroupBuilder owner, RouteGroupBuilder rooms, CancellationToken shutdown)
    {
        var plugins = Plugins();
        new StudioOAuth(Client, shutdown, Env).Map(owner);
        owner.MapGet("/studio", async (ICollaborationService projects, PlanningHuddleStore store, CancellationToken ct) =>
        {
            var owned = (await projects.ListProjectsAsync(ct: ct)).Where(p => p.RequestedByUserId == Environment.UserName)
                .Select(p => new { p.ProjectId, p.Name }).ToArray();
            var threads = store.StudioThreads(owned.Select(p => p.ProjectId).ToHashSet(StringComparer.Ordinal));
            return Results.Ok(new
            {
                projects = owned,
                threads = threads.Where(t => t.ParentId is null),
                plans = threads.Where(t => t.ParentId is not null),
                plugins = plugins.Select(p => new { p.Name, p.Scope, p.Configured, p.Setup, p.Example,
                    resource = p.Configured ? p.Resource : null })
            });
        });

        // These are POSTs under the existing owner/project checks. Opening a room never contacts providers.
        rooms.MapPost("/{huddleId}/plugins/{name}", async (string projectId, string huddleId, string name,
            Lookup input, PlanningHuddleStore store, NativeDestinationStore destinations, CancellationToken ct) =>
        {
            if (!input.AllowRead) return Results.BadRequest(new { error = "Allow this read first." });
            if (store.Get(projectId, huddleId) is null) return Results.NotFound();
            try
            {
                if (name == "Git") return await GitStatus(destinations.GetProjectWorkingFolder(projectId), ct);
                var plugin = plugins.SingleOrDefault(p => p.Name == name);
                if (plugin is null) return Results.NotFound();
                if (!plugin.Configured) return Results.Conflict(new { error = "Configure " + plugin.Setup + " and restart Huddle." });
                return await ReadIssue(plugin, input.Reference?.Trim() ?? "", ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or
                OperationCanceledException or System.ComponentModel.Win32Exception or IOException or FormatException or InvalidOperationException)
            {
                return Results.Json(new { error = "Read failed. Check the resource, permission and provider availability." }, statusCode: 502);
            }
        });
    }

    private static async Task<IResult> ReadIssue(Plugin p, string reference, CancellationToken ct)
    {
        var scope = p.Resource!;
        var number = Regex.IsMatch(reference, @"^[1-9][0-9]{0,18}$");
        using var request = new HttpRequestMessage();
        request.Headers.UserAgent.ParseAdd("llm-huddle/1.0");
        request.Headers.Accept.ParseAdd("application/json");
        switch (p.Name)
        {
            case "GitHub" when number && Regex.IsMatch(scope, @"^[\w-]+/[\w-][\w.-]*$"):
                request.RequestUri = new Uri($"https://api.github.com/repos/{scope}/issues/{reference}");
                break;
            case "Sentry" when number && Regex.IsMatch(scope, @"^[a-zA-Z0-9_-]+$"):
                request.RequestUri = new Uri($"https://sentry.io/api/0/organizations/{scope}/issues/{reference}/");
                break;
            case "Linear" when Regex.IsMatch(reference, @"^[A-Z][A-Z0-9]{0,24}-[1-9][0-9]{0,12}$")
                && reference.Split('-')[0].Equals(scope, StringComparison.OrdinalIgnoreCase):
                request.RequestUri = new Uri("https://api.linear.app/graphql");
                request.Method = HttpMethod.Post;
                request.Content = JsonContent.Create(new
                {
                    query = "query Lookup($id: String!) { issue(id: $id) { identifier title state { name } team { key } } }",
                    variables = new { id = reference }
                });
                break;
            default:
                return Results.BadRequest(new { error = "Check your configured resource and enter " + p.Example + "." });
        }
        if (p.Name == "Linear") request.Headers.Add("Authorization", p.Token!);
        else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", p.Token!);
        using var response = await Client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            return Results.Json(new { error = $"{p.Name} returned HTTP {(int)response.StatusCode}. Check access and ID." }, statusCode: 502);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        var item = doc.RootElement;
        if (p.Name == "Linear")
        {
            item = item.GetProperty("data").GetProperty("issue");
            if (!scope.Equals(item.GetProperty("team").GetProperty("key").GetString(), StringComparison.OrdinalIgnoreCase))
                return Results.NotFound();
        }
        var state = p.Name switch
        {
            "Sentry" => item.GetProperty("status").GetString(),
            "Linear" => item.GetProperty("state").GetProperty("name").GetString(),
            _ => item.GetProperty("state").GetString()
        };
        var title = item.GetProperty("title").GetString() ?? "";
        return Results.Ok(new { summary = $"{p.Name} · {scope} · {reference} · {state}\n{title[..Math.Min(title.Length, 500)]}" });
    }

    private static async Task<IResult> GitStatus(string? folder, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || !Path.Exists(Path.Combine(folder, ".git")))
            return Results.BadRequest(new { error = "Set the project working folder to a Git repository root." });
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = folder, UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true,
            ArgumentList = { "--no-optional-locks", "-c", "core.fsmonitor=false", "status", "--porcelain=v1",
                "--branch", "--untracked-files=normal", "--ignore-submodules=all" }
        };
        using var process = Process.Start(start)!;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var registration = deadline.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
        });
        var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
        var lines = new List<string>();
        int changes = 0, conflicts = 0;
        while (await process.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
        {
            if (line.Length < 2) continue;
            if (!line.StartsWith("##", StringComparison.Ordinal)) changes++;
            if (line[..2] is "DD" or "AU" or "UD" or "UA" or "DU" or "AA" or "UU") conflicts++;
            if (lines.Count < 101) lines.Add(line);
        }
        await process.WaitForExitAsync(deadline.Token);
        await stderr;
        if (process.ExitCode != 0) return Results.Conflict(new { error = "Git could not read this working folder. Check repository ownership and access." });
        return Results.Ok(new { summary = $"{changes} changed · {conflicts} conflicts\n" + string.Join('\n', lines)
            + (changes > 100 ? "\nShowing the first 100 paths." : "") });
    }
}
