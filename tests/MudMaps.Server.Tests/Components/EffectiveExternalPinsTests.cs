using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The effective moved-pin markers of a table (mm-external-pins, second correction of round-2 review): a table's
/// markers say, per recorded package, what ITS binding universe resolved the package to: its own pin when it pins the package,
/// else the one of the dependency the binder took it from. A component is doubtful when a marker of the answering table names the
/// version the component's chain is bound to. Each case runs in memory and after the table files.
/// </summary>
internal static class EffectivePins
{
    public static readonly MovedPin Moved = new("AuralizeBlazor", "3.0.9", "3.0.8");

    private const string BTrackSource = "namespace LibB; public class BTrack : AuralizeBlazor.AuralizerTrack { }";
    private const string ATrackSource = "namespace LibA; public class ATrack : LibB.BTrack { }";
    private const string BSameNameSource = "namespace LibB; public class Track : AuralizeBlazor.AuralizerTrack { }";
    private const string ASameNameSource = "namespace LibA; public class Track : Microsoft.AspNetCore.Components.ComponentBase { }";

    /// <summary>LibB has BTrack on the recorded AuralizerTrack and LibA an ATrack on it; B pins 3.0.9, A pins nothing.</summary>
    public static ((string, string)[] B, (string, string)[] A) ATrackFiles() =>
        ([.. TransitivePins.BFiles("3.0.9"), ("src/LibB/Track.cs", BTrackSource)], [.. TransitivePins.AFiles(null), ("src/LibA/Track.cs", ATrackSource)]);

    /// <summary>LibB has a Track on the recorded AuralizerTrack and LibA a Track that is a component; B pins 3.0.9, A pins nothing.</summary>
    public static ((string, string)[] B, (string, string)[] A) SameNameFiles() =>
        ([.. TransitivePins.BFiles("3.0.9"), ("src/LibB/Track.cs", BSameNameSource)], [.. TransitivePins.AFiles(null), ("src/LibA/Track.cs", ASameNameSource)]);

    private static ComponentAnswer Ask(ComponentTools tools, string json) => tools.Run(ComponentTools.ApiTool, JsonNode.Parse(json)!.AsObject());

    /// <summary>ATrack reaches the recorded AuralizerTrack through LibB's BTrack, and only B's pin moved: ATrack is no component, but its name is uncertain.</summary>
    public static void CheckATrack(ComponentTools tools, ComponentTable a, ComponentTable b)
    {
        Assert.Equal(TableState.Ready, a.State);
        Assert.Contains(b.ExternalPinNonComponents, t => t.Name == "BTrack");
        Assert.Contains(a.ExternalPinNonComponents, t => t.Name == "ATrack");
        var reply = Ask(tools, """{"component":"ATrack","repo":"test/LibA"}""");
        Assert.True(reply.IsError, reply.Text);
        Assert.Contains(Certainty.NotConfirmed, reply.Text, StringComparison.Ordinal);
        // A name that reaches no moved package stays categorical.
        Assert.DoesNotContain(Certainty.NotConfirmed, Ask(tools, """{"component":"NoSuchThing","repo":"test/LibA"}""").Text, StringComparison.Ordinal);
    }

    /// <summary>The one component named Track is LibA's; LibB's Track is no component under the recorded version but may be one under the pinned.</summary>
    public static void CheckSameName(ComponentTools tools, ComponentTable b)
    {
        Assert.Contains(b.ExternalPinNonComponents, t => t.Name == "Track");
        var miss = Ask(tools, """{"component":"Track","member":"Nope"}""");
        Assert.True(miss.IsError, miss.Text);
        Assert.Contains(Certainty.NotConfirmed, miss.Text, StringComparison.Ordinal);
        var one = Ask(tools, """{"component":"Track"}""");
        Assert.False(one.IsError, one.Text);
        // Worded as a possible component, not as a confirmed one, and it names no package or version (the class's own chain is not kept).
        Assert.Contains("test/LibB also has a public class Track (namespace LibB) that is not a component with the recorded version of a package its base chain reaches, which is pinned at another version, so it may be a component too", one.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("AuralizeBlazor", one.Text.Split('\n').Single(l => l.Contains("also has a public class", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.DoesNotContain("also has a component", one.Text, StringComparison.Ordinal);
    }
}

public sealed partial class ComponentRecoveryTests
{
    private static async Task<Rig> StartTransitive((string, string)[] bFiles, (string, string)[] aFiles)
    {
        var rig = await Start([CoreEntry, TransitivePins.LibB, TransitivePins.LibA]);
        rig.Map.With("Test.LibB", TransitivePins.LibB.Repo, ("1.0.0", TransitivePins.BRelease, true)).With("Test.LibA", TransitivePins.LibA.Repo, ("1.0.0", TransitivePins.ARelease, true));
        rig.Codeload.Add(TransitivePins.LibB.Repo, TransitivePins.BRelease, bFiles).Add(TransitivePins.LibA.Repo, TransitivePins.ARelease, aFiles);
        await rig.RunAsync();
        return rig;
    }

    private static ChainLink External(ComponentTable table, string component) =>
        table.Components.Values.Single(c => c.Name == component).Chain.Single(c => c.Type.Name == "Auralizer");

    /// <summary>B moved to 3.0.9, A exact at 3.0.7: A's universe binds A's 3.0.7, so AAudio is exact and a miss is categorical.</summary>
    [Fact]
    public async Task A_dependencys_moved_pin_does_not_doubt_a_component_the_answering_table_binds_to_its_own_exact_pin()
    {
        await using var rig = await StartTransitive("3.0.9", "3.0.7");
        var a = rig.Snapshot.Repos[TransitivePins.LibA.Repo].ReleaseTable!;
        Assert.Equal("3.0.7", External(a, "AAudio").Version);
        Assert.Empty(a.ExternalPinsMoved);
        // B's own table is what it was: moved, with its own chain on 3.0.8.
        Assert.Equal([EffectivePins.Moved], a.Dependencies.Single(d => d.Repo == TransitivePins.LibB.Repo).ExternalPinsMoved);
        var reply = rig.Tools.Run(ComponentTools.ApiTool, new JsonObject { ["component"] = "AAudio", ["repo"] = TransitivePins.LibA.Repo });
        Assert.DoesNotContain("STALE", reply.Text, StringComparison.Ordinal);
        Assert.Contains("package 3.0.7 (", reply.Text, StringComparison.Ordinal);
        var miss = rig.Tools.Run(ComponentTools.ApiTool, new JsonObject { ["component"] = "AAudio", ["repo"] = TransitivePins.LibA.Repo, ["member"] = "Nope" });
        Assert.DoesNotContain(Certainty.NotConfirmed, miss.Text, StringComparison.Ordinal);
        Assert.Contains("Nope is not a parameter, event or method of AAudio", miss.Text, StringComparison.Ordinal);
    }

    /// <summary>B exact, A moved to 3.0.9: A's universe binds the fallback 3.0.8, so AAudio is doubtful by A's pin and a miss is not confirmed.</summary>
    [Fact]
    public async Task A_moved_pin_of_the_answering_table_doubts_a_component_whose_base_is_exact_in_the_dependency()
    {
        await using var rig = await StartTransitive("3.0.7", "3.0.9");
        var a = rig.Snapshot.Repos[TransitivePins.LibA.Repo].ReleaseTable!;
        Assert.Equal("3.0.8", External(a, "AAudio").Version);
        Assert.Equal([EffectivePins.Moved], a.ExternalPinsMoved);
        var reply = rig.Tools.Run(ComponentTools.ApiTool, new JsonObject { ["component"] = "AAudio", ["repo"] = TransitivePins.LibA.Repo });
        Assert.StartsWith(TransitivePins.StaleOwn, reply.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("test/LibB", reply.Text.Split('\n')[0], StringComparison.Ordinal);
        var miss = rig.Tools.Run(ComponentTools.ApiTool, new JsonObject { ["component"] = "AAudio", ["repo"] = TransitivePins.LibA.Repo, ["member"] = "Nope" });
        Assert.Contains(Certainty.NotConfirmed, miss.Text, StringComparison.Ordinal);
    }

    /// <summary>A pins nothing, B moved: A's universe takes the package from B, so A's marker is B's, and the STALE line names B's pin.</summary>
    [Fact]
    public async Task A_table_that_pins_nothing_on_the_package_takes_the_marker_of_the_dependency_its_universe_used()
    {
        await using var rig = await StartTransitive("3.0.9", null);
        var a = rig.Snapshot.Repos[TransitivePins.LibA.Repo].ReleaseTable!;
        Assert.Equal([EffectivePins.Moved], a.ExternalPinsMoved);
        Assert.Equal("3.0.8", External(a, "AAudio").Version);
        var reply = rig.Tools.Run(ComponentTools.ApiTool, new JsonObject { ["component"] = "AAudio", ["repo"] = TransitivePins.LibA.Repo });
        Assert.StartsWith(TransitivePins.Stale, reply.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_transitive_class_that_is_no_component_with_the_recorded_version_makes_its_name_uncertain()
    {
        var (b, a) = EffectivePins.ATrackFiles();
        await using var rig = await StartTransitive(b, a);
        EffectivePins.CheckATrack(rig.Tools, rig.Snapshot.Repos[TransitivePins.LibA.Repo].ReleaseTable!, rig.Snapshot.Repos[TransitivePins.LibB.Repo].ReleaseTable!);
    }

    [Fact]
    public async Task A_one_hit_name_answer_and_a_member_miss_include_the_dependencys_uncertain_class_of_the_same_name()
    {
        var (b, a) = EffectivePins.SameNameFiles();
        await using var rig = await StartTransitive(b, a);
        EffectivePins.CheckSameName(rig.Tools, rig.Snapshot.Repos[TransitivePins.LibB.Repo].ReleaseTable!);
    }

    [Fact]
    public async Task The_one_hit_name_warning_does_not_name_pins_of_a_package_the_class_chain_does_not_reach()
    {
        var (b, a) = EffectivePins.SameNameFiles();
        b[0] = (b[0].Item1, b[0].Item2.Replace("2.3.0", "2.3.9", StringComparison.Ordinal));
        await using var rig = await StartTransitive(b, a);
        var bt = rig.Snapshot.Repos[TransitivePins.LibB.Repo].ReleaseTable!;
        Assert.Contains(bt.ExternalPinsMoved, p => p.Package == "BlazorJS");
        var reply = rig.Tools.Run(ComponentTools.ApiTool, new JsonObject { ["component"] = "Track" });
        Assert.False(reply.IsError, reply.Text);
        Assert.DoesNotContain("BlazorJS", reply.Text, StringComparison.Ordinal);
    }
}

public sealed partial class TableFileTests
{
    private static ComponentTools ToolsOf(ComponentTables tables) => new(tables, Options.Create(new ComponentOptions { Enabled = true }));

    [Fact]
    public async Task A_transitive_class_that_is_no_component_keeps_its_uncertain_name_after_the_table_files()
    {
        var (b, a) = EffectivePins.ATrackFiles();
        await using var r = await TransitiveTables(b, a);
        var (loader, tables) = Loader(r, manifest: TransitiveManifest);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Empty(loader.LastRefused);
        EffectivePins.CheckATrack(ToolsOf(tables), tables.Snapshot.Repos[TransitivePins.LibA.Repo].ReleaseTable!, tables.Snapshot.Repos[TransitivePins.LibB.Repo].ReleaseTable!);
    }

    [Fact]
    public async Task A_one_hit_name_answer_keeps_the_dependencys_uncertain_class_after_the_table_files()
    {
        var (b, a) = EffectivePins.SameNameFiles();
        await using var r = await TransitiveTables(b, a);
        var (loader, tables) = Loader(r, manifest: TransitiveManifest);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Empty(loader.LastRefused);
        EffectivePins.CheckSameName(ToolsOf(tables), tables.Snapshot.Repos[TransitivePins.LibB.Repo].ReleaseTable!);
    }

    // ---------------- The reader recomputes the markers ----------------

    private static List<TableFile.Loaded> ReadTransitive(Rig r, Action<JsonNode>? tamperA)
    {
        var files = new List<TableFile.Loaded>();
        foreach (var e in TransitiveManifest)
        {
            var bytes = File.ReadAllBytes(Path.Combine(r.Dir, TableFile.VersionFileName(e.Repo, "1.0.0")!));
            if (e == TransitivePins.LibA && tamperA is not null)
            {
                var node = JsonNode.Parse(bytes)!;
                tamperA(node);
                bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
            }
            files.Add(TableFile.ReadVersion(bytes, e, "1.0.0"));
        }
        return files;
    }

    private static List<(ManifestEntry Entry, string? Tag)> LinkRefused(Rig r, Action<JsonNode>? tamperA)
    {
        var refused = new List<(ManifestEntry Entry, string? Tag)>();
        TableFile.Link(ReadTransitive(r, tamperA), refused);
        return refused;
    }

    private static JsonObject MarkerNode(string pin, string recorded = "3.0.8") => new() { ["package"] = "AuralizeBlazor", ["pin"] = pin, ["recorded"] = recorded };

    private static void AssertRefusedAtRead(Rig r, Action<JsonNode> tamperA) => Assert.Throws<TableFileIo.RefusedException>(() => ReadTransitive(r, tamperA));

    private static JsonArray TableMarkers(JsonNode node) => node["slot"]!["table"]!["externalPinsMoved"]!.AsArray();

    [Fact]
    public async Task Untouched_transitive_files_link()
    {
        await using var r = await TransitiveTables(TransitivePins.BFiles("3.0.9"), TransitivePins.AFiles(null));
        Assert.Empty(LinkRefused(r, null));
    }

    [Fact]
    public async Task A_stored_marker_set_that_differs_from_the_one_recomputed_from_the_dependencies_is_not_linked()
    {
        // A pins nothing and builds on a moved B: the inherited marker may not be dropped, changed or repeated.
        await using var r = await TransitiveTables(TransitivePins.BFiles("3.0.9"), TransitivePins.AFiles(null));
        Assert.Contains(LinkRefused(r, n => TableMarkers(n).Clear()), x => x.Entry == TransitivePins.LibA);
        Assert.Contains(LinkRefused(r, n => { TableMarkers(n).Clear(); TableMarkers(n).Add(MarkerNode("3.0.99")); }), x => x.Entry == TransitivePins.LibA);
        // The file was not changed by the refusal: the same bytes link.
        Assert.Empty(LinkRefused(r, null));
    }

    [Fact]
    public async Task A_marker_no_dependency_and_no_pin_gives_is_not_linked()
    {
        // B pins the package exactly and A nothing: A has no marker, and one written is not what the binder took. The marker names
        // a recorded version A does hold as a source, so only linking, with B's table, can tell.
        await using var r = await TransitiveTables(TransitivePins.BFiles("3.0.7"), TransitivePins.AFiles(null));
        Assert.Empty(LinkRefused(r, null));
        Assert.Contains(LinkRefused(r, n => TableMarkers(n).Add(MarkerNode("3.0.9", "3.0.7"))), x => x.Entry == TransitivePins.LibA);
    }

    [Fact]
    public async Task A_marker_for_a_package_the_table_pins_exactly_is_refused_whatever_a_dependency_pinned()
    {
        // A pins 3.0.7 exactly: B's moved pin is not A's, so A has no marker for the package, and the raw pins say so.
        await using var r = await TransitiveTables(TransitivePins.BFiles("3.0.9"), TransitivePins.AFiles("3.0.7"));
        Assert.Empty(LinkRefused(r, null));
        AssertRefusedAtRead(r, n => TableMarkers(n).Add(MarkerNode("3.0.9")));
    }

    [Fact]
    public async Task A_direct_pin_whose_table_is_not_a_direct_dependency_is_refused()
    {
        await using var r = await TransitiveTables(TransitivePins.BFiles("3.0.9"), TransitivePins.AFiles("3.0.7"));
        AssertRefusedAtRead(r, n =>
        {
            var table = n["slot"]!["table"]!;
            var sources = table["sources"]!.AsArray();
            var recorded = Enumerable.Range(0, sources.Count).Where(i => (string?)sources[i]!["external"] == "AuralizeBlazor").ToList();
            var deps = table["dependencies"]!.AsArray();
            foreach (var d in deps.Where(d => recorded.Contains((int)d!)).ToList()) deps.Remove(d);
        });
    }

    // ---------------- The reader at the file ----------------

    /// <summary>A direct moved pin needs the table it resolved as a direct dependency (review, round 2, item 2).</summary>
    [Fact]
    public async Task A_direct_moved_marker_whose_package_is_only_a_source_and_not_a_direct_dependency_is_refused()
    {
        var (r, node) = await MovedFile("3.0.9");
        await using var _ = r;
        var table = node["slot"]!["table"]!;
        var sources = table["sources"]!.AsArray();
        var index = Enumerable.Range(0, sources.Count).Single(i => (string?)sources[i]!["external"] == "AuralizeBlazor");
        var deps = table["dependencies"]!.AsArray();
        Assert.True(deps.Remove(deps.Single(d => (int)d! == index)));
        AssertRefused(node);
    }

    /// <summary>An external chain link says repository and version: they are the source package's, as persisted provenance.</summary>
    [Theory]
    [InlineData("repo", "other/Repo")]
    [InlineData("version", "9.9.9")]
    [InlineData("version", "3.0.7")]
    public async Task An_external_chain_link_that_disagrees_with_the_package_its_type_reference_points_to_is_refused(string field, string value)
    {
        await using var r = await MovedRepos("3.0.9", js: true);
        await Generate(r);
        var node = JsonNode.Parse(Ext(r))!;
        Read(node);
        var table = node["slot"]!["table"]!;
        var sources = table["sources"]!.AsArray();
        var changed = false;
        foreach (var c in table["components"]!.AsArray())
        {
            foreach (var l in c!["links"]!.AsArray())
            {
                var source = (int)l!["type"]!["source"]!;
                if (source < 0 || (string?)sources[source]!["external"] != "AuralizeBlazor") continue;
                l[field] = value;
                changed = true;
            }
        }
        Assert.True(changed);
        AssertRefused(node);
    }

    // ---------------- Round 3 (review 3b0b5f6f) ----------------

    [Fact]
    public async Task An_external_chain_link_must_point_to_the_table_the_binder_selects_for_the_package()
    {
        await using var r = await TransitiveTables(TransitivePins.BFiles("3.0.7"), TransitivePins.AFiles("3.0.9"));
        Assert.Empty(LinkRefused(r, null));
        var oldCommit = ExternalBases.Versions("AuralizeBlazor").Single(p => p.Version == "3.0.7").Commit;
        var refused = LinkRefused(r, n =>
        {
            var t = n["slot"]!["table"]!;
            var sources = t["sources"]!.AsArray();
            var older = Enumerable.Range(0, sources.Count).Single(i => (string?)sources[i]!["external"] == "AuralizeBlazor" && (string?)sources[i]!["commit"] == oldCommit);
            var chain = t["components"]!.AsArray().Single(c => (string?)c!["name"] == "AAudio")!["links"]!.AsArray();
            var auralizer = chain.Single(l => (string?)l!["display"] == "Auralizer")!;
            auralizer["type"]!["source"] = older;
            auralizer["version"] = "3.0.7";
        });
        Assert.Contains(refused, x => x.Entry == TransitivePins.LibA);
    }

    [Fact]
    public async Task A_direct_moved_marker_is_refused_when_the_binder_holds_neither_version_of_the_package()
    {
        await using var r = await TransitiveTables(TransitivePins.BFiles("3.0.7"), TransitivePins.AFiles("3.0.9"));
        var oldCommit = ExternalBases.Versions("AuralizeBlazor").Single(p => p.Version == "3.0.7").Commit;
        var refused = LinkRefused(r, n =>
        {
            var t = n["slot"]!["table"]!;
            var sources = t["sources"]!.AsArray();
            var older = Enumerable.Range(0, sources.Count).Single(i => (string?)sources[i]!["external"] == "AuralizeBlazor" && (string?)sources[i]!["commit"] == oldCommit);
            t["dependencies"]!.AsArray().Add(older);
        });
        Assert.Contains(refused, x => x.Entry == TransitivePins.LibA);
    }

    [Fact]
    public async Task A_stored_direct_marker_without_raw_pins_must_name_the_version_a_moved_pin_resolves_to()
    {
        await using var r = await TransitiveTables(TransitivePins.BFiles("3.0.7"), TransitivePins.AFiles("3.0.7"));
        var refused = LinkRefused(r, n =>
        {
            n["slot"]!["pins"] = null;
            TableMarkers(n).Add(MarkerNode("3.0.9", "3.0.7"));
        });
        Assert.Contains(refused, x => x.Entry == TransitivePins.LibA);
    }

    /// <summary>The generator and the reader call one function: a recorded pin whose package the binder holds at neither of two versions at level 1 is refused by both.</summary>
    [Fact]
    public void The_shared_rule_refuses_a_direct_recorded_pin_the_binder_does_not_hold()
    {
        var older = ExternalBases.Versions("AuralizeBlazor").Single(p => p.Version == "3.0.7").Table;
        var newer = ExternalBases.Versions("AuralizeBlazor").Single(p => p.Version == "3.0.8").Table;
        var pins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["AuralizeBlazor"] = "3.0.9" };
        Assert.Equal([EffectivePins.Moved], ExternalPins.Effective("test/LibA", pins, [newer]));
        Assert.Null(ExternalPins.Effective("test/LibA", pins, [newer, older]));
        // Without raw pins: the stored entry must be what the pin resolves to, for the table held.
        Assert.Equal([EffectivePins.Moved], ExternalPins.Effective("test/LibA", null, [newer], [EffectivePins.Moved]));
        Assert.Null(ExternalPins.Effective("test/LibA", null, [older], [new MovedPin("AuralizeBlazor", "3.0.9", "3.0.7")]));
        Assert.Null(ExternalPins.Effective("test/LibA", null, [older], [new MovedPin("AuralizeBlazor", "3.0.7", "3.0.7")]));
    }
}
