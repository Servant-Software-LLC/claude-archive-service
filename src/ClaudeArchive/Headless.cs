using System.Text.Json;

namespace ClaudeArchive;

/// <summary>
/// Headless runs: sessions nobody sat at. <c>claude -p</c> and the SDK (entrypoint <c>sdk-cli</c>), and sessions in
/// temporary folders, which are where agents and test harnesses start them. Open loops ignore them, and the dashboard
/// hides them unless asked. Settings: <c>Headless:Entrypoints</c> (default <c>["sdk-cli"]</c>) and <c>Headless:Folders</c>
/// (folders to add to the temporary ones).
/// </summary>
sealed class Headless(IConfiguration cfg)
{
    public string[] Entrypoints => cfg.GetSection("Headless:Entrypoints").Get<string[]>() ?? ["sdk-cli"];

    /// <summary>Folder prefixes, each ending in '/'.</summary>
    public string[] Folders =>
        (cfg.GetSection("Headless:Folders").Get<string[]>() ?? []).Select(ArchivePaths.Expand)
        .Concat(["/tmp/", "/private/tmp/", "/var/folders/", "/private/var/folders/", Path.GetTempPath()])
        .Where(f => f.Trim('/').Length > 0).Select(f => f.TrimEnd('/') + "/").Distinct(StringComparer.Ordinal).ToArray();

    public bool Is(string? entrypoint, string? cwd) =>
        (entrypoint != null && Entrypoints.Contains(entrypoint, StringComparer.OrdinalIgnoreCase))
        || (cwd != null && Folders.Any(f => (cwd + "/").StartsWith(f, StringComparison.Ordinal)));

    /// <summary>The rule as SQL parameters, for <see cref="Sql"/>.</summary>
    public (string, object?)[] Args(bool include) =>
    [
        ("$hl", include ? null : 1),
        ("$hl_eps", JsonSerializer.Serialize(Entrypoints.Select(e => e.ToLowerInvariant()))),
        ("$hl_dirs", JsonSerializer.Serialize(Folders)),
    ];

    /// <summary>A WHERE condition on sessions <c>s</c>: true unless <c>$hl</c> is set and the session is headless.</summary>
    public const string Sql = """
        ($hl IS NULL OR NOT (
            lower(COALESCE(s.entrypoint, '')) IN (SELECT value FROM json_each($hl_eps))
            OR EXISTS (SELECT 1 FROM json_each($hl_dirs) d WHERE substr(COALESCE(s.cwd, '') || '/', 1, length(d.value)) = d.value)))
        """;

    /// <summary>No rule: every session is shown (the default for callers that don't ask).</summary>
    public static readonly (string, object?)[] IncludeAll = [("$hl", null), ("$hl_eps", "[]"), ("$hl_dirs", "[]")];
}
