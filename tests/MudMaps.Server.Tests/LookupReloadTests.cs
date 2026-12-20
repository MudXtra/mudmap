using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MudMaps.Server.Components;
using MudMaps.Server.Research;

namespace MudMaps.Server.Tests;

/// <summary>
/// The lookup reload (mm-lookup-reload-fix): an unchanged index is not read again, a changed one reads only what changed,
/// and the shared bounded read allocates the file once. These use only what 6ffc09b already exposes, so they run on both.
/// </summary>
public sealed class LookupReloadTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("lookup-reload-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>(a) The same index.json twice: the index in use is kept as it is, and no shard is opened.</summary>
    [Fact]
    public void An_unchanged_index_is_not_read_again()
    {
        var one = LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha");
        LookupFolder.WriteIndex(_dir, one);
        var source = Source();
        source.Reload();
        var first = source.Current;
        Assert.True(first.Find("one/Lib")!.Available);

        // A shard that would now be refused proves the second reload never opened it.
        File.WriteAllText(Path.Combine(_dir, one.Symbol), "not json");
        source.Reload();

        Assert.Same(first, source.Current);
    }

    /// <summary>(a) A changed index reads the repository that changed and keeps the other's symbols as they were.</summary>
    [Fact]
    public void A_changed_index_reuses_the_repositories_that_did_not_change()
    {
        var one = LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha");
        var two = LookupFolder.WriteRepo(_dir, "two/Lib", 'b', "Beta");
        LookupFolder.WriteIndex(_dir, one, two);
        var source = Source();
        source.Reload();
        var before = source.Current;

        var twoNext = LookupFolder.WriteRepo(_dir, "two/Lib", 'c', "Gamma");
        LookupFolder.WriteIndex(_dir, one, twoNext);
        source.Reload();
        var after = source.Current;

        Assert.NotSame(before, after);
        Assert.Same(before.Find("one/Lib")!.Symbols, after.Find("one/Lib")!.Symbols);
        Assert.Same(before.Find("one/Lib")!.Postings, after.Find("one/Lib")!.Postings);
        Assert.Contains(after.Find("two/Lib")!.Symbols, s => s.Name == "Gamma");
        Assert.Equal(new string('c', 40), after.Find("two/Lib")!.Commit);
    }

    /// <summary>Kept from 6ffc09b: a refused shard keeps that repository's previous readable copy.</summary>
    [Fact]
    public void A_refused_shard_keeps_the_previous_copy_of_its_repository()
    {
        var one = LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha");
        LookupFolder.WriteIndex(_dir, one);
        var source = Source();
        source.Reload();

        var next = LookupFolder.WriteRepo(_dir, "one/Lib", 'b', "Beta");
        File.Delete(Path.Combine(_dir, next.Usage));
        LookupFolder.WriteIndex(_dir, next);
        source.Reload();

        var slice = source.Current.Find("one/Lib")!;
        Assert.True(slice.Available);
        Assert.Contains(slice.Symbols, s => s.Name == "Alpha");
    }

    /// <summary>Kept from 6ffc09b: a repository refused at one reload is read at the next, even with the same index.json.</summary>
    [Fact]
    public void A_repository_refused_earlier_is_tried_again_with_the_same_index()
    {
        var one = LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha");
        var symbolBytes = File.ReadAllBytes(Path.Combine(_dir, one.Symbol));
        File.Delete(Path.Combine(_dir, one.Symbol));
        LookupFolder.WriteIndex(_dir, one);
        var source = Source();
        source.Reload();
        Assert.False(source.Current.Find("one/Lib")!.Available);

        File.WriteAllBytes(Path.Combine(_dir, one.Symbol), symbolBytes);
        source.Reload();

        Assert.True(source.Current.Find("one/Lib")!.Available);
    }

    /// <summary>
    /// A folder that never had an index.json serves nothing. Changed by F5 b3: an index.json removed later keeps the
    /// index in use (see <see cref="LookupIntegrityTests"/>); 6ffc09b emptied it.
    /// </summary>
    [Fact]
    public void A_folder_without_an_index_serves_nothing_and_a_removed_index_keeps_the_index_in_use()
    {
        var source = Source();
        source.Reload();
        Assert.Empty(source.Current.Repos);
        var one = LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha");
        LookupFolder.WriteIndex(_dir, one);
        source.Reload();
        File.Delete(Path.Combine(_dir, LookupShard.IndexName));
        source.Reload();
        Assert.True(source.Current.Find("one/Lib")!.Available);
    }

    /// <summary>
    /// (F2) While the index changes back and forth, a reader always sees a whole index: never none, never a repository
    /// missing or unreadable, and never one generation's repository beside the other generation's (Alpha with Beta, or
    /// Gamma with Delta, never mixed). Single writer: only this test's loop calls Reload; the concurrent-writer case is
    /// covered by <see cref="Two_concurrent_reloads_never_run_the_loader_at_once"/>.
    /// </summary>
    [Fact]
    public void A_reader_always_sees_a_whole_index_while_it_changes()
    {
        var a1 = LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha");
        var b1 = LookupFolder.WriteRepo(_dir, "two/Lib", 'b', "Beta");
        var a2 = LookupFolder.WriteRepo(_dir, "one/Lib", 'c', "Gamma");
        var b2 = LookupFolder.WriteRepo(_dir, "two/Lib", 'd', "Delta");
        LookupFolder.WriteIndex(_dir, a1, b1);
        var source = Source();
        source.Reload();

        using var stop = new CancellationTokenSource();
        var bad = 0;
        var seen = 0;
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var index = source.Current;
                if (index.Repos.Count != 2 || index.Repos.Any(r => !r.Available || r.Symbols.Count == 0)) Interlocked.Increment(ref bad);
                else
                {
                    var one = index.Find("one/Lib")!.Symbols.Any(s => s.Name == "Alpha");
                    var two = index.Find("two/Lib")!.Symbols.Any(s => s.Name == "Beta");
                    if (one != two) Interlocked.Increment(ref bad);
                }
                Interlocked.Increment(ref seen);
            }
        });
        for (var i = 0; i < 200; i++)
        {
            if (i % 2 == 0) LookupFolder.WriteIndex(_dir, a2, b2);
            else LookupFolder.WriteIndex(_dir, a1, b1);
            source.Reload();
        }
        stop.Cancel();
        reader.GetAwaiter().GetResult();

        Assert.Equal(0, bad);
        Assert.True(seen > 0);
        Assert.Contains(source.Current.Find("one/Lib")!.Symbols, s => s.Name == "Alpha");
    }

    /// <summary>(c) ReadBounded allocates one array of the file's size, not a second copy of it.</summary>
    [Fact]
    public void ReadBounded_allocates_the_file_once()
    {
        const int size = 8 * 1024 * 1024;
        var bytes = new byte[size];
        new Random(7).NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(_dir, "big.json"), bytes);
        TableFileIo.ReadBounded(_dir, "big.json", size); // warm up

        var before = GC.GetAllocatedBytesForCurrentThread();
        var got = TableFileIo.ReadBounded(_dir, "big.json", size);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(bytes, got);
        Assert.InRange(allocated, size, size + 64 * 1024);
    }

    /// <summary>(F4c) Two threads calling Reload at once never run the loader concurrently: reloads are serialised.</summary>
    [Fact]
    public async Task Two_concurrent_reloads_never_run_the_loader_at_once()
    {
        var one = LookupFolder.WriteRepo(_dir, "one/Lib", 'a', "Alpha");
        LookupFolder.WriteIndex(_dir, one);
        var inside = 0;
        var maxInside = 0;
        var calls = 0;
        var source = new LookupSource(Options.Create(new LookupOptions { IndexDirectory = _dir }), NullLogger<LookupSource>.Instance)
        {
            Loader = (dir, previous) =>
            {
                var now = Interlocked.Increment(ref inside);
                InterlockedMax(ref maxInside, now);
                Interlocked.Increment(ref calls);
                Thread.Sleep(5);
                Interlocked.Decrement(ref inside);
                return LookupShard.LookupIndex.Load(dir, previous);
            },
        };
        using var start = new Barrier(2);
        var threads = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            start.SignalAndWait();
            for (var i = 0; i < 20; i++) source.Reload();
        })).ToArray();
        await Task.WhenAll(threads);

        Assert.Equal(40, calls);
        Assert.Equal(1, maxInside);
        Assert.True(source.Current.Find("one/Lib")!.Available);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
    }

    private LookupSource Source() =>
        new(Options.Create(new LookupOptions { IndexDirectory = _dir }), NullLogger<LookupSource>.Instance);
}

/// <summary>Writes a lookup folder the way the generator does: shards under content-hash names, then index.json.</summary>
internal static class LookupFolder
{
    public static LookupShard.IndexRepo WriteRepo(string dir, string repo, char commit, string symbol)
    {
        var sha = new string(commit, 40);
        var symbols = LookupShard.WriteSymbols(repo, sha, [],
        [
            new LookupShard.Symbol("class", symbol, 0, "", "One", "public", [new LookupShard.Site("A.cs", 1, "public class " + symbol)],
                [], null, null, []),
        ]);
        var usage = LookupShard.WriteUsage(repo, sha, new Dictionary<string, LookupShard.Posting>
        {
            [symbol] = new(1, [new LookupShard.Hit("A.cs", 1, "public class " + symbol)]),
        });
        var s = LookupShard.WriteShard(dir, repo, "s", symbols);
        var u = LookupShard.WriteShard(dir, repo, "u", usage);
        return new LookupShard.IndexRepo(repo, sha, DateTimeOffset.UnixEpoch, s, TableFile.Sha256(symbols), symbols.LongLength,
            u, TableFile.Sha256(usage), usage.LongLength, null);
    }

    public static void WriteIndex(string dir, params LookupShard.IndexRepo[] repos) =>
        LookupShard.WriteIndexAtomic(dir, new LookupShard.Index(LookupShard.Schema, DateTimeOffset.UtcNow, repos));
}
