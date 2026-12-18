using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ClaudeArchive;

/// <summary>A session's running totals, updated line by line as the transcript is read.</summary>
sealed class SessionAgg
{
    public required string Id;
    public string Kind = "main";
    public string? ParentId, AgentId, AgentType, AgentDescription, ParentToolUseId;
    public long? ProjectId;
    public string? CustomTitle, AiTitle, AgentName, FirstPrompt, LastPrompt, FirstCwd, Cwd, GitBranch, Version, Entrypoint, LastMessageId;
    public SortedSet<string> Models = new(StringComparer.Ordinal);
    public SortedSet<string> Prs = new(StringComparer.Ordinal);
    public double? StartedAt, EndedAt, UpdatedAt;
    public long MessageCount, PromptCount, Input, Output, CacheRead, CacheWrite;
    public string? RawPath;

    public void Apply(ParsedLine l)
    {
        if (l.Cwd != null) { FirstCwd ??= l.Cwd; Cwd = l.Cwd; }
        if (l.GitBranch is { Length: > 0 }) GitBranch = l.GitBranch;
        if (l.Version != null) Version = l.Version;
        if (l.Entrypoint != null) Entrypoint = l.Entrypoint;

        switch (l.Type)
        {
            case "custom-title" when l.CustomTitle is { Length: > 0 }: CustomTitle = l.CustomTitle; return;
            case "ai-title" when l.AiTitle is { Length: > 0 }: AiTitle = l.AiTitle; return;
            case "agent-name" when l.AgentName is { Length: > 0 }: AgentName = l.AgentName; return;
            case "last-prompt" when l.LastPrompt is { Length: > 0 }: LastPrompt = Trim(l.LastPrompt, 2000); return;
            case "pr-link" when l.PrUrl is { Length: > 0 }: Prs.Add(l.PrUrl); return;
            case "user" or "assistant" or "system": break;
            default: return;
        }

        if (l.Ts is { } ts)
        {
            StartedAt = StartedAt is { } s ? Math.Min(s, ts) : ts;
            EndedAt = EndedAt is { } e ? Math.Max(e, ts) : ts;
        }
        if (l.Blocks.Count > 0) MessageCount++;
        if (l.IsPrompt)
        {
            PromptCount++;
            var text = string.Join("\n", l.Blocks.Where(b => b.Kind == "text").Select(b => b.Text)).Trim();
            FirstPrompt ??= Trim(Redact.Text(text), 2000);
            LastPrompt = Trim(Redact.Text(text), 2000);
        }
        if (l.Model is { Length: > 0 }) Models.Add(l.Model);
        if (l.Usage is { } u && (l.MessageId == null || l.MessageId != LastMessageId))
        {
            Input += u.Input;
            Output += u.Output;
            CacheRead += u.CacheRead;
            CacheWrite += u.CacheWrite;
        }
        if (l.MessageId != null) LastMessageId = l.MessageId;
    }

    static string Trim(string s, int max) => s.Length > max ? s[..max] + "…" : s;

    public string Title =>
        CustomTitle ?? AgentName ?? AiTitle
        ?? (Kind == "subagent" && (AgentDescription ?? AgentType) is { } d ? $"{AgentType ?? "agent"}: {AgentDescription ?? d}" : null)
        ?? (FirstPrompt is { } f ? Trim(f.Split('\n')[0], 100) : null)
        ?? Id;

    public static SessionAgg? Load(SqliteConnection c, SqliteTransaction tx, string id)
    {
        using var cmd = Db.Cmd(c, "SELECT * FROM sessions WHERE id=$i", [("$i", id)], tx);
        if (Db.Read(cmd).FirstOrDefault() is not { } r) return null;
        return new SessionAgg
        {
            Id = id, Kind = (string)r["kind"]!, ParentId = r["parent_session_id"] as string, AgentId = r["agent_id"] as string,
            AgentType = r["agent_type"] as string, ParentToolUseId = r["parent_tool_use_id"] as string, ProjectId = r["project_id"] as long?,
            CustomTitle = r["custom_title"] as string, AiTitle = r["ai_title"] as string, AgentName = r["agent_name"] as string,
            FirstPrompt = r["first_prompt"] as string, LastPrompt = r["last_prompt"] as string, Cwd = r["cwd"] as string,
            FirstCwd = r["cwd"] as string, GitBranch = r["git_branch"] as string, Version = r["cc_version"] as string,
            Entrypoint = r["entrypoint"] as string, LastMessageId = r["last_message_id"] as string,
            Models = new(JsonSerializer.Deserialize<string[]>(r["models"] as string ?? "[]") ?? [], StringComparer.Ordinal),
            Prs = new(JsonSerializer.Deserialize<string[]>(r["prs"] as string ?? "[]") ?? [], StringComparer.Ordinal),
            StartedAt = r["started_at"] as double?, EndedAt = r["ended_at"] as double?, UpdatedAt = r["updated_at"] as double?,
            MessageCount = (long)r["message_count"]!, PromptCount = (long)r["prompt_count"]!,
            Input = (long)r["input_tokens"]!, Output = (long)r["output_tokens"]!,
            CacheRead = (long)r["cache_read_tokens"]!, CacheWrite = (long)r["cache_write_tokens"]!,
            RawPath = r["raw_path"] as string,
        };
    }

    public void Save(SqliteConnection c, SqliteTransaction tx)
    {
        using var cmd = Db.Cmd(c, """
            INSERT INTO sessions(id, project_id, parent_session_id, agent_id, kind, title, custom_title, ai_title, agent_name, agent_type,
              first_prompt, last_prompt, cwd, git_branch, cc_version, entrypoint, models, prs, started_at, ended_at,
              message_count, prompt_count, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, last_message_id,
              raw_path, updated_at, parent_tool_use_id)
            VALUES($id,$pid,$par,$aid,$k,$t,$ct,$at,$an,$aty,$fp,$lp,$cwd,$gb,$v,$ep,$m,$prs,$sa,$ea,$mc,$pc,$in,$out,$cr,$cw,$lm,$rp,$ua,$ptu)
            ON CONFLICT(id) DO UPDATE SET project_id=$pid, parent_session_id=$par, agent_id=$aid, kind=$k, title=$t, custom_title=$ct,
              ai_title=$at, agent_name=$an, agent_type=$aty, first_prompt=$fp, last_prompt=$lp, cwd=$cwd, git_branch=$gb,
              cc_version=$v, entrypoint=$ep, models=$m, prs=$prs, started_at=$sa, ended_at=$ea, message_count=$mc,
              prompt_count=$pc, input_tokens=$in, output_tokens=$out, cache_read_tokens=$cr, cache_write_tokens=$cw,
              last_message_id=$lm, raw_path=$rp, updated_at=$ua, parent_tool_use_id=$ptu
            """, [("$id", Id), ("$pid", ProjectId), ("$par", ParentId), ("$aid", AgentId), ("$k", Kind), ("$t", Redact.Text(Title)),
            ("$ct", CustomTitle), ("$at", AiTitle), ("$an", AgentName), ("$aty", AgentType), ("$fp", FirstPrompt), ("$lp", LastPrompt),
            ("$cwd", Cwd), ("$gb", GitBranch), ("$v", Version), ("$ep", Entrypoint), ("$m", JsonSerializer.Serialize(Models)),
            ("$prs", JsonSerializer.Serialize(Prs)), ("$sa", StartedAt), ("$ea", EndedAt), ("$mc", MessageCount), ("$pc", PromptCount),
            ("$in", Input), ("$out", Output), ("$cr", CacheRead), ("$cw", CacheWrite), ("$lm", LastMessageId), ("$rp", RawPath),
            ("$ua", UpdatedAt), ("$ptu", ParentToolUseId)], tx);
        cmd.ExecuteNonQuery();
    }
}
