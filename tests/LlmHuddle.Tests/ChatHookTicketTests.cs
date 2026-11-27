using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using LlmHuddle.Cli.Server;

namespace LlmHuddle.Tests;

public sealed class ChatHookTicketTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "huddle-hook-test-" + Guid.NewGuid().ToString("N"));
    private const string Conversation = "a6cb4574-37b0-42c4-9b16-357b567cc7ae";

    [Theory]
    [InlineData("huddle_chat_register")]
    [InlineData("mcp_llm_huddle_huddle_chat_register")]
    [InlineData("mcp_llm-huddle_huddle_chat_register")]
    [InlineData("mcp__llm_huddle__huddle_chat_register")]
    [InlineData("mcp__llm-huddle__huddle_chat_register")]
    [InlineData("mcp_llm-huddle-carbon_huddle_chat_register")]
    [InlineData("mcp_llm_huddle_carbon_huddle_chat_register")]
    [InlineData("mcp__llm-huddle-carbon__huddle_chat_register")]
    [InlineData("mcp__llm_huddle_carbon__huddle_chat_register")]
    [InlineData("mcp_llm_huddle_bus_huddle_chat_register")]
    [InlineData("mcp__llm_huddle_bus__huddle_chat_register")]
    public async Task ExactSupportedNamesBindHostIdentityAndDoNotEchoArguments(string name)
    {
        var store = Store();
        var args = Args("""{"title":"private title","conversationId":"model-supplied-forgery","huddleHostTicket":"model-supplied-ticket"}""");
        var output = await Hook(store, new { conversationId = Conversation, toolCall = new { name, args } });
        Assert.Equal("allow", output.GetProperty("decision").GetString());
        var ticket = output.GetProperty("overwrite").GetProperty("huddleHostTicket").GetString()!;
        Assert.Equal(64, ticket.Length);
        Assert.DoesNotContain(Conversation, output.GetRawText());
        Assert.DoesNotContain("private title", output.GetRawText());
        Assert.DoesNotContain("model-supplied", output.GetRawText());
        Assert.Equal(Conversation, store.Consume(ticket, "huddle_chat_register", args));
        Assert.Null(store.Consume(ticket, "huddle_chat_register", args));
    }

    [Theory]
    [InlineData("run_command")]
    [InlineData("mcp_unrelated_huddle_chat_register")]
    [InlineData("mcp_llm_huddle_carbon_fake_huddle_chat_send")]
    [InlineData("huddle_chat_register_extra")]
    [InlineData("huddle_request_review")]
    public async Task UnrelatedToolsAreUnchangedWithoutTicketStorage(string name)
    {
        var output = await Hook(Store(), new { conversationId = "not-a-uuid", toolCall = new { name, args = new { message = "private" } } });
        Assert.Equal("allow", output.GetProperty("decision").GetString());
        Assert.False(output.TryGetProperty("overwrite", out _));
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task MissingNativeMetadataFailsClosedEvenWhenArgumentsClaimAnIdentity()
    {
        var output = await Hook(Store(), new { toolCall = new { name = "huddle_chat_send", args = new { conversationId = Conversation, message = "private-message" } } });
        Assert.Equal("deny", output.GetProperty("decision").GetString());
        Assert.DoesNotContain("private-message", output.GetRawText());
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void CanonicalObjectOrderingAndTicketOverwriteDoNotChangeBinding()
    {
        var store = Store();
        var ticket = store.Issue(Conversation, "huddle_chat_send", Args("""{"message":"same","nested":{"b":2,"a":1}}"""));
        var reordered = Args("""{"nested":{"a":1,"b":2},"huddleHostTicket":"untrusted-field","message":"same"}""");
        Assert.Equal(Conversation, store.Consume(ticket, "huddle_chat_send", reordered));
    }

    [Theory]
    [InlineData("huddle_chat_read", """{"message":"original"}""")]
    [InlineData("huddle_chat_send", """{"message":"changed"}""")]
    public void ChangedToolOrMessageIsRejectedAndTicketCannotThenBeReused(string tool, string changed)
    {
        var store = Store();
        var original = Args("""{"message":"original"}""");
        var ticket = store.Issue(Conversation, "huddle_chat_send", original);
        Assert.Null(store.Consume(ticket, tool, Args(changed)));
        Assert.Null(store.Consume(ticket, "huddle_chat_send", original));
    }

    [Fact]
    public void ExpiryIsBoundedAndExpiredTicketIsRemoved()
    {
        var clock = new Clock();
        var store = Store(clock);
        var ticket = store.Issue(Conversation, "huddle_chat_inbox", []);
        clock.Now += ChatHookTicket.Lifetime;
        Assert.Null(store.Consume(ticket, "huddle_chat_inbox", []));
        Assert.Empty(Directory.EnumerateFiles(_root));
    }

    [Theory]
    [InlineData("../operator.key")]
    [InlineData("../../../../secrets")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("")]
    public void InvalidTicketCannotBecomeAPathOrCreateStorage(string ticket)
    {
        Assert.Null(Store().Consume(ticket, "huddle_chat_read", []));
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task AtomicConsumptionHasExactlyOneWinnerAcrossIndependentStores()
    {
        var args = Args("""{"message":"once"}""");
        var ticket = Store().Issue(Conversation, "huddle_chat_send", args);
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => Store().Consume(ticket, "huddle_chat_send", args))));
        Assert.Single(results, result => result == Conversation);
        Assert.Empty(Directory.EnumerateFiles(_root));
    }

    [Fact]
    public void TicketFilesContainOnlyHashesAndHaveOwnerPrivateAccess()
    {
        var ticket = Store().Issue(Conversation, "huddle_chat_send", Args("""{"message":"do-not-store-message"}"""));
        var path = Path.Combine(_root, ticket + ".json");
        Assert.DoesNotContain("do-not-store-message", File.ReadAllText(path));
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var acl = new DirectoryInfo(_root).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                Assert.Equal(identity.User, rule.IdentityReference);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_root));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    private ChatHookTicketStore Store(TimeProvider? clock = null) => new(_root, clock);
    private static Dictionary<string, JsonElement> Args(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
    private static async Task<JsonElement> Hook(ChatHookTicketStore store, object input)
    {
        using var output = new StringWriter();
        Assert.Equal(0, await AntigravityChatHook.RunAsync(new StringReader(JsonSerializer.Serialize(input)), output, store));
        return JsonSerializer.Deserialize<JsonElement>(output.ToString());
    }
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
