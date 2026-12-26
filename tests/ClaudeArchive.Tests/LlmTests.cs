using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace ClaudeArchive.Tests;

/// <summary>LocalLlm against a fake HTTP server: no model, no network.</summary>
public class LlmTests
{
    sealed class FakeServer : HttpMessageHandler
    {
        public readonly List<(HttpRequestMessage Request, string Body)> Requests = [];
        public Func<HttpRequestMessage, string, HttpResponseMessage> Answer = (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request, body));
            return Answer(request, body);
        }
    }

    static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    static string Chat(string content) => JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content } } } });

    static readonly JsonObject Schema = JsonNode.Parse("""{"type":"object","required":["title"],"properties":{"title":{"type":"string"}}}""")!.AsObject();

    static LocalLlm New(FakeServer server, string url = "http://127.0.0.1:8098", string model = "local/test", string key = "k") =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Llm:Url"] = url, ["Llm:Model"] = model, ["Llm:ApiKey"] = key, ["Llm:ContextTokens"] = "1000", ["Llm:Darkbloom:Enabled"] = "false",
        }).Build(), handler: server);

    FakeServer Serving(string models, params string[] replies)
    {
        var queue = new Queue<string>(replies);
        return new FakeServer
        {
            Answer = (req, _) => req.RequestUri!.AbsolutePath switch
            {
                "/v1/models" => Json($$"""{"data":[{{string.Join(",", models.Split(',').Select(m => $$"""{"id":"{{m}}"}"""))}}]}"""),
                "/props" => Json("""{"default_generation_settings":{"n_ctx":32768}}"""),
                "/v1/chat/completions" when queue.Count > 0 && queue.Dequeue() is var r =>
                    r.StartsWith("HTTP400", StringComparison.Ordinal) ? Json("""{"error":"bad response_format"}""", HttpStatusCode.BadRequest) : Json(Chat(r)),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            },
        };
    }

    [Theory]
    [InlineData("http://127.0.0.1:8098", true)]
    [InlineData("http://localhost:8098", true)]
    [InlineData("http://[::1]:8098", true)]
    [InlineData("http://192.168.1.20:8098", false)]
    [InlineData("https://api.example.com", false)]
    [InlineData("file:///tmp/x", false)]
    public void Only_loopback_urls_are_used(string url, bool ok) => Assert.Equal(ok, LocalLlm.IsLoopback(url));

    [Fact]
    public async Task A_remote_url_is_refused_without_a_single_request()
    {
        var server = Serving("local/test", """{"title":"x"}""");
        using var llm = New(server, url: "https://models.example.com");
        Assert.Contains("loopback", await llm.Unavailable());
        Assert.Null(await llm.Json("s", "u", "t", Schema));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task A_server_answering_with_another_model_is_not_used()
    {
        var server = Serving("local/other-model", """{"title":"x"}""");
        using var llm = New(server);
        Assert.Contains("serving local/other-model, not local/test", await llm.Unavailable());
        Assert.Null(await llm.Json("s", "u", "t", Schema));
        Assert.DoesNotContain(server.Requests, r => r.Request.RequestUri!.AbsolutePath == "/v1/chat/completions");
    }

    [Fact]
    public async Task Asks_for_schema_constrained_json_with_the_model_and_key_and_strips_think()
    {
        var server = Serving("local/a,local/test", "<think>hmm</think>```json\n{\"title\":\"Rotate logs\"}\n```");
        using var llm = New(server);
        var result = await llm.Json("system text", "user text", "summary", Schema);
        Assert.Equal("Rotate logs", result!.Value.GetProperty("title").GetString());
        var (req, body) = server.Requests.Single(r => r.Request.RequestUri!.AbsolutePath == "/v1/chat/completions");
        Assert.Equal("Bearer k", req.Headers.Authorization!.ToString());
        var json = JsonNode.Parse(body)!;
        Assert.Equal("local/test", json["model"]!.GetValue<string>());
        Assert.Equal("json_schema", json["response_format"]!["type"]!.GetValue<string>());
        Assert.False(json["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
        Assert.Equal("local/test", llm.Model);
        Assert.Equal((int)(32768 * 0.6 * 3), await llm.BudgetChars()); // sized from /props n_ctx
    }

    [Fact]
    public async Task Falls_back_to_json_mode_when_the_schema_is_refused_or_ignored()
    {
        var server = Serving("local/test", "HTTP400", "Sure! Here it is", """{"title":"Second try"}""");
        using var llm = New(server);
        var result = await llm.Json("s", "u", "t", Schema);
        Assert.Equal("Second try", result!.Value.GetProperty("title").GetString());
        var chats = server.Requests.Where(r => r.Request.RequestUri!.AbsolutePath == "/v1/chat/completions").Select(r => JsonNode.Parse(r.Body)!).ToList();
        Assert.Equal(["json_schema", "json_object", "json_object"], chats.Select(c => c["response_format"]!["type"]!.GetValue<string>()));
        Assert.Contains("JSON schema", chats[1]["messages"]![0]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task Gives_up_after_three_unusable_answers()
    {
        using var llm = New(Serving("local/test", "nope", "still nope", """{"other":1}"""));
        Assert.Null(await llm.Json("s", "u", "t", Schema));
        Assert.Contains("not the JSON asked for", llm.LastError);
    }

    [Fact]
    public async Task Nothing_configured_says_so()
    {
        using var llm = new LocalLlm(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Llm:Darkbloom:Enabled"] = "false" }).Build(), handler: new FakeServer());
        Assert.Contains("No local model configured", await llm.Unavailable());
        using var off = new LocalLlm(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Llm:Enabled"] = "false" }).Build(), handler: new FakeServer());
        Assert.Contains("off", await off.Unavailable());
    }

    [Fact]
    public async Task A_missing_model_file_is_reported_before_anything_starts()
    {
        using var llm = new LocalLlm(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Llm:ServerPath"] = "/bin/sh", ["Llm:ModelPath"] = "/nonexistent/model.gguf", ["Llm:Darkbloom:Enabled"] = "false",
        }).Build(), handler: new FakeServer());
        Assert.Contains("/nonexistent/model.gguf does not exist", await llm.Unavailable());
    }
}
