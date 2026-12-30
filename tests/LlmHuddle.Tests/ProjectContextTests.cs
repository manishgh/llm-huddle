using LlmHuddle.Cli.Server;
using LlmHuddle.Core.Collaboration;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Tests;

public sealed class ProjectContextTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("huddle-context-").FullName;
    public void Dispose() => Directory.Delete(_root, true);
    private static string Id() => Guid.NewGuid().ToString();

    private (ProjectContext Context, ProjectContextStore Store, PlanningHuddleStore Plans, SqliteCollaborationService Projects) Open()
    {
        var plans = new PlanningHuddleStore(Path.Combine(_root, "planning.db"));
        var store = new ProjectContextStore(Path.Combine(_root, "planning.db"));
        var projects = new SqliteCollaborationService(Path.Combine(_root, "projects.db"), plans);
        return (new(store, plans, projects), store, plans, projects);
    }

    [Fact]
    public void TheBriefKeepsItsVersionsAndNeverLosesAChange()
    {
        var (_, store, _, _) = Open();
        Assert.Equal(1, store.SaveBrief("p", "Payments go through Stripe.", "owner", 0).Version);
        Assert.Throws<InvalidOperationException>(() => store.SaveBrief("p", "Based on an old version", "owner", 0));
        Assert.Equal("Payments go through Stripe.\n- Hours are in hours.json", store.AddNote("p", " Hours are\nin hours.json ", "claude").Text);
        Assert.Equal(2, store.AddNote("p", "Hours are in hours.json", "codex").Version);
        Assert.Throws<ArgumentException>(() => store.SaveBrief("p", string.Join(' ', Enumerable.Repeat("word", 601)), "owner", 2));
        Assert.Equal([2, 1], store.Briefs("p").Select(b => b.Version));
        store.Delete("p");
        Assert.Null(store.Brief("p"));
    }

    [Fact]
    public void AnAgentsNoteWaitsForTheOwnerUnlessPlansStartAutomatically()
    {
        var (context, store, plans, _) = Open();
        var (answer, notes) = ThreadPlans.TakeNotes("We use SQLite.\n\n**HUDDLE_NOTE: The database is SQLite.**\nHUDDLE_PLAN: Build it");
        Assert.Equal("We use SQLite.\n\nHUDDLE_PLAN: Build it", answer);
        Assert.Equal(["The database is SQLite."], notes);
        context.Keep("p", "claude", notes);
        context.Keep("p", "claude", notes);
        Assert.Null(store.Brief("p"));
        store.Decide("p", Assert.Single(store.Proposals("p")).Id, keep: true);
        Assert.Equal("- The database is SQLite.", store.Brief("p")!.Text);
        Assert.Empty(store.Proposals("p"));
        plans.SetApprovalPolicy("p", Environment.UserName, 0, true, [new("claude", "claude", _root, "new", null, true), new("codex", "codex", _root, "new", null, true)], Id(), wholeProject: true);
        context.Keep("p", "codex", ["Prices are in cents."]);
        Assert.EndsWith("- Prices are in cents.", store.Brief("p")!.Text);
    }

    [Fact]
    public async Task AgentsGetTheBriefRolesRepositoriesAndOnlyTheLinksTheyShare()
    {
        var (context, store, plans, projects) = Open();
        async Task<string> Project(string name) => (await projects.CreateProjectAsync(new(name, CollaborationProjectKind.Implementation, "Test", Environment.UserName, Id(), "test"))).ProjectId;
        var (shop, app) = (await Project("Shop"), await Project("App"));
        plans.EnsureDefaultThread(shop, ["claude", "codex"]);
        plans.EnsureDefaultThread(app, ["claude"]);
        Assert.Equal("", context.Text(shop, "claude"));

        store.SaveBrief(shop, "Stripe only.", "owner", 0);
        store.SaveBrief(app, "Calendar API exists.", "owner", 0);
        store.Link(shop, app);
        store.SetRoles(shop, new("chosen", new Dictionary<string, string> { ["claude"] = "manager", ["codex"] = "reviewer" }));
        store.SetFolder(shop, "claude", @"C:\one"); store.SetFolder(shop, "codex", @"C:\two");
        var claude = context.Text(shop, "claude");
        Assert.Contains("Stripe only.", claude); Assert.Contains("claude (you) is project manager", claude); Assert.Contains("codex is reviewer", claude);
        Assert.Contains("codex works in", claude); Assert.Contains("Calendar API exists.", claude);
        Assert.DoesNotContain("Calendar", context.Text(shop, "codex"));
        Assert.Contains("Stripe only.", context.Text(app, "claude"));
        Assert.Equal("claude", context.Manager(shop));
        Assert.Throws<ArgumentException>(() => store.SetRoles(shop, new("chosen", new Dictionary<string, string> { ["claude"] = "manager", ["codex"] = "manager" })));
        store.Unlink(app, shop);
        Assert.DoesNotContain("Calendar", context.Text(shop, "claude"));
    }
}
