namespace ClaudeArchive;

/// <summary>Where Claude Code keeps its files (the source) and where the archive keeps its own (data/).</summary>
sealed record ArchivePaths(string ClaudeRoot, string DataDir)
{
    /// <summary>Bump when the raw mirror's layout or write rules change in a way a reader would notice.</summary>
    public const int ContractVersion = 1;

    public string RawDir => Path.Combine(DataDir, "raw");
    public string DbPath => Path.Combine(DataDir, "archive.db");
    public string ManifestPath => Path.Combine(RawDir, "manifest.json");
    public string PurgeLog => Path.Combine(DataDir, "purge.log");
    public string RestoreLog => Path.Combine(DataDir, "restore.log");

    /// <summary>The pointer file other local tools read to find data/ (written by scripts/install-launchd.sh).</summary>
    public static string PointerFile =>
        Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(Home, ".config"),
            "claude-archive", "data-dir");

    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string Expand(string p) => p == "~" ? Home : p.StartsWith("~/") ? Path.Combine(Home, p[2..]) : p;

    /// <summary>Configured root, else CLAUDE_CONFIG_DIR, else ~/.claude.</summary>
    public static string ResolveClaudeRoot(string? configured) =>
        Path.GetFullPath(Expand(configured is { Length: > 0 } c ? c
            : Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } e ? e
            : Path.Combine(Home, ".claude")));

    public static ArchivePaths From(IConfiguration config, string contentRoot) => new(
        ResolveClaudeRoot(config["Archive:ClaudeRoot"]),
        Path.GetFullPath(Path.Combine(contentRoot, Expand(config["Archive:DataDir"] ?? "../../data"))));

    /// <summary>Create data/ private to the user, with a .gitignore inside as belt and braces.</summary>
    public void EnsureDataDir()
    {
        Directory.CreateDirectory(RawDir);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(DataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var gi = Path.Combine(DataDir, ".gitignore");
        if (!File.Exists(gi)) File.WriteAllText(gi, "*\n");
    }

    /// <summary>Path relative to the Claude root, always with '/' separators (the key used everywhere).</summary>
    public string Rel(string full) => Path.GetRelativePath(ClaudeRoot, full).Replace('\\', '/');
    public string Source(string rel) => Path.Combine(ClaudeRoot, rel);
    public string Mirror(string rel) => Path.Combine(RawDir, rel);
}
