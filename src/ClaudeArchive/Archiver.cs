namespace ClaudeArchive;

/// <summary>
/// Keeps the mirror current: a scan at startup (a laptop that slept catches up), a scan a few seconds after any
/// change under projects/ or to history.jsonl, and a full rescan every few minutes in case the watcher missed one.
/// </summary>
sealed class Archiver(ArchivePaths paths, Mirror mirror, Indexer indexer, IConfiguration config, ILogger<Archiver> log) : BackgroundService
{
    readonly SemaphoreSlim _trigger = new(0);
    readonly List<FileSystemWatcher> _watchers = [];
    readonly Lock _gate = new();
    Timer? _debounce;

    /// <summary>Runs after every scan with what changed (indexing hooks in here).</summary>
    public event Action<ScanResult, CancellationToken>? Scanned;

    public bool Scanning { get; private set; }
    public ScanResult? Last { get; private set; }
    public string? LastError { get; private set; }

    TimeSpan Debounce => TimeSpan.FromSeconds(config.GetValue("Archive:DebounceSeconds", 5));
    TimeSpan Rescan => TimeSpan.FromMinutes(config.GetValue("Archive:RescanMinutes", 10));

    /// <summary>Ask for a scan now (POST /api/rescan). Returns at once; the scan runs in the background.</summary>
    public void Trigger() => _trigger.Release();

    volatile bool _reindex;

    /// <summary>Ask for a full re-parse from the mirror (POST /api/reindex), done by the background loop.</summary>
    public void RequestReindex() { _reindex = true; Trigger(); }

    public bool Reindexing { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield();
        StartWatching();
        while (!ct.IsCancellationRequested)
        {
            RunScan(ct);
            try { await _trigger.WaitAsync(Rescan, ct); }
            catch (OperationCanceledException) { break; }
            while (_trigger.CurrentCount > 0) _trigger.Wait(0); // coalesce triggers that piled up during the scan
        }
    }

    internal void RunScan(CancellationToken ct)
    {
        Scanning = true;
        try
        {
            var result = mirror.Scan(ct);
            Last = result;
            LastError = null;
            if (_reindex)
            {
                _reindex = false;
                Reindexing = true;
                try { indexer.Reindex(ct); } finally { Reindexing = false; }
            }
            else indexer.Run(ct);
            Scanned?.Invoke(result, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e)
        {
            LastError = e.Message;
            log.LogError(e, "Scan failed");
        }
        finally { Scanning = false; }
    }

    void StartWatching()
    {
        try
        {
            var projects = Path.Combine(paths.ClaudeRoot, "projects");
            if (Directory.Exists(projects)) Watch(projects, "*", recursive: true);
            if (Directory.Exists(paths.ClaudeRoot)) Watch(paths.ClaudeRoot, "history.jsonl", recursive: false);
        }
        catch (Exception e) when (e is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            // Linux inotify limits, odd file systems: the periodic rescan still catches everything.
            log.LogWarning("File watcher unavailable ({Message}); relying on the {Minutes}-minute rescan", e.Message, Rescan.TotalMinutes);
        }
    }

    void Watch(string dir, string filter, bool recursive)
    {
        var w = new FileSystemWatcher(dir, filter)
        {
            IncludeSubdirectories = recursive,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,
        };
        w.Changed += (_, _) => Poke();
        w.Created += (_, _) => Poke();
        w.Deleted += (_, _) => Poke();
        w.Renamed += (_, _) => Poke();
        w.Error += (_, e) => { log.LogWarning("Watcher error: {Message}", e.GetException().Message); Poke(); };
        w.EnableRaisingEvents = true;
        _watchers.Add(w);
    }

    /// <summary>Debounce: a burst of writes (Claude streaming a reply) becomes one scan a few seconds after it ends.</summary>
    void Poke()
    {
        lock (_gate)
        {
            _debounce ??= new Timer(_ => Trigger());
            _debounce.Change(Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    public override void Dispose()
    {
        foreach (var w in _watchers) w.Dispose();
        _debounce?.Dispose();
        base.Dispose();
    }
}
