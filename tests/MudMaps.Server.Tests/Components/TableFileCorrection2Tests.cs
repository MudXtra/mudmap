using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// Correction pass 2 after security review and cross-review: a build number is never reused (M9); the
/// temporary-file clean-up deletes only the generator's own names (M10); a carried-forward repository keeps its own
/// freshness; a reader of the old index and the clean-up; the message after a partial write; two tests that prove their
/// claim; and the security review's recommendations.
/// </summary>
public sealed partial class TableFileTests
{
    /// <summary>Adds <paramref name="offset"/> to every <c>buildId</c> in every table file (tables and dependency records alike).</summary>
    private static void ShiftBuildIds(Rig r, long offset)
    {
        static void Walk(JsonNode? n, long offset)
        {
            switch (n)
            {
                case JsonObject o:
                    foreach (var (k, v) in o.ToList())
                    {
                        if (k == "buildId") o[k] = v!.GetValue<long>() + offset;
                        else Walk(v, offset);
                    }
                    break;
                case JsonArray a:
                    foreach (var x in a) Walk(x, offset);
                    break;
            }
        }
        foreach (var f in new DirectoryInfo(r.Dir).EnumerateFiles("*.api.json"))
        {
            var node = JsonNode.Parse(File.ReadAllText(f.FullName));
            Walk(node, offset);
            File.WriteAllText(f.FullName, node!.ToJsonString());
        }
    }

    /// <summary>Every build number a file's text records.</summary>
    private static IEnumerable<long> RecordedBuildIds(string path) =>
        System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(path), "\"buildId\":(\\d+)").Select(m => long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));

    // ---------------- security review M9: a build number is never reused ----------------

    /// <summary>
    /// The generator's high-water mark is lost and core's version file, which holds the highest number, is corrupt; the extension's
    /// file survives, built on that number. A table run for core numbers the new build above every number any surviving
    /// file records (the extension's own, and the core build it records), so the extension is never linked to the new core
    /// as if it were the build it was made against: it stays refused until it is rebuilt.
    /// </summary>
    [Fact]
    public async Task A_lost_state_and_a_lost_highest_file_never_reissue_a_build_number()
    {
        await using var r = await Repos();
        await Generate(r);
        // The files' numbers far above anything this test process has handed out, as a long-lived directory's would be.
        ShiftBuildIds(r, TableBuilder.LastBuildId + 1_000_000);
        File.Delete(Path.Combine(r.Dir, TableGenCommand.StateName));
        File.WriteAllText(Path.Combine(r.Dir, CoreVersionFile), "{");
        var surviving = new DirectoryInfo(r.Dir).EnumerateFiles("*.api.json").Where(f => f.Name != CoreVersionFile).ToList();
        var highest = surviving.SelectMany(f => RecordedBuildIds(f.FullName)).Max();
        Assert.Contains(TableDirectory.LoadAll(TestTables.Open(r.Dir), Manifest).Refused, x => x == (ExtVersionFile, "tables it was built on are not loaded"));

        await Command(r, "table", "--out", r.Dir, "--repo", CoreEntry.Repo, "--slot", "release");

        var after = TableDirectory.LoadAll(TestTables.Open(r.Dir), Manifest);
        Assert.True(after.Store.Released(CoreEntry.Repo)!.BuildId > highest);
        Assert.All(after.Store.Versions.Where(v => v.Key.Repo == CoreEntry.Repo), v => Assert.True(v.Value.BuildId > highest));
        Assert.Contains(after.Refused, x => x == (ExtVersionFile, "tables it was built on are not loaded"));
        Assert.False(after.Store.Released(ExtEntry.Repo) is not null);

        await Command(r, "table", "--out", r.Dir, "--repo", ExtEntry.Repo, "--slot", "release");
        var rebuilt = TableDirectory.LoadAll(TestTables.Open(r.Dir), Manifest);
        Assert.Empty(rebuilt.Refused);
        Assert.Contains("ExtButton", rebuilt.Store.Released(ExtEntry.Repo)!.Components.Keys);
    }
    // ---------------- security review M10: the clean-up deletes only the generator's own temporary names ----------------

    /// <summary>
    /// No computed name holds <c>.tmp-</c> any more: a version goes into a file name only as a plain stable NuGet version
    /// (security review N-6), so a tag such as <c>v1.tmp-2</c> has no file name at all. A temporary file a stopped run left,
    /// in the form the writer makes, is still removed by the next table run, and nothing else is.
    /// </summary>
    [Fact]
    public async Task No_version_name_holds_tmp_and_a_real_leftover_goes_at_the_next_table_run()
    {
        await using var r = await Repos();
        await Generate(r);
        Assert.Null(TableFile.VersionFileName(ExtEntry.Repo, "v1.tmp-2"));
        Assert.Null(TableFile.VersionFileName(ExtEntry.Repo, "1.0.0.tmp-2"));
        var leftover = $"{ExtFile}.tmp-4242-{Guid.NewGuid():N}";
        File.WriteAllText(Path.Combine(r.Dir, leftover), "{");
        foreach (var name in new[] { "x.tmp-1-" + new string('A', 32), "x.tmp--" + new string('a', 32), "x.tmp-1-" + new string('a', 31), "x.tmp-1-" + new string('a', 32) + ".api.json" })
            Assert.False(TableFileIo.IsTemporaryName(name), name);
        Assert.True(TableFileIo.IsTemporaryName(leftover));
        var others = new DirectoryInfo(r.Dir).EnumerateFiles().Select(f => f.Name).Where(n => n != leftover).Order(StringComparer.Ordinal).ToList();

        await Command(r, "table", "--out", r.Dir, "--repo", ExtEntry.Repo, "--slot", "release");

        Assert.False(File.Exists(Path.Combine(r.Dir, leftover)));
        Assert.All(others, n => Assert.True(File.Exists(Path.Combine(r.Dir, n)), n));
    }
    // ---------------- cross-review section 4: a carried-forward repository keeps its own freshness ----------------

    /// <summary>
    /// The index the extension was last read back whole in is 27 hours old. Then the extension's file stops reading
    /// back (its indexed bytes kept under the retained name, as a table run leaves them) and the generator writes two new
    /// indexes, carrying the extension's entries forward each time. Every carried entry keeps its listing time, so the
    /// extension reads stale on a warm server and on a cold start; core, read back whole in the new index, does not.
    /// </summary>
    [Fact]
    public async Task A_repository_carried_forward_over_more_than_26_hours_reads_stale_warm_and_cold()
    {
        await using var r = await Repos();
        await Generate(r);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (warm, warmTables) = Loader(r, clock);
        await warm.LoadAsync(CancellationToken.None);
        Assert.False(warmTables.Snapshot.Repos[ExtEntry.Repo].ReleaseStale);

        var threeHoursAgo = clock.GetUtcNow() - TimeSpan.FromHours(27);
        Reindex(r, at: threeHoursAgo);
        var extEntry = ReadIndex(r).Files.Single(f => f.Name == ExtVersionFile);
        var good = File.ReadAllBytes(Path.Combine(r.Dir, ExtVersionFile));
        File.WriteAllBytes(Path.Combine(r.Dir, TableFile.RetainedName(ExtVersionFile, extEntry.Sha256)), good);
        WriteExt(r, Ext(r)[..(Ext(r).Length / 2)]);
        await Command(r, "index", "--out", r.Dir);
        await Command(r, "index", "--out", r.Dir);

        var index = ReadIndex(r);
        Assert.All(index.Files.Where(f => f.Name.StartsWith("test.Ext", StringComparison.Ordinal)), f => Assert.Equal(threeHoursAgo, f.ListedAt));
        Assert.All(index.Files.Where(f => !f.Name.StartsWith("test.Ext", StringComparison.Ordinal)), f => Assert.True(f.ListedAt > threeHoursAgo));
        Assert.Contains(index.Files, f => f.Name == ExtVersionFile && f.Sha256 == extEntry.Sha256);

        var (cold, coldTables) = Loader(r, clock);
        foreach (var (loader, tables) in new[] { (warm, warmTables), (cold, coldTables) })
        {
            await loader.LoadAsync(CancellationToken.None);
            Assert.Equal(index.Sequence, loader.Sequence);
            Assert.Empty(loader.LastRefused);
            var snap = tables.Snapshot;
            Assert.True(snap.Repos[ExtEntry.Repo].ReleaseStale);
            Assert.False(snap.Repos[CoreEntry.Repo].ReleaseStale);
        }
    }

    /// <summary>
    /// The index's shape: every entry carries its listing time. An index in the shape before it (no listing time) is
    /// refused as not valid, and an entry listed later than its index is refused, both as a whole index (F8).
    /// </summary>
    [Fact]
    public async Task An_index_without_listing_times_or_with_one_after_the_index_is_refused()
    {
        await using var r = await Repos();
        await Generate(r);
        var node = JsonNode.Parse(File.ReadAllText(Path.Combine(r.Dir, TableFile.IndexName)))!;
        foreach (var f in node["files"]!.AsArray()) f!.AsObject().Remove("listedAt");
        Assert.Equal("not valid", Assert.Throws<TableFileIo.RefusedException>(() => TableFile.ReadIndex(Encoding.UTF8.GetBytes(node.ToJsonString()))).Message);

        var index = ReadIndex(r);
        var later = index with { Files = [.. index.Files.Select((f, i) => i == 0 ? f with { ListedAt = index.GeneratedAt.AddSeconds(1) } : f)] };
        Assert.Equal("index entry time", Assert.Throws<TableFileIo.RefusedException>(() => TableFile.ReadIndex(TableFile.WriteIndex(later))).Message);
    }
    // ---------------- cross-review section 3: a reader of the old index and the clean-up ----------------

    /// <summary>
    /// A table run has replaced the extension's file (its indexed bytes kept under the retained name). A cold server starts
    /// loading that index; before it reads the extension's file, the generator writes the next index and its clean-up
    /// deletes the kept copy. The file and its kept copy both fail for an index that is no longer current, so the server
    /// reads index.json again once and loads the new index: the extension is there, from the new bytes, on that first load.
    /// </summary>
    [Fact]
    public async Task A_load_of_a_replaced_index_that_loses_a_kept_copy_loads_the_new_index_once()
    {
        await using var r = await Repos();
        await Generate(r);
        NewExtRelease(r, "2.0.1", new string('5', 40), ExtButtonWith("Shine"));
        await Command(r, "table", "--out", r.Dir, "--repo", ExtEntry.Repo, "--slot", "release");
        var oldEntry = ReadIndex(r).Files.Single(f => f.Name == ExtFile);
        var kept = Path.Combine(r.Dir, TableFile.RetainedName(ExtFile, oldEntry.Sha256));
        Assert.True(File.Exists(kept));

        var (cold, tables) = Loader(r);
        // The extension's file is read twice: in the load of the old index (the generator replaces it there) and in the one load of the new.
        var extReads = 0;
        TableDirectory.BeforeRead.Value = (name, _) =>
        {
            if (name == ExtFile && extReads++ == 0) Command(r, "index", "--out", r.Dir).GetAwaiter().GetResult();
        };
        try
        {
            await cold.LoadAsync(CancellationToken.None);
        }
        finally
        {
            TableDirectory.BeforeRead.Value = null;
        }

        Assert.Equal(2, extReads);
        Assert.False(File.Exists(kept));
        Assert.Equal(ReadIndex(r).Sequence, cold.Sequence);
        Assert.Empty(cold.LastRefused);
        Assert.Contains("Shine", tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!.Components["ExtButton"].Parameters.Select(p => p.Property.Name));
    }
    // ---------------- cross-review section 5: the message after a partial write ----------------

    /// <summary>
    /// A table run refused after it has written a file says how many of its files were written, not that the previous files
    /// stay; refused before its first file, it says none was written.
    /// </summary>
    [Fact]
    public async Task A_run_refused_after_a_partial_write_says_what_it_wrote()
    {
        await using var r = await Repos();
        await Generate(r);
        async Task<(int Code, string Err)> RunWith(Action<string> afterWrite)
        {
            TableGenCommand.AfterWrite.Value = afterWrite;
            try
            {
                var (code, _, err) = await Run(r, "table", "--out", r.Dir, "--repo", ExtEntry.Repo, "--slot", "release");
                return (code, err);
            }
            finally
            {
                TableGenCommand.AfterWrite.Value = null;
            }
        }
        var names = new List<string>();
        var (code, err) = await RunWith(name =>
        {
            names.Add(name);
            if (names.Count == 1) throw new TableFileIo.RefusedException("table directory over its size cap");
        });
        Assert.Equal(TableGenCommand.Refused, code);
        Assert.Single(names);
        Assert.Contains("table files not all written: table directory over its size cap; 1 table files of this run were written before it", err, StringComparison.Ordinal);
        Assert.DoesNotContain("previous files stay", err, StringComparison.Ordinal);

        // A refusal before any file (the directory is already at its cap): nothing of this run was written.
        using (var big = new FileStream(Path.Combine(r.Dir, "filler"), FileMode.CreateNew)) big.SetLength(TableFile.MaxDirectoryBytes);
        (code, err) = await RunWith(_ => { });
        Assert.Equal(TableGenCommand.Refused, code);
        Assert.Contains("no table file of this run was written", err, StringComparison.Ordinal);
    }
    // ---------------- cross-review section 6: the generator refuses to write a table the reader refuses ----------------

    /// <summary>
    /// End to end: the extension's source grows one component past the reader's component cap. The table run builds it,
    /// reads it back through the reader before writing, is refused (exit 3, "over a count cap"), and the extension's file on
    /// disk is the one it had: the generator never writes a table the server would refuse.
    /// </summary>
    [Fact]
    public async Task A_table_run_whose_table_is_over_a_reader_cap_writes_nothing_and_exits_3()
    {
        await using var r = await Repos();
        await Generate(r);
        var before = File.ReadAllBytes(Path.Combine(r.Dir, ExtFile));
        var many = new StringBuilder("namespace Ext;\n");
        for (var i = 0; i <= TableFile.MaxComponents; i++) many.Append("public class Many").Append(i).Append(" : Core.CoreBase { }\n");
        NewExtRelease(r, "2.0.1", new string('6', 40), ("src/Ext/Many.cs", many.ToString()));

        var (code, _, err) = await Run(r, "table", "--out", r.Dir, "--repo", ExtEntry.Repo, "--slot", "release");

        Assert.True(code == TableGenCommand.Refused, $"{code} {err}");
        Assert.Contains("over a count cap", err, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(r.Dir, ExtFile)));
        Assert.False(File.Exists(Path.Combine(r.Dir, TableFile.VersionFileName(ExtEntry.Repo, "2.0.1")!)));
    }
    // ---------------- security review recommendations ----------------

    /// <summary>
    /// An index refused for its content is parsed once, not every round, while its bytes stay the same; a refusal for a
    /// time in the future is the clock's, so that index is checked again each round. Either way the warning is logged once.
    /// </summary>
    [Fact]
    public async Task An_index_refused_for_its_content_is_not_parsed_again_while_its_bytes_stay()
    {
        await using var r = await Repos();
        await Generate(r);
        var (loader, _) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Equal(1, loader.IndexParses);
        var path = Path.Combine(r.Dir, TableFile.IndexName);
        var good = File.ReadAllText(path);
        File.WriteAllText(path, good.Replace("\"schema\":1,", "\"schema\":2,", StringComparison.Ordinal));
        for (var i = 0; i < 5; i++) await loader.LoadAsync(CancellationToken.None);
        Assert.Equal(2, loader.IndexParses);
        Assert.Equal(1, loader.RefusedIndexWarnings);

        File.WriteAllText(path, good);
        Reindex(r, at: DateTimeOffset.UtcNow.AddMinutes(10));
        for (var i = 0; i < 3; i++) await loader.LoadAsync(CancellationToken.None);
        Assert.Equal(5, loader.IndexParses);
        Assert.Equal(2, loader.RefusedIndexWarnings);
    }

    /// <summary>
    /// The generator's numbers stay at or below 2^53: a state value above it is not read, and a table run whose files
    /// record a build number at 2^53 refuses to issue the next (exit 3), so a + 1 never overflows.
    /// </summary>
    [Fact]
    public async Task Generator_numbers_above_2_to_the_53_are_refused()
    {
        await using var r = await Repos();
        await Generate(r);
        var state = Path.Combine(r.Dir, TableGenCommand.StateName);
        File.WriteAllText(state, $"build {TableGenCommand.MaxNumber}\nsequence {TableGenCommand.MaxNumber}\n");
        Assert.Equal(new TableGenCommand.State(TableGenCommand.MaxNumber, TableGenCommand.MaxNumber), TableGenCommand.ReadState(TestTables.Open(r.Dir), TextWriter.Null));
        File.WriteAllText(state, $"build {TableGenCommand.MaxNumber + 1}\nsequence 1\n");
        var err = new StringWriter();
        Assert.Equal(new TableGenCommand.State(0, 0), TableGenCommand.ReadState(TestTables.Open(r.Dir), err));
        Assert.Contains("generator state not read", err.ToString(), StringComparison.Ordinal);
        File.WriteAllText(state, $"build 1\nsequence {long.MaxValue}\n");
        Assert.Equal(new TableGenCommand.State(0, 0), TableGenCommand.ReadState(TestTables.Open(r.Dir), TextWriter.Null));

        File.Delete(state);
        ShiftBuildIds(r, TableGenCommand.MaxNumber);
        var before = File.ReadAllBytes(Path.Combine(r.Dir, ExtFile));
        var (code, _, runErr) = await Run(r, "table", "--out", r.Dir, "--repo", ExtEntry.Repo, "--slot", "release");
        Assert.True(code == TableGenCommand.Refused, $"{code} {runErr}");
        Assert.Contains("build numbers out of range", runErr, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(r.Dir, ExtFile)));
    }
}
