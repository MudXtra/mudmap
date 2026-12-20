namespace MudMaps.Server.Components;

/// <summary>Where the component tools read their tables from: one reference read of an immutable snapshot.</summary>
public interface IComponentSnapshotSource
{
    ComponentsSnapshot Snapshot { get; }
}

/// <summary>Everything known about one library's tables at one moment: its latest NuGet release and that release's table.</summary>
public sealed record RepoTables(
    ManifestEntry Entry,
    ReleaseInfo? Release,
    ComponentTable? ReleaseTable,
    string? ReleaseProblem,
    DateTimeOffset? ReleaseCheckedAt,
    int ReleaseCheckFailures)
{
    /// <summary>
    /// The release table was built with pins that no longer hold, and its rebuild against the current ones has not
    /// succeeded (codebringer:02354 F6).
    /// </summary>
    public bool ReleaseInputsOutdated { get; init; }

    /// <summary>The release table is not the latest release known, or the daily NuGet check has not succeeded for over a day.</summary>
    public bool ReleaseStale => Certainty.Assess(this) is { Table: not null } b && b.Doubts.Any(Certainty.IsStale);

    /// <summary>The state of this repository's tables, for health and list_components (<see cref="Certainty.State"/>).</summary>
    public TableState State => Certainty.State(this);
}

/// <summary>An immutable view of every repository's tables, replaced in one swap.</summary>
public sealed record ComponentsSnapshot(IReadOnlyDictionary<string, RepoTables> Repos, DateTimeOffset At, bool Enabled)
{
    public static readonly ComponentsSnapshot Empty = new(new Dictionary<string, RepoTables>(), DateTimeOffset.MinValue, false);

    /// <summary>ready, loading, partial or failed across all libraries (design 1.6).</summary>
    public TableState Overall
    {
        get
        {
            var states = Repos.Values.Where(r => r.Entry.Kind == RepoKind.Library).Select(r => r.State).ToList();
            if (states.Count == 0) return TableState.Loading;
            if (states.All(s => s == TableState.Ready)) return TableState.Ready;
            if (states.All(s => s == TableState.Failed)) return TableState.Failed;
            if (states.Any(s => s == TableState.Loading) && !states.Any(s => s is TableState.Failed or TableState.Partial)) return TableState.Loading;
            return TableState.Partial;
        }
    }

    /// <summary>Libraries with a stale table, as <see cref="Certainty.Stale"/> decides.</summary>
    public int StaleCount => Repos.Values.Count(Certainty.Stale);

    /// <summary>Libraries whose tables' freshness cannot be checked now: the daily NuGet check has not succeeded for over a day (<see cref="Certainty.FreshnessUnknown"/>).</summary>
    public int FreshnessUnknownCount => Repos.Values.Count(Certainty.FreshnessUnknown);
}

/// <summary>
/// The component tables in memory. Reads are a single reference read of an immutable snapshot: they never parse,
/// fetch or call NuGet, whatever the state (sentinel:02314 R2-4, R3-1). Only the server's <c>TableFileLoader</c> (and,
/// in the generator, the cycle) writes.
/// </summary>
public sealed class ComponentTables : IComponentSnapshotSource
{
    private ComponentsSnapshot _snapshot = ComponentsSnapshot.Empty;

    public ComponentsSnapshot Snapshot => Volatile.Read(ref _snapshot);

    internal void Publish(ComponentsSnapshot snapshot) => Volatile.Write(ref _snapshot, snapshot);

    /// <summary>A repository's release table, or null. Pure memory read.</summary>
    public ComponentTable? Table(string repo) => Snapshot.Repos.TryGetValue(repo, out var r) ? r.ReleaseTable : null;
}
