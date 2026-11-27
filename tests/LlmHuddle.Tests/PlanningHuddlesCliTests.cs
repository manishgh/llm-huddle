using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmHuddle.Cli.Server;

namespace LlmHuddle.Tests;

public sealed class PlanningHuddlesCliTests
{
    [Fact]
    public async Task OwnerSelectsRealParticipantsStartsReadsApprovesRequestsChangesAndStopsWithFreshVersions()
    {
        var fixture = new Handler();
        var result = await Run(fixture, "1\nparticipants\nstart\n1,2\nResearch rollback safely\nSTART\nlist\nread huddle-1\napprove huddle-1\nAPPROVE\nrequest-changes huddle-1\nPlease clarify recovery\nREQUEST CHANGES\nstop huddle-1\nOwner stopped\nSTOP\nquit\n");
        Assert.Equal(0, result.Exit); Assert.Empty(result.Error);
        var start = Assert.Single(fixture.Writes, w => w.Path == "/api/operator/projects/project-1/huddles");
        Assert.Equal(new[] { "carbon", "codex" }, start.Body.GetProperty("agentIds").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal("Research rollback safely", start.Body.GetProperty("goal").GetString());
        Assert.Equal(0, start.Body.GetProperty("planningBudgetUsd").GetDecimal());
        var decisions = fixture.Writes.Where(w => w.Path.EndsWith("/decision", StringComparison.Ordinal)).ToArray();
        Assert.Equal(new[] { "Approve", "RequestChanges", "Stop" }, decisions.Select(w => w.Body.GetProperty("decision").GetString()));
        Assert.Equal(new[] { 4, 4, 5 }, decisions.Select(w => w.Body.GetProperty("expectedRevision").GetInt32()));
        Assert.Equal("Please clarify recovery", decisions[1].Body.GetProperty("reason").GetString());
        Assert.Contains("Carbon", result.Output); Assert.Contains("Codex", result.Output);
        Assert.Contains("Plan discussion", result.Output); Assert.Contains("Planning", result.Output);
        Assert.Contains("All participants must accept", result.Output);
        Assert.Contains("work authorized: True", result.Output);
        Assert.DoesNotContain('\u001b', result.Output);
        Assert.DoesNotContain("private-test-password", result.Output + result.Error);
        Assert.False(Assert.Single(fixture.Writes, w => w.Path.EndsWith("/login", StringComparison.Ordinal)).Body.GetProperty("rememberMe").GetBoolean());
        Assert.Single(fixture.Writes, w => w.Path.EndsWith("/logout", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Paths, path => path.Contains("/launch", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("1\nstart\n1,1\nquit\n")]
    [InlineData("1\nstart\n1,99\nquit\n")]
    [InlineData("1\nstart\n1,2\nGoal\nyes\nquit\n")]
    [InlineData("1\nstart\n1,2\nGoal\n")]
    [InlineData("1\nstart\n1\nquit\n")]
    public async Task DuplicateUnknownUnconfirmedAndEofSelectionsNeverCreateHuddles(string input)
    {
        var fixture = new Handler(); Assert.Equal(0, (await Run(fixture, input)).Exit);
        Assert.DoesNotContain(fixture.Writes, w => w.Path.EndsWith("/huddles", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MeteredSelectionRequiresExplicitBudgetAndShowsServerCallAndTokenCaps()
    {
        var fixture = new Handler(); var result = await Run(fixture, "1\nstart\n1,3\nReview goal\n0.50\nSTART\nquit\n");
        Assert.Equal(0, result.Exit); Assert.Empty(result.Error);
        var start = Assert.Single(fixture.Writes, w => w.Path.EndsWith("/huddles", StringComparison.Ordinal));
        Assert.Equal(0.50m, start.Body.GetProperty("planningBudgetUsd").GetDecimal());
        Assert.Equal(new[] { "carbon", "api-reviewer" }, start.Body.GetProperty("agentIds").EnumerateArray().Select(a => a.GetString()));
        Assert.Contains("12 total API calls", result.Output); Assert.Contains("512 output tokens per call", result.Output);
        Assert.Contains("$0.5", result.Output);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("0.001")]
    [InlineData("26")]
    [InlineData("not-money")]
    public async Task MissingInsufficientAndOutOfPolicyApiBudgetsNeverStart(string budget)
    {
        var fixture = new Handler(); await Run(fixture, "1\nstart\n1,3\nGoal\n" + budget + "\nquit\n");
        Assert.DoesNotContain(fixture.Writes, w => w.Path.EndsWith("/huddles", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PartialPlanCannotBeApprovedAndEachOwnerActionRequiresOwnConfirmation()
    {
        var partial = new Handler { AllAccepted = false };
        var result = await Run(partial, "1\napprove huddle-1\nquit\n");
        Assert.Contains("every participant", result.Output);
        Assert.DoesNotContain(partial.Writes, w => w.Path.EndsWith("/decision", StringComparison.Ordinal));
        var cancelled = new Handler();
        await Run(cancelled, "1\napprove huddle-1\nyes\nrequest-changes huddle-1\nFeedback\nyes\nstop huddle-1\nReason\nyes\nquit\n");
        Assert.DoesNotContain(cancelled.Writes, w => w.Path.EndsWith("/decision", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AuthenticationFailureAndStaleMutationFailClosedWithoutAutomaticRetry()
    {
        var auth = new Handler { RejectLogin = true }; var failure = await Run(auth, "1\nstart\n");
        Assert.Equal(1, failure.Exit); Assert.Contains("Sign-in failed", failure.Error);
        Assert.DoesNotContain(auth.Paths, path => path.StartsWith("/api/operator", StringComparison.Ordinal));
        var stale = new Handler { RejectDecision = true }; var result = await Run(stale, "1\napprove huddle-1\nAPPROVE\nquit\n");
        Assert.Equal(0, result.Exit); Assert.Contains("HTTP 409", result.Error);
        Assert.Single(stale.Writes, w => w.Path.EndsWith("/decision", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("http://user:password@127.0.0.1:5180")]
    [InlineData("http://127.0.0.1:5180/private")]
    public async Task InvalidNodeOriginsAreRejectedBeforePasswordRead(string origin) =>
        Assert.Equal(1, await PlanningHuddlesCli.RunAsync(origin, _ => throw new InvalidOperationException("Must not read credentials")));

    private static async Task<(int Exit, string Output, string Error)> Run(Handler handler, string script)
    {
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:5180") };
        using var output = new StringWriter(); using var error = new StringWriter();
        var code = await PlanningHuddlesCli.RunSessionAsync(http, _ => "private-test-password", new StringReader(script), output, error);
        return (code, output.ToString(), error.ToString());
    }
    private sealed class Handler : HttpMessageHandler
    {
        internal readonly List<string> Paths = [];
        internal readonly List<(string Path, JsonElement Body)> Writes = [];
        internal bool RejectLogin, RejectDecision;
        internal bool AllAccepted = true;
        private int _revision = 4;
        private string _state = "Planning";
        private object Huddle() => new { huddleId = "huddle-1", projectId = "project-1", goal = "Safe plan \u001b[31m", revision = _revision,
            state = _state, planningExpiresAtUtc = "2026-11-24", allRolesProposed = true, allAccepted = AllAccepted,
            workAuthorized = _state == "Approved", participants = new[] {
                new { agentId = "carbon", role = "Researcher", contribution = "Analyze rollback", acceptedRevision = AllAccepted ? _revision : (int?)null, remainingContributions = 18 },
                new { agentId = "codex", role = "Reviewer", contribution = "Check findings", acceptedRevision = (int?)_revision, remainingContributions = 18 } } };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery; Paths.Add(path);
            JsonElement body = default;
            if (request.Method == HttpMethod.Post)
            {
                body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone(); Writes.Add((path, body));
            }
            if (path == "/api/dashboard/setup") return Reply(new { configured = true });
            if (path == "/api/dashboard/login") return Reply(new { authenticated = !RejectLogin }, RejectLogin ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
            if (path == "/api/dashboard/logout") return Reply(new { authenticated = false });
            if (path == "/api/operator/projects") return Reply(new { items = new[] { new { projectId = "project-1", name = "Existing project" } } });
            if (path == "/api/operator/planning-participants") return Reply(new { items = new[] {
                new { agentId = "carbon", displayName = "Carbon", registered = true, listening = true, canLaunch = false, metered = false, maxCallReserveUsd = 0m },
                new { agentId = "codex", displayName = "Codex", registered = false, listening = false, canLaunch = true, metered = false, maxCallReserveUsd = 0m },
                new { agentId = "api-reviewer", displayName = "Configured API reviewer", registered = false, listening = false, canLaunch = false, metered = true, maxCallReserveUsd = 0.02m }
            }, maxCalls = 12, outputCap = 512 });
            if (path == "/api/operator/projects/project-1/huddles") return request.Method == HttpMethod.Post ? Reply(Huddle()) : Reply(new { items = new[] { Huddle() } });
            if (path == "/api/operator/projects/project-1/huddles/huddle-1") return Reply(new { huddle = Huddle(),
                events = new[] { new { sequence = 1, revision = 4, actorId = "carbon", kind = "planning.discussion", message = "Plan discussion" } },
                budget = new { limitUsd = 0.50m, reservedUsd = 0.02m, calls = 1, maxCalls = 12, outputCap = 512 } });
            if (path.EndsWith("/decision", StringComparison.Ordinal))
            {
                if (RejectDecision) return Reply(new { error = "Stale revision" }, HttpStatusCode.Conflict);
                _state = body.GetProperty("decision").GetString() switch { "Approve" => "Approved", "Stop" => "Stopped", _ => "ChangesRequested" };
                if (_state == "ChangesRequested") _revision++;
                return Reply(Huddle());
            }
            return Reply(new { error = "Unexpected path" }, HttpStatusCode.NotFound);
        }
        private static HttpResponseMessage Reply(object value, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(value) };
    }
}
