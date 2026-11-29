using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using LlmHuddle.Infrastructure.Persistence;
using LlmHuddle.Infrastructure.Persistence.Http;
using LlmHuddle.Cli.Security;
using ModelContextProtocol.AspNetCore;

namespace LlmHuddle.Cli.Server;

public sealed class SseClientBroadcaster
{
    private readonly ConcurrentDictionary<Guid, Channel<RelayBusEvent>> _subscribers = new();

    public (Guid Id, ChannelReader<RelayBusEvent> Reader) Subscribe()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<RelayBusEvent>(new BoundedChannelOptions(128)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _subscribers[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var ch))
        {
            ch.Writer.TryComplete();
        }
    }

    public void Broadcast(RelayBusEvent evt)
    {
        foreach (var ch in _subscribers.Values)
        {
            ch.Writer.TryWrite(evt);
        }
    }
}

public static class RelayHttpHub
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

    private static void MapDashboardAuthentication(WebApplication app, LocalDashboardPassword? passwords, Uri listener)
    {
        app.MapGet("/api/dashboard/setup", () => Results.Ok(new { configured = passwords?.IsConfigured == true }));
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
    public static A2aAgentCardDocument BuildAgentCard(string publicBaseUrl) =>
        new(
            Name: "LLM Huddle Cross-Model Coordinator",
            Description: "Unified MCP + A2A Cross-Model Relay for conversational handovers, bounded code reviews, and multi-subscription coding swarms.",
            Url: $"{publicBaseUrl.TrimEnd('/')}/a2a",
            Version: "1.0.0",
            Capabilities: new A2aCapabilities(Streaming: false, PushNotifications: false, StateTransitionHistory: false),
            DefaultInputModes: ["text/plain", "application/json"],
            DefaultOutputModes: ["text/plain", "application/json"],
            Skills:
            [
                new A2aSkill("cross-model-review", "Adversarial Cross-Model Code Review", "Routes code patches across distinct LLM families with deterministic preflight gating and bounded rounds.", ["review", "security", "diff"]),
                new A2aSkill("swarm-orchestration", "Parallel Swarm Task Decomposition", "Decomposes epics into DAG tasks with advisory file-glob leases and isolated git worktrees.", ["swarm", "git-worktree", "parallel"]),
                new A2aSkill("checkpoint-handover", "Quota & Session Handover", "Serializes compact Checkpoint Capsules across subscriptions when rate limits hit.", ["handover", "checkpoint", "caching"])
            ]);

    public static WebApplication BuildWebApplication(
        BusConnectionOptions backingBusOptions,
        RelayWorkspaceConfig config,
        string listenUrl,
        string? requiredApiKey = null,
        HubSecurityOptions? securityOptions = null)
    {
        if (backingBusOptions.Kind == BusProviderKind.Http)
        {
            throw new InvalidOperationException("llm-huddle serve requires a non-HTTP backing store (sqlite://, postgres://, or memory://).");
        }

        var listener = HubSecurityOptions.ValidateListener(listenUrl, securityOptions);
        // The four-argument overload preserves the explicit in-process test/embedding contract.
        // Production serve supplies persistent independent credentials through securityOptions.
        var activeSecurity = securityOptions ?? (string.IsNullOrWhiteSpace(requiredApiKey) ? null :
            new HubSecurityOptions(requiredApiKey, Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))));
        var hostPolicy = activeSecurity ?? new HubSecurityOptions("unused", "unused-host-policy");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls(listenUrl);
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
            foreach (var conv in RelayJson.Options.Converters)
            {
                opts.SerializerOptions.Converters.Add(conv);
            }
        });

        builder.Services.AddSingleton<SseClientBroadcaster>();
        builder.Services.AddLlmHuddleCore(backingBusOptions, config);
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
                if (!hostPolicy.Accepts(ctx.Request, listener))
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
                var dashboardAsset = ctx.Request.Method == "GET" && (path == "/assets/xterm.js" || path == "/assets/xterm.css" ||
                    path == "/assets/xterm-LICENSE.txt" || path == "/assets/managed-sessions.js" || path == "/assets/dashboard.css" || path == "/assets/connected-chats.js" || path == "/assets/planning-huddles.js" || path == "/assets/workspace-refresh.js" || path == "/assets/native-projects.js" || path == "/assets/project-access.js" || path == "/assets/project-folder-settings.js");
                var publicRoute = !operatorRoute && (path == "/.well-known/agent.json" || path == "/.well-known/agent-card.json" ||
                    path == "/" && IsPublicLandingAllowed() || dashboardRoute || dashboardAsset);
                if (publicRoute) { await next(); return; }
                if (activeSecurity is null && !operatorRoute && !mcpRoute) { await next(); return; }
                var auth = ctx.Request.Headers.Authorization.ToString();
                var token = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..] : "";
                var isOperator = !mcpRoute && activeSecurity is not null && (activeSecurity.DashboardPassword is { } passwords
                    ? operatorRoute && passwords.VerifySession(ctx.Request.Cookies[DashboardCookieName], out _)
                    : LocalHubCredentials.FixedEquals(token, activeSecurity.OperatorKey));
                var isAgent = !operatorRoute && !mcpRoute && activeSecurity is not null && LocalHubCredentials.FixedEquals(token, activeSecurity.AgentKey);
                var scopedAgent = !operatorRoute && (mcpRoute || path == ConnectedChatEndpoints.EnrollmentPath) && activeSecurity is not null
                    ? CollaborationActor.VerifyAgentToken(token, activeSecurity.OperatorKey) : null;
                if (scopedAgent is not null) ctx.Items[CollaborationActor.AgentItemKey] = scopedAgent;
                if (!isOperator && !isAgent && scopedAgent is null)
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

        MapA2aEndpoints(app);
        MapDashboardAuthentication(app, activeSecurity?.DashboardPassword, listener);
        A2aV1Endpoints.Map(app, activeSecurity is not null);
        MapBusApiEndpoints(app);
        if (activeSecurity is not null) app.MapMcp("/mcp");
        PlanningHuddleEndpoints.Map(app);
        ProjectAccessEndpoints.Map(app);
        ConnectedChatEndpoints.Map(app);
        CollaborationDashboard.Map(app);

        return app;
    }

    private static void MapA2aEndpoints(WebApplication app)
    {
        app.MapGet("/.well-known/agent.json", (HttpContext ctx) =>
        {
            var baseUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
            return Results.Json(BuildAgentCard(baseUrl), RelayJson.IndentedOptions);
        });

        app.MapPost("/a2a", async (
            A2aJsonRpcRequest rpc,
            RelayCoordinatorService coordinator,
            SseClientBroadcaster broadcaster,
            CancellationToken ct) =>
        {
            try
            {
                switch (rpc.Method)
                {
                    case "tasks/send":
                    {
                        var p = rpc.Params ?? default;
                        var taskId = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("id", out var idEl) && !string.IsNullOrWhiteSpace(idEl.GetString())
                            ? idEl.GetString()!
                            : $"a2a-{Guid.NewGuid():N}"[..14];
                        var sessionId = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("sessionId", out var sEl) && !string.IsNullOrWhiteSpace(sEl.GetString())
                            ? sEl.GetString()!
                            : "a2a-default-session";

                        var promptText = ExtractA2aMessageText(p);
                        var now = DateTimeOffset.UtcNow;
                        var swarmTask = new SwarmTask(
                            TaskId: taskId,
                            ThreadId: sessionId,
                            Title: promptText.Length <= 80 ? promptText : promptText[..80],
                            Description: promptText,
                            RequiredRole: AgentRole.Coder,
                            PreferredFamily: null,
                            DependsOnTaskIds: [],
                            FileGlobs: [],
                            State: SwarmTaskState.Ready,
                            AssignedAgentId: null,
                            WorktreePath: null,
                            BranchName: null,
                            ResultArtifactIds: [],
                            ResultSummary: null,
                            CreatedAtUtc: now,
                            UpdatedAtUtc: now);

                        await coordinator.PublishSwarmPlanAsync(sessionId, "A2A Delegated Task", [swarmTask], ct);
                        var (msg, _) = await coordinator.SendMessageAsync(
                            threadId: sessionId,
                            senderId: "a2a-remote-peer",
                            senderFamily: ModelFamily.Custom,
                            recipientSelector: "@all",
                            intent: MessageIntent.SwarmTask,
                            summary: swarmTask.Title,
                            body: promptText,
                            taskId: taskId,
                            ct: ct);

                        broadcaster.Broadcast(new RelayBusEvent(msg.SeqId, "a2a.task.submitted", sessionId, "*", taskId, now));

                        var a2aTask = new A2aTask(
                            Id: taskId,
                            SessionId: sessionId,
                            Status: new A2aTaskStatus(
                                State: A2aStateMapper.FromSwarmTaskState(swarmTask.State),
                                Message: new A2aMessage("agent", [new A2aPart("text", $"Task '{taskId}' queued on LLM Huddle bus (seq #{msg.SeqId}).")]),
                                Timestamp: now),
                            Artifacts: []);

                        return Results.Json(new A2aJsonRpcResponse("2.0", rpc.Id, Result: a2aTask), RelayJson.Options);
                    }

                    case "tasks/get":
                    {
                        var p = rpc.Params ?? default;
                        var taskId = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("id", out var idEl)
                            ? idEl.GetString()
                            : null;
                        if (string.IsNullOrWhiteSpace(taskId))
                        {
                            return Results.Json(new A2aJsonRpcResponse("2.0", rpc.Id, Error: new A2aJsonRpcError(-32602, "Missing params.id")), RelayJson.Options);
                        }

                        var allTasks = await coordinator.Store.ListSwarmTasksAsync(null, ct);
                        var found = allTasks.FirstOrDefault(t => string.Equals(t.TaskId, taskId, StringComparison.OrdinalIgnoreCase));
                        if (found is null)
                        {
                            return Results.Json(new A2aJsonRpcResponse("2.0", rpc.Id, Error: new A2aJsonRpcError(-32001, $"Task '{taskId}' not found.")), RelayJson.Options);
                        }

                        var artifacts = new List<A2aArtifact>();
                        foreach (var artId in found.ResultArtifactIds)
                        {
                            var art = await coordinator.Store.GetArtifactAsync(artId, ct);
                            if (art is not null)
                            {
                                artifacts.Add(new A2aArtifact(art.Title, [new A2aPart("text", art.Content)]));
                            }
                        }

                        var result = new A2aTask(
                            Id: found.TaskId,
                            SessionId: found.ThreadId,
                            Status: new A2aTaskStatus(
                                State: A2aStateMapper.FromSwarmTaskState(found.State),
                                Message: found.ResultSummary is null ? null : new A2aMessage("agent", [new A2aPart("text", found.ResultSummary)]),
                                Timestamp: found.UpdatedAtUtc),
                            Artifacts: artifacts);

                        return Results.Json(new A2aJsonRpcResponse("2.0", rpc.Id, Result: result), RelayJson.Options);
                    }

                    case "tasks/cancel":
                    {
                        var p = rpc.Params ?? default;
                        var taskId = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("id", out var idEl)
                            ? idEl.GetString()
                            : null;
                        if (string.IsNullOrWhiteSpace(taskId))
                        {
                            return Results.Json(new A2aJsonRpcResponse("2.0", rpc.Id, Error: new A2aJsonRpcError(-32602, "Missing params.id")), RelayJson.Options);
                        }

                        var canceled = await coordinator.Store.CompleteSwarmTaskAsync(taskId, "a2a-cancel", SwarmTaskState.Canceled, "Canceled via A2A RPC", [], ct);
                        var result = new A2aTask(
                            Id: canceled.TaskId,
                            SessionId: canceled.ThreadId,
                            Status: new A2aTaskStatus("canceled", new A2aMessage("agent", [new A2aPart("text", "Task canceled.")]), DateTimeOffset.UtcNow),
                            Artifacts: []);
                        return Results.Json(new A2aJsonRpcResponse("2.0", rpc.Id, Result: result), RelayJson.Options);
                    }

                    default:
                        return Results.Json(
                            new A2aJsonRpcResponse("2.0", rpc.Id, Error: new A2aJsonRpcError(-32601, $"Method '{rpc.Method}' not found.")),
                            RelayJson.Options);
                }
            }
            catch (Exception ex)
            {
                return Results.Json(
                    new A2aJsonRpcResponse("2.0", rpc.Id, Error: new A2aJsonRpcError(-32000, ex.Message)),
                    RelayJson.Options);
            }
        });
    }

    private static void MapBusApiEndpoints(WebApplication app)
    {
        app.MapGet("/api/v1/sequence", async (IRelayStore store, CancellationToken ct) =>
            Results.Json(new SequenceResponse(await store.GetLatestSequenceAsync(ct)), RelayJson.Options));

        app.MapGet("/api/v1/events", async (HttpContext ctx, SseClientBroadcaster broadcaster, CancellationToken ct) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            await ctx.Response.Body.FlushAsync(ct);

            var (subId, reader) = broadcaster.Subscribe();
            try
            {
                await foreach (var evt in reader.ReadAllAsync(ct))
                {
                    var json = RelayJson.Serialize(evt);
                    await ctx.Response.WriteAsync($"data: {json}\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
                // Client disconnected
            }
            finally
            {
                broadcaster.Unsubscribe(subId);
            }
        });

        app.MapPost("/api/v1/events", async (
            RelayBusEvent evt,
            IRelayEventNotifier notifier,
            SseClientBroadcaster broadcaster,
            CancellationToken ct) =>
        {
            await notifier.PublishAsync(evt, ct);
            broadcaster.Broadcast(evt);
            return Results.Ok();
        });

        app.MapPost("/api/v1/agents", async (
            AgentRegistration agent,
            IRelayStore store,
            SseClientBroadcaster broadcaster,
            CancellationToken ct) =>
        {
            var saved = await store.UpsertAgentAsync(agent, ct);
            var seq = await store.GetLatestSequenceAsync(ct);
            broadcaster.Broadcast(new RelayBusEvent(seq, "agent.upserted", null, "*", saved.AgentId, DateTimeOffset.UtcNow));
            return Results.Json(saved, RelayJson.Options);
        });

        app.MapGet("/api/v1/agents", async (IRelayStore store, CancellationToken ct) =>
            Results.Json(await store.ListAgentsAsync(ct), RelayJson.Options));

        app.MapPost("/api/v1/agents/{agentId}/rate-limit", async (
            string agentId,
            RateLimitRequest req,
            IRelayStore store,
            CancellationToken ct) =>
        {
            await store.MarkAgentRateLimitedAsync(agentId, req.RateLimitedUntilUtc, ct);
            return Results.Ok();
        });

        app.MapPost("/api/v1/threads", async (RelayThread thread, IRelayStore store, CancellationToken ct) =>
            Results.Json(await store.CreateOrUpdateThreadAsync(thread, ct), RelayJson.Options));

        app.MapGet("/api/v1/threads/{threadId}", async (string threadId, IRelayStore store, CancellationToken ct) =>
        {
            var t = await store.GetThreadAsync(threadId, ct);
            return t is null ? Results.NotFound() : Results.Json(t, RelayJson.Options);
        });

        app.MapGet("/api/v1/threads", async (int? limit, IRelayStore store, CancellationToken ct) =>
            Results.Json(await store.ListThreadsAsync(limit ?? 50, ct), RelayJson.Options));

        app.MapPost("/api/v1/messages", async (
            RelayMessage msg,
            IRelayStore store,
            SseClientBroadcaster broadcaster,
            CancellationToken ct) =>
        {
            if(msg.Intent==MessageIntent.Chat)
                return Results.Json(new {error="Standalone Chat/direct messaging is retired. Use project-connected chats or planning huddles.",code="standalone_chat_removed"},statusCode:410);
            if(!Enum.IsDefined(msg.Intent)||!Enum.IsDefined(msg.DebateMove)||msg.Intent==MessageIntent.DebateTurn&&msg.DebateMove==DebateMove.None)
                return Results.BadRequest(new {error="A valid structured intent and debate move are required."});
            var saved = await store.AppendMessageAsync(msg, ct);
            broadcaster.Broadcast(new RelayBusEvent(saved.SeqId, "message.appended", saved.ThreadId, saved.RecipientSelector, saved.MessageId, saved.CreatedAtUtc));
            return Results.Json(saved, RelayJson.Options);
        });

        app.MapGet("/api/v1/messages", async (
            string? threadId,
            string? forAgent,
            long? afterSeqId,
            int? limit,
            IRelayStore store,
            CancellationToken ct) =>
        {
            var list = await store.QueryMessagesAsync(threadId, forAgent, afterSeqId ?? 0, limit ?? 100, ct);
            return Results.Json(list, RelayJson.Options);
        });

        app.MapGet("/api/v1/messages/recent", async (
            string threadId, long? afterSeqId, int? limit, IRelayStore store, CancellationToken ct) =>
            Results.Json(await store.QueryRecentMessagesAsync(threadId, afterSeqId ?? 0,
                Math.Clamp(limit ?? 30, 0, 1_000), ct), RelayJson.Options));

        app.MapPost("/api/v1/artifacts", async (PutArtifactRequest req, IRelayStore store, CancellationToken ct) =>
        {
            var saved = await store.PutArtifactAsync(req.Kind, req.Title, req.MimeType, req.Content, req.GitRef, ct);
            return Results.Json(saved, RelayJson.Options);
        });

        app.MapGet("/api/v1/artifacts/{artifactId}", async (string artifactId, IRelayStore store, CancellationToken ct) =>
        {
            var art = await store.GetArtifactAsync(artifactId, ct);
            return art is null ? Results.NotFound() : Results.Json(art, RelayJson.Options);
        });

        app.MapPost("/api/v1/review-transitions", async (ReviewSessionCompareExchangeRequest request,
            IRelayStore store, CancellationToken ct) =>
        {
            if (store is not IReviewSessionCompareExchange conditional) return Results.StatusCode(501);
            return Results.Json(await conditional.TrySaveReviewSessionAsync(request.Expected, request.Updated, ct), RelayJson.Options);
        });

        app.MapPost("/api/v1/reviews", async (
            ReviewSession session,
            IRelayStore store,
            SseClientBroadcaster broadcaster,
            CancellationToken ct) =>
        {
            var saved = await store.SaveReviewSessionAsync(session, ct);
            var seq = await store.GetLatestSequenceAsync(ct);
            broadcaster.Broadcast(new RelayBusEvent(seq, "review.updated", saved.ThreadId, saved.AssignedReviewerSelector, saved.ReviewId, saved.UpdatedAtUtc));
            return Results.Json(saved, RelayJson.Options);
        });

        app.MapGet("/api/v1/reviews/{reviewId}", async (string reviewId, IRelayStore store, CancellationToken ct) =>
        {
            var r = await store.GetReviewSessionAsync(reviewId, ct);
            return r is null ? Results.NotFound() : Results.Json(r, RelayJson.Options);
        });

        app.MapGet("/api/v1/reviews", async (string? threadId, string? state, IRelayStore store, CancellationToken ct) =>
        {
            ReviewState? parsedState = Enum.TryParse<ReviewState>(state, true, out var st) ? st : null;
            return Results.Json(await store.ListReviewSessionsAsync(threadId, parsedState, ct), RelayJson.Options);
        });

        app.MapPost("/api/v1/swarm/tasks", async (
            List<SwarmTask> tasks,
            IRelayStore store,
            SseClientBroadcaster broadcaster,
            CancellationToken ct) =>
        {
            var saved = await store.CreateSwarmTasksAsync(tasks, ct);
            var seq = await store.GetLatestSequenceAsync(ct);
            broadcaster.Broadcast(new RelayBusEvent(seq, "swarm.created", saved.FirstOrDefault()?.ThreadId, "*", null, DateTimeOffset.UtcNow));
            return Results.Json(saved, RelayJson.Options);
        });

        app.MapPost("/api/v1/swarm/claim", async (
            ClaimSwarmRequest req,
            IRelayStore store,
            SseClientBroadcaster broadcaster,
            CancellationToken ct) =>
        {
            var claimed = await store.ClaimNextReadySwarmTaskAsync(req.Agent, TimeSpan.FromSeconds(req.LeaseSeconds), ct);
            if (claimed is null)
            {
                return Results.NoContent();
            }

            var seq = await store.GetLatestSequenceAsync(ct);
            broadcaster.Broadcast(new RelayBusEvent(seq, "swarm.claimed", claimed.ThreadId, req.Agent.AgentId, claimed.TaskId, DateTimeOffset.UtcNow));
            return Results.Json(claimed, RelayJson.Options);
        });

        app.MapPost("/api/v1/swarm/tasks/{taskId}/complete", async (
            string taskId,
            CompleteSwarmRequest req,
            IRelayStore store,
            SseClientBroadcaster broadcaster,
            CancellationToken ct) =>
        {
            var completed = await store.CompleteSwarmTaskAsync(taskId, req.AgentId, req.FinalState, req.ResultSummary, req.ResultArtifactIds, ct);
            var seq = await store.GetLatestSequenceAsync(ct);
            broadcaster.Broadcast(new RelayBusEvent(seq, "swarm.completed", completed.ThreadId, "*", completed.TaskId, DateTimeOffset.UtcNow));
            return Results.Json(completed, RelayJson.Options);
        });

        app.MapPost("/api/v1/swarm/tasks/{taskId}/worktree", async (
            string taskId,
            UpdateWorktreeRequest req,
            IRelayStore store,
            CancellationToken ct) =>
        {
            var updated = await store.UpdateSwarmTaskWorktreeAsync(taskId, req.WorktreePath, req.BranchName, ct);
            return updated is null ? Results.NotFound() : Results.Json(updated, RelayJson.Options);
        });

        app.MapGet("/api/v1/swarm/tasks", async (string? threadId, IRelayStore store, CancellationToken ct) =>
            Results.Json(await store.ListSwarmTasksAsync(threadId, ct), RelayJson.Options));

        app.MapPost("/api/v1/leases/acquire", async (AcquireLeasesRequest req, IRelayStore store, CancellationToken ct) =>
        {
            var (acquired, conflicts, granted) = await store.TryAcquireFileLeasesAsync(
                req.OwnerAgentId,
                req.TaskId,
                req.PathPatterns,
                TimeSpan.FromSeconds(req.TtlSeconds),
                ct);
            return Results.Json(new AcquireLeasesResponse(acquired, conflicts, granted), RelayJson.Options);
        });

        app.MapDelete("/api/v1/leases", async (string ownerAgentId, string? taskId, IRelayStore store, CancellationToken ct) =>
        {
            await store.ReleaseFileLeasesAsync(ownerAgentId, taskId, ct);
            return Results.Ok();
        });

        app.MapGet("/api/v1/leases", async (IRelayStore store, CancellationToken ct) =>
            Results.Json(await store.ListActiveFileLeasesAsync(ct), RelayJson.Options));

        app.MapGet("/api/v1/cache/{cacheKey}", async (string cacheKey, IRelayStore store, CancellationToken ct) =>
        {
            var entry = await store.TryGetCachedInferenceAsync(cacheKey, ct);
            return entry is null ? Results.NotFound() : Results.Json(entry, RelayJson.Options);
        });

        app.MapPost("/api/v1/cache/reservations/acquire", async (InferenceReservationRequest request, IRelayStore store, CancellationToken ct) =>
        {
            if (store is not IInferenceCacheCoordinator coordinator) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(request.CacheKey) || string.IsNullOrWhiteSpace(request.OwnerToken) ||
                !double.IsFinite(request.TtlSeconds) || request.TtlSeconds <= 0 || request.TtlSeconds > 3600) return Results.BadRequest();
            return Results.Ok(await coordinator.TryAcquireInferenceAsync(request.CacheKey, request.OwnerToken, TimeSpan.FromSeconds(request.TtlSeconds), ct));
        });
        app.MapPost("/api/v1/cache/reservations/renew", async (InferenceReservationRequest request, IRelayStore store, CancellationToken ct) =>
        {
            if (store is not IInferenceCacheCoordinator coordinator) return Results.NotFound();
            if (!double.IsFinite(request.TtlSeconds) || request.TtlSeconds <= 0 || request.TtlSeconds > 3600) return Results.BadRequest();
            return Results.Ok(await coordinator.RenewInferenceAsync(request.CacheKey, request.OwnerToken, TimeSpan.FromSeconds(request.TtlSeconds), ct));
        });
        app.MapPost("/api/v1/cache/reservations/complete", async (InferenceCompletionRequest request, IRelayStore store, CancellationToken ct) =>
            store is IInferenceCacheCoordinator coordinator ? Results.Ok(await coordinator.CompleteInferenceAsync(request.Entry, request.OwnerToken, ct)) : Results.NotFound());
        app.MapPost("/api/v1/cache/reservations/release", async (InferenceReservationRequest request, IRelayStore store, CancellationToken ct) =>
        {
            if (store is not IInferenceCacheCoordinator coordinator) return Results.NotFound();
            await coordinator.ReleaseInferenceAsync(request.CacheKey, request.OwnerToken, ct);
            return Results.Ok();
        });

        app.MapPost("/api/v1/cache", async (CachedInferenceEntry entry, IRelayStore store, CancellationToken ct) =>
        {
            await store.PutCachedInferenceAsync(entry, ct);
            return Results.Ok();
        });

        app.MapPost("/api/v1/telemetry/usage", async (TokenUsageEntry usage, IRelayStore store, CancellationToken ct) =>
        {
            await store.RecordTokenUsageAsync(usage, ct);
            return Results.Ok();
        });

        app.MapGet("/api/v1/telemetry/report", async (string? threadId, bool? includeTrace, IRelayStore store, CancellationToken ct) =>
        {
            var report = await store.GetCostTelemetryReportAsync(threadId, ct);
            return Results.Json(includeTrace == true ? report : report with { Attempts = [], ReviewOutcomes = [] }, RelayJson.Options);
        });
    }

    private static string ExtractA2aMessageText(JsonElement p)
    {
        if (p.ValueKind == JsonValueKind.Object &&
            p.TryGetProperty("message", out var msgEl) &&
            msgEl.ValueKind == JsonValueKind.Object &&
            msgEl.TryGetProperty("parts", out var partsEl) &&
            partsEl.ValueKind == JsonValueKind.Array)
        {
            var texts = new List<string>();
            foreach (var part in partsEl.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    texts.Add(t.GetString()!);
                }
            }

            if (texts.Count > 0)
            {
                return string.Join("\n", texts);
            }
        }

        return p.ValueKind == JsonValueKind.Undefined ? "A2A task" : p.GetRawText();
    }
}

