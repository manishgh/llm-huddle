using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Core.Configuration;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace LlmHuddle.Tests;

public sealed class ProjectWorkingFolderTests:IDisposable
{
    private readonly string _root=Path.Combine(Path.GetTempPath(),"huddle-working-folder-"+Guid.NewGuid().ToString("N"));
    private static string Key()=>Guid.NewGuid().ToString("N");
    [Fact]
    public async Task OwnerMetadataNormalizesPersistsAndClearsWithoutExposingOrGrantingWork()
    {
        var workspace=Path.Combine(_root,"node");var chosen=Path.Combine(_root,"Chosen project with spaces");Directory.CreateDirectory(workspace);Directory.CreateDirectory(chosen);
        var password=new LocalDashboardPassword(workspace,credentialDirectory:Path.Combine(_root,"credentials"));password.SetPassword("fixture only password 96834");
        string projectId;
        await using(var app=RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse("memory://working-folder-"+Key()),new RelayWorkspaceConfig{ResolvedWorkspaceRoot=workspace},"http://127.0.0.1:0",securityOptions:new("fixture-agent","fixture-node-signing"){DashboardPassword=password}))
        {
            await app.StartAsync();
            try
            {
                var projects=app.Services.GetRequiredService<ICollaborationService>();
                var own=await projects.CreateProjectAsync(new("Owner project",CollaborationProjectKind.Research,"Fixture",Environment.UserName,Key(),"codex"));projectId=own.ProjectId;
                var foreign=await projects.CreateProjectAsync(new("Foreign project",CollaborationProjectKind.Research,"Fixture","another-local-user",Key(),"claude"));
                using var http=Client(app);
                var route="/api/operator/projects/"+projectId+"/working-folder";
                Assert.Equal(HttpStatusCode.Unauthorized,(await http.GetAsync(route)).StatusCode);
                http.DefaultRequestHeaders.Add("Origin",http.BaseAddress!.GetLeftPart(UriPartial.Authority));
                Assert.Equal(HttpStatusCode.Unauthorized,(await http.PutAsJsonAsync(route,new{workspacePath=chosen})).StatusCode);
                Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync("/api/dashboard/login",new{password="fixture only password 96834"})).StatusCode);
                Assert.Null((await http.GetFromJsonAsync<ProjectWorkingFolderEndpoints.WorkingFolder>(route))!.WorkspacePath);
                var relativeSegments=Path.Combine(chosen,"..",Path.GetFileName(chosen))+Path.DirectorySeparatorChar;
                var saved=await http.PutAsJsonAsync(route,new{workspacePath=relativeSegments});Assert.Equal(HttpStatusCode.OK,saved.StatusCode);
                Assert.Equal(chosen,(await saved.Content.ReadFromJsonAsync<ProjectWorkingFolderEndpoints.WorkingFolder>())!.WorkspacePath);
                foreach(var bad in new[]{"relative-folder",Path.Combine(_root,"does-not-exist"),"https://example.com/work",new string('x',4097),"\\\\server\\share","//server/share"})
                {
                    Assert.Equal(HttpStatusCode.BadRequest,(await http.PutAsJsonAsync(route,new{workspacePath=bad})).StatusCode);
                    Assert.Equal(chosen,(await http.GetFromJsonAsync<ProjectWorkingFolderEndpoints.WorkingFolder>(route))!.WorkspacePath);
                }
                Assert.Equal(HttpStatusCode.BadRequest,(await http.PutAsJsonAsync(route,new{})).StatusCode);
                Assert.Equal(chosen,(await http.GetFromJsonAsync<ProjectWorkingFolderEndpoints.WorkingFolder>(route))!.WorkspacePath);
                var foreignRoute="/api/operator/projects/"+foreign.ProjectId+"/working-folder";
                Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync(foreignRoute)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden,(await http.PutAsJsonAsync(foreignRoute,new{workspacePath=chosen})).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound,(await http.GetAsync("/api/operator/projects/missing/working-folder")).StatusCode);
                Assert.DoesNotContain(chosen,await http.GetStringAsync("/api/operator/projects"));
                var store=app.Services.GetRequiredService<NativeDestinationStore>();
                Assert.Empty(store.Pending());Assert.Empty(store.CurrentProjectDefaults(projectId,["codex"]));
                Assert.False(Directory.Exists(Path.Combine(_root,"does-not-exist")));
                Assert.Equal(chosen,new NativeDestinationStore(Path.Combine(workspace,".llm-huddle","native-destinations.db")).GetProjectWorkingFolder(projectId));
            }
            finally{await app.StopAsync();}
        }
        // A fresh node instance reads the same metadata; no browser-local state is involved.
        await using(var app=RelayHttpHub.BuildWebApplication(BusConnectionOptions.Parse("memory://working-folder-reopen-"+Key()),new RelayWorkspaceConfig{ResolvedWorkspaceRoot=workspace},"http://127.0.0.1:0",securityOptions:new("fixture-agent","fixture-node-signing"){DashboardPassword=password}))
        {
            await app.StartAsync();
            try
            {
                using var http=Client(app);http.DefaultRequestHeaders.Add("Origin",http.BaseAddress!.GetLeftPart(UriPartial.Authority));
                Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync("/api/dashboard/login",new{password="fixture only password 96834"})).StatusCode);
                var route="/api/operator/projects/"+projectId+"/working-folder";
                Assert.Equal(chosen,(await http.GetFromJsonAsync<ProjectWorkingFolderEndpoints.WorkingFolder>(route))!.WorkspacePath);
                Assert.Equal(HttpStatusCode.OK,(await http.PutAsJsonAsync(route,new{workspacePath=(string?)null})).StatusCode);
                Assert.Null((await http.GetFromJsonAsync<ProjectWorkingFolderEndpoints.WorkingFolder>(route))!.WorkspacePath);
            }
            finally{await app.StopAsync();}
        }
    }
    private static HttpClient Client(Microsoft.AspNetCore.Builder.WebApplication app)
    {
        var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new HttpClient(new HttpClientHandler{CookieContainer=new CookieContainer()}){BaseAddress=new(address)};
    }
    public void Dispose()
    {
        if(!Directory.Exists(_root))return;
        foreach(var path in Directory.EnumerateFiles(_root,"*.db",SearchOption.AllDirectories))
        {
            using var connection=new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder{DataSource=Path.GetFullPath(path),Mode=Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,Pooling=true,DefaultTimeout=5}.ToString());
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
        }
        Directory.Delete(_root,true);
    }
}
