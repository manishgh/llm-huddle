using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Infrastructure;
using LlmHuddle.Cli.Security;
using ModelContextProtocol.AspNetCore;

namespace LlmHuddle.Cli.Server;

public static class HuddleServer
{
    public const string DashboardCookieName = "llm_huddle_dashboard";
    private sealed record DashboardLoginRequest(string Password, bool RememberMe = false);
    private sealed record DashboardSetupRequest(string? Ticket, string? Password, bool Generate, bool RememberMe);

    private static void SetSessionCookie(HttpContext context, DashboardSession session, bool remember)
    {
        context.Response.Cookies.Append(DashboardCookieName, session.Token, new CookieOptions
        {
            HttpOnly = true, Secure = context.Request.IsHttps, SameSite = SameSiteMode.Strict,
            Path = "/api", IsEssential = true, MaxAge = remember ? TimeSpan.FromDays(30) : null,
            Expires = remember ? session.ExpiresAtUtc : null
        });
    }

    private static void MapDashboardAuthentication(WebApplication app, HubSecurityOptions? security, Uri listener)
    {
        var passwords = security?.DashboardPassword;
        app.MapGet("/api/dashboard/setup", (HttpContext context) => Results.Ok(new {
            configured = passwords?.IsConfigured == true, localDesktop = security?.AcceptsLocalDesktop(context, listener) == true
        }));
        var firstRun = passwords is null ? null : new DashboardFirstRun(passwords, TimeProvider.System);
        app.MapPost("/api/dashboard/setup/open", (HttpContext context) =>
        {
            if (firstRun is null || !listener.IsLoopback || context.Request.Headers.ContainsKey("Authorization")) return Results.StatusCode(403);
            var node = new UriBuilder(listener) { Port = context.Connection.LocalPort }.Uri;
            var status = firstRun.Open(node, DashboardFirstRun.OpenDesktop);
            return status == 200 ? Results.Ok(new { opened = true }) : Results.StatusCode(status);
        });
        app.MapPost("/api/dashboard/setup/complete", async (HttpContext context) =>
        {
            if (firstRun is null || passwords is null || !listener.IsLoopback || context.Request.Headers.ContainsKey("Authorization"))
                return Results.StatusCode(403);
            if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
            if (context.Request.ContentLength > 4096) return Results.StatusCode(413);
            if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = 4096;
            DashboardSetupRequest? request;
            try { request = await context.Request.ReadFromJsonAsync<DashboardSetupRequest>(context.RequestAborted); }
            catch (Exception ex) when (ex is JsonException or BadHttpRequestException) { return Results.BadRequest(); }
            if (request is null) return Results.BadRequest();
            var status = firstRun.Complete(request.Ticket, request.Password, request.Generate, out var chosen);
            if (status != 200) return Results.StatusCode(status);
            var result = passwords.Login(chosen!, request.RememberMe, context.Connection.RemoteIpAddress?.ToString() ?? "local");
            if (result.Session is { } session) SetSessionCookie(context, session, request.RememberMe);
            return Results.Ok(new { authenticated = result.Session is not null, generatedPassword = request.Generate ? chosen : null });
        });
        app.MapGet("/api/dashboard/status", (HttpContext context) =>
        {
            if (security?.AcceptsLocalDesktop(context, listener) == true)
                return Results.Ok(new { authenticated = true, localDesktop = true, expiresAtUtc = (DateTimeOffset?)null });
            var expiry = default(DateTimeOffset);
            var authenticated = passwords?.VerifySession(context.Request.Cookies[DashboardCookieName], out expiry) == true;
            return Results.Ok(new { authenticated, expiresAtUtc = authenticated ? (DateTimeOffset?)expiry : null });
        });
        app.MapPost("/api/dashboard/login", async (HttpContext context) =>
        {
            if (passwords is null) return Results.NotFound();
            if (context.Request.Scheme != "https" && !HubSecurityOptions.IsLoopbackHost(listener.Host)) return Results.StatusCode(403);
            if (context.Request.ContentLength > 4096) return Results.StatusCode(413);
            if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = 4096;
            DashboardLoginRequest? request;
            try { request = await context.Request.ReadFromJsonAsync<DashboardLoginRequest>(context.RequestAborted); }
            catch (Exception ex) when (ex is JsonException or BadHttpRequestException) { return Results.BadRequest(new { error = "Invalid login request" }); }
            if (request is null) return Results.BadRequest(new { error = "Invalid login request" });
            var result = passwords.Login(request.Password, request.RememberMe, context.Connection.RemoteIpAddress?.ToString() ?? "local");
            if (result.Status == DashboardLoginStatus.Throttled)
            {
                context.Response.Headers.RetryAfter = "60"; return Results.StatusCode(429);
            }
            if (result.Status != DashboardLoginStatus.Success || result.Session is not { } session)
                return Results.Json(new { error = "Invalid credentials" }, statusCode: 401);
            SetSessionCookie(context, session, request.RememberMe);
            return Results.Ok(new { authenticated = true, expiresAtUtc = session.ExpiresAtUtc });
        });
        app.MapPost("/api/dashboard/logout", (HttpContext context) =>
        {
            var token = context.Request.Cookies[DashboardCookieName];
            if (passwords?.VerifySession(token, out _) != true) return Results.Unauthorized();
            passwords.RevokeSession(token);
            context.Response.Cookies.Delete(DashboardCookieName, new CookieOptions
            { HttpOnly = true, Secure = context.Request.IsHttps, SameSite = SameSiteMode.Strict, Path = "/api" });
            return Results.Ok(new { authenticated = false });
        });
    }
    /// <summary>Builds the node: dashboard and owner API (<c>/</c>, <c>/api/operator</c>), dashboard sign-in
    /// (<c>/api/dashboard</c>) and the agent MCP endpoint (<c>/mcp</c>). Without <paramref name="securityOptions"/>
    /// the node serves no MCP endpoint, runs no background runners and rejects owner calls.
    /// <paramref name="agentPort"/> opens a second local address that serves nothing but <c>/mcp</c>. SSH connections lead agents on other
    /// computers there, because every program that reaches the first address from this computer counts as the owner.</summary>
    public static WebApplication BuildWebApplication(
        WorkspaceConfig config,
        string listenUrl,
        HubSecurityOptions? securityOptions = null,
        int? agentPort = null)
    {
        var listener = HubSecurityOptions.ValidateListener(listenUrl, securityOptions);
        var activeSecurity = securityOptions;
        var hostPolicy = activeSecurity ?? new HubSecurityOptions("unused-host-policy");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls(agentPort is null ? [listenUrl] : [listenUrl, $"http://127.0.0.1:{agentPort}"]);
        builder.Logging.ClearProviders();
        builder.Logging.AddJsonConsole(options =>
        {
            options.UseUtcTimestamp = true;
            options.TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.None);
        builder.Logging.AddFilter("System.Net.Http", LogLevel.None);
        builder.Logging.AddFilter("ModelContextProtocol", LogLevel.None);
        builder.Logging.AddFilter("LlmHuddle.Operations", LogLevel.Information);

        builder.Services.Configure<JsonOptions>(opts =>
        {
            opts.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            opts.SerializerOptions.PropertyNameCaseInsensitive = true;
            foreach (var conv in HuddleJson.Options.Converters)
            {
                opts.SerializerOptions.Converters.Add(conv);
            }
        });

        builder.Services.AddLlmHuddleCore(config, activeSecurity?.OperatorKey, activeSecurity is null ? null : agentPort);
        if (activeSecurity is not null) { builder.Services.AddHostedService<PlanningModelRunner>(); builder.Services.AddHostedService<NativeDestinationRunner>(); builder.Services.AddHostedService<NativePlanningRunner>(); builder.Services.AddHostedService<ProjectApprovalPolicyRunner>(); }
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped(sp => new CollaborationActor(sp.GetRequiredService<IHttpContextAccessor>(), config, requireHttpAgent: true));
        builder.Services.AddMcpServer().WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithToolsFromAssembly().WithHuddleAgentPolicy();

        var app = builder.Build();

        var operations = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LlmHuddle.Operations.Http");
        app.Use(async (ctx, next) =>
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            try
            {
                var agentAddress = agentPort is not null && ctx.Connection.LocalPort == agentPort;
                if (agentAddress && !ctx.Request.Path.StartsWithSegments("/mcp", StringComparison.OrdinalIgnoreCase)) { ctx.Response.StatusCode = StatusCodes.Status404NotFound; return; }
                if (agentAddress ? !HubSecurityOptions.IsLoopbackHost(ctx.Request.Host.Host) || ctx.Request.Headers.Origin.Count > 0 : !hostPolicy.Accepts(ctx.Request, listener))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsJsonAsync(new { error = "Forbidden", traceId = ctx.TraceIdentifier });
                    return;
                }
                var path = ctx.Request.Path;
                var operatorRoute = path.StartsWithSegments("/api/operator", StringComparison.OrdinalIgnoreCase);
                var dashboardRoute = path.StartsWithSegments("/api/dashboard", StringComparison.OrdinalIgnoreCase);
                var mcpRoute = path.StartsWithSegments("/mcp", StringComparison.OrdinalIgnoreCase);
                if ((operatorRoute || dashboardRoute) && activeSecurity?.DashboardPassword is not null)
                {
                    // Cookie authentication never inherits the agent transport's cross-origin allowlist.
                    var origin = ctx.Request.Headers.Origin.ToString();
                    var expectedOrigin = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
                    var unsafeMethod = ctx.Request.Method is not ("GET" or "HEAD" or "OPTIONS");
                    if ((origin.Length != 0 && !origin.Equals(expectedOrigin, StringComparison.OrdinalIgnoreCase)) ||
                        (unsafeMethod && origin.Length == 0) || ctx.Request.Headers["Sec-Fetch-Site"] == "cross-site")
                    {
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await ctx.Response.WriteAsJsonAsync(new { error = "Forbidden", traceId = ctx.TraceIdentifier }); return;
                    }
                }
                var dashboardAsset = ctx.Request.Method == "GET" && path.StartsWithSegments("/assets", StringComparison.Ordinal);
                var publicRoute = !operatorRoute && (path == "/" && IsPublicLandingAllowed() || dashboardRoute || dashboardAsset);
                if (publicRoute) { await next(); return; }
                if (activeSecurity is null && !operatorRoute && !mcpRoute) { await next(); return; }
                var auth = ctx.Request.Headers.Authorization.ToString();
                var token = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..] : "";
                var isOperator = !mcpRoute && activeSecurity is not null && (activeSecurity.DashboardPassword is { } passwords
                    ? operatorRoute && (activeSecurity.AcceptsLocalDesktop(ctx, listener) || passwords.VerifySession(ctx.Request.Cookies[DashboardCookieName], out _))
                    : LocalHubCredentials.FixedEquals(token, activeSecurity.OperatorKey));
                var scopedAgent = !operatorRoute && (mcpRoute || path == ConnectedChatEndpoints.EnrollmentPath) && activeSecurity is not null
                    ? CollaborationActor.VerifyAgentToken(token, activeSecurity.OperatorKey) : null;
                if (scopedAgent is not null) ctx.Items[CollaborationActor.AgentItemKey] = scopedAgent;
                if (!isOperator && scopedAgent is null)
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    ctx.Response.Headers.WWWAuthenticate = "Bearer";
                    await ctx.Response.WriteAsJsonAsync(new { error = "Unauthorized", traceId = ctx.TraceIdentifier });
                    return;
                }
                await next();
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
            {
                if (!ctx.Response.HasStarted) ctx.Response.StatusCode = 499;
            }
            catch (Exception) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                operations.LogWarning("HTTP request failed TraceId={TraceId}", ctx.TraceIdentifier);
                if (!ctx.Response.HasStarted) { ctx.Response.StatusCode = 500; await ctx.Response.WriteAsJsonAsync(new { error = "Request failed", traceId = ctx.TraceIdentifier }); }
            }
            finally
            {
                var route = (ctx.GetEndpoint() as Microsoft.AspNetCore.Routing.RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
                var method = ctx.Request.Method is "GET" or "POST" or "PUT" or "DELETE" or "PATCH" or "OPTIONS" ? ctx.Request.Method : "OTHER";
                operations.LogInformation("HTTP request Method={Method} Route={Route} Status={Status} DurationMs={DurationMs} TraceId={TraceId}",
                    method, route, ctx.Response.StatusCode, timer.ElapsedMilliseconds, ctx.TraceIdentifier);
            }
            bool IsPublicLandingAllowed() => HubSecurityOptions.IsLoopbackHost(listener.Host);
        });

        MapDashboardAuthentication(app, activeSecurity, listener);
        if (activeSecurity is not null) app.MapMcp("/mcp");
        PlanningHuddleEndpoints.Map(app);
        ProjectAccessEndpoints.Map(app);
        ConnectedChatEndpoints.Map(app);
        CollaborationDashboard.Map(app);

        return app;
    }
}

