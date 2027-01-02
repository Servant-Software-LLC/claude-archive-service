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

    /// <summary>today, 24h, 7d, a number of hours (6h), or a date.</summary>
    public static double? Since(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var now = DateTimeOffset.Now;
        if (s == "today") return new DateTimeOffset(now.Date, now.Offset).ToUnixTimeSeconds();
        if (s.Length > 1 && (s[^1] is 'h' or 'd') && int.TryParse(s[..^1], out var n))
            return now.ToUnixTimeSeconds() - n * (s[^1] == 'h' ? 3600 : 86400);
        return Time(s);
    }

    public static List<Dictionary<string, object?>> TurnRows(string baseUrl, List<Dictionary<string, object?>> rows, LiveSessions live)
    {
        var liveIds = live.SessionIds.ToHashSet();
        foreach (var r in rows)
        {
            var sid = (string)r["session_id"]!;
            r["prompt_ref"] = Markdown.Ref(baseUrl, sid, (string)r["prompt_uuid"]!);
            r["reply_ref"] = r["reply_uuid"] is string ru ? Markdown.Ref(baseUrl, sid, ru) : null;
            r["live"] = liveIds.Contains(sid);
            r["pane"] = live.Pane(sid);
        }
        return rows;
    }

    static IResult Reply(OpenResult r) => r.Ok ? Results.Ok(r) : Results.UnprocessableEntity(r);

    static bool WantsHtml(HttpRequest r) => r.Headers.Accept.ToString().Contains("text/html");

    public static void Map(WebApplication app)
    {
        var db = app.Services.GetRequiredService<Db>();
        var md = app.Services.GetRequiredService<Markdown>();
        var headless = app.Services.GetRequiredService<Headless>();
        // headless=false leaves headless runs (claude -p, the SDK, temporary folders) out; by default they are included.
        (string, object?)[] Hl(bool? include) => headless.Args(include != false);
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
            string? kind, string? branch, string? model, bool? meta, bool? thinking, bool? subagents, bool? tools, string? sort, int? limit, int? offset,
            LiveSessions live, bool? live_only, bool? headless) =>
        {
            var f = new SearchFilter
            {
                Q = q, Project = project, Session = session, From = Time(from), To = Time(to, endOfDay: true), Role = role, Kind = kind,
                Branch = branch, Model = model, IncludeMeta = meta == true, IncludeThinking = thinking == true,
                IncludeSubagents = subagents != false, IncludeTools = tools != false, Recent = sort == "recent", Limit = limit ?? 50, Offset = offset ?? 0,
                SessionIds = live_only == true ? live.SessionIds : null, Headless = Hl(headless),
            };
            try { return Results.Ok(WithRefs(BaseUrl(req), db.Search(f))); }
            catch (SqliteException e) { return Results.BadRequest($"Bad search syntax (FTS5): {e.Message}"); }
        });

        app.MapGet("/api/sessions", (HttpRequest req, string? project, string? from, string? to, string? q, string? kind, string? branch,
            double? changed_since, int? limit, int? offset, LiveSessions live, bool? live_only, bool? headless) =>
            WithRefs(BaseUrl(req), db.Sessions(project, Time(from), Time(to, true), q, kind == "all" ? null : kind ?? "main", changed_since,
                branch, live_only == true ? live.SessionIds : null, limit ?? 100, offset ?? 0, Hl(headless))));

        app.MapGet("/api/session/{id}", (HttpRequest req, string id, int? offset, int? limit, bool? condensed, string? at) =>
        {
            if (!ValidSessionId(id) || db.Session(id) is not { } s) return Results.NotFound();
            // at=<uuid>: start the page a little before that message, so a ref opens in context.
            var start = offset ?? 0;
            if (at != null && db.OffsetOf(id, at) is { } target)
                start = (int)Math.Max(0, db.Count("SELECT COUNT(*) FROM messages WHERE session_id=$s AND raw_offset < $o", ("$s", id), ("$o", target))
                                         - Math.Min(50, (limit ?? 500) / 3));
            var rows = db.Transcript(id, start, limit ?? 500, condensed == true);
            s["ref"] = Markdown.Ref(BaseUrl(req), id);
            s["subagents"] = db.Query("SELECT id, title, agent_type, parent_tool_use_id, started_at, message_count FROM sessions WHERE parent_session_id=$p ORDER BY started_at", ("$p", id));
            var liveSessions = req.HttpContext.RequestServices.GetRequiredService<LiveSessions>();
            s["live"] = liveSessions.SessionIds.Contains(id);
            s["pane"] = liveSessions.Pane(id);
            s.Remove("raw_path");
            return Results.Ok(new { session = s, total = db.TranscriptCount(id, false), offset = start, messages = WithRefs(BaseUrl(req), rows) });
        });

        app.MapGet("/api/projects", (bool? headless) => db.Projects(Hl(headless)));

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

        // ---- find source: where did this paste come from? ----

        app.MapPost("/api/find-source", (HttpRequest req, FindSourceRequest body) =>
        {
            if (string.IsNullOrWhiteSpace(body.Text)) return Results.BadRequest("Paste some text");
            if (body.Text.Length > 200_000) return Results.BadRequest("Paste at most 200,000 characters");
            var hits = FindSource.Find(db, body.Text, body.Limit ?? 10);
            return Results.Ok(hits.Select(h => new
            {
                h.SessionId, h.Uuid, h.Role, h.Ts, h.Title, h.Project, h.Hits, h.Windows, h.Confidence,
                text = h.Text.Length > 600 ? h.Text[..600] + "…" : h.Text,
                @ref = Markdown.Ref(BaseUrl(req), h.SessionId, h.Uuid),
            }));
        });

        // ---- herdr: live panes, Focus, Open in herdr ----

        app.MapGet("/api/live", (HttpRequest req, Herdr herdr) =>
        {
            var panes = herdr.Live.Values.ToList();
            var sessions = db.Sessions(kind: null, ids: panes.Select(p => p.SessionId).ToList(), limit: 500).ToDictionary(s => (string)s["id"]!);
            return new
            {
                enabled = herdr.Enabled, last_poll = herdr.LastPoll, error = herdr.LastError, unmapped_panes = herdr.UnmappedPanes,
                panes = panes.OrderBy(p => p.WorkspaceLabel).ThenBy(p => p.TabLabel).Select(p => new
                {
                    pane = p, title = sessions.GetValueOrDefault(p.SessionId)?["title"], project = sessions.GetValueOrDefault(p.SessionId)?["project"],
                    last_activity = sessions.GetValueOrDefault(p.SessionId)?["ended_at"], @ref = Markdown.Ref(BaseUrl(req), p.SessionId),
                }),
            };
        });

        app.MapPost("/api/session/{id}/focus", (string id, Herdr herdr) =>
            !ValidSessionId(id) ? Results.BadRequest("Not a session id") : Reply(herdr.Focus(id)));

        // Launches processes: POST only, behind the Origin/Host checks; every argument comes from the database.
        app.MapPost("/api/session/{id}/open", async (string id, Herdr herdr) =>
            !Guid.TryParse(id, out _) ? Results.BadRequest("Not a session id") : Reply(await Task.Run(() => herdr.Open(id))));

        // ---- Digest, open loops, saved searches ----

        app.MapGet("/api/digest", (HttpRequest req, Digest digest, string? since) => digest.Build(BaseUrl(req), Since(since)));
        app.MapPost("/api/digest/seen", (Digest digest) => { digest.MarkAllSeen(); return Results.NoContent(); });

        app.MapGet("/api/loops", (HttpRequest req, Digest digest, string? status, string? project, string? kind) =>
            digest.Loops(BaseUrl(req), status == "all" ? null : status ?? "open", project, kind is { Length: > 0 } k ? k.Split(',') : null, null, 500));
        app.MapPost("/api/loops/{id:long}", (long id, LoopUpdate body, Digest digest) =>
            digest.SetLoopStatus(id, body.Status) ? Results.NoContent() : Results.BadRequest("status must be open, resolved or dismissed, for a loop that exists"));

        app.MapGet("/api/saved-searches", (HttpRequest req, Digest digest) => digest.SavedSearches(BaseUrl(req)));
        app.MapPost("/api/saved-searches", (SavedSearchRequest body, Digest digest) =>
            string.IsNullOrWhiteSpace(body.Q) ? Results.BadRequest("q is required")
                : Results.Ok(new { id = digest.SaveSearch(string.IsNullOrWhiteSpace(body.Name) ? body.Q : body.Name, body.Q, body.Project, body.Kind) }));
        app.MapDelete("/api/saved-searches/{id:long}", (long id) =>
            db.Exec("DELETE FROM saved_searches WHERE id=$i", ("$i", id)) > 0 ? Results.NoContent() : Results.NotFound());
        app.MapPost("/api/saved-searches/{id:long}/seen", (long id) =>
            db.Exec("UPDATE saved_searches SET seen_until=$t WHERE id=$i", ("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0), ("$i", id)) > 0
                ? Results.NoContent() : Results.NotFound());

        // ---- Local AI: summaries and insights ----

        app.MapGet("/api/summary/{id}", (string id, Summaries summaries, LocalLlm llm) =>
        {
            if (!ValidSessionId(id)) return Results.BadRequest("Not a session id");
            if (summaries.Get(id) is not { } row) return Results.NotFound(new { error = "No summary yet.", llm = llm.State });
            return Results.Ok(new
            {
                summary = JsonDocument.Parse((string)row["json"]!).RootElement, through_uuid = row["through_uuid"], model = row["model"],
                created = row["created"], stale = summaries.Stale(id, (string)row["through_uuid"]!),
            });
        });
        app.MapPost("/api/summary/{id}", async (string id, Summaries summaries, CancellationToken ct) =>
        {
            if (!ValidSessionId(id)) return Results.BadRequest("Not a session id");
            var (summary, error) = await summaries.Summarise(id, ct);
            return error is null ? Results.Ok(new { summary }) : Results.UnprocessableEntity(new { error });
        });

        app.MapGet("/api/insights", (HttpRequest req, Insights insights, Digest digest, LocalLlm llm) =>
        {
            var stored = insights.Read(BaseUrl(req));
            return new
            {
                themes = stored.Items.GetValueOrDefault("themes"), decisions = stored.Items.GetValueOrDefault("decisions"),
                interesting = stored.Items.GetValueOrDefault("interesting"), created = stored.Created, model = stored.Model,
                refreshing = insights.Refreshing, error = insights.LastError, llm = llm.State,
                open_loops = digest.Loops(BaseUrl(req), "open", limit: 500),
            };
        });
        app.MapPost("/api/insights/refresh", (Insights insights) =>
        {
            if (insights.Refreshing) return Results.Conflict(new { error = "Already refreshing." });
            _ = Task.Run(() => insights.Refresh());
            return Results.Accepted("/api/insights");
        });

        // ---- Stats ----

        app.MapGet("/api/stats", (int? days) => db.Stats(Math.Clamp(days ?? 30, 1, 3650)));

        // ---- Recent feed ----

        RecentFilter Recent(string? q, string? project, string? since, string? before, bool? live_only, bool? subagents, string? group,
            int? limit, LiveSessions live, bool? headless) => new()
        {
            Q = string.IsNullOrWhiteSpace(q) ? null : q, Project = string.IsNullOrWhiteSpace(project) ? null : project,
            Since = Since(since), Before = Time(before), SessionIds = live_only == true ? live.SessionIds : null,
            IncludeSubagents = subagents == true, LatestPerSession = group == "session", Limit = limit ?? 50, Headless = Hl(headless),
        };

        app.MapGet("/api/recent", (HttpRequest req, string? q, string? project, string? since, string? before, bool? live_only,
            bool? subagents, string? group, int? limit, LiveSessions live, bool? headless) =>
            TurnRows(BaseUrl(req), db.Recent(Recent(q, project, since, before, live_only, subagents, group, limit, live, headless)), live));

        // Server-sent events: each event carries the turns (matching the same filters) that were added or changed.
        app.MapGet("/api/recent/stream", async (HttpContext ctx, string? q, string? project, bool? live_only, bool? subagents,
            Turns turns, LiveSessions live, bool? headless) =>
        {
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            var (reader, sub) = turns.Subscribe();
            using var _ = sub;
            var ct = ctx.RequestAborted;
            await ctx.Response.WriteAsync(": connected\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var wait = reader.WaitToReadAsync(ct).AsTask();
                    if (await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(20), ct)) != wait)
                    {
                        await ctx.Response.WriteAsync(": keep-alive\n\n", ct); // keeps proxies and browsers from timing out
                        await ctx.Response.Body.FlushAsync(ct);
                        continue;
                    }
                    if (!await wait) break;
                    var ids = new HashSet<long>();
                    while (reader.TryRead(out var batch)) ids.UnionWith(batch);
                    var rows = db.Recent(Recent(q, project, null, null, live_only, subagents, null, 500, live, headless) with { Ids = ids });
                    if (rows.Count == 0) continue;
                    await ctx.Response.WriteAsync($"event: turns\ndata: {JsonSerializer.Serialize(TurnRows(BaseUrl(ctx.Request), rows, live))}\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException) { }
        });

        app.MapGet("/api/turn/{id:long}/tools", (HttpRequest req, long id) =>
        {
            var rows = db.TurnTools(id);
            var session = db.Scalar("SELECT session_id FROM turns WHERE id=$i", ("$i", id)) as string;
            foreach (var r in rows) r["ref"] = session == null ? null : Markdown.Ref(BaseUrl(req), session, (string)r["uuid"]!);
            return rows;
        });

        app.MapPost("/api/reindex", (Archiver archiver) => { archiver.RequestReindex(); return Results.Accepted(); });
    }
}

sealed record FindSourceRequest(string Text, int? Limit);
sealed record LoopUpdate(string Status);
sealed record SavedSearchRequest(string? Name, string Q, string? Project, string? Kind);
