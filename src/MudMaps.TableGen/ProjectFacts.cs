using System.Text.RegularExpressions;
using System.Xml;

namespace MudMaps.Server.Components;

/// <summary>
/// What the library projects of one repository version say about themselves: their root namespaces, the highest
/// target framework, and the versions they pin of other repositories' packages (design 1.5). Read from
/// <c>.csproj</c> and <c>.props</c> files with a hardened XML reader; nothing is evaluated.
/// </summary>
public sealed partial class ProjectFacts
{
    /// <summary>Project directory (relative, no trailing slash) to its root namespace.</summary>
    public Dictionary<string, string> RootNamespaces { get; } = new(StringComparer.Ordinal);

    /// <summary>The highest target framework across the library projects, e.g. (10, 0); null when none was found.</summary>
    public (int Major, int Minor)? MaxFramework { get; private set; }

    /// <summary>Package id to the version spec pinned for the highest target framework, e.g. MudBlazor to "9.14.*".</summary>
    public Dictionary<string, string> Pins { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? FrameworkName => MaxFramework is { } f ? $"net{f.Major}.{f.Minor}" : null;

    /// <summary>
    /// Project directory to the global usings its MSBuild <c>Using</c> items add (the .props above it included): imported
    /// namespaces or types, and alias names. Global usings written in C# are added by the table build.
    /// </summary>
    public Dictionary<string, (List<string> Imports, List<string> Aliases)> Usings { get; } = new(StringComparer.Ordinal);

    [GeneratedRegex(@"^net(\d{1,2})\.(\d)$")]
    private static partial Regex Tfm();

    [GeneratedRegex(@"'\$\(TargetFramework\)'\s*==\s*'(net\d{1,2}\.\d)'")]
    private static partial Regex TfmCondition();

    [GeneratedRegex(@"^\$\(([A-Za-z_][A-Za-z0-9_]*)\)$")]
    private static partial Regex PropertyRef();

    /// <summary>
    /// Reads the projects under <paramref name="libraryPaths"/> and the <c>.props</c> files above them.
    /// <paramref name="packages"/> is the set of package ids worth recording a pin for. A project or props file that
    /// cannot be parsed is reported in <paramref name="failures"/>: its facts are unknown, not empty (codebringer:02348 M1).
    /// So is a file whose facts this reader cannot work out (codebringer:02354 F4, the inputs rule in <see cref="Certainty"/>):
    /// a condition other than a target-framework equality on a reference or central version of a mapped package, a
    /// condition on a property it reads (RootNamespace, TargetFramework(s), a property a value refers to) or on a
    /// <c>Using</c> item, and an <c>Import</c> of a project file it does not read.
    /// </summary>
    public static ProjectFacts Read(IEnumerable<SourceFile> files, IReadOnlyList<string> libraryPaths, IReadOnlySet<string> packages,
        ICollection<FileFailure>? failures = null)
    {
        var facts = new ProjectFacts();
        var props = new List<(string Dir, string Path, XmlDoc Doc)>();
        var projects = new List<(string Dir, string Path, string Name, XmlDoc Doc)>();
        var list = files.ToList();
        var read = list.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in list)
        {
            if (f.Path.EndsWith(".props", StringComparison.OrdinalIgnoreCase))
            {
                if (XmlDoc.Load(f.Text) is { } d) props.Add((Dir(f.Path), f.Path, d));
                else failures?.Add(new FileFailure(f.Path, "project file could not be parsed"));
            }
            else if (f.Path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && UnderAny(f.Path, libraryPaths))
            {
                if (XmlDoc.Load(f.Text) is { } d) projects.Add((Dir(f.Path), f.Path, System.IO.Path.GetFileNameWithoutExtension(f.Path), d));
                else failures?.Add(new FileFailure(f.Path, "project file could not be parsed"));
            }
        }

        // What this reader cannot work out is a failure of that file, never a silent guess (codebringer:02354 F4).
        // The properties read: these three, and those their values or a mapped package's version refer to.
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "RootNamespace", "TargetFramework", "TargetFrameworks" };
        foreach (var d in props.Select(p => p.Doc).Concat(projects.Select(p => p.Doc)))
        {
            foreach (var (_, v) in d.Properties.Where(p => p.Name is "RootNamespace" or "TargetFramework" or "TargetFrameworks"))
                used.UnionWith(PropertyRefs().Matches(v).Select(m => m.Groups[1].Value));
            foreach (var i in d.Items.Where(i => i.Include is { } id && packages.Contains(id)))
            {
                foreach (var v in new[] { i.Version, i.VersionOverride }.OfType<string>()) used.UnionWith(PropertyRefs().Matches(v).Select(m => m.Groups[1].Value));
            }
        }
        // A property a used property refers to is used too, through any number of levels (codebringer:02364 A2). Each round
        // reads the values of the names the last one added; when the rounds run out with names still to read, the files that
        // define them reach the failure collector, never a silent stop (codebringer:02378 K-4).
        var allDocs = props.Select(p => (p.Path, p.Doc)).Concat(projects.Select(p => (p.Path, p.Doc))).ToList();
        var frontier = new HashSet<string>(used, StringComparer.OrdinalIgnoreCase);
        for (var round = 0; round < MaxPropertyRounds && frontier.Count > 0; round++)
        {
            var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, d) in allDocs)
            {
                foreach (var (_, v) in d.Properties.Concat(d.Defaults).Where(p => frontier.Contains(p.Name)))
                {
                    foreach (var r in PropertyRefs().Matches(v).Select(m => m.Groups[1].Value))
                        if (used.Add(r)) next.Add(r);
                }
            }
            frontier = next;
        }
        var unsettled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, d) in allDocs)
        {
            if (d.Properties.Concat(d.Defaults).Any(p => frontier.Contains(p.Name))) unsettled.Add(path);
        }
        foreach (var (dir, path, doc) in props.Select(p => (p.Dir, p.Path, p.Doc)).Concat(projects.Select(p => (p.Dir, p.Path, p.Doc))))
        {
            var reason = unsettled.Contains(path) ? ChainTooLong : Unreadable(doc, dir, packages, used, read);
            if (reason is not null) failures?.Add(new FileFailure(path, reason));
        }

        // Plain properties defined in any .props above a project, for one level of $(Name) resolution.
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, _, d) in props)
        {
            foreach (var (name, value) in d.Properties) properties.TryAdd(name, value);
        }
        var defaults = props.SelectMany(p => p.Doc.Defaults).Concat(projects.SelectMany(p => p.Doc.Defaults)).ToList();
        // Central package versions.
        var central = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, ppath, d) in props)
        {
            foreach (var item in d.Items.Where(i => i.Element == "PackageVersion"))
            {
                if (item.Include is { } id && item.Version is { } v && packages.Contains(id)) central[id] = Resolve(v, properties, failures, ppath);
            }
        }

        foreach (var (dir, ppath, name, doc) in projects)
        {
            var local = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in doc.Properties) local[k] = v;
            foreach (var (k, v) in defaults) local.TryAdd(k, v);
            // Global usings from Using items: those of the .props above the project, then the project's own.
            var imports = new List<string>();
            var aliases = new List<string>();
            foreach (var d in props.Where(p => p.Dir.Length == 0 || dir == p.Dir || dir.StartsWith(p.Dir + "/", StringComparison.Ordinal)).Select(p => p.Doc).Append(doc))
            {
                foreach (var u in d.Items.Where(i => i.Element == "Using" && i.Include is not null))
                {
                    if (u.Alias is { Length: > 0 } a) aliases.Add(a);
                    else imports.Add(u.Include!);
                }
            }
            facts.Usings[dir] = (imports, aliases);
            facts.RootNamespaces[dir] = local.TryGetValue("RootNamespace", out var rn) && UpstreamText.Namespace(rn) is { } ns && ns != UpstreamText.Withheld
                ? ns
                : UpstreamText.Namespace(name) ?? "";
            foreach (var key in new[] { "TargetFramework", "TargetFrameworks" })
            {
                if (!local.TryGetValue(key, out var tfms)) continue;
                foreach (var raw in Resolve(tfms, local, failures, ppath).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var t = Resolve(raw, local, failures, ppath);
                    if (Tfm().Match(t) is { Success: true } tm) facts.Note((int.Parse(tm.Groups[1].Value), int.Parse(tm.Groups[2].Value)));
                }
            }
        }

        // Pins: for each package, the version referenced for the highest framework a condition names, an
        // unconditional reference otherwise.
        foreach (var (pdir, ppath, _, doc) in projects)
        {
            var local = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in doc.Properties) local[k] = v;
            foreach (var (k, v) in defaults) local.TryAdd(k, v);
            // A reference in a .props above the project (Directory.Build.props is imported by the SDK) is the project's too,
            // as its properties and Using items are (codebringer:02364 A2).
            var above = props.Where(p => p.Dir.Length == 0 || pdir == p.Dir || pdir.StartsWith(p.Dir + "/", StringComparison.Ordinal)).Select(p => p.Doc);
            foreach (var item in above.Append(doc).SelectMany(d => d.Items).Where(i => i.Element == "PackageReference"))
            {
                if (item.Include is not { } id || !packages.Contains(id)) continue;
                var version = item.VersionOverride ?? item.Version ?? (central.TryGetValue(id, out var cv) ? cv : null);
                if (version is not null) version = Resolve(version, local, failures, ppath);
                if (version is null) continue;
                (int, int)? tfm = item.Condition is { } c && TfmCondition().Match(c) is { Success: true } cm && Tfm().Match(cm.Groups[1].Value) is { Success: true } tm
                    ? (int.Parse(tm.Groups[1].Value), int.Parse(tm.Groups[2].Value))
                    : null;
                facts.NotePin(id, version, tfm);
            }
        }
        foreach (var (id, (v, _)) in facts._pinRank) facts.Pins[id] = v;
        return facts;
    }

    [GeneratedRegex(@"\$\(([A-Za-z_][A-Za-z0-9_]*)\)")]
    private static partial Regex PropertyRefs();

    [GeneratedRegex(@"^\s*'\$\(([A-Za-z_][A-Za-z0-9_]*)\)'\s*==\s*''\s*$")]
    private static partial Regex DefaultCondition();

    /// <summary>The rounds of the used-property closure.</summary>
    internal const int MaxPropertyRounds = 32;

    /// <summary>The levels <see cref="Resolve"/> follows.</summary>
    internal const int MaxResolveLevels = 8;

    private const string ChainTooLong = "a property chain is too long to follow";

    /// <summary>A value that is exactly one property reference, resolved up to <see cref="MaxResolveLevels"/> levels; anything
    /// else as written. A chain that still goes on past the last level reaches the failure collector for
    /// <paramref name="path"/> (codebringer:02378 K-4).</summary>
    private static string Resolve(string value, Dictionary<string, string> properties, ICollection<FileFailure>? failures, string path)
    {
        for (var n = 0; n < MaxResolveLevels && PropertyRef().Match(value) is { Success: true } m && properties.TryGetValue(m.Groups[1].Value, out var r); n++) value = r;
        if (PropertyRef().Match(value) is { Success: true } rest && properties.ContainsKey(rest.Groups[1].Value)
            && failures is not null && !failures.Any(f => f.File == path && f.Reason == ChainTooLong))
            failures.Add(new FileFailure(path, ChainTooLong));
        return value;
    }

    /// <summary>Why a file's facts cannot be worked out, or null (the inputs rule; codebringer:02354 F4).</summary>
    private static string? Unreadable(XmlDoc doc, string dir, IReadOnlySet<string> packages, HashSet<string> used, HashSet<string> read)
    {
        foreach (var item in doc.Items)
        {
            if (item.Condition is not { } c) continue;
            if (item.Element == "Using") return "a condition on a Using item could not be evaluated";
            if (item.Include is { } id && packages.Contains(id) && !(TfmCondition().Match(c) is { Success: true } cm && cm.Value.Length == c.Trim().Length))
                return "a condition on a pinned package could not be evaluated";
            if (item.Element == "PackageVersion" && item.Include is { } cid && packages.Contains(cid))
                return "a condition on a pinned package could not be evaluated";
        }
        if (doc.ConditionalProperties.FirstOrDefault(used.Contains) is not null) return "a condition on a property could not be evaluated";
        // A Choose group is not evaluated: one that sets anything this reader reads makes the file's facts unknown (A2).
        if (doc.ChooseItems.Any(i => i.Element == "Using" || (i.Include is { } cid2 && packages.Contains(cid2)))
            || doc.ChooseProperties.Any(used.Contains))
            return "a Choose group could not be evaluated";
        foreach (var import in doc.Imports)
        {
            var target = import.Replace('\\', '/');
            if (target.Contains("$(", StringComparison.Ordinal) || target.Contains("$([", StringComparison.Ordinal)) return "imports a project file that is not read";
            var full = Normalise(dir.Length == 0 ? target : dir + "/" + target);
            if (full is null || !read.Contains(full)) return "imports a project file that is not read";
        }
        return null;
    }

    // a/b/../c -> a/c; null when it leaves the repository.
    private static string? Normalise(string path)
    {
        var parts = new List<string>();
        foreach (var s in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (s == ".") continue;
            if (s == "..")
            {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(s);
        }
        return string.Join('/', parts);
    }

    private readonly Dictionary<string, (string Version, (int, int) Rank)> _pinRank = new(StringComparer.OrdinalIgnoreCase);

    private void NotePin(string id, string version, (int, int)? tfm)
    {
        // An unconditional reference ranks below any framework-specific one.
        var rank = tfm ?? (0, 0);
        if (!_pinRank.TryGetValue(id, out var cur) || Compare(rank, cur.Rank) > 0) _pinRank[id] = (version, rank);
    }

    private static int Compare((int, int) a, (int, int) b) => a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : a.Item2.CompareTo(b.Item2);

    private void Note((int, int) f)
    {
        if (MaxFramework is null || Compare(f, MaxFramework.Value) > 0) MaxFramework = f;
    }

    /// <summary>Preprocessor symbols for a Release build of the highest framework, as the SDK defines them.</summary>
    public IReadOnlyList<string> Symbols()
    {
        var list = new List<string> { "RELEASE", "TRACE" };
        if (MaxFramework is not { } f) return list;
        list.Add("NET");
        list.Add("NETCOREAPP");
        list.Add($"NET{f.Major}_{f.Minor}");
        // NETCOREAPP x_y_OR_GREATER for the netcoreapp line, NETx_y_OR_GREATER from 5.0 on.
        foreach (var core in new[] { (1, 0), (1, 1), (2, 0), (2, 1), (2, 2), (3, 0), (3, 1) }) list.Add($"NETCOREAPP{core.Item1}_{core.Item2}_OR_GREATER");
        for (var major = 5; major <= f.Major; major++) list.Add($"NET{major}_0_OR_GREATER");
        return list;
    }

    private static string Dir(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }

    internal static bool UnderAny(string path, IReadOnlyList<string> roots) =>
        roots.Any(r => r.Length == 0 || path.StartsWith(r.TrimEnd('/') + "/", StringComparison.Ordinal));

    /// <summary>The properties and items of one MSBuild file, read without DTDs, entities or evaluation.</summary>
    internal sealed class XmlDoc
    {
        public List<(string Name, string Value)> Properties { get; } = [];
        public List<Item> Items { get; } = [];

        /// <summary>Names of properties set under a condition: not read, and a failure when one of them is used.</summary>
        public HashSet<string> ConditionalProperties { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Properties set only when not set elsewhere (<c>Condition="'$(Name)' == ''"</c>).</summary>
        public List<(string Name, string Value)> Defaults { get; } = [];

        /// <summary>Items and property names inside a top-level <c>Choose</c> group: never read as facts (codebringer:02364 A2).</summary>
        public List<Item> ChooseItems { get; } = [];
        public HashSet<string> ChooseProperties { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The Project attribute of every top-level Import.</summary>
        public List<string> Imports { get; } = [];

        public sealed record Item(string Element, string? Include, string? Version, string? Condition, string? VersionOverride = null, string? Alias = null);

        public static XmlDoc? Load(string text)
        {
            if (text.Length > 512 * 1024) return null;
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 1024 * 1024,
                MaxCharactersFromEntities = 0,
                IgnoreComments = true,
            };
            var doc = new XmlDoc();
            try
            {
                using var reader = XmlReader.Create(new StringReader(text), settings);
                var root = System.Xml.Linq.XDocument.Load(reader).Root;
                if (root is null) return null;
                foreach (var group in root.Elements())
                {
                    if (group.Name.LocalName == "Import")
                    {
                        if ((string?)group.Attribute("Project") is { } project) doc.Imports.Add(project.Trim());
                    }
                    else if (group.Name.LocalName == "Choose")
                    {
                        foreach (var e in group.Descendants())
                        {
                            if (e.Parent?.Name.LocalName == "PropertyGroup") doc.ChooseProperties.Add(e.Name.LocalName);
                            else if (e.Parent?.Name.LocalName == "ItemGroup" && e.Name.LocalName is "PackageReference" or "PackageVersion" or "Using")
                                doc.ChooseItems.Add(new Item(e.Name.LocalName, ((string?)e.Attribute("Include") ?? (string?)e.Attribute("Update"))?.Trim(), null, "Choose"));
                        }
                    }
                    else if (group.Name.LocalName == "PropertyGroup")
                    {
                        var groupConditional = group.Attribute("Condition") is not null;
                        foreach (var p in group.Elements())
                        {
                            // '$(Name)' == '' on Name itself is a default: it applies when nothing else sets Name.
                            if (!groupConditional && (string?)p.Attribute("Condition") is { } pc && !p.HasElements
                                && DefaultCondition().Match(pc) is { Success: true } dm && dm.Groups[1].Value.Equals(p.Name.LocalName, StringComparison.OrdinalIgnoreCase))
                            {
                                var dv = p.Value.Trim();
                                if (dv.Length <= 512) doc.Defaults.Add((p.Name.LocalName, dv));
                                continue;
                            }
                            if (groupConditional || p.Attribute("Condition") is not null)
                            {
                                doc.ConditionalProperties.Add(p.Name.LocalName);
                                continue;
                            }
                            if (p.HasElements) continue;
                            var value = p.Value.Trim();
                            if (value.Length <= 512) doc.Properties.Add((p.Name.LocalName, value));
                        }
                    }
                    else if (group.Name.LocalName == "ItemGroup")
                    {
                        var groupCondition = (string?)group.Attribute("Condition");
                        foreach (var item in group.Elements())
                        {
                            if (item.Name.LocalName is not ("PackageReference" or "PackageVersion" or "Using")) continue;
                            var include = (string?)item.Attribute("Include") ?? (string?)item.Attribute("Update");
                            var version = (string?)item.Attribute("Version") ?? item.Elements().FirstOrDefault(e => e.Name.LocalName == "Version")?.Value;
                            var over = (string?)item.Attribute("VersionOverride") ?? item.Elements().FirstOrDefault(e => e.Name.LocalName == "VersionOverride")?.Value;
                            var alias = (string?)item.Attribute("Alias");
                            doc.Items.Add(new Item(item.Name.LocalName, include?.Trim(), version?.Trim(), (string?)item.Attribute("Condition") ?? groupCondition,
                                over?.Trim(), alias?.Trim()));
                        }
                    }
                }
            }
            catch (XmlException)
            {
                return null;
            }
            return doc;
        }
    }
}
