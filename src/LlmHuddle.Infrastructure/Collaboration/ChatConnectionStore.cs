using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed record ChatRegistrationResult(string ChatId, string Secret)
{
    public override string ToString() => $"Registered chat {ChatId} (private endpoint capability redacted)";
}
public sealed record RegisteredChat(string ChatId, string AgentId, string Host, string Title,
    string? ProjectHint, DateTimeOffset LastActiveUtc);
public sealed record ChatConnection(string ConnectionId, string ProjectId, string LeftChatId, string RightChatId,
    string LeftRole, string RightRole, string Assignment, DateTimeOffset CreatedAtUtc, DateTimeOffset? RevokedAtUtc);
public sealed record ChatConnectionMessage(long Sequence, string MessageId, string ConnectionId,
    string ChatId, string AgentId, string Message, DateTimeOffset CreatedAtUtc);
public sealed record ChatConnectionTranscript(ChatConnection Connection, IReadOnlyList<ChatConnectionMessage> Messages);

/// <summary>Workspace-local, durable connections between exact registered endpoints. Titles, hosts and
/// project hints are display metadata, never authority. Register issues an unrecoverable capability once.
/// List/Allow/Revoke/Transcript are owner operations: hosts must authenticate the human before calling them.
/// Read/Send/Inbox additionally require the authenticated agent's exact chat capability on every call.
/// Connection messages live only here; no legacy thread or transcript mirror is written.</summary>
public sealed class ChatConnectionStore
{
    private readonly string _connectionString;

    public ChatConnectionStore(string dbPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        var path = Path.GetFullPath(dbPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 5 }.ToString();
        Retry(() =>
        {
            using var db = Open(); using var command = db.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS connected_chats(
                    chat_id TEXT PRIMARY KEY,agent_id TEXT NOT NULL,host TEXT NOT NULL,title TEXT NOT NULL,
                    project_hint TEXT,secret_hash BLOB NOT NULL,last_active_utc TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS chat_connections(
                    connection_id TEXT PRIMARY KEY,project_id TEXT NOT NULL,left_chat_id TEXT NOT NULL,
                    right_chat_id TEXT NOT NULL,left_role TEXT NOT NULL,right_role TEXT NOT NULL,
                    assignment TEXT NOT NULL,created_at_utc TEXT NOT NULL,revoked_at_utc TEXT,
                    FOREIGN KEY(left_chat_id) REFERENCES connected_chats(chat_id),
                    FOREIGN KEY(right_chat_id) REFERENCES connected_chats(chat_id),
                    CHECK(left_chat_id<>right_chat_id));
                CREATE UNIQUE INDEX IF NOT EXISTS one_live_chat_pair
                    ON chat_connections(project_id,left_chat_id,right_chat_id) WHERE revoked_at_utc IS NULL;
                CREATE TABLE IF NOT EXISTS chat_connection_messages(
                    sequence INTEGER PRIMARY KEY AUTOINCREMENT,message_id TEXT NOT NULL UNIQUE,
                    connection_id TEXT NOT NULL,chat_id TEXT NOT NULL,agent_id TEXT NOT NULL,
                    message TEXT NOT NULL,created_at_utc TEXT NOT NULL,
                    FOREIGN KEY(connection_id) REFERENCES chat_connections(connection_id),
                    FOREIGN KEY(chat_id) REFERENCES connected_chats(chat_id));
                CREATE INDEX IF NOT EXISTS chat_connection_message_order
                    ON chat_connection_messages(connection_id,sequence);
                """;
            command.ExecuteNonQuery(); return true;
        });
    }

    public ChatRegistrationResult Register(string agentId, string host, string title, string? projectHint)
    {
        var chatId = NewId(); var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        RegisterEndpoint(agentId, host, title, projectHint, chatId, secret);
        return new ChatRegistrationResult(chatId, secret);
    }

    /// <summary>Idempotent enrollment for a private adapter. Repeating an endpoint requires its original
    /// proof and agent identity; metadata never establishes ownership or replaces existing metadata.</summary>
    public RegisteredChat RegisterEndpoint(string agentId, string host, string title, string? projectHint, string chatId, string proof)
    {
        Text(agentId, 256); Text(host, 256); Text(title, 512);
        if (projectHint is not null) Text(projectHint, 512);
        if (chatId is null || chatId.Length != 32 || chatId.Any(c => !char.IsAsciiHexDigit(c)) ||
            proof is null || proof.Length != 64 || proof.Any(c => !char.IsAsciiHexDigit(c)))
            throw new ArgumentException("Endpoint enrollment requires a 32-hex chat ID and 64-hex private proof.");
        chatId = chatId.ToLowerInvariant();
        return Transaction((db, tx) =>
        {
            using var find = Command(db, tx, "SELECT 1 FROM connected_chats WHERE chat_id=$id;", ("$id", chatId));
            if (find.ExecuteScalar() is not null)
            {
                Authenticate(db, tx, agentId, chatId, proof);
                Touch(db, tx, chatId);
                using var existing = Command(db, tx, "SELECT chat_id,agent_id,host,title,project_hint,last_active_utc FROM connected_chats WHERE chat_id=$id;", ("$id", chatId));
                using var reader = existing.ExecuteReader(); reader.Read();
                return Chat(reader);
            }
            var activeAt = DateTimeOffset.UtcNow;
            using var command = Command(db, tx, """
                INSERT INTO connected_chats(chat_id,agent_id,host,title,project_hint,secret_hash,last_active_utc)
                VALUES($id,$agent,$host,$title,$project,$hash,$at);
                """, ("$id", chatId), ("$agent", agentId), ("$host", host), ("$title", title),
                ("$project", projectHint), ("$hash", CapabilityHash(chatId, proof)), ("$at", activeAt.ToString("O")));
            command.ExecuteNonQuery(); return new RegisteredChat(chatId, agentId, host, title, projectHint, activeAt);
        });
    }

    public IReadOnlyList<RegisteredChat> ListChats() => Transaction<IReadOnlyList<RegisteredChat>>((db, tx) =>
    {
        using var command = Command(db, tx, "SELECT chat_id,agent_id,host,title,project_hint,last_active_utc FROM connected_chats ORDER BY last_active_utc DESC,chat_id;");
        using var reader = command.ExecuteReader(); var result = new List<RegisteredChat>();
        while (reader.Read()) result.Add(Chat(reader));
        return result;
    });

    public ChatConnection Allow(string projectId, string leftChatId, string rightChatId, string leftRole,
        string rightRole, string assignment)
    {
        Text(projectId, 256); Text(leftChatId, 256); Text(rightChatId, 256);
        Text(leftRole, 512); Text(rightRole, 512); Text(assignment, 100_000);
        if (leftChatId == rightChatId) throw new ArgumentException("Select two distinct registered chats.");
        // Symmetric endpoint pair, preserving each endpoint's own role when order is reversed.
        if (StringComparer.Ordinal.Compare(leftChatId, rightChatId) > 0)
        { (leftChatId, rightChatId) = (rightChatId, leftChatId); (leftRole, rightRole) = (rightRole, leftRole); }
        return Transaction((db, tx) =>
        {
            foreach (var chat in new[] { leftChatId, rightChatId })
            {
                using var known = Command(db, tx, "SELECT 1 FROM connected_chats WHERE chat_id=$id;", ("$id", chat));
                if (known.ExecuteScalar() is null) throw new KeyNotFoundException("Registered chat not found.");
            }
            using var find = Command(db, tx, """
                SELECT * FROM chat_connections WHERE project_id=$project AND left_chat_id=$left AND right_chat_id=$right AND revoked_at_utc IS NULL;
                """, ("$project", projectId), ("$left", leftChatId), ("$right", rightChatId));
            ChatConnection? existing;
            using (var reader = find.ExecuteReader()) existing = reader.Read() ? Connection(reader) : null;
            if (existing is not null)
            {
                if (existing.LeftRole != leftRole || existing.RightRole != rightRole || existing.Assignment != assignment)
                    throw new InvalidOperationException("Revoke the current connection before changing its roles or assignment.");
                return existing;
            }
            var connection = new ChatConnection(NewId(), projectId, leftChatId, rightChatId, leftRole, rightRole,
                assignment, DateTimeOffset.UtcNow, null);
            using var create = Command(db, tx, """
                INSERT INTO chat_connections(connection_id,project_id,left_chat_id,right_chat_id,left_role,right_role,assignment,created_at_utc)
                VALUES($id,$project,$left,$right,$leftRole,$rightRole,$assignment,$at);
                """, ("$id", connection.ConnectionId), ("$project", projectId), ("$left", leftChatId), ("$right", rightChatId),
                ("$leftRole", leftRole), ("$rightRole", rightRole), ("$assignment", assignment), ("$at", connection.CreatedAtUtc.ToString("O")));
            create.ExecuteNonQuery(); return connection;
        });
    }

    public IReadOnlyList<ChatConnection> ListConnections(string projectId)
    {
        Text(projectId, 256);
        return Transaction<IReadOnlyList<ChatConnection>>((db, tx) =>
        {
            using var command = Command(db, tx, "SELECT * FROM chat_connections WHERE project_id=$project ORDER BY created_at_utc,connection_id;", ("$project", projectId));
            using var reader = command.ExecuteReader(); var result = new List<ChatConnection>();
            while (reader.Read()) result.Add(Connection(reader)); return result;
        });
    }

    public ChatConnection Revoke(string projectId, string connectionId)
    {
        Text(projectId, 256); Text(connectionId, 256);
        return Transaction((db, tx) =>
        {
            var connection = OwnerConnection(db, tx, projectId, connectionId);
            if (connection.RevokedAtUtc is not null) return connection;
            var now = DateTimeOffset.UtcNow;
            using var command = Command(db, tx, "UPDATE chat_connections SET revoked_at_utc=$at WHERE connection_id=$id;",
                ("$at", now.ToString("O")), ("$id", connectionId));
            command.ExecuteNonQuery(); return connection with { RevokedAtUtc = now };
        });
    }

    public ChatConnectionTranscript Read(string agentId, string chatId, string secret, string connectionId) =>
        Transaction((db, tx) =>
        {
            Authenticate(db, tx, agentId, chatId, secret);
            var connection = ParticipantConnection(db, tx, chatId, connectionId);
            Touch(db, tx, chatId); return new ChatConnectionTranscript(connection, Messages(db, tx, connectionId));
        });

    public ChatConnectionMessage Send(string agentId, string chatId, string secret, string connectionId, string message)
    {
        Text(message, 100_000);
        return Transaction((db, tx) =>
        {
            var authenticatedAgent = Authenticate(db, tx, agentId, chatId, secret);
            ParticipantConnection(db, tx, chatId, connectionId);
            var id = NewId(); var now = DateTimeOffset.UtcNow;
            using var command = Command(db, tx, """
                INSERT INTO chat_connection_messages(message_id,connection_id,chat_id,agent_id,message,created_at_utc)
                VALUES($id,$connection,$chat,$agent,$message,$at) RETURNING sequence;
                """, ("$id", id), ("$connection", connectionId), ("$chat", chatId), ("$agent", authenticatedAgent),
                ("$message", message), ("$at", now.ToString("O")));
            var sequence = (long)command.ExecuteScalar()!;
            Touch(db, tx, chatId);
            return new ChatConnectionMessage(sequence, id, connectionId, chatId, authenticatedAgent, message, now);
        });
    }

    public IReadOnlyList<ChatConnection> Inbox(string agentId, string chatId, string secret) =>
        Transaction<IReadOnlyList<ChatConnection>>((db, tx) =>
        {
            Authenticate(db, tx, agentId, chatId, secret);
            using var command = Command(db, tx, """
                SELECT * FROM chat_connections WHERE revoked_at_utc IS NULL AND (left_chat_id=$chat OR right_chat_id=$chat)
                ORDER BY created_at_utc,connection_id;
                """, ("$chat", chatId));
            var connections = new List<ChatConnection>();
            using (var reader = command.ExecuteReader()) while (reader.Read()) connections.Add(Connection(reader));
            Touch(db, tx, chatId); return connections;
        });

    public ChatConnectionTranscript Transcript(string projectId, string connectionId)
    {
        Text(projectId, 256); Text(connectionId, 256);
        return Transaction((db, tx) => new ChatConnectionTranscript(OwnerConnection(db, tx, projectId, connectionId), Messages(db, tx, connectionId)));
    }

    private static string Authenticate(SqliteConnection db, SqliteTransaction tx, string agentId, string chatId, string secret)
    {
        if (string.IsNullOrWhiteSpace(agentId) || agentId.Length > 256 || string.IsNullOrWhiteSpace(chatId) || chatId.Length > 256 ||
            secret is null || secret.Length != 64 || secret.Any(c => !char.IsAsciiHexDigit(c)))
            throw Denied();
        using var command = Command(db, tx, "SELECT agent_id,secret_hash FROM connected_chats WHERE chat_id=$id;", ("$id", chatId));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw Denied();
        var registeredAgent = reader.GetString(0);
        var hash = (byte[])reader.GetValue(1);
        if (!CryptographicOperations.FixedTimeEquals(hash, CapabilityHash(chatId, secret)) ||
            !StringComparer.OrdinalIgnoreCase.Equals(registeredAgent, agentId)) throw Denied();
        return registeredAgent;
    }
    private static ChatConnection ParticipantConnection(SqliteConnection db, SqliteTransaction tx, string chatId, string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId) || connectionId.Length > 256) throw Denied();
        using var command = Command(db, tx, "SELECT * FROM chat_connections WHERE connection_id=$id;", ("$id", connectionId));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw Denied();
        var connection = Connection(reader);
        if (connection.RevokedAtUtc is not null || (connection.LeftChatId != chatId && connection.RightChatId != chatId)) throw Denied();
        return connection;
    }
    private static ChatConnection OwnerConnection(SqliteConnection db, SqliteTransaction tx, string projectId, string connectionId)
    {
        using var command = Command(db, tx, "SELECT * FROM chat_connections WHERE project_id=$project AND connection_id=$id;", ("$project", projectId), ("$id", connectionId));
        using var reader = command.ExecuteReader();
        return reader.Read() ? Connection(reader) : throw new KeyNotFoundException("Connection not found in this project.");
    }
    private static IReadOnlyList<ChatConnectionMessage> Messages(SqliteConnection db, SqliteTransaction tx, string connectionId)
    {
        using var command = Command(db, tx, "SELECT * FROM chat_connection_messages WHERE connection_id=$id ORDER BY sequence;", ("$id", connectionId));
        using var reader = command.ExecuteReader(); var result = new List<ChatConnectionMessage>();
        while (reader.Read()) result.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetString(4), reader.GetString(5), ParseTime(reader.GetString(6))));
        return result;
    }
    private static ChatConnection Connection(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
        reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), ParseTime(reader.GetString(7)),
        reader.IsDBNull(8) ? null : ParseTime(reader.GetString(8)));
    private static RegisteredChat Chat(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
        reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), ParseTime(reader.GetString(5)));
    private static void Touch(SqliteConnection db, SqliteTransaction tx, string chatId)
    {
        using var command = Command(db, tx, "UPDATE connected_chats SET last_active_utc=$at WHERE chat_id=$id;", ("$at", Now()), ("$id", chatId));
        command.ExecuteNonQuery();
    }
    private T Transaction<T>(Func<SqliteConnection, SqliteTransaction, T> action) => Retry(() =>
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        var result = action(db, tx); tx.Commit(); return result;
    });
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        try
        {
            db.Open(); using var command = db.CreateCommand(); command.CommandText = "PRAGMA foreign_keys=ON;";
            command.ExecuteNonQuery(); return db;
        }
        catch { db.Dispose(); throw; }
    }
    private static T Retry<T>(Func<T> action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return action(); }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && attempt < 7) { Thread.Sleep(25 * (attempt + 1)); }
        }
    }
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        return command;
    }
    private static string NewId() => Guid.NewGuid().ToString("N");
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private static DateTimeOffset ParseTime(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
    private static byte[] CapabilityHash(string chatId, string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(chatId.ToLowerInvariant() + ":" + secret.ToLowerInvariant()));
    private static UnauthorizedAccessException Denied() => new("Chat endpoint capability, membership or active connection is required.");
    private static void Text(string? value, int maximum)
    { if (string.IsNullOrWhiteSpace(value) || value.Length > maximum) throw new ArgumentException("A nonempty bounded value is required."); }
}
