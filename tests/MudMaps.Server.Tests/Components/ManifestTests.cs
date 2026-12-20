using System.Text.RegularExpressions;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The manifest against the reference clones (design 1.4, security review R2-6). Needs the clones on disk, read-only:
/// set MUDMAPS_REPOS_ROOT to the directory that holds owner/repo clones. No network.
/// </summary>
[Trait("Category", "InternalRepos")]
public sealed partial class ManifestTests
{
    internal static string ReposRoot =>
        Environment.GetEnvironmentVariable("MUDMAPS_REPOS_ROOT") is { Length: > 0 } r && Directory.Exists(r)
            ? r
            : throw new InvalidOperationException("Set MUDMAPS_REPOS_ROOT to the reference clones' root to run Category=InternalRepos tests "
                + "(a frozen root: tools/frozen-repos/build-frozen-root.sh OUT).");

    [Fact]
    public void The_manifest_covers_exactly_the_mapped_repositories_but_those_left_out_of_the_component_lookups()
    {
        var mapped = new MapsOptions().Repos.Select(r => r.FullName).ToList();
        // security review RB-1 (W-1): the agent text and Connect list is MapsOptions.Repos in ordinal order, held equal here.
        Assert.Equal(new MapsOptions().Repos.Select(r => r.FullName).Order(StringComparer.Ordinal), MudMaps.Shared.McpFacts.Repos);
        // ThemeManager and MudXThemeCreator stay mapped (maps, graph and PR tools) and have no component tables (owner decision 2026-11-27).
        Assert.Equal(["MudBlazor/ThemeManager", "MudXtra/MudXThemeCreator"], ComponentManifest.NotLookedUp.Order());
        Assert.All(ComponentManifest.NotLookedUp, r => Assert.Contains(r, mapped));
        // MudBlazor.Markdown is mapped like any other library since the repository list swap : every manifest repository
        // is mapped, and MudXtra/MudXtra.CodeAnalysis is neither.
        Assert.Contains("MyNihongo/MudBlazor.Markdown", mapped);
        Assert.DoesNotContain("MudXtra/MudXtra.CodeAnalysis", mapped);
        Assert.Equal(15, mapped.Count);
        // Both directions: manifest = mapped - NotLookedUp, and nothing else.
        var manifest = ComponentManifest.Default.Select(e => e.Repo).ToList();
        Assert.Equal(mapped.Except(ComponentManifest.NotLookedUp).Order(), manifest.Order());
        Assert.Equal(manifest.Count, manifest.Distinct().Count());
        Assert.Empty(manifest.Except(mapped));
        Assert.Empty(mapped.Except(ComponentManifest.NotLookedUp).Except(manifest));
    }

    [Fact]
    public void The_connect_page_counts_the_manifests_libraries_other_than_mudblazor_core()
    {
        var related = ComponentManifest.Default.Count(e => e.Kind == RepoKind.Library && e.Repo != ComponentManifest.CoreRepo);
        Assert.Equal(MudMaps.Shared.McpFacts.RelatedComponentLibraries, related);
        Assert.Contains($"Component APIs of MudBlazor and {related} related libraries,", MudMaps.Shared.ConnectFacts.Offers[0], StringComparison.Ordinal);
    }

    [Fact]
    public void The_instructions_have_no_sentence_for_a_library_outside_the_graph_and_pull_request_tools()
    {
        var instructions = MudMaps.Server.Research.ResearchGateway.BuildInstructions(new MapsOptions().Repos.Select(r => r.FullName).ToList());
        Assert.DoesNotContain("also cover", instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("not in the code graph", instructions, StringComparison.Ordinal);
    }

    public static TheoryData<string> Repos() => new(ComponentManifest.Default.Select(e => e.Repo));

    [Theory]
    [MemberData(nameof(Repos))]
    public void Each_library_path_is_a_project_directory_in_the_clone(string repo)
    {
        var e = ComponentManifest.Default.Single(x => x.Repo == repo);
        var dir = Path.Combine(ReposRoot, repo);
        Assert.True(Directory.Exists(dir), dir);
        if (e.Kind != RepoKind.Library)
        {
            Assert.Empty(e.Paths);
            return;
        }
        Assert.NotEmpty(e.Paths);
        foreach (var p in e.Paths)
        {
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(dir, p), "*.csproj", SearchOption.TopDirectoryOnly));
        }
    }

    [Theory]
    [MemberData(nameof(Repos))]
    public void The_manifest_licence_matches_the_clones_licence_file(string repo)
    {
        var e = ComponentManifest.Default.Single(x => x.Repo == repo);
        var texts = WorkingTree.Files(Path.Combine(ReposRoot, repo), [], 1024 * 1024, null)
            .Where(f => LicenseDetector.IsLicenseFile(f.Path)).Select(f => f.Text).ToList();

        var (state, detected) = LicenseDetector.Check(texts, e.License);

        Assert.True(state is LicenseState.Match or LicenseState.Copyleft, $"{repo}: {state}, detected {detected}, manifest {e.License}");
        Assert.Equal(e.License, detected);
    }

    [GeneratedRegex(@"(^|/)[^/]*(test|docs?|sample|example|viewer|benchmark|demo|apps|playground|website)[^/]*(/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex NotALibrary();

    [GeneratedRegex(@"\[\s*(Microsoft\.AspNetCore\.Components\.)?Parameter(Attribute)?\s*[\(\]]")]
    private static partial Regex ParameterAttribute();

    /// <summary>
    /// The cross-check: every Razor class library project that declares parameters and does not look like a test, docs
    /// or sample project must be in the manifest, so a new library project cannot be missed silently.
    /// </summary>
    [Theory]
    [MemberData(nameof(Repos))]
    public void No_razor_library_with_parameters_is_missing_from_the_manifest(string repo)
    {
        var e = ComponentManifest.Default.Single(x => x.Repo == repo);
        if (e.Kind == RepoKind.App) return;
        var dir = Path.Combine(ReposRoot, repo);
        var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        foreach (var csproj in Directory.EnumerateFiles(dir, "*.csproj", opts))
        {
            var rel = Path.GetRelativePath(dir, Path.GetDirectoryName(csproj)!).Replace('\\', '/');
            if (rel.Split('/').Any(s => s is "graphify-out" or "bin" or "obj" or "node_modules")) continue;
            if (!File.ReadAllText(csproj).Contains("Microsoft.NET.Sdk.Razor", StringComparison.Ordinal)) continue;
            if (NotALibrary().IsMatch(rel)) continue;
            var declares = Directory.EnumerateFiles(Path.GetDirectoryName(csproj)!, "*.*", opts)
                .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
                .Any(f => ParameterAttribute().IsMatch(File.ReadAllText(f)));
            if (!declares) continue;
            Assert.True(e.Paths.Contains(rel), $"{repo}: Razor library {rel} declares parameters but is not in the manifest");
        }
        foreach (var p in e.Paths) Assert.False(NotALibrary().IsMatch(p), $"{repo}: manifest path {p} looks like a test, docs or sample project");
    }

    [Theory]
    [MemberData(nameof(Repos))]
    public async Task Every_library_checkout_yields_components(string repo)
    {
        var e = ComponentManifest.Default.Single(x => x.Repo == repo);
        if (e.Kind != RepoKind.Library) return;
        var dir = Path.Combine(ReposRoot, repo);
        var head = WorkingTree.ReadHead(dir);
        Assert.NotNull(head);
        var pkgs = ComponentManifest.Default.SelectMany(x => x.Packages).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var facts = ProjectFacts.Read(WorkingTree.Files(dir, e.Paths, ParseLimits.Default.MaxFileChars, null), e.Paths, pkgs);
        // Without the pinned core tables only classes that reach ComponentBase inside the repository count; core itself
        // has every component. The full per-repo counts, with pins, are the measurement in the R2 result.
        var table = await ParseThread.RunAsync(() => TableBuilder.Build(new BuildInput
        {
            Entry = e,
            Source = TableSource.Release,
            // A fixture label: what is read is the frozen checkout at its commit.
            Version = "0.0.0",
            Commit = head!.Commit,
            Files = () => WorkingTree.Files(dir, e.Paths, ParseLimits.Default.MaxFileChars, null),
            Facts = facts,
        }, CancellationToken.None), 64);

        Assert.Empty(table.Failures);
        if (repo == ComponentManifest.CoreRepo || facts.Pins.Count == 0) Assert.NotEmpty(table.Components);
    }
}
