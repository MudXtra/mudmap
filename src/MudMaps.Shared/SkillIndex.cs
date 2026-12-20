using System.Text.Json;

namespace MudMaps.Shared;

/// <summary>One file under <c>references/</c> in a skill package, with the size and sha256 its bytes must have (F6).</summary>
public sealed record SkillReference(string Path, long Size, string Sha256);

/// <summary>
/// One published version of a skill package, as recorded in the repository's <c>skills/published.json</c>.
/// <see cref="References"/> is the optional <c>references</c> list, in the order the zip holds them.
/// </summary>
public sealed record SkillRelease(string Name, string Version, string Description, long Size, string Sha256)
{
    public IReadOnlyList<SkillReference> References { get; init; } = [];
}

/// <summary>
/// The build-time skill index: <c>skills/published.json</c>, embedded in this assembly when it is compiled, so the
/// Connect tabs, the agent text, the served <c>/skills/index.json</c> and the zips all read one list (design 02321
/// section 5). Nothing here reads a file, configuration or the environment at run time. A skill version is shipped
/// exactly when it is listed; the last listed version of a name is its latest.
/// </summary>
public static class SkillIndex
{
    public const string ResourceName = "MudMaps.Shared.skills.published.json";

    public static IReadOnlyList<SkillRelease> Releases { get; } = Load();

    /// <summary>The shipped skill names, in the order they are first listed.</summary>
    public static IReadOnlyList<string> Names { get; } = Releases.Select(r => r.Name).Distinct(StringComparer.Ordinal).ToList();

    public static bool Has(string name) => Names.Contains(name, StringComparer.Ordinal);

    /// <summary>The latest shipped version of <paramref name="name"/>, or null.</summary>
    public static SkillRelease? Latest(string name) => Releases.LastOrDefault(r => r.Name == name);

    private static List<SkillRelease> Load()
    {
        using var stream = typeof(SkillIndex).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("skills/published.json is not embedded");
        return Parse(stream);
    }

    /// <summary>
    /// Reads a <c>published.json</c>. Refused (F6, design r2 §13.4 item 6): a second entry for the same name and version,
    /// an entry or reference without a numeric size and a 64-character lower-case sha256, and a reference listed twice.
    /// The reference bounds and order are checked where the package is built, on the bytes.
    /// </summary>
    public static List<SkillRelease> Parse(Stream stream)
    {
        using var doc = JsonDocument.Parse(stream);
        var list = new List<SkillRelease>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in doc.RootElement.GetProperty("skills").EnumerateArray())
        {
            var name = e.GetProperty("name").GetString()!;
            var version = e.GetProperty("version").GetString()!;
            if (!seen.Add(name + "@" + version)) throw new InvalidDataException($"published.json lists {name} {version} twice");
            var references = new List<SkillReference>();
            if (e.TryGetProperty("references", out var refs))
            {
                var paths = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in refs.EnumerateArray())
                {
                    var path = r.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : throw new InvalidDataException($"{name} {version}: a reference without a path");
                    if (!paths.Add(path)) throw new InvalidDataException($"{name} {version}: {path} is listed twice");
                    references.Add(new SkillReference(path, Size(r, $"{name} {version} {path}"), Digest(r, $"{name} {version} {path}")));
                }
            }
            list.Add(new SkillRelease(name, version, e.GetProperty("description").GetString()!, Size(e, $"{name} {version}"), Digest(e, $"{name} {version}"))
            {
                References = references,
            });
        }
        return list;
    }

    private static long Size(JsonElement e, string what) =>
        e.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) && n >= 0
            ? n : throw new InvalidDataException($"{what}: no size");

    private static string Digest(JsonElement e, string what) =>
        e.TryGetProperty("sha256", out var s) && s.ValueKind == JsonValueKind.String && s.GetString() is { Length: 64 } d
        && d.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
            ? d : throw new InvalidDataException($"{what}: no sha256");
}
