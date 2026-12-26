using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ClaudeArchive;

/// <summary>A local model that answers with JSON. The only thing summaries and insights need, and what tests fake.</summary>
interface ILlm
{
    /// <summary>Why no model is available right now, or null when one is.</summary>
    Task<string?> Unavailable(CancellationToken ct = default);

    /// <summary>The prompt budget in characters (about 3 per token, 60 % of the context).</summary>
    Task<int> BudgetChars(CancellationToken ct = default);

    /// <summary>Ask for JSON matching a schema. Null when no model is available.</summary>
    Task<JsonElement?> Json(string system, string user, string schemaName, JsonObject schema, CancellationToken ct = default);

    string? Model { get; }
}

/// <summary>
/// An OpenAI-compatible model on this machine. First the best model a local Darkbloom already has loaded (see
/// <see cref="Darkbloom"/>), trying the next loaded one when it is busy. Then a configured server (Llm:Url, Llm:Model, Llm:ApiKey), used only
/// after /v1/models lists the configured model, because a port answering proves nothing about which model answers.
/// Otherwise starts its own llama.cpp server (Llm:ServerPath, Llm:ModelPath) on Llm:Port with a random per-start key, and
/// stops it after Llm:IdleMinutes. Every URL must be loopback: no text leaves the machine.
/// </summary>
sealed partial class LocalLlm : ILlm, IDisposable
{
    readonly IConfiguration _cfg;
    readonly ILogger? _log;
    readonly HttpClient _http;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly Timer _idle;
    Process? _own;
    string? _ownKey;
    DateTime _lastUse = DateTime.UtcNow;
    DateTime _startFailed = DateTime.MinValue;
    readonly Queue<string> _stderr = new();
    (string Url, string? Key, string Model, bool Own)? _resolved;
    DateTime _resolvedAt;
    int? _ctx;
    readonly Darkbloom _darkbloom;
    (string Model, string Source)? _answered;

    public LocalLlm(IConfiguration cfg, ILogger<LocalLlm>? log = null, HttpMessageHandler? handler = null)
    {
        _cfg = cfg;
        _log = log;
        _darkbloom = new Darkbloom(cfg);
        _http = handler is null ? new HttpClient { Timeout = TimeSpan.FromMinutes(10) } : new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        _idle = new Timer(_ => StopIfIdle(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    bool Enabled => _cfg.GetValue("Llm:Enabled", true);
    string? Url => Setting("Llm:Url")?.TrimEnd('/');
    string? ConfiguredModel => Setting("Llm:Model");
    string? ServerPath => Setting("Llm:ServerPath") is { } p ? ArchivePaths.Expand(p) : null;
    string? ModelPath => Setting("Llm:ModelPath") is { } p ? ArchivePaths.Expand(p) : null;
    int Port => _cfg.GetValue("Llm:Port", 8093);
    TimeSpan IdleStop => TimeSpan.FromMinutes(_cfg.GetValue("Llm:IdleMinutes", 10));
    string? Setting(string key) => _cfg[key] is { Length: > 0 } v ? v : null;

    /// <summary>The model that answered last, else the fallback that would answer now.</summary>
    public string? Model => _answered?.Model ?? _resolved?.Model;
    public string? Source => _answered?.Source ?? (_resolved is { } r ? (r.Own ? "own" : "configured") : null);
    public string? LastError { get; private set; }

    /// <summary>What is known now, without contacting or starting anything (status pages poll this).</summary>
    public object State => new
    {
        enabled = Enabled, model = Model, source = Source, error = LastError,
        darkbloom = DarkbloomState(),
        own_server = _own is { HasExited: false } ? $"llama.cpp on 127.0.0.1:{Port}" : null,
        configured = Url != null ? "server" : ServerPath != null ? "own" : "none",
    };

    /// <summary>Which Darkbloom models would be tried, best first, or why Darkbloom is skipped.</summary>
    string DarkbloomState() => _darkbloom.Find() is var (t, skipped) && t != null
        ? $"tried first: {string.Join(", ", t.Models)}" : $"skipped: {skipped}";

    /// <summary>Only 127.0.0.1, ::1 and localhost: transcripts never leave the machine, even redacted.</summary>
    public static bool IsLoopback(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"
        && (u.IsLoopback || u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    public async Task<string?> Unavailable(CancellationToken ct = default)
    {
        if (!Enabled) return "Local AI is off (Llm:Enabled is false).";
        if (_darkbloom.Find().Target != null) return null;
        return await Resolve(ct) is null ? LastError ?? "No local model" : null;
    }

    /// <summary>Sized for the smallest model that may answer, since a busy Darkbloom hands the prompt to the fallback.</summary>
    public Task<int> BudgetChars(CancellationToken ct = default)
    {
        var tokens = _ctx ?? _cfg.GetValue("Llm:ContextTokens", 16384);
        if (_darkbloom.Find().Target is { } t) tokens = Math.Min(tokens, t.ContextTokens);
        return Task.FromResult((int)(tokens * 0.6 * 3));
    }

    async Task<(string Url, string? Key, string Model, bool Own)?> Resolve(CancellationToken ct)
    {
        if (!Enabled) { LastError = "Local AI is off (Llm:Enabled is false)."; return null; }
        await _gate.WaitAsync(ct);
        try
        {
            if (_resolved is { } r && (r.Own ? _own is { HasExited: false } : DateTime.UtcNow - _resolvedAt < TimeSpan.FromMinutes(1))) return r;
            _resolved = null;

            if (Url is { } url && ConfiguredModel is { } model)
            {
                if (!IsLoopback(url)) LastError = $"Llm:Url must be a loopback address (127.0.0.1, ::1 or localhost); {url} is not used.";
                else if (await ListsModel(url, Setting("Llm:ApiKey"), model, ct) is { } why) LastError = why;
                else return await Use((url, Setting("Llm:ApiKey"), model, false), ct);
            }
            if (ServerPath is { } server && ModelPath is { } gguf)
            {
                if (!File.Exists(server)) LastError = $"Llm:ServerPath {server} does not exist.";
                else if (!File.Exists(gguf)) LastError = $"Llm:ModelPath {gguf} does not exist (is its drive mounted?).";
                else if (DateTime.UtcNow - _startFailed < TimeSpan.FromMinutes(10)) { } // keep the last error; retry later
                else if (await StartOwn(server, gguf, ct) is { } own) return await Use(own, ct);
                else _startFailed = DateTime.UtcNow;
            }
            else if (Url is null) LastError = "No local model configured: set Llm:Url and Llm:Model, or Llm:ServerPath and Llm:ModelPath.";
            return null;
        }
        finally { _gate.Release(); }
    }

    async Task<(string, string?, string, bool)> Use((string Url, string? Key, string Model, bool Own) r, CancellationToken ct)
    {
        _resolved = r;
        _resolvedAt = DateTime.UtcNow;
        LastError = null;
        _ctx ??= await ContextTokens(r.Url, r.Key, ct);
        return r;
    }

    /// <summary>Null when the server lists the model, else why not.</summary>
    async Task<string?> ListsModel(string url, string? key, string model, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url + "/v1/models");
            if (key != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var res = await _http.SendAsync(req, cts.Token);
            if (!res.IsSuccessStatusCode) return $"{url} answered /v1/models with {(int)res.StatusCode}.";
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var ids = doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
                ? data.EnumerateArray().Select(m => Parser.Str(m, "id")).OfType<string>().ToList() : [];
            return ids.Contains(model) ? null : $"{url} is serving {string.Join(", ", ids.DefaultIfEmpty("nothing"))}, not {model}.";
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return $"Nothing answered at {url}.";
        }
    }

    async Task<int?> ContextTokens(string url, string? key, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url + "/props");
            if (key != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            if (root.TryGetProperty("default_generation_settings", out var g) && g.TryGetProperty("n_ctx", out var n) && n.TryGetInt32(out var v)) return v;
            if (root.TryGetProperty("n_ctx", out n) && n.TryGetInt32(out v)) return v;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException) { }
        return null;
    }

    async Task<(string, string?, string, bool)?> StartOwn(string server, string gguf, CancellationToken ct)
    {
        _ownKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var url = $"http://127.0.0.1:{Port}";
        if (await Answers(url, ct))
        {
            LastError = $"Port {Port} is already in use by another server; the archive will not share it.";
            return null;
        }
        var psi = new ProcessStartInfo(server) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "--host", "127.0.0.1", "--port", Port.ToString(System.Globalization.CultureInfo.InvariantCulture), "-m", gguf,
                     "--alias", Alias(gguf), "--api-key", _ownKey, "-c", _cfg.GetValue("Llm:ContextTokens", 16384).ToString(System.Globalization.CultureInfo.InvariantCulture),
                     "--jinja", "--no-webui" })
            psi.ArgumentList.Add(a);
        foreach (var a in (_cfg.GetSection("Llm:ServerArgs").Get<string[]>() ?? [])) psi.ArgumentList.Add(a);
        try
        {
            _own = Process.Start(psi)!;
            _own.OutputDataReceived += (_, _) => { };
            lock (_stderr) _stderr.Clear();
            _own.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not { Length: > 0 } line) return;
                lock (_stderr) { _stderr.Enqueue(line); while (_stderr.Count > 40) _stderr.Dequeue(); }
            };
            _own.BeginOutputReadLine();
            _own.BeginErrorReadLine();
        }
        catch (Exception e)
        {
            LastError = $"Could not start {server}: {e.Message}";
            return null;
        }
        _log?.LogInformation("Started llama.cpp (pid {Pid}) on {Url}", _own.Id, url);
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(_cfg.GetValue("Llm:StartSeconds", 300));
        while (DateTime.UtcNow < until && !_own.HasExited)
        {
            if (await ListsModel(url, _ownKey, Alias(gguf), ct) is null && await Healthy(url, ct)) return (url, _ownKey, Alias(gguf), true);
            await Task.Delay(1000, ct);
        }
        string why;
        lock (_stderr) why = _stderr.LastOrDefault(l => l.Contains(" E ", StringComparison.Ordinal) || l.Contains("error", StringComparison.OrdinalIgnoreCase)) ?? "";
        why = Regex.Replace(why, @"^[\d.]+ E\s+", "").Trim();
        LastError = (_own.HasExited ? $"llama.cpp exited with code {_own.ExitCode} while loading {Path.GetFileName(gguf)}" : "llama.cpp did not become ready in time")
                    + (why.Length > 0 ? $": {why}" : ".");
        StopOwn();
        return null;
    }

    /// <summary>The own server's model id: the model file's name, so status and summaries say which model answered.</summary>
    static string Alias(string gguf) => Path.GetFileNameWithoutExtension(gguf);

    async Task<bool> Answers(string url, CancellationToken ct)
    {
        try { using var r = await _http.GetAsync(url + "/health", ct); return true; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return false; }
    }

    async Task<bool> Healthy(string url, CancellationToken ct)
    {
        try { using var r = await _http.GetAsync(url + "/health", ct); return r.IsSuccessStatusCode; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return false; }
    }

    void StopIfIdle()
    {
        if (_own is { HasExited: false } && DateTime.UtcNow - _lastUse > IdleStop)
        {
            _log?.LogInformation("Stopping idle llama.cpp (pid {Pid})", _own.Id);
            StopOwn();
        }
    }

    void StopOwn()
    {
        try { if (_own is { HasExited: false }) _own.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        _own?.Dispose();
        _own = null;
        _ownKey = null;
        _ctx = null;
        if (_resolved is { Own: true }) _resolved = null;
    }

    public async Task<JsonElement?> Json(string system, string user, string schemaName, JsonObject schema, CancellationToken ct = default)
    {
        if (!Enabled) { LastError = "Local AI is off (Llm:Enabled is false)."; return null; }
        if (_darkbloom.Find().Target is { } t)
            foreach (var model in t.Models)
            {
                var (result, outcome) = await Ask(t.Url, t.Key, model, "darkbloom", system, user, schemaName, schema, ct);
                if (result != null) return result;
                if (outcome == Outcome.Unreachable) break; // no point trying its other models
                _log?.LogInformation("Darkbloom model {Model} did not answer usably ({Outcome}); trying the next", model, outcome);
            }
        if (await Resolve(ct) is not { } r) return null;
        _lastUse = DateTime.UtcNow;
        var (own, how) = await Ask(r.Url, r.Key, r.Model, r.Own ? "own" : "configured", system, user, schemaName, schema, ct);
        _lastUse = DateTime.UtcNow;
        if (how == Outcome.Unreachable) _resolved = null;
        return own;
    }

    enum Outcome { Ok, Busy, Unusable, Unreachable }

    async Task<(JsonElement?, Outcome)> Ask(string url, string? key, string model, string source,
        string system, string user, string schemaName, JsonObject schema, CancellationToken ct)
    {
        var label = source == "darkbloom" ? $"Darkbloom ({model})" : "The model";
        // Constrained output first; if the server ignores or rejects it, JSON mode with validation, then one retry.
        foreach (var mode in new[] { "json_schema", "json_object", "json_object" })
        {
            var format = mode == "json_schema"
                ? new JsonObject { ["type"] = "json_schema", ["json_schema"] = new JsonObject { ["name"] = schemaName, ["strict"] = true, ["schema"] = schema.DeepClone() } }
                : new JsonObject { ["type"] = "json_object" };
            var sys = mode == "json_schema" ? system : system + "\n\nAnswer with one JSON object matching this JSON schema, and nothing else:\n" + schema.ToJsonString();
            var body = new JsonObject
            {
                ["model"] = model, ["temperature"] = 0.2, ["max_tokens"] = _cfg.GetValue("Llm:MaxTokens", 2048),
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = sys }, new JsonObject { ["role"] = "user", ["content"] = user }),
                ["response_format"] = format,
                ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false },
                ["reasoning_effort"] = "none",
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, url + "/v1/chat/completions")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            if (key != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            try
            {
                using var res = await _http.SendAsync(req, ct);
                var text = await res.Content.ReadAsStringAsync(ct);
                if (res.StatusCode == System.Net.HttpStatusCode.TooManyRequests) { LastError = $"{label} is busy (429): {Trim(text)}"; return (null, Outcome.Busy); }
                if (!res.IsSuccessStatusCode) { LastError = $"{label} answered {(int)res.StatusCode}: {Trim(text)}"; continue; }
                using var doc = JsonDocument.Parse(text);
                var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
                if (ParseObject(content, schema) is { } parsed)
                {
                    _answered = (model, source);
                    LastError = null;
                    return (parsed, Outcome.Ok);
                }
                LastError = $"{label}'s answer was not the JSON asked for: {Trim(content)}";
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
            {
                LastError = $"Calling {(source == "darkbloom" ? label : "the model")} failed: {e.Message}";
                if (e is HttpRequestException) return (null, Outcome.Unreachable);
            }
        }
        return (null, Outcome.Unusable);
    }

    /// <summary>The first JSON object in a reply, with any &lt;think&gt; block and code fence removed, holding every required key.</summary>
    public static JsonElement? ParseObject(string content, JsonObject schema)
    {
        content = Think().Replace(content, "").Trim();
        var start = content.IndexOf('{');
        var end = content.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse(content[start..(end + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (schema["required"] is JsonArray required && required.Any(k => !doc.RootElement.TryGetProperty(k!.GetValue<string>(), out _))) return null;
            return doc.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

    static string Trim(string s) => s.Length > 300 ? s[..300] + "…" : s;

    public void Dispose()
    {
        _idle.Dispose();
        StopOwn();
        _http.Dispose();
    }

    [GeneratedRegex(@"(?s)<think>.*?</think>")]
    private static partial Regex Think();
}
