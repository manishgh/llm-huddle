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
    /// <summary>Builds the node: dashboard and owner API (<c>/</c>, <c>/api/operator</c>) and the agent MCP endpoint (<c>/mcp</c>). Without <paramref name="securityOptions"/>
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
        builder.Services.AddScoped(sp => new CollaborationActor(sp.GetRequiredService<IHttpContextAccessor>(), requireHttpAgent: true));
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
                var mcpRoute = path.StartsWithSegments("/mcp", StringComparison.OrdinalIgnoreCase);
                if (operatorRoute && activeSecurity is not null)
                {
                    // The owner API never inherits the agent transport's cross-origin allowlist.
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
                var publicRoute = !operatorRoute && (path == "/" && HubSecurityOptions.IsFromThisComputer(ctx, listener) || dashboardAsset);
                if (publicRoute) { await next(); return; }
                if (activeSecurity is null && !operatorRoute && !mcpRoute) { await next(); return; }
                var isOwner = operatorRoute && activeSecurity is not null && HubSecurityOptions.IsOwner(ctx, listener);
                if (operatorRoute && !isOwner)
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsJsonAsync(new { error = "Open Huddle on the computer it runs on.", traceId = ctx.TraceIdentifier });
                    return;
                }
                if (!isOwner)
                {
                    // A website in the owner's browser reaches this address too, so only programs of this computer may speak as an agent.
                    if (!(mcpRoute || path == ConnectedChatEndpoints.EnrollmentPath) || activeSecurity is null || ctx.Request.Headers["Sec-Fetch-Site"] is [{ } site] && site != "same-origin" ||
                        !agentAddress && !HubSecurityOptions.IsFromThisComputer(ctx, listener))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await ctx.Response.WriteAsJsonAsync(new { error = "Forbidden", traceId = ctx.TraceIdentifier });
                        return;
                    }
                    if (AgentIdentity.Read(ctx.Request) is not { } agent)
                    {
                        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await ctx.Response.WriteAsJsonAsync(new { error = "Add your agent name to the address, such as /mcp?agent=codex.", traceId = ctx.TraceIdentifier });
                        return;
                    }
                    ctx.Items[CollaborationActor.AgentItemKey] = agent.Agent;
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
        });

        if (activeSecurity is not null) app.MapMcp("/mcp");
        PlanningHuddleEndpoints.Map(app);
        ProjectAccessEndpoints.Map(app);
        ConnectedChatEndpoints.Map(app);
        CollaborationDashboard.Map(app);

        return app;
    }
}

