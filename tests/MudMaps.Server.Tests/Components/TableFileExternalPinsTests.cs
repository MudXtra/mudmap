using System.Text;
using System.Text.Json.Nodes;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>The moved external pins of a table (mm-external-pins) in the table file: written, read back whole, and refused when they do not hold.</summary>
public sealed partial class TableFileTests
{
    private const string MovedSource = """
        namespace Ext;
        public class ExtAudio : AuralizeBlazor.Auralizer { [Parameter] public int Loud { get; set; } }
        public class ExtButton : Core.CoreButton { [Parameter] public bool Glow { get; set; } }
        public class ExtTrack : AuralizeBlazor.AuralizerTrack { }
        """;

    /// <summary><paramref name="js"/>: also pins BlazorJS (the base of Auralizer), so ExtAudio is a component; without it the table has no BlazorJS source.</summary>
    private static (string, string)[] MovedFiles(string pin, bool js) =>
    [
        ("src/Ext/Ext.csproj", TestRepo.Csproj(extra: $"""<ItemGroup><PackageReference Include="MudBlazor" Version="1.0.*" /><PackageReference Include="AuralizeBlazor" Version="{pin}" />{(js ? """<PackageReference Include="BlazorJS" Version="2.3.0" />""" : "")}</ItemGroup>""")),
        ("src/Ext/ExtButton.cs", MovedSource), ("LICENSE", TestRepo.MitText),
    ];

    private static async Task<Rig> MovedRepos(string pin = "3.0.9", bool js = false)
    {
        var codeload = (await Generator.Codeload.StartAsync()).Add(CoreEntry.Repo, CoreRelease, CoreFiles).Add(ExtEntry.Repo, ExtRelease, MovedFiles(pin, js));
        var map = new NuGetMap().With("MudBlazor", CoreEntry.Repo, ("1.0.0", CoreRelease, true)).With("Test.Ext", ExtEntry.Repo, ("2.0.0", ExtRelease, true));
        return new Rig(TestTables.NewFolder("mudmaps-tf-tables-"), map, codeload);
    }

    [Fact]
    public async Task The_moved_pins_of_a_table_survive_the_file_and_its_answers_are_the_cycles()
    {
        await using var r = await MovedRepos(js: true);
        await Generate(r);
        var (loader, tables) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Empty(loader.LastRefused);

        var ext = tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!;
        Assert.Equal(TableState.Ready, ext.State);
        Assert.Equal([new MovedPin("AuralizeBlazor", "3.0.9", "3.0.8")], ext.ExternalPinsMoved);
        // The file says it as data: an array of the three facts.
        var entry = JsonNode.Parse(Ext(r))!["slot"]!["table"]!["externalPinsMoved"]!.AsArray().Single()!;
        Assert.Equal(("AuralizeBlazor", "3.0.9", "3.0.8"), (entry["package"]!.GetValue<string>(), entry["pin"]!.GetValue<string>(), entry["recorded"]!.GetValue<string>()));

        var store = await Generator.BuildAllAsync(new TableStore(), r.Map, r.Codeload, Manifest, clock: TimeProvider.System);
        var memory = new Fixed(Generator.Snapshot(Manifest, store, DateTimeOffset.UtcNow));
        var tools = new ComponentTools(tables, Microsoft.Extensions.Options.Options.Create(new ComponentOptions { Enabled = true }));
        var memoryTools = new ComponentTools(memory, Microsoft.Extensions.Options.Options.Create(new ComponentOptions { Enabled = true }));
        foreach (var args in new[] { """{"component":"ExtAudio"}""", """{"component":"ExtAudio","member":"Nope"}""", """{"component":"ExtButton","member":"Nope"}""", """{"component":"ExtTrack"}""", """{"component":"Nope"}""" })
        {
            var fromFile = tools.Run("component_api", JsonNode.Parse(args)!.AsObject());
            Assert.Equal(memoryTools.Run("component_api", JsonNode.Parse(args)!.AsObject()).Text, fromFile.Text);
        }
        // A class that is no component under the recorded version but reaches the moved package: its not-found is not confirmed, after the file as in memory.
        Assert.Equal(["ExtTrack"], ext.ExternalPinNonComponents.Select(t => t.Name));
        Assert.Contains("this is not a confirmed not-found.", tools.Run("component_api", JsonNode.Parse("""{"component":"ExtTrack"}""")!.AsObject()).Text, StringComparison.Ordinal);
        Assert.StartsWith("STALE: the members ExtAudio inherits from AuralizeBlazor are recorded from 3.0.8; this release pins 3.0.9.",
            tools.Run("component_api", JsonNode.Parse("""{"component":"ExtAudio"}""")!.AsObject()).Text, StringComparison.Ordinal);
    }

    /// <summary>Two recorded versions of one package: each table reads back its own version's types, linked by id and commit.</summary>
    [Theory]
    [InlineData("3.0.7")]
    [InlineData("3.0.8")]
    public async Task A_pin_on_either_recorded_version_reads_back_the_types_of_that_version(string pin)
    {
        await using var r = await MovedRepos(pin, js: true);
        await Generate(r);
        var (loader, tables) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Empty(loader.LastRefused);
        var ext = tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!;
        Assert.Empty(ext.ExternalPinsMoved);
        var expected = ExternalBases.Versions("AuralizeBlazor").Single(p => p.Version == pin);
        Assert.Same(expected.Table, ext.Dependencies.Single(d => d.Commit == expected.Commit));
        var text = new ComponentTools(tables, Microsoft.Extensions.Options.Options.Create(new ComponentOptions { Enabled = true }))
            .Run("component_api", JsonNode.Parse("""{"component":"ExtAudio"}""")!.AsObject()).Text;
        Assert.DoesNotContain("STALE", text, StringComparison.Ordinal);
        Assert.Contains($"package {pin} (", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_table_with_no_moved_pin_writes_an_empty_list_and_reads_back_empty()
    {
        await using var r = await MovedRepos("3.0.7");
        await Generate(r);
        Assert.Empty(JsonNode.Parse(Ext(r))!["slot"]!["table"]!["externalPinsMoved"]!.AsArray());
        var (loader, tables) = Loader(r);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Empty(loader.LastRefused);
        Assert.Empty(tables.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!.ExternalPinsMoved);
    }

    public static TheoryData<string, string, string, string> BadMoved() => new()
    {
        { "a package that is not recorded", "Nope", "3.0.9", "3.0.7" },
        { "a recorded version that is not recorded", "AuralizeBlazor", "3.0.9", "9.9.9" },
        { "a pin the sanitizer would change", "AuralizeBlazor", " 3.0.9", "3.0.8" },
        { "a pin with a control character", "AuralizeBlazor", "3.0.9\u0007", "3.0.8" },
        { "a recorded version whose commit is not a source of the table", "AuralizeBlazor", "3.0.9", "3.0.7" },
        { "a package recorded but with no source in the table", "BlazorJS", "2.3.1", "2.3.0" },
    };

    [Theory]
    [MemberData(nameof(BadMoved))]
    public async Task A_file_with_a_moved_pin_that_does_not_hold_is_refused(string name, string package, string pin, string recorded)
    {
        await using var r = await MovedRepos();
        await Generate(r);
        var node = JsonNode.Parse(Ext(r))!;
        var list = node["slot"]!["table"]!["externalPinsMoved"]!.AsArray();
        list.Clear();
        list.Add(new JsonObject { ["package"] = package, ["pin"] = pin, ["recorded"] = recorded });
        var e = Assert.Throws<TableFileIo.RefusedException>(() => TableFile.ReadVersion(Encoding.UTF8.GetBytes(node.ToJsonString()), ExtEntry, "2.0.0"));
        Assert.True(e.Message.Length > 0, name);
    }

    [Fact]
    public async Task A_file_with_more_moved_pins_than_the_dependency_cap_is_refused()
    {
        await using var r = await MovedRepos();
        await Generate(r);
        var node = JsonNode.Parse(Ext(r))!;
        var list = node["slot"]!["table"]!["externalPinsMoved"]!.AsArray();
        for (var i = 0; i < TableFile.MaxDependencies + 1; i++) list.Add(new JsonObject { ["package"] = "AuralizeBlazor", ["pin"] = "3.0.9", ["recorded"] = "3.0.8" });
        Assert.Throws<TableFileIo.RefusedException>(() => TableFile.ReadVersion(Encoding.UTF8.GetBytes(node.ToJsonString()), ExtEntry, "2.0.0"));
    }

    [Fact]
    public async Task The_control_file_reads_whole()
    {
        await using var r = await MovedRepos();
        await Generate(r);
        Assert.Equal("2.0.0", TableFile.ReadVersion(File.ReadAllBytes(Path.Combine(r.Dir, ExtVersionFile)), ExtEntry, "2.0.0").Tag);
    }

    // ---------------- Fix 4: the markers are what the raw pins give ----------------

    private static async Task<(Rig R, JsonNode Node)> MovedFile(string pin)
    {
        var r = await MovedRepos(pin);
        await Generate(r);
        var node = JsonNode.Parse(Ext(r))!;
        Assert.NotNull(node["slot"]!["pins"]);
        return (r, node);
    }

    private static JsonArray Markers(JsonNode node) => node["slot"]!["table"]!["externalPinsMoved"]!.AsArray();

    private static JsonObject Marker(string package, string pin, string recorded) => new() { ["package"] = package, ["pin"] = pin, ["recorded"] = recorded };

    private static void Read(JsonNode node) => TableFile.ReadVersion(Encoding.UTF8.GetBytes(node.ToJsonString()), ExtEntry, "2.0.0");

    private static void AssertRefused(JsonNode node) => Assert.Throws<TableFileIo.RefusedException>(() => Read(node));

    [Fact]
    public async Task A_file_that_carries_its_raw_pins_reads_when_the_markers_are_exactly_the_moved_ones()
    {
        var (moved, node) = await MovedFile("3.0.9");
        await using var _ = moved;
        Read(node);
        var (exact, node2) = await MovedFile("3.0.8");
        await using var __ = exact;
        Read(node2);
    }

    [Fact]
    public async Task A_marker_for_an_exact_pin_is_refused()
    {
        var (r, node) = await MovedFile("3.0.8");
        await using var _ = r;
        Markers(node).Add(Marker("AuralizeBlazor", "3.0.8", "3.0.8"));
        AssertRefused(node);
    }

    [Fact]
    public async Task A_missing_marker_for_a_raw_pin_that_moved_is_refused()
    {
        var (r, node) = await MovedFile("3.0.9");
        await using var _ = r;
        Markers(node).Clear();
        AssertRefused(node);
    }

    [Fact]
    public async Task A_duplicate_marker_is_refused()
    {
        var (r, node) = await MovedFile("3.0.9");
        await using var _ = r;
        Markers(node).Add(Marker("AuralizeBlazor", "3.0.9", "3.0.8"));
        AssertRefused(node);
    }

    [Theory]
    [InlineData("AuralizeBlazor", "3.0.99", "3.0.8")]
    [InlineData("AuralizeBlazor", "3.0.9", "3.0.7")]
    [InlineData("BlazorJS", "2.3.1", "2.3.0")]
    public async Task A_marker_that_is_not_the_one_the_raw_pin_gives_is_refused(string package, string pin, string recorded)
    {
        var (r, node) = await MovedFile("3.0.9");
        await using var _ = r;
        Markers(node).Clear();
        Markers(node).Add(Marker(package, pin, recorded));
        AssertRefused(node);
    }

    /// <summary>A slot without raw pins cannot be compared with them; its markers are still unique and each has its source.</summary>
    [Fact]
    public async Task A_slot_with_no_raw_pins_still_refuses_duplicate_markers_and_markers_without_a_source_and_reads_a_clean_one()
    {
        var (r, node) = await MovedFile("3.0.9");
        await using var _ = r;
        node["slot"]!["pins"] = null;
        Read(node);
        Markers(node).Add(Marker("AuralizeBlazor", "3.0.9", "3.0.8"));
        AssertRefused(node);
        Markers(node).Clear();
        Markers(node).Add(Marker("AuralizeBlazor", "3.0.9", "3.0.7"));
        AssertRefused(node);
    }
}
