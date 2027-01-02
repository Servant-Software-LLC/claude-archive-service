using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace ClaudeArchive.Tests;

/// <summary>The real app over a temp Claude root and data dir.</summary>
public sealed class AppFactory : WebApplicationFactory<Program>
{
    public TestEnv Env { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Archive:ClaudeRoot", Env.ClaudeRoot);
        builder.UseSetting("Archive:DataDir", Env.DataDir);
        builder.UseSetting("Herdr:Enabled", "false");
        builder.UseSetting("Llm:Enabled", "false");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) Env.Dispose();
    }
}

public class HttpTests : IClassFixture<AppFactory>
{
    readonly AppFactory _app;
    public HttpTests(AppFactory app) => _app = app;

    [Fact]
    public async Task Status_reports_the_contract_and_the_data_dir()
    {
        var json = await _app.CreateClient().GetFromJsonAsync<JsonElement>("/api/status");
        Assert.Equal(1, json.GetProperty("contract_version").GetInt32());
        Assert.Equal(_app.Env.DataDir, json.GetProperty("data_dir").GetString());
    }

    [Fact]
    public async Task A_cross_origin_post_is_refused()
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/rescan");
        req.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await _app.CreateClient().SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task A_localhost_post_is_allowed()
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/rescan");
        req.Headers.Add("Origin", "https://localhost:5175");
        Assert.Equal(HttpStatusCode.Accepted, (await _app.CreateClient().SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task A_foreign_host_header_is_refused()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/status");
        req.Headers.Host = "attacker.example";
        Assert.Equal(HttpStatusCode.BadRequest, (await _app.CreateClient().SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Purge_rejects_a_bad_session_id()
    {
        var res = await _app.CreateClient().PostAsJsonAsync("/api/purge", new { session = "../../etc" });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    /// <summary>Write the fixture session and wait until the background loop has mirrored and indexed it.</summary>
    async Task<HttpClient> Indexed()
    {
        var c = _app.CreateClient();
        var rel = TestEnv.SessionRel(Fixtures.Session);
        if (!File.Exists(_app.Env.Src(rel))) _app.Env.Write(rel, Fixtures.FullSession());
        for (var i = 0; i < 200; i++)
        {
            await c.PostAsync("/api/rescan", null);
            var st = await c.GetFromJsonAsync<JsonElement>("/api/status");
            if (st.GetProperty("index").GetProperty("sessions").GetInt64() > 0) return c;
            await Task.Delay(50);
        }
        throw new TimeoutException("The session was never indexed");
    }

    [Fact]
    public async Task Search_returns_hits_with_refs()
    {
        var c = await Indexed();
        var hits = await c.GetFromJsonAsync<JsonElement>("/api/search?q=widget");
        Assert.True(hits.GetArrayLength() > 0);
        var first = hits[0];
        Assert.StartsWith("http://localhost/s/" + Fixtures.Session + "/", first.GetProperty("ref").GetString());
        Assert.Equal("repo", first.GetProperty("project").GetString());
    }

    [Fact]
    public async Task Search_leaves_tools_out_only_when_asked()
    {
        var c = await Indexed();
        async Task<List<string?>> Kinds(string query) => (await c.GetFromJsonAsync<JsonElement>("/api/search?q=logrotate" + query))
            .EnumerateArray().Select(h => h.GetProperty("kind").GetString()).ToList();
        Assert.Contains("tool_use", await Kinds(""));
        Assert.DoesNotContain("tool_use", await Kinds("&tools=false"));
        Assert.Contains("tool_use", await Kinds("&tools=false&kind=tool_use"));
    }

    [Fact]
    public async Task Search_with_bad_syntax_still_answers()
    {
        var c = await Indexed();
        var res = await c.GetAsync("/api/search?q=%22widget");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Sessions_projects_and_changed_since()
    {
        var c = await Indexed();
        var sessions = await c.GetFromJsonAsync<JsonElement>("/api/sessions");
        var s = sessions.EnumerateArray().Single(x => x.GetProperty("id").GetString() == Fixtures.Session);
        Assert.Equal("Widget log rotation", s.GetProperty("title").GetString());
        var updated = s.GetProperty("updated_at").GetDouble();
        Assert.DoesNotContain((await c.GetFromJsonAsync<JsonElement>($"/api/sessions?changed_since={updated.ToString(System.Globalization.CultureInfo.InvariantCulture)}")).EnumerateArray(),
            x => x.GetProperty("id").GetString() == Fixtures.Session);
        Assert.Single((await c.GetFromJsonAsync<JsonElement>("/api/projects")).EnumerateArray());
        var one = await c.GetFromJsonAsync<JsonElement>($"/api/session/{Fixtures.Session}?condensed=true");
        Assert.True(one.GetProperty("messages").GetArrayLength() > 0);
        Assert.False(one.GetProperty("session").TryGetProperty("raw_path", out _));
    }

    [Fact]
    public async Task A_message_ref_gives_markdown_with_the_target_marked()
    {
        var c = await Indexed();
        var md = await c.GetStringAsync($"/s/{Fixtures.Session}/a-text?n=2");
        Assert.Contains("# Widget log rotation", md);
        Assert.Contains("► Claude", md);
        Assert.Contains("cron job", md);
        Assert.Contains($"/s/{Fixtures.Session}/a-tool", md);
    }

    [Fact]
    public async Task A_session_ref_gives_markdown_and_a_browser_gets_the_page()
    {
        var c = await Indexed();
        var md = await c.GetStringAsync($"/s/{Fixtures.Session}");
        Assert.Contains("How do I rotate the widget logs?", md);
        Assert.Contains("`Bash: logrotate -f /etc/widget.conf`", md);
        var req = new HttpRequestMessage(HttpMethod.Get, $"/s/{Fixtures.Session}");
        req.Headers.Add("Accept", "text/html");
        var res = await c.SendAsync(req);
        Assert.Equal("text/html", res.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Unknown_or_malformed_refs_are_refused()
    {
        var c = await Indexed();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/s/not-a-session")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/s/bbbbbbbb-0000-0000-0000-000000000000")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/s/{Fixtures.Session}/no-such-uuid")).StatusCode);
    }

    [Fact]
    public async Task Raw_download_is_redacted_and_never_has_credential_records_removed_silently()
    {
        var c = await Indexed();
        var raw = await c.GetStringAsync($"/raw/{Fixtures.Session}");
        Assert.Contains("hyperdrive-state", raw);
        Assert.Equal(Fixtures.SessionOrder.Length, raw.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task Status_reports_the_index()
    {
        var c = await Indexed();
        var st = await c.GetFromJsonAsync<JsonElement>("/api/status");
        Assert.Contains(st.GetProperty("unknown_record_types").EnumerateArray(), t => t.GetProperty("type").GetString() == "hyperdrive-state");
        Assert.True(st.GetProperty("parse_error_count").GetInt64() >= 1);
    }

    [Fact]
    public async Task Recent_lists_turns_with_refs_and_the_tools_they_ran()
    {
        var c = await Indexed();
        var turns = await c.GetFromJsonAsync<JsonElement>("/api/recent");
        var t = turns.EnumerateArray().Single(x => x.GetProperty("prompt_uuid").GetString() == "u-prompt");
        Assert.Equal("reply", t.GetProperty("ended").GetString());
        Assert.Contains("cron job", t.GetProperty("reply_text").GetString());
        Assert.EndsWith("/a-text", t.GetProperty("reply_ref").GetString());
        var tools = await c.GetFromJsonAsync<JsonElement>($"/api/turn/{t.GetProperty("id").GetInt64()}/tools");
        Assert.Equal("Bash: logrotate -f /etc/widget.conf", tools[0].GetProperty("text").GetString());
        var latest = await c.GetFromJsonAsync<JsonElement>("/api/recent?group=session");
        Assert.Single(latest.EnumerateArray(), x => x.GetProperty("session_id").GetString() == Fixtures.Session);
    }

    [Fact]
    public async Task Recent_stream_pushes_new_turns()
    {
        var c = await Indexed();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var res = await c.GetAsync("/api/recent/stream", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(cts.Token));
        Assert.Equal(": connected", await reader.ReadLineAsync(cts.Token));

        _app.Env.Write(TestEnv.SessionRel("dddddddd-0000-0000-0000-000000000004"),
            Fixtures.Line("user-prompt").Replace("u-prompt", "u-new").Replace("How do I rotate the widget logs?", "And the gadget logs?"));
        await c.PostAsync("/api/rescan", null, cts.Token);
        string? line;
        while ((line = await reader.ReadLineAsync(cts.Token)) != null && !line.StartsWith("data: ")) { }
        Assert.Contains("And the gadget logs?", line);
    }

    [Fact]
    public async Task The_dashboard_and_its_icon_are_served()
    {
        var c = _app.CreateClient();
        var html = await c.GetStringAsync("/");
        Assert.Contains("<title>Claude Archive</title>", html);
        Assert.Contains("/api/recent/stream", html);
        var icon = await c.GetAsync("/favicon.svg");
        Assert.Equal("image/svg+xml", icon.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task A_session_page_can_open_at_a_message()
    {
        var c = await Indexed();
        var page = await c.GetFromJsonAsync<JsonElement>($"/api/session/{Fixtures.Session}?at=a-text&limit=5");
        Assert.Contains(page.GetProperty("messages").EnumerateArray(), m => m.GetProperty("uuid").GetString() == "a-text");
        Assert.True(page.GetProperty("offset").GetInt32() >= 0);
    }

    [Fact]
    public async Task Find_source_over_http()
    {
        var c = await Indexed();
        var hits = await (await c.PostAsJsonAsync("/api/find-source", new { text = "Done: the widget logs are rotated. Want me to add a cron job?" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.EndsWith("/a-text", hits[0].GetProperty("ref").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/find-source", new { text = " " })).StatusCode);
    }

    [Fact]
    public async Task Open_in_herdr_is_post_only_and_refuses_cross_origin()
    {
        var c = await Indexed();
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/session/{Fixtures.Session}/open");
        req.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(req)).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await c.GetAsync($"/api/session/{Fixtures.Session}/open")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/api/session/agent-x/open", null)).StatusCode);
        var live = await c.GetFromJsonAsync<JsonElement>("/api/live");
        Assert.False(live.GetProperty("enabled").GetBoolean()); // the test host disables herdr
    }

    [Fact]
    public async Task Digest_loops_and_saved_searches_over_http()
    {
        var c = await Indexed();
        _app.Env.Write(TestEnv.SessionRel(Fixtures.OfferSession), Fixtures.OfferTranscript());
        for (var i = 0; i < 200 && (await c.GetStringAsync("/api/loops?status=all")).Length < 3; i++)
        {
            await c.PostAsync("/api/rescan", null);
            await Task.Delay(50);
        }
        var digest = await c.GetFromJsonAsync<JsonElement>("/api/digest?since=2020-01-01");
        Assert.True(digest.GetProperty("activity").GetArrayLength() > 0);
        var loops = await c.GetFromJsonAsync<JsonElement>("/api/loops?status=all");
        var offer = loops.EnumerateArray().First(l => l.GetProperty("kind").GetString() == "offer");
        Assert.Equal(Fixtures.OfferSession, offer.GetProperty("session_id").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync($"/api/loops/{offer.GetProperty("id").GetInt64()}", new { status = "dismissed" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync($"/api/loops/{offer.GetProperty("id").GetInt64()}", new { status = "done" })).StatusCode);
        var saved = await (await c.PostAsJsonAsync("/api/saved-searches", new { q = "widget" })).Content.ReadFromJsonAsync<JsonElement>();
        var id = saved.GetProperty("id").GetInt64();
        Assert.Contains((await c.GetFromJsonAsync<JsonElement>("/api/saved-searches")).EnumerateArray(), s => s.GetProperty("id").GetInt64() == id);
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsync("/api/digest/seen", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await c.DeleteAsync($"/api/saved-searches/{id}")).StatusCode);
    }

    [Fact]
    public async Task Summary_and_insights_endpoints_work_without_a_model()
    {
        var c = await Indexed();
        var missing = await c.GetAsync($"/api/summary/{Fixtures.Session}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.False((await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("llm").GetProperty("enabled").GetBoolean());
        var made = await c.PostAsync($"/api/summary/{Fixtures.Session}", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, made.StatusCode);
        Assert.Contains("off", (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        var insights = await c.GetFromJsonAsync<JsonElement>("/api/insights");
        Assert.Equal(JsonValueKind.Null, insights.GetProperty("themes").ValueKind);
        Assert.Equal(JsonValueKind.Array, insights.GetProperty("open_loops").ValueKind);
        var status = await c.GetFromJsonAsync<JsonElement>("/api/status");
        Assert.False(status.GetProperty("llm").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Stats_count_sessions_subagents_and_tokens()
    {
        var c = await Indexed();
        var rel = $"projects/{TestEnv.Project}/{Fixtures.Session}/subagents/agent-s1.jsonl";
        _app.Env.Write(rel, Fixtures.Line("assistant-text").Replace("\"a-text\"", "\"a-sub\"").Replace("msg_2", "msg_sub"));
        JsonElement stats = default;
        for (var i = 0; i < 200; i++)
        {
            await c.PostAsync("/api/rescan", null);
            stats = await c.GetFromJsonAsync<JsonElement>("/api/stats?days=3650");
            if (stats.GetProperty("totals").GetProperty("subagents").GetInt64() > 0) break;
            await Task.Delay(50);
        }
        var totals = stats.GetProperty("totals");
        Assert.True(totals.GetProperty("sessions").GetInt64() >= 1);
        Assert.True(totals.GetProperty("subagents").GetInt64() >= 1); // subagents are real usage and are counted
        Assert.True(totals.GetProperty("output").GetInt64() > 0);
        Assert.Contains(stats.GetProperty("per_project").EnumerateArray(), p => p.GetProperty("project").GetString() == "repo");
        Assert.NotEmpty(stats.GetProperty("per_model").EnumerateArray());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", stats.GetProperty("per_day")[0].GetProperty("day").GetString());
    }
}
