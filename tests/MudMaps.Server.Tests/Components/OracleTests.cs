using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit.Abstractions;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// Downloads, verifies and holds the release sources and NuGet packages the oracle and the golden checks compare.
/// Public archives and packages only, fetched without a token; every package is checked against NuGet's SHA-512.
///
/// Each extension is built against the MudBlazor version it pins (design 1.5), so the pinned core versions are
/// fetched and built as well: CodeBeam 9.14.0 pins MudBlazor 9.14.0, Heron 4.1.0 pins MudBlazor 9.0.0. The oracle
/// loads the same assemblies the tables were resolved against, so a wrong pin cannot pass silently.
/// </summary>
public sealed class ReleaseFixture : IAsyncLifetime
{
    public sealed record Release(ManifestEntry Entry, string Tag, string Commit, string Package, string Version, string Project, string Assembly);

    /// <summary>One built release: its table from its own source, its compiled assembly, and the releases it pins.</summary>
    public sealed record Built(Release Release, ComponentTable Table, string Dll, IReadOnlyList<Built> Deps);

    // Tag commits as GitHub reported them (git/ref/tags, 2026-11-26). A moved tag makes the archive's commit check fail loudly.
    public static readonly Release Core = new(Manifest(ComponentManifest.CoreRepo), "v9.14.0", "b8eb95bf45fc34b24714e6d46a8a6bbd3696053e",
        "mudblazor", "9.14.0", "src/MudBlazor", "MudBlazor");
    public static readonly Release Core900 = new(Manifest(ComponentManifest.CoreRepo), "v9.0.0", "2c6bff7ada7c96347089be6049adf434bee7a295",
        "mudblazor", "9.0.0", "src/MudBlazor", "MudBlazor");
    public static readonly Release CodeBeam = new(Manifest("CodeBeamOrg/CodeBeam.MudBlazor.Extensions"), "9.14.0", "f4a1863056e7bd78d45c16fb45ec0c37fd0ef8a2",
        "codebeam.mudblazor.extensions", "9.14.0", "src/CodeBeam.MudBlazor.Extensions", "CodeBeam.MudBlazor.Extensions");
    public static readonly Release Heron = new(Manifest("danheron/Heron.MudCalendar"), "v4.1.0", "437f22900d9239958c63ffd3e60c7586d6982735",
        "heron.mudcalendar", "4.1.0", "Heron.MudCalendar", "Heron.MudCalendar");

    /// <summary>The three releases the acceptance names, by package id.</summary>
    public Dictionary<string, Built> ByPackage { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>NuGet SHA-512 per package@version, verified before the package bytes are used.</summary>
    public Dictionary<string, string> PackageHashes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Built CoreBuilt => ByPackage[Core.Package];

    private readonly Dictionary<string, Built> _coreVersions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _dlls = new(StringComparer.Ordinal);
    private Task<ComponentTable>? _branch;
    private readonly HttpClient _nuget = new() { BaseAddress = new Uri("https://api.nuget.org/"), Timeout = TimeSpan.FromMinutes(2) };
    private string _dir = Directory.CreateTempSubdirectory("mudmaps-oracle-").FullName;

    private static ManifestEntry Manifest(string repo) => ComponentManifest.Default.Single(e => e.Repo == repo);

    /// <summary>The MudBlazor branch table, dev at e8bd7898c, built on first use. Needs MUDMAPS_REPOS_ROOT.</summary>
    public Task<ComponentTable> BranchTable() => _branch ??= BuildBranchAsync();

    private static Task<ComponentTable> BuildBranchAsync()
    {
        var e = Core.Entry;
        var dir = Path.Combine(ManifestTests.ReposRoot, e.Repo);
        var head = WorkingTree.ReadHead(dir)!;
        Assert.True(head.Commit.StartsWith("e8bd7898c", StringComparison.Ordinal),
            $"dev is at {head.Commit}; the golden is for e8bd7898c: point MUDMAPS_REPOS_ROOT at a root built by tools/frozen-repos/build-frozen-root.sh, not the live clones");
        var facts = ProjectFacts.Read(WorkingTree.Files(dir, e.Paths, ParseLimits.Default.MaxFileChars, null), e.Paths,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        return ParseThread.RunAsync(() => TableBuilder.Build(new BuildInput
        {
            Entry = e,
            Source = TableSource.Release,
            // A fixture label: what is read is the frozen checkout at its commit.
            Version = "0.0.0",
            Commit = head.Commit,
            Files = () => WorkingTree.Files(dir, e.Paths, ParseLimits.Default.MaxFileChars, null),
            Facts = facts,
        }, CancellationToken.None), 64);
    }

    private static readonly Release[] CoreVersions = [Core, Core900];

    public async Task InitializeAsync()
    {
        _nuget.DefaultRequestHeaders.UserAgent.ParseAdd("MudMaps-tests/1.0");
        var core914 = await BuildCoreAsync(Core, CancellationToken.None);
        ByPackage[Core.Package] = core914;

        foreach (var ext in new[] { CodeBeam, Heron })
        {
            var archive = await FetchAsync(ext, CancellationToken.None);
            var facts = ProjectFacts.Read(archive.Files, ext.Entry.Paths, Packages());
            var dep = await CoreForAsync(facts.Pins["MudBlazor"]);
            var table = await ParseThread.RunAsync(() => TableBuilder.Build(new BuildInput
            {
                Entry = ext.Entry,
                Source = TableSource.Release,
                Version = ext.Tag,
                Commit = ext.Commit,
                Files = () => archive.Files,
                PreFailures = archive.Failures,
                Facts = facts,
                Dependencies = [(dep.Release.Package, dep.Table)],
            }, CancellationToken.None), 64);
            ByPackage[ext.Package] = new Built(ext, table, await DownloadPackageAsync(ext), [dep]);
        }
    }

    private static HashSet<string> Packages() => ComponentManifest.Default.SelectMany(e => e.Packages).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Builds a MudBlazor release from its archive and package, cached by version.</summary>
    private async Task<Built> BuildCoreAsync(Release core, CancellationToken ct)
    {
        if (_coreVersions.TryGetValue(core.Version, out var cached)) return cached;
        var archive = await FetchAsync(core, ct);
        var facts = ProjectFacts.Read(archive.Files, core.Entry.Paths, Packages());
        var table = await ParseThread.RunAsync(() => TableBuilder.Build(new BuildInput
        {
            Entry = core.Entry,
            Source = TableSource.Release,
            Version = core.Tag,
            Commit = core.Commit,
            Files = () => archive.Files,
            PreFailures = archive.Failures,
            Facts = facts,
        }, ct), 64);
        var built = new Built(core, table, await DownloadPackageAsync(core), []);
        _coreVersions[core.Version] = built;
        return built;
    }

    /// <summary>The built MudBlazor whose version satisfies a pin, built on first use.</summary>
    private Task<Built> CoreForAsync(string pin)
    {
        var release = CoreVersions.OrderByDescending(v => SemVersion.Parse(v.Version)!).FirstOrDefault(v => v.Version == pin || SemVersion.Parse(v.Version)!.Satisfies(pin))
            ?? throw new InvalidOperationException($"No fixture release satisfies the pin MudBlazor {pin}; add the tag and commit to ReleaseFixture.");
        return BuildCoreAsync(release, CancellationToken.None);
    }

    private static async Task<Archive> FetchAsync(Release r, CancellationToken ct)
    {
        var http = new HttpClient(ArchiveFetcher.CreateHandler());
        ArchiveFetcher.Configure(http, ArchiveFetcher.CodeloadBase);
        return await new ArchiveFetcher(http, new ArchiveLimits()).FetchAsync(r.Entry, r.Commit, ct);
    }

    /// <summary>Downloads the package, checks it against NuGet's SHA-512, and extracts the assembly the oracle reads.</summary>
    private async Task<string> DownloadPackageAsync(Release r)
    {
        var key = $"{r.Package}@{r.Version}";
        if (_dlls.TryGetValue(key, out var cachedPath)) return cachedPath;

        // The SHA-512 comes from NuGet's catalog entry for the version, fetched separately from the package bytes.
        using var leaf = JsonDocument.Parse(await _nuget.GetByteArrayAsync($"v3/registration5-semver1/{r.Package}/{r.Version}.json"));
        var catalogUrl = leaf.RootElement.GetProperty("catalogEntry").GetString()!;
        using var catalog = JsonDocument.Parse(await _nuget.GetByteArrayAsync(catalogUrl));
        Assert.Equal("SHA512", catalog.RootElement.GetProperty("packageHashAlgorithm").GetString());
        var expected = catalog.RootElement.GetProperty("packageHash").GetString()!;
        var bytes = await _nuget.GetByteArrayAsync($"v3-flatcontainer/{r.Package}/{r.Version}/{r.Package}.{r.Version}.nupkg");
        var actual = Convert.ToBase64String(SHA512.HashData(bytes));
        Assert.Equal(expected, actual);
        PackageHashes[key] = actual;

        using var zip = new ZipArchive(new MemoryStream(bytes));
        var dll = zip.Entries
            .Where(e => e.FullName.StartsWith("lib/net", StringComparison.Ordinal) && e.Name == r.Assembly + ".dll")
            .OrderByDescending(e => Version.TryParse(e.FullName.Split('/')[1][3..], out var v) ? v : new Version(0, 0))
            .First();
        var path = Path.Combine(_dir, key, dll.Name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        dll.ExtractToFile(path, overwrite: true);
        _dlls[key] = path;
        return path;
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }
}

/// <summary>
/// security review R2-7 and design 1.8: the reflection oracle and the golden checks. The compiler's output, read with
/// MetadataLoadContext (metadata only, never executed, and referenced by this test project only), against the
/// parser's reading of the release source. Needs the network for the public archives and packages.
/// </summary>
[Trait("Category", "Network")]
public sealed class OracleTests(ReleaseFixture fx, ITestOutputHelper output) : IClassFixture<ReleaseFixture>
{
    public static TheoryData<string> Packages() => new("mudblazor", "codebeam.mudblazor.extensions", "heron.mudcalendar");

    /// <summary>Per component (name`arity) the parameters and their declaring class, as the compiled assembly has them.</summary>
    private static Dictionary<string, Dictionary<string, string>> Oracle(ReleaseFixture.Built b)
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var aspnet = Path.GetDirectoryName(typeof(Microsoft.AspNetCore.Components.ComponentBase).Assembly.Location)!;
        var paths = Directory.GetFiles(runtime, "*.dll").Concat(Directory.GetFiles(aspnet, "*.dll"))
            .Concat([b.Dll]).Concat(b.Deps.Select(d => d.Dll))
            .GroupBy(Path.GetFileName, StringComparer.Ordinal).Select(g => g.First()).ToList();
        using var mlc = new MetadataLoadContext(new PathAssemblyResolver(paths), "System.Private.CoreLib");
        var asm = mlc.LoadFromAssemblyPath(b.Dll);
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var t in asm.GetTypes())
        {
            if (!t.IsClass || !t.IsVisible || !ReachesComponentBase(t)) continue;
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var cur = t; cur is not null && cur.Assembly.GetName().Name != "Microsoft.AspNetCore.Components"; cur = cur.BaseType)
            {
                foreach (var p in cur.GetProperties(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (parameters.ContainsKey(p.Name)) continue;
                    if (p.CustomAttributes.Any(a => a.AttributeType.FullName == "Microsoft.AspNetCore.Components.ParameterAttribute"))
                    {
                        parameters[p.Name] = Simple(cur);
                    }
                }
            }
            result[t.Name] = parameters;
        }
        return result;
    }

    private static bool ReachesComponentBase(Type t)
    {
        for (var b = t.BaseType; b is not null; b = b.BaseType)
        {
            if (b.FullName == "Microsoft.AspNetCore.Components.ComponentBase") return true;
        }
        return false;
    }

    private static string Simple(Type t) => t.Name.Contains('`') ? t.Name[..t.Name.IndexOf('`')] : t.Name;

    [Theory]
    [MemberData(nameof(Packages))]
    public void The_parser_agrees_with_the_compiled_package_on_every_components_parameters(string package)
    {
        var b = fx.ByPackage[package];
        var oracle = Oracle(b);
        var parsed = b.Table.Components.Values
            .Where(c => c.Type.Project == b.Release.Project)
            .ToDictionary(c => c.Type.Key, c => c.Parameters.ToDictionary(p => p.Property.Name, p => p.DeclaredBy.Type.Name, StringComparer.Ordinal), StringComparer.Ordinal);

        var disagreements = new List<string>();
        foreach (var name in oracle.Keys.Except(parsed.Keys).Order()) disagreements.Add($"component {name}: in the package, not in the table");
        foreach (var name in parsed.Keys.Except(oracle.Keys).Order()) disagreements.Add($"component {name}: in the table, not in the package");
        foreach (var name in oracle.Keys.Intersect(parsed.Keys).Order())
        {
            var o = oracle[name];
            var p = parsed[name];
            foreach (var m in o.Keys.Except(p.Keys).Order()) disagreements.Add($"{name}.{m}: parameter in the package (declared on {o[m]}), not in the table");
            foreach (var m in p.Keys.Except(o.Keys).Order()) disagreements.Add($"{name}.{m}: parameter in the table (declared on {p[m]}), not in the package");
            foreach (var m in o.Keys.Intersect(p.Keys).Where(m => o[m] != p[m]).Order()) disagreements.Add($"{name}.{m}: declared on {o[m]} in the package, {p[m]} in the table");
        }

        Assert.True(oracle.Count > 0, "the package has components");
        output.WriteLine($"{package} {b.Release.Version}: {oracle.Count} components in the package, {parsed.Count} in the table, {disagreements.Count} disagreements");
        Assert.True(disagreements.Count == 0,
            $"{package} {b.Release.Version}: {oracle.Count} components in the package, {parsed.Count} in the table, {disagreements.Count} disagreements:\n"
            + string.Join('\n', disagreements.Take(200)));
    }

    [Fact]
    public void The_packages_were_verified_by_sha512()
    {
        // MudBlazor 9.14.0 and 9.0.0 (the version Heron 4.1.0 pins), CodeBeam 9.14.0, Heron 4.1.0.
        Assert.Equal(4, fx.PackageHashes.Count);
        output.WriteLine("verified packages: " + string.Join(", ", fx.PackageHashes.Keys.Order()));
        Assert.All(fx.PackageHashes.Values, h => Assert.Equal(88, h.Length));
    }

    [Fact]
    public void Golden_MudDatePicker_has_82_parameters_split_2_22_42_12_4()
    {
        var picker = fx.CoreBuilt.Table.Components["MudDatePicker"];

        Assert.Equal(82, picker.Parameters.Count);
        Assert.Equal(
            [("MudDatePicker", 2), ("MudBaseDatePicker", 22), ("MudPicker<DateTime?>", 42), ("MudFormComponent<DateTime?, string>", 12), ("MudComponentBase", 4)],
            picker.Parameters.GroupBy(p => p.DeclaredBy.Display).Select(g => (g.Key, g.Count())));
        Assert.Equal(["v9.14.0"], picker.Chain.Select(l => l.Version).Distinct());
    }

    [Fact]
    public void Golden_DateFormat_and_TitleDateFormat_are_present_and_Format_is_not_a_MudDatePicker_parameter()
    {
        var core = fx.CoreBuilt.Table;
        var names = core.Components["MudDatePicker"].Parameters.Select(p => p.Property.Name).ToList();

        Assert.Contains("DateFormat", names);
        Assert.Contains("TitleDateFormat", names);
        Assert.DoesNotContain("Format", names);
        // The parameter by that name is declared on MudBaseInput<T>, which MudDatePicker does not inherit from.
        Assert.Contains(core.ByKey("MudBaseInput`1").Single().Properties, p => p.Name == "Format" && p.IsParameter);
        Assert.DoesNotContain(core.Components["MudDatePicker"].Chain, l => l.Type.Name == "MudBaseInput");
    }

    /// <summary>
    /// Design 1.8's 111 is the dev number: at v9.14.0 the release table and the compiled package both have 110,
    /// and dev adds one (the second new parameter is on another component; see the test below).
    /// </summary>
    [Fact]
    [Trait("Category", "InternalRepos")]
    public async Task Golden_MudDataGrid_has_111_parameters_on_the_branch_and_110_at_v9_14_0()
    {
        var branch = await fx.BranchTable();
        output.WriteLine($"MudDataGrid`1: branch {branch.Components["MudDataGrid`1"].Parameters.Count}, v9.14.0 {fx.CoreBuilt.Table.Components["MudDataGrid`1"].Parameters.Count}");
        Assert.Equal(111, branch.Components["MudDataGrid`1"].Parameters.Count);
        Assert.Equal(110, fx.CoreBuilt.Table.Components["MudDataGrid`1"].Parameters.Count);
    }

    /// <summary>The 2 parameters new since v9.14.0 on dev at e8bd7898c (design 1.8). Needs the clones as well.</summary>
    [Fact]
    [Trait("Category", "InternalRepos")]
    public async Task Golden_the_branch_has_exactly_2_parameters_new_since_v9_14_0()
    {
        var branch = await fx.BranchTable();
        var release = fx.CoreBuilt.Table;

        static HashSet<string> Declared(ComponentTable t) =>
            t.Types.Values.SelectMany(ty => ty.Properties.Where(p => p.IsParameter).Select(p => $"{ty.Namespace}.{ty.Key}.{p.Name}")).ToHashSet();
        var added = Declared(branch).Except(Declared(release)).Order().ToList();
        output.WriteLine($"new since v9.14.0 ({added.Count}): " + string.Join(", ", added));

        Assert.True(added.Count == 2, "new since v9.14.0: " + string.Join(", ", added));
    }

    /// <summary>
    /// The frozen root's pins (tools/frozen-repos/pins.txt item 20) hold the commit these goldens are for, and
    /// one pin per repository the component tables cover, so a root built from them reproduces the suite whatever the
    /// live clones have pulled since.
    /// </summary>
    [Fact]
    public void The_frozen_root_pins_hold_the_goldens_commit_and_every_manifest_repository()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "MudMaps.slnx"))) root = root.Parent;
        var pins = File.ReadAllLines(Path.Combine(root!.FullName, "tools", "frozen-repos", "pins.txt"))
            .Where(l => l.Length > 0).Select(l => l.Split(' ')).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
        Assert.StartsWith("e8bd7898c", pins[ComponentManifest.CoreRepo], StringComparison.Ordinal);
        Assert.All(ComponentManifest.Default, e => Assert.Matches("^[0-9a-f]{40}$", pins[e.Repo]));
    }
}
