using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// security review A2: the base classes of mapped components that live in no mapped repository. Their members are a data
/// file in the server (<c>external-bases.json</c>), generated here from packages that match NuGet's catalog SHA-512, and reviewed in the diff.
/// The check fails when the file is not what the packages say, and when a mapped library's pin moves off the recorded
/// version.
/// </summary>
public sealed partial class LaunchCheckTests
{
    private const string MappedCore = "MudBlazor";
    private const string Framework = "Microsoft.AspNetCore.Components";

    /// <summary>
    /// The data file as the packages make it: for each external package, every public class of it that a mapped package's
    /// public class has in its base chain, with its base (fully qualified), type parameters, abstract flag, and the
    /// parameters, cascading properties and public instance methods it declares: names, types and flags, no prose.
    /// </summary>
    internal static string GenerateExternalBases(LaunchFixture fx, List<string> problems, List<string> gaps)
    {
        // An assembly may be recorded at several versions: the chain a mapped component has says which types matter (B-3), and
        // each recorded version then describes those types from its own package below.
        var byAssembly = LaunchFixture.ExternalPackages.GroupBy(x => x.Assembly, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var found = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var p in LaunchFixture.Packages)
        {
            var (assets, deps, _, _) = fx.Loaded[p.Id];
            var dll = assets[Tfm(fx, p, null)];
            var paths = new List<string> { dll };
            paths.AddRange(deps);
            paths.AddRange(LaunchFixture.FrameworkPaths());
            using var mlc = new MetadataLoadContext(new PathAssemblyResolver(paths.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).Select(g => g.First())), "System.Private.CoreLib");
            var asm = mlc.LoadFromAssemblyPath(dll);
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t is not null).ToArray()!; }
            foreach (var t in types)
            {
                bool visible;
                try { visible = t.IsClass && t.IsVisible; }
                catch (FileNotFoundException) { continue; }
                if (!visible) continue;
                // Only a component's chain matters: a class whose chain reaches ComponentBase through a recorded package.
                for (var b = ReachesComponentBase(t) ? SafeBase(t) : null; b is not null; b = SafeBase(b))
                {
                    var an = b.Assembly.GetName().Name!;
                    if (an == p.Assembly) continue;
                    if (an is MappedCore || an.StartsWith(Framework, StringComparison.Ordinal) || an == "System.Private.CoreLib"
                        || LaunchFixture.Packages.Any(x => x.Assembly == an)) break;
                    if (!byAssembly.TryGetValue(an, out var ext))
                    {
                        // A1-3: a base in a further package is not recorded here; adding one needs a new security review.
                        gaps.Add($"{p.Id}: {Simple(t)}: base {Simple(b)} is in {an}, which is not a recorded package");
                        break;
                    }
                    var def = b.IsGenericType ? b.GetGenericTypeDefinition() : b;
                    if (!found.TryGetValue(ext.Id, out var list)) found[ext.Id] = list = new(StringComparer.Ordinal);
                    list.Add(def.Namespace + "." + def.Name);
                }
                // A class of a recorded package that is only reached as a base (TurntableTrack : AuralizerTrack): recorded too,
                // so the table can say it is not a component.
                var first = SafeBase(t);
                if (first is not null && byAssembly.TryGetValue(first.Assembly.GetName().Name!, out var only) && !ReachesComponentBase(first))
                {
                    var def = first.IsGenericType ? first.GetGenericTypeDefinition() : first;
                    if (!found.TryGetValue(only.Id, out var list)) found[only.Id] = list = new(StringComparer.Ordinal);
                    list.Add(def.Namespace + "." + def.Name);
                }
            }
        }

        var packages = new JsonArray();
        foreach (var (id, version, assembly) in LaunchFixture.ExternalPackages)
        {
            var (assets, nuspec, externalDeps) = fx.External[$"{id}@{version}"];
            var doc = XDocument.Parse(nuspec);
            var repo = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "repository");
            var meta = doc.Descendants().First(e => e.Name.LocalName == "metadata");
            var license = meta.Elements().FirstOrDefault(e => e.Name.LocalName == "license" && (string?)e.Attribute("type") == "expression")?.Value;
            var typesArr = new JsonArray();
            var packageId = meta.Elements().First(e => e.Name.LocalName == "id").Value;
            foreach (var t in DescribeVersion(id, version, assembly, assets, externalDeps, found.TryGetValue(id, out var l) ? l : [], found, problems, gaps)) typesArr.Add(t);
            packages.Add(new JsonObject
            {
                ["id"] = packageId,
                ["version"] = version,
                ["sha512"] = fx.PackageHashes[$"{id}@{version}"],
                ["assembly"] = assembly,
                ["framework"] = assets.Keys.OrderByDescending(LaunchFixture.TfmRank).First(),
                ["repository"] = (string?)repo?.Attribute("url"),
                ["commit"] = (string?)repo?.Attribute("commit"),
                ["license"] = license,
                ["types"] = typesArr,
            });
        }
        var root = new JsonObject
        {
            ["schema"] = 1,
            ["about"] = "Base classes of mapped components that no mapped repository declares (security review A2). Generated by "
                        + "LaunchCheckTests from NuGet packages whose SHA-512 matches NuGet's catalog; names, types and flags only, "
                        + "no prose. Do not edit by hand: re-generate with MUDMAPS_CAPTURE_GOLDEN and review the diff.",
            ["packages"] = packages,
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>
    /// The types of one recorded version that sit on a mapped component's chain (<paramref name="keys"/>), described from that
    /// version's own assembly (its highest net build) and dependencies. A type the version no longer has, or a base it now has in
    /// another recorded package that is not recorded, is a problem: the data must say so, never drop it.
    /// </summary>
    private static List<JsonObject> DescribeVersion(string id, string version, string assembly, Dictionary<string, string> assets, List<string> deps,
        IEnumerable<string> keys, SortedDictionary<string, SortedSet<string>> allKeys, List<string> problems, List<string> gaps)
    {
        var result = new List<JsonObject>();
        var dll = assets[assets.Keys.OrderByDescending(LaunchFixture.TfmRank).First()];
        var paths = new List<string> { dll };
        paths.AddRange(deps);
        paths.AddRange(LaunchFixture.FrameworkPaths());
        using var mlc = new MetadataLoadContext(new PathAssemblyResolver(paths.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).Select(g => g.First())), "System.Private.CoreLib");
        var asm = mlc.LoadFromAssemblyPath(dll);
        Type[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t is not null).ToArray()!; }
        var byKey = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var t in types)
        {
            bool visible;
            try { visible = t.IsClass && t.IsVisible; }
            catch (FileNotFoundException) { continue; }
            if (visible) byKey.TryAdd(t.Namespace + "." + t.Name, t);
        }
        foreach (var key in keys.Order(StringComparer.Ordinal))
        {
            if (!byKey.TryGetValue(key, out var def)) { problems.Add($"{id} {version}: {key} is on a mapped component's chain but this version has no such public class"); continue; }
            result.Add(Describe(def, problems));
            // A base in another recorded package must be recorded too, or the table could not resolve the chain.
            if (SafeBase(def) is { } b && b.Assembly.GetName().Name is { } an && an != assembly
                && LaunchFixture.ExternalPackages.FirstOrDefault(x => x.Assembly == an) is { Id: { } otherId })
            {
                var bdef = b.IsGenericType ? b.GetGenericTypeDefinition() : b;
                if (!allKeys.TryGetValue(otherId, out var otherKeys) || !otherKeys.Contains(bdef.Namespace + "." + bdef.Name))
                    gaps.Add($"{id} {version}: {key}: base {bdef.Name} is in {an}, but is not recorded for it");
            }
        }
        return result;
    }

    private static bool ReachesComponentBase(Type t)
    {
        for (var b = SafeBase(t); b is not null; b = SafeBase(b))
            if (b.FullName == "Microsoft.AspNetCore.Components.ComponentBase") return true;
        return false;
    }

    private static Type? SafeBase(Type t)
    {
        try { return t.BaseType; } catch (FileNotFoundException) { return null; }
    }

    private static JsonObject Describe(Type def, List<string> problems)
    {
        if (def.IsNested) problems.Add($"{def.Name}: a nested base class is not recorded");
        var props = new JsonArray();
        foreach (var prop in def.GetProperties(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).OrderBy(x => x.MetadataToken))
        {
            var attrs = prop.CustomAttributes.ToList();
            var param = attrs.FirstOrDefault(a => a.AttributeType.FullName == "Microsoft.AspNetCore.Components.ParameterAttribute");
            var casc = attrs.Any(a => a.AttributeType.FullName is "Microsoft.AspNetCore.Components.CascadingParameterAttribute"
                or "Microsoft.AspNetCore.Components.SupplyParameterFromQueryAttribute" or "Microsoft.AspNetCore.Components.SupplyParameterFromFormAttribute");
            var getter = prop.GetMethod;
            var isPublic = getter is { IsPublic: true };
            if (param is null && !casc && !isPublic) continue;
            string type;
            try { type = Render(prop.PropertyType); }
            catch (FileNotFoundException) { problems.Add($"{def.Name}.{prop.Name}: type not loadable"); continue; }
            props.Add(new JsonObject
            {
                ["name"] = prop.Name,
                ["type"] = type,
                ["parameter"] = param is not null,
                ["cascading"] = casc,
                ["captureUnmatched"] = param?.NamedArguments.Any(n => n.MemberName == "CaptureUnmatchedValues" && n.TypedValue.Value is true) == true,
                ["editorRequired"] = attrs.Any(a => a.AttributeType.FullName == "Microsoft.AspNetCore.Components.EditorRequiredAttribute"),
                ["obsolete"] = attrs.Any(a => a.AttributeType.FullName == "System.ObsoleteAttribute"),
                ["public"] = isPublic,
            });
        }
        var methods = new JsonArray();
        foreach (var m in def.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public).OrderBy(x => x.MetadataToken))
        {
            if (m.IsSpecialName || Lifecycle.Contains(m.Name) || m.Name.Contains('<') || m.Name.Contains('.')) continue;
            string sig;
            try { sig = $"{Render(m.ReturnType)} {m.Name}({string.Join(", ", m.GetParameters().Select(x => Render(x.ParameterType) + " " + x.Name))})"; }
            catch (FileNotFoundException) { problems.Add($"{def.Name}.{m.Name}: signature not loadable"); continue; }
            methods.Add(new JsonObject
            {
                ["name"] = m.Name,
                ["signature"] = sig,
                ["obsolete"] = m.CustomAttributes.Any(a => a.AttributeType.FullName == "System.ObsoleteAttribute"),
            });
        }
        string? baseText = null;
        if (SafeBase(def) is { } b && b.FullName != "System.Object")
        {
            var bdef = b.IsGenericType ? b.GetGenericTypeDefinition() : b;
            var args = b.IsGenericType ? "<" + string.Join(", ", b.GetGenericArguments().Select(Render)) + ">" : "";
            baseText = $"global::{bdef.Namespace}.{Simple(bdef)}{args}";
        }
        return new JsonObject
        {
            ["name"] = Simple(def),
            ["namespace"] = def.Namespace,
            ["typeParams"] = new JsonArray(def.IsGenericTypeDefinition ? def.GetGenericArguments().Select(a => (JsonNode)a.Name).ToArray() : []),
            ["abstract"] = def.IsAbstract,
            ["base"] = baseText,
            ["properties"] = props,
            ["methods"] = methods,
        };
    }

    internal static string ExternalBasesPath(string root) => Path.Combine(root, "src", "MudMaps.Tables", "external-bases.json");

    [LaunchFact]
    public void The_external_base_data_is_what_the_packages_say()
    {
        var problems = new List<string>();
        var gaps = new List<string>();
        var generated = GenerateExternalBases(fx, problems, gaps);
        Write("external-bases.json", [generated.TrimEnd('\n')]);
        Write("external-gaps.txt", gaps);
        foreach (var x in problems) output.WriteLine("problem: " + x);
        foreach (var x in gaps) output.WriteLine("not recorded: " + x);
        Assert.True(problems.Count == 0, string.Join('\n', problems));
        // B-4: no recorded type may share its full name (namespace, name and arity) with a type of a mapped table, so a
        // recorded type can never stand in for a mapped one (security review).
        var mapped = fx.Snapshot.Repos.Values.Select(r => r.ReleaseTable).OfType<ComponentTable>()
            .SelectMany(t => t.Types.Keys).ToHashSet(StringComparer.Ordinal);
        var shadowing = ExternalBases.Parse(generated).SelectMany(p => p.Table.Types.Keys.Where(mapped.Contains).Select(k => $"{p.Id}: {k}")).ToList();
        Assert.True(shadowing.Count == 0, "a recorded type has the full name of a mapped type: " + string.Join(", ", shadowing));
        if (Environment.GetEnvironmentVariable("MUDMAPS_CAPTURE_GOLDEN") is { Length: > 0 } src)
        {
            File.WriteAllText(ExternalBasesPath(src), generated);
            return;
        }
        Assert.Equal(generated, ExternalBases.RawJson);
    }

    /// <summary>
    /// A2: the check fails when a mapped library's pin moves away from the recorded versions. A moved pin builds a Ready table
    /// with no problem line and records the recorded version in its pins, so it is read from <c>ExternalPinsMoved</c>.
    /// </summary>
    [LaunchFact]
    public void Every_pin_on_a_recorded_package_is_the_recorded_version()
    {
        var lines = new List<string>();
        var moved = new List<string>();
        foreach (var e in ComponentManifest.Default.Where(e => e.Kind == RepoKind.Library))
        {
            var r = fx.Snapshot.Repos[e.Repo];
            foreach (var t in new[] { r.ReleaseTable }.Where(t => t is not null))
            {
                foreach (var pkg in ExternalBases.Packages.DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
                {
                    if (!t!.Pins.TryGetValue(pkg.Id, out var v)) continue;
                    lines.Add($"{e.Repo} {t.Version}: pins {pkg.Id} {v}; recorded {string.Join(", ", ExternalBases.Versions(pkg.Id).Select(x => x.Version))}");
                }
                moved.AddRange(MovedExternalPins(e.Repo, t!));
            }
        }
        foreach (var l in lines) output.WriteLine(l);
        Write("external-pins.txt", lines);
        Assert.NotEmpty(lines);
        Assert.True(moved.Count == 0, "a pin moved off the recorded versions; re-generate external-bases.json:\n" + string.Join('\n', moved));
    }

    /// <summary>The moved pins of one table as check lines: what the table says, not what its problem text says.</summary>
    internal static List<string> MovedExternalPins(string repo, ComponentTable table) =>
        table.ExternalPinsMoved.Select(m => $"{repo} {table.Version}: pins {m.Package} {m.Pin}; recorded {m.Recorded}").ToList();
}
