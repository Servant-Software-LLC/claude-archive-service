using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace ClaudeArchive.Tests;

public class OpenLoopTests : IDisposable
{
    readonly TestEnv _env = new();
    const string Sid = "dddddddd-1111-0000-0000-000000000001";
    static readonly string Rel = TestEnv.SessionRel(Sid);
    int _t;
    string _cwd = "/Users/test/repo", _entrypoint = "cli";
    double _now = DateTimeOffset.Parse("2026-12-02T12:00:00Z").ToUnixTimeSeconds();

    public void Dispose() => _env.Dispose();

    string Ts() => $"2026-12-02T10:{_t / 60:00}:{_t++ % 60:00}.000Z";

    string Rec(string type, string uuid, object content) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["type"] = type, ["uuid"] = uuid, ["sessionId"] = Sid, ["cwd"] = _cwd, ["entrypoint"] = _entrypoint, ["timestamp"] = Ts(),
        ["message"] = type == "user" ? new { role = "user", content } : new { id = "m-" + uuid, role = "assistant", content, model = "claude-opus-5-5" },
    }) + "\n";

    string Prompt(string uuid, string text) => Rec("user", uuid, text);
    string Reply(string uuid, string text) => Rec("assistant", uuid, new[] { new { type = "text", text } });
    string Call(string uuid, string tool, string id, object input) => Rec("assistant", uuid, new[] { new { type = "tool_use", id, name = tool, input } });
    string Result(string uuid, string id, string text) => Rec("user", uuid, new[] { new { type = "tool_result", tool_use_id = id, content = text } });

    OpenLoops Loops(Dictionary<string, string?>? settings = null) =>
        new(_env.Db, _env.Paths, new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build()) { Clock = () => _now };

    List<Dictionary<string, object?>> Run(string transcript, bool append = false, OpenLoops? loops = null)
    {
        if (append) _env.Append(Rel, transcript); else _env.Write(Rel, transcript);
        _env.NewMirror().Scan();
        var turns = new Turns(_env.Db);
        loops ??= Loops();
        var indexer = new Indexer(_env.Paths, _env.Db);
        indexer.SessionsChanged += s => { turns.Rebuild(s); loops.Detect(s); };
        indexer.Run();
        return _env.Db.Query("SELECT * FROM open_loops ORDER BY id");
    }

    static Dictionary<string, object?> Open(List<Dictionary<string, object?>> rows, string kind) =>
        Assert.Single(rows, r => (string)r["kind"]! == kind && (string)r["status"]! == "open");

    [Theory]
    [InlineData("All done. Which branch should I push to?", "question")]
    [InlineData("The tests pass.\n\nWant me to open a PR?", "offer")]
    [InlineData("I fixed it. Should I also update the docs?", "offer")]
    [InlineData("Fixed.\n\nWhat do you think about renaming it, given the new scope (and the old one)", null)]
    [InlineData("Done: the logs rotate nightly.", null)]
    [InlineData("Run this:\n\n```\nls?\n```", null)]
    public void Classifies_the_final_reply(string reply, string? kind) =>
        Assert.Equal(kind, OpenLoops.Classify(reply)?.Kind);

    [Fact]
    public void A_final_question_is_a_lead_and_a_new_prompt_resolves_it()
    {
        var rows = Run(Prompt("p1", "fix the build") + Reply("r1", "Fixed. Should I push it?"));
        Assert.Equal("r1", Open(rows, "offer")["ref_uuid"]);

        rows = Run(Prompt("p2", "yes push it") + Reply("r2", "Pushed."), append: true);
        var old = Assert.Single(rows);
        Assert.Equal("resolved", old["status"]); // a reply, not proof the work was done
    }

    [Fact]
    public void An_unanswered_AskUserQuestion_is_awaiting_a_reply()
    {
        var rows = Run(Prompt("p1", "plan it") + Call("a1", "AskUserQuestion", "toolu_q", new { questions = new[] { new { question = "Which database?" } } }));
        var loop = Open(rows, "unanswered_question");
        Assert.Equal("a1", loop["ref_uuid"]);

        // Answered: the loop goes away.
        rows = Run(Result("a1r", "toolu_q", "Postgres") + Reply("r1", "Postgres it is."), append: true);
        Assert.DoesNotContain(rows, r => (string)r["kind"]! == "unanswered_question" && (string)r["status"]! == "open");
    }

    [Fact]
    public void Unfinished_tasks_are_a_todo_and_finishing_them_clears_it()
    {
        var t = Prompt("p1", "do three things")
                + Call("c1", "TaskCreate", "toolu_1", new { subject = "Write the parser", description = "x" }) + Result("c1r", "toolu_1", "Task #1 created successfully: Write the parser")
                + Call("c2", "TaskCreate", "toolu_2", new { subject = "Add tests", description = "x" }) + Result("c2r", "toolu_2", "Task #2 created successfully: Add tests")
                + Call("u1", "TaskUpdate", "toolu_3", new { taskId = "1", status = "completed" }) + Result("u1r", "toolu_3", "Updated task #1 status")
                + Reply("r1", "Parser done; tests next.");
        var todo = Open(Run(t), "todo");
        Assert.Equal("Unfinished tasks: Add tests", todo["text"]);

        var rows = Run(Call("u2", "TaskUpdate", "toolu_4", new { taskId = "2", status = "completed" }) + Result("u2r", "toolu_4", "Updated task #2 status")
                       + Reply("r2", "All done."), append: true);
        Assert.DoesNotContain(rows, r => (string)r["kind"]! == "todo" && (string)r["status"]! == "open");
    }

    [Fact]
    public void TodoWrite_lists_are_read_too()
    {
        var todo = Open(Run(Prompt("p1", "go") + Call("c1", "TodoWrite", "toolu_1", new { todos = new[]
        {
            new { content = "Step one", status = "completed" }, new { content = "Step two", status = "in_progress" },
        } }) + Result("c1r", "toolu_1", "ok") + Reply("r1", "Working on it.")), "todo");
        Assert.Equal("Unfinished tasks: Step two", todo["text"]);
    }

    [Fact]
    public void Interrupted_only_once_idle()
    {
        var transcript = Prompt("p1", "refactor the module") + Call("a1", "Bash", "toolu_1", new { command = "ls" });
        _now = DateTimeOffset.Parse("2026-12-02T10:10:00Z").ToUnixTimeSeconds(); // ten minutes later: maybe still working
        Assert.Empty(Run(transcript));

        _now = DateTimeOffset.Parse("2026-12-02T11:00:00Z").ToUnixTimeSeconds(); // an hour later
        var loops = Loops();
        loops.DetectRecent();
        Assert.Equal("p1", Open(_env.Db.Query("SELECT * FROM open_loops"), "interrupted")["ref_uuid"]);
    }

    [Fact]
    public void A_live_session_is_never_called_interrupted()
    {
        var loops = Loops();
        loops.Live = () => [Sid];
        Assert.DoesNotContain(Run(Prompt("p1", "go") + Call("a1", "Bash", "toolu_1", new { command = "ls" }), loops: loops),
            r => (string)r["kind"]! == "interrupted");
    }

    [Theory]
    [InlineData("/tmp/scratch", "cli")]
    [InlineData("/private/var/folders/xy/T/run", "cli")]
    [InlineData("/Users/test/repo", "sdk-cli")]
    public void Noise_raises_no_loops(string cwd, string entrypoint)
    {
        _cwd = cwd;
        _entrypoint = entrypoint;
        Assert.Empty(Run(Prompt("p1", "x") + Reply("r1", "Done. Want me to continue?")));
    }

    [Fact]
    public void Configured_folders_are_excluded_and_a_user_only_session_too()
    {
        var loops = Loops(new() { ["OpenLoops:ExcludeFolders:0"] = "/Users/test" });
        Assert.Empty(Run(Prompt("p1", "x") + Reply("r1", "Want me to continue?"), loops: loops));
        Assert.Empty(Run(Prompt("p1", "only the user spoke")));
    }

    [Fact]
    public void A_compaction_summary_is_never_a_prompt_with_no_reply()
    {
        _now = DateTimeOffset.Parse("2026-12-03T10:00:00Z").ToUnixTimeSeconds();
        var compact = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "user", ["uuid"] = "s1", ["sessionId"] = Sid, ["cwd"] = _cwd, ["isCompactSummary"] = true, ["timestamp"] = Ts(),
            ["message"] = new { role = "user", content = "This session is being continued from a previous conversation. Summary: ..." },
        }) + "\n";
        Assert.Empty(Run(Prompt("p1", "x") + Reply("r1", "Done.") + compact));
    }

    [Fact]
    public void A_dismissed_loop_stays_dismissed_when_detected_again()
    {
        var rows = Run(Prompt("p1", "x") + Reply("r1", "Done. Want me to continue?"));
        var id = (long)Open(rows, "offer")["id"]!;
        var digest = new Digest(_env.Db, new Herdr(new ConfigurationBuilder().Build(), _env.Paths, _env.Db), Loops(), new ConfigurationBuilder().Build());
        Assert.True(digest.SetLoopStatus(id, "dismissed"));
        Loops().Detect([Sid]);
        Assert.Equal("dismissed", _env.Db.Scalar("SELECT status FROM open_loops WHERE id=$i", ("$i", id)));
        Assert.False(digest.SetLoopStatus(id, "done")); // there is no "done"
    }

    [Fact]
    public void Digest_since_and_saved_searches()
    {
        Run(Prompt("p1", "rotate the widget logs") + Call("a1", "AskUserQuestion", "toolu_q", new { questions = new[] { new { question = "Daily or weekly?" } } }));
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Herdr:Enabled"] = "false" }).Build();
        var digest = new Digest(_env.Db, new Herdr(cfg, _env.Paths, _env.Db), Loops(), cfg) { Clock = () => _now };

        // No marker: the last 7 days.
        Assert.Equal(_now - 7 * 86400, digest.Seen);
        var awaiting = Assert.Single(digest.Awaiting("http://x"));
        Assert.Equal("unanswered_question", awaiting["kind"]);
        Assert.Equal(DateTimeOffset.Parse("2026-12-02T10:00:01Z").ToUnixTimeSeconds(), (double)awaiting["created"]!); // when it was asked, not when detected
        Assert.Equal(["repo"], digest.Activity(digest.Seen).Select(a => (string)a["project"]!));

        var id = digest.SaveSearch("widget", "widget", null, null);
        // Saved now: the earlier match is not new.
        Assert.Equal(0L, digest.SavedSearches("http://x").Single()["new_matches"]);
        _env.Db.Exec("UPDATE saved_searches SET seen_until = 0 WHERE id=$i", ("$i", id));
        Assert.Equal(1L, digest.SavedSearches("http://x").Single()["new_matches"]);

        digest.MarkAllSeen();
        Assert.Equal(_now, digest.Seen);
        Assert.Equal(0L, digest.SavedSearches("http://x").Single()["new_matches"]);
        Assert.Empty(digest.Activity(digest.Seen));
    }

    [Fact]
    public void Activity_counts_headless_and_temp_sessions_without_listing_them()
    {
        Run(Prompt("p1", "x") + Reply("r1", "Done."));
        _entrypoint = "sdk-cli";
        var headless = "dddddddd-1111-0000-0000-000000000002";
        _env.Write(TestEnv.SessionRel(headless), Prompt("h1", "x").Replace(Sid, headless) + Reply("h2", "y").Replace(Sid, headless));
        _env.NewMirror().Scan();
        new Indexer(_env.Paths, _env.Db).Run();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Herdr:Enabled"] = "false" }).Build();
        var digest = new Digest(_env.Db, new Herdr(cfg, _env.Paths, _env.Db), Loops(), cfg) { Clock = () => _now };
        Assert.Equal((1, 1), (digest.Active(0).Kept.Count, digest.Active(0).Hidden));
        Assert.Equal(1L, Assert.Single(digest.Activity(0))["sessions_touched"]);
    }
}
