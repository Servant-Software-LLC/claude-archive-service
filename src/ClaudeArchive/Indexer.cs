using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ClaudeArchive;

sealed record IndexResult(int Files, long Lines, long Messages, IReadOnlyCollection<string> Sessions, int Errors);

/// <summary>
/// Builds the index from the raw mirror (never from the source, so a source deletion mid-read loses nothing).
/// It keeps its own byte offsets per file, so it catches up after a crash or a restart independently of the mirror,
/// and re-reads a file from the start when the mirror reports that its source was rewritten.
/// </summary>
sealed partial class Indexer(ArchivePaths paths, Db db, ILogger? log = null)
{
    readonly Lock _lock = new();

    /// <summary>Index thinking blocks (hidden from default results either way).</summary>
    public bool IndexThinking { get; init; } = true;

    /// <summary>Sessions whose index rows changed: derived tables (turns, open loops) and live feeds hook in here.</summary>
    public event Action<IReadOnlyCollection<string>>? SessionsChanged;

    public bool Running { get; private set; }

    enum FileKind { Main, Subagent, History }

    sealed record Target(FileKind Kind, string Encoded, string SessionId, string? ParentId, string? AgentId);

    public IndexResult Run(CancellationToken ct = default)
    {
        lock (_lock)
        {
            Running = true;
            try { return RunLocked(ct); }
            finally { Running = false; }
        }
    }

    /// <summary>Forget the index and re-read every file from the mirror (after a parser change).</summary>
    public IndexResult Reindex(CancellationToken ct = default)
    {
        lock (_lock)
        {
            db.InTransaction((c, tx) =>
            {
                foreach (var t in new[] { "messages", "sessions", "projects", "prompts", "ingested", "parse_errors", "record_types", "turns" })
                {
                    using var cmd = Db.Cmd(c, $"DELETE FROM {t}", [], tx);
                    cmd.ExecuteNonQuery();
                }
            });
            ClearDerived?.Invoke();
        }
        return Run(ct);
    }

    /// <summary>Derived tables to empty on a reindex (turns, open loops).</summary>
    public event Action? ClearDerived;

    IndexResult RunLocked(CancellationToken ct)
    {
        var pending = db.Query("""
            SELECT f.path, f.offset AS mirrored, f.rewrites, i.offset AS ingested, i.rewrites AS seen
            FROM files_seen f LEFT JOIN ingested i ON i.path = f.path
            WHERE f.path LIKE '%.jsonl' AND (i.path IS NULL OR i.offset < f.offset OR i.rewrites <> f.rewrites)
            ORDER BY CASE WHEN f.path = 'history.jsonl' THEN 2 WHEN f.path LIKE '%/subagents/%' THEN 1 ELSE 0 END, f.path
            """);
        var touched = new HashSet<string>(StringComparer.Ordinal);
        long lines = 0, messages = 0;
        var errors = 0;
        foreach (var row in pending)
        {
            ct.ThrowIfCancellationRequested();
            var rel = (string)row["path"]!;
            var mirrored = (long)row["mirrored"]!;
            var rewrites = (long)row["rewrites"]!;
            var rewritten = row["seen"] is long seen && seen != rewrites;
            var from = rewritten || row["ingested"] is not long done ? 0 : done;
            try
            {
                var target = Classify(rel);
                var r = target == null ? (Lines: 0L, Messages: 0L, Errors: 0)
                    : target.Kind == FileKind.History ? IngestHistory(rel, from, mirrored)
                    : IngestTranscript(target, rel, from, mirrored, rewritten);
                SaveOffset(rel, mirrored, rewrites, target?.SessionId);
                lines += r.Lines;
                messages += r.Messages;
                errors += r.Errors;
                if (target is { Kind: not FileKind.History } && r.Lines > 0) touched.Add(target.SessionId);
            }
            catch (Exception e) when (e is IOException or SqliteException or UnauthorizedAccessException)
            {
                errors++;
                db.Exec("INSERT INTO parse_errors(path, offset, error, created) VALUES($p,$o,$e,$t)",
                    ("$p", rel), ("$o", from), ("$e", e.Message), ("$t", Db.Now()));
                log?.LogWarning("Indexing {Path} failed: {Message}", rel, e.Message);
            }
        }

        db.Exec("""
            UPDATE sessions SET source_deleted_at = (SELECT f.source_deleted_at FROM files_seen f WHERE f.path = sessions.raw_path)
            WHERE raw_path IS NOT NULL
              AND source_deleted_at IS NOT (SELECT f.source_deleted_at FROM files_seen f WHERE f.path = sessions.raw_path)
            """);
        if (pending.Count > 0 && lines > 0)
            log?.LogInformation("Indexed {Files} files: {Lines} lines, {Messages} messages, {Sessions} sessions changed, {Errors} errors",
                pending.Count, lines, messages, touched.Count, errors);
        if (touched.Count > 0) SessionsChanged?.Invoke(touched);
        return new IndexResult(pending.Count, lines, messages, touched, errors);
    }

    static Target? Classify(string rel)
    {
        if (rel == "history.jsonl") return new Target(FileKind.History, "", "", null, null);
        var p = rel.Split('/');
        if (p.Length == 3 && p[0] == "projects" && p[2].EndsWith(".jsonl", StringComparison.Ordinal))
            return new Target(FileKind.Main, p[1], p[2][..^".jsonl".Length], null, null);
        if (p.Length == 5 && p[0] == "projects" && p[3] == "subagents" && p[4].StartsWith("agent-", StringComparison.Ordinal)
            && p[4].EndsWith(".jsonl", StringComparison.Ordinal))
        {
            var agent = p[4]["agent-".Length..^".jsonl".Length];
            return new Target(FileKind.Subagent, p[1], "agent-" + agent, p[2], agent);
        }
        return null;
    }

    void SaveOffset(string rel, long offset, long rewrites, string? sessionId) => db.Exec("""
        INSERT INTO ingested(path, offset, rewrites, session_id) VALUES($p,$o,$r,$s)
        ON CONFLICT(path) DO UPDATE SET offset=excluded.offset, rewrites=excluded.rewrites, session_id=excluded.session_id
        """, ("$p", rel), ("$o", offset), ("$r", rewrites), ("$s", sessionId));

    (long Lines, long Messages, int Errors) IngestTranscript(Target t, string rel, long from, long to, bool rewritten)
    {
        return db.InTransaction((c, tx) =>
        {
            if (rewritten)
            {
                Exec(c, tx, "DELETE FROM messages WHERE session_id=$s", ("$s", t.SessionId));
                Exec(c, tx, "DELETE FROM sessions WHERE id=$s", ("$s", t.SessionId));
            }
            var agg = SessionAgg.Load(c, tx, t.SessionId) ?? new SessionAgg
            {
                Id = t.SessionId, Kind = t.Kind == FileKind.Subagent ? "subagent" : "main", ParentId = t.ParentId, AgentId = t.AgentId,
                RawPath = rel,
            };
            if (t.Kind == FileKind.Subagent) ReadAgentMeta(agg, rel);

            long lines = 0, messages = 0;
            var errors = 0;
            var counts = new Dictionary<string, (long Count, bool Unknown, string? Version)>();
            using var insert = Db.Cmd(c, """
                INSERT OR IGNORE INTO messages(session_id, uuid, block, parent_uuid, ts, role, kind, tool_name, tool_use_id, text,
                  is_sidechain, is_meta, is_prompt, is_error, raw_offset)
                VALUES($s,$u,$b,$pu,$ts,$r,$k,$tn,$tu,$x,$sc,$m,$p,$e,$o)
                """, [("$s", null), ("$u", null), ("$b", null), ("$pu", null), ("$ts", null), ("$r", null), ("$k", null), ("$tn", null),
                ("$tu", null), ("$x", null), ("$sc", null), ("$m", null), ("$p", null), ("$e", null), ("$o", null)], tx);
            insert.Prepare();

            foreach (var (offset, bytes) in LineReader.Read(paths.Mirror(rel), from, to))
            {
                lines++;
                var line = Parser.Parse(bytes);
                var prev = counts.GetValueOrDefault(line.Type);
                counts[line.Type] = (prev.Count + 1, line.Unknown, line.Version ?? prev.Version);
                if (line.Error != null)
                {
                    errors++;
                    Exec(c, tx, "INSERT INTO parse_errors(path, offset, error, created) VALUES($p,$o,$e,$t)",
                        ("$p", rel), ("$o", offset), ("$e", line.Error), ("$t", Db.Now()));
                    continue;
                }
                if (line.Skipped) continue;
                agg.Apply(line);

                var uuid = line.Uuid ?? $"off-{offset}";
                for (var i = 0; i < line.Blocks.Count; i++)
                {
                    var b = line.Blocks[i];
                    if (b.Kind == "thinking" && !IndexThinking) continue;
                    var p = insert.Parameters;
                    p["$s"].Value = t.SessionId;
                    p["$u"].Value = uuid;
                    p["$b"].Value = i;
                    p["$pu"].Value = (object?)line.ParentUuid ?? DBNull.Value;
                    p["$ts"].Value = (object?)line.Ts ?? DBNull.Value;
                    p["$r"].Value = b.Role;
                    p["$k"].Value = b.Kind;
                    p["$tn"].Value = (object?)b.ToolName ?? DBNull.Value;
                    p["$tu"].Value = (object?)b.ToolUseId ?? DBNull.Value;
                    p["$x"].Value = Redact.Text(b.Text);
                    p["$sc"].Value = line.IsSidechain || t.Kind == FileKind.Subagent ? 1 : 0;
                    p["$m"].Value = line.IsMeta ? 1 : 0;
                    p["$p"].Value = line.IsPrompt && b.Kind == "text" ? 1 : 0;
                    p["$e"].Value = b.IsError ? 1 : 0;
                    p["$o"].Value = offset;
                    messages += insert.ExecuteNonQuery();
                }
            }

            agg.ProjectId = ProjectId(c, tx, t.Encoded, agg.FirstCwd);
            if (lines > 0) agg.UpdatedAt = Db.Now();
            agg.Save(c, tx);
            foreach (var (type, (count, unknown, version)) in counts)
                Exec(c, tx, """
                    INSERT INTO record_types(type, count, unknown, last_version) VALUES($t,$c,$u,$v)
                    ON CONFLICT(type) DO UPDATE SET count = count + $c, last_version = COALESCE($v, last_version)
                    """, ("$t", type), ("$c", count), ("$u", unknown ? 1 : 0), ("$v", version));
            return (lines, messages, errors);
        });
    }

    void ReadAgentMeta(SessionAgg agg, string rel)
    {
        var meta = paths.Mirror(rel[..^".jsonl".Length] + ".meta.json");
        if (!File.Exists(meta)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(meta));
            agg.AgentType = Parser.Str(doc.RootElement, "agentType");
            agg.AgentDescription = Parser.Str(doc.RootElement, "description");
            agg.ParentToolUseId = Parser.Str(doc.RootElement, "toolUseId");
        }
        catch (JsonException) { }
    }

    static long ProjectId(SqliteConnection c, SqliteTransaction tx, string encoded, string? cwd)
    {
        Exec(c, tx, "INSERT OR IGNORE INTO projects(encoded_dir, cwd, display_name) VALUES($e,$c,$n)",
            ("$e", encoded), ("$c", cwd), ("$n", DisplayName(encoded, cwd)));
        if (cwd != null)
            Exec(c, tx, "UPDATE projects SET cwd=$c, display_name=$n WHERE encoded_dir=$e AND cwd IS NULL",
                ("$e", encoded), ("$c", cwd), ("$n", DisplayName(encoded, cwd)));
        using var q = Db.Cmd(c, "SELECT id FROM projects WHERE encoded_dir=$e", [("$e", encoded)], tx);
        return (long)q.ExecuteScalar()!;
    }

    /// <summary>
    /// The repo or folder name: the last part of the cwd, or of the encoded folder name. A Claude Desktop session started
    /// without a folder runs in a scratch workspace the app made for it (<c>…/scratch-workspaces/…/scratch-2026-11-03-13edf5</c>);
    /// the app calls that "No folder", and so does the archive, with the date.
    /// </summary>
    public static string DisplayName(string encoded, string? cwd)
    {
        if (cwd is not { Length: > 0 }) return encoded.Split('-', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? encoded;
        var name = Path.GetFileName(cwd.TrimEnd('/', '\\'));
        if (name.Length == 0) return cwd;
        return cwd.Replace('\\', '/').Contains("/scratch-workspaces/", StringComparison.Ordinal) && ScratchWorkspace().Match(name) is { Success: true } m
            ? $"No folder ({m.Groups[1].Value})" : name;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^scratch-(\d{4}-\d{2}-\d{2})-[0-9a-f]+$")]
    private static partial System.Text.RegularExpressions.Regex ScratchWorkspace();

    /// <summary>Recompute every project's name, so a change to <see cref="DisplayName"/> reaches projects indexed before it.</summary>
    public static void RenameProjects(Db db)
    {
        foreach (var p in db.Query("SELECT id, encoded_dir, cwd, display_name FROM projects"))
            if (DisplayName((string)p["encoded_dir"]!, p["cwd"] as string) is var n && n != p["display_name"] as string)
                db.Exec("UPDATE projects SET display_name=$n WHERE id=$id", ("$n", n), ("$id", p["id"]));
    }

    (long Lines, long Messages, int Errors) IngestHistory(string rel, long from, long to) => db.InTransaction((c, tx) =>
    {
        long lines = 0, rows = 0;
        var errors = 0;
        foreach (var (offset, bytes) in LineReader.Read(paths.Mirror(rel), from, to))
        {
            lines++;
            try
            {
                using var doc = JsonDocument.Parse(bytes.ToArray());
                var d = doc.RootElement;
                var text = Parser.Str(d, "display");
                if (string.IsNullOrWhiteSpace(text)) continue;
                double ts = d.TryGetProperty("timestamp", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetDouble() / 1000.0 : 0;
                rows += Exec(c, tx, "INSERT OR IGNORE INTO prompts(ts, session_id, project, text) VALUES($t,$s,$p,$x)",
                    ("$t", ts), ("$s", Parser.Str(d, "sessionId")), ("$p", Parser.Str(d, "project")), ("$x", Redact.Text(text)));
            }
            catch (JsonException e)
            {
                errors++;
                Exec(c, tx, "INSERT INTO parse_errors(path, offset, error, created) VALUES($p,$o,$e,$t)",
                    ("$p", rel), ("$o", offset), ("$e", e.Message), ("$t", Db.Now()));
            }
        }
        return (lines, rows, errors);
    });

    static int Exec(SqliteConnection c, SqliteTransaction tx, string sql, params (string, object?)[] args)
    {
        using var cmd = Db.Cmd(c, sql, args, tx);
        return cmd.ExecuteNonQuery();
    }
}

/// <summary>Reads whole lines of a file between two byte offsets, with the offset where each line starts.</summary>
static class LineReader
{
    public static IEnumerable<(long Offset, byte[] Line)> Read(string path, long from, long to)
    {
        if (!File.Exists(path) || to <= from) yield break;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        fs.Seek(from, SeekOrigin.Begin);
        var buf = new byte[1 << 16];
        using var line = new MemoryStream();
        var lineStart = from;
        var pos = from;
        while (pos < to)
        {
            var n = fs.Read(buf, 0, (int)Math.Min(buf.Length, to - pos));
            if (n == 0) break;
            var start = 0;
            for (var i = 0; i < n; i++)
            {
                if (buf[i] != (byte)'\n') continue;
                line.Write(buf, start, i - start);
                if (line.Length > 0) yield return (lineStart, line.ToArray());
                line.SetLength(0);
                start = i + 1;
                lineStart = pos + i + 1;
            }
            line.Write(buf, start, n - start);
            pos += n;
        }
        if (line.Length > 0) yield return (lineStart, line.ToArray()); // a tail the mirror copied once it went quiet
    }
}
