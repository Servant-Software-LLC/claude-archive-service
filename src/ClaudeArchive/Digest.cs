namespace ClaudeArchive;

/// <summary>
/// What changed since you last looked. Pull-only: the archive sends nothing anywhere. Reading the digest never moves
/// the digest_seen marker; only "mark all seen" does.
/// </summary>
sealed class Digest(Db db, Herdr herdr, OpenLoops loops, IConfiguration cfg)
{
    public Func<double> Clock { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>The marker, or 7 days ago when there is none.</summary>
    public double Seen => db.Get("digest_seen") is { } v && double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var t)
        ? t : Clock() - 7 * 86400;

    public void MarkAllSeen()
    {
        var now = Clock();
        db.Set("digest_seen", now.ToString(System.Globalization.CultureInfo.InvariantCulture));
        db.Exec("UPDATE saved_searches SET seen_until = $t", ("$t", now));
    }

    public object Build(string baseUrl, double? since = null)
    {
        var from = since ?? Seen;
        return new
        {
            since = from,
            awaiting = Awaiting(baseUrl),
            open_loops = DigestLoops(baseUrl, from),
            saved_searches = SavedSearches(baseUrl),
            activity = Activity(from),
            activity_hidden = Active(from).Hidden,
            expiring = Expiring(baseUrl),
        };
    }

    /// <summary>Main sessions active since a time, without the noise open loops also skip (headless runs, temp folders).</summary>
    public (List<string> Kept, int Hidden) Active(double from)
    {
        var rows = db.Query("SELECT id, kind, entrypoint, cwd FROM sessions WHERE kind = 'main' AND ended_at >= $since", ("$since", from));
        var kept = rows.Where(r => !loops.Noise(r)).Select(r => (string)r["id"]!).ToList();
        return (kept, rows.Count - kept.Count);
    }

    /// <summary>Per project: sessions touched and started, and turns, since a time. Headless and temp-folder sessions are counted, not listed.</summary>
    public List<Dictionary<string, object?>> Activity(double from) => db.Query("""
                SELECT p.display_name AS project, p.encoded_dir,
                       COUNT(DISTINCT s.id) AS sessions_touched,
                       SUM(CASE WHEN s.started_at >= $since THEN 1 ELSE 0 END) AS sessions_started,
                       (SELECT COUNT(*) FROM turns t WHERE t.session_id IN (SELECT value FROM json_each($ids))
                          AND t.session_id IN (SELECT id FROM sessions WHERE project_id = p.id) AND t.prompt_ts >= $since) AS turns
                FROM sessions s JOIN projects p ON p.id = s.project_id
                WHERE s.id IN (SELECT value FROM json_each($ids))
                GROUP BY p.id ORDER BY MAX(s.ended_at) DESC
                """, ("$since", from), ("$ids", System.Text.Json.JsonSerializer.Serialize(Active(from).Kept)));

    /// <summary>Source transcripts within three days of Claude Code's cleanup: soon only the archive will have them.</summary>
    public List<Dictionary<string, object?>> Expiring(string baseUrl)
    {
        var cleanup = cfg.GetValue("Archive:CleanupPeriodDays", 30);
        return WithRefs(baseUrl, db.Query("""
                SELECT s.id AS session_id, s.title, p.display_name AS project, f.mtime / 1000.0 AS source_mtime,
                       f.mtime / 1000.0 + $keep AS expected_deletion
                FROM sessions s JOIN files_seen f ON f.path = s.raw_path LEFT JOIN projects p ON p.id = s.project_id
                WHERE s.kind = 'main' AND f.source_deleted_at IS NULL AND f.mtime / 1000.0 < $cut
                ORDER BY f.mtime LIMIT 100
                """, ("$keep", cleanup * 86400.0), ("$cut", Clock() - (cleanup - 3) * 86400.0)));
    }

    /// <summary>Sessions awaiting a reply: unanswered AskUserQuestion calls and unfinished task lists, plus herdr panes that report blocked.</summary>
    public List<Dictionary<string, object?>> Awaiting(string baseUrl)
    {
        var rows = Loops(baseUrl, status: "open", kinds: OpenLoops.AwaitingKinds);
        var have = rows.Select(r => (string)r["session_id"]!).ToHashSet();
        foreach (var p in herdr.Live.Values.Where(p => p.Status == "blocked" && !have.Contains(p.SessionId)))
        {
            var s = db.Session(p.SessionId);
            rows.Add(new Dictionary<string, object?>
            {
                ["session_id"] = p.SessionId, ["kind"] = "blocked", ["text"] = $"herdr reports this pane as blocked ({p.TabLabel})",
                ["title"] = s?["title"], ["project"] = s?["project"], ["created"] = s?["ended_at"], ["source"] = "herdr",
                ["ref"] = Markdown.Ref(baseUrl, p.SessionId),
            });
        }
        return rows.OrderBy(r => r["created"] as double? ?? double.MaxValue).ToList(); // oldest waiting first
    }

    public List<Dictionary<string, object?>> Loops(string baseUrl, string? status = "open", string? project = null,
        IReadOnlyCollection<string>? kinds = null, double? createdSince = null, int limit = 200)
    {
        var rows = db.Query("""
            SELECT l.id, l.session_id, l.source, l.kind, l.text, l.ref_uuid, l.created, l.status, l.resolved_at, l.detected,
                   s.title, s.ended_at, p.display_name AS project
            FROM open_loops l JOIN sessions s ON s.id = l.session_id LEFT JOIN projects p ON p.id = s.project_id
            WHERE ($status IS NULL OR l.status = $status)
              AND ($project IS NULL OR p.display_name = $project OR p.encoded_dir = $project OR p.cwd = $project)
              AND ($kinds IS NULL OR l.kind IN (SELECT value FROM json_each($kinds)))
              AND ($since IS NULL OR l.created >= $since)
            ORDER BY l.created DESC LIMIT $limit
            """, ("$status", status), ("$project", project), ("$kinds", kinds is null ? null : System.Text.Json.JsonSerializer.Serialize(kinds)),
            ("$since", createdSince), ("$limit", Math.Clamp(limit, 1, 1000)));
        foreach (var r in rows) r["ref"] = Markdown.Ref(baseUrl, (string)r["session_id"]!, r["ref_uuid"] as string);
        // Leads first by strength of signal, then newest.
        return rows.OrderBy(r => Array.IndexOf(OpenLoops.Ranked, (string)r["kind"]!) is var i and >= 0 ? i : 99)
            .ThenByDescending(r => r["created"] as double?).ToList();
    }

    /// <summary>The Digest's loops: everything but heuristic question and offer, which are weak leads shown only in Insights.</summary>
    public List<Dictionary<string, object?>> DigestLoops(string baseUrl, double from) =>
        Loops(baseUrl, "open", createdSince: from)
            .Where(l => !(l["source"] as string == "heuristic" && l["kind"] as string is "question" or "offer")).ToList();

    public bool SetLoopStatus(long id, string status)
    {
        if (status is not ("open" or "resolved" or "dismissed")) return false;
        return db.Exec("UPDATE open_loops SET status=$s, resolved_at=CASE WHEN $s='open' THEN NULL ELSE $t END WHERE id=$i",
            ("$s", status), ("$t", Clock()), ("$i", id)) > 0;
    }

    public List<Dictionary<string, object?>> SavedSearches(string baseUrl)
    {
        var rows = db.Query("SELECT id, name, q, project, kind, seen_until, created FROM saved_searches ORDER BY name");
        foreach (var r in rows)
        {
            var f = new SearchFilter { Q = (string)r["q"]!, Project = r["project"] as string, Kind = r["kind"] as string, From = (double)r["seen_until"]!, IncludeSubagents = false, IncludeTools = false, Recent = true, Limit = 3 };
            r["new_matches"] = db.SearchCount(f);
            r["latest"] = Api.WithRefs(baseUrl, db.Search(f));
        }
        return rows;
    }

    public long SaveSearch(string name, string q, string? project, string? kind) =>
        (long)db.Scalar("INSERT INTO saved_searches(name, q, project, kind, seen_until, created) VALUES($n,$q,$p,$k,$t,$t) RETURNING id",
            ("$n", name), ("$q", q), ("$p", string.IsNullOrWhiteSpace(project) ? null : project), ("$k", string.IsNullOrWhiteSpace(kind) ? null : kind),
            ("$t", Clock()))!;

    static List<Dictionary<string, object?>> WithRefs(string baseUrl, List<Dictionary<string, object?>> rows)
    {
        foreach (var r in rows) r["ref"] = Markdown.Ref(baseUrl, (string)r["session_id"]!);
        return rows;
    }
}
