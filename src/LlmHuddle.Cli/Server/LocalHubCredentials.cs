using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace LlmHuddle.Cli.Server;

public sealed record LocalHubCredentials(string OperatorKey, string OperatorKeyPath)
{
    public override string ToString() => "Local hub credentials (redacted)";

    public static string GetDirectory(string workspaceRoot)
    {
        var configured = Environment.GetEnvironmentVariable("LLM_HUDDLE_CREDENTIALS_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!Path.IsPathFullyQualified(configured)) throw new InvalidOperationException("Credentials directory must be absolute.");
            return Path.GetFullPath(configured);
        }
        var canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        if (OperatingSystem.IsWindows()) canonicalRoot = canonicalRoot.ToUpperInvariant();
        var hash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonicalRoot)));
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrWhiteSpace(local)) throw new InvalidOperationException("User-local application data is unavailable; configure LLM_HUDDLE_CREDENTIALS_DIR.");
        return Path.Combine(local, "llm-huddle", "nodes", hash);
    }

    public static LocalHubCredentials LoadOrCreate(string workspaceRoot)
    {
        var directory = GetDirectory(workspaceRoot);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (new DirectoryInfo(directory).LinkTarget is not null)
            throw new InvalidOperationException("Credential directory must not be a symbolic link.");
        var operatorPath = Path.Combine(directory, "operator.key");
        var human = ReadOrCreate(operatorPath);
        return new(human, operatorPath);
    }

    public static bool FixedEquals(string candidate, string expected) => CryptographicOperations.FixedTimeEquals(
        SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(candidate)), SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(expected)));

    private static string ReadOrCreate(string path)
    {
        if (!File.Exists(path))
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var stream = new FileStream(temporary, options))
                using (var writer = new StreamWriter(stream)) writer.Write(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
                try { RetrySharingViolation(() => { PublishOnce(temporary, path); return true; }); }
                catch (IOException) when (File.Exists(path)) { /* Another process published its complete credential first. */ }
            }
            finally { if (File.Exists(temporary)) RetrySharingViolation(() => { File.Delete(temporary); return true; }); }
        }
        if (new FileInfo(path).LinkTarget is not null) throw new InvalidOperationException("Credential file must not be a symbolic link.");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        // Published files are immutable. Delete sharing permits concurrent no-overwrite rename
        // attempts on Windows without a reader making another reader fail to open the winner.
        var value = RetrySharingViolation(() =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Trim();
        });
        if (value.Length < 32 || value.Any(char.IsWhiteSpace)) throw new InvalidOperationException("Invalid local credential file.");
        return value;
    }

    /// <summary>Gives a complete file its final name, or throws IOException when that name is already taken.</summary>
    internal static void PublishOnce(string temporary, string path)
    {
        // On Unix, File.Move checks for the target and then renames, so two processes can both succeed and the last one wins.
        // A hard link never replaces an existing file. The caller deletes the temporary name.
        if (!OperatingSystem.IsWindows())
        {
            if (Link(temporary, path) == 0) return;
            const int alreadyExists = 17; // EEXIST on Linux and macOS.
            if (Marshal.GetLastPInvokeError() == alreadyExists) throw new IOException("The file already exists.");
        }
        File.Move(temporary, path, overwrite: false); // Windows, or a file system without hard links.
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string existing, [MarshalAs(UnmanagedType.LPUTF8Str)] string created);

    private static T RetrySharingViolation<T>(Func<T> action)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return action(); }
            catch (IOException error) when (OperatingSystem.IsWindows() &&
                (error.HResult & 0xffff) is 32 or 33 && elapsed.Elapsed < TimeSpan.FromSeconds(5))
            {
                // A transient Windows rename/antivirus handle is not a missing/invalid key.
                // Never replace the winner or retry access-denied and other permanent errors.
                Thread.Sleep(20);
            }
        }
    }

}
