using System.Text.Json;

namespace ClaudeArchive.Tests;

public class FindSourceTests : IDisposable
{
    readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    // A Claude answer as stored: markdown with bold, code, a link and a list.
    const string Answer = """
        The **rotation job** fails because `logrotate` runs before the widget service has flushed its buffers, so the
        last few hundred lines of each file are lost. Move the job to run after `widget-flush.timer` and give it a
        `postrotate` hook that sends SIGHUP, as described in the [widget operations guide](https://example.com/widget/ops).

        Two smaller things I noticed while reading the config:
        - The `maxsize` of 50M is ignored because `daily` takes precedence; drop one of them.
        - Compression should use `delaycompress` so the newest rotated file stays readable by the collector.
        """;

    // The same answer after a round trip through Slack: bold is single stars, backticks and the link target are gone,
    // the lines wrap differently, quotes are smart and the bullets are •.
    const string SlackPaste = """
        The *rotation job* fails because logrotate runs before the widget service has flushed its buffers, so the last few hundred
        lines of each file are lost. Move the job to run after widget-flush.timer and give it a postrotate hook that sends SIGHUP,
        as described in the widget operations guide.
        Two smaller things I noticed while reading the config:
        • The maxsize of 50M is ignored because daily takes precedence; drop one of them.
        • Compression should use delaycompress so the newest rotated file stays readable by the collector.
        """;

    static string Line(string sid, string uuid, string role, string text, string ts) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["type"] = role, ["uuid"] = uuid, ["sessionId"] = sid, ["cwd"] = "/Users/test/repo", ["timestamp"] = ts,
        ["message"] = role == "user"
            ? new { role, content = (object)text }
            : new { role, content = (object)new[] { new { type = "text", text } } },
    }) + "\n";

    void Index()
    {
        _env.NewMirror().Scan();
        new Indexer(_env.Paths, _env.Db).Run();
    }

    [Theory]
    [InlineData("**Bold** and `code`", "bold and code")]
    [InlineData("“smart” ‘quotes’ — dash…", "\"smart\" 'quotes' - dash...")]
    [InlineData("- one\n• two\n3. three", "one two three")]
    [InlineData("see [the guide](https://example.com/x)", "see the guide")]
    [InlineData("line\r\n  wrapped\tlines", "line wrapped lines")]
    public void Normalizes_markdown_and_slack_differences(string input, string expected) =>
        Assert.Equal(expected, FindSource.Normalize(input));

    [Fact]
    public void The_paste_and_the_original_normalize_alike_word_for_word()
    {
        var a = FindSource.Normalize(Answer).Split(' ');
        var b = FindSource.Normalize(SlackPaste).Split(' ');
        Assert.Equal(a, b);
    }

    [Fact]
    public void Picks_up_to_five_distinct_windows()
    {
        var w = FindSource.Windows(SlackPaste);
        Assert.InRange(w.Count, 3, 5);
        Assert.All(w, x => Assert.Equal(8, x.Split(' ').Length));
        Assert.Equal(w.Count, w.Distinct().Count());
        Assert.Equal(["short paste here"], FindSource.Windows("Short *paste* here"));
        Assert.Empty(FindSource.Windows("hi"));
    }

    [Fact]
    public void A_slack_round_tripped_answer_finds_its_original_message_first()
    {
        const string sid = "eeeeeeee-0000-0000-0000-000000000005", other = "ffffffff-0000-0000-0000-000000000006";
        _env.Write(TestEnv.SessionRel(sid),
            Line(sid, "p1", "user", "Why does the rotation job lose lines?", "2026-12-01T10:00:00Z") +
            Line(sid, "decoy1", "assistant", "The rotation job runs daily. The widget service writes its logs to /var/log/widget.", "2026-12-01T10:00:05Z") +
            Line(sid, "answer", "assistant", Answer, "2026-12-01T10:01:00Z") +
            Line(sid, "decoy2", "assistant", "Compression should use gzip. The collector reads the newest file every minute.", "2026-12-01T10:02:00Z"));
        // Later, in another session, the user pasted the answer back into a prompt.
        _env.Write(TestEnv.SessionRel(other),
            Line(other, "q1", "user", "Earlier you said:\n" + SlackPaste + "\nIs that still right?", "2026-12-05T09:00:00Z"));
        Index();

        var hits = FindSource.Find(_env.Db, SlackPaste);
        var top = hits[0];
        Assert.Equal((sid, "answer"), (top.SessionId, top.Uuid));
        Assert.Equal(1.0, top.Confidence);
        Assert.Equal("q1", hits[1].Uuid); // the quote ranks below the original
        Assert.DoesNotContain(hits, h => h.Uuid.StartsWith("decoy") && h.Confidence >= 0.5);
    }

    [Fact]
    public void A_partial_paste_still_finds_the_message()
    {
        const string sid = "eeeeeeee-0000-0000-0000-000000000005";
        _env.Write(TestEnv.SessionRel(sid), Line(sid, "answer", "assistant", Answer, "2026-12-01T10:01:00Z"));
        Index();
        var hit = Assert.Single(FindSource.Find(_env.Db, "Compression should use delaycompress so the newest rotated file stays readable"));
        Assert.Equal("answer", hit.Uuid);
    }

    [Fact]
    public void Deleted_messages_leave_the_trigram_index()
    {
        const string sid = "eeeeeeee-0000-0000-0000-000000000005";
        _env.Write(TestEnv.SessionRel(sid), Line(sid, "answer", "assistant", Answer, "2026-12-01T10:01:00Z"));
        Index();
        _env.Db.DeleteSession(sid);
        Assert.Empty(FindSource.Find(_env.Db, SlackPaste));
    }
}
