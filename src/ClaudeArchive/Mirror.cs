using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace ClaudeArchive;

/// <summary>A JSONL file that gained bytes in the mirror during a scan. Ingest reads from <see cref="From"/>.</summary>
sealed record MirrorChange(string Rel, long From, long To, bool Rewritten);

sealed record ScanResult(DateTimeOffset Started, DateTimeOffset Finished, int Files, int Changed, int Appended,
    int Rewritten, int Deleted, long MirrorBytes, List<string> Errors, List<MirrorChange> Changes);

/// <summary>
/// Copies Claude Code's files into data/raw/ with the same relative layout, and never deletes from it.
/// The mirror is a public contract (see README, "Reading the raw mirror"):
/// <list type="bullet">
/// <item>JSONL files only ever gain whole lines. A final line without a newline is copied only once the source has
/// been quiet for <c>StaleTail</c> (a file Claude Code abandoned mid-line).</item>
/// <item>A source that was rewritten (shrank, or its first bytes changed) keeps the previous mirror copy as
/// <c>&lt;name&gt;.superseded-&lt;utc&gt;</c>; the new content is written to a temp name and renamed into place.</item>
/// <item>Other files (subagent .meta.json, tool-results, memory) are replaced atomically when they change.</item>
/// </list>
/// </summary>
sealed class Mirror(ArchivePaths paths, Db db, TimeSpan staleTail, ILogger? log = null)
{
    const int HeadBytes = 4096;
    readonly Lock _lock = new();

    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    sealed class FileState
    {
        public required string Path;
        public long Size, Mtime, Offset, Rewrites;
        public string? HeadHash;
        public double FirstSeen, Updated;
        public double? DeletedAt;
        public bool Dirty;
    }

    /// <summary>Every source file the archive copies: everything under projects/, plus history.jsonl.</summary>
    public IEnumerable<string> SourceFiles()
    {
        var projects = Path.Combine(paths.ClaudeRoot, "projects");
        if (Directory.Exists(projects))
        {
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint,
            };
            foreach (var f in Directory.EnumerateFiles(projects, "*", opts)) yield return f;
        }
        var history = Path.Combine(paths.ClaudeRoot, "history.jsonl");
        if (File.Exists(history)) yield return history;
    }

    /// <summary>Credentials and our own temp files are never copied.</summary>
    static bool Excluded(string rel)
    {
        var name = System.IO.Path.GetFileName(rel);
        return name.EndsWith(".key", StringComparison.Ordinal) || name.EndsWith(".tmp", StringComparison.Ordinal) && name.StartsWith('.');
    }

    public ScanResult Scan(CancellationToken ct = default)
    {
        lock (_lock) return ScanLocked(ct);
    }

    /// <summary>Run something no scan may overlap (purge, restore).</summary>
    public T Exclusive<T>(Func<T> work)
    {
        lock (_lock) return work();
    }

    ScanResult ScanLocked(CancellationToken ct)
    {
        var started = Clock();
        var states = LoadStates();
        var purged = db.Query("SELECT path, purged_at FROM purged").ToDictionary(r => (string)r["path"]!, r => (double)r["purged_at"]!);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var errors = new List<string>();
        var changes = new List<MirrorChange>();
        int files = 0, changed = 0, appended = 0, rewritten = 0;

        foreach (var full in SourceFiles())
        {
            ct.ThrowIfCancellationRequested();
            var rel = paths.Rel(full);
            if (Excluded(rel)) continue;
            seen.Add(rel);
            files++;
            try
            {
                states.TryGetValue(rel, out var state);
                var outcome = Sync(rel, state, purged.TryGetValue(rel, out var p) ? p : null);
                if (outcome is not { } o) continue;
                states[rel] = o.State;
                if (o.Change is { } c)
                {
                    changes.Add(c);
                    changed++;
                    if (c.Rewritten) rewritten++; else appended++;
                }
                else if (o.State.Dirty && o.Copied) changed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{rel}: {e.Message}");
            }
        }

        var now = Db.Now();
        var deleted = 0;
        foreach (var s in states.Values.Where(s => s.DeletedAt == null && !seen.Contains(s.Path)))
        {
            s.DeletedAt = now;
            s.Dirty = true;
            deleted++;
        }

        Save(states.Values.Where(s => s.Dirty));
        var mirrorBytes = MirrorBytes();
        var finished = Clock();
        WriteManifest(finished, states.Count);
        db.Exec("""
            INSERT INTO scan_runs(started, finished, files, changed, appended, rewritten, deleted, mirror_bytes, errors)
            VALUES($s,$f,$n,$c,$a,$r,$d,$b,$e)
            """, ("$s", started.ToUnixTimeMilliseconds() / 1000.0), ("$f", finished.ToUnixTimeMilliseconds() / 1000.0),
            ("$n", files), ("$c", changed), ("$a", appended), ("$r", rewritten), ("$d", deleted), ("$b", mirrorBytes),
            ("$e", errors.Count > 0 ? JsonSerializer.Serialize(errors.Take(100)) : null));
        if (changed + deleted > 0 || errors.Count > 0)
            log?.LogInformation("Scan: {Files} files, {Changed} changed ({Appended} appended, {Rewritten} rewritten), {Deleted} gone from source, {Errors} errors",
                files, changed, appended, rewritten, deleted, errors.Count);
        return new ScanResult(started, finished, files, changed, appended, rewritten, deleted, mirrorBytes, errors, changes);
    }

    sealed record Outcome(FileState State, MirrorChange? Change, bool Copied);

    Outcome? Sync(string rel, FileState? state, double? purgedAt)
    {
        var src = paths.Source(rel);
        var dst = paths.Mirror(rel);
        var fi = new FileInfo(src);
        if (!fi.Exists) return null;
        var size = fi.Length;
        var mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();

        // Deliberately purged and untouched since: leave it out of the archive.
        if (purgedAt is { } pa && mtime / 1000.0 <= pa) return null;

        var jsonl = rel.EndsWith(".jsonl", StringComparison.Ordinal);
        var mirrorFile = new FileInfo(dst);
        var mirrorLen = mirrorFile.Exists ? mirrorFile.Length : -1;
        var now = Db.Now();
        state ??= new FileState { Path = rel, FirstSeen = now, Offset = 0, Dirty = true };

        if (state.DeletedAt != null) { state.DeletedAt = null; state.Dirty = true; }

        var unchanged = mirrorLen >= 0 && state.Size == size && state.Mtime == mtime && mirrorLen == state.Offset
                        && (!jsonl || state.Offset == size);
        if (unchanged) return new Outcome(state, null, false);

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dst)!);
        state.Dirty = true;
        state.Updated = now;
        state.Mtime = mtime;

        if (!jsonl)
        {
            var copy = mirrorLen != size || state.Size != size || state.HeadHash == null || !SameContent(src, dst, size);
            if (copy)
            {
                var tmp = TempName(dst);
                File.Copy(src, tmp, overwrite: true);
                File.SetLastWriteTimeUtc(tmp, fi.LastWriteTimeUtc);
                File.Move(tmp, dst, overwrite: true);
            }
            state.Size = new FileInfo(dst).Length;
            state.Offset = state.Size;
            state.HeadHash = HeadHash(dst, state.Offset);
            return new Outcome(state, null, copy);
        }

        using var s = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = s.Length;
        var have = Math.Max(mirrorLen, 0);
        var rewritten = have > 0 && (have > length || !SamePrefix(s, dst, Math.Min(HeadBytes, have)));
        var from = rewritten ? 0 : have;

        var bytes = ReadRange(s, from, length - from);
        var cut = Array.LastIndexOf(bytes, (byte)'\n') + 1;
        // A tail with no newline is a line still being written, unless the file has gone quiet.
        if (cut < bytes.Length && Clock() - DateTimeOffset.FromUnixTimeMilliseconds(mtime) >= staleTail) cut = bytes.Length;

        if (rewritten)
        {
            Supersede(dst);
            WriteAtomic(dst, bytes.AsSpan(0, cut));
            state.Rewrites++;
        }
        else if (cut > 0 || mirrorLen < 0)
        {
            using var o = new FileStream(dst, FileMode.Append, FileAccess.Write, FileShare.Read);
            o.Write(bytes, 0, cut);
            o.Flush(flushToDisk: true);
        }

        // Keep the source's modification time, so a reader of the mirror sees the same "last activity" as the source.
        if (File.Exists(dst)) File.SetLastWriteTimeUtc(dst, fi.LastWriteTimeUtc);
        var prev = rewritten ? 0 : have;
        state.Offset = from + cut;
        state.Size = length;
        if (rewritten || prev < HeadBytes) state.HeadHash = HeadHash(dst, state.Offset);
        var change = rewritten || state.Offset > prev ? new MirrorChange(rel, rewritten ? 0 : prev, state.Offset, rewritten) : null;
        return new Outcome(state, change, change != null);
    }

    static byte[] ReadRange(FileStream s, long from, long count)
    {
        if (count <= 0) return [];
        var buf = new byte[count];
        s.Seek(from, SeekOrigin.Begin);
        var read = 0;
        while (read < count)
        {
            var n = s.Read(buf, read, (int)Math.Min(count - read, 1 << 20));
            if (n == 0) break;
            read += n;
        }
        return read == count ? buf : buf[..read];
    }

    static bool SamePrefix(FileStream src, string dst, long n)
    {
        if (n <= 0) return true;
        var a = ReadRange(src, 0, n);
        using var d = new FileStream(dst, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var b = ReadRange(d, 0, n);
        return a.AsSpan().SequenceEqual(b);
    }

    static bool SameContent(string src, string dst, long size)
    {
        if (!File.Exists(dst) || new FileInfo(dst).Length != size) return false;
        return File.ReadAllBytes(src).AsSpan().SequenceEqual(File.ReadAllBytes(dst));
    }

    static string? HeadHash(string path, long length)
    {
        if (!File.Exists(path)) return null;
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexStringLower(SHA256.HashData(ReadRange(f, 0, Math.Min(HeadBytes, length))));
    }

    /// <summary>Hidden name ending in .tmp, so a reader globbing *.jsonl never sees a half-written file.</summary>
    static string TempName(string dst) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(dst)!, $".{System.IO.Path.GetFileName(dst)}.{Guid.NewGuid():N}.tmp");

    internal static void WriteAtomic(string dst, ReadOnlySpan<byte> bytes)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dst)!);
        var tmp = TempName(dst);
        using (var o = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
        {
            o.Write(bytes);
            o.Flush(flushToDisk: true);
        }
        File.Move(tmp, dst, overwrite: true);
    }

    void Supersede(string dst)
    {
        if (!File.Exists(dst)) return;
        var stamp = Clock().UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var target = $"{dst}.superseded-{stamp}";
        for (var i = 2; File.Exists(target); i++) target = $"{dst}.superseded-{stamp}-{i}";
        File.Move(dst, target);
        log?.LogWarning("Source rewritten; kept the previous copy as {Path}", paths.Rel(target));
    }

    Dictionary<string, FileState> LoadStates() =>
        db.Query("SELECT path, size, mtime, head_hash, offset, first_seen, updated, source_deleted_at, rewrites FROM files_seen")
            .ToDictionary(r => (string)r["path"]!, r => new FileState
            {
                Path = (string)r["path"]!, Size = (long)r["size"]!, Mtime = (long)r["mtime"]!, HeadHash = r["head_hash"] as string,
                Offset = (long)r["offset"]!, FirstSeen = (double)r["first_seen"]!, Updated = (double)r["updated"]!,
                DeletedAt = r["source_deleted_at"] as double?, Rewrites = (long)r["rewrites"]!,
            }, StringComparer.Ordinal);

    void Save(IEnumerable<FileState> dirty) => db.InTransaction((c, tx) =>
    {
        foreach (var s in dirty)
        {
            using var cmd = Db.Cmd(c, """
                INSERT INTO files_seen(path, size, mtime, head_hash, offset, first_seen, updated, source_deleted_at, rewrites)
                VALUES($p,$s,$m,$h,$o,$f,$u,$d,$r)
                ON CONFLICT(path) DO UPDATE SET size=excluded.size, mtime=excluded.mtime, head_hash=excluded.head_hash,
                  offset=excluded.offset, updated=excluded.updated, source_deleted_at=excluded.source_deleted_at, rewrites=excluded.rewrites
                """, [("$p", s.Path), ("$s", s.Size), ("$m", s.Mtime), ("$h", s.HeadHash), ("$o", s.Offset), ("$r", s.Rewrites),
                ("$f", s.FirstSeen), ("$u", s.Updated == 0 ? s.FirstSeen : s.Updated), ("$d", s.DeletedAt)], tx);
            cmd.ExecuteNonQuery();
        }
    });

    long MirrorBytes() =>
        Directory.Exists(paths.RawDir)
            ? new DirectoryInfo(paths.RawDir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Sum(f => f.Length)
            : 0;

    void WriteManifest(DateTimeOffset at, int files)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["contract_version"] = ArchivePaths.ContractVersion,
            ["source_root"] = paths.ClaudeRoot,
            ["last_complete_scan"] = at.UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
            ["files_tracked"] = files,
        }, new JsonSerializerOptions { WriteIndented = true });
        WriteAtomic(paths.ManifestPath, json);
    }
}
