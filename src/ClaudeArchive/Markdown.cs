using System.Globalization;
using System.Text;

namespace ClaudeArchive;

/// <summary>
/// Markdown views for agents and curl: a session, or one message with the turns around it. Every message carries its
/// own ref, so a reader can keep navigating. All text is already redacted in the index.
/// </summary>
sealed class Markdown(Db db)
{
    public static string Ref(string baseUrl, string session, string? uuid = null) =>
        uuid == null ? $"{baseUrl}/s/{session}" : $"{baseUrl}/s/{session}/{uuid}";

    public static string When(object? ts) => ts is double t
        ? DateTimeOffset.FromUnixTimeMilliseconds((long)(t * 1000)).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
        : "?";

    public string? Header(string baseUrl, string session)
    {
        if (db.Session(session) is not { } s) return null;
        var sb = new StringBuilder();
        sb.AppendLine($"# {s["title"]}");
        sb.AppendLine();
        sb.AppendLine($"- Session: {Ref(baseUrl, session)} ({s["kind"]}{(s["parent_session_id"] is string p ? $" of {Ref(baseUrl, p)}" : "")})");
        sb.AppendLine($"- Project: {s["project"]} (`{s["cwd"]}`){(s["git_branch"] is string b ? $", branch `{b}`" : "")}");
        sb.AppendLine($"- When: {When(s["started_at"])} to {When(s["ended_at"])}; {s["prompt_count"]} prompts, {s["message_count"]} records");
        sb.AppendLine($"- Models: {s["models"]}; Claude Code {s["cc_version"]} ({s["entrypoint"]})");
        sb.AppendLine($"- Tokens: {s["input_tokens"]:N0} in, {s["output_tokens"]:N0} out, {s["cache_read_tokens"]:N0} cache read, {s["cache_write_tokens"]:N0} cache write");
        if (s["prs"] is string prs && prs != "[]") sb.AppendLine($"- PRs: {prs}");
        if (s["source_deleted_at"] != null) sb.AppendLine("- Claude Code has deleted this transcript; only the archive has it.");
        return sb.ToString();
    }

    /// <summary>A whole session, paged. Condensed: prompts, replies, and one line per tool call.</summary>
    public string? SessionView(string baseUrl, string session, int offset, int limit, bool condensed)
    {
        if (Header(baseUrl, session) is not { } header) return null;
        var total = db.TranscriptCount(session, condensed);
        var rows = db.Transcript(session, offset, limit, condensed);
        var sb = new StringBuilder(header);
        sb.AppendLine($"- Showing {(condensed ? "the condensed view" : "everything")}: rows {offset + 1} to {offset + rows.Count} of {total}"
                      + (offset + rows.Count < total ? $" (next page: ?offset={offset + rows.Count}&limit={limit}{(condensed ? "" : "&full=true")})" : ""));
        sb.AppendLine();
        Render(sb, baseUrl, session, rows, null, condensed);
        return sb.ToString();
    }

    /// <summary>One message (by the uuid of its line) with n records before and after it; the target is marked ►.</summary>
    public string? MessageView(string baseUrl, string session, string uuid, int n, bool condensed = true)
    {
        if (db.OffsetOf(session, uuid) is not { } offset) return null;
        if (Header(baseUrl, session) is not { } header) return null;
        var lines = db.Query("""
            WITH lines AS (SELECT DISTINCT raw_offset FROM messages WHERE session_id=$s
                             AND ($c = 0 OR (is_meta = 0 AND kind NOT IN ('tool_result','thinking','image'))) ORDER BY raw_offset),
                 lo AS (SELECT raw_offset FROM lines WHERE raw_offset < $o ORDER BY raw_offset DESC LIMIT $n),
                 hi AS (SELECT raw_offset FROM lines WHERE raw_offset > $o ORDER BY raw_offset LIMIT $n)
            SELECT m.rowid AS id, m.session_id, m.uuid, m.block, m.ts, m.role, m.kind, m.tool_name, m.text, m.is_meta, m.is_prompt, m.raw_offset
            FROM messages m WHERE m.session_id=$s AND (m.raw_offset IN (SELECT raw_offset FROM lo) OR m.raw_offset = $o OR m.raw_offset IN (SELECT raw_offset FROM hi))
              AND (m.raw_offset = $o OR $c = 0 OR (m.is_meta = 0 AND m.kind NOT IN ('tool_result','thinking','image')))
            ORDER BY m.raw_offset, m.block
            """, ("$s", session), ("$o", offset), ("$n", Math.Clamp(n, 0, 200)), ("$c", condensed ? 1 : 0));
        var sb = new StringBuilder(header);
        sb.AppendLine($"- Target: {Ref(baseUrl, session, uuid)} (marked ►); {n} records either side. More context: ?n=<count>; whole session: {Ref(baseUrl, session)}");
        sb.AppendLine();
        Render(sb, baseUrl, session, lines, uuid, condensed);
        return sb.ToString();
    }

    static void Render(StringBuilder sb, string baseUrl, string session, List<Dictionary<string, object?>> rows, string? target, bool condensed)
    {
        string? currentUuid = null;
        foreach (var r in rows)
        {
            var uuid = (string)r["uuid"]!;
            var kind = (string)r["kind"]!;
            var role = (string)r["role"]!;
            var text = (string)r["text"]!;
            var mark = uuid == target ? "► " : "";
            var refLink = Ref(baseUrl, session, uuid);

            if (kind == "tool_use")
            {
                sb.AppendLine($"- {mark}`{OneLine(text, 200)}` ([ref]({refLink}))");
                currentUuid = null;
                continue;
            }
            if (kind == "compact_boundary")
            {
                sb.AppendLine($"\n--- {mark}{text} ---\n");
                currentUuid = null;
                continue;
            }
            if (uuid != currentUuid)
            {
                var who = kind switch
                {
                    "compact" => "Compaction summary (written by the model)",
                    "thinking" => "Claude (thinking)",
                    "tool_result" => "Tool result",
                    _ => role switch { "user" => r["is_meta"] is 1L ? "User (meta)" : "User", "assistant" => "Claude", _ => "System" },
                };
                sb.AppendLine();
                sb.AppendLine($"### {mark}{who} · {When(r["ts"])} · [ref]({refLink})");
                sb.AppendLine();
                currentUuid = uuid;
            }
            if (kind is "tool_result")
            {
                sb.AppendLine("```");
                sb.AppendLine(condensed ? OneLine(text, 500) : text);
                sb.AppendLine("```");
            }
            else if (kind == "thinking") sb.AppendLine(string.Join('\n', text.Split('\n').Select(l => "> " + l)));
            else sb.AppendLine(text);
        }
    }

    public static string OneLine(string s, int max)
    {
        var one = s.ReplaceLineEndings(" ");
        return one.Length > max ? one[..max] + "…" : one;
    }
}
