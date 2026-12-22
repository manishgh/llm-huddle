using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using LlmHuddle.Cli.Worker;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LlmHuddle.Cli.Server;

/// <summary>Opt-in host process. Browser configuration can select connections, never executable commands.</summary>
internal static class AntigravityPlanningBridge
{
    internal static async Task<int> RunAsync(string workspace,string address,string? projectId=null,
        CancellationToken ct=default,AntigravityPlanningWake.WakeRuntimeOptions? runtime=null,bool workOnly=false)
    {
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
        ConsoleCancelEventHandler cancel=(_,args)=>{args.Cancel=true;stop.Cancel();};Console.CancelKeyPress+=cancel;
        var workers=new Dictionary<string,(string Generation,CancellationTokenSource Stop,Task Task)>();
        try
        {
            if(projectId is not null&&(projectId.Length is <1 or >128||projectId.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not ('-' or '_'))))
                throw new ArgumentException("Use an explicit project ID.");
            var root=Path.GetFullPath(workspace);
            if(!Directory.Exists(root))throw new ArgumentException("Use an existing node workspace.");
            if(!Uri.TryCreate(address,UriKind.Absolute,out var endpoint)||!endpoint.IsLoopback||endpoint.Scheme is not ("http" or "https")||
                endpoint.AbsolutePath!="/mcp"||endpoint.UserInfo.Length!=0||endpoint.Query.Length!=0||endpoint.Fragment.Length!=0)
                throw new ArgumentException("Use a local node /mcp endpoint.");
            var token=runtime?.ScopedToken??Environment.GetEnvironmentVariable("LLM_HUDDLE_AGENT_TOKEN");
            var agent=NativePlanningListener.Principal(token);
            var data=runtime?.RuntimeDataDirectory??Environment.GetEnvironmentVariable("ANTIGRAVITY_EXECUTABLE_DATA_DIR");
            if(string.IsNullOrWhiteSpace(data)||!Path.IsPathFullyQualified(data))throw new ArgumentException("Run inside the configured Antigravity sidecar.");
            var command=runtime?.NativeCommand??AntigravityPlanningWake.ResolveAgentApi(Environment.GetEnvironmentVariable("PATH")??"",root)
                ??throw new ArgumentException("The sidecar did not supply a trusted native agentapi command.");
            var actualRuntime=new AntigravityPlanningWake.WakeRuntimeOptions(token!,data,command);
            using var http=new HttpClient(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(45)};
            await using var client=await McpClient.CreateAsync(new HttpClientTransport(new(){Endpoint=endpoint,
                TransportMode=HttpTransportMode.StreamableHttp,AdditionalHeaders=new Dictionary<string,string>{{"Authorization","Bearer "+token}}},http),cancellationToken:stop.Token);
            // Authenticate before reading owner connection rows or advertising host availability.
            await client.ListToolsAsync(cancellationToken:stop.Token);
            async Task<JsonElement> Tool(string name,object args,CancellationToken cancellation)
            {
                var result=await client.CallToolAsync(new CallToolRequestParams{Name=name,Arguments=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(JsonSerializer.Serialize(args))},cancellation);
                if(result.IsError==true)throw new InvalidOperationException("Scoped planning operation was declined.");
                return JsonSerializer.Deserialize<JsonElement>(string.Concat(result.Content.OfType<TextContentBlock>().Select(c=>c.Text)));
            }
            await Tool("huddle_plan_inbox",new {},stop.Token);
            var authenticatedAt=DateTimeOffset.UtcNow;
            var store=new ProjectPlanningConnectionStore(Path.Combine(root,".llm-huddle","project-planning.db"));
            var plans=new PlanningHuddleStore(Path.Combine(root,".llm-huddle","planning.db"));
            if(workOnly)
            {
                var destinations=new NativeDestinationStore(Path.Combine(root,".llm-huddle","native-destinations.db"));
                var bridge=new AntigravityWorkBridge(agent,store,destinations,new AntigravityDestinationHost(root),plans);
                while(!stop.IsCancellationRequested)
                {
                    await Tool("huddle_plan_inbox",new {},stop.Token);
                    await bridge.PollAsync(async (id,cancellation)=>
                    {
                        var result=await Tool("huddle_plan_read",new {huddleId=id,compact=false},cancellation);
                        return result.GetProperty("conversation").Deserialize<PlanningHuddleConversation>(HuddleJson.Options)!;
                    },(_,destination,instruction,cancellation)=>AntigravityDestinationHost.SendAsync(command,destination,instruction,cancellation),stop.Token);
                    await Task.Delay(TimeSpan.FromSeconds(5),stop.Token);
                }
                return 0;
            }
            async Task<string?> Recover(ProjectPlanningConnection binding,CancellationToken cancellation)
            {
                var claim=store.PendingNativeChatRecoveryClaim(binding.ConnectionId,binding.Generation);
                if(claim is null||!Active(store,binding))return null;
                var huddles=plans.List(binding.ProjectId).Where(h=>h.Participants.Any(p=>p.AgentId==agent)).Take(129).ToArray();
                if(huddles.Length>128)return null;
                var receipts=huddles.SelectMany(h=>plans.WakeReceipts(binding.ProjectId,h.HuddleId)).Where(r=>r.AgentId==agent&&r.Mode=="antigravity"&&r.Status=="accepted").ToArray();
                var found=AntigravityPlanningRecovery.Find(data,binding,claim,receipts,DateTimeOffset.UtcNow,
                    allowLegacy:!store.NativeChatUsesCorrelation(binding.ConnectionId,binding.Generation,claim));
                if(found is null)return null;
                var authenticated=await Tool("huddle_plan_read",new {huddleId=found.Receipt.HuddleId,compact=false},cancellation);
                var conversation=authenticated.GetProperty("conversation").Deserialize<PlanningHuddleConversation>(HuddleJson.Options)!;
                if(conversation.Huddle.ProjectId!=binding.ProjectId||!conversation.Huddle.Participants.Any(p=>p.AgentId==agent)||!Active(store,binding))return null;
                return store.RecoverNativeChat(binding.ConnectionId,binding.Generation,claim,found.NativeId)?found.NativeId:null;
            }
            while(!stop.IsCancellationRequested)
            {
                if(DateTimeOffset.UtcNow-authenticatedAt>=TimeSpan.FromSeconds(5))
                {await Tool("huddle_plan_inbox",new {},stop.Token);authenticatedAt=DateTimeOffset.UtcNow;}
                var connections=store.ListEnabled(agent,"antigravity").Where(c=>MatchesProject(c,projectId)).ToArray();
                foreach(var worker in workers.ToArray())
                    if(!connections.Any(c=>c.ConnectionId==worker.Key&&c.Generation==worker.Value.Generation))worker.Value.Stop.Cancel();
                foreach(var connection in connections)
                {
                    var current=store.Find(connection.ConnectionId);
                    if(current is null||!current.Enabled||current.Generation!=connection.Generation)continue;
                    var status=current.NativeId is not null?"connected":current.Status is "uncertain" or "creating"?current.Status:"idle";
                    store.Heartbeat(current.ConnectionId,current.Generation,status,status=="idle"?"Antigravity planning adapter is idle and waiting for a project invitation.":current.Detail);
                    if(workers.TryGetValue(current.ConnectionId,out var previous))
                    {
                        if(previous.Generation==current.Generation&&!previous.Task.IsCompleted)continue;
                        previous.Stop.Cancel();try{await previous.Task;}catch(OperationCanceledException){}previous.Stop.Dispose();workers.Remove(current.ConnectionId);
                    }
                    var workerStop=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    var task=RunConnectionAsync(store,current,agent,Tool,
                        (binding,instruction,cancellation)=>AntigravityDestinationHost.SendAsync(command,
                            new(agent,"antigravity","new",null,binding.WorkspacePath,"planning","Dedicated project planning chat"),
                            instruction,cancellation,"Huddle project planning"),
                        (binding,nativeId,cancellation)=>AntigravityPlanningWake.RunAsync(nativeId,root,address,binding.ProjectId,cancellation,actualRuntime,
                            routeEnabled:()=>Active(store,binding)),workerStop.Token,Recover);
                    workers[current.ConnectionId]=(current.Generation,workerStop,task);
                }
                await Task.Delay(TimeSpan.FromSeconds(1),stop.Token);
            }
            return 0;
        }
        catch(OperationCanceledException)when(stop.IsCancellationRequested){return 0;}
        catch(Exception ex)when(ex is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or HttpRequestException or JsonException or ModelContextProtocol.McpException or Microsoft.Data.Sqlite.SqliteException or System.ComponentModel.Win32Exception)
        {Console.Error.WriteLine("Planning bridge is unavailable. Check the scoped credential, local node, owner project connection and Antigravity sidecar configuration.");return 1;}
        finally
        {
            stop.Cancel();foreach(var worker in workers.Values)worker.Stop.Cancel();
            try{await Task.WhenAll(workers.Values.Select(w=>w.Task)).WaitAsync(TimeSpan.FromSeconds(5));}
            catch(Exception ex)when(ex is OperationCanceledException or TimeoutException or IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or System.ComponentModel.Win32Exception){}
            foreach(var worker in workers.Values)worker.Stop.Dispose();
            Console.CancelKeyPress-=cancel;
        }
    }
    internal static bool MatchesProject(ProjectPlanningConnection binding,string? projectId)
        =>projectId is null?!binding.RequiresProjectBoundHost:binding.ProjectId==projectId;

    internal static bool Active(ProjectPlanningConnectionStore store,ProjectPlanningConnection binding)
    {
        var current=store.Find(binding.ConnectionId);
        return current is {Enabled:true}&&current.Generation==binding.Generation&&current.ProjectId==binding.ProjectId&&
            current.AgentId==binding.AgentId&&current.Host=="antigravity"&&NativeDestinationService.SameFolder(current.WorkspacePath,binding.WorkspacePath);
    }
    internal static async Task RunConnectionAsync(ProjectPlanningConnectionStore store,ProjectPlanningConnection binding,string agent,
        Func<string,object,CancellationToken,Task<JsonElement>> tool,
        Func<ProjectPlanningConnection,string,CancellationToken,Task<NativeDispatchResult>> create,
        Func<ProjectPlanningConnection,string,CancellationToken,Task<int>> wake,CancellationToken ct,
        Func<ProjectPlanningConnection,CancellationToken,Task<string?>>? recover=null)
    {
        if(binding.AgentId!=agent||binding.Host!="antigravity"||!Active(store,binding))return;
        try
        {
            var current=store.Find(binding.ConnectionId)!;
            if(current.NativeId is not null)
            {await wake(binding,AntigravityPlanningWake.ValidateId(current.NativeId),ct);return;}
            if(store.PendingNativeChatRecoveryClaim(binding.ConnectionId,binding.Generation) is not null)
            {
                var recovered=recover is null?null:await recover(binding,ct);
                if(recovered is not null&&Active(store,binding))await wake(binding,AntigravityPlanningWake.ValidateId(recovered),ct);
                return;
            }
            string? cursor=null;
            while(Active(store,binding))
            {
                ct.ThrowIfCancellationRequested();
                var snapshot=await tool("huddle_plan_wait",new {projectId=binding.ProjectId,listenerMode="antigravity",afterCursor=cursor,timeoutSeconds=15},ct);
                cursor=snapshot.GetProperty("nextCursor").GetString();
                if(!snapshot.GetProperty("changed").GetBoolean())continue;
                foreach(var item in snapshot.GetProperty("items").EnumerateArray())
                {
                    var candidate=item.Deserialize<PlanningHuddle>(HuddleJson.Options)!;
                    if(candidate.ProjectId!=binding.ProjectId||!candidate.Participants.Any(p=>p.AgentId==agent)||
                        candidate.State is not (PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested))continue;
                    async Task<PlanningHuddleConversation> Read()
                    {
                        var result=await tool("huddle_plan_read",new {huddleId=candidate.HuddleId,compact=false},ct);
                        return result.GetProperty("conversation").Deserialize<PlanningHuddleConversation>(HuddleJson.Options)!;
                    }
                    var plan=await Read();
                    if(!Active(store,binding)||plan.Huddle.ProjectId!=binding.ProjectId||AntigravityPlanningWake.WakeKey(agent,plan) is null)continue;
                    var claim=store.ClaimNativeChat(binding.ConnectionId,binding.Generation);
                    if(claim is null)
                    {store.Heartbeat(binding.ConnectionId,binding.Generation,"uncertain","A prior native chat creation attempt has no confirmed result. Inspect Antigravity; no duplicate will be created.");return;}
                    var invoked=false;
                    try
                    {
                        var latest=await Read();
                        var key=AntigravityPlanningWake.WakeKey(agent,latest);
                        if(!Active(store,binding)||latest.Huddle.ProjectId!=binding.ProjectId||key is null)
                        {store.ReleaseNativeChatBeforeSend(binding.ConnectionId,binding.Generation,claim);return;}
                        var revision=latest.Huddle.Revision;
                        var requestId=AntigravityPlanningWake.WakeRequestId(candidate.HuddleId,key);
                        var delivery=await tool("huddle_plan_delivery",new {huddleId=candidate.HuddleId,expectedRevision=revision,requestId,mode="antigravity",status="attempted"},ct);
                        if(!delivery.GetProperty("acquired").GetBoolean())
                        {store.ReleaseNativeChatBeforeSend(binding.ConnectionId,binding.Generation,claim);return;}
                        var lease=delivery.GetProperty("lease").GetString();
                        async Task Record(string status,CancellationToken cancellation)=>_ = await tool("huddle_plan_delivery",new {huddleId=candidate.HuddleId,expectedRevision=revision,requestId,mode="antigravity",status,lease},cancellation);
                        var beforeCreate=await Read();
                        if(!Active(store,binding)||beforeCreate.Huddle.ProjectId!=binding.ProjectId||beforeCreate.Huddle.Revision!=revision||AntigravityPlanningWake.WakeKey(agent,beforeCreate) is null)
                        {await Record("failed",ct);store.ReleaseNativeChatBeforeSend(binding.ConnectionId,binding.Generation,claim);return;}
                        ct.ThrowIfCancellationRequested();
                        NativeDispatchResult result;
                        try
                        {
                            invoked=true;
                            result=await create(binding,CreationPrompt(binding,claim,candidate.HuddleId,revision),ct);
                            await Record(result.Success?"accepted":"failed",ct);
                        }
                        catch
                        {
                            using var finish=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                            try{await Record("uncertain",finish.Token);}catch(Exception ex)when(ex is IOException or InvalidOperationException or OperationCanceledException or ModelContextProtocol.McpException){}
                            throw;
                        }
                        var nativeId=result.Success&&Guid.TryParse(result.NativeId,out var id)?id.ToString("D"):null;
                        var recorded=store.CompleteNativeChat(binding.ConnectionId,binding.Generation,claim,nativeId,nativeId is not null);
                        if(recorded&&nativeId is not null&&Active(store,binding))await wake(binding,nativeId,ct);
                        return;
                    }
                    catch
                    {if(invoked)store.CompleteNativeChat(binding.ConnectionId,binding.Generation,claim,null,false);else store.ReleaseNativeChatBeforeSend(binding.ConnectionId,binding.Generation,claim);throw;}
                }
            }
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception ex)when(ex is IOException or InvalidOperationException or UnauthorizedAccessException or HttpRequestException or JsonException or ModelContextProtocol.McpException or System.ComponentModel.Win32Exception)
        {store.Heartbeat(binding.ConnectionId,binding.Generation,"uncertain","The native planning route could not be confirmed. No automatic duplicate chat creation.");}
    }
    internal static string CreationInstruction(string projectId)=>
        "This is a dedicated planning chat for Huddle project "+projectId+". Use only your authenticated participant identity for planning. Do not perform implementation work, edit files, hand off work, or infer owner approval.";
    internal static string CreationPrompt(ProjectPlanningConnection binding,string claim,string huddle,int revision)=>
        AntigravityPlanningRecovery.LegacyPrompt(binding.ProjectId,huddle,revision)+"\nHuddle planning correlation: "+
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(binding.ConnectionId+"\n"+binding.Generation+"\n"+claim)));
}
