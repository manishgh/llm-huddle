using LlmHuddle.Cli.Server;
using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.Data.Sqlite;

namespace LlmHuddle.Tests;

public sealed class PermanentDeleteTests : IDisposable
{
    // Lists of the whole workspace. They do not belong to one project and stay.
    private static readonly string[] Shared = ["connected_chats", "computers", "remote_agents"];
    // Columns that connect a table to a row of another table.
    private static readonly string[] Links = ["id", "invitation_id", "connection", "connection_id", "binding", "policy"];
    private readonly string _root = Directory.CreateTempSubdirectory("huddle-delete-").FullName;
    private readonly PlanningHuddleStore _plans;
    private readonly NativeDestinationStore _destinations;

    public PermanentDeleteTests()
    {
        _plans = new(File("planning.db"));
        _ = new SqliteCollaborationService(File("collaboration.db"), _plans).ListProjectsAsync("owner").GetAwaiter().GetResult();
        _ = new ChatConnectionStore(File("chat-connections.db"));
        _destinations = new(File("native-destinations.db"));
        _ = new HostProjectStore(File("native-destinations.db"));
        _ = new ProjectPlanningConnectionStore(File("project-planning.db"));
        _ = new PlanningCallLedger(File("planning.db"));
        _plans.GetApprovalPolicy("none");
        using var db = Open("planning.db"); using var tx = db.BeginTransaction(); PlanningHuddleStore.WakeSchema(db, tx); tx.Commit();
    }

    [Fact]
    public void DeletingAProjectErasesItFromEveryTableAndLeavesOtherProjects()
    {
        _plans.MoveToTrash("owner", "gone", "Old test", null);
        Assert.False(_plans.DeleteFromTrash("owner", "kept", null));
        Assert.False(_plans.DeleteFromTrash("someone else", "gone", null));
        FillEveryTable("gone"); FillEveryTable("kept");
        var kept = Mentions("kept"); Assert.True(kept.Count > 25);
        Assert.Equal(kept.Keys.Order(), Mentions("gone").Keys.Order());

        Assert.True(_plans.DeleteFromTrash("owner", "gone", null));
        Assert.Equal(Shared.Order(), Mentions("gone").Keys.Order());
        Assert.Equal(kept, Mentions("kept"));
        Assert.Null(_destinations.Replay("gone", "gone-thread", Destination("gone"), Request("gone")));
        Assert.Null(_destinations.Replay("gone", "gone-thread", Destination("gone"), Request("gone later"), true));
        Assert.NotNull(_destinations.Replay("kept", "kept-thread", Destination("kept"), Request("kept")));
        Assert.False(_plans.DeleteFromTrash("owner", "gone", null));
        foreach (var file in Directory.GetFiles(_root, "planning.db*"))
            Assert.DoesNotContain("text of gone", System.Text.Encoding.UTF8.GetString(System.IO.File.ReadAllBytes(file)));
    }

    [Fact]
    public void DeletingOneThreadKeepsItsProject()
    {
        FillEveryTable("gone");
        Assert.True(_plans.DeleteFromTrash("owner", "gone", "gone-thread"));
        foreach (var (file, table, columns) in Tables())
        {
            var thread = columns.FirstOrDefault(c => c is "huddle" or "huddle_id" or "thread");
            if (thread is not null) Assert.Equal(0, Count(file, $"SELECT count(*) FROM {table} WHERE {thread}='gone-thread'"));
            else if (table != "waiting_prompts" && !Shared.Contains(table) && columns.Any(c => c is "project" or "project_id"))
                Assert.NotEqual(0, Count(file, $"SELECT count(*) FROM {table}"));
        }
        Assert.Equal(0, Count("native-destinations.db", "SELECT count(*) FROM waiting_prompts"));
    }

    // One row per table, so a new table with project data fails this test until PermanentDelete.cs lists it.
    private void FillEveryTable(string project)
    {
        _destinations.Save(project, project + "-thread", Destination(project), Request(project));
        _destinations.Save(project, project + "-thread", Destination(project), Request(project + " later"), true);
        foreach (var (file, table, columns) in Tables())
        {
            if (table is "native_destination_requests") continue;
            using var db = Open(file);
            using var command = db.CreateCommand();
            command.CommandText = $"PRAGMA foreign_keys=OFF; INSERT OR REPLACE INTO {table}({string.Join(",", columns)}) VALUES({string.Join(",", columns.Select(c => "$" + c))})";
            foreach (var column in columns)
                command.Parameters.AddWithValue("$" + column, column switch
                {
                    "project" or "project_id" => project,
                    "huddle" or "huddle_id" or "thread" => project + "-thread",
                    "owner" => "owner",
                    "value" or "payload_json" or "result_json" => $$"""{"PolicyId":"{{project}}-link","ProjectId":"{{project}}","HuddleId":"{{project}}-thread","projectId":"{{project}}","text":"text of {{project}}"}""",
                    "active" or "enabled" or "removed" or "revision" or "version" or "target_sequence" or "event" or "created_ticks" or "micros" => 1,
                    "sequence" or "usage_micros" => DBNull.Value,
                    _ when column.EndsWith("_tokens", StringComparison.Ordinal) => 1,
                    _ when Links.Contains(column) => project + "-link",
                    _ => project + "-" + column
                });
            command.ExecuteNonQuery();
        }
    }

    private static NativeDestination Destination(string project) => new("codex", "codex", "new", null, Path.GetTempPath() + project, "ready", "Ready.");

    private static string Request(string name) => new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(name))).ToString("D");

    private Dictionary<string, long> Mentions(string project)
    {
        var found = new Dictionary<string, long>();
        foreach (var (file, table, columns) in Tables())
        {
            var count = Count(file, $"SELECT count(*) FROM {table} WHERE " + string.Join(" OR ", columns.Select(c => $"instr({c},'{project}')>0")));
            if (count > 0) found[table] = count;
        }
        return found;
    }

    private List<(string File, string Table, string[] Columns)> Tables()
    {
        var result = new List<(string, string, string[])>();
        foreach (var file in Directory.GetFiles(_root, "*.db").Select(f => Path.GetFileName(f)))
        {
            using var db = Open(file); using var command = db.CreateCommand();
            command.CommandText = "SELECT m.name,group_concat(c.name) FROM sqlite_master m JOIN pragma_table_info(m.name) c WHERE m.type='table' AND m.name NOT LIKE 'sqlite_%' GROUP BY m.name";
            using var rows = command.ExecuteReader();
            while (rows.Read()) result.Add((file, rows.GetString(0), rows.GetString(1).Split(',')));
        }
        return result;
    }

    private long Count(string file, string sql)
    { using var db = Open(file); using var command = db.CreateCommand(); command.CommandText = sql; return (long)command.ExecuteScalar()!; }
    private string File(string name) => Path.Combine(_root, name);
    private SqliteConnection Open(string file)
    { var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = File(file), Pooling = false }.ToString()); db.Open(); return db; }
    public void Dispose() => Directory.Delete(_root, true);
}
