namespace MudMaps.Server.Components;

/// <summary>
/// The one rule for when a table is Ready and when an answer may be categorical (codebringer:02348, 02354). Every other
/// part of the component code asks this class; none decides it again.
/// <para>
/// <b>A table is Ready</b> only when all of these hold; otherwise it is Partial (Failed when a library yields no
/// component at all):
/// (1) every input it was built from was read (the inputs rule): every source file, every project and props file, and
/// nothing that could hold one was skipped. A file that could not be read, source that Roslyn reads only with errors
/// (after the Razor markup in a code block is removed), a folder that could not be listed, a link (never followed), a
/// folder past the depth limit, a missing library path, and a project fact this reader cannot work out (a condition other
/// than a target-framework equality on a pinned package, a condition on a property or Using item it reads, an import
/// of a file it does not read) each reach the failure collector (the archive reader,
/// <see cref="ProjectFacts.Read"/>, <see cref="TableBuilder"/>; the generated folders bin, obj, node_modules, .git and
/// graphify-out are not inputs);
/// (2) every pin it needs has a table;
/// (3) every one of those pinned tables is itself Ready, is the table of the commit the pin's tag names, and was built
/// against the pins its own commit resolves to now (<see cref="CompleteDependency"/>).
/// So a Ready table never stands on an incomplete or outdated one. Every table follows its
/// pins: they are resolved again every cycle, and when they resolve to other tables (a new release a floating pin takes,
/// or a pinned table rebuilt or changed in state, at the same commit included) it is built again; if that build fails,
/// the kept table is stale. A member a normal restore would give today is therefore never called absent on a pin
/// resolved earlier (02354 F6).
/// This is said of the pins on mapped repositories. A pin on a recorded external package is matched to what a restore
/// would use only at a version the data file records; at any other version the highest recorded one stands in, and the
/// moved-pin rule below applies instead of this one: the table stays Ready, and only the components (and the not-found of the
/// names) whose chain reaches the package are uncertain.
/// </para>
/// <para>
/// <b>Base classes bind by the binding rule</b> (<see cref="TableBuilder"/>, Bind): the reader does not compile, so a
/// base name is bound only where the C# lookup rules give one answer among the tables; otherwise it is unresolved and
/// the class's name uncertain, never picked from candidates.
/// </para>
/// <para>
/// <b>An answer from a table is certain</b> only when the table is Ready, it is the table of the library's latest
/// stable release on NuGet, and it is fresh: built from the commit that release names, with the inputs it has now (a
/// rebuild for changed pins has not failed), and its freshness can be checked (the daily NuGet check succeeded within
/// the last day). Each way this can fail is a <see cref="Doubt"/>.
/// </para>
/// <para>
/// <b>A not-found is categorical</b> only when every repository it covers has a table, every table it searched is
/// certain, and the name is not a public class whose base class could not be resolved in any of them. A member not-found
/// is categorical only when the component's table is certain and its name passes the name rule
/// (<see cref="NameDoubts"/>): a component's chain always resolves to the framework base, and a Ready table's pinned
/// tables are Ready and current, so every class the member could be inherited from was read. Any other not-found says
/// "not a confirmed not-found" and keeps isError true; any other positive answer carries a <c>STALE:</c>,
/// <c>UNAVAILABLE:</c> or <c>PARTIAL:</c> line first; and health counts it (a Partial table in the state word,
/// <see cref="State"/>; every stale or freshness-unknown table in <c>componentsStale</c>, <see cref="Stale"/>). Lists and
/// extra lines of an answer decide the same way: the list across repositories labels each hit and names what it could
/// not search, and a negative extra line is said only on a certain basis.
/// </para>
/// <para>
/// One stated exception: a public class whose base class is in no table this server has (its repository is not mapped)
/// makes only that name uncertain, including for a component of the same name elsewhere (the name rule). Its not-found
/// says "not a confirmed not-found"; and it does not make the table Partial or count in health, because every other name
/// in the table is complete and no rebuild at that commit can change it. When the base is missing because a pinned
/// table is incomplete, the table is Partial by part 1 and all of the above applies.
/// A moved external pin is the same kind of fact: a pin on a recorded external package at a version the data file does not
/// record uses the highest recorded version, and makes only the components whose chain passes through a type of that
/// package uncertain (<see cref="MovedOnChain"/>; <see cref="Doubt.ExternalPinMoved"/>). Which pin decides is the one of the
/// answering table's binding universe: its own pin on the package, else the one of the dependency the binder took the package
/// from (<see cref="ExternalPins"/>); a component bound to a version an exact pin nearer than a moved one gave is exact. A public class of the name that is no component with the recorded version but whose chain
/// reaches the package makes its name's not-found unconfirmed too (<see cref="ComponentTable.ExternalPinNonComponents"/>). It does
/// not make the table Partial and is not counted in health, because no rebuild at that commit can change it; only a
/// re-recorded data file can.
/// </para>
/// </summary>
public static class Certainty
{
    /// <summary>The literal every uncertain not-found carries; the skill and the agent text are anchored on it (sentinel:02349 S1).</summary>
    public const string NotConfirmed = "not a confirmed not-found";

    /// <summary>Rule part 1: the state a build reaches, and the fixed problem lines it adds.</summary>
    public static TableState BuildState(bool isLibrary, int components, IReadOnlyCollection<FileFailure> failures,
        IReadOnlyCollection<string> missingPins, IReadOnlyCollection<string> incompletePins, List<string> problems)
    {
        if (isLibrary && components == 0)
        {
            problems.Add("library yielded no components");
            return TableState.Failed;
        }
        foreach (var p in incompletePins) problems.Add($"the table of pinned {p} is not complete");
        return failures.Count > 0 || missingPins.Count > 0 || incompletePins.Count > 0 ? TableState.Partial : TableState.Ready;
    }

    /// <summary>
    /// Rule part 1 (3): whether a pinned table may count as complete for a pin on <paramref name="commit"/>: Ready, of that
    /// commit, and built against the pins its own commit resolves to now (<paramref name="inputsCurrent"/>; codebringer:02354 F1).
    /// </summary>
    public static bool CompleteDependency(ComponentTable table, string commit, bool inputsCurrent) =>
        table.State == TableState.Ready && table.Commit == commit && inputsCurrent;

    /// <summary>
    /// Rule part 2: the table that answers for <paramref name="r"/>, and every doubt about it. Null table: there is none
    /// (the reason is in the doubts and <see cref="Basis.Problem"/>). There is no other table to answer from.
    /// </summary>
    public static Basis Assess(RepoTables r)
    {
        var doubts = new List<Doubt>();
        if (r.Release is { Tag: not null, Commit: { } commit })
        {
            var rt = r.ReleaseTable;
            if (rt is not null && rt.State != TableState.Failed)
            {
                if (rt.Commit != commit) doubts.Add(Doubt.NewerRelease);
                else if (r.ReleaseCheckFailures >= 2) doubts.Add(Doubt.ReleaseCheckFailing);
                if (r.ReleaseInputsOutdated) doubts.Add(Doubt.InputsChanged);
                if (rt.State == TableState.Partial) doubts.Add(Doubt.Partial);
                return new Basis(rt, doubts, false);
            }
            doubts.Add(Doubt.ReleaseNotBuilt);
            doubts.Add(Doubt.NoTable);
            return new Basis(null, doubts, false);
        }
        if (r.Release is null)
        {
            doubts.Add(Doubt.ReleaseUnknown);
            doubts.Add(Doubt.NoTable);
            return new Basis(null, doubts, false);
        }
        doubts.Add(Doubt.NoTable);
        return new Basis(null, doubts, true);
    }

    /// <summary>The doubts that say a table may be older than the newest release: <c>STALE:</c> in answers, <c>componentsStale</c> in health.</summary>
    public static bool IsStale(Doubt d) => d is Doubt.InputsChanged or Doubt.NewerRelease or Doubt.ReleaseCheckFailing;

    /// <summary>Health: a library is stale when its answer has a staleness doubt (codebringer:02354 F5).</summary>
    public static bool Stale(RepoTables r) => r.Entry.Kind == RepoKind.Library && Assess(r).Doubts.Any(IsStale);

    /// <summary>Health: a library whose table's freshness cannot be checked now (the daily NuGet check has not succeeded for over a day).</summary>
    public static bool FreshnessUnknown(RepoTables r) => r.Entry.Kind == RepoKind.Library && Assess(r).Doubts.Contains(Doubt.ReleaseCheckFailing);

    /// <summary>The state word of one repository's tables, for health and the overview.</summary>
    public static TableState State(RepoTables r)
    {
        if (r.Entry.Kind != RepoKind.Library) return TableState.Ready;
        if (r.ReleaseTable is null)
        {
            if (r.Release is null) return r.ReleaseProblem is null ? TableState.Loading : TableState.Failed;
            if (r.Release.Kind == ReleaseKind.None) return TableState.Failed;
            return r.ReleaseProblem is null ? TableState.Loading : TableState.Failed;
        }
        return r.ReleaseTable.State switch
        {
            TableState.Failed => TableState.Failed,
            TableState.Partial => TableState.Partial,
            _ => TableState.Ready,
        };
    }

    /// <summary>
    /// The name rule (codebringer:02354 F3): a name answers for one class with certainty only when no other public class of
    /// that name and arity, in the tables searched, may be the one meant: a class whose base class could not be resolved
    /// (it may be a component too), or another component of the same name in another namespace (a question by name cannot
    /// reach it). Each such class is returned; any one makes a positive answer labelled and a member not-found uncertain.
    /// It does not count in health: the tables are complete, the name is what is shared.
    /// </summary>
    public static List<NameDoubt> NameDoubts(TypeRecord chosen, IEnumerable<(string Repo, ComponentTable Table)> searched)
    {
        var result = new List<NameDoubt>();
        foreach (var (repo, table) in searched)
        {
            foreach (var u in table.Unresolved.Where(u => u.Type.Name == chosen.Name && u.Type.Arity == chosen.Arity && !ReferenceEquals(u.Type, chosen)))
                result.Add(new NameDoubt(repo, u.Type, u.MissingBase));
            foreach (var t in table.Shadowed.Where(t => t.Name == chosen.Name && t.Arity == chosen.Arity && !ReferenceEquals(t, chosen)))
                result.Add(new NameDoubt(repo, t, null));
            // No component with the recorded version of a package its chain reaches, which this table pins at another version.
            foreach (var t in table.ExternalPinNonComponents.Where(t => t.Name == chosen.Name && t.Arity == chosen.Arity && !ReferenceEquals(t, chosen)))
                result.Add(new NameDoubt(repo, t, null, true));
        }
        return result;
    }

    /// <summary>
    /// The moved external pins that touch <paramref name="comp"/>'s chain. Only the answering table's own markers are read:
    /// they are its effective resolution (<see cref="ExternalPins.Effective"/>), what its binding universe took for each
    /// recorded package. A recorded link on the chain is doubtful when a marker names the same package and its
    /// <see cref="MovedPin.Recorded"/> is the version the link is bound to; a link bound to any other version (an exact pin
    /// nearer in this table's universe than a dependency's moved one) has no marker and is exact. Each pin is said once, with the
    /// table that supplied it (<see cref="MovedOnChainPin.Supplier"/>; null: this table's own pin). The components off such a
    /// chain are not doubtful.
    /// </summary>
    public static List<MovedOnChainPin> MovedOnChain(ComponentTable table, ComponentRecord comp) => MovedOnChain(table, comp.Chain);

    /// <summary>The same for any chain of <paramref name="table"/>: a component's, or a public class that is not a component.</summary>
    public static List<MovedOnChainPin> MovedOnChain(ComponentTable table, IReadOnlyList<ChainLink> chain)
    {
        var result = new List<MovedOnChainPin>();
        if (table.ExternalPinsMoved.Count == 0) return result;
        foreach (var link in chain)
        {
            if (!ExternalBases.IsRecorded(link.Type)) continue;
            foreach (var m in table.ExternalPinsMoved)
            {
                if (!string.Equals(link.Type.Project, ExternalBases.ProjectPrefix + m.Package, StringComparison.OrdinalIgnoreCase)) continue;
                if (m.Recorded != link.Version || result.Any(r => r.Pin == m)) continue;
                result.Add(new MovedOnChainPin(m, ExternalPins.SupplierOf(table, m.Package)));
            }
        }
        return result;
    }

    /// <summary>The not-found reason for a doubt, grouped by kind: fixed text and repository names only.</summary>
    public static string? Reason(Doubt d, IReadOnlyList<string> repos)
    {
        var list = string.Join(", ", repos);
        var s = repos.Count == 1 ? "" : "s";
        var be = repos.Count == 1 ? "is" : "are";
        return d switch
        {
            Doubt.NoTable => $"there is no table for {list}",
            Doubt.Partial => $"the table{s} of {list} {be} partial",
            Doubt.ReleaseNotBuilt or Doubt.ReleaseUnknown => $"{list} {(repos.Count == 1 ? "has" : "have")} no table now",
            Doubt.NewerRelease => $"the latest release table of {list} is not built, so an older release was searched instead",
            Doubt.InputsChanged => $"the table{s} of {list} {be} built against older versions of {(repos.Count == 1 ? "its" : "their")} pinned packages",
            Doubt.ReleaseCheckFailing => $"whether the table{s} of {list} {be} the newest cannot be checked now",
            Doubt.NameShared => $"another public class with this name in {list} may be the one meant",
            Doubt.ExternalPinMoved => $"the inherited members of {list} come from a recorded package version different from the one {(repos.Count == 1 ? "it pins" : "they pin")}",
            _ => null,
        };
    }

    /// <summary>The reasons a not-found over <paramref name="bases"/> (plus repositories with no table) is not categorical, in a fixed order.</summary>
    public static List<string> Reasons(IEnumerable<(string Repo, IReadOnlyList<Doubt> Doubts)> bases)
    {
        var byKind = new SortedDictionary<Doubt, List<string>>();
        foreach (var (repo, doubts) in bases)
        {
            foreach (var d in doubts.Distinct())
            {
                if (!byKind.TryGetValue(d, out var l)) byKind[d] = l = [];
                if (!l.Contains(repo)) l.Add(repo);
            }
        }
        // ReleaseNotBuilt and ReleaseUnknown read the same: one reason for both.
        if (byKind.Remove(Doubt.ReleaseUnknown, out var unknown))
        {
            if (!byKind.TryGetValue(Doubt.ReleaseNotBuilt, out var nb)) byKind[Doubt.ReleaseNotBuilt] = nb = [];
            nb.AddRange(unknown.Where(x => !nb.Contains(x)));
        }
        // A repository with no table at all is only that.
        if (byKind.TryGetValue(Doubt.NoTable, out var none))
        {
            foreach (var k in byKind.Keys.Where(k => k != Doubt.NoTable).ToList())
            {
                byKind[k].RemoveAll(none.Contains);
                if (byKind[k].Count == 0) byKind.Remove(k);
            }
        }
        return byKind.Select(kv => Reason(kv.Key, kv.Value)).OfType<string>().ToList();
    }
}

/// <summary>A reason an answer is not certain (<see cref="Certainty"/>). The order is the order reasons are given in.</summary>
public enum Doubt
{
    NoTable,
    Partial,
    ReleaseNotBuilt,
    ReleaseUnknown,
    NewerRelease,
    InputsChanged,
    ReleaseCheckFailing,
    /// <summary>The name is shared with another public class that may be the one meant (the name rule).</summary>
    NameShared,
    /// <summary>The component's chain passes through a recorded external package that its release pins at an unrecorded version.</summary>
    ExternalPinMoved,
}

/// <summary>
/// A moved external pin on a component's chain (<see cref="Certainty.MovedOnChain"/>) and the dependency whose pin it is:
/// <paramref name="Supplier"/> is null when the answering table's own pin decided.
/// </summary>
public sealed record MovedOnChainPin(MovedPin Pin, ComponentTable? Supplier)
{
    /// <summary>The answering table's own pin decided.</summary>
    public bool Own => Supplier is null;
}

/// <summary>
/// Another public class with the chosen one's name: its repository, the class, and why it may be the one meant: its missing
/// base (<paramref name="MissingBase"/>), or a moved pin (<paramref name="MovedPin"/>: it is no component with the recorded version
/// of a package its base chain reaches, but may be one with the pinned one; no package or version is named, because the class's
/// own chain is not kept here); neither: it is a component.
/// </summary>
public sealed record NameDoubt(string Repo, TypeRecord Type, string? MissingBase, bool MovedPin = false);

/// <summary>The table an answer comes from and every doubt about it. <see cref="NoRelease"/>: the library has no stable release on NuGet.</summary>
public sealed record Basis(ComponentTable? Table, IReadOnlyList<Doubt> Doubts, bool NoRelease)
{
    public bool Certain => Table is not null && Doubts.Count == 0;
}
