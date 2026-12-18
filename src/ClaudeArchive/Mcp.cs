using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace ClaudeArchive;

/// <summary>
/// MCP tools over the archive. Output is compact text, and every message line carries a ref (a URL that returns markdown)
/// that read_message accepts. All text comes from the index, which is redacted.
/// </summary>
[McpServerToolType]
static class ArchiveTools
{
    public const string Instructions =
        "Local archive of the user's Claude Code sessions (every project, including transcripts Claude Code has already pruned). " +
        "Call get_status first: it says how fresh the archive is and its coverage floor, the oldest date it holds. Sessions older " +
        "than the floor were pruned before the archive existed, so no results there means nothing. search_messages finds where " +
        "something was discussed; read_message opens a hit's ref with the turns around it; read_session reads a whole session " +
        "(condensed by default). Text is redacted: [REDACTED:<kind>] marks a removed credential.";

    const string Fts =
        "FTS5 syntax: words are ANDed; \"exact phrase\"; a OR b; a NOT b; prefix*; NEAR(a b, 5). Case-insensitive and Porter-stemmed " +
        "(rotate matches rotating). Hyphens and dots separate words, so quote file names, flags and ids: \"appsettings.json\", " +
        "\"--no-build\". An invalid query is retried with every word quoted, which loses OR/NOT/NEAR/prefix. ";

    const string RefFormat =
        "A ref is http://localhost:5176/s/<session>/<uuid>: fetch it (or pass it to read_message) for markdown of that message " +
        "with the records around it. Session ids are GUIDs; a subagent's session id is agent-<id> and names its parent. ";

    static string BaseUrl(IConfiguration cfg) => (cfg["Archive:BaseUrl"] ?? "http://localhost:5176").TrimEnd('/');

    internal static string At(object? unix) => Markdown.When(unix is long l ? (double)l : unix);

    static string Clean(object? s, int max = 300) =>
        Markdown.OneLine(((s as string) ?? "").Replace('\u0002', '[').Replace('\u0003', ']'), max);

    static string FloorNote(Db db) => db.Scalar("SELECT MIN(started_at) FROM sessions WHERE kind = 'main'") is double floor
        ? $"NOTE: the archive's oldest session starts {At(floor)}. Sessions Claude Code pruned before the archive existed are not here, " +
          "so no results before that date means nothing."
        : "NOTE: nothing is indexed yet; absence of results means nothing.";

    // ---------------------------------------------------------------- status

    [McpServerTool(Name = "get_status", ReadOnly = true), Description(
        "Call first. How fresh the archive is (last scan, whether one is running, indexing lag), its coverage floor (the oldest " +
        "session it holds), how many sessions exist only in the archive because Claude Code pruned the source, Claude Code's " +
        "cleanupPeriodDays, and recent scan or parse errors.")]
    public static string Status(Db db, Archiver archiver, Indexer indexer, IConfiguration cfg)
    {
        var sb = new StringBuilder();
        var last = db.Query("SELECT started, finished, files, changed, errors FROM scan_runs ORDER BY id DESC LIMIT 1").FirstOrDefault();
        sb.AppendLine($"Last scan: {(last == null ? "never" : $"{At(last["finished"] ?? last["started"])}, {last["changed"]} of {last["files"]} files changed")}");
        sb.AppendLine($"Scanning now: {(archiver.Scanning ? "yes" : "no")}; indexing now: {(indexer.Running ? "yes" : "no")}" +
                      (archiver.LastError is { } e ? $"; last scan error: {e}" : ""));
        var lag = db.Count("SELECT COALESCE(SUM(f.offset - COALESCE(i.offset, 0)), 0) FROM files_seen f LEFT JOIN ingested i ON i.path = f.path WHERE f.path LIKE '%.jsonl'");
        sb.AppendLine($"Not yet indexed: {lag:N0} bytes");
        sb.AppendLine($"Sessions: {db.Count("SELECT COUNT(*) FROM sessions WHERE kind='main'"):N0} main, " +
                      $"{db.Count("SELECT COUNT(*) FROM sessions WHERE kind='subagent'"):N0} subagent; " +
                      $"{db.Count("SELECT COUNT(*) FROM sessions WHERE kind='main' AND source_deleted_at IS NOT NULL"):N0} exist only in the archive");
        sb.AppendLine($"Messages: {db.Count("SELECT COUNT(*) FROM messages"):N0}; history prompts: {db.Count("SELECT COUNT(*) FROM prompts"):N0}");
        sb.AppendLine($"Coverage: {At(db.Scalar("SELECT MIN(started_at) FROM sessions WHERE kind='main'"))} to {At(db.Scalar("SELECT MAX(ended_at) FROM sessions"))}");
        sb.AppendLine($"Claude Code deletes transcripts older than {cfg.GetValue("Archive:CleanupPeriodDays", 30)} days (cleanupPeriodDays); the archive keeps them.");
        var parseErrors = db.Count("SELECT COUNT(*) FROM parse_errors");
        if (parseErrors > 0) sb.AppendLine($"Parse errors: {parseErrors} (see /api/status)");
        var unknown = db.Query("SELECT type FROM record_types WHERE unknown = 1").Select(r => (string)r["type"]!).ToList();
        if (unknown.Count > 0) sb.AppendLine($"Unknown record types (kept in the raw mirror, not indexed): {string.Join(", ", unknown)}");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- search

    [McpServerTool(Name = "search_messages", ReadOnly = true), Description(
        "Full-text search over every archived Claude Code session: the user's prompts, Claude's replies, one line per tool call " +
        "(\"Bash: git status\", \"Edit: src/Foo.cs\"), tool results (first 4 KB), and compaction summaries. Subagent sessions are " +
        "included. Thinking and meta records (command wrappers, system notes) are excluded unless asked for. Each hit: local time, " +
        "project, session title, role and kind, a snippet with [matches], then its ref. " + Fts + RefFormat +
        "Use count_only to size a broad query and group_by_session for one line per session. A NOTE is added on zero hits.")]
    public static string Search(Db db, IConfiguration cfg, LiveSessions live,
        [Description("FTS5 query. Empty lists the newest messages matching the filters.")] string? query = null,
        [Description("Project: its folder name (e.g. my-repo), its full cwd, or Claude Code's encoded folder name.")] string? project = null,
        [Description("Only this session (a subagent's parent includes its subagents).")] string? session = null,
        [Description("From this date, yyyy-MM-dd (local) or ISO.")] string? from = null,
        [Description("Up to and including this date, yyyy-MM-dd (local) or ISO.")] string? to = null,
        [Description("user, assistant or system.")] string? role = null,
        [Description("text, thinking, tool_use, tool_result, image, compact (compaction summary) or compact_boundary.")] string? kind = null,
        [Description("Git branch the session was on.")] string? branch = null,
        [Description("Model id substring, e.g. opus.")] string? model = null,
        [Description("Include meta records (command wrappers, hook output, system notes).")] bool include_meta = false,
        [Description("Include thinking blocks.")] bool include_thinking = false,
        [Description("Include subagent sessions (default true).")] bool include_subagents = true,
        [Description("Only sessions open right now.")] bool live_only = false,
        [Description("Newest first instead of best match first.")] bool newest_first = false,
        [Description("One line per session: its best hit and its hit count.")] bool group_by_session = false,
        [Description("Only the number of hits.")] bool count_only = false,
        [Description("Max results (default 20, max 200).")] int limit = 20,
        [Description("Skip this many results, to page.")] int offset = 0)
    {
        var f = new SearchFilter
        {
            Q = string.IsNullOrWhiteSpace(query) ? null : query, Project = project, Session = session, From = Api.Time(from),
            To = Api.Time(to, endOfDay: true), Role = role, Kind = kind, Branch = branch, Model = model, IncludeMeta = include_meta,
            IncludeThinking = include_thinking, IncludeSubagents = include_subagents, Recent = newest_first,
            SessionIds = live_only ? live.SessionIds : null, Limit = Math.Clamp(limit, 1, 200), Offset = offset,
        };
        if (count_only) return $"{db.SearchCount(f):N0} hits";

        var baseUrl = BaseUrl(cfg);
        var sb = new StringBuilder();
        if (group_by_session)
        {
            var all = db.Search(f with { Limit = 1000, Offset = 0 });
            var groups = all.GroupBy(h => (string)h["session_id"]!).Skip(offset).Take(f.Limit).ToList();
            foreach (var g in groups)
            {
                var h = g.First();
                sb.AppendLine($"{At(h["ts"])} [{h["project"]}] {Clean(h["title"], 100)} ({g.Count()}{(all.Count == 1000 ? "+" : "")} hits)");
                sb.AppendLine($"  best: {h["role"]}/{h["kind"]}: {Clean(h["snippet"])}");
                sb.AppendLine($"  ref: {Markdown.Ref(baseUrl, (string)h["session_id"]!, (string)h["uuid"]!)}");
            }
            if (groups.Count == 0) sb.AppendLine("No messages. " + FloorNote(db));
            return sb.ToString();
        }

        var hits = db.Search(f);
        foreach (var h in hits) AppendHit(sb, baseUrl, h);
        if (hits.Count == 0) sb.AppendLine("No messages. " + FloorNote(db));
        else if (hits.Count == f.Limit) sb.AppendLine($"(more: offset={f.Offset + f.Limit})");
        return sb.ToString();
    }

    static void AppendHit(StringBuilder sb, string baseUrl, Dictionary<string, object?> h)
    {
        var flags = (h["session_kind"] as string == "subagent" ? " (subagent)" : "") + (h["source_deleted_at"] != null ? " (only in archive)" : "")
                    + (h["is_meta"] is 1L ? " (meta)" : "");
        var what = h["kind"] as string == "tool_use" ? "tool" : $"{h["role"]}/{h["kind"]}";
        sb.AppendLine($"{At(h["ts"])} [{h["project"]}] {Clean(h["title"], 80)}{flags} · {what}: {Clean(h["snippet"])}");
        sb.AppendLine($"  ref: {Markdown.Ref(baseUrl, (string)h["session_id"]!, (string)h["uuid"]!)}");
    }

    // ---------------------------------------------------------------- find source

    [McpServerTool(Name = "find_source", ReadOnly = true), Description(
        "Find where a pasted piece of text came from: which session and which message. Paste it as copied, from a terminal or " +
        "after a round trip through Slack: markdown markers, backticks, smart quotes, bullets and line wrapping are ignored. " +
        "Results are ranked by how many distinctive word windows of the paste the message contains; confidence is the share " +
        "of windows found (1.0 = all). The original Claude reply ranks above later prompts that quoted it. " + RefFormat)]
    public static string FindSourceTool(Db db, IConfiguration cfg,
        [Description("The pasted text.")] string text,
        [Description("Max results (default 5, max 50).")] int limit = 5)
    {
        var hits = FindSource.Find(db, text, limit);
        if (hits.Count == 0) return "No source found. " + FloorNote(db);
        var sb = new StringBuilder();
        foreach (var h in hits)
        {
            sb.AppendLine($"{Math.Round(h.Confidence * 100).ToString(System.Globalization.CultureInfo.InvariantCulture)}% ({h.Hits}/{h.Windows} windows) {At(h.Ts)} [{h.Project}] {Clean(h.Title, 80)} · {h.Role}: {Clean(h.Text, 200)}");
            sb.AppendLine($"  ref: {Markdown.Ref(BaseUrl(cfg), h.SessionId, h.Uuid)}");
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------- recent

    [McpServerTool(Name = "recent_activity", ReadOnly = true), Description(
        "What have my sessions been doing? The newest turns across all sessions, newest first. A turn is a prompt the user typed " +
        "and Claude's final text reply (truncated), with the number of tool calls in between; (pending) means Claude is still " +
        "working or has not replied, (interrupted) means the user moved on before a reply. " + RefFormat)]
    public static string RecentActivity(Db db, IConfiguration cfg, LiveSessions live,
        [Description("today, 24h, 7d, a number of hours like 3h, or a date (yyyy-MM-dd). Default 24h.")] string since = "24h",
        [Description("Project folder name, full cwd, or encoded folder name.")] string? project = null,
        [Description("FTS5 query over prompts and replies.")] string? query = null,
        [Description("Only sessions open right now.")] bool live_only = false,
        [Description("Only each session's latest turn: an overview of what every session is doing.")] bool latest_per_session = false,
        [Description("Include subagent sessions.")] bool include_subagents = false,
        [Description("Max turns (default 20, max 100).")] int limit = 20)
    {
        var liveIds = live.SessionIds.ToHashSet();
        var rows = db.Recent(new RecentFilter
        {
            Q = string.IsNullOrWhiteSpace(query) ? null : query, Project = project, Since = Api.Since(since),
            SessionIds = live_only ? liveIds : null, LatestPerSession = latest_per_session, IncludeSubagents = include_subagents,
            Limit = Math.Clamp(limit, 1, 100),
        });
        var sb = new StringBuilder();
        foreach (var t in rows)
        {
            var sid = (string)t["session_id"]!;
            var flags = (liveIds.Contains(sid) ? " (live)" : "") + ((string)t["ended"]! is "reply" ? "" : $" ({t["ended"]})");
            sb.AppendLine($"{At(t["prompt_ts"])} [{t["project"]}] {Clean(t["title"], 80)}{flags}");
            sb.AppendLine($"  prompt: {Clean(t["prompt_text"], 400)}");
            if (t["reply_text"] is string reply) sb.AppendLine($"  reply ({t["tool_calls"]} tool calls): {Clean(reply, 600)}");
            else sb.AppendLine($"  no reply yet ({t["tool_calls"]} tool calls)");
            sb.AppendLine($"  ref: {Markdown.Ref(BaseUrl(cfg), sid, (string)(t["reply_uuid"] ?? t["prompt_uuid"])!)}");
        }
        return sb.Length == 0 ? $"No turns since {since}." : sb.ToString();
    }

    // ---------------------------------------------------------------- digest and open loops

    [McpServerTool(Name = "get_digest", ReadOnly = true), Description(
        "What changed since a time (default: when the user last marked the dashboard's Digest seen, else 7 days ago): sessions " +
        "awaiting a reply (unanswered AskUserQuestion calls, unfinished task lists, herdr panes reporting blocked), open loops " +
        "found since, saved searches with new matches, activity per project, and transcripts Claude Code will delete soon. " +
        "Read-only: it never marks anything seen. Open loops are heuristic leads, not facts. " + RefFormat)]
    public static string GetDigest(Digest digest, IConfiguration cfg,
        [Description("today, 24h, 7d, a number of hours like 6h, or a date (yyyy-MM-dd). Default: the last-seen marker.")] string? since = null)
    {
        var baseUrl = BaseUrl(cfg);
        var from = Api.Since(since) ?? digest.Seen;
        var sb = new StringBuilder($"Since {At(from)}\n\n## Sessions awaiting a reply\n");
        AppendLoops(sb, digest.Awaiting(baseUrl));
        sb.Append("\n## Possible open loops found since then\n");
        AppendLoops(sb, digest.DigestLoops(baseUrl, from));
        sb.Append("\n## Saved searches\n");
        var saved = digest.SavedSearches(baseUrl);
        foreach (var s in saved) sb.AppendLine($"{s["name"]} ({s["q"]}): {s["new_matches"]} new");
        if (saved.Count == 0) sb.AppendLine("None saved.");
        sb.Append("\n## Activity per project\n");
        foreach (var a in digest.Activity(from))
            sb.AppendLine($"{a["project"]}: {a["sessions_touched"]} sessions touched, {a["sessions_started"]} started, {a["turns"]} turns");
        if (digest.Active(from).Hidden is var hidden and > 0)
            sb.AppendLine($"Not listed: {hidden} headless (claude -p, SDK) or temporary-folder sessions.");
        var expiring = digest.Expiring(baseUrl);
        if (expiring.Count > 0) sb.Append($"\n## Soon only in the archive\n{expiring.Count} transcripts are within 3 days of Claude Code's cleanup.\n");
        return sb.ToString();
    }

    [McpServerTool(Name = "list_open_loops", ReadOnly = true), Description(
        "Possible open loops: things a session left unfinished. Heuristic leads ranked by signal strength: unanswered_question " +
        "(an AskUserQuestion with no answer), todo (a task list with incomplete items), interrupted (stopped before Claude " +
        "finished and idle since), then question and offer (Claude's final reply ended with a question or an offer). A new " +
        "prompt in a session resolves its earlier loops. Each item has its session and message ref. " + RefFormat)]
    public static string ListOpenLoops(Digest digest, IConfiguration cfg,
        [Description("open (default), resolved, dismissed or all.")] string status = "open",
        [Description("Project folder name, full cwd, or encoded folder name.")] string? project = null,
        [Description("Comma-separated kinds, e.g. unanswered_question,todo.")] string? kind = null,
        [Description("Max items (default 50).")] int limit = 50)
    {
        var rows = digest.Loops(BaseUrl(cfg), status == "all" ? null : status, project, kind?.Split(','), null, Math.Clamp(limit, 1, 500));
        var sb = new StringBuilder();
        AppendLoops(sb, rows);
        return sb.ToString();
    }

    static void AppendLoops(StringBuilder sb, List<Dictionary<string, object?>> rows)
    {
        foreach (var l in rows)
        {
            sb.AppendLine($"{At(l["created"])} [{l["project"]}] {Clean(l["title"], 80)} · possible {l["kind"]}{(l["status"] is string st && st != "open" ? $" ({st})" : "")}: {Clean(l["text"], 300)}");
            sb.AppendLine($"  ref: {l["ref"]}");
        }
        if (rows.Count == 0) sb.AppendLine("None.");
    }

    // ---------------------------------------------------------------- local AI

    [McpServerTool(Name = "get_session_summary", ReadOnly = true), Description(
        "A session's summary written by a local model: title, one line, 2-4 sentences, outcome (done, in_progress, abandoned, " +
        "unclear), decisions, open loops and artifacts (repos, files, PRs, tickets). Summaries are made once a session has " +
        "been idle 30 minutes; 'stale' means messages arrived after it was written. Read-only: it never runs the model. " + RefFormat)]
    public static string GetSessionSummary(Db db, Summaries summaries, LocalLlm llm, IConfiguration cfg,
        [Description("Session id, or a ref like http://localhost:5176/s/<session>.")] string session)
    {
        if (ParseRef(session).Session is not { } id || db.Session(id) is not { } s) return $"No session {session}.";
        var link = Markdown.Ref(BaseUrl(cfg), id);
        if (summaries.Get(id) is not { } row)
            return $"No summary of {id} yet." + (llm.LastError is { } e ? $" Local model: {e}" : "") + $"\nref: {link}";
        var j = JsonNode.Parse((string)row["json"]!)!;
        var sb = new StringBuilder($"# {j["title"]}\n{s["project"]} · {At(s["started_at"])} to {At(s["ended_at"])} · outcome: {j["outcome"]}");
        if (summaries.Stale(id, (string)row["through_uuid"]!)) sb.Append(" · stale (newer messages since)");
        sb.Append($"\n\n{j["summary"]}\n");
        void List(string title, IEnumerable<string> items)
        {
            var l = items.ToList();
            if (l.Count == 0) return;
            sb.Append($"\n{title}:\n");
            foreach (var i in l) sb.AppendLine($"- {i}");
        }
        List("Decisions", (j["decisions"] as JsonArray ?? []).Select(d => d!.ToString()));
        List("Open loops", (j["open_loops"] as JsonArray ?? []).Select(o => $"{o?["kind"]}: {o?["text"]}"));
        var a = j["artifacts"];
        List("Artifacts", new[] { "repos", "files", "prs", "tickets" }.SelectMany(k => (a?[k] as JsonArray ?? []).Select(v => $"{k}: {v}")));
        sb.Append($"\nSummarised by {row["model"]} at {At(row["created"])}.\nref: {link}\n");
        return sb.ToString();
    }

    [McpServerTool(Name = "get_insights", ReadOnly = true), Description(
        "The week in review, written by a local model from session summaries: themes, decisions across sessions (newest " +
        "first) and the most interesting findings, each with the sessions it came from. Rebuilt daily. Also counts open " +
        "loops; list them with list_open_loops. Read-only. " + RefFormat)]
    public static string GetInsights(Insights insights, Digest digest, LocalLlm llm, IConfiguration cfg)
    {
        var data = insights.Read(BaseUrl(cfg));
        var sb = new StringBuilder();
        if (data.Items.Count == 0)
            sb.AppendLine("No insights yet." + ((insights.LastError ?? llm.LastError) is { } e ? $" {e}" : ""));
        else sb.AppendLine($"Built {At(data.Created)} by {data.Model}.");
        foreach (var (kind, title) in new[] { ("themes", "Themes"), ("decisions", "Decisions"), ("interesting", "Most interesting") })
        {
            if (!data.Items.TryGetValue(kind, out var items) || items.Count == 0) continue;
            sb.Append($"\n## {title}\n");
            foreach (var item in items)
            {
                sb.AppendLine($"- {item.Title}: {item.Summary}");
                foreach (var r in item.Refs) sb.AppendLine($"  ref: {r.Ref}");
            }
        }
        var open = digest.Loops(BaseUrl(cfg), "open", limit: 1000);
        sb.Append($"\n{open.Count} possible open loops ({string.Join(", ", open.GroupBy(l => (string)l["kind"]!).Select(g => $"{g.Count()} {g.Key}"))}).\n");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- locate

    [McpServerTool(Name = "locate_session", ReadOnly = true), Description(
        "Where is a session now? If it is open in herdr: its workspace, tab, pane and status (idle, working, blocked, done). " +
        "If it runs in another terminal, says so. Otherwise: the command that resumes it, and whether Claude Code has already " +
        "deleted the transcript (then the dashboard's Open in herdr, or Copy resume command, puts it back first). Never launches anything.")]
    public static string LocateSession(Db db, Herdr herdr, LiveSessions live, IConfiguration cfg,
        [Description("Session id, or a session or message ref.")] string session)
    {
        var (id, _) = ParseRef(session);
        if (id == null || db.Session(id) is not { } s) return $"No archived session {session}.";
        var sb = new StringBuilder($"{Clean(s["title"], 120)} [{s["project"]}] · last activity {At(s["ended_at"])}\n");
        if (live.Pane(id) is { } p)
            return sb.Append($"Open in herdr: workspace {p.WorkspaceLabel ?? p.WorkspaceId}, tab {p.TabLabel ?? p.TabId}, pane {p.PaneId}, status {p.Status}.").ToString();
        if (live.SessionIds.Contains(id))
            return sb.Append("Running in a terminal outside herdr (a live Claude Code process has it). Do not resume it a second time.").ToString();
        if (s["kind"] as string != "main")
            return sb.Append($"A subagent session; it cannot be resumed on its own. Its parent is {s["parent_session_id"]}.").ToString();
        var cwd = herdr.ResumeDir(id);
        sb.Append($"Not open. Resume it with: {Herdr.ResumeCommand(cwd ?? "?", id)}");
        if (cwd != null && !Directory.Exists(cwd)) sb.Append($"\nWarning: that directory no longer exists.");
        if (s["source_deleted_at"] != null)
            sb.Append("\nClaude Code has deleted this transcript; use the dashboard's Open in herdr or Copy resume command, which restores it first.");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- browse

    [McpServerTool(Name = "list_sessions", ReadOnly = true), Description(
        "Archived sessions, newest first: time span, project, branch, title (custom title, then Claude's AI title, then the first " +
        "prompt), prompt count, flags, and the session ref. Use it to find a session by title, project or date; use search_messages " +
        "to find one by what was said in it.")]
    public static string ListSessions(Db db, IConfiguration cfg, LiveSessions live,
        [Description("Project: folder name, full cwd, or encoded folder name.")] string? project = null,
        [Description("Sessions active on or after this date (yyyy-MM-dd).")] string? from = null,
        [Description("Sessions active on or before this date (yyyy-MM-dd).")] string? to = null,
        [Description("Substring of the title or first prompt, or a session id.")] string? query = null,
        [Description("Git branch.")] string? branch = null,
        [Description("main (default), subagent or all.")] string kind = "main",
        [Description("Only sessions open right now.")] bool live_only = false,
        [Description("Max results (default 30, max 200).")] int limit = 30,
        [Description("Skip this many, to page.")] int offset = 0)
    {
        var liveIds = live.SessionIds;
        var rows = db.Sessions(project, Api.Time(from), Api.Time(to, true), query, kind == "all" ? null : kind, null, branch,
            live_only ? liveIds : null, Math.Clamp(limit, 1, 200), offset);
        var sb = new StringBuilder();
        foreach (var s in rows)
        {
            var id = (string)s["id"]!;
            var flags = (liveIds.Contains(id) ? " (live)" : "") + (s["source_deleted_at"] != null ? " (only in archive)" : "")
                        + (s["kind"] as string == "subagent" ? $" (subagent of {s["parent_session_id"]})" : "");
            sb.AppendLine($"{At(s["started_at"])} to {At(s["ended_at"])} [{s["project"]}{(s["git_branch"] is string b ? $" @{b}" : "")}] " +
                          $"{Clean(s["title"], 120)} ({s["prompt_count"]} prompts){flags}");
            if (s["summary"] is string summary) sb.AppendLine($"  summary: {Clean(summary, 300)}");
            sb.AppendLine($"  ref: {Markdown.Ref(BaseUrl(cfg), id)}");
        }
        if (rows.Count == 0) sb.AppendLine("No sessions. " + FloorNote(db));
        return sb.ToString();
    }

    [McpServerTool(Name = "list_projects", ReadOnly = true), Description(
        "Projects (one per working directory) with their session count, last activity, and how many sessions exist only in the archive.")]
    public static string ListProjects(Db db)
    {
        var sb = new StringBuilder();
        foreach (var p in db.Projects())
            sb.AppendLine($"{p["display_name"]}: {p["sessions"]} sessions, last {At(p["last_activity"])}" +
                          (p["only_in_archive"] is long n && n > 0 ? $", {n} only in archive" : "") + $" · cwd {p["cwd"] ?? "?"}");
        return sb.Length == 0 ? "No projects yet." : sb.ToString();
    }

    // ---------------------------------------------------------------- read

    [McpServerTool(Name = "read_session", ReadOnly = true), Description(
        "Read a session as markdown, paged. Condensed by default: the user's prompts, Claude's replies, and one line per tool call; " +
        "tool results, thinking and meta records are left out because full transcripts flood the context. Pass full=true for " +
        "everything. Every message carries its ref. " + RefFormat)]
    public static string ReadSession(Db db, Markdown md, IConfiguration cfg,
        [Description("Session id, or a session or message ref.")] string session,
        [Description("Include tool results, thinking and meta.")] bool full = false,
        [Description("First record to show (0-based), to page.")] int offset = 0,
        [Description("Records per page (default 150, max 1000).")] int limit = 150)
    {
        var (id, _) = ParseRef(session);
        if (id == null) return $"Not a session id or ref: {session}";
        return md.SessionView(BaseUrl(cfg), id, Math.Max(0, offset), Math.Clamp(limit, 1, 1000), !full)
               ?? $"No archived session {id}. " + FloorNote(db);
    }

    [McpServerTool(Name = "read_message", ReadOnly = true), Description(
        "Open one message by its ref, with the records before and after it (the target is marked ►). Condensed like read_session " +
        "unless full=true. " + RefFormat)]
    public static string ReadMessage(Db db, Markdown md, IConfiguration cfg,
        [Description("The message ref, or <session>/<uuid>.")] string @ref,
        [Description("Records to show either side (default 8, max 200).")] int context = 8,
        [Description("Include tool results, thinking and meta.")] bool full = false)
    {
        var (id, uuid) = ParseRef(@ref);
        if (id == null || uuid == null) return $"Not a message ref: {@ref}. Expected .../s/<session>/<uuid>.";
        var holder = db.OffsetOf(id, uuid) != null ? id : db.SessionOfMessage(uuid);
        return (holder == null ? null : md.MessageView(BaseUrl(cfg), holder, uuid, Math.Clamp(context, 0, 200), !full))
               ?? $"No archived message {id}/{uuid}.";
    }

    /// <summary>Accepts a bare id, "session/uuid", or any URL ending in /s/session[/uuid].</summary>
    internal static (string? Session, string? Uuid) ParseRef(string s)
    {
        s = s.Trim();
        var q = s.IndexOfAny(['?', '#']);
        if (q >= 0) s = s[..q];
        var i = s.IndexOf("/s/", StringComparison.Ordinal);
        if (i >= 0) s = s[(i + 3)..];
        var parts = s.Trim('/').Split('/');
        if (parts.Length is < 1 or > 2 || !Api.ValidSessionId(parts[0])) return (null, null);
        return (parts[0], parts.Length == 2 && parts[1].Length is > 0 and <= 100 ? parts[1] : null);
    }

    [McpServerTool(Name = "search_prompts", ReadOnly = true), Description(
        "Search the prompts the user typed, from Claude Code's prompt history (history.jsonl). It covers prompts whose transcript " +
        "was pruned before the archive existed, so it can reach further back than search_messages. Each line: time, project, the " +
        "prompt, and a session ref when the transcript is archived. " + Fts)]
    public static string SearchPrompts(Db db, IConfiguration cfg,
        [Description("FTS5 query. Empty lists the newest prompts.")] string? query = null,
        [Description("Project folder name or full path.")] string? project = null,
        [Description("Max results (default 30, max 200).")] int limit = 30)
    {
        var sb = new StringBuilder();
        foreach (var p in db.Prompts(string.IsNullOrWhiteSpace(query) ? null : query, project, Math.Clamp(limit, 1, 200)))
        {
            var proj = p["project"] is string path ? Indexer.DisplayName("", path) : "?";
            sb.AppendLine($"{At(p["ts"])} [{proj}] {Clean(p["text"], 400)}");
            if (p["session_id"] is string sid && p["archived"] is long n && n > 0) sb.AppendLine($"  ref: {Markdown.Ref(BaseUrl(cfg), sid)}");
        }
        return sb.Length == 0 ? "No prompts." : sb.ToString();
    }
}
