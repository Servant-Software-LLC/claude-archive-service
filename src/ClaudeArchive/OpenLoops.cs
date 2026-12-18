using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeArchive;

/// <summary>
/// Heuristic open loops, from each session's final turn. They are leads, not facts: "ends with a question" is a weak
/// signal, so unanswered_question and todo rank above question and offer. A new prompt in the session resolves the earlier
/// turn's loops (it proves a reply, not that the work was done, so nothing is ever marked done). Noise is excluded:
/// temp folders, headless runs (entrypoint sdk-cli by default), subagents, and sessions in which only the user spoke.
/// </summary>
sealed partial class OpenLoops(Db db, ArchivePaths paths, IConfiguration cfg)
{
    public static readonly string[] Ranked = ["unanswered_question", "todo", "blocked", "interrupted", "follow_up", "question", "offer"];
    public static readonly string[] AwaitingKinds = ["unanswered_question", "todo"];

    public Func<double> Clock { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>Sessions open right now (not judged "interrupted" while someone may still be at them).</summary>
    public Func<IReadOnlyCollection<string>> Live { get; set; } = () => [];

    TimeSpan Idle => TimeSpan.FromMinutes(cfg.GetValue("OpenLoops:IdleMinutes", 30));

    string[] ExcludeEntrypoints => cfg.GetSection("OpenLoops:ExcludeEntrypoints").Get<string[]>() ?? ["sdk-cli"];

    IEnumerable<string> ExcludeFolders =>
        (cfg.GetSection("OpenLoops:ExcludeFolders").Get<string[]>() ?? []).Select(ArchivePaths.Expand)
        .Concat(["/tmp/", "/private/tmp/", "/var/folders/", "/private/var/folders/", Path.GetTempPath()]);

    public void Clear() => db.Exec("DELETE FROM open_loops WHERE source = 'heuristic'");

    /// <summary>Recompute the heuristic loops of these sessions.</summary>
    public void Detect(IEnumerable<string> sessions)
    {
        foreach (var id in sessions) DetectOne(id);
    }

    /// <summary>Sessions active in the last day: their "interrupted" state depends on time passing, not on new data.</summary>
    public void DetectRecent() =>
        Detect(db.Query("SELECT id FROM sessions WHERE kind='main' AND ended_at > $t", ("$t", Clock() - 86400)).Select(r => (string)r["id"]!));

    public bool Noise(Dictionary<string, object?> s)
    {
        if (s["kind"] as string != "main") return true;
        if (s["entrypoint"] is string ep && ExcludeEntrypoints.Contains(ep, StringComparer.OrdinalIgnoreCase)) return true;
        var cwd = s["cwd"] as string ?? "";
        if (ExcludeFolders.Any(f => f.Length > 1 && (cwd + "/").StartsWith(f.TrimEnd('/') + "/", StringComparison.Ordinal))) return true;
        // Only the "user" spoke: usually an agent prompting a subagent, or a test.
        return db.Count("SELECT COUNT(*) FROM messages WHERE session_id=$s AND role='assistant' AND is_meta=0", ("$s", s["id"])) == 0;
    }

    sealed record Found(string Kind, string Text, string? RefUuid);

    void DetectOne(string sessionId)
    {
        var s = db.Query("SELECT id, kind, entrypoint, cwd, ended_at, raw_path FROM sessions WHERE id=$s", ("$s", sessionId)).FirstOrDefault();
        var now = Clock();
        if (s == null || Noise(s))
        {
            db.Exec("DELETE FROM open_loops WHERE session_id=$s AND source='heuristic' AND status='open'", ("$s", sessionId));
            return;
        }
        var turn = db.Query("SELECT * FROM turns WHERE session_id=$s ORDER BY prompt_offset DESC LIMIT 1", ("$s", sessionId)).FirstOrDefault();
        if (turn == null) return;
        var turnUuid = (string)turn["prompt_uuid"]!;
        var found = new List<Found>();

        var ended = (string)turn["ended"]!;
        var idle = s["ended_at"] is double last && now - last > Idle.TotalSeconds && !Live().Contains(sessionId);
        var tools = db.Query("""
            SELECT m.uuid, m.tool_name, m.tool_use_id, m.text, m.raw_offset,
                   EXISTS(SELECT 1 FROM messages r WHERE r.session_id = m.session_id AND r.kind = 'tool_result' AND r.tool_use_id = m.tool_use_id) AS answered
            FROM messages m WHERE m.session_id = $s AND m.kind = 'tool_use' AND m.raw_offset >= $from ORDER BY m.raw_offset, m.block
            """, ("$s", sessionId), ("$from", turn["prompt_offset"]));

        foreach (var t in tools.Where(t => t["tool_name"] as string == "AskUserQuestion" && t["answered"] is 0L))
            found.Add(new Found("unanswered_question", Strip((string)t["text"]!, "AskUserQuestion: "), (string)t["uuid"]!));

        if (Todos(sessionId, s["raw_path"] as string) is { Count: > 0 } open && !(ended == "pending" && !idle))
            found.Add(new Found("todo", "Unfinished tasks: " + string.Join("; ", open.Take(8)) + (open.Count > 8 ? $"; and {open.Count - 8} more" : ""),
                tools.LastOrDefault(t => t["tool_name"] as string is "TaskCreate" or "TaskUpdate" or "TodoWrite")?["uuid"] as string ?? turnUuid));

        if (idle && (ended == "pending" || tools.Any(t => t["answered"] is 0L && t["tool_name"] as string != "AskUserQuestion")))
            found.Add(new Found("interrupted", "Stopped before Claude finished: " + Trim((string)turn["prompt_text"]!, 200), turnUuid));

        if (ended == "reply" && turn["reply_text"] is string reply && Classify(reply) is { } c)
            found.Add(new Found(c.Kind, c.Text, (string)turn["reply_uuid"]!));

        db.InTransaction((conn, tx) =>
        {
            // Loops from earlier turns: the user has prompted since, so they are answered.
            Exec(conn, tx, """
                UPDATE open_loops SET status='resolved', resolved_at=$now
                WHERE session_id=$s AND source='heuristic' AND status='open' AND COALESCE(turn_uuid, '') <> $turn
                """, ("$s", sessionId), ("$turn", turnUuid), ("$now", now));
            // This turn: keep what still holds, drop what no longer does (a todo completed, an answer arrived).
            var keep = found.Select(f => $"{f.Kind}|{f.RefUuid}").ToHashSet();
            using (var q = Db.Cmd(conn, "SELECT id, kind, ref_uuid FROM open_loops WHERE session_id=$s AND source='heuristic' AND status='open' AND turn_uuid=$turn",
                       [("$s", sessionId), ("$turn", turnUuid)], tx))
                foreach (var r in Db.Read(q).Where(r => !keep.Contains($"{r["kind"]}|{r["ref_uuid"]}")))
                    Exec(conn, tx, "DELETE FROM open_loops WHERE id=$i", ("$i", r["id"]));
            foreach (var f in found)
                // created: when it arose in the session (the message's time), so a backfill does not make old loops look new.
                Exec(conn, tx, """
                    INSERT INTO open_loops(session_id, source, kind, text, ref_uuid, turn_uuid, created, detected, norm_text)
                    VALUES($s, 'heuristic', $k, $t, $r, $turn,
                           COALESCE((SELECT MAX(ts) FROM messages WHERE session_id = $s AND uuid = $r), $prompt_ts, $now), $now, $n)
                    ON CONFLICT(session_id, source, kind, ref_uuid) DO UPDATE SET text = excluded.text
                    """, ("$s", sessionId), ("$k", f.Kind), ("$t", f.Text), ("$r", f.RefUuid), ("$turn", turnUuid), ("$now", now),
                    ("$prompt_ts", turn["prompt_ts"]), ("$n", Key(f.Text)));
        });
    }

    /// <summary>question or offer, from the last paragraph of Claude's final reply.</summary>
    public static (string Kind, string Text)? Classify(string reply)
    {
        var paragraphs = reply.Trim().Split(["\n\n", "\r\n\r\n"], StringSplitOptions.RemoveEmptyEntries);
        if (paragraphs.Length == 0) return null;
        var last = paragraphs[^1].Trim().TrimEnd('*', '_', ' ');
        if (last.StartsWith("```", StringComparison.Ordinal)) return null;
        if (Offer().Match(last) is { Success: true } m)
        {
            var start = Math.Max(0, last.LastIndexOfAny(['.', '!', '\n'], m.Index) + 1);
            return ("offer", Trim(last[start..].Trim(), 300));
        }
        if (last.EndsWith('?') || (last.Contains('?') && Interrogative().IsMatch(last)))
            return ("question", Trim(last, 300));
        return null;
    }

    /// <summary>The task list's incomplete items, replayed from TaskCreate/TaskUpdate (or TodoWrite) inputs in the mirror.</summary>
    List<string> Todos(string sessionId, string? rawPath)
    {
        if (rawPath == null) return [];
        var calls = db.Query("""
            SELECT m.tool_name, m.tool_use_id, m.raw_offset,
                   (SELECT r.text FROM messages r WHERE r.session_id = m.session_id AND r.kind = 'tool_result' AND r.tool_use_id = m.tool_use_id LIMIT 1) AS result
            FROM messages m WHERE m.session_id = $s AND m.kind = 'tool_use' AND m.tool_name IN ('TaskCreate', 'TaskUpdate', 'TodoWrite')
            ORDER BY m.raw_offset, m.block
            """, ("$s", sessionId));
        if (calls.Count == 0) return [];
        var tasks = new Dictionary<string, (string Subject, string Status)>();
        var order = new List<string>();
        var mirror = paths.Mirror(rawPath);
        foreach (var c in calls)
        {
            if (Input(mirror, (long)c["raw_offset"]!, (string)c["tool_use_id"]!) is not { } input) continue;
            switch (c["tool_name"])
            {
                case "TodoWrite" when input.TryGetProperty("todos", out var todos) && todos.ValueKind == JsonValueKind.Array:
                    tasks.Clear(); order.Clear();
                    var i = 0;
                    foreach (var t in todos.EnumerateArray())
                    {
                        var key = $"todo{i++}";
                        tasks[key] = (Parser.Str(t, "content") ?? "?", Parser.Str(t, "status") ?? "pending");
                        order.Add(key);
                    }
                    break;
                case "TaskCreate":
                    var ids = TaskNumber().Matches(c["result"] as string ?? "").Select(m => m.Groups[1].Value).ToList();
                    var subjects = input.TryGetProperty("tasks", out var batch) && batch.ValueKind == JsonValueKind.Array
                        ? batch.EnumerateArray().Select(t => Parser.Str(t, "subject") ?? "?").ToList()
                        : [Parser.Str(input, "subject") ?? "?"];
                    for (var k = 0; k < subjects.Count; k++)
                    {
                        var key = k < ids.Count ? ids[k] : $"new{order.Count}";
                        tasks[key] = (subjects[k], "pending");
                        if (!order.Contains(key)) order.Add(key);
                    }
                    break;
                case "TaskUpdate" when Parser.Str(input, "taskId") is { } tid && tasks.TryGetValue(tid.TrimStart('#'), out var task):
                    tasks[tid.TrimStart('#')] = (Parser.Str(input, "subject") ?? task.Subject, Parser.Str(input, "status") ?? task.Status);
                    break;
            }
        }
        return order.Where(k => tasks[k].Status is not ("completed" or "deleted" or "cancelled")).Select(k => Redact.Text(tasks[k].Subject)).ToList();
    }

    static JsonElement? Input(string mirror, long offset, string toolUseId)
    {
        foreach (var (_, line) in LineReader.Read(mirror, offset, offset + (1 << 22)))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var content)
                    && content.ValueKind == JsonValueKind.Array)
                    foreach (var b in content.EnumerateArray())
                        if (Parser.Str(b, "id") == toolUseId && b.TryGetProperty("input", out var input)) return input.Clone();
            }
            catch (JsonException) { }
            return null; // only the line at that offset
        }
        return null;
    }

    /// <summary>A loop's identity across rewordings of case and punctuation: lowercase words and digits only.</summary>
    public static string Key(string text) => NonWord().Replace(text.ToLowerInvariant(), " ").Trim();

    static string Strip(string s, string prefix) => s.StartsWith(prefix, StringComparison.Ordinal) ? s[prefix.Length..] : s;
    static string Trim(string s, int max) { s = s.ReplaceLineEndings(" "); return s.Length > max ? s[..max] + "…" : s; }

    static void Exec(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction tx, string sql, params (string, object?)[] args)
    {
        using var cmd = Db.Cmd(c, sql, args, tx);
        cmd.ExecuteNonQuery();
    }

    // An offer opens its sentence: "Should I push it?" is an offer, "Which branch should I push to?" a question.
    [GeneratedRegex(@"(?i)(?:^|[.!?:]\s+|\n)(want me to|should I|shall I|would you like me to|do you want me to|would you like (?:to|a|an|the)|let me know if you(?:'d| would)? (?:want|like)|I can also|happy to)\b")]
    private static partial Regex Offer();

    [GeneratedRegex(@"(?i)^(what|which|should|do|does|did|would|could|can|is|are|was|were|how|where|when|who|why|any|shall)\b")]
    private static partial Regex Interrogative();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonWord();

    [GeneratedRegex(@"#(\d+)")]
    private static partial Regex TaskNumber();
}
