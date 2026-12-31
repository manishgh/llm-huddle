"""Tokens that agents used, as their command-line tools reported them. Input includes the cached part."""

FIELDS = ("InputTokens", "CachedInputTokens", "CacheWriteTokens", "OutputTokens")
NAMES = ("inputTokens", "cachedInputTokens", "cacheWriteTokens", "outputTokens")


def summed(db, source, values):
    totals = ",".join(f"coalesce(sum(json_extract(value,'$.Usage.{f}')),0)" for f in FIELDS)
    return db.execute(
        f"""SELECT agent,count(*),count(json_extract(value,'$.Usage.InputTokens')),{totals} FROM ({source})
        WHERE json_extract(value,'$.CompletedAtUtc') IS NOT NULL GROUP BY agent""",
        values,
    ).fetchall()


def usage_of(store, project, threads=None):
    among = "" if threads is None else f" AND huddle IN ({','.join('?' * len(threads))})"
    values = (project, *(threads or ()))
    with store.transaction("native-destinations") as db:
        rows = summed(
            db,
            f"""SELECT agent,value FROM native_followup_dispatches WHERE project=?{among}
            UNION ALL SELECT agent,value FROM native_delivery_receipts WHERE project=?{among}""",
            values * 2,
        )
    with store.transaction("project-planning") as db:
        rows += summed(
            db,
            f"""SELECT c.agent,t.value FROM project_planning_turns t JOIN project_planning_connections c ON c.id=t.connection
            WHERE c.project=?{among}""",
            values,
        )
    totals = {}
    for agent, *numbers in rows:
        totals[agent] = [a + b for a, b in zip(totals.get(agent, [0] * 6), numbers)]
    return [dict(zip(("agentId", "turns", "reported", *NAMES), (agent, *numbers))) for agent, numbers in sorted(totals.items())]


def thread_usage(store, plans, project, hid):
    """Token use of one thread with its plans, and of the whole project."""
    threads = [hid, *(p["huddle"]["huddleId"] for p in plans.plans_of(project, hid))]
    return dict(thread=usage_of(store, project, threads), project=usage_of(store, project))
