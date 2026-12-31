using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LlmHuddle.Tests;

public sealed class PlanningOwnerHttpTests
{
    [Fact]
    public async Task OwnerStartsFromEmptyWorkspaceAndApprovesAgreementAcrossTwoMcpClients()
    {
        var root = Directory.CreateTempSubdirectory("huddle-owner-");
        WebApplication? app = null;
        try
        {
            var config = await WorkspaceConfigLoader.LoadOrDefaultAsync(root.FullName);
            config.PlanningApiProfiles.Clear();
            const string ownerKey = "disposable-owner-test-key";
            app = HuddleServer.BuildWebApplication(config, "http://127.0.0.1:0", securityOptions: new(ownerKey));
            await app.StartAsync();
            var origin = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            using var owner = new HttpClient { BaseAddress = origin };
            Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync("/api/operator/workspace-project", new {})).StatusCode);
            owner.AsOwner();

            async Task<JsonObject> Post(string url, object body)
            {
                using var response = await owner.PostAsJsonAsync(url, body);
                response.EnsureSuccessStatusCode();
                return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
            }

            var project = await Post("/api/operator/workspace-project", new {});
            Assert.Equal(project["projectId"]!.ToString(), (await Post("/api/operator/workspace-project", new {}))["projectId"]!.ToString());
            var path = "/api/operator/projects/" + project["projectId"] + "/huddles";
            var start = new { goal = "Agree how to test first-run onboarding", agentIds = new[] { "codex", "gemini" }, requestId = "create-huddle" };
            var plan = await Post(path, start);
            var id = plan["huddleId"]!.ToString();
            Assert.Equal(id, (await Post(path, start))["huddleId"]!.ToString());
            var detail = path + "/" + id;
            var presence = app.Services.GetRequiredService<LlmHuddle.Cli.McpTools.PlanningListenerPresence>();
            Task<McpClient> Open(string agent) => McpClient.CreateAsync(new HttpClientTransport(new() {
                Endpoint = new Uri(origin, "/mcp"), AdditionalHeaders = new Dictionary<string, string> {
                    ["X-Huddle-Agent"] = agent } }));
            await using var codex = await Open("codex");
            await using var gemini = await Open("gemini");
            using (presence.Listen("codex"))
            using (presence.Listen("outsider"))
            {
                var legacy = await owner.GetFromJsonAsync<JsonObject>(detail);
                Assert.Empty(legacy!["listeningAgentIds"]!.AsArray());
            }
            var initial=await codex.CallToolAsync("huddle_plan_wait",new Dictionary<string,object?> { ["projectId"]=project["projectId"]!.ToString(),["huddleId"]=id,["timeoutSeconds"]=0 });
            var cursor=JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(initial.Content)).Text)!["nextCursor"]!.ToString();
            var waiting=codex.CallToolAsync("huddle_plan_wait",new Dictionary<string,object?> { ["projectId"]=project["projectId"]!.ToString(),["huddleId"]=id,["afterCursor"]=cursor,["timeoutSeconds"]=2 });
            var deadline=DateTime.UtcNow.AddSeconds(3);
            while(!presence.IsListening("codex",project["projectId"]!.ToString(),id)&&DateTime.UtcNow<deadline)await Task.Delay(10);
            Assert.True(presence.IsListening("codex",project["projectId"]!.ToString(),id));
            {
                var active = await owner.GetFromJsonAsync<JsonObject>(detail);
                Assert.Equal("codex", Assert.Single(active!["listeningAgentIds"]!.AsArray())!.GetValue<string>());
            }
            await waiting;
            var idle = await owner.GetFromJsonAsync<JsonObject>(detail);
            Assert.Empty(idle!["listeningAgentIds"]!.AsArray());
            int revision = plan["revision"]!.GetValue<int>();
            Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(detail + "/decision", new {
                decision = "Approve", expectedRevision = revision, requestId = "too-early" })).StatusCode);

            async Task Role(McpClient actor, string role)
            {
                var result = await actor.CallToolAsync("huddle_plan_role", new Dictionary<string, object?> {
                    ["huddleId"] = id, ["role"] = role, ["contribution"] = "Design " + role + " checks",
                    ["expectedRevision"] = revision, ["requestId"] = "role-" + role });
                Assert.False(result.IsError ?? false);
                var updated = await owner.GetFromJsonAsync<JsonObject>(detail);
                revision = updated!["huddle"]!["revision"]!.GetValue<int>();
            }
            await Role(codex, "setup");
            await Role(gemini, "usability");
            var accept = await codex.CallToolAsync("huddle_plan_accept", new Dictionary<string, object?> {
                ["huddleId"] = id, ["expectedRevision"] = revision, ["requestId"] = "agree" });
            Assert.False(accept.IsError ?? false);
            var approved = await Post(detail + "/decision", new { decision = "Approve", expectedRevision = revision, requestId = "approve" });
            Assert.True(approved["workAuthorized"]!.GetValue<bool>());
            var latePlanningReply = await codex.CallToolAsync("huddle_plan_discuss", new Dictionary<string, object?> {
                ["huddleId"] = id, ["expectedRevision"] = revision, ["message"] = "An outdated planning suggestion",
                ["requestId"] = "late-planning-reply" });
            Assert.True(latePlanningReply.IsError);
            var history = (await owner.GetFromJsonAsync<JsonObject>(detail))!;
            Assert.Equal(0, history["budget"]!["calls"]!.GetValue<int>());
            Assert.Empty(history["budget"]!["notices"]!.AsArray());
            Assert.Contains("usability", history["events"]!.ToJsonString());
        }
        finally
        {
            // Wait for the planning workers to release their SQLite files before deleting the workspace.
            if (app is not null)
            {
                try { await app.StopAsync(); }
                finally { await app.DisposeAsync(); }
            }
            using var pool = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root.FullName,
                ".llm-huddle", "collaboration.db"), Mode = SqliteOpenMode.ReadWriteCreate, Pooling = true, DefaultTimeout = 5 }.ToString());
            SqliteConnection.ClearPool(pool);
            root.Delete(true);
        }
    }
}
