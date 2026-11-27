using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmHuddle.Cli.Server;

namespace LlmHuddle.Tests;

public sealed class ConnectedChatsCliTests
{
    [Fact]
    public async Task OperatorSelectsTwoChatsReviewsTermsBrowsesAndExplicitlyRevokes()
    {
        var handler = new FixtureHandler();
        var (exit, output, error) = await Run(handler,
            "1\nconnect\n1\n2\nplanner\nreviewer\nCheck concurrency\nCONNECT\nconnections\nmessages connection-1\nrevoke connection-1\nREVOKE\nquit\n");
        Assert.Equal(0, exit);
        Assert.Empty(error);
        var create = Assert.Single(handler.Writes, w => w.Path.EndsWith("/chat-connections", StringComparison.Ordinal));
        Assert.Equal("chat-codex", create.Payload.GetProperty("leftChatId").GetString());
        Assert.Equal("chat-gemini", create.Payload.GetProperty("rightChatId").GetString());
        Assert.Equal("planner", create.Payload.GetProperty("leftRole").GetString());
        Assert.Equal("reviewer", create.Payload.GetProperty("rightRole").GetString());
        Assert.Equal("Check concurrency", create.Payload.GetProperty("assignment").GetString());
        Assert.Single(handler.Writes, w => w.Path.EndsWith("/revoke", StringComparison.Ordinal));
        Assert.Contains("Codex", output);
        Assert.Contains("Gemini", output);
        Assert.Contains("Project hint", output);
        Assert.Contains("2026-11-23", output);
        Assert.Contains("chat-codex", output);
        Assert.Contains("agent-gemini", output);
        Assert.Contains("Shared evidence", output);
        Assert.DoesNotContain('\u001b', output);
        Assert.DoesNotContain("operator-test-password", output + error);
        Assert.False(Assert.Single(handler.Writes, w => w.Path.EndsWith("/login", StringComparison.Ordinal)).Payload.GetProperty("rememberMe").GetBoolean());
        Assert.Single(handler.Writes, w => w.Path.EndsWith("/logout", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("1\nconnect\n1\n1\nquit\n")]
    [InlineData("1\nconnect\n1\n2\nplanner\nreviewer\nCheck concurrency\nyes\nquit\n")]
    [InlineData("1\nconnect\n1\n2\nplanner\nreviewer\nCheck concurrency\n")]
    [InlineData("1\nconnect\n99\nquit\n")]
    public async Task DuplicateInvalidCancelledAndEofSelectionsNeverCreateConnections(string script)
    {
        var handler = new FixtureHandler();
        Assert.Equal(0, (await Run(handler, script)).Exit);
        Assert.DoesNotContain(handler.Writes, w => w.Path.EndsWith("/chat-connections", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Writes, w => w.Path.EndsWith("/revoke", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RevocationRequiresItsOwnConfirmation()
    {
        var handler = new FixtureHandler();
        var result = await Run(handler, "1\nrevoke connection-1\nyes\nquit\n");
        Assert.Equal(0, result.Exit);
        Assert.Contains("not changed", result.Output);
        Assert.DoesNotContain(handler.Writes, w => w.Path.EndsWith("/revoke", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AuthenticationFailureCannotReachProjectOrConnectionOperations()
    {
        var handler = new FixtureHandler { RejectLogin = true };
        var result = await Run(handler, "1\nconnect\n");
        Assert.Equal(1, result.Exit);
        Assert.Contains("Sign-in failed", result.Error);
        Assert.DoesNotContain(handler.Paths, p => p.StartsWith("/api/operator", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Writes, w => w.Path.EndsWith("/logout", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeclinedCreationIsNotRetriedAndProjectPagesRemainSelectable()
    {
        var handler = new FixtureHandler { RejectCreation = true, PaginateProjects = true };
        var result = await Run(handler, "project-2\nconnect\n1\n2\nplanner\nreviewer\nCheck concurrency\nCONNECT\nquit\n");
        Assert.Equal(0, result.Exit);
        Assert.Contains("HTTP 409", result.Error);
        Assert.Contains("/api/operator/projects?offset=1", handler.Paths);
        Assert.Single(handler.Writes, w => w.Path == "/api/operator/projects/project-2/chat-connections");
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("http://127.0.0.1:5180/path")]
    [InlineData("http://user:secret@127.0.0.1:5180")]
    public async Task InvalidNodeOriginsAreRejectedBeforeReadingPassword(string address)
    {
        Assert.Equal(1, await ConnectedChatsCli.RunAsync(address, _ => throw new InvalidOperationException("Must not read password")));
    }

    private static async Task<(int Exit, string Output, string Error)> Run(FixtureHandler handler, string script)
    {
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:5180") };
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await ConnectedChatsCli.RunSessionAsync(http, _ => "operator-test-password", new StringReader(script), output, error);
        return (exit, output.ToString(), error.ToString());
    }

    private sealed class FixtureHandler : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public List<(string Path, JsonElement Payload)> Writes { get; } = [];
        public bool RejectLogin;
        public bool RejectCreation;
        public bool PaginateProjects;
        private static object Connection => new { connectionId = "connection-1", leftChatId = "chat-codex", rightChatId = "chat-gemini",
            leftRole = "planner", rightRole = "reviewer", assignment = "Check concurrency", createdAtUtc = "2026-11-23T00:00:00Z", revokedAtUtc = (string?)null };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(request.RequestUri.PathAndQuery);
            if (request.Method == HttpMethod.Post)
            {
                Writes.Add((path, JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(cancellationToken))));
                if (path.EndsWith("/login", StringComparison.Ordinal)) return RejectLogin ? new(HttpStatusCode.Unauthorized) : Json(new { authenticated = true });
                if (path.EndsWith("/logout", StringComparison.Ordinal) || path.EndsWith("/revoke", StringComparison.Ordinal)) return new(HttpStatusCode.NoContent);
                return RejectCreation ? new(HttpStatusCode.Conflict) : Json(Connection);
            }
            if (path == "/api/dashboard/setup") return Json(new { configured = true });
            if (path == "/api/operator/projects")
            {
                if (request.RequestUri.Query.Length > 0) return Json(new { items = new[] { new { projectId = "project-2", name = "Second project", description = "Existing project" } } });
                return Json(new { items = new[] { new { projectId = "project-1", name = "First project", description = "Existing project" } }, nextOffset = PaginateProjects ? (int?)1 : null });
            }
            if (path == "/api/operator/connected-chats") return Json(new { items = new[] {
                new { chatId = "chat-codex", agentId = "agent-codex", host = "Codex", title = "Code discussion", projectHint = "Project hint", lastActiveUtc = "2026-11-23T00:00:00Z" },
                new { chatId = "chat-gemini", agentId = "agent-gemini", host = "Gemini", title = "Review discussion", projectHint = "Project hint", lastActiveUtc = "2026-11-23T00:00:00Z" } } });
            if (path.EndsWith("/messages", StringComparison.Ordinal)) return Json(new { items = new[] { new {
                sequence = 9, chatId = "chat-codex", agentId = "agent-codex", message = "Shared evidence\u001b[31m", createdAtUtc = "2026-11-23T00:00:00Z" } } });
            if (path.EndsWith("/chat-connections", StringComparison.Ordinal)) return Json(new { items = new[] { Connection } });
            return new(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
