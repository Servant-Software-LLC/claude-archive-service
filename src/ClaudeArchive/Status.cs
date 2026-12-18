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
    public static object Build(ArchivePaths paths, Db db, Archiver archiver, IConfiguration config)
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
        };
    }

    static string MainTranscript(string select) =>
        $"SELECT {select} FROM files_seen WHERE path LIKE 'projects/%/%.jsonl' AND path NOT LIKE 'projects/%/%/%'";
}
