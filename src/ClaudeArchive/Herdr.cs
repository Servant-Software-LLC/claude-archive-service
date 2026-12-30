using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeArchive;

/// <summary>A herdr pane running Claude, and the session in it.</summary>
sealed record LivePane(string SessionId, string PaneId, string? TabId, string? TabLabel, string? WorkspaceId, string? WorkspaceLabel,
    string Status, string? Cwd, bool Focused);

/// <summary>What Open in herdr did.</summary>
sealed record OpenResult(string Action, string Message, string? Command = null, IReadOnlyList<string>? Restored = null)
{
    public bool Ok => Action is "focused" or "opened" or "copy";
}

/// <summary>
/// Every herdr call lives here, behind Herdr:Enabled. herdr is optional: without it on PATH everything degrades to a
/// copyable resume command. Commands run as argv (never a shell string), and every value in them comes from the archive's
/// own database, never from a request.
/// </summary>
sealed class Herdr(IConfiguration cfg, ArchivePaths paths, Db db, ILogger<Herdr>? log = null) : BackgroundService
{
    /// <summary>Runs a program with arguments and returns (exit code, stdout, stderr). Tests replace it.</summary>
    public Func<string, IReadOnlyList<string>, TimeSpan, (int Code, string Out, string Err)> Run { get; set; } = RunProcess;

    /// <summary>Live pids of Claude Code processes by session (from ~/.claude/sessions/&lt;pid&gt;.json). Tests replace it.</summary>
    public Func<Dictionary<string, int>>? Markers { get; set; }

    volatile IReadOnlyDictionary<string, LivePane> _live = new Dictionary<string, LivePane>();
    string? _exe;

    public IReadOnlyDictionary<string, LivePane> Live => _live;
    public DateTimeOffset? LastPoll { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>Claude panes in the last poll that couldn't be matched to a session (no agent_session, no pid marker).</summary>
    public int UnmappedPanes { get; private set; }

    string? _callError; // the first failed herdr call of the current poll

    public bool Enabled => cfg.GetValue("Herdr:Enabled", true) && Exe != null;

    string? Exe => _exe ??= cfg["Herdr:Path"] is { Length: > 0 } p ? p : FindOnPath("herdr");

    static string? FindOnPath(string name)
    {
        // launchd gives the service a minimal PATH, so also try the usual install folders (herdr's installer uses ~/.local/bin).
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Append(Path.Combine(home, ".local", "bin")).Append("/opt/homebrew/bin").Append("/usr/local/bin");
        return dirs.Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var every = TimeSpan.FromSeconds(Math.Max(3, cfg.GetValue("Herdr:PollSeconds", 15)));
        while (!ct.IsCancellationRequested)
        {
            if (Enabled) Poll();
            try { await Task.Delay(every, ct); } catch (OperationCanceledException) { break; }
        }
    }

    // ---------------------------------------------------------------- the live map

    /// <summary>herdr pane list → session per Claude pane (agent_session, else pane pid → ~/.claude/sessions/&lt;pid&gt;.json).</summary>
    public IReadOnlyDictionary<string, LivePane> Poll()
    {
        if (!Enabled) return _live = new Dictionary<string, LivePane>();
        try
        {
            _callError = null;
            var panes = Result("pane", "list")?.GetProperty("panes");
            if (panes is not { ValueKind: JsonValueKind.Array } list)
            {
                LastError = _callError ?? "herdr pane list returned no panes array";
                return _live;
            }
            var tabs = Labels(Result("tab", "list"), "tabs", "tab_id");
            var workspaces = Labels(Result("workspace", "list"), "workspaces", "workspace_id");
            Dictionary<int, string>? byPid = null;
            var map = new Dictionary<string, LivePane>(StringComparer.Ordinal);
            var unmapped = 0;
            foreach (var p in list.EnumerateArray())
            {
                if (Parser.Str(p, "agent") != "claude") continue;
                var paneId = Parser.Str(p, "pane_id");
                if (paneId == null) continue;
                var sid = p.TryGetProperty("agent_session", out var s) ? AgentSessionId(s) : null;
                if (sid == null)
                {
                    byPid ??= (Markers?.Invoke() ?? MarkerPids()).ToDictionary(kv => kv.Value, kv => kv.Key);
                    sid = PanePids(paneId).Select(pid => byPid.GetValueOrDefault(pid)).FirstOrDefault(x => x != null);
                }
                if (sid == null || !Api.ValidSessionId(sid)) { unmapped++; continue; }
                var tab = Parser.Str(p, "tab_id");
                var ws = Parser.Str(p, "workspace_id");
                map[sid] = new LivePane(sid, paneId, tab, tab == null ? null : tabs.GetValueOrDefault(tab), ws,
                    ws == null ? null : workspaces.GetValueOrDefault(ws), Parser.Str(p, "agent_status") ?? "unknown",
                    Parser.Str(p, "foreground_cwd") ?? Parser.Str(p, "cwd"), p.TryGetProperty("focused", out var f) && f.ValueKind == JsonValueKind.True);
            }
            LastPoll = DateTimeOffset.Now;
            LastError = _callError;
            UnmappedPanes = unmapped;
            return _live = map;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or IOException)
        {
            LastError = e.Message;
            log?.LogWarning("herdr poll failed: {Message}", e.Message);
            return _live;
        }
    }

    /// <summary>
    /// The session id in herdr's agent_session (AgentSessionInfo): <c>kind: "id"</c> is the id itself, <c>kind: "path"</c>
    /// is the transcript's path (<c>&lt;sessionId&gt;.jsonl</c>). Anything else is null, so the caller falls back to the pid.
    /// </summary>
    internal static string? AgentSessionId(JsonElement s)
    {
        if (s.ValueKind != JsonValueKind.Object || Parser.Str(s, "value") is not { Length: > 0 } value) return null;
        var id = Parser.Str(s, "kind") == "path" ? Path.GetFileNameWithoutExtension(value) : value;
        return Api.ValidSessionId(id) ? id : null;
    }

    JsonElement? Result(params string[] args)
    {
        var (code, stdout, err) = Run(Exe!, args, TimeSpan.FromSeconds(10));
        if (code != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            _callError ??= $"herdr {string.Join(' ', args.Take(2))} failed (exit {code}): {(err.Trim() is { Length: > 0 } e ? e : "no output")}";
            return null;
        }
        using var doc = JsonDocument.Parse(stdout);
        return doc.RootElement.TryGetProperty("result", out var r) ? r.Clone() : null;
    }

    static Dictionary<string, string> Labels(JsonElement? result, string arrayKey, string idKey)
    {
        var map = new Dictionary<string, string>();
        if (result is { } r && r.TryGetProperty(arrayKey, out var a) && a.ValueKind == JsonValueKind.Array)
            foreach (var x in a.EnumerateArray())
                if (Parser.Str(x, idKey) is { } id && Parser.Str(x, "label") is { } label) map[id] = label;
        return map;
    }

    IEnumerable<int> PanePids(string paneId)
    {
        if (Result("pane", "process-info", "--pane", paneId) is not { } r) yield break;
        // herdr 0.7 nests the list (result.process_info.foreground_processes); accept the flat shape too.
        if (r.TryGetProperty("process_info", out var info) && info.ValueKind == JsonValueKind.Object) r = info;
        if (!r.TryGetProperty("foreground_processes", out var procs) || procs.ValueKind != JsonValueKind.Array) yield break;
        foreach (var p in procs.EnumerateArray())
            if (p.TryGetProperty("pid", out var pid) && pid.TryGetInt32(out var n)) yield return n;
    }

    Dictionary<string, int> MarkerPids() => new LiveSessions(paths).ReadMarkers();

    // ---------------------------------------------------------------- actions

    public OpenResult Focus(string sessionId)
    {
        if (!Enabled) return new OpenResult("error", "herdr is not available");
        if (!_live.TryGetValue(sessionId, out var pane) && !Poll().TryGetValue(sessionId, out pane))
            return new OpenResult("error", "This session is not open in herdr");
        var (code, _, err) = Run(Exe!, ["agent", "focus", pane.PaneId], TimeSpan.FromSeconds(10));
        if (code != 0) return new OpenResult("error", $"herdr agent focus failed: {err.Trim()}");
        BringTerminalForward();
        return new OpenResult("focused", $"Focused {pane.TabLabel ?? "its tab"}");
    }

    /// <summary>
    /// Open in herdr: focus if live; otherwise restore a pruned transcript and resume it in a new pane of the tab already
    /// open for its folder (see <see cref="SplitTarget"/>), else in a new tab.
    /// </summary>
    public OpenResult Open(string sessionId)
    {
        if (!Guid.TryParse(sessionId, out _)) return new OpenResult("error", "Only a main session (a GUID) can be resumed");
        if (db.Session(sessionId) is not { } s || s["kind"] as string != "main") return new OpenResult("error", $"No archived session {sessionId}");
        var cwd = ResumeDir(sessionId);

        if (Enabled && (_live.ContainsKey(sessionId) || Poll().ContainsKey(sessionId))) return Focus(sessionId);
        if ((Markers?.Invoke() ?? MarkerPids()).ContainsKey(sessionId))
            return new OpenResult("error", "This session is running in another terminal. Resuming it twice would corrupt it.");
        if (cwd == null || !Directory.Exists(cwd))
            return new OpenResult("error", $"The session's directory no longer exists: {cwd ?? "(unknown)"}");

        var restored = Restore(sessionId);
        var command = ResumeCommand(cwd, sessionId);
        if (!Enabled)
            return new OpenResult("copy", "herdr is not available: run this in a terminal", command, restored);

        var label = Path.GetFileName(cwd.TrimEnd('/')) is { Length: > 0 } b ? b : cwd;
        string? pane = null, where = null;
        if (SplitTarget(cwd) is { } target)
        {
            var (splitCode, splitOut, splitErr) = Run(Exe!, ["pane", "split", target.Pane, "--direction", target.Direction, "--cwd", cwd, "--focus"],
                TimeSpan.FromSeconds(15));
            pane = splitCode == 0 ? CreatedPane(splitOut, "pane") : null;
            if (pane != null) where = $"a new pane in herdr tab \"{target.TabLabel}\"";
            else log?.LogWarning("herdr pane split failed, opening a new tab instead: {Error}", splitErr.Trim());
        }
        if (pane == null)
        {
            List<string> create = ["tab", "create", "--cwd", cwd, "--label", label, "--focus"];
            if (cfg["Herdr:Workspace"] is { Length: > 0 } ws) create.AddRange(["--workspace", ws]);
            var (code, stdout, err) = Run(Exe!, create, TimeSpan.FromSeconds(15));
            if (code != 0) return new OpenResult("error", $"herdr tab create failed: {err.Trim()}", command, restored);
            pane = CreatedPane(stdout, "root_pane");
            if (pane == null) return new OpenResult("error", "herdr created a tab but did not say which pane it has", command, restored);
            where = $"a new herdr tab \"{label}\"";
        }

        var name = AgentName(s["title"] as string, label);
        var (startCode, startErr) = StartAgent(name, pane, sessionId);
        if (startCode != 0)
            return new OpenResult("error", $"Claude did not start in {where} (it stays open so you can see why): {startErr.Trim()}", command, restored);
        BringTerminalForward();
        Poll();
        return new OpenResult("opened", $"Resumed in {where}", command, restored);
    }

    /// <summary>The pane id in a creation response: <c>.result.root_pane</c> for tab create, <c>.result.pane</c> for pane split.</summary>
    static string? CreatedPane(string stdout, string field)
    {
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            return Parser.Str(doc.RootElement.GetProperty("result").GetProperty(field), "pane_id");
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    public sealed record Split(string Pane, string Direction, string TabLabel);

    /// <summary>
    /// Where to split instead of opening a tab: a tab with a pane in the session's folder (preferring the focused tab, and
    /// only in Herdr:Workspace when set) that has fewer than Herdr:MaxPanesPerTab panes (default 4). Its largest pane is
    /// split right when it is wide and down when it is tall, so repeated splits don't make thin columns. Null when
    /// Herdr:ReuseTab is false or nothing fits; any herdr error also means a new tab.
    /// </summary>
    public Split? SplitTarget(string cwd)
    {
        if (!cfg.GetValue("Herdr:ReuseTab", true)) return null;
        try
        {
            if (Result("pane", "list")?.GetProperty("panes") is not { ValueKind: JsonValueKind.Array } list) return null;
            var panes = list.EnumerateArray().ToList();
            static string Norm(string? d) => (d ?? "").TrimEnd('/');
            var want = Norm(cwd);
            var workspace = cfg["Herdr:Workspace"] is { Length: > 0 } w ? w : null;
            var here = panes.Where(p => (Norm(Parser.Str(p, "foreground_cwd")) == want || Norm(Parser.Str(p, "cwd")) == want)
                                        && (workspace == null || Parser.Str(p, "workspace_id") == workspace)
                                        && Parser.Str(p, "tab_id") != null).ToList();
            if (here.Count == 0) return null;
            var max = cfg.GetValue("Herdr:MaxPanesPerTab", 4);
            var tab = here.Select(p => Parser.Str(p, "tab_id")!).Distinct()
                .Select(t => (Id: t, Count: panes.Count(p => Parser.Str(p, "tab_id") == t),
                              Focused: panes.Any(p => Parser.Str(p, "tab_id") == t && p.TryGetProperty("focused", out var f) && f.ValueKind == JsonValueKind.True)))
                .Where(t => t.Count < max).OrderByDescending(t => t.Focused).Select(t => t.Id).FirstOrDefault();
            if (tab == null) return null;

            var anyPane = Parser.Str(panes.First(p => Parser.Str(p, "tab_id") == tab), "pane_id")!;
            if (Result("pane", "layout", "--pane", anyPane)?.GetProperty("layout").GetProperty("panes") is not { ValueKind: JsonValueKind.Array } rects) return null;
            var biggest = rects.EnumerateArray()
                .Select(r => (Id: Parser.Str(r, "pane_id"), W: r.GetProperty("rect").GetProperty("width").GetInt32(), H: r.GetProperty("rect").GetProperty("height").GetInt32()))
                .Where(r => r.Id != null).OrderByDescending(r => r.W * r.H).FirstOrDefault();
            if (biggest.Id == null) return null;
            // A terminal cell is about twice as tall as it is wide: wide on screen means more than twice as many columns as rows.
            var direction = biggest.W > 2 * biggest.H ? "right" : "down";
            var label = Labels(Result("tab", "list"), "tabs", "tab_id").GetValueOrDefault(tab) ?? Path.GetFileName(want);
            return new Split(biggest.Id, direction, label);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// herdr agent start, retried while herdr reports <c>agent_pane_busy</c>: a new pane's shell is still running its
    /// startup files (path_helper, rc scripts) for a moment, and herdr only starts an agent at an idle prompt. How long
    /// that takes depends on the machine and the shell config, so wait up to Herdr:ShellReadySeconds (default 15).
    /// </summary>
    (int Code, string Err) StartAgent(string name, string pane, string sessionId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(0, cfg.GetValue("Herdr:ShellReadySeconds", 15)));
        while (true)
        {
            var (code, stdout, err) = Run(Exe!, ["agent", "start", name, "--kind", "claude", "--pane", pane, "--", "--resume", sessionId],
                TimeSpan.FromSeconds(40));
            var busy = code != 0 && (err.Contains("agent_pane_busy") || stdout.Contains("agent_pane_busy"));
            if (!busy || DateTime.UtcNow >= deadline)
                return (code, busy ? $"the new pane's shell was still busy after {cfg.GetValue("Herdr:ShellReadySeconds", 15)} s (Herdr:ShellReadySeconds): {err.Trim()}" : err);
            Sleep(TimeSpan.FromMilliseconds(250));
        }
    }

    /// <summary>Waits between agent start retries. Tests replace it.</summary>
    public Action<TimeSpan> Sleep { get; set; } = Thread.Sleep;

    /// <summary>herdr agent names: a lowercase letter, then lowercase letters, digits, '-' or '_', at most 32 characters.</summary>
    public static string AgentName(string? title, string fallback)
    {
        static string Slug(string? s) => Regex.Replace(Regex.Replace((s ?? "").ToLowerInvariant(), "[^a-z0-9_-]+", "-"), "-{2,}", "-").Trim('-', '_');
        var slug = Slug(title) is { Length: > 0 } t ? t : Slug(fallback);
        if (slug.Length == 0 || slug[0] is < 'a' or > 'z') slug = "claude-" + slug;
        return slug.Length > 32 ? slug[..32].TrimEnd('-', '_') : slug;
    }

    void BringTerminalForward()
    {
        if (cfg["Herdr:TerminalApp"] is { Length: > 0 } app && OperatingSystem.IsMacOS())
            Run("/usr/bin/open", ["-a", app], TimeSpan.FromSeconds(5));
    }

    /// <summary>The directory Claude Code started the session in: its project's cwd, which names the transcript folder.</summary>
    public string? ResumeDir(string sessionId) =>
        db.Scalar("SELECT COALESCE(p.cwd, s.cwd) FROM sessions s LEFT JOIN projects p ON p.id = s.project_id WHERE s.id = $s",
            ("$s", sessionId)) as string;

    public static string ResumeCommand(string cwd, string sessionId) => $"cd '{cwd.Replace("'", "'\\''")}' && claude --resume {sessionId}";

    /// <summary>
    /// Put a pruned transcript back where claude --resume looks for it: the main file and its session folder (subagents,
    /// tool results). Only missing files are written, never an existing one. This is the one place the service writes into
    /// the Claude config directory, and each file is logged to data/restore.log.
    /// </summary>
    public List<string> Restore(string sessionId)
    {
        var restored = new List<string>();
        if (db.Session(sessionId)?["raw_path"] is not string rel) return restored;
        var files = new List<string> { rel };
        var folder = paths.Mirror(rel[..^".jsonl".Length]);
        if (Directory.Exists(folder))
            files.AddRange(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(f => !Path.GetFileName(f).Contains(".superseded-") && !Path.GetFileName(f).StartsWith('.'))
                .Select(f => Path.GetRelativePath(paths.RawDir, f).Replace('\\', '/')));
        foreach (var f in files)
        {
            var src = paths.Mirror(f);
            var dst = paths.Source(f);
            if (!File.Exists(src) || File.Exists(dst)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            try { File.Copy(src, dst, overwrite: false); }
            catch (IOException) when (File.Exists(dst)) { continue; } // appeared meanwhile: leave it alone
            File.SetLastWriteTimeUtc(dst, File.GetLastWriteTimeUtc(src));
            restored.Add(f);
            File.AppendAllText(paths.RestoreLog, $"{DateTimeOffset.UtcNow:O}\trestored\t{f}\n");
        }
        if (restored.Count > 0) log?.LogInformation("Restored {Count} files of session {Session} for resume", restored.Count, sessionId);
        return restored;
    }

    static (int, string, string) RunProcess(string exe, IReadOnlyList<string> args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeout))
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return (-1, "", $"timed out after {timeout.TotalSeconds:0} s");
            }
            return (p.ExitCode, stdout.Result, stderr.Result);
        }
        catch (System.ComponentModel.Win32Exception e) { return (-1, "", e.Message); }
    }
}
