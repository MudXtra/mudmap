using System.Text.Json;

namespace MudMaps.Server.Components;

/// <summary>
/// A frozen NuGet map: per package id, its repository and its versions with the listed flag and nuspec commit, read
/// instead of api.nuget.org. For tests only (sentinel:02407 N-9): the generator selects it only through
/// <see cref="TableGenCommand.NuGetSourceForTests"/>, which no source under src assigns; no argument or setting names a
/// map. Every value is validated as if it came from NuGet: versions by <see cref="NuGetVersion.IsStable"/>, commits as 40
/// lowercase hex, repositories against the manifest.
/// </summary>
public sealed class NuGetMap : INuGetSource
{
    private sealed record Version(string Name, bool Listed, string? Commit);

    private sealed record Package(string? Repository, List<Version> Versions);

    private readonly Dictionary<string, Package> _packages = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Calls made, by kind, so a test can show what a run asked for.</summary>
    public List<string> Calls { get; } = [];

    public static NuGetMap Load(string path)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists || fi.Length > 4 * 1024 * 1024) throw new InvalidOperationException("NuGet map not readable");
        return Parse(File.ReadAllBytes(path));
    }

    public static NuGetMap Parse(byte[] json)
    {
        var map = new NuGetMap();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        if (!doc.RootElement.TryGetProperty("packages", out var ps) || ps.ValueKind != JsonValueKind.Object) return map;
        foreach (var p in ps.EnumerateObject())
        {
            if (!ManifestIds.IsValid(p.Name)) continue;
            var versions = new List<Version>();
            if (p.Value.TryGetProperty("versions", out var vs) && vs.ValueKind == JsonValueKind.Array)
            {
                foreach (var v in vs.EnumerateArray())
                {
                    if (Str(v, "version") is not { } name) continue;
                    var listed = !(v.TryGetProperty("listed", out var l) && l.ValueKind == JsonValueKind.False);
                    versions.Add(new Version(name, listed, Str(v, "commit")));
                }
            }
            map._packages[p.Name] = new Package(Str(p.Value, "repository"), versions);
        }
        return map;
    }

    /// <summary>Adds or replaces a package, for tests that build a map in code.</summary>
    public NuGetMap With(string id, string repository, params (string Version, string? Commit, bool Listed)[] versions)
    {
        _packages[id] = new Package(repository, versions.Select(v => new Version(v.Version, v.Listed, v.Commit)).ToList());
        return this;
    }

    private Package Find(string id) =>
        _packages.TryGetValue(id, out var p) ? p : throw new NuGetCheckException(NuGetReasons.NotInMap);

    public Task<IReadOnlyList<string>> StableVersionsAsync(string id, CancellationToken ct)
    {
        Calls.Add($"versions {id}");
        IReadOnlyList<string> list = Find(id).Versions.Select(v => v.Name).Where(NuGetVersion.IsStable).Distinct(StringComparer.Ordinal)
            .Order(Comparer<string>.Create(NuGetVersion.Compare)).ToList();
        return Task.FromResult(list);
    }

    public Task<bool> ListedAsync(string id, string version, CancellationToken ct)
    {
        Calls.Add($"listed {id} {version}");
        return Task.FromResult(Find(id).Versions.FirstOrDefault(v => v.Name == version) is { Listed: true });
    }

    public Task<string> CommitAsync(string id, string version, string repo, CancellationToken ct)
    {
        Calls.Add($"commit {id} {version}");
        var p = Find(id);
        if (p.Versions.FirstOrDefault(v => v.Name == version) is not { } v) throw new NuGetCheckException(NuGetReasons.NotInMap);
        if (p.Repository is null || !string.Equals(p.Repository, repo, StringComparison.OrdinalIgnoreCase)) throw new NuGetCheckException(NuGetReasons.OtherRepository);
        if (v.Commit is null || UpstreamText.Sha(v.Commit) != v.Commit) throw new NuGetCheckException(NuGetReasons.NoCommit);
        return Task.FromResult(v.Commit);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
