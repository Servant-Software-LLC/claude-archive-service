using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeArchive;

/// <summary>
/// One pass over the last week's numbered session summaries: themes, decisions and the most interesting findings, each
/// item {title, summary, refs[]} pointing back at sessions. Rebuilt daily, or on Refresh. Without a local model the
/// rest of the archive keeps working and the open loops (heuristic ones included) still show.
/// </summary>
sealed class Insights(Db db, ILlm llm, IConfiguration cfg, ILogger<Insights>? log = null) : BackgroundService
{
    public static readonly string[] Kinds = ["themes", "decisions", "interesting"];

    static JsonObject Items() => JsonNode.Parse("""
        {"type": "array", "items": {"type": "object", "additionalProperties": false, "required": ["title", "summary", "refs"],
          "properties": {"title": {"type": "string"}, "summary": {"type": "string"}, "refs": {"type": "array", "items": {"type": "integer"}}}}}
        """)!.AsObject();

    public static readonly JsonObject Schema = new()
    {
        ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("themes", "decisions", "interesting"),
        ["properties"] = new JsonObject { ["themes"] = Items(), ["decisions"] = Items(), ["interesting"] = Items() },
    };

    const string System = """
        You read numbered one-line summaries of a week of Claude Code sessions, with their decisions, and report to their
        owner. Use only what the summaries say, and cite them by number in refs.
        - themes: what most of the week's work went into, at most 6, related sessions merged into one item.
        - decisions: decisions made across sessions, newest first, at most 12, one per item.
        - interesting: notable discoveries, gotchas and approaches worth reusing, at most 6.
        Titles at most 8 words; summaries 1 to 3 plain sentences.
        """;

    public Func<double> Clock { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    public bool Refreshing { get; private set; }
    public string? LastError { get; private set; }
    readonly SemaphoreSlim _one = new(1, 1);

    public double? Built => db.Scalar("SELECT MIN(created) FROM insights") as double?;

    /// <summary>Stored insights with refs resolved to session links.</summary>
    public Stored Read(string baseUrl)
    {
        var items = new Dictionary<string, List<Item>>();
        double? created = null;
        string? model = null;
        foreach (var r in db.Query("SELECT kind, json, created, model FROM insights"))
        {
            items[(string)r["kind"]!] = JsonNode.Parse((string)r["json"]!)!.AsArray().Select(i => new Item(
                i?["title"]?.GetValue<string>() ?? "", i?["summary"]?.GetValue<string>() ?? "",
                (i?["refs"] as JsonArray ?? []).Select(x => x?.GetValue<string>()).OfType<string>()
                    .Select(sid => new ItemRef(sid, db.Scalar("SELECT title FROM sessions WHERE id=$s", ("$s", sid)) as string, Markdown.Ref(baseUrl, sid)))
                    .ToList())).ToList();
            created = r["created"] as double?;
            model = r["model"] as string;
        }
        return new Stored(items, created, model);
    }

    public sealed record ItemRef(string SessionId, string? Title, string Ref);
    public sealed record Item(string Title, string Summary, List<ItemRef> Refs);
    public sealed record Stored(Dictionary<string, List<Item>> Items, double? Created, string? Model);

    /// <summary>Rebuild from the summaries of sessions active in the last Insights:Days days.</summary>
    public async Task<string?> Refresh(CancellationToken ct = default)
    {
        if (!await _one.WaitAsync(0, ct)) return "Already refreshing.";
        Refreshing = true;
        try
        {
            if (await llm.Unavailable(ct) is { } why) return LastError = why;
            var rows = db.Query("""
                SELECT s.id, s.ended_at, p.display_name AS project, ss.json FROM session_summaries ss
                JOIN sessions s ON s.id = ss.session_id LEFT JOIN projects p ON p.id = s.project_id
                WHERE s.ended_at >= $since ORDER BY s.ended_at DESC LIMIT 200
                """, ("$since", Clock() - cfg.GetValue("Insights:Days", 7) * 86400.0));
            if (rows.Count == 0) return LastError = "No session summaries from the last week yet.";
            var budget = await llm.BudgetChars(ct);
            var sb = new StringBuilder();
            for (var i = 0; i < rows.Count; i++)
            {
                var s = JsonNode.Parse((string)rows[i]["json"]!)!;
                var line = new StringBuilder($"[{i + 1}] {DateTimeOffset.FromUnixTimeMilliseconds((long)((double)rows[i]["ended_at"]! * 1000)):yyyy-MM-dd} " +
                                             $"{rows[i]["project"]} · {s["title"]}: {s["one_line"]} ({s["outcome"]})");
                foreach (var d in (s["decisions"] as JsonArray ?? []).Take(4)) line.Append($"\n    decided: {d}");
                if (sb.Length + line.Length > budget) break;
                sb.AppendLine(line.ToString());
            }
            var json = await llm.Json(System, Redact.Text(sb.ToString()), "insights", Schema, ct);
            if (json is not { } result) return LastError = "The model gave no usable answer.";
            var now = Clock();
            db.InTransaction((c, tx) =>
            {
                foreach (var kind in Kinds)
                {
                    // Numbers become session ids; numbers the model invented are dropped.
                    var items = new JsonArray();
                    if (result.TryGetProperty(kind, out var list) && list.ValueKind == JsonValueKind.Array)
                        foreach (var item in list.EnumerateArray())
                        {
                            var refs = new JsonArray();
                            if (item.TryGetProperty("refs", out var rs) && rs.ValueKind == JsonValueKind.Array)
                                foreach (var n in rs.EnumerateArray())
                                    if (n.TryGetInt32(out var k) && k >= 1 && k <= rows.Count) refs.Add((string)rows[k - 1]["id"]!);
                            items.Add(new JsonObject
                            {
                                ["title"] = Parser.Str(item, "title") ?? "", ["summary"] = Parser.Str(item, "summary") ?? "", ["refs"] = refs,
                            });
                        }
                    using var cmd = Db.Cmd(c, "INSERT OR REPLACE INTO insights(kind, json, created, model) VALUES($k, $j, $t, $m)",
                        [("$k", kind), ("$j", items.ToJsonString()), ("$t", now), ("$m", llm.Model)], tx);
                    cmd.ExecuteNonQuery();
                }
            });
            return LastError = null;
        }
        finally
        {
            Refreshing = false;
            _one.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!cfg.GetValue("Llm:Enabled", true)) return;
        await Task.Delay(TimeSpan.FromMinutes(cfg.GetValue("Insights:StartDelayMinutes", 10)), stop);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (Built is not { } built || Clock() - built > 86400)
                    if (await Refresh(stop) is { } error) log?.LogInformation("Insights not rebuilt: {Error}", error);
            }
            catch (Exception e) when (e is not OperationCanceledException) { log?.LogError(e, "Insights refresh failed"); }
            await Task.Delay(TimeSpan.FromHours(1), stop);
        }
    }
}
