using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure;

namespace LlmHuddle.Cli.Server;

/// <summary>Owner-configured native sidecar. Posts a fixed planning notice, never a model reply or work command.</summary>
internal static class AntigravityPlanningWake
{
    internal sealed record AgentApiCommand(string Executable, IReadOnlyList<string> PrefixArguments);
    internal sealed record WakeRuntimeOptions(string ScopedToken, string RuntimeDataDirectory, AgentApiCommand NativeCommand);
    internal static async Task<int> RunAsync(string conversationId, string workspaceRoot, string address, string projectId,
        CancellationToken cancellationToken = default, WakeRuntimeOptions? runtime = null, string? huddleId = null, bool wakeOnApproval = false,
        string? nativeWorkspace = null, bool allowNewChats = false,Func<bool>? routeEnabled=null)
    {
        try
        {
            conversationId = ValidateId(conversationId);
            if (huddleId is not null)
                huddleId = Guid.TryParseExact(huddleId, "N", out var bound) ? bound.ToString("N") : throw new ArgumentException("Bind an explicit 32-hex huddle ID.");
            if (wakeOnApproval && huddleId is null) throw new ArgumentException("Approval handoff requires an exact huddle binding.");
            if (string.IsNullOrWhiteSpace(projectId) || projectId.Length > 128 || projectId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
                throw new ArgumentException("Bind one explicit project ID.");
            var workspace = Path.GetFullPath(workspaceRoot);
            if(allowNewChats && nativeWorkspace is null)throw new ArgumentException("New chats require an explicit native workspace.");
            if(nativeWorkspace is not null && (!Path.IsPathFullyQualified(nativeWorkspace)||!Directory.Exists(nativeWorkspace)))
                throw new ArgumentException("Use an existing absolute native workspace.");
            if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint) || !endpoint.IsLoopback || endpoint.Scheme is not ("http" or "https") ||
                endpoint.UserInfo.Length != 0 || endpoint.AbsolutePath != "/mcp" || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
                throw new ArgumentException("Use the local loopback /mcp endpoint.");
            var token = runtime?.ScopedToken ?? Environment.GetEnvironmentVariable("LLM_HUDDLE_AGENT_TOKEN") ?? "";
            var parts = token.Split('.');
            if (parts.Length != 5 || parts[0] != "lha1" || parts[1].StartsWith("api-", StringComparison.OrdinalIgnoreCase) ||
                parts[1].Length is < 1 or > 64 || parts[1].Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')))
                throw new ArgumentException("Supply the sidecar's scoped native-agent credential through its private wrapper.");
            var data = runtime?.RuntimeDataDirectory ?? Environment.GetEnvironmentVariable("ANTIGRAVITY_EXECUTABLE_DATA_DIR");
            if (string.IsNullOrWhiteSpace(data) || !Path.IsPathFullyQualified(data))
                throw new ArgumentException("Launch this command as an explicitly configured Antigravity sidecar.");
            var executable = runtime?.NativeCommand ?? ResolveAgentApi(Environment.GetEnvironmentVariable("PATH") ?? "", workspace)
                ?? throw new ArgumentException("The Antigravity sidecar did not supply a trusted native agentapi executable.");
            var ledger = new WakeLedger(Path.Combine(data, "llm-huddle-planning-wakes.db"), endpoint.GetLeftPart(UriPartial.Authority), parts[1], conversationId, projectId);
            var approvalLedger = new WakeLedger(Path.Combine(data, "llm-huddle-planning-wakes.db"), endpoint.GetLeftPart(UriPartial.Authority), parts[1], conversationId, projectId, purpose: "approval");
            var destinationHost=nativeWorkspace is null?null:new AntigravityDestinationHost(workspace);
            var destinations=new NativeDestinationStore(Path.Combine(workspace,".llm-huddle","native-destinations.db"));
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ConsoleCancelEventHandler cancelled = (_, args) => { args.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += cancelled;
            try
            {
                var failures = 0;
                while (!stop.IsCancellationRequested && (routeEnabled?.Invoke()??true))
                {
                    try
                    {
                        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
                        var transport = new HttpClientTransport(new() { Endpoint = endpoint, TransportMode = HttpTransportMode.StreamableHttp,
                            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token } }, http);
                        await using var client = await McpClient.CreateAsync(transport, cancellationToken: stop.Token);
                        async Task<JsonElement> Tool(string name, object arguments, CancellationToken ct)
                        {
                            var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(arguments))!;
                            var result = await client.CallToolAsync(new CallToolRequestParams { Name = name, Arguments = args }, ct);
                            if (result.IsError == true) throw new InvalidOperationException("Scoped planning query was declined.");
                            var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
                            return JsonDocument.Parse(text).RootElement.Clone();
                        }
                        string? cursor = null;
                        var snapshot = await Tool("huddle_plan_inbox", new { }, stop.Token);
                        while (!stop.IsCancellationRequested && (routeEnabled?.Invoke()??true))
                        {
                            if(destinationHost is not null)
                            {
                                destinationHost.Heartbeat(projectId,huddleId??"",parts[1],nativeWorkspace!,conversationId,allowNewChats);
                                foreach(var pending in destinations.Pending().Where(p=>p.Project==projectId&&(huddleId is null||p.Huddle==huddleId)))
                                {
                                    if(!destinations.List(projectId,pending.Huddle).Any(d=>d.AgentId==parts[1]))continue;
                                    await destinationHost.ProcessOnceAsync(projectId,pending.Huddle,parts[1],nativeWorkspace!,destinations,async ct=>
                                    {
                                        var response=await Tool("huddle_plan_read",new {huddleId=pending.Huddle,compact=false},ct);
                                        return HuddleJson.Deserialize<PlanningHuddleConversation>(response.GetProperty("conversation").GetRawText());
                                    },(_,destination,instruction,ct)=>AntigravityDestinationHost.SendAsync(executable,destination,instruction,ct),stop.Token,
                                    choice=>choice.Mode=="new"?allowNewChats:choice.NativeId==conversationId);
                                }
                            }
                            if (wakeOnApproval && !destinations.List(projectId,huddleId!).Any(d=>d.AgentId==parts[1]))
                                await ProcessApprovalOnceAsync(parts[1], projectId, huddleId!, approvalLedger, async ct =>
                                {
                                    var response = await Tool("huddle_plan_read", new { huddleId,compact=false}, ct);
                                    return HuddleJson.Deserialize<PlanningHuddleConversation>(response.GetProperty("conversation").GetRawText());
                                }, async (message, ct) =>
                                {
                                    async Task<PlanningHuddle> ReadApproved(CancellationToken token)
                                    {
                                        var read=await Tool("huddle_plan_read",new {huddleId,compact=false},token);
                                        return HuddleJson.Deserialize<PlanningHuddleConversation>(read.GetProperty("conversation").GetRawText()).Huddle;
                                    }
                                    var current=await ReadApproved(ct);var revision=current.Revision;
                                    var isInitial=message==ApprovalInvitation(huddleId!,revision);
                                    var isFollowUp=!isInitial&&message.StartsWith($"Approved follow-up handoff: read huddle {huddleId}, revision {revision}",StringComparison.Ordinal);
                                    if(current.ProjectId!=projectId||!current.WorkAuthorized||(!isInitial&&!isFollowUp))return false;
                                    var requestId=isInitial
                                        ? "approved-wake-"+huddleId+"-"+revision
                                        : "approved-followup-"+Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(huddleId+":"+revision+":"+message)))[..24];
                                    var claimed=await Tool("huddle_plan_delivery",new {huddleId,expectedRevision=revision,requestId,mode="antigravity-approved",status="attempted"},ct);
                                    if(!claimed.GetProperty("acquired").GetBoolean())return false;
                                    var lease=claimed.GetProperty("lease").GetString();
                                    try
                                    {
                                        var latest=await ReadApproved(ct);
                                        var valid=latest.ProjectId==projectId&&latest.Revision==revision&&latest.WorkAuthorized;
                                        var accepted=valid&&await SendAsync(executable,workspace,conversationId,message,ct);
                                        await Tool("huddle_plan_delivery",new {huddleId,expectedRevision=revision,requestId,mode="antigravity-approved",status=accepted?"accepted":"failed",lease},ct);
                                        return accepted;
                                    }
                                    catch
                                    {
                                        using var finish=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                                        try{await Tool("huddle_plan_delivery",new {huddleId,expectedRevision=revision,requestId,mode="antigravity-approved",status="uncertain",lease},finish.Token);}catch(Exception ex) when(ex is IOException or HttpRequestException or InvalidOperationException or OperationCanceledException or ModelContextProtocol.McpException){}
                                        throw;
                                    }
                                }, stop.Token);
                            foreach (var item in snapshot.GetProperty("items").EnumerateArray())
                            {
                                if (item.GetProperty("projectId").GetString() != projectId) continue;
                                var id = item.GetProperty("huddleId").GetString()!;
                                if (huddleId is not null && id != huddleId) continue;
                                if (!Guid.TryParseExact(id, "N", out _)) continue;
                                async Task<PlanningHuddleConversation> Read(CancellationToken ct)
                                {
                                    var read = await Tool("huddle_plan_read", new { huddleId = id,compact=false}, ct);
                                    return HuddleJson.Deserialize<PlanningHuddleConversation>(read.GetProperty("conversation").GetRawText());
                                }
                                async Task<bool> SendPlanning(string message,CancellationToken ct)
                                {
                                    if(!(routeEnabled?.Invoke()??true))return false;
                                    var current=await Read(ct);
                                    var revision=current.Huddle.Revision;
                                    var requestId=WakeRequestId(id,WakeKey(parts[1],current)!);
                                    var claimed=await Tool("huddle_plan_delivery",new {huddleId=id,expectedRevision=revision,requestId,mode="antigravity",status="attempted"},ct);
                                    if(!claimed.GetProperty("acquired").GetBoolean())return false;
                                    var lease=claimed.GetProperty("lease").GetString();
                                    try
                                    {
                                        var latest=await Read(ct);
                                        if(!(routeEnabled?.Invoke()??true)||latest.Huddle.ProjectId!=projectId||latest.Huddle.Revision!=revision||WakeKey(parts[1],latest) is null||message!=Invitation(id,revision))
                                        {
                                            await Tool("huddle_plan_delivery",new {huddleId=id,expectedRevision=revision,requestId,mode="antigravity",status="failed",lease},ct);
                                            return false;
                                        }
                                        var accepted=await SendAsync(executable,workspace,conversationId,message,ct);
                                        await Tool("huddle_plan_delivery",new {huddleId=id,expectedRevision=revision,requestId,mode="antigravity",status=accepted?"accepted":"failed",lease},ct);
                                        return accepted;
                                    }
                                    catch
                                    {
                                        using var finish=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                                        try{await Tool("huddle_plan_delivery",new {huddleId=id,expectedRevision=revision,requestId,mode="antigravity",status="uncertain",lease},finish.Token);}catch(Exception ex) when(ex is IOException or HttpRequestException or InvalidOperationException or OperationCanceledException or ModelContextProtocol.McpException){}
                                        throw;
                                    }
                                }
                                await ProcessOnceAsync(parts[1], conversationId, projectId, HuddleJson.Deserialize<PlanningHuddle>(item.GetRawText()), ledger, Read,
                                    SendPlanning, stop.Token, huddleId);
                            }
                            failures = 0;
                            var next = await Tool("huddle_plan_wait", new { afterCursor = cursor, timeoutSeconds = 30,projectId,huddleId,listenerMode="antigravity" }, stop.Token);
                            cursor = next.GetProperty("nextCursor").GetString();
                            if (next.GetProperty("changed").GetBoolean()) snapshot = next;
                            else await Task.Delay(TimeSpan.FromSeconds(2), stop.Token);
                        }
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or JsonException or TimeoutException or ModelContextProtocol.McpException)
                    {
                        // Metadata only: never print tokens, native IDs, goals, transcripts or host output.
                        Console.Error.WriteLine("Planning wake listener is temporarily unavailable; backing off.");
                        await Task.Delay(TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(6, failures++)))), stop.Token);
                    }
                }
                return 0;
            }
            finally { Console.CancelKeyPress -= cancelled; }
        }
        catch (OperationCanceledException) { return 0; }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException or SqliteException)
        { Console.Error.WriteLine("Wake sidecar configuration is unavailable. Check its explicit conversation binding, scoped credential and host-provided runtime context."); return 1; }
    }

    internal static async Task<bool> ProcessOnceAsync(string agent, string conversation, string projectId, PlanningHuddle candidate, WakeLedger ledger,
        Func<CancellationToken, Task<PlanningHuddleConversation>> read, Func<string, CancellationToken, Task<bool>> send, CancellationToken ct = default,
        string? boundHuddleId = null)
    {
        if (candidate.ProjectId != projectId || boundHuddleId is not null && candidate.HuddleId != boundHuddleId) return false;
        var current = await read(ct);
        if (current.Huddle.ProjectId != projectId || boundHuddleId is not null && current.Huddle.HuddleId != boundHuddleId) return false;
        if (WakeKey(agent, current) is not { } key || ledger.Claim(current.Huddle.HuddleId, key) is not { } lease) return false;
        var success = false; var definiteFailure = false;
        try
        {
            var latest = await read(ct);
            if (latest.Huddle.ProjectId != projectId || boundHuddleId is not null && latest.Huddle.HuddleId != boundHuddleId || WakeKey(agent, latest) != key) return false;
            var message = Invitation(latest.Huddle.HuddleId, latest.Huddle.Revision);
            success = await send(message, ct); definiteFailure = !success; return success;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { definiteFailure = true; return false; }
        finally { ledger.Complete(current.Huddle.HuddleId, lease, success, definiteFailure); }
    }

    // Separate per-revision ledger rows keep planning limits and older failed approvals from consuming a new handoff.
    internal static async Task<bool> ProcessApprovalOnceAsync(string agent, string projectId, string huddleId, WakeLedger ledger,
        Func<CancellationToken, Task<PlanningHuddleConversation>> read, Func<string, CancellationToken, Task<bool>> send, CancellationToken ct = default)
    {
        bool Eligible(PlanningHuddle h) => h.ProjectId == projectId && h.HuddleId == huddleId &&
            h.State == PlanningHuddleState.Approved && h.AllAccepted &&
            h.Participants.Any(p => p.AgentId == agent && p.AcceptedRevision == h.Revision && p.Role is not null && p.Contribution is not null);
        var current = await read(ct);
        if (!Eligible(current.Huddle)) return false;
        var revision = current.Huddle.Revision;
        var row = huddleId + ":approved:" + revision.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (ledger.Claim(row, "approved") is { } lease)
        {
            var success = false; var definiteFailure = false;
            try
            {
                var latest = await read(ct);
                if (!Eligible(latest.Huddle) || latest.Huddle.Revision != revision) return false;
                success = await send(ApprovalInvitation(huddleId, revision), ct); definiteFailure = !success; return success;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            { definiteFailure = true; return false; }
            finally { ledger.Complete(row, lease, success, definiteFailure); }
        }
        // This chat reports no delivery position. The ledger row below sends each message once, so consider every message since approval.
        if (PlanningHuddleStore.LatestTargetedFollowUp(current, agent, 0) is not { } followUp) return false;
        var readFrom = current.Events.Where(e => e.ActorId == agent && e.ActorKind == PlanningActorKind.Agent && e.Sequence < followUp.TargetSequence)
            .Select(e => e.Sequence).Append(followUp.DeltaFromSequence).Max();
        var followRow = $"{huddleId}:approved-followup:{revision}:{followUp.TargetSequence}";
        if (ledger.Claim(followRow, "followup") is not { } followLease) return false;
        var followSuccess = false; var followFailure = false;
        try
        {
            var latest = await read(ct);
            if (!Eligible(latest.Huddle) || latest.Huddle.Revision != revision) return false;
            followSuccess = await send(FollowUpInvitation(huddleId, revision, agent, followUp.TargetSequence, readFrom), ct);
            followFailure = !followSuccess;
            return followSuccess;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { followFailure = true; return false; }
        finally { ledger.Complete(followRow, followLease, followSuccess, followFailure); }
    }

    internal static string ApprovalInvitation(string id, int revision)
    {
        if (!Guid.TryParseExact(id, "N", out _) || revision < 1) throw new ArgumentException("Invalid approved reference.");
        return $"Approved milestone handoff: read huddle {id}, revision {revision} with huddle_plan_read. Verify this exact revision remains approved, read the scope and your own contribution, and start your approved milestone in this linked chat using your normal native permissions. If stopped, revoked or changed, do not start. Post tangible progress and evidence with huddle_plan_discuss using approvedRevision={revision}; do not merely acknowledge this notice.";
    }

    internal static string FollowUpInvitation(string id, int revision, string agent, long targetSequence, long afterSequence)
    {
        if (!Guid.TryParseExact(id, "N", out _) || revision < 1) throw new ArgumentException("Invalid approved reference.");
        return $"Approved follow-up handoff: read huddle {id}, revision {revision} using huddle_plan_read with afterSequence={afterSequence} and compact=true. New peer review or owner guidance addressed @{agent} (through sequence {targetSequence}). Verify revision {revision} remains approved and post your updated progress or review response with huddle_plan_discuss using approvedRevision={revision}.";
    }

    internal static string? WakeKey(string agent, PlanningHuddleConversation conversation)
    {
        var h = conversation.Huddle;
        if (h.State is not (PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested) || h.PlanningExpiresAtUtc <= DateTimeOffset.UtcNow) return null;
        var own = h.Participants.FirstOrDefault(p => p.AgentId == agent);
        if (own is null || own.AcceptedRevision == h.Revision || own.RemainingContributions == 0) return null;
        var peers = PlanningHuddleStore.AddressedTo(conversation, agent).Where(e =>
            (e.ActorKind == PlanningActorKind.Agent && e.ActorId != agent &&
             (e.Kind is "planning.discussion" or "plan.role_proposed" || e.Kind=="plan.role_suggested" && TargetedSuggestion(e.DataJson,agent))) ||
            (e.ActorKind == PlanningActorKind.Owner && e.Kind == "owner.message"))
            .Select(e => e.Sequence).DefaultIfEmpty(0).Max();
        if (own.Role is not null && !h.AllRolesProposed && peers == 0) return null;
        return h.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + peers;
    }
    private static bool TargetedSuggestion(string? data,string agent)
    {
        try{using var json=JsonDocument.Parse(data??"null");return json.RootElement.ValueKind==JsonValueKind.Object&&
            json.RootElement.TryGetProperty("peerAgentId",out var peer)&&peer.GetString()==agent;}
        catch(JsonException){return false;}
    }
    internal static string Invitation(string id, int revision)
    {
        if (!Guid.TryParseExact(id, "N", out _) || revision < 1) throw new ArgumentException("Invalid planning reference.");
        return $"Planning invitation: read huddle {id}, revision {revision} with huddle_plan_read. Discuss the goal, propose only your own role, and accept the current agreed plan. Do not start work without the owner's current approval.";
    }
    internal static string WakeRequestId(string huddleId,string key)=>"wake-"+Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(huddleId+":"+key)));
    internal static string ValidateId(string id) => Guid.TryParseExact(id, "D", out var uuid) ? uuid.ToString("D") :
        Guid.TryParseExact(id, "N", out uuid) ? uuid.ToString("N") : throw new ArgumentException("Bind one explicit native conversation UUID or 32-hex ID.");

    internal static AgentApiCommand? ResolveAgentApi(string path, string workspace)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = entry.Trim('"'); if (!Path.IsPathFullyQualified(directory)) continue;
            foreach (var name in OperatingSystem.IsWindows() ? new[] { "agentapi.exe", "agentapi.bat" } : new[] { "agentapi" })
            {
                var candidate = Path.GetFullPath(Path.Combine(directory, name));
                if (candidate.StartsWith(root + Path.DirectorySeparatorChar, comparison) || !File.Exists(candidate)) continue;
                if (new FileInfo(candidate).LinkTarget is not null) continue;
                if (name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                {
                    var shim = RecognizeWindowsShim(candidate, root); if (shim is not null) return shim;
                    continue;
                }
                if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(candidate) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0) continue;
                return new(candidate, []);
            }
        }
        return null;
    }
    internal static AgentApiCommand? RecognizeWindowsShim(string shim, string workspace)
    {
        if (!Path.GetFileName(shim).Equals("agentapi.bat", StringComparison.OrdinalIgnoreCase) || !File.Exists(shim) ||
            new FileInfo(shim).LinkTarget is not null || new FileInfo(shim).Length > 4096) return null;
        var match = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(shim),
            "\\A(?i:@echo off)\\r?\\n\"([^\"\\r\\n]+)\" agentapi %\\*\\r?\\n?\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        var executable = match.Groups[1].Value;
        if (!Path.IsPathFullyQualified(executable) || !Path.GetFileName(executable).Equals("language_server.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(executable)) return null;
        executable = Path.GetFullPath(executable);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if (executable.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || new FileInfo(executable).LinkTarget is not null) return null;
        return new(executable, ["agentapi"]);
    }
    internal static async Task<bool> SendAsync(AgentApiCommand executable, string workspace, string conversation, string message, CancellationToken ct)
    {
        conversation = ValidateId(conversation);
        var start = new ProcessStartInfo(executable.Executable) { WorkingDirectory = workspace, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }.WithUtf8Streams();
        foreach (var argument in executable.PrefixArguments) start.ArgumentList.Add(argument);
        start.ArgumentList.Add("send-message"); start.ArgumentList.Add(conversation); start.ArgumentList.Add(message);
        // agentapi needs Antigravity's sidecar runtime environment, but not Huddle's scoped bearer token.
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("LLM_HUDDLE_", StringComparison.OrdinalIgnoreCase) ||
            k.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase) || k is "NODE_OPTIONS" or "BASH_ENV" or "ENV").ToArray()) start.Environment.Remove(key);
        using var process = Process.Start(start) ?? throw new IOException("Host command unavailable.");
        async Task Drain(StreamReader stream) { var buffer = new char[4096]; while (await stream.ReadAsync(buffer.AsMemory(), ct) != 0) { } }
        var stdout = Drain(process.StandardOutput); var stderr = Drain(process.StandardError);
        try
        {
            await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(20), ct);
            await Task.WhenAll(stdout, stderr); return process.ExitCode == 0;
        }
        catch { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } throw; }
    }
}

internal sealed class WakeLedger
{
    private readonly string _connectionString, _scope;
    private readonly TimeProvider _clock;
    internal WakeLedger(string file, string origin, string agent, string conversation, string project, TimeProvider? clock = null, string purpose = "planning")
    {
        var path = Path.GetFullPath(file); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 5 }.ToString();
        _scope = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(purpose == "planning" ? new[] { origin, agent, conversation, project } : new[] { origin, agent, conversation, project, purpose }))));
        _clock = clock ?? TimeProvider.System;
        using var db = Open(); using var command = db.CreateCommand(); command.CommandText = """
            CREATE TABLE IF NOT EXISTS planning_wakes(scope TEXT NOT NULL,huddle TEXT NOT NULL,last_key TEXT,lease TEXT,
            lease_until INTEGER NOT NULL DEFAULT 0,next_at INTEGER NOT NULL DEFAULT 0,attempts INTEGER NOT NULL DEFAULT 0,
            successes INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(scope,huddle));
            """; command.ExecuteNonQuery();
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
    internal string? Claim(string huddle, string key)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); var now = _clock.GetUtcNow().ToUnixTimeSeconds();
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = """
            DELETE FROM planning_wakes WHERE scope=$scope AND lease_until<=$now AND next_at<$now-604800 AND successes=0;
            INSERT OR IGNORE INTO planning_wakes(scope,huddle) SELECT $scope,$huddle WHERE
                (SELECT count(*) FROM planning_wakes WHERE scope=$scope)<128;
            UPDATE planning_wakes SET last_key=$key,lease=$lease,lease_until=$until,next_at=$next,attempts=attempts+1
            WHERE scope=$scope AND huddle=$huddle AND (last_key IS NULL OR last_key<>$key)
                AND lease_until<=$now AND next_at<=$now AND attempts<12 AND successes<8;
            SELECT lease FROM planning_wakes WHERE scope=$scope AND huddle=$huddle;
            """;
        var lease = Guid.NewGuid().ToString("N");
        foreach (var pair in new (string, object)[] { ("$scope",_scope),("$huddle",huddle),("$key",key),("$lease",lease),("$until",now+30),("$next",now+60),("$now",now) }) command.Parameters.AddWithValue(pair.Item1,pair.Item2);
        var returned = command.ExecuteScalar() as string; tx.Commit(); return returned == lease ? lease : null;
    }
    internal void Complete(string huddle, string lease, bool success, bool definiteFailure)
    {
        using var db = Open(); using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE planning_wakes SET lease=NULL,lease_until=0,successes=successes+$success,
            last_key=CASE WHEN $failure=1 THEN NULL ELSE last_key END,
            next_at=$now+CASE WHEN $failure=1 THEN min(900,60*(1 << min(4,attempts-1))) ELSE 60 END
            WHERE scope=$scope AND huddle=$huddle AND lease=$lease;
            """;
        command.Parameters.AddWithValue("$scope",_scope);command.Parameters.AddWithValue("$huddle",huddle);command.Parameters.AddWithValue("$lease",lease);
        command.Parameters.AddWithValue("$success",success?1:0);command.Parameters.AddWithValue("$failure",definiteFailure?1:0);command.Parameters.AddWithValue("$now",_clock.GetUtcNow().ToUnixTimeSeconds());command.ExecuteNonQuery();
    }
    private SqliteConnection Open() { var db = new SqliteConnection(_connectionString); try { db.Open(); return db; } catch { db.Dispose(); throw; } }
}
