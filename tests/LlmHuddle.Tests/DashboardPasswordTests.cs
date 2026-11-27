using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;

namespace LlmHuddle.Tests;

public sealed class DashboardPasswordTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llm-huddle-password-test-" + Guid.NewGuid().ToString("N"));
    private string Workspace => Path.Combine(_root, "workspace");
    private string Credentials => Path.Combine(_root, "credentials");
    private const string Password = "human chosen password Ω 123";
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private LocalDashboardPassword Store(TimeProvider? clock = null) => new(Workspace, clock, Credentials);

    [Fact]
    public void PasswordUsesSaltedBoundedPbkdf2AndGeneratedCopyIsPrivateAndRemovedForCustomPassword()
    {
        var store = Store(); Assert.False(store.IsConfigured);
        Assert.Throws<ArgumentException>(() => store.SetPassword(new string('x', 11)));
        Assert.Throws<ArgumentException>(() => store.SetPassword(new string('x', 257)));
        store.SetPassword(Password); Assert.True(store.Verify(Password)); Assert.False(store.Verify(Password + "wrong"));
        var path = Path.Combine(Credentials, "dashboard-password.json");
        var first = File.ReadAllText(path); Assert.DoesNotContain(Password, first);
        using (var json = JsonDocument.Parse(first)) Assert.True(json.RootElement.GetProperty("Iterations").GetInt32() >= 600_000);
        store.SetPassword(Password); Assert.NotEqual(first, File.ReadAllText(path));
        var generatedPath = store.SetGeneratedPassword();
        Assert.StartsWith(Credentials, generatedPath);
        Assert.True(store.Verify(File.ReadAllText(generatedPath)));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(generatedPath));
        }
        store.SetPassword("            "); Assert.True(store.Verify("            "));
        Assert.False(File.Exists(generatedPath));
        Assert.Throws<InvalidOperationException>(() => new LocalDashboardPassword(Workspace, credentialDirectory: Path.Combine(Workspace, ".secrets")));
    }

    [Fact]
    public void SessionsPersistAcrossInstancesExpireRevokeAndInvalidateOnDurablePasswordRotation()
    {
        var clock = new Clock(); var store = Store(clock); store.SetPassword(Password);
        var session = store.Login(Password, true, "127.0.0.1").Session!;
        Assert.Equal(clock.Now.AddDays(30), session.ExpiresAtUtc);
        Assert.True(Store(clock).VerifySession(session.Token, out _));
        Assert.DoesNotContain(session.Token, Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(Credentials, "dashboard-sessions.db"))));
        Store(clock).RevokeSession(session.Token); Assert.False(store.VerifySession(session.Token, out _));
        var expiring = store.Login(Password, true, "127.0.0.1").Session!;
        clock.Now = clock.Now.AddDays(31); Assert.False(Store(clock).VerifySession(expiring.Token, out _));
        var rotating = store.Login(Password, false, "127.0.0.1").Session!;
        Store(clock).SetPassword("a replacement human password");
        Assert.False(store.VerifySession(rotating.Token, out _));
        Assert.False(store.Verify(Password)); Assert.True(store.Verify("a replacement human password"));
    }

    [Fact]
    public void FailedAuthenticationIsThrottledWithoutRejectingUnicodeAndSpaces()
    {
        var clock = new Clock(); var store = Store(clock); store.SetPassword(Password);
        for (var i = 0; i < 5; i++) Assert.Equal(DashboardLoginStatus.InvalidCredentials, store.Login("wrong password", false, "remote").Status);
        Assert.Equal(DashboardLoginStatus.Throttled, store.Login(Password, false, "remote").Status);
        clock.Now = clock.Now.AddSeconds(61);
        Assert.Equal(DashboardLoginStatus.Success, store.Login(Password, false, "remote").Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrowserUsesStrictHttpOnlyCookieAndNeitherInternalNorAgentKeysAuthenticateDashboard(bool rememberMe)
    {
        var passwords = Store(); passwords.SetPassword(Password);
        var security = new HubSecurityOptions("agent-test-key", "node-signing-test-key") { DashboardPassword = passwords };
        await using var app = RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse("memory://password-" + Guid.NewGuid().ToString("N")),
            new RelayWorkspaceConfig { ResolvedWorkspaceRoot = Workspace }, "http://127.0.0.1:0", securityOptions: security);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(address) };
            using var setup = JsonDocument.Parse(await client.GetStringAsync("/api/dashboard/setup"));
            Assert.True(setup.RootElement.GetProperty("configured").GetBoolean());
            foreach (var rejected in new[] { security.OperatorKey, security.AgentKey })
            {
                using var denied = new HttpRequestMessage(HttpMethod.Get, "/api/operator/projects");
                denied.Headers.Authorization = new("Bearer", rejected);
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(denied)).StatusCode);
            }
            using var missingOrigin = new HttpRequestMessage(HttpMethod.Post, "/api/dashboard/login") { Content = JsonContent.Create(new { password = Password, rememberMe }) };
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(missingOrigin)).StatusCode);
            using var login = new HttpRequestMessage(HttpMethod.Post, "/api/dashboard/login") { Content = JsonContent.Create(new { password = Password, rememberMe }) };
            login.Headers.Add("Origin", address);
            using var response = await client.SendAsync(login); Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(); Assert.DoesNotContain(Password, body); Assert.DoesNotContain("token", body, StringComparison.OrdinalIgnoreCase);
            var header = Assert.Single(response.Headers.GetValues("Set-Cookie"));
            Assert.Contains("httponly", header, StringComparison.OrdinalIgnoreCase); Assert.Contains("samesite=strict", header, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=/api", header, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("domain=", header, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(rememberMe, header.Contains("max-age=", StringComparison.OrdinalIgnoreCase));
            var cookie = header.Split(';')[0];
            client.DefaultRequestHeaders.Add("Cookie", cookie);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/operator/projects")).StatusCode);
            using var status = JsonDocument.Parse(await client.GetStringAsync("/api/dashboard/status"));
            Assert.True(status.RootElement.GetProperty("authenticated").GetBoolean());
            using var crossOrigin = new HttpRequestMessage(HttpMethod.Post, "/api/dashboard/logout"); crossOrigin.Headers.Add("Origin", "https://attacker.invalid");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(crossOrigin)).StatusCode);
            using var logout = new HttpRequestMessage(HttpMethod.Post, "/api/dashboard/logout"); logout.Headers.Add("Origin", address);
            using var loggedOut = await client.SendAsync(logout); Assert.Equal(HttpStatusCode.OK, loggedOut.StatusCode);
            Assert.Contains("expires=", Assert.Single(loggedOut.Headers.GetValues("Set-Cookie")), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/operator/projects")).StatusCode);
        }
        finally { await app.StopAsync(); }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
