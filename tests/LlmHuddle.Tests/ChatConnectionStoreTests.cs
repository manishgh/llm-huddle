using System.Text;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Tests;

public sealed class ChatConnectionStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llm-huddle-chat-connection-test-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "connections.db");
    private ChatConnectionStore Store() => new(Database);

    [Fact]
    public async Task AdapterEnrollmentIsIdempotentAcrossRacesAndRestartsWithoutReturningProofOrChangingMetadata()
    {
        var id = Guid.NewGuid().ToString("N"); var proof = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enrollments = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            var store = Store(); await gate.Task;
            return store.RegisterEndpoint("codex", "reported-host", "Original title", "original-hint", id, proof);
        })).ToArray();
        gate.SetResult(); var registered = await Task.WhenAll(enrollments);
        Assert.Single(registered.Select(chat => chat.ChatId).Distinct());
        var store = Store(); Assert.Single(store.ListChats());
        var retried = store.RegisterEndpoint("codex", "changed-host", "Changed title", "changed-hint", id.ToUpperInvariant(), proof.ToUpperInvariant());
        Assert.Equal(id, retried.ChatId); Assert.Equal("Original title", retried.Title);
        Assert.Equal("reported-host", retried.Host); Assert.Equal("original-hint", retried.ProjectHint);
        Assert.True(retried.LastActiveUtc >= registered.Min(chat => chat.LastActiveUtc));
        Assert.DoesNotContain(proof, System.Text.Json.JsonSerializer.Serialize(retried));
        Assert.Empty(store.Inbox("codex", id, proof));
        Assert.Throws<UnauthorizedAccessException>(() => store.RegisterEndpoint("codex", "reported-host", "Original title", "original-hint", id, new string('0', 64)));
        Assert.Throws<UnauthorizedAccessException>(() => store.RegisterEndpoint("claude", "reported-host", "Original title", "original-hint", id, proof));
        Assert.Equal("Original title", Assert.Single(Store().ListChats()).Title);
        Assert.Throws<ArgumentException>(() => store.RegisterEndpoint("codex", "host", "Title", null, "not-hex", proof));
        Assert.Throws<ArgumentException>(() => store.RegisterEndpoint("codex", "host", "Title", null, id, new string('z', 64)));
    }

    [Fact]
    public void ExactRegisteredChatsExchangeMessagesAndReopenedStoreRetainsOwnerTranscript()
    {
        var store = Store();
        var left = store.Register("codex", "Codex", "Architecture chat", "project");
        var right = store.Register("claude", "Claude", "Review chat", "unrelated display hint");
        Assert.NotEqual(left.ChatId, right.ChatId); Assert.NotEqual(left.Secret, right.Secret);
        Assert.Equal(64, left.Secret.Length);
        Assert.DoesNotContain(left.Secret, left.ToString());
        var connection = store.Allow("project", left.ChatId, right.ChatId, "architect", "reviewer", "Compare designs");
        var message = store.Send("codex", left.ChatId, left.Secret, connection.ConnectionId, "Please review the tradeoffs.");
        var answer = Store().Send("claude", right.ChatId, right.Secret, connection.ConnectionId, "I will compare concurrency risks.");
        Assert.True(answer.Sequence > message.Sequence);
        var reopened = Store();
        var read = reopened.Read("claude", right.ChatId, right.Secret, connection.ConnectionId);
        Assert.Equal(connection.ConnectionId, read.Connection.ConnectionId);
        Assert.Equal(new[] { "Please review the tradeoffs.", "I will compare concurrency risks." }, read.Messages.Select(m => m.Message));
        Assert.Equal(new[] { "codex", "claude" }, read.Messages.Select(m => m.AgentId));
        Assert.Single(reopened.Inbox("codex", left.ChatId, left.Secret));
        Assert.Equal(2, reopened.ListChats().Count);
        Assert.Equal(connection.ConnectionId, Assert.Single(reopened.ListConnections("project")).ConnectionId);
        Assert.Empty(reopened.ListConnections("different-project"));
        Assert.Throws<KeyNotFoundException>(() => reopened.Transcript("different-project", connection.ConnectionId));
        Assert.All(Directory.GetFiles(_root), path =>
        {
            var contents = Encoding.Latin1.GetString(File.ReadAllBytes(path));
            Assert.DoesNotContain(left.Secret, contents); Assert.DoesNotContain(right.Secret, contents);
        });
    }

    [Fact]
    public void SameAgentAndReportedHostTitleNeverSubstituteForExactMembershipOrCapability()
    {
        var store = Store();
        var first = store.Register("codex", "reported-host", "same-title", "project");
        var second = store.Register("claude", "reported-host", "same-title", "project");
        var third = store.Register("codex", "reported-host", "same-title", "project");
        var connection = store.Allow("project", first.ChatId, second.ChatId, "lead", "reviewer", "Review changes");
        Assert.Empty(store.Inbox("codex", third.ChatId, third.Secret));
        Assert.Throws<UnauthorizedAccessException>(() => store.Read("codex", third.ChatId, third.Secret, connection.ConnectionId));
        Assert.Throws<UnauthorizedAccessException>(() => store.Send("codex", third.ChatId, third.Secret, connection.ConnectionId, "Impersonation"));
        Assert.Throws<UnauthorizedAccessException>(() => store.Read("codex", first.ChatId, third.Secret, connection.ConnectionId));
        Assert.Throws<UnauthorizedAccessException>(() => store.Read("codex", third.ChatId, first.Secret, connection.ConnectionId));
        Assert.Throws<UnauthorizedAccessException>(() => store.Read("claude", first.ChatId, first.Secret, connection.ConnectionId));
        Assert.Throws<UnauthorizedAccessException>(() => store.Inbox("codex", first.ChatId, new string('0', 64)));
        Assert.Empty(store.Transcript("project", connection.ConnectionId).Messages);
    }

    [Fact]
    public void RevocationBlocksBothParticipantsButPreservesOwnerHistoryAndDoesNotReactivateOldConnection()
    {
        var store = Store(); var left = store.Register("carbon", "host-a", "One", null); var right = store.Register("codex", "host-b", "Two", null);
        var connection = store.Allow("research", left.ChatId, right.ChatId, "research", "review", "Evaluate alternatives");
        store.Send("carbon", left.ChatId, left.Secret, connection.ConnectionId, "Before revocation");
        var revoked = Store().Revoke("research", connection.ConnectionId);
        Assert.NotNull(revoked.RevokedAtUtc);
        Assert.Equal(revoked.RevokedAtUtc, store.Revoke("research", connection.ConnectionId).RevokedAtUtc);
        foreach (var endpoint in new[] { (Agent: "carbon", Chat: left), (Agent: "codex", Chat: right) })
        {
            Assert.Throws<UnauthorizedAccessException>(() => store.Read(endpoint.Agent, endpoint.Chat.ChatId, endpoint.Chat.Secret, connection.ConnectionId));
            Assert.Throws<UnauthorizedAccessException>(() => store.Send(endpoint.Agent, endpoint.Chat.ChatId, endpoint.Chat.Secret, connection.ConnectionId, "After revocation"));
            Assert.Empty(store.Inbox(endpoint.Agent, endpoint.Chat.ChatId, endpoint.Chat.Secret));
        }
        var transcript = Store().Transcript("research", connection.ConnectionId);
        Assert.Equal("Before revocation", Assert.Single(transcript.Messages).Message);
        Assert.NotNull(transcript.Connection.RevokedAtUtc);
        var newConnection = store.Allow("research", right.ChatId, left.ChatId, "review", "research", "Evaluate alternatives");
        Assert.NotEqual(connection.ConnectionId, newConnection.ConnectionId);
        Assert.Empty(store.Read("carbon", left.ChatId, left.Secret, newConnection.ConnectionId).Messages);
        Assert.Throws<UnauthorizedAccessException>(() => store.Read("carbon", left.ChatId, left.Secret, connection.ConnectionId));
    }

    [Fact]
    public async Task ConcurrentAllowIsSymmetricAndIdempotentWhileTermChangesRequireNewConsent()
    {
        var store = Store(); var left = store.Register("codex", "a", "One", null); var right = store.Register("claude", "b", "Two", null);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 8).Select(index => Task.Run(async () =>
        {
            var client = Store(); await gate.Task;
            return index % 2 == 0 ? client.Allow("project", left.ChatId, right.ChatId, "lead", "reviewer", "Review") :
                client.Allow("project", right.ChatId, left.ChatId, "reviewer", "lead", "Review");
        })).ToArray();
        gate.SetResult(); var results = await Task.WhenAll(tasks);
        Assert.Single(results.Select(c => c.ConnectionId).Distinct());
        var connection = Assert.Single(store.ListConnections("project"));
        Assert.Equal("lead", connection.LeftChatId == left.ChatId ? connection.LeftRole : connection.RightRole);
        Assert.Throws<InvalidOperationException>(() => store.Allow("project", left.ChatId, right.ChatId, "lead", "reviewer", "Additional work"));
        Assert.Throws<KeyNotFoundException>(() => store.Allow("project", left.ChatId, "missing", "lead", "reviewer", "Review"));
        Assert.Throws<ArgumentException>(() => store.Allow("project", left.ChatId, left.ChatId, "lead", "reviewer", "Review"));
    }

    [Fact]
    public async Task SendsRacingRevocationAreLinearizedAndAllAccessAfterRevokeReturnsIsDenied()
    {
        var store = Store(); var left = store.Register("codex", "a", "One", null); var right = store.Register("claude", "b", "Two", null);
        var connection = store.Allow("project", left.ChatId, right.ChatId, "lead", "reviewer", "Review");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = Enumerable.Range(0, 12).Select(index => Task.Run(async () =>
        {
            var client = Store(); await gate.Task;
            try { return client.Send("codex", left.ChatId, left.Secret, connection.ConnectionId, "racing-" + index); }
            catch (UnauthorizedAccessException) { return null; }
        })).ToArray();
        var revoker = Task.Run(async () => { var client = Store(); await gate.Task; return client.Revoke("project", connection.ConnectionId); });
        gate.SetResult(); await revoker; var results = await Task.WhenAll(sends);
        var accepted = results.OfType<ChatConnectionMessage>().OrderBy(m => m.Sequence).ToArray();
        Assert.Equal(accepted.Select(m => m.MessageId), store.Transcript("project", connection.ConnectionId).Messages.Select(m => m.MessageId));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            var client = Store();
            Assert.Throws<UnauthorizedAccessException>(() => client.Send("claude", right.ChatId, right.Secret, connection.ConnectionId, "must-not-persist"));
            Assert.Throws<UnauthorizedAccessException>(() => client.Read("claude", right.ChatId, right.Secret, connection.ConnectionId));
            Assert.Empty(client.Inbox("claude", right.ChatId, right.Secret));
        })));
        Assert.DoesNotContain(store.Transcript("project", connection.ConnectionId).Messages, m => m.Message == "must-not-persist");
    }

    [Fact]
    public void WorkspaceDatabasesDoNotShareCapabilitiesOrConnections()
    {
        var store = Store(); var left = store.Register("codex", "a", "One", null); var right = store.Register("claude", "b", "Two", null);
        var connection = store.Allow("project", left.ChatId, right.ChatId, "lead", "reviewer", "Review");
        var separate = new ChatConnectionStore(Path.Combine(_root, "other-workspace", "connections.db"));
        Assert.Empty(separate.ListChats());
        Assert.Throws<UnauthorizedAccessException>(() => separate.Read("codex", left.ChatId, left.Secret, connection.ConnectionId));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
