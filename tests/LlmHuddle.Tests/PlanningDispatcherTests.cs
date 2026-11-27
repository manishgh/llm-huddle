using System.Net;
using System.Text;
using System.Text.Json;
using LlmHuddle.Cli.McpTools;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Infrastructure.Connectors;
using LlmHuddle.Infrastructure.ManagedSessions;
using LlmHuddle.Infrastructure.Persistence;
using Microsoft.Extensions.Logging.Abstractions;

namespace LlmHuddle.Tests;

public sealed class PlanningDispatcherTests
{
    [Fact]
    public async Task ThreeApiFormatsNegotiateWithSharedContextAndRequireOwnerApproval()
    {
        var temp=Directory.CreateTempSubdirectory("planning-dispatch-");
        var envName="HUDDLE_TEST_KEY_"+Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(envName,"fixture-only");
        try
        {
            var db=Path.Combine(temp.FullName,"planning.db");
            var store=new PlanningHuddleStore(db);
            var ledger=new PlanningCallLedger(db);
            var config=new RelayWorkspaceConfig { Profiles=new(),PlanningApiProfiles=new() };
            foreach(var (id,kind) in new[] {("api-g","gemini"),("api-o","openai-compatible"),("api-a","anthropic")})
            {
                config.Profiles[id]=new() { ProfileId=id,Kind=kind,ModelId="mock-model",Billing=BillingMode.MeteredApi,
                    ApiKeyEnvVar=envName,EndpointUrl="http://fixture.invalid/"+kind,InputUsdPerMillion=2,OutputUsdPerMillion=8 };
                config.PlanningApiProfiles.Add(id,id);
            }
            var (bus,notifier)=RelayBusFactory.Create(BusConnectionOptions.Parse("memory://"+Guid.NewGuid().ToString("N")));
            await using var owned=bus; await using var signals=notifier;
            await using var sessions=new PtyManagedSessionManager(temp.FullName,Environment.UserName,[]);
            var catalog=new PlanningParticipantCatalog(config,bus,sessions,new PlanningListenerPresence());
            using var provider=new FixtureProvider();
            using var http=new HttpClient(provider);
            IModelBackend[] adapters=[new GeminiApiBackend(http),new OpenAiCompatibleBackend(http),new AnthropicApiBackend(http)];
            using var runner=new PlanningModelRunner(store,ledger,catalog,adapters,NullLogger<PlanningModelRunner>.Instance);
            var routes=catalog.Routes().ToDictionary(r=>r.AgentId,r=>r.Binding);
            var h=store.Create("project","Compare onboarding options.",routes.Keys.ToArray(),"start",5,routes);
            for(var i=0;i<8;i++)await runner.RunOnce(default);
            var result=store.Get("project",h.HuddleId)!;
            Assert.True(result.Huddle.AllAccepted);
            Assert.False(result.Huddle.WorkAuthorized);
            Assert.Equal(5,provider.Calls);
            Assert.True(provider.SawPeerRole);
            var budget=ledger.Read(h.HuddleId,5);
            Assert.Equal(5,budget.Calls); Assert.InRange(budget.ReservedUsd,0.000001m,5m);
            Assert.All(budget.Attempts,a=>Assert.Contains(a.Status,new[]{"Role proposed","Plan accepted"}));
            store.Approve("project",h.HuddleId,result.Huddle.Revision,"approve");
            await runner.RunOnce(default);
            Assert.Equal(5,provider.Calls);
        }
        finally { Environment.SetEnvironmentVariable(envName,null); temp.Delete(true); }
    }

    [Fact]
    public void ReservationsSurviveRestartAndNeverExceedTheLimit()
    {
        var tmp=Directory.CreateTempSubdirectory("plan-budget-");
        try
        {
            var db=Path.Combine(tmp.FullName,"ledger.db");
            var a=new PlanningCallLedger(db);var b=new PlanningCallLedger(db);
            var won=Enumerable.Range(0,20).AsParallel().Count(i=>(i%2==0?a:b).Reserve("h","api-a",i.ToString(),0.1m,0.25m));
            Assert.Equal(2,won);
            Assert.Equal(.2m,new PlanningCallLedger(db).Read("h",.25m).ReservedUsd);
            Assert.True(a.Reserve("other","api-a","r",.1m,1));
            Assert.False(b.Reserve("other","api-a","r",.1m,1));
        }
        finally { tmp.Delete(true); }
    }

    [Fact]
    public void StoppedOrRevisedPlanCannotReserveAnApiCall()
    {
        var temp = Directory.CreateTempSubdirectory("plan-fence-");
        try
        {
            var db = Path.Combine(temp.FullName, "planning.db");
            var store = new PlanningHuddleStore(db);
            var ledger = new PlanningCallLedger(db);
            var plan = store.Create("project", "Review UX", ["codex","api-a"], "start", 1,
                new Dictionary<string,string> { ["api-a"] = "model@binding" });
            var edited = store.ProposeRole("codex", plan.HuddleId, plan.Revision, "Designer", "Explore onboarding", "role");
            Assert.False(ledger.Reserve(plan.HuddleId, "api-a", "1", .01m, 1, plan));
            store.Stop("project", plan.HuddleId, edited.Revision, "stop", "Finished");
            Assert.False(ledger.Reserve(plan.HuddleId, "api-a", "2", .01m, 1, edited));
            Assert.Equal(0, ledger.Read(plan.HuddleId, 1).Calls);
        }
        finally { temp.Delete(true); }
    }

    private sealed class FixtureProvider : HttpMessageHandler
    {
        internal int Calls;
        internal bool SawPeerRole;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            using var body=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
            var payload=body.RootElement;
            Assert.False(payload.TryGetProperty("tools",out _));
            var path=req.RequestUri!.AbsolutePath;
            string prompt;
            if(path.StartsWith("/gemini"))
            {
                Assert.Equal(512,payload.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
                prompt=payload.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString()!;
            }
            else if(path=="/anthropic")
            {
                Assert.Equal(512,payload.GetProperty("max_tokens").GetInt32());
                prompt=payload.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("text").GetString()!;
            }
            else
            {
                var cap=payload.TryGetProperty("max_completion_tokens",out var limit)?limit:payload.GetProperty("max_tokens");
                Assert.Equal(512,cap.GetInt32());
                prompt=payload.GetProperty("messages")[1].GetProperty("content").GetString()!;
            }
            using var context=JsonDocument.Parse(prompt);
            var roles=context.RootElement.GetProperty("roles").EnumerateArray().ToArray();
            SawPeerRole|=roles.Any(r=>r.GetProperty("Role").ValueKind==JsonValueKind.String);
            var answer=roles.All(r=>r.GetProperty("Role").ValueKind==JsonValueKind.String)?"{\"action\":\"accept\"}":
                JsonSerializer.Serialize(new {action="propose",role=context.RootElement.GetProperty("participant").GetString()+" analyst",contribution="Compare the proposed approaches."});
            Calls++;
            object response=path.StartsWith("/gemini")?new {candidates=new[]{new {content=new {parts=new[]{new {text=answer}}}}}}:
                path=="/anthropic"?new {content=new[]{new {type="text",text=answer}}}:new {choices=new[]{new {message=new {content=answer}}}};
            return new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(response),Encoding.UTF8,"application/json")};
        }
    }
}
