using System.Text.RegularExpressions;
using LlmHuddle.Cli.Server;

namespace LlmHuddle.Tests;

public sealed class DashboardFirstRunTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "huddle-first-login-" + Guid.NewGuid().ToString("N"));
    private readonly Uri _node = new("http://127.0.0.1:5180");
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private LocalDashboardPassword Store() => new(Path.Combine(_root, "workspace"), credentialDirectory: Path.Combine(_root, "private"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyOwnerDesktopTicketCanCompleteFirstSetup(bool generate)
    {
        var passwords = Store();
        var setup = new DashboardFirstRun(passwords, new Clock());
        string? ticket = null;
        var status = setup.Open(_node, path =>
        {
            Assert.Equal(Path.Combine(_root, "private"), Path.GetDirectoryName(path));
            ticket = Regex.Match(File.ReadAllText(path), "#setup=([a-f0-9]{64})").Groups[1].Value;
        });
        Assert.Equal(200, status);
        Assert.Equal(64, ticket!.Length);
        Assert.Equal(429, setup.Open(_node, _ => throw new Exception()));
        var supplied = generate ? null : "my private test password";
        Assert.Equal(403, setup.Complete(new string('0', 64), supplied, generate, out _));
        Assert.False(passwords.IsConfigured);
        Assert.Equal(200, setup.Complete(ticket, supplied, generate, out var chosen));
        Assert.True(passwords.Verify(chosen!));
        Assert.Equal(409, setup.Complete(ticket, supplied, generate, out _));
        Assert.Equal(generate, File.Exists(Path.Combine(_root, "private", "dashboard-generated-password.txt")));
    }

    [Fact]
    public void ExpiredTicketAndConcurrentLocalPasswordSetupFailClosed()
    {
        var clock = new Clock();
        var passwords = Store();
        var setup = new DashboardFirstRun(passwords, clock);
        string ticket = "";
        void Capture(string path) => ticket = Regex.Match(File.ReadAllText(path), "#setup=([a-f0-9]{64})").Groups[1].Value;
        Assert.Equal(200, setup.Open(_node, Capture));
        clock.Now = clock.Now.AddMinutes(11);
        Assert.Equal(403, setup.Complete(ticket, "an expired setup", false, out _));
        Assert.Equal(200, setup.Open(_node, Capture));
        Store().SetPassword("chosen by the owner");
        Assert.Equal(409, setup.Complete(ticket, "another password", false, out _));
        Assert.True(passwords.Verify("chosen by the owner"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
