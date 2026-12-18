using System.Globalization;
using ClaudeArchive;

var builder = WebApplication.CreateBuilder(args);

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
    indexer.SessionsChanged += sessions => turns.Rebuild(sessions);
    indexer.ClearDerived += turns.Clear;
    // A database indexed before turns existed: build them once.
    if (db.Count("SELECT COUNT(*) FROM turns") == 0)
        turns.Rebuild(db.Query("SELECT id FROM sessions").Select(r => (string)r["id"]!));
    return indexer;
});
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
builder.Services.AddHostedService(sp => sp.GetRequiredService<Archiver>());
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

app.MapGet("/api/status", (Archiver archiver, Indexer indexer, Herdr herdr, IConfiguration config) => Status.Build(paths, db, archiver, indexer, herdr, config));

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
