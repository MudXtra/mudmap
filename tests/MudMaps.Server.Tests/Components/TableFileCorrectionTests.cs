using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// Correction pass 1 after security review and cross-review: the build identity is the declared table format version;
/// one bad file fails alone (R2); a repository left out of an index keeps its tables (R5); a file is never linked to
/// another build of its dependency; the last indexed set survives a kill between a table write and the index; one run
/// at a time (R4); leftover temporary files (R3); and the before-merge items.
/// </summary>
public sealed partial class TableFileTests
{
    // ---------------- R1: build identity ----------------

    [Fact]
    public void The_build_identity_is_the_schema_and_declared_version_and_malformed_metadata_has_no_identity()
    {
        // The project embeds the version from the pin file as stable assembly metadata.
        Assert.NotNull(TableFileIo.BuildIdentity);
        Assert.Equal("1/v3", TableFileIo.BuildIdentity);
        Assert.Equal("t1-v3", TableFileIo.IdentityDir);
        Assert.Equal("1/v12", TableFileIo.IdentityFrom("12"));
        foreach (var none in new string?[] { null, "", "0", "01", "1.0.0", new string('1', 10), "+2" })
            Assert.Null(TableFileIo.IdentityFrom(none));

        // With no identity nothing matches: not the old "0" fallback, not an empty or missing value.
        foreach (var recorded in new string?[] { null, "", "0", "0/" + new string('0', 32), "1/v3" })
            Assert.False(TableFileIo.SameBuild(recorded, null));
        Assert.True(TableFileIo.SameBuild("1/v3", "1/v3"));
        Assert.False(TableFileIo.SameBuild("1/v2", "1/v3"));
    }

    [Fact]
    public void More_than_one_table_version_attribute_has_no_identity()
    {
        // cross-review bug 1: a build with one attribute per pin record must not take the first.
        Assert.Equal("1/v3", TableFileIo.IdentityFromAttributes([("Other", "2"), ("MudMaps.TableVersion", "3")]));
        Assert.Null(TableFileIo.IdentityFromAttributes([("MudMaps.TableVersion", "2"), ("MudMaps.TableVersion", "3")]));
        Assert.Null(TableFileIo.IdentityFromAttributes([("MudMaps.TableVersion", "3"), ("MudMaps.TableVersion", "3")]));
        Assert.Null(TableFileIo.IdentityFromAttributes([]));
    }

    // ---------------- R2: one bad file fails alone ----------------

    public static TheoryData<string> NullElements() =>
    [
        "types", "components", "sources", "failures", "problems", "links", "properties", "tags",
    ];

    /// <summary>
    /// A null element in a list (System.Text.Json's nullable annotations do not cover a collection's elements) refuses that
    /// one file with "null in a list"; the server stays alive, core loads, and the next round still ages the tables (F10).
    /// </summary>
    [Theory]
    [MemberData(nameof(NullElements))]
    public async Task A_null_in_a_list_refuses_that_file_only_and_ageing_continues(string list)
    {
        await using var r = await Repos();
        await Generate(r);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (loader, tables) = Loader(r, clock);
        await loader.LoadAsync(CancellationToken.None);
        var before = tables.Snapshot;
        // The tags are in the repository file (written empty); every other list is in the version file's table.
        var name = list == "tags" ? ExtFile : ExtVersionFile;
        var node = JsonNode.Parse(File.ReadAllText(Path.Combine(r.Dir, name)))!;
        var table = node["slot"]?["table"];
        JsonArray target = list switch
        {
            "links" => table!["components"]![0]!["links"]!.AsArray(),
            "properties" => table!["types"]![0]!["type"]!["properties"]!.AsArray(),
            "tags" => node["release"]!["info"]!["tags"]!.AsArray(),
            _ => table![list]!.AsArray(),
        };
        target.Add(null);
        File.WriteAllText(Path.Combine(r.Dir, name), node.ToJsonString());
        Reindex(r);

        await loader.LoadAsync(CancellationToken.None);

        // A null tag is refused by the release-record check that tags are empty (the writer writes none); every other list by "null in a list".
        Assert.Contains((name, list == "tags" ? "release info" : "null in a list"), loader.LastRefused);
        Assert.Same(before.Repos[ExtEntry.Repo].ReleaseTable, tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable);
        Assert.Contains("CoreButton", tables.Snapshot.Repos[CoreEntry.Repo].ReleaseTable!.Components.Keys);
        // Ageing is not frozen: past 26 hours the same directory reads stale.
        clock.Advance(TimeSpan.FromHours(27));
        await loader.LoadAsync(CancellationToken.None);
        Assert.Equal(2, tables.Snapshot.StaleCount);
    }

    [Fact]
    public void An_index_with_a_null_entry_is_refused_as_an_index()
    {
        var bytes = Encoding.UTF8.GetBytes($$"""{"schema":1,"build":"{{TableFileIo.BuildIdentity}}","sequence":5,"generatedAt":"2026-01-01T00:00:00+00:00","files":[null]}""");
        Assert.Equal("null in a list", Assert.Throws<TableFileIo.RefusedException>(() => TableFile.ReadIndex(bytes)).Message);
    }

    /// <summary>An exception of a kind no reader expects refuses that file only ("could not be read"); cancellation still propagates.</summary>
    [Fact]
    public void An_unexpected_exception_while_reading_one_file_refuses_that_file_only()
    {
        var r = new { Dir = TestTables.NewFolder("mudmaps-tf-tables-") };
        File.WriteAllText(Path.Combine(r.Dir, "x.api.json"), "{}");
        foreach (var e in new Exception[] { new NullReferenceException(), new FormatException(), new InvalidCastException(), new KeyNotFoundException(), new OverflowException(), new ArgumentException() })
        {
            var refused = new List<(string, string)>();
            Assert.Null(TableDirectory.Try(TestTables.Open(r.Dir), "x.api.json", 1024, null, _ => throw e, refused));
            Assert.Equal([("x.api.json", "could not be read")], refused);
        }
        Assert.Throws<OperationCanceledException>(() => TableDirectory.Try(TestTables.Open(r.Dir), "x.api.json", 1024, null, _ => throw new OperationCanceledException(), []));
    }

    // ---------------- R5: a repository left out of the index ----------------

    /// <summary>
    /// An index without a repository's file, written by the generator after that file could not be read back, or written
    /// by anyone else: a warm server keeps that repository's previous tables and ages them; core loads from the new index.
    /// A cold server has nothing to keep: it starts, core loads, and the left-out repository has no table (never another's).
    /// </summary>
    [Theory]
    [InlineData("generator")]
    [InlineData("hostile")]
    public async Task A_repository_left_out_of_the_index_keeps_its_previous_tables_warm_and_has_none_cold(string writer)
    {
        await using var r = await Repos();
        await Generate(r);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (loader, tables) = Loader(r, clock);
        await loader.LoadAsync(CancellationToken.None);
        var before = tables.Snapshot;
        Assert.NotNull(before.Repos[ExtEntry.Repo].ReleaseTable);
        var extVersion = TableFile.VersionFileName(ExtEntry.Repo, "2.0.0")!;
        if (writer == "generator")
        {
            // The extension's file no longer reads back: the index command leaves the repository out.
            WriteExt(r, Ext(r)[..(Ext(r).Length / 2)]);
            await Command(r, "index", "--out", r.Dir);
        }
        else
        {
            Reindex(r, e => e.Where(x => x.Name != ExtFile && x.Name != extVersion).ToList());
        }
        Assert.DoesNotContain(ReadIndex(r).Files, f => f.Name == ExtFile);

        await loader.LoadAsync(CancellationToken.None);
        Assert.True(loader.Sequence > 0);
        Assert.Same(before.Repos[ExtEntry.Repo].ReleaseTable, tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable);
        Assert.Contains("CoreButton", tables.Snapshot.Repos[CoreEntry.Repo].ReleaseTable!.Components.Keys);
        Assert.Equal(Answers(new Fixed(before)), Answers(tables));
        clock.Advance(TimeSpan.FromHours(27));
        await loader.LoadAsync(CancellationToken.None);
        Assert.Equal(2, tables.Snapshot.StaleCount);

        var (cold, coldTables) = Loader(r);
        await cold.LoadAsync(CancellationToken.None);
        Assert.Contains("CoreButton", coldTables.Snapshot.Repos[CoreEntry.Repo].ReleaseTable!.Components.Keys);
        Assert.Null(coldTables.Snapshot.Repos.GetValueOrDefault(ExtEntry.Repo)?.ReleaseTable);
    }

    // ---------------- cross-review High 1: the dependency's build ----------------

    /// <summary>
    /// Core rebuilt at the same commit with a different shape (a new build): the extension's files recorded the old build.
    /// The generator's own read and the server refuse the extension's file rather than link it to the new build; a warm
    /// server keeps the extension's previous tables, linked to the old core objects; a cold one has none for it. Built
    /// again, the extension links to the new core.
    /// </summary>
    [Fact]
    public async Task A_file_is_never_linked_to_another_build_of_its_dependency_at_the_same_commit()
    {
        await using var r = await Repos();
        await Generate(r);
        var (loader, tables) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        var before = tables.Snapshot;
        var oldCore = before.Repos[CoreEntry.Repo].ReleaseTable!;

        // Same commit, different shape (codeload served other bytes for it): a new build of core.
        r.Codeload.Add(CoreEntry.Repo, CoreRelease, [.. CoreFiles, ("src/Core/Chip.cs", "namespace Core; public class CoreChip : CoreBase { [Parameter] public int Width { get; set; } }")]);
        File.Delete(Path.Combine(r.Dir, CoreVersionFile));
        await Command(r, "table", "--out", r.Dir, "--repo", CoreEntry.Repo, "--slot", "release");
        var newCore = TableDirectory.LoadAll(TestTables.Open(r.Dir), Manifest);
        Assert.Equal(oldCore.Commit, newCore.Store.Released(CoreEntry.Repo)!.Commit);
        Assert.NotEqual(oldCore.BuildId, newCore.Store.Released(CoreEntry.Repo)!.BuildId);
        // The generator's read: the extension's file names core's old build, so it is not linked.
        Assert.Contains((ExtVersionFile, "tables it was built on are not loaded"), newCore.Refused);
        Assert.False(newCore.Store.Released(ExtEntry.Repo) is not null);

        // An index that still lists the extension's old file beside the new core (any writer): the server refuses it.
        Reindex(r, e => e.Select(x => x.Name == CoreFile ? x with { } : x).ToList());
        await loader.LoadAsync(CancellationToken.None);
        Assert.Contains((ExtVersionFile, "tables it was built on are not loaded"), loader.LastRefused);
        var warm = tables.Snapshot;
        Assert.Contains("CoreChip", warm.Repos[CoreEntry.Repo].ReleaseTable!.Components.Keys);
        Assert.Same(before.Repos[ExtEntry.Repo].ReleaseTable, warm.Repos[ExtEntry.Repo].ReleaseTable);
        Assert.Same(oldCore, warm.Repos[ExtEntry.Repo].ReleaseTable!.Dependencies.Single());
        var (cold, coldTables) = Loader(r);
        await cold.LoadAsync(CancellationToken.None);
        Assert.Contains((ExtVersionFile, "tables it was built on are not loaded"), cold.LastRefused);
        Assert.Null(coldTables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable);

        // Built again: the extension links to the new core's objects.
        await Command(r, "table", "--out", r.Dir, "--repo", ExtEntry.Repo, "--slot", "release");
        await Command(r, "index", "--out", r.Dir);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Empty(loader.LastRefused);
        var after = tables.Snapshot;
        Assert.True(after.Repos[ExtEntry.Repo].ReleaseTable!.Dependencies.Count == 1,
            $"{after.Repos[ExtEntry.Repo].ReleaseTable!.State} {string.Join(",", after.Repos[ExtEntry.Repo].ReleaseTable!.Problems)}");
        Assert.Same(after.Repos[CoreEntry.Repo].ReleaseTable, after.Repos[ExtEntry.Repo].ReleaseTable!.Dependencies.Single());
        Assert.NotSame(oldCore, after.Repos[CoreEntry.Repo].ReleaseTable);
    }

    // ---------------- cross-review High 3: between a table write and the index ----------------

    private sealed class Stopped : Exception;

    /// <summary>
    /// A table run that replaced files and stopped before the next index was written, either after all its renames (the
    /// index command never ran) or after its first rename and before its second: a server started then (cold) loads the
    /// last indexed set whole, with the replaced files read from the bytes the generator kept; the next index lists the
    /// new files and deletes the kept copies, and a cold server then loads the new set.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_run_stopped_between_a_table_rename_and_the_index_leaves_the_last_indexed_set_loadable_cold(int stopAfterRenames)
    {
        await using var r = await Repos();
        await Generate(r);
        var (first, firstTables) = Loader(r);
        await first.LoadAsync(CancellationToken.None);
        var before = Answers(firstTables);
        var indexBefore = ReadIndex(r);

        // The extension publishes 2.0.1 with a new parameter; its release run writes the new version file, then replaces its
        // repository file (which the index lists).
        NewExtRelease(r, "2.0.1", new string('5', 40), ExtButtonWith("Shine"));
        var newVersionFile = TableFile.VersionFileName(ExtEntry.Repo, "2.0.1")!;
        var renamed = 0;
        TableGenCommand.AfterWrite.Value = name =>
        {
            renamed++;
            if (stopAfterRenames > 0 && renamed == stopAfterRenames) throw new Stopped();
        };
        try
        {
            if (stopAfterRenames > 0)
                await Assert.ThrowsAsync<Stopped>(() => Run(r, "table", "--out", r.Dir, "--repo", ExtEntry.Repo, "--slot", "release"));
            else
                await Command(r, "table", "--out", r.Dir, "--repo", ExtEntry.Repo, "--slot", "release");
        }
        finally
        {
            TableGenCommand.AfterWrite.Value = null;
        }
        // The window is real: the index on disk is the old one, the new version file is there unlisted, and after every
        // rename the repository file it lists has changed under it.
        Assert.Equal(indexBefore.Sequence, ReadIndex(r).Sequence);
        if (stopAfterRenames == 0) Assert.True(File.Exists(Path.Combine(r.Dir, newVersionFile)));
        Assert.DoesNotContain(indexBefore.Files, f => f.Name == newVersionFile);
        var changed = indexBefore.Files.Where(f => TableFile.Sha256(File.ReadAllBytes(Path.Combine(r.Dir, f.Name))) != f.Sha256).ToList();
        Assert.Equal(stopAfterRenames == 0 ? [ExtFile] : [], changed.Select(f => f.Name));
        Assert.All(changed, f => Assert.True(File.Exists(Path.Combine(r.Dir, TableFile.RetainedName(f.Name, f.Sha256)))));

        var (cold, coldTables) = Loader(r);
        await cold.LoadAsync(CancellationToken.None);
        Assert.Empty(cold.LastRefused);
        Assert.Equal(indexBefore.Sequence, cold.Sequence);
        var coldExt = coldTables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!;
        Assert.Equal(("2.0.0", ExtRelease), (coldExt.Version, coldExt.Commit));
        Assert.DoesNotContain("Shine", coldExt.Components["ExtButton"].Parameters.Select(p => p.Property.Name));
        Assert.Equal(before, Answers(coldTables));

        // The run completes and the index is written: the kept copies go, and a cold server loads the new set.
        await Command(r, "table", "--out", r.Dir, "--repo", ExtEntry.Repo, "--slot", "release");
        await Command(r, "index", "--out", r.Dir);
        Assert.DoesNotContain(new DirectoryInfo(r.Dir).EnumerateFiles(), f => TableFile.RetainedOf(f.Name) is not null);
        var (next, nextTables) = Loader(r);
        await next.LoadAsync(CancellationToken.None);
        Assert.Empty(next.LastRefused);
        Assert.Contains("Shine", nextTables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!.Components["ExtButton"].Parameters.Select(p => p.Property.Name));
    }

    /// <summary>
    /// A table run that wrote a file the reader refuses: the next index keeps that repository's previous entries, read from
    /// the kept copies, so a cold server loads the extension's last good tables (the cold half of R5 / High 2).
    /// </summary>
    [Fact]
    public async Task An_index_after_a_file_that_does_not_read_back_keeps_the_previous_entries_and_a_cold_server_loads_them()
    {
        await using var r = await Repos();
        await Generate(r);
        var (first, firstTables) = Loader(r);
        await first.LoadAsync(CancellationToken.None);
        var before = Answers(firstTables);
        // As a table run does: keep the indexed bytes, then replace the file (here with bytes the reader refuses).
        var entry = ReadIndex(r).Files.Single(f => f.Name == ExtVersionFile);
        File.Copy(Path.Combine(r.Dir, ExtVersionFile), Path.Combine(r.Dir, TableFile.RetainedName(ExtVersionFile, entry.Sha256)));
        WriteExt(r, Ext(r)[..(Ext(r).Length / 2)]);
        await Command(r, "index", "--out", r.Dir);
        Assert.Contains(ReadIndex(r).Files, f => f == entry);
        Assert.True(File.Exists(Path.Combine(r.Dir, TableFile.RetainedName(ExtVersionFile, entry.Sha256))));

        var (cold, coldTables) = Loader(r);
        await cold.LoadAsync(CancellationToken.None);
        Assert.Empty(cold.LastRefused);
        Assert.Equal(before, Answers(coldTables));
    }

    // ---------------- R4: one run at a time ----------------

    private static string Listing(string dir) => string.Join("\n", new DirectoryInfo(dir).EnumerateFiles().Where(f => f.Name != TableFileIo.LockName)
        .OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => $"{f.Name} {TableFile.Sha256(File.ReadAllBytes(f.FullName))}"));

    /// <summary>The generator as its own process (the test build's copy), with a fixed argument list; retried on a runtime start abort.</summary>
    private static (int Code, string Err) RunProcess(string file, params string[] args)
    {
        for (var attempt = 0; ; attempt++)
        {
            var psi = new System.Diagnostics.ProcessStartInfo(file) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi)!;
            var err = p.StandardError.ReadToEndAsync();
            _ = p.StandardOutput.ReadToEndAsync();
            Assert.True(p.WaitForExit(120_000), "process did not finish");
            if (p.ExitCode != 134 || attempt == 2) return (p.ExitCode, err.Result);
        }
    }

    /// <summary>The generator as built for this configuration (its own output folder and dependencies), as a driver starts it.</summary>
    private static string GeneratorDll
    {
        get
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            {
                if (File.Exists(Path.Combine(d.FullName, "MudMaps.slnx")))
                {
                    var config = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ? "Debug" : "Release";
                    return Path.Combine(d.FullName, "src", "MudMaps.TableGen", "bin", config, "net10.0", "MudMaps.TableGen.dll");
                }
            }
            throw new InvalidOperationException("repository root not found");
        }
    }

    /// <summary>
    /// Two table runs at once: while the first is inside its run (stopped after its first rename), the second exits 3 and
    /// writes nothing; the first completes; the directory reads back whole. A real second process, and a lock held by an
    /// unrelated process (flock(1)), are refused the same way.
    /// </summary>
    [Fact]
    public async Task Two_runs_at_once_one_exits_3_and_the_directory_stays_consistent()
    {
        await using var r = await Repos();
        await Generate(r);
        NewExtRelease(r, "2.0.1", new string('5', 40), ExtButtonWith("Shine"));

        using var inside = new SemaphoreSlim(0);
        using var proceed = new SemaphoreSlim(0);
        var first = Task.Run(async () =>
        {
            TableGenCommand.AfterWrite.Value = _ =>
            {
                inside.Release();
                proceed.Wait();
                TableGenCommand.AfterWrite.Value = null;
            };
            return (await Run(r, "table", "--out", r.Dir, "--repo", ExtEntry.Repo, "--slot", "release")).Code;
        });
        Assert.True(await inside.WaitAsync(TimeSpan.FromSeconds(60)));
        var during = Listing(r.Dir);
        var second = await Run(r, "table", "--out", r.Dir, "--repo", CoreEntry.Repo, "--slot", "release");
        Assert.Equal(TableGenCommand.Refused, second.Code);
        Assert.Contains("another run holds the table directory", second.Err, StringComparison.Ordinal);
        Assert.Equal(TableGenCommand.Refused, await TableGenCommand.RunAsync(["index", "--out", r.Dir], TextWriter.Null, TextWriter.Null, CancellationToken.None, Manifest));
        var (code, perr) = RunProcess("dotnet", GeneratorDll, "index", "--out", r.Dir);
        Assert.True(code == TableGenCommand.Refused, $"{code} {perr}");
        Assert.Equal(during, Listing(r.Dir));
        proceed.Release();
        Assert.Equal(TableGenCommand.Ok, await first);

        await Command(r, "index", "--out", r.Dir);
        var (loader, tables) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Empty(loader.LastRefused);
        Assert.Contains("Shine", tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!.Components["ExtButton"].Parameters.Select(p => p.Property.Name));

        // A lock held by another process entirely.
        if (File.Exists("/usr/bin/flock"))
        {
            var holder = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/flock")
            {
                ArgumentList = { "-n", "-F", Path.Combine(r.Dir, TableFileIo.LockName), "sleep", "30" },
                UseShellExecute = false,
            })!;
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(20);
                int got;
                do
                {
                    await Task.Delay(50);
                    using var probe = TestTables.Open(r.Dir).TryLock();
                    got = probe is null ? 1 : 0;
                } while (got == 0 && DateTime.UtcNow < deadline);
                Assert.Equal(1, got);
                Assert.Equal(TableGenCommand.Refused, await TableGenCommand.RunAsync(["index", "--out", r.Dir], TextWriter.Null, TextWriter.Null, CancellationToken.None, Manifest));
            }
            finally
            {
                holder.Kill();
                holder.WaitForExit();
            }
            Assert.Equal(TableGenCommand.Ok, await TableGenCommand.RunAsync(["index", "--out", r.Dir], TextWriter.Null, TextWriter.Null, CancellationToken.None, Manifest));
        }
    }

    // ---------------- R3: leftover temporary files ----------------

    /// <summary>
    /// A real generator process SIGKILLed at its rename (strace injects the signal at the rename call, so the kill lands
    /// after the temporary file is written and synced and before it is renamed): the temporary file stays and the index is
    /// unchanged. With a second leftover the size of the whole directory cap beside it, the next run is not refused for
    /// size: under its lock it deletes every leftover first, then writes, and the directory reads back whole.
    /// </summary>
    [StraceFact]
    public async Task A_run_killed_mid_write_leaves_a_temporary_file_the_next_run_deletes_before_its_cap()
    {
        await using var r = await Repos();
        await Generate(r);
        var indexBefore = File.ReadAllBytes(Path.Combine(r.Dir, TableFile.IndexName));
        var (code, err) = RunProcess("/usr/bin/strace", "-f", "-qq", "-o", "/dev/null", "-e", "trace=rename,renameat,renameat2",
            "-e", "inject=rename,renameat,renameat2:signal=KILL", "dotnet", GeneratorDll, "index", "--out", r.Dir);
        Assert.True(code != 0, $"the run was not killed: {code} {err}");
        // Killed at its first rename: the generator's state file or the index, written and synced, never renamed.
        var leftover = new DirectoryInfo(r.Dir).EnumerateFiles("*.tmp-*").ToList();
        Assert.True(leftover.Count == 1, $"{code} {err} {string.Join(",", leftover.Select(f => f.Name))}");
        Assert.Equal(indexBefore, File.ReadAllBytes(Path.Combine(r.Dir, TableFile.IndexName)));

        // A leftover as large as the whole cap (sparse) would refuse every write if it were counted; named as the writer names
        // its temporary files, the only names the clean-up deletes (security review M10).
        using (var big = new FileStream(Path.Combine(r.Dir, ExtFile + ".tmp-1-" + new string('0', 32)), FileMode.CreateNew)) big.SetLength(TableFile.MaxDirectoryBytes);
        NewExtRelease(r, "2.0.1", new string('5', 40), ExtButtonWith("Shine"));
        await Command(r, "table", "--out", r.Dir, "--repo", ExtEntry.Repo, "--slot", "release");
        Assert.DoesNotContain(new DirectoryInfo(r.Dir).EnumerateFiles(), f => f.Name.Contains(".tmp-", StringComparison.Ordinal));
        await Command(r, "index", "--out", r.Dir);
        var (loader, tables) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Empty(loader.LastRefused);
        Assert.Contains("Shine", tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!.Components["ExtButton"].Parameters.Select(p => p.Property.Name));
    }

    // ---------------- M1, M2, M3: the loader's limits ----------------

    /// <summary>
    /// A load held past its time limit (one that does not stop at once): the round times out and publishes; the next round
    /// starts no second load and still publishes the aged tables; released, the load stops at its next check and reads no
    /// further file; the round after loads the index.
    /// </summary>
    [Fact]
    public async Task A_load_still_running_blocks_a_second_one_and_the_tables_still_age()
    {
        await using var r = await Repos();
        await Generate(r);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (loader, tables) = Loader(r, clock);
        await loader.LoadAsync(CancellationToken.None);
        var seq = loader.Sequence;
        Reindex(r);

        using var held = new SemaphoreSlim(0);
        using var release = new ManualResetEventSlim(false);
        var reads = 0;
        TableDirectory.BeforeRead.Value = (_, _) =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                held.Release();
                release.Wait();
            }
        };
        try
        {
            var round = loader.LoadAsync(CancellationToken.None);
            Assert.True(await held.WaitAsync(TimeSpan.FromSeconds(30)));
            clock.Advance(TimeSpan.FromSeconds(61));
            await round;
            Assert.Equal(seq, loader.Sequence);
            Assert.False(loader.Running!.IsCompleted);

            clock.Advance(TimeSpan.FromHours(27));
            var published = tables.Snapshot;
            await loader.LoadAsync(CancellationToken.None);
            Assert.Equal(1, reads);
            Assert.NotSame(published, tables.Snapshot);
            Assert.Equal(2, tables.Snapshot.StaleCount);

            release.Set();
            await loader.Running!.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(1, reads);
        }
        finally
        {
            release.Set();
            TableDirectory.BeforeRead.Value = null;
        }
        await loader.LoadAsync(CancellationToken.None);
        Assert.True(loader.Sequence > seq);
    }

    /// <summary>A load past its total byte cap is refused as a whole: the previous state stays (F8), and the cap of one file is 8 MiB.</summary>
    [Fact]
    public async Task A_load_past_its_total_cap_is_refused_as_a_whole()
    {
        Assert.Equal(8L * 1024 * 1024, TableFile.MaxTableBytes);
        Assert.True(TableFile.MaxLoadBytes <= TableFile.MaxDirectoryBytes);
        await using var r = await Repos();
        await Generate(r);
        var (warm, warmTables) = Loader(r);
        await warm.LoadAsync(CancellationToken.None);
        var before = warmTables.Snapshot;
        var seq = warm.Sequence;
        var total = ReadIndex(r).Files.Sum(f => f.Bytes);
        Assert.Equal("load over its total size cap",
            Assert.Throws<TableFileIo.RefusedException>(() => TableDirectory.LoadIndexed(TestTables.Open(r.Dir), Manifest, ReadIndex(r), default, total - 1)).Message);
        Assert.NotNull(TableDirectory.LoadIndexed(TestTables.Open(r.Dir), Manifest, ReadIndex(r), default, total));

        var capped = new TableFileLoader(Options.Create(new ComponentOptions { Enabled = true, TableDirectory = TestTables.Root(r.Dir) }), warmTables, TimeProvider.System,
            NullLogger<TableFileLoader>.Instance)
        {
            Manifest = Manifest,
            MaxLoadBytes = total - 1,
        };
        await capped.LoadAsync(CancellationToken.None);
        Assert.Equal(0, capped.Sequence);
        Assert.Same(before.Repos[ExtEntry.Repo].ReleaseTable, warmTables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable);
        Assert.Equal(seq, warm.Sequence);
    }

    /// <summary>
    /// The directory gone after a load, or a load failing with an exception no reader expects: the previous tables stay and
    /// still age into STALE (F10); nothing is frozen as fresh.
    /// </summary>
    [Theory]
    [InlineData("directory gone")]
    [InlineData("unexpected exception")]
    public async Task Ageing_and_publishing_run_whatever_the_load_does(string kind)
    {
        await using var r = await Repos();
        await Generate(r);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (loader, tables) = Loader(r, clock);
        await loader.LoadAsync(CancellationToken.None);
        var before = tables.Snapshot;
        if (kind == "directory gone") Directory.Move(r.Dir, r.Dir + "-gone");
        else
        {
            Reindex(r);
            TableDirectory.BeforeRead.Value = (_, _) => throw new InvalidOperationException("unexpected");
        }
        try
        {
            clock.Advance(TimeSpan.FromHours(27));
            await loader.LoadAsync(CancellationToken.None);
        }
        finally
        {
            TableDirectory.BeforeRead.Value = null;
        }
        Assert.NotSame(before, tables.Snapshot);
        Assert.Same(before.Repos[ExtEntry.Repo].ReleaseTable, tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable);
        Assert.Equal(2, tables.Snapshot.StaleCount);
    }

    // ---------------- M4: duplicate pin keys ----------------

    /// <summary>
    /// A version file naming one package twice in different case (or with no version) is refused alone, not the whole load
    /// (security review M4, F12): the server serves, core loads from the new index, the extension keeps what it had, and the
    /// tables still age.
    /// </summary>
    [Theory]
    [InlineData("case")]
    [InlineData("no version")]
    public async Task A_version_file_with_a_pin_named_twice_is_refused_alone(string kind)
    {
        await using var r = await Repos();
        await Generate(r);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (loader, tables) = Loader(r, clock);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Empty(loader.LastRefused);
        var before = tables.Snapshot;
        var node = JsonNode.Parse(Ext(r))!;
        node["slot"]!["pins"] = JsonNode.Parse(kind == "case"
            ? $$"""{"commit":"{{ExtRelease}}","pins":[{"key":"MudBlazor","value":"1.0.*"},{"key":"mudblazor","value":"1.0.*"}]}"""
            : $$"""{"commit":"{{ExtRelease}}","pins":[{"key":"MudBlazor","value":null}]}""");
        WriteExt(r, node.ToJsonString());
        File.AppendAllText(Path.Combine(r.Dir, CoreVersionFile), " ");
        Reindex(r);

        await loader.LoadAsync(CancellationToken.None);

        Assert.True(loader.Sequence > 0);
        Assert.Contains((ExtVersionFile, "pins"), loader.LastRefused);
        Assert.DoesNotContain(loader.LastRefused, x => x.Name == CoreFile || x.Name == CoreVersionFile);
        Assert.Same(before.Repos[ExtEntry.Repo].ReleaseTable, tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable);
        Assert.NotSame(before.Repos[CoreEntry.Repo].ReleaseTable, tables.Snapshot.Repos[CoreEntry.Repo].ReleaseTable);
        Assert.Contains("ExtButton", Answers(tables)[2], StringComparison.Ordinal);
        clock.Advance(TimeSpan.FromHours(27));
        await loader.LoadAsync(CancellationToken.None);
        Assert.Equal(2, tables.Snapshot.StaleCount);
    }

    // ---------------- M5: one identifier-shape check, writer and reader ----------------

    public static TheoryData<string> BadShapes() => ["type name", "namespace", "property name", "method name", "component key", "component name"];

    [Theory]
    [MemberData(nameof(BadShapes))]
    public async Task A_name_the_readers_cannot_produce_is_refused_by_the_reader(string field)
    {
        await using var r = await Repos();
        await Generate(r);
        var (loader, tables) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        var before = tables.Snapshot;
        var node = JsonNode.Parse(Ext(r))!;
        var table = node["slot"]!["table"]!;
        var type = table["types"]!.AsArray().First(t => t!["type"]!["properties"]!.AsArray().Count > 0)!["type"]!;
        switch (field)
        {
            case "type name": type["name"] = "Ext Button"; break;
            case "namespace": type["namespace"] = "Ext..Inner"; break;
            case "property name": type["properties"]![0]!["name"] = "Glow()"; break;
            case "method name":
                type["methods"]!.AsArray().Add(JsonNode.Parse("""{"name":"Do-It","signature":"void Do()","isStatic":false,"obsolete":null,"doc":null}"""));
                break;
            case "component key": table["components"]![0]!["key"] = "ExtButton<T>"; break;
            case "component name": table["components"]![0]!["name"] = "1ExtButton"; break;
        }
        WriteExt(r, node.ToJsonString());
        Reindex(r);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Contains((ExtVersionFile, "identifier shape"), loader.LastRefused);
        Assert.Same(before.Repos[ExtEntry.Repo].ReleaseTable, tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable);
    }

    [Fact]
    public async Task The_writer_refuses_to_write_a_name_the_reader_would_refuse()
    {
        Assert.True(IdentifierShape.ComponentKey("DataGrid`1") && IdentifierShape.ComponentKey("MudButton") && IdentifierShape.Namespace(""));
        Assert.False(IdentifierShape.ComponentKey("DataGrid`0") || IdentifierShape.ComponentKey("DataGrid`") || IdentifierShape.Name("a.b"));
        await using var r = await Repos();
        await Generate(r);
        var store = TableDirectory.LoadAll(TestTables.Open(r.Dir), Manifest).Store;
        var ext = store.Released(ExtEntry.Repo)!;
        var components = (Dictionary<string, ComponentRecord>)ext.Components;
        components["Ext Button"] = components["ExtButton"] with { Name = "Ext Button" };
        Assert.Equal("identifier shape",
            Assert.Throws<TableFileIo.RefusedException>(() => TableFile.WriteVersion(store, ExtEntry, "2.0.0", new TableFile.TableResolver(store))).Message);
    }

    // ---------------- M7: computed names are injective ----------------

    /// <summary>The computed names of a manifest that collide: two repositories with one dotted form, or a repository name with '@'.</summary>
    private static List<string> NameCollisions(IReadOnlyList<ManifestEntry> manifest)
    {
        var problems = new List<string>();
        foreach (var g in manifest.GroupBy(e => TableFile.RepoFileName(e.Repo), StringComparer.Ordinal).Where(g => g.Count() > 1))
            problems.Add(g.Key);
        problems.AddRange(manifest.Where(e => e.Repo.Contains('@') || !TableFileIo.PlainName(TableFile.RepoFileName(e.Repo))).Select(e => e.Repo));
        return problems;
    }

    /// <summary>
    /// No two repositories of the manifest map to one file name (security review M7), so no version name can either: a
    /// version name is the dotted repository, '@' and the tag, and a repository name holds no '@'. Every version name parses
    /// back to its own repository and tag, and a repository file, a version file and a kept copy never share a name.
    /// </summary>
    [Fact]
    public void The_computed_file_names_are_injective_over_the_manifest()
    {
        var manifest = ComponentManifest.Default;
        Assert.Empty(NameCollisions(manifest));
        Assert.NotEmpty(NameCollisions([new("a.b/c", RepoKind.Library, [], "MIT", []), new("a/b.c", RepoKind.Library, [], "MIT", [])]));
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in manifest)
        {
            Assert.True(names.Add(TableFile.RepoFileName(e.Repo)));
            // security review N-6: only a plain stable version goes into a file name; anything else has no name.
            foreach (var odd in new[] { "v1.0.0", "9.14.0-preview.1", "release-2", "1.0.0+meta", "1.0", "1.0.0.0.0", "01.0.0" })
                Assert.Null(TableFile.VersionFileName(e.Repo, odd));
            foreach (var tag in new[] { "1.0.0", "9.14.0", "10.0.0.1", "0.1.4" })
            {
                var vn = TableFile.VersionFileName(e.Repo, tag)!;
                Assert.True(names.Add(vn), vn);
                Assert.Equal((e, tag), TableFile.ParseVersionFileName(manifest, vn));
                Assert.Null(TableFile.RetainedOf(vn));
                Assert.Equal(vn, TableFile.RetainedOf(TableFile.RetainedName(vn, new string('a', 64))));
            }
        }
    }

    // ---------------- M8: the remaining hostile kinds of security review section 3 ----------------

    public static TheoryData<string> MoreHostileKinds() =>
        ["null element in a type list", "null element in a component's links", "unexpected exception in one file"];

    /// <summary>
    /// The F12 kinds security review found missing, each asserting the three things: the server is alive and serves, only
    /// that repository is affected (core loads from the new index), and the ageing continues. A load past the total cap,
    /// a load hanging past its time limit, the directory removed after a load and a pin key repeated in another case have their
    /// own tests above.
    /// </summary>
    [Theory]
    [MemberData(nameof(MoreHostileKinds))]
    public async Task A_remaining_hostile_kind_affects_only_its_repository_and_ageing_continues(string kind)
    {
        await using var r = await Repos();
        await Generate(r);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (loader, tables) = Loader(r, clock);
        await loader.LoadAsync(CancellationToken.None);
        var before = tables.Snapshot;
        var node = JsonNode.Parse(Ext(r))!;
        var table = node["slot"]!["table"]!;
        var refusedName = ExtVersionFile;
        switch (kind)
        {
            case "null element in a type list":
                table["types"]![0]!["type"]!["methods"]!.AsArray().Add(null);
                WriteExt(r, node.ToJsonString());
                break;
            case "null element in a component's links":
                table["components"]![0]!["links"]!.AsArray().Add(null);
                WriteExt(r, node.ToJsonString());
                break;
            case "unexpected exception in one file":
                TableDirectory.DuringRead.Value = name =>
                {
                    if (name == ExtVersionFile) throw new FormatException("unexpected");
                };
                WriteExt(r, Ext(r) + " ");
                break;
        }
        File.AppendAllText(Path.Combine(r.Dir, CoreFile), " ");
        Reindex(r);
        try
        {
            await loader.LoadAsync(CancellationToken.None);
        }
        finally
        {
            TableDirectory.DuringRead.Value = null;
        }
        Assert.Contains(loader.LastRefused, x => x.Name == refusedName);
        Assert.DoesNotContain(loader.LastRefused, x => x.Name == CoreFile);
        Assert.NotSame(before.Repos[CoreEntry.Repo].ReleaseTable, tables.Snapshot.Repos[CoreEntry.Repo].ReleaseTable);
        Assert.Same(before.Repos[ExtEntry.Repo].ReleaseTable, tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable);
        Assert.Contains("ExtButton", Answers(tables)[2], StringComparison.Ordinal);
        clock.Advance(TimeSpan.FromHours(27));
        await loader.LoadAsync(CancellationToken.None);
        Assert.Equal(2, tables.Snapshot.StaleCount);
    }

    // ---------------- cross-review Medium 1: a kept repository's freshness ----------------

    /// <summary>
    /// The extension's file refused 25 hours after the first index, core's loaded with a fresh NuGet check: the extension
    /// keeps its tables and the time of the index they came from, so past 26 hours from that index it reads stale while core,
    /// from the newer index and the newer check, does not. The newer index never makes the kept repository fresh (F10).
    /// </summary>
    [Fact]
    public async Task A_repository_kept_after_a_refusal_is_not_made_fresh_by_a_newer_index()
    {
        await using var r = await Repos();
        await Generate(r);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        File.SetLastWriteTimeUtc(Path.Combine(r.Dir, TableFile.IndexName), clock.GetUtcNow().UtcDateTime);
        var (loader, tables) = Loader(r, clock);
        await loader.LoadAsync(CancellationToken.None);

        clock.Advance(TimeSpan.FromHours(25));
        WriteExt(r, Ext(r)[..(Ext(r).Length / 2)]);
        // Core's daily check succeeded again at the new time; the new index lists every file as of then.
        var core = JsonNode.Parse(File.ReadAllText(Path.Combine(r.Dir, CoreFile)))!;
        core["release"]!["checkedAt"] = JsonValue.Create(clock.GetUtcNow());
        File.WriteAllText(Path.Combine(r.Dir, CoreFile), core.ToJsonString());
        Reindex(r, at: clock.GetUtcNow());
        File.SetLastWriteTimeUtc(Path.Combine(r.Dir, TableFile.IndexName), clock.GetUtcNow().UtcDateTime);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Contains(loader.LastRefused, x => x.Name == ExtVersionFile);
        Assert.False(tables.Snapshot.Repos[ExtEntry.Repo].ReleaseStale);
        Assert.False(tables.Snapshot.Repos[CoreEntry.Repo].ReleaseStale);

        clock.Advance(TimeSpan.FromHours(2));
        await loader.LoadAsync(CancellationToken.None);
        var snap = tables.Snapshot;
        // The extension's state is from an index 27 hours old: stale. Core's is from the index and the check 2 hours old.
        Assert.True(snap.Repos[ExtEntry.Repo].ReleaseStale);
        Assert.False(snap.Repos[CoreEntry.Repo].ReleaseStale);
        Assert.Equal(1, snap.StaleCount);
    }

    // ---------------- cross-review Medium 2: build numbers and the index sequence ----------------

    /// <summary>
    /// Build numbers rise across runs even when every file that held the highest number is lost, and the index sequence
    /// rises above a lost index even when the clock is behind it: the generator's own high-water mark covers both.
    /// </summary>
    [Fact]
    public async Task Build_numbers_and_the_index_sequence_rise_across_a_lost_highest_file_and_a_clock_behind()
    {
        await using var r = await Repos();
        await Generate(r);
        var highest = TableDirectory.LoadAll(TestTables.Open(r.Dir), Manifest).Store.Versions.Values.Max(t => t.BuildId);
        var state = TableGenCommand.ReadState(TestTables.Open(r.Dir), TextWriter.Null);
        Assert.True(state.BuildId >= highest);
        // The mark far above every number this test process (or any file) has handed out, then every table file lost: core
        // built again takes its number from the mark alone (a table needs NuGet and codeload, so this run is in-process,
        // through the test hooks; the process's own counter is far below the mark).
        var mark = 1_000_000_000_000L;
        Assert.True(TableBuilder.LastBuildId < mark);
        File.WriteAllText(Path.Combine(r.Dir, TableGenCommand.StateName), $"build {mark}\nsequence {state.Sequence}\n");
        foreach (var f in new DirectoryInfo(r.Dir).EnumerateFiles("*.api.json")) f.Delete();
        await Command(r, "table", "--out", r.Dir, "--repo", CoreEntry.Repo, "--slot", "release");
        Assert.True(TableDirectory.LoadAll(TestTables.Open(r.Dir), Manifest).Store.Released(CoreEntry.Repo)!.BuildId > mark);

        // An index whose sequence is ahead of the clock (written before the clock stepped back), then lost.
        Reindex(r, sequence: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1_000_000_000);
        var ahead = ReadIndex(r).Sequence;
        await Command(r, "index", "--out", r.Dir);
        Assert.Equal(ahead + 1, ReadIndex(r).Sequence);
        File.Delete(Path.Combine(r.Dir, TableFile.IndexName));
        await Command(r, "index", "--out", r.Dir);
        Assert.Equal(ahead + 2, ReadIndex(r).Sequence);
    }

    // ---------------- cross-review section 5: the writer and the reader agree ----------------

    /// <summary>
    /// A file the reader would refuse is never written: the generator reads each file back through the reader first, so a
    /// count past a reader cap (here a version's pins) refuses the write. The reader accepts only what the writer writes:
    /// a repository file with a branch slot (the writer writes it null, security review F6), a file without its release record.
    /// </summary>
    [Fact]
    public async Task The_writer_never_writes_a_file_the_reader_refuses_and_the_reader_accepts_only_what_the_writer_writes()
    {
        await using var r = await Repos();
        await Generate(r);
        var store = TableDirectory.LoadAll(TestTables.Open(r.Dir), Manifest).Store;
        store.VersionPins[(ExtEntry.Repo, "9.9.9")] = (ExtRelease, Enumerable.Range(0, TableFile.MaxList + 1).ToDictionary(i => $"P{i}", _ => "1.0.0"));
        var bytes = TableFile.WriteVersion(store, ExtEntry, "9.9.9", new TableFile.TableResolver(store));
        Assert.Equal("over a count cap",
            Assert.Throws<TableFileIo.RefusedException>(() => TableGenCommand.Checked(bytes, b => TableFile.ReadVersion(b, ExtEntry, "9.9.9"))).Message);
        Assert.Equal("over the size cap",
            Assert.Throws<TableFileIo.RefusedException>(() => TableGenCommand.Checked(new byte[TableFile.MaxTableBytes + 1], _ => throw new InvalidOperationException())).Message);
        var good = File.ReadAllBytes(Path.Combine(r.Dir, ExtFile));
        Assert.Same(good, TableGenCommand.Checked(good, b => TableFile.ReadRepo(b, ExtEntry)));

        var withBranch = JsonNode.Parse(good)!;
        withBranch["branch"] = JsonNode.Parse(Ext(r))!["slot"]!.DeepClone();
        Assert.Equal("branch slot",
            Assert.Throws<TableFileIo.RefusedException>(() => TableFile.ReadRepo(Encoding.UTF8.GetBytes(withBranch.ToJsonString()), ExtEntry)).Message);
        var noRelease = JsonNode.Parse(good)!;
        noRelease["release"] = null;
        Assert.Equal("release record missing",
            Assert.Throws<TableFileIo.RefusedException>(() => TableFile.ReadRepo(Encoding.UTF8.GetBytes(noRelease.ToJsonString()), ExtEntry)).Message);
    }

    // ---------------- cross-review section 6: real kills and settling ----------------

    /// <summary>
    /// A real generator process completes a table run that replaces core's file, and the index run after it is SIGKILLed
    /// at the index's own rename (the host dying between a table write and the index): the index on disk is the old one, and a
    /// server started then loads the last indexed set whole, core's replaced file read from the kept bytes.
    /// </summary>
    [StraceFact]
    public async Task A_real_kill_between_a_table_write_and_the_index_leaves_the_last_indexed_set_loadable_cold()
    {
        await using var r = await Repos();
        await Generate(r);
        var (first, firstTables) = Loader(r);
        await first.LoadAsync(CancellationToken.None);
        var coreBefore = firstTables.Snapshot.Repos[CoreEntry.Repo].ReleaseTable!.Components.Keys.Order(StringComparer.Ordinal).ToList();
        var indexBefore = File.ReadAllBytes(Path.Combine(r.Dir, TableFile.IndexName));
        var coreEntry = ReadIndex(r).Files.Single(f => f.Name == CoreFile);

        // A real process with the NuGet checks and archive fetches off (no network): it records the check as off, so core's
        // repository file is replaced with other bytes.
        var (code, err) = RunProcess("dotnet", GeneratorDll, "table", "--out", r.Dir, "--repo", CoreEntry.Repo, "--slot", "release",
            "--no-nuget-checks", "--no-archive-fetch");
        Assert.True(code == 0, $"{code} {err}");
        Assert.NotEqual(coreEntry.Sha256, TableFile.Sha256(File.ReadAllBytes(Path.Combine(r.Dir, CoreFile))));
        // Killed at the index's own rename, not the state file's before it (cross-review section 6): an index run renames
        // twice, the state file then the index, so the second rename is the index's (strace's -P does not match the plain
        // rename call .NET makes). The state file already holds the new sequence and the index's temporary file, written and
        // synced, was never renamed: the kill landed at the index's rename.
        var sequenceBefore = TableGenCommand.ReadState(TestTables.Open(r.Dir), TextWriter.Null).Sequence;
        (code, err) = RunProcess("/usr/bin/strace", "-f", "-qq", "-o", "/dev/null",
            "-e", "trace=rename,renameat,renameat2", "-e", "inject=rename,renameat,renameat2:signal=KILL:when=2", "dotnet", GeneratorDll, "index", "--out", r.Dir);
        Assert.True(code != 0, $"the index run was not killed: {code} {err}");
        Assert.True(TableGenCommand.ReadState(TestTables.Open(r.Dir), TextWriter.Null).Sequence > sequenceBefore);
        Assert.Single(new DirectoryInfo(r.Dir).EnumerateFiles(TableFile.IndexName + ".tmp-*"));
        Assert.Equal(indexBefore, File.ReadAllBytes(Path.Combine(r.Dir, TableFile.IndexName)));

        var (cold, coldTables) = Loader(r);
        await cold.LoadAsync(CancellationToken.None);
        Assert.Empty(cold.LastRefused);
        Assert.Equal(coreBefore, coldTables.Snapshot.Repos[CoreEntry.Repo].ReleaseTable!.Components.Keys.Order(StringComparer.Ordinal).ToList());
        Assert.Contains("ExtButton", Answers(coldTables)[2], StringComparison.Ordinal);
    }

    /// <summary>
    /// The one-shot commands settle on a graph with a version pin, as a driver runs them: passes of the needed versions,
    /// then every library's release (the extension first, before core has a file), then the app; a pass that prints no new
    /// need and changes no file (the release check's time aside) ends it, then an index. With core's release archive on
    /// codeload, the extension's pin is printed once and then resolves, the extension is Ready on core's table and the
    /// files reach a fixed point; with core's release on a commit codeload does not serve, the need is printed every pass,
    /// the version file holds the reason, and the needs reach a fixed point on the second pass. The files do not: a table
    /// that is not Ready is built again on every run (ADDENDUM2 removed the rebuild back-off; one run a day), so the bound
    /// is the needs' fixed point and the pass cap.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_one_shot_commands_settle_on_a_graph_with_a_version_pin(bool coreArchiveServed)
    {
        await using var r = await Repos();
        if (!coreArchiveServed) r.Map.With("MudBlazor", CoreEntry.Repo, ("1.0.0", new string('2', 40), true));
        string Files() => string.Join("\n", new DirectoryInfo(r.Dir).EnumerateFiles("*.api.json").OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => f.Name + " " + TableFile.Sha256(Encoding.UTF8.GetBytes(System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(f.FullName), "\"checkedAt\":\"[^\"]*\"", "")))));
        async Task<List<string>> Step(params string[] args)
        {
            var (code, output, err) = await Run(r, [.. args, "--out", r.Dir]);
            Assert.True(code == 0, $"{string.Join(' ', args)}: {code} {err}");
            return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries)];
        }
        var versions = new SortedSet<string>(StringComparer.Ordinal);
        var passes = 0;
        var settled = false;
        while (passes < 6 && !settled)
        {
            passes++;
            var before = Files();
            var needs = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var v in versions.ToList())
            {
                var parts = v.Split(' ');
                needs.UnionWith(await Step("table", "--repo", parts[0], "--slot", "version", "--version", parts[1]));
            }
            foreach (var e in new[] { ExtEntry, CoreEntry, AppEntry }) needs.UnionWith(await Step("table", "--repo", e.Repo, "--slot", "release"));
            var fresh = needs.Select(n => n["needs ".Length..]).Where(versions.Add).Count();
            settled = fresh == 0 && (!coreArchiveServed || before == Files());
        }
        Assert.True(settled, $"not settled after {passes} passes");
        Assert.True(passes <= 3, $"{passes} passes");
        await Command(r, "index", "--out", r.Dir);
        var (loader, tables) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Empty(loader.LastRefused);
        Assert.Equal([$"{CoreEntry.Repo} 1.0.0"], versions);
        Assert.Contains(ReadIndex(r).Files, f => f.Name == CoreVersionFile);
        if (coreArchiveServed)
        {
            Assert.Equal(TableState.Ready, tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!.State);
            Assert.Same(tables.Snapshot.Repos[CoreEntry.Repo].ReleaseTable, tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!.Dependencies.Single());
        }
        else
        {
            Assert.Equal(2, passes);
            Assert.Contains("archive", TableDirectory.LoadAll(TestTables.Open(r.Dir), Manifest).Store.VersionProblems[(CoreEntry.Repo, "1.0.0")], StringComparison.Ordinal);
            Assert.Null(tables.Snapshot.Repos[CoreEntry.Repo].ReleaseTable);
            Assert.NotEqual(TableState.Ready, tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!.State);
        }
    }

    // ---------------- security review recommendations ----------------

    /// <summary>
    /// An index refused every round (here a schema the server does not read) is warned about once, then logged at debug
    /// level; a different refusal warns again. The index's time is taken from the descriptor it was read through.
    /// </summary>
    [Fact]
    public async Task An_index_refused_every_round_warns_once_and_its_time_comes_from_its_descriptor()
    {
        await using var r = await Repos();
        await Generate(r);
        var (loader, _) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        var path = Path.Combine(r.Dir, TableFile.IndexName);
        var at = DateTime.UtcNow.AddMinutes(-3);
        File.SetLastWriteTimeUtc(path, at);
        TestTables.Open(r.Dir).ReadBounded(TableFile.IndexName, TableFile.MaxIndexBytes, out var mtime);
        Assert.Equal(at, mtime.UtcDateTime);

        File.WriteAllText(path, File.ReadAllText(path).Replace("\"schema\":1,", "\"schema\":2,", StringComparison.Ordinal));
        for (var i = 0; i < 5; i++) await loader.LoadAsync(CancellationToken.None);
        Assert.Equal(1, loader.RefusedIndexWarnings);
        File.WriteAllText(path, "{");
        for (var i = 0; i < 3; i++) await loader.LoadAsync(CancellationToken.None);
        Assert.Equal(2, loader.RefusedIndexWarnings);
    }

    /// <summary>The NuGet reader takes no credential: no method has a token parameter and the generator never builds an Authorization header.</summary>
    [Fact]
    public void The_nuget_reader_has_no_credential_path()
    {
        Assert.DoesNotContain(typeof(NuGetReader).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .SelectMany(m => m.GetParameters()), p => p.Name!.Contains("token", StringComparison.OrdinalIgnoreCase));
        using var pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(typeof(NuGetReader).Assembly.Location));
        var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
        Assert.DoesNotContain(md.TypeReferences.Select(h => md.GetTypeReference(h)), t => md.GetString(t.Name) == "AuthenticationHeaderValue");
    }
}

/// <summary>A fact that needs strace(1) to deliver a real SIGKILL at a chosen system call; skipped where it is not installed.</summary>
public sealed class StraceFactAttribute : FactAttribute
{
    public StraceFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/strace")) Skip = "needs /usr/bin/strace to kill a real process at its rename";
    }
}

/// <summary>
/// The table-file tests run alone: they take the generator's directory lock (flock) in this process, and a child process
/// another test class forks in parallel holds a copy of an open lock descriptor until it execs, which a later command in a
/// test would see as another run (item 6). The generator itself starts no process (A2).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TableFileCollection
{
    public const string Name = "table files";
}
