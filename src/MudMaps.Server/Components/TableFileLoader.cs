using Microsoft.Extensions.Options;

namespace MudMaps.Server.Components;

/// <summary>
/// Loads the component tables from the generator's table files (option b), in place of the
/// in-server builder: the server never parses source (security review T5, T6). Every interval it reads <c>index.json</c>
/// and, when it changed, the files it lists, all as untrusted input (F2 to F8, <see cref="TableFile"/>), and publishes
/// one snapshot in one swap. It reads no clone (there are no branch tables, owner decision 2026-11-29) and never writes the table directory.
/// <list type="bullet">
/// <item>No directory configured, or no usable index: the maps answer and the component tools give their existing
/// not-ready answer (F9). The server never waits for the generator.</item>
/// <item>A bad index keeps the whole previous state (F8); a refused file keeps that repository's previous state and
/// touches nothing else (F7). A load runs off the request path, within <see cref="ComponentOptions.LoadTimeoutSeconds"/>.</item>
/// <item>Freshness from facts the server holds (F10, security review section 4): the daily NuGet check's last success, or
/// the repository's listing time in the index (the index's, or older for entries carried forward), whichever is older,
/// more than <see cref="StaleAfter"/> ago counts as failing twice, so its tables read stale.</item>
/// </list>
/// </summary>
public sealed class TableFileLoader(
    IOptions<ComponentOptions> options,
    ComponentTables tables,
    TimeProvider clock,
    ILogger<TableFileLoader> log) : BackgroundService
{
    /// <summary>
    /// How old the last successful NuGet check or the listing may be before its tables read stale (F10 at 26 hours,
    /// security review: one daily run missed, plus two hours).
    /// </summary>
    public static readonly TimeSpan StaleAfter = Freshness.StaleAfter;

    /// <summary>How far in the future an index's time may be before it is refused (F4).</summary>
    public static readonly TimeSpan FutureSlack = TimeSpan.FromMinutes(5);

    private IReadOnlyList<ManifestEntry> _manifest = ComponentManifest.Default;

    /// <summary>The manifest the file names are computed from; the default except in tests.</summary>
    public IReadOnlyList<ManifestEntry> Manifest
    {
        get => _manifest;
        init => _manifest = value;
    }

    /// <summary>What one load may read in total (security review M2); the contract's cap except in tests.</summary>
    public long MaxLoadBytes { get; init; } = TableFile.MaxLoadBytes;

    private TableStore? _store;
    private string? _indexSha;
    private long _sequence;
    private DateTimeOffset _indexTime;

    /// <summary>
    /// Per repository, the time of the index its state came from: a repository kept after a refusal, or left out, keeps
    /// the time of the load it was kept from, so a newer index never makes it fresh (cross-review Medium 1).
    /// </summary>
    private readonly Dictionary<string, DateTimeOffset> _repoIndexTime = new(StringComparer.Ordinal);

    /// <summary>Files refused by the last load that read files: (name, fixed reason). For tests and the log.</summary>
    public IReadOnlyList<(string Name, string Reason)> LastRefused { get; private set; } = [];

    /// <summary>The sequence number of the index the current state came from; 0 before the first.</summary>
    public long Sequence => _sequence;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        try
        {
            await Task.Yield();
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await LoadAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    log.LogError("Component tables: load failed ({Kind}); keeping the previous tables", e.GetType().Name);
                }
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.Value.LoadIntervalSeconds)), clock, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            log.LogError("Component table loader stopped ({Kind}); the rest of the service keeps running", e.GetType().Name);
        }
    }

    private string? _seenIndexSha;
    private (string? Sha, string Reason) _lastRefusedIndex;

    /// <summary>How many times an index refusal was logged as a warning (once per index and reason); for tests.</summary>
    internal int RefusedIndexWarnings { get; private set; }

    /// <summary>The load still running, if any: a round never starts a second one beside it (security review M1).</summary>
    private Task? _running;

    /// <summary>
    /// One load: the index when it changed, then a snapshot with the heads read now. Never throws for file content. The
    /// snapshot is aged and published whenever there is a store, whatever happened to the load (security review M3).
    /// </summary>
    public async Task LoadAsync(CancellationToken ct)
    {
        // Off (T6): nothing is read.
        if (!options.Value.Enabled) return;
        var now = clock.GetUtcNow();
        try
        {
            // No directory, or no folder for this build's identity: nothing to read, the tools say the tables are not ready
            // (F9), and what was loaded still ages. The configured directory is the root; the server reads only its own
            // <root>/t1-v<N>/, opened component by component from / without following a link (design r2 §4 must 3, §12.2).
            if (options.Value.TableDirectory is { Length: > 0 } root && OpenTables(root) is { } dir)
            {
                try
                {
                    await ReadAsync(dir, now, ct);
                }
                finally
                {
                    // A load that timed out is still reading through the handle: it is closed once that load stops.
                    if (_running is { IsCompleted: false } pending) _ = pending.ContinueWith(_ => dir.Dispose(), TaskScheduler.Default);
                    else dir.Dispose();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TableFileIo.RefusedException r)
        {
            // F8: a bad or unreadable index keeps everything loaded before. The same index refused for the same reason every
            // round is logged as a warning once, then at debug level (security review, recommended).
            var key = (_seenIndexSha, r.Message);
            if (key != _lastRefusedIndex)
            {
                _lastRefusedIndex = key;
                RefusedIndexWarnings++;
                log.LogWarning("Component tables: index refused ({Reason}); keeping the previous tables", r.Message);
            }
            else
            {
                log.LogDebug("Component tables: index refused again ({Reason}); keeping the previous tables", r.Message);
            }
        }
        catch (TimeoutException)
        {
            log.LogWarning("Component tables: load timed out; keeping the previous tables");
        }
        catch (IOException)
        {
            log.LogWarning("Component tables: index could not be read; keeping the previous tables");
        }
        catch (UnauthorizedAccessException)
        {
            log.LogWarning("Component tables: index could not be read; keeping the previous tables");
        }
        catch (Exception e)
        {
            log.LogError("Component tables: load failed ({Kind}); keeping the previous tables", e.GetType().Name);
        }
        finally
        {
            if (_store is { } store) tables.Publish(Compose(store, now));
        }
    }

    /// <summary>
    /// The handle of <c>&lt;root&gt;/&lt;IdentityDir&gt;</c>: the root opened component by component from <c>/</c> with the ancestor
    /// mode rule and no owner rule (the production host's mount shows mapped uids, §12.2), then the identity folder through it. Null when
    /// the root or the folder is missing, or when this build has no identity (nothing can match it). A link or a writable
    /// component is refused (logged as an index refusal; the previous tables stay).
    /// </summary>
    internal static TableDirectoryHandle? OpenTables(string root)
    {
        if (TableFileIo.IdentityDir is not { } name) return null;
        TableDirectoryHandle rootHandle;
        try
        {
            rootHandle = TableDirectoryHandle.Open(root, ownerRule: false);
        }
        catch (TableFileIo.RefusedException r) when (r.Message == "missing")
        {
            return null;
        }
        using (rootHandle)
        {
            return rootHandle.OpenChild(name, ownerRule: false);
        }
    }

    private async Task ReadAsync(TableDirectoryHandle dir, DateTimeOffset now, CancellationToken ct)
    {
        if (_running is { IsCompleted: false })
        {
            // A load that timed out is still finishing (it stops at its next check): no second one beside it.
            log.LogWarning("Component tables: the previous load is still stopping; keeping the previous tables");
            return;
        }
        // The index's time from the descriptor its bytes were read through (security review, recommended).
        var bytes = dir.ReadBounded(TableFile.IndexName, TableFile.MaxIndexBytes, out var mtime);
        var sha = TableFile.Sha256(bytes);
        _seenIndexSha = sha;
        if (sha == _indexSha) return;
        // An index refused for its content is not parsed again while its bytes stay the same (security review, recommended):
        // the same refusal, logged once as before. A time in the future is the clock's to settle, so it is checked again.
        if (_refusedContent is { } rc && rc.Sha == sha) throw new TableFileIo.RefusedException(rc.Reason);
        TableFile.Index index;
        TableDirectory.Result result;
        try
        {
            (index, result) = await LoadIndexAsync(dir, bytes, now, ct);
        }
        catch (TableFileIo.RefusedException r) when (r.Message != FutureIndex)
        {
            _refusedContent = (sha, r.Message);
            throw;
        }
        // A load of an index the generator has replaced meanwhile can find a file's kept copy already deleted by the new
        // index's clean-up (cross-review section 3): when a file was refused and index.json is no longer the one read,
        // the new index is read and loaded once in its place, so a cold start does not lack that repository until the next
        // round. Once only: a second replacement during that load keeps the second load's result, refusals and all (F7). A
        // new index refused as an index keeps the first load's result; the next round reads it again and refuses it (F8).
        if (result.Refused.Any(r => IsComputedName(r.Name)) && ReadCurrentIndex(dir) is { } again && again.Sha != sha)
        {
            log.LogInformation("Component tables: the index was replaced during a load that refused a file; loading the new index");
            try
            {
                (index, result) = await LoadIndexAsync(dir, again.Bytes, now, ct);
                (sha, mtime) = (again.Sha, again.Mtime);
            }
            catch (TableFileIo.RefusedException)
            {
            }
        }
        var (store, kept) = Merge(result, _store, index);
        _store = store;
        _indexSha = sha;
        _sequence = index.Sequence;
        _indexTime = index.GeneratedAt < mtime ? index.GeneratedAt : mtime;
        // A repository loaded from this index is as old as the oldest listing time of the entries it was loaded from: an
        // entry the generator carried forward keeps the time it was first listed, so a carried repository never reads fresh
        // from a newer index, warm or cold (cross-review section 4).
        var listedAt = index.Files.ToDictionary(f => f.Name, f => f.ListedAt, StringComparer.Ordinal);
        foreach (var e in _manifest)
        {
            if (kept.Contains(e.Repo)) continue;
            var t = _indexTime;
            foreach (var f in result.Files.Where(f => f.Entry.Repo == e.Repo))
            {
                if (listedAt.TryGetValue(f.Name, out var at) && at < t) t = at;
            }
            _repoIndexTime[e.Repo] = t;
        }
        LastRefused = result.Refused;
        foreach (var (name, reason) in result.Refused.Where(r => IsComputedName(r.Name)))
            log.LogWarning("Component tables: table file {Name} refused ({Reason}); keeping that repository's previous tables", name, reason);
        var other = result.Refused.Count(r => !IsComputedName(r.Name));
        if (other > 0) log.LogWarning("Component tables: {Count} index entries ignored (not a name computed from the manifest)", other);
        log.LogInformation("Component tables: loaded index {Sequence}, {Files} files", index.Sequence, result.Files.Count);
    }

    /// <summary>The bytes of index.json now, or null when it cannot be read (the first load's result then stands).</summary>
    private static (byte[] Bytes, string Sha, DateTimeOffset Mtime)? ReadCurrentIndex(TableDirectoryHandle dir)
    {
        try
        {
            var bytes = dir.ReadBounded(TableFile.IndexName, TableFile.MaxIndexBytes, out var mtime);
            return (bytes, TableFile.Sha256(bytes), mtime);
        }
        catch (Exception e) when (e is TableFileIo.RefusedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private const string FutureIndex = "index time in the future";

    /// <summary>The last index refused for its content: its hash and the refusal.</summary>
    private (string Sha, string Reason)? _refusedContent;

    /// <summary>How many index bytes were parsed; for tests.</summary>
    internal int IndexParses { get; private set; }

    /// <summary>Checks an index's bytes (F4) and loads the files it lists within the load's time limit (M1).</summary>
    private async Task<(TableFile.Index Index, TableDirectory.Result Result)> LoadIndexAsync(TableDirectoryHandle dir, byte[] bytes, DateTimeOffset now, CancellationToken ct)
    {
        IndexParses++;
        var index = TableFile.ReadIndex(bytes);
        if (index.Sequence <= _sequence) throw new TableFileIo.RefusedException("sequence not above the last one loaded");
        if (index.GeneratedAt > now + FutureSlack) throw new TableFileIo.RefusedException(FutureIndex);
        var manifest = _manifest;
        var timeout = TimeSpan.FromSeconds(Math.Max(1, options.Value.LoadTimeoutSeconds));
        // The load stops itself at its next check once the time limit passes (between files and between tables).
        var limit = new CancellationTokenSource(timeout, clock);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        var load = Task.Run(() => TableDirectory.LoadIndexed(dir, manifest, index, linked.Token, MaxLoadBytes), linked.Token);
        _running = load.ContinueWith(_ =>
        {
            linked.Dispose();
            limit.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            return (index, await load.WaitAsync(timeout, clock, ct));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    /// <summary>For tests: a load that has not finished yet blocks the next round from starting one.</summary>
    internal Task? Running => _running;

    private bool IsComputedName(string name) =>
        _manifest.Any(e => TableFile.RepoFileName(e.Repo) == name) || TableFile.ParseVersionFileName(_manifest, name) is not null;

    /// <summary>The snapshot, with the ageing of F10 applied to a copy.</summary>
    private ComponentsSnapshot Compose(TableStore store, DateTimeOffset now)
    {
        DateTimeOffset IndexTime(string repo) => _repoIndexTime.TryGetValue(repo, out var t) ? t : _indexTime;
        var view = Copy(store);
        // The last successful check (never: no time) or the listing time, whichever is older (F10).
        Freshness.Age(view, IndexTime, now);
        return SnapshotComposer.Compose(_manifest, view, now);
    }

    /// <summary>
    /// The new state, with every repository that has a refused file keeping what the previous state had for it (F7), and
    /// so does a repository the previous state had and the new index leaves out (security review R5, cross-review High 2):
    /// an index without a repository's file is no evidence about that repository, whoever wrote it.
    /// </summary>
    private (TableStore Store, HashSet<string> Kept) Merge(TableDirectory.Result result, TableStore? previous, TableFile.Index index)
    {
        var next = result.Store;
        var kept = new HashSet<string>(StringComparer.Ordinal);
        if (previous is null) return (next, kept);
        foreach (var (name, _) in result.Refused)
        {
            if (_manifest.FirstOrDefault(e => TableFile.RepoFileName(e.Repo) == name) is { } re) kept.Add(re.Repo);
            else if (TableFile.ParseVersionFileName(_manifest, name) is { } v) kept.Add(v.Entry.Repo);
        }
        var listed = index.Files.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var e in _manifest)
        {
            if (!listed.Contains(TableFile.RepoFileName(e.Repo)) && Has(previous, e.Repo)) kept.Add(e.Repo);
        }
        foreach (var repo in kept) CopyRepo(previous, next, repo);
        return (next, kept);
    }

    private static bool Has(TableStore s, string repo) =>
        s.Releases.ContainsKey(repo) || s.ReleaseChecks.ContainsKey(repo) || s.LastRelease.ContainsKey(repo)
        || s.Versions.Keys.Any(k => k.Repo == repo) || s.VersionProblems.Keys.Any(k => k.Repo == repo);

    private static void CopyRepo(TableStore from, TableStore to, string repo)
    {
        void One<TK, TV>(Dictionary<TK, TV> f, Dictionary<TK, TV> t, Func<TK, bool> mine) where TK : notnull
        {
            foreach (var k in t.Keys.Where(mine).ToList()) t.Remove(k);
            foreach (var (k, v) in f.Where(x => mine(x.Key))) t[k] = v;
        }
        void Set<TK>(HashSet<TK> f, HashSet<TK> t, Func<TK, bool> mine)
        {
            t.RemoveWhere(k => mine(k));
            foreach (var k in f.Where(mine)) t.Add(k);
        }
        bool R(string k) => k == repo;
        bool V((string Repo, string Tag) k) => k.Repo == repo;
        One(from.Releases, to.Releases, R);
        One(from.ReleaseChecks, to.ReleaseChecks, R);
        One(from.Versions, to.Versions, V);
        One(from.VersionProblems, to.VersionProblems, V);
        One(from.VersionDeps, to.VersionDeps, V);
        Set(from.VersionInputsOutdated, to.VersionInputsOutdated, V);
        One(from.VersionPins, to.VersionPins, V);
        One(from.LastRelease, to.LastRelease, R);
    }

    private static TableStore Copy(TableStore s)
    {
        var c = new TableStore();
        foreach (var (k, v) in s.Releases) c.Releases[k] = v;
        foreach (var (k, v) in s.ReleaseChecks) c.ReleaseChecks[k] = v;
        foreach (var (k, v) in s.Versions) c.Versions[k] = v;
        foreach (var (k, v) in s.VersionProblems) c.VersionProblems[k] = v;
        foreach (var (k, v) in s.VersionDeps) c.VersionDeps[k] = v;
        c.VersionInputsOutdated.UnionWith(s.VersionInputsOutdated);
        foreach (var (k, v) in s.VersionPins) c.VersionPins[k] = v;
        foreach (var (k, v) in s.LastRelease) c.LastRelease[k] = v;
        return c;
    }
}
