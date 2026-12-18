using System.Text.Json;

namespace ClaudeArchive.Tests;

public class MirrorTests
{
    const string Sid = "11111111-1111-1111-1111-111111111111";
    static readonly string Rel = TestEnv.SessionRel(Sid);

    [Fact]
    public void Copies_whole_lines_and_writes_the_manifest()
    {
        using var env = new TestEnv();
        env.Write(Rel, TestEnv.Line(1) + TestEnv.Line(2) + "{\"type\":\"user\",\"half");
        var r = env.NewMirror().Scan();

        Assert.Equal(TestEnv.Line(1) + TestEnv.Line(2), File.ReadAllText(env.Raw(Rel)));
        var change = Assert.Single(r.Changes);
        Assert.Equal((0L, false), (change.From, change.Rewritten));

        var manifest = JsonDocument.Parse(File.ReadAllText(env.Paths.ManifestPath)).RootElement;
        Assert.Equal(1, manifest.GetProperty("contract_version").GetInt32());
        Assert.Equal(env.ClaudeRoot, manifest.GetProperty("source_root").GetString());
        Assert.True(manifest.TryGetProperty("last_complete_scan", out _));
    }

    [Fact]
    public void Appends_incrementally_from_the_last_offset()
    {
        using var env = new TestEnv();
        env.Write(Rel, TestEnv.Line(1));
        var m = env.NewMirror();
        m.Scan();
        var first = new FileInfo(env.Raw(Rel)).Length;

        env.Append(Rel, TestEnv.Line(2) + TestEnv.Line(3));
        var r = m.Scan();

        var c = Assert.Single(r.Changes);
        Assert.Equal(first, c.From);
        Assert.False(c.Rewritten);
        Assert.Equal(File.ReadAllText(env.Src(Rel)), File.ReadAllText(env.Raw(Rel)));
        Assert.Empty(m.Scan().Changes); // nothing new
    }

    [Fact]
    public void Copies_a_dangling_tail_once_the_file_has_gone_quiet()
    {
        using var env = new TestEnv();
        env.Write(Rel, TestEnv.Line(1) + "{\"tail\":1}");
        var m = env.NewMirror(TimeSpan.FromMinutes(10));
        m.Scan();
        Assert.Equal(TestEnv.Line(1), File.ReadAllText(env.Raw(Rel)));

        env.Now = env.Now.AddMinutes(11);
        m.Scan();
        Assert.Equal(TestEnv.Line(1) + "{\"tail\":1}", File.ReadAllText(env.Raw(Rel)));
    }

    [Fact]
    public void A_rewritten_file_keeps_the_previous_copy()
    {
        using var env = new TestEnv();
        env.Write(Rel, TestEnv.Line(1) + TestEnv.Line(2));
        var m = env.NewMirror();
        m.Scan();

        env.Write(Rel, TestEnv.Line(9));
        var r = m.Scan();

        Assert.True(Assert.Single(r.Changes).Rewritten);
        Assert.Equal(TestEnv.Line(9), File.ReadAllText(env.Raw(Rel)));
        var kept = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(env.Raw(Rel))!, Sid + ".jsonl.superseded-*"));
        Assert.Equal(TestEnv.Line(1) + TestEnv.Line(2), File.ReadAllText(kept));
    }

    [Fact]
    public void A_truncated_file_is_treated_as_rewritten()
    {
        using var env = new TestEnv();
        env.Write(Rel, TestEnv.Line(1) + TestEnv.Line(2));
        var m = env.NewMirror();
        m.Scan();

        env.Write(Rel, TestEnv.Line(1));
        Assert.True(Assert.Single(m.Scan().Changes).Rewritten);
        Assert.Equal(TestEnv.Line(1), File.ReadAllText(env.Raw(Rel)));
    }

    [Fact]
    public void Deleting_the_source_keeps_the_archive()
    {
        using var env = new TestEnv();
        env.Write(Rel, TestEnv.Line(1));
        var m = env.NewMirror();
        m.Scan();

        File.Delete(env.Src(Rel));
        var r = m.Scan();

        Assert.Equal(1, r.Deleted);
        Assert.Equal(TestEnv.Line(1), File.ReadAllText(env.Raw(Rel)));
        Assert.NotNull(env.Db.Scalar("SELECT source_deleted_at FROM files_seen WHERE path=$p", ("$p", Rel)));

        env.Write(Rel, TestEnv.Line(1) + TestEnv.Line(2)); // the session was restored and resumed
        m.Scan();
        Assert.Null(env.Db.Scalar("SELECT source_deleted_at FROM files_seen WHERE path=$p", ("$p", Rel)));
    }

    [Fact]
    public void A_restart_resumes_from_the_stored_offsets()
    {
        using var env = new TestEnv();
        env.Write(Rel, TestEnv.Line(1));
        env.NewMirror().Scan();
        var len = new FileInfo(env.Raw(Rel)).Length;

        env.Append(Rel, TestEnv.Line(2));
        var r = env.NewMirror().Scan(); // a new process: same db and mirror, fresh Mirror instance

        var c = Assert.Single(r.Changes);
        Assert.Equal(len, c.From);
        Assert.Equal(File.ReadAllText(env.Src(Rel)), File.ReadAllText(env.Raw(Rel)));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(env.Raw(Rel))!, "*.superseded-*"));
    }

    [Fact]
    public async Task A_concurrent_reader_never_sees_a_partial_line()
    {
        using var env = new TestEnv();
        env.Write(Rel, "");
        var m = env.NewMirror();
        using var stop = new CancellationTokenSource();
        var failures = new List<string>();

        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 400; i++)
            {
                var line = TestEnv.Line(i);
                var half = line.Length / 2;
                env.Append(Rel, line[..half]); // Claude Code writing a line in pieces
                env.Append(Rel, line[half..]);
            }
        });
        var scanner = Task.Run(() => { while (!writer.IsCompleted) m.Scan(); m.Scan(); });
        var reader = Task.Run(() =>
        {
            while (!scanner.IsCompleted)
            {
                if (!File.Exists(env.Raw(Rel))) continue;
                string text;
                try { text = File.ReadAllText(env.Raw(Rel)); } catch (IOException) { continue; }
                if (text.Length > 0 && !text.EndsWith('\n')) lock (failures) failures.Add("ends mid-line");
                foreach (var l in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    try { JsonDocument.Parse(l).Dispose(); } catch (JsonException) { lock (failures) failures.Add(l); }
            }
        });
        await Task.WhenAll(writer, scanner, reader);

        Assert.Empty(failures);
        Assert.Equal(File.ReadAllText(env.Src(Rel)), File.ReadAllText(env.Raw(Rel)));
    }

    [Fact]
    public void Mirrors_subagents_meta_tool_results_memory_and_history()
    {
        using var env = new TestEnv();
        var dir = $"projects/{TestEnv.Project}/{Sid}";
        env.Write($"{dir}/subagents/agent-a1.jsonl", TestEnv.Line(1));
        env.Write($"{dir}/subagents/agent-a1.meta.json", "{\"agentType\":\"Explore\",\"finished\":false}");
        env.Write($"{dir}/tool-results/out.txt", "big output");
        env.Write($"projects/{TestEnv.Project}/memory/MEMORY.md", "- note");
        env.Write("history.jsonl", "{\"display\":\"hi\",\"timestamp\":1,\"project\":\"/x\",\"sessionId\":\"s\"}\n");
        env.Write($"projects/{TestEnv.Project}/secret.key", "nope");

        var m = env.NewMirror();
        m.Scan();
        foreach (var rel in new[] { $"{dir}/subagents/agent-a1.jsonl", $"{dir}/subagents/agent-a1.meta.json", $"{dir}/tool-results/out.txt",
                     $"projects/{TestEnv.Project}/memory/MEMORY.md", "history.jsonl" })
            Assert.Equal(File.ReadAllText(env.Src(rel)), File.ReadAllText(env.Raw(rel)));
        Assert.False(File.Exists(env.Raw($"projects/{TestEnv.Project}/secret.key")));

        env.Write($"{dir}/subagents/agent-a1.meta.json", "{\"agentType\":\"Explore\",\"finished\":true}", DateTime.UtcNow.AddSeconds(5));
        m.Scan();
        Assert.Contains("\"finished\":true", File.ReadAllText(env.Raw($"{dir}/subagents/agent-a1.meta.json")));
    }

    [Fact]
    public void The_mirror_keeps_the_source_modification_time()
    {
        using var env = new TestEnv();
        var when = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        env.Write(Rel, TestEnv.Line(1), when);
        env.NewMirror().Scan();
        Assert.Equal(when, File.GetLastWriteTimeUtc(env.Raw(Rel)));
    }
}
