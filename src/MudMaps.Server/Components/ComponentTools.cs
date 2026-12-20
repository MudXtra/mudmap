using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace MudMaps.Server.Components;

/// <summary>A component tool's answer: the text, and whether it is a tool-level error (MCP <c>isError</c>).</summary>
public sealed record ComponentAnswer(string Text, bool IsError);

/// <summary>
/// <c>list_components</c> and <c>component_api</c> (design 1.1 to 1.3, 1.6). Every answer is built from the in-memory
/// snapshot only. This class depends on nothing but the snapshot source and the component options, so by construction it
/// cannot reach the upstream gate, graphify, GitHub or codeload (security review R3-1). Caller strings are used only as
/// dictionary keys and in comparisons, never in a path, a pattern or an outbound call.
/// <para>
/// The first line of an answer names its source. When the table is stale, unavailable or partial, a line saying so comes
/// first (<c>STALE:</c>, <c>UNAVAILABLE:</c>, <c>PARTIAL:</c>); a release table that is missing or failed never answers,
/// and there is no other table to answer from (owner decision 2026-11-29: the latest stable release on NuGet only). Text copied from a
/// repository (doc summaries, obsolete messages, default initializers) is quoted, and an answer that carries any ends
/// with <see cref="UpstreamText.QuotedFooter"/> (R3-5).
/// </para>
/// </summary>
public sealed class ComponentTools(IComponentSnapshotSource source, IOptions<ComponentOptions> options)
{
    public const string ListTool = "list_components";
    public const string ApiTool = "component_api";

    public static readonly IReadOnlySet<string> Names = new HashSet<string>(StringComparer.Ordinal) { ListTool, ApiTool };

    /// <summary>The answer ceiling: 8,000 tokens at a conservative 3 characters a token (the graph tools' ceiling).</summary>
    public const int MaxAnswerChars = 24_000;

    /// <summary>Longest component or member name accepted.</summary>
    public const int MaxNameLength = 100;

    /// <summary>Only this much of a name is compared when looking for near names (security review F11).</summary>
    public const int MaxNeedle = 64;

    public const int MaxNear = 5;
    public const int NearDistance = 3;
    private const int MaxEnumValues = 24;
    private const int MaxListMatches = 200;

    public const string FactsFooter = "Types are as written in source, not resolved by a compiler. A default is the declaration's initializer as written (\"none set\": it has none); a value set in a constructor or OnInitialized is not read.";

    // ---------------- Argument rules (security review R3-3) ----------------

    /// <summary>
    /// A component or member name: an ASCII identifier, optionally with a generic suffix of identifier characters,
    /// <c>,</c>, spaces and nested <c>&lt;&gt;</c>, such as <c>MudSelect&lt;T&gt;</c>. Checked character by character,
    /// with no regular expression.
    /// </summary>
    public static bool IsName(string s)
    {
        if (s.Length is 0 or > MaxNameLength) return false;
        if (!(char.IsAsciiLetter(s[0]) || s[0] == '_')) return false;
        var i = 1;
        while (i < s.Length && (char.IsAsciiLetterOrDigit(s[i]) || s[i] == '_')) i++;
        if (i == s.Length) return true;
        if (s[i] != '<' || s[^1] != '>') return false;
        var depth = 0;
        for (; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '<')
            {
                if (++depth > 4) return false;
            }
            else if (c == '>')
            {
                if (--depth < 0) return false;
                if (depth == 0 && i != s.Length - 1) return false;
            }
            else if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or ',' or ' ')) return false;
        }
        return depth == 0;
    }

    /// <summary>The name without its generic suffix, and the number of type arguments the suffix gives (null without one).</summary>
    public static (string Name, int? Arity) SplitName(string s)
    {
        var lt = s.IndexOf('<');
        if (lt < 0) return (s, null);
        var depth = 0;
        var commas = 0;
        foreach (var c in s.AsSpan(lt))
        {
            if (c == '<') depth++;
            else if (c == '>') depth--;
            else if (c == ',' && depth == 1) commas++;
        }
        return (s[..lt], commas + 1);
    }

    /// <summary>The argument rule a public call breaks, or null. Called by the public validator after the schema checks.</summary>
    public static string? CheckArgument(string tool, string key, string value)
    {
        if (!Names.Contains(tool)) return null;
        if (key is "component" or "member" && !IsName(value))
            return $"{key} must be a name of letters, digits and _, optionally with a generic suffix such as <T>, at most {MaxNameLength} characters";
        return null;
    }

    // ---------------- Entry point ----------------

    /// <summary>Answers a validated call. Never throws for table content; a failure of the snapshot source itself is the caller's to contain.</summary>
    public ComponentAnswer Run(string tool, JsonObject args)
    {
        if (!options.Value.Enabled) return new("Component tables are turned off on this server.", true);
        var snap = source.Snapshot;
        if (!snap.Enabled || snap.Repos.Count == 0)
            return new("UNAVAILABLE: the component tables are still being built (loading), and there is no set time for them to be ready.", true);
        return tool switch
        {
            ListTool => List(snap, Str(args, "repo"), Str(args, "query")),
            ApiTool => Api(snap, Str(args, "component")!, Str(args, "repo"), Str(args, "member"),
                args["descriptions"] is JsonValue d && d.GetValueKind() == JsonValueKind.True),
            _ => new("unknown component tool", true),
        };
    }

    private static string? Str(JsonObject args, string key) =>
        args[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    // ---------------- Which table answers ----------------

    /// <summary>The table that answers for a repository, the lines that come before the answer, the label used, and the doubts about it.</summary>
    private sealed record Pick(RepoTables Repo, ComponentTable Table, List<string> Lines, IReadOnlyList<Doubt> Doubts)
    {
        /// <summary>Other public classes with the component's name (the name rule): their repositories make a member not-found uncertain.</summary>
        public IReadOnlyList<NameDoubt> NameDoubts { get; init; } = [];

        /// <summary>
        /// A name-only hit: the other libraries that were to be searched and had no table or a doubtful one (cross-review
        /// A1). A component of the name may be there, so the hit is labelled and a member not-found is uncertain.
        /// </summary>
        public IReadOnlyList<(string Repo, IReadOnlyList<Doubt> Doubts)> OtherDoubts { get; init; } = [];
    }

    /// <summary>
    /// Chooses the table, or gives the reason there is none. Which table answers and what is doubtful about it is
    /// <see cref="Certainty.Assess"/>'s decision; this only writes the lines for it.
    /// </summary>
    private static (Pick? Pick, string? Problem) Select(RepoTables r)
    {
        var e = r.Entry;
        if (e.Kind != RepoKind.Library)
            return (null, $"{e.Repo} ships no components ({(e.Kind == RepoKind.App ? "it is an app" : "it has no component library")}).");
        var basis = Certainty.Assess(r);
        var lines = new List<string>();
        var problem = Fixed(r.ReleaseProblem);
        var ver = r.Release?.Tag;
        foreach (var d in basis.Doubts)
        {
            switch (d)
            {
                case Doubt.NewerRelease:
                    lines.Add($"STALE: built from {basis.Table!.Version} (commit {Short(basis.Table.Commit)}); the latest release on NuGet is {ver} (commit {Short(r.Release!.Commit!)}), whose table is not built{(problem is null ? " yet" : $" ({problem})")}.");
                    break;
                case Doubt.ReleaseCheckFailing:
                    lines.Add(r.ReleaseCheckedAt is { } at
                        ? $"STALE: the daily NuGet check has not succeeded since {at.UtcDateTime:yyyy-MM-dd HH:mm}Z{(problem is null ? "" : $": {problem}")}; {ver} may no longer be the latest release."
                        : $"STALE: the daily NuGet check has not succeeded yet{(problem is null ? "" : $": {problem}")}; {ver} may not be the latest release.");
                    break;
                case Doubt.ReleaseNotBuilt:
                    var why = r.ReleaseTable is not null ? "failed to build" : problem is null ? "still being built" : $"not available ({problem})";
                    lines.Add($"UNAVAILABLE: the {e.Repo} table for {ver} is {why}, so this library has no answer now.");
                    break;
                case Doubt.ReleaseUnknown:
                    lines.Add($"UNAVAILABLE: {e.Repo} has no table yet: its latest NuGet release is not known{(problem is null ? "" : $" ({problem})")}.");
                    break;
            }
        }
        if (basis.Table is not { } t)
        {
            if (basis.NoRelease) return (null, $"UNAVAILABLE: {e.Repo} has no stable release on NuGet ({e.NuGetId}), so it has no table.");
            return (null, lines[0]);
        }
        if (basis.Doubts.Contains(Doubt.InputsChanged))
            lines.Insert(0, $"STALE: built from commit {Short(t.Commit)} against older versions of its pinned packages; the rebuild against the current ones failed, so inherited members may be out of date.");
        lines.Add(Header(r, t));
        AddPartial(lines, t);
        return (new Pick(r, t, lines, basis.Doubts), null);
    }

    private static void AddPartial(List<string> lines, ComponentTable t)
    {
        if (t.State != TableState.Partial) return;
        lines.Insert(0, t.Failures.Count > 0
            ? $"PARTIAL: {t.Failures.Count} file{(t.Failures.Count == 1 ? "" : "s")} of this version could not be read; members declared there, or inherited through the pins they set, may be missing."
            : "PARTIAL: some pinned versions of this version have no table or an incomplete one; inherited members may be missing.");
    }

    /// <summary>A reason from the table service, which is fixed text; cleaned again so it can never carry anything else.</summary>
    private static string? Fixed(string? reason) => UpstreamText.Clean(reason, 120);

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    private static string Header(RepoTables r, ComponentTable t) =>
        $"{r.Entry.Repo} · release {t.Version} on NuGet ({r.Entry.NuGetId}) · commit {Short(t.Commit)} · {License(r.Entry, t)}";

    private static string License(ManifestEntry e, ComponentTable t) => t.License switch
    {
        LicenseState.Match => e.License,
        LicenseState.Copyleft => $"{e.License}, facts only (copyleft: no copied text)",
        LicenseState.Mismatch => $"{e.License}, facts only (the licence file does not match)",
        LicenseState.Missing => $"{e.License}, facts only (no licence file)",
        _ => $"{e.License}, facts only (licence not recognised)",
    };

    private static IEnumerable<RepoTables> Ordered(ComponentsSnapshot snap) =>
        snap.Repos.Values.OrderBy(r => r.Entry.Repo == ComponentManifest.CoreRepo ? 0 : 1).ThenBy(r => r.Entry.Repo, StringComparer.Ordinal);

    // ---------------- list_components ----------------

    private static ComponentAnswer List(ComponentsSnapshot snap, string? repo, string? query)
    {
        var q = UpstreamText.Clean(query, 64);
        var a = new Answer();
        if (repo is not null)
        {
            if (!snap.Repos.TryGetValue(repo, out var r)) return new($"{repo} has no component tables on this server.", true);
            var (pick, problem) = Select(r);
            if (pick is null) return new(problem!, true);
            a.Lines.AddRange(pick.Lines);
            var comps = pick.Table.Components.Values
                .Where(c => q is null || c.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                .OrderBy(c => c.Name, StringComparer.Ordinal).ThenBy(c => c.Type.Arity).ToList();
            // The per-component check of an answer applies to each row: one on a moved external pin is marked, its siblings are not.
            var moved = comps.Select(c => Certainty.MovedOnChain(pick.Table, c)).ToList();
            if (MovedNote(moved) is { } note) a.Lines.Add(note);
            a.Lines.Add(q is null ? $"{comps.Count} components:" : $"{comps.Count} components whose name contains {q}:");
            for (var i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                a.Lines.Add($"  {Display(c.Type)} · base {Base(c)}{(c.Type.Obsolete is not null ? " · obsolete" : "")}{(moved[i].Count > 0 ? " · STALE" : "")}");
            }
            a.Footers.Add("Ask component_api for one component's parameters, events and methods.");
            return a.Finish(false);
        }
        if (q is not null)
        {
            // Every library is searched or named as not searched, and every hit carries the labels of its table: the
            // list decides through Certainty as an answer does (cross-review F5).
            var hits = new List<string>();
            var noTable = new List<string>();
            var partial = new List<string>();
            var staleRepos = new List<string>();
            var movedHits = new List<List<MovedOnChainPin>>();
            foreach (var r in Ordered(snap).Where(r => r.Entry.Kind == RepoKind.Library))
            {
                if (Select(r).Pick is not { } pick)
                {
                    noTable.Add(r.Entry.Repo);
                    continue;
                }
                var tag = "";
                if (pick.Doubts.Any(Certainty.IsStale))
                {
                    tag += " · STALE";
                    staleRepos.Add(r.Entry.Repo);
                }
                if (pick.Doubts.Contains(Doubt.Partial))
                {
                    tag += " · PARTIAL";
                    partial.Add(r.Entry.Repo);
                }
                foreach (var c in pick.Table.Components.Values.Where(c => c.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                             .OrderBy(c => c.Name, StringComparer.Ordinal))
                {
                    // A hit on a moved external pin is marked as its table's doubts are; the table's other hits are not.
                    var moved = Certainty.MovedOnChain(pick.Table, c);
                    movedHits.Add(moved);
                    hits.Add($"  {Display(c.Type)} · {r.Entry.Repo}{tag}{(moved.Count > 0 && !tag.Contains("STALE", StringComparison.Ordinal) ? " · STALE" : "")}");
                }
            }
            static string Join(List<string> l) => string.Join(", ", l);
            static bool One(List<string> l) => l.Count == 1;
            if (partial.Count > 0)
                a.Lines.Add($"PARTIAL: the table{(One(partial) ? "" : "s")} of {Join(partial)} {(One(partial) ? "is" : "are")} partial, so components may be missing from this list (marked PARTIAL).");
            if (staleRepos.Count > 0)
                a.Lines.Add($"STALE: the table{(One(staleRepos) ? "" : "s")} of {Join(staleRepos)} may be older than the newest code (marked STALE).");
            if (MovedNote(movedHits.Take(MaxListMatches).ToList()) is { } movedNote) a.Lines.Add(movedNote);
            if (noTable.Count > 0)
                a.Lines.Add($"UNAVAILABLE: {Join(noTable)} {(One(noTable) ? "has" : "have")} no table now, so {(One(noTable) ? "its" : "their")} components are not in this list.");
            a.Lines.Add($"Mud Maps component tables · {Label} · {hits.Count} components whose name contains {q}{(hits.Count > MaxListMatches ? $" (first {MaxListMatches} shown)" : "")}:");
            a.Lines.AddRange(hits.Take(MaxListMatches));
            a.Footers.Add("Ask component_api for one component's parameters, events and methods.");
            return a.Finish(false);
        }
        var rows = new List<string>();
        var stale = 0;
        foreach (var r in snap.Repos.Values.OrderBy(r => r.Entry.Repo, StringComparer.Ordinal))
        {
            var e = r.Entry;
            if (e.Kind != RepoKind.Library)
            {
                rows.Add($"{e.Repo} · {(e.Kind == RepoKind.App ? "app: no shipped components" : "no components")} · {e.License}");
                continue;
            }
            var release = r.Release switch
            {
                { Tag: { } t, Commit: { } c } => $"{e.NuGetId} {t} ({Short(c)})",
                { Kind: ReleaseKind.None } => $"{e.NuGetId}: no stable release",
                _ => $"{e.NuGetId}: not known yet",
            };
            var (pick, _) = Select(r);
            var isStale = Certainty.Stale(r);
            if (isStale) stale++;
            var count = pick is null ? "no table" : $"{pick.Table.Components.Count} components";
            var lic = pick is null ? e.License : License(e, pick.Table);
            rows.Add($"{e.Repo} · library · {release} · {count} · {lic} · {r.State.ToString().ToLowerInvariant()}{(isStale ? " · STALE" : "")}");
        }
        if (stale > 0) a.Lines.Add($"STALE: {stale} of the repositories below have a stale table (marked STALE).");
        a.Lines.Add($"Mud Maps component tables · {Label} · {snap.Overall.ToString().ToLowerInvariant()} · {snap.Repos.Count} repositories:");
        a.Lines.AddRange(rows);
        a.Footers.Add("Component answers are from each library's latest stable release on NuGet, rebuilt once a day.");
        return a.Finish(false);
    }

    private const string Label = "latest NuGet releases";

    /// <summary>
    /// The line that says why rows are marked STALE for a moved external pin: how many of the rows shown, and which pins (a pin
    /// of a table the component builds on says whose). Null when no row is.
    /// </summary>
    private static string? MovedNote(IReadOnlyList<List<MovedOnChainPin>> rows)
    {
        var affected = rows.Where(m => m.Count > 0).ToList();
        if (affected.Count == 0) return null;
        var pins = affected.SelectMany(m => m).DistinctBy(m => (m.Pin, m.Supplier?.Repo, m.Supplier?.Version)).Select(m =>
            $"{m.Pin.Package} is recorded from {m.Pin.Recorded}, pinned {m.Pin.Pin}{(m.Own ? "" : $" by {m.Supplier!.Repo} {m.Supplier.Version}")}");
        return $"STALE: {affected.Count} of the components below (marked STALE) inherit members of a recorded package at another version than the one pinned: {string.Join("; ", pins)}.";
    }

    private static string Base(ComponentRecord c) => c.Chain.Count > 1 ? c.Chain[1].Display : c.ChainEnd;

    /// <summary>A type as a reader writes it: <c>MudSelect&lt;T&gt;</c>.</summary>
    private static string Display(TypeRecord t) => t.Arity == 0 ? t.Name : $"{t.Name}<{string.Join(", ", t.TypeParams.Select(p => p.Name))}>";

    // ---------------- component_api ----------------

    private static ComponentAnswer Api(ComponentsSnapshot snap, string component, string? repo, string? member, bool descriptions)
    {
        var (name, arity) = SplitName(component);
        var shown = UpstreamText.HasTokenPrefix(component) ? "[name withheld]" : component;
        IEnumerable<RepoTables> targets;
        if (repo is not null)
        {
            if (!snap.Repos.TryGetValue(repo, out var only)) return new($"{repo} has no component tables on this server.", true);
            targets = [only];
        }
        else
        {
            targets = Ordered(snap).Where(r => r.Entry.Kind == RepoKind.Library);
        }

        var hits = new List<(Pick Pick, ComponentRecord Comp)>();
        var unavailable = new List<string>();
        var searched = new List<Pick>();
        string? onlyProblem = null;
        foreach (var r in targets)
        {
            var (pick, problem) = Select(r);
            if (pick is null)
            {
                unavailable.Add(r.Entry.Repo);
                onlyProblem = problem;
                continue;
            }
            searched.Add(pick);
            var found = Find(pick.Table, name, arity);
            if (found.Count > 1)
                return new($"{shown} names {found.Count} components in {r.Entry.Repo}: {string.Join(", ", found.Select(f => Display(f.Type)))}. Give the generic suffix, for example {Display(found[^1].Type)}.", true);
            if (found.Count == 1) hits.Add((pick, found[0]));
        }
        // The one repository asked about is a library with no table: nothing was searched, so this is no not-found either.
        // An app or a repository with no component library ships none: that is known, and said as it was (security review S3).
        if (repo is not null && hits.Count == 0 && onlyProblem is not null)
            return snap.Repos[repo].Entry.Kind == RepoKind.Library
                ? new($"{onlyProblem} Whether {shown} is a component there is not known: this is {Certainty.NotConfirmed}.", true)
                : new(onlyProblem, true);
        if (hits.Count > 1)
            return new($"{shown} is a component in {hits.Count} repositories: {string.Join(", ", hits.Select(h => h.Pick.Repo.Entry.Repo))}. Give repo to choose one.", true);
        if (hits.Count == 0) return NotFound(snap, shown, name, arity, repo, unavailable, searched);

        var (p, comp) = hits[0];
        // The name rule: another public class with this name in the tables searched may be the one meant (02354 F3).
        var shared = Certainty.NameDoubts(comp.Type, searched.Select(pk => (pk.Repo.Entry.Repo, pk.Table)));
        if (shared.Count > 0)
        {
            var lines = shared.Take(3).Select(d => d.MissingBase is { } mb
                ? $"UNAVAILABLE: {d.Repo} also has a public class {Display(d.Type)} (namespace {d.Type.Namespace}) whose base class {mb} is not in the tables, so it may be a component too; this answer is for {Display(comp.Type)} in {p.Repo.Entry.Repo} (namespace {comp.Type.Namespace})."
                : d.MovedPin
                ? $"UNAVAILABLE: {d.Repo} also has a public class {Display(d.Type)} (namespace {d.Type.Namespace}) that is not a component with the recorded version of a package its base chain reaches, which is pinned at another version, so it may be a component too; this answer is for {Display(comp.Type)} in {p.Repo.Entry.Repo} (namespace {comp.Type.Namespace})."
                : $"UNAVAILABLE: {d.Repo} also has a component {Display(d.Type)} (namespace {d.Type.Namespace}) that a question by name cannot reach; this answer is for {Display(comp.Type)} in {p.Repo.Entry.Repo} (namespace {comp.Type.Namespace}).").ToList();
            p = p with { Lines = [.. lines, .. p.Lines], Doubts = [.. p.Doubts, Doubt.NameShared], NameDoubts = shared };
        }
        // A moved external pin on this component's chain: the members it inherits from that package are the recorded version's,
        // not the one this release pins. Said first, and a member not-found on it is not a confirmed not-found. Components off
        // that chain are not touched (mm-external-pins).
        var moved = Certainty.MovedOnChain(p.Table, comp);
        if (moved.Count > 0)
            p = p with
            {
                Lines = [.. moved.Select(m => m.Own
                    ? $"STALE: the members {Display(comp.Type)} inherits from {m.Pin.Package} are recorded from {m.Pin.Recorded}; this release pins {m.Pin.Pin}."
                    : $"STALE: the members {Display(comp.Type)} inherits from {m.Pin.Package} are recorded from {m.Pin.Recorded}; {m.Supplier!.Repo} {m.Supplier.Version}, which it builds on, pins {m.Pin.Pin}."), .. p.Lines],
                Doubts = [.. p.Doubts, Doubt.ExternalPinMoved],
            };
        // A question by name alone took the one hit, but a library that was to be searched had no table, or one with doubts:
        // a component of the name may be there (cross-review A1). The answer says so, and a member not-found is uncertain.
        if (repo is null)
        {
            var chosen = p.Repo.Entry.Repo;
            var others = unavailable.Where(r => r != chosen).Select(r => (r, (IReadOnlyList<Doubt>)[Doubt.NoTable]))
                .Concat(searched.Where(pk => pk.Repo.Entry.Repo != chosen && pk.Doubts.Count > 0).Select(pk => (pk.Repo.Entry.Repo, pk.Doubts)))
                .ToList();
            var reasons = Certainty.Reasons(others);
            if (reasons.Count > 0)
                p = p with
                {
                    Lines = [$"UNAVAILABLE: {Display(comp.Type)} was found only in {chosen}, but not every other library could be searched with certainty ({string.Join("; ", reasons)}), so a component of this name in one of them may be the one meant.", .. p.Lines],
                    OtherDoubts = others,
                };
        }
        return member is null ? Render(snap, p, comp, descriptions) : Member(snap, p, comp, member);
    }

    private static List<ComponentRecord> Find(ComponentTable t, string name, int? arity)
    {
        var all = t.Components.Values.Where(c => c.Name == name && (arity is null || c.Type.Arity == arity)).ToList();
        // MudChart and MudChart<T>: without a suffix, the non-generic one is meant.
        if (arity is null && all.Count > 1 && all.Count(c => c.Type.Arity == 0) == 1) return all.Where(c => c.Type.Arity == 0).ToList();
        return all;
    }

    private static ComponentAnswer NotFound(ComponentsSnapshot snap, string shown, string name, int? arity, string? repo,
        List<string> unavailable, List<Pick> searched)
    {
        var a = new Answer();
        // Not "any mapped repository": ThemeManager and MudXThemeCreator are mapped but have no component tables (owner decision 2026-11-27).
        var where = repo is null ? $"any repository with component tables ({Label})" : $"{repo} (latest NuGet release)";
        // A not-found is the answer an agent may call a name wrong on, so it is categorical only as Certainty states:
        // every repository it covers has a table, every table it searched is certain (Ready, the one asked for, fresh),
        // and the name is not a class whose base could not be found (cross-review finding 5, 02348 M4 and M5).
        // Otherwise the first line says why it is not a confirmed not-found.
        var unresolved = searched
            .SelectMany(pk => pk.Table.Unresolved.Where(u => u.Type.Name == name && (arity is null || u.Type.Arity == arity))
                .Select(u => (Repo: pk.Repo.Entry.Repo, u.Type, u.MissingBase)))
            .Take(3).ToList();
        foreach (var u in unresolved)
            a.Lines.Add($"UNAVAILABLE: {Display(u.Type)} is a public class in {u.Repo} whose base class {u.MissingBase} is not in the tables, so whether it is a component is not known; this is {Certainty.NotConfirmed}.");
        // A public class of this name that is no component with the recorded version of a package its chain reaches, whose pin
        // moved: with the pinned version it may be one (the name rule; a fixed reason).
        var movedClasses = searched
            .SelectMany(pk => pk.Table.ExternalPinNonComponents.Where(t => t.Name == name && (arity is null || t.Arity == arity))
                .Select(t => (Repo: pk.Repo.Entry.Repo, Type: t)))
            .Take(3).ToList();
        foreach (var m in movedClasses)
            a.Lines.Add($"UNAVAILABLE: {Display(m.Type)} is a public class in {m.Repo} that is not a component with the recorded version of a package its base chain reaches, which is pinned at another version, so whether it is a component is not known; this is {Certainty.NotConfirmed}.");
        var reasons = Certainty.Reasons(unavailable.Select(r => (r, (IReadOnlyList<Doubt>)[Doubt.NoTable]))
            .Concat(searched.Select(pk => (pk.Repo.Entry.Repo, pk.Doubts))));
        var uncertain = unresolved.Count > 0 || movedClasses.Count > 0 || reasons.Count > 0;
        if (unresolved.Count == 0 && movedClasses.Count == 0 && reasons.Count > 0)
            a.Lines.Add($"UNAVAILABLE: {shown} was not found, but this is {Certainty.NotConfirmed}: {string.Join("; ", reasons)}.");
        else if ((unresolved.Count > 0 || movedClasses.Count > 0) && reasons.Count > 0)
            a.Lines.Add($"Also: {string.Join("; ", reasons)}.");
        a.Lines.Add(uncertain
            ? $"No component named {shown} was found in the tables available for {where}."
            : $"{shown} is not a component in {where}.");
        // In another repository: say so rather than leave the caller guessing.
        if (repo is not null)
        {
            var elsewhere = Ordered(snap).Where(r => r.Entry.Repo != repo && Select(r).Pick is { } pk && Find(pk.Table, name, arity).Count > 0)
                .Select(r => r.Entry.Repo).ToList();
            if (elsewhere.Count > 0) a.Lines.Add($"A component named {shown} is in {string.Join(", ", elsewhere)}.");
        }
        var candidates = Ordered(snap)
            .Select(r => Select(r).Pick).OfType<Pick>()
            .SelectMany(pk => pk.Table.Components.Values.Select(c => c.Name));
        var near = Near(name, candidates);
        if (near.Count > 0) a.Lines.Add($"Near names: {string.Join(", ", near)}.");
        return a.Finish(true);
    }

    // ---------------- The short answer ----------------

    private static bool IsEvent(ResolvedParameter p) => p.Type.StartsWith("EventCallback", StringComparison.Ordinal);

    private static ComponentAnswer Render(ComponentsSnapshot snap, Pick pick, ComponentRecord comp, bool descriptions)
    {
        var a = new Answer();
        a.Lines.AddRange(pick.Lines);
        var t = comp.Type;
        var chain = string.Join(" → ", comp.Chain.Skip(1).Select(l => l.Display).Append(comp.ChainEnd));
        a.Lines.Add($"{Display(t)} · namespace {t.Namespace} · base {chain}");
        foreach (var tp in t.TypeParams.Where(tp => tp.Constraint is not null)) a.Lines.Add($"type parameter {tp.Name}: where {tp.Name} : {tp.Constraint}");
        if (t.Obsolete is { } ob) a.Lines.Add("obsolete" + (Prose(a, ob.Message, comp.Chain[0].ProseAllowed) is { } om ? $": {om}" : ""));
        if (pick.Table.Pins.Count > 0)
            a.Lines.Add($"inherited members from {string.Join(", ", pick.Table.Pins.Select(kv => $"{kv.Key} {kv.Value}"))}{(pick.Table.TargetFramework is { } tf ? $" (the {tf} build)" : "")}");
        if (descriptions && t.Doc is { } td && Prose(a, td, comp.Chain[0].ProseAllowed) is { } tdq) a.Lines.Add($"doc: {tdq}");

        var events = comp.Parameters.Where(IsEvent).ToList();
        var props = comp.Parameters.Where(p => !IsEvent(p)).ToList();
        var eventNames = events.ToDictionary(e => e.Property.Name, e => e.Type, StringComparer.Ordinal);
        var propNames = props.Select(p => p.Property.Name).ToHashSet(StringComparer.Ordinal);
        a.Lines.Add($"parameters: {props.Count}, events: {events.Count}");
        foreach (var group in props.GroupBy(p => p.DeclaredBy))
        {
            var list = group.ToList();
            a.Lines.Add(group.Key.Equals(comp.Chain[0]) ? $"own ({list.Count}):" : $"from {group.Key.Display}{Origin(pick, group.Key)} ({list.Count}):");
            foreach (var p in list) a.Lines.Add("  " + ParamLine(a, p, eventNames, propNames, descriptions));
        }
        if (events.Count > 0)
        {
            a.Lines.Add($"events ({events.Count}):");
            foreach (var e in events)
            {
                var from = e.DeclaredBy.Equals(comp.Chain[0]) ? "" : $" · from {e.DeclaredBy.Display}";
                a.Lines.Add("  " + e.Property.Name + " · " + e.Type + from + Flags(a, e, descriptions, null));
            }
        }
        var enums = EnumValues(pick.Table, props);
        if (enums.Count > 0)
        {
            a.Lines.Add("enum values:");
            a.Lines.AddRange(enums.Select(x => "  " + x));
        }
        var methods = Methods(comp);
        if (methods.Count > 0)
        {
            a.Lines.Add($"methods ({methods.Count}):");
            foreach (var (m, link) in methods)
            {
                var from = link.Equals(comp.Chain[0]) ? "" : $" · from {link.Display}";
                var obs = m.Obsolete is { } mo ? " · obsolete" + (Prose(a, mo.Message, link.ProseAllowed) is { } q ? $": {q}" : "") : "";
                var doc = descriptions && m.Doc is { } md && Prose(a, md, link.ProseAllowed) is { } dq ? $" · doc: {dq}" : "";
                a.Lines.Add($"  {TableText.Substitute(m.Signature, link.Substitution)}{from}{obs}{doc}");
            }
        }
        a.Footers.Add(FactsFooter);
        if (!descriptions) a.Footers.Add("Add descriptions=true for one-line descriptions, or member=<name> for one member in full.");
        a.Attribute(comp.ProseSources(descriptions), snap);
        return a.Finish(false);
    }

    /// <summary>Where an inherited group comes from when it is not this table: the repository and version.</summary>
    // A recorded package's version is the package's, not a release of its repository: that repository's tag of the same
    // number is another commit (security review R-2).
    private static string Origin(Pick pick, ChainLink link) =>
        link.Repo == pick.Table.Repo && link.Version == pick.Table.Version ? ""
        : ExternalBases.IsRecorded(link.Type) ? $" · {link.Repo}, package {link.Version}"
        : $" · {link.Repo} {link.Version}";

    private static string ParamLine(Answer a, ResolvedParameter p, Dictionary<string, string> events, HashSet<string> props, bool descriptions)
    {
        var prop = p.Property;
        var def = prop.Default is { } d ? a.Quote(d) : "none set";
        string? twoWay = null;
        if (events.TryGetValue(prop.Name + "Changed", out var et) && et == $"EventCallback<{p.Type}>")
            twoWay = $"two-way with {prop.Name}Changed" + (props.Contains(prop.Name + "Expression") ? $" and {prop.Name}Expression" : "");
        return $"{prop.Name} · {p.Type}{Framework(prop)} · default: {def}{Flags(a, p, descriptions, twoWay)}";
    }

    /// <summary>The framework builds a member exists in, as server text after its type: " (net11.0 and later)" (FC-3).</summary>
    private static string Framework(PropertyRecord prop) => prop.Framework is { } f ? $" ({f})" : "";

    private static string Flags(Answer a, ResolvedParameter p, bool descriptions, string? twoWay)
    {
        var prop = p.Property;
        var f = new List<string>();
        if (prop.EditorRequired) f.Add("required");
        if (prop.IsCascading) f.Add("cascading");
        if (prop.CaptureUnmatched) f.Add("capture-unmatched");
        if (twoWay is not null) f.Add(twoWay);
        if (prop.Obsolete is { } o) f.Add("obsolete" + (Prose(a, o.Message, p.DeclaredBy.ProseAllowed) is { } q ? $": {q}" : ""));
        if (descriptions && prop.Doc is { } doc && Prose(a, doc, p.DeclaredBy.ProseAllowed) is { } dq) f.Add($"doc: {dq}");
        return f.Count == 0 ? "" : " · " + string.Join(" · ", f);
    }

    /// <summary>Prose copied from a repository, quoted and counted; null when there is none or its licence withholds it.</summary>
    private static string? Prose(Answer a, string? text, bool allowed) => text is null || !allowed ? null : a.Quote(text);

    private static List<string> EnumValues(ComponentTable table, List<ResolvedParameter> props)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var p in props)
        {
            var type = p.Type.TrimEnd('?');
            if (type.Length == 0 || !type.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.')) continue;
            var simple = type[(type.LastIndexOf('.') + 1)..];
            if (!seen.Add(simple)) continue;
            if (EnumType(table, simple, 0) is not { } en || en.EnumMembers.Count == 0) continue;
            var shown = en.EnumMembers.Take(MaxEnumValues).ToList();
            var more = en.EnumMembers.Count - shown.Count;
            result.Add($"{simple}: {string.Join(", ", shown)}{(more > 0 ? $" (and {more} more)" : "")}");
        }
        return result;
    }

    private static TypeRecord? EnumType(ComponentTable t, string key, int depth)
    {
        if (depth > 4) return null;
        if (t.ByKey(key).FirstOrDefault(x => x.IsEnum) is { } hit) return hit;
        foreach (var d in t.Dependencies)
        {
            if (EnumType(d, key, depth + 1) is { } h) return h;
        }
        return null;
    }

    /// <summary>Public instance methods along the chain, the most-derived declaration of each signature first.</summary>
    private static List<(MethodRecord Method, ChainLink Link)> Methods(ComponentRecord comp)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<(MethodRecord, ChainLink)>();
        foreach (var link in comp.Chain)
        {
            foreach (var m in link.Type.Methods)
            {
                if (m.IsStatic) continue;
                var sig = TableText.Substitute(m.Signature, link.Substitution);
                // An override is the same name and parameter list; the return type text is not compared.
                var key = sig[(sig.IndexOf(m.Name, StringComparison.Ordinal) is var i and >= 0 ? i : 0)..];
                if (seen.Add(key)) result.Add((m, link));
            }
        }
        return result;
    }

    // ---------------- member ----------------

    private static ComponentAnswer Member(ComponentsSnapshot snap, Pick pick, ComponentRecord comp, string member)
    {
        var shown = UpstreamText.HasTokenPrefix(member) ? "[name withheld]" : member;
        var a = new Answer();
        a.Lines.AddRange(pick.Lines);
        var t = comp.Type;
        var p = comp.Parameters.FirstOrDefault(x => x.Property.Name == member);
        var methods = Methods(comp).Where(m => m.Method.Name == member).ToList();
        if (p is not null)
        {
            var prop = p.Property;
            a.Lines.Add($"{Display(t)}.{prop.Name} · {(IsEvent(p) ? "event callback" : "parameter")} · {p.Type}{Framework(prop)}");
            a.Lines.Add($"declared on {p.DeclaredBy.Display}{Origin(pick, p.DeclaredBy)}");
            if (!IsEvent(p)) a.Lines.Add($"default: {(prop.Default is { } d ? a.Quote(d) : "none set")}");
            var flags = new List<string>();
            if (prop.EditorRequired) flags.Add("required ([EditorRequired])");
            if (prop.IsCascading) flags.Add("cascading");
            if (prop.CaptureUnmatched) flags.Add("captures unmatched attributes");
            var changed = comp.Parameters.FirstOrDefault(x => x.Property.Name == prop.Name + "Changed");
            if (changed is not null && changed.Type == $"EventCallback<{p.Type}>") flags.Add($"two-way with {prop.Name}Changed");
            if (flags.Count > 0) a.Lines.Add("flags: " + string.Join(", ", flags));
            if (prop.Obsolete is { } o) a.Lines.Add("obsolete" + (Prose(a, o.Message, p.DeclaredBy.ProseAllowed) is { } oq ? $": {oq}" : ""));
            a.Lines.Add(DocLine(a, prop.Doc, p.DeclaredBy));
            a.Footers.Add(FactsFooter);
            a.Attribute(Sources(prop.Doc ?? prop.Obsolete?.Message, p.DeclaredBy), snap);
            return a.Finish(false);
        }
        if (methods.Count > 0)
        {
            var sources = new List<(string, string)>();
            foreach (var (m, link) in methods)
            {
                a.Lines.Add($"{Display(t)}.{TableText.Substitute(m.Signature, link.Substitution)} · method · declared on {link.Display}{Origin(pick, link)}");
                if (m.Obsolete is { } o) a.Lines.Add("  obsolete" + (Prose(a, o.Message, link.ProseAllowed) is { } oq ? $": {oq}" : ""));
                a.Lines.Add("  " + DocLine(a, m.Doc, link));
                sources.AddRange(Sources(m.Doc ?? m.Obsolete?.Message, link));
            }
            a.Footers.Add(FactsFooter);
            a.Attribute(sources.Distinct().ToList(), snap);
            return a.Finish(false);
        }

        // Not a member: near members of this component, and where a member by that name is declared instead (design 1.3).
        // Categorical only when the component's table is certain (Certainty): otherwise the member may be declared in a
        // file that was not read, inherited through a pin whose table is incomplete, or added since (security review 4.5).
        var kinds = "parameter, event or method";
        var label = pick.Table.Version;
        var reasons = Certainty.Reasons(new[] { (pick.Repo.Entry.Repo, (IReadOnlyList<Doubt>)pick.Doubts.Where(d => d != Doubt.NameShared).ToList()) }
            .Concat(pick.NameDoubts.Select(d => (d.Repo, (IReadOnlyList<Doubt>)[Doubt.NameShared])))
            .Concat(pick.OtherDoubts));
        if (reasons.Count > 0)
        {
            a.Lines.Insert(0, $"UNAVAILABLE: {shown} was not found on {Display(t)}, but this is {Certainty.NotConfirmed}: {string.Join("; ", reasons)}.");
            a.Lines.Add($"No {kinds} named {shown} was found on {Display(t)} ({label}) in the tables available.");
        }
        else
        {
            a.Lines.Add($"{shown} is not a {kinds} of {Display(t)} ({label}).");
        }
        var candidates = comp.Parameters.Select(x => x.Property.Name).Concat(Methods(comp).Select(m => m.Method.Name));
        var near = Near(member, candidates);
        if (near.Count > 0) a.Lines.Add($"Near members: {string.Join(", ", near)}.");
        if (comp.Chain.FirstOrDefault(l => l.Type.Properties.Any(x => x.Name == member && !x.IsParameter)) is { } plain)
            a.Lines.Add($"{shown} is a property of {plain.Display}, but not a [Parameter].");
        var elsewhere = DeclaredElsewhere(pick.Table, comp, member);
        if (elsewhere.Count > 0)
            a.Lines.Add($"A member named {shown} is declared on {elsewhere[0]}, which {Display(t)} does not inherit from.");
        if (elsewhere.Count > 1)
            a.Lines.Add($"It is also declared on {string.Join(" and ", elsewhere.Skip(1))}.");
        return a.Finish(true);
    }

    private static string DocLine(Answer a, string? doc, ChainLink link) =>
        doc is null ? "doc: none in the source"
        : !link.ProseAllowed ? "doc: not returned (the licence of its repository withholds copied text)"
        : $"doc: {a.Quote(doc)}";

    private static List<(string Repo, string Version)> Sources(string? prose, ChainLink link) =>
        prose is not null && link.ProseAllowed ? [(link.Repo, link.Version)] : [];

    /// <summary>
    /// Types that declare a member named <paramref name="member"/> but are not in <paramref name="comp"/>'s chain, in this
    /// table and the tables it pins: the base classes of the most components first, at most three.
    /// </summary>
    private static List<string> DeclaredElsewhere(ComponentTable table, ComponentRecord comp, string member)
    {
        var chain = comp.Chain.Select(l => l.Type).ToHashSet();
        var found = new List<(TypeRecord Type, ComponentTable Table)>();
        var tables = new List<ComponentTable>();
        void Walk(ComponentTable t, int depth)
        {
            if (depth > 4 || tables.Contains(t)) return;
            tables.Add(t);
            foreach (var d in t.Dependencies) Walk(d, depth + 1);
        }
        Walk(table, 0);
        foreach (var t in tables)
        {
            foreach (var type in t.Types.Values)
            {
                if (chain.Contains(type) || type.IsEnum) continue;
                if (type.Properties.Any(p => p.Name == member) || type.Methods.Any(m => m.Name == member)) found.Add((type, t));
            }
        }
        int Uses(TypeRecord type) => tables.Sum(t => t.Components.Values.Count(c => c.Chain.Any(l => ReferenceEquals(l.Type, type))));
        return found.Select(f => (f.Type, Uses: Uses(f.Type)))
            .OrderByDescending(x => x.Uses).ThenBy(x => x.Type.Name, StringComparer.Ordinal)
            .Select(x => Display(x.Type)).Distinct().Take(3).ToList();
    }

    // ---------------- Near names (security review F11) ----------------

    /// <summary>
    /// At most <see cref="MaxNear"/> names close to <paramref name="needle"/>: same name in another case, a prefix, a
    /// substring, then a banded edit distance of at most <see cref="NearDistance"/> with early exit. Only the first
    /// <see cref="MaxNeedle"/> characters of the needle are compared, so one call costs at most O(candidates × 64 × 7).
    /// </summary>
    public static List<string> Near(string needle, IEnumerable<string> candidates)
    {
        var n = (needle.Length > MaxNeedle ? needle[..MaxNeedle] : needle).ToLowerInvariant();
        var scored = new List<(int Score, int Diff, string Name)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in candidates)
        {
            if (!seen.Add(name) || name == needle) continue;
            var c = name.ToLowerInvariant();
            // A short needle allows fewer edits, so Format does not suggest For (distance 3).
            var k = Math.Min(NearDistance, Math.Max(1, n.Length / 3));
            int score;
            if (c == n) score = 0;
            else if (n.Length >= 3 && c.StartsWith(n, StringComparison.Ordinal)) score = 1;
            else if (n.Length >= 3 && c.Contains(n, StringComparison.Ordinal)) score = 2;
            else if (c.Length >= 5 && n.Contains(c, StringComparison.Ordinal)) score = 3;
            else if (Banded(n, c, k) is var d and <= NearDistance && d <= k) score = 3 + d;
            else continue;
            scored.Add((score, Math.Abs(c.Length - n.Length), name));
        }
        return scored.OrderBy(s => s.Score).ThenBy(s => s.Diff).ThenBy(s => s.Name, StringComparer.Ordinal)
            .Take(MaxNear).Select(s => s.Name).ToList();
    }

    /// <summary>Levenshtein distance within a band of width <paramref name="k"/>; any value over k means "more than k".</summary>
    public static int Banded(string a, string b, int k)
    {
        if (Math.Abs(a.Length - b.Length) > k) return k + 1;
        var inf = k + 1;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j <= k ? j : inf;
        for (var i = 1; i <= a.Length; i++)
        {
            var lo = Math.Max(1, i - k);
            var hi = Math.Min(b.Length, i + k);
            cur[0] = i <= k ? i : inf;
            if (lo > 1) cur[lo - 1] = inf;
            var rowMin = cur[0];
            for (var j = lo; j <= hi; j++)
            {
                var sub = prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1);
                var del = j <= i - 1 + k ? prev[j] + 1 : inf;
                var ins = cur[j - 1] + 1;
                var v = Math.Min(sub, Math.Min(del, ins));
                cur[j] = v > inf ? inf : v;
                if (cur[j] < rowMin) rowMin = cur[j];
            }
            if (hi < b.Length) cur[hi + 1] = inf;
            if (rowMin > k) return inf;
            (prev, cur) = (cur, prev);
        }
        return Math.Min(prev[b.Length], inf);
    }

    // ---------------- The answer builder ----------------

    /// <summary>Lines, footers, and whether any quoted repository text was written; cut to <see cref="MaxAnswerChars"/>.</summary>
    private sealed class Answer
    {
        public List<string> Lines { get; } = [];
        public List<string> Footers { get; } = [];
        private bool _quoted;
        private List<(string Repo, string Version)> _sources = [];
        private ComponentsSnapshot? _snap;

        /// <summary>Repository text in quotes, inner quotes escaped; a withheld field reads as such, unquoted.</summary>
        public string Quote(string text)
        {
            if (text == UpstreamText.Withheld) return text;
            _quoted = true;
            return UpstreamText.Quote(text);
        }

        public void Attribute(IReadOnlyList<(string Repo, string Version)> sources, ComponentsSnapshot snap)
        {
            _sources = sources.ToList();
            _snap = snap;
        }

        public ComponentAnswer Finish(bool isError)
        {
            var footers = new List<string>(Footers);
            if (_quoted)
            {
                if (_sources.Count > 0 && _snap is not null)
                    footers.Add("Quoted text from: " + string.Join("; ", _sources.Select(s =>
                        $"{s.Repo} {s.Version} ({(_snap.Repos.TryGetValue(s.Repo, out var r) ? r.Entry.License : "licence unknown")})")) + ".");
                footers.Add(UpstreamText.QuotedFooter);
            }
            var tail = string.Join("\n", footers);
            var body = string.Join("\n", Lines);
            var room = MaxAnswerChars - tail.Length - 1;
            if (body.Length > room)
            {
                // Cut at a line, and say so; the header and state lines come first, so they are always kept.
                var kept = new List<string>();
                var used = 0;
                const int note = 200;
                foreach (var line in Lines)
                {
                    if (used + line.Length + 1 > room - note) break;
                    kept.Add(line);
                    used += line.Length + 1;
                }
                kept.Add($"TRUNCATED: showing {kept.Count} of {Lines.Count} lines (the answer limit is about 8,000 tokens); ask for one member with member=<name>, or leave out descriptions.");
                body = string.Join("\n", kept);
            }
            return new(tail.Length == 0 ? body : body + "\n" + tail, isError);
        }
    }
}

/// <summary>The component tables' health words (design 1.6): off, loading, ready, partial, failed, or unreadable.</summary>
public static class ComponentHealth
{
    public static (string State, int Stale, int FreshnessUnknown) Read(IComponentSnapshotSource source, ComponentOptions options)
    {
        if (!options.Enabled) return ("off", 0, 0);
        try
        {
            var snap = source.Snapshot;
            if (!snap.Enabled || snap.Repos.Count == 0) return ("loading", 0, 0);
            return (snap.Overall.ToString().ToLowerInvariant(), snap.StaleCount, snap.FreshnessUnknownCount);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return ("failed", 0, 0);
        }
    }
}
