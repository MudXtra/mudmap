using System.Text.Json.Nodes;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// A pin on a recorded external package at a version the data file does not record (mm-external-pins): the dependent
/// uses the highest recorded version, is Ready, and records the moved pin; only the components on that chain are doubtful.
/// </summary>
public sealed partial class ComponentRecoveryTests
{
    private static string Two(string types = "") => File_(
        Pkg("A", "1.9.0", "1111111111111111111111111111111111111111", types),
        Pkg("A", "1.10.0", "2222222222222222222222222222222222222222", types),
        Pkg("A", "1.2.0", "3333333333333333333333333333333333333333", types),
        Pkg("B", "5.0.0", "4444444444444444444444444444444444444444", types));

    [Theory]
    [InlineData("1.9.0", "1.9.0", true)]
    [InlineData("[1.9.0]", "1.9.0", true)]
    [InlineData("1.10.0", "1.10.0", true)]
    [InlineData(" 1.2.0 ", "1.2.0", true)]
    [InlineData("1.3.0", "1.10.0", false)]
    [InlineData("9.9.9", "1.10.0", false)]
    [InlineData("1.9.*", "1.10.0", false)]
    [InlineData("[1.9.0,)", "1.10.0", false)]
    public void Resolve_picks_the_recorded_version_an_exact_pin_names_else_the_highest_in_version_order(string spec, string version, bool exact)
    {
        var packages = ExternalBases.Parse(Two());
        var (package, isExact) = ExternalBases.Resolve(packages, "a", spec)!.Value;
        Assert.Equal(("A", version, exact), (package.Id, package.Version, isExact));
    }

    [Fact]
    public void Resolve_answers_null_for_an_id_that_is_not_recorded_and_the_committed_data_resolves_by_id()
    {
        Assert.Null(ExternalBases.Resolve(ExternalBases.Parse(Two()), "C", "1.0.0"));
        var (auralize, exact) = ExternalBases.Resolve("auralizeblazor", "3.0.7")!.Value;
        Assert.Equal(("3.0.7", true), (auralize.Version, exact));
        var (moved, movedExact) = ExternalBases.Resolve("AuralizeBlazor", "3.0.99")!.Value;
        Assert.Equal(("3.0.8", false), (moved.Version, movedExact));
        Assert.Equal(("3.0.8", true), (ExternalBases.Resolve("AuralizeBlazor", "[3.0.8]")!.Value.Package.Version, ExternalBases.Resolve("AuralizeBlazor", "[3.0.8]")!.Value.Exact));
        Assert.Null(ExternalBases.Resolve("MudBlazor", "9.0.0"));
    }

    [Fact]
    public void A_recorded_version_that_is_not_a_stable_version_is_refused()
    {
        var e = Assert.Throws<InvalidDataException>(() => ExternalBases.Parse(File_(Pkg("A", "1.0.0-beta"))));
        Assert.Equal("external-bases.json: bad version", e.Message);
    }

    /// <summary>Type uniqueness is per (id, version): the same type in two versions is fine, twice in one is not.</summary>
    [Fact]
    public void A_type_may_be_recorded_in_two_versions_of_a_package()
    {
        var type = TypeJson();
        var packages = ExternalBases.Parse(File_(Pkg("A", "1.0.0", types: type), Pkg("A", "1.1.0", "1111111111111111111111111111111111111111", type)));
        Assert.All(packages, p => Assert.Single(p.Table.Types));
        Assert.NotSame(packages[0].Table.Types["A.B.T"], packages[1].Table.Types["A.B.T"]);
    }

    [Fact]
    public async Task A_moved_pin_is_recorded_on_the_table_with_the_pin_as_written_and_the_recorded_version()
    {
        await using var rig = await StartExt(ExtCsproj("9.12.0", auralize: "3.0.9"));
        var table = rig.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!;
        Assert.Equal([new MovedPin("AuralizeBlazor", "3.0.9", "3.0.8")], table.ExternalPinsMoved);
        // The members used are the recorded version's: the table pins the recorded version, not the moved one.
        Assert.Equal("3.0.8", table.Pins["AuralizeBlazor"]);
    }

    [Fact]
    public async Task An_exact_pin_records_nothing_moved()
    {
        await using var rig = await StartExt(ExtCsproj("9.12.0"));
        Assert.Empty(rig.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!.ExternalPinsMoved);
    }

    /// <summary>The key of every other table is the same bytes as before: the moved part is appended only when there is one.</summary>
    [Fact]
    public async Task A_table_with_no_moved_pin_keeps_its_dependency_key_and_a_moved_one_ends_it_with_the_entries()
    {
        await using var exact = await StartExt(ExtCsproj("9.12.0"));
        await using var moved = await StartExt(ExtCsproj("9.12.0", auralize: "3.0.9"));
        var exactKey = exact.Store.VersionDeps[(ExtEntry.Repo, "1.0.0")];
        var movedKey = moved.Store.VersionDeps[(ExtEntry.Repo, "1.0.0")];
        Assert.DoesNotContain("moved", exactKey, StringComparison.Ordinal);
        Assert.EndsWith("|moved:AuralizeBlazor 3.0.9 3.0.8", movedKey, StringComparison.Ordinal);
    }

    /// <summary>The launch check reads ExternalPinsMoved: a moved pin is still a failure, and the table's own pin and problem text no longer say so.</summary>
    [Fact]
    public async Task The_launch_check_finds_a_moved_pin_from_the_table_and_not_from_the_problem_text()
    {
        await using var moved = await StartExt(ExtCsproj("9.12.0", auralize: "3.0.9"));
        var table = moved.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!;
        Assert.DoesNotContain(table.Problems, p => p.Contains("members recorded from", StringComparison.Ordinal));
        Assert.Equal(["test/Ext 1.0.0: pins AuralizeBlazor 3.0.9; recorded 3.0.8"], LaunchCheckTests.MovedExternalPins(ExtEntry.Repo, table));
        await using var exact = await StartExt(ExtCsproj("9.12.0"));
        Assert.Empty(LaunchCheckTests.MovedExternalPins(ExtEntry.Repo, exact.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!));
    }

    // ---------------- Both list forms label the components on a moved chain (fix 2) ----------------

    private const string ListNote = "STALE: 1 of the components below (marked STALE) inherit members of a recorded package at another version than the one pinned: AuralizeBlazor is recorded from 3.0.8, pinned 3.0.9.";

    [Fact]
    public async Task The_selected_repository_list_marks_the_component_on_a_moved_chain_and_not_its_siblings()
    {
        await using var rig = await StartExt(ExtCsproj("9.12.0", auralize: "3.0.9"));
        var lines = rig.Tools.Run(ComponentTools.ListTool, new JsonObject { ["repo"] = "test/Ext" }).Text.Split('\n');
        Assert.Contains(ListNote, lines);
        Assert.Contains(lines, l => l.StartsWith("  ExtAudio · base Auralizer", StringComparison.Ordinal) && l.EndsWith(" · STALE", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("  ExtMarkdown · base MudMarkdown", StringComparison.Ordinal) && !l.Contains("STALE", StringComparison.Ordinal));
        // The note comes before the list it explains.
        Assert.True(Array.IndexOf(lines, ListNote) < Array.FindIndex(lines, l => l.StartsWith("2 components:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_name_search_across_libraries_marks_the_component_on_a_moved_chain_and_not_its_siblings()
    {
        await using var rig = await StartExt(ExtCsproj("9.12.0", auralize: "3.0.9"));
        var lines = rig.Tools.Run(ComponentTools.ListTool, new JsonObject { ["query"] = "Ext" }).Text.Split('\n');
        Assert.Contains(ListNote, lines);
        Assert.Contains(lines, l => l.StartsWith("  ExtAudio · test/Ext", StringComparison.Ordinal) && l.EndsWith(" · STALE", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("  ExtMarkdown · test/Ext", StringComparison.Ordinal) && !l.Contains("STALE", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("3.0.7")]
    [InlineData("3.0.8")]
    public async Task Neither_list_form_marks_anything_for_an_exact_pin_and_the_overview_and_health_never_do(string pin)
    {
        await using var rig = await StartExt(ExtCsproj("9.12.0", auralize: pin));
        Assert.DoesNotContain("STALE", rig.Tools.Run(ComponentTools.ListTool, new JsonObject { ["repo"] = "test/Ext" }).Text, StringComparison.Ordinal);
        Assert.DoesNotContain("STALE", rig.Tools.Run(ComponentTools.ListTool, new JsonObject { ["query"] = "Ext" }).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_overview_and_health_are_unchanged_by_a_moved_pin()
    {
        await using var moved = await StartExt(ExtCsproj("9.12.0", auralize: "3.0.9"));
        await using var exact = await StartExt(ExtCsproj("9.12.0", auralize: "3.0.8"));
        var overview = moved.Tools.Run(ComponentTools.ListTool, new JsonObject()).Text;
        Assert.DoesNotContain("STALE", overview, StringComparison.Ordinal);
        Assert.Equal(exact.Tools.Run(ComponentTools.ListTool, new JsonObject()).Text, overview);
        Assert.Equal(("ready", 0, 0), ComponentHealth.Read(moved, new ComponentOptions { Enabled = true }));
    }

    /// <summary>An ambiguity-only reply selects no component: no member warning, moved pin or not.</summary>
    [Fact]
    public async Task A_reply_that_selects_no_component_carries_no_moved_pin_label()
    {
        await using var rig = await StartExt(ExtCsproj("9.12.0", auralize: "3.0.9"));
        Assert.DoesNotContain("STALE", AskExt(rig.Tools, """{"component":"NoSuchComponent","repo":"test/Ext"}""").Text, StringComparison.Ordinal);
    }

    // ---------------- Fix 3: one id and commit identify one version of a package ----------------

    [Fact]
    public void Two_versions_of_one_package_at_one_commit_are_refused()
    {
        const string same = "1111111111111111111111111111111111111111";
        var e = Assert.Throws<InvalidDataException>(() => ExternalBases.Parse(File_(Pkg("A", "1.0.0", same), Pkg("A", "1.1.0", same))));
        Assert.Equal("external-bases.json: two versions at one commit", e.Message);
        // The id is compared as NuGet compares it.
        Assert.Equal(e.Message, Assert.Throws<InvalidDataException>(() => ExternalBases.Parse(File_(Pkg("A", "1.0.0", same), Pkg("a", "1.1.0", same)))).Message);
        // Distinct packages may share a commit (one repository publishes several), and one package's versions may not.
        Assert.Equal(2, ExternalBases.Parse(File_(Pkg("A", "1.0.0", same), Pkg("B", "1.0.0", same))).Count);
        Assert.Equal(2, ExternalBases.Parse(File_(Pkg("A", "1.0.0", same), Pkg("A", "1.1.0", "2222222222222222222222222222222222222222"))).Count);
    }

    // ---------------- Fix 4: the reason says "different from" ----------------

    [Fact]
    public async Task The_reason_for_a_moved_pin_says_the_recorded_version_is_different_from_the_pin_and_implies_no_order()
    {
        await using var rig = await StartExt(ExtCsproj("9.12.0", auralize: "3.0.9"));
        var missing = AskExt(rig.Tools, """{"component":"ExtAudio","repo":"test/Ext","member":"Nope"}""");
        Assert.Contains("the inherited members of test/Ext come from a recorded package version different from the one it pins", missing.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("older than", missing.Text, StringComparison.Ordinal);
        // A pin below the highest recorded version moves as well, and the line does not call the recorded version older or newer.
        await using var low = await StartExt(ExtCsproj("9.12.0", auralize: "3.0.2"));
        var line = AskExt(low.Tools, """{"component":"ExtAudio","repo":"test/Ext"}""").Text.Split('\n')[0];
        Assert.Equal("STALE: the members ExtAudio inherits from AuralizeBlazor are recorded from 3.0.8; this release pins 3.0.2.", line);
    }

    // ---------------- Fix 5: a name that may be a component under the pinned version ----------------

    [Fact]
    public async Task A_not_found_of_a_class_that_is_no_component_under_the_recorded_version_but_reaches_a_moved_package_is_not_confirmed()
    {
        await using var moved = await StartExt(ExtCsproj("9.12.0", auralize: "3.0.9"));
        var track = AskExt(moved.Tools, """{"component":"ExtTrack"}""");
        Assert.True(track.IsError, track.Text);
        Assert.Contains("UNAVAILABLE: ExtTrack is a public class in test/Ext that is not a component with the recorded version of a package its base chain reaches, which is pinned at another version, so whether it is a component is not known; this is not a confirmed not-found.", track.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("ExtTrack is not a component in", track.Text, StringComparison.Ordinal);
        // The same name asked in the repository: the same.
        Assert.Contains("not a confirmed not-found", AskExt(moved.Tools, """{"component":"ExtTrack","repo":"test/Ext"}""").Text, StringComparison.Ordinal);
        // Any other name stays categorical, and a pin on the recorded version does too.
        Assert.Contains("Nope is not a component in", AskExt(moved.Tools, """{"component":"Nope"}""").Text, StringComparison.Ordinal);
        await using var exact = await StartExt(ExtCsproj("9.12.0", auralize: "3.0.8"));
        Assert.Contains("ExtTrack is not a component in", AskExt(exact.Tools, """{"component":"ExtTrack"}""").Text, StringComparison.Ordinal);
    }
}
