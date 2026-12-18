using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace ClaudeArchive.Tests;

/// <summary>Summaries and insights with a fake model that returns canned JSON and records what it was sent.</summary>
public class SummaryTests : IDisposable
{
    sealed class FakeLlm : ILlm
    {
        public string? Down;
        public int Budget = 100_000;
        public readonly List<(string System, string User)> Calls = [];
        public Func<string, string> Reply = _ => "{}";
        public string? Model => "fake-model";
        public Task<string?> Unavailable(CancellationToken ct = default) => Task.FromResult(Down);
        public Task<int> BudgetChars(CancellationToken ct = default) => Task.FromResult(Budget);

        public Task<JsonElement?> Json(string system, string user, string schemaName, JsonObject schema, CancellationToken ct = default)
        {
            Calls.Add((system, user));
            using var doc = JsonDocument.Parse(Reply(user));
            return Task.FromResult<JsonElement?>(doc.RootElement.Clone());
        }
    }

    readonly TestEnv _env = new();
    readonly FakeLlm _llm = new();
    const string Sid = "dddddddd-2222-0000-0000-000000000001";
    int _t;
    double _now = DateTimeOffset.Parse("2026-12-02T12:00:00Z").ToUnixTimeSeconds();

    public SummaryTests() => _llm.Reply = _ => Summary("Widget logs rotated", [new { kind = "follow_up", text = "Add a cron job for the rotation" }]);

    public void Dispose() => _env.Dispose();

    static string Summary(string title, object[] loops, string[]? files = null) => JsonSerializer.Serialize(new
    {
        title, one_line = "Rotated the widget logs with logrotate.", summary = "The goal was rotation. It was done.", outcome = "done",
        decisions = new[] { "Rotate nightly" }, open_loops = loops,
        artifacts = new { repos = Array.Empty<string>(), files = files ?? [], prs = Array.Empty<string>(), tickets = Array.Empty<string>() },
    });

    string Ts() => $"2026-12-02T10:{_t / 60:00}:{_t++ % 60:00}.000Z";

    string Rec(string type, string uuid, object content, string sid = Sid, bool compact = false) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["type"] = type, ["uuid"] = uuid, ["sessionId"] = sid, ["cwd"] = "/Users/test/repo", ["entrypoint"] = "cli", ["timestamp"] = Ts(),
        ["isCompactSummary"] = compact ? true : null,
        ["message"] = type == "user" ? new { role = "user", content } : new { id = "m-" + uuid, role = "assistant", content, model = "claude-opus-5-5" },
    }) + "\n";

    string Prompt(string uuid, string text) => Rec("user", uuid, text);
    string Reply(string uuid, string text) => Rec("assistant", uuid, new[] { new { type = "text", text } });
    string Thinking(string uuid, string text) => Rec("assistant", uuid, new[] { new { type = "thinking", thinking = text, signature = "s" } });
    string Call(string uuid, string tool, string id, object input) => Rec("assistant", uuid, new[] { new { type = "tool_use", id, name = tool, input } });
    string Result(string uuid, string id, string text) => Rec("user", uuid, new[] { new { type = "tool_result", tool_use_id = id, content = text } });

    string Transcript() => Prompt("p1", "Rotate the widget logs, see OPS-412")
        + Thinking("th1", "SECRET-THINKING should never reach the model")
        + Call("c1", "Bash", "toolu_1", new { command = "logrotate -f /etc/widget.conf" }) + Result("c1r", "toolu_1", "TOOL-OUTPUT rotated 3 files")
        + Call("c2", "Edit", "toolu_2", new { file_path = "/Users/test/repo/conf/widget.conf", old_string = "a", new_string = "b" }) + Result("c2r", "toolu_2", "ok")
        + Reply("r1", "Done: rotated. PR https://github.com/example/widgets/pull/7 is open.");

    void Index(string transcript, bool append = false, string sid = Sid)
    {
        if (append) _env.Append(TestEnv.SessionRel(sid), transcript); else _env.Write(TestEnv.SessionRel(sid), transcript);
        _env.NewMirror().Scan();
        new Indexer(_env.Paths, _env.Db).Run();
    }

    static IConfiguration Cfg() => new ConfigurationBuilder().Build();
    OpenLoops Loops() => new(_env.Db, _env.Paths, Cfg()) { Clock = () => _now };
    Summaries NewSummaries() => new(_env.Db, _llm, Loops(), Cfg()) { Clock = () => _now };

    [Fact]
    public async Task Summarises_a_condensed_transcript_without_tool_results_or_thinking()
    {
        Index(Transcript());
        var (summary, error) = await NewSummaries().Summarise(Sid);
        Assert.Null(error);
        Assert.Equal("Widget logs rotated", summary!.Value.GetProperty("title").GetString());

        var input = _llm.Calls.Single().User;
        Assert.Contains("USER: Rotate the widget logs", input);
        Assert.Contains("→ Bash: logrotate -f /etc/widget.conf", input);
        Assert.Contains("CLAUDE: Done: rotated.", input);
        Assert.DoesNotContain("TOOL-OUTPUT", input);
        Assert.DoesNotContain("SECRET-THINKING", input);
    }

    [Fact]
    public async Task Artifacts_from_the_transcript_are_kept_and_the_model_can_only_add()
    {
        Index(Transcript());
        _llm.Reply = _ => Summary("t", [], files: ["/Users/test/repo/README.md"]).Replace("\"tickets\":[]", "\"tickets\":[\"#4\",\"example/widgets#9\"]");
        var (summary, _) = await NewSummaries().Summarise(Sid);
        var a = summary!.Value.GetProperty("artifacts");
        string[] Get(string k) => a.GetProperty(k).EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Equal(["/Users/test/repo/conf/widget.conf", "/Users/test/repo/README.md"], Get("files"));
        Assert.Contains("https://github.com/example/widgets/pull/7", Get("prs"));
        Assert.Equal(["OPS-412", "example/widgets#9"], Get("tickets")); // a bare "#4" is dropped
        Assert.Equal(["repo"], Get("repos"));
    }

    [Fact]
    public async Task An_unchanged_session_is_not_summarised_again()
    {
        Index(Transcript());
        var s = NewSummaries();
        Assert.Equal([Sid], s.Due());
        await s.Summarise(Sid);
        Assert.Empty(s.Due());

        Index(Prompt("p2", "And the gadget logs?") + Reply("r2", "Rotated too."), append: true);
        _now += 3600;
        Assert.True(s.Stale(Sid, (string)s.Get(Sid)!["through_uuid"]!));
        Assert.Equal([Sid], s.Due());
    }

    [Fact]
    public void Due_waits_for_idle_and_skips_noise()
    {
        Index(Transcript());
        _now = DateTimeOffset.Parse("2026-12-02T10:10:00Z").ToUnixTimeSeconds(); // ten minutes after: maybe still going
        Assert.Empty(NewSummaries().Due());

        _now = DateTimeOffset.Parse("2026-12-03T10:00:00Z").ToUnixTimeSeconds();
        var headless = "dddddddd-2222-0000-0000-000000000002";
        Index(Rec("user", "h1", "x", headless).Replace("\"cli\"", "\"sdk-cli\"") + Rec("assistant", "h2", new[] { new { type = "text", text = "y" } }, headless).Replace("\"cli\"", "\"sdk-cli\""), sid: headless);
        Assert.Equal([Sid], NewSummaries().Due());
    }

    [Fact]
    public async Task A_compaction_summary_stands_in_for_the_turns_before_it()
    {
        Index(Prompt("p1", "Start the big refactor") + Reply("r1", "EARLY-DETAIL step one done")
              + Rec("user", "cs", "Summary of the conversation so far: the refactor is half done.", compact: true)
              + Prompt("p2", "Finish it") + Reply("r2", "Finished."));
        await NewSummaries().Summarise(Sid);
        var input = _llm.Calls.Single().User;
        Assert.Contains("USER: Start the big refactor", input); // the opening prompt still frames it
        Assert.Contains("compaction summary): Summary of the conversation so far", input);
        Assert.DoesNotContain("EARLY-DETAIL", input);
        Assert.Contains("USER: Finish it", input);
    }

    [Fact]
    public void Over_budget_keeps_the_opening_and_the_tail()
    {
        var text = "START " + new string('x', 5000) + " END";
        var fit = Summaries.Fit(text, 1000);
        Assert.True(fit.Length <= 1000);
        Assert.StartsWith("START", fit);
        Assert.EndsWith("END", fit);
        Assert.Contains("characters from the middle left out", fit);
    }

    [Fact]
    public async Task Secrets_are_redacted_before_the_model_sees_them()
    {
        Index(Prompt("p1", "use token ghp" + "_abcdefghijklmnopqrstuvwxyz0123456789 for the push") + Reply("r1", "Pushed."));
        await NewSummaries().Summarise(Sid);
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz0123456789", _llm.Calls.Single().User);
    }

    [Fact]
    public async Task Ai_open_loops_are_stored_and_a_dismissed_one_is_not_recreated()
    {
        Index(Transcript());
        var s = NewSummaries();
        await s.Summarise(Sid);
        var loop = Assert.Single(_env.Db.Query("SELECT * FROM open_loops WHERE source='ai'"));
        Assert.Equal(("follow_up", "Add a cron job for the rotation"), ((string)loop["kind"]!, (string)loop["text"]!));

        _env.Db.Exec("UPDATE open_loops SET status='dismissed' WHERE id=$i", ("$i", loop["id"]));
        _llm.Reply = _ => Summary("t", [new { kind = "follow_up", text = "add a CRON job for the rotation." }, new { kind = "todo", text = "Write tests" }]);
        await s.Summarise(Sid);
        var rows = _env.Db.Query("SELECT kind, status FROM open_loops WHERE source='ai' ORDER BY id");
        Assert.Equal([("follow_up", "dismissed"), ("todo", "open")], rows.Select(r => ((string)r["kind"]!, (string)r["status"]!)));
    }

    [Fact]
    public async Task Without_a_model_nothing_is_stored_and_the_reason_is_given()
    {
        Index(Transcript());
        _llm.Down = "Nothing answered at http://127.0.0.1:8098.";
        var (summary, error) = await NewSummaries().Summarise(Sid);
        Assert.Null(summary);
        Assert.Equal(_llm.Down, error);
        Assert.Equal(0L, _env.Db.Count("SELECT COUNT(*) FROM session_summaries"));
        Assert.Empty(_llm.Calls);
    }

    [Fact]
    public async Task Insights_map_numbered_refs_to_sessions_and_drop_invented_ones()
    {
        Index(Transcript());
        _now = DateTimeOffset.Parse("2026-12-03T10:00:00Z").ToUnixTimeSeconds();
        await NewSummaries().Summarise(Sid);
        _llm.Reply = user =>
        {
            Assert.Contains("[1] 2026-12-02 repo · Widget logs rotated: Rotated the widget logs with logrotate. (done)", user);
            Assert.Contains("decided: Rotate nightly", user);
            return """
                {"themes":[{"title":"Log hygiene","summary":"Rotation work.","refs":[1, 7]}],
                 "decisions":[{"title":"Nightly","summary":"Rotate nightly.","refs":[1]}],"interesting":[]}
                """;
        };
        var insights = new Insights(_env.Db, _llm, Cfg()) { Clock = () => _now };
        Assert.Null(await insights.Refresh());
        var read = insights.Read("http://localhost:5176");
        var theme = Assert.Single(read.Items["themes"]);
        Assert.Equal("Log hygiene", theme.Title);
        var r = Assert.Single(theme.Refs); // 7 was not a session in the list
        Assert.Equal((Sid, $"http://localhost:5176/s/{Sid}"), (r.SessionId, r.Ref));
        Assert.Empty(read.Items["interesting"]);
        Assert.Equal("fake-model", read.Model);
    }

    [Fact]
    public async Task Insights_without_summaries_or_model_say_why()
    {
        var insights = new Insights(_env.Db, _llm, Cfg()) { Clock = () => _now };
        Assert.Contains("No session summaries", await insights.Refresh());
        _llm.Down = "off";
        Assert.Equal("off", await insights.Refresh());
        Assert.Empty(insights.Read("http://x").Items);
    }
}
