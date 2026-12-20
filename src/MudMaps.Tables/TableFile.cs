using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MudMaps.Server.Components;

/// <summary>
/// The TableFile contract (merrick:02394 section 2, sentinel:02395 F2 to F8): one file per repository
/// (<c>&lt;org&gt;.&lt;repo&gt;.api.json</c>: its NuGet release check; its branch slot is always null and a file with one is
/// refused, Ray 2026-11-29), one per release version
/// (<c>&lt;org&gt;.&lt;repo&gt;@&lt;version&gt;.api.json</c>) and <c>index.json</c>, written last. This is the one writer and the one
/// reader: the generator's one-shot commands write through it, and the server's loader and the generator itself (an
/// extension reading core's table, G8 (i)) read through it.
/// <para>A reader treats every file as untrusted: names are computed from the manifest (never taken from a file), the
/// size is checked before the parse, the JSON is strict (depth 32, no unknown or duplicate member, no polymorphism),
/// every string is one clean line under the cap, counts are capped, and a file's repository, version and commit must be
/// the ones expected. A file that fails is refused as a whole.</para>
/// </summary>
public static class TableFile
{
    /// <summary>The contract version. A reader accepts only this one.</summary>
    public const int Schema = 1;

    public const string IndexName = "index.json";
    public const long MaxIndexBytes = 1024 * 1024;
    /// <summary>One table file: the largest written for the configured libraries is 3,414,285 bytes (sentinel:02400 M2).</summary>
    public const long MaxTableBytes = 8 * 1024 * 1024;

    /// <summary>The total size the generator lets the table directory reach (G11); a write past it is refused and the old file stays.</summary>
    public const long MaxDirectoryBytes = 256L * 1024 * 1024;

    /// <summary>What one load reads in total, every file counted once (sentinel:02400 M2): no more than the directory may hold.</summary>
    public const long MaxLoadBytes = MaxDirectoryBytes;

    /// <summary>Every string in a file: one clean line of at most this many characters (F5).</summary>
    public const int MaxString = 4096;
    public const int MaxTypes = 20_000;
    public const int MaxComponents = 5_000;
    public const int MaxMembers = 2_000;
    public const int MaxChain = 64;
    public const int MaxList = 20_000;
    public const int MaxIndexEntries = 2_000;
    public const int MaxDependencies = 64;
    public const int MaxTags = 1_000;

    internal static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = 32,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        NumberHandling = JsonNumberHandling.Strict,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        WriteIndented = false,
    };

    // ---------------- Names (computed, never read from a file) ----------------

    /// <summary><c>MudBlazor/MudBlazor</c> to <c>MudBlazor.MudBlazor.api.json</c>.</summary>
    public static string RepoFileName(string repo) => repo.Replace('/', '.') + ".api.json";

    /// <summary>
    /// <c>MudBlazor/MudBlazor</c> at <c>9.14.0</c> to <c>MudBlazor.MudBlazor@9.14.0.api.json</c>; null for a version that is not
    /// a plain stable NuGet version (sentinel:02407 N-6: the rule applies before a version goes into a file name).
    /// </summary>
    public static string? VersionFileName(string repo, string tag) =>
        NuGetVersion.IsStable(tag) && TableFileIo.PlainName(tag) ? repo.Replace('/', '.') + "@" + tag + ".api.json" : null;

    /// <summary>The repository and tag a version file name stands for, when it is one computed from <paramref name="manifest"/>.</summary>
    public static (ManifestEntry Entry, string Tag)? ParseVersionFileName(IReadOnlyList<ManifestEntry> manifest, string name)
    {
        foreach (var e in manifest)
        {
            var prefix = e.Repo.Replace('/', '.') + "@";
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(".api.json", StringComparison.Ordinal)) continue;
            var tag = name[prefix.Length..^".api.json".Length];
            if (VersionFileName(e.Repo, tag) == name) return (e, tag);
        }
        return null;
    }

    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>
    /// Where the generator keeps the bytes an index lists for <paramref name="name"/> once a table run has replaced that file
    /// and until the next index is in place (merrick:02402 item 5, codebringer:02401 High 3): <c>&lt;name&gt;.&lt;sha256&gt;</c>, a
    /// name computed from a computed file name and the index's own checked hash, never from a file's content.
    /// </summary>
    public static string RetainedName(string name, string sha256) =>
        IsSha256(sha256) ? name + "." + sha256 : throw new TableFileIo.RefusedException("index entry hash");

    /// <summary>The computed file name a retained copy stands for, or null when <paramref name="name"/> is not one.</summary>
    public static string? RetainedOf(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot > 0 && IsSha256(name[(dot + 1)..]) && name[..dot].EndsWith(".api.json", StringComparison.Ordinal) ? name[..dot] : null;
    }

    internal static bool IsSha256(string s) => s.Length == 64 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    // ---------------- Index ----------------

    /// <summary>
    /// One file an index lists: its name, hash and size, and when the generator last read its repository's files back whole
    /// (codebringer:02404 section 4). A fresh entry has its index's time; an entry carried forward from the previous index,
    /// because a file of its repository did not read back, keeps the time it had, so the server ages that repository from
    /// it, warm or cold, and a new index never makes a carried repository fresh. Never later than its index's time.
    /// </summary>
    public sealed record IndexEntry(string Name, string Sha256, long Bytes, DateTimeOffset ListedAt);

    public sealed record Index(int Schema, string Build, long Sequence, DateTimeOffset GeneratedAt, IReadOnlyList<IndexEntry> Files);

    public static byte[] WriteIndex(Index index)
    {
        var dto = new IndexDto
        {
            Schema = index.Schema,
            Build = index.Build,
            Sequence = index.Sequence,
            GeneratedAt = index.GeneratedAt,
            Files = index.Files.Select(f => new IndexEntryDto { Name = f.Name, Sha256 = f.Sha256, Bytes = f.Bytes, ListedAt = f.ListedAt }).ToList(),
        };
        return JsonSerializer.SerializeToUtf8Bytes(dto, Json);
    }

    /// <summary>
    /// Reads an index (F4, F5): schema, build identity, a positive sequence, entries with plain names, sha256 hashes, sizes in
    /// range and a listing time no later than the index's own. An index without an entry's listing time (the shape before
    /// merrick:02405) is refused as not valid. <paramref name="expectedBuild"/> is this build's identity except in the
    /// preflight's legacy mode (<c>--check-tables --legacy-identity</c>), which checks a rollback image's flat set.
    /// </summary>
    public static Index ReadIndex(byte[] bytes, string? expectedBuild = null)
    {
        var dto = Parse<IndexDto>(bytes);
        if (dto.Schema != Schema) throw new TableFileIo.RefusedException("schema");
        if (!TableFileIo.SameBuild(dto.Build, expectedBuild ?? TableFileIo.BuildIdentity)) throw new TableFileIo.RefusedException("build identity");
        if (dto.Sequence <= 0) throw new TableFileIo.RefusedException("sequence");
        Count(dto.Files, MaxIndexEntries);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in dto.Files)
        {
            if (!TableFileIo.PlainName(f.Name) || f.Name == IndexName || !seen.Add(f.Name)) throw new TableFileIo.RefusedException("index entry name");
            if (!IsSha256(f.Sha256)) throw new TableFileIo.RefusedException("index entry hash");
            // A size over the table cap refuses that file at its read (F3), not the index as a whole (F7).
            if (f.Bytes < 0) throw new TableFileIo.RefusedException("index entry size");
            if (f.ListedAt > dto.GeneratedAt) throw new TableFileIo.RefusedException("index entry time");
        }
        return new Index(dto.Schema, dto.Build, dto.Sequence, dto.GeneratedAt, dto.Files.Select(f => new IndexEntry(f.Name, f.Sha256, f.Bytes, f.ListedAt)).ToList());
    }

    // ---------------- Writing a repository's or a version's file ----------------

    /// <summary>The repository file: the release check record, from <paramref name="s"/>. The branch slot is always null.</summary>
    public static byte[] WriteRepo(TableStore s, ManifestEntry e, TableResolver resolver)
    {
        var dto = new RepoFileDto
        {
            Schema = Schema,
            Build = TableFileIo.RequireBuildIdentity(),
            Kind = "repo",
            Repo = e.Repo,
            Branch = null,
            Release = new ReleaseRecordDto
            {
                Info = s.Releases.TryGetValue(e.Repo, out var info) ? new ReleaseInfoDto
                {
                    Kind = info.Kind.ToString(),
                    Tag = info.Tag,
                    Commit = info.Commit,
                    Tags = [],
                    NewerStableTag = null,
                } : null,
                CheckedAt = s.ReleaseChecks.TryGetValue(e.Repo, out var c) && c.At != default ? c.At : null,
                Failures = s.ReleaseChecks.TryGetValue(e.Repo, out var c2) ? c2.Failures : 0,
                Problem = s.ReleaseChecks.TryGetValue(e.Repo, out var c3) ? c3.Problem : null,
                LastRelease = s.LastRelease.TryGetValue(e.Repo, out var last)
                    ? new SlotRefDto { Version = last.Version, Commit = last.Commit }
                    : null,
            },
        };
        return JsonSerializer.SerializeToUtf8Bytes(dto, Json);
    }

    /// <summary>The file of one release version of <paramref name="e"/>: its table, problem, dependency key, retry record and pins.</summary>
    public static byte[] WriteVersion(TableStore s, ManifestEntry e, string tag, TableResolver resolver)
    {
        var key = (e.Repo, tag);
        var dto = new VersionFileDto
        {
            Schema = Schema,
            Build = TableFileIo.RequireBuildIdentity(),
            Kind = "version",
            Repo = e.Repo,
            Version = tag,
            Slot = new SlotDto
            {
                Table = s.Versions.TryGetValue(key, out var t) ? WriteTable(t, resolver) : null,
                Problem = s.VersionProblems.GetValueOrDefault(key),
                DepKey = s.VersionDeps.GetValueOrDefault(key),
                InputsOutdated = s.VersionInputsOutdated.Contains(key),
                Attempt = null,
                Pins = s.VersionPins.TryGetValue(key, out var p)
                    ? new PinsDto { Commit = p.Commit, Pins = p.Pins.Select(kv => new PairDto { Key = kv.Key, Value = kv.Value }).ToList() }
                    : null,
            },
        };
        return JsonSerializer.SerializeToUtf8Bytes(dto, Json);
    }

    /// <summary>Whether <paramref name="s"/> holds anything for this release version (otherwise there is no file to write).</summary>
    public static bool HasVersion(TableStore s, string repo, string tag)
    {
        var key = (repo, tag);
        return s.Versions.ContainsKey(key) || s.VersionProblems.ContainsKey(key) || s.VersionDeps.ContainsKey(key)
               || s.VersionInputsOutdated.Contains(key) || s.VersionPins.ContainsKey(key);
    }

    /// <summary>
    /// Where the tables a table refers to live, by object: the release version files of the store
    /// and the recorded external bases. A type, link or dependency that is in none of them cannot be written.
    /// </summary>
    public sealed class TableResolver(TableStore s)
    {
        public DepDto Ref(ComponentTable t)
        {
            foreach (var p in ExternalBases.Packages)
            {
                if (ReferenceEquals(p.Table, t)) return new DepDto { External = p.Id, Repo = null, Version = null, Commit = t.Commit, BuildId = t.BuildId };
            }
            if (s.Versions.TryGetValue((t.Repo, t.Version), out var v) && ReferenceEquals(v, t))
                return new DepDto { External = null, Repo = t.Repo, Version = t.Version, Commit = t.Commit, BuildId = t.BuildId };
            // A table kept only as a repository's last release: its slot name is its source and version.
            if (s.LastRelease.TryGetValue(t.Repo, out var l) && ReferenceEquals(l, t))
                return new DepDto { External = null, Repo = t.Repo, Version = t.Version, Commit = t.Commit, BuildId = t.BuildId };
            throw new InvalidOperationException("table file: a referenced table is in no slot");
        }
    }

    private static TableDto WriteTable(ComponentTable t, TableResolver resolver)
    {
        var dto = BuildTableDto(t, resolver);
        // The writer never writes a name the reader would refuse (sentinel:02400 M5): the same check as the reader's.
        CheckShapes(dto);
        return dto;
    }

    private static TableDto BuildTableDto(ComponentTable t, TableResolver resolver)
    {
        // Every table a type of this one's components or names can come from: this one (-1), then the closure of its
        // dependencies, each once, in a fixed order.
        var sources = new List<ComponentTable>();
        void Walk(ComponentTable x)
        {
            foreach (var d in x.Dependencies)
            {
                if (sources.Any(s => ReferenceEquals(s, d))) continue;
                sources.Add(d);
                Walk(d);
            }
        }
        Walk(t);
        var keys = new Dictionary<TypeRecord, (int Source, string Key)>(ReferenceEqualityComparer.Instance);
        void Index(ComponentTable x, int source)
        {
            foreach (var (k, type) in x.Types) keys.TryAdd(type, (source, k));
        }
        Index(t, -1);
        for (var i = 0; i < sources.Count; i++) Index(sources[i], i);
        TypeRefDto Ref(TypeRecord type) => keys.TryGetValue(type, out var r)
            ? new TypeRefDto { Source = r.Source, Key = r.Key }
            : throw new InvalidOperationException("table file: a type is in no table this one can see");

        LinkDto Link(ChainLink l) => new()
        {
            Type = Ref(l.Type),
            Display = l.Display,
            Substitution = l.Substitution.Select(kv => new PairDto { Key = kv.Key, Value = kv.Value }).ToList(),
            Repo = l.Repo,
            Version = l.Version,
            ProseAllowed = l.ProseAllowed,
        };

        return new TableDto
        {
            Repo = t.Repo,
            Source = t.Source.ToString(),
            Version = t.Version,
            Branch = null,
            Commit = t.Commit,
            State = t.State.ToString(),
            License = t.License.ToString(),
            DetectedLicense = t.DetectedLicense,
            TargetFramework = t.TargetFramework,
            BuiltAt = t.BuiltAt,
            BuildId = t.BuildId,
            ParseTimeTicks = t.ParseTime.Ticks,
            FilesRead = t.FilesRead,
            Sources = sources.Select(resolver.Ref).ToList(),
            Dependencies = t.Dependencies.Select(d => sources.FindIndex(s => ReferenceEquals(s, d))).ToList(),
            Types = t.Types.Select(kv => new KeyedTypeDto { Key = kv.Key, Type = WriteType(kv.Value) }).ToList(),
            Components = t.Components.Select(kv =>
            {
                var c = kv.Value;
                var links = new List<ChainLink>(c.Chain);
                foreach (var p in c.Parameters)
                {
                    if (!links.Any(l => ReferenceEquals(l, p.DeclaredBy))) links.Add(p.DeclaredBy);
                }
                return new ComponentDto
                {
                    Key = kv.Key,
                    Name = c.Name,
                    ChainEnd = c.ChainEnd,
                    ChainLength = c.Chain.Count,
                    Links = links.Select(Link).ToList(),
                    Parameters = c.Parameters.Select(p =>
                    {
                        var li = links.FindIndex(l => ReferenceEquals(l, p.DeclaredBy));
                        var pi = p.DeclaredBy.Type.Properties.ToList().FindIndex(x => ReferenceEquals(x, p.Property));
                        return new ParamDto { Link = li, Property = pi, Inline = pi < 0 ? WriteProperty(p.Property) : null, Type = p.Type };
                    }).ToList(),
                };
            }).ToList(),
            Failures = t.Failures.Select(f => new PairDto { Key = f.File, Value = f.Reason }).ToList(),
            Pins = t.Pins.Select(kv => new PairDto { Key = kv.Key, Value = kv.Value }).ToList(),
            Unresolved = t.Unresolved.Select(u => new UnresolvedDto { Type = Ref(u.Type), MissingBase = u.MissingBase }).ToList(),
            Shadowed = t.Shadowed.Select(Ref).ToList(),
            ExternalPinNonComponents = t.ExternalPinNonComponents.Select(Ref).ToList(),
            ExternalPinsMoved = t.ExternalPinsMoved.Select(m => new MovedPinDto { Package = m.Package, Pin = m.Pin, Recorded = m.Recorded }).ToList(),
            Problems = [.. t.Problems],
        };
    }

    private static TypeDto WriteType(TypeRecord t) => new()
    {
        Name = t.Name,
        Namespace = t.Namespace,
        TypeParams = t.TypeParams.Select(p => new PairDto { Key = p.Name, Value = p.Constraint }).ToList(),
        BaseType = t.BaseType,
        Kind = t.Kind,
        IsPublic = t.IsPublic,
        IsAbstract = t.IsAbstract,
        IsStatic = t.IsStatic,
        Obsolete = t.Obsolete is { } o ? new ObsoleteDto { Message = o.Message } : null,
        Doc = t.Doc,
        Properties = t.Properties.Select(WriteProperty).ToList(),
        Methods = t.Methods.Select(m => new MethodDto
        {
            Name = m.Name,
            Signature = m.Signature,
            IsStatic = m.IsStatic,
            Obsolete = m.Obsolete is { } mo ? new ObsoleteDto { Message = mo.Message } : null,
            Doc = m.Doc,
        }).ToList(),
        EnumMembers = [.. t.EnumMembers],
        Project = t.Project,
        File = t.File,
        Container = t.Container,
        Scopes = t.Scopes.Select(sc => new ScopeDto
        {
            Level = sc.Level,
            Imports = [.. sc.Imports],
            Aliases = [.. sc.Aliases],
            AliasTargets = sc.AliasTargets.Select(kv => new PairDto { Key = kv.Key, Value = kv.Value }).ToList(),
        }).ToList(),
    };

    private static PropertyDto WriteProperty(PropertyRecord p) => new()
    {
        Name = p.Name,
        Type = p.Type,
        Default = p.Default,
        IsParameter = p.IsParameter,
        IsCascading = p.IsCascading,
        CaptureUnmatched = p.CaptureUnmatched,
        EditorRequired = p.EditorRequired,
        IsPublic = p.IsPublic,
        IsStatic = p.IsStatic,
        Obsolete = p.Obsolete is { } o ? new ObsoleteDto { Message = o.Message } : null,
        Doc = p.Doc,
        Framework = p.Framework,
    };

    // ---------------- Reading ----------------

    /// <summary>A slot file as read and checked: its parsed form, kept until every file is read so tables can be linked.</summary>
    public sealed class Loaded
    {
        internal RepoFileDto? Repo { get; init; }
        internal VersionFileDto? Version { get; init; }
        public required ManifestEntry Entry { get; init; }
        public string? Tag { get; init; }
    }

    private static T Parse<T>(byte[] bytes) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new TableFileIo.RefusedException("empty");
        }
        catch (JsonException)
        {
            throw new TableFileIo.RefusedException("not valid");
        }
        catch (NotSupportedException)
        {
            throw new TableFileIo.RefusedException("not valid");
        }
        catch (InvalidOperationException)
        {
            throw new TableFileIo.RefusedException("not valid");
        }
    }

    /// <summary>Reads and checks the repository file of <paramref name="e"/> (F5, F6): schema, build, kind, repository and every value.</summary>
    public static Loaded ReadRepo(byte[] bytes, ManifestEntry e, string? expectedBuild = null)
    {
        var dto = Parse<RepoFileDto>(bytes);
        Header(dto.Schema, dto.Build, dto.Kind, "repo", dto.Repo, e.Repo, expectedBuild);
        // There are no branch tables (Ray 2026-11-29): the writer never writes a branch slot, and a file with one is refused
        // (sentinel:02407 section 4, F6).
        if (dto.Branch is not null) throw new TableFileIo.RefusedException("branch slot");
        // The writer always writes every repository's release record: a file without it is not one it wrote (codebringer:02401 section 5).
        if (dto.Release is null) throw new TableFileIo.RefusedException("release record missing");
        if (dto.Release is { } r)
        {
            Text(r.Problem);
            if (r.Failures is < 0 or > 100_000) throw new TableFileIo.RefusedException("count");
            if (r.LastRelease is { } l && (!NuGetVersion.IsStable(l.Version) || UpstreamText.Sha(l.Commit) != l.Commit))
                throw new TableFileIo.RefusedException("last release");
            if (r.Info is { } i)
            {
                if (!Enum.TryParse<ReleaseKind>(i.Kind, out var kind) || !Enum.IsDefined(kind) || i.Kind != kind.ToString()) throw new TableFileIo.RefusedException("release kind");
                // A release names a stable NuGet version and its commit (N-6, N-5); no release names neither. Tags and a newer tag
                // are GitHub notions the writer no longer writes.
                var shaped = kind == ReleaseKind.Release
                    ? NuGetVersion.IsStable(i.Tag) && i.Commit is not null && UpstreamText.Sha(i.Commit) == i.Commit
                    : i.Tag is null && i.Commit is null;
                if (!shaped || i.NewerStableTag is not null || i.Tags.Count != 0) throw new TableFileIo.RefusedException("release info");
                if (e.Kind != RepoKind.Library && kind == ReleaseKind.Release) throw new TableFileIo.RefusedException("release info");
            }
        }
        return new Loaded { Repo = dto, Entry = e };
    }

    /// <summary>Reads and checks the file of <paramref name="e"/> at <paramref name="tag"/> (F5, F6).</summary>
    public static Loaded ReadVersion(byte[] bytes, ManifestEntry e, string tag, string? expectedBuild = null)
    {
        var dto = Parse<VersionFileDto>(bytes);
        Header(dto.Schema, dto.Build, dto.Kind, "version", dto.Repo, e.Repo, expectedBuild);
        if (dto.Version != tag || !NuGetVersion.IsStable(tag)) throw new TableFileIo.RefusedException("version");
        if (e.Kind != RepoKind.Library) throw new TableFileIo.RefusedException("version of a repository with no library");
        CheckSlot(dto.Slot, e.Repo, TableSource.Release, tag, allowPins: true);
        return new Loaded { Version = dto, Entry = e, Tag = tag };
    }

    private static void Header(int schema, string build, string kind, string wantKind, string repo, string wantRepo, string? expectedBuild)
    {
        if (schema != Schema) throw new TableFileIo.RefusedException("schema");
        if (!TableFileIo.SameBuild(build, expectedBuild ?? TableFileIo.BuildIdentity)) throw new TableFileIo.RefusedException("build identity");
        if (kind != wantKind) throw new TableFileIo.RefusedException("kind");
        if (repo != wantRepo) throw new TableFileIo.RefusedException("repository");
    }

    private static void CheckSlot(SlotDto s, string repo, TableSource source, string version, bool allowPins)
    {
        Text(s.Problem);
        Text(s.DepKey, 64 * 1024);
        // The retry back-off left with the hourly cycle: the writer never writes an attempt record.
        if (s.Attempt is not null) throw new TableFileIo.RefusedException("attempt");
        if (s.Pins is { } p)
        {
            if (!allowPins || UpstreamText.Sha(p.Commit) != p.Commit) throw new TableFileIo.RefusedException("pins");
            Count(p.Pins, MaxList);
            Pairs(p.Pins);
            // A package named twice (in any case) or with no version refuses this file alone, here, rather than the whole
            // load when the pins are linked (sentinel:02400 M4).
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in p.Pins)
            {
                if (kv.Value is null || !keys.Add(kv.Key)) throw new TableFileIo.RefusedException("pins");
            }
        }
        if (s.Table is { } t)
        {
            if (t.Repo != repo || t.Source != source.ToString() || t.Version != version) throw new TableFileIo.RefusedException("table identity");
            CheckTable(t);
            // The raw pins of this commit, when the slot carries them: the markers are exactly what they give.
            if (s.Pins is { } raw && raw.Commit == t.Commit) CheckMovedAgainstRawPins(t, raw.Pins);
        }
    }

    private static void CheckTable(TableDto t)
    {
        if (UpstreamText.Sha(t.Commit) != t.Commit) throw new TableFileIo.RefusedException("commit");
        if (t.Branch is not null) throw new TableFileIo.RefusedException("branch");
        Text(t.DetectedLicense);
        Text(t.TargetFramework);
        if (!Enum.TryParse<TableState>(t.State, out var st) || st.ToString() != t.State) throw new TableFileIo.RefusedException("state");
        if (!Enum.TryParse<LicenseState>(t.License, out var ls) || ls.ToString() != t.License) throw new TableFileIo.RefusedException("licence");
        if (t.BuildId < 0 || t.ParseTimeTicks < 0 || t.FilesRead is < 0 or > 10_000_000) throw new TableFileIo.RefusedException("count");
        Count(t.Sources, MaxDependencies);
        Count(t.Dependencies, MaxDependencies);
        foreach (var s in t.Sources)
        {
            if (s.External is { } x)
            {
                if (s.Repo is not null || s.Version is not null || ExternalBases.Find(x) is null) throw new TableFileIo.RefusedException("dependency");
            }
            else if (s.Repo is null || !NuGetVersion.IsStable(s.Version))
            {
                throw new TableFileIo.RefusedException("dependency");
            }
            if (UpstreamText.Sha(s.Commit) != s.Commit || s.BuildId < 0) throw new TableFileIo.RefusedException("dependency");
            Text(s.Repo);
        }
        if (t.Dependencies.Any(d => d < 0 || d >= t.Sources.Count) || t.Dependencies.Distinct().Count() != t.Dependencies.Count)
            throw new TableFileIo.RefusedException("dependency");
        CheckMovedPins(t);
        Count(t.Types, MaxTypes);
        Count(t.Components, MaxComponents);
        Count(t.Failures, MaxList);
        Count(t.Pins, MaxDependencies);
        Count(t.Unresolved, MaxList);
        Count(t.Shadowed, MaxList);
        Count(t.ExternalPinNonComponents, MaxList);
        Count(t.Problems, MaxList);
        foreach (var kt in t.Types)
        {
            Text(kt.Key);
            CheckType(kt.Type);
        }
        foreach (var c in t.Components)
        {
            Text(c.Key);
            Text(c.Name);
            Text(c.ChainEnd);
            Count(c.Links, MaxChain * 2);
            Count(c.Parameters, MaxMembers * 4);
            if (c.ChainLength < 1 || c.ChainLength > c.Links.Count || c.ChainLength > MaxChain) throw new TableFileIo.RefusedException("chain");
            foreach (var l in c.Links)
            {
                Ref(l.Type, t.Sources.Count);
                // A link of a recorded package says that package's repository and version: what its type reference points to.
                if (l.Type.Source >= 0 && t.Sources[l.Type.Source] is { External: { } package } source
                    && (ExternalBases.Find(package, source.Commit) is not { } recordedPackage || l.Repo != recordedPackage.Repo || l.Version != recordedPackage.Version))
                    throw new TableFileIo.RefusedException("link provenance");
                Text(l.Display);
                Text(l.Repo);
                Text(l.Version);
                Count(l.Substitution, MaxMembers);
                Pairs(l.Substitution);
            }
            foreach (var p in c.Parameters)
            {
                if (p.Link < 0 || p.Link >= c.Links.Count || p.Property < -1 || p.Property >= MaxMembers || p.Property < 0 == p.Inline is null)
                    throw new TableFileIo.RefusedException("parameter");
                if (p.Inline is { } pd) CheckProperty(pd);
                Text(p.Type);
            }
        }
        Pairs(t.Failures);
        Pairs(t.Pins);
        foreach (var u in t.Unresolved)
        {
            Ref(u.Type, t.Sources.Count);
            Text(u.MissingBase);
        }
        foreach (var s in t.Shadowed) Ref(s, t.Sources.Count);
        foreach (var s in t.ExternalPinNonComponents) Ref(s, t.Sources.Count);
        foreach (var p in t.Problems) Text(p);
        CheckShapes(t);
    }

    /// <summary>
    /// A moved external pin is a fact the data file can be checked against: its package is recorded, its Recorded is a recorded
    /// version of that package, its Pin is clean text of at most 40 characters (what the generator writes: <see cref="ExternalPins.MarkerPin"/>), and the table has the
    /// External source for that package at that version's commit. The count is the dependency cap.
    /// </summary>
    private static void CheckMovedPins(TableDto t)
    {
        Count(t.ExternalPinsMoved, MaxDependencies);
        // One marker for a package: the raw pins name it once.
        if (t.ExternalPinsMoved.Select(m => m.Package.ToLowerInvariant()).Distinct().Count() != t.ExternalPinsMoved.Count)
            throw new TableFileIo.RefusedException("moved pin");
        foreach (var m in t.ExternalPinsMoved)
        {
            var recorded = ExternalBases.Packages.FirstOrDefault(p => p.Id == m.Package && p.Version == m.Recorded)
                ?? throw new TableFileIo.RefusedException("moved pin");
            if (UpstreamText.Clean(m.Pin, 40) != m.Pin) throw new TableFileIo.RefusedException("moved pin");
            if (!t.Sources.Any(s => s.External == recorded.Id && s.Commit == recorded.Commit)) throw new TableFileIo.RefusedException("moved pin");
        }
    }

    /// <summary>
    /// When the slot carries the raw pins of the table's commit, the markers of the packages it pins itself are exactly the set
    /// the generator derives from them: for each raw pin on a recorded package that does not name a recorded version exactly,
    /// one marker with the pin as <see cref="ExternalPins.MarkerPin"/> shows it and the version <see cref="ExternalBases.Resolve(string, string)"/>
    /// gives. No marker for an exact pin, none missing, none repeated. Every raw pin on a recorded package, exact or moved, has
    /// the table it resolved as a <b>direct</b> dependency (an entry of Dependencies, not only a source). A marker for a package
    /// the table does not pin is one it took from a dependency: only linking, which has that dependency, can decide it
    /// (<see cref="ExternalPins.Effective"/>). A slot without raw pins (or with those of another commit) cannot be compared;
    /// <see cref="CheckMovedPins"/> still holds for it.
    /// </summary>
    private static void CheckMovedAgainstRawPins(TableDto t, List<PairDto> raw)
    {
        var recorded = raw.Where(kv => kv.Value is not null)
            .Select(kv => (Spec: kv.Value!, Resolved: ExternalBases.Resolve(kv.Key, kv.Value!)))
            .Where(x => x.Resolved is not null)
            .Select(x => (x.Spec, Package: x.Resolved!.Value.Package, x.Resolved.Value.Exact))
            .ToList();
        var expected = recorded.Where(x => !x.Exact).Select(x => (x.Package.Id, ExternalPins.MarkerPin(x.Package.Id, x.Spec), x.Package.Version)).Order().ToList();
        var own = recorded.Select(x => x.Package.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actual = t.ExternalPinsMoved.Where(m => own.Contains(m.Package)).Select(m => (m.Package, m.Pin, m.Recorded)).Order().ToList();
        if (!expected.SequenceEqual(actual)) throw new TableFileIo.RefusedException("moved pin");
        foreach (var x in recorded)
        {
            if (!t.Dependencies.Any(i => t.Sources[i].External == x.Package.Id && t.Sources[i].Commit == x.Package.Commit))
                throw new TableFileIo.RefusedException("moved pin");
        }
    }

    /// <summary>
    /// The names a table holds have the shapes the source readers emit (M5): component key and name, type name and
    /// namespace, property and method names (inline parameters included). The writer and the reader call this one check.
    /// </summary>
    private static void CheckShapes(TableDto t)
    {
        static void Shape(bool ok)
        {
            if (!ok) throw new TableFileIo.RefusedException("identifier shape");
        }
        foreach (var kt in t.Types)
        {
            Shape(IdentifierShape.Name(kt.Type.Name) && IdentifierShape.Namespace(kt.Type.Namespace));
            foreach (var p in kt.Type.Properties) Shape(IdentifierShape.Name(p.Name));
            foreach (var m in kt.Type.Methods) Shape(IdentifierShape.Name(m.Name));
        }
        foreach (var c in t.Components)
        {
            Shape(IdentifierShape.ComponentKey(c.Key) && IdentifierShape.Name(c.Name));
            foreach (var p in c.Parameters)
            {
                if (p.Inline is { } pd) Shape(IdentifierShape.Name(pd.Name));
            }
        }
    }

    private static void CheckType(TypeDto t)
    {
        foreach (var s in new[] { t.Name, t.Namespace, t.BaseType, t.Kind, t.Doc, t.Project, t.File, t.Container, t.Obsolete?.Message }) Text(s);
        if (t.Kind is not ("class" or "interface" or "enum" or "struct" or "record")) throw new TableFileIo.RefusedException("type kind");
        Count(t.TypeParams, MaxMembers);
        Count(t.Properties, MaxMembers);
        Count(t.Methods, MaxMembers);
        Count(t.EnumMembers, MaxMembers);
        Count(t.Scopes, MaxMembers);
        Pairs(t.TypeParams);
        foreach (var p in t.Properties) CheckProperty(p);
        foreach (var m in t.Methods)
        {
            foreach (var s in new[] { m.Name, m.Signature, m.Doc, m.Obsolete?.Message }) Text(s);
        }
        foreach (var e in t.EnumMembers) Text(e);
        foreach (var sc in t.Scopes)
        {
            Text(sc.Level);
            Count(sc.Imports, MaxMembers);
            Count(sc.Aliases, MaxMembers);
            Count(sc.AliasTargets, MaxMembers);
            foreach (var i in sc.Imports) Text(i);
            foreach (var a in sc.Aliases) Text(a);
            Pairs(sc.AliasTargets);
        }
    }

    private static void CheckProperty(PropertyDto p)
    {
        foreach (var s in new[] { p.Name, p.Type, p.Default, p.Doc, p.Framework, p.Obsolete?.Message }) Text(s);
    }

    private static void Ref(TypeRefDto r, int sources)
    {
        if (r.Source < -1 || r.Source >= sources) throw new TableFileIo.RefusedException("type reference");
        Text(r.Key);
    }

    private static void Pairs(IEnumerable<PairDto> pairs)
    {
        foreach (var p in pairs)
        {
            Text(p.Key);
            Text(p.Value);
        }
    }

    /// <summary>
    /// A list within its cap and with no null element: the serializer's nullable annotations do not reach a collection's
    /// elements, so a <c>null</c> in a list would otherwise reach a reader as a null object (sentinel:02400 R2).
    /// </summary>
    private static void Count<T>(IReadOnlyCollection<T> list, int max)
    {
        if (list.Count > max) throw new TableFileIo.RefusedException("over a count cap");
        foreach (var x in list)
        {
            if (x is null) throw new TableFileIo.RefusedException("null in a list");
        }
    }

    /// <summary>A string from a file must be what <see cref="UpstreamText.Clean"/> keeps: one clean line under the cap, no token (F5).</summary>
    private static void Text(string? s, int cap = MaxString)
    {
        // Empty is a value the model uses (the global namespace, a top-level type's container, a file-level using scope).
        if (string.IsNullOrEmpty(s)) return;
        if (s.Length > cap || UpstreamText.Clean(s, cap) != s) throw new TableFileIo.RefusedException("text");
    }

    // ---------------- From checked files to tables ----------------

    /// <summary>
    /// Builds a <see cref="TableStore"/> from checked files: every table linked to the tables it was built on, which must be
    /// among the same files (or a recorded external base) at the same commit. A file whose tables cannot be linked is
    /// left out, and so is every file that depends on it; <paramref name="refused"/> collects them.
    /// </summary>
    public static TableStore Link(IReadOnlyList<Loaded> files, ICollection<(ManifestEntry Entry, string? Tag)> refused, CancellationToken ct = default)
    {
        var s = new TableStore();
        var bySlot = new Dictionary<(string Repo, string Version), (Loaded File, TableDto Dto)>();
        foreach (var f in files)
        {
            if (f.Version?.Slot.Table is { } vt) bySlot[(f.Entry.Repo, f.Tag!)] = (f, vt);
        }
        var built = new Dictionary<(string, string), ComponentTable?>();
        var inProgress = new HashSet<(string, string)>();
        var bad = new HashSet<Loaded>();

        ComponentTable? Table((string Repo, string Version) slot, int depth)
        {
            // A load past its time limit stops here, between tables (sentinel:02400 M1).
            ct.ThrowIfCancellationRequested();
            if (built.TryGetValue(slot, out var done)) return done;
            if (!bySlot.TryGetValue(slot, out var src) || depth > 8 || !inProgress.Add(slot)) return null;
            ComponentTable? result = null;
            try
            {
                result = Build(src.Dto, d => d.External is { } x
                    ? ExternalBases.Find(x, d.Commit)?.Table is { } et && et.BuildId == d.BuildId ? et : null
                    : Dependency(d, depth),
                    src.File.Version?.Slot.Pins is { } rawPins && rawPins.Commit == src.Dto.Commit ? rawPins.Pins : null);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Any failure building one table refuses that file (and its dependents) only (sentinel:02400 R2).
                result = null;
            }
            inProgress.Remove(slot);
            built[slot] = result;
            if (result is null) bad.Add(src.File);
            return result;
        }

        // A dependency is the very table a file was built against: the table of its slot at the commit and in the build it
        // recorded (codebringer:02401 High 1). Another build of that commit, in that slot or any other, has its own type
        // and property objects, so it never stands in: the file is refused and its repository keeps what it had (F7)
        // until the generator builds it again against the dependency's current table.
        ComponentTable? Dependency(DepDto d, int depth) =>
            Table((d.Repo!, d.Version!), depth + 1) is { } dep && dep.Commit == d.Commit && dep.BuildId == d.BuildId ? dep : null;

        foreach (var slot in bySlot.Keys.ToList()) Table(slot, 0);

        foreach (var f in files)
        {
            if (bad.Contains(f))
            {
                refused.Add((f.Entry, f.Tag));
                continue;
            }
            if (f.Repo is { } r)
            {
                var repo = f.Entry.Repo;
                if (r.Release is { } rel)
                {
                    if (rel.Info is { } i)
                    {
                        s.Releases[repo] = new ReleaseInfo(repo, Enum.Parse<ReleaseKind>(i.Kind), i.Tag, i.Commit);
                    }
                    if (rel.CheckedAt is not null || rel.Failures != 0 || rel.Problem is not null)
                        s.ReleaseChecks[repo] = (rel.CheckedAt ?? default, rel.Failures, rel.Problem);
                }
            }
            else if (f.Version is { } v)
            {
                var key = (f.Entry.Repo, f.Tag!);
                if (v.Slot.Table is not null && built[key] is { } vt) s.Versions[key] = vt;
                if (v.Slot.Problem is { } vp) s.VersionProblems[key] = vp;
                ReadSlotState(v.Slot, x => s.VersionDeps[key] = x, () => s.VersionInputsOutdated.Add(key));
                if (v.Slot.Pins is { } p)
                {
                    var pins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in p.Pins)
                    {
                        if (kv.Value is null || !pins.TryAdd(kv.Key, kv.Value)) throw new TableFileIo.RefusedException("pins");
                    }
                    s.VersionPins[key] = (p.Commit, pins);
                }
            }
        }
        // The last release table per repository, by its slot and commit: a slot that no longer holds that commit drops it.
        foreach (var f in files.Where(f => f.Repo?.Release?.LastRelease is not null && !bad.Contains(f)))
        {
            var l = f.Repo!.Release!.LastRelease!;
            var t = s.Versions.GetValueOrDefault((f.Entry.Repo, l.Version));
            if (t is not null && t.Commit == l.Commit) s.LastRelease[f.Entry.Repo] = t;
        }
        return s;
    }

    private static void ReadSlotState(SlotDto slot, Action<string> deps, Action outdated)
    {
        if (slot.DepKey is { } k) deps(k);
        if (slot.InputsOutdated) outdated();
    }

    private static ComponentTable Build(TableDto t, Func<DepDto, ComponentTable?> dependency, List<PairDto>? rawPins)
    {
        var sources = t.Sources.Select(d => dependency(d) ?? throw new TableFileIo.RefusedException("dependency not loaded")).ToList();
        // The markers are what the shared function gives from the raw pins and the tables this one was built on: its own pins
        // decide, else the dependency its universe took the package from (ExternalPins); a stored set that differs is refused.
        var stored = t.ExternalPinsMoved.Select(m => new MovedPin(m.Package, m.Pin, m.Recorded)).ToList();
        var effective = ExternalPins.Effective(t.Repo, rawPins?.ToDictionary(kv => kv.Key, kv => kv.Value!, StringComparer.OrdinalIgnoreCase),
                t.Dependencies.Select(i => sources[i]).ToList(), stored)
            ?? throw new TableFileIo.RefusedException("moved pin");
        if (!effective.Select(m => (m.Package, m.Pin, m.Recorded)).Order().SequenceEqual(stored.Select(m => (m.Package, m.Pin, m.Recorded)).Order()))
            throw new TableFileIo.RefusedException("moved pin");
        // A chain link of a recorded package is bound through this table's universe (ExternalPins.Walk, the binder's own walk):
        // it points to the table that universe holds for the package, not to another recorded version this table only has as a
        // source. Its repository and version are the source's (Check); which source it may be is decided here.
        var held = ExternalPins.Walk(t.Repo, t.Dependencies.Select(i => sources[i]).ToList(), out _);
        foreach (var c in t.Components)
        {
            foreach (var l in c.Links)
            {
                if (l.Type.Source < 0 || t.Sources[l.Type.Source].External is not { } package) continue;
                if (!held.Any(h => ReferenceEquals(h.Table, sources[l.Type.Source]) && string.Equals(ExternalPins.PackageOf(h.Table), package, StringComparison.OrdinalIgnoreCase)))
                    throw new TableFileIo.RefusedException("link provenance");
            }
        }
        var types = new Dictionary<string, TypeRecord>(StringComparer.Ordinal);
        foreach (var kt in t.Types)
        {
            if (!types.TryAdd(kt.Key, ReadType(kt.Type))) throw new TableFileIo.RefusedException("type key");
        }
        TypeRecord Type(TypeRefDto r) => r.Source == -1
            ? types.GetValueOrDefault(r.Key) ?? throw new TableFileIo.RefusedException("type reference")
            : sources[r.Source].Types.GetValueOrDefault(r.Key) ?? throw new TableFileIo.RefusedException("type reference");
        var components = new Dictionary<string, ComponentRecord>(StringComparer.Ordinal);
        foreach (var c in t.Components)
        {
            var links = c.Links.Select(l => new ChainLink(Type(l.Type), l.Display, Map(l.Substitution, StringComparer.Ordinal), l.Repo, l.Version, l.ProseAllowed)).ToList();
            var parameters = c.Parameters.Select(p =>
            {
                var link = links[p.Link];
                var prop = p.Inline is { } inline ? ReadProperty(inline)
                    : p.Property < link.Type.Properties.Count ? link.Type.Properties[p.Property] : throw new TableFileIo.RefusedException("parameter");
                return new ResolvedParameter(prop, p.Type, link);
            }).ToList();
            if (!components.TryAdd(c.Key, new ComponentRecord(c.Name, links.Take(c.ChainLength).ToList(), c.ChainEnd, parameters)))
                throw new TableFileIo.RefusedException("component key");
        }
        var pins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in t.Pins)
        {
            if (kv.Value is null || !pins.TryAdd(kv.Key, kv.Value)) throw new TableFileIo.RefusedException("pins");
        }
        var table = new ComponentTable
        {
            Repo = t.Repo,
            Source = Enum.Parse<TableSource>(t.Source),
            Version = t.Version,
            Commit = t.Commit,
            State = Enum.Parse<TableState>(t.State),
            License = Enum.Parse<LicenseState>(t.License),
            DetectedLicense = t.DetectedLicense,
            Types = types,
            Components = components,
            Failures = t.Failures.Select(f => new FileFailure(f.Key, f.Value ?? throw new TableFileIo.RefusedException("failure"))).ToList(),
            Pins = pins,
            TargetFramework = t.TargetFramework,
            Unresolved = t.Unresolved.Select(u => new UnresolvedType(Type(u.Type), u.MissingBase)).ToList(),
            Shadowed = t.Shadowed.Select(Type).ToList(),
            ExternalPinNonComponents = t.ExternalPinNonComponents.Select(Type).ToList(),
            ExternalPinsMoved = stored,
            Problems = [.. t.Problems],
            BuiltAt = t.BuiltAt,
            BuildId = t.BuildId,
            ParseTime = TimeSpan.FromTicks(t.ParseTimeTicks),
            FilesRead = t.FilesRead,
        };
        table.SetDependencies(t.Dependencies.Select(i => sources[i]).ToList());
        return table;
    }

    private static Dictionary<string, string> Map(List<PairDto> pairs, StringComparer comparer)
    {
        var d = new Dictionary<string, string>(comparer);
        foreach (var p in pairs)
        {
            if (p.Value is null || !d.TryAdd(p.Key, p.Value)) throw new TableFileIo.RefusedException("map");
        }
        return d;
    }

    private static TypeRecord ReadType(TypeDto t) => new(
        t.Name,
        t.Namespace,
        t.TypeParams.Select(p => new TypeParam(p.Key, p.Value)).ToList(),
        t.BaseType,
        t.Kind,
        t.IsPublic,
        t.IsAbstract,
        t.IsStatic,
        t.Obsolete is { } o ? new ObsoleteInfo(o.Message) : null,
        t.Doc,
        t.Properties.Select(ReadProperty).ToList(),
        t.Methods.Select(m => new MethodRecord(m.Name, m.Signature, m.IsStatic, m.Obsolete is { } mo ? new ObsoleteInfo(mo.Message) : null, m.Doc)).ToList(),
        [.. t.EnumMembers],
        t.Project,
        t.File)
    {
        Container = t.Container,
        Scopes = t.Scopes.Select(sc => new UsingScope(sc.Level, [.. sc.Imports], [.. sc.Aliases]) { AliasTargets = Map(sc.AliasTargets, StringComparer.Ordinal) }).ToList(),
    };

    private static PropertyRecord ReadProperty(PropertyDto p) =>
        new(p.Name, p.Type, p.Default, p.IsParameter, p.IsCascading, p.CaptureUnmatched, p.EditorRequired, p.IsPublic, p.IsStatic,
            p.Obsolete is { } o ? new ObsoleteInfo(o.Message) : null, p.Doc) { Framework = p.Framework };

    // ---------------- The JSON shapes (no polymorphism: every member is a fixed type) ----------------

#pragma warning disable CS8618
    internal sealed class IndexDto
    {
        public required int Schema { get; init; }
        public required string Build { get; init; }
        public required long Sequence { get; init; }
        public required DateTimeOffset GeneratedAt { get; init; }
        public required List<IndexEntryDto> Files { get; init; }
    }

    internal sealed class IndexEntryDto
    {
        public required string Name { get; init; }
        public required string Sha256 { get; init; }
        public required long Bytes { get; init; }
        public required DateTimeOffset ListedAt { get; init; }
    }

    internal sealed class RepoFileDto
    {
        public required int Schema { get; init; }
        public required string Build { get; init; }
        public required string Kind { get; init; }
        public required string Repo { get; init; }
        public required SlotDto? Branch { get; init; }
        public required ReleaseRecordDto? Release { get; init; }
    }

    internal sealed class VersionFileDto
    {
        public required int Schema { get; init; }
        public required string Build { get; init; }
        public required string Kind { get; init; }
        public required string Repo { get; init; }
        public required string Version { get; init; }
        public required SlotDto Slot { get; init; }
    }

    internal sealed class SlotDto
    {
        public required TableDto? Table { get; init; }
        public required string? Problem { get; init; }
        public required string? DepKey { get; init; }
        public required bool InputsOutdated { get; init; }
        public required AttemptDto? Attempt { get; init; }
        public required PinsDto? Pins { get; init; }
    }

    internal sealed class AttemptDto
    {
        public required string Key { get; init; }
        public required int Count { get; init; }
        public required DateTimeOffset NextAt { get; init; }
    }

    internal sealed class PinsDto
    {
        public required string Commit { get; init; }
        public required List<PairDto> Pins { get; init; }
    }

    internal sealed class ReleaseRecordDto
    {
        public required ReleaseInfoDto? Info { get; init; }
        public required DateTimeOffset? CheckedAt { get; init; }
        public required int Failures { get; init; }
        public required string? Problem { get; init; }
        public required SlotRefDto? LastRelease { get; init; }
    }

    internal sealed class ReleaseInfoDto
    {
        public required string Kind { get; init; }
        public required string? Tag { get; init; }
        public required string? Commit { get; init; }
        public required List<TagDto> Tags { get; init; }
        public required string? NewerStableTag { get; init; }
    }

    internal sealed class TagDto
    {
        public required string Name { get; init; }
        public required string Commit { get; init; }
    }

    internal sealed class SlotRefDto
    {
        public required string Version { get; init; }
        public required string Commit { get; init; }
    }

    public sealed class DepDto
    {
        public required string? External { get; init; }
        public required string? Repo { get; init; }
        public required string? Version { get; init; }
        public required string Commit { get; init; }
        public required long BuildId { get; init; }
    }

    internal sealed class TableDto
    {
        public required string Repo { get; init; }
        public required string Source { get; init; }
        public required string Version { get; init; }
        public required string? Branch { get; init; }
        public required string Commit { get; init; }
        public required string State { get; init; }
        public required string License { get; init; }
        public required string? DetectedLicense { get; init; }
        public required string? TargetFramework { get; init; }
        public required DateTimeOffset BuiltAt { get; init; }
        public required long BuildId { get; init; }
        public required long ParseTimeTicks { get; init; }
        public required int FilesRead { get; init; }
        public required List<DepDto> Sources { get; init; }
        public required List<int> Dependencies { get; init; }
        public required List<KeyedTypeDto> Types { get; init; }
        public required List<ComponentDto> Components { get; init; }
        public required List<PairDto> Failures { get; init; }
        public required List<PairDto> Pins { get; init; }
        public required List<UnresolvedDto> Unresolved { get; init; }
        public required List<TypeRefDto> Shadowed { get; init; }
        public required List<TypeRefDto> ExternalPinNonComponents { get; init; }
        public required List<MovedPinDto> ExternalPinsMoved { get; init; }
        public required List<string> Problems { get; init; }
    }

    public sealed class MovedPinDto
    {
        public required string Package { get; init; }
        public required string Pin { get; init; }
        public required string Recorded { get; init; }
    }

    internal sealed class KeyedTypeDto
    {
        public required string Key { get; init; }
        public required TypeDto Type { get; init; }
    }

    internal sealed class TypeDto
    {
        public required string Name { get; init; }
        public required string Namespace { get; init; }
        public required List<PairDto> TypeParams { get; init; }
        public required string? BaseType { get; init; }
        public required string Kind { get; init; }
        public required bool IsPublic { get; init; }
        public required bool IsAbstract { get; init; }
        public required bool IsStatic { get; init; }
        public required ObsoleteDto? Obsolete { get; init; }
        public required string? Doc { get; init; }
        public required List<PropertyDto> Properties { get; init; }
        public required List<MethodDto> Methods { get; init; }
        public required List<string> EnumMembers { get; init; }
        public required string Project { get; init; }
        public required string File { get; init; }
        public required string Container { get; init; }
        public required List<ScopeDto> Scopes { get; init; }
    }

    internal sealed class ObsoleteDto
    {
        public required string? Message { get; init; }
    }

    internal sealed class PropertyDto
    {
        public required string Name { get; init; }
        public required string Type { get; init; }
        public required string? Default { get; init; }
        public required bool IsParameter { get; init; }
        public required bool IsCascading { get; init; }
        public required bool CaptureUnmatched { get; init; }
        public required bool EditorRequired { get; init; }
        public required bool IsPublic { get; init; }
        public required bool IsStatic { get; init; }
        public required ObsoleteDto? Obsolete { get; init; }
        public required string? Doc { get; init; }
        public required string? Framework { get; init; }
    }

    internal sealed class MethodDto
    {
        public required string Name { get; init; }
        public required string Signature { get; init; }
        public required bool IsStatic { get; init; }
        public required ObsoleteDto? Obsolete { get; init; }
        public required string? Doc { get; init; }
    }

    internal sealed class ScopeDto
    {
        public required string Level { get; init; }
        public required List<string> Imports { get; init; }
        public required List<string> Aliases { get; init; }
        public required List<PairDto> AliasTargets { get; init; }
    }

    internal sealed class ComponentDto
    {
        public required string Key { get; init; }
        public required string Name { get; init; }
        public required string ChainEnd { get; init; }
        public required int ChainLength { get; init; }
        public required List<LinkDto> Links { get; init; }
        public required List<ParamDto> Parameters { get; init; }
    }

    internal sealed class LinkDto
    {
        public required TypeRefDto Type { get; init; }
        public required string Display { get; init; }
        public required List<PairDto> Substitution { get; init; }
        public required string Repo { get; init; }
        public required string Version { get; init; }
        public required bool ProseAllowed { get; init; }
    }

    internal sealed class ParamDto
    {
        public required int Link { get; init; }
        public required int Property { get; init; }
        public required PropertyDto? Inline { get; init; }
        public required string Type { get; init; }
    }

    internal sealed class TypeRefDto
    {
        public required int Source { get; init; }
        public required string Key { get; init; }
    }

    internal sealed class UnresolvedDto
    {
        public required TypeRefDto Type { get; init; }
        public required string MissingBase { get; init; }
    }

    internal sealed class PairDto
    {
        public required string Key { get; init; }
        public required string? Value { get; init; }
    }
#pragma warning restore CS8618
}
