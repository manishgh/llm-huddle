using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Persistence.Postgres;

namespace LlmHuddle.Tests;

public sealed class BusOptionsAndRoutingTests
{
    [Theory]
    [InlineData("postgres://private-user:private-password@db.internal:5433/relay")]
    [InlineData("Host=db.internal;Database=relay;Username=private-user;Password=\"private;password\"")]
    public void DisplayTarget_Postgres_ExcludesCredentials(string target)
    {
        var options = BusConnectionOptions.Parse(target);
        Assert.Contains("db.internal", options.DisplayTarget);
        Assert.Contains("relay", options.DisplayTarget);
        Assert.DoesNotContain("private", options.DisplayTarget);
        Assert.DoesNotContain("private", options.ToString());
        Assert.DoesNotContain("Password", options.DisplayTarget);
    }

    [Fact]
    public void DisplayTarget_Http_ExcludesTokenAndUserInfo()
    {
        var options = BusConnectionOptions.Parse("https://private-user:private-password@relay.internal/?token=private-token");
        Assert.Equal("https://relay.internal", options.DisplayTarget);
        Assert.DoesNotContain("private", options.ToString());
    }

    [Fact]
    public void Parse_DefaultEmpty_ResolvesWorkspaceSqlitePath()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "mr-workspace-test");
        var opts = BusConnectionOptions.Parse(null, workspace);

        Assert.Equal(BusProviderKind.Sqlite, opts.Kind);
        Assert.Equal(Path.GetFullPath(Path.Combine(workspace, ".llm-huddle", "huddle.db")), opts.NormalizedTarget);
    }

    [Fact]
    public void Parse_PostgresUri_ConvertsToNpgsqlConnectionString()
    {
        var opts = BusConnectionOptions.Parse("postgres://huddle_user:s3cr3t%21@db.internal:5433/swarm_bus?sslmode=Require");

        Assert.Equal(BusProviderKind.Postgres, opts.Kind);
        Assert.Contains("Host=db.internal", opts.NormalizedTarget);
        Assert.Contains("Port=5433", opts.NormalizedTarget);
        Assert.Contains("Database=swarm_bus", opts.NormalizedTarget);
        Assert.Contains("Username=huddle_user", opts.NormalizedTarget);
        Assert.Contains("Password=s3cr3t!", opts.NormalizedTarget);
        Assert.Contains("Ssl Mode=Require", opts.NormalizedTarget);
    }

    [Fact]
    public void Parse_HttpUriWithToken_ExtractsCleanBaseUrlAndBearerToken()
    {
        var opts = BusConnectionOptions.Parse("http://localhost:5180/?token=my-team-secret");

        Assert.Equal(BusProviderKind.Http, opts.Kind);
        Assert.Equal("http://localhost:5180", opts.NormalizedTarget);
        Assert.Equal("my-team-secret", opts.ApiBearerToken);
    }

    [Fact]
    public void Parse_MemoryUri_ExtractsNamedHub()
    {
        var opts = BusConnectionOptions.Parse("memory://ephemeral-suite");

        Assert.Equal(BusProviderKind.Memory, opts.Kind);
        Assert.Equal("ephemeral-suite", opts.NormalizedTarget);
    }

    [Fact]
    public void PostgresClaimQuery_UsesForUpdateSkipLocked()
    {
        Assert.Contains("FOR UPDATE SKIP LOCKED", PostgresRelayStore.ClaimQuerySql);
        Assert.Contains("CREATE SEQUENCE IF NOT EXISTS llm_huddle_seq", PostgresRelayStore.SchemaDdl);
    }

    [Fact]
    public void AgentSelector_EnforcesRoleAndCrossFamilyExclusion()
    {
        var now = DateTimeOffset.UtcNow;
        var claudeReviewer = new AgentRegistration(
            "claude-1", "Claude", ModelFamily.Claude, "sonnet", AgentRole.Coder | AgentRole.Reviewer,
            BillingMode.SubscriptionInteractive, [], ".", now, now);
        var geminiReviewer = new AgentRegistration(
            "gemini-1", "Gemini", ModelFamily.Gemini, "gemini-pro", AgentRole.Reviewer,
            BillingMode.SubscriptionInteractive, [], ".", now, now);
        var codexCoderOnly = new AgentRegistration(
            "codex-1", "Codex", ModelFamily.CodexGpt, "codex", AgentRole.Coder,
            BillingMode.SubscriptionInteractive, [], ".", now, now);

        const string selector = "@role:Reviewer&!Claude";
        Assert.False(claudeReviewer.MatchesSelector(selector));
        Assert.True(geminiReviewer.MatchesSelector(selector));
        Assert.False(codexCoderOnly.MatchesSelector(selector));
    }

    [Theory]
    [InlineData("src/Auth/**", "src/Auth/TokenService.cs", true)]
    [InlineData("src/Auth/**", "src/Auth/Sub/Key.cs", true)]
    [InlineData("src/Auth/**", "src/Billing/Invoice.cs", false)]
    [InlineData("src/**", "src/Auth/**", true)]
    [InlineData("tests/Unit/*.cs", "tests/Integration/ApiTests.cs", false)]
    public void FileGlobMatcher_DetectsOverlappingScopesAccurately(string a, string b, bool expectedOverlap)
    {
        Assert.Equal(expectedOverlap, FileGlobMatcher.PatternsOverlap(a, b));
    }
}
