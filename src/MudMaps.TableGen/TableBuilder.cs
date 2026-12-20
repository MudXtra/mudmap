using System.Diagnostics;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MudMaps.Server.Components;

/// <summary>Bounds on reading one file (sentinel:02314 F2).</summary>
public sealed record ParseLimits(int MaxFileChars, int MaxNestingDepth, TimeSpan FileTimeout)
{
    public static readonly ParseLimits Default = new(2 * 1024 * 1024, 256, TimeSpan.FromSeconds(10));
}

/// <summary>Everything one table build needs. <see cref="Files"/> may be enumerated more than once.</summary>
public sealed class BuildInput
{
    public required ManifestEntry Entry { get; init; }
    public required TableSource Source { get; init; }
    public required string Version { get; init; }
    public required string Commit { get; init; }
    public required Func<IEnumerable<SourceFile>> Files { get; init; }
    public IReadOnlyList<FileFailure> PreFailures { get; init; } = [];
    public required ProjectFacts Facts { get; init; }

    /// <summary>Tables of the packages this version pins, by package id, in lookup order (non-core first).</summary>
    public IReadOnlyList<(string Package, ComponentTable Table)> Dependencies { get; init; } = [];

    /// <summary>Pins whose table could not be had, as fixed text such as "MudBlazor 9.13.0".</summary>
    public IReadOnlyList<string> MissingPins { get; init; } = [];

    /// <summary>Pins whose table is there but not complete (<see cref="Certainty.CompleteDependency"/>), as fixed text.</summary>
    public IReadOnlyList<string> IncompletePins { get; init; } = [];

    /// <summary>
    /// The raw pins of this version (package id to the spec as written), from which the table's moved external pins are derived
    /// with its dependencies (<see cref="ExternalPins.Effective"/>); never a problem line. Null: not known, and then only what
    /// the dependencies give is derived.
    /// </summary>
    public IReadOnlyDictionary<string, string>? RawPins { get; init; }

    public ParseLimits Limits { get; init; } = ParseLimits.Default;
    public TimeProvider Clock { get; init; } = TimeProvider.System;
}

/// <summary>
/// Builds one repository version's component table (design 1.4, 1.5): parses every <c>.cs</c> and <c>.razor</c> file
/// under the manifest's library paths, merges partial declarations, and resolves each class's chain of base classes
/// through this table and the tables of the versions it pins. A file that cannot be read fails alone: it is recorded
/// with a fixed reason and the build goes on (sentinel:02314 F2).
/// </summary>
public static class TableBuilder
{
    /// <summary>Framework classes a component chain may end at, by name and arity.</summary>
    private static readonly Dictionary<string, string> FrameworkBases = new(StringComparer.Ordinal)
    {
        ["ComponentBase"] = "Microsoft.AspNetCore.Components",
        ["LayoutComponentBase"] = "Microsoft.AspNetCore.Components",
        ["OwningComponentBase"] = "Microsoft.AspNetCore.Components",
        ["OwningComponentBase`1"] = "Microsoft.AspNetCore.Components",
        ["InputBase`1"] = "Microsoft.AspNetCore.Components.Forms",
        ["ErrorBoundaryBase"] = "Microsoft.AspNetCore.Components",
        ["ErrorBoundary"] = "Microsoft.AspNetCore.Components.Web",
    };

    /// <summary>The namespace Razor imports into every component it generates.</summary>
    private const string RazorDefaultImport = "Microsoft.AspNetCore.Components";

    private const int MaxChain = 32;

    private static long _builds;

    /// <summary>
    /// Starts this process's build numbers above <paramref name="floor"/>: a one-shot reads the numbers already in the table
    /// directory, so a table rebuilt at the same commit still gets a new number and its dependents see it change
    /// (codebringer:02354 F1), across runs as within one (merrick:02399).
    /// </summary>
    /// <summary>The last build number this process has handed out (or its seed).</summary>
    internal static long LastBuildId => Interlocked.Read(ref _builds);

    internal static void SeedBuildIds(long floor)
    {
        long cur;
        do
        {
            cur = Interlocked.Read(ref _builds);
            if (cur >= floor) return;
        }
        while (Interlocked.CompareExchange(ref _builds, floor, cur) != cur);
    }

    /// <summary>The base of a Razor component without @inherits, as the generated class writes it.</summary>
    public const string ImplicitRazorBase = "global::Microsoft.AspNetCore.Components.ComponentBase";

    public static ComponentTable Build(BuildInput input, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var entry = input.Entry;
        var failures = new List<FileFailure>();
        var problems = new List<string>();
        var options = CSharpReader.Options(input.Facts.Symbols());
        var partials = new List<PartialType>();
        var razorPending = new List<(PartialType Type, string Dir, string? ExplicitNs, IReadOnlyList<string> Usings)>();
        var importNamespaces = new Dictionary<string, string>(StringComparer.Ordinal);
        var importUsings = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        // Global usings written in C#, per project: they are in force in every file of that project.
        var globalUsings = new Dictionary<string, (List<string> Imports, List<string> Aliases)>(StringComparer.Ordinal);
        var licenseTexts = new List<string>();
        var filesRead = 0;

        foreach (var file in input.Files())
        {
            ct.ThrowIfCancellationRequested();
            if (LicenseDetector.IsLicenseFile(file.Path))
            {
                licenseTexts.Add(file.Text);
                continue;
            }
            var isCs = file.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
            var isRazor = file.Path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase);
            if ((!isCs && !isRazor) || !ProjectFacts.UnderAny(file.Path, entry.Paths)) continue;
            if (IsExcluded(file.Path)) continue;
            filesRead++;
            if (file.Text.Length > input.Limits.MaxFileChars)
            {
                failures.Add(new FileFailure(file.Path, "over the per-file size cap"));
                continue;
            }
            var project = ProjectOf(file.Path, input.Facts, entry.Paths);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(input.Limits.FileTimeout);
            try
            {
                if (BraceScanner.MaxDepth(file.Text, input.Limits.MaxNestingDepth) > input.Limits.MaxNestingDepth)
                {
                    failures.Add(new FileFailure(file.Path, "nested too deeply"));
                    continue;
                }
                if (isCs)
                {
                    var read = CSharpReader.ReadFile(file.Text, file.Path, project, options, cts.Token);
                    partials.AddRange(read.Types);
                    if (read.GlobalImports.Count > 0 || read.GlobalAliases.Count > 0)
                    {
                        if (!globalUsings.TryGetValue(project, out var g)) globalUsings[project] = g = ([], []);
                        g.Imports.AddRange(read.GlobalImports);
                        g.Aliases.AddRange(read.GlobalAliases);
                    }
                }
                else
                {
                    ReadRazor(file, project, options, input.Limits, cts.Token, partials, razorPending, importNamespaces, importUsings, failures);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                failures.Add(new FileFailure(file.Path, "timed out"));
            }
            catch (SourceParseException)
            {
                // Recovered syntax may have lost declarations: the file is not read (codebringer:02354 F4).
                failures.Add(new FileFailure(file.Path, "could not be parsed"));
            }
            catch (InsufficientExecutionStackException)
            {
                failures.Add(new FileFailure(file.Path, "nested too deeply"));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failures.Add(new FileFailure(file.Path, "could not be read"));
            }
        }

        foreach (var (type, dir, explicitNs, usings) in razorPending)
        {
            type.Namespace = explicitNs ?? RazorNamespace(dir, type.Project, input.Facts, importNamespaces);
            // Razor writes the file's @using lines and those of every _Imports.razor above it inside the class's namespace.
            var all = new List<string>(usings);
            for (var cur = dir; ; cur = cur.LastIndexOf('/') is var sl and >= 0 ? cur[..sl] : "")
            {
                if (importUsings.TryGetValue(cur, out var u)) all.AddRange(u);
                if (cur.Length == 0 || cur == type.Project) break;
            }
            // Razor imports Microsoft.AspNetCore.Components into every component it generates (codebringer:02364 A3).
            var imports = new List<string> { RazorDefaultImport };
            var aliases = new List<string>();
            var targets = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var u in all)
            {
                var eq = u.IndexOf('=');
                if (eq > 0)
                {
                    var alias = u[..eq].Trim();
                    aliases.Add(alias);
                    if (UpstreamText.Identifier(alias) is { } a && CSharpReader.AliasTarget(u[(eq + 1)..]) is { } target) targets.TryAdd(a, target);
                }
                else imports.Add((u.StartsWith("static ", StringComparison.Ordinal) ? u["static ".Length..] : u).Replace(" ", "", StringComparison.Ordinal));
            }
            type.Scopes = [new UsingScope(type.Namespace, imports, aliases) { AliasTargets = targets }];
        }
        // The project's global usings (C# global using and MSBuild Using items) are file-level in every file.
        foreach (var p in partials)
        {
            var imports = new List<string>();
            var aliases = new List<string>();
            if (input.Facts.Usings.TryGetValue(p.Project, out var mu))
            {
                imports.AddRange(mu.Imports);
                aliases.AddRange(mu.Aliases);
            }
            if (globalUsings.TryGetValue(p.Project, out var cu))
            {
                imports.AddRange(cu.Imports);
                aliases.AddRange(cu.Aliases);
            }
            if (imports.Count > 0 || aliases.Count > 0) p.Scopes = [.. p.Scopes, new UsingScope("", imports, aliases)];
            // A parameter typed with a file's using alias shows the aliased type's own name (merrick:02360 fix list row 6).
            for (var k = 0; k < p.Properties.Count; k++)
            {
                var shown = CSharpReader.ShowAliases(p.Properties[k].Type, p.Scopes);
                if (shown != p.Properties[k].Type) p.Properties[k] = p.Properties[k] with { Type = shown };
            }
        }

        // Read after the files: a lazy source reports its skipped files while it is enumerated. A project file can be
        // reported twice (by the facts read and by the file pass): once is enough.
        failures.InsertRange(0, input.PreFailures);
        var once = failures.DistinctBy(f => f.File, StringComparer.Ordinal).ToList();
        failures.Clear();
        failures.AddRange(once);
        var (license, detected) = LicenseDetector.Check(licenseTexts, entry.License);
        var prose = license == LicenseState.Match;
        var types = Merge(partials, prose, problems);

        // What this table's binding universe resolved each recorded package to (ExternalPins): its own pin, else the one of the
        // dependency the binder takes the package from.
        var moved = ExternalPins.Effective(entry.Repo, input.RawPins, input.Dependencies.Select(d => d.Table).ToList())
                    ?? throw new InvalidOperationException("the pins on recorded packages do not agree with the tables of the binding universe");
        var table = new ComponentTable
        {
            Repo = entry.Repo,
            Source = input.Source,
            Version = input.Version,
            Commit = input.Commit,
            State = TableState.Loading,
            License = license,
            DetectedLicense = detected,
            Types = types,
            Components = new Dictionary<string, ComponentRecord>(),
            Failures = failures,
            Pins = input.Dependencies.ToDictionary(d => d.Package, d => d.Table.Version, StringComparer.OrdinalIgnoreCase),
            TargetFramework = input.Facts.FrameworkName,
            ExternalPinsMoved = moved,
            BuiltAt = input.Clock.GetUtcNow(),
        };
        table.SetDependencies(input.Dependencies.Select(d => d.Table).ToList());

        var components = Resolve(table, problems, out var unresolvedTypes, out var shadowed, out var movedNonComponents, ct);
        problems.AddRange(input.MissingPins.Select(p => $"no table for pinned {p}"));
        if (license != LicenseState.Match) problems.Add($"licence {license.ToString().ToLowerInvariant()}: facts only");

        // The rule for Ready is Certainty's, and only Certainty's.
        var state = Certainty.BuildState(entry.Kind == RepoKind.Library, components.Count, failures, input.MissingPins, input.IncompletePins, problems);

        var final = new ComponentTable
        {
            Repo = table.Repo,
            Source = table.Source,
            Version = table.Version,
            Commit = table.Commit,
            State = state,
            License = license,
            DetectedLicense = detected,
            Types = types,
            Components = components,
            Failures = failures,
            Pins = table.Pins,
            TargetFramework = table.TargetFramework,
            Problems = problems,
            Unresolved = unresolvedTypes,
            Shadowed = shadowed,
            ExternalPinsMoved = moved,
            ExternalPinNonComponents = movedNonComponents,
            BuiltAt = table.BuiltAt,
            ParseTime = Stopwatch.GetElapsedTime(started),
            FilesRead = filesRead,
            BuildId = Interlocked.Increment(ref _builds),
        };
        final.SetDependencies(table.Dependencies);
        // Component records reach other tables only through their TypeRecords and labels, identical in both objects.
        return final;
    }

    private static bool IsExcluded(string path)
    {
        foreach (var seg in path.Split('/'))
        {
            if (seg is "bin" or "obj" or "node_modules" or ".git" or "graphify-out") return true;
        }
        return false;
    }

    private static string ProjectOf(string path, ProjectFacts facts, IReadOnlyList<string> roots)
    {
        var best = "";
        foreach (var dir in facts.RootNamespaces.Keys)
        {
            if ((dir.Length == 0 || path.StartsWith(dir + "/", StringComparison.Ordinal)) && dir.Length >= best.Length) best = dir;
        }
        if (best.Length > 0 || facts.RootNamespaces.ContainsKey("")) return best;
        return roots.FirstOrDefault(r => path.StartsWith(r.TrimEnd('/') + "/", StringComparison.Ordinal)) ?? "";
    }

    private static void ReadRazor(SourceFile file, string project, Microsoft.CodeAnalysis.CSharp.CSharpParseOptions options, ParseLimits limits,
        CancellationToken ct, List<PartialType> partials, List<(PartialType, string, string?, IReadOnlyList<string>)> pending, Dictionary<string, string> imports,
        Dictionary<string, IReadOnlyList<string>> importUsings, List<FileFailure> failures)
    {
        var directives = RazorReader.Read(file.Text, limits.MaxNestingDepth);
        if (directives is null)
        {
            failures.Add(new FileFailure(file.Path, "a code block never closes or nests too deeply"));
            return;
        }
        var slash = file.Path.LastIndexOf('/');
        var dir = slash < 0 ? "" : file.Path[..slash];
        var fileName = Path.GetFileNameWithoutExtension(file.Path);
        if (fileName.Equals("_Imports", StringComparison.OrdinalIgnoreCase))
        {
            if (directives.Namespace is { } ins && UpstreamText.Namespace(ins) is { } safe && safe != UpstreamText.Withheld) imports[dir] = safe;
            importUsings[dir] = directives.Usings;
            return;
        }
        if (UpstreamText.Identifier(fileName) is not { } name || name == UpstreamText.Withheld)
        {
            failures.Add(new FileFailure(file.Path, "file name is not a class name"));
            return;
        }
        var type = new PartialType
        {
            Name = name,
            Namespace = "",
            Kind = "class",
            FromRazor = true,
            Project = project,
            File = file.Path,
        };
        type.BaseType = UpstreamText.Clean(directives.Inherits, CSharpReader.InternalTypeCap);
        type.ExplicitBase = type.BaseType is not null;
        // Razor's implicit base is written fully qualified in the generated class, so it binds to the framework's.
        type.BaseType ??= ImplicitRazorBase;
        foreach (var (tp, constraint) in directives.TypeParams)
        {
            if (UpstreamText.Identifier(tp) is { } id) type.TypeParams.Add(new TypeParam(id, UpstreamText.Clean(constraint, UpstreamText.ConstraintCap)));
        }
        try
        {
            if (directives.Attributes.Count > 0) type.Obsolete = CSharpReader.ReadRazorAttributes(directives.Attributes, options, ct);
            CSharpReader.ReadRazorBlocks(type, directives.CodeBlocks, options, ct);
        }
        catch (SourceParseException)
        {
            // The directives are read; a code block is not: the class stays, with the members of the blocks read, and the
            // file counts as not read, so the table is Partial (codebringer:02354 F4).
            failures.Add(new FileFailure(file.Path, "could not be parsed"));
        }
        partials.Add(type);
        var explicitNs = directives.Namespace is { } ns && UpstreamText.Namespace(ns) is { } safeNs && safeNs != UpstreamText.Withheld ? safeNs : null;
        pending.Add((type, dir, explicitNs, directives.Usings));
    }

    // Razor's rule: the nearest _Imports.razor @namespace plus the folders below it, else the project's root namespace
    // plus the folders below the project.
    private static string RazorNamespace(string dir, string project, ProjectFacts facts, Dictionary<string, string> imports)
    {
        var cur = dir;
        while (true)
        {
            if (imports.TryGetValue(cur, out var ns)) return Join(ns, Relative(dir, cur));
            if (cur == project || cur.Length == 0) break;
            var slash = cur.LastIndexOf('/');
            cur = slash < 0 ? "" : cur[..slash];
        }
        var root = facts.RootNamespaces.TryGetValue(project, out var rn) ? rn : "";
        return Join(root, Relative(dir, project));
    }

    private static string Relative(string dir, string ancestor)
    {
        if (dir == ancestor) return "";
        var rel = ancestor.Length == 0 ? dir : dir.StartsWith(ancestor + "/", StringComparison.Ordinal) ? dir[(ancestor.Length + 1)..] : "";
        return string.Join('.', rel.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(SafeSegment));
    }

    private static string SafeSegment(string s)
    {
        var chars = s.Select(c => char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
        var r = new string(chars);
        return r.Length > 0 && char.IsAsciiDigit(r[0]) ? "_" + r : r;
    }

    private static string Join(string a, string b) => a.Length == 0 ? b : b.Length == 0 ? a : a + "." + b;

    /// <summary>Partial declarations merged by namespace, name and arity; a Razor class without a namespace match joins a unique same-named partial.</summary>
    private static Dictionary<string, TypeRecord> Merge(List<PartialType> partials, bool prose, List<string> problems)
    {
        var groups = new Dictionary<string, List<PartialType>>(StringComparer.Ordinal);
        // Nested types keep their containing types in the key, so Ns.Outer.Inner and a top-level Ns.Inner stay apart.
        string KeyOf(PartialType p) => $"{p.Namespace}.{(p.Container.Length == 0 ? "" : p.Container + ".")}{p.Name}`{p.TypeParams.Count}";
        foreach (var p in partials.Where(p => !p.FromRazor))
        {
            if (!groups.TryGetValue(KeyOf(p), out var list)) groups[KeyOf(p)] = list = [];
            list.Add(p);
        }
        foreach (var r in partials.Where(p => p.FromRazor))
        {
            if (groups.TryGetValue(KeyOf(r), out var same))
            {
                same.Add(r);
                continue;
            }
            // Same name and arity in another namespace of the same project, and only one: the .razor.cs partial.
            var candidates = groups.Where(g => g.Value[0].Name == r.Name && g.Value[0].TypeParams.Count == r.TypeParams.Count
                                                && g.Value[0].Project == r.Project && g.Value.Any(x => x.File == r.File + ".cs")).ToList();
            if (candidates.Count == 1)
            {
                candidates[0].Value.Add(r);
                continue;
            }
            groups[KeyOf(r)] = [r];
        }

        var result = new Dictionary<string, TypeRecord>(StringComparer.Ordinal);
        foreach (var list in groups.Values)
        {
            var cs = list.FirstOrDefault(p => !p.FromRazor) ?? list[0];
            var access = list.Select(p => p.Access).FirstOrDefault(a => a is not null);
            var isPublic = list.All(p => p.ContainersPublic) && (access == "public" || (access is null && list.Any(p => p.FromRazor) && !list.Any(p => p.IsNested)));
            // A Razor @inherits first, then a .cs base that is not an interface, then Razor's implicit ComponentBase. The
            // base is bound where that declaration is written, so its using directives come with it.
            var basePart = list.FirstOrDefault(p => p.FromRazor && p.ExplicitBase && p.BaseType is not null)
                           ?? list.FirstOrDefault(p => !p.FromRazor && p.BaseType is not null && !LooksLikeInterface(p.BaseType))
                           ?? list.FirstOrDefault(p => p.FromRazor && p.BaseType is not null)
                           ?? list.FirstOrDefault(p => p.BaseType is not null);
            var baseType = basePart?.BaseType;
            var typeParams = list.Select(p => p.TypeParams).FirstOrDefault(tp => tp.Count > 0 && tp.Any(t => t.Constraint is not null))
                             ?? list.Select(p => p.TypeParams).First();
            var obsolete = list.Select(p => p.Obsolete).FirstOrDefault(o => o is not null);
            var props = list.SelectMany(p => p.Properties).ToList();
            var methods = list.SelectMany(p => p.Methods).ToList();
            var doc = list.Select(p => p.Doc).FirstOrDefault(d => d is not null);
            if (!prose)
            {
                doc = null;
                obsolete = obsolete is null ? null : new ObsoleteInfo(null);
                props = props.Select(p => p with { Doc = null, Obsolete = p.Obsolete is null ? null : new ObsoleteInfo(null) }).ToList();
                methods = methods.Select(m => m with { Doc = null, Obsolete = m.Obsolete is null ? null : new ObsoleteInfo(null) }).ToList();
            }
            var record = new TypeRecord(cs.Name, cs.Namespace, typeParams, baseType, cs.Kind, isPublic,
                list.Any(p => p.IsAbstract), list.Any(p => p.IsStatic), obsolete, doc, props, methods,
                list.SelectMany(p => p.EnumMembers).ToList(), cs.Project, cs.File) { Container = cs.Container, Scopes = (basePart ?? cs).Scopes };
            // Keyed as "Namespace.Name" or "Namespace.Name`2", like TypeRecord.Key; a nested type as "Namespace.Outer.Name".
            result[record.Qualifier.Length == 0 ? record.Key : record.Qualifier + "." + record.Key] = record;
        }
        return result;
    }

    /// <summary>
    /// Used only to choose a .razor.cs partial's base over Razor's implicit ComponentBase: when a .razor part has no
    /// @inherits, the compiler requires every partial's base class to be ComponentBase, so a different first base written
    /// in the .razor.cs can only be an interface. It never decides whether a class is a component (codebringer:02364 A6).
    /// </summary>
    private static bool LooksLikeInterface(string baseText)
    {
        var name = ParseBase(baseText)?.Name ?? "";
        return name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1]);
    }

    private static Dictionary<string, ComponentRecord> Resolve(ComponentTable table, List<string> problems, out List<UnresolvedType> unresolvedTypes,
        out List<TypeRecord> shadowed, out List<TypeRecord> movedNonComponents, CancellationToken ct)
    {
        var components = new Dictionary<string, ComponentRecord>(StringComparer.Ordinal);
        movedNonComponents = [];
        var unresolved = new SortedSet<string>(StringComparer.Ordinal);
        unresolvedTypes = [];
        shadowed = [];
        var universe = new Universe(table);
        foreach (var type in table.Types.Values.OrderBy(t => t.Qualifier, StringComparer.Ordinal).ThenBy(t => t.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (type.Kind is not ("class" or "record") || !type.IsPublic || type.IsStatic) continue;
            var chain = Chain(universe, table, type, out var end, out var missing);
            // A first base the tables do not have may be a class whatever its name: IOPanelBase is one (codebringer:02364 A6).
            // A base the tables have is decided by its declaration (Chain stops at an interface without a missing name).
            if (missing is not null)
            {
                unresolved.Add(missing);
                unresolvedTypes.Add(new UnresolvedType(type, missing));
            }
            // No component with the recorded version of a package whose pin moved, and the chain reaches it: with the pinned
            // version it may be one (Certainty, the name rule).
            if (end is null && missing is null && Certainty.MovedOnChain(table, chain).Count > 0)
                movedNonComponents.Add(type);
            if (end is null) continue;
            var parameters = Flatten(chain);
            var record = new ComponentRecord(type.Name, chain, end, parameters);
            if (!components.TryAdd(type.Key, record))
            {
                // The name answers for one of them only: the other makes the name uncertain (Certainty, name rule).
                problems.Add($"two components named {type.Name} in different namespaces");
                shadowed.Add(type);
            }
        }
        if (unresolved.Count > 0) problems.Add($"unresolved base classes: {string.Join(", ", unresolved.Take(20))}{(unresolved.Count > 20 ? ", ..." : "")}");
        return components;
    }

    /// <summary>The chain from <paramref name="type"/> up; <paramref name="end"/> is the framework base it ends at, or null when it is not a component.</summary>
    public static List<ChainLink> Chain(ComponentTable table, TypeRecord type, out string? end, out string? missing) =>
        Chain(new Universe(table), table, type, out end, out missing);

    private static List<ChainLink> Chain(Universe universe, ComponentTable table, TypeRecord type, out string? end, out string? missing)
    {
        end = null;
        missing = null;
        var identity = type.TypeParams.ToDictionary(t => t.Name, t => t.Name, StringComparer.Ordinal);
        var display = type.Arity == 0 ? type.Name : $"{type.Name}<{string.Join(", ", type.TypeParams.Select(t => t.Name))}>";
        var chain = new List<ChainLink> { new(type, display, identity, table.Repo, table.Version, table.ProseAllowed) };
        var cur = type;
        var curMap = (IReadOnlyDictionary<string, string>)identity;
        var curTable = table;
        var seen = new HashSet<TypeRecord> { type };
        for (var step = 0; step < MaxChain; step++)
        {
            if (cur.BaseType is not { } baseText) return chain;
            if (ParseBase(baseText) is not { } b) return chain;
            var args = b.Args.Select(a => Substitute(a, curMap)).ToList();
            var key = args.Count == 0 ? b.Name : $"{b.Name}`{args.Count}";
            // Qualified: the framework's only when the qualifier is that class's own namespace exactly (codebringer:02364 A3).
            var framework = (b.Alias is null or "global") && b.Qualifier.Count > 0 && FrameworkBases.TryGetValue(key, out var fns)
                            && string.Join('.', b.Qualifier) == fns;
            var bound = framework ? Binding.NotInTables : Bind(universe, curTable, cur, b, key);
            if (bound.Type is { } bt)
            {
                var bTable = bound.Table!;
                if (bt.IsInterface || !seen.Add(bt)) return chain;
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                for (var i = 0; i < bt.TypeParams.Count && i < args.Count; i++) map[bt.TypeParams[i].Name] = args[i];
                var linkDisplay = args.Count == 0 ? bt.Name : $"{bt.Name}<{string.Join(", ", args)}>";
                chain.Add(new ChainLink(bt, linkDisplay, map, bTable.Repo, bTable.Version, bTable.ProseAllowed));
                cur = bt;
                curMap = map;
                curTable = bTable;
                continue;
            }
            // Only a name the tables do not have at all may be the framework's; a name they have but cannot bind is unresolved.
            // Unqualified: the framework's only where the declaration can see its namespace: a using directive at a level the
            // lookup passes, or an enclosing namespace (a Razor file's scope holds Razor's default import; codebringer:02364 A3). Otherwise unresolved.
            if (!bound.Unprovable && (framework || (b.Qualifier.Count == 0 && b.Alias is null && FrameworkVisible(cur, key))))
            {
                end = args.Count == 0 ? b.Name : $"{b.Name}<{string.Join(", ", args)}>";
                return chain;
            }
            missing = b.Name;
            return chain;
        }
        return chain;
    }

    /// <summary>Whether the framework class <paramref name="key"/> is in scope, by name, where <paramref name="decl"/> writes its base.</summary>
    private static bool FrameworkVisible(TypeRecord decl, string key)
    {
        if (!FrameworkBases.TryGetValue(key, out var ns)) return false;
        if (decl.Namespace == ns || decl.Namespace.StartsWith(ns + ".", StringComparison.Ordinal)) return true;
        var levels = new HashSet<string>(StringComparer.Ordinal) { "" };
        for (var n = decl.Namespace; n.Length > 0; n = n.LastIndexOf('.') is var d and >= 0 ? n[..d] : "") levels.Add(n);
        return decl.Scopes.Where(sc => levels.Contains(sc.Level)).SelectMany(sc => sc.Imports)
            .Any(i => i == ns || i == "global::" + ns);
    }

    /// <summary>What a base name binds to: a type and its table, or nothing; <see cref="Unprovable"/> when the binding cannot be proven.</summary>
    internal readonly record struct Binding(TypeRecord? Type, ComponentTable? Table, bool Unprovable)
    {
        public static readonly Binding NotInTables = new(null, null, false);
        public static readonly Binding Unproven = new(null, null, true);
    }

    /// <summary>
    /// The tables a component's chain is resolved in: the table being built and every table it pins, directly or through
    /// another pin, one per repository. A repository pinned at more than one version takes the version nearest the table
    /// (a direct pin wins, as NuGet resolves it); two different versions at the same distance make it ambiguous.
    /// </summary>
    internal sealed class Universe
    {
        private readonly Dictionary<string, ComponentTable> _byRepo = new(StringComparer.Ordinal);
        private readonly HashSet<string> _ambiguous = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Key, string Qualifier), List<(TypeRecord Type, ComponentTable Table)>> _exact = [];
        private readonly Dictionary<string, List<TypeRecord>> _byKey = new(StringComparer.Ordinal);
        private readonly HashSet<string> _namespaces = new(StringComparer.Ordinal);
        // Every type, static ones included: what the first part of a qualified name may name (a static class can hold one).
        private readonly HashSet<(string Key, string Qualifier)> _all = [];

        public Universe(ComponentTable root)
        {
            // The walk is shared with the moved-pin markers (ExternalPins): the root first, then each level nearest first.
            _byRepo[root.Repo] = root;
            var walk = ExternalPins.Walk(root.Repo, root.Dependencies, out var ambiguous);
            foreach (var held in walk) _byRepo[held.Table.Repo] = held.Table;
            _ambiguous.UnionWith(ambiguous);
            foreach (var t in _byRepo.Values)
            {
                foreach (var type in t.Types.Values)
                {
                    for (var ns = type.Namespace; ns.Length > 0; ns = ns.LastIndexOf('.') is var d and >= 0 ? ns[..d] : "") _namespaces.Add(ns);
                    _all.Add((type.Key, type.Qualifier));
                    // A static class or an enum can never be a base class (MudBlazor has a static CategoryTypes.ComponentBase).
                    if (type.IsStatic || type.IsEnum) continue;
                    var k = (type.Key, type.Qualifier);
                    if (!_exact.TryGetValue(k, out var list)) _exact[k] = list = [];
                    list.Add((type, t));
                    if (!_byKey.TryGetValue(type.Key, out var byKey)) _byKey[type.Key] = byKey = [];
                    byKey.Add(type);
                }
            }
        }

        public bool IsNamespace(string name) => _namespaces.Contains(name);

        /// <summary>Any type of this name and arity, in any table of the universe.</summary>
        public IReadOnlyList<TypeRecord> Named(string key) => _byKey.TryGetValue(key, out var l) ? l : [];

        /// <summary>
        /// The type <paramref name="key"/> whose namespace and containing types are exactly <paramref name="qualifier"/>.
        /// A type of the declaring repository wins (the compiler prefers source over a reference); otherwise it must be in
        /// one repository only, and not in one pinned at two versions.
        /// </summary>
        public Binding Exact(string key, string qualifier, string declaringRepo)
        {
            var hits = _exact.TryGetValue((key, qualifier), out var h) ? h : [];
            if (hits.FirstOrDefault(x => x.Table.Repo == declaringRepo) is { Type: not null } own) return new(own.Type, own.Table, false);
            // A repository pinned at two versions is left out: any name not found in the declaring repository could be in it.
            if (_ambiguous.Count > 0) return Binding.Unproven;
            return hits.Count switch
            {
                0 => Binding.NotInTables,
                1 => new(hits[0].Type, hits[0].Table, false),
                _ => Binding.Unproven,
            };
        }

        /// <summary>Whether a type <paramref name="key"/> (static or not) is declared with exactly <paramref name="qualifier"/>.</summary>
        public bool HasType(string key, string qualifier) => _all.Contains((key, qualifier));
    }

    /// <summary>
    /// The binding rule (codebringer:02354 F2). The reader does not compile, so a base name is bound only where the C#
    /// lookup rules give one answer among the declarations in <see cref="Universe"/>; where they do not, the base is left
    /// unresolved and the name uncertain, never picked from candidates. In the order the compiler looks:
    /// <list type="number">
    /// <item><c>global::A.B</c> names exactly A.B; <c>X::A</c> with an extern alias X is never bound.</item>
    /// <item>A name that a using alias or extern alias in force could define (its first part, for a qualified name) is
    /// never bound: the alias target is not modelled.</item>
    /// <item>In a nested class, a type nested in its containing classes, innermost first; when the name is a nested type
    /// elsewhere, which a containing class could inherit, it is not bound.</item>
    /// <item>Then each enclosing namespace, innermost first, down to the global namespace: first a type (or, for the first
    /// part of a qualified name, a namespace) declared there, then a using alias at that level (not bound), then the types
    /// the using directives at that level import. Two candidates at one level are ambiguous and not bound.</item>
    /// <item>A qualified name whose first part binds to a namespace or type must name a type inside it; it does not fall
    /// back outward.</item>
    /// </list>
    /// Generic containers carry their arity, so <c>Outer.Inner</c> and <c>Outer&lt;T&gt;.Inner</c> are different types.
    /// Limit: a type declared only in an assembly no table covers is not seen, so the rule proves the binding among the
    /// mapped repositories; such a type would have to share the deriving class's namespace or an enclosing one, or be
    /// imported beside a mapped one, which the compiler rejects as ambiguous.
    /// </summary>
    private static Binding Bind(Universe u, ComponentTable declTable, TypeRecord decl, BaseName b, string key)
    {
        var repo = declTable.Repo;
        if (b.Alias is not null)
        {
            if (b.Alias != "global") return Binding.Unproven;
            return u.Exact(key, string.Join('.', b.Qualifier), repo) is { Type: not null } g ? g : Binding.Unproven;
        }
        var qualified = b.Qualifier.Count > 0;
        var first = qualified ? b.Qualifier[0] : key;
        var firstName = first.Split('`')[0];
        var rest = qualified ? string.Join('.', b.Qualifier.Skip(1)) : "";
        string Inside(string scope) => scope.Length == 0 ? (rest.Length == 0 ? first : first + "." + rest) : rest.Length == 0 ? scope + "." + first : scope + "." + first + "." + rest;
        Binding Within(string full) => u.Exact(key, full, repo) is { Type: not null } hit ? hit : Binding.Unproven;

        var levels = new List<string>();
        for (var ns = decl.Namespace; ; ns = ns.LastIndexOf('.') is var d and >= 0 ? ns[..d] : "")
        {
            levels.Add(ns);
            if (ns.Length == 0) break;
        }
        // An alias in force anywhere the lookup passes, at a level before the one that binds: not modelled, not bound.
        bool AliasAt(string level) => decl.Scopes.Any(s => s.Level == level && s.Aliases.Contains(firstName, StringComparer.Ordinal));

        // Containing classes, innermost first.
        if (decl.Container.Length > 0)
        {
            var containers = decl.Container.Split('.');
            for (var i = containers.Length; i > 0; i--)
            {
                var scope = decl.Namespace.Length == 0 ? string.Join('.', containers[..i]) : decl.Namespace + "." + string.Join('.', containers[..i]);
                if (qualified ? u.HasType(first, scope) : u.HasType(key, scope))
                    return qualified ? Within(scope + "." + first + (rest.Length == 0 ? "" : "." + rest)) : Within(scope);
            }
            // The name is a nested type somewhere else: a containing class could inherit it.
            if (u.Named(first).Any(t => t.Container.Length > 0)) return Binding.Unproven;
        }

        foreach (var level in levels)
        {
            // A type (or a namespace, for the first part of a qualified name) declared at this level.
            var prefix = level.Length == 0 ? "" : level + ".";
            if (!qualified)
            {
                var here = u.Exact(key, level, repo);
                if (here.Type is not null || here.Unprovable) return here.Type is not null ? here : Binding.Unproven;
            }
            else if ((first == firstName && u.IsNamespace(prefix + first)) || u.HasType(first, level))
            {
                return Within(Inside(level));
            }
            if (AliasAt(level)) return Binding.Unproven;
            // The types imported by the using directives at this level.
            var found = new List<Binding>();
            foreach (var import in decl.Scopes.Where(s => s.Level == level).SelectMany(s => s.Imports).Distinct(StringComparer.Ordinal))
            {
                var name = ImportName(import, level, u);
                if (name is null) return Binding.Unproven;
                if (!qualified)
                {
                    var hit = u.Exact(key, name, repo);
                    if (hit.Unprovable) return Binding.Unproven;
                    if (hit.Type is not null) found.Add(hit);
                }
                else if (u.HasType(first, name))
                {
                    found.Add(Within(name + "." + first + (rest.Length == 0 ? "" : "." + rest)));
                }
            }
            if (found.Any(f => f.Type is null)) return Binding.Unproven;
            var distinct = found.DistinctBy(f => f.Type).ToList();
            if (distinct.Count == 1) return distinct[0];
            if (distinct.Count > 1) return Binding.Unproven;
        }
        return Binding.NotInTables;
    }

    /// <summary>
    /// The namespace or type a using directive written at <paramref name="level"/> imports: as written for the file, and
    /// for a namespace declaration the innermost of level.X, its parent's .X, ..., X that the tables know. Null when the
    /// text is not a name.
    /// </summary>
    private static string? ImportName(string written, string level, Universe u)
    {
        if (ParseName(written) is not { } n) return null;
        if (n.Alias is not null) return n.Alias == "global" ? string.Join('.', n.Segments) : null;
        var plain = string.Join('.', n.Segments);
        for (var ns = level; ns.Length > 0; ns = ns.LastIndexOf('.') is var d and >= 0 ? ns[..d] : "")
        {
            var candidate = ns + "." + plain;
            if (u.IsNamespace(candidate)) return candidate;
        }
        return plain;
    }

    /// <summary>The parameters a component exposes: per name, the most-derived declaration that carries [Parameter].</summary>
    private static List<ResolvedParameter> Flatten(List<ChainLink> chain)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ResolvedParameter>();
        foreach (var link in chain)
        {
            foreach (var p in link.Type.Properties)
            {
                if (!p.IsParameter || p.IsStatic || !seen.Add(p.Name)) continue;
                // T? with T = DateTime? reads DateTime?, as the compiler sees it.
                var substituted = Substitute(p.Type, link.Substitution).Replace("??", "?", StringComparison.Ordinal);
                var type = UpstreamText.Clean(substituted, UpstreamText.TypeCap) ?? p.Type;
                result.Add(new ResolvedParameter(p, type, link));
            }
        }
        return result;
    }

    /// <summary>A base as written: an alias qualifier (<c>global</c> or an extern alias), the qualifier's parts (a generic
    /// part with its arity, <c>Outer`1</c>), the simple name and its type arguments.</summary>
    public sealed record BaseName(string? Alias, IReadOnlyList<string> Qualifier, string Name, IReadOnlyList<string> Args);

    public static BaseName? ParseBase(string text)
    {
        if (text.Length > CSharpReader.InternalTypeCap) return null;
        var t = SyntaxFactory.ParseTypeName(text);
        if (t is NullableTypeSyntax n) t = n.ElementType;
        if (t is not NameSyntax name || Parts(name) is not { } parts || parts.Segments.Count == 0) return null;
        var simple = parts.Last;
        if (UpstreamText.Identifier(simple.Identifier.ValueText) is not { } id) return null;
        var args = simple is GenericNameSyntax g ? g.TypeArgumentList.Arguments.Select(a => a.ToString()).ToList() : [];
        return new BaseName(parts.Alias, parts.Segments.Take(parts.Segments.Count - 1).ToList(), id, args);
    }

    /// <summary>A name as the binding rule compares it: an alias qualifier and dotted parts, each generic part with its arity.</summary>
    internal sealed record NameParts(string? Alias, IReadOnlyList<string> Segments, SimpleNameSyntax Last);

    internal static NameParts? ParseName(string text)
    {
        if (text.Length > 1024) return null;
        return SyntaxFactory.ParseName(text) is { } n && !n.ContainsDiagnostics ? Parts(n) : null;
    }

    private static NameParts? Parts(NameSyntax name)
    {
        var segs = new List<string>();
        string? alias = null;
        SimpleNameSyntax? last = null;
        var work = new Stack<NameSyntax>();
        // Left to right without recursion: unwind the qualified names first.
        var cur = name;
        while (cur is QualifiedNameSyntax q)
        {
            work.Push(q.Right);
            cur = q.Left;
        }
        work.Push(cur);
        while (work.Count > 0)
        {
            switch (work.Pop())
            {
                case AliasQualifiedNameSyntax aq:
                    if (segs.Count > 0 || alias is not null) return null;
                    alias = aq.Alias.Identifier.ValueText;
                    segs.Add(Segment(aq.Name));
                    last = aq.Name;
                    break;
                case SimpleNameSyntax s:
                    segs.Add(Segment(s));
                    last = s;
                    break;
                default:
                    return null;
            }
        }
        return last is null ? null : new NameParts(alias, segs, last);
    }

    private static string Segment(SimpleNameSyntax s) =>
        s is GenericNameSyntax g ? $"{g.Identifier.ValueText}`{g.TypeArgumentList.Arguments.Count}" : s.Identifier.ValueText;

    /// <summary>Replaces whole identifiers that name a type parameter with the argument they take (<see cref="TableText.Substitute"/>).</summary>
    public static string Substitute(string text, IReadOnlyDictionary<string, string> map) => TableText.Substitute(text, map);
}
