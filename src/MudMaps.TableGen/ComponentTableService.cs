using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MudMaps.Server.Components;

/// <summary>
/// Builds one library's component tables (design 1.6, Ray 2026-11-29): its latest stable release on NuGet, from the
/// archive of the commit that release's nuspec names, and any release version another library pins. A failure of one
/// library is recorded with a fixed reason and never fails the others (sentinel:02314 F2); a failed check or build keeps
/// the previous tables (F7, sentinel:02407 N-8). It runs in the table generator only (merrick:02394), never in the server.
/// There is no branch table and no clone read: the commit is NuGet's word, fetched by sha from codeload.
/// </summary>
public sealed class ComponentTableService(
    IOptions<TableGenOptions> options,
    INuGetSource nuget,
    ArchiveFetcher archives,
    TimeProvider clock,
    ILogger<ComponentTableService> log)
{
    private IReadOnlyList<ManifestEntry> _manifest = ComponentManifest.Default;

    /// <summary>The manifest to build from; the default except in tests.</summary>
    public IReadOnlyList<ManifestEntry> Manifest
    {
        get => _manifest;
        init => _manifest = value;
    }

    // Everything kept per library and per release version (TableStore): the one-shot commands load it from table files
    // and write their slot back (merrick:02399).
    private TableStore _s = new();

    /// <summary>The state this run reads and builds into; a fresh one except where a one-shot loads it from table files.</summary>
    public TableStore Store
    {
        get => _s;
        init => _s = value;
    }

    // The library a one-shot builds. Every other library's state was read from its table files and is never built here,
    // so an extension never parses core (sentinel:02395 G8).
    private string? _target;

    // Pins resolved in this run: package and spec to the version and commit NuGet names, or the fixed reason it failed.
    private readonly Dictionary<(string Package, string Spec), ((string Version, string Commit)? Pin, string? Problem)> _pins = [];

    /// <summary>Release versions of other libraries that a run pinned and found no table for at the pinned commit.</summary>
    public List<(string Repo, string Tag)> Needs { get; } = [];

    /// <summary>Why the last <see cref="RunSlotAsync"/> returned false: a fixed reason.</summary>
    public string? LastProblem { get; private set; }

    /// <summary>
    /// Builds one slot of <paramref name="e"/>: its latest release (checking NuGet first), or one release version by its
    /// NuGet version. The state of every library is the store's (loaded from table files by the caller); only this
    /// library's entries change. False when <paramref name="version"/> is not a stable version NuGet lists for it.
    /// </summary>
    public async Task<bool> RunSlotAsync(ManifestEntry e, TableSlot slot, string? version, CancellationToken ct)
    {
        _target = e.Repo;
        Needs.Clear();
        LastProblem = null;
        var used = new HashSet<(string, string)>();
        if (slot == TableSlot.Release)
        {
            await CheckReleaseAsync(e, ct);
            if (e.Kind == RepoKind.Library && _s.Releases.TryGetValue(e.Repo, out var info) && info.Tag is { } tag && info.Commit is { } commit)
                await EnsureVersionAsync(e, tag, commit, used, depth: 0, ct);
        }
        else
        {
            if (e.Kind != RepoKind.Library || e.NuGetId is not { } id || !NuGetVersion.IsStable(version))
            {
                LastProblem = "not a stable version";
                return false;
            }
            if (!options.Value.NuGetChecksEnabled)
            {
                LastProblem = NuGetReasons.Off;
                return false;
            }
            try
            {
                if (!(await nuget.StableVersionsAsync(id, ct)).Contains(version, StringComparer.Ordinal))
                {
                    LastProblem = "not a stable version NuGet lists";
                    return false;
                }
                var commit = await nuget.CommitAsync(id, version!, e.Repo, ct);
                await EnsureVersionAsync(e, version!, commit, used, depth: 0, ct);
            }
            catch (NuGetCheckException x)
            {
                LastProblem = x.Message;
                return false;
            }
        }
        // Records the release table this library now publishes (TableStore.LastRelease).
        SnapshotComposer.Compose(_manifest, _s, clock.GetUtcNow());
        return true;
    }

    /// <summary>
    /// The NuGet check of one library: the newest listed stable version of its package and the commit its nuspec names.
    /// A failure keeps the previous release record and its last success time, and records the fixed reason (N-8).
    /// "No stable release" is recorded only for a library that has no release record; one that had a release keeps it.
    /// </summary>
    private async Task CheckReleaseAsync(ManifestEntry e, CancellationToken ct)
    {
        // A repository with no library has no package and no release record.
        if (e.Kind != RepoKind.Library || e.NuGetId is not { } id) return;
        var prev = _s.ReleaseChecks.TryGetValue(e.Repo, out var p) ? p : (default(DateTimeOffset), 0, (string?)null);
        if (!options.Value.NuGetChecksEnabled)
        {
            _s.ReleaseChecks[e.Repo] = (prev.Item1, prev.Item2, NuGetReasons.Off);
            return;
        }
        try
        {
            var latest = await NuGetRelease.LatestAsync(nuget, id, e.Repo, ct);
            // A library that had a release does not lose it on one answer of a 404 or no listed stable version: that night's
            // check fails, the release and its table are kept and age by the normal rule (F10).
            if (latest is null && _s.Releases.TryGetValue(e.Repo, out var had) && had.Kind == ReleaseKind.Release)
                throw new NuGetCheckException(NuGetReasons.Unexpected);
            _s.Releases[e.Repo] = latest is { } l ? new ReleaseInfo(e.Repo, ReleaseKind.Release, l.Version, l.Commit) : ReleaseInfo.NoRelease(e.Repo);
            _s.ReleaseChecks[e.Repo] = (clock.GetUtcNow(), 0, null);
            if (latest is { } r) await CheckExtraPackagesAsync(e, r.Version, r.Commit, ct);
        }
        catch (NuGetCheckException x)
        {
            // One failure is recorded however often the check fails before it next succeeds: staleness is by age (F10, 26
            // hours since the last success, applied by the reader), so a retry in the same run never makes a table stale.
            _s.ReleaseChecks[e.Repo] = (prev.Item1, 1, x.Message);
            log.LogWarning("Component tables: {Repo} NuGet check failed: {Reason}", e.Repo, x.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Anything else is still this library's failure: host shutdown alone propagates.
            _s.ReleaseChecks[e.Repo] = (prev.Item1, 1, NuGetReasons.Unexpected);
            log.LogWarning("Component tables: {Repo} NuGet check failed ({Kind})", e.Repo, ex.GetType().Name);
        }
    }

    /// <summary>
    /// N-7: each other package of the library must name the same repository and commit at the same version. A mismatch is a
    /// log warning; the table follows the primary package.
    /// </summary>
    private async Task CheckExtraPackagesAsync(ManifestEntry e, string version, string commit, CancellationToken ct)
    {
        foreach (var extra in e.ExtraNuGetIds)
        {
            try
            {
                if (await nuget.CommitAsync(extra, version, e.Repo, ct) != commit)
                    log.LogWarning("Component tables: {Repo} package {Package} {Version} names another commit; the table follows {Primary}", e.Repo, extra, version, e.NuGetId);
            }
            catch (NuGetCheckException x)
            {
                log.LogWarning("Component tables: {Repo} package {Package} {Version} not checked: {Reason}; the table follows {Primary}", e.Repo, extra, version, x.Message, e.NuGetId);
            }
        }
    }

    /// <summary>Another library's table for a pin, as its files hold it; a missing or other-commit table is a need.</summary>
    private (ComponentTable? Table, bool Outdated) Pinned((string Repo, string Tag) key, string commit)
    {
        _s.Versions.TryGetValue(key, out var cached);
        if (cached?.Commit != commit && !Needs.Contains(key)) Needs.Add(key);
        return (cached, cached is not null && _s.VersionInputsOutdated.Contains(key));
    }

    private static int Rank(TableState s) => s switch { TableState.Ready => 2, TableState.Partial => 1, _ => 0 };

    private static bool Reusable(ComponentTable t) => t.State == TableState.Ready || (t.State == TableState.Partial && t.Failures.Count == 0);

    /// <summary>
    /// The table of <paramref name="e"/> at <paramref name="tag"/>, from its archive, building its own pins first, and
    /// whether it was built against pins that no longer hold (its rebuild for the current ones has not succeeded).
    /// </summary>
    private async Task<(ComponentTable? Table, bool Outdated)> EnsureVersionAsync(ManifestEntry e, string tag, string commit, HashSet<(string, string)> used,
        int depth, CancellationToken ct)
    {
        var key = (e.Repo, tag);
        used.Add(key);
        if (_target is not null && e.Repo != _target) return Pinned(key, commit);
        _s.Versions.TryGetValue(key, out var cached);
        var sameCommit = cached?.Commit == commit;
        (ComponentTable?, bool) Kept() => (cached, cached is not null && _s.VersionInputsOutdated.Contains(key));
        // Past the limit this table's own pins are not resolved again, so a cached table is used for what it has but is
        // never counted complete: its dependents are not Ready (codebringer:02364 depth).
        if (depth > 3)
        {
            if (!(sameCommit && cached!.State == TableState.Ready)) _s.VersionProblems[key] = "pins nest too deep";
            return (cached, cached is not null);
        }
        // The pins of this commit, resolved again now when its facts are known: a pinned table that recovers or changes
        // starts the rebuild at once (02348 M5), and a Ready table whose pins now resolve to other tables is built again (02354 F6).
        var known = _s.VersionPins.TryGetValue(key, out var vf) && vf.Commit == commit ? vf.Pins : null;
        Deps? early = known is null ? null : await ResolveDepsAsync(e, known, used, depth + 1, ct);
        // A Partial table with no file failures is kept too: at the same commit and pins it would be built the same again, and
        // only its build stamps would change, so the daily run would never settle. One with file failures is built again, so a
        // transient archive failure can recover.
        if (sameCommit && Reusable(cached!) && early is not null && _s.VersionDeps.GetValueOrDefault(key) == early.Key(cached!.State))
        {
            _s.VersionInputsOutdated.Remove(key);
            return (cached, false);
        }
        // A Ready table whose pins changed is outdated until a rebuild against the current ones is Ready.
        if (sameCommit && cached!.State == TableState.Ready) _s.VersionInputsOutdated.Add(key);
        if (!options.Value.ArchiveFetchEnabled)
        {
            _s.VersionProblems[key] = "archive fetch is off";
            return Kept();
        }
        try
        {
            var archive = await archives.FetchAsync(e, commit, ct);
            var factFailures = new List<FileFailure>();
            var facts = ProjectFacts.Read(archive.Files, e.Paths, Packages(), factFailures);
            if (factFailures.Count == 0) _s.VersionPins[key] = (commit, facts.Pins);
            else _s.VersionPins.Remove(key);
            var deps = early is not null && factFailures.Count == 0 ? early : await ResolveDepsAsync(e, facts.Pins, used, depth + 1, ct);
            var input = new BuildInput
            {
                Entry = e,
                Source = TableSource.Release,
                Version = tag,
                Commit = commit,
                Files = () => archive.Files,
                PreFailures = [.. archive.Failures, .. factFailures],
                Facts = facts,
                Dependencies = deps.Tables,
                MissingPins = deps.Missing,
                IncompletePins = deps.Incomplete,
                RawPins = facts.Pins,
                Limits = Limits(),
                Clock = clock,
            };
            var table = await ParseThread.RunAsync(() => TableBuilder.Build(input, ct), options.Value.ParseThreadStackMiB);
            log.LogInformation("Component tables: {Repo} {Tag}: {Components} components, {State}", e.Repo, tag, table.Components.Count, table.State);
            // A rebuild that comes out worse than the table already held at this commit does not replace it; a Ready table
            // kept that way is outdated (marked above).
            if (sameCommit && Rank(table.State) < Rank(cached!.State)) return Kept();
            _s.Versions[key] = table;
            _s.VersionDeps[key] = deps.Key(table.State);
            _s.VersionInputsOutdated.Remove(key);
            _s.VersionProblems.Remove(key);
            return (table, false);
        }
        catch (ArchiveRejectedException ar)
        {
            _s.VersionProblems[key] = "archive download failed";
            log.LogWarning("Component tables: {Repo} {Tag} archive refused: {Reason}", e.Repo, tag, ar.Message);
            return Kept();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _s.VersionProblems[key] = "build failed";
            log.LogError("Component tables: {Repo} {Tag} build failed ({Kind})", e.Repo, tag, ex.GetType().Name);
            return Kept();
        }
    }

    /// <summary>The tables a version's pins resolve to, the pins with none, and the pins whose table is not complete.</summary>
    private sealed record Deps(List<(string Package, ComponentTable Table, bool Outdated)> Entries, List<string> Missing, List<string> Incomplete, List<MovedPin> Moved)
    {
        public List<(string Package, ComponentTable Table)> Tables => Entries.Select(x => (x.Package, x.Table)).ToList();

        /// <summary>
        /// What a dependent table was built against: each pinned table's repository, commit, state, build and whether its
        /// own pins are current, and the missing pins. Any change to a pinned table, a rebuild at the same commit included,
        /// changes the key, so its dependents are built again (codebringer:02348 M5, 02354 F1). The incomplete pins end it
        /// when there are any: whether a found table is the commit its pin names is not in the entry, and a Partial table at
        /// the same key is kept (codebringer review of 31f120f). A Partial dependent's key always has that part, empty
        /// included, so a Partial key an older v2 generator wrote (none) never matches and that table is built again once
        /// (codebringer review of 6a3c4f9). <paramref name="state"/> is the dependent's: the cached table's when looking up,
        /// the built table's when storing. A Ready table with no incomplete pins has the key as before.
        /// </summary>
        public string Key(TableState state) => string.Join(";", Entries.Select(d => $"{d.Package}={d.Table.Repo}@{d.Table.Commit}:{d.Table.State}#{d.Table.BuildId}{(d.Outdated ? "!outdated" : "")}"))
                             + "|" + string.Join(";", Missing)
                             + (Incomplete.Count > 0 || state != TableState.Ready ? "|incomplete:" + string.Join(";", Incomplete) : "")
                             // Only when there is a moved pin, so every other table's key is the bytes it was.
                             + (Moved.Count > 0 ? "|moved:" + string.Join(";", Moved.Select(m => $"{m.Package} {m.Pin} {m.Recorded}")) : "");
    }

    /// <summary>
    /// A pin on another library's package: the newest stable version NuGet lists that the spec allows, and the commit its
    /// nuspec names, once per run. A failed NuGet answer leaves the pin with no table.
    /// </summary>
    private async Task<(string Version, string Commit)?> PinAsync(string package, string spec, string repo, CancellationToken ct)
    {
        if (_pins.TryGetValue((package, spec), out var done)) return done.Pin;
        try
        {
            var pin = await NuGetRelease.PinnedAsync(nuget, package, spec, repo, ct);
            _pins[(package, spec)] = (pin, null);
            return pin;
        }
        catch (NuGetCheckException x)
        {
            _pins[(package, spec)] = (null, x.Message);
            log.LogWarning("Component tables: pin {Package} {Spec} not resolved: {Reason}", package, UpstreamText.Clean(spec, 40), x.Message);
            return null;
        }
    }

    private async Task<Deps> ResolveDepsAsync(ManifestEntry self, IReadOnlyDictionary<string, string> pins, HashSet<(string, string)> used, int depth, CancellationToken ct)
    {
        var deps = new List<(string, ComponentTable, bool)>();
        var missing = new List<string>();
        var incomplete = new List<string>();
        var moved = new List<MovedPin>();
        // Non-core pins first: their tables carry core through their own pins.
        foreach (var (pkg, spec) in pins.OrderBy(p => ComponentManifest.Publisher(_manifest, p.Key)?.Repo == ComponentManifest.CoreRepo ? 1 : 0))
        {
            var publisher = ComponentManifest.Publisher(_manifest, pkg);
            if (publisher is null && ExternalBases.Resolve(pkg, spec) is { } resolved)
            {
                // A2: recorded members, no access. A pin on a recorded version uses it. Any other pin uses the highest recorded
                // version: the dependent is still complete (no rebuild at this commit can change it, only a re-recorded data
                // file can), and the moved pin is carried into the table so the answers on that chain say so.
                var (ext, exact) = resolved;
                deps.Add((pkg, ext.Table, false));
                if (!exact) moved.Add(new MovedPin(ext.Id, ExternalPins.MarkerPin(pkg, spec), ext.Version));
                continue;
            }
            if (publisher is null || publisher.Repo == self.Repo) continue;
            var label = $"{pkg} {UpstreamText.Clean(spec, 40)}";
            if (await PinAsync(pkg, spec, publisher.Repo, ct) is not { } pin)
            {
                missing.Add(label);
                continue;
            }
            var (table, outdated) = await EnsureVersionAsync(publisher, pin.Version, pin.Commit, used, depth, ct);
            if (table is null)
            {
                missing.Add($"{pkg} {pin.Version}");
                continue;
            }
            deps.Add((pkg, table, outdated));
            // A pinned table that is Partial, Failed, of another commit or built against pins that no longer hold is used
            // for what it has, and the dependent is not Ready (Certainty rule part 1).
            if (!Certainty.CompleteDependency(table, pin.Commit, inputsCurrent: !outdated)) incomplete.Add($"{pkg} {pin.Version}");
        }
        return new Deps(deps, missing, incomplete, moved);
    }

    // The pins read from project files: the mapped libraries' packages and the recorded external ones (A2).
    private HashSet<string> Packages() =>
        _manifest.SelectMany(e => e.Packages).Concat(ExternalBases.Packages.Select(p => p.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private ParseLimits Limits() => new(ParseLimits.Default.MaxFileChars, options.Value.MaxNestingDepth, TimeSpan.FromSeconds(options.Value.FileTimeoutSeconds));
}

/// <summary>What a one-shot table command builds (merrick:02399).</summary>
public enum TableSlot
{
    /// <summary>The NuGet check, then the latest release's table.</summary>
    Release,
    /// <summary>One release version, by its NuGet version: a pin another library needs.</summary>
    Version,
}

/// <summary>Runs work on a dedicated thread with a large stack, so deep but legal source cannot overflow a pool thread.</summary>
public static class ParseThread
{
    public static Task<T> RunAsync<T>(Func<T> work, int stackMiB)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.SetResult(work());
            }
            catch (Exception e)
            {
                tcs.SetException(e);
            }
        }, Math.Clamp(stackMiB, 1, 512) * 1024 * 1024)
        {
            IsBackground = true,
            Name = "component-parse",
        };
        thread.Start();
        return tcs.Task;
    }
}
