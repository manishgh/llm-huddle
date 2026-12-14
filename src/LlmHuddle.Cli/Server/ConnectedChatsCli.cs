using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LlmHuddle.Cli.Server;

internal static class ConnectedChatsCli
{
    private const string Projects = "/api/operator/projects";
    private const string Chats = "/api/operator/connected-chats";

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
            Console.Error.WriteLine("Open an interactive terminal to connect chats.");
            return 1;
        }
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, CookieContainer = new() })
            { BaseAddress = node, Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Add("Origin", node.GetLeftPart(UriPartial.Authority));
        return await RunSessionAsync(http, readPassword, Console.In, Console.Out, Console.Error);
    }

    internal static async Task<int> RunSessionAsync(HttpClient http, Func<string, string> readPassword,
        TextReader input, TextWriter output, TextWriter error)
    {
        var authenticated = false;
        try
        {
            http.DefaultRequestHeaders.Add("X-Huddle-Desktop", "1");
            var setup = await Request(http, "/api/dashboard/setup");
            var localDesktop = setup.TryGetProperty("localDesktop", out var local) && local.GetBoolean();
            if (!localDesktop)
            {
                if (!setup.GetProperty("configured").GetBoolean())
                {
                    await output.WriteLineAsync("First open the local dashboard and choose your dashboard password.");
                    return 1;
                }
                await Request(http, "/api/dashboard/login", new { password = readPassword("Dashboard password: "), rememberMe = false });
                authenticated = true;
            }
            await output.WriteLineAsync("Connect chats within an existing project. Commands: projects, use, connect, connections, messages [ID], revoke [ID], quit.");
            await Shell(http, input, output, error);
            return 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
        {
            await error.WriteLineAsync(ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }
                ? "Sign-in failed or your session expired."
                : "Could not complete the request. Check that your local node is running.");
            return 1;
        }
        finally
        {
            if (authenticated)
            {
                try { using var logout = await http.PostAsJsonAsync("/api/dashboard/logout", new { }); }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
            }
        }
    }

    private static async Task Shell(HttpClient http, TextReader input, TextWriter output, TextWriter error)
    {
        JsonElement? project = await SelectProject(http, input, output);
        while (true)
        {
            await output.WriteAsync(project is { } selected ? $"chats[{Safe(selected, "projectId")}]> " : "chats> ");
            var line = await input.ReadLineAsync();
            if (line is null) return;
            var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            try
            {
                switch (parts[0].ToLowerInvariant())
                {
                    case "quit": case "exit": return;
                    case "projects": await ShowProjects(http, output); break;
                    case "use": project = await SelectProject(http, input, output, parts.ElementAtOrDefault(1)); break;
                    case "connect":
                        project ??= await SelectProject(http, input, output);
                        if (project is { } connectProject) await Connect(http, connectProject, input, output);
                        break;
                    case "connections": case "list":
                        if (project is { } listProject) await ShowConnections(http, listProject, output);
                        else await output.WriteLineAsync("Select an existing project with use first.");
                        break;
                    case "messages": case "revoke":
                        if (project is not { } current) { await output.WriteLineAsync("Select an existing project with use first."); break; }
                        var connection = await SelectConnection(http, current, input, output, parts.ElementAtOrDefault(1));
                        if (connection is not { } choice) break;
                        var path = ConnectionsPath(current) + "/" + Uri.EscapeDataString(Id(choice, "connectionId"));
                        if (parts[0].Equals("messages", StringComparison.OrdinalIgnoreCase)) await ShowMessages(http, path, input, output);
                        else await Revoke(http, path, choice, input, output);
                        break;
                    default: await output.WriteLineAsync("Use projects, use [PROJECT ID], connect, connections, messages [ID], revoke [ID] or quit."); break;
                }
            }
            catch (HttpRequestException ex) when (ex.StatusCode is not null && ex.StatusCode != HttpStatusCode.Unauthorized)
            {
                await error.WriteLineAsync($"The node declined this operation (HTTP {(int)ex.StatusCode}). Refresh connections before retrying a change.");
            }
        }
    }

    private static async Task<JsonElement[]> ShowProjects(HttpClient http, TextWriter output)
    {
        var projects = await Items(http, Projects);
        await output.WriteLineAsync("Existing projects:");
        for (var i = 0; i < projects.Length; i++)
            await output.WriteLineAsync($"{i + 1}. {Safe(projects[i], "projectId")}  {Safe(projects[i], "name")}  {Safe(projects[i], "description")}");
        if (projects.Length == 0) await output.WriteLineAsync("No existing projects. Create a project in the dashboard first.");
        return projects;
    }

    private static async Task<JsonElement?> SelectProject(HttpClient http, TextReader input, TextWriter output, string? requested = null)
    {
        var projects = await ShowProjects(http, output);
        return projects.Length == 0 ? null : await Select(projects, "projectId", "Project number or ID (blank cancels): ", input, output, requested);
    }

    private static async Task Connect(HttpClient http, JsonElement project, TextReader input, TextWriter output)
    {
        var chats = (await Items(http, Chats)).Where(c => !string.IsNullOrWhiteSpace(Text(c, "chatId"))).ToArray();
        await output.WriteLineAsync("Eligible chats (host, title, project hint, last activity, chat ID, agent ID):");
        for (var i = 0; i < chats.Length; i++)
            await output.WriteLineAsync($"{i + 1}. {Safe(chats[i], "host")} | {Safe(chats[i], "title")} | {Safe(chats[i], "projectHint")} | {Safe(chats[i], "lastActiveUtc")} | {Safe(chats[i], "chatId")} | {Safe(chats[i], "agentId")}");
        if (chats.Select(c => Id(c, "chatId")).Distinct(StringComparer.Ordinal).Count() < 2)
        {
            await output.WriteLineAsync("Two distinct eligible chats are required. No connection was created.");
            return;
        }
        var left = await Select(chats, "chatId", "First chat number or ID (blank cancels): ", input, output);
        if (left is not { } leftChat) return;
        var right = await Select(chats, "chatId", "Second chat number or ID (blank cancels): ", input, output);
        if (right is not { } rightChat) return;
        if (Id(leftChat, "chatId") == Id(rightChat, "chatId"))
        {
            await output.WriteLineAsync("Choose two distinct chat IDs. No connection was created.");
            return;
        }
        var leftRole = await Prompt(input, output, "First chat role: ");
        var rightRole = await Prompt(input, output, "Second chat role: ");
        var assignment = await Prompt(input, output, "Shared assignment: ");
        if (string.IsNullOrWhiteSpace(leftRole) || string.IsNullOrWhiteSpace(rightRole) || string.IsNullOrWhiteSpace(assignment))
        {
            await output.WriteLineAsync("Roles and assignment are required. No connection was created.");
            return;
        }
        await output.WriteLineAsync($"Project: {Safe(project, "name")} [{Safe(project, "projectId")}]");
        await output.WriteLineAsync($"First: {Safe(leftChat, "host")} / {Safe(leftChat, "title")} [{Safe(leftChat, "chatId")}] as {Clean(leftRole)}");
        await output.WriteLineAsync($"Second: {Safe(rightChat, "host")} / {Safe(rightChat, "title")} [{Safe(rightChat, "chatId")}] as {Clean(rightRole)}");
        await output.WriteLineAsync($"Assignment: {Clean(assignment)}");
        await output.WriteLineAsync("This permits these two chats to exchange messages within this project.");
        if (!await Confirm(input, output, "CONNECT")) { await output.WriteLineAsync("Cancelled. No connection was created."); return; }
        var created = await Request(http, ConnectionsPath(project), new { leftChatId = Id(leftChat, "chatId"), rightChatId = Id(rightChat, "chatId"), leftRole, rightRole, assignment });
        await output.WriteLineAsync($"Connected: {Safe(created, "connectionId")}");
    }

    private static async Task<JsonElement[]> ShowConnections(HttpClient http, JsonElement project, TextWriter output)
    {
        var connections = await Items(http, ConnectionsPath(project));
        for (var i = 0; i < connections.Length; i++)
        {
            var connection = connections[i];
            await output.WriteLineAsync($"{i + 1}. {Safe(connection, "connectionId")} | {Safe(connection, "leftChatId")} ({Safe(connection, "leftRole")}) ↔ {Safe(connection, "rightChatId")} ({Safe(connection, "rightRole")}) | {(Revoked(connection) ? "revoked" : "allowed")} | {Safe(connection, "assignment")}");
        }
        if (connections.Length == 0) await output.WriteLineAsync("No chat connections in this project.");
        return connections;
    }

    private static async Task<JsonElement?> SelectConnection(HttpClient http, JsonElement project, TextReader input, TextWriter output, string? requested)
    {
        var connections = await ShowConnections(http, project, output);
        return connections.Length == 0 ? null : await Select(connections, "connectionId", "Connection number or ID (blank cancels): ", input, output, requested);
    }

    private static async Task Revoke(HttpClient http, string path, JsonElement connection, TextReader input, TextWriter output)
    {
        if (Revoked(connection)) { await output.WriteLineAsync("This connection is already revoked."); return; }
        await output.WriteLineAsync($"Revoke {Safe(connection, "connectionId")}: {Safe(connection, "leftChatId")} ↔ {Safe(connection, "rightChatId")}.");
        if (!await Confirm(input, output, "REVOKE")) { await output.WriteLineAsync("Cancelled. The connection was not changed."); return; }
        await Request(http, path + "/revoke", new { });
        await output.WriteLineAsync("Connection revoked.");
    }

    private static async Task ShowMessages(HttpClient http, string path, TextReader input, TextWriter output)
    {
        var messages = await Items(http, path + "/messages");
        if (messages.Length == 0) { await output.WriteLineAsync("No shared messages."); return; }
        for (var i = 0; i < messages.Length; i++)
        {
            if (i > 0 && i % 20 == 0 && !string.Equals(await Prompt(input, output, "More messages? [y/N] "), "y", StringComparison.OrdinalIgnoreCase)) return;
            var message = messages[i];
            await output.WriteLineAsync($"#{Safe(message, "sequence")} {Safe(message, "createdAtUtc")} [{Safe(message, "chatId")} / {Safe(message, "agentId")}] {Safe(message, "message")}");
        }
    }

    private static async Task<JsonElement?> Select(JsonElement[] items, string idField, string prompt,
        TextReader input, TextWriter output, string? requested = null)
    {
        var selection = requested ?? await Prompt(input, output, prompt);
        if (string.IsNullOrWhiteSpace(selection)) return null;
        var exact = items.FirstOrDefault(item => Text(item, idField) == selection);
        if (exact.ValueKind != JsonValueKind.Undefined) return exact;
        if (int.TryParse(selection, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 && number <= items.Length) return items[number - 1];
        await output.WriteLineAsync("That selection is not in the current list. Nothing was changed.");
        return null;
    }

    private static async Task<string?> Prompt(TextReader input, TextWriter output, string prompt)
    { await output.WriteAsync(prompt); return (await input.ReadLineAsync())?.Trim(); }
    private static async Task<bool> Confirm(TextReader input, TextWriter output, string word) =>
        string.Equals(await Prompt(input, output, $"Type {word} to confirm (anything else cancels): "), word, StringComparison.Ordinal);
    private static string ConnectionsPath(JsonElement project) => Projects + "/" + Uri.EscapeDataString(Id(project, "projectId")) + "/chat-connections";
    private static string Id(JsonElement value, string name) => Text(value, name) is { Length: > 0 } id ? id : throw new JsonException("Missing identifier.");
    private static string? Text(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind != JsonValueKind.Null ? field.ToString() : null;
    private static string Safe(JsonElement value, string name) => Clean(Text(value, name) ?? "—");
    private static string Clean(string value) => string.Concat(value.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format));
    private static bool Revoked(JsonElement value) => value.TryGetProperty("revokedAtUtc", out var field) && field.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    private static async Task<JsonElement[]> Items(HttpClient http, string path)
    {
        var all = new List<JsonElement>();
        var offset = 0;
        while (true)
        {
            var page = await Request(http, offset == 0 ? path : path + "?offset=" + offset.ToString(CultureInfo.InvariantCulture));
            all.AddRange(page.GetProperty("items").EnumerateArray().Select(item => item.Clone()));
            if (!page.TryGetProperty("nextOffset", out var next) || next.ValueKind != JsonValueKind.Number) break;
            var nextOffset = next.GetInt32();
            if (nextOffset <= offset) throw new JsonException("Invalid list pagination.");
            offset = nextOffset;
        }
        return all.ToArray();
    }

    private static async Task<JsonElement> Request(HttpClient http, string path, object? payload = null)
    {
        using var reply = payload is null ? await http.GetAsync(path) : await http.PostAsJsonAsync(path, payload);
        reply.EnsureSuccessStatusCode();
        if (reply.StatusCode == HttpStatusCode.NoContent) return JsonSerializer.SerializeToElement(new { });
        return await reply.Content.ReadFromJsonAsync<JsonElement>();
    }
}
