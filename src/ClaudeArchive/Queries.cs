using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace ClaudeArchive;

/// <summary>Search filters shared by the HTTP API and the MCP tools.</summary>
sealed record SearchFilter
{
    public string? Q { get; init; }
    public string? Project { get; init; }
    public string? Session { get; init; }
    public double? From { get; init; }
    public double? To { get; init; }
    public string? Role { get; init; }
    public string? Kind { get; init; }
    public string? Branch { get; init; }
    public string? Model { get; init; }
    public bool IncludeMeta { get; init; }
    public bool IncludeThinking { get; init; }
    public bool IncludeSubagents { get; init; } = true;
    /// <summary>Tool calls and their results. Asking for one of those kinds includes it either way.</summary>
    public bool IncludeTools { get; init; } = true;
    /// <summary>Only these sessions (live in herdr); null means no restriction.</summary>
    public IReadOnlyCollection<string>? SessionIds { get; init; }
    /// <summary>Headless.Args(false) to leave headless runs out; the default includes them.</summary>
    public (string, object?)[] Headless { get; init; } = ClaudeArchive.Headless.IncludeAll;
    public bool Recent { get; init; }
    public int Limit { get; init; } = 50;
    public int Offset { get; init; }
}

sealed partial class Db
{
    const string HitCols = """
        m.rowid AS id, m.session_id, m.uuid, m.block, m.ts, m.role, m.kind, m.tool_name, m.is_meta,
        s.title, s.kind AS session_kind, s.parent_session_id, s.git_branch, s.cwd, s.source_deleted_at,
        p.display_name AS project, p.encoded_dir,
        (SELECT one_line FROM session_summaries WHERE session_id = s.id) AS summary
        """;

    /// <summary>FTS5 search, with stray punctuation (C#, a.b, foo-) searched literally instead of failing.</summary>
    public List<Dictionary<string, object?>> Search(SearchFilter f)
    {
        try { return SearchQuery(f); }
        catch (SqliteException e) when (f.Q != null && LooksLikeSyntax(e))
        {
            return SearchQuery(f with { Q = Literal(f.Q) });
        }
    }

    public long SearchCount(SearchFilter f)
    {
        try { return SearchCountQuery(f); }
        catch (SqliteException e) when (f.Q != null && LooksLikeSyntax(e)) { return SearchCountQuery(f with { Q = Literal(f.Q) }); }
    }

    static bool LooksLikeSyntax(SqliteException e) =>
        e.Message.Contains("fts5") || e.Message.Contains("no such column") || e.Message.Contains("unterminated string") || e.Message.Contains("syntax error");

    public static string Literal(string q) =>
        string.Join(" ", q.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => $"\"{t.Replace("\"", "\"\"")}\""));

    (string Where, (string, object?)[] Args, bool Fts) Filter(SearchFilter f)
    {
        var fts = !string.IsNullOrWhiteSpace(f.Q);
        var where = $"""
            {(fts ? "messages_fts MATCH $q" : "1=1")}
            AND ($meta = 1 OR m.is_meta = 0)
            AND ($thinking = 1 OR m.kind <> 'thinking' OR $kind = 'thinking')
            AND ($subagents = 1 OR s.kind = 'main')
            AND ($tools = 1 OR m.kind NOT IN ('tool_use', 'tool_result') OR m.kind = $kind)
            AND ($project IS NULL OR p.display_name = $project OR p.encoded_dir = $project OR p.cwd = $project)
            AND ($session IS NULL OR m.session_id = $session OR s.parent_session_id = $session)
            AND ($from IS NULL OR m.ts >= $from) AND ($to IS NULL OR m.ts < $to)
            AND ($role IS NULL OR m.role = $role) AND ($kind IS NULL OR m.kind = $kind)
            AND ($branch IS NULL OR s.git_branch = $branch)
            AND ($model IS NULL OR instr(s.models, $model) > 0)
            AND ($ids IS NULL OR m.session_id IN (SELECT value FROM json_each($ids)))
            AND {Headless.Sql}
            """;
        (string, object?)[] args =
        [
            ("$q", f.Q), ("$meta", f.IncludeMeta ? 1 : 0), ("$thinking", f.IncludeThinking ? 1 : 0), ("$subagents", f.IncludeSubagents ? 1 : 0),
            ("$tools", f.IncludeTools ? 1 : 0),
            ("$project", f.Project), ("$session", f.Session), ("$from", f.From), ("$to", f.To), ("$role", f.Role), ("$kind", f.Kind),
            ("$branch", f.Branch), ("$model", f.Model),
            ("$ids", f.SessionIds is { } ids ? System.Text.Json.JsonSerializer.Serialize(ids) : null),
            .. f.Headless,
        ];
        return (where, args, fts);
    }

    List<Dictionary<string, object?>> SearchQuery(SearchFilter f)
    {
        var (where, args, fts) = Filter(f);
        return Query($"""
            SELECT {HitCols}, {(fts ? "snippet(messages_fts, 0, char(2), char(3), '…', 24)" : "substr(m.text, 1, 300)")} AS snippet
            FROM {(fts ? "messages_fts JOIN messages m ON m.rowid = messages_fts.rowid" : "messages m")}
            JOIN sessions s ON s.id = m.session_id LEFT JOIN projects p ON p.id = s.project_id
            WHERE {where}
            ORDER BY {(f.Recent || !fts ? "m.ts DESC" : "rank")}
            LIMIT $limit OFFSET $offset
            """, [.. args, ("$limit", Math.Clamp(f.Limit, 1, 1000)), ("$offset", Math.Max(f.Offset, 0))]);
    }

    long SearchCountQuery(SearchFilter f)
    {
        var (where, args, fts) = Filter(f);
        return Count($"""
            SELECT COUNT(*) FROM {(fts ? "messages_fts JOIN messages m ON m.rowid = messages_fts.rowid" : "messages m")}
            JOIN sessions s ON s.id = m.session_id LEFT JOIN projects p ON p.id = s.project_id
            WHERE {where}
            """, args);
    }

    public const string SessionCols = """
        s.id, s.kind, s.title, s.parent_session_id, s.agent_type, s.first_prompt, s.last_prompt, s.cwd, s.git_branch,
        s.cc_version, s.entrypoint, s.models, s.prs, s.started_at, s.ended_at, s.message_count, s.prompt_count,
        s.input_tokens, s.output_tokens, s.cache_read_tokens, s.cache_write_tokens, s.source_deleted_at, s.updated_at, s.parent_tool_use_id,
        p.display_name AS project, p.encoded_dir,
        (SELECT one_line FROM session_summaries WHERE session_id = s.id) AS summary
        """;

    public List<Dictionary<string, object?>> Sessions(string? project = null, double? from = null, double? to = null, string? q = null,
        string? kind = "main", double? changedSince = null, string? branch = null, IReadOnlyCollection<string>? ids = null,
        int limit = 100, int offset = 0, (string, object?)[]? headless = null) => Query($"""
        SELECT {SessionCols}
        FROM sessions s LEFT JOIN projects p ON p.id = s.project_id
        WHERE ($project IS NULL OR p.display_name = $project OR p.encoded_dir = $project OR p.cwd = $project)
          AND ($from IS NULL OR s.ended_at >= $from) AND ($to IS NULL OR s.started_at < $to)
          AND ($q IS NULL OR s.title LIKE '%' || $q || '%' OR s.first_prompt LIKE '%' || $q || '%' OR s.id = $q)
          AND ($kind IS NULL OR s.kind = $kind)
          AND ($changed IS NULL OR s.updated_at > $changed)
          AND ($branch IS NULL OR s.git_branch = $branch)
          AND ($ids IS NULL OR s.id IN (SELECT value FROM json_each($ids)))
          AND {Headless.Sql}
        ORDER BY {(changedSince != null ? "s.updated_at ASC" : "s.ended_at DESC")}
        LIMIT $limit OFFSET $offset
        """, [("$project", project), ("$from", from), ("$to", to), ("$q", string.IsNullOrWhiteSpace(q) ? null : q), ("$kind", kind),
        ("$changed", changedSince), ("$branch", branch),
        ("$ids", ids is null ? null : System.Text.Json.JsonSerializer.Serialize(ids)),
        ("$limit", Math.Clamp(limit, 1, 1000)), ("$offset", Math.Max(offset, 0)), .. headless ?? Headless.IncludeAll]);

    public Dictionary<string, object?>? Session(string id) => Query($"""
        SELECT {SessionCols}, s.raw_path, s.project_id
        FROM sessions s LEFT JOIN projects p ON p.id = s.project_id WHERE s.id = $id
        """, ("$id", id)).FirstOrDefault();

    /// <summary>A session's rows in transcript order. Condensed drops tool results, thinking and meta.</summary>
    public List<Dictionary<string, object?>> Transcript(string id, int offset, int limit, bool condensed, bool withSubagents = false) => Query($"""
        SELECT m.rowid AS id, m.session_id, m.uuid, m.block, m.parent_uuid, m.ts, m.role, m.kind, m.tool_name, m.tool_use_id,
               m.text, m.is_meta, m.is_prompt, m.is_error, m.raw_offset
        FROM messages m
        WHERE m.session_id = $id
          AND ($condensed = 0 OR (m.is_meta = 0 AND m.kind NOT IN ('tool_result', 'thinking', 'image')))
        ORDER BY m.raw_offset, m.block
        LIMIT $limit OFFSET $offset
        """, ("$id", id), ("$condensed", condensed ? 1 : 0), ("$limit", Math.Clamp(limit, 1, 5000)), ("$offset", Math.Max(offset, 0)));

    public long TranscriptCount(string id, bool condensed) => Count("""
        SELECT COUNT(*) FROM messages m WHERE m.session_id = $id
          AND ($condensed = 0 OR (m.is_meta = 0 AND m.kind NOT IN ('tool_result', 'thinking', 'image')))
        """, ("$id", id), ("$condensed", condensed ? 1 : 0));

    public List<Dictionary<string, object?>> Projects((string, object?)[]? headless = null) => Query($"""
        SELECT p.id, p.encoded_dir, p.display_name, p.cwd,
               COUNT(s.id) AS sessions, MAX(s.ended_at) AS last_activity,
               SUM(CASE WHEN s.source_deleted_at IS NOT NULL THEN 1 ELSE 0 END) AS only_in_archive
        FROM projects p LEFT JOIN sessions s ON s.project_id = p.id AND s.kind = 'main' AND {Headless.Sql}
        GROUP BY p.id HAVING COUNT(s.id) > 0 ORDER BY last_activity DESC
        """, headless ?? Headless.IncludeAll);

    public List<Dictionary<string, object?>> Prompts(string? q, string? project, int limit)
    {
        var fts = !string.IsNullOrWhiteSpace(q);
        var sql = $"""
            SELECT pr.ts, pr.session_id, pr.project, {(fts ? "snippet(prompts_fts, 0, char(2), char(3), '…', 32)" : "substr(pr.text, 1, 500)")} AS text,
                   (SELECT COUNT(*) FROM sessions s WHERE s.id = pr.session_id) AS archived
            FROM {(fts ? "prompts_fts JOIN prompts pr ON pr.rowid = prompts_fts.rowid" : "prompts pr")}
            WHERE {(fts ? "prompts_fts MATCH $q" : "1=1")} AND ($project IS NULL OR pr.project = $project OR pr.project LIKE '%/' || $project)
            ORDER BY pr.ts DESC LIMIT $limit
            """;
        try { return Query(sql, ("$q", q), ("$project", project), ("$limit", Math.Clamp(limit, 1, 1000))); }
        catch (SqliteException e) when (fts && LooksLikeSyntax(e)) { return Query(sql, ("$q", Literal(q!)), ("$project", project), ("$limit", limit)); }
    }

    /// <summary>The line (all blocks) a message ref points at; a ref is the line's uuid.</summary>
    public long? OffsetOf(string session, string uuid) =>
        Scalar("SELECT MIN(raw_offset) FROM messages WHERE session_id = $s AND uuid = $u", ("$s", session), ("$u", uuid)) as long?;

    /// <summary>The session that holds a message uuid (refs may name a parent session for a subagent message).</summary>
    public string? SessionOfMessage(string uuid) => Scalar("SELECT session_id FROM messages WHERE uuid = $u LIMIT 1", ("$u", uuid)) as string;

    [GeneratedRegex(@"^(?:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|agent-[A-Za-z0-9_\-]{1,64})$")]
    public static partial Regex SessionIdPattern();
}

sealed partial class Db
{
    /// <summary>Remove a session's index rows (after a purge). The derived tables hook in through their own handlers.</summary>
    public void DeleteSession(string id) => InTransaction((c, tx) =>
    {
        foreach (var sql in new[]
                 {
                     "DELETE FROM messages WHERE session_id = $s OR session_id IN (SELECT id FROM sessions WHERE parent_session_id = $s)",
                     "DELETE FROM turns WHERE session_id = $s OR session_id IN (SELECT id FROM sessions WHERE parent_session_id = $s)",
                     "DELETE FROM ingested WHERE session_id = $s OR session_id IN (SELECT id FROM sessions WHERE parent_session_id = $s)",
                     "DELETE FROM session_summaries WHERE session_id = $s",
                     "DELETE FROM open_loops WHERE session_id = $s",
                     "DELETE FROM sessions WHERE id = $s OR parent_session_id = $s",
                 })
        {
            using var cmd = Cmd(c, sql, [("$s", id)], tx);
            cmd.ExecuteNonQuery();
        }
    });

    /// <summary>
    /// Sessions and tokens per day (local time, by the day a session started), per project and per model. Subagents are
    /// counted: their tokens are real usage.
    /// </summary>
    public object Stats(int days)
    {
        var since = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeSeconds();
        const string Tokens = "SUM(s.input_tokens) AS input, SUM(s.output_tokens) AS output, SUM(s.cache_read_tokens) AS cache_read, SUM(s.cache_write_tokens) AS cache_write";
        return new
        {
            days,
            per_day = Query($"""
                SELECT date(s.started_at, 'unixepoch', 'localtime') AS day,
                       SUM(s.kind = 'main') AS sessions, SUM(s.kind = 'subagent') AS subagents, {Tokens}
                FROM sessions s WHERE s.started_at >= $since GROUP BY day ORDER BY day
                """, ("$since", since)),
            per_project = Query($"""
                SELECT p.display_name AS project, p.encoded_dir, SUM(s.kind = 'main') AS sessions, SUM(s.kind = 'subagent') AS subagents,
                       {Tokens}, MAX(s.ended_at) AS last_activity
                FROM sessions s JOIN projects p ON p.id = s.project_id WHERE s.started_at >= $since
                GROUP BY p.id ORDER BY COALESCE(input, 0) + COALESCE(output, 0) + COALESCE(cache_write, 0) DESC
                """, ("$since", since)),
            // A session with two models counts once for each; tokens are not split between them.
            per_model = Query("""
                SELECT m.value AS model, SUM(s.kind = 'main') AS sessions, SUM(s.kind = 'subagent') AS subagents
                FROM sessions s, json_each(COALESCE(s.models, '[]')) m WHERE s.started_at >= $since
                GROUP BY m.value ORDER BY sessions + subagents DESC
                """, ("$since", since)),
            totals = Query($"SELECT SUM(s.kind = 'main') AS sessions, SUM(s.kind = 'subagent') AS subagents, {Tokens} FROM sessions s WHERE s.started_at >= $since",
                ("$since", since)).Single(),
        };
    }
}
