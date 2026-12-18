using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ClaudeArchive;

static class Api
{
    /// <summary>yyyy-MM-dd (local day) or any ISO date-time, as unix seconds.</summary>
    public static double? Time(string? s, bool endOfDay = false)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var d))
            return new DateTimeOffset(endOfDay ? d.AddDays(1) : d).ToUnixTimeSeconds();
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t))
            return t.ToUnixTimeMilliseconds() / 1000.0;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    public static string BaseUrl(HttpRequest r) => $"{r.Scheme}://{r.Host}";

    public static bool ValidSessionId(string id) => Db.SessionIdPattern().IsMatch(id);

    public static List<Dictionary<string, object?>> WithRefs(string baseUrl, List<Dictionary<string, object?>> rows)
    {
        foreach (var row in rows)
            row["ref"] = row.TryGetValue("uuid", out var u) && u is string uuid
                ? Markdown.Ref(baseUrl, (string)row["session_id"]!, uuid)
                : Markdown.Ref(baseUrl, (string)row["id"]!);
        return rows;
    }

    static bool WantsHtml(HttpRequest r) => r.Headers.Accept.ToString().Contains("text/html");

    public static void Map(WebApplication app)
    {
        var db = app.Services.GetRequiredService<Db>();
        var md = app.Services.GetRequiredService<Markdown>();
        var index = Path.Combine(app.Environment.WebRootPath ?? "wwwroot", "index.html");

        // ---- refs: a browser gets the dashboard opened there; curl and agents get markdown ----

        app.MapGet("/s/{session}", (HttpRequest req, string session, int? offset, int? limit, bool? full) =>
        {
            if (WantsHtml(req)) return Results.File(index, "text/html");
            if (!ValidSessionId(session)) return Results.BadRequest("Not a session id");
            return md.SessionView(BaseUrl(req), session, offset ?? 0, limit ?? 200, full != true) is { } view
                ? Results.Text(view, "text/markdown; charset=utf-8")
                : Results.NotFound($"No archived session {session}");
        });

        app.MapGet("/s/{session}/{uuid}", (HttpRequest req, string session, string uuid, int? n, bool? full) =>
        {
            if (WantsHtml(req)) return Results.File(index, "text/html");
            if (!ValidSessionId(session)) return Results.BadRequest("Not a session id");
            // A ref may name the parent session of a subagent message; find where the message lives.
            var holder = db.OffsetOf(session, uuid) != null ? session : db.SessionOfMessage(uuid);
            return holder != null && md.MessageView(BaseUrl(req), holder, uuid, n ?? 8, full != true) is { } view
                ? Results.Text(view, "text/markdown; charset=utf-8")
                : Results.NotFound($"No archived message {session}/{uuid}");
        });

        // ---- search and browse ----

        app.MapGet("/api/search", (HttpRequest req, string? q, string? project, string? session, string? from, string? to, string? role,
            string? kind, string? branch, string? model, bool? meta, bool? thinking, bool? subagents, string? sort, int? limit, int? offset,
            LiveSessions live, bool? live_only) =>
        {
            var f = new SearchFilter
            {
                Q = q, Project = project, Session = session, From = Time(from), To = Time(to, endOfDay: true), Role = role, Kind = kind,
                Branch = branch, Model = model, IncludeMeta = meta == true, IncludeThinking = thinking == true,
                IncludeSubagents = subagents != false, Recent = sort == "recent", Limit = limit ?? 50, Offset = offset ?? 0,
                SessionIds = live_only == true ? live.SessionIds : null,
            };
            try { return Results.Ok(WithRefs(BaseUrl(req), db.Search(f))); }
            catch (SqliteException e) { return Results.BadRequest($"Bad search syntax (FTS5): {e.Message}"); }
        });

        app.MapGet("/api/sessions", (HttpRequest req, string? project, string? from, string? to, string? q, string? kind, string? branch,
            double? changed_since, int? limit, int? offset, LiveSessions live, bool? live_only) =>
            WithRefs(BaseUrl(req), db.Sessions(project, Time(from), Time(to, true), q, kind == "all" ? null : kind ?? "main", changed_since,
                branch, live_only == true ? live.SessionIds : null, limit ?? 100, offset ?? 0)));

        app.MapGet("/api/session/{id}", (HttpRequest req, string id, int? offset, int? limit, bool? condensed) =>
        {
            if (!ValidSessionId(id) || db.Session(id) is not { } s) return Results.NotFound();
            var rows = db.Transcript(id, offset ?? 0, limit ?? 500, condensed == true);
            s["ref"] = Markdown.Ref(BaseUrl(req), id);
            s["subagents"] = db.Query("SELECT id, title, agent_type, started_at, message_count FROM sessions WHERE parent_session_id=$p ORDER BY started_at", ("$p", id));
            s.Remove("raw_path");
            return Results.Ok(new { session = s, total = db.TranscriptCount(id, false), messages = WithRefs(BaseUrl(req), rows) });
        });

        app.MapGet("/api/projects", () => db.Projects());

        app.MapGet("/api/prompts", (string? q, string? project, int? limit) =>
        {
            try { return Results.Ok(db.Prompts(q, project, limit ?? 100)); }
            catch (SqliteException e) { return Results.BadRequest($"Bad search syntax (FTS5): {e.Message}"); }
        });

        // The archived transcript, line by line through the redactor. The verbatim copy stays on disk in data/raw/.
        app.MapGet("/raw/{session}", async (string session, HttpResponse res, ArchivePaths paths) =>
        {
            if (!ValidSessionId(session) || db.Session(session)?["raw_path"] is not string rel) { res.StatusCode = 404; return; }
            var path = paths.Mirror(rel);
            if (!File.Exists(path)) { res.StatusCode = 404; return; }
            res.ContentType = "application/x-ndjson; charset=utf-8";
            res.Headers.ContentDisposition = $"attachment; filename=\"{session}.jsonl\"";
            await using var w = new StreamWriter(res.Body, new UTF8Encoding(false));
            foreach (var (_, line) in LineReader.Read(path, 0, new FileInfo(path).Length))
                await w.WriteLineAsync(Redact.Text(Encoding.UTF8.GetString(line)));
        });

        app.MapPost("/api/reindex", (Archiver archiver) => { archiver.RequestReindex(); return Results.Accepted(); });
    }
}
