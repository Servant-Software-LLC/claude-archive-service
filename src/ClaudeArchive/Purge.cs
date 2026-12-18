using System.Globalization;

namespace ClaudeArchive;

sealed record PurgeRequest(string? Session, string? Project, int? OlderThanDays);

sealed record PurgeResult(int Files, List<string> Sessions);

/// <summary>
/// The only way anything leaves the archive. <c>claude purge</c> and the 30-day sweep remove source files; the archive
/// keeps them by design, so deleting from the archive is its own, explicit act. Purged paths are remembered and not
/// mirrored again unless the source changes afterwards (new activity in that session).
/// </summary>
sealed class Purger(ArchivePaths paths, Db db, Mirror mirror)
{
    /// <summary>Hooks for later phases: delete index rows for a purged session.</summary>
    public event Action<string>? SessionPurged;

    public PurgeResult Run(PurgeRequest req) => mirror.Exclusive(() => RunLocked(req));

    PurgeResult RunLocked(PurgeRequest req)
    {
        var targets = new List<string>(); // paths relative to the Claude root (and the mirror)
        var sessions = new List<string>();
        var projectsDir = Path.Combine(paths.RawDir, "projects");

        if (req.Session is { } sid)
        {
            if (!Guid.TryParse(sid, out _)) throw new ArgumentException("session must be a session id (a GUID)");
            foreach (var dir in Dirs(projectsDir))
                if (File.Exists(Path.Combine(dir, sid + ".jsonl")) || Directory.Exists(Path.Combine(dir, sid)))
                {
                    targets.AddRange(SessionFiles(dir, sid));
                    sessions.Add(sid);
                }
        }
        else if (req.Project is { } project)
        {
            if (project.Contains('/') || project.Contains('\\') || project is "." or "..")
                throw new ArgumentException("project must be an encoded project folder name, e.g. -Users-me-repo");
            var dir = Path.Combine(projectsDir, project);
            if (Directory.Exists(dir))
            {
                targets.AddRange(AllFiles(dir));
                sessions.AddRange(Directory.EnumerateFiles(dir, "*.jsonl").Select(f => Path.GetFileNameWithoutExtension(f)).Where(IsGuid));
            }
        }
        else if (req.OlderThanDays is { } days && days > 0)
        {
            var cutoff = DateTime.UtcNow.AddDays(-days);
            foreach (var dir in Dirs(projectsDir))
                foreach (var f in Directory.EnumerateFiles(dir, "*.jsonl"))
                {
                    var id = Path.GetFileNameWithoutExtension(f);
                    if (IsGuid(id) && File.GetLastWriteTimeUtc(f) < cutoff)
                    {
                        targets.AddRange(SessionFiles(dir, id));
                        sessions.Add(id);
                    }
                }
        }
        else throw new ArgumentException("give a session, a project or older_than_days");

        if (targets.Count == 0) return new PurgeResult(0, []);

        var now = Db.Now();
        var rels = targets.Select(t => Path.GetRelativePath(paths.RawDir, t).Replace('\\', '/')).ToList();
        db.InTransaction((c, tx) =>
        {
            foreach (var rel in rels)
            {
                using var a = Db.Cmd(c, "INSERT INTO purged(path, purged_at) VALUES($p,$t) ON CONFLICT(path) DO UPDATE SET purged_at=$t", [("$p", rel), ("$t", now)], tx);
                a.ExecuteNonQuery();
                using var b = Db.Cmd(c, "DELETE FROM files_seen WHERE path=$p", [("$p", rel)], tx);
                b.ExecuteNonQuery();
            }
        });
        foreach (var t in targets) File.Delete(t);
        foreach (var id in sessions.Distinct()) SessionPurged?.Invoke(id);
        RemoveEmptyDirs(projectsDir);

        var stamp = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        File.AppendAllLines(paths.PurgeLog, rels.Select(r => $"{stamp}\tpurged\t{r}"));
        return new PurgeResult(targets.Count, sessions.Distinct().ToList());
    }

    static bool IsGuid(string s) => Guid.TryParse(s, out _);

    static IEnumerable<string> Dirs(string projectsDir) =>
        Directory.Exists(projectsDir) ? Directory.EnumerateDirectories(projectsDir) : [];

    static IEnumerable<string> AllFiles(string dir) =>
        Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 });

    /// <summary>The session's transcript, its superseded copies, and its folder (subagents, tool-results).</summary>
    static IEnumerable<string> SessionFiles(string dir, string sid)
    {
        foreach (var f in Directory.EnumerateFiles(dir, sid + ".jsonl*")) yield return f;
        var sub = Path.Combine(dir, sid);
        if (Directory.Exists(sub)) foreach (var f in AllFiles(sub)) yield return f;
    }

    static void RemoveEmptyDirs(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var d in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d);
    }
}
