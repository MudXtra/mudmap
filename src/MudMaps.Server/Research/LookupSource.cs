using System.Diagnostics;
using System.Runtime;
using Microsoft.Extensions.Options;
using MudMaps.Server.Components;

namespace MudMaps.Server.Research;

/// <summary>Where the lookup shards live. The server reads them; it does not parse on a request.</summary>
public sealed class LookupOptions
{
    public const string Section = "Maps:Lookup";

    public string? IndexDirectory { get; set; }
}

/// <summary>The lookup's health, shown under <c>lookup</c> in <c>GET /api/status</c> (F5).</summary>
/// <param name="FailedReloads">Reloads that threw since the process started.</param>
/// <param name="ConsecutiveFailures">Failures in the current failure run; 0 after a success.</param>
/// <param name="NextRetryAt">When the background loop next tries a reload after a failure; null when not backing off.</param>
/// <param name="IndexAbsent">The folder has no <c>index.json</c>; the index in use is kept.</param>
/// <param name="IntegrityMismatches">Shards whose bytes on disk did not match the index in use, over every pass.</param>
/// <param name="IntegrityErrors">Shards an integrity pass could not read, over every pass. Counted apart from mismatches.</param>
/// <param name="LastIntegrityPassAt">When the last integrity pass finished; null before the first.</param>
/// <param name="LastIntegrityPassMs">How long the last integrity pass took.</param>
public sealed record LookupStatus(
    long FailedReloads,
    int ConsecutiveFailures,
    DateTimeOffset? NextRetryAt,
    bool IndexAbsent,
    long IntegrityMismatches,
    long IntegrityErrors,
    DateTimeOffset? LastIntegrityPassAt,
    double? LastIntegrityPassMs);

/// <summary>
/// The last good lookup index. A shard that fails its hash or its size cap is refused, and the previous good copy of
/// that repository stays. Roslyn does not run in this process. A reload with an unchanged <c>index.json</c> opens no
/// shard; a changed one reads only the shards whose names changed, and hashes each before accepting it. A reused
/// repository is never re-read: its data is the copy that was hashed when it was read.
/// <para>
/// An exception thrown by a reload, out of memory included, is caught here: the index in use is kept, and the failure is
/// logged and counted. After a failure the background loop waits 1, 2, 4, 8, 16, 32 and then 60 minutes between tries,
/// reset by the first success, and compacts the heap once per failure run, on its first out-of-memory. An absent
/// <c>index.json</c> keeps the index in use and is logged once per absence; only a present, valid, empty index empties it.
/// </para>
/// <para>
/// Every 15 minutes (a target, not a bound) an integrity pass streams the shards of the index in use through sha256 and
/// counts mismatches and read errors apart; it accepts nothing and keeps the index in use. The pass and a reload run in
/// the one background loop under the one lock, so they never overlap. That is the whole guarantee. It does not cover the
/// process being killed, an out-of-memory raised outside the reload, or a reload that keeps failing (the index then
/// stays as it was until a reload succeeds); and hashes against an index on the same writable store do not authenticate
/// a writer who can change both. Reloads are serialised; a second caller waits for the first.
/// </para>
/// </summary>
public sealed class LookupSource(IOptions<LookupOptions> options, ILogger<LookupSource> log) : BackgroundService
{
    /// <summary>How often the background loop wakes.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(60);

    /// <summary>The integrity pass interval: 15 minutes, kept because a pass over the live lookup measured under 5 s (REPORT F5).</summary>
    public static readonly TimeSpan IntegrityInterval = TimeSpan.FromMinutes(15);

    /// <summary>The longest wait between reload tries in a failure run.</summary>
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(60);

    private const int MaxProblemsLogged = 8;

    private LookupShard.LookupIndex _current = LookupShard.LookupIndex.Empty;
    private long _failedReloads;
    private readonly object _reloadLock = new();

    // Written under _reloadLock; read without it for status.
    private int _consecutiveFailures;
    private DateTimeOffset? _nextRetryAt;
    private bool _compactedThisRun;
    private bool _indexAbsent;
    private long _integrityMismatches;
    private long _integrityErrors;
    private DateTimeOffset? _lastIntegrityAt;
    private double? _lastIntegrityMs;
    private DateTimeOffset? _nextIntegrityAt;

    public LookupShard.LookupIndex Current => Volatile.Read(ref _current);

    /// <summary>Reloads that threw since the process started. The index in use was kept each time.</summary>
    public long FailedReloads => Interlocked.Read(ref _failedReloads);

    /// <summary>How a reload reads the folder, given the index in use. Tests replace it to make a reload fail.</summary>
    internal Func<string, LookupShard.LookupIndex, LookupShard.LookupIndex> Loader { get; init; } = LookupShard.LookupIndex.Load;

    /// <summary>How the integrity pass checks the index in use. Tests replace it to watch for overlap.</summary>
    internal Func<LookupShard.LookupIndex, string, LookupShard.IntegrityResult> Verifier { get; init; } = static (index, dir) => index.VerifyShards(dir);

    /// <summary>The compacting collection after an out-of-memory. Tests replace it to count calls.</summary>
    internal Action Compact { get; init; } = CompactAfterOutOfMemory;

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public LookupStatus Status()
    {
        lock (_reloadLock)
        {
            return new LookupStatus(FailedReloads, _consecutiveFailures, _nextRetryAt, _indexAbsent,
                _integrityMismatches, _integrityErrors, _lastIntegrityAt, _lastIntegrityMs);
        }
    }

    /// <summary>
    /// Reloads now, whatever the backoff (the background loop honours it). Swaps the index in use only when a reload returns
    /// a new one; a failed reload or an absent <c>index.json</c> leaves the current index in use.
    /// </summary>
    public bool Reload()
    {
        lock (_reloadLock) return ReloadCore();
    }

    /// <summary>Runs an integrity pass now, under the reload lock.</summary>
    public LookupShard.IntegrityResult IntegrityPass()
    {
        lock (_reloadLock) return IntegrityCore();
    }

    /// <summary>One wake of the background loop: a reload unless backing off, then an integrity pass when one is due.</summary>
    internal void RunOnce()
    {
        lock (_reloadLock)
        {
            var now = Clock.GetUtcNow();
            if (_nextRetryAt is not { } retry || now >= retry) ReloadCore();
            _nextIntegrityAt ??= now + IntegrityInterval;
            if (now >= _nextIntegrityAt)
            {
                IntegrityCore();
                _nextIntegrityAt = Clock.GetUtcNow() + IntegrityInterval;
            }
        }
    }

    /// <summary>The wait after the <paramref name="failures"/>th failure in a row: 1, 2, 4 … minutes, capped at 60.</summary>
    internal static TimeSpan Backoff(int failures) =>
        failures >= 7 ? MaxBackoff : TimeSpan.FromMinutes(Math.Min(1 << (Math.Max(failures, 1) - 1), MaxBackoff.TotalMinutes));

    private bool ReloadCore()
    {
        var dir = options.Value.IndexDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return true;
        if (!File.Exists(Path.Combine(dir, LookupShard.IndexName)))
        {
            NoteAbsent();
            return true;
        }
        var started = Stopwatch.GetTimestamp();
        try
        {
            var previous = _current;
            var next = Loader(dir, previous);
            if (ReferenceEquals(next, LookupShard.LookupIndex.Empty))
            {
                // index.json went between the check above and the read: still an absence, not an empty index.
                NoteAbsent();
                Succeeded();
                return true;
            }
            if (_indexAbsent)
            {
                _indexAbsent = false;
                log.LogInformation("Lookup index.json is present again");
            }
            Succeeded();
            if (ReferenceEquals(next, previous))
            {
                log.LogDebug("Lookup index unchanged ({Ms} ms)", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return true;
            }
            Volatile.Write(ref _current, next);
            log.LogInformation("Lookup index replaced: {Repos} repositories ({Ms} ms)", next.Repos.Count, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return true;
        }
        catch (Exception e)
        {
            // The index in use is not replaced on failure; the failed candidate is not published.
            var failed = Interlocked.Increment(ref _failedReloads);
            _consecutiveFailures++;
            _nextRetryAt = Clock.GetUtcNow() + Backoff(_consecutiveFailures);
            log.LogError("Lookup index not replaced ({Kind}); the previous index stays ({Failed} failed reloads, next try at {Next:O})",
                e.GetType().Name, failed, _nextRetryAt);
            if (e is OutOfMemoryException && !_compactedThisRun)
            {
                _compactedThisRun = true;
                Compact();
            }
            return false;
        }
    }

    private void Succeeded()
    {
        _consecutiveFailures = 0;
        _nextRetryAt = null;
        _compactedThisRun = false;
    }

    private void NoteAbsent()
    {
        if (_indexAbsent) return;
        _indexAbsent = true;
        log.LogWarning("Lookup index.json is absent; the index in use is kept ({Repos} repositories)", _current.Repos.Count);
    }

    private LookupShard.IntegrityResult IntegrityCore()
    {
        var dir = options.Value.IndexDirectory;
        var index = _current;
        if (string.IsNullOrWhiteSpace(dir) || index.IndexSha256 is null) return new LookupShard.IntegrityResult(0, 0, 0, []);
        var started = Stopwatch.GetTimestamp();
        LookupShard.IntegrityResult result;
        try
        {
            result = Verifier(index, dir);
        }
        catch (Exception e)
        {
            // Not a reload: nothing is replaced. Counted as a read error of the pass as a whole.
            result = new LookupShard.IntegrityResult(0, 0, 1, ["pass: " + e.GetType().Name]);
        }
        _integrityMismatches += result.Mismatches;
        _integrityErrors += result.Errors;
        _lastIntegrityAt = Clock.GetUtcNow();
        _lastIntegrityMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (result.Mismatches > 0 || result.Errors > 0)
        {
            foreach (var problem in result.Problems.Take(MaxProblemsLogged)) log.LogError("Lookup integrity: {Problem}", problem);
            log.LogError("Lookup integrity pass: {Mismatches} mismatches and {Errors} read errors in {Checked} shards; the index in use is kept",
                result.Mismatches, result.Errors, result.Checked);
        }
        else
        {
            log.LogInformation("Lookup integrity pass: {Checked} shards match ({Ms} ms)", result.Checked, _lastIntegrityMs);
        }
        return result;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            RunOnce();
            try
            {
                await Task.Delay(Tick, Clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Returns the failed reload's large buffers, and the holes they leave, before the next attempt.</summary>
    private static void CompactAfterOutOfMemory()
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        catch (OutOfMemoryException)
        {
            // Nothing more to do here; the next reload tries again.
        }
    }
}
