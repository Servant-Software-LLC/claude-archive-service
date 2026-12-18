using System.Text.RegularExpressions;

namespace ClaudeArchive;

/// <summary>
/// Masks common credential shapes before text is indexed, served, or sent to the local model. The raw mirror stays
/// verbatim; everything derived from it goes through here, so a secret is neither shown nor searchable.
/// </summary>
static partial class Redact
{
    static readonly (string Kind, Regex Pattern, int Group)[] Patterns =
    [
        ("pem", Pem(), 0),
        ("aws-key", AwsKey(), 0),
        ("aws-secret", AwsSecret(), 1),
        ("github-token", GitHub(), 0),
        ("anthropic-key", Anthropic(), 0),
        ("openai-key", OpenAi(), 0),
        ("slack-token", Slack(), 0),
        ("google-key", Google(), 0),
        ("jwt", Jwt(), 0),
        ("bearer", Bearer(), 1),
        ("connection-string", ConnPassword(), 1),
        ("url-password", UrlPassword(), 1),
        ("password", Password(), 1),
    ];

    public static string Text(string? s)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        foreach (var (kind, re, group) in Patterns)
        {
            if (!re.IsMatch(s)) continue;
            s = re.Replace(s, m =>
            {
                if (group == 0) return $"[REDACTED:{kind}]";
                var g = m.Groups[group];
                if (g.Value.StartsWith("[REDACTED:", StringComparison.Ordinal)) return m.Value; // an earlier, more specific pattern got it
                return m.Value[..(g.Index - m.Index)] + $"[REDACTED:{kind}]" + m.Value[(g.Index - m.Index + g.Length)..];
            });
        }
        return s;
    }

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----|$)")]
    private static partial Regex Pem();

    [GeneratedRegex(@"\b(?:AKIA|ASIA|AGPA|AIDA|AROA)[A-Z0-9]{16}\b")]
    private static partial Regex AwsKey();

    [GeneratedRegex(@"(?i)aws_?secret_?access_?key[""']?\s*[:=]\s*[""']?([A-Za-z0-9/+=]{40})")]
    private static partial Regex AwsSecret();

    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{60,})\b")]
    private static partial Regex GitHub();

    [GeneratedRegex(@"\bsk-ant-[A-Za-z0-9_\-]{20,}")]
    private static partial Regex Anthropic();

    [GeneratedRegex(@"\bsk-(?:proj-|live_|test_)?[A-Za-z0-9_\-]{20,}")]
    private static partial Regex OpenAi();

    [GeneratedRegex(@"\bxox[abposr]-[A-Za-z0-9\-]{10,}")]
    private static partial Regex Slack();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z_\-]{35}\b")]
    private static partial Regex Google();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]{8,}\.eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}")]
    private static partial Regex Jwt();

    [GeneratedRegex(@"(?i)\bBearer\s+([A-Za-z0-9_\-\.=+/]{16,})")]
    private static partial Regex Bearer();

    [GeneratedRegex(@"(?i)\b(?:password|pwd)\s*=\s*([^;""'\s]{3,})(?=;|""|'|\s|$)")]
    private static partial Regex ConnPassword();

    [GeneratedRegex(@"\b[a-z][a-z0-9+.\-]*://[^\s:/@]+:([^\s@/]{3,})@")]
    private static partial Regex UrlPassword();

    [GeneratedRegex(@"(?i)\b(?:passwd|password|secret|api_?key|access_?token|auth_?token|client_?secret)[""']?\s*[:=]\s*[""']?([^\s""',;}{]{6,})")]
    private static partial Regex Password();
}
