using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The libraries of the transitive moved-pin tests (mm-external-pins, fix 1): LibA builds on LibB, and LibB builds on the
/// recorded AuralizeBlazor. A moved pin's doubt follows the table whose class names the external base.
/// </summary>
internal static class TransitivePins
{
    public const string BRelease = "5555555555555555555555555555555555555555";
    public const string ARelease = "6666666666666666666666666666666666666666";
    public static readonly ManifestEntry LibB = new("test/LibB", RepoKind.Library, ["src/LibB"], "MIT", ["Test.LibB"]);
    public static readonly ManifestEntry LibA = new("test/LibA", RepoKind.Library, ["src/LibA"], "MIT", ["Test.LibA"]);

    private const string BSource = """
        namespace LibB;
        public class BAudio : AuralizeBlazor.Auralizer { [Parameter] public int BLoud { get; set; } }
        """;

    private const string ASource = """
        namespace LibA;
        public class AAudio : LibB.BAudio { [Parameter] public int ALoud { get; set; } }
        public class AOther : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int Plain { get; set; } }
        """;

    private const string ADirectSource = """
        namespace LibA;
        public class ADirect : AuralizeBlazor.Auralizer { [Parameter] public int DLoud { get; set; } }
        """;

    private static string Package(string id, string version) => $"""<PackageReference Include="{id}" Version="{version}" />""";

    /// <summary>LibB pins AuralizeBlazor <paramref name="bPin"/> (and BlazorJS, the base of Auralizer); LibA pins LibB and, when given, AuralizeBlazor at <paramref name="aPin"/>.</summary>
    public static (string, string)[] BFiles(string bPin) =>
    [
        ("src/LibB/LibB.csproj", TestRepo.Csproj(extra: $"<ItemGroup>{Package("AuralizeBlazor", bPin)}{Package("BlazorJS", "2.3.0")}</ItemGroup>")),
        ("src/LibB/B.cs", BSource), ("LICENSE", TestRepo.MitText),
    ];

    public static (string, string)[] AFiles(string? aPin) =>
    [
        ("src/LibA/LibA.csproj", TestRepo.Csproj(extra: $"<ItemGroup>{Package("Test.LibB", "1.0.0")}{(aPin is null ? "" : Package("AuralizeBlazor", aPin) + Package("BlazorJS", "2.3.0"))}</ItemGroup>")),
        ("src/LibA/A.cs", ASource), ("src/LibA/D.cs", aPin is null ? "namespace LibA;" : ADirectSource),
        ("LICENSE", TestRepo.MitText),
    ];

        public const string Stale = "STALE: the members AAudio inherits from AuralizeBlazor are recorded from 3.0.8; test/LibB 1.0.0, which it builds on, pins 3.0.9.";

    private static ComponentAnswer Ask(ComponentTools tools, string json) => tools.Run(ComponentTools.ApiTool, JsonNode.Parse(json)!.AsObject());

    public const string StaleOwn = "STALE: the members AAudio inherits from AuralizeBlazor are recorded from 3.0.8; this release pins 3.0.9.";

    /// <summary>
    /// <paramref name="viaB"/>: the pin that won is LibB's (A pins nothing on the package); otherwise it is A's own. A pin that
    /// is exact for the version A's universe bound clears the doubt, whatever LibB declared.
    /// </summary>
    public static void Check(ComponentTools tools, bool audioDoubt, bool directDoubt, bool viaB)
    {
        var audio = Ask(tools, """{"component":"AAudio","repo":"test/LibA"}""");
        Assert.False(audio.IsError, audio.Text);
        Assert.Equal(audioDoubt && viaB, audio.Text.StartsWith(Stale, StringComparison.Ordinal));
        Assert.Equal(audioDoubt && !viaB, audio.Text.StartsWith(StaleOwn, StringComparison.Ordinal));
        Assert.Equal(audioDoubt, audio.Text.Contains("STALE", StringComparison.Ordinal));
        var miss = Ask(tools, """{"component":"AAudio","repo":"test/LibA","member":"Nope"}""");
        Assert.True(miss.IsError, miss.Text);
        Assert.Equal(audioDoubt, miss.Text.Contains("not a confirmed not-found", StringComparison.Ordinal));
        Assert.Equal(!audioDoubt, miss.Text.Contains("Nope is not a parameter, event or method of AAudio", StringComparison.Ordinal));
        // A component of the same table off that chain is never doubtful.
        var other = Ask(tools, """{"component":"AOther","repo":"test/LibA","member":"Nope"}""");
        Assert.DoesNotContain("STALE", other.Text, StringComparison.Ordinal);
        Assert.Contains("Nope is not a parameter, event or method of AOther", other.Text, StringComparison.Ordinal);
        // The component A holds directly on the package is doubtful exactly when A's own pin moved.
        var direct = Ask(tools, """{"component":"ADirect","repo":"test/LibA"}""");
        if (direct.IsError) Assert.False(directDoubt, direct.Text);
        else Assert.Equal(directDoubt, direct.Text.Contains("STALE", StringComparison.Ordinal));
        CheckLists(tools, audioDoubt, directDoubt, viaB);
    }

    private static ComponentAnswer List(ComponentTools tools, JsonObject args) => tools.Run(ComponentTools.ListTool, args);

    /// <summary>
    /// Both list forms label a component whose chain is doubtful and no sibling (fix 2): the selected repository's list and the
    /// cross-library name search; a row that is doubtful is marked STALE, a preamble line says why, and the sibling is not marked.
    /// </summary>
    public static void CheckLists(ComponentTools tools, bool audioDoubt, bool directDoubt, bool viaB)
    {
        var repo = List(tools, new JsonObject { ["repo"] = LibA.Repo }).Text.Split('\n');
        Assert.Equal(audioDoubt, repo.Any(l => l.StartsWith("  AAudio · base BAudio", StringComparison.Ordinal) && l.EndsWith(" · STALE", StringComparison.Ordinal)));
        Assert.Contains(repo, l => l.StartsWith("  AOther · base ", StringComparison.Ordinal) && !l.Contains("STALE", StringComparison.Ordinal));
        var count = (audioDoubt ? 1 : 0) + (directDoubt ? 1 : 0);
        Assert.Equal(count > 0, repo.Any(l => l.StartsWith($"STALE: {count} of the components below (marked STALE) inherit", StringComparison.Ordinal)));
        // A pin of a table the component builds on says whose it is; A's own pin does not.
        Assert.Equal(audioDoubt && viaB, repo.Any(l => l.Contains("pinned 3.0.9 by test/LibB 1.0.0", StringComparison.Ordinal)));
        Assert.Equal(audioDoubt && !viaB, repo.Any(l => l.Contains("pinned 3.0.9", StringComparison.Ordinal) && !l.Contains(" by test/LibB", StringComparison.Ordinal)));
        var search = List(tools, new JsonObject { ["query"] = "Audio" }).Text.Split('\n');
        Assert.Equal(audioDoubt, search.Any(l => l.StartsWith("  AAudio · test/LibA", StringComparison.Ordinal) && l.EndsWith(" · STALE", StringComparison.Ordinal)));
        Assert.Contains(search, l => l.StartsWith("  AAudio · test/LibA", StringComparison.Ordinal));
        var other = List(tools, new JsonObject { ["query"] = "Other" }).Text;
        Assert.DoesNotContain("STALE", other, StringComparison.Ordinal);
    }

    /// <summary>The scenarios: LibB's pin, LibA's pin (null: none), whether AAudio is doubtful, whether ADirect is, whether the pin that won is LibB's.</summary>
    public static TheoryData<string, string?, bool, bool, bool> Scenarios() => new()
    {
        // B moved, A does not pin the package: A's universe takes the package from B, so AAudio is doubtful by B's pin.
        { "3.0.9", null, true, false, true },
        // B moved, A pins it exactly: A's universe binds A's exact 3.0.7, so AAudio is exact; so is A's own direct class.
        { "3.0.9", "3.0.7", false, false, false },
        // B exact, A moved: A's pin is the nearest, so AAudio binds the fallback and is doubtful by A's pin; so is A's direct class.
        { "3.0.7", "3.0.9", true, true, false },
    };
}

public sealed partial class ComponentRecoveryTests
{
    private static async Task<Rig> StartTransitive(string bPin, string? aPin)
    {
        var rig = await Start([CoreEntry, TransitivePins.LibB, TransitivePins.LibA]);
        rig.Map.With("Test.LibB", TransitivePins.LibB.Repo, ("1.0.0", TransitivePins.BRelease, true)).With("Test.LibA", TransitivePins.LibA.Repo, ("1.0.0", TransitivePins.ARelease, true));
        rig.Codeload.Add(TransitivePins.LibB.Repo, TransitivePins.BRelease, TransitivePins.BFiles(bPin)).Add(TransitivePins.LibA.Repo, TransitivePins.ARelease, TransitivePins.AFiles(aPin));
        await rig.RunAsync();
        return rig;
    }

    [Theory]
    [MemberData(nameof(TransitivePins.Scenarios), MemberType = typeof(TransitivePins))]
    public async Task A_moved_pin_is_the_one_of_the_version_the_answering_tables_universe_bound(string bPin, string? aPin, bool audioDoubt, bool directDoubt, bool viaB)
    {
        await using var rig = await StartTransitive(bPin, aPin);
        Assert.Equal(TableState.Ready, rig.Snapshot.Repos[TransitivePins.LibA.Repo].ReleaseTable!.State);
        TransitivePins.Check(rig.Tools, audioDoubt, directDoubt, viaB);
    }
}

public sealed partial class TableFileTests
{
    private static readonly IReadOnlyList<ManifestEntry> TransitiveManifest = [CoreEntry, TransitivePins.LibB, TransitivePins.LibA];

    /// <summary>The table files of core, LibB and LibA built from the given files, indexed.</summary>
    private static async Task<Rig> TransitiveTables((string, string)[] bFiles, (string, string)[] aFiles)
    {
        var codeload = (await Generator.Codeload.StartAsync()).Add(CoreEntry.Repo, CoreRelease, CoreFiles)
            .Add(TransitivePins.LibB.Repo, TransitivePins.BRelease, bFiles)
            .Add(TransitivePins.LibA.Repo, TransitivePins.ARelease, aFiles);
        var map = new NuGetMap().With("MudBlazor", CoreEntry.Repo, ("1.0.0", CoreRelease, true))
            .With("Test.LibB", TransitivePins.LibB.Repo, ("1.0.0", TransitivePins.BRelease, true))
            .With("Test.LibA", TransitivePins.LibA.Repo, ("1.0.0", TransitivePins.ARelease, true));
        var r = new Rig(TestTables.NewFolder("mudmaps-tf-tables-"), map, codeload);
        foreach (var e in TransitiveManifest)
        {
            var (code, _, err) = await RunWith(TransitiveManifest, r, ["table", "--out", r.Dir, "--repo", e.Repo, "--slot", "release"]);
            Assert.True(code == 0, $"{e.Repo}: {code} {err}");
        }
        var (icode, _, ierr) = await RunWith(TransitiveManifest, r, ["index", "--out", r.Dir]);
        Assert.True(icode == 0, ierr);
        return r;
    }

    /// <summary>The same scenarios after the table files: LibA's file refers to LibB's table, which holds its own marker.</summary>
    [Theory]
    [MemberData(nameof(TransitivePins.Scenarios), MemberType = typeof(TransitivePins))]
    public async Task A_moved_pin_of_a_dependency_survives_the_table_files_and_decides_the_same_answers(string bPin, string? aPin, bool audioDoubt, bool directDoubt, bool viaB)
    {
        await using var r = await TransitiveTables(TransitivePins.BFiles(bPin), TransitivePins.AFiles(aPin));
        var (loader, tables) = Loader(r, manifest: TransitiveManifest);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Empty(loader.LastRefused);
        var a = tables.Snapshot.Repos[TransitivePins.LibA.Repo].ReleaseTable!;
        Assert.Equal(TableState.Ready, a.State);
        // A's markers are its effective resolution: its own moved pin, or the one of the dependency its universe took the package from.
        Assert.Equal(audioDoubt || directDoubt ? [new MovedPin("AuralizeBlazor", "3.0.9", "3.0.8")] : [], a.ExternalPinsMoved);
        // LibB's own marker is read back from LibB's file, on the table LibA refers to.
        var b = a.Dependencies.Single(d => d.Repo == TransitivePins.LibB.Repo);
        Assert.Equal(bPin == "3.0.9" ? [new MovedPin("AuralizeBlazor", "3.0.9", "3.0.8")] : [], b.ExternalPinsMoved);
        TransitivePins.Check(new ComponentTools(tables, Options.Create(new ComponentOptions { Enabled = true })), audioDoubt, directDoubt, viaB);
    }
}
