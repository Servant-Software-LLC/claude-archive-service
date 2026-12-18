using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace ClaudeArchive.Tests;

/// <summary>The MCP server end to end: a real MCP client over the app's HTTP endpoint.</summary>
public class McpTests : IClassFixture<AppFactory>
{
    readonly AppFactory _app;
    public McpTests(AppFactory app) => _app = app;

    async Task<McpClient> Client()
    {
        var http = _app.CreateClient();
        var rel = TestEnv.SessionRel(Fixtures.Session);
        if (!File.Exists(_app.Env.Src(rel))) _app.Env.Write(rel, Fixtures.FullSession());
        for (var i = 0; i < 200 && _app.Services.GetService(typeof(Db)) is Db db && db.Session(Fixtures.Session) == null; i++)
        {
            await http.PostAsync("/api/rescan", null);
            await Task.Delay(50);
        }
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp") }, http);
        return await McpClient.CreateAsync(transport);
    }

    static async Task<string> Call(McpClient c, string tool, Dictionary<string, object?>? args = null)
    {
        var r = await c.CallToolAsync(tool, args ?? []);
        Assert.NotEqual(true, r.IsError);
        return string.Concat(r.Content.OfType<TextContentBlock>().Select(t => t.Text));
    }

    [Fact]
    public async Task Lists_the_tools_with_documented_search_syntax()
    {
        await using var c = await Client();
        var tools = await c.ListToolsAsync();
        Assert.Superset(new HashSet<string> { "get_status", "search_messages", "list_sessions", "list_projects", "read_session", "read_message", "search_prompts", "recent_activity", "find_source", "locate_session", "get_digest", "list_open_loops", "get_session_summary", "get_insights" },
            tools.Select(t => t.Name).ToHashSet());
        var search = tools.Single(t => t.Name == "search_messages");
        Assert.Contains("FTS5", search.Description);
        Assert.Contains("/s/<session>/<uuid>", search.Description);
    }

    [Fact]
    public async Task Answers_which_session_discussed_a_topic_and_what_was_decided()
    {
        await using var c = await Client();
        Assert.Matches(@"Sessions: \d+ main", await Call(c, "get_status")); // the app is shared: other tests add sessions

        // Which session did we discuss widget logs in?
        var hits = await Call(c, "search_messages", new() { ["query"] = "widget logs", ["group_by_session"] = true });
        Assert.Contains("Widget log rotation", hits);
        var reference = hits.Split('\n').First(l => l.TrimStart().StartsWith("ref:")).Trim()["ref: ".Length..];

        // ... and what was decided?
        var message = await Call(c, "read_message", new() { ["ref"] = reference, ["context"] = 10 });
        Assert.Contains("►", message);
        Assert.Contains("logs are rotated", message);

        var session = await Call(c, "read_session", new() { ["session"] = reference });
        Assert.Contains("`Bash: logrotate -f /etc/widget.conf`", session);
        Assert.DoesNotContain("rotated 3 files", session); // tool results are left out of the condensed view
        Assert.Contains("rotated 3 files", await Call(c, "read_session", new() { ["session"] = Fixtures.Session, ["full"] = true }));
    }

    [Fact]
    public async Task Browsing_tools_answer()
    {
        await using var c = await Client();
        Assert.Contains("Widget log rotation", await Call(c, "list_sessions", new() { ["project"] = "repo" }));
        Assert.Contains("repo: 1 sessions", await Call(c, "list_projects"));
        Assert.Matches(@"^\d+ hits", await Call(c, "search_messages", new() { ["query"] = "widget", ["count_only"] = true }));
        Assert.Contains("NOTE:", await Call(c, "search_messages", new() { ["query"] = "nonexistentword" }));
        Assert.Contains("Not a message ref", await Call(c, "read_message", new() { ["ref"] = "../../etc/passwd" }));
        Assert.Equal("No prompts.", await Call(c, "search_prompts", new() { ["query"] = "widget" }));
    }

    [Fact]
    public async Task Find_source_finds_a_reply_from_a_paste()
    {
        await using var c = await Client();
        var text = await Call(c, "find_source", new() { ["text"] = "Done: the *widget* logs are rotated. Want me to add a cron job?" });
        Assert.StartsWith("100%", text);
        Assert.Contains("/a-text", text);
    }

    [Fact]
    public async Task Locate_session_gives_the_resume_command()
    {
        await using var c = await Client();
        var text = await Call(c, "locate_session", new() { ["session"] = Fixtures.Session });
        Assert.Contains($"claude --resume {Fixtures.Session}", text);
    }

    [Fact]
    public async Task Digest_and_open_loops_answer()
    {
        await using var c = await Client();
        _app.Env.Write(TestEnv.SessionRel(Fixtures.OfferSession), Fixtures.OfferTranscript());
        var http = _app.CreateClient();
        for (var i = 0; i < 200 && (await http.GetStringAsync("/api/loops?status=all")).Length < 3; i++)
        {
            await http.PostAsync("/api/rescan", null);
            await Task.Delay(50);
        }
        var digest = await Call(c, "get_digest", new() { ["since"] = "2020-01-01" });
        Assert.Contains("## Sessions awaiting a reply", digest);
        Assert.Contains("repo:", digest);
        var loops = await Call(c, "list_open_loops", new() { ["status"] = "all" });
        Assert.Contains("possible offer: Want me to add a cron job?", loops);
        Assert.Contains(Fixtures.OfferSession + "/a-offer", loops);
        Assert.Contains("ref: http://localhost", loops);
    }

    [Fact]
    public async Task Without_a_model_summary_and_insights_say_so()
    {
        await using var c = await Client();
        Assert.Contains($"No summary of {Fixtures.Session} yet", await Call(c, "get_session_summary", new() { ["session"] = Fixtures.Session }));
        Assert.Contains("No session", await Call(c, "get_session_summary", new() { ["session"] = "not-a-session" }));
        var insights = await Call(c, "get_insights");
        Assert.Contains("No insights yet", insights);
        Assert.Contains("possible open loops", insights);
    }

    [Fact]
    public async Task Recent_activity_shows_turns()
    {
        await using var c = await Client();
        var text = await Call(c, "recent_activity", new() { ["since"] = "2020-01-01" });
        Assert.Contains("prompt: How do I rotate the widget logs?", text);
        Assert.Contains("1 tool calls", text);
    }

    [Theory]
    [InlineData("http://localhost:5176/s/aaaaaaaa-0000-0000-0000-000000000001/a-text?n=3", "aaaaaaaa-0000-0000-0000-000000000001", "a-text")]
    [InlineData("aaaaaaaa-0000-0000-0000-000000000001/u1", "aaaaaaaa-0000-0000-0000-000000000001", "u1")]
    [InlineData("agent-a1b2", "agent-a1b2", null)]
    [InlineData("../etc", null, null)]
    public void Parses_refs(string input, string? session, string? uuid) =>
        Assert.Equal((session, uuid), ArchiveTools.ParseRef(input));
}
