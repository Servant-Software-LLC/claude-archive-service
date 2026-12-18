namespace ClaudeArchive.Tests;

/// <summary>
/// One case per credential shape. Every value here is fake and shaped only to match; each is split in two so that
/// secret scanners do not flag the source.
/// </summary>
public class RedactTests
{
    [Theory]
    [InlineData("key AKIA" + "ABCDEFGHIJKLMNOP here", "aws-key")]
    [InlineData("aws_secret_access_key = " + "abcdEFGHijklMNOPqrst" + "UVWXyz0123456789+/AB", "aws-secret")]
    [InlineData("token ghp" + "_abcdefghijklmnopqrstuvwxyz0123456789AB done", "github-token")]
    [InlineData("github" + "_pat_11ABCDEFG0123456789_abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123", "github-token")]
    [InlineData("export ANTHROPIC_API_KEY=sk-" + "ant-api03-abcdefghijklmnopqrstuvwxyz", "anthropic-key")]
    [InlineData("OPENAI sk-" + "proj-abcdefghijklmnopqrstuvwxyz012345", "openai-key")]
    [InlineData("slack xox" + "b-123456789012-abcdefghijkl", "slack-token")]
    [InlineData("google AI" + "zaSyA-abcdefghijklmnopqrstuvwxyz01234", "google-key")]
    [InlineData("jwt eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U", "jwt")]
    [InlineData("Authorization: Bearer abcdefghijklmnop1234567890", "bearer")]
    [InlineData("Server=db;User Id=sa;Password=Sup3rS3cret!;", "connection-string")]
    [InlineData("postgres://admin:hunter2pass@db.example:5432/app", "url-password")]
    [InlineData("password: correct-horse-battery", "password")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nMIIEow\n-----END RSA PRIVATE KEY-----", "pem")]
    public void Masks_each_credential_shape(string input, string kind)
    {
        var output = Redact.Text(input);
        Assert.Contains($"[REDACTED:{kind}]", output);
        Assert.Equal(output, Redact.Text(output)); // redacting twice changes nothing
    }

    [Theory]
    [InlineData("hunter2pass")]
    [InlineData("Sup3rS3cret!")]
    [InlineData("correct-horse-battery")]
    public void The_secret_itself_is_gone(string secret)
    {
        var text = $"postgres://admin:hunter2pass@db.example/app Password=Sup3rS3cret!; password: correct-horse-battery";
        Assert.DoesNotContain(secret, Redact.Text(text));
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("The password policy requires 12 characters")]
    [InlineData("see https://github.com/example/widget/pull/7")]
    [InlineData("var key = GetKey();")]
    public void Ordinary_text_is_left_alone(string input) => Assert.Equal(input, Redact.Text(input));
}
