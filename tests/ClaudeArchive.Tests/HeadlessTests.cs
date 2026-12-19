using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace ClaudeArchive.Tests;

public class HeadlessTests : IDisposable
{
    readonly TestEnv _env = new();
    const string Person = "aaaaaaaa-2222-0000-0000-000000000001", InTemp = "aaaaaaaa-2222-0000-0000-000000000002",
        ViaSdk = "aaaaaaaa-2222-0000-0000-000000000003";

    public void Dispose() => _env.Dispose();

    static Headless Rule(Dictionary<string, string?>? settings = null) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build());

    [Theory]
    [InlineData("cli", "/Users/test/repo", false)]
    [InlineData("claude-desktop", "/Users/test/repo", false)]
    [InlineData("sdk-cli", "/Users/test/repo", true)]
    [InlineData("SDK-CLI", "/Users/test/repo", true)]
    [InlineData("cli", "/private/tmp/agent/scratchpad", true)]
    [InlineData("cli", "/tmp", true)]
    [InlineData("cli", "/private/var/folders/xy/T/tmp.abc", true)]
    [InlineData("cli", "/tmpfiles/repo", false)] // a prefix of the folder name is not the folder
    [InlineData(null, null, false)]
    public void Recognises_headless_runs(string? entrypoint, string? cwd, bool headless) =>
        Assert.Equal(headless, Rule().Is(entrypoint, cwd));

    [Fact]
    public void Configured_folders_and_entrypoints_count_too()
    {
        var rule = Rule(new() { ["Headless:Folders:0"] = "/Users/test/arena/", ["Headless:Entrypoints:0"] = "bench" });
        Assert.True(rule.Is("cli", "/Users/test/arena/run-1"));
        Assert.True(rule.Is("cli", "/Users/test/arena"));
        Assert.True(rule.Is("bench", "/Users/test/repo"));
        Assert.False(rule.Is("sdk-cli", "/Users/test/repo")); // the configured list replaces the default
    }

    void Session(string sid, string cwd, string entrypoint, string words)
    {
        string Rec(string type, string uuid, object content, int s) => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = type, ["uuid"] = uuid, ["sessionId"] = sid, ["cwd"] = cwd, ["entrypoint"] = entrypoint,
            ["timestamp"] = $"2026-12-02T10:00:{s:00}.000Z",
            ["message"] = type == "user" ? new { role = "user", content } : new { id = "m-" + uuid, role = "assistant", content, model = "claude-opus-5-5" },
        }) + "\n";
        _env.Write(TestEnv.SessionRel(sid, cwd.Replace('/', '-')),
            Rec("user", sid[..8] + "-p", $"look for the {words}", 1) + Rec("assistant", sid[..8] + "-r", new[] { new { type = "text", text = $"Found the {words}." } }, 2));
    }

    Db Indexed()
    {
        Session(Person, "/Users/test/repo", "cli", "quokka");
        Session(InTemp, "/private/tmp/agent/scratchpad", "cli", "quokka");
        Session(ViaSdk, "/Users/test/bench", "sdk-cli", "quokka");
        _env.NewMirror().Scan();
        var turns = new Turns(_env.Db);
        var indexer = new Indexer(_env.Paths, _env.Db);
        indexer.SessionsChanged += s => turns.Rebuild(s);
        indexer.Run();
        return _env.Db;
    }

    [Fact]
    public void Sessions_projects_search_and_recent_leave_headless_runs_out_only_when_asked()
    {
        var db = Indexed();
        var rule = Rule();
        string[] all = [Person, InTemp, ViaSdk];
        static string[] Ids(IEnumerable<Dictionary<string, object?>> rows, string key = "id") =>
            rows.Select(r => (string)r[key]!).Distinct().Order().ToArray();

        Assert.Equal(all, Ids(db.Sessions()));
        Assert.Equal(all, Ids(db.Sessions(headless: rule.Args(true))));
        Assert.Equal([Person], Ids(db.Sessions(headless: rule.Args(false))));

        Assert.Equal(3, db.Projects().Count);
        Assert.Equal("/Users/test/repo", Assert.Single(db.Projects(rule.Args(false)))["cwd"]);

        Assert.Equal(all, Ids(db.Search(new SearchFilter { Q = "quokka" }), "session_id"));
        Assert.Equal([Person], Ids(db.Search(new SearchFilter { Q = "quokka", Headless = rule.Args(false) }), "session_id"));
        Assert.Equal(1, db.SearchCount(new SearchFilter { Q = "quokka", Headless = rule.Args(false), Role = "assistant" }));

        Assert.Equal(all, Ids(db.Recent(new RecentFilter()), "session_id"));
        Assert.Equal([Person], Ids(db.Recent(new RecentFilter { Headless = rule.Args(false) }), "session_id"));
    }
}
