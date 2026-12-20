namespace MudMaps.Server.Components;

/// <summary>
/// Everything a table run keeps, per library and per release version, so that the generator and the server's
/// table-file loader read the same state (merrick:02399). The generator fills it by building, the TableFile reader
/// fills it from files, and <see cref="SnapshotComposer"/> turns it into the snapshot the tools answer from. There are
/// no branch tables (Ray 2026-11-29): every table is a release version's.
/// </summary>
public sealed class TableStore
{
    /// <summary>Per repository: what the latest-release check on NuGet resolved to.</summary>
    public Dictionary<string, ReleaseInfo> Releases { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Per repository: when the NuGet check last succeeded (default: never), whether the last check failed (1) or not (0;
    /// <see cref="Freshness.Age"/> raises it to 2 once the last success is too old), and the fixed problem of the last failure.
    /// </summary>
    public Dictionary<string, (DateTimeOffset At, int Failures, string? Problem)> ReleaseChecks { get; } = new(StringComparer.Ordinal);

    /// <summary>Release version tables by repository and NuGet version.</summary>
    public Dictionary<(string Repo, string Tag), ComponentTable> Versions { get; } = [];

    /// <summary>The fixed problem of a release version that is not built, or not built Ready.</summary>
    public Dictionary<(string Repo, string Tag), string> VersionProblems { get; } = [];

    /// <summary>The dependency key each release table was built with (codebringer:02354 F6).</summary>
    public Dictionary<(string Repo, string Tag), string> VersionDeps { get; } = [];

    /// <summary>Release tables whose rebuild for new pins has not succeeded.</summary>
    public HashSet<(string Repo, string Tag)> VersionInputsOutdated { get; } = [];

    /// <summary>
    /// The pins read from a release version's project files, by its commit, so a table that is not Ready can find its pins
    /// again without a fetch (codebringer:02348 M5). Only a read with no failure is kept. The pins keep the order they were
    /// read in and compare package ids ignoring case, as <c>ProjectFacts.Pins</c> does.
    /// </summary>
    public Dictionary<(string Repo, string Tag), (string Commit, IReadOnlyDictionary<string, string> Pins)> VersionPins { get; } = [];

    /// <summary>The release table last published per repository: kept when a newer release cannot be built, and then stale (design 1.6).</summary>
    public Dictionary<string, ComponentTable> LastRelease { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Turns a <see cref="TableStore"/> into the snapshot the tools answer from, so that the generator and the server's
/// loader publish the same way. It records each repository's published release table in <see cref="TableStore.LastRelease"/>.
/// </summary>
public static class SnapshotComposer
{
    public static ComponentsSnapshot Compose(IReadOnlyList<ManifestEntry> manifest, TableStore s, DateTimeOffset at)
    {
        var repos = new Dictionary<string, RepoTables>(StringComparer.Ordinal);
        foreach (var e in manifest)
        {
            var info = s.Releases.GetValueOrDefault(e.Repo);
            ComponentTable? release = null;
            string? releaseProblem = null;
            if (info?.Tag is { } tag && info.Commit is not null)
            {
                if (s.Versions.TryGetValue((e.Repo, tag), out var v)) release = v;
                releaseProblem = s.VersionProblems.GetValueOrDefault((e.Repo, tag));
                // A newer release that is not built (yet, or at all): the previous release table stays, marked stale by
                // Certainty because its commit is not the latest release's.
                if (release is null && s.LastRelease.TryGetValue(e.Repo, out var previous)) release = previous;
                if (release is not null) s.LastRelease[e.Repo] = release;
            }
            var check = s.ReleaseChecks.GetValueOrDefault(e.Repo);
            releaseProblem ??= check.Problem;
            repos[e.Repo] = new RepoTables(e, info, release, releaseProblem, check.At == default ? null : check.At, check.Failures)
            {
                ReleaseInputsOutdated = release is not null && s.VersionInputsOutdated.Contains((e.Repo, release.Version)),
            };
        }
        return new ComponentsSnapshot(repos, at, true);
    }
}

/// <summary>
/// F10 (sentinel:02395, at 26 hours by sentinel:02407): a table reads stale once the last successful NuGet check, or its
/// repository's listing time in the index, whichever is older, is more than <see cref="StaleAfter"/> ago. One daily run
/// missed, plus two hours. Applied by the server's loader to a copy of the state it loaded.
/// </summary>
public static class Freshness
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(26);

    /// <summary>Marks every release check of <paramref name="view"/> that is too old as failing twice (the STALE doubt).</summary>
    public static void Age(TableStore view, Func<string, DateTimeOffset> listedAt, DateTimeOffset now)
    {
        foreach (var (repo, c) in view.ReleaseChecks.ToList())
        {
            var checkedAt = c.At < listedAt(repo) ? c.At : listedAt(repo);
            if (now - checkedAt > StaleAfter && c.Failures < 2) view.ReleaseChecks[repo] = (c.At, 2, c.Problem);
        }
    }
}
