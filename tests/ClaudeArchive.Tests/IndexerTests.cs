namespace ClaudeArchive.Tests;

public class IndexerTests : IDisposable
{
    readonly TestEnv _env = new();
    const string Sid = Fixtures.Session;
    static readonly string Rel = TestEnv.SessionRel(Sid);

    public void Dispose() => _env.Dispose();

    IndexResult Sync()
    {
        _env.NewMirror().Scan();
        return new Indexer(_env.Paths, _env.Db).Run();
    }

    Dictionary<string, object?> Session(string id = Sid) => _env.Db.Session(id)!;

    [Fact]
    public void A_full_session_builds_its_summary_row()
    {
        _env.Write(Rel, Fixtures.FullSession());
        var r = Sync();

        Assert.Contains(Sid, r.Sessions);
        var s = Session();
        Assert.Equal("Widget log rotation", s["title"]); // the custom title wins
        Assert.Equal("main", s["kind"]);
        Assert.Equal("repo", s["project"]);
        Assert.Equal("main", s["git_branch"]);
        Assert.Equal("2.1.352", s["cc_version"]);
        Assert.Equal(2L, s["prompt_count"]); // the typed prompt and the one with an image; wrappers and meta excluded
        Assert.Equal("""["claude-opus-5-5"]""", s["models"]); // <synthetic> is not a model
        Assert.Equal("""["https://github.com/example/widget/pull/7"]""", s["prs"]);
    }

    [Fact]
    public void Usage_repeated_on_each_block_of_one_message_is_counted_once()
    {
        _env.Write(Rel, Fixtures.FullSession());
        Sync();
        var s = Session();
        Assert.Equal(110L, s["input_tokens"]); // msg_1 (100, on two lines) + msg_2 (10)
        Assert.Equal(70L, s["output_tokens"]);
        Assert.Equal(1000L, s["cache_read_tokens"]);
        Assert.Equal(200L, s["cache_write_tokens"]);
    }

    [Fact]
    public void Credentials_records_never_reach_the_index_and_bad_lines_are_reported()
    {
        _env.Write(Rel, Fixtures.FullSession());
        var r = Sync();
        Assert.Equal(1, r.Errors); // the invalid line
        Assert.Equal(0L, _env.Db.Count("SELECT COUNT(*) FROM messages WHERE text LIKE '%acct_synthetic%' OR text LIKE '%not-a-real-token%'"));
        Assert.Equal(1L, _env.Db.Count("SELECT COUNT(*) FROM record_types WHERE unknown = 1 AND type = 'hyperdrive-state'"));
        Assert.Equal(1L, _env.Db.Count("SELECT COUNT(*) FROM parse_errors"));
    }

    [Fact]
    public void Appends_are_indexed_incrementally_without_duplicates()
    {
        _env.Write(Rel, Fixtures.FullSession("user-prompt", "assistant-thinking"));
        Sync();
        var before = _env.Db.Count("SELECT COUNT(*) FROM messages");

        _env.Append(Rel, Fixtures.Line("assistant-tool-use") + Fixtures.Line("assistant-text"));
        var r = Sync();

        Assert.Equal(2, r.Lines);
        Assert.Equal(before + 2, _env.Db.Count("SELECT COUNT(*) FROM messages"));
        Assert.Equal(110L, Session()["input_tokens"]); // msg_1 still once, across two runs
        Assert.Equal(0, Sync().Lines); // nothing new
    }

    [Fact]
    public void A_rewritten_source_is_reindexed_from_the_start()
    {
        _env.Write(Rel, Fixtures.FullSession("user-prompt", "assistant-text"));
        Sync();
        _env.Write(Rel, Fixtures.FullSession("user-prompt-array")); // shorter: a rewrite
        Sync();

        var texts = _env.Db.Query("SELECT text FROM messages WHERE session_id=$s", ("$s", Sid)).Select(r => (string)r["text"]!).ToList();
        Assert.Contains("Look at this screenshot", texts);
        Assert.DoesNotContain(texts, t => t.Contains("cron job"));
        Assert.Equal(1L, Session()["prompt_count"]);
    }

    [Fact]
    public void Subagents_are_sessions_of_their_own_linked_to_the_parent()
    {
        _env.Write(Rel, Fixtures.FullSession("user-prompt"));
        var sub = $"projects/{TestEnv.Project}/{Sid}/subagents/agent-a1b2.jsonl";
        _env.Write(sub, Fixtures.FullSession("assistant-text"));
        _env.Write(sub[..^".jsonl".Length] + ".meta.json", """{"agentType":"Explore","description":"Find the log config"}""");
        Sync();

        var s = Session("agent-a1b2");
        Assert.Equal("subagent", s["kind"]);
        Assert.Equal(Sid, s["parent_session_id"]);
        Assert.Equal("Explore", s["agent_type"]);
        Assert.Equal(1L, _env.Db.Count("SELECT COUNT(*) FROM messages WHERE session_id='agent-a1b2' AND is_sidechain=1"));
    }

    [Fact]
    public void History_prompts_are_imported_and_redacted()
    {
        _env.Write("history.jsonl",
            """{"display":"rotate the widget logs","pastedContents":{},"timestamp":1764583200000,"project":"/Users/test/repo","sessionId":"aaaaaaaa-0000-0000-0000-000000000001"}""" + "\n" +
            """{"display":"use token ghp""" + """_abcdefghijklmnopqrstuvwxyz0123456789AB","timestamp":1764583300000,"project":"/Users/test/repo"}""" + "\n");
        Sync();
        var rows = _env.Db.Prompts(null, null, 10);
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => ((string)r["text"]!).Contains("[REDACTED:github-token]"));
        Assert.Single(_env.Db.Prompts("widget", "repo", 10));
    }

    [Fact]
    public void Text_is_redacted_before_it_is_indexed()
    {
        _env.Write(Rel, Fixtures.Line("user-prompt").Replace("How do I rotate the widget logs?", "my key is AKIA" + "ABCDEFGHIJKLMNOP"));
        Sync();
        Assert.Equal(0L, _env.Db.Count("SELECT COUNT(*) FROM messages_fts WHERE messages_fts MATCH 'AKIA' || 'ABCDEFGHIJKLMNOP'"));
        Assert.Equal(1L, _env.Db.Count("SELECT COUNT(*) FROM messages WHERE text LIKE '%[REDACTED:aws-key]%'"));
    }

    [Fact]
    public void Reindex_rebuilds_the_same_index()
    {
        _env.Write(Rel, Fixtures.FullSession());
        Sync();
        var messages = _env.Db.Count("SELECT COUNT(*) FROM messages");
        var r = new Indexer(_env.Paths, _env.Db).Reindex();
        Assert.Equal(messages, r.Messages);
        Assert.Equal("Widget log rotation", Session()["title"]);
    }

    [Fact]
    public void Search_filters_and_falls_back_on_bad_syntax()
    {
        _env.Write(Rel, Fixtures.FullSession());
        Sync();
        Assert.NotEmpty(_env.Db.Search(new SearchFilter { Q = "widget" }));
        Assert.Empty(_env.Db.Search(new SearchFilter { Q = "logrotate", Role = "user" }));
        Assert.Single(_env.Db.Search(new SearchFilter { Q = "logrotate", Kind = "tool_use" }));
        // Without tools: no calls or results, unless that kind is asked for.
        Assert.Contains(_env.Db.Search(new SearchFilter { Q = "logrotate" }), h => (string)h["kind"]! == "tool_use");
        Assert.DoesNotContain(_env.Db.Search(new SearchFilter { Q = "logrotate", IncludeTools = false }), h => (string)h["kind"]! is "tool_use" or "tool_result");
        Assert.NotEmpty(_env.Db.Search(new SearchFilter { Q = "widget", IncludeTools = false }));
        Assert.Single(_env.Db.Search(new SearchFilter { Q = "logrotate", Kind = "tool_use", IncludeTools = false }));
        // Thinking is hidden unless asked for.
        Assert.Empty(_env.Db.Search(new SearchFilter { Q = "nightly" }));
        Assert.Single(_env.Db.Search(new SearchFilter { Q = "nightly", IncludeThinking = true }));
        // Meta records are hidden unless asked for.
        Assert.Empty(_env.Db.Search(new SearchFilter { Q = "Caveat" }));
        Assert.NotEmpty(_env.Db.Search(new SearchFilter { Q = "Caveat", IncludeMeta = true }));
        // Unbalanced quotes and punctuation are searched literally instead of failing.
        _ = _env.Db.Search(new SearchFilter { Q = "\"widget" });
        _ = _env.Db.Search(new SearchFilter { Q = "C# widget.conf -f" });
    }

    [Fact]
    public void Purging_a_session_removes_its_index_rows()
    {
        _env.Write(Rel, Fixtures.FullSession());
        Sync();
        _env.Db.DeleteSession(Sid);
        Assert.Null(_env.Db.Session(Sid));
        Assert.Equal(0L, _env.Db.Count("SELECT COUNT(*) FROM messages"));
    }

    [Theory]
    [InlineData("/Users/test/repo", "repo")]
    [InlineData("/Users/test/repo/", "repo")]
    [InlineData("/Users/test/Library/Application Support/Claude/scratch-workspaces/u1/u2/scratch-2026-11-03-13edf5", "No folder (2026-11-03)")]
    [InlineData("/Users/test/scratch-2026-11-03-13edf5", "scratch-2026-11-03-13edf5")] // only Claude Desktop's workspaces
    [InlineData("/Users/test/Library/Application Support/Claude/scratch-workspaces/u1/u2/notes", "notes")]
    public void Names_projects_by_folder_and_desktop_scratch_workspaces_as_no_folder(string cwd, string expected) =>
        Assert.Equal(expected, Indexer.DisplayName("-x", cwd));
}
