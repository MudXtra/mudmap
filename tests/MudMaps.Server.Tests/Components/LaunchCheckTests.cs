using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MudMaps.Server.Components;
using Xunit.Abstractions;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The launch check: every component of every library, as the real service builds it, against the
/// compiled package. The tables are the one-shot commands' files under MUDMAPS_TABLE_DIR read back through the server's
/// loader, or, without it, the real <see cref="ComponentTableService"/> run for every library with the frozen NuGet map
/// <c>golden/launch/nuget-map.json</c> standing in for api.nuget.org and the real codeload (: every table is
/// a NuGet release's, built from the commit its nuspec names; no clone, no GitHub API). Packages come from api.nuget.org only, each checked against
/// NuGet's catalog SHA-512, read with MetadataLoadContext, never executed, and referenced by this test project only.
/// The SHA-512 match is a same-origin integrity check against NuGet's catalog; it is not a signature or provenance check
/// (security review LC-3).
/// </summary>
public sealed class LaunchFixture : IAsyncLifetime
{
    /// <summary>One published package and the manifest project its components come from.</summary>
    public sealed record Pkg(string Repo, string Id, string Version, string Project, string Assembly);

    /// <summary>Every package that ships a mapped library project, at the latest stable NuGet version its table is built from.</summary>
    public static readonly Pkg[] Packages =
    [
        new("MudBlazor/MudBlazor", "mudblazor", "9.14.0", "src/MudBlazor", "MudBlazor"),
        new("fgilde/MudBlazor.Extensions", "mudblazor.extensions", "9.14.0", "MudBlazor.Extensions", "MudBlazor.Extensions"),
        new("CodeBeamOrg/CodeBeam.MudBlazor.Extensions", "codebeam.mudblazor.extensions", "9.14.0", "src/CodeBeam.MudBlazor.Extensions", "CodeBeam.MudBlazor.Extensions"),
        new("CodeBeamOrg/CodeBeam.MudBlazor.Extensions", "codebeam.mudblazor.extensions.code", "9.14.0", "src/CodeBeam.MudBlazor.Extensions.Code", "CodeBeam.MudBlazor.Extensions.Code"),
        new("CodeBeamOrg/CodeBeam.MudBlazor.Extensions", "codebeam.mudblazor.extensions.csvmapper", "9.14.0", "src/CodeBeam.MudBlazor.Extensions.CsvMapper", "CodeBeam.MudBlazor.Extensions.CsvMapper"),
        new("CodeBeamOrg/CodeBeam.MudBlazor.Extensions", "codebeam.mudblazor.extensions.qr", "9.14.0", "src/CodeBeam.MudBlazor.Extensions.Qr", "CodeBeam.MudBlazor.Extensions.Qr"),
        new("MudXtra/MudX", "mudx.mudblazor.extension", "9.14.1", "src/MudX", "MudX"),
        new("danheron/Heron.MudCalendar", "heron.mudcalendar", "4.1.0", "Heron.MudCalendar", "Heron.MudCalendar"),
        new("0phois/MudBlazor.StaticInput", "extensions.mudblazor.staticinput", "4.2.0", "src", "MudBlazor.StaticInput"),
        new("CodeBeamOrg/UltimateAuth", "codebeam.ultimateauth.client.blazor", "0.1.4", "src/client/CodeBeam.UltimateAuth.Client.Blazor", "CodeBeam.UltimateAuth.Client.Blazor"),
        // No tag in the repository: before the table was the branch; now it is the release NuGet lists.
        new("fgilde/MudExRichTextEditor", "mudexrichtexteditor", "9.5.7", "MudExRichTextEditor", "MudExRichTextEditor"),
        new("MudXtra/LottiePlayer", "blazor.lottie.player", "1.2.0", "src/Blazor.Lottie.Player", "Blazor.Lottie.Player"),
        // The package names another commit than the GitHub tag; the table is now built from the package's own commit.
        new("MyNihongo/MudBlazor.Markdown", "mudblazor.markdown", "9.12.0", "src/MudBlazor.Markdown", "MudBlazor.Markdown"),
    ];

    /// <summary>Library projects with no published package, and why. The check names them; it does not skip them silently.</summary>
    public static readonly Dictionary<string, string> NotPackaged = new(StringComparer.Ordinal)
    {
    };

    /// <summary>One package's provenance facts, for <see cref="ProvenanceProblems"/>.</summary>
    public sealed record Provenance(string Repo, string Id, string Version, string? NuspecCommit, string? TableCommit, string? TableVersion);

    /// <summary>
    /// security review L-4 after: every table is built from the commit the release's nuspec names, so the
    /// package's nuspec commit is the table's commit and the package version is the table's version, exactly. There is no
    /// accepted pair and no equal-tree record any more; anything else is a disagreement.
    /// </summary>
    public static List<string> ProvenanceProblems(IReadOnlyList<Provenance> packages)
    {
        var problems = new List<string>();
        static string H(string? s) => s is null ? "none" : s[..Math.Min(8, s.Length)];
        foreach (var p in packages)
        {
            if (p.TableCommit is null) { problems.Add($"{p.Id} {p.Version}: no table"); continue; }
            if (p.NuspecCommit is null || !string.Equals(p.NuspecCommit, p.TableCommit, StringComparison.Ordinal))
                problems.Add($"{p.Id} {p.Version}: nuspec commit {H(p.NuspecCommit)} is not the table commit {H(p.TableCommit)}");
            if (!string.Equals(p.Version, p.TableVersion, StringComparison.Ordinal))
                problems.Add($"{p.Id} {p.Version}: the table is for {p.TableVersion ?? "no version"}");
        }
        return problems;
    }

    /// <summary>
    /// The packages outside the mapped repositories that hold base classes of mapped components (security review A2):
    /// package id, version, assembly. Their members are recorded in the server's external-bases data file, generated
    /// from these packages (each matches NuGet's catalog SHA-512) by the launch check.
    /// </summary>
    public static readonly (string Id, string Version, string Assembly)[] ExternalPackages =
    [
        ("auralizeblazor", "3.0.7", "AuralizeBlazor"),
        // fgilde 9.15.0 pins 3.0.8 (nuspec commit 42e13386780fb3156908733aaafe305eca8186df, adds net11.0); the frozen launch map
        // still has fgilde 9.14.x pinning 3.0.7, so both stay recorded (mm-external-pins).
        ("auralizeblazor", "3.0.8", "AuralizeBlazor"),
        // fgilde pins BlazorJS 2.3.0 directly; MudExAudioPlayer : Auralizer : BlazorJsBaseComponent<T> (security review B-1).
        ("blazorjs", "2.3.0", "BlazorJS"),
    ];

    /// <summary>Per external package version, keyed <c>id@version</c>: the assembly per framework, the nuspec (repository, commit, licence) and its own dependency assemblies.</summary>
    public Dictionary<string, (Dictionary<string, string> Assets, string Nuspec, List<string> Deps)> External { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ComponentsSnapshot Snapshot { get; private set; } = ComponentsSnapshot.Empty;
    public ComponentTables Tables { get; } = new();
    public Dictionary<string, string> PackageHashes { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Per package: the main assembly per target framework, the dependency assemblies (nearest first), the nuspec commit,
    /// and dependencies that could not be had.
    /// </summary>
    public Dictionary<string, (Dictionary<string, string> Assets, List<string> Deps, string? Commit, List<string> Missing)> Loaded { get; } = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan CycleTime { get; private set; }

    // security review LC-2: no redirects (a 3xx is a failure), only api.nuget.org, validated ids and versions, capped reads.
    internal const long MaxPackageBytes = 256L * 1024 * 1024;
    internal const int MaxNuspecBytes = 1024 * 1024;
    internal const int MaxJsonBytes = 8 * 1024 * 1024;

    private readonly HttpClient _nuget = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = false })
    {
        MaxResponseContentBufferSize = MaxPackageBytes,
        BaseAddress = new Uri("https://api.nuget.org/"),
        Timeout = TimeSpan.FromMinutes(3),
    };
    private readonly string _dir = Directory.CreateTempSubdirectory("mudmaps-launch-").FullName;
    private readonly Dictionary<string, (Dictionary<string, string> Assets, List<string> All, string Nuspec)> _fetched = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Framework = FrameworkAssemblies();

    public static string MapFile => Path.Combine(AppContext.BaseDirectory, "golden", "launch", "nuget-map.json");

    public async Task InitializeAsync()
    {
        _nuget.DefaultRequestHeaders.UserAgent.ParseAdd("MudMaps-tests/1.0");
        var started = DateTime.UtcNow;
        if (Environment.GetEnvironmentVariable("MUDMAPS_TABLE_DIR") is { Length: > 0 } tableDir)
        {
            // The tables as the generator's one-shot commands wrote them into tableDir, read back through the
            // server's loader. The loader reads no clone.
            var loader = new TableFileLoader(Options.Create(new ComponentOptions { Enabled = true, TableDirectory = tableDir, LoadTimeoutSeconds = 600 }),
                Tables, TimeProvider.System, NullLogger<TableFileLoader>.Instance);
            await loader.LoadAsync(CancellationToken.None);
            if (loader.Sequence == 0 || loader.LastRefused.Count > 0)
                throw new InvalidOperationException($"table files not loaded: {string.Join("; ", loader.LastRefused.Select(r => $"{r.Name}: {r.Reason}"))}");
        }
        else
        {
            // api.nuget.org is not asked for releases: the frozen NuGet map stands in for it. Archives come from codeload.
            var map = NuGetMap.Load(MapFile);
            var store = await Generator.BuildAllAsync(new TableStore(), map, () =>
            {
                var http = new HttpClient(ArchiveFetcher.CreateHandler());
                ArchiveFetcher.Configure(http, ArchiveFetcher.CodeloadBase);
                return new ArchiveFetcher(http, new ArchiveLimits());
            }, ComponentManifest.Default, new TableGenOptions { Enabled = true, FileTimeoutSeconds = 120 }, TimeProvider.System);
            Tables.Publish(Generator.Snapshot(ComponentManifest.Default, store, DateTimeOffset.UtcNow));
        }
        Snapshot = Tables.Snapshot;
        CycleTime = DateTime.UtcNow - started;

        foreach (var p in Packages)
        {
            var (assets, _, nuspec) = await FetchPackageAsync(p.Id, p.Version, p.Assembly);
            if (assets.Count == 0) throw new InvalidOperationException($"{p.Id} {p.Version} has no {p.Assembly}.dll");
            var deps = new List<string>();
            var missing = new List<string>();
            await AddDependenciesAsync(nuspec, deps, missing, p.Id);
            var commit = XDocument.Parse(nuspec).Descendants().FirstOrDefault(e => e.Name.LocalName == "repository")?.Attribute("commit")?.Value;
            Loaded[p.Id] = (assets, deps, commit, missing);
        }
        foreach (var (id, version, assembly) in ExternalPackages)
        {
            var (assets, _, nuspec) = await FetchPackageAsync(id, version, assembly);
            if (assets.Count == 0) throw new InvalidOperationException($"{id} {version} has no {assembly}.dll");
            var externalDeps = new List<string>();
            await AddDependenciesAsync(nuspec, externalDeps, new List<string>(), id);
            External[$"{id}@{version}"] = (assets, nuspec, externalDeps);
        }
    }

    /// <summary>
    /// The dependency closure, breadth first so the nearest version of a package wins (as NuGet resolves it), three
    /// levels deep, skipping what the shared framework already has. Each package must match NuGet's catalog SHA-512.
    /// </summary>
    private async Task AddDependenciesAsync(string rootNuspec, List<string> dlls, List<string> missing, string rootId)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootId };
        var level = new List<string> { rootNuspec };
        for (var depth = 0; depth < 3 && level.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var nuspec in level)
            {
                foreach (var (id, version) in Dependencies(nuspec))
                {
                    if (!seen.Add(id) || Framework.Contains(id) || id.StartsWith("Microsoft.Windows", StringComparison.OrdinalIgnoreCase)
                        || id.StartsWith("Microsoft.Maui", StringComparison.OrdinalIgnoreCase) || id.StartsWith("Microsoft.Web.WebView2", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var (_, all, spec) = await FetchPackageAsync(id, version, null);
                        dlls.AddRange(all);
                        next.Add(spec);
                    }
                    catch (HttpRequestException)
                    {
                        missing.Add($"{id} {version}");
                    }
                }
            }
            level = next;
        }
    }

    /// <summary>The highest .NET dependency group of a nuspec, each range at its lowest version (NuGet's own choice).</summary>
    private static IEnumerable<(string Id, string Version)> Dependencies(string nuspec)
    {
        var doc = XDocument.Parse(nuspec);
        var groups = doc.Descendants().Where(e => e.Name.LocalName == "group").ToList();
        var order = new[] { "net10.0", "net9.0", "net8.0", "net7.0", "net6.0", ".NETStandard2.1", "netstandard2.1", ".NETStandard2.0", "netstandard2.0" };
        var group = order.Select(f => groups.FirstOrDefault(g => string.Equals((string?)g.Attribute("targetFramework"), f, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(g => g is not null);
        var deps = group?.Elements() ?? doc.Descendants().Where(e => e.Name.LocalName == "dependency");
        foreach (var d in deps.Where(e => e.Name.LocalName == "dependency"))
        {
            var id = (string?)d.Attribute("id");
            var range = (string?)d.Attribute("version");
            if (id is null || range is null) continue;
            var low = range.Trim('[', '(', ' ').Split(',')[0].Trim(' ', ']', ')');
            if (low.Length > 0) yield return (id, low);
        }
    }

    private static HashSet<string> FrameworkAssemblies()
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var aspnet = Path.GetDirectoryName(typeof(Microsoft.AspNetCore.Components.ComponentBase).Assembly.Location)!;
        return Directory.GetFiles(runtime, "*.dll").Concat(Directory.GetFiles(aspnet, "*.dll"))
            .Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase)!;
    }

    public static IEnumerable<string> FrameworkPaths()
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var aspnet = Path.GetDirectoryName(typeof(Microsoft.AspNetCore.Components.ComponentBase).Assembly.Location)!;
        return Directory.GetFiles(runtime, "*.dll").Concat(Directory.GetFiles(aspnet, "*.dll"));
    }

    /// <summary>Downloads a package, checks it against NuGet's catalog SHA-512, and extracts one assembly for the highest net TFM.</summary>
    private async Task<(Dictionary<string, string> Assets, List<string> All, string Nuspec)> FetchPackageAsync(string id, string version, string? assembly)
    {
        id = id.ToLowerInvariant();
        version = version.ToLowerInvariant();
        // Ids and versions come from nuspec files: checked before they reach a URL or a temp path (LC-2).
        Assert.True(ValidId(id), $"package id {id} does not follow NuGet's id rules");
        Assert.True(ValidVersion(version), $"package version {version} of {id} does not follow NuGet's version rules");
        var key = $"{id}@{version}";
        // Cached per assembly asked for: a package fetched as a dependency has no main assembly picked.
        var cacheKey = key + "|" + assembly;
        if (_fetched.TryGetValue(cacheKey, out var cached)) return cached;

        JsonDocument leaf;
        try
        {
            leaf = JsonDocument.Parse(await GetCappedAsync($"v3/registration5-semver1/{id}/{version}.json", MaxJsonBytes));
        }
        catch (HttpRequestException)
        {
            leaf = JsonDocument.Parse(await GetCappedAsync($"v3/registration5-gz-semver2/{id}/{version}.json", MaxJsonBytes));
        }
        string expected;
        using (leaf)
        {
            var catalogUrl = leaf.RootElement.GetProperty("catalogEntry").GetString()!;
            Assert.True(IsNuGetUrl(catalogUrl), $"{key}: catalogEntry is not an https://api.nuget.org/ address");
            using var catalog = JsonDocument.Parse(await GetCappedAsync(catalogUrl, MaxJsonBytes));
            Assert.Equal("SHA512", catalog.RootElement.GetProperty("packageHashAlgorithm").GetString());
            expected = catalog.RootElement.GetProperty("packageHash").GetString()!;
        }
        var bytes = await GetCappedAsync($"v3-flatcontainer/{id}/{version}/{id}.{version}.nupkg", MaxPackageBytes);
        var actual = Convert.ToBase64String(SHA512.HashData(bytes));
        Assert.True(expected == actual, $"{key}: SHA-512 does not match NuGet's catalog");
        PackageHashes[key] = actual;

        using var zip = new ZipArchive(new MemoryStream(bytes));
        var nuspecEntry = zip.Entries.First(e => e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase) && !e.FullName.Contains('/'));
        Assert.True(nuspecEntry.Length <= MaxNuspecBytes, $"{key}: nuspec over {MaxNuspecBytes} bytes");
        string nuspec;
        using (var ns = nuspecEntry.Open())
        {
            var buf = new byte[MaxNuspecBytes + 1];
            var read = 0;
            for (int n; read < buf.Length && (n = await ns.ReadAsync(buf.AsMemory(read))) > 0;) read += n;
            Assert.True(read <= MaxNuspecBytes, $"{key}: nuspec over {MaxNuspecBytes} bytes");
            nuspec = new StreamReader(new MemoryStream(buf, 0, read)).ReadToEnd();
        }
        var candidates = zip.Entries
            .Where(e => e.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) && e.FullName.Count(c => c == '/') == 2
                        && e.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                        && (assembly is null || e.Name == assembly + ".dll"))
            .Select(e => (Entry: e, Tfm: e.FullName.Split('/')[1].ToLowerInvariant()))
            .Where(x => TfmRank(x.Tfm) >= 0)
            .ToList();
        var assets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (entry, tfm) in candidates)
        {
            var path = Path.Combine(_dir, key, tfm, entry.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path, overwrite: true);
            if (assembly is not null) assets[tfm] = path;
        }
        // For a dependency: every assembly of the folder NuGet would pick for the net10.0 test host.
        var hostBest = candidates.Where(x => TfmRank(x.Tfm) <= 100).Select(x => TfmRank(x.Tfm)).DefaultIfEmpty(-1).Max();
        var all = candidates.Where(x => TfmRank(x.Tfm) == hostBest).Select(x => Path.Combine(_dir, key, x.Tfm, x.Entry.Name)).ToList();
        var result = (assets, all, nuspec);
        _fetched[cacheKey] = result;
        return result;
    }

    /// <summary>A GET that refuses a redirect and stops past <paramref name="cap"/> bytes.</summary>
    private async Task<byte[]> GetCappedAsync(string url, long cap)
    {
        using var response = await _nuget.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        Assert.False((int)response.StatusCode is >= 300 and < 400, $"{url}: redirect refused ({(int)response.StatusCode})");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } len) Assert.True(len <= cap, $"{url}: over the {cap}-byte cap");
        await using var body = await response.Content.ReadAsStreamAsync();
        var ms = new MemoryStream();
        var buffer = new byte[81920];
        for (int n; (n = await body.ReadAsync(buffer)) > 0;)
        {
            ms.Write(buffer, 0, n);
            Assert.True(ms.Length <= cap, $"{url}: over the {cap}-byte cap");
        }
        return ms.ToArray();
    }

    /// <summary>Only https://api.nuget.org/ (LC-2).</summary>
    internal static bool IsNuGetUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Host == "api.nuget.org" && u.IsDefaultPort
        && string.IsNullOrEmpty(u.UserInfo);

    /// <summary>NuGet's id rules: letters, digits, '.', '_' and '-', at most 100, no leading or trailing dot, no "..".</summary>
    internal static bool ValidId(string id) =>
        id.Length is > 0 and <= 100 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
        && id[0] != '.' && id[^1] != '.' && !id.Contains("..", StringComparison.Ordinal);

    /// <summary>A NuGet (SemVer 2) version: digits, letters, '.', '-' and '+', starting with a digit, at most 64.</summary>
    internal static bool ValidVersion(string v) =>
        v.Length is > 0 and <= 64 && char.IsAsciiDigit(v[0]) && v.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+')
        && !v.Contains("..", StringComparison.Ordinal);

    public static int TfmRank(string tfm) => tfm.ToLowerInvariant() switch
    {
        "net11.0" => 110,
        "net10.0" => 100,
        "net9.0" => 90,
        "net8.0" => 80,
        "net7.0" => 70,
        "net6.0" => 60,
        "net5.0" => 50,
        "netcoreapp3.1" => 31,
        "netstandard2.1" => 21,
        "netstandard2.0" => 20,
        _ => -1,
    };

    public Task DisposeAsync()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }
}

/// <summary>What the compiled package says about one component.</summary>
public sealed record OracleComponent(
    string Key,
    bool IsAbstract,
    IReadOnlyList<string> TypeParams,
    Dictionary<string, (string DeclaredBy, string Type, bool Capture, bool EditorRequired, bool Obsolete)> Parameters,
    Dictionary<string, string> Cascading,
    HashSet<string> Methods,
    string? Unloadable);

/// <summary>
/// The launch check. Each test is re-runnable on any head; run it before launch. Needs the network
/// (codeload archives, api.nuget.org packages); no clone is read.
/// Set MUDMAPS_CHECK_OUT to a directory to get the full per-library reports and the launch list written there.
/// </summary>
[Trait("Category", "LaunchCheck")]
[Trait("Category", "Network")]
[Trait("Category", "InternalRepos")]
public sealed partial class LaunchCheckTests(LaunchFixture fx, ITestOutputHelper output) : IClassFixture<LaunchFixture>
{
    public static TheoryData<string> PackageIds()
    {
        var d = new TheoryData<string>();
        foreach (var p in LaunchFixture.Packages) d.Add(p.Id);
        return d;
    }

    private static readonly Dictionary<string, string> Keywords = new(StringComparer.Ordinal)
    {
        ["String"] = "string", ["Int32"] = "int", ["Int64"] = "long", ["Int16"] = "short", ["Byte"] = "byte", ["SByte"] = "sbyte",
        ["UInt32"] = "uint", ["UInt64"] = "ulong", ["UInt16"] = "ushort", ["Boolean"] = "bool", ["Double"] = "double",
        ["Single"] = "float", ["Decimal"] = "decimal", ["Char"] = "char", ["Object"] = "object", ["Void"] = "void",
    };

    // ---------------- the oracle ----------------

    /// <summary>The package's asset for a framework: that one if the package has it, else the highest it has.</summary>
    internal static string Tfm(LaunchFixture fx, LaunchFixture.Pkg p, string? want)
    {
        var assets = fx.Loaded[p.Id].Assets;
        return want is not null && assets.ContainsKey(want) ? want : assets.Keys.OrderByDescending(LaunchFixture.TfmRank).First();
    }

    internal static Dictionary<string, OracleComponent> Oracle(LaunchFixture fx, LaunchFixture.Pkg p, List<string> notes, string? tfm = null)
    {
        var (assets, deps, _, _) = fx.Loaded[p.Id];
        var dll = assets[Tfm(fx, p, tfm)];
        var paths = new List<string> { dll };
        paths.AddRange(deps);
        paths.AddRange(LaunchFixture.FrameworkPaths());
        // First assembly of each name wins: the package itself, then its own dependencies, then the shared framework.
        var unique = paths.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        using var mlc = new MetadataLoadContext(new PathAssemblyResolver(unique), "System.Private.CoreLib");
        var asm = mlc.LoadFromAssemblyPath(dll);
        Type[] types;
        try
        {
            types = asm.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            types = e.Types.Where(t => t is not null).ToArray()!;
            notes.Add($"note: {e.LoaderExceptions.Length} types of {p.Assembly} could not be loaded");
        }

        var result = new Dictionary<string, OracleComponent>(StringComparer.Ordinal);
        foreach (var t in types)
        {
            bool visible;
            try { visible = t.IsClass && t.IsVisible && !(t.IsAbstract && t.IsSealed); }
            catch (FileNotFoundException) { continue; }
            if (!visible || t.Name.StartsWith('<')) continue;
            string? chainProblem = null;
            var isComponent = false;
            try
            {
                for (var b = t.BaseType; b is not null; b = b.BaseType)
                {
                    if (b.FullName == "Microsoft.AspNetCore.Components.ComponentBase") { isComponent = true; break; }
                }
            }
            catch (FileNotFoundException e)
            {
                chainProblem = "base class in an assembly not loaded: " + MissingName(e);
            }
            if (!isComponent && chainProblem is null) continue;
            var key = t.Name;
            if (chainProblem is not null)
            {
                result[key] = new OracleComponent(key, t.IsAbstract, [], [], [], [], chainProblem);
                continue;
            }

            var parameters = new Dictionary<string, (string, string, bool, bool, bool)>(StringComparer.Ordinal);
            var cascading = new Dictionary<string, string>(StringComparer.Ordinal);
            var methods = new HashSet<string>(StringComparer.Ordinal);
            for (var cur = t; cur is not null && cur.Assembly.GetName().Name != "Microsoft.AspNetCore.Components"; cur = cur.BaseType)
            {
                var declared = Simple(cur);
                foreach (var prop in cur.GetProperties(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    var attrs = prop.CustomAttributes.ToList();
                    var param = attrs.FirstOrDefault(a => a.AttributeType.FullName == "Microsoft.AspNetCore.Components.ParameterAttribute");
                    var casc = attrs.Any(a => a.AttributeType.FullName == "Microsoft.AspNetCore.Components.CascadingParameterAttribute"
                                              || a.AttributeType.FullName == "Microsoft.AspNetCore.Components.SupplyParameterFromQueryAttribute"
                                              || a.AttributeType.FullName == "Microsoft.AspNetCore.Components.SupplyParameterFromFormAttribute");
                    if (param is not null && !parameters.ContainsKey(prop.Name))
                    {
                        var capture = param.NamedArguments.Any(n => n.MemberName == "CaptureUnmatchedValues" && n.TypedValue.Value is true);
                        var required = attrs.Any(a => a.AttributeType.FullName == "Microsoft.AspNetCore.Components.EditorRequiredAttribute");
                        var obsolete = attrs.Any(a => a.AttributeType.FullName == "System.ObsoleteAttribute");
                        string type;
                        try { type = Render(prop.PropertyType); }
                        catch (FileNotFoundException e) { type = "unloadable:" + MissingName(e); }
                        parameters[prop.Name] = (declared, type, capture, required, obsolete);
                    }
                    else if (casc && param is null && !cascading.ContainsKey(prop.Name))
                    {
                        cascading[prop.Name] = declared;
                    }
                }
                if (cur.Assembly == asm)
                {
                    foreach (var m in cur.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public))
                    {
                        if (m.IsSpecialName || Lifecycle.Contains(m.Name) || m.Name.Contains('<') || m.Name.Contains('.')) continue;
                        methods.Add($"{declared}.{m.Name}/{m.GetParameters().Length}");
                    }
                }
                Type? next;
                try { next = cur.BaseType; }
                catch (FileNotFoundException) { break; }
                if (next is null) break;
            }
            var typeParams = t.IsGenericTypeDefinition ? t.GetGenericArguments().Select(a => a.Name).ToList() : [];
            if (t.IsNested && t.DeclaringType is { IsGenericType: true } outer) typeParams = typeParams.Skip(outer.GetGenericArguments().Length).ToList();
            result[key] = new OracleComponent(key, t.IsAbstract, typeParams, parameters, cascading, methods, null);
        }
        return result;
    }

    private static readonly HashSet<string> Lifecycle = new(StringComparer.Ordinal)
    {
        "OnInitialized", "OnInitializedAsync", "OnParametersSet", "OnParametersSetAsync", "OnAfterRender",
        "OnAfterRenderAsync", "SetParametersAsync", "BuildRenderTree", "ShouldRender", "StateHasChanged",
        "Dispose", "DisposeAsync", "DisposeAsyncCore", "ToString", "Equals", "GetHashCode", "Attach",
        "HandleEventAsync", "OnAfterRenderCoreAsync", "InvokeAsync", "GetType",
    };

    private static string MissingName(FileNotFoundException e) =>
        Regex.Match(e.Message, @"'([^',]+)").Groups[1].Value is { Length: > 0 } n ? n : "unknown";

    private static string Simple(Type t) => t.Name.Contains('`') ? t.Name[..t.Name.IndexOf('`')] : t.Name;

    /// <summary>A type as C# would write it, without namespaces and without nullable-reference annotations.</summary>
    internal static string Render(Type t)
    {
        if (t.IsGenericParameter) return t.Name;
        if (t.IsByRef) return Render(t.GetElementType()!);
        if (t.IsArray) return Render(t.GetElementType()!) + "[" + new string(',', t.GetArrayRank() - 1) + "]";
        if (t.IsGenericType)
        {
            var args = t.GetGenericArguments();
            var def = t.GetGenericTypeDefinition().FullName;
            if (def == "System.Nullable`1") return Render(args[0]) + "?";
            if (def is not null && def.StartsWith("System.ValueTuple`", StringComparison.Ordinal)) return "(" + string.Join(",", args.Select(Render)) + ")";
            var own = t.IsNested && t.DeclaringType is { IsGenericType: true } o ? args.Skip(o.GetGenericArguments().Length).ToArray() : args;
            return own.Length == 0 ? Simple(t) : Simple(t) + "<" + string.Join(",", own.Select(Render)) + ">";
        }
        return Keywords.TryGetValue(t.Name, out var k) && t.Namespace == "System" ? k : t.Name;
    }

    /// <summary>The table's type text in the same form: no namespaces, no <c>global::</c>, no <c>?</c> on anything but a value type the compiler would wrap.</summary>
    internal static string Normalize(string text)
    {
        var s = text.Replace("global::", "", StringComparison.Ordinal);
        // Tuple element names are not part of the type: (double X, double Y) is (double,double).
        s = Regex.Replace(s, @"([\w>\]?)])\s+[A-Za-z_]\w*(?=\s*[,)])", "$1");
        s = Regex.Replace(s, @"\s+", "");
        s = Regex.Replace(s, @"\b(?:[A-Za-z_][A-Za-z0-9_]*\.)+([A-Za-z_][A-Za-z0-9_]*)", "$1");
        s = Regex.Replace(s, @"\b(String|Int32|Int64|Int16|Boolean|Double|Single|Decimal|Char|Object|Byte)\b", m => Keywords[m.Value]);
        return s;
    }

    /// <summary>Both sides with every <c>?</c> removed: nullability is compared only for value types, below.</summary>
    private static string NoNull(string s) => s.Replace("?", "", StringComparison.Ordinal);

    // ---------------- the comparison ----------------

    internal sealed record Comparison(LaunchFixture.Pkg Pkg, ComponentTable? Table, int PackageCount, int TableCount, List<string> Disagreements,
        List<string> Notes, Dictionary<string, OracleComponent> Oracle);

    internal static Comparison Compare(LaunchFixture fx, LaunchFixture.Pkg p)
    {
        var notes = new List<string>();
        var d = new List<string>();
        var r = fx.Snapshot.Repos[p.Repo];
        // The package proves the release; every table is a release's.
        var table = r.ReleaseTable;
        var (_, _, commit, missing) = fx.Loaded[p.Id];
        var tfm = Tfm(fx, p, table?.TargetFramework);
        var oracle = Oracle(fx, p, notes, tfm);
        if (table is null)
        {
            d.Add($"no table: {p.Repo} has no release table ({r.ReleaseProblem ?? "no reason given"})");
            return new Comparison(p, null, oracle.Count, 0, d, notes, oracle);
        }
        notes.Add($"table: {p.Repo} {table.Version} @{table.Commit[..8]} state={table.State} (release)");
        notes.Add($"package: {p.Id} {p.Version}, nuspec commit {commit?[..Math.Min(8, commit.Length)] ?? "none"}; compared with its {tfm} asset (the table reads {table.TargetFramework ?? "no framework"})");
        if (commit is null || !string.Equals(commit, table.Commit, StringComparison.Ordinal))
            d.Add($"nuspec commit: the package names {commit?[..Math.Min(8, commit.Length)] ?? "none"}, the table is built from {table.Commit[..8]}");
        if (!string.Equals(table.Version, p.Version, StringComparison.Ordinal))
            d.Add($"version: the package is {p.Version}, the table is for {table.Version}");
        if (table.State != TableState.Ready) d.Add($"table state {table.State}: {string.Join("; ", table.Problems)}");
        foreach (var m in missing) notes.Add($"dependency not available for the metadata read: {m}");

        var parsed = table.Components.Values.Where(c => c.Type.Project == p.Project).ToDictionary(c => c.Type.Key, StringComparer.Ordinal);
        var unresolved = table.Unresolved.Where(u => u.Type.Project == p.Project).ToDictionary(u => u.Type.Key, StringComparer.Ordinal);

        foreach (var name in oracle.Keys.Except(parsed.Keys).Order())
        {
            var o = oracle[name];
            var why = unresolved.TryGetValue(name, out var u)
                ? $"the table has it as an unresolved class (base {u.MissingBase}), so it does not answer as a component"
                : "the table does not have it";
            d.Add($"component {name}: in the package{(o.Unloadable is null ? "" : $" ({o.Unloadable})")}, not a component in the table: {why}");
        }
        foreach (var name in parsed.Keys.Except(oracle.Keys).Order()) d.Add($"component {name}: in the table, not a component in the package");
        // A name the two sides key differently (generic arity): what the table's entry answers against the real component.
        static string Bare(string k) => k.Contains('`') ? k[..k.IndexOf('`')] : k;
        foreach (var tk in parsed.Keys.Except(oracle.Keys).Order())
        {
            if (oracle.Keys.Except(parsed.Keys).FirstOrDefault(ok => Bare(ok) == Bare(tk)) is not { } okey) continue;
            var have = parsed[tk].Parameters.Select(x => x.Property.Name).ToHashSet(StringComparer.Ordinal);
            var real = oracle[okey].Parameters.Keys.ToHashSet(StringComparer.Ordinal);
            var lost = real.Except(have).Order().ToList();
            var extra = have.Except(real).Order().ToList();
            d.Add($"component {tk} answers for {okey}: {real.Count} parameters in the package, {have.Count} in the table's entry; "
                  + $"missing [{string.Join(", ", lost)}]{(extra.Count > 0 ? $", extra [{string.Join(", ", extra)}]" : "")}");
        }

        int nParams = 0, nCasc = 0, nMethods = 0;
        foreach (var name in oracle.Keys.Intersect(parsed.Keys).Order())
        {
            var o = oracle[name];
            var c = parsed[name];
            nParams += o.Parameters.Count;
            nCasc += o.Cascading.Count;
            nMethods += o.Methods.Count;
            if (o.Unloadable is not null)
            {
                d.Add($"{name}: in both, but the package's base chain could not be read ({o.Unloadable}); its members are unchecked");
                continue;
            }
            if (o.IsAbstract != c.Type.IsAbstract) d.Add($"{name}: abstract {o.IsAbstract} in the package, {c.Type.IsAbstract} in the table");
            var tp = c.Type.TypeParams.Select(x => x.Name).ToList();
            if (!o.TypeParams.SequenceEqual(tp)) d.Add($"{name}: type parameters <{string.Join(",", o.TypeParams)}> in the package, <{string.Join(",", tp)}> in the table");

            var tableParams = c.Parameters.ToDictionary(x => x.Property.Name, StringComparer.Ordinal);
            foreach (var m in o.Parameters.Keys.Except(tableParams.Keys).Order()) d.Add($"{name}.{m}: parameter in the package (declared on {o.Parameters[m].DeclaredBy}), not in the table");
            foreach (var m in tableParams.Keys.Except(o.Parameters.Keys).Order()) d.Add($"{name}.{m}: parameter in the table (declared on {tableParams[m].DeclaredBy.Type.Name}), not in the package");
            foreach (var m in o.Parameters.Keys.Intersect(tableParams.Keys).Order())
            {
                var op = o.Parameters[m];
                var tpm = tableParams[m];
                if (op.DeclaredBy != tpm.DeclaredBy.Type.Name) d.Add($"{name}.{m}: declared on {op.DeclaredBy} in the package, {tpm.DeclaredBy.Type.Name} in the table");
                if (op.Type.StartsWith("unloadable:", StringComparison.Ordinal)) notes.Add($"{name}.{m}: type not checked ({op.Type})");
                else
                {
                    var tt = Normalize(tpm.Type);
                    if (NoNull(op.Type) != NoNull(tt)) d.Add($"{name}.{m}: type {op.Type} in the package, {tpm.Type} in the table");
                    else if (op.Type.EndsWith('?') != tt.EndsWith('?') && op.Type.EndsWith('?')) d.Add($"{name}.{m}: type {op.Type} (nullable value type) in the package, {tpm.Type} in the table");
                }
                if (op.Capture != tpm.Property.CaptureUnmatched) d.Add($"{name}.{m}: CaptureUnmatchedValues {op.Capture} in the package, {tpm.Property.CaptureUnmatched} in the table");
                if (op.EditorRequired != tpm.Property.EditorRequired) d.Add($"{name}.{m}: EditorRequired {op.EditorRequired} in the package, {tpm.Property.EditorRequired} in the table");
                if (op.Obsolete != (tpm.Property.Obsolete is not null)) d.Add($"{name}.{m}: obsolete {op.Obsolete} in the package, {tpm.Property.Obsolete is not null} in the table");
            }

            // Cascading-only properties: what the answer shows as cascading.
            var tableCasc = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var link in c.Chain)
                foreach (var prop in link.Type.Properties.Where(x => x.IsCascading && !x.IsParameter && !x.IsStatic))
                    tableCasc.TryAdd(prop.Name, link.Type.Name);
            foreach (var m in o.Cascading.Keys.Except(tableCasc.Keys).Order()) d.Add($"{name}.{m}: cascading in the package (declared on {o.Cascading[m]}), not in the table");
            foreach (var m in tableCasc.Keys.Except(o.Cascading.Keys).Order()) d.Add($"{name}.{m}: cascading in the table (declared on {tableCasc[m]}), not in the package");

            // Public instance methods declared in this package's classes of the chain, by declaring class, name and arity.
            var tableMethods = new HashSet<string>(StringComparer.Ordinal);
            foreach (var link in c.Chain.Where(l => l.Repo == p.Repo && l.Type.Project == p.Project))
                foreach (var meth in link.Type.Methods.Where(x => !x.IsStatic))
                    tableMethods.Add($"{link.Type.Name}.{meth.Name}/{Arity(meth.Signature)}");
            foreach (var m in o.Methods.Except(tableMethods).Order()) d.Add($"{name}: method {m} in the package, not in the table");
            foreach (var m in tableMethods.Except(o.Methods).Order()) d.Add($"{name}: method {m} in the table, not in the package");
        }

        notes.Add($"compared: {oracle.Keys.Intersect(parsed.Keys).Count()} components in both, {nParams} parameters (name, declaring class, type, CaptureUnmatchedValues, EditorRequired, obsolete), {nCasc} cascading-only properties, {nMethods} public instance methods");
        // Framework conditions (security review FC-4). The table reads one framework build. A parameter the other builds of the
        // package lack, or have only there, must carry a condition phrase, and the phrase must name exactly the builds that
        // have it. The phrase is read back here by its own parser, not the server's, so the check cannot agree with itself.
        var builds = fx.Loaded[p.Id].Assets.Keys.OrderByDescending(LaunchFixture.TfmRank).ToList();
        var perBuild = builds.ToDictionary(b => b, b => b == tfm ? oracle : Oracle(fx, p, [], b), StringComparer.OrdinalIgnoreCase);
        var conditioned = 0;
        var comparedMethods = 0;
        foreach (var name in oracle.Keys.Intersect(parsed.Keys).Order())
        {
            foreach (var other in builds.Where(b => !perBuild[b].ContainsKey(name)))
                d.Add($"{name}: framework-conditional: a component in the {tfm} build, not in the {other} build; the answer does not say so");
            var tableParams = parsed[name].Parameters.ToDictionary(x => x.Property.Name, StringComparer.Ordinal);
            var all = builds.SelectMany(b => perBuild[b].TryGetValue(name, out var oc) ? oc.Parameters.Keys : Enumerable.Empty<string>()).ToHashSet(StringComparer.Ordinal);
            foreach (var m in all.Order(StringComparer.Ordinal))
            {
                var present = builds.Where(b => perBuild[b].TryGetValue(name, out var oc) && oc.Parameters.ContainsKey(m)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var phrase = tableParams.TryGetValue(m, out var tpm) ? tpm.Property.Framework : null;
                if (phrase is not null) conditioned++;
                if (!tableParams.ContainsKey(m))
                {
                    if (!present.Contains(tfm))
                        d.Add($"{name}.{m}: framework-conditional: a parameter in the {string.Join(", ", present.Order())} build, not in the {tfm} build the table reads; the answer does not have it");
                    continue;
                }
                if (phrase is null)
                {
                    foreach (var other in builds.Where(b => !present.Contains(b)))
                        d.Add($"{name}.{m}: framework-conditional: a parameter in the {tfm} build, not in the {other} build; the answer does not say so");
                    continue;
                }
                if (ImpliedBuilds(phrase, builds) is not { } implied)
                {
                    d.Add($"{name}.{m}: framework condition \"{phrase}\" names no exact set of builds; the package has it in {string.Join(", ", present.Order())}");
                    continue;
                }
                if (!implied.SetEquals(present))
                    d.Add($"{name}.{m}: framework condition \"{phrase}\" implies {string.Join(", ", implied.Order())}; the package has it in {string.Join(", ", present.Order())}");
            }
            // Public instance methods, by name and arity, across every build (security review R-3): the answer gives methods no
            // phrase, so one missing from any build fails here.
            static string MethodKey(string m) => m[(m.IndexOf('.') + 1)..];
            var methodsIn = builds.ToDictionary(b => b, b => perBuild[b].TryGetValue(name, out var oc) ? oc.Methods.Select(MethodKey).ToHashSet(StringComparer.Ordinal) : null,
                StringComparer.OrdinalIgnoreCase);
            d.AddRange(MethodDisagreements(name, tfm, builds, methodsIn));
            comparedMethods += methodsIn[tfm]!.Count;
        }
        notes.Add($"compared: framework builds {string.Join(", ", builds)}; {conditioned} parameters carry a framework condition; {comparedMethods} public instance methods compared across the builds");

        // Enum values: every public enum of the package against the table's enums of the project.
        var enums = OracleEnums(fx, p, tfm);
        var tableEnums = table.Types.Values.Where(t => t.IsEnum && t.IsPublic && t.Project == p.Project).GroupBy(t => t.Key).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var e in enums.Keys.Except(tableEnums.Keys).Order()) d.Add($"enum {e}: in the package, not in the table");
        foreach (var e in tableEnums.Keys.Except(enums.Keys).Order()) d.Add($"enum {e}: in the table, not in the package");
        notes.Add($"compared: {enums.Count} public enums in the package, {tableEnums.Count} in the table");
        foreach (var e in enums.Keys.Intersect(tableEnums.Keys).Order())
        {
            if (!enums[e].SequenceEqual(tableEnums[e].EnumMembers))
                d.Add($"enum {e}: values [{string.Join(",", enums[e])}] in the package, [{string.Join(",", tableEnums[e].EnumMembers)}] in the table");
        }
        return new Comparison(p, table, oracle.Count, parsed.Count, d, notes, oracle);
    }

    /// <summary>
    /// The FC-4 method comparison (security review R-3): the public instance methods of one component, by name and arity, in
    /// each framework build (null where the build has no such component), against the build <paramref name="tfm"/> the
    /// table reads. The answer gives methods no phrase, so a method missing from any build is a disagreement.
    /// </summary>
    internal static List<string> MethodDisagreements(string name, string tfm, IReadOnlyList<string> builds, IReadOnlyDictionary<string, HashSet<string>?> methodsIn)
    {
        var d = new List<string>();
        HashSet<string> In(string b) => methodsIn[b] ?? [];
        foreach (var meth in In(tfm).Order(StringComparer.Ordinal))
            foreach (var other in builds.Where(b => methodsIn[b] is not null && !In(b).Contains(meth)))
                d.Add($"{name}.{meth}: framework-conditional: a method in the {tfm} build, not in the {other} build; the answer does not say so");
        foreach (var meth in builds.Where(b => b != tfm).SelectMany(In).Distinct().Where(x => !In(tfm).Contains(x)).Order(StringComparer.Ordinal))
            d.Add($"{name}.{meth}: framework-conditional: a method in the {string.Join(", ", builds.Where(b => In(b).Contains(meth)).Order())} build, not in the {tfm} build the table reads; the answer does not have it");
        return d;
    }

    /// <summary>
    /// The package builds a framework phrase names, read from the phrase's fixed wording (FC-1); null for the fixed
    /// "some builds" phrase or anything else, which names no exact set.
    /// </summary>
    internal static HashSet<string>? ImpliedBuilds(string phrase, IEnumerable<string> builds)
    {
        static int? Net(string tfm) => Regex.Match(tfm, @"^net(\d{1,2})\.0$") is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;
        Func<int, bool>? keep = null;
        if (Regex.Match(phrase, @"^net(\d{1,2})\.0 and later, before net(\d{1,2})\.0$") is { Success: true } r)
        {
            var (lo, up) = (int.Parse(r.Groups[1].Value), int.Parse(r.Groups[2].Value));
            keep = n => n >= lo && n < up;
        }
        else if (Regex.Match(phrase, @"^net(\d{1,2})\.0 and later$") is { Success: true } a) { var lo = int.Parse(a.Groups[1].Value); keep = n => n >= lo; }
        else if (Regex.Match(phrase, @"^before net(\d{1,2})\.0$") is { Success: true } b) { var up = int.Parse(b.Groups[1].Value); keep = n => n < up; }
        else if (Regex.Match(phrase, @"^net(\d{1,2})\.0 only$") is { Success: true } o) { var only = int.Parse(o.Groups[1].Value); keep = n => n == only; }
        if (keep is null) return null;
        return builds.Where(t => Net(t) is { } n && keep(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The number of parameters in a signature as written: top-level commas inside the outermost parentheses.</summary>
    internal static int Arity(string signature)
    {
        var open = signature.LastIndexOf('(');
        // The parameter list is the last balanced (...) in the signature.
        var depth = 0;
        var start = -1;
        for (var i = signature.Length - 1; i >= 0; i--)
        {
            if (signature[i] == ')') { if (depth++ == 0) { } }
            else if (signature[i] == '(' && --depth == 0) { start = i; break; }
        }
        if (start < 0) start = open;
        if (start < 0) return 0;
        var body = signature[(start + 1)..signature.LastIndexOf(')')].Trim();
        if (body.Length == 0) return 0;
        var count = 1;
        var level = 0;
        foreach (var ch in body)
        {
            if (ch is '<' or '(' or '[' or '{') level++;
            else if (ch is '>' or ')' or ']' or '}') level--;
            else if (ch == ',' && level == 0) count++;
        }
        return count;
    }

    private static Dictionary<string, List<string>> OracleEnums(LaunchFixture fx, LaunchFixture.Pkg p, string tfm)
    {
        var dll = fx.Loaded[p.Id].Assets[Tfm(fx, p, tfm)];
        var paths = new List<string> { dll };
        paths.AddRange(LaunchFixture.FrameworkPaths());
        using var mlc = new MetadataLoadContext(new PathAssemblyResolver(paths.GroupBy(Path.GetFileName).Select(g => g.First())), "System.Private.CoreLib");
        var asm = mlc.LoadFromAssemblyPath(dll);
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        Type[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t is not null).ToArray()!; }
        foreach (var t in types)
        {
            bool isEnum;
            try { isEnum = t.IsEnum && t.IsVisible; }
            catch (FileNotFoundException) { continue; }
            if (!isEnum) continue;
            // Declaration order, as the table records it.
            var fields = t.GetFields(BindingFlags.Public | BindingFlags.Static).OrderBy(f => f.MetadataToken).Select(f => f.Name).ToList();
            result[t.Name] = fields;
        }
        return result;
    }

    // ---------------- tests ----------------

    private static void Write(string name, IEnumerable<string> lines)
    {
        if (Environment.GetEnvironmentVariable("MUDMAPS_CHECK_OUT") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        File.WriteAllLines(Path.Combine(dir, name), lines);
    }

    [LaunchTheory]
    [MemberData(nameof(PackageIds))]
    public void Every_component_of_the_package_agrees_with_the_table_in_both_directions(string id)
    {
        var p = LaunchFixture.Packages.Single(x => x.Id == id);
        var cmp = Compare(fx, p);
        var head = $"{p.Repo} [{p.Project}] {p.Id} {p.Version}: {cmp.PackageCount} components in the package, {cmp.TableCount} in the table, {cmp.Disagreements.Count} disagreements";
        output.WriteLine(head);
        foreach (var n in cmp.Notes) output.WriteLine("  " + n);
        foreach (var x in cmp.Disagreements) output.WriteLine("  - " + x);
        Write($"compare-{p.Id}.txt", [head, .. cmp.Notes.Select(n => "  " + n), .. cmp.Disagreements.Select(x => "  - " + x)]);
        Assert.True(cmp.PackageCount > 0, "the package has components");
        Assert.True(cmp.Disagreements.Count == 0, head + "\n" + string.Join('\n', cmp.Disagreements.Take(300)));
    }

    [LaunchFact]
    public void Every_library_project_has_a_package_or_is_named_with_its_reason()
    {
        var lines = new List<string>();
        var uncovered = new List<string>();
        foreach (var e in ComponentManifest.Default.Where(e => e.Kind == RepoKind.Library))
        {
            foreach (var path in e.Paths)
            {
                var pkg = LaunchFixture.Packages.FirstOrDefault(p => p.Repo == e.Repo && p.Project == path);
                var r = fx.Snapshot.Repos[e.Repo];
                var count = r.ReleaseTable?.Components.Values.Count(c => c.Type.Project == path) ?? 0;
                if (pkg is not null) lines.Add($"{e.Repo} [{path}]: {count} components, package {pkg.Id} {pkg.Version}");
                else if (LaunchFixture.NotPackaged.TryGetValue($"{e.Repo}|{path}", out var why)) lines.Add($"{e.Repo} [{path}]: {count} components, NOT COMPARED: {why}");
                else uncovered.Add($"{e.Repo} [{path}]");
            }
        }
        foreach (var l in lines) output.WriteLine(l);
        Write("coverage.txt", lines);
        Assert.True(uncovered.Count == 0, "library projects with neither a package nor a stated reason: " + string.Join(", ", uncovered));
        Assert.Equal(TableState.Ready, fx.Snapshot.Repos["MudBlazor/MudBlazor"].ReleaseTable!.State);
    }

    [LaunchFact]
    public void The_packages_match_NuGets_catalog_sha512_and_name_the_commit_the_table_is_built_from()
    {
        var lines = fx.PackageHashes.Keys.Order().Select(k => $"{k} sha512 {fx.PackageHashes[k][..16]}…").ToList();
        foreach (var p in LaunchFixture.Packages)
        {
            var r = fx.Snapshot.Repos[p.Repo];
            lines.Add($"{p.Id} {p.Version}: nuspec commit {fx.Loaded[p.Id].Commit}, table release commit {r.ReleaseTable?.Commit}");
        }
        foreach (var l in lines) output.WriteLine(l);
        Write("packages.txt", lines);
        Assert.All(fx.PackageHashes.Values, h => Assert.Equal(88, h.Length));
        Assert.All(LaunchFixture.Packages, p => Assert.NotNull(fx.Loaded[p.Id].Commit));
        // security review L-4 after: the nuspec commit is the release table's commit, exactly.
        var provenance = LaunchFixture.Packages.Select(p =>
        {
            var r = fx.Snapshot.Repos[p.Repo];
            return new LaunchFixture.Provenance(p.Repo, p.Id, p.Version, fx.Loaded[p.Id].Commit, r.ReleaseTable?.Commit, r.ReleaseTable?.Version);
        }).ToList();
        var problems = LaunchFixture.ProvenanceProblems(provenance);
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    /// <summary>
    /// security review L-3: the public types a library in the core's namespace (MudBlazor.Markdown) publishes whose full name (namespace, containing types,
    /// name and arity) is also a type of a core table. Each is a collision: the test fails, it never resolves silently.
    /// </summary>
    internal static List<string> FullNameCollisions(IEnumerable<TypeRecord> published, IEnumerable<(string Label, IEnumerable<TypeRecord> Types)> core)
    {
        static string Full(TypeRecord t) => (t.Qualifier.Length == 0 ? "" : t.Qualifier + ".") + t.Key;
        var result = new List<string>();
        var mine = published.Where(t => t.IsPublic).Select(Full).ToHashSet(StringComparer.Ordinal);
        foreach (var (label, types) in core)
            foreach (var name in types.Select(Full).Where(mine.Contains).Distinct().Order(StringComparer.Ordinal))
                result.Add($"{name}: also a type of {label}");
        return result;
    }

    /// <summary>
    /// security review L-3 on the real tables: no public type of MudBlazor.Markdown has the full name of a type in the core
    /// table at the core version it pins or at core's current release; and a question for MudMarkdown with no repo= is
    /// answered from this repository only.
    /// </summary>
    [LaunchFact]
    public void No_markdown_type_has_the_full_name_of_a_core_type_and_a_name_lookup_finds_only_this_repository()
    {
        const string Md = "MyNihongo/MudBlazor.Markdown";
        var r = fx.Snapshot.Repos[Md];
        var core = fx.Snapshot.Repos[ComponentManifest.CoreRepo];
        var lines = new List<string>();
        var collisions = new List<string>();
        foreach (var t in new[] { r.ReleaseTable }.Where(t => t is not null))
        {
            var pinned = t!.Dependencies.Where(d => d.Repo == ComponentManifest.CoreRepo).ToList();
            Assert.True(pinned.Count == 1, $"{Md} {t.Version}: pinned core tables {pinned.Count}");
            var against = new List<(string, IEnumerable<TypeRecord>)>
            {
                ($"core {pinned[0].Version} (pinned by {Md} {t.Version})", pinned[0].Types.Values),
                ($"core {core.ReleaseTable!.Version} (current release)", core.ReleaseTable.Types.Values),
            };
            var found = FullNameCollisions(t.Types.Values, against);
            lines.Add($"{Md} {t.Version} @{t.Commit[..8]}: {t.Types.Values.Count(x => x.IsPublic)} public types against core {pinned[0].Version} ({pinned[0].Types.Count} types) and core {core.ReleaseTable.Version} ({core.ReleaseTable.Types.Count} types): {found.Count} collisions");
            collisions.AddRange(found);
        }
        var tools = new ComponentTools(fx.Tables, Options.Create(new ComponentOptions { Enabled = true }));
        foreach (var version in new[] { "release" })
        {
            var args = new JsonObject { ["component"] = "MudMarkdown" };
            var a = tools.Run(ComponentTools.ApiTool, args);
            var head = a.Text.Split('\n').Where(l => l.Length > 0).Take(3).ToList();
            lines.Add($"MudMarkdown, no repo= ({version}): isError={a.IsError}; {string.Join(" | ", head)}");
            Assert.False(a.IsError, a.Text);
            Assert.Contains(Md, a.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(" also has a ", a.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("may be the one meant", a.Text, StringComparison.Ordinal);
        }
        var holders = fx.Snapshot.Repos.Where(x => new[] { x.Value.ReleaseTable }.Any(t => t?.Components.Values.Any(c => c.Type.Key == "MudMarkdown") == true))
            .Select(x => x.Key).Order(StringComparer.Ordinal).ToList();
        lines.Add($"repositories with a component MudMarkdown: {string.Join(", ", holders)}");
        foreach (var l in lines) output.WriteLine(l);
        Write("markdown-names.txt", [.. lines, .. collisions]);
        Assert.Equal([Md], holders);
        Assert.True(collisions.Count == 0, string.Join('\n', collisions));
    }

    public static readonly string[] Seven = ["MudExMarkdown", "MudExFileDisplayMarkdown", "MudExAudioPlayer", "TurntableTrack", "MudExRichTextEdit", "MudExTiptapEdit", "MudExRichTextEditBase"];

    /// <summary>
    /// The seven, through the real tool on the real service snapshot, answer as the compiled package says (A1-6, applied
    /// to A2): six are components and answer as components; TurntableTrack is not, and answers that it is not one.
    /// </summary>
    [LaunchFact]
    public void The_seven_answer_as_the_real_service_path_answers_and_as_the_package_says()
    {
        var tools = new ComponentTools(fx.Tables, Options.Create(new ComponentOptions { Enabled = true }));
        var lines = new List<string>();
        var wrong = new List<string>();
        foreach (var name in Seven)
        {
            foreach (var version in new[] { "release" })
            {
                var args = new JsonObject { ["component"] = name };
                var a = tools.Run(ComponentTools.ApiTool, args);
                var text = a.Text.Split('\n');
                lines.Add($"{name} ({version}): isError={a.IsError}");
                lines.AddRange(text.Take(4).Select(l => "    " + l));
                var notComponent = text.Any(l => l.Contains(" is not a component in ", StringComparison.Ordinal));
                if (name == "TurntableTrack")
                {
                    if (!notComponent) wrong.Add($"{name} ({version}): should answer that it is not a component");
                }
                else if (a.IsError || notComponent || !text.Any(l => l.StartsWith(name + " · namespace ", StringComparison.Ordinal) || l.StartsWith(name + "<", StringComparison.Ordinal)))
                {
                    wrong.Add($"{name} ({version}): should answer as a component; answers: {text.FirstOrDefault(l => l.Length > 0)}");
                }
            }
        }
        foreach (var l in lines) output.WriteLine(l);
        Write("seven.txt", lines);
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    /// <summary>
    /// The launch list: every component of every library, as the tables and the packages have it. The committed file is
    /// the baseline for the NEW-component notice; it changes only by MUDMAPS_CAPTURE_GOLDEN.
    /// </summary>
    [LaunchFact]
    public void The_launch_list_matches_the_tables_and_packages()
    {
        var current = LaunchList(fx);
        var path = Path.Combine(AppContext.BaseDirectory, "golden", "launch", "launch-components.tsv");
        Write("launch-components.tsv", current);
        if (Environment.GetEnvironmentVariable("MUDMAPS_CAPTURE_GOLDEN") is { Length: > 0 } src)
        {
            File.WriteAllLines(Path.Combine(src, "tests", "MudMaps.Server.Tests", "golden", "launch", "launch-components.tsv"), current);
            return;
        }
        Assert.True(File.Exists(path), "no committed launch list");
        var golden = File.ReadAllLines(path);
        var added = current.Except(golden).ToList();
        var removed = golden.Except(current).ToList();
        output.WriteLine($"launch list: {current.Count - 1} rows; {added.Count} not in the baseline, {removed.Count} gone");
        Assert.True(added.Count == 0 && removed.Count == 0,
            "launch list changed:\n" + string.Join('\n', added.Select(x => "+ " + x).Concat(removed.Select(x => "- " + x)).Take(200)));
    }

    /// <summary>
    /// One row per component name per library: where the tables have it (release, or nowhere)
    /// and what the package says: table+package (both agree it is a component), package-only (the package has it, the
    /// table does not answer it as a component), table-only (the table has it, the package does not), or table (no
    /// package covers that project).
    /// </summary>
    internal static List<string> LaunchList(LaunchFixture fx)
    {
        var rows = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var e in ComponentManifest.Default.Where(e => e.Kind == RepoKind.Library))
        {
            var r = fx.Snapshot.Repos[e.Repo];
            var names = new SortedDictionary<string, Row>(StringComparer.Ordinal);
            Row Get(string key) => names.TryGetValue(key, out var x) ? x : names[key] = new Row();
            foreach (var c in r.ReleaseTable?.Components.Values ?? []) { var x = Get(c.Type.Key); x.Release = true; x.Packaged |= Packaged(e.Repo, c.Type.Project); }
            foreach (var p in LaunchFixture.Packages.Where(p => p.Repo == e.Repo))
                foreach (var key in Oracle(fx, p, [], r.ReleaseTable?.TargetFramework).Keys) { var x = Get(key); x.Package = true; x.Packaged = true; }
            foreach (var (key, v) in names)
            {
                var where = v.Release ? "release" : "none";
                var status = !v.Packaged ? "table" : v.Package && v.Release ? "table+package" : v.Package ? "package-only" : "table-only";
                rows.Add($"{e.Repo}\t{key}\t{where}\t{status}");
            }
        }
        return ["library\tcomponent\ttables\tcheck", .. rows];
    }

    private static bool Packaged(string repo, string project) => LaunchFixture.Packages.Any(p => p.Repo == repo && p.Project == project);

    private sealed class Row
    {
        public bool Release, Package, Packaged;
    }
}

/// <summary>
/// The launch check runs only when asked: MUDMAPS_LAUNCH_CHECK=1. Otherwise it is reported as
/// skipped, never as passed, so an ordinary suite run neither downloads the packages nor hides the check's verdict.
/// </summary>
public sealed class LaunchFactAttribute : FactAttribute
{
    public LaunchFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MUDMAPS_LAUNCH_CHECK") != "1") Skip = "launch check: set MUDMAPS_LAUNCH_CHECK=1 to run";
    }
}

/// <inheritdoc cref="LaunchFactAttribute"/>
public sealed class LaunchTheoryAttribute : TheoryAttribute
{
    public LaunchTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("MUDMAPS_LAUNCH_CHECK") != "1") Skip = "launch check: set MUDMAPS_LAUNCH_CHECK=1 to run";
    }
}
