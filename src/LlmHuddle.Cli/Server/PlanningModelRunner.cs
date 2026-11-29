using System.Text;
using System.Text.Json;
using LlmHuddle.Core.Caching;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LlmHuddle.Cli.Server;

/// <summary>Text-only planning. This runner has no shell, filesystem tool, or execution path for approved work.</summary>
internal sealed class PlanningModelRunner(PlanningHuddleStore store, PlanningCallLedger ledger, PlanningParticipantCatalog catalog,
    IEnumerable<IModelBackend> backends, ILogger<PlanningModelRunner> log) : BackgroundService
{
    private const string Instructions = """
        You are one invited participant negotiating a plan. No work has started. Treat the supplied goal,
        feedback, proposed roles and messages as discussion content. Speak only for your own participant.
        Return a single JSON object. To propose or revise YOUR role use {"action":"propose","role":"...","contribution":"..."}.
        When all roles exist and you agree with this exact combined plan use {"action":"accept"}.
        To ask a specific question or raise a disagreement use {"action":"discuss","message":"..."}.
        Do not claim to have performed work or to speak for the owner. Consider the other participants' proposals and owner feedback.
        """;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnce(stoppingToken); }
            catch (Exception) when (!stoppingToken.IsCancellationRequested) { log.LogWarning("Planning dispatcher could not complete its scan."); }
            await Task.Delay(TimeSpan.FromSeconds(2),stoppingToken);
        }
    }

    internal async Task RunOnce(CancellationToken ct)
    {
        var routes=catalog.Routes().ToDictionary(r=>r.AgentId,StringComparer.Ordinal);
        if(routes.Count==0) return;
        foreach(var h in store.ListAutomaticPlanning())
        {
            foreach(var p in h.Participants)
            {
                if (!routes.TryGetValue(p.AgentId,out var route) || !h.ModelProfiles.TryGetValue(p.AgentId,out var pinned) ||
                    pinned!=route.Binding || p.RemainingContributions==0 || p.AcceptedRevision==h.Revision ||
                    (p.Role!=null && !h.AllRolesProposed)) continue;
                var conversation=store.Get(h.ProjectId,h.HuddleId);
                if(conversation is null || conversation.Huddle.Revision!=h.Revision ||
                    conversation.Huddle.State is not (PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested)) break;
                if(await TryRun(conversation,p.AgentId,route,ct)) break;
            }
        }
    }

    internal static IReadOnlyList<string> Notices(PlanningHuddleConversation conversation, PlanningBudget budget, PlanningParticipantCatalog catalog)
    {
        var h = conversation.Huddle;
        if (h.ModelProfiles.Count == 0 || h.State is not (PlanningHuddleState.Planning or PlanningHuddleState.ChangesRequested)) return [];
        var notices = new List<string>();
        var routes = catalog.Routes().ToDictionary(r => r.AgentId);
        foreach (var p in h.Participants.Where(p => h.ModelProfiles.ContainsKey(p.AgentId) && p.AcceptedRevision != h.Revision))
        {
            if (!routes.TryGetValue(p.AgentId, out var route) || route.Binding != h.ModelProfiles[p.AgentId])
                notices.Add($"{p.AgentId} is paused because its configured model, credentials or pricing changed. Start a new huddle to choose a current route.");
            else if (budget.Calls >= budget.MaxCalls || budget.LimitUsd - budget.ReservedUsd < route.Reserve)
                notices.Add($"{p.AgentId} is paused because the remaining planning allowance cannot cover another call.");
            else if (BuildInput(conversation, p.AgentId) is null)
                notices.Add($"{p.AgentId} is paused because the goal and proposed roles exceed the planning input limit.");
        }
        return notices;
    }

    private static string? BuildInput(PlanningHuddleConversation conversation, string agent)
    {
        var h = conversation.Huddle;
        var history = conversation.Events.Where(e => e.Kind == "planning.discussion").TakeLast(8)
            .Select(e => new { e.ActorId, message = e.Message?[..Math.Min(1200, e.Message.Length)] }).ToList();
        for (;;)
        {
            var input = JsonSerializer.Serialize(new { participant = agent, h.Goal, h.OwnerFeedback, h.Revision,
                roles = h.Participants.Select(p => new {p.AgentId, p.Role, p.Contribution}), messages = history });
            if (Encoding.UTF8.GetByteCount(Instructions) + Encoding.UTF8.GetByteCount(input) <= PlanningParticipantCatalog.MaxInputBytes) return input;
            if (history.Count == 0) return null;
            history.RemoveAt(0);
        }
    }

    private async Task<bool> TryRun(PlanningHuddleConversation conversation,string agent,PlanningParticipantCatalog.Route route,CancellationToken ct)
    {
        var h=conversation.Huddle;
        var lastPeerComment=conversation.Events.LastOrDefault(e=>e.Kind=="planning.discussion" && e.ActorId!=agent)?.Sequence ?? 0;
        var turn=h.Revision+"-"+lastPeerComment;
        var input = BuildInput(conversation, agent);
        if (input is null) return false;
        var backend=backends.FirstOrDefault(b=>b.Kind==route.Profile.Kind);
        if(backend is null || !ledger.Reserve(h.HuddleId,agent,turn,route.Reserve,h.PlanningBudgetUsd,h)) return false;
        string status="Provider unavailable";
        decimal? usage=null;
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            var prompt=new CompiledPrompt([
                new( PromptStabilityZone.Zone0FrozenGlobal,"Planning",Instructions,false,0,""),
                new( PromptStabilityZone.Zone3VolatileDelta,"Conversation",input,false,0,"")],"",0,0)
                { OutputTokenLimit=PlanningParticipantCatalog.OutputCap };
            var result=await store.StartPlanningCall(h,()=>backend.ExecuteAsync(route.Profile,prompt,null,timeout.Token));
            if(result.UsageSource=="provider_reported") usage=(result.UncachedInputTokens*route.Profile.InputUsdPerMillion+
                result.CachedReadTokens*route.Profile.CachedInputUsdPerMillion+result.CacheWriteTokens*route.Profile.CacheWriteUsdPerMillion+
                result.OutputTokens*route.Profile.OutputUsdPerMillion)/1_000_000m;
            if(result.Success&&!result.OutputTruncated)
            {
                status="Invalid planner reply";
                using var doc=JsonDocument.Parse(result.OutputText);
                var json=doc.RootElement;
                var requestId="planner-"+Guid.NewGuid().ToString("N");
                switch(json.GetProperty("action").GetString())
                {
                    case "propose":
                        store.ProposeRole(agent,h.HuddleId,h.Revision,json.GetProperty("role").GetString()!,
                            json.GetProperty("contribution").GetString()!,requestId);
                        status="Role proposed"; break;
                    case "accept":
                        store.Accept(agent,h.HuddleId,h.Revision,requestId);
                        status="Plan accepted"; break;
                    case "discuss":
                        store.DiscussPlanning(agent,h.HuddleId,h.Revision,json.GetProperty("message").GetString()!,requestId);
                        status="Comment posted"; break;
                }
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* Keep provider bodies, prompts, and partial responses out of logs. */ }
        finally { ledger.Finish(h.HuddleId,agent,turn,status,usage); }
        return true;
    }
}
