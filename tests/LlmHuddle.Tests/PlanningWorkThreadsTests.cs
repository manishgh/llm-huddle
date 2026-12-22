using LlmHuddle.Cli.Server;
using LlmHuddle.Infrastructure.Collaboration;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LlmHuddle.Tests;

public sealed class PlanningWorkThreadsTests
{
    private static string Id() => Guid.NewGuid().ToString("N");

    [Fact]
    public async Task OwnerEndpointRequiresOwnerAndProjectScopeAndAddsDetailSummary()
    {
        var root=Directory.CreateTempSubdirectory("work-http-").FullName;
        await using var app=HuddleServer.BuildWebApplication(new WorkspaceConfig {ResolvedWorkspaceRoot=root,Profiles=[]},"http://127.0.0.1:0",securityOptions: new("owner-test"));
        try
        {
            await app.StartAsync();
            using var client=new HttpClient {BaseAddress=new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())};
            var projects=app.Services.GetRequiredService<ICollaborationService>();
            var project=await projects.CreateProjectAsync(new("Project",CollaborationProjectKind.Research,"Description",Environment.UserName,Id(),"test"));
            var foreign=await projects.CreateProjectAsync(new("Other",CollaborationProjectKind.Research,"Description","another-owner",Id(),"test"));
            var store=app.Services.GetRequiredService<PlanningHuddleStore>();
            var plan=store.Create(project.ProjectId,"Goal",["a","b"],Id());
            foreach(var agent in new[]{"a","b"}) plan=store.ProposeRole(agent,plan.HuddleId,plan.Revision,agent,"Contribution",Id());
            foreach(var agent in new[]{"a","b"}) plan=store.Accept(agent,plan.HuddleId,plan.Revision,Id());
            var receipt=store.ClaimWake("a",plan.HuddleId,plan.Revision,Id(),"antigravity");
            store.CompleteWake("a",plan.HuddleId,plan.Revision,receipt.Receipt.RequestId,"antigravity",receipt.Lease,"accepted");
            plan=store.Approve(project.ProjectId,plan.HuddleId,plan.Revision,Id());
            var route=$"/api/operator/projects/{project.ProjectId}/huddles/{plan.HuddleId}";
            Assert.Equal(HttpStatusCode.Unauthorized,(await client.GetAsync(route+"/work/"+plan.Revision)).StatusCode);
            client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer","bus-test");
            Assert.Equal(HttpStatusCode.Unauthorized,(await client.GetAsync(route+"/work/"+plan.Revision)).StatusCode);
            client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer","owner-test");
            using var thread=JsonDocument.Parse(await client.GetStringAsync(route+"/work/"+plan.Revision));
            Assert.Equal(plan.Revision,thread.RootElement.GetProperty("revision").GetInt32());
            using var detail=JsonDocument.Parse(await client.GetStringAsync(route));
            Assert.Single(detail.RootElement.GetProperty("workThreads").EnumerateArray());
            var routeState=detail.RootElement.GetProperty("planningRoutes").EnumerateArray().Single(r=>r.GetProperty("agentId").GetString()=="a");
            Assert.False(routeState.GetProperty("ready").GetBoolean());
            Assert.Equal("accepted",routeState.GetProperty("lastDelivery").GetProperty("status").GetString());
            Assert.False(detail.RootElement.GetProperty("planningDeliveries")[0].TryGetProperty("lease",out _));
            Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync(route+"/work/1")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync($"/api/operator/projects/{foreign.ProjectId}/huddles/{plan.HuddleId}/work/{plan.Revision}")).StatusCode);
            var foreignPlan=store.Create(foreign.ProjectId,"PRIVATE_FOREIGN_PLAN",["a","b"],Id());
            foreach(var agent in new[]{"a","b"})foreignPlan=store.ProposeRole(agent,foreignPlan.HuddleId,foreignPlan.Revision,agent,"Private contribution",Id());
            foreach(var agent in new[]{"a","b"})foreignPlan=store.Accept(agent,foreignPlan.HuddleId,foreignPlan.Revision,Id());
            foreignPlan=store.Approve(foreign.ProjectId,foreignPlan.HuddleId,foreignPlan.Revision,Id());
            store.RecordNativeReply(foreign.ProjectId,foreignPlan.HuddleId,"a",foreignPlan.Revision,"codex","PRIVATE_NATIVE_ID","PRIVATE_NATIVE_REPLY",false,Id());
            using var forbiddenDetail=await client.GetAsync($"/api/operator/projects/{foreign.ProjectId}/huddles/{foreignPlan.HuddleId}");
            Assert.Equal(HttpStatusCode.Forbidden,forbiddenDetail.StatusCode);
            Assert.DoesNotContain("PRIVATE_",await forbiddenDetail.Content.ReadAsStringAsync());
            Assert.Contains(store.Read("a",foreignPlan.HuddleId).Events,e=>e.Kind=="work.native_reply");
            Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync($"/api/operator/projects/{project.ProjectId}/huddles/missing/work/{plan.Revision}")).StatusCode);
        }
        finally
        {
            await app.StopAsync(); // Dispose alone does not wait for the background runners, which can still have a database open.
            await app.DisposeAsync();
            using var pool=new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder {
                DataSource=Path.Combine(root,".llm-huddle","collaboration.db"),Mode=Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,Pooling=true,DefaultTimeout=5}.ToString());
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(pool);
            Directory.Delete(root,true);
        }
    }

    [Fact]
    public void ExistingApprovalRecoversExactTermsAndProgressAcrossRevisionsStopAndRestart()
    {
        var root=Directory.CreateTempSubdirectory("work-thread-").FullName;
        try
        {
            var path=Path.Combine(root,"planning.db");
            var store=new PlanningHuddleStore(path);
            var plan=store.Create("project","Original goal",["alpha","beta"],Id());
            foreach(var agent in new[]{"alpha","beta"})
                plan=store.ProposeRole(agent,plan.HuddleId,plan.Revision,agent+" role","Original contribution",Id());
            foreach(var agent in new[]{"alpha","beta"}) plan=store.Accept(agent,plan.HuddleId,plan.Revision,Id());
            var revision=plan.Revision; var approvalId=Id();
            plan=store.Approve("project",plan.HuddleId,revision,approvalId);
            var progressId=Id();
            store.Discuss("alpha",plan.HuddleId,"Actual progress",progressId);
            store.Discuss("alpha",plan.HuddleId,"Actual progress",progressId);
            store.Approve("project",plan.HuddleId,revision,approvalId);
            var first=PlanningWorkThreads.Read(store.Get("project",plan.HuddleId)!,revision)!;
            Assert.True(first.WorkAuthorized); Assert.Equal("active",first.Status);
            Assert.Equal(2,first.Events.Count); Assert.Single(first.Events,e=>e.Kind=="work.progress");
            Assert.Null(PlanningWorkThreads.Read(store.Get("project",plan.HuddleId)!,1));
            Assert.Null(store.Get("wrong-project",plan.HuddleId));

            plan=store.RequestChanges("project",plan.HuddleId,revision,"Revise assignment",Id());
            plan=store.UpdateGoal("project",plan.HuddleId,plan.Revision,"New goal",Id());
            plan=store.ProposeRole("alpha",plan.HuddleId,plan.Revision,"Changed role","Changed contribution",Id());
            foreach(var agent in new[]{"alpha","beta"}) plan=store.Accept(agent,plan.HuddleId,plan.Revision,Id());
            plan=store.Approve("project",plan.HuddleId,plan.Revision,Id());
            store.Discuss("beta",plan.HuddleId,"New revision progress",Id());
            var reopened=new PlanningHuddleStore(path).Get("project",plan.HuddleId)!;
            var historical=PlanningWorkThreads.Read(reopened,revision)!;
            Assert.Equal(first.ThreadId,historical.ThreadId); Assert.Equal("Original goal",historical.Goal);
            Assert.Equal("alpha role",historical.Participants.Single(p=>p.AgentId=="alpha").Role);
            Assert.Equal(first.Events,historical.Events); Assert.False(historical.WorkAuthorized);
            Assert.Equal("superseded",historical.Status);
            var summaries=PlanningWorkThreads.List(reopened);
            Assert.Equal(2,summaries.Count);
            Assert.Equal("Original goal",summaries.Single(s=>s.Revision==revision).Goal);
            Assert.Equal("New goal",summaries.Single(s=>s.Revision==plan.Revision).Goal);
            var latest=PlanningWorkThreads.Read(reopened,plan.Revision)!;
            Assert.Equal("New goal",latest.Goal); Assert.Equal("Changed role",latest.Participants[0].Role);
            Assert.Single(latest.Events,e=>e.Kind=="work.progress");
            store.Stop("project",plan.HuddleId,plan.Revision,Id());
            var stopped=PlanningWorkThreads.Read(store.Get("project",plan.HuddleId)!,revision)!;
            Assert.Equal("stopped",stopped.Status); Assert.Equal(first.Events,stopped.Events);
            Assert.All(PlanningWorkThreads.List(store.Get("project",plan.HuddleId)!),s=>Assert.False(s.Active));
        }
        finally { Directory.Delete(root,true); }
    }
}
