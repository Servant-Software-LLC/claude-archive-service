using Microsoft.Data.Sqlite;

namespace ClaudeArchive;

/// <summary>Thin SQLite helper. data/archive.db is the index; data/raw/ is the archive itself.</summary>
sealed partial class Db
{
    readonly string _cs;

    public Db(string path)
    {
        _cs = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true, DefaultTimeout = 30 }.ToString();
        Exec("PRAGMA journal_mode=WAL;");
        using (var c = Open())
        {
            // A database from an older version: add new columns before the schema creates indexes on them.
            using (var probe = c.CreateCommand())
            {
                probe.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='files_seen'";
                if (Convert.ToInt64(probe.ExecuteScalar()) > 0) Schema.Migrate(c);
            }
            using var cmd = c.CreateCommand();
            cmd.CommandText = Schema.Sql;
            cmd.ExecuteNonQuery();
            Schema.Migrate(c);
            // A database indexed before find-source existed: fill the trigram index once.
            using var tri = c.CreateCommand();
            tri.CommandText = """
                INSERT INTO messages_tri(rowid, norm)
                SELECT rowid, norm(text) FROM messages
                WHERE kind = 'text' AND is_meta = 0 AND role IN ('user', 'assistant')
                  AND NOT EXISTS (SELECT 1 FROM meta WHERE key = 'trigram_built');
                INSERT OR REPLACE INTO meta(key, value) VALUES ('trigram_built', '1');
                """;
            tri.ExecuteNonQuery();
        }
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        // Used by the messages_tri triggers. A connection without it (the sqlite3 CLI) can read but not add messages.
        c.CreateFunction("norm", (string? text) => FindSource.Normalize(text), isDeterministic: true);
        using var p = c.CreateCommand();
        p.CommandText = "PRAGMA foreign_keys=OFF; PRAGMA busy_timeout=30000;";
        p.ExecuteNonQuery();
        return c;
    }

    internal static SqliteCommand Cmd(SqliteConnection c, string sql, (string, object?)[] args, SqliteTransaction? tx = null)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        return cmd;
    }

    public int Exec(string sql, params (string, object?)[] args)
    {
        using var c = Open();
        using var cmd = Cmd(c, sql, args);
        return cmd.ExecuteNonQuery();
    }

    public object? Scalar(string sql, params (string, object?)[] args)
    {
        using var c = Open();
        using var cmd = Cmd(c, sql, args);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public long Count(string sql, params (string, object?)[] args) => Convert.ToInt64(Scalar(sql, args) ?? 0L);

    public List<Dictionary<string, object?>> Query(string sql, params (string, object?)[] args)
    {
        using var c = Open();
        using var cmd = Cmd(c, sql, args);
        return Read(cmd);
    }

    internal static List<Dictionary<string, object?>> Read(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        var rows = new List<Dictionary<string, object?>>();
        while (r.Read())
        {
            var row = new Dictionary<string, object?>(r.FieldCount);
            for (var i = 0; i < r.FieldCount; i++) row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>Run a unit of work in one transaction. Writes are serialised by SQLite; callers keep units short.</summary>
    public T InTransaction<T>(Func<SqliteConnection, SqliteTransaction, T> work)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var result = work(c, tx);
        tx.Commit();
        return result;
    }

    public void InTransaction(Action<SqliteConnection, SqliteTransaction> work) =>
        InTransaction<int>((c, tx) => { work(c, tx); return 0; });

    public string? Get(string key) => Scalar("SELECT value FROM meta WHERE key=$k", ("$k", key)) as string;

    public void Set(string key, string? value) =>
        Exec("INSERT INTO meta(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ("$k", key), ("$v", value));

    public static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
