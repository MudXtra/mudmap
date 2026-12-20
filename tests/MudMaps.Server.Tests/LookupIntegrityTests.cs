using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MudMaps.Server.Components;
using MudMaps.Server.Research;

namespace MudMaps.Server.Tests;

/// <summary>
/// F5 (design r2 §9, §12.5, §13.4 item 5): the reload backoff (b1), an absent index.json (b3), and the streaming integrity
/// pass with no size or mtime shortcut, read errors counted apart from mismatches, and the index in use always kept.
/// </summary>
public sealed class LookupIntegrityTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("lookup-integrity-").FullName;
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    // ---- b1: backoff ----

    [Fact]
    public void Backoff_doubles_from_one_minute_and_stops_at_sixty()
    {
        var minutes = Enumerable.Range(1, 9).Select(n => LookupSource.Backoff(n).TotalMinutes).ToArray();
        Assert.Equal([1d, 2, 4, 8, 16, 32, 60, 60, 60], minutes);
    }

    /// <summary>The loop skips a reload until the retry time, the status shows it, and a success resets the run.</summary>
    [Fact]
    public void The_loop_waits_out_the_backoff_and_a_success_resets_it()
    {
        LookupFolder.WriteIndex(_dir, LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha"));
        var fail = true;
        var calls = 0;
        var source = Source(loader: (dir, previous) =>
        {
            calls++;
            return fail ? throw new IOException("down") : LookupShard.LookupIndex.Load(dir, previous);
        });

        source.RunOnce();
        Assert.Equal(1, calls);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(1), source.Status().NextRetryAt);

        _clock.Advance(TimeSpan.FromSeconds(59));
        source.RunOnce();
        Assert.Equal(1, calls);

        _clock.Advance(TimeSpan.FromSeconds(1));
        source.RunOnce();
        Assert.Equal(2, calls);
        Assert.Equal(2, source.Status().ConsecutiveFailures);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(2), source.Status().NextRetryAt);

        // Out to the cap: failures 3 to 8 wait 4, 8, 16, 32, 60, 60 minutes.
        foreach (var wait in new[] { 2, 4, 8, 16, 32, 60 })
        {
            _clock.Advance(TimeSpan.FromMinutes(wait));
            source.RunOnce();
        }
        Assert.Equal(8, calls);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(60), source.Status().NextRetryAt);

        fail = false;
        _clock.Advance(TimeSpan.FromMinutes(60));
        source.RunOnce();
        var status = source.Status();
        Assert.Equal(0, status.ConsecutiveFailures);
        Assert.Null(status.NextRetryAt);
        Assert.Equal(8, status.FailedReloads);
        Assert.True(source.Current.Find("one/Lib")!.Available);

        // Reset: the next failure waits one minute again.
        fail = true;
        LookupFolder.WriteIndex(_dir, LookupFolder.WriteRepo(_dir, "one/Lib", 'b', "Beta"));
        _clock.Advance(TimeSpan.FromMinutes(1));
        source.RunOnce();
        Assert.Equal(_clock.GetUtcNow().AddMinutes(1), source.Status().NextRetryAt);
    }

    /// <summary>One compacting collection per failure run, on its first out-of-memory; a success starts a new run.</summary>
    [Fact]
    public void One_compaction_per_failure_run()
    {
        LookupFolder.WriteIndex(_dir, LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha"));
        var fail = true;
        var compactions = 0;
        var source = Source(loader: (dir, previous) => fail ? throw new OutOfMemoryException() : LookupShard.LookupIndex.Load(dir, previous),
            compact: () => compactions++);

        for (var i = 0; i < 4; i++) Assert.False(source.Reload());
        Assert.Equal(1, compactions);

        fail = false;
        Assert.True(source.Reload());
        fail = true;
        Assert.False(source.Reload());
        Assert.False(source.Reload());
        Assert.Equal(2, compactions);
    }

    // ---- b3: an absent index.json ----

    [Fact]
    public void An_absent_index_keeps_the_index_in_use_and_is_logged_once_per_absence()
    {
        LookupFolder.WriteIndex(_dir, LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha"));
        var log = new CountingLogger();
        var source = Source(log: log);
        Assert.True(source.Reload());
        var inUse = source.Current;
        var index = Path.Combine(_dir, LookupShard.IndexName);
        var saved = File.ReadAllBytes(index);

        File.Delete(index);
        Assert.True(source.Reload());
        Assert.True(source.Reload());
        Assert.True(source.Reload());
        Assert.Same(inUse, source.Current);
        Assert.True(source.Status().IndexAbsent);
        Assert.Equal(1, log.Count("absent"));

        File.WriteAllBytes(index, saved);
        Assert.True(source.Reload());
        Assert.False(source.Status().IndexAbsent);
        File.Delete(index);
        Assert.True(source.Reload());
        Assert.Equal(2, log.Count("absent"));
        Assert.Same(inUse, source.Current);
        Assert.Equal(0, source.FailedReloads);
    }

    /// <summary>index.json removed between the existence check and the read is still an absence, not an empty index.</summary>
    [Fact]
    public void An_index_removed_during_the_reload_keeps_the_index_in_use()
    {
        LookupFolder.WriteIndex(_dir, LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha"));
        var vanish = false;
        var source = Source(loader: (dir, previous) =>
        {
            if (vanish) File.Delete(Path.Combine(dir, LookupShard.IndexName));
            return LookupShard.LookupIndex.Load(dir, previous);
        });
        source.Reload();
        var inUse = source.Current;
        LookupFolder.WriteIndex(_dir, LookupFolder.WriteRepo(_dir, "one/Lib", 'b', "Beta"));
        vanish = true;
        Assert.True(source.Reload());
        Assert.Same(inUse, source.Current);
        Assert.True(source.Status().IndexAbsent);
    }

    /// <summary>Only a present, valid, empty index empties the index in use.</summary>
    [Fact]
    public void A_present_empty_index_empties_it()
    {
        LookupFolder.WriteIndex(_dir, LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha"));
        var source = Source();
        source.Reload();
        LookupFolder.WriteIndex(_dir);
        Assert.True(source.Reload());
        Assert.Empty(source.Current.Repos);
        Assert.False(source.Status().IndexAbsent);
    }

    // ---- the integrity pass ----

    /// <summary>A same-size replacement with the old mtime put back: the pass flags it, and the index in use is unchanged.</summary>
    [Fact]
    public void A_same_size_same_mtime_replacement_is_flagged_and_the_index_is_kept()
    {
        var one = LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha");
        LookupFolder.WriteIndex(_dir, one);
        var source = Source();
        source.Reload();
        var inUse = source.Current;
        Assert.Equal(new LookupShard.IntegrityResult(2, 0, 0, []), source.IntegrityPass() with { Problems = [] });

        var path = Path.Combine(_dir, one.Symbol);
        var mtime = File.GetLastWriteTimeUtc(path);
        var bytes = File.ReadAllBytes(path);
        var at = Array.LastIndexOf(bytes, (byte)'A');
        bytes[at] = (byte)'B'; // "Alpha" becomes "Blpha": same length, still valid JSON
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, mtime);
        Assert.Equal(new FileInfo(path).Length, one.SymbolBytes);

        var result = source.IntegrityPass();
        Assert.Equal(1, result.Mismatches);
        Assert.Equal(0, result.Errors);
        Assert.Contains(one.Symbol + ": does not match the index", result.Problems);
        Assert.Equal(1, source.Status().IntegrityMismatches);
        Assert.Equal(0, source.Status().IntegrityErrors);
        Assert.Same(inUse, source.Current);
        Assert.Contains(source.Current.Find("one/Lib")!.Symbols, s => s.Name == "Alpha");

        // The unchanged index.json is still not re-read: nothing on disk was accepted.
        source.Reload();
        Assert.Same(inUse, source.Current);
    }

    /// <summary>A shard changed while the pass reads it is a mismatch; put back, the next pass is clean.</summary>
    [Fact]
    public void A_change_during_the_read_is_a_mismatch()
    {
        var one = LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha");
        LookupFolder.WriteIndex(_dir, one);
        var index = LookupShard.LookupIndex.Load(_dir);
        var path = Path.Combine(_dir, one.Usage);
        var original = File.ReadAllBytes(path);
        var changed = (byte[])original.Clone();
        changed[^3] ^= 0x01;

        var first = true;
        var result = index.VerifyShards(_dir, (dir, name) =>
        {
            var inner = TableFileIo.OpenReadNoFollow(dir, name);
            if (name != one.Usage) return inner;
            return new AfterFirstRead(inner, () =>
            {
                if (!first) return;
                first = false;
                using var w = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                w.Write(changed);
            });
        });
        Assert.False(first);
        Assert.Equal(1, result.Mismatches);
        Assert.Equal(0, result.Errors);

        File.WriteAllBytes(path, original);
        Assert.Equal(0, index.VerifyShards(_dir).Mismatches);
    }

    /// <summary>An I/O error is counted as an error, not a mismatch, and both counts are shown in the status.</summary>
    [Fact]
    public void An_io_error_is_counted_apart_from_mismatches()
    {
        var one = LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha");
        LookupFolder.WriteIndex(_dir, one);
        var index = LookupShard.LookupIndex.Load(_dir);

        var failing = index.VerifyShards(_dir, (dir, name) => name == one.Symbol
            ? new AfterFirstRead(TableFileIo.OpenReadNoFollow(dir, name), () => throw new IOException("EIO"))
            : TableFileIo.OpenReadNoFollow(dir, name));
        Assert.Equal((2, 0, 1), (failing.Checked, failing.Mismatches, failing.Errors));
        Assert.Contains(one.Symbol + ": not read (IOException)", failing.Problems);

        var source = Source();
        source.Reload();
        var inUse = source.Current;
        File.Delete(Path.Combine(_dir, one.Usage));
        var missing = source.IntegrityPass();
        Assert.Equal((0, 1), (missing.Mismatches, missing.Errors));
        Assert.Contains(one.Usage + ": not read (missing)", missing.Problems);
        var status = source.Status();
        Assert.Equal(0, status.IntegrityMismatches);
        Assert.Equal(1, status.IntegrityErrors);
        Assert.NotNull(status.LastIntegrityPassAt);
        Assert.Same(inUse, source.Current);
    }

    /// <summary>A changed index naming a shard whose bytes do not match is refused on the re-read; the previous index is kept.</summary>
    [Fact]
    public void A_mismatch_on_a_reread_is_refused_and_the_previous_index_kept()
    {
        LookupFolder.WriteIndex(_dir, LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha"));
        var source = Source();
        source.Reload();

        var next = LookupFolder.WriteRepo(_dir, "one/Lib", 'b', "Bravo");
        var path = Path.Combine(_dir, next.Symbol);
        var bytes = File.ReadAllBytes(path);
        bytes[Array.LastIndexOf(bytes, (byte)'B')] = (byte)'C';
        File.WriteAllBytes(path, bytes);
        LookupFolder.WriteIndex(_dir, next);
        source.Reload();

        var slice = source.Current.Find("one/Lib")!;
        Assert.True(slice.Available);
        Assert.Contains(slice.Symbols, s => s.Name == "Alpha");
        Assert.DoesNotContain(slice.Symbols, s => s.Name is "Bravo" or "Cravo");
        Assert.False(source.Current.Complete);
    }

    /// <summary>The loop runs a pass when one is due and not before; the first is one interval after start.</summary>
    [Fact]
    public void The_loop_runs_the_pass_every_interval()
    {
        LookupFolder.WriteIndex(_dir, LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha"));
        var passes = 0;
        var source = Source(verifier: (index, dir) =>
        {
            passes++;
            return index.VerifyShards(dir);
        });
        source.RunOnce();
        Assert.Equal(0, passes);
        _clock.Advance(LookupSource.IntegrityInterval - TimeSpan.FromSeconds(1));
        source.RunOnce();
        Assert.Equal(0, passes);
        _clock.Advance(TimeSpan.FromSeconds(1));
        source.RunOnce();
        Assert.Equal(1, passes);
        _clock.Advance(LookupSource.Tick);
        source.RunOnce();
        Assert.Equal(1, passes);
        _clock.Advance(LookupSource.IntegrityInterval);
        source.RunOnce();
        Assert.Equal(2, passes);
    }

    /// <summary>A pass and a reload never run at once, whoever calls them.</summary>
    [Fact]
    public async Task A_pass_and_a_reload_never_overlap()
    {
        LookupFolder.WriteIndex(_dir, LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha"));
        var inside = 0;
        var maxInside = 0;
        void Enter()
        {
            var now = Interlocked.Increment(ref inside);
            int seen;
            while ((seen = Volatile.Read(ref maxInside)) < now && Interlocked.CompareExchange(ref maxInside, now, seen) != seen) { }
            Thread.Sleep(3);
            Interlocked.Decrement(ref inside);
        }
        var source = Source(
            loader: (dir, previous) => { Enter(); return LookupShard.LookupIndex.Load(dir, previous); },
            verifier: (index, dir) => { Enter(); return index.VerifyShards(dir); });
        source.Reload();
        using var start = new Barrier(2);
        await Task.WhenAll(
            Task.Run(() => { start.SignalAndWait(); for (var i = 0; i < 25; i++) source.Reload(); }),
            Task.Run(() => { start.SignalAndWait(); for (var i = 0; i < 25; i++) source.IntegrityPass(); }));
        Assert.Equal(1, maxInside);
    }

    private LookupSource Source(
        Func<string, LookupShard.LookupIndex, LookupShard.LookupIndex>? loader = null,
        Func<LookupShard.LookupIndex, string, LookupShard.IntegrityResult>? verifier = null,
        Action? compact = null,
        ILogger<LookupSource>? log = null) =>
        new(Options.Create(new LookupOptions { IndexDirectory = _dir }), log ?? NullLogger<LookupSource>.Instance)
        {
            Loader = loader ?? LookupShard.LookupIndex.Load,
            Verifier = verifier ?? (static (index, dir) => index.VerifyShards(dir)),
            Compact = compact ?? (() => { }),
            Clock = _clock,
        };

    /// <summary>Hands out at most 7 bytes a read and runs <paramref name="after"/> after the first, as a slow read might.</summary>
    private sealed class AfterFirstRead(Stream inner, Action after) : Stream
    {
        private bool _done;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, Math.Min(count, 7));
            if (!_done)
            {
                _done = true;
                after();
            }
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class CountingLogger : ILogger<LookupSource>
    {
        private readonly List<string> _lines = [];

        public int Count(string word)
        {
            lock (_lines) return _lines.Count(l => l.Contains(word, StringComparison.Ordinal));
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add(formatter(state, exception));
        }
    }
}
