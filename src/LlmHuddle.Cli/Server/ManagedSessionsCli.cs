using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace LlmHuddle.Cli.Server;

internal static class ManagedSessionsCli
{
    private const string Sessions = "/api/operator/sessions";

    public static async Task<int> RunAsync(string address, Func<string, string> readPassword)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var node) || !node.IsLoopback ||
            node.Scheme is not ("http" or "https") || node.UserInfo.Length > 0 || node.PathAndQuery != "/" || node.Fragment.Length > 0)
        {
            Console.Error.WriteLine("Supply the local dashboard origin, for example http://127.0.0.1:5180.");
            return 1;
        }
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            Console.Error.WriteLine("Open an interactive terminal to manage sessions.");
            return 1;
        }
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, CookieContainer = new() })
            { BaseAddress = node, Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Add("Origin", node.GetLeftPart(UriPartial.Authority));
        try
        {
            http.DefaultRequestHeaders.Add("X-Huddle-Desktop", "1");
            var setup = await Request(http, "/api/dashboard/setup");
            var localDesktop = setup.TryGetProperty("localDesktop", out var local) && local.GetBoolean();
            if (!localDesktop)
            {
                if (!setup.GetProperty("configured").GetBoolean())
                {
                    Console.WriteLine($"First open {node} and set up your dashboard password.");
                    return 1;
                }
                await Request(http, "/api/dashboard/login", new { password = readPassword("Dashboard password: "), rememberMe = false });
            }
            Console.WriteLine("Commands: providers, new PROVIDER NAME, list, open ID, stop ID, quit");
            try { await Shell(http); }
            finally { if (!localDesktop) { using var logout = await http.PostAsJsonAsync("/api/dashboard/logout", new { }); } }
            return 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
        {
            Console.Error.WriteLine(ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }
                ? "Sign-in failed or your session expired." : "Could not complete the request. Check that your local node is running.");
            return 1;
        }
    }

    private static async Task Shell(HttpClient http)
    {
        while (true)
        {
            Console.Write("huddle> ");
            var line = Console.ReadLine();
            if (line is null) return;
            var args = line.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (args.Length == 0) continue;
            try
            {
                switch (args[0].ToLowerInvariant())
                {
                    case "quit": case "exit": return;
                    case "providers":
                        foreach (var p in (await Request(http, Sessions + "/providers")).GetProperty("items").EnumerateArray())
                            Console.WriteLine($"{Safe(p, "providerId")}  {Safe(p, "displayName")}  {(p.GetProperty("available").GetBoolean() ? "available" : "unavailable")}");
                        break;
                    case "list":
                        int? offset = 0;
                        do
                        {
                            var page = await Request(http, Sessions + "?offset=" + offset);
                            foreach (var s in page.GetProperty("items").EnumerateArray())
                                Console.WriteLine($"{Safe(s, "sessionId")}  {Safe(s, "providerId")}  {Safe(s, "state")}  {Safe(s, "name")}");
                            offset = page.TryGetProperty("nextOffset", out var next) && next.ValueKind == JsonValueKind.Number ? next.GetInt32() : null;
                        } while (offset.HasValue);
                        break;
                    case "new" when args.Length == 3:
                        var size = Size();
                        var created = await Request(http, Sessions, new { providerId = args[1], name = args[2], requestId = Id(),
                            columns = size.Columns, rows = size.Rows });
                        Console.WriteLine($"Started {Safe(created, "sessionId")}. Use open ID to interact.");
                        break;
                    case "open" when args.Length == 2:
                        await Interact(http, Sessions + "/" + Uri.EscapeDataString(args[1]));
                        break;
                    case "stop" when args.Length == 2:
                        var stopped = await Request(http, Sessions + "/" + Uri.EscapeDataString(args[1]) + "/stop", new { requestId = Id() });
                        Console.WriteLine(Safe(stopped, "state"));
                        break;
                    default: Console.WriteLine("Use providers, new PROVIDER NAME, list, open ID, stop ID or quit."); break;
                }
            }
            catch (HttpRequestException ex) when (ex.StatusCode is not null && ex.StatusCode != HttpStatusCode.Unauthorized)
            {
                Console.Error.WriteLine($"The node declined this operation (HTTP {(int)ex.StatusCode}).");
            }
        }
    }

    private static async Task Interact(HttpClient http, string path)
    {
        var before = Console.TreatControlCAsInput;
        var filter = new TerminalOutputFilter();
        long cursor = 0;
        Console.WriteLine("Ctrl+] returns to the session list. The child process keeps running.");
        try
        {
            Console.TreatControlCAsInput = true;
            var size = Size();
            // The dashboard may also have this session open. Resize only on deliberate terminal attachment or resize.
            var initial = await Request(http, path);
            if (initial.GetProperty("state").GetString()?.Equals("Running", StringComparison.OrdinalIgnoreCase) == true)
                await Request(http, path + "/resize", new { columns = size.Columns, rows = size.Rows });
            while (true)
            {
                var output = await Request(http, path + "/output?afterCursor=" + cursor);
                if (output.GetProperty("truncated").GetBoolean()) filter.Reset();
                Console.Write(filter.Feed(output.GetProperty("text").GetString() ?? ""));
                cursor = output.GetProperty("nextCursor").GetInt64();
                if (output.GetProperty("hasMore").GetBoolean()) continue;
                var state = output.GetProperty("state").GetString()?.ToLowerInvariant();
                if (state is not ("starting" or "running" or "stopping")) return;
                var input = new StringBuilder();
                while (Console.KeyAvailable && input.Length < 2048)
                {
                    var key = Console.ReadKey(true);
                    if (key.KeyChar == '\u001d') return;
                    input.Append(KeyText(key));
                }
                if (input.Length > 0)
                    await Request(http, path + "/input", new { input = input.ToString(), requestId = Id() });
                var resized = Size();
                if (size != resized && state == "running")
                {
                    size = resized;
                    await Request(http, path + "/resize", new { columns = size.Columns, rows = size.Rows });
                }
                await Task.Delay(100);
            }
        }
        finally
        {
            Console.TreatControlCAsInput = before;
            Console.Write("\u001b[?1049l\u001b[?25h\u001b[0m\r\n");
        }
    }

    private static (int Columns, int Rows) Size() => (Math.Clamp(Console.WindowWidth, 20, 300), Math.Clamp(Console.WindowHeight, 5, 120));
    private static string Id() => Guid.NewGuid().ToString("N");
    private static string Safe(JsonElement data, string name) =>
        string.Concat(data.GetProperty(name).ToString().Where(c => !char.IsControl(c)));
    private static string KeyText(ConsoleKeyInfo key) => key.Key switch
    {
        ConsoleKey.UpArrow => "\u001b[A", ConsoleKey.DownArrow => "\u001b[B", ConsoleKey.RightArrow => "\u001b[C",
        ConsoleKey.LeftArrow => "\u001b[D", ConsoleKey.Home => "\u001b[H", ConsoleKey.End => "\u001b[F",
        ConsoleKey.PageUp => "\u001b[5~", ConsoleKey.PageDown => "\u001b[6~", ConsoleKey.Delete => "\u001b[3~",
        ConsoleKey.Enter => "\r", ConsoleKey.Backspace => "\u007f", ConsoleKey.Escape => "\u001b",
        _ => key.KeyChar == '\0' ? "" : key.KeyChar.ToString()
    };

    private static async Task<JsonElement> Request(HttpClient http, string path, object? payload = null)
    {
        using var reply = payload is null ? await http.GetAsync(path) : await http.PostAsJsonAsync(path, payload);
        reply.EnsureSuccessStatusCode();
        return await reply.Content.ReadFromJsonAsync<JsonElement>();
    }
}
