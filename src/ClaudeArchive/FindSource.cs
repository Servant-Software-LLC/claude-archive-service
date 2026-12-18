using System.Text;
using System.Text.RegularExpressions;

namespace ClaudeArchive;

sealed record SourceHit(long Id, string SessionId, string Uuid, string Role, double? Ts, string? Title, string? Project,
    int Hits, int Windows, double Confidence, string Text);

/// <summary>
/// "Where did this paste come from?" Text copied out of a terminal or through Slack differs from the stored markdown:
/// bold markers change, backticks vanish, lines rewrap, quotes turn smart and bullets turn into •. Both sides are
/// normalised the same way and stored in a trigram index; the paste is cut into a few distinctive word windows, each
/// window is looked up as a phrase, and messages are ranked by how many windows they contain.
/// </summary>
static partial class FindSource
{
    const int WindowWords = 8, MaxWindows = 5;

    /// <summary>Lower-case text without markdown punctuation, list markers, link targets, smart quotes or rewrapping.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = MdLink().Replace(text, "$1");                                     // [text](url) → text, as Slack shows it
        var sb = new StringBuilder(s.Length);
        foreach (var raw in s.Split('\n'))
        {
            var line = ListMarker().Replace(raw, "");                              // "- ", "* ", "• ", "1. " at line start
            foreach (var ch in line)
            {
                var c = ch switch
                {
                    '\u2018' or '\u2019' or '\u201A' or '\u2032' => '\'',
                    '\u201C' or '\u201D' or '\u201E' or '\u2033' => '"',
                    '\u2013' or '\u2014' or '\u2212' => '-',
                    '\u00A0' or '\u2007' or '\u202F' or '\t' or '\r' => ' ',
                    '*' or '_' or '`' or '#' or '>' or '|' or '~' or '•' => ' ',
                    _ => char.ToLowerInvariant(ch),
                };
                if (ch == '\u2026') { sb.Append("..."); continue; }
                sb.Append(c);
            }
            sb.Append(' ');
        }
        return Spaces().Replace(sb.ToString(), " ").Trim();
    }

    /// <summary>Up to five non-overlapping windows of eight words, the most distinctive first (long words, few repeats).</summary>
    public static List<string> Windows(string paste)
    {
        var words = Normalize(paste).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return [];
        if (words.Length <= WindowWords + 2)
            return string.Join(' ', words) is { Length: >= 12 } whole ? [whole] : [];
        var scored = Enumerable.Range(0, words.Length - WindowWords + 1)
            .Select(i =>
            {
                var w = words.AsSpan(i, WindowWords).ToArray();
                return (Start: i, Score: w.Where(x => x.Length >= 4).Distinct().Sum(x => Math.Min(x.Length, 10)));
            })
            .OrderByDescending(x => x.Score).ThenBy(x => x.Start);
        var taken = new List<int>();
        foreach (var (start, _) in scored)
        {
            if (taken.Any(t => Math.Abs(t - start) < WindowWords)) continue;
            taken.Add(start);
            if (taken.Count == MaxWindows) break;
        }
        return taken.Order().Select(i => string.Join(' ', words, i, WindowWords)).ToList();
    }

    public static List<SourceHit> Find(Db db, string paste, int limit = 10)
    {
        var windows = Windows(paste);
        if (windows.Count == 0) return [];
        var hits = new Dictionary<long, int>();
        foreach (var w in windows)
            foreach (var r in db.Query("SELECT rowid FROM messages_tri WHERE messages_tri MATCH $q LIMIT 500", ("$q", $"\"{w.Replace("\"", "\"\"")}\"")))
            {
                var id = (long)r["rowid"]!;
                hits[id] = hits.GetValueOrDefault(id) + 1;
            }
        if (hits.Count == 0) return [];

        var top = hits.OrderByDescending(h => h.Value).Take(200).ToDictionary(h => h.Key, h => h.Value);
        var rows = db.Query("""
            SELECT m.rowid AS id, m.session_id, m.uuid, m.role, m.ts, m.text, s.title, p.display_name AS project
            FROM messages m JOIN sessions s ON s.id = m.session_id LEFT JOIN projects p ON p.id = s.project_id
            WHERE m.rowid IN (SELECT value FROM json_each($ids))
            """, ("$ids", System.Text.Json.JsonSerializer.Serialize(top.Keys)));
        return rows
            .Select(r => new SourceHit((long)r["id"]!, (string)r["session_id"]!, (string)r["uuid"]!, (string)r["role"]!, r["ts"] as double?,
                r["title"] as string, r["project"] as string, top[(long)r["id"]!], windows.Count,
                Math.Round((double)top[(long)r["id"]!] / windows.Count, 2), (string)r["text"]!))
            // Most windows first; among equals the original (earliest) beats later quotes of it.
            .OrderByDescending(h => h.Hits).ThenBy(h => h.Role == "user" ? 1 : 0).ThenBy(h => h.Ts ?? double.MaxValue)
            .Take(Math.Clamp(limit, 1, 50))
            .ToList();
    }

    [GeneratedRegex(@"\[([^\]\n]+)\]\([^)\s]+\)")]
    private static partial Regex MdLink();

    [GeneratedRegex(@"^\s*(?:[-*•+]|\d+[.)])\s+")]
    private static partial Regex ListMarker();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
