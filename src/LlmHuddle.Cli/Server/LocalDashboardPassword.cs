using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Cli.Server;

public sealed record DashboardSession(string Token, DateTimeOffset ExpiresAtUtc);
public enum DashboardLoginStatus { Success, InvalidCredentials, Throttled, NotConfigured }
public sealed record DashboardLoginResult(DashboardLoginStatus Status, DashboardSession? Session = null);

/// <summary>Human-created password authentication, independent of the internal node signing key.
/// Secrets live outside the checkout; durable sessions store only opaque-token hashes.</summary>
public sealed class LocalDashboardPassword
{
    public const int PasswordIterations = 600_000;
    private const int SaltBytes = 32, HashBytes = 32;
    private readonly string _directory, _passwordPath, _generatedPath, _connectionString;
    private readonly TimeProvider _clock;
    private readonly object _loginGate = new();
    private readonly Dictionary<string, FailureWindow> _failures = new(StringComparer.Ordinal);
    private readonly FailureWindow _globalFailures = new();
    private sealed record PasswordRecord(int Format, int Iterations, string Salt, string Hash, string Version);
    private sealed class FailureWindow { public int Count; public DateTimeOffset Started; public DateTimeOffset BlockedUntil; }

    public LocalDashboardPassword(string workspaceRoot, TimeProvider? timeProvider = null, string? credentialDirectory = null)
    {
        _clock = timeProvider ?? TimeProvider.System;
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(credentialDirectory ?? LocalHubCredentials.GetDirectory(workspaceRoot)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (_directory.Equals(workspace, comparison) || _directory.StartsWith(workspace + Path.DirectorySeparatorChar, comparison))
            throw new InvalidOperationException("Dashboard credentials must be stored outside the workspace checkout.");
        _passwordPath = Path.Combine(_directory, "dashboard-password.json");
        _generatedPath = Path.Combine(_directory, "dashboard-generated-password.txt");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(_directory, "dashboard-sessions.db"),
            Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 5 }.ToString();
    }

    public bool IsConfigured => ReadRecord() is not null;
    public override string ToString() => "Local dashboard password store (redacted)";

    public void SetPassword(string password) => SetPasswordCore(password, generated: false);
    public string SetGeneratedPassword()
    {
        var password = GeneratePassword();
        SetPasswordCore(password, generated: true);
        return _generatedPath;
    }

    internal static string GeneratePassword() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    internal bool TrySetFirstPassword(string password, bool generated) =>
        SetPasswordCore(password, generated, firstSetup: true);

    internal string WriteSetupLauncher(string html)
    {
        var path = Path.Combine(_directory, "dashboard-setup.html");
        AtomicWrite(path, html);
        return path;
    }

    private bool SetPasswordCore(string password, bool generated, bool firstSetup = false)
    {
        ValidatePassword(password);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, PasswordIterations, HashAlgorithmName.SHA256, HashBytes);
        var record = new PasswordRecord(1, PasswordIterations, Convert.ToBase64String(salt), Convert.ToBase64String(hash),
            Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
        using var connection = OpenSessions();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (firstSetup && File.Exists(_passwordPath)) return false;
        // Serialize rotation across local processes. Session validation rereads the complete atomic record.
        AtomicWrite(_passwordPath, JsonSerializer.Serialize(record));
        if (generated) AtomicWrite(_generatedPath, password);
        else if (File.Exists(_generatedPath)) { CheckFile(_generatedPath); File.Delete(_generatedPath); }
        using var revoke = connection.CreateCommand(); revoke.Transaction = transaction;
        revoke.CommandText = "DELETE FROM dashboard_sessions;"; revoke.ExecuteNonQuery();
        transaction.Commit();
        lock (_loginGate) { _failures.Clear(); _globalFailures.Count = 0; _globalFailures.BlockedUntil = default; }
        return true;
    }

    public bool Verify(string password)
    {
        var record = ReadRecord();
        return record is not null && VerifyRecord(password, record);
    }

    public DashboardLoginResult Login(string password, bool rememberMe, string clientIdentity)
    {
        lock (_loginGate)
        {
            var now = _clock.GetUtcNow();
            foreach (var stale in _failures.Where(item => now - item.Value.Started > TimeSpan.FromMinutes(10) && item.Value.BlockedUntil < now).Select(item => item.Key).ToArray())
                _failures.Remove(stale);
            if (!_failures.TryGetValue(clientIdentity, out var failures))
            {
                if (_failures.Count >= 1024) return new(DashboardLoginStatus.Throttled);
                _failures[clientIdentity] = failures = new();
            }
            if (failures.BlockedUntil > now || _globalFailures.BlockedUntil > now) return new(DashboardLoginStatus.Throttled);
            var record = ReadRecord();
            if (record is null) return new(DashboardLoginStatus.NotConfigured);
            if (!VerifyRecord(password, record))
            {
                Fail(failures, now, 5); Fail(_globalFailures, now, 30);
                return new(DashboardLoginStatus.InvalidCredentials);
            }
            _failures.Remove(clientIdentity);
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var expiry = now.Add(rememberMe ? TimeSpan.FromDays(30) : TimeSpan.FromHours(8));
            using var connection = OpenSessions();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM dashboard_sessions WHERE expires_at <= $now; INSERT INTO dashboard_sessions(token_hash,password_version,expires_at) VALUES($hash,$version,$expires);";
            command.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds()); command.Parameters.AddWithValue("$hash", TokenHash(token));
            command.Parameters.AddWithValue("$version", record.Version); command.Parameters.AddWithValue("$expires", expiry.ToUnixTimeSeconds());
            command.ExecuteNonQuery();
            return new(DashboardLoginStatus.Success, new(token, expiry));
        }
    }

    public bool VerifySession(string? token, out DateTimeOffset expiresAtUtc)
    {
        expiresAtUtc = default;
        if (token is null || token.Length != 64 || token.Any(c => !char.IsAsciiHexDigit(c))) return false;
        var record = ReadRecord();
        if (record is null) return false;
        using var connection = OpenSessions();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT expires_at FROM dashboard_sessions WHERE token_hash=$hash AND password_version=$version AND expires_at > $now;";
        command.Parameters.AddWithValue("$hash", TokenHash(token)); command.Parameters.AddWithValue("$version", record.Version);
        command.Parameters.AddWithValue("$now", _clock.GetUtcNow().ToUnixTimeSeconds());
        if (command.ExecuteScalar() is not long expiry) return false;
        // Password rotation concurrent with the DB read must also invalidate this request.
        if (ReadRecord()?.Version != record.Version) return false;
        expiresAtUtc = DateTimeOffset.FromUnixTimeSeconds(expiry); return true;
    }

    public void RevokeSession(string? token)
    {
        if (token is null || token.Length != 64) return;
        using var connection = OpenSessions(); using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM dashboard_sessions WHERE token_hash=$hash;";
        command.Parameters.AddWithValue("$hash", TokenHash(token)); command.ExecuteNonQuery();
    }

    private static void Fail(FailureWindow window, DateTimeOffset now, int threshold)
    {
        if (now - window.Started >= TimeSpan.FromMinutes(5)) { window.Count = 0; window.Started = now; }
        if (++window.Count >= threshold) window.BlockedUntil = now.AddMinutes(1);
    }
    private static bool VerifyRecord(string? password, PasswordRecord record)
    {
        if (password is null || password.Length is < 12 or > 256) return false;
        var salt = Convert.FromBase64String(record.Salt); var expected = Convert.FromBase64String(record.Hash);
        var candidate = Rfc2898DeriveBytes.Pbkdf2(password, salt, record.Iterations, HashAlgorithmName.SHA256, HashBytes);
        return CryptographicOperations.FixedTimeEquals(candidate, expected);
    }
    private PasswordRecord? ReadRecord()
    {
        if (!File.Exists(_passwordPath)) return null;
        CheckFile(_passwordPath);
        try
        {
            using var stream = new FileStream(_passwordPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var record = JsonSerializer.Deserialize<PasswordRecord>(stream);
            return record is { Format: 1, Iterations: >= PasswordIterations and <= 2_000_000 } &&
                Convert.FromBase64String(record.Salt).Length == SaltBytes && Convert.FromBase64String(record.Hash).Length == HashBytes &&
                record.Version.Length == 64 ? record : null;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or NullReferenceException) { return null; }
    }
    private SqliteConnection OpenSessions()
    {
        EnsureDirectory();
        var path = new SqliteConnectionStringBuilder(_connectionString).DataSource;
        if (File.Exists(path)) CheckFile(path);
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE IF NOT EXISTS dashboard_sessions(token_hash TEXT PRIMARY KEY,password_version TEXT NOT NULL,expires_at INTEGER NOT NULL);";
            command.ExecuteNonQuery(); return connection;
        }
        catch { connection.Dispose(); throw; }
    }
    private void EnsureDirectory()
    {
        if (Directory.Exists(_directory) && new DirectoryInfo(_directory).LinkTarget is not null)
            throw new InvalidOperationException("Credential directory cannot be a symbolic link.");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_directory);
        else
        {
            Directory.CreateDirectory(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        if (new DirectoryInfo(_directory).LinkTarget is not null) throw new InvalidOperationException("Credential directory cannot be a symbolic link.");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
    private static void CheckFile(string path)
    {
        if (new FileInfo(path).LinkTarget is not null) throw new InvalidOperationException("Credential files cannot be symbolic links.");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
    private void AtomicWrite(string path, string value)
    {
        EnsureDirectory(); if (File.Exists(path)) CheckFile(path);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                var bytes = Encoding.UTF8.GetBytes(value); stream.Write(bytes); stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static string TokenHash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    private static void ValidatePassword(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (password.Length is < 12 or > 256) throw new ArgumentException("Dashboard password must contain 12–256 characters.");
    }
}
