namespace ClaudeArchive.Tests;

public class PurgeTests
{
    const string A = "22222222-2222-2222-2222-222222222222";
    const string B = "33333333-3333-3333-3333-333333333333";

    static (TestEnv env, Mirror mirror, Purger purger) Setup()
    {
        var env = new TestEnv();
        env.Write(TestEnv.SessionRel(A), TestEnv.Line(1));
        env.Write($"projects/{TestEnv.Project}/{A}/subagents/agent-x.jsonl", TestEnv.Line(2));
        env.Write(TestEnv.SessionRel(B), TestEnv.Line(3));
        var mirror = env.NewMirror();
        mirror.Scan();
        return (env, mirror, new Purger(env.Paths, env.Db, mirror));
    }

    [Fact]
    public void Purging_a_session_removes_exactly_its_files_and_logs_them()
    {
        var (env, mirror, purger) = Setup();
        using var _ = env;
        var r = purger.Run(new PurgeRequest(A, null, null));

        Assert.Equal(2, r.Files);
        Assert.Equal([A], r.Sessions);
        Assert.False(File.Exists(env.Raw(TestEnv.SessionRel(A))));
        Assert.False(Directory.Exists(env.Raw($"projects/{TestEnv.Project}/{A}")));
        Assert.True(File.Exists(env.Raw(TestEnv.SessionRel(B))));
        Assert.Contains(TestEnv.SessionRel(A), File.ReadAllText(env.Paths.PurgeLog));
    }

    [Fact]
    public void A_purged_session_is_not_archived_again_until_its_source_changes()
    {
        var (env, mirror, purger) = Setup();
        using var _ = env;
        purger.Run(new PurgeRequest(A, null, null));

        mirror.Scan();
        Assert.False(File.Exists(env.Raw(TestEnv.SessionRel(A))));

        env.Write(TestEnv.SessionRel(A), TestEnv.Line(1) + TestEnv.Line(4), DateTime.UtcNow.AddMinutes(1)); // resumed later
        mirror.Scan();
        Assert.True(File.Exists(env.Raw(TestEnv.SessionRel(A))));
    }

    [Fact]
    public void Purging_older_than_uses_the_last_activity()
    {
        var (env, mirror, purger) = Setup();
        using var _ = env;
        File.SetLastWriteTimeUtc(env.Raw(TestEnv.SessionRel(B)), DateTime.UtcNow.AddDays(-100));

        var r = purger.Run(new PurgeRequest(null, null, 90));

        Assert.Equal([B], r.Sessions);
        Assert.True(File.Exists(env.Raw(TestEnv.SessionRel(A))));
    }

    [Fact]
    public void Purging_a_project_removes_the_folder()
    {
        var (env, mirror, purger) = Setup();
        using var _ = env;
        var r = purger.Run(new PurgeRequest(null, TestEnv.Project, null));
        Assert.Equal(3, r.Files);
        Assert.False(Directory.Exists(env.Raw($"projects/{TestEnv.Project}")));
    }

    [Theory]
    [InlineData("not-a-guid", null)]
    [InlineData(null, "../escape")]
    [InlineData(null, null)]
    public void Bad_requests_are_refused(string? session, string? project)
    {
        var (env, mirror, purger) = Setup();
        using var _ = env;
        Assert.Throws<ArgumentException>(() => purger.Run(new PurgeRequest(session, project, null)));
        Assert.True(File.Exists(env.Raw(TestEnv.SessionRel(A))));
    }
}
