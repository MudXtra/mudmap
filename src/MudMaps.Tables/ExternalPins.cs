namespace MudMaps.Server.Components;

/// <summary>
/// Which version of a recorded external package a table's binding universe took, and so which moved pins touch it
/// (mm-external-pins). <c>TableBuilder</c> binds every base class through one universe rooted at the table being built, and
/// the nearest table that holds a repository wins (a direct pin first). A table's <see cref="ComponentTable.ExternalPinsMoved"/>
/// is therefore its <b>effective</b> resolution, not a copy of any one pin: one entry per recorded package that this table's
/// universe resolved to a fallback version. The generator (<c>TableBuilder</c>) and the reader (<c>TableFile</c>) both call
/// <see cref="Effective"/>, and the binder itself walks the dependencies with <see cref="Walk"/>, so the three cannot disagree.
/// </summary>
public static class ExternalPins
{
    /// <summary>The deepest level of dependencies the binder looks at: a table's pins, their pins, and so on.</summary>
    public const int MaxLevels = 5;

    /// <summary>A table the universe holds and the table whose dependency it is (null: a direct dependency of the root).</summary>
    public sealed record Bound(ComponentTable Table, ComponentTable? Supplier);

    /// <summary>
    /// The tables of the universe rooted at a table of <paramref name="rootRepo"/> that has <paramref name="rootDependencies"/>,
    /// in the order the binder looks at them: level by level, nearest first, each repository once. A repository pinned at more
    /// than one version at one distance (a different commit each) is ambiguous: it is in no table of the universe and is
    /// returned in <paramref name="ambiguous"/>; a repository the root or a nearer level holds is not looked at again, and
    /// neither are the dependencies of the table that lost. Of equal tables at one level (one commit) the first in order is the
    /// one held, and its <see cref="Bound.Supplier"/> is the one that supplied it.
    /// </summary>
    public static List<Bound> Walk(string rootRepo, IReadOnlyList<ComponentTable> rootDependencies, out HashSet<string> ambiguous)
    {
        var held = new HashSet<string>(StringComparer.Ordinal) { rootRepo };
        ambiguous = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Bound>();
        var level = rootDependencies.Select(d => new Bound(d, null)).ToList();
        for (var depth = 1; depth <= MaxLevels && level.Count > 0; depth++)
        {
            var next = new List<Bound>();
            foreach (var group in level.GroupBy(b => b.Table.Repo, StringComparer.Ordinal))
            {
                if (held.Contains(group.Key) || ambiguous.Contains(group.Key)) continue;
                var versions = group.DistinctBy(b => b.Table.Commit).ToList();
                if (versions.Count > 1)
                {
                    ambiguous.Add(group.Key);
                    continue;
                }
                held.Add(group.Key);
                result.Add(versions[0]);
                next.AddRange(versions[0].Table.Dependencies.Select(d => new Bound(d, versions[0].Table)));
            }
            level = next;
        }
        return result;
    }

    /// <summary>The recorded package <paramref name="table"/> is the table of, or null when it is no recorded package's.</summary>
    public static string? PackageOf(ComponentTable table)
    {
        foreach (var p in ExternalBases.Packages)
        {
            if (ReferenceEquals(p.Table, table)) return p.Id;
        }
        return null;
    }

    /// <summary>
    /// What a marker shows for a moved pin whose cleaned text would name a recorded version exactly. It has spaces and brackets
    /// around words, so it is never a version or a version range (<see cref="ExternalBases.PinIsRecorded"/> is false for every
    /// recorded version and <see cref="ExternalBases.Resolve(string, string)"/> gives the fallback), it is stable under
    /// <see cref="UpstreamText.Clean"/> and is within the 40 characters a pin is cut to. A project file that wrote exactly this
    /// text as its version spec would be a moved pin too and shows the same text.
    /// </summary>
    public const string UnshownPin = "[version spec not shown]";

    /// <summary>
    /// The pin a moved-pin marker shows, for the spec <paramref name="spec"/> as written: the spec cleaned to 40 characters
    /// (<see cref="UpstreamText.Clean"/>, <see cref="UpstreamText.Withheld"/> when nothing is left). Cleaning can remove the
    /// characters that made the spec a moved pin (<c>3.0.&#x200B;8</c> cleans to <c>3.0.8</c>, a recorded version), and a marker
    /// that reads like an exact pin is what a reader with no raw pins (a slot that has none) resolves as exact and refuses; so when
    /// <see cref="ExternalBases.Resolve(string, string)"/> of the cleaned text is not the moved result the spec gave (the same
    /// package, not exact), <see cref="UnshownPin"/> is shown instead. The one place a marker's pin is made or compared: the
    /// generator, the dependency key, <see cref="Effective"/> and the table file's raw-pin check all call it, and an ordinary moved
    /// pin (<c>3.0.9</c>) comes out as it is.
    /// </summary>
    public static string MarkerPin(string package, string spec)
    {
        var cleaned = UpstreamText.Clean(spec, 40) ?? UpstreamText.Withheld;
        var original = ExternalBases.Resolve(package, spec);
        var shown = ExternalBases.Resolve(package, cleaned);
        if (original is not { } o || shown is not { } s) return cleaned;
        return s.Exact == o.Exact && ReferenceEquals(s.Package, o.Package) ? cleaned : UnshownPin;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The effective moved pins of a table of <paramref name="repo"/> that pins <paramref name="rawPins"/> (package id to the
    /// version spec as written, as the slot stores them) and has <paramref name="dependencies"/>. For each recorded package the
    /// table's universe holds: a direct pin decides (exact: no entry; moved: an entry with the pin as <see cref="MarkerPin"/>
    /// shows it, and the recorded version used); otherwise the entry is the one of the dependency the binder took the
    /// package from, if that one has any. Sorted by package.
    /// <para>
    /// <paramref name="rawPins"/> null means the pins of this commit are not known (a slot without them): a package the table
    /// holds directly then keeps its entry from <paramref name="stored"/> when that one names the version held, and everything
    /// that comes from a dependency is still decided here. Null is answered when the tables do not agree with the pins: a
    /// recorded pin whose table is not a direct dependency or is not the one the binder holds for the package at level 1 (a
    /// repository pinned at two versions there is ambiguous and held at neither), a recorded table held directly that no pin
    /// explains, an entry of a dependency that names another version than the one held, or, with no pins, a stored direct
    /// entry that is not the fallback its pin resolves to (<see cref="ExternalBases.Resolve(string, string)"/>) for the table held.
    /// </para>
    /// </summary>
    public static List<MovedPin>? Effective(string repo, IReadOnlyDictionary<string, string>? rawPins, IReadOnlyList<ComponentTable> dependencies,
        IReadOnlyList<MovedPin>? stored = null)
    {
        var result = new List<MovedPin>();
        var direct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var universe = Walk(repo, dependencies, out _);
        if (rawPins is not null)
        {
            foreach (var (package, spec) in rawPins)
            {
                if (ExternalBases.Resolve(package, spec) is not { } resolved) continue;
                // A recorded pin always has its table among the direct dependencies, exact or not, and it is the table the
                // binder holds for the package at level 1: not one a repository pinned at two versions at that level shut out,
                // nor another one the repository's nearer holder took (the binder would not bind it, so no marker may say it did).
                if (!dependencies.Any(d => ReferenceEquals(d, resolved.Package.Table))) return null;
                if (!universe.Any(h => h.Supplier is null && ReferenceEquals(h.Table, resolved.Package.Table))) return null;
                direct.Add(resolved.Package.Id);
                if (!resolved.Exact) result.Add(new MovedPin(resolved.Package.Id, MarkerPin(package, spec), resolved.Package.Version));
            }
        }
        foreach (var held in universe)
        {
            if (PackageOf(held.Table) is not { } id) continue;
            if (held.Supplier is null)
            {
                // Held directly: a pin decides, or, with no pins to read, what the file says.
                if (rawPins is not null)
                {
                    if (!direct.Contains(id)) return null;
                }
                else if (stored?.FirstOrDefault(m => Same(m.Package, id)) is { } s)
                {
                    // A direct marker is a moved pin: it is the fallback the pin resolves to (the same Resolve the generator
                    // used) and that table is the one held. An exact pin has no marker; another recorded version is not what
                    // the pin gives. A stored UnshownPin is a moved pin like any text that is no version: Resolve gives the fallback.
                    if (ExternalBases.Resolve(id, s.Pin) is not { Exact: false } r || r.Package.Version != s.Recorded || !ReferenceEquals(r.Package.Table, held.Table)) return null;
                    result.Add(s);
                }
                continue;
            }
            if (direct.Contains(id)) continue;
            // From the dependency the binder took it from: that table pins it, and says whether its pin moved.
            if (held.Supplier.ExternalPinsMoved.FirstOrDefault(m => Same(m.Package, id)) is { } m)
            {
                if (m.Recorded != held.Table.Version) return null;
                result.Add(m);
            }
        }
        return result.OrderBy(m => m.Package, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The table that supplied <paramref name="package"/> to the universe of <paramref name="table"/>: null when the table's
    /// own pin did (or none holds it), else the dependency the binder took it from.
    /// </summary>
    public static ComponentTable? SupplierOf(ComponentTable table, string package)
    {
        foreach (var held in Walk(table.Repo, table.Dependencies, out _))
        {
            if (PackageOf(held.Table) is { } id && Same(id, package)) return held.Supplier;
        }
        return null;
    }
}
