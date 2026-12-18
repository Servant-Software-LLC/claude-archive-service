using ClaudeArchive;

namespace ClaudeArchive.Tests;

/// <summary>A throwaway Claude root and data dir. All content is synthetic.</summary>
public sealed class TestEnv : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("ca-test-").FullName;
    public string ClaudeRoot => Path.Combine(Root, "claude");
    public string DataDir => Path.Combine(Root, "data");
    internal ArchivePaths Paths { get; }
    internal Db Db { get; }
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

    public const string Project = "-Users-test-repo";

    public TestEnv()
    {
        Directory.CreateDirectory(Path.Combine(ClaudeRoot, "projects"));
        Paths = new ArchivePaths(ClaudeRoot, DataDir);
        Paths.EnsureDataDir();
        Db = new Db(Paths.DbPath);
    }

    internal Mirror NewMirror(TimeSpan? staleTail = null) => new(Paths, Db, staleTail ?? TimeSpan.FromMinutes(10)) { Clock = () => Now };

    public string Src(string rel) => Path.Combine(ClaudeRoot, rel);
    public string Raw(string rel) => Path.Combine(DataDir, "raw", rel);

    public static string SessionRel(string sid, string project = Project) => $"projects/{project}/{sid}.jsonl";

    public void Write(string rel, string text, DateTime? mtime = null)
    {
        var p = Src(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        File.SetLastWriteTimeUtc(p, mtime ?? DateTime.UtcNow);
    }

    public void Append(string rel, string text)
    {
        File.AppendAllText(Src(rel), text);
        File.SetLastWriteTimeUtc(Src(rel), DateTime.UtcNow);
    }

    public static string Line(int i) => $"{{\"type\":\"user\",\"uuid\":\"u{i}\",\"message\":{{\"role\":\"user\",\"content\":\"line {i}\"}}}}\n";

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Root, true); } catch (IOException) { }
    }
}
