namespace ClaudeArchive;

static class Schema
{
    public const string Sql = """
        CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT);

        -- Phase 1: the raw mirror. One row per source file (path relative to the Claude root).
        CREATE TABLE IF NOT EXISTS files_seen(
          path TEXT PRIMARY KEY,
          size INTEGER NOT NULL,            -- source size at the last scan
          mtime INTEGER NOT NULL,           -- source mtime (unix ms) at the last scan
          head_hash TEXT,                   -- sha256 of the first <= 4 KB, as mirrored
          offset INTEGER NOT NULL,          -- bytes mirrored so far (the mirror file's length)
          first_seen REAL NOT NULL,
          updated REAL NOT NULL,
          source_deleted_at REAL);          -- set when the source disappeared; the mirror keeps the file
        CREATE TABLE IF NOT EXISTS scan_runs(
          id INTEGER PRIMARY KEY, started REAL NOT NULL, finished REAL,
          files INTEGER, changed INTEGER, appended INTEGER, rewritten INTEGER, deleted INTEGER,
          mirror_bytes INTEGER, errors TEXT);
        -- Deliberate deletions. A purged path is not mirrored again unless its source changes afterwards.
        CREATE TABLE IF NOT EXISTS purged(path TEXT PRIMARY KEY, purged_at REAL NOT NULL);
        """;
}
