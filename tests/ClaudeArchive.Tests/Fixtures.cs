namespace ClaudeArchive.Tests;

/// <summary>Synthetic, hand-written transcript lines: one file per record shape in Fixtures/records.</summary>
static class Fixtures
{
    public const string Session = "aaaaaaaa-0000-0000-0000-000000000001";

    public static string Dir => Path.Combine(AppContext.BaseDirectory, "Fixtures", "records");

    public static string Line(string name) => File.ReadAllText(Path.Combine(Dir, name + ".jsonl"));

    public static byte[] Bytes(string name) => System.Text.Encoding.UTF8.GetBytes(Line(name).TrimEnd('\n'));

    /// <summary>A whole session, in the order Claude Code writes it.</summary>
    public static readonly string[] SessionOrder =
    [
        "permission-mode", "attachment", "queue-operation", "user-meta", "user-command", "user-prompt", "file-history-snapshot",
        "api-request", "assistant-thinking", "assistant-tool-use", "user-tool-result", "assistant-text", "system-local-command",
        "system-turn-duration", "user-task-notification", "user-prompt-array", "custom-title", "ai-title", "agent-name",
        "last-prompt", "pr-link", "session-owner", "api-request-route", "unknown-future", "invalid", "assistant-synthetic",
        "system-compact-boundary", "user-compact-summary",
    ];

    public static string FullSession(params string[] order) => string.Concat((order.Length > 0 ? order : SessionOrder).Select(Line));
}
