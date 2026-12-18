using Microsoft.Data.Sqlite;

namespace ClaudeArchive;

static class Schema
{
    public const string Sql = """
        CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT);

        -- The raw mirror. One row per source file (path relative to the Claude root).
        CREATE TABLE IF NOT EXISTS files_seen(
          path TEXT PRIMARY KEY,
          size INTEGER NOT NULL,            -- source size at the last scan
          mtime INTEGER NOT NULL,           -- source mtime (unix ms) at the last scan
          head_hash TEXT,                   -- sha256 of the first <= 4 KB, as mirrored
          offset INTEGER NOT NULL,          -- bytes mirrored so far (the mirror file's length)
          first_seen REAL NOT NULL,
          updated REAL NOT NULL,
          source_deleted_at REAL,           -- set when the source disappeared; the mirror keeps the file
          rewrites INTEGER NOT NULL DEFAULT 0);  -- times the source was rewritten (the index re-reads the file)
        CREATE TABLE IF NOT EXISTS scan_runs(
          id INTEGER PRIMARY KEY, started REAL NOT NULL, finished REAL,
          files INTEGER, changed INTEGER, appended INTEGER, rewritten INTEGER, deleted INTEGER,
          mirror_bytes INTEGER, errors TEXT);
        -- Deliberate deletions. A purged path is not mirrored again unless its source changes afterwards.
        CREATE TABLE IF NOT EXISTS purged(path TEXT PRIMARY KEY, purged_at REAL NOT NULL);

        -- The index, rebuilt from the mirror by POST /api/reindex.
        CREATE TABLE IF NOT EXISTS projects(
          id INTEGER PRIMARY KEY, encoded_dir TEXT UNIQUE NOT NULL, cwd TEXT, display_name TEXT);
        CREATE TABLE IF NOT EXISTS sessions(
          id TEXT PRIMARY KEY,                 -- sessionId, or agent-<agentId> for a subagent
          project_id INTEGER, parent_session_id TEXT, agent_id TEXT,
          kind TEXT NOT NULL DEFAULT 'main',   -- main | subagent
          title TEXT, custom_title TEXT, ai_title TEXT, agent_name TEXT, agent_type TEXT,
          first_prompt TEXT, last_prompt TEXT,
          cwd TEXT, git_branch TEXT, cc_version TEXT, entrypoint TEXT,
          models TEXT, prs TEXT,               -- JSON arrays
          started_at REAL, ended_at REAL,
          message_count INTEGER NOT NULL DEFAULT 0, prompt_count INTEGER NOT NULL DEFAULT 0,
          input_tokens INTEGER NOT NULL DEFAULT 0, output_tokens INTEGER NOT NULL DEFAULT 0,
          cache_read_tokens INTEGER NOT NULL DEFAULT 0, cache_write_tokens INTEGER NOT NULL DEFAULT 0,
          last_message_id TEXT,                -- usage is counted once per API message
          raw_path TEXT, source_deleted_at REAL, updated_at REAL);
        CREATE INDEX IF NOT EXISTS ix_sessions_project ON sessions(project_id, ended_at);
        CREATE INDEX IF NOT EXISTS ix_sessions_updated ON sessions(updated_at);
        CREATE INDEX IF NOT EXISTS ix_sessions_parent ON sessions(parent_session_id);
        CREATE TABLE IF NOT EXISTS messages(
          rowid INTEGER PRIMARY KEY, session_id TEXT NOT NULL, uuid TEXT NOT NULL, block INTEGER NOT NULL,
          parent_uuid TEXT, ts REAL,
          role TEXT NOT NULL,                  -- user | assistant | system
          kind TEXT NOT NULL,                  -- text | thinking | tool_use | tool_result | compact | compact_boundary | image | system
          tool_name TEXT, tool_use_id TEXT, text TEXT NOT NULL,
          is_sidechain INTEGER NOT NULL DEFAULT 0, is_meta INTEGER NOT NULL DEFAULT 0,
          is_prompt INTEGER NOT NULL DEFAULT 0, is_error INTEGER NOT NULL DEFAULT 0,
          raw_offset INTEGER,
          UNIQUE(session_id, uuid, block));
        CREATE INDEX IF NOT EXISTS ix_messages_session ON messages(session_id, ts);
        CREATE INDEX IF NOT EXISTS ix_messages_uuid ON messages(uuid);
        CREATE INDEX IF NOT EXISTS ix_messages_tool_use ON messages(tool_use_id);
        CREATE VIRTUAL TABLE IF NOT EXISTS messages_fts USING fts5(
          text, tool_name, content='messages', content_rowid='rowid', tokenize='porter unicode61');
        CREATE TRIGGER IF NOT EXISTS messages_ai AFTER INSERT ON messages BEGIN
          INSERT INTO messages_fts(rowid, text, tool_name) VALUES (new.rowid, new.text, new.tool_name);
        END;
        CREATE TRIGGER IF NOT EXISTS messages_ad AFTER DELETE ON messages BEGIN
          INSERT INTO messages_fts(messages_fts, rowid, text, tool_name) VALUES ('delete', old.rowid, old.text, old.tool_name);
        END;

        -- Find source: prompts and replies, normalised (FindSource.Normalize, registered as norm()), in a trigram index.
        -- Contentless: the text lives in messages; this holds only the index.
        CREATE VIRTUAL TABLE IF NOT EXISTS messages_tri USING fts5(norm, tokenize='trigram', content='', contentless_delete=1);
        CREATE TRIGGER IF NOT EXISTS messages_tri_ai AFTER INSERT ON messages
          WHEN new.kind = 'text' AND new.is_meta = 0 AND new.role IN ('user', 'assistant') BEGIN
          INSERT INTO messages_tri(rowid, norm) VALUES (new.rowid, norm(new.text));
        END;
        CREATE TRIGGER IF NOT EXISTS messages_tri_ad AFTER DELETE ON messages
          WHEN old.kind = 'text' AND old.is_meta = 0 AND old.role IN ('user', 'assistant') BEGIN
          DELETE FROM messages_tri WHERE rowid = old.rowid;
        END;

        -- Open loops: things left unfinished. Heuristic ones are leads, recomputed from each session's final turn.
        CREATE TABLE IF NOT EXISTS open_loops(
          id INTEGER PRIMARY KEY, session_id TEXT NOT NULL,
          source TEXT NOT NULL,                -- heuristic | ai
          kind TEXT NOT NULL,                  -- unanswered_question | todo | question | offer | interrupted | follow_up | blocked
          text TEXT NOT NULL, ref_uuid TEXT, turn_uuid TEXT,
          created REAL NOT NULL, status TEXT NOT NULL DEFAULT 'open',  -- open | resolved | dismissed
          resolved_at REAL, norm_text TEXT,
          detected REAL,                       -- when the archive noticed it; created is when it arose in the session
          UNIQUE(session_id, source, kind, ref_uuid));
        CREATE INDEX IF NOT EXISTS ix_open_loops_status ON open_loops(status, created);

        -- Local-AI session summaries, cached on the last message summarised.
        CREATE TABLE IF NOT EXISTS session_summaries(
          session_id TEXT PRIMARY KEY, through_uuid TEXT NOT NULL, json TEXT NOT NULL, one_line TEXT,
          model TEXT, created REAL NOT NULL);

        -- Insights over the last week's summaries: 'themes' | 'decisions' | 'interesting'.
        CREATE TABLE IF NOT EXISTS insights(kind TEXT PRIMARY KEY, json TEXT NOT NULL, created REAL NOT NULL, model TEXT);

        -- The Digest's saved searches. seen_until moves on "mark seen".
        CREATE TABLE IF NOT EXISTS saved_searches(
          id INTEGER PRIMARY KEY, name TEXT NOT NULL, q TEXT NOT NULL, project TEXT, kind TEXT,
          seen_until REAL NOT NULL, created REAL NOT NULL);

        -- Every prompt the user typed (history.jsonl), including for sessions whose transcript is long gone.
        CREATE TABLE IF NOT EXISTS prompts(
          rowid INTEGER PRIMARY KEY, ts REAL NOT NULL, session_id TEXT, project TEXT, text TEXT NOT NULL,
          UNIQUE(ts, session_id));
        CREATE VIRTUAL TABLE IF NOT EXISTS prompts_fts USING fts5(
          text, content='prompts', content_rowid='rowid', tokenize='porter unicode61');
        CREATE TRIGGER IF NOT EXISTS prompts_ai AFTER INSERT ON prompts BEGIN
          INSERT INTO prompts_fts(rowid, text) VALUES (new.rowid, new.text);
        END;
        CREATE TRIGGER IF NOT EXISTS prompts_ad AFTER DELETE ON prompts BEGIN
          INSERT INTO prompts_fts(prompts_fts, rowid, text) VALUES ('delete', old.rowid, old.text);
        END;

        -- How far the index has read each mirrored JSONL file.
        CREATE TABLE IF NOT EXISTS ingested(path TEXT PRIMARY KEY, offset INTEGER NOT NULL, rewrites INTEGER NOT NULL, session_id TEXT);
        CREATE TABLE IF NOT EXISTS parse_errors(id INTEGER PRIMARY KEY, path TEXT NOT NULL, offset INTEGER, error TEXT, created REAL NOT NULL);
        CREATE TABLE IF NOT EXISTS record_types(type TEXT PRIMARY KEY, count INTEGER NOT NULL, unknown INTEGER NOT NULL, last_version TEXT);

        -- The Recent feed: one row per turn (a typed prompt and Claude's final text reply), rebuilt per changed session.
        CREATE TABLE IF NOT EXISTS turns(
          id INTEGER PRIMARY KEY, session_id TEXT NOT NULL, prompt_uuid TEXT NOT NULL, prompt_ts REAL, prompt_text TEXT NOT NULL,
          prompt_offset INTEGER NOT NULL, end_offset INTEGER,  -- the turn's records: raw_offset in [prompt_offset, end_offset)
          reply_uuid TEXT, reply_ts REAL, reply_text TEXT,
          tool_calls INTEGER NOT NULL DEFAULT 0,
          ended TEXT NOT NULL,                 -- reply | interrupted | pending
          UNIQUE(session_id, prompt_uuid));
        CREATE INDEX IF NOT EXISTS ix_turns_ts ON turns(prompt_ts);
        CREATE INDEX IF NOT EXISTS ix_turns_session ON turns(session_id, prompt_ts);
        CREATE VIRTUAL TABLE IF NOT EXISTS turns_fts USING fts5(
          prompt_text, reply_text, content='turns', content_rowid='id', tokenize='porter unicode61');
        CREATE TRIGGER IF NOT EXISTS turns_ai AFTER INSERT ON turns BEGIN
          INSERT INTO turns_fts(rowid, prompt_text, reply_text) VALUES (new.id, new.prompt_text, new.reply_text);
        END;
        CREATE TRIGGER IF NOT EXISTS turns_ad AFTER DELETE ON turns BEGIN
          INSERT INTO turns_fts(turns_fts, rowid, prompt_text, reply_text) VALUES ('delete', old.id, old.prompt_text, old.reply_text);
        END;
        """;

    /// <summary>Columns added after a table first shipped. CREATE TABLE IF NOT EXISTS does not add them to an old database.</summary>
    static readonly (string Table, string Column, string Ddl)[] AddedColumns =
    [
        ("files_seen", "rewrites", "INTEGER NOT NULL DEFAULT 0"),
        ("sessions", "parent_tool_use_id", "TEXT"),  // the Task/Agent tool call that started a subagent
        ("open_loops", "detected", "REAL"),
    ];

    public static void Migrate(SqliteConnection c)
    {
        foreach (var (table, column, ddl) in AddedColumns)
        {
            using var info = c.CreateCommand();
            info.CommandText = $"SELECT (SELECT COUNT(*) FROM pragma_table_info('{table}')), (SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}')";
            using (var r = info.ExecuteReader())
            {
                r.Read();
                if (r.GetInt64(0) == 0 || r.GetInt64(1) > 0) continue; // no table yet (CREATE TABLE will add it), or already there
            }
            using var alter = c.CreateCommand();
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {ddl}";
            alter.ExecuteNonQuery();
        }
    }
}
