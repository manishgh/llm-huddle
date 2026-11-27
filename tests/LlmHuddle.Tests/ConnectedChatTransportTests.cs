using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Infrastructure.Execution;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LlmHuddle.Tests;

public sealed class ConnectedChatTransportTests
{
    [Fact]
    public async Task TwoNativeContextsShareOnlyTheirApprovedAssignment()
    {
        var root = Directory.CreateTempSubdirectory("connected-chat-http-");
        try { await Exercise(root.FullName); }
        finally
        {
            using var pool = new SqliteConnection(new SqliteConnectionStringBuilder {
                DataSource=Path.Combine(root.FullName,".llm-huddle","collaboration.db"), Mode=SqliteOpenMode.ReadWriteCreate,
                Pooling=true, DefaultTimeout=5 }.ToString());
            SqliteConnection.ClearPool(pool);
            root.Delete(true);
        }
    }

    private static async Task Exercise(string root)
    {
        var config = await WorkspaceConfigLoader.LoadOrDefaultAsync(root);
        const string ownerKey = "disposable-test-human-credential";
        await using var app = RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse("memory://"+Guid.NewGuid().ToString("N")),
            config, "http://127.0.0.1:0", securityOptions:new("bus-test-key",ownerKey));
        await app.StartAsync();
        var origin = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        var node = new Uri(origin,"/mcp");
        var collaboration = app.Services.GetRequiredService<ICollaborationService>();
        var project = await collaboration.CreateProjectAsync(new("Transport test",CollaborationProjectKind.Research,"Compare findings",Environment.UserName,"project1","codex"));
        using var client = new HttpClient { BaseAddress=origin };
        using var owner = new HttpClient { BaseAddress=origin };
        owner.DefaultRequestHeaders.Authorization = new("Bearer",ownerKey);
        var codex = CollaborationActor.IssueAgentToken("codex",ownerKey);
        var carbon = CollaborationActor.IssueAgentToken("carbon",ownerKey);
        var bridgeKey = RandomNumberGenerator.GetBytes(32);
        ChatEndpointAdapter Bridge(string token) => new(node,token,"trusted/session",null,false,()=>bridgeKey);
        Task<McpClient> Open(string token) => McpClient.CreateAsync(new HttpClientTransport(new() {
            Endpoint=node,AdditionalHeaders=new Dictionary<string,string>{{"Authorization","Bearer "+token}} }));
        await using var first = await Open(codex);
        await using var second = await Open(carbon);
        var alpha = Bridge(codex);
        var beta = Bridge(carbon);
        var projectPath = $"/api/operator/projects/{project.ProjectId}/chat-connections";

        Task<CallToolResult> Call(ChatEndpointAdapter bridge,McpClient mcp,string nativeId,string tool,object args)
        {
            var request = new CallToolRequestParams { Name=tool,Meta=new JsonObject { ["trusted/session"]=nativeId },
                Arguments=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(JsonSerializer.Serialize(args)) };
            return bridge.CallAsync(request,client,(p,ct)=>mcp.CallToolAsync(p,ct).AsTask(),default);
        }
        string Body(CallToolResult result) => Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        async Task<string> Enroll(ChatEndpointAdapter bridge,McpClient mcp,string nativeId)
        {
            var result=await Call(bridge,mcp,nativeId,"huddle_chat_register",new {host="Test host",title="Identical title",projectHint="demo"});
            Assert.False(result.IsError ?? false, Body(result));
            var data=JsonNode.Parse(Body(result))!.AsObject();
            Assert.Single(data);
            return data["chatId"]!.GetValue<string>();
        }
        var left=await Enroll(alpha,first,"one");
        var right=await Enroll(beta,second,"two");
        var other=await Enroll(alpha,first,"three");
        Assert.NotEqual(left,other);
        Assert.Equal(left,await Enroll(Bridge(codex),first,"one"));
        Assert.Equal(HttpStatusCode.Unauthorized,(await client.GetAsync(projectPath)).StatusCode);
        var approval=await owner.PostAsJsonAsync(projectPath,new {leftChatId=left,rightChatId=right,leftRole="Author",rightRole="Researcher",assignment="Compare two proposals"});
        approval.EnsureSuccessStatusCode();
        var id=(await approval.Content.ReadFromJsonAsync<JsonObject>())!["connectionId"]!.GetValue<string>();
        var send=await Call(alpha,first,"one","huddle_chat_send",new {connectionId=id,message="What did you find?"});
        Assert.False(send.IsError??false, Body(send));
        var reply=await Call(beta,second,"two","huddle_chat_send",new {connectionId=id,message="Comparison complete."});
        Assert.False(reply.IsError??false, Body(reply));
        Assert.Contains("Comparison complete.",Body(await Call(alpha,first,"one","huddle_chat_read",new {connectionId=id})));
        Assert.True((await Call(alpha,first,"three","huddle_chat_send",new {connectionId=id,message="Wrong chat"})).IsError);
        Assert.True((await Call(alpha,first,"three","huddle_chat_read",new {connectionId=id})).IsError);
        var sharedOnly=await first.CallToolAsync("huddle_chat_read",new Dictionary<string,object?>{{"connectionId",id}});
        Assert.True(sharedOnly.IsError);
        (await owner.PostAsJsonAsync(projectPath+"/"+id+"/revoke",new {})).EnsureSuccessStatusCode();
        Assert.True((await Call(beta,second,"two","huddle_chat_read",new {connectionId=id})).IsError);
        Assert.True((await Call(alpha,first,"one","huddle_chat_send",new {connectionId=id,message="Revoked"})).IsError);
        var history=await owner.GetFromJsonAsync<JsonObject>(projectPath+"/"+id+"/messages");
        Assert.Equal(2,history!["items"]!.AsArray().Count);
        await Assert.ThrowsAsync<McpException>(()=>Call(alpha,first,"","huddle_chat_register",new {host="Test",title="Missing context"}));
    }
}
