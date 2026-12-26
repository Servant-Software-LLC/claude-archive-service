using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeArchive;

/// <summary>
/// Models a local Darkbloom provider already has loaded, tried before the archive's other models so it need not load
/// its own copy. Read from Darkbloom's files at each use, never cached: local.json (address and key) and
/// loaded-models.json (what is in memory; /v1/models also lists models that are not). Used only when the address is
/// loopback and Darkbloom's [local] route is in Llm:Darkbloom:Routes, because other routes can pass requests on to other
/// machines. The key is read for the request and never logged, stored or shown.
/// </summary>
sealed partial class Darkbloom(IConfiguration cfg)
{
    public sealed record Target(string Url, string Key, IReadOnlyList<string> Models, int ContextTokens);

    bool Enabled => cfg.GetValue("Llm:Darkbloom:Enabled", true);
    string Dir => ArchivePaths.Expand(cfg["Llm:Darkbloom:Dir"] is { Length: > 0 } d ? d : "~/.darkbloom");
    string ProviderConfig => ArchivePaths.Expand(cfg["Llm:Darkbloom:ProviderConfig"] is { Length: > 0 } p ? p : "~/.config/darkbloom/provider.toml");
    string[] Routes => cfg.GetSection("Llm:Darkbloom:Routes").Get<string[]>() is { Length: > 0 } r ? r : ["this-mac"];
    string[] Prefer => cfg.GetSection("Llm:Darkbloom:Prefer").Get<string[]>() is { Length: > 0 } p ? p : ["qwen4-35b", "qwen3.8-27b", "qwen3.6-35b", "gpt-oss"];

    /// <summary>Where to send a request, or why Darkbloom is skipped. Reads files only; contacts nothing.</summary>
    public (Target? Target, string? Skipped) Find()
    {
        if (!Enabled) return (null, "off (Llm:Darkbloom:Enabled is false)");
        var local = Path.Combine(Dir, "local.json");
        if (!File.Exists(local)) return (null, "not installed");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(local));
            var baseUrl = Parser.Str(doc.RootElement, "base_url")?.TrimEnd('/');
            var key = Parser.Str(doc.RootElement, "api_key");
            if (baseUrl is null || key is null) return (null, "local.json has no base_url or api_key");
            if (baseUrl.EndsWith("/v1", StringComparison.Ordinal)) baseUrl = baseUrl[..^3];
            if (!LocalLlm.IsLoopback(baseUrl)) return (null, $"its address {baseUrl} is not loopback");

            if (Route() is not { } route) return (null, "its [local] route is unknown");
            if (!Routes.Contains(route, StringComparer.OrdinalIgnoreCase))
                return (null, $"its route is {route}, which can send requests off this machine (allowed: {string.Join(", ", Routes)})");

            var models = Best(Loaded());
            if (models.Count == 0) return (null, "none of its loaded models is in Llm:Darkbloom:Prefer");
            return (new Target(baseUrl, key, models, cfg.GetValue("Llm:Darkbloom:ContextTokens", 32768)), null);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return (null, $"its files could not be read ({e.GetType().Name})");
        }
    }

    string? Route()
    {
        if (!File.Exists(ProviderConfig)) return null;
        var section = "";
        foreach (var raw in File.ReadLines(ProviderConfig))
        {
            var line = raw.Trim();
            if (line.StartsWith('[')) { section = line.Trim('[', ']').Trim(); continue; }
            if (section == "local" && RouteLine().Match(line) is { Success: true } m) return m.Groups[1].Value;
        }
        return null;
    }

    List<string> Loaded()
    {
        var path = Path.Combine(Dir, "loaded-models.json");
        if (!File.Exists(path)) return [];
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.TryGetProperty("models", out var m) && m.ValueKind == JsonValueKind.Array
            ? m.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : Parser.Str(e, "id")).OfType<string>().ToList()
            : [];
    }

    /// <summary>Loaded models in Prefer's order (each entry matched as part of the name); models it names nowhere are left out.</summary>
    public List<string> Best(IEnumerable<string> loaded) =>
        loaded.Select(m => (m, rank: Array.FindIndex(Prefer, p => m.Contains(p, StringComparison.OrdinalIgnoreCase))))
              .Where(x => x.rank >= 0).OrderBy(x => x.rank).Select(x => x.m).ToList();

    [GeneratedRegex("""^route\s*=\s*['"]([^'"]+)['"]""")]
    private static partial Regex RouteLine();
}
