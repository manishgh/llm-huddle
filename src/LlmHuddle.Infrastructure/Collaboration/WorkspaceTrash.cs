using Microsoft.Data.Sqlite;

namespace LlmHuddle.Infrastructure.Collaboration;

public sealed record TrashedItem(string ProjectId, string? ThreadId, string Title, DateTimeOffset DeletedAt);

public sealed partial class PlanningHuddleStore
{
    // An empty thread key denotes the project. Child markers survive a parent restore.
    private static void RequireVisibleProject(SqliteConnection db, SqliteTransaction tx, string project)
    {
        using var check = Command(db, tx, "SELECT 1 FROM workspace_trash WHERE project=$p AND thread='' AND active=1", ("$p", project));
        if (check.ExecuteScalar() is not null) throw new KeyNotFoundException("Project is in Trash.");
    }

    public IReadOnlyList<TrashedItem> ListTrash(string owner) => Transaction((db, tx) =>
    {
        using var query = Command(db, tx, """
            SELECT project,thread,title,deleted FROM workspace_trash t WHERE active=1 AND owner=$owner
            AND (thread='' OR NOT EXISTS (SELECT 1 FROM workspace_trash p WHERE p.project=t.project AND p.thread='' AND p.active=1))
            ORDER BY deleted DESC,project,thread
            """, ("$owner", owner));
        using var rows = query.ExecuteReader();
        var result = new List<TrashedItem>();
        while (rows.Read()) result.Add(new(rows.GetString(0), rows.GetString(1) == "" ? null : rows.GetString(1),
            rows.GetString(2), rows.GetDateTimeOffset(3)));
        return (IReadOnlyList<TrashedItem>)result;
    });

    // The dashboard verifies project ownership before calling this method.
    public void MoveToTrash(string owner, string project, string projectTitle, string? thread) => Transaction((db, tx) =>
    {
        RequireVisibleProject(db, tx, project);
        var threads = thread is null ? All(db, tx).Where(h => h.ProjectId == project).ToArray() : WithPlans(db, tx, Owner(db, tx, project, thread));
        var now = _clock.GetUtcNow();
        foreach (var huddle in threads)
        {
            var stopped = huddle with { State = PlanningHuddleState.Stopped, UpdatedAtUtc = now };
            Event(db, tx, stopped, PlanningActorKind.Owner, owner, "huddle.stopped", "Moved to Trash.", null);
        }
        var title = thread is null ? projectTitle : threads[0].Title ?? threads[0].Goal;
        using var save = Command(db, tx, """
            INSERT INTO workspace_trash VALUES($project,$thread,$title,$owner,$deleted,1)
            ON CONFLICT(project,thread) DO UPDATE SET title=excluded.title,owner=excluded.owner,deleted=excluded.deleted,active=1
            """, ("$project", project), ("$thread", thread ?? ""), ("$title", title), ("$owner", owner), ("$deleted", now.ToString("O")));
        _mutatedInTx = true;
        return save.ExecuteNonQuery();
    });

    public bool RestoreFromTrash(string owner, string project, string? thread) => Transaction((db, tx) =>
    {
        if (thread is not null) RequireVisibleProject(db, tx, project);
        using var restore = Command(db, tx, "UPDATE workspace_trash SET active=0 WHERE project=$p AND thread=$t AND owner=$o AND active=1",
            ("$p", project), ("$t", thread ?? ""), ("$o", owner));
        var restored = restore.ExecuteNonQuery() == 1;
        if (restored) _mutatedInTx = true;
        return restored;
    });
}
