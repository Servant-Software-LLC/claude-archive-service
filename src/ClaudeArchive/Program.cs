using System.Globalization;
using ClaudeArchive;

var builder = WebApplication.CreateBuilder(args);
// This machine's settings (model paths, a local server's URL), never committed. Environment variables still win.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false).AddEnvironmentVariables();

var paths = ArchivePaths.From(builder.Configuration, builder.Environment.ContentRootPath);
paths.EnsureDataDir();
var db = new Db(paths.DbPath);
var staleTail = TimeSpan.FromMinutes(builder.Configuration.GetValue("Archive:StaleTailMinutes", 10));

builder.Services.AddSingleton(paths);
builder.Services.AddSingleton(db);
builder.Services.AddSingleton(sp => new Mirror(paths, db, staleTail, sp.GetRequiredService<ILogger<Mirror>>()));
builder.Services.AddSingleton<Turns>();
builder.Services.AddSingleton(sp =>
{
    var indexer = new Indexer(paths, db, sp.GetRequiredService<ILogger<Indexer>>())
    {
        IndexThinking = builder.Configuration.GetValue("Archive:IndexThinking", true),
    };
    var turns = sp.GetRequiredService<Turns>();
    var loops = sp.GetRequiredService<OpenLoops>();
    indexer.SessionsChanged += sessions => { turns.Rebuild(sessions); loops.Detect(sessions); };
    indexer.ClearDerived += turns.Clear;
    indexer.ClearDerived += loops.Clear;
    Indexer.RenameProjects(db);
    // A database indexed before turns or open loops existed: build them once.
    if (db.Count("SELECT COUNT(*) FROM turns") == 0)
        turns.Rebuild(db.Query("SELECT id FROM sessions").Select(r => (string)r["id"]!));
    if (db.Get("loops_built") != "2") // 2: created is the time a loop arose, not the time it was detected
    {
        loops.Clear();
        loops.Detect(db.Query("SELECT id FROM sessions WHERE kind='main'").Select(r => (string)r["id"]!));
        db.Set("loops_built", "2");
    }
    return indexer;
});
builder.Services.AddSingleton(sp => new OpenLoops(db, paths, builder.Configuration) { Live = () => sp.GetRequiredService<LiveSessions>().SessionIds });
builder.Services.AddSingleton<Headless>();
builder.Services.AddSingleton<Digest>();
builder.Services.AddSingleton<LocalLlm>();
builder.Services.AddSingleton<ILlm>(sp => sp.GetRequiredService<LocalLlm>());
builder.Services.AddSingleton<Summaries>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Summaries>());
builder.Services.AddSingleton<Insights>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Insights>());
builder.Services.AddSingleton<Markdown>();
builder.Services.AddSingleton<Herdr>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Herdr>());
builder.Services.AddSingleton(sp => new LiveSessions(paths, sp.GetRequiredService<Herdr>()));
builder.Services.AddSingleton(sp =>
{
    var purger = ActivatorUtilities.CreateInstance<Purger>(sp);
    purger.SessionPurged += id => db.DeleteSession(id);
    return purger;
});
builder.Services.AddSingleton<Archiver>();
builder.Services.AddHostedService(sp =>
{
    var archiver = sp.GetRequiredService<Archiver>();
    var loops = sp.GetRequiredService<OpenLoops>();
    archiver.Scanned += (_, _) => loops.DetectRecent(); // "interrupted" depends on idle time, not only on new lines
    return archiver;
});
builder.Services.AddMcpServer(o => o.ServerInstructions = ArchiveTools.Instructions)
    .WithHttpTransport(o => o.Stateless = true).WithToolsFromAssembly();

// CLI: `dotnet run -- reindex` re-parses everything from the mirror and exits.
if (args is ["reindex", ..])
{
    using var cli = builder.Build();
    var r = cli.Services.GetRequiredService<Indexer>().Reindex();
    Console.WriteLine($"Reindexed {r.Files} files: {r.Lines} lines, {r.Messages} messages, {r.Errors} errors");
    return;
}

// CLI: `dotnet run -- purge --session <id> | --project <encoded-dir> | --older-than <days>` runs once and exits.
if (args is ["purge", ..])
{
    using var cli = builder.Build();
    var purger = cli.Services.GetRequiredService<Purger>();
    string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
    var days = Arg("--older-than") is { } d ? int.Parse(d, CultureInfo.InvariantCulture) : (int?)null;
    var result = purger.Run(new PurgeRequest(Arg("--session"), Arg("--project"), days));
    Console.WriteLine($"Purged {result.Files} files ({result.Sessions.Count} sessions). Log: {paths.PurgeLog}");
    return;
}

var app = builder.Build();

// Localhost only. Host filtering (AllowedHosts) blocks DNS-rebinding reads; this blocks cross-site writes.
app.Use(async (ctx, next) =>
{
    if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method) && !Security.OriginAllowed(ctx.Request))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/status", (Archiver archiver, Indexer indexer, Herdr herdr, LocalLlm llm, IConfiguration config) =>
    Status.Build(paths, db, archiver, indexer, herdr, llm, config));

Api.Map(app);
app.MapMcp("/mcp");

app.MapPost("/api/rescan", (Archiver archiver) => { archiver.Trigger(); return Results.Accepted(); });

app.MapPost("/api/purge", (PurgeRequest req, Purger purger) =>
{
    try { return Results.Ok(purger.Run(req)); }
    catch (ArgumentException e) { return Results.BadRequest(e.Message); }
});

app.Run();

/// <summary>Visible to the test host.</summary>
public partial class Program;
