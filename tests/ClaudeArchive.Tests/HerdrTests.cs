using Microsoft.Extensions.Configuration;

namespace ClaudeArchive.Tests;

/// <summary>herdr against a fake runner: no real tabs are opened. Pane, tab and workspace JSON is synthetic.</summary>
public class HerdrTests : IDisposable
{
    readonly TestEnv _env = new();
    readonly List<string[]> _calls = [];
    readonly Dictionary<string, (int, string, string)> _replies = [];
    Dictionary<string, int> _markers = [];
    const string Sid = Fixtures.Session, Live = "bbbbbbbb-0000-0000-0000-000000000002";
    readonly string _cwd;

    public HerdrTests()
    {
        _cwd = Path.Combine(_env.Root, "work", "it's repo"); // a quote in the path: argv keeps it intact
        Directory.CreateDirectory(_cwd);
        var line = Fixtures.FullSession().Replace("/Users/test/repo", _cwd.Replace("\\", "\\\\"));
        _env.Write(TestEnv.SessionRel(Sid), line);
        _env.Write($"projects/{TestEnv.Project}/{Sid}/subagents/agent-a1.jsonl", Fixtures.Line("assistant-text"));
        _env.Write($"projects/{TestEnv.Project}/{Sid}/tool-results/r1.txt", "result");
        _env.NewMirror().Scan();
        new Indexer(_env.Paths, _env.Db).Run();

        _replies["pane list"] = (0, $$$"""
            {"id":"1","result":{"type":"pane_list","panes":[
              {"pane_id":"p1","tab_id":"t1","workspace_id":"w1","agent":"claude","agent_status":"working","cwd":"/x","focused":false,
               "agent_session":{"agent":"claude","kind":"id","source":"herdr:claude","value":"{{{Live}}}"}},
              {"pane_id":"p2","tab_id":"t1","workspace_id":"w1","agent":"claude","agent_status":"blocked","cwd":"/y","focused":true},
              {"pane_id":"p3","tab_id":"t2","workspace_id":"w1","agent":null,"cwd":"/z"}]}}
            """, "");
        _replies["tab list"] = (0, """{"id":"2","result":{"type":"tab_list","tabs":[{"tab_id":"t1","label":"widget"},{"tab_id":"t2","label":"shell"}]}}""", "");
        _replies["workspace list"] = (0, """{"id":"3","result":{"type":"workspace_list","workspaces":[{"workspace_id":"w1","label":"main"}]}}""", "");
        _replies["pane process-info"] = (0, """{"id":"4","result":{"process_info":{"foreground_processes":[{"pid":4242,"name":"claude"}],"pane_id":"w1:p1"},"type":"pane_process_info"}}""", "");
        _replies["tab create"] = (0, """{"id":"5","result":{"type":"tab_created","tab":{"tab_id":"t9"},"root_pane":{"pane_id":"p9"}}}""", "");
        _replies["agent start"] = (0, """{"id":"6","result":{}}""", "");
        _replies["agent focus"] = (0, """{"id":"7","result":{}}""", "");
    }

    public void Dispose() => _env.Dispose();

    Herdr NewHerdr(bool enabled = true, string terminal = "", int shellReadySeconds = 15, Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Herdr:Enabled"] = enabled ? "true" : "false", ["Herdr:Path"] = "/fake/herdr", ["Herdr:TerminalApp"] = terminal,
            ["Herdr:ShellReadySeconds"] = shellReadySeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        foreach (var (k, v) in extra ?? []) settings[k] = v;
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new Herdr(cfg, _env.Paths, _env.Db)
        {
            Markers = () => _markers,
            Run = (exe, args, _) =>
            {
                _calls.Add([exe, .. args]);
                var key = string.Join(' ', args.Take(2));
                return _replies.TryGetValue(key, out var r) ? r : (1, "", $"unexpected: {key}");
            },
        };
    }

    [Fact]
    public void Maps_panes_to_sessions_by_agent_session_or_by_pid()
    {
        _markers = new() { ["cccccccc-0000-0000-0000-000000000003"] = 4242 };
        var live = NewHerdr().Poll();
        Assert.Equal(2, live.Count);
        var a = live[Live];
        Assert.Equal(("p1", "widget", "main", "working"), (a.PaneId, a.TabLabel, a.WorkspaceLabel, a.Status));
        var b = live["cccccccc-0000-0000-0000-000000000003"]; // no agent_session: found through the pane's pid
        Assert.Equal(("p2", "blocked"), (b.PaneId, b.Status));
        Assert.Contains(_calls, c => c.SequenceEqual(new[] { "/fake/herdr", "pane", "process-info", "--pane", "p2" }));
    }

    const string ById = "dddddddd-0000-0000-0000-000000000004", ByPath = "eeeeeeee-0000-0000-0000-000000000005", ByPid = "cccccccc-0000-0000-0000-000000000003";

    [Theory]
    [InlineData("""{"agent":"claude","kind":"id","source":"herdr:claude","value":"dddddddd-0000-0000-0000-000000000004"}""", ById)]
    [InlineData("""{"agent":"claude","kind":"path","source":"herdr:claude","value":"/h/.claude/projects/-h-repo/eeeeeeee-0000-0000-0000-000000000005.jsonl"}""", ByPath)]
    [InlineData("""{"agent":"claude","kind":"path","source":"herdr:claude","value":"/h/.claude/projects/-h-repo/notes.txt"}""", null)]
    [InlineData("""{"agent":"claude","kind":"id","source":"herdr:claude","value":""}""", null)]
    [InlineData("null", null)]
    public void Reads_agent_session_as_an_id_or_a_transcript_path(string json, string? expected)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(expected, Herdr.AgentSessionId(doc.RootElement));
    }

    [Fact]
    public void Maps_a_path_agent_session_and_falls_back_to_the_pid_when_it_is_unusable()
    {
        _replies["pane list"] = (0, $$$"""
            {"id":"1","result":{"type":"pane_list","panes":[
              {"pane_id":"p1","tab_id":"t1","workspace_id":"w1","agent":"claude","agent_status":"idle",
               "agent_session":{"agent":"claude","kind":"path","source":"herdr:claude","value":"/h/.claude/projects/-h-repo/{{{ByPath}}}.jsonl"}},
              {"pane_id":"p2","tab_id":"t1","workspace_id":"w1","agent":"claude","agent_status":"idle",
               "agent_session":{"agent":"claude","kind":"path","source":"herdr:claude","value":"/h/somewhere/else.log"}}]}}
            """, "");
        _markers = new() { [ByPid] = 4242 };
        var live = NewHerdr().Poll();
        Assert.Equal("p1", live[ByPath].PaneId);
        Assert.Equal("p2", live[ByPid].PaneId); // unusable path: found through the pane's pid instead of dropped
    }

    [Fact]
    public void Accepts_the_flat_process_info_shape_too()
    {
        _replies["pane process-info"] = (0, """{"id":"4","result":{"foreground_processes":[{"pid":4242,"name":"claude"}]}}""", "");
        _markers = new() { [ByPid] = 4242 };
        Assert.Equal("p2", NewHerdr().Poll()[ByPid].PaneId);
    }

    [Fact]
    public void Reports_failed_calls_and_unmatched_panes_instead_of_failing_silently()
    {
        var h = NewHerdr();
        var listing = _replies["pane list"];
        _replies["pane list"] = (1, "", "no herdr server running");
        Assert.Empty(h.Poll());
        Assert.Contains("no herdr server running", h.LastError);

        _replies["pane list"] = listing;
        _replies["pane process-info"] = (1, "", "pane gone");
        var live = h.Poll();
        Assert.Single(live); // the agent_session pane still maps
        Assert.Equal(1, h.UnmappedPanes); // the pid pane can't be matched
        Assert.Contains("process-info", h.LastError);
        Assert.Contains("pane gone", h.LastError);
    }

    [Fact]
    public void Without_herdr_nothing_is_live_and_nothing_runs()
    {
        Assert.Empty(NewHerdr(enabled: false).Poll());
        Assert.Empty(_calls);
    }

    [Fact]
    public void A_live_session_is_focused_not_reopened()
    {
        var h = NewHerdr(terminal: "SomeTerminal");
        _replies["pane list"] = (0, _replies["pane list"].Item2.Replace(Live, Sid), "");
        var r = h.Open(Sid);
        Assert.Equal("focused", r.Action);
        Assert.Contains(_calls, c => c.SequenceEqual(new[] { "/fake/herdr", "agent", "focus", "p1" }));
        Assert.Contains(_calls, c => c[0] == "/usr/bin/open" && c[1] == "-a" && c[2] == "SomeTerminal" || !OperatingSystem.IsMacOS());
        Assert.DoesNotContain(_calls, c => c.Length > 2 && c[1] == "tab" && c[2] == "create");
    }

    [Fact]
    public void Opens_a_new_tab_and_resumes_with_argv_built_from_the_database()
    {
        var r = NewHerdr().Open(Sid);
        Assert.Equal("opened", r.Action);
        var create = _calls.Single(c => c[1] == "tab" && c[2] == "create");
        Assert.Equal(new[] { "/fake/herdr", "tab", "create", "--cwd", _cwd, "--label", "it's repo", "--focus" }, create);
        var start = _calls.Single(c => c[1] == "agent" && c[2] == "start");
        Assert.Equal(new[] { "/fake/herdr", "agent", "start", "widget-log-rotation", "--kind", "claude", "--pane", "p9", "--", "--resume", Sid }, start);
    }

    [Fact]
    public void Refuses_a_session_running_outside_herdr()
    {
        _markers = new() { [Sid] = 999 };
        var r = NewHerdr().Open(Sid);
        Assert.Equal("error", r.Action);
        Assert.Contains("another terminal", r.Message);
        Assert.DoesNotContain(_calls, c => c.Length > 2 && c[1] == "tab" && c[2] == "create");
    }

    [Fact]
    public void Refuses_when_the_directory_is_gone()
    {
        Directory.Delete(_cwd);
        var r = NewHerdr().Open(Sid);
        Assert.Equal("error", r.Action);
        Assert.Contains(_cwd, r.Message);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("agent-a1")]
    [InlineData("99999999-0000-0000-0000-000000000009")]
    public void Rejects_bad_or_unknown_ids(string id)
    {
        Assert.Equal("error", NewHerdr().Open(id).Action);
        Assert.DoesNotContain(_calls, c => c.Length > 2 && c[1] == "tab" && c[2] == "create");
    }

    [Fact]
    public void Restores_only_missing_files_and_never_overwrites()
    {
        var main = _env.Src(TestEnv.SessionRel(Sid));
        File.Delete(main);
        File.Delete(_env.Src($"projects/{TestEnv.Project}/{Sid}/subagents/agent-a1.jsonl"));
        File.WriteAllText(_env.Src($"projects/{TestEnv.Project}/{Sid}/tool-results/r1.txt"), "changed locally");

        var restored = NewHerdr(enabled: false).Restore(Sid);

        Assert.Equal(2, restored.Count);
        Assert.Equal(File.ReadAllText(_env.Raw(TestEnv.SessionRel(Sid))), File.ReadAllText(main));
        Assert.Equal("changed locally", File.ReadAllText(_env.Src($"projects/{TestEnv.Project}/{Sid}/tool-results/r1.txt")));
        Assert.Equal(2, File.ReadAllLines(_env.Paths.RestoreLog).Length);
        Assert.Empty(NewHerdr(enabled: false).Restore(Sid)); // nothing missing any more
    }

    [Fact]
    public void Without_herdr_open_restores_and_returns_a_quoted_resume_command()
    {
        File.Delete(_env.Src(TestEnv.SessionRel(Sid)));
        var r = NewHerdr(enabled: false).Open(Sid);
        Assert.Equal("copy", r.Action);
        Assert.Equal($"cd '{_cwd.Replace("'", "'\\''")}' && claude --resume {Sid}", r.Command);
        Assert.Contains(TestEnv.SessionRel(Sid), r.Restored!);
        Assert.Empty(_calls);
    }

    const string Busy = """{"error":{"code":"agent_pane_busy","message":"agent target pane p9 is not an available shell"},"id":"cli:agent:start"}""";

    [Fact]
    public void Waits_for_the_new_tabs_shell_before_starting_claude()
    {
        var h = NewHerdr();
        var sleeps = 0;
        h.Sleep = _ => sleeps++;
        var starts = 0;
        var inner = h.Run;
        h.Run = (exe, args, t) => args is ["agent", "start", ..] && ++starts <= 2 ? (1, "", Busy) : inner(exe, args, t);

        var r = h.Open(Sid);

        Assert.Equal("opened", r.Action);
        Assert.Equal(3, starts); // busy, busy, started
        Assert.Equal(2, sleeps);
    }

    [Fact]
    public void Gives_up_when_the_shell_stays_busy_and_says_which_setting_to_raise()
    {
        var h = NewHerdr(shellReadySeconds: 0);
        h.Sleep = _ => { };
        _replies["agent start"] = (1, "", Busy);
        var r = h.Open(Sid);
        Assert.Equal("error", r.Action);
        Assert.Contains("Herdr:ShellReadySeconds", r.Message);
        Assert.Single(_calls, c => c.Length > 2 && c[1] == "agent" && c[2] == "start");
    }

    [Fact]
    public void A_failed_start_leaves_the_tab_and_reports_why()
    {
        _replies["agent start"] = (1, "", "timed out waiting for claude");
        var r = NewHerdr().Open(Sid);
        Assert.Equal("error", r.Action);
        Assert.Contains("timed out", r.Message);
        Assert.DoesNotContain(_calls, c => c.Contains("close"));
    }

    [Theory]
    [InlineData("Widget log rotation", "x", "widget-log-rotation")]
    [InlineData("2026 plan: ports & DNS!", "x", "claude-2026-plan-ports-dns")]
    [InlineData(null, "it's repo", "it-s-repo")]
    [InlineData("A very long session title that keeps going and going", "x", "a-very-long-session-title-that-k")]
    [InlineData("¿¿??", "", "claude-")]
    public void Agent_names_follow_herdrs_rules(string? title, string fallback, string expected)
    {
        var name = Herdr.AgentName(title, fallback);
        Assert.Equal(expected, name);
        Assert.Matches("^[a-z][a-z0-9_-]{0,31}$", name);
    }

    // ---------------------------------------------------------------- reusing the folder's tab

    /// <summary>Tab t5 ("repo tab") has <paramref name="count"/> panes, the first in the session's folder; p50 is <paramref name="w"/>×<paramref name="h"/>.</summary>
    void FolderTab(int count = 2, int w = 200, int h = 50)
    {
        var cwd = System.Text.Json.JsonSerializer.Serialize(_cwd + "/");
        var panes = Enumerable.Range(0, count).Select(i =>
            $$"""{"pane_id":"p5{{i}}","tab_id":"t5","workspace_id":"w1","agent":{{(i == 0 ? "\"claude\"" : "null")}},"cwd":{{(i == 0 ? cwd : "\"/elsewhere\"")}},"focused":false}""");
        _replies["pane list"] = (0, $$$"""{"id":"1","result":{"type":"pane_list","panes":[{"pane_id":"p3","tab_id":"t2","workspace_id":"w1","agent":null,"cwd":"/z"},{{{string.Join(",", panes)}}}]}}""", "");
        _replies["tab list"] = (0, """{"id":"2","result":{"type":"tab_list","tabs":[{"tab_id":"t2","label":"shell"},{"tab_id":"t5","label":"repo tab"}]}}""", "");
        var rects = Enumerable.Range(0, count).Select(i => i == 0
            ? $$$"""{"pane_id":"p50","rect":{"x":0,"y":0,"width":{{{w}}},"height":{{{h}}}}}"""
            : $$$"""{"pane_id":"p5{{{i}}}","rect":{"x":0,"y":0,"width":20,"height":10}}""");
        _replies["pane layout"] = (0, $$$$"""{"id":"8","result":{"type":"pane_layout","layout":{"tab_id":"t5","panes":[{{{{string.Join(",", rects)}}}}]}}}""", "");
        _replies["pane split"] = (0, """{"id":"9","result":{"type":"pane_split","pane":{"pane_id":"p77"}}}""", "");
    }

    [Theory]
    [InlineData(200, 50, "right")] // wide on screen
    [InlineData(90, 50, "down")]   // tall on screen: cells are about twice as tall as wide
    public void Splits_the_largest_pane_of_the_tab_open_for_the_folder(int w, int h, string direction)
    {
        FolderTab(w: w, h: h);
        var r = NewHerdr().Open(Sid);
        Assert.Equal("opened", r.Action);
        Assert.Equal("Resumed in a new pane in herdr tab \"repo tab\"", r.Message);
        Assert.Equal(new[] { "/fake/herdr", "pane", "split", "p50", "--direction", direction, "--cwd", _cwd, "--focus" },
            _calls.Single(c => c[1] == "pane" && c[2] == "split"));
        Assert.Equal("p77", _calls.Single(c => c[1] == "agent" && c[2] == "start")[7]);
        Assert.DoesNotContain(_calls, c => c[1] == "tab" && c[2] == "create");
    }

    [Fact]
    public void A_full_tab_gets_a_new_tab_instead()
    {
        FolderTab(count: 4);
        Assert.Equal("opened", NewHerdr().Open(Sid).Action);
        Assert.DoesNotContain(_calls, c => c[1] == "pane" && c[2] == "split");
        Assert.Single(_calls, c => c[1] == "tab" && c[2] == "create");
    }

    [Fact]
    public void A_failed_split_falls_back_to_a_new_tab()
    {
        FolderTab();
        _replies["pane split"] = (1, "", "no room");
        var r = NewHerdr().Open(Sid);
        Assert.Equal("opened", r.Action);
        Assert.Contains("new herdr tab", r.Message);
        Assert.Equal("p9", _calls.Single(c => c[1] == "agent" && c[2] == "start")[7]);
    }

    [Fact]
    public void ReuseTab_false_always_opens_a_tab()
    {
        FolderTab();
        Assert.Equal("opened", NewHerdr(extra: new() { ["Herdr:ReuseTab"] = "false" }).Open(Sid).Action);
        Assert.DoesNotContain(_calls, c => c[1] == "pane" && c[2] == "split");
    }

    [Fact]
    public void Only_tabs_in_the_configured_workspace_are_reused()
    {
        FolderTab();
        NewHerdr(extra: new() { ["Herdr:Workspace"] = "w2" }).Open(Sid);
        Assert.DoesNotContain(_calls, c => c[1] == "pane" && c[2] == "split");
        Assert.Contains("w2", _calls.Single(c => c[1] == "tab" && c[2] == "create"));
    }
}
