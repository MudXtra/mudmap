using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// A table is complete only when what it inherits through its pins is current (cross-review F1, F6), driven through
/// the daily table runs: a pinned table that is Ready at its commit but built against pins that no longer hold makes its
/// dependents not Ready, a rebuild of it at the same commit rebuilds them, and a release table's floating pin is
/// resolved again so a member a restore would give today is never called absent.
/// </summary>
public sealed partial class ComponentRecoveryTests
{
    private const string CoreWithTone = """
        namespace Core;
        public abstract class CoreBase : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public string? Class { get; set; } [Parameter] public string? Tone { get; set; } }
        public class CoreButton : CoreBase { [Parameter] public int Size { get; set; } }
        """;

    private static readonly ManifestEntry MidEntry = new("test/Mid", RepoKind.Library, ["src/Mid"], "MIT", ["Test.Mid"]);

    private static void CoreNextWithTone(Rig rig)
    {
        rig.Map.With("MudBlazor", CoreEntry.Repo, ("1.0.0", CoreRelease, true), ("1.0.1", CoreNext, true));
        rig.Codeload.Add(CoreEntry.Repo, CoreNext, ("src/Core/Core.csproj", TestRepo.Csproj()), ("src/Core/Base.cs", CoreWithTone), ("LICENSE", TestRepo.MitText));
    }

    // ---------------- F1: a pinned table Ready at its commit, built against pins that no longer hold ----------------

    private const string MidRelease = "6666666666666666666666666666666666666666";

    [Fact]
    public async Task F1_a_dependent_of_a_pinned_release_table_whose_own_pins_are_outdated_is_not_ready_and_is_rebuilt_when_that_table_is()
    {
        // Rel before Mid in the manifest: Rel is reached first in a run.
        await using var rig = await Start([CoreEntry, RelEntry, MidEntry]);
        (string, string)[] mid =
        [
            ("src/Mid/Mid.csproj", TestRepo.Csproj(extra: """<ItemGroup><PackageReference Include="MudBlazor" Version="1.0.*" /></ItemGroup>""")),
            ("src/Mid/Mid.cs", "namespace Mid;\npublic class MidButton : Core.CoreButton { }\n"),
            ("LICENSE", TestRepo.MitText),
        ];
        rig.Map.With("Test.Mid", MidEntry.Repo, ("1.0.0", MidRelease, true));
        rig.Codeload.Add(MidEntry.Repo, MidRelease, mid);
        rig.Codeload.Add(RelEntry.Repo, RelRelease, ("src/Rel/Rel.csproj", TestRepo.Csproj(extra: """<ItemGroup><PackageReference Include="Test.Mid" Version="1.0.*" /></ItemGroup>""")),
            ("src/Rel/Rel.cs", "namespace Rel;\npublic class RelButton : Mid.MidButton { }\n"), ("LICENSE", TestRepo.MitText));
        const string Tone = """{"component":"RelButton","repo":"test/Rel","member":"Tone"}""";
        await rig.RunAsync();
        AssertCategorical(Ask(rig.Tools, Tone));

        // Core 1.0.1 adds Tone, which Mid 1.0.0 (MudBlazor 1.0.*) now inherits; Mid's rebuild fails (its archive is gone),
        // so its release table is Ready at its commit but built against core 1.0.0.
        CoreNextWithTone(rig);
        rig.Codeload.Remove(MidEntry.Repo, MidRelease);
        await rig.RunAsync();
        AssertNotCategorical(Ask(rig.Tools, Tone));
        Assert.True(Labelled(Ask(rig.Tools, """{"component":"RelButton","repo":"test/Rel"}""")));
        Assert.NotEqual(("ready", 0, 0), Health(rig));

        // The archive is back: Mid is rebuilt against 1.0.1, Rel with it, and Tone is found.
        rig.Codeload.Add(MidEntry.Repo, MidRelease, mid);
        await rig.RunAsync();
        var found = Ask(rig.Tools, Tone);
        Assert.False(found.IsError, found.Text);
        Assert.False(Labelled(found), found.Text);
        Assert.Equal(("ready", 0, 0), Health(rig));
    }

    // ---------------- F6: a release table's floating pin moves ----------------

    [Fact]
    public async Task F6_a_release_tables_floating_pin_is_resolved_again_and_a_failed_rebuild_for_it_leaves_it_stale_not_final()
    {
        await using var rig = await Start();
        const string Tone = """{"component":"RelButton","repo":"test/Rel","member":"Tone"}""";
        await rig.RunAsync();
        AssertCategorical(Ask(rig.Tools, Tone));

        // Core 1.0.1 adds Tone; a restore of Rel 2.0.0 (MudBlazor 1.0.*) now gets it. The rebuild of Rel 2.0.0 fails.
        CoreNextWithTone(rig);
        rig.Codeload.Remove(RelEntry.Repo, RelRelease);
        await rig.RunAsync();
        var stale = Ask(rig.Tools, """{"component":"RelButton","repo":"test/Rel"}""");
        Assert.StartsWith("STALE:", stale.Text, StringComparison.Ordinal);
        AssertNotCategorical(Ask(rig.Tools, Tone));
        Assert.True(Health(rig).Stale > 0, $"health {Health(rig)}");

        // The archive is back: the release is rebuilt against 1.0.1 and Tone is found.
        rig.Codeload.Add(RelEntry.Repo, RelRelease, RelFiles);
        await rig.RunAsync();
        var found = Ask(rig.Tools, Tone);
        Assert.False(found.IsError, found.Text);
        Assert.False(Labelled(found), found.Text);
        Assert.Equal(("ready", 0, 0), Health(rig));
    }

    [Fact]
    public async Task F6_a_release_tables_floating_pin_that_moves_is_followed_in_the_next_run()
    {
        await using var rig = await Start();
        await rig.RunAsync();

        CoreNextWithTone(rig);
        await rig.RunAsync();
        var found = Ask(rig.Tools, """{"component":"RelButton","repo":"test/Rel","member":"Tone"}""");
        Assert.False(found.IsError, found.Text);
        Assert.Contains("MudBlazor 1.0.1", Ask(rig.Tools, """{"component":"RelButton","repo":"test/Rel"}""").Text, StringComparison.Ordinal);
    }
}
