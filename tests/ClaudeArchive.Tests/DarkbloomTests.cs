using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace ClaudeArchive.Tests;

/// <summary>Darkbloom's files in a temp folder and a fake server: no Darkbloom, no network.</summary>
public sealed class DarkbloomTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("darkbloom-test").FullName;
    readonly List<(string Path, string Model, string? Auth)> _calls = [];

    // Synthetic values only.
    const string Key = "test-" + "key-123";

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    void Files(string route = "this-mac", string baseUrl = "http://127.0.0.1:8001/v1", params string[] loaded)
    {
        File.WriteAllText(Path.Combine(_dir, "local.json"), JsonSerializer.Serialize(new { base_url = baseUrl, api_key = Key, port = 8001 }));
        File.WriteAllText(Path.Combine(_dir, "loaded-models.json"), JsonSerializer.Serialize(new { models = loaded, schema = 1 }));
        File.WriteAllText(Path.Combine(_dir, "provider.toml"), $"[backend]\nroute = 'ignored'\n\n[local]\nmode = 'both'\nroute = '{route}'\n");
    }

    IConfiguration Cfg(Dictionary<string, string?>? extra = null)
    {
        var d = new Dictionary<string, string?>
        {
            ["Llm:Darkbloom:Dir"] = _dir, ["Llm:Darkbloom:ProviderConfig"] = Path.Combine(_dir, "provider.toml"),
            ["Llm:Url"] = "http://127.0.0.1:8098", ["Llm:Model"] = "fallback", ["Llm:ApiKey"] = "f",
        };
        foreach (var (k, v) in extra ?? []) d[k] = v;
        return new ConfigurationBuilder().AddInMemoryCollection(d).Build();
    }

    sealed class Handler(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            answer(r, r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct));
    }

    static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    static readonly JsonObject Schema = JsonNode.Parse("""{"type":"object","required":["title"],"properties":{"title":{"type":"string"}}}""")!.AsObject();

    /// <summary>Darkbloom on 8001 answers per model (null = 429); the fallback on 8098 serves "fallback".</summary>
    LocalLlm Llm(Dictionary<string, string?> darkbloomAnswers, bool darkbloomDown = false) => new(Cfg(), handler: new Handler((req, body) =>
    {
        var model = req.RequestUri!.AbsolutePath == "/v1/chat/completions" ? JsonNode.Parse(body)!["model"]!.GetValue<string>() : "";
        _calls.Add((req.RequestUri.Port + req.RequestUri.AbsolutePath, model, req.Headers.Authorization?.Parameter));
        if (req.RequestUri.Port == 8001)
        {
            if (darkbloomDown) throw new HttpRequestException("Connection refused");
            return darkbloomAnswers.GetValueOrDefault(model) is { } title
                ? Json(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = $$"""{"title":"{{title}}"}""" } } } }))
                : Json("""{"error":"not enough memory"}""", HttpStatusCode.TooManyRequests);
        }
        return req.RequestUri.AbsolutePath switch
        {
            "/v1/models" => Json("""{"data":[{"id":"fallback"}]}"""),
            "/v1/chat/completions" => Json("""{"choices":[{"message":{"content":"{\"title\":\"from fallback\"}"}}]}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }));

    [Fact]
    public void Picks_loaded_models_in_preference_order_and_leaves_unranked_ones_out()
    {
        Files(loaded: ["gpt-oss-20b", "other-model", "EigenLabs/Qwen3.8-27B-4bit-mtp", "qwen3.6-35b-a3b-vl"]);
        var (t, skipped) = new Darkbloom(Cfg()).Find();
        Assert.Null(skipped);
        Assert.Equal(["EigenLabs/Qwen3.8-27B-4bit-mtp", "qwen3.6-35b-a3b-vl", "gpt-oss-20b"], t!.Models);
        Assert.Equal("http://127.0.0.1:8001", t.Url); // base_url's /v1 removed: requests add it
    }

    [Theory]
    [InlineData("my-macs", "http://127.0.0.1:8001/v1", "route is my-macs")]
    [InlineData("my-macs-first", "http://127.0.0.1:8001/v1", "route is my-macs-first")]
    [InlineData("this-mac", "http://10.0.0.5:8001/v1", "not loopback")]
    public void Skipped_when_requests_could_leave_the_machine(string route, string url, string why)
    {
        Files(route, url, loaded: ["qwen3.6-35b"]);
        var (t, skipped) = new Darkbloom(Cfg()).Find();
        Assert.Null(t);
        Assert.Contains(why, skipped);
        Assert.DoesNotContain(Key, skipped);
    }

    [Fact]
    public void Skipped_when_not_installed_or_nothing_preferred_is_loaded()
    {
        Assert.Equal("not installed", new Darkbloom(Cfg()).Find().Skipped);
        Files(loaded: ["some-other-model"]);
        Assert.Contains("none of its loaded models", new Darkbloom(Cfg()).Find().Skipped);
    }

    [Fact]
    public async Task Uses_the_best_loaded_model_with_its_key_before_the_fallback()
    {
        Files(loaded: ["qwen3.6-35b", "qwen3.8-27b"]);
        using var llm = Llm(new() { ["qwen3.8-27b"] = "from darkbloom" });
        Assert.Null(await llm.Unavailable());
        var r = await llm.Json("s", "u", "t", Schema);
        Assert.Equal("from darkbloom", r!.Value.GetProperty("title").GetString());
        Assert.Equal([("8001/v1/chat/completions", "qwen3.8-27b", Key)], _calls);
        Assert.Equal(("qwen3.8-27b", "darkbloom"), (llm.Model, llm.Source));
    }

    [Fact]
    public async Task A_busy_model_passes_to_the_next_loaded_one_then_to_the_fallback()
    {
        Files(loaded: ["qwen3.8-27b", "qwen3.6-35b"]);
        using var llm = Llm(new() { ["qwen3.8-27b"] = null, ["qwen3.6-35b"] = "second" });
        Assert.Equal("second", (await llm.Json("s", "u", "t", Schema))!.Value.GetProperty("title").GetString());

        _calls.Clear();
        using var allBusy = Llm(new() { ["qwen3.8-27b"] = null, ["qwen3.6-35b"] = null });
        Assert.Equal("from fallback", (await allBusy.Json("s", "u", "t", Schema))!.Value.GetProperty("title").GetString());
        Assert.Equal(["qwen3.8-27b", "qwen3.6-35b"], _calls.Where(c => c.Path.StartsWith("8001", StringComparison.Ordinal)).Select(c => c.Model));
        Assert.Equal("configured", allBusy.Source);
    }

    [Fact]
    public async Task Darkbloom_not_answering_goes_straight_to_the_fallback()
    {
        Files(loaded: ["qwen3.8-27b", "qwen3.6-35b"]);
        using var llm = Llm([], darkbloomDown: true);
        Assert.Equal("from fallback", (await llm.Json("s", "u", "t", Schema))!.Value.GetProperty("title").GetString());
        Assert.Single(_calls, c => c.Path.StartsWith("8001", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_budget_fits_the_smaller_of_darkbloom_and_the_fallback()
    {
        Files(loaded: ["qwen3.8-27b"]);
        using var llm = new LocalLlm(Cfg(new() { ["Llm:ContextTokens"] = "16384", ["Llm:Darkbloom:ContextTokens"] = "65536" }), handler: new Handler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound)));
        Assert.Equal((int)(16384 * 0.6 * 3), await llm.BudgetChars());
    }
}
