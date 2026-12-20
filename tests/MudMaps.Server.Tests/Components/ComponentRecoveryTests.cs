using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// Failure and recovery of the table runs (cross-review findings 1 to 3), after: a NuGet check that
/// fails or hangs, a table built Partial at an unchanged commit, and a release build that fails. Each test drives the
/// failure through daily runs over one table state, then the recovery. NuGet is a frozen map (or a fake server for the
/// reader), codeload a fake on 127.0.0.1.
/// </summary>
public sealed partial class ComponentRecoveryTests
{
    private const string CoreRelease = "2222222222222222222222222222222222222222";
    private const string RelRelease = "4444444444444444444444444444444444444444";

    private const string CoreSource = """
        namespace Core;
        public abstract class CoreBase : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public string? Class { get; set; } }
        public class CoreButton : CoreBase { [Parameter] public int Size { get; set; } }
        """;

    private const string RelSource = """
        namespace Rel;
        public class RelButton : Core.CoreButton { [Parameter] public bool Glow { get; set; } }
        public class RelPlain : Microsoft.AspNetCore.Components.ComponentBase { }
        """;

    private static readonly string RelCsproj = TestRepo.Csproj(extra: """<ItemGroup><PackageReference Include="MudBlazor" Version="1.0.*" /></ItemGroup>""");

    private static readonly ManifestEntry CoreEntry = new(ComponentManifest.CoreRepo, RepoKind.Library, ["src/Core"], "MIT", ["MudBlazor"]);
    private static readonly ManifestEntry RelEntry = new("test/Rel", RepoKind.Library, ["src/Rel"], "MIT", ["Test.Rel"]);
    private static readonly IReadOnlyList<ManifestEntry> DefaultManifest = [CoreEntry, RelEntry];

    private static readonly (string, string)[] CoreFiles = [("src/Core/Core.csproj", TestRepo.Csproj()), ("src/Core/Base.cs", CoreSource), ("LICENSE", TestRepo.MitText)];
    private static readonly (string, string)[] RelFiles = [("src/Rel/Rel.csproj", RelCsproj), ("src/Rel/Rel.cs", RelSource), ("LICENSE", TestRepo.MitText)];

    /// <summary>A NuGet source that can be made to fail for one package, as an outage would (security review N-8).</summary>
    private sealed class Switchable(INuGetSource inner) : INuGetSource
    {
        public HashSet<string> Down { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Packages whose flat-container index answers 404 or lists no stable version: both read as no versions.</summary>
        public HashSet<string> Empty { get; } = new(StringComparer.OrdinalIgnoreCase);

        private void Check(string id)
        {
            if (Down.Contains(id)) throw new NuGetCheckException(NuGetReasons.NoAnswer);
        }

        public Task<IReadOnlyList<string>> StableVersionsAsync(string id, CancellationToken ct)
        {
            Check(id);
            return Empty.Contains(id) ? Task.FromResult<IReadOnlyList<string>>([]) : inner.StableVersionsAsync(id, ct);
        }

        public Task<bool> ListedAsync(string id, string version, CancellationToken ct)
        {
            Check(id);
            return inner.ListedAsync(id, version, ct);
        }

        public Task<string> CommitAsync(string id, string version, string repo, CancellationToken ct)
        {
            Check(id);
            return inner.CommitAsync(id, version, repo, ct);
        }
    }

    /// <summary>The tables of one table directory as the daily runs build them, and the tools reading them.</summary>
    private sealed class Rig : IAsyncDisposable, IComponentSnapshotSource
    {
        public required Generator.Codeload Codeload { get; init; }
        public required NuGetMap Map { get; init; }
        public required Switchable NuGet { get; init; }
        public IReadOnlyList<ManifestEntry> Manifest { get; init; } = DefaultManifest;
        public TableStore Store { get; } = new();
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 11, 27, 9, 30, 0, TimeSpan.Zero));

        private bool _ran;
        private DateTimeOffset _listedAt;

        /// <summary>The snapshot the server would publish now: listed at the last run, aged as its loader ages it (F10).</summary>
        public ComponentsSnapshot Snapshot
        {
            get
            {
                var checks = Store.ReleaseChecks.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                Freshness.Age(Store, _ => _listedAt, Clock.GetUtcNow());
                var snap = Generator.Snapshot(Manifest, Store, Clock.GetUtcNow());
                Store.ReleaseChecks.Clear();
                foreach (var (k, v) in checks) Store.ReleaseChecks[k] = v;
                return snap;
            }
        }

        public ComponentTools Tools => new(this, Options.Create(new ComponentOptions { Enabled = true }));

        public int CodeloadCalls(string repo) => Codeload.Server.Requests.Count(r => r.Path.StartsWith("/" + repo + "/", StringComparison.Ordinal));

        /// <summary>One daily run, a day after the last: every library's release, then the versions its pins need, then the index.</summary>
        public async Task RunAsync()
        {
            if (_ran) Clock.Advance(TimeSpan.FromDays(1));
            await Generator.BuildAllAsync(Store, NuGet, Codeload, Manifest, clock: Clock);
            _ran = true;
            _listedAt = Clock.GetUtcNow();
        }

        public ValueTask DisposeAsync() => Codeload.DisposeAsync();
    }

    private static async Task<Rig> Start(IReadOnlyList<ManifestEntry>? manifest = null)
    {
        var codeload = await Generator.Codeload.StartAsync();
        codeload.Add(CoreEntry.Repo, CoreRelease, CoreFiles).Add(RelEntry.Repo, RelRelease, RelFiles);
        var map = new NuGetMap().With("MudBlazor", CoreEntry.Repo, ("1.0.0", CoreRelease, true)).With("Test.Rel", RelEntry.Repo, ("2.0.0", RelRelease, true));
        return new Rig { Codeload = codeload, Map = map, NuGet = new Switchable(map), Manifest = manifest ?? DefaultManifest };
    }

    private static string FirstLine(ComponentTools tools, string json) =>
        tools.Run(ComponentTools.ApiTool, JsonNode.Parse(json)!.AsObject()).Text.Split('\n')[0];

    // ---------------- Finding 1: a NuGet check that fails or hangs ----------------

    [Fact]
    public async Task A_failed_NuGet_check_fails_that_library_alone_keeps_its_table_and_recovers()
    {
        await using var rig = await Start();
        await rig.RunAsync();
        var coreRelease = rig.Snapshot.Repos[CoreEntry.Repo].ReleaseTable;
        Assert.NotNull(coreRelease);

        rig.NuGet.Down.Add("MudBlazor");
        await rig.RunAsync();
        var once = rig.Snapshot;
        Assert.Equal(1, once.Repos[CoreEntry.Repo].ReleaseCheckFailures);
        Assert.Equal(NuGetReasons.NoAnswer, once.Repos[CoreEntry.Repo].ReleaseProblem);
        Assert.Equal(0, once.Repos[RelEntry.Repo].ReleaseCheckFailures);
        Assert.Same(coreRelease, once.Repos[CoreEntry.Repo].ReleaseTable);
        Assert.False(once.Repos[CoreEntry.Repo].ReleaseStale);

        // A second failed night marks the kept release table stale (the server also ages it after 26 hours, F10).
        await rig.RunAsync();
        var twice = rig.Snapshot.Repos[CoreEntry.Repo];
        Assert.Equal(2, twice.ReleaseCheckFailures);
        Assert.True(twice.ReleaseStale);
        Assert.Same(coreRelease, twice.ReleaseTable);
        // Asked in core itself, the stale table answers with its STALE line first (asked by name alone, the stale table makes
        // the name lookup uncertain first, which the name-lookup tests cover).
        Assert.StartsWith("STALE: the daily NuGet check has not succeeded since 2026-11-27 09:30Z: NuGet did not answer; 1.0.0 may no longer be the latest release.",
            FirstLine(rig.Tools, $$"""{"component":"CoreButton","repo":"{{CoreEntry.Repo}}"}"""), StringComparison.Ordinal);

        // Recovery: the next check answers, the count clears and the table is current again.
        rig.NuGet.Down.Clear();
        await rig.RunAsync();
        var back = rig.Snapshot.Repos[CoreEntry.Repo];
        Assert.Equal(0, back.ReleaseCheckFailures);
        Assert.Null(back.ReleaseProblem);
        Assert.False(back.ReleaseStale);
    }

    [Fact]
    public async Task A_404_or_empty_index_after_a_known_release_keeps_the_table_and_ages_it_instead_of_no_release()
    {
        await using var rig = await Start();
        await rig.RunAsync();
        var coreRelease = rig.Snapshot.Repos[CoreEntry.Repo].ReleaseTable;
        Assert.NotNull(coreRelease);

        rig.NuGet.Empty.Add("MudBlazor");
        await rig.RunAsync();
        var once = rig.Snapshot.Repos[CoreEntry.Repo];
        Assert.Equal(ReleaseKind.Release, once.Release!.Kind);
        Assert.Equal("1.0.0", once.Release.Tag);
        Assert.Equal(1, once.ReleaseCheckFailures);
        Assert.Equal(NuGetReasons.Unexpected, once.ReleaseProblem);
        Assert.Same(coreRelease, once.ReleaseTable);
        Assert.False(once.ReleaseStale);
        var first = FirstLine(rig.Tools, $$"""{"component":"CoreButton","repo":"{{CoreEntry.Repo}}"}""");
        Assert.DoesNotContain("no stable release", first, StringComparison.Ordinal);

        // The next night with the same answer: the kept table reads stale by the normal rule, never "no stable release".
        await rig.RunAsync();
        var twice = rig.Snapshot.Repos[CoreEntry.Repo];
        Assert.True(twice.ReleaseStale);
        Assert.Same(coreRelease, twice.ReleaseTable);
        Assert.StartsWith("STALE: the daily NuGet check has not succeeded since 2026-11-27 09:30Z: unexpected answer from NuGet; 1.0.0 may no longer be the latest release.",
            FirstLine(rig.Tools, $$"""{"component":"CoreButton","repo":"{{CoreEntry.Repo}}"}"""), StringComparison.Ordinal);

        // NuGet lists it again: current.
        rig.NuGet.Empty.Clear();
        await rig.RunAsync();
        var back = rig.Snapshot.Repos[CoreEntry.Repo];
        Assert.Equal(0, back.ReleaseCheckFailures);
        Assert.False(back.ReleaseStale);
    }

    [Fact]
    public async Task A_library_that_never_had_a_release_still_reads_no_stable_release()
    {
        await using var rig = await Start();
        rig.NuGet.Empty.Add("MudBlazor");
        await rig.RunAsync();
        var r = rig.Snapshot.Repos[CoreEntry.Repo];
        Assert.Equal(ReleaseKind.None, r.Release!.Kind);
        Assert.Equal(0, r.ReleaseCheckFailures);
        Assert.StartsWith("UNAVAILABLE: MudBlazor/MudBlazor has no stable release on NuGet (MudBlazor), so it has no table.",
            FirstLine(rig.Tools, $$"""{"component":"CoreButton","repo":"{{CoreEntry.Repo}}"}"""), StringComparison.Ordinal);
    }

    /// <summary>How the fake NuGet answers the flat-container index.</summary>
    public enum Hang { Headers, Body }

    private static async Task<FakeServer> HangingNuGet(Hang hang) => await FakeServer.StartAsync(async ctx =>
    {
        if (hang == Hang.Body)
        {
            // Headers and the first byte, then nothing: the HttpClient timeout does not cover this.
            ctx.Response.ContentType = "application/json";
            await ctx.Response.StartAsync();
            await ctx.Response.Body.WriteAsync("{"u8.ToArray());
            await ctx.Response.Body.FlushAsync();
        }
        try
        {
            await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
        }
        catch (OperationCanceledException)
        {
        }
    });

    [Theory]
    [InlineData(Hang.Headers)]
    [InlineData(Hang.Body)]
    public async Task A_NuGet_answer_that_hangs_is_a_fixed_reason_within_the_request_deadline(Hang hang)
    {
        await using var server = await HangingNuGet(hang);
        var http = new HttpClient(NuGetReader.CreateHandler());
        NuGetReader.Configure(http, server.Base);
        var reader = new NuGetReader(http) { RequestTimeout = TimeSpan.FromMilliseconds(500) };

        var sw = Stopwatch.StartNew();
        var e = await Assert.ThrowsAsync<NuGetCheckException>(() => reader.StableVersionsAsync("MudBlazor", CancellationToken.None));
        Assert.Equal(NuGetReasons.NoAnswer, e.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task Host_shutdown_during_a_hung_NuGet_request_is_cancellation_not_a_library_failure()
    {
        await using var server = await HangingNuGet(Hang.Body);
        var http = new HttpClient(NuGetReader.CreateHandler());
        NuGetReader.Configure(http, server.Base);
        var reader = new NuGetReader(http) { RequestTimeout = TimeSpan.FromMinutes(5) };
        using var stopping = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.StableVersionsAsync("MudBlazor", stopping.Token));
    }

    // ---------------- Finding 2: a release table built Partial at an unchanged commit ----------------

    [Fact]
    public async Task A_release_table_built_partial_is_kept_and_rebuilt_at_the_same_commit_once_its_pin_is_available()
    {
        await using var rig = await Start();
        rig.Codeload.Remove(CoreEntry.Repo, CoreRelease);
        await rig.RunAsync();

        var partial = rig.Snapshot.Repos[RelEntry.Repo].ReleaseTable!;
        Assert.Equal((TableState.Partial, RelRelease), (partial.State, partial.Commit));
        Assert.Contains("RelPlain", partial.Components.Keys);
        Assert.DoesNotContain("RelButton", partial.Components.Keys);
        Assert.StartsWith("PARTIAL:", FirstLine(rig.Tools, """{"component":"RelPlain","repo":"test/Rel"}"""), StringComparison.Ordinal);

        // The pin's archive is back: the next run builds it at the same commit, now Ready, with the inherited component.
        rig.Codeload.Add(CoreEntry.Repo, CoreRelease, CoreFiles);
        await rig.RunAsync();
        var ready = rig.Snapshot.Repos[RelEntry.Repo].ReleaseTable!;
        Assert.Equal((TableState.Ready, RelRelease), (ready.State, ready.Commit));
        Assert.Contains("RelButton", ready.Components.Keys);
        Assert.Equal("test/Rel · release 2.0.0 on NuGet (Test.Rel) · commit 4444444 · MIT", FirstLine(rig.Tools, """{"component":"RelButton"}"""));

        // Ready is final at that commit: no further fetch.
        var calls = rig.CodeloadCalls("test/Rel");
        await rig.RunAsync();
        Assert.Equal(calls, rig.CodeloadCalls("test/Rel"));
    }

    // ---------------- Finding 3: a release build that fails ----------------

    [Fact]
    public async Task A_release_that_first_builds_failed_is_built_again_at_the_same_commit_the_next_run()
    {
        await using var rig = await Start();
        rig.Codeload.Add(CoreEntry.Repo, CoreRelease, ("src/Core/Core.csproj", TestRepo.Csproj()), ("src/Core/Base.cs", "namespace Core; public class NotAComponent { }"),
            ("LICENSE", TestRepo.MitText));
        await rig.RunAsync();
        Assert.Equal(TableState.Failed, rig.Snapshot.Repos[CoreEntry.Repo].ReleaseTable!.State);
        Assert.Equal(TableState.Failed, rig.Snapshot.Repos[CoreEntry.Repo].State);

        rig.Codeload.Add(CoreEntry.Repo, CoreRelease, CoreFiles);
        await rig.RunAsync();

        var r = rig.Snapshot.Repos[CoreEntry.Repo];
        Assert.Equal((CoreRelease, TableState.Ready), (r.ReleaseTable!.Commit, r.ReleaseTable.State));
    }

    [Fact]
    public async Task A_newer_release_whose_archive_fails_keeps_the_previous_table_answering_stale()
    {
        await using var rig = await Start();
        await rig.RunAsync();
        var good = rig.Snapshot.Repos[CoreEntry.Repo].ReleaseTable!;

        // NuGet lists 1.1.0 at a commit codeload does not serve: the 1.0.0 table answers, stale, with the fixed reason.
        rig.Map.With("MudBlazor", CoreEntry.Repo, ("1.0.0", CoreRelease, true), ("1.1.0", new string('6', 40), true));
        await rig.RunAsync();

        var r = rig.Snapshot.Repos[CoreEntry.Repo];
        Assert.Same(good, r.ReleaseTable);
        Assert.True(r.ReleaseStale);
        Assert.Equal("STALE: built from 1.0.0 (commit 2222222); the latest release on NuGet is 1.1.0 (commit 6666666), whose table is not built (archive download failed).",
            FirstLine(rig.Tools, """{"component":"CoreButton"}"""));
        Assert.Equal(TableState.Ready, r.State);
    }
}
