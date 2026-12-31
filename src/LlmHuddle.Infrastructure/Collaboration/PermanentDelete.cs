using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed partial class PlanningHuddleStore
{
    // What each database keeps about a project ($p) or its threads (the temporary table gone). Rows that others depend on go last.
    private const string OfThread = "huddle IN (SELECT id FROM gone)";
    private const string Bindings = "(SELECT id FROM host_project_bindings WHERE project=$p)";
    private const string Connections = "(SELECT id FROM project_planning_connections WHERE project=$p)";
    private const string Invitations = "(SELECT invitation_id FROM collaboration_invitations WHERE project_id=$p)";
    private const string ChatPairs = "(SELECT connection_id FROM chat_connections WHERE project_id=$p)";
    private sealed record Rows(string File, string Table, string? Thread, string? Project);
    private static readonly Rows[] Kept =
    [
        new("native-destinations.db", "native_destinations", OfThread, "project=$p"),
        new("native-destinations.db", "native_dispatches", OfThread, "project=$p"),
        new("native-destinations.db", "native_delivery_receipts", OfThread, "project=$p"),
        new("native-destinations.db", "native_followup_dispatches", OfThread, "project=$p"),
        new("native-destinations.db", "waiting_prompts", "json_extract(value,'$.HuddleId') IN (SELECT id FROM gone)", "json_extract(value,'$.ProjectId')=$p"),
        new("native-destinations.db", "native_project_destination_versions", null, "project=$p"),
        new("native-destinations.db", "project_working_folders", null, "project=$p"),
        new("native-destinations.db", "project_workspace_modes", null, "project=$p"),
        new("native-destinations.db", "codex_progress_permissions", null, "project=$p"),
        new("native-destinations.db", "remote_folders", null, "project=$p"),
        new("native-destinations.db", "host_project_requests", null, "binding IN " + Bindings),
        new("native-destinations.db", "host_project_bindings", null, "project=$p"),
        new("native-hosts/antigravity.db", "antigravity_destination_hosts", OfThread, "project=$p"),
        new("antigravity-calls.db", "antigravity_calls", "project=$p AND status NOT IN ('queued','sending','sent')", "project=$p"),
        new("antigravity-calls.db", "antigravity_helpers", null, "project=$p"),
        new("project-planning.db", "project_planning_turns", OfThread, "connection IN " + Connections),
        new("project-planning.db", "project_planning_native_chats", null, "connection IN " + Connections),
        new("project-planning.db", "project_planning_creation_prompts", null, "connection IN " + Connections),
        new("project-planning.db", "project_planning_connections", null, "project=$p"),
        new("chat-connections.db", "chat_connection_messages", null, "connection_id IN " + ChatPairs),
        new("chat-connections.db", "chat_connections", null, "project_id=$p"),
        new("collaboration.db", "collaboration_events", null, "invitation_id IN " + Invitations),
        new("collaboration.db", "collaboration_grants", null,
            "json_extract(payload_json,'$.projectId')=$p OR json_extract(payload_json,'$.invitationId') IN " + Invitations),
        new("collaboration.db", "collaboration_commands", null, "instr(result_json,$p)>0"),
        new("collaboration.db", "collaboration_invitations", null, "project_id=$p"),
        new("collaboration.db", "collaboration_projects", null, "project_id=$p"),
        new("planning.db", "planning_huddle_events", "huddle_id IN (SELECT id FROM gone)", null),
        new("planning.db", "planning_huddle_requests", "huddle_id IN (SELECT id FROM gone)", null),
        new("planning.db", "planning_blackboard", "huddle_id IN (SELECT id FROM gone)", null),
        new("planning.db", "planning_calls", OfThread, null),
        new("planning.db", "planning_wake_receipts", OfThread, null),
        new("planning.db", "project_automatic_approvals", OfThread, null),
        new("planning.db", "project_approval_policy_versions", null,
            "policy IN (SELECT json_extract(value,'$.PolicyId') FROM project_approval_policies WHERE project=$p)"),
        new("planning.db", "project_approval_policy_requests", null, "project=$p"),
        new("planning.db", "project_approval_policies", null, "project=$p"),
        new("planning.db", "planning_huddles", "huddle_id IN (SELECT id FROM gone)", null),
        new("planning.db", "workspace_trash", "thread IN (SELECT id FROM gone)", "project=$p")
    ];

    /// <summary>Erases a project or thread that is in Trash from every Huddle database. This cannot be undone.
    /// Working folders, the chats in the original tools and the list of agent terminals are not touched.</summary>
    public bool DeleteFromTrash(string owner, string project, string? thread)
    {
        var folder = Path.GetDirectoryName(DatabasePath)!;
        var others = Kept.Where(r => r.File != "planning.db").GroupBy(r => r.File)
            .Select(g => (Path: Path.Combine(folder, g.Key), Rows: g.ToArray())).Where(g => File.Exists(g.Path)).ToArray();
        var deleted = Transaction((db, tx) =>
        {
            if (thread is not null) RequireVisibleProject(db, tx, project);
            using var marked = Command(db, tx, "SELECT 1 FROM workspace_trash WHERE project=$p AND thread=$t AND owner=$o AND active=1",
                ("$p", project), ("$t", thread ?? ""), ("$o", owner));
            if (marked.ExecuteScalar() is null) return false;
            var threads = new List<string>();
            using (var list = Command(db, tx, "SELECT huddle_id FROM planning_huddles WHERE project_id=$p AND ($t='' OR huddle_id=$t OR json_extract(payload_json,'$.parentId')=$t)", ("$p", project), ("$t", thread ?? "")))
            using (var rows = list.ExecuteReader())
                while (rows.Read()) threads.Add(rows.GetString(0));
            // The Trash entry goes last. If anything fails before that, the item is still in Trash and can be deleted again.
            foreach (var other in others)
            {
                using var file = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = other.Path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 5 }.ToString());
                file.Open();
                using var change = file.BeginTransaction(deferred: false);
                if (Path.GetFileName(other.Path) == "native-destinations.db")
                    NativeDestinationStore.ForgetRequests(file, change, project, threads, thread is null);
                Erase(file, change, other.Rows, project, threads, thread is null);
                change.Commit();
            }
            Erase(db, tx, Kept.Where(r => r.File == "planning.db"), project, threads, thread is null);
            _mutatedInTx = true;
            return true;
        });
        if (deleted) foreach (var path in others.Select(o => o.Path).Append(DatabasePath)) Compact(path);
        return deleted;
    }

    private static void Erase(SqliteConnection db, SqliteTransaction tx, IEnumerable<Rows> tables, string project, List<string> threads, bool all)
    {
        // Overwrite the deleted text on disk instead of only marking the space as free.
        using (var prepare = Command(db, tx, "PRAGMA secure_delete=ON; CREATE TEMP TABLE gone(id TEXT PRIMARY KEY);")) prepare.ExecuteNonQuery();
        foreach (var id in threads)
        {
            using var add = Command(db, tx, "INSERT INTO gone VALUES($id)", ("$id", id)); add.ExecuteNonQuery();
        }
        foreach (var rows in tables)
        {
            var where = string.Join(" OR ", new[] { rows.Thread, all ? rows.Project : null }.Where(part => part is not null));
            // Some tables are only made when their feature is used first.
            using var exists = Command(db, tx, "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$n", ("$n", rows.Table));
            if (where.Length == 0 || exists.ExecuteScalar() is null) continue;
            using var delete = Command(db, tx, $"DELETE FROM {rows.Table} WHERE {where}", ("$p", project)); delete.ExecuteNonQuery();
        }
    }

    /// <summary>Rewrites the database without its free space and empties its log, so neither keeps an older copy of the deleted text.
    /// It is skipped while another process uses the database; the rows are gone either way.</summary>
    private static void Compact(string path)
    {
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1 }.ToString());
            db.Open();
            using var command = db.CreateCommand(); command.CommandText = "VACUUM; PRAGMA wal_checkpoint(TRUNCATE);"; command.ExecuteNonQuery();
        }
        catch (SqliteException) { }
    }
}
