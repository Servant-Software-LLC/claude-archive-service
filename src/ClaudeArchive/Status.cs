using System.Text.Json;

namespace ClaudeArchive;

static class Security
{
    /// <summary>A state-changing request is allowed with no Origin (curl, MCP clients) or a localhost one.</summary>
    public static bool OriginAllowed(HttpRequest req) =>
        req.Headers.Origin is not [{ } origin]
        || Uri.TryCreate(origin, UriKind.Absolute, out var o) && o.Host is "localhost" or "127.0.0.1" or "[::1]";
}

static class Status
{
    public static object Build(ArchivePaths paths, Db db, Archiver archiver, Indexer indexer, Herdr herdr, LocalLlm llm, IConfiguration config)
    {
        var lastRun = db.Query("SELECT started, finished, files, changed, appended, rewritten, deleted, mirror_bytes, errors FROM scan_runs ORDER BY id DESC LIMIT 1").FirstOrDefault();
        if (lastRun?["errors"] is string e) lastRun["errors"] = JsonSerializer.Deserialize<List<string>>(e);
        var cleanup = config.GetValue("Archive:CleanupPeriodDays", 30);
        return new
        {
            contract_version = ArchivePaths.ContractVersion,
            claude_root = paths.ClaudeRoot,
            data_dir = paths.DataDir,
            scanning = archiver.Scanning,
            scan_error = archiver.LastError,
            last_scan = lastRun,
            files_tracked = db.Count("SELECT COUNT(*) FROM files_seen"),
            // Main transcripts only: projects/<dir>/<session>.jsonl
            sessions_archived = db.Count(MainTranscript("COUNT(*)")),
            sessions_only_in_archive = db.Count(MainTranscript("COUNT(*)") + " AND source_deleted_at IS NOT NULL"),
            // The oldest session activity the archive holds (mtime of the oldest main transcript).
            coverage_floor = db.Scalar(MainTranscript("MIN(mtime)")) is long ms
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : (DateTime?)null,
            cleanup_period_days = cleanup,
            herdr = new { enabled = herdr.Enabled, live_panes = herdr.Live.Count, unmapped_panes = herdr.UnmappedPanes, last_poll = herdr.LastPoll, error = herdr.LastError },
            llm = llm.State,
            summaries = db.Count("SELECT COUNT(*) FROM session_summaries"),
            indexing = indexer.Running,
            reindexing = archiver.Reindexing,
            index = new
            {
                sessions = db.Count("SELECT COUNT(*) FROM sessions WHERE kind='main'"),
                subagents = db.Count("SELECT COUNT(*) FROM sessions WHERE kind='subagent'"),
                messages = db.Count("SELECT COUNT(*) FROM messages"),
                prompts = db.Count("SELECT COUNT(*) FROM prompts"),
                // Mirrored JSONL bytes not yet indexed (should be 0 a moment after a scan).
                lag_bytes = db.Count("SELECT COALESCE(SUM(f.offset - COALESCE(i.offset, 0)), 0) FROM files_seen f LEFT JOIN ingested i ON i.path = f.path WHERE f.path LIKE '%.jsonl'"),
                prompts_without_transcript = db.Count("SELECT COUNT(DISTINCT session_id) FROM prompts WHERE session_id IS NOT NULL AND session_id NOT IN (SELECT id FROM sessions)"),
            },
            parse_errors = db.Query("SELECT path, offset, error, created FROM parse_errors ORDER BY id DESC LIMIT 20"),
            parse_error_count = db.Count("SELECT COUNT(*) FROM parse_errors"),
            unknown_record_types = db.Query("SELECT type, count, last_version FROM record_types WHERE unknown = 1 ORDER BY count DESC"),
            claude_code_versions = db.Query("SELECT cc_version AS version, COUNT(*) AS sessions, MAX(ended_at) AS last_seen FROM sessions WHERE cc_version IS NOT NULL GROUP BY cc_version ORDER BY last_seen DESC LIMIT 10"),
        };
    }

    static string MainTranscript(string select) =>
        $"SELECT {select} FROM files_seen WHERE path LIKE 'projects/%/%.jsonl' AND path NOT LIKE 'projects/%/%/%'";
}
