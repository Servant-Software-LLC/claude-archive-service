using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace ClaudeArchive;

/// <summary>
/// Builds the Recent feed's turns from the index. A turn starts at a prompt the user typed (not meta, not a command
/// wrapper, not a tool result, not a compaction summary) and runs to the next one. Its reply is the last assistant text
/// before that point. A changed session's turns are rebuilt whole, which also covers a rewritten transcript.
/// </summary>
sealed class Turns(Db db)
{
    readonly List<Channel<IReadOnlyList<long>>> _subscribers = [];
    readonly Lock _subs = new();

    /// <summary>Subscribe to the ids of turns that were added or changed (the SSE stream). Dispose to stop.</summary>
    public (ChannelReader<IReadOnlyList<long>> Reader, IDisposable Subscription) Subscribe()
    {
        var ch = Channel.CreateBounded<IReadOnlyList<long>>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (_subs) _subscribers.Add(ch);
        return (ch.Reader, new Unsubscribe(() => { lock (_subs) _subscribers.Remove(ch); ch.Writer.TryComplete(); }));
    }

    sealed class Unsubscribe(Action a) : IDisposable { public void Dispose() => a(); }

    public void Clear() => db.Exec("DELETE FROM turns");

    /// <summary>Rebuild the turns of these sessions and tell subscribers which turns are new or changed.</summary>
    public IReadOnlyList<long> Rebuild(IEnumerable<string> sessions)
    {
        var changed = new List<long>();
        foreach (var id in sessions)
            changed.AddRange(db.InTransaction((c, tx) => RebuildOne(c, tx, id)));
        if (changed.Count > 0)
            lock (_subs) foreach (var s in _subscribers) s.Writer.TryWrite(changed);
        return changed;
    }

    sealed record Built(string PromptUuid, double? PromptTs, string PromptText, long PromptOffset, long? EndOffset,
        string? ReplyUuid, double? ReplyTs, string? ReplyText, int ToolCalls, string Ended);

    static List<long> RebuildOne(SqliteConnection c, SqliteTransaction tx, string session)
    {
        using var kindCmd = Db.Cmd(c, "SELECT kind FROM sessions WHERE id=$s", [("$s", session)], tx);
        var subagent = kindCmd.ExecuteScalar() as string == "subagent";
        using var q = Db.Cmd(c, """
            SELECT uuid, ts, role, kind, text, is_meta, is_prompt, raw_offset FROM messages
            WHERE session_id = $s ORDER BY raw_offset, block
            """, [("$s", session)], tx);
        var rows = Db.Read(q);

        var built = new List<Built>();
        Built? cur = null;
        string? lastKind = null;
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var uuid = (string)r["uuid"]!;
            var kind = (string)r["kind"]!;
            var role = (string)r["role"]!;
            var offset = (long)r["raw_offset"]!;
            // In a subagent transcript every line is a sidechain, so the task it was given is its prompt.
            var isPrompt = r["is_prompt"] is 1L || (subagent && role == "user" && kind == "text" && r["is_meta"] is 0L);
            if (isPrompt && (cur == null || cur.PromptUuid != uuid))
            {
                if (cur != null) built.Add(cur with { EndOffset = offset, Ended = cur.ReplyUuid != null ? "reply" : "interrupted" });
                cur = new Built(uuid, r["ts"] as double?, (string)r["text"]!, offset, null, null, null, null, 0, "pending");
                lastKind = "prompt";
                continue;
            }
            if (cur == null) continue;
            if (isPrompt) { cur = cur with { PromptText = cur.PromptText + "\n" + (string)r["text"]! }; continue; } // more blocks of the prompt
            if (role == "assistant" && kind == "text" && r["is_meta"] is 0L)
                cur = cur with { ReplyUuid = uuid, ReplyTs = r["ts"] as double?, ReplyText = (string)r["text"]! };
            else if (kind == "tool_use") cur = cur with { ToolCalls = cur.ToolCalls + 1 };
            if (r["is_meta"] is 0L && kind is not ("compact" or "compact_boundary")) lastKind = role == "assistant" && kind == "text" ? "reply" : kind;
        }
        // The last turn: answered if the last thing that happened was Claude's text; otherwise Claude is still working.
        // A subagent is done once it has replied: its handback is followed only by the tool's own acknowledgement.
        if (cur != null) built.Add(cur with { Ended = cur.ReplyUuid != null && (lastKind == "reply" || subagent) ? "reply" : "pending" });

        using var existing = Db.Cmd(c, "SELECT id, prompt_uuid, reply_uuid, tool_calls, ended FROM turns WHERE session_id=$s", [("$s", session)], tx);
        var old = Db.Read(existing).ToDictionary(r => (string)r["prompt_uuid"]!);
        var changed = new List<long>();
        var keep = new HashSet<string>();
        foreach (var t in built)
        {
            keep.Add(t.PromptUuid);
            if (old.TryGetValue(t.PromptUuid, out var o) && o["reply_uuid"] as string == t.ReplyUuid && (long)o["tool_calls"]! == t.ToolCalls
                && (string)o["ended"]! == t.Ended)
                continue;
            if (o != null) Exec(c, tx, "DELETE FROM turns WHERE id=$i", ("$i", o["id"]));
            using var ins = Db.Cmd(c, """
                INSERT INTO turns(session_id, prompt_uuid, prompt_ts, prompt_text, prompt_offset, end_offset, reply_uuid, reply_ts, reply_text, tool_calls, ended)
                VALUES($s,$pu,$pt,$px,$po,$eo,$ru,$rt,$rx,$tc,$e) RETURNING id
                """, [("$s", session), ("$pu", t.PromptUuid), ("$pt", t.PromptTs), ("$px", t.PromptText), ("$po", t.PromptOffset),
                ("$eo", t.EndOffset), ("$ru", t.ReplyUuid), ("$rt", t.ReplyTs), ("$rx", t.ReplyText), ("$tc", t.ToolCalls), ("$e", t.Ended)], tx);
            changed.Add((long)ins.ExecuteScalar()!);
        }
        foreach (var (uuid, o) in old)
            if (!keep.Contains(uuid)) Exec(c, tx, "DELETE FROM turns WHERE id=$i", ("$i", o["id"]));
        return changed;
    }

    static void Exec(SqliteConnection c, SqliteTransaction tx, string sql, params (string, object?)[] args)
    {
        using var cmd = Db.Cmd(c, sql, args, tx);
        cmd.ExecuteNonQuery();
    }
}

/// <summary>Filters for the Recent feed.</summary>
sealed record RecentFilter
{
    public string? Q { get; init; }
    public string? Project { get; init; }
    public double? Since { get; init; }
    /// <summary>Older than this prompt time: the next page.</summary>
    public double? Before { get; init; }
    public IReadOnlyCollection<string>? SessionIds { get; init; }
    public IReadOnlyCollection<long>? Ids { get; init; }
    public bool IncludeSubagents { get; init; }
    /// <summary>One turn per session: its latest.</summary>
    public bool LatestPerSession { get; init; }
    /// <summary>Headless.Args(false) to leave headless runs out; the default includes them.</summary>
    public (string, object?)[] Headless { get; init; } = ClaudeArchive.Headless.IncludeAll;
    public int Limit { get; init; } = 50;
}

sealed partial class Db
{
    public List<Dictionary<string, object?>> Recent(RecentFilter f)
    {
        var fts = !string.IsNullOrWhiteSpace(f.Q);
        var sql = $"""
            SELECT t.id, t.session_id, t.prompt_uuid, t.prompt_ts, t.prompt_text, t.reply_uuid, t.reply_ts, t.reply_text,
                   t.tool_calls, t.ended, s.title, s.kind AS session_kind, s.parent_session_id, s.git_branch, s.source_deleted_at,
                   p.display_name AS project
            FROM turns t
            JOIN sessions s ON s.id = t.session_id LEFT JOIN projects p ON p.id = s.project_id
            WHERE ($subagents = 1 OR s.kind = 'main')
              AND ($project IS NULL OR p.display_name = $project OR p.encoded_dir = $project OR p.cwd = $project)
              AND ($since IS NULL OR COALESCE(t.reply_ts, t.prompt_ts) >= $since)
              AND ($before IS NULL OR t.prompt_ts < $before)
              AND ($sessions IS NULL OR t.session_id IN (SELECT value FROM json_each($sessions)))
              AND ($ids IS NULL OR t.id IN (SELECT value FROM json_each($ids)))
              AND {Headless.Sql}
              {(fts ? "AND t.id IN (SELECT rowid FROM turns_fts WHERE turns_fts MATCH $q)" : "")}
              {(f.LatestPerSession ? "AND t.prompt_ts = (SELECT MAX(t2.prompt_ts) FROM turns t2 WHERE t2.session_id = t.session_id)" : "")}
            ORDER BY t.prompt_ts DESC, t.id DESC
            LIMIT $limit
            """;
        (string, object?)[] args =
        [
            ("$subagents", f.IncludeSubagents ? 1 : 0), ("$project", f.Project), ("$since", f.Since), ("$before", f.Before),
            ("$sessions", f.SessionIds is { } s ? JsonSerializer.Serialize(s) : null), ("$ids", f.Ids is { } i ? JsonSerializer.Serialize(i) : null),
            ("$q", f.Q), ("$limit", Math.Clamp(f.Limit, 1, 500)), .. f.Headless,
        ];
        try { return Query(sql, args); }
        catch (SqliteException e) when (fts && LooksLikeSyntax(e))
        {
            return Query(sql, [.. args.Where(a => a.Item1 != "$q"), ("$q", Literal(f.Q!))]);
        }
    }

    /// <summary>The one-line tool calls made during a turn.</summary>
    public List<Dictionary<string, object?>> TurnTools(long turnId) => Query("""
        SELECT m.uuid, m.ts, m.tool_name, m.text FROM turns t
        JOIN messages m ON m.session_id = t.session_id AND m.raw_offset >= t.prompt_offset
          AND (t.end_offset IS NULL OR m.raw_offset < t.end_offset)
        WHERE t.id = $id AND m.kind = 'tool_use'
        ORDER BY m.raw_offset, m.block
        """, ("$id", turnId));
}
