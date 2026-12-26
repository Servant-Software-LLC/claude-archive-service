using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ClaudeArchive;

/// <summary>
/// Local-AI session summaries. A session is summarised once it has been idle for Summaries:IdleMinutes and has changed
/// since the message last summarised (the cache key). The input is a condensed, redacted transcript: prompts, Claude's
/// text and one line per tool call, never tool results or thinking. A compaction summary stands in for the turns it
/// covers. Over budget, the opening and the tail are kept and the middle dropped.
/// </summary>
sealed partial class Summaries(Db db, ILlm llm, OpenLoops loops, IConfiguration cfg, ILogger<Summaries>? log = null) : BackgroundService
{
    public static readonly JsonObject Schema = JsonNode.Parse("""
        {
          "type": "object", "additionalProperties": false,
          "required": ["title", "one_line", "summary", "outcome", "decisions", "open_loops", "artifacts"],
          "properties": {
            "title": {"type": "string"},
            "one_line": {"type": "string"},
            "summary": {"type": "string"},
            "outcome": {"type": "string", "enum": ["done", "in_progress", "abandoned", "unclear"]},
            "decisions": {"type": "array", "items": {"type": "string"}},
            "open_loops": {"type": "array", "items": {
              "type": "object", "additionalProperties": false, "required": ["kind", "text"],
              "properties": {"kind": {"type": "string", "enum": ["todo", "follow_up", "question", "blocked"]}, "text": {"type": "string"}}}},
            "artifacts": {"type": "object", "additionalProperties": false, "required": ["repos", "files", "prs", "tickets"],
              "properties": {"repos": {"type": "array", "items": {"type": "string"}}, "files": {"type": "array", "items": {"type": "string"}},
                             "prs": {"type": "array", "items": {"type": "string"}}, "tickets": {"type": "array", "items": {"type": "string"}}}}
          }
        }
        """)!.AsObject();

    const string System = """
        You summarise one Claude Code session for its owner, who will skim it weeks later. Use only what the transcript
        says. Be concrete: name the files, commands, decisions and results. Write plain sentences without marketing words.
        - title: at most 8 words.
        - one_line: one sentence, at most 25 words.
        - summary: 2 to 4 sentences: the goal, what was done, and how it ended.
        - outcome: done, in_progress, abandoned or unclear.
        - decisions: choices the session settled, one sentence each; an empty list when there were none.
        - open_loops: things left unfinished or promised for later (todo, follow_up, question, blocked); empty when none.
        - artifacts: repos, files, PR links and ticket keys the transcript names. Keep every item already listed.
        """;

    public Func<double> Clock { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    TimeSpan Idle => TimeSpan.FromMinutes(cfg.GetValue("Summaries:IdleMinutes", 30));

    /// <summary>The summary row for a session, or null.</summary>
    public Dictionary<string, object?>? Get(string sessionId) =>
        db.Query("SELECT session_id, through_uuid, json, one_line, model, created FROM session_summaries WHERE session_id=$s", ("$s", sessionId)).FirstOrDefault();

    string? LastUuid(string sessionId) => db.Scalar(
        "SELECT uuid FROM messages WHERE session_id=$s AND is_meta=0 AND kind NOT IN ('compact_boundary', 'system') ORDER BY raw_offset DESC, block DESC LIMIT 1",
        ("$s", sessionId)) as string;

    /// <summary>Messages arrived after the summary was written.</summary>
    public bool Stale(string sessionId, string throughUuid) => LastUuid(sessionId) is { } last && last != throughUuid;

    /// <summary>Main, non-noise sessions idle long enough whose summary is missing or older than their last message. Newest first.</summary>
    public List<string> Due(int limit = 50)
    {
        var rows = db.Query("""
            SELECT s.id, s.kind, s.entrypoint, s.cwd, m.uuid AS last_uuid, ss.through_uuid
            FROM sessions s
            JOIN messages m ON m.rowid = (SELECT rowid FROM messages WHERE session_id = s.id AND is_meta = 0
                                          AND kind NOT IN ('compact_boundary', 'system') ORDER BY raw_offset DESC, block DESC LIMIT 1)
            LEFT JOIN session_summaries ss ON ss.session_id = s.id
            WHERE s.kind = 'main' AND s.ended_at < $idle AND (ss.through_uuid IS NULL OR ss.through_uuid <> m.uuid)
            ORDER BY s.ended_at DESC
            """, ("$idle", Clock() - Idle.TotalSeconds));
        return rows.Where(r => !loops.Noise(r)).Select(r => (string)r["id"]!).Take(limit).ToList();
    }

    /// <summary>Summarise one session (again). Returns the summary, or null with the reason in Error.</summary>
    public async Task<(JsonElement? Summary, string? Error)> Summarise(string sessionId, CancellationToken ct = default)
    {
        var session = db.Session(sessionId);
        if (session == null) return (null, "No such session.");
        if (LastUuid(sessionId) is not { } through) return (null, "The session has no messages to summarise.");
        if (await llm.Unavailable(ct) is { } why) return (null, why);

        var budget = await llm.BudgetChars(ct);
        var input = Input(sessionId, budget);
        var known = Artifacts(sessionId, session);
        var user = $"Project: {session["project"]}\nDirectory: {session["cwd"]}\nArtifacts already found: {known.ToJsonString()}\n\nTranscript:\n{input}";
        var result = await llm.Json(System, user, "session_summary", Schema, ct);
        if (result is not { } json) return (null, "The model gave no usable answer.");

        // The model may only add to the artifacts found in the transcript.
        var merged = JsonNode.Parse(json.GetRawText())!.AsObject();
        var artifacts = merged["artifacts"] as JsonObject ?? new JsonObject();
        foreach (var (key, list) in known)
        {
            var have = (artifacts[key] as JsonArray ?? []).Select(n => n?.GetValue<string>()).OfType<string>()
                .Where(v => key != "tickets" || TicketShape().IsMatch(v)); // "#4" alone names nothing
            artifacts[key] = new JsonArray(list!.AsArray().Select(n => n!.GetValue<string>()).Concat(have).Distinct()
                .Select(v => (JsonNode)JsonValue.Create(Redact.Text(v))!).ToArray());
        }
        merged["artifacts"] = artifacts;
        var oneLine = merged["one_line"]?.GetValue<string>();
        var now = Clock();
        db.Exec("""
            INSERT INTO session_summaries(session_id, through_uuid, json, one_line, model, created) VALUES($s, $u, $j, $o, $m, $t)
            ON CONFLICT(session_id) DO UPDATE SET through_uuid=excluded.through_uuid, json=excluded.json, one_line=excluded.one_line,
              model=excluded.model, created=excluded.created
            """, ("$s", sessionId), ("$u", through), ("$j", merged.ToJsonString()), ("$o", oneLine), ("$m", llm.Model), ("$t", now));
        StoreLoops(sessionId, through, merged["open_loops"] as JsonArray, now);
        using var doc = JsonDocument.Parse(merged.ToJsonString());
        return (doc.RootElement.Clone(), null);
    }

    /// <summary>AI open loops replace the session's earlier open AI loops. One the owner resolved or dismissed is never re-created.</summary>
    void StoreLoops(string sessionId, string through, JsonArray? items, double now) => db.InTransaction((c, tx) =>
    {
        using (var del = Db.Cmd(c, "DELETE FROM open_loops WHERE session_id=$s AND source='ai' AND status='open'", [("$s", sessionId)], tx)) del.ExecuteNonQuery();
        var closed = new HashSet<string>();
        using (var q = Db.Cmd(c, "SELECT norm_text FROM open_loops WHERE session_id=$s AND source='ai' AND status<>'open'", [("$s", sessionId)], tx))
            foreach (var r in Db.Read(q)) if (r["norm_text"] is string n) closed.Add(n);
        var i = 0;
        foreach (var item in items ?? [])
        {
            var kind = item?["kind"]?.GetValue<string>();
            var text = item?["text"]?.GetValue<string>()?.Trim();
            if (kind is not ("todo" or "follow_up" or "question" or "blocked") || string.IsNullOrEmpty(text)) continue;
            var norm = OpenLoops.Key(text);
            if (!closed.Add(norm)) continue;
            using var ins = Db.Cmd(c, """
                INSERT OR IGNORE INTO open_loops(session_id, source, kind, text, ref_uuid, turn_uuid, created, detected, norm_text)
                VALUES($s, 'ai', $k, $t, NULL, $u, COALESCE((SELECT ended_at FROM sessions WHERE id=$s), $now), $now, $n)
                """, [("$s", sessionId), ("$k", kind), ("$t", Redact.Text(text)), ("$u", through + "#" + i++), ("$now", now), ("$n", norm)], tx);
            ins.ExecuteNonQuery();
        }
    });

    /// <summary>The condensed transcript, cut to the budget by keeping the opening and the tail.</summary>
    public string Input(string sessionId, int budget)
    {
        var rows = db.Query("""
            SELECT role, kind, tool_name, text FROM messages
            WHERE session_id=$s AND is_meta=0 AND kind IN ('text', 'tool_use', 'compact')
            ORDER BY raw_offset, block
            """, ("$s", sessionId));
        // Claude Code's own compaction summary covers everything before it.
        var lastCompact = rows.FindLastIndex(r => (string)r["kind"]! == "compact");
        var lines = new List<string>();
        if (lastCompact >= 0)
        {
            var firstPrompt = rows.Take(lastCompact).FirstOrDefault(r => (string)r["role"]! == "user" && (string)r["kind"]! == "text");
            if (firstPrompt != null) lines.Add("USER: " + firstPrompt["text"]);
            lines.Add("EARLIER (Claude Code's compaction summary): " + rows[lastCompact]["text"]);
            rows = rows.Skip(lastCompact + 1).ToList();
        }
        foreach (var r in rows)
            lines.Add(((string)r["kind"]!, (string)r["role"]!) switch
            {
                ("tool_use", _) => "  → " + OneLine((string)r["text"]!, 200),
                ("compact", _) => "EARLIER: " + r["text"],
                (_, "user") => "USER: " + r["text"],
                _ => "CLAUDE: " + r["text"],
            });
        return Fit(Redact.Text(string.Join("\n", lines)), budget);
    }

    public static string Fit(string text, int budget)
    {
        if (text.Length <= budget) return text;
        var head = budget / 4;
        var tail = budget - head - 60;
        return text[..head] + $"\n[… {text.Length - head - tail:N0} characters from the middle left out …]\n" + text[^tail..];
    }

    static string OneLine(string s, int max) { s = s.ReplaceLineEndings(" "); return s.Length > max ? s[..max] + "…" : s; }

    /// <summary>Artifacts read from the transcript itself: files edited or written, PR links, ticket keys, the repo.</summary>
    JsonObject Artifacts(string sessionId, Dictionary<string, object?> session)
    {
        var files = db.Query("""
            SELECT DISTINCT text FROM messages WHERE session_id=$s AND kind='tool_use' AND tool_name IN ('Edit', 'Write', 'MultiEdit', 'NotebookEdit')
            """, ("$s", sessionId))
            .Select(r => (string)r["text"]!).Select(t => t.Contains(": ") ? t[(t.IndexOf(": ", StringComparison.Ordinal) + 2)..] : t)
            .Select(t => t.Split('\n')[0].Trim()).Where(t => t.Length is > 0 and < 300).Distinct().Take(40);
        var text = string.Join("\n", db.Query("SELECT text FROM messages WHERE session_id=$s AND kind IN ('text', 'tool_result', 'tool_use')", ("$s", sessionId))
            .Select(r => (string)r["text"]!));
        var prs = PrLink().Matches(text).Select(m => m.Value);
        if (session["prs"] is string prsJson)
            try { prs = prs.Concat(JsonSerializer.Deserialize<List<string>>(prsJson) ?? []); } catch (JsonException) { }
        var tickets = Ticket().Matches(text).Select(m => m.Value).Where(t => !t.StartsWith("UTF-", StringComparison.Ordinal) && !t.StartsWith("SHA-", StringComparison.Ordinal));
        static JsonArray Arr(IEnumerable<string> v) => new(v.Distinct().Take(40).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        return new JsonObject
        {
            ["repos"] = Arr(session["cwd"] is string cwd ? [Path.GetFileName(cwd.TrimEnd('/'))] : []),
            ["files"] = Arr(files), ["prs"] = Arr(prs), ["tickets"] = Arr(tickets),
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!cfg.GetValue("Llm:Enabled", true)) return;
        await Task.Delay(TimeSpan.FromSeconds(cfg.GetValue("Summaries:StartDelaySeconds", 60)), stop);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                // Only ask for a model when there is work: asking can start the archive's own server.
                if (Due(cfg.GetValue("Summaries:PerPass", 20)) is { Count: > 0 } due && await llm.Unavailable(stop) is null)
                    foreach (var id in due)
                    {
                        if (stop.IsCancellationRequested) break;
                        var (_, error) = await Summarise(id, stop);
                        if (error != null) { log?.LogWarning("Summary of {Session} failed: {Error}", id, error); break; }
                    }
            }
            catch (Exception e) when (e is not OperationCanceledException) { log?.LogError(e, "Summary pass failed"); }
            await Task.Delay(TimeSpan.FromMinutes(cfg.GetValue("Summaries:PassMinutes", 5)), stop);
        }
    }

    [GeneratedRegex(@"https://github\.com/[\w.-]+/[\w.-]+/pull/\d+")]
    private static partial Regex PrLink();

    [GeneratedRegex(@"^(?:[A-Z][A-Z0-9]{1,9}-\d{1,6}|[\w.-]+/[\w.-]+#\d+)$")]
    private static partial Regex TicketShape();

    [GeneratedRegex(@"\b[A-Z][A-Z0-9]{1,9}-\d{1,6}\b")]
    private static partial Regex Ticket();
}
