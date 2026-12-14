using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LlmHuddle.Cli.Server;

/// <summary>Owner terminal for the same authenticated operator API as the dashboard. Never edits node configuration.</summary>
internal static class PlanningHuddlesCli
{
    private const string Projects = "/api/operator/projects";
    private const string Catalog = "/api/operator/planning-participants";

    public static async Task<int> RunAsync(string address, Func<string, string> readPassword)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var node) || !node.IsLoopback || node.Scheme is not ("http" or "https") ||
            node.UserInfo.Length != 0 || node.PathAndQuery != "/" || node.Fragment.Length != 0)
        { Console.Error.WriteLine("Supply the local dashboard origin, for example http://127.0.0.1:5180."); return 1; }
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        { Console.Error.WriteLine("Open an interactive terminal to plan a huddle."); return 1; }
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, CookieContainer = new() })
            { BaseAddress = node, Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Add("Origin", node.GetLeftPart(UriPartial.Authority));
        return await RunSessionAsync(http, readPassword, Console.In, Console.Out, Console.Error);
    }

    internal static async Task<int> RunSessionAsync(HttpClient http, Func<string, string> readPassword,
        TextReader input, TextWriter output, TextWriter error)
    {
        var signedIn = false;
        try
        {
            http.DefaultRequestHeaders.Add("X-Huddle-Desktop", "1");
            var setup = await Request(http, "/api/dashboard/setup");
            var localDesktop = setup.TryGetProperty("localDesktop", out var local) && local.GetBoolean();
            if (!localDesktop)
            {
                if (!Flag(setup, "configured"))
                { await output.WriteLineAsync("Choose a dashboard password locally before signing in."); return 1; }
                await Request(http, "/api/dashboard/login", new { password = readPassword("Dashboard password: "), rememberMe = false });
                signedIn = true;
            }
            await output.WriteLineAsync("Goal-first huddles: projects, use [PROJECT], participants, start, list, read [HUDDLE], approve [HUDDLE], request-changes [HUDDLE], stop [HUDDLE], quit.");
            await Shell(http, input, output, error); return 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
        {
            await error.WriteLineAsync(ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }
                ? "Sign-in failed or your session expired." : "Could not complete the request. Check the local node and refresh before retrying changes.");
            return 1;
        }
        finally
        {
            if (signedIn)
                try { using var logout = await http.PostAsJsonAsync("/api/dashboard/logout", new { }); }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
        }
    }

    private static async Task Shell(HttpClient http, TextReader input, TextWriter output, TextWriter error)
    {
        JsonElement? project = await SelectProject(http, input, output);
        while (true)
        {
            await output.WriteAsync(project is { } selected ? $"huddles[{Safe(selected, "projectId")}]> " : "huddles> ");
            var line = await input.ReadLineAsync(); if (line is null) return;
            var words = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries); if (words.Length == 0) continue;
            try
            {
                switch (words[0].ToLowerInvariant())
                {
                    case "quit": case "exit": return;
                    case "projects": await ShowProjects(http, output); break;
                    case "use": project = await SelectProject(http, input, output, words.ElementAtOrDefault(1)); break;
                    case "participants": await ShowCatalog(http, output); break;
                    case "start":
                        project ??= await SelectProject(http, input, output);
                        if (project is { } target) await Start(http, target, input, output);
                        break;
                    case "list":
                        if (project is { } listed) await ShowHuddles(http, listed, output);
                        else await output.WriteLineAsync("Select an existing project with use first.");
                        break;
                    case "read": case "approve": case "request-changes": case "stop":
                        if (project is not { } current) { await output.WriteLineAsync("Select an existing project with use first."); break; }
                        var huddle = await SelectHuddle(http, current, input, output, words.ElementAtOrDefault(1));
                        if (huddle is { } chosen) await Act(http, current, chosen, words[0].ToLowerInvariant(), input, output);
                        break;
                    default: await output.WriteLineAsync("Use projects, use, participants, start, list, read, approve, request-changes, stop or quit."); break;
                }
            }
            catch (HttpRequestException ex) when (ex.StatusCode is not null && ex.StatusCode != HttpStatusCode.Unauthorized)
            { await error.WriteLineAsync($"The node declined this operation (HTTP {(int)ex.StatusCode}). Read the latest plan before retrying; no action was automatically repeated."); }
        }
    }

    private static async Task<JsonElement[]> ShowProjects(HttpClient http, TextWriter output)
    {
        var items = await Items(http, Projects);
        for (var i = 0; i < items.Length; i++) await output.WriteLineAsync($"{i + 1}. {Safe(items[i], "projectId")} | {Safe(items[i], "name")}");
        if (items.Length == 0) await output.WriteLineAsync("No projects yet. Create one in the dashboard first.");
        return items;
    }
    private static async Task<JsonElement?> SelectProject(HttpClient http, TextReader input, TextWriter output, string? requested = null) =>
        await Select(await ShowProjects(http, output), "projectId", "Project number or ID (blank cancels): ", input, output, requested);

    private static async Task<JsonElement> ShowCatalog(HttpClient http, TextWriter output)
    {
        var catalog = await Request(http, Catalog); var items = catalog.GetProperty("items").EnumerateArray().ToArray();
        await output.WriteLineAsync("Actual configured/registered participants; listening is reported separately from availability:");
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            await output.WriteLineAsync($"{i + 1}. {Safe(item, "agentId")} | {Safe(item, "displayName")} | registered={Flag(item, "registered")} listening={Flag(item, "listening")} | {(Flag(item, "metered") ? "metered API" : "native host")} | CLI launch available={Flag(item, "canLaunch")}");
        }
        if (items.Length == 0) await output.WriteLineAsync("No participants are currently available.");
        return catalog;
    }
    private static async Task Start(HttpClient http, JsonElement project, TextReader input, TextWriter output)
    {
        var catalog = await ShowCatalog(http, output); var items = catalog.GetProperty("items").EnumerateArray().Select(i => i.Clone()).ToArray();
        if (items.Length < 2) { await output.WriteLineAsync("Two distinct available participants are required."); return; }
        var choice = await Prompt(input, output, "Two to eight participant numbers or IDs, comma-separated (blank cancels): ");
        if (string.IsNullOrWhiteSpace(choice)) return;
        var selections = choice.Split(',', StringSplitOptions.TrimEntries);
        if (selections.Length is < 2 or > 8) { await output.WriteLineAsync("Choose between two and eight distinct participants. No huddle was started."); return; }
        var selected = selections.Select(value => Find(items, "agentId", value)).ToArray();
        if (selected.Any(item => item is null) || selected.Select(item => Id(item!.Value, "agentId")).Distinct(StringComparer.Ordinal).Count() != selections.Length)
        { await output.WriteLineAsync("Invalid or duplicate participant selection. No huddle was started."); return; }
        var participants = selected.Select(i => i!.Value).ToArray();
        var goal = await Prompt(input, output, "Project goal (participants will propose their own roles): ");
        if (string.IsNullOrWhiteSpace(goal)) { await output.WriteLineAsync("Cancelled. No huddle was started."); return; }
        var metered = participants.Where(i => Flag(i, "metered")).ToArray(); decimal budget = 0;
        if (metered.Length > 0)
        {
            var minimum = metered.Sum(i => Number(i, "maxCallReserveUsd"));
            await output.WriteLineAsync($"Metered planning is enabled for: {string.Join(", ", metered.Select(i => Safe(i, "agentId")))}.");
            await output.WriteLineAsync($"Server limit: {Safe(catalog, "maxCalls")} total API calls; {Safe(catalog, "outputCap")} output tokens per call. First-call reserve at least ${minimum.ToString("0.######", CultureInfo.InvariantCulture)}.");
            var amount = await Prompt(input, output, "Explicit maximum API planning budget USD (0 or blank cancels; maximum 25): ");
            if (!decimal.TryParse(amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out budget) || budget <= 0 || budget < minimum || budget > 25)
            { await output.WriteLineAsync("Budget absent or outside permitted limits. No huddle was started."); return; }
        }
        await output.WriteLineAsync($"Project: {Safe(project, "name")} [{Safe(project, "projectId")}]");
        await output.WriteLineAsync("Participants: " + string.Join(", ", participants.Select(i => Safe(i, "agentId"))));
        await output.WriteLineAsync("Goal: " + Clean(goal));
        await output.WriteLineAsync("Maximum Huddle API planning budget: $" + budget.ToString("0.######", CultureInfo.InvariantCulture));
        await output.WriteLineAsync("This invites planning only. Native hosts need their authenticated planning inbox; no CLI is launched here. All participants must accept the same plan before you approve work.");
        if (!await Confirm(input, output, "START")) { await output.WriteLineAsync("Cancelled. No huddle was started."); return; }
        var created = await Request(http, Huddles(project), new { goal, agentIds = participants.Select(i => Id(i, "agentId")).ToArray(), requestId = Guid.NewGuid().ToString("N"), planningBudgetUsd = budget });
        await output.WriteLineAsync($"Planning huddle created: {Safe(created, "huddleId")}; work has not been approved.");
    }

    private static async Task<JsonElement[]> ShowHuddles(HttpClient http, JsonElement project, TextWriter output)
    {
        var items = await Items(http, Huddles(project));
        for (var i = 0; i < items.Length; i++) await output.WriteLineAsync($"{i + 1}. {Safe(items[i], "huddleId")} | {Safe(items[i], "state")} | revision {Safe(items[i], "revision")} | {Safe(items[i], "goal")}");
        if (items.Length == 0) await output.WriteLineAsync("No planning huddles in this project.");
        return items;
    }
    private static async Task<JsonElement?> SelectHuddle(HttpClient http, JsonElement project, TextReader input, TextWriter output, string? requested) =>
        await Select(await ShowHuddles(http, project, output), "huddleId", "Huddle number or ID (blank cancels): ", input, output, requested);

    private static async Task Act(HttpClient http, JsonElement project, JsonElement selection, string action, TextReader input, TextWriter output)
    {
        var path = Huddles(project) + "/" + Uri.EscapeDataString(Id(selection, "huddleId"));
        var conversation = await Request(http, path); var huddle = conversation.GetProperty("huddle");
        await ShowPlan(conversation, output);
        if (action == "read")
        {
            if (conversation.TryGetProperty("events", out var events))
            {
                var index = 0;
                foreach (var item in events.EnumerateArray())
                {
                    if (index > 0 && index % 20 == 0 && !string.Equals(await Prompt(input, output, "More events? [y/N] "), "y", StringComparison.OrdinalIgnoreCase)) break;
                    index++;
                    var text = Text(item, "message") ?? Text(item, "dataJson") ?? "—";
                    await output.WriteLineAsync($"#{Safe(item, "sequence")} r{Safe(item, "revision")} {Safe(item, "actorId")} {Safe(item, "kind")}: {Clean(text)}");
                }
            }
            return;
        }
        var state = Text(huddle, "state"); var planning = state is "Planning" or "ChangesRequested";
        if (action == "approve" && (!planning || !Flag(huddle, "allRolesProposed") || !Flag(huddle, "allAccepted")))
        { await output.WriteLineAsync("Approval requires every participant's role and acceptance of this exact planning revision. Nothing was approved."); return; }
        if (action == "request-changes" && state is "Stopped" or "Expired" || action == "stop" && state == "Stopped")
        { await output.WriteLineAsync("This huddle is already closed for that action."); return; }
        string? reason = null;
        if (action == "request-changes")
        {
            reason = await Prompt(input, output, "Feedback requiring renewed consideration: ");
            if (string.IsNullOrWhiteSpace(reason)) { await output.WriteLineAsync("Cancelled. Feedback is required."); return; }
            await output.WriteLineAsync("This invalidates all previous acceptances and any work approval.");
        }
        else if (action == "stop") { reason = await Prompt(input, output, "Stop reason (optional): "); if (string.IsNullOrWhiteSpace(reason)) reason = null; }
        var decision = action == "approve" ? "Approve" : action == "request-changes" ? "RequestChanges" : "Stop";
        var confirmation = action == "request-changes" ? "REQUEST CHANGES" : decision.ToUpperInvariant();
        if (!await Confirm(input, output, confirmation)) { await output.WriteLineAsync("Cancelled. The huddle was not changed."); return; }
        var updated = await Request(http, path + "/decision", new { decision, expectedRevision = huddle.GetProperty("revision").GetInt32(), reason, requestId = Guid.NewGuid().ToString("N") });
        await output.WriteLineAsync($"Huddle state: {Safe(updated, "state")}; work authorized: {Flag(updated, "workAuthorized")}.");
    }

    private static async Task ShowPlan(JsonElement conversation, TextWriter output)
    {
        var h = conversation.GetProperty("huddle");
        await output.WriteLineAsync($"Huddle {Safe(h, "huddleId")} | {Safe(h, "state")} | revision {Safe(h, "revision")} | planning deadline {Safe(h, "planningExpiresAtUtc")}");
        await output.WriteLineAsync("Goal: " + Safe(h, "goal"));
        await output.WriteLineAsync("Owner feedback: " + Safe(h, "ownerFeedback"));
        foreach (var p in h.GetProperty("participants").EnumerateArray())
            await output.WriteLineAsync($"{Safe(p, "agentId")}: {Safe(p, "role")} | {Safe(p, "contribution")} | accepted revision {Safe(p, "acceptedRevision")} | remaining contributions {Safe(p, "remainingContributions")}");
        await output.WriteLineAsync($"All roles proposed: {Flag(h, "allRolesProposed")}; all accepted: {Flag(h, "allAccepted")}; work authorized: {Flag(h, "workAuthorized")}.");
        if (conversation.TryGetProperty("budget", out var budget))
            await output.WriteLineAsync($"API planning budget ${Safe(budget, "limitUsd")}; reserved ${Safe(budget, "reservedUsd")}; calls {Safe(budget, "calls")}/{Safe(budget, "maxCalls")}; output cap {Safe(budget, "outputCap")} tokens/call.");
    }
    private static async Task<JsonElement?> Select(JsonElement[] items, string id, string prompt, TextReader input, TextWriter output, string? requested = null)
    {
        if (items.Length == 0) return null;
        var selection = requested ?? await Prompt(input, output, prompt); if (string.IsNullOrWhiteSpace(selection)) return null;
        var found = Find(items, id, selection);
        if (found is null) await output.WriteLineAsync("That selection is not in the current list. Nothing was changed.");
        return found;
    }
    private static JsonElement? Find(JsonElement[] items, string field, string selection)
    {
        foreach (var item in items) if (Text(item, field) == selection) return item;
        return int.TryParse(selection, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 && number <= items.Length ? items[number - 1] : null;
    }
    private static async Task<JsonElement[]> Items(HttpClient http, string path)
    {
        var result = new List<JsonElement>(); var offset = 0;
        for (var pageNumber = 0; pageNumber < 100; pageNumber++)
        {
            var page = await Request(http, offset == 0 ? path : path + "?offset=" + offset.ToString(CultureInfo.InvariantCulture));
            result.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.Clone()));
            if (!page.TryGetProperty("nextOffset", out var next) || next.ValueKind != JsonValueKind.Number) return result.ToArray();
            var value = next.GetInt32(); if (value <= offset) throw new JsonException("Invalid pagination."); offset = value;
        }
        throw new JsonException("List exceeds the terminal's page limit.");
    }
    private static async Task<JsonElement> Request(HttpClient http, string path, object? body = null)
    {
        using var response = body is null ? await http.GetAsync(path) : await http.PostAsJsonAsync(path, body);
        response.EnsureSuccessStatusCode();
        return response.StatusCode == HttpStatusCode.NoContent ? JsonSerializer.SerializeToElement(new { }) : await response.Content.ReadFromJsonAsync<JsonElement>();
    }
    private static async Task<string?> Prompt(TextReader input, TextWriter output, string message)
    { await output.WriteAsync(message); return (await input.ReadLineAsync())?.Trim(); }
    private static async Task<bool> Confirm(TextReader input, TextWriter output, string word) =>
        string.Equals(await Prompt(input, output, "Type " + word + " to confirm (anything else cancels): "), word, StringComparison.Ordinal);
    private static string Huddles(JsonElement project) => Projects + "/" + Uri.EscapeDataString(Id(project, "projectId")) + "/huddles";
    private static string Id(JsonElement value, string name) => Text(value, name) is { Length: > 0 } id ? id : throw new JsonException("Missing identifier.");
    private static string? Text(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind != JsonValueKind.Null ? field.ToString() : null;
    private static bool Flag(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.True;
    private static decimal Number(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.TryGetDecimal(out var amount) ? amount : 0;
    private static string Safe(JsonElement value, string name) => Clean(Text(value, name) ?? "—");
    private static string Clean(string value) => string.Concat(value.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format));
}
