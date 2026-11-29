using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using LlmHuddle.Cli.McpTools;
using LlmHuddle.Cli.Security;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Core.Interfaces;
using LlmHuddle.Core.Protocol;
using LlmHuddle.Core.Services;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Client;

namespace LlmHuddle.Tests;

public sealed class StandaloneChatRetirementTests
{
    private static string Id()=>Guid.NewGuid().ToString("N");
    [Fact]
    public async Task PublicMcpRestAndStdioRejectChatAndKeepStructuredBusAndHistoricRecords()
    {
        var root=Directory.CreateTempSubdirectory("no-dm-").FullName;
        await using var app=RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse("memory://no-dm-"+Id()),new RelayWorkspaceConfig{ResolvedWorkspaceRoot=root,Profiles=[]},"http://127.0.0.1:0",securityOptions:new("bus","owner"));
        try
        {
            await app.StartAsync();var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var store=app.Services.GetRequiredService<IRelayStore>();using var http=new HttpClient{BaseAddress=new Uri(address)};http.DefaultRequestHeaders.Authorization=new("Bearer","bus");
            var chat=new RelayMessage(Id(),0,"thread",null,null,"author",ModelFamily.CodexGpt,"reviewer",MessageIntent.Chat,DebateMove.None,"Standalone","Retired direct message",[],DateTimeOffset.UtcNow);
            Assert.Equal(HttpStatusCode.Gone,(await http.PostAsJsonAsync("/api/v1/messages",chat)).StatusCode);
            var omitted=JsonSerializer.SerializeToNode(chat,new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();omitted.Remove("intent");
            Assert.Equal(HttpStatusCode.Gone,(await http.PostAsJsonAsync("/api/v1/messages",omitted)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,(await http.PostAsJsonAsync("/api/v1/messages",chat with {Intent=(MessageIntent)999})).StatusCode);
            var tools=new RelayMcpTools(app.Services.GetRequiredService<RelayCoordinatorService>());
            await Assert.ThrowsAsync<McpException>(()=>tools.SendMessageAsync("thread","author","reviewer","Removed"));
            await Assert.ThrowsAsync<McpException>(()=>tools.SendMessageAsync("thread","author","reviewer","Removed",intent:"Chat"));
            await Assert.ThrowsAsync<McpException>(()=>tools.SendMessageAsync("thread","author","reviewer","Invalid",intent:"not-an-intent"));
            Assert.Equal(0,await store.GetLatestSequenceAsync());
            await using var mcp=await McpClient.CreateAsync(new HttpClientTransport(new(){Endpoint=new Uri(address+"/mcp"),
                AdditionalHeaders=new Dictionary<string,string>{{"Authorization","Bearer "+CollaborationActor.IssueAgentToken("author","owner")}}}));
            async Task Rejected(Dictionary<string,object?> args)
            {try{Assert.True((await mcp.CallToolAsync("huddle_send",args)).IsError);}catch(McpException){}}
            var arguments=new Dictionary<string,object?>{{"threadId","thread"},{"senderId","author"},{"recipient","reviewer"},{"body","Removed"}};
            await Rejected(arguments);arguments["intent"]="Chat";await Rejected(arguments);
            arguments["intent"]="DebateTurn";await Rejected(arguments);
            Assert.Equal(0,await store.GetLatestSequenceAsync());
            arguments["debateMove"]="Propose";var structured=await mcp.CallToolAsync("huddle_send",arguments);Assert.False(structured.IsError??false);
            Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync("/api/v1/messages",chat with {MessageId=Id(),Intent=MessageIntent.SwarmTask})).StatusCode);
            var legacy=await store.AppendMessageAsync(chat with {MessageId=Id(),Body="Preserved historic chat"});
            Assert.Contains(await store.QueryMessagesAsync(),m=>m.MessageId==legacy.MessageId&&m.Intent==MessageIntent.Chat);
            Assert.Equal(HttpStatusCode.OK,(await http.GetAsync("/api/v1/messages?threadId=thread")).StatusCode);
            Assert.Equal(3,(await store.QueryMessagesAsync()).Count);
        }
        finally
        {
            await app.DisposeAsync();using var pool=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(root,".llm-huddle","collaboration.db"),Mode=SqliteOpenMode.ReadWriteCreate,Pooling=true,DefaultTimeout=5}.ToString());SqliteConnection.ClearPool(pool);Directory.Delete(root,true);
        }
    }
}
