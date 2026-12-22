using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LlmHuddle.Cli.Server;

// Local, owner-only link pickers. No refresh tokens, provider writes, agent credentials or disk cache.
internal sealed class StudioOAuth
{
    internal sealed record Search(string Query);
    private sealed record Grant(string Token, DateTimeOffset Expires);
    private sealed record Provider(string Name, string Callback, string Authorize, string Exchange,
        string Scope, string? ClientId, string? Secret)
    {
        public bool Configured => !string.IsNullOrEmpty(ClientId) && !string.IsNullOrEmpty(Secret);
    }

    private readonly Provider[] _providers;
    private readonly ConcurrentDictionary<string, Grant> _grants = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pending = new();
    private readonly HttpClient _client;
    private readonly CancellationToken _shutdown;

    internal StudioOAuth(HttpClient client, CancellationToken shutdown, Func<string, string?> env)
    {
        _client = client;
        _shutdown = shutdown;
        _providers =
        [
            new("Slack", "https://localhost:5181/callback", "https://slack.com/oauth/v2/authorize",
                "https://slack.com/api/oauth.v2.access", "search:read", env("SLACK_CLIENT_ID"), env("SLACK_CLIENT_SECRET")),
            new("Drive", "http://localhost:5182/callback", "https://accounts.google.com/o/oauth2/v2/auth",
                "https://oauth2.googleapis.com/token", "https://www.googleapis.com/auth/drive.metadata.readonly",
                env("GOOGLE_CLIENT_ID"), env("GOOGLE_CLIENT_SECRET"))
        ];
    }

    private static string Session(HttpContext context, bool create = false)
    {
        const string key = "huddle_link_session";
        var id = context.Request.Cookies[key];
        if (string.IsNullOrEmpty(id))
        {
            if (!create) return "";
            id = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            context.Response.Cookies.Append(key, id, new CookieOptions
            {
                HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = context.Request.IsHttps,
                Path = "/api/operator/links", IsEssential = true
            });
        }
        var salt = context.Request.Cookies[HuddleServer.DashboardCookieName] ?? "desktop";
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(salt + ":" + id)));
    }

    private Grant? Active(string session, string name)
    {
        var key = session + name;
        if (!_grants.TryGetValue(key, out var grant)) return null;
        if (grant.Expires > DateTimeOffset.UtcNow) return grant;
        _grants.TryRemove(new KeyValuePair<string, Grant>(key, grant));
        return null;
    }

    internal void Map(RouteGroupBuilder owner)
    {
        owner.MapGet("/links", (HttpContext context) => Results.Ok(new { items = _providers.Select(p => new
        {
            p.Name, p.Configured, p.Callback, p.Scope, connected = Active(Session(context), p.Name) != null,
            pending = _pending.ContainsKey(Session(context) + p.Name)
        }) }));
        owner.MapPost("/links/{name}/connect", async (string name, HttpContext context) =>
        {
            var provider = _providers.SingleOrDefault(p => p.Name == name);
            if (provider?.Configured != true) return Results.BadRequest(new { error = "Configure OAuth credentials first." });
            return await Connect(provider, Session(context, true) + name);
        });
        owner.MapPost("/links/{name}/disconnect", (string name, HttpContext context) =>
        {
            var key = Session(context) + name;
            if (_pending.TryGetValue(key, out var pending)) lock (pending) { if (!pending.IsCancellationRequested) pending.Cancel(); }
            _grants.TryRemove(key, out _);
            return Results.Ok(new { disconnected = true });
        });
        owner.MapPost("/links/{name}/search", async (string name, Search input, HttpContext context, CancellationToken ct) =>
        {
            var grant = Active(Session(context), name);
            if (grant == null) return Results.Conflict(new { error = "Reconnect this provider first." });
            var query = input.Query?.Trim();
            if (string.IsNullOrEmpty(query) || query.Length > 160) return Results.BadRequest(new { error = "Use 1–160 characters." });
            try { return await Find(name, grant, query, ct); }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or
                InvalidOperationException or OperationCanceledException or FormatException)
            {
                return Results.Json(new { error = "Search failed. Check account permissions or reconnect." }, statusCode: 502);
            }
        });
    }

    private async Task<IResult> Connect(Provider p, string key)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(_shutdown);
        if (!_pending.TryAdd(key, stop))
        {
            stop.Dispose();
            return Results.Conflict(new { error = "Finish or cancel the pending connection first." });
        }
        stop.CancelAfter(TimeSpan.FromMinutes(5));
        var state = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
        var fields = new Dictionary<string, string?>
        {
            ["client_id"] = p.ClientId, ["redirect_uri"] = p.Callback, ["state"] = state,
            [p.Name == "Slack" ? "user_scope" : "scope"] = p.Scope, ["response_type"] = "code"
        };
        if (p.Name == "Drive")
        {
            fields["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)));
            fields["code_challenge_method"] = "S256";
        }

        // A temporary listener avoids exposing the owner dashboard to cross-site callback traffic.
        WebApplication? callback = null;
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.Configuration.Sources.Clear();
            builder.WebHost.UseKestrel(options => options.ListenLocalhost(new Uri(p.Callback).Port, listen =>
            {
                if (p.Name == "Slack") listen.UseHttps();
            }));
            builder.Services.AddSingleton<IHostLifetime, QuietLifetime>();
            callback = builder.Build();
            int used = 0;
            callback.MapGet("/callback", async (HttpContext context) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                var query = context.Request.Query;
                if (context.Request.Host.Value != new Uri(p.Callback).Authority ||
                    query["state"].ToString() != state || Interlocked.Exchange(ref used, 1) != 0)
                    return Results.BadRequest();
                context.Response.OnCompleted(() => { stop.Cancel(); return Task.CompletedTask; });
                try
                {
                    if (query["code"].ToString() is { Length: > 0 and < 4096 } code)
                    {
                        var grant = await Exchange(p, code, verifier, stop.Token);
                        lock (stop)
                        {
                            if (!stop.IsCancellationRequested) _grants[key] = grant;
                        }
                        return Results.Text("Connected. Close this tab and return to Huddle.");
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or
                    InvalidOperationException or OperationCanceledException or FormatException) { }
                return Results.Text("Connection declined or unsuccessful. Return to Huddle and check the OAuth app.");
            });
            await callback.StartAsync(stop.Token);
            _ = CloseWhenFinished(callback, key, stop);
            return Results.Ok(new { url = QueryHelpers.AddQueryString(p.Authorize, fields) });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or
            NotSupportedException or CryptographicException or System.Net.Sockets.SocketException)
        {
            if (callback != null) await callback.DisposeAsync();
            _pending.TryRemove(key, out _);
            stop.Dispose();
            return Results.Conflict(new { error = "Cannot open " + p.Callback + ". Check port availability and the localhost HTTPS development certificate for Slack." });
        }
    }

    private async Task CloseWhenFinished(WebApplication callback, string name, CancellationTokenSource stop)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await callback.StopAsync(TimeSpan.FromSeconds(4));
        }
        finally
        {
            _pending.TryRemove(name, out _);
            await callback.DisposeAsync();
            stop.Dispose();
        }
    }

    private sealed class QuietLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private async Task<Grant> Exchange(Provider p, string code, string verifier, CancellationToken ct)
    {
        var fields = new Dictionary<string, string>
        {
            ["code"] = code, ["client_id"] = p.ClientId!, ["client_secret"] = p.Secret!,
            ["redirect_uri"] = p.Callback, ["grant_type"] = "authorization_code"
        };
        if (p.Name == "Drive") fields["code_verifier"] = verifier;
        using var form = new FormUrlEncodedContent(fields);
        using var response = await _client.PostAsync(p.Exchange, form, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        var result = p.Name == "Slack" ? doc.RootElement.GetProperty("authed_user") : doc.RootElement;
        var token = result.GetProperty("access_token").GetString();
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException();
        var seconds = result.TryGetProperty("expires_in", out var expires) ? Math.Clamp(expires.GetInt32(), 0, 3600) : 3600;
        return new(token, DateTimeOffset.UtcNow.AddSeconds(seconds));
    }

    private async Task<IResult> Find(string name, Grant grant, string query, CancellationToken ct)
    {
        var slack = name == "Slack";
        var url = slack
            ? QueryHelpers.AddQueryString("https://slack.com/api/search.messages?count=10", "query", query)
            : QueryHelpers.AddQueryString("https://www.googleapis.com/drive/v3/files", new Dictionary<string, string?>
            {
                ["q"] = "trashed = false and name contains '" + query.Replace("\\", "\\\\").Replace("'", "\\'") + "'",
                ["pageSize"] = "10", ["fields"] = "files(name,webViewLink)", ["supportsAllDrives"] = "true",
                ["includeItemsFromAllDrives"] = "true"
            });
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", grant.Token);
        using var response = await _client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        var results = slack ? doc.RootElement.GetProperty("messages").GetProperty("matches") : doc.RootElement.GetProperty("files");
        var items = new List<object>();
        foreach (var hit in results.EnumerateArray())
        {
            if (!hit.TryGetProperty(slack ? "permalink" : "webViewLink", out var urlValue) ||
                !Uri.TryCreate(urlValue.GetString(), UriKind.Absolute, out var link) || link.Scheme != "https" ||
                link.UserInfo.Length != 0 || !link.IsDefaultPort ||
                !(slack ? link.Host.EndsWith(".slack.com", StringComparison.OrdinalIgnoreCase) :
                    link.Host is "drive.google.com" or "docs.google.com")) continue;
            var text = hit.GetProperty(slack ? "text" : "name").GetString() ?? "";
            items.Add(new { title = text[..Math.Min(text.Length, 140)], url = link.AbsoluteUri });
        }
        return Results.Ok(new { items });
    }
}
