namespace ClaudeArchive;

/// <summary>
/// Which sessions are open right now: herdr's panes (when herdr is there), plus Claude Code's own live-session markers
/// (~/.claude/sessions/&lt;pid&gt;.json), read for the sessionId and pid only. Credentials in those files are never read into
/// anything that is stored or logged.
/// </summary>
sealed class LiveSessions(ArchivePaths paths, Herdr? herdr = null)
{
    /// <summary>Sessions open right now: in a herdr pane, or with a live Claude Code process.</summary>
    public IReadOnlyCollection<string> SessionIds => (herdr?.Live.Keys ?? []).Union(ReadMarkers().Keys).ToList();

    /// <summary>The herdr pane a session is open in, if any.</summary>
    public LivePane? Pane(string sessionId) => herdr != null && herdr.Live.TryGetValue(sessionId, out var p) ? p : null;

    /// <summary>sessionId → pid, for every marker whose process is still running.</summary>
    public Dictionary<string, int> ReadMarkers()
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        var dir = Path.Combine(paths.ClaudeRoot, "sessions");
        if (!Directory.Exists(dir)) return result;
        foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(f));
                var root = doc.RootElement;
                if (Parser.Str(root, "sessionId") is not { } sid) continue;
                if (!root.TryGetProperty("pid", out var p) || !p.TryGetInt32(out var pid)) continue;
                if (ProcessAlive(pid)) result[sid] = pid;
            }
            catch (Exception e) when (e is IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { }
        }
        return result;
    }

    static bool ProcessAlive(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
    }
}
