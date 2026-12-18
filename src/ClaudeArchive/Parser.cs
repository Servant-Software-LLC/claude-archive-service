using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ClaudeArchive;

/// <summary>One indexable piece of a transcript line: a content block, a compaction marker, a system note.</summary>
sealed record Block(string Role, string Kind, string Text, string? ToolName = null, string? ToolUseId = null, bool IsError = false);

sealed record Usage(long Input, long Output, long CacheRead, long CacheWrite);

/// <summary>What one JSONL line says. Never thrown from: an unknown shape becomes <see cref="Unknown"/>.</summary>
sealed record ParsedLine(string Type)
{
    public string? Uuid { get; init; }
    public string? ParentUuid { get; init; }
    public string? SessionId { get; init; }
    public string? AgentId { get; init; }
    public double? Ts { get; init; }
    public bool IsSidechain { get; init; }
    public bool IsMeta { get; init; }
    public string? Cwd { get; init; }
    public string? GitBranch { get; init; }
    public string? Version { get; init; }
    public string? Entrypoint { get; init; }
    public string? Model { get; init; }
    public string? StopReason { get; init; }
    /// <summary>The API message id. Claude Code writes one line per content block, each repeating the usage.</summary>
    public string? MessageId { get; init; }
    public Usage? Usage { get; init; }
    public List<Block> Blocks { get; init; } = [];
    public string? CustomTitle { get; init; }
    public string? AiTitle { get; init; }
    public string? AgentName { get; init; }
    public string? LastPrompt { get; init; }
    public string? PrUrl { get; init; }
    /// <summary>A user record that is a typed prompt (not a tool result, not meta, not a wrapper, not a compaction summary).</summary>
    public bool IsPrompt { get; init; }
    /// <summary>Kept in the raw mirror only; never indexed (account and routing data, large internal records).</summary>
    public bool Skipped { get; init; }
    /// <summary>A type this parser does not know. Stored raw, counted, never thrown.</summary>
    public bool Unknown { get; init; }
    public string? Error { get; init; }
}

static class Parser
{
    /// <summary>Large internal records, and ones holding account or credential routing data. Never indexed.</summary>
    static readonly HashSet<string> Skip =
    [
        "api-request", "api-request-blob", "api-request-shape", "api-request-route", "atis-latch", "session-owner",
        "file-history-snapshot", "file-history-delta",
    ];

    /// <summary>Kept raw, not indexed. Known, so not reported as unknown.</summary>
    static readonly HashSet<string> RawOnly =
    [
        "attachment", "queue-operation", "tools-used", "permission-mode", "mode", "data-flow-records", "data-flow-incomplete",
        "bridge-session", "cost-state", "derived-from", "call-started", "relocated", "continued-in", "fork-context-ref",
        "artifact-autoreact-ledger", "artifact-comment-monitor", "dev-mods", "summary",
    ];

    /// <summary>User-record wrappers Claude Code writes around things the user did not type as a prompt.</summary>
    static readonly string[] Wrappers =
    [
        "<command-name>", "<command-message>", "<command-args>", "<local-command-stdout>", "<local-command-stderr>",
        "<local-command-caveat>", "<system-reminder>", "<task-notification>", "<bash-input>", "<bash-stdout>",
        "<bash-stderr>", "<cross-session-message", "<user-memory-input>", "<artifact-", "<teammate-message",
    ];

    public const int ToolResultMax = 4096;

    public static ParsedLine Parse(ReadOnlySpan<byte> line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line.ToArray(), new JsonDocumentOptions { MaxDepth = 256 });
            return Parse(doc.RootElement);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            return new ParsedLine("<invalid>") { Error = e.Message.Length > 200 ? e.Message[..200] : e.Message };
        }
    }

    static ParsedLine Parse(JsonElement d)
    {
        if (d.ValueKind != JsonValueKind.Object) return new ParsedLine("<invalid>") { Error = "not a JSON object" };
        var type = Str(d, "type") ?? "<untyped>";
        if (Skip.Contains(type)) return new ParsedLine(type) { Skipped = true };

        var common = new ParsedLine(type)
        {
            Uuid = Str(d, "uuid"),
            ParentUuid = Str(d, "parentUuid"),
            SessionId = Str(d, "sessionId"),
            AgentId = Str(d, "agentId"),
            Ts = Time(Str(d, "timestamp")),
            IsSidechain = Bool(d, "isSidechain"),
            IsMeta = Bool(d, "isMeta"),
            Cwd = Str(d, "cwd"),
            GitBranch = Str(d, "gitBranch"),
            Version = Str(d, "version"),
            Entrypoint = Str(d, "entrypoint"),
        };

        switch (type)
        {
            case "user": return User(d, common);
            case "assistant": return Assistant(d, common);
            case "system": return System(d, common);
            case "custom-title": return common with { CustomTitle = Str(d, "customTitle") };
            case "ai-title": return common with { AiTitle = Str(d, "aiTitle") };
            case "agent-name": return common with { AgentName = Str(d, "agentName") };
            case "last-prompt": return common with { LastPrompt = Str(d, "lastPrompt") };
            case "pr-link": return common with { PrUrl = Str(d, "prUrl") };
        }
        return RawOnly.Contains(type) ? common : common with { Unknown = true };
    }

    static ParsedLine User(JsonElement d, ParsedLine p)
    {
        if (!d.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) return p;
        var compact = Bool(d, "isCompactSummary");
        var content = msg.TryGetProperty("content", out var c) ? c : default;
        var blocks = new List<Block>();

        if (content.ValueKind == JsonValueKind.String)
        {
            var text = content.GetString() ?? "";
            if (compact) return p with { Blocks = [new Block("user", "compact", text)] };
            var meta = p.IsMeta || IsWrapper(text);
            return p with { IsMeta = meta, IsPrompt = !meta && !p.IsSidechain && text.Trim().Length > 0, Blocks = [new Block("user", "text", text)] };
        }

        var hasToolResult = false;
        if (content.ValueKind == JsonValueKind.Array)
            foreach (var b in content.EnumerateArray())
            {
                switch (Str(b, "type"))
                {
                    case "text":
                        var t = Str(b, "text") ?? "";
                        blocks.Add(new Block("user", compact ? "compact" : "text", t));
                        break;
                    case "tool_result":
                        hasToolResult = true;
                        var r = Flatten(b.TryGetProperty("content", out var rc) ? rc : default);
                        if (r.Length > ToolResultMax) r = r[..ToolResultMax] + "\n…[truncated; full text in the raw archive]";
                        blocks.Add(new Block("user", "tool_result", r, ToolUseId: Str(b, "tool_use_id"), IsError: Bool(b, "is_error")));
                        break;
                    case "image":
                        blocks.Add(new Block("user", "image", "[image]"));
                        break;
                }
            }

        var textBlocks = blocks.Where(b => b.Kind == "text").ToList();
        var wrapper = textBlocks.Count > 0 && textBlocks.All(b => IsWrapper(b.Text));
        var isMeta = p.IsMeta || wrapper;
        return p with
        {
            Blocks = blocks,
            IsMeta = isMeta,
            IsPrompt = !compact && !hasToolResult && !isMeta && !p.IsSidechain && textBlocks.Any(b => b.Text.Trim().Length > 0),
        };
    }

    static ParsedLine Assistant(JsonElement d, ParsedLine p)
    {
        if (!d.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) return p;
        var blocks = new List<Block>();
        if (msg.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String) blocks.Add(new Block("assistant", "text", content.GetString() ?? ""));
            else if (content.ValueKind == JsonValueKind.Array)
                foreach (var b in content.EnumerateArray())
                    switch (Str(b, "type"))
                    {
                        case "text": blocks.Add(new Block("assistant", "text", Str(b, "text") ?? "")); break;
                        case "thinking": blocks.Add(new Block("assistant", "thinking", Str(b, "thinking") ?? "")); break;
                        case "tool_use":
                            var name = Str(b, "name") ?? "?";
                            var input = b.TryGetProperty("input", out var i) ? i : default;
                            blocks.Add(new Block("assistant", "tool_use", ToolLine(name, input), name, Str(b, "id")));
                            // A subagent returns its result through this tool, not as text: index the result as its reply.
                            if (name == "SubagentHandback" && input.ValueKind == JsonValueKind.Object && Str(input, "message") is { Length: > 0 } handback)
                                blocks.Add(new Block("assistant", "text", handback));
                            break;
                    }
        }

        Usage? usage = null;
        if (msg.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            usage = new Usage(Long(u, "input_tokens"), Long(u, "output_tokens"), Long(u, "cache_read_input_tokens"), Long(u, "cache_creation_input_tokens"));
        var model = Str(msg, "model");
        return p with { Blocks = blocks, Model = model == "<synthetic>" ? null : model, Usage = usage, StopReason = Str(msg, "stop_reason"), MessageId = Str(msg, "id") };
    }

    static ParsedLine System(JsonElement d, ParsedLine p)
    {
        var sub = Str(d, "subtype");
        var content = d.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
        if (sub == "compact_boundary")
        {
            var trigger = d.TryGetProperty("compactMetadata", out var cm) ? Str(cm, "trigger") : null;
            var pre = d.TryGetProperty("compactMetadata", out var cm2) ? Long(cm2, "preTokens") : 0;
            var note = "Context compacted here" + (trigger != null ? $" ({trigger}" + (pre > 0 ? $", {pre:N0} tokens before)" : ")") : "");
            return p with { Blocks = [new Block("system", "compact_boundary", note)] };
        }
        return content.Length == 0 ? p : p with { IsMeta = true, Blocks = [new Block("system", "system", content, ToolName: sub)] };
    }

    public static bool IsWrapper(string text)
    {
        var t = text.TrimStart();
        foreach (var w in Wrappers) if (t.StartsWith(w, StringComparison.Ordinal)) return true;
        return t.StartsWith("Caveat: The messages below were generated by the user while running local commands", StringComparison.Ordinal)
               || t.StartsWith("[Request interrupted by user", StringComparison.Ordinal); // Claude Code writes this, not the user
    }

    /// <summary>A one-line rendering of a tool call: the Bash command, the path, the pattern.</summary>
    public static string ToolLine(string name, JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return name;
        string? Pick(params string[] keys)
        {
            foreach (var k in keys) if (Str(input, k) is { Length: > 0 } v) return v;
            return null;
        }
        var detail = Pick("command", "file_path", "notebook_path", "path", "pattern", "url", "query", "description", "prompt", "skill", "subject", "to", "title", "message");
        if (detail == null) return name;
        detail = detail.ReplaceLineEndings(" ⏎ ");
        if (detail.Length > 300) detail = detail[..300] + "…";
        return $"{name}: {detail}";
    }

    /// <summary>tool_result content: a string, or an array of blocks (text, image, nested).</summary>
    static string Flatten(JsonElement c)
    {
        switch (c.ValueKind)
        {
            case JsonValueKind.String: return c.GetString() ?? "";
            case JsonValueKind.Array:
                var sb = new StringBuilder();
                foreach (var b in c.EnumerateArray())
                {
                    if (sb.Length > ToolResultMax) break;
                    var t = Str(b, "type");
                    if (t == "text") sb.AppendLine(Str(b, "text"));
                    else if (t == "image") sb.AppendLine("[image]");
                    else if (b.TryGetProperty("content", out var inner)) sb.AppendLine(Flatten(inner));
                }
                return sb.ToString().TrimEnd();
            default: return "";
        }
    }

    internal static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    static long Long(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    public static double? Time(string? iso) =>
        iso != null && DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? t.ToUnixTimeMilliseconds() / 1000.0 : null;
}
