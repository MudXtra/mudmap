using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// Nightly not settling (2026-12-15..17): a Partial version table whose partiality comes only from its pins was built again
/// on every release run with the same inputs, so its build stamps changed and the driver never settled. A Partial table at
/// the same commit with the same pins and no file failures is kept; one with file failures is still built again, so a
/// transient archive failure can recover.
/// </summary>
public sealed class PartialReuseTests
{
    private const string ExtRelease = "4444444444444444444444444444444444444444";
    private static readonly ManifestEntry ExtEntry = new("test/Ext", RepoKind.Library, ["src/Ext"], "MIT", ["Test.Ext"]);
    private static IReadOnlyList<ManifestEntry> Manifest => [ExtEntry, DepEntry];

    // A pin on a mapped library that NuGet does not list: the table is Partial from the pin alone (a pin on a recorded external
    // base at an unrecorded version no longer is: that table is Ready, see ExternalBasesTests).
    private static readonly (string, string)[] ExtFiles =
    [
        ("src/Ext/Ext.csproj", TestRepo.Csproj(extra: """<ItemGroup><PackageReference Include="Test.Dep" Version="1.0.0" /></ItemGroup>""")),
        ("src/Ext/ExtAudio.cs", "namespace Ext; public class ExtAudio : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int Loud { get; set; } }"),
        ("LICENSE", TestRepo.MitText),
    ];

    private static NuGetMap Map() => new NuGetMap().With("Test.Ext", ExtEntry.Repo, ("1.0.0", ExtRelease, true));

    private static async Task<ComponentTable> ReleaseRunAsync(TableStore store, Generator.Codeload codeload, ArchiveLimits? limits = null)
    {
        var s = Generator.Service(store, Map(), codeload, Manifest, limits: limits);
        await s.RunSlotAsync(ExtEntry, TableSlot.Release, null, CancellationToken.None);
        return store.Released(ExtEntry.Repo)!;
    }

    [Fact]
    public async Task A_partial_table_from_its_pins_alone_is_kept_when_built_again_from_the_same_inputs()
    {
        await using var codeload = (await Generator.Codeload.StartAsync()).Add(ExtEntry.Repo, ExtRelease, ExtFiles);
        var store = new TableStore();

        var first = await ReleaseRunAsync(store, codeload);
        Assert.True(first.State == TableState.Partial, $"{first.State}: {string.Join("; ", first.Problems)} | {string.Join("; ", first.Failures)}");
        Assert.Empty(first.Failures);

        var second = await ReleaseRunAsync(store, codeload);
        Assert.Equal(first.BuildId, second.BuildId);
        Assert.Same(first, second);
    }

    [Fact]
    public async Task A_partial_table_with_file_failures_is_still_built_again()
    {
        var big = ("src/Ext/Big.cs", "namespace Ext; public class Big { } // " + new string('x', 4096));
        await using var codeload = (await Generator.Codeload.StartAsync()).Add(ExtEntry.Repo, ExtRelease, [.. ExtFiles, big]);
        var store = new TableStore();
        var limits = new ArchiveLimits { MaxFileBytes = 3000 };

        var first = await ReleaseRunAsync(store, codeload, limits);
        Assert.True(first.State == TableState.Partial, $"{first.State}: {string.Join("; ", first.Problems)} | {string.Join("; ", first.Failures)}");
        Assert.NotEmpty(first.Failures);

        var second = await ReleaseRunAsync(store, codeload, limits);
        Assert.NotEqual(first.BuildId, second.BuildId);

        // The failure clears (the cap is lifted): the file is read and the table has no file failures.
        var third = await ReleaseRunAsync(store, codeload);
        Assert.NotEqual(second.BuildId, third.BuildId);
        Assert.Empty(third.Failures);
    }

    // codebringer review of 31f120f, finding 1: the dependency key names the table found, not the commit the pin asked for.
    private const string DepA = "5555555555555555555555555555555555555555";
    private const string DepB = "6666666666666666666666666666666666666666";
    private const string UseRelease = "8888888888888888888888888888888888888888";
    private static readonly ManifestEntry DepEntry = new("test/Dep", RepoKind.Library, ["src/Dep"], "MIT", ["Test.Dep"]);
    private static readonly ManifestEntry UseEntry = new("test/Use", RepoKind.Library, ["src/Use"], "MIT", ["Test.Use"]);
    private static readonly IReadOnlyList<ManifestEntry> PinManifest = [DepEntry, UseEntry];

    private static NuGetMap PinMap(string depCommit) => new NuGetMap().With("Test.Dep", DepEntry.Repo, ("1.0.0", depCommit, true))
        .With("Test.Use", UseEntry.Repo, ("2.0.0", UseRelease, true));

    private static async Task<ComponentTable> RunAsync(TableStore store, Generator.Codeload codeload, ManifestEntry e, string depCommit)
    {
        var s = Generator.Service(store, PinMap(depCommit), codeload, PinManifest);
        await s.RunSlotAsync(e, TableSlot.Release, null, CancellationToken.None);
        return store.Released(e.Repo)!;
    }

    [Fact]
    public async Task A_partial_table_is_built_again_when_its_pin_comes_back_to_the_commit_of_the_table_it_found()
    {
        await using var codeload = (await Generator.Codeload.StartAsync())
            .Add(DepEntry.Repo, DepA, ("src/Dep/Dep.csproj", TestRepo.Csproj()),
                ("src/Dep/DepButton.cs", "namespace Dep; public class DepButton : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int Size { get; set; } }"),
                ("LICENSE", TestRepo.MitText))
            .Add(UseEntry.Repo, UseRelease,
                ("src/Use/Use.csproj", TestRepo.Csproj(extra: """<ItemGroup><PackageReference Include="Test.Dep" Version="1.0.0" /></ItemGroup>""")),
                ("src/Use/UseButton.cs", "namespace Use; public class UseButton : Dep.DepButton { [Parameter] public bool Glow { get; set; } }"),
                ("LICENSE", TestRepo.MitText));
        var store = new TableStore();
        var dep = await RunAsync(store, codeload, DepEntry, DepA);
        Assert.Equal(TableState.Ready, dep.State);

        // NuGet names commit B for Test.Dep 1.0.0: the table found is A's, so the dependent is Partial, with no file failures.
        var first = await RunAsync(store, codeload, UseEntry, DepB);
        Assert.True(first.State == TableState.Partial, $"{first.State}: {string.Join("; ", first.Problems)}");
        Assert.Empty(first.Failures);

        // It names A again: the same dependency table (same commit, state and build) is now complete, so the dependent is built again, Ready.
        var second = await RunAsync(store, codeload, UseEntry, DepA);
        Assert.Same(dep, store.Released(DepEntry.Repo));
        Assert.NotEqual(first.BuildId, second.BuildId);
        Assert.True(second.State == TableState.Ready, $"{second.State}: {string.Join("; ", second.Problems)}");
    }

    // codebringer review of 6a3c4f9: a Partial table an older v2 generator wrote has a key with no completeness part. If its
    // pin has recovered by the first corrected run, the corrected key equals that legacy key, and the stale Partial was kept.
    [Fact]
    public async Task A_legacy_keyed_partial_table_is_built_again_when_its_pin_has_recovered_by_the_first_corrected_run()
    {
        await using var codeload = (await Generator.Codeload.StartAsync())
            .Add(DepEntry.Repo, DepA, ("src/Dep/Dep.csproj", TestRepo.Csproj()),
                ("src/Dep/DepButton.cs", "namespace Dep; public class DepButton : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int Size { get; set; } }"),
                ("LICENSE", TestRepo.MitText))
            .Add(UseEntry.Repo, UseRelease,
                ("src/Use/Use.csproj", TestRepo.Csproj(extra: """<ItemGroup><PackageReference Include="Test.Dep" Version="1.0.0" /></ItemGroup>""")),
                ("src/Use/UseButton.cs", "namespace Use; public class UseButton : Dep.DepButton { [Parameter] public bool Glow { get; set; } }"),
                ("LICENSE", TestRepo.MitText));
        var store = new TableStore();
        var dep = await RunAsync(store, codeload, DepEntry, DepA);
        Assert.Equal(TableState.Ready, dep.State);

        // The older generator's run: NuGet names B, the table found is A's, so the dependent is Partial with no file failures.
        var first = await RunAsync(store, codeload, UseEntry, DepB);
        Assert.True(first.State == TableState.Partial, $"{first.State}: {string.Join("; ", first.Problems)}");
        Assert.Empty(first.Failures);
        // What that generator stored: the key up to the missing pins, with no completeness part.
        var slot = store.VersionDeps.Keys.Single(k => k.Repo == UseEntry.Repo);
        var stored = store.VersionDeps[slot];
        var cut = stored.IndexOf("|incomplete:", StringComparison.Ordinal);
        store.VersionDeps[slot] = cut < 0 ? stored : stored[..cut];

        // The first corrected run, with the pin naming A again: the stale Partial is not kept.
        var second = await RunAsync(store, codeload, UseEntry, DepA);
        Assert.Same(dep, store.Released(DepEntry.Repo));
        Assert.NotEqual(first.BuildId, second.BuildId);
        Assert.True(second.State == TableState.Ready, $"{second.State}: {string.Join("; ", second.Problems)}");
    }
}
