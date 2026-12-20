using System.Text.Json.Nodes;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// security review L-4, as a unit, after: every table is built from the commit its release's nuspec names, so
/// the launch check's provenance rule is exact (nuspec commit = table commit, package version = table version) with no
/// accepted pair and no equal-tree record. The frozen NuGet map records, per version, whether NuGet's commit is GitHub's
/// tag commit (security review section 3, recommended), so a divergence is seen at re-capture. No network.
/// </summary>
public sealed class LaunchCheckProvenanceTests
{
    private const string Repo = "MyNihongo/MudBlazor.Markdown";
    private const string NuspecCommit = "6306510a22204d4494796fe695dfd6f89d92a411";

    private static readonly LaunchFixture.Provenance Same =
        new("MudBlazor/MudBlazor", "mudblazor", "9.14.0", new string('a', 40), new string('a', 40), "9.14.0");

    [Fact]
    public void A_package_whose_nuspec_commit_and_version_are_the_tables_passes()
    {
        Assert.Empty(LaunchFixture.ProvenanceProblems([Same, new(Repo, "mudblazor.markdown", "9.12.0", NuspecCommit, NuspecCommit, "9.12.0")]));
    }

    [Fact]
    public void Another_commit_another_version_no_nuspec_commit_or_no_table_each_fail_with_the_fixed_message()
    {
        var tag = new string('b', 40);
        Assert.Equal(
            [
                "mudblazor.markdown 9.12.0: nuspec commit 6306510a is not the table commit bbbbbbbb",
                "mudblazor 9.14.0: the table is for 9.13.0",
                "mudblazor 9.14.0: nuspec commit none is not the table commit aaaaaaaa",
                "mudblazor 9.14.0: no table",
            ],
            LaunchFixture.ProvenanceProblems(
            [
                new(Repo, "mudblazor.markdown", "9.12.0", NuspecCommit, tag, "9.12.0"),
                Same with { TableVersion = "9.13.0" },
                Same with { NuspecCommit = null },
                Same with { TableCommit = null, TableVersion = null },
            ]));
    }

    [Fact]
    public void The_commit_comparison_is_exact_and_never_case_folded()
    {
        Assert.Single(LaunchFixture.ProvenanceProblems([Same with { NuspecCommit = new string('A', 40) }]));
    }

    [Fact]
    public async Task The_frozen_map_names_nugets_commit_for_markdown_9_12_0_and_records_that_it_is_not_githubs_tag_commit()
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(LaunchFixture.MapFile))!["packages"]!;
        var v = root["MudBlazor.Markdown"]!["versions"]!.AsArray().Single(x => x!["version"]!.GetValue<string>() == "9.12.0")!;
        Assert.Equal(NuspecCommit, v["commit"]!.GetValue<string>());
        Assert.NotEqual(NuspecCommit, v["githubTagCommit"]!.GetValue<string>());
        // Each library's package in the launch check is at its latest listed stable version in the map, with that version's
        // nuspec commit: the release its table is built from.
        var map = NuGetMap.Load(LaunchFixture.MapFile);
        var checkedRepos = 0;
        foreach (var p in LaunchFixture.Packages)
        {
            var id = ComponentManifest.Default.Single(e => e.Repo == p.Repo).NuGetId!;
            if (!string.Equals(id, p.Id, StringComparison.OrdinalIgnoreCase)) continue;
            var latest = await NuGetRelease.LatestAsync(map, id, p.Repo, CancellationToken.None);
            Assert.True(latest?.Version == p.Version, $"{p.Repo}: map latest {latest?.Version}, launch package {p.Version}");
            checkedRepos++;
        }
        Assert.Equal(LaunchFixture.Packages.Select(p => p.Repo).Distinct().Count(), checkedRepos);
        Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "golden", "launch", "release-map.json")));
    }
}

/// <summary>security review L-3 as a unit: a planted full-name collision of a MudBlazor.Markdown type with a core type fails
/// the check.</summary>
public sealed class MarkdownNameCollisionTests
{
    private static TypeRecord T(string ns, string name, int arity = 0, bool isPublic = true, string container = "") =>
        new(name, ns, Enumerable.Range(0, arity).Select(i => new TypeParam($"T{i}", null)).ToList(), null, "class", isPublic, false, false, null, null, [], [], [], "src/X", "X.cs")
        { Container = container };

    private static readonly TypeRecord[] Markdown =
    [
        T("MudBlazor", "MudMarkdown"), T("MudBlazor", "MudCodeHighlight"), T("MudBlazor", "MudMarkdownThemeProvider"),
        T("MudBlazor", "MudTableOfContents", isPublic: false),
    ];

    private static readonly TypeRecord[] Core = [T("MudBlazor", "MudButton"), T("MudBlazor", "MudSelect", 1), T("MudBlazor", "MudThemeProvider")];

    [Fact]
    public void No_collision_when_the_full_names_differ()
    {
        Assert.Empty(LaunchCheckTests.FullNameCollisions(Markdown, [("core 9.14.0", Core)]));
    }

    [Fact]
    public void A_planted_collision_in_the_same_namespace_name_and_arity_fails()
    {
        var planted = Core.Append(T("MudBlazor", "MudCodeHighlight")).ToArray();
        Assert.Equal(["MudBlazor.MudCodeHighlight: also a type of core 9.12.0"],
            LaunchCheckTests.FullNameCollisions(Markdown, [("core 9.14.0", Core), ("core 9.12.0", planted)]));
    }

    [Fact]
    public void Arity_namespace_and_container_are_part_of_the_name_and_internal_types_are_not_published()
    {
        TypeRecord[] near = [T("MudBlazor", "MudMarkdown", 1), T("Other", "MudMarkdown"), T("MudBlazor", "MudMarkdown", container: "Outer"), T("MudBlazor", "MudTableOfContents")];
        Assert.Empty(LaunchCheckTests.FullNameCollisions(Markdown, [("core", near)]));
    }
}

/// <summary>security review C-4: the FC-4 method comparison (R-3), given two synthetic framework builds, reports a method in
/// one build and not the other, and a method only in a build the table does not read, each in its existing words.</summary>
public sealed class MethodComparisonTests
{
    private static readonly string[] Builds = ["net10.0", "net8.0"];

    [Fact]
    public void A_method_in_the_read_build_and_not_the_other_is_reported_word_for_word()
    {
        var d = LaunchCheckTests.MethodDisagreements("MudThing", "net10.0", Builds, new Dictionary<string, HashSet<string>?>
        {
            ["net10.0"] = ["Open/0", "Close/1"],
            ["net8.0"] = ["Open/0"],
        });
        Assert.Equal(["MudThing.Close/1: framework-conditional: a method in the net10.0 build, not in the net8.0 build; the answer does not say so"], d);
    }

    [Fact]
    public void A_method_only_in_a_build_the_table_does_not_read_is_reported_word_for_word()
    {
        var d = LaunchCheckTests.MethodDisagreements("MudThing", "net10.0", Builds, new Dictionary<string, HashSet<string>?>
        {
            ["net10.0"] = ["Open/0"],
            ["net8.0"] = ["Open/0", "Legacy/2"],
        });
        Assert.Equal(["MudThing.Legacy/2: framework-conditional: a method in the net8.0 build, not in the net10.0 build the table reads; the answer does not have it"], d);
    }

    [Fact]
    public void Control_the_same_methods_in_both_builds_and_a_build_without_the_component_agree()
    {
        Assert.Empty(LaunchCheckTests.MethodDisagreements("MudThing", "net10.0", Builds, new Dictionary<string, HashSet<string>?>
        {
            ["net10.0"] = ["Open/0", "Close/1"],
            ["net8.0"] = ["Close/1", "Open/0"],
        }));
        // A build without the component is reported by the component check, not once per method.
        Assert.Empty(LaunchCheckTests.MethodDisagreements("MudThing", "net10.0", Builds, new Dictionary<string, HashSet<string>?>
        {
            ["net10.0"] = ["Open/0"],
            ["net8.0"] = null,
        }));
    }
}
