namespace MudMaps.Server.Components;

/// <summary>What a repository ships (design 1.4). Zero components is a failure only for a library.</summary>
public enum RepoKind
{
    Library,
    App,
    None,
}

/// <summary>One repository's facts: hand-written, checked by tests against the clones (design 1.4).</summary>
/// <param name="Repo">owner/repo, as in <see cref="MapsOptions.Repos"/>.</param>
/// <param name="Kind">What the repository ships.</param>
/// <param name="Paths">Library project directories, relative to the repository root. Only files under these are read.</param>
/// <param name="License">The SPDX id the repository is published under, re-checked against its LICENSE at every build.</param>
/// <param name="Packages">NuGet ids this repository publishes, so another repository's pin on them resolves here.</param>
public sealed record ManifestEntry(string Repo, RepoKind Kind, IReadOnlyList<string> Paths, string License, IReadOnlyList<string> Packages)
{
    private readonly string? _nuGetId;

    /// <summary>
    /// The NuGet id whose latest stable release a library's table is built from (Ray 2026-11-29), shown as written and
    /// lowercased only for URLs. The manifest sets it for every library; <c>ManifestTests</c> checks its shape (N-7) and
    /// that it is the first of <see cref="Packages"/>. Unset: the first package, for test manifests.
    /// </summary>
    public string? NuGetId
    {
        get => _nuGetId ?? Packages.FirstOrDefault();
        init => _nuGetId = value;
    }

    /// <summary>The library's other packages: each must name the same repository and commit as <see cref="NuGetId"/> (N-7).</summary>
    public IReadOnlyList<string> ExtraNuGetIds { get; init; } = [];
}

/// <summary>Where a table's source came from: a release, the commit its NuGet package names (Ray 2026-11-29; no branch tables).</summary>
public enum TableSource
{
    Release,
}

/// <summary>A table's state (design 1.6): ready, loading, partial, failed; stale is reported separately.</summary>
public enum TableState
{
    Loading,
    Ready,
    Partial,
    Failed,
}

/// <summary>The licence check of a built table at the version it was built from (sentinel:02314 F10).</summary>
public enum LicenseState
{
    /// <summary>The LICENSE at this version matches the manifest and is permissive: prose may be returned.</summary>
    Match,
    /// <summary>The LICENSE says something other than the manifest: facts only.</summary>
    Mismatch,
    /// <summary>No LICENSE file at this version: facts only.</summary>
    Missing,
    /// <summary>The LICENSE text is not one recognised: facts only.</summary>
    Unknown,
    /// <summary>Recognised and matching, but copyleft: facts only, by rule (design 1.7).</summary>
    Copyleft,
}

/// <summary>An obsolete marker; <see cref="Message"/> is sanitized prose or null (none, or withheld by licence).</summary>
public sealed record ObsoleteInfo(string? Message);

/// <summary>A generic type parameter and its sanitized <c>where</c> constraint text.</summary>
public sealed record TypeParam(string Name, string? Constraint);

/// <summary>A property as declared in one class. Every string is already sanitized.</summary>
public sealed record PropertyRecord(
    string Name,
    string Type,
    string? Default,
    bool IsParameter,
    bool IsCascading,
    bool CaptureUnmatched,
    bool EditorRequired,
    bool IsPublic,
    bool IsStatic,
    ObsoleteInfo? Obsolete,
    string? Doc)
{
    /// <summary>
    /// The framework builds the property exists in when it is written under <c>#if</c>: one fixed server phrase from
    /// <see cref="FrameworkCondition"/> ("net11.0 and later"); null when no condition encloses it (sentinel:02362 FC-1 to FC-3).
    /// </summary>
    public string? Framework { get; init; }
}

/// <summary>A public method as declared in one class.</summary>
public sealed record MethodRecord(string Name, string Signature, bool IsStatic, ObsoleteInfo? Obsolete, string? Doc);

/// <summary>
/// One class, interface or enum as the parser read it from one repository version, partial declarations merged.
/// <see cref="BaseType"/> is the first base-list entry as written (sanitized) or null; whether it names a class or an
/// interface is decided when the chain is resolved.
/// </summary>
public sealed record TypeRecord(
    string Name,
    string Namespace,
    IReadOnlyList<TypeParam> TypeParams,
    string? BaseType,
    string Kind,
    bool IsPublic,
    bool IsAbstract,
    bool IsStatic,
    ObsoleteInfo? Obsolete,
    string? Doc,
    IReadOnlyList<PropertyRecord> Properties,
    IReadOnlyList<MethodRecord> Methods,
    IReadOnlyList<string> EnumMembers,
    string Project,
    string File)
{
    public int Arity => TypeParams.Count;
    public string Key => Arity == 0 ? Name : $"{Name}`{Arity}";

    /// <summary>The containing types of a nested type, outermost first, generic ones with their arity (<c>Outer`1.Mid</c>); empty for a top-level type.</summary>
    public string Container { get; init; } = "";

    /// <summary>The using directives in force where the declaration that states the base is written (the binding rule).</summary>
    public IReadOnlyList<UsingScope> Scopes { get; init; } = [];

    /// <summary>What qualifies the name in full: the namespace and the containing types, <c>Ns.Outer</c>.</summary>
    public string Qualifier => Container.Length == 0 ? Namespace : Namespace.Length == 0 ? Container : Namespace + "." + Container;
    public bool IsEnum => Kind == "enum";
    public bool IsInterface => Kind == "interface";
}

/// <summary>A link in a component's chain of base classes: the class, how it reads under its derived class, and where it came from.</summary>
/// <param name="Type">The declaration.</param>
/// <param name="Display">The class as it reads under the component, generic arguments substituted: <c>MudPicker&lt;DateTime?&gt;</c>.</param>
/// <param name="Substitution">Type parameter of <paramref name="Type"/> to the argument text it takes here.</param>
/// <param name="Repo">The repository that declares it.</param>
/// <param name="Version">The version label of the table it came from: its NuGet version.</param>
/// <param name="ProseAllowed">Whether that table's licence lets its prose be returned.</param>
public sealed record ChainLink(TypeRecord Type, string Display, IReadOnlyDictionary<string, string> Substitution, string Repo, string Version, bool ProseAllowed);

/// <summary>A parameter as a component exposes it: the declaration that wins, with its type substituted for the component.</summary>
public sealed record ResolvedParameter(PropertyRecord Property, string Type, ChainLink DeclaredBy);

/// <summary>
/// A component: a public class whose chain of base classes reaches <c>ComponentBase</c>. <see cref="Chain"/> starts
/// with the component itself. <see cref="ChainEnd"/> names the framework class the chain ends at.
/// </summary>
public sealed record ComponentRecord(string Name, IReadOnlyList<ChainLink> Chain, string ChainEnd, IReadOnlyList<ResolvedParameter> Parameters)
{
    public TypeRecord Type => Chain[0].Type;

    /// <summary>The repositories (with versions) whose prose would appear in an answer that shows descriptions.</summary>
    public IReadOnlyList<(string Repo, string Version)> ProseSources(bool descriptions)
    {
        var seen = new List<(string, string)>();
        void Add(ChainLink link)
        {
            if (!link.ProseAllowed) return;
            if (!seen.Contains((link.Repo, link.Version))) seen.Add((link.Repo, link.Version));
        }
        // Obsolete messages are shown whenever their member is; doc summaries only with descriptions.
        foreach (var link in Chain)
        {
            var t = link.Type;
            var obsolete = t.Obsolete?.Message is not null
                || t.Properties.Any(p => p.Obsolete?.Message is not null)
                || t.Methods.Any(m => m.Obsolete?.Message is not null);
            var docs = descriptions && (t.Doc is not null || t.Properties.Any(p => p.Doc is not null) || t.Methods.Any(m => m.Doc is not null));
            if (obsolete || docs) Add(link);
        }
        return seen;
    }
}

/// <summary>A file that could not be read, and why. The reason is fixed text, never upstream text or an exception message.</summary>
public sealed record FileFailure(string File, string Reason);

/// <summary>
/// A public class whose chain of base classes stops at a class this table and its pins do not have: it may or may not
/// be a component, and no answer may say it is not one (codebringer:02332 finding 5).
/// </summary>
public sealed record UnresolvedType(TypeRecord Type, string MissingBase);

/// <summary>
/// A pin on a recorded external package at a version the data file does not record: <see cref="Pin"/> is the pin as written
/// (cleaned to 40 characters), <see cref="Recorded"/> the recorded version whose members the table used instead.
/// </summary>
public sealed record MovedPin(string Package, string Pin, string Recorded);

/// <summary>
/// One repository's component table at one version. Immutable once built; a rebuild replaces the whole object in one
/// swap, so no reader sees half a table.
/// </summary>
public sealed class ComponentTable
{
    public required string Repo { get; init; }
    public required TableSource Source { get; init; }

    /// <summary>The NuGet version the table was built from (sentinel:02407 N-6).</summary>
    public required string Version { get; init; }

    public required string Commit { get; init; }
    public required TableState State { get; init; }
    public required LicenseState License { get; init; }

    /// <summary>The SPDX id detected at this version, or null.</summary>
    public string? DetectedLicense { get; init; }

    public bool ProseAllowed => License == LicenseState.Match;

    public required IReadOnlyDictionary<string, TypeRecord> Types { get; init; }
    public required IReadOnlyDictionary<string, ComponentRecord> Components { get; init; }
    public required IReadOnlyList<FileFailure> Failures { get; init; }

    /// <summary>Pins on other repositories' packages: package id to the version table used, e.g. MudBlazor to 9.14.0.</summary>
    public required IReadOnlyDictionary<string, string> Pins { get; init; }

    /// <summary>The highest target framework the table was read for, e.g. net10.0; null when none was found.</summary>
    public string? TargetFramework { get; init; }

    /// <summary>Public classes whose chain stops at a base class that could not be found: neither listed nor ruled out.</summary>
    public IReadOnlyList<UnresolvedType> Unresolved { get; init; } = [];

    /// <summary>
    /// Components that share a name and arity with another component of this table in a different namespace: a question
    /// by name answers only one of them, so the name is uncertain (Certainty, name rule; codebringer:02354 F3).
    /// </summary>
    public IReadOnlyList<TypeRecord> Shadowed { get; init; } = [];

    /// <summary>
    /// The effective resolution of this table's binding universe (<see cref="ExternalPins.Effective"/>): one entry per recorded
    /// package that universe resolved to a fallback version, a recorded version the pin does not name. A package this table
    /// pins itself has its own pin here (an exact pin has no entry); a package it does not pin has the entry of the dependency
    /// the binder took it from. Not a partial state: no rebuild at this commit can change it, only a re-recorded data file can;
    /// it makes the components bound to that version uncertain (<see cref="Certainty.MovedOnChain"/>).
    /// </summary>
    public IReadOnlyList<MovedPin> ExternalPinsMoved { get; init; } = [];

    /// <summary>
    /// Public classes that are not components with the recorded version of a package whose pin moved, and whose base chain
    /// reaches that package (decided as <see cref="Certainty.MovedOnChain"/> does): under the version the release pins they may
    /// be components, so a not-found of their name is not confirmed (Certainty, the name rule). Not a partial state either.
    /// </summary>
    public IReadOnlyList<TypeRecord> ExternalPinNonComponents { get; init; } = [];

    /// <summary>Why the table is partial or failed, as fixed text.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    public required DateTimeOffset BuiltAt { get; init; }

    /// <summary>
    /// This build's number, unique in the process: a table rebuilt at the same commit has a new one, so the tables built
    /// on it see their inputs change (codebringer:02354 F1).
    /// </summary>
    public long BuildId { get; init; }

    private IReadOnlyList<ComponentTable> _dependencies = [];

    /// <summary>The tables this version pins, searched after this one when a base class is resolved.</summary>
    public IReadOnlyList<ComponentTable> Dependencies => _dependencies;

    internal void SetDependencies(IReadOnlyList<ComponentTable> dependencies) => _dependencies = dependencies;

    private Dictionary<string, List<TypeRecord>>? _byKey;

    /// <summary>Types by name and arity (<c>MudSelect`1</c>), across namespaces.</summary>
    public IReadOnlyList<TypeRecord> ByKey(string key)
    {
        var index = _byKey ??= Types.Values.GroupBy(t => t.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        return index.TryGetValue(key, out var list) ? list : [];
    }
    public TimeSpan ParseTime { get; init; }
    public int FilesRead { get; init; }
}
