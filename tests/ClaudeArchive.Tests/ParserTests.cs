namespace ClaudeArchive.Tests;

public class ParserTests
{
    static ParsedLine P(string fixture) => Parser.Parse(Fixtures.Bytes(fixture));

    [Fact]
    public void A_typed_prompt_is_a_prompt()
    {
        var l = P("user-prompt");
        Assert.True(l.IsPrompt);
        Assert.False(l.IsMeta);
        Assert.Equal(("user", "text"), (l.Blocks[0].Role, l.Blocks[0].Kind));
        Assert.Equal("/Users/test/repo", l.Cwd);
        Assert.Equal("2.1.352", l.Version);
        Assert.NotNull(l.Ts);
    }

    [Fact]
    public void A_prompt_with_an_image_keeps_both_blocks()
    {
        var l = P("user-prompt-array");
        Assert.True(l.IsPrompt);
        Assert.Equal(["text", "image"], l.Blocks.Select(b => b.Kind));
    }

    [Theory]
    [InlineData("user-meta")]
    [InlineData("user-command")]
    [InlineData("user-task-notification")]
    public void Meta_and_wrapper_records_are_not_prompts(string fixture)
    {
        var l = P(fixture);
        Assert.True(l.IsMeta);
        Assert.False(l.IsPrompt);
    }

    [Fact]
    public void A_tool_result_is_not_a_prompt()
    {
        var l = P("user-tool-result");
        Assert.False(l.IsPrompt);
        var b = Assert.Single(l.Blocks);
        Assert.Equal(("tool_result", "toolu_1", "rotated 3 files"), (b.Kind, b.ToolUseId, b.Text));
    }

    [Fact]
    public void A_compaction_summary_is_a_compact_block_not_a_prompt()
    {
        var l = P("user-compact-summary");
        Assert.False(l.IsPrompt);
        Assert.Equal("compact", Assert.Single(l.Blocks).Kind);
    }

    [Fact]
    public void Assistant_lines_carry_model_usage_and_message_id()
    {
        var l = P("assistant-thinking");
        Assert.Equal("claude-opus-5-5", l.Model);
        Assert.Equal("msg_1", l.MessageId);
        Assert.Equal(new Usage(100, 50, 1000, 200), l.Usage);
        Assert.Equal("thinking", Assert.Single(l.Blocks).Kind);
    }

    [Fact]
    public void A_tool_call_becomes_one_line()
    {
        var b = Assert.Single(P("assistant-tool-use").Blocks);
        Assert.Equal(("tool_use", "Bash", "toolu_1"), (b.Kind, b.ToolName, b.ToolUseId));
        Assert.Equal("Bash: logrotate -f /etc/widget.conf", b.Text);
    }

    [Fact]
    public void A_synthetic_model_name_is_not_recorded()
    {
        Assert.Null(P("assistant-synthetic").Model);
    }

    [Fact]
    public void A_compaction_boundary_is_kept_for_the_viewer()
    {
        var b = Assert.Single(P("system-compact-boundary").Blocks);
        Assert.Equal("compact_boundary", b.Kind);
        Assert.Contains("auto", b.Text);
    }

    [Theory]
    [InlineData("system-local-command", true)]
    [InlineData("system-turn-duration", false)]
    public void System_notes_are_meta(string fixture, bool hasText)
    {
        var l = P(fixture);
        Assert.Equal(hasText, l.Blocks.Count > 0);
        if (hasText) Assert.True(l.IsMeta);
    }

    [Theory]
    [InlineData("custom-title", "Widget log rotation")]
    [InlineData("ai-title", "Rotating widget logs")]
    [InlineData("agent-name", "logs-helper")]
    [InlineData("last-prompt", "How do I rotate the widget logs?")]
    [InlineData("pr-link", "https://github.com/example/widget/pull/7")]
    public void Metadata_records_are_read(string fixture, string expected)
    {
        var l = P(fixture);
        Assert.Equal(expected, l.CustomTitle ?? l.AiTitle ?? l.AgentName ?? l.LastPrompt ?? l.PrUrl);
    }

    [Theory]
    [InlineData("api-request")]
    [InlineData("api-request-route")]
    [InlineData("session-owner")]
    [InlineData("file-history-snapshot")]
    public void Internal_and_credential_records_are_skipped(string fixture)
    {
        var l = P(fixture);
        Assert.True(l.Skipped);
        Assert.Empty(l.Blocks);
    }

    [Theory]
    [InlineData("attachment")]
    [InlineData("queue-operation")]
    [InlineData("permission-mode")]
    public void Raw_only_records_are_known_but_not_indexed(string fixture)
    {
        var l = P(fixture);
        Assert.False(l.Unknown);
        Assert.False(l.Skipped);
        Assert.Empty(l.Blocks);
    }

    [Fact]
    public void An_unknown_type_is_reported_not_thrown()
    {
        var l = P("unknown-future");
        Assert.True(l.Unknown);
        Assert.Equal("hyperdrive-state", l.Type);
    }

    [Fact]
    public void An_invalid_line_is_an_error_not_an_exception()
    {
        Assert.NotNull(P("invalid").Error);
        Assert.NotNull(Parser.Parse("[1,2]"u8).Error);
    }

    [Fact]
    public void Every_fixture_parses_without_throwing()
    {
        foreach (var f in Directory.GetFiles(Fixtures.Dir, "*.jsonl"))
            _ = Parser.Parse(File.ReadAllBytes(f).AsSpan().TrimEnd((byte)'\n'));
    }

    [Fact]
    public void A_subagent_handback_is_indexed_as_its_reply()
    {
        var l = P("assistant-subagent-handback");
        Assert.Equal(["tool_use", "text"], l.Blocks.Select(b => b.Kind));
        Assert.Equal("The log config is in /etc/widget.conf.", l.Blocks[1].Text);
    }
}
