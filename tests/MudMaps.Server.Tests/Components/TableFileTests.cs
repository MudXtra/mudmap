using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The table files the generator's one-shot commands write, read back by the server's loader. The same
/// answers as the cycle (round trip); every hostile file of security review F12 refused with the server alive and only
/// that repository affected; F4, F6, F9 and F10; a write killed before its rename (G10) and a full directory (G11)
/// leave the previous files usable; the loader never writes.
/// </summary>
[Collection(TableFileCollection.Name)]
public sealed partial class TableFileTests
{
    private const string CoreRelease = "1111111111111111111111111111111111111111";
    private const string ExtRelease = "3333333333333333333333333333333333333333";

    private static readonly ManifestEntry CoreEntry = new(ComponentManifest.CoreRepo, RepoKind.Library, ["src/Core"], "MIT", ["MudBlazor"]);
    private static readonly ManifestEntry ExtEntry = new("test/Ext", RepoKind.Library, ["src/Ext"], "MIT", ["Test.Ext"]);
    private static readonly ManifestEntry AppEntry = new("test/App", RepoKind.App, [], "MIT", []);
    private static readonly IReadOnlyList<ManifestEntry> Manifest = [CoreEntry, ExtEntry, AppEntry];

    private static readonly string CoreFile = TableFile.RepoFileName(CoreEntry.Repo);
    private static readonly string ExtFile = TableFile.RepoFileName(ExtEntry.Repo);
    private static readonly string CoreVersionFile = TableFile.VersionFileName(CoreEntry.Repo, "1.0.0")!;
    private static readonly string ExtVersionFile = TableFile.VersionFileName(ExtEntry.Repo, "2.0.0")!;

    private const string CoreSource = """
        namespace Core;
        public abstract class CoreBase : Microsoft.AspNetCore.Components.ComponentBase
        {
            /// <summary>The CSS class.</summary>
            [Parameter] public string? Class { get; set; }
        }
        public class CoreButton : CoreBase { [Parameter] public int Size { get; set; } }
        public enum Color { Default, Primary }
        """;

    private const string ExtSource = """
        namespace Ext;
        public class ExtButton : Core.CoreButton { [Parameter] public bool Glow { get; set; } [Parameter] public Core.Color Tone { get; set; } }
        public class ExtList<T> : Core.CoreBase { [Parameter] public T? Selected { get; set; } }
        """;

    private static readonly (string, string)[] CoreFiles = [("src/Core/Core.csproj", TestRepo.Csproj()), ("src/Core/Base.cs", CoreSource), ("LICENSE", TestRepo.MitText)];

    private static readonly (string, string)[] ExtFiles =
    [
        ("src/Ext/Ext.csproj", TestRepo.Csproj(extra: """<ItemGroup><PackageReference Include="MudBlazor" Version="1.0.*" /></ItemGroup>""")),
        ("src/Ext/ExtButton.cs", ExtSource), ("LICENSE", TestRepo.MitText),
    ];

    /// <summary>The table directory, the frozen NuGet map standing in for api.nuget.org, and a fake codeload on 127.0.0.1.</summary>
    private sealed record Rig(string Dir, NuGetMap Map, Generator.Codeload Codeload) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Codeload.DisposeAsync();
    }

    /// <summary>A core and an extension pinning it, each with one stable NuGet release whose archive codeload serves, and an app.</summary>
    private static async Task<Rig> Repos()
    {
        var codeload = (await Generator.Codeload.StartAsync()).Add(CoreEntry.Repo, CoreRelease, CoreFiles).Add(ExtEntry.Repo, ExtRelease, ExtFiles);
        var map = new NuGetMap().With("MudBlazor", CoreEntry.Repo, ("1.0.0", CoreRelease, true)).With("Test.Ext", ExtEntry.Repo, ("2.0.0", ExtRelease, true));
        return new Rig(TestTables.NewFolder("mudmaps-tf-tables-"), map, codeload);
    }

    /// <summary>
    /// The extension publishes another stable release on NuGet: <paramref name="version"/> at <paramref name="commit"/>, its
    /// archive the extension's files with <paramref name="files"/> replacing or adding (the 2.0.0 release stays listed).
    /// </summary>
    private static void NewExtRelease(Rig r, string version, string commit, params (string Path, string Text)[] files)
    {
        var all = ExtFiles.Where(f => files.All(x => x.Path != f.Item1)).Concat(files.Select(f => (f.Path, f.Text))).ToArray();
        r.Codeload.Add(ExtEntry.Repo, commit, all);
        r.Map.With("Test.Ext", ExtEntry.Repo, ("2.0.0", ExtRelease, true), (version, commit, true));
    }

    /// <summary>The extension's button source with one more parameter, <paramref name="name"/>.</summary>
    private static (string, string) ExtButtonWith(string name) =>
        ("src/Ext/ExtButton.cs", ExtSource.Replace("public bool Glow", $"public bool {name} {{ get; set; }} [Parameter] public bool Glow", StringComparison.Ordinal));

    /// <summary>One one-shot command through the test hooks (the frozen map and the fake codeload), its exit code and output.</summary>
    private static Task<(int Code, string Out, string Err)> Run(Rig r, params string[] args) => RunWith(Manifest, r, args);

    private static async Task<(int Code, string Out, string Err)> RunWith(IReadOnlyList<ManifestEntry> manifest, Rig r, string[] args)
    {
        var output = new StringWriter();
        var err = new StringWriter();
        TableGenCommand.NuGetSourceForTests.Value = r.Map;
        TableGenCommand.CodeloadForTests.Value = r.Codeload.Client();
        try
        {
            var code = await TableGenCommand.RunAsync(args, output, err, CancellationToken.None, manifest);
            return (code, output.ToString(), err.ToString());
        }
        finally
        {
            TableGenCommand.NuGetSourceForTests.Value = null;
            TableGenCommand.CodeloadForTests.Value = null;
        }
    }

    private static async Task<int> Command(Rig r, params string[] args)
    {
        var (code, _, err) = await Run(r, args);
        Assert.True(code == 0, $"{string.Join(' ', args)}: {code} {err}");
        return code;
    }

    /// <summary>The one-shot commands in a driver's order: each library's release (core first), the app's release, the index.</summary>
    private static async Task Generate(Rig r)
    {
        foreach (var e in new[] { CoreEntry, ExtEntry, AppEntry }) await Command(r, "table", "--out", r.Dir, "--repo", e.Repo, "--slot", "release");
        await Command(r, "index", "--out", r.Dir);
    }

    private static (TableFileLoader Loader, ComponentTables Tables) Loader(Rig r, TimeProvider? clock = null, string? dir = null, IReadOnlyList<ManifestEntry>? manifest = null)
    {
        var tables = new ComponentTables();
        var loader = new TableFileLoader(Options.Create(new ComponentOptions { Enabled = true, TableDirectory = dir ?? TestTables.Root(r.Dir) }), tables,
            clock ?? TimeProvider.System, NullLogger<TableFileLoader>.Instance)
        {
            Manifest = manifest ?? Manifest,
        };
        return (loader, tables);
    }

    private static readonly (string Tool, string Args)[] Questions =
    [
        ("list_components", "{}"),
        ("list_components", """{"repo":"test/Ext"}"""),
        ("component_api", """{"component":"ExtButton"}"""),
        ("component_api", """{"component":"ExtButton","descriptions":true}"""),
        ("component_api", """{"component":"ExtList"}"""),
        ("component_api", """{"component":"CoreButton","member":"Class","descriptions":true}"""),
        ("component_api", """{"component":"Color"}"""),
    ];

    private static List<string> Answers(IComponentSnapshotSource source)
    {
        var tools = new ComponentTools(source, Options.Create(new ComponentOptions { Enabled = true }));
        return Questions.Select(q => tools.Run(q.Tool, JsonNode.Parse(q.Args)!.AsObject()).Text).ToList();
    }

    [Fact]
    public async Task The_files_answer_as_the_cycle_does()
    {
        await using var r = await Repos();
        await Generate(r);
        var (loader, tables) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Empty(loader.LastRefused);

        // The same map and archives, built in memory by the same service, as one daily run builds them.
        var store = await Generator.BuildAllAsync(new TableStore(), r.Map, r.Codeload, Manifest, clock: TimeProvider.System);
        var memory = new Fixed(Generator.Snapshot(Manifest, store, DateTimeOffset.UtcNow));

        var fromFiles = Answers(tables);
        Assert.Equal(Answers(memory), fromFiles);
        Assert.Contains("ExtButton", fromFiles[2], StringComparison.Ordinal);
        Assert.Contains("Glow", fromFiles[2], StringComparison.Ordinal);
        Assert.Contains("Class", fromFiles[2], StringComparison.Ordinal);
        Assert.Equal(TableState.Ready, tables.Snapshot.Overall);
        // The extension's chain reaches core's own type objects: one load links the tables, as one run does.
        var ext = tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!;
        var core = tables.Snapshot.Repos[CoreEntry.Repo].ReleaseTable!;
        Assert.Equal(("2.0.0", ExtRelease), (ext.Version, ext.Commit));
        Assert.Equal(("1.0.0", CoreRelease), (core.Version, core.Commit));
        Assert.Same(core.Types.Values.Single(t => t.Name == "CoreBase"), ext.Components["ExtButton"].Chain.Single(l => l.Type.Name == "CoreBase").Type);
        Assert.Same(core, ext.Dependencies.Single());
        // The repository file carries no branch slot: the branch is written null (security review F6).
        Assert.Null(JsonNode.Parse(File.ReadAllText(Path.Combine(r.Dir, ExtFile)))!["branch"]);
    }

    [Fact]
    public async Task The_extension_reads_core_from_its_file_and_reports_a_missing_pin_as_a_need()
    {
        await using var r = await Repos();
        string[] Release(ManifestEntry e) => ["table", "--out", r.Dir, "--repo", e.Repo, "--slot", "release"];
        // The extension first: core 1.0.0 has no file yet, so the pin is printed as a need and the table is not Ready.
        var first = await Run(r, Release(ExtEntry));
        Assert.Equal(0, first.Code);
        Assert.Equal($"needs {CoreEntry.Repo} 1.0.0", first.Out.Trim());
        Assert.False(File.Exists(Path.Combine(r.Dir, CoreVersionFile)));
        Assert.NotEqual(TableState.Ready, TableDirectory.LoadAll(TestTables.Open(r.Dir), Manifest).Store.Versions[(ExtEntry.Repo, "2.0.0")].State);
        await Command(r, Release(CoreEntry));
        // Core's table is in its file now: the extension reads it, needs nothing and is Ready.
        var second = await Run(r, Release(ExtEntry));
        Assert.Equal((0, ""), (second.Code, second.Out));
        Assert.Equal(TableState.Ready, TableDirectory.LoadAll(TestTables.Open(r.Dir), Manifest).Store.Versions[(ExtEntry.Repo, "2.0.0")].State);
        Assert.Equal(TableGenCommand.Unknown, (await Run(r, "table", "--out", r.Dir, "--repo", CoreEntry.Repo, "--slot", "version", "--version", "9.9.9")).Code);
        Assert.Equal(TableGenCommand.Unknown, (await Run(r, "table", "--out", r.Dir, "--repo", "evil/Repo", "--slot", "release")).Code);
        Assert.Equal(TableGenCommand.Usage, (await Run(r, "table", "--out", r.Dir, "--repo", CoreEntry.Repo, "--slot", "release", "--token", "x")).Code);
        Assert.Equal(TableGenCommand.Usage, (await Run(r, "table", "--out", r.Dir, "--repo", CoreEntry.Repo, "--slot", "branch")).Code);
    }

    // ---------------- F12: hostile files ----------------

    private static TableFile.Index ReadIndex(Rig r) => TableFile.ReadIndex(File.ReadAllBytes(Path.Combine(r.Dir, TableFile.IndexName)));

    /// <summary>A new index over the directory's files as they are now (hash and size recomputed), one sequence higher.</summary>
    private static void Reindex(Rig r, Func<List<TableFile.IndexEntry>, List<TableFile.IndexEntry>>? edit = null, long? sequence = null, string? build = null,
        DateTimeOffset? at = null)
    {
        var old = ReadIndex(r);
        var when = at ?? DateTimeOffset.UtcNow;
        // Every entry listed as of the new index's time, as the generator lists a repository it read back whole.
        var entries = old.Files.Select(f =>
        {
            var p = Path.Combine(r.Dir, f.Name);
            if (!File.Exists(p) || new FileInfo(p).LinkTarget is not null) return f with { ListedAt = when };
            var b = File.ReadAllBytes(p);
            return new TableFile.IndexEntry(f.Name, TableFile.Sha256(b), b.LongLength, when);
        }).ToList();
        if (edit is not null) entries = edit(entries);
        var node = JsonNode.Parse(TableFile.WriteIndex(new TableFile.Index(TableFile.Schema, TableFileIo.RequireBuildIdentity(), sequence ?? old.Sequence + 1,
            when, entries)))!;
        if (build is not null) node["build"] = build;
        File.WriteAllText(Path.Combine(r.Dir, TableFile.IndexName), node.ToJsonString());
    }

    /// <summary>The extension's release version file: the file that holds its table.</summary>
    private static string Ext(Rig r) => File.ReadAllText(Path.Combine(r.Dir, ExtVersionFile));

    private static void WriteExt(Rig r, string text) => File.WriteAllText(Path.Combine(r.Dir, ExtVersionFile), text);

    public static TheoryData<string> HostileFiles() =>
    [
        "oversized", "nested 33", "nested 100000", "unknown field", "duplicate key", "wrong schema", "hash mismatch", "truncated",
        "string fails Clean", "token in a string", "repository disagrees", "symlink", "entry with no file", "count over its cap",
    ];

    [Theory]
    [MemberData(nameof(HostileFiles))]
    public async Task A_hostile_table_file_is_refused_and_only_its_repository_keeps_its_previous_tables(string kind)
    {
        await using var r = await Repos();
        await Generate(r);
        var (loader, tables) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        var before = tables.Snapshot;
        Assert.Empty(loader.LastRefused);
        var good = Ext(r);
        var reindex = true;
        switch (kind)
        {
            case "oversized":
                WriteExt(r, good + new string(' ', (int)TableFile.MaxTableBytes));
                break;
            case "nested 33":
                WriteExt(r, "{\"x\":" + new string('[', 33) + new string(']', 33) + "," + good[1..]);
                break;
            case "nested 100000":
                WriteExt(r, "{\"problems\":" + new string('[', 100_000) + new string(']', 100_000) + "," + good[1..]);
                break;
            case "unknown field":
                WriteExt(r, "{\"extra\":1," + good[1..]);
                break;
            case "duplicate key":
                WriteExt(r, "{\"repo\":\"test/Ext\"," + good[1..]);
                break;
            case "wrong schema":
                WriteExt(r, good.Replace("\"schema\":1,", "\"schema\":2,", StringComparison.Ordinal));
                break;
            case "hash mismatch":
                // A new index (an unchanged one is not read again at all) that keeps the old hash for the changed file.
                var old = ReadIndex(r).Files.Single(f => f.Name == ExtVersionFile);
                WriteExt(r, good.Replace("\"Glow\"", "\"Gloo\"", StringComparison.Ordinal));
                Reindex(r, e => e.Select(x => x.Name == ExtVersionFile ? old : x).ToList());
                reindex = false;
                break;
            case "truncated":
                WriteExt(r, good[..(good.Length / 2)]);
                break;
            case "string fails Clean":
                WriteExt(r, good.Replace("\"Glow\"", "\"Gl\\u0007ow\"", StringComparison.Ordinal));
                break;
            case "token in a string":
                WriteExt(r, good.Replace("\"Glow\"", "\"ghp_0123456789abcdefghijklmnopqrstuvwxyz\"", StringComparison.Ordinal));
                break;
            case "repository disagrees":
                WriteExt(r, File.ReadAllText(Path.Combine(r.Dir, CoreVersionFile)));
                break;
            case "symlink":
                File.Delete(Path.Combine(r.Dir, ExtVersionFile));
                File.CreateSymbolicLink(Path.Combine(r.Dir, ExtVersionFile), Path.Combine(r.Dir, CoreVersionFile));
                Reindex(r, e => e.Select(x => x.Name == ExtVersionFile ? e.Single(y => y.Name == CoreVersionFile) with { Name = ExtVersionFile } : x).ToList());
                reindex = false;
                break;
            case "entry with no file":
                File.Delete(Path.Combine(r.Dir, ExtVersionFile));
                break;
            case "count over its cap":
                var node = JsonNode.Parse(good)!;
                var problems = node["slot"]!["table"]!["problems"]!.AsArray();
                for (var i = 0; i <= TableFile.MaxList; i++) problems.Add("x");
                WriteExt(r, node.ToJsonString());
                break;
        }
        if (reindex) Reindex(r);

        await loader.LoadAsync(CancellationToken.None);

        Assert.Contains(loader.LastRefused, x => x.Name == ExtVersionFile);
        Assert.DoesNotContain(loader.LastRefused, x => x.Name != ExtFile && x.Name != ExtVersionFile);
        var after = tables.Snapshot;
        // The server is alive and serves; core loaded from the new index; the extension keeps exactly what it had.
        Assert.NotSame(before, after);
        Assert.Same(before.Repos[ExtEntry.Repo].ReleaseTable, after.Repos[ExtEntry.Repo].ReleaseTable);
        Assert.Contains("CoreButton", after.Repos[CoreEntry.Repo].ReleaseTable!.Components.Keys);
        Assert.Equal(Answers(new Fixed(before)), Answers(tables));
    }

    private sealed class Fixed(ComponentsSnapshot s) : IComponentSnapshotSource
    {
        public ComponentsSnapshot Snapshot => s;
    }

    /// <summary>
    /// security review section 4, the F6 correction: only the branch-head comparison went. A repository file with a branch
    /// slot, a table with a branch, and a version file whose table names another repository or version are refused, and
    /// only that repository keeps what it had.
    /// </summary>
    [Theory]
    [InlineData("branch slot in the repository file")]
    [InlineData("branch in a table")]
    [InlineData("table of another version")]
    [InlineData("table of another repository")]
    [InlineData("file of another kind")]
    public async Task A_file_whose_identity_disagrees_with_its_name_and_the_manifest_or_that_carries_a_branch_is_refused(string kind)
    {
        await using var r = await Repos();
        await Generate(r);
        var (loader, tables) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        var before = tables.Snapshot;
        Assert.Empty(loader.LastRefused);
        var name = kind == "branch slot in the repository file" ? ExtFile : ExtVersionFile;
        var node = JsonNode.Parse(File.ReadAllText(Path.Combine(r.Dir, name)))!;
        switch (kind)
        {
            case "branch slot in the repository file":
                node["branch"] = node["release"]!.DeepClone();
                break;
            case "branch in a table":
                node["slot"]!["table"]!["branch"] = "main";
                break;
            case "table of another version":
                node["slot"]!["table"]!["version"] = "2.0.1";
                break;
            case "table of another repository":
                node["slot"]!["table"]!["repo"] = CoreEntry.Repo;
                break;
            case "file of another kind":
                node["kind"] = "repo";
                break;
        }
        File.WriteAllText(Path.Combine(r.Dir, name), node.ToJsonString());
        Reindex(r);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Contains(loader.LastRefused, x => x.Name == name);
        Assert.DoesNotContain(loader.LastRefused, x => x.Name != ExtFile && x.Name != ExtVersionFile);
        Assert.Same(before.Repos[ExtEntry.Repo].ReleaseTable, tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable);
        Assert.Contains("CoreButton", tables.Snapshot.Repos[CoreEntry.Repo].ReleaseTable!.Components.Keys);
    }

    public static TheoryData<string> HostileIndexes() =>
    [
        "sequence roll-back", "same sequence", "a path in a name", "build identity", "time in the future", "not json", "index is a link",
    ];

    [Theory]
    [MemberData(nameof(HostileIndexes))]
    public async Task A_hostile_index_keeps_everything_loaded_before(string kind)
    {
        await using var r = await Repos();
        await Generate(r);
        var (loader, tables) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        var before = tables.Snapshot;
        var seq = loader.Sequence;
        // A changed extension table that must not be loaded through a refused index.
        WriteExt(r, Ext(r).Replace("\"Glow\"", "\"Gloo\"", StringComparison.Ordinal));
        var indexPath = Path.Combine(r.Dir, TableFile.IndexName);
        switch (kind)
        {
            case "sequence roll-back":
                Reindex(r, sequence: seq - 1);
                break;
            case "same sequence":
                Reindex(r, sequence: seq);
                break;
            case "a path in a name":
                Reindex(r, e => [.. e, new TableFile.IndexEntry("../" + CoreVersionFile, new string('0', 64), 1, default)]);
                break;
            case "build identity":
                Reindex(r, build: "0/" + new string('0', 32));
                break;
            case "time in the future":
                Reindex(r, at: DateTimeOffset.UtcNow.AddMinutes(10));
                break;
            case "not json":
                File.WriteAllText(indexPath, "{\"schema\":1,");
                break;
            case "index is a link":
                Reindex(r);
                File.Move(indexPath, indexPath + ".real");
                File.CreateSymbolicLink(indexPath, indexPath + ".real");
                break;
        }

        await loader.LoadAsync(CancellationToken.None);

        Assert.Equal(seq, loader.Sequence);
        Assert.Same(before.Repos[ExtEntry.Repo].ReleaseTable, tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable);
        Assert.Same(before.Repos[CoreEntry.Repo].ReleaseTable, tables.Snapshot.Repos[CoreEntry.Repo].ReleaseTable);
        Assert.Contains("Glow", tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!.Components["ExtButton"].Parameters.Select(p => p.Property.Name));
    }

    [Fact]
    public async Task A_file_for_a_repository_not_in_the_manifest_is_ignored()
    {
        await using var r = await Repos();
        await Generate(r);
        File.Copy(Path.Combine(r.Dir, ExtVersionFile), Path.Combine(r.Dir, "evil.Repo.api.json"));
        Reindex(r, e =>
        {
            var b = File.ReadAllBytes(Path.Combine(r.Dir, "evil.Repo.api.json"));
            return [.. e, new TableFile.IndexEntry("evil.Repo.api.json", TableFile.Sha256(b), b.Length, default)];
        });
        var (loader, tables) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Equal([("evil.Repo.api.json", "not a name computed from the manifest")], loader.LastRefused);
        Assert.Equal([CoreEntry.Repo, ExtEntry.Repo, AppEntry.Repo], tables.Snapshot.Repos.Keys.Order(StringComparer.Ordinal).OrderBy(k => Manifest.ToList().FindIndex(m => m.Repo == k)));
        Assert.NotNull(tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable);
    }

    // ---------------- F9, F10 ----------------

    [Fact]
    public async Task With_no_table_directory_the_server_starts_and_the_tools_say_not_ready()
    {
        await using var r = await Repos();
        foreach (var dir in new[] { "", Path.Combine(r.Dir, "missing") })
        {
            var (loader, tables) = Loader(r, dir: dir);
            await loader.LoadAsync(CancellationToken.None);
            Assert.Same(ComponentsSnapshot.Empty, tables.Snapshot);
            var tools = new ComponentTools(tables, Options.Create(new ComponentOptions { Enabled = true }));
            var a = tools.Run("list_components", new JsonObject());
            Assert.Equal("UNAVAILABLE: the component tables are still being built (loading), and there is no set time for them to be ready.", a.Text);
            Assert.True(a.IsError);
        }
        // An empty directory: no index, the same.
        var (l2, t2) = Loader(r);
        await l2.LoadAsync(CancellationToken.None);
        Assert.Same(ComponentsSnapshot.Empty, t2.Snapshot);
    }

    [Fact]
    public async Task Off_means_nothing_is_read()
    {
        await using var r = await Repos();
        await Generate(r);
        var tables = new ComponentTables();
        var loader = new TableFileLoader(Options.Create(new ComponentOptions { Enabled = false, TableDirectory = TestTables.Root(r.Dir) }), tables, TimeProvider.System,
            NullLogger<TableFileLoader>.Instance)
        {
            Manifest = Manifest,
        };
        await loader.LoadAsync(CancellationToken.None);
        Assert.Same(ComponentsSnapshot.Empty, tables.Snapshot);
        Assert.Equal(0, loader.Sequence);
    }

    [Fact]
    public async Task A_generator_that_stops_ages_its_tables_into_stale()
    {
        await using var r = await Repos();
        await Generate(r);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (loader, tables) = Loader(r, clock);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Equal(0, tables.Snapshot.StaleCount);

        // One daily run missed is not yet stale: 26 hours (F10 at 26 hours, security review).
        clock.Advance(TimeSpan.FromHours(25) + TimeSpan.FromMinutes(50));
        await loader.LoadAsync(CancellationToken.None);
        Assert.Equal(0, tables.Snapshot.StaleCount);
        Assert.Equal(TimeSpan.FromHours(26), TableFileLoader.StaleAfter);

        // Past 26 hours since the last successful NuGet check and the listing: every library's table reads stale (F10).
        clock.Advance(TimeSpan.FromMinutes(20));
        await loader.LoadAsync(CancellationToken.None);
        var snap = tables.Snapshot;
        Assert.Equal(2, snap.StaleCount);
        Assert.Equal(2, snap.FreshnessUnknownCount);
        Assert.True(snap.Repos[ExtEntry.Repo].ReleaseStale);
        Assert.True(snap.Repos[ExtEntry.Repo].ReleaseCheckFailures >= 2);
        Assert.Contains("STALE: the daily NuGet check has not succeeded since ", Answers(tables)[2], StringComparison.Ordinal);
    }

    // ---------------- G10, G11 and the server never writing ----------------

    [Fact]
    public async Task A_table_or_index_write_killed_before_its_rename_leaves_the_previous_files_usable()
    {
        await using var r = await Repos();
        await Generate(r);
        var extBefore = File.ReadAllBytes(Path.Combine(r.Dir, ExtVersionFile));
        var indexBefore = File.ReadAllBytes(Path.Combine(r.Dir, TableFile.IndexName));
        foreach (var name in new[] { ExtVersionFile, TableFile.IndexName })
        {
            Assert.Throws<IOException>(() => TestTables.Open(r.Dir).WriteAtomic(name, Encoding.UTF8.GetBytes("{\"half\":"), TableFile.MaxDirectoryBytes,
                beforeRename: () => throw new IOException("killed")));
        }
        // A real kill also leaves the temporary file behind: it is never a name the index lists or the loader opens.
        File.WriteAllText(Path.Combine(r.Dir, ExtVersionFile + ".tmp-1-0"), "{\"half\":");
        File.WriteAllText(Path.Combine(r.Dir, TableFile.IndexName + ".tmp-1-0"), "{\"half\":");
        Assert.Equal(extBefore, File.ReadAllBytes(Path.Combine(r.Dir, ExtVersionFile)));
        Assert.Equal(indexBefore, File.ReadAllBytes(Path.Combine(r.Dir, TableFile.IndexName)));

        var (loader, tables) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Empty(loader.LastRefused);
        Assert.Contains("ExtButton", tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!.Components.Keys);

        // The next index command removes the leftovers (item 7) and lists the good files again.
        await Command(r, "index", "--out", r.Dir);
        var (l2, t2) = Loader(r);
        await l2.LoadAsync(CancellationToken.None);
        Assert.Empty(l2.LastRefused);
        Assert.DoesNotContain(ReadIndex(r).Files, f => f.Name.Contains(".tmp-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_write_past_the_directory_cap_is_refused_and_the_old_file_stays()
    {
        await using var r = await Repos();
        await Generate(r);
        var before = File.ReadAllBytes(Path.Combine(r.Dir, ExtVersionFile));
        var used = new DirectoryInfo(r.Dir).EnumerateFiles().Sum(f => f.Length);
        var ex = Assert.Throws<TableFileIo.RefusedException>(() => TestTables.Open(r.Dir).WriteAtomic(ExtVersionFile, new byte[before.Length + 1], used));
        Assert.Equal("table directory over its size cap", ex.Message);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(r.Dir, ExtVersionFile)));
        Assert.DoesNotContain(new DirectoryInfo(r.Dir).EnumerateFiles(), f => f.Name.Contains(".tmp-", StringComparison.Ordinal));
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task The_loader_reads_a_read_only_directory_and_changes_nothing_in_it()
    {
        await using var r = await Repos();
        await Generate(r);
        string Listing() => string.Join("\n", new DirectoryInfo(r.Dir).EnumerateFiles().OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => $"{f.Name} {f.Length} {f.LastWriteTimeUtc.Ticks} {TableFile.Sha256(File.ReadAllBytes(f.FullName))}"));
        var before = Listing();
        File.SetUnixFileMode(r.Dir, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        try
        {
            var (loader, tables) = Loader(r);
            await loader.LoadAsync(CancellationToken.None);
            await loader.LoadAsync(CancellationToken.None);
            Assert.Empty(loader.LastRefused);
            Assert.NotNull(tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable);
        }
        finally
        {
            File.SetUnixFileMode(r.Dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Assert.Equal(before, Listing());
    }

    [Fact]
    public async Task A_table_rebuilt_at_the_same_commit_in_a_later_run_gets_a_higher_build_number()
    {
        await using var r = await Repos();
        await Generate(r);
        var first = TableDirectory.LoadAll(TestTables.Open(r.Dir), Manifest).Store.Versions[(CoreEntry.Repo, "1.0.0")].BuildId;
        // A new build at the same commit (codeload served other bytes for it): a new process must not reuse the number.
        r.Codeload.Add(CoreEntry.Repo, CoreRelease, [.. CoreFiles, ("src/Core/Chip.cs", "namespace Core; public class CoreChip : CoreBase { }")]);
        File.Delete(Path.Combine(r.Dir, CoreVersionFile));
        await Command(r, "table", "--out", r.Dir, "--repo", CoreEntry.Repo, "--slot", "release");
        var store = TableDirectory.LoadAll(TestTables.Open(r.Dir), Manifest).Store;
        Assert.True(store.Versions[(CoreEntry.Repo, "1.0.0")].BuildId > first);
    }
}
