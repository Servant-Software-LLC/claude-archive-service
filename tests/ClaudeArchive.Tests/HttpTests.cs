using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace ClaudeArchive.Tests;

/// <summary>The real app over a temp Claude root and data dir.</summary>
public sealed class AppFactory : WebApplicationFactory<Program>
{
    public TestEnv Env { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Archive:ClaudeRoot", Env.ClaudeRoot);
        builder.UseSetting("Archive:DataDir", Env.DataDir);
        builder.UseSetting("Herdr:Enabled", "false");
        builder.UseSetting("Llm:Enabled", "false");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) Env.Dispose();
    }
}

public class HttpTests : IClassFixture<AppFactory>
{
    readonly AppFactory _app;
    public HttpTests(AppFactory app) => _app = app;

    [Fact]
    public async Task Status_reports_the_contract_and_the_data_dir()
    {
        var json = await _app.CreateClient().GetFromJsonAsync<JsonElement>("/api/status");
        Assert.Equal(1, json.GetProperty("contract_version").GetInt32());
        Assert.Equal(_app.Env.DataDir, json.GetProperty("data_dir").GetString());
    }

    [Fact]
    public async Task A_cross_origin_post_is_refused()
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/rescan");
        req.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await _app.CreateClient().SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task A_localhost_post_is_allowed()
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/rescan");
        req.Headers.Add("Origin", "https://localhost:5175");
        Assert.Equal(HttpStatusCode.Accepted, (await _app.CreateClient().SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task A_foreign_host_header_is_refused()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/status");
        req.Headers.Host = "attacker.example";
        Assert.Equal(HttpStatusCode.BadRequest, (await _app.CreateClient().SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Purge_rejects_a_bad_session_id()
    {
        var res = await _app.CreateClient().PostAsJsonAsync("/api/purge", new { session = "../../etc" });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }
}
