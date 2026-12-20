using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MudMaps.Server.Components;

/// <summary>
/// The lookup index (design: phase 2 lookup door): <c>index.json</c> written last, and one symbol shard plus one usage
/// shard per repository, each named by the repository and its content hash. The server opens only the index and the
/// names it lists. A shard that fails its hash or its size cap is refused as a whole.
/// </summary>
public static class LookupShard
{
    public const int Schema = 1;
    public const string IndexName = "index.json";
    public const string LockName = ".lookup.lock";

    /// <summary>A declaration line stored in the shard, and a source line returned to a caller.</summary>
    public const int MaxLineChars = 200;

    /// <summary>A name with more hits than this keeps the count and the first this many.</summary>
    public const int MaxHitsStored = 10_000;

    public const int MaxSitesStored = 64;
    public const int MaxSymbols = 200_000;
    public const int MaxUnread = 20_000;
    public const int MaxRepos = 64;
    public const long MaxIndexBytes = 1024 * 1024;
    public const long MaxShardBytes = 256L * 1024 * 1024;
    public const long MaxDirectoryBytes = 2L * 1024 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new()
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

    public static string Id(string repo, string ns, string containing, string name, int arity) =>
        string.Join('|', repo, ns, containing, name, arity.ToString(CultureInfo.InvariantCulture));

    public sealed record Site(string File, int Line, string Declaration);

    public sealed record Symbol(
        string Kind,
        string Name,
        int Arity,
        string ContainingType,
        string Namespace,
        string Accessibility,
        IReadOnlyList<Site> Sites,
        IReadOnlyList<string> Bases,
        string? Parent,
        string? ParentWritten,
        IReadOnlyList<string> Interfaces)
    {
        public string Key => Id(RepoOrEmpty, Namespace, ContainingType, Name, Arity);

        /// <summary>Set by the loader. Not stored in the shard, because the shard is already per repository.</summary>
        [JsonIgnore]
        public string Repo { get; init; } = "";

        private string RepoOrEmpty => Repo;
    }

    public sealed record Hit(string File, int Line, string Text);

    public sealed record Posting(int Count, IReadOnlyList<Hit> Hits);

    public sealed record RepoSlice(
        string Repo,
        string Commit,
        DateTimeOffset BuiltAt,
        bool Available,
        string? Failure,
        IReadOnlyList<Symbol> Symbols,
        IReadOnlyDictionary<string, Posting> Postings,
        IReadOnlyList<string> Unread);

    public sealed class LookupIndex
    {
        public static LookupIndex Empty { get; } = new([]);

        public LookupIndex(IReadOnlyList<RepoSlice> repos) => Repos = repos;

        private LookupIndex(IReadOnlyList<RepoSlice> repos, string indexSha256, IReadOnlyDictionary<string, IndexRepo> loadedFrom, bool complete)
            : this(repos)
        {
            IndexSha256 = indexSha256;
            _loadedFrom = loadedFrom;
            Complete = complete;
        }

        private readonly IReadOnlyDictionary<string, IndexRepo>? _loadedFrom;

        public IReadOnlyList<RepoSlice> Repos { get; }

        /// <summary>The sha256 of the <c>index.json</c> bytes this index was loaded from; null for one not loaded from a folder.</summary>
        public string? IndexSha256 { get; }

        /// <summary>Every repository in <see cref="IndexSha256"/> was read from the shards that index names.</summary>
        public bool Complete { get; }

        public RepoSlice? Find(string repo) => Repos.FirstOrDefault(r => r.Repo == repo);

        /// <summary>The integrity pass's read buffer: shards are streamed through sha256 in pieces of this size, never whole.</summary>
        public const int IntegrityBufferBytes = 1024 * 1024;

        /// <summary>
        /// The integrity pass (F5, design r2 §12.5): streams every shard this index's data was read from through sha256 and
        /// compares the length and digest with the index entry. Size and mtime are not consulted. It accepts nothing and
        /// changes nothing; the caller counts and logs. A read that fails is an error, not a mismatch. An index not loaded
        /// from a folder has nothing to check. Hashes against an index on the same writable store do not authenticate a
        /// writer who can change both.
        /// </summary>
        public IntegrityResult VerifyShards(string dir) => VerifyShards(dir, TableFileIo.OpenReadNoFollow);

        internal IntegrityResult VerifyShards(string dir, Func<string, string, Stream> open)
        {
            if (_loadedFrom is null) return new IntegrityResult(0, 0, 0, []);
            var problems = new List<string>();
            int checkedCount = 0, mismatches = 0, errors = 0;
            var buffer = ArrayPool<byte>.Shared.Rent(IntegrityBufferBytes);
            try
            {
                foreach (var repo in _loadedFrom.Values.OrderBy(r => r.Repo, StringComparer.Ordinal))
                {
                    foreach (var (name, sha, bytes) in new[] { (repo.Symbol, repo.SymbolSha256, repo.SymbolBytes), (repo.Usage, repo.UsageSha256, repo.UsageBytes) })
                    {
                        checkedCount++;
                        try
                        {
                            using var stream = open(dir, name);
                            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                            long total = 0;
                            int n;
                            while ((n = stream.Read(buffer, 0, IntegrityBufferBytes)) > 0)
                            {
                                total += n;
                                if (total > bytes) break;
                                hash.AppendData(buffer, 0, n);
                            }
                            if (total != bytes || Convert.ToHexStringLower(hash.GetHashAndReset()) != sha)
                            {
                                mismatches++;
                                problems.Add(name + ": does not match the index");
                            }
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TableFileIo.RefusedException)
                        {
                            errors++;
                            problems.Add(name + ": not read (" + (e is TableFileIo.RefusedException ? e.Message : e.GetType().Name) + ")");
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            return new IntegrityResult(checkedCount, mismatches, errors, problems);
        }

        public static LookupIndex Load(string dir) => Load(dir, null);

        /// <summary>
        /// Loads <paramref name="dir"/>, reusing what <paramref name="previous"/> already holds. The same <c>index.json</c>
        /// bytes over a complete previous index return <paramref name="previous"/> itself, with no shard opened. Otherwise a
        /// repository whose shard names (content hashes), sizes and commit are unchanged keeps its previous symbols, and only
        /// the others are read. A repository whose shard is refused keeps its previous readable copy, if there is one.
        /// </summary>
        public static LookupIndex Load(string dir, LookupIndex? previous)
        {
            if (!File.Exists(Path.Combine(dir, IndexName))) return Empty;
            var bytes = TableFileIo.ReadBounded(dir, IndexName, MaxIndexBytes);
            var sha = TableFile.Sha256(bytes);
            if (previous is { Complete: true } && previous.IndexSha256 == sha) return previous;
            var index = ReadIndex(bytes);
            var slices = new List<RepoSlice>(index.Repos.Count);
            var loadedFrom = new Dictionary<string, IndexRepo>(StringComparer.Ordinal);
            var complete = true;
            foreach (var repo in index.Repos)
            {
                var prior = previous?.Find(repo.Repo) is { Available: true } p ? p : null;
                var priorFrom = prior is null ? null : previous!._loadedFrom?.GetValueOrDefault(repo.Repo);
                if (prior is not null && priorFrom is not null && SameShards(priorFrom, repo))
                {
                    slices.Add(prior with { BuiltAt = repo.BuiltAt, Failure = repo.Failure });
                    loadedFrom[repo.Repo] = repo;
                    continue;
                }
                try
                {
                    slices.Add(LoadRepo(dir, repo));
                    loadedFrom[repo.Repo] = repo;
                }
                catch (TableFileIo.RefusedException)
                {
                    complete = false;
                    if (prior is not null)
                    {
                        slices.Add(prior);
                        if (priorFrom is not null) loadedFrom[repo.Repo] = priorFrom;
                    }
                    else
                    {
                        slices.Add(new RepoSlice(repo.Repo, repo.Commit, repo.BuiltAt, false, repo.Failure, [], new Dictionary<string, Posting>(), []));
                    }
                }
            }
            return new LookupIndex(slices, sha, loadedFrom, complete);
        }

        private static bool SameShards(IndexRepo a, IndexRepo b) =>
            a.Repo == b.Repo && a.Commit == b.Commit && a.Symbol == b.Symbol && a.SymbolSha256 == b.SymbolSha256
            && a.SymbolBytes == b.SymbolBytes && a.Usage == b.Usage && a.UsageSha256 == b.UsageSha256 && a.UsageBytes == b.UsageBytes;

        private static RepoSlice LoadRepo(string dir, IndexRepo repo)
        {
            var symbols = ReadShard(dir, repo.Symbol, repo.SymbolSha256, repo.SymbolBytes, static b => ReadSymbols(b));
            var usage = ReadShard(dir, repo.Usage, repo.UsageSha256, repo.UsageBytes, static b => ReadUsage(b));
            if (symbols.Repo != repo.Repo || usage.Repo != repo.Repo || symbols.Commit != repo.Commit || usage.Commit != repo.Commit)
                throw new TableFileIo.RefusedException("shard repository");
            return new RepoSlice(repo.Repo, repo.Commit, repo.BuiltAt, true, repo.Failure, symbols.Symbols, usage.Postings, symbols.Unread);
        }
    }

    /// <summary>What one integrity pass found: shards checked, digests or lengths that differ, and reads that failed.</summary>
    public sealed record IntegrityResult(int Checked, int Mismatches, int Errors, IReadOnlyList<string> Problems);

    public sealed record IndexRepo(
        string Repo,
        string Commit,
        DateTimeOffset BuiltAt,
        string Symbol,
        string SymbolSha256,
        long SymbolBytes,
        string Usage,
        string UsageSha256,
        long UsageBytes,
        string? Failure);

    public sealed record Index(int Schema, DateTimeOffset GeneratedAt, IReadOnlyList<IndexRepo> Repos);

    public static Index? TryReadIndex(string dir)
    {
        if (!File.Exists(Path.Combine(dir, IndexName))) return null;
        return ReadIndex(TableFileIo.ReadBounded(dir, IndexName, MaxIndexBytes));
    }

    public static byte[] WriteSymbols(string repo, string commit, IReadOnlyList<string> unread, IReadOnlyList<Symbol> symbols)
    {
        var dto = new SymbolFileDto
        {
            Schema = Schema,
            Repo = repo,
            Commit = commit,
            Unread = unread.ToList(),
            Symbols = symbols.Select(s => new SymbolDto
            {
                Kind = s.Kind,
                Name = s.Name,
                Arity = s.Arity,
                ContainingType = s.ContainingType,
                Namespace = s.Namespace,
                Accessibility = s.Accessibility,
                Sites = s.Sites.Select(x => new SiteDto { File = x.File, Line = x.Line, Declaration = x.Declaration }).ToList(),
                Bases = s.Bases.ToList(),
                Parent = s.Parent,
                ParentWritten = s.ParentWritten,
                Interfaces = s.Interfaces.ToList(),
            }).ToList(),
        };
        return JsonSerializer.SerializeToUtf8Bytes(dto, Json);
    }

    public static byte[] WriteUsage(string repo, string commit, IReadOnlyDictionary<string, Posting> postings)
    {
        var dto = new UsageFileDto
        {
            Schema = Schema,
            Repo = repo,
            Commit = commit,
            Postings = postings.ToDictionary(p => p.Key, p => new PostingDto
            {
                Count = p.Value.Count,
                Hits = p.Value.Hits.Select(h => new HitDto { File = h.File, Line = h.Line, Text = h.Text }).ToList(),
            }, StringComparer.Ordinal),
        };
        return JsonSerializer.SerializeToUtf8Bytes(dto, Json);
    }

    public static byte[] WriteIndex(Index index)
    {
        var dto = new IndexDto
        {
            Schema = index.Schema,
            GeneratedAt = index.GeneratedAt,
            Repos = index.Repos.Select(r => new IndexRepoDto
            {
                Repo = r.Repo,
                Commit = r.Commit,
                BuiltAt = r.BuiltAt,
                Symbol = r.Symbol,
                SymbolSha256 = r.SymbolSha256,
                SymbolBytes = r.SymbolBytes,
                Usage = r.Usage,
                UsageSha256 = r.UsageSha256,
                UsageBytes = r.UsageBytes,
                Failure = r.Failure,
            }).ToList(),
        };
        return JsonSerializer.SerializeToUtf8Bytes(dto, Json);
    }

    /// <summary>Writes a shard under a content-hash name and returns that name. The index is a separate, later write.</summary>
    public static string WriteShard(string dir, string repo, string role, byte[] bytes)
    {
        if (bytes.LongLength > MaxShardBytes) throw new TableFileIo.RefusedException("over the size cap");
        var name = ShardName(repo, role, TableFile.Sha256(bytes));
        TableFileIo.WriteAtomic(dir, name, bytes, MaxDirectoryBytes);
        return name;
    }

    public static string ShardName(string repo, string role, string sha256)
    {
        if (role is not ("s" or "u") || !TableFile.IsSha256(sha256)) throw new TableFileIo.RefusedException("shard name");
        var name = repo.Replace('/', '.') + "." + role + "." + sha256 + ".json";
        if (!TableFileIo.PlainName(name)) throw new TableFileIo.RefusedException("shard name");
        return name;
    }

    public static void WriteIndexAtomic(string dir, Index index)
    {
        var bytes = WriteIndex(index);
        if (bytes.LongLength > MaxIndexBytes) throw new TableFileIo.RefusedException("over the size cap");
        ReadIndex(bytes);
        TableFileIo.WriteAtomic(dir, IndexName, bytes, MaxDirectoryBytes);
    }

    private static T ReadShard<T>(string dir, string name, string sha, long bytes, Func<byte[], T> read)
    {
        if (bytes < 0 || bytes > MaxShardBytes) throw new TableFileIo.RefusedException("over the size cap");
        var got = TableFileIo.ReadBounded(dir, name, MaxShardBytes);
        if (got.LongLength != bytes || TableFile.Sha256(got) != sha) throw new TableFileIo.RefusedException("shard hash");
        return read(got);
    }

    private static Index ReadIndex(byte[] bytes)
    {
        var dto = Parse<IndexDto>(bytes);
        if (dto.Schema != Schema) throw new TableFileIo.RefusedException("schema");
        if (dto.Repos.Count > MaxRepos) throw new TableFileIo.RefusedException("index repository count");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in dto.Repos)
        {
            if (!seen.Add(r.Repo) || !RepoName(r.Repo) || !IsCommit(r.Commit)) throw new TableFileIo.RefusedException("index repository");
            if (!TableFile.IsSha256(r.SymbolSha256) || !TableFile.IsSha256(r.UsageSha256)) throw new TableFileIo.RefusedException("index entry hash");
            if (r.Symbol != ShardName(r.Repo, "s", r.SymbolSha256) || r.Usage != ShardName(r.Repo, "u", r.UsageSha256))
                throw new TableFileIo.RefusedException("index entry name");
            if (!files.Add(r.Symbol) || !files.Add(r.Usage)) throw new TableFileIo.RefusedException("index entry name");
            if (r.SymbolBytes < 0 || r.UsageBytes < 0) throw new TableFileIo.RefusedException("index entry size");
            Clean(r.Failure, 200);
        }
        return new Index(dto.Schema, dto.GeneratedAt, dto.Repos.Select(r => new IndexRepo(
            r.Repo, r.Commit, r.BuiltAt, r.Symbol, r.SymbolSha256, r.SymbolBytes, r.Usage, r.UsageSha256, r.UsageBytes, r.Failure)).ToList());
    }

    private static (string Repo, string Commit, List<Symbol> Symbols, List<string> Unread) ReadSymbols(byte[] bytes)
    {
        var dto = Parse<SymbolFileDto>(bytes);
        if (dto.Schema != Schema || !RepoName(dto.Repo) || !IsCommit(dto.Commit)) throw new TableFileIo.RefusedException("symbol shard");
        if (dto.Symbols.Count > MaxSymbols || dto.Unread.Count > MaxUnread) throw new TableFileIo.RefusedException("symbol shard count");
        var symbols = new List<Symbol>(dto.Symbols.Count);
        foreach (var s in dto.Symbols)
        {
            if (s.Sites.Count is 0 or > MaxSitesStored) throw new TableFileIo.RefusedException("symbol sites");
            Clean(s.Kind, 32);
            Clean(s.Name, 200);
            Clean(s.Namespace, 512);
            Clean(s.ContainingType, 512);
            Clean(s.Accessibility, 32);
            if (s.Arity < 0 || s.Arity > 16) throw new TableFileIo.RefusedException("symbol arity");
            var sites = s.Sites.Select(x => new Site(Clean(x.File, 512)!, x.Line, Clean(x.Declaration, MaxLineChars)!)).ToList();
            if (sites.Any(x => x.Line < 1 || x.File.Contains("..", StringComparison.Ordinal))) throw new TableFileIo.RefusedException("symbol site");
            symbols.Add(new Symbol(s.Kind, s.Name, s.Arity, s.ContainingType, s.Namespace, s.Accessibility, sites,
                s.Bases.Select(b => Clean(b, 512)!).ToList(), Clean(s.Parent, 1024), Clean(s.ParentWritten, 512),
                s.Interfaces.Select(i => Clean(i, 1024)!).ToList())
            { Repo = dto.Repo });
        }
        return (dto.Repo, dto.Commit, symbols, dto.Unread.Select(u => Clean(u, 512)!).ToList());
    }

    private static (string Repo, string Commit, Dictionary<string, Posting> Postings) ReadUsage(byte[] bytes)
    {
        var dto = Parse<UsageFileDto>(bytes);
        if (dto.Schema != Schema || !RepoName(dto.Repo) || !IsCommit(dto.Commit)) throw new TableFileIo.RefusedException("usage shard");
        var postings = new Dictionary<string, Posting>(StringComparer.Ordinal);
        foreach (var (name, p) in dto.Postings)
        {
            Clean(name, 200);
            if (p.Count < p.Hits.Count || p.Hits.Count > MaxHitsStored) throw new TableFileIo.RefusedException("usage hits");
            if (!postings.TryAdd(name, new Posting(p.Count, p.Hits.Select(h => new Hit(Clean(h.File, 512)!, h.Line, Clean(h.Text, MaxLineChars)!)).ToList())))
                throw new TableFileIo.RefusedException("usage name");
        }
        return (dto.Repo, dto.Commit, postings);
    }

    private static T Parse<T>(byte[] bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new TableFileIo.RefusedException("empty");
        }
        catch (JsonException)
        {
            throw new TableFileIo.RefusedException("not valid");
        }
    }

    internal static bool RepoName(string repo)
    {
        var slash = repo.IndexOf('/');
        return slash > 0 && slash == repo.LastIndexOf('/') && slash < repo.Length - 1
            && repo.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '-' or '_');
    }

    private static bool IsCommit(string s) => s.Length == 40 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string? Clean(string? s, int max)
    {
        if (s is null) return null;
        if (s.Length > max || s.Any(char.IsControl)) throw new TableFileIo.RefusedException("string");
        return s;
    }

    private sealed class IndexDto
    {
        public int Schema { get; set; }
        public DateTimeOffset GeneratedAt { get; set; }
        public List<IndexRepoDto> Repos { get; set; } = [];
    }

    private sealed class IndexRepoDto
    {
        public string Repo { get; set; } = "";
        public string Commit { get; set; } = "";
        public DateTimeOffset BuiltAt { get; set; }
        public string Symbol { get; set; } = "";
        public string SymbolSha256 { get; set; } = "";
        public long SymbolBytes { get; set; }
        public string Usage { get; set; } = "";
        public string UsageSha256 { get; set; } = "";
        public long UsageBytes { get; set; }
        public string? Failure { get; set; }
    }

    private sealed class SymbolFileDto
    {
        public int Schema { get; set; }
        public string Repo { get; set; } = "";
        public string Commit { get; set; } = "";
        public List<string> Unread { get; set; } = [];
        public List<SymbolDto> Symbols { get; set; } = [];
    }

    private sealed class SymbolDto
    {
        public string Kind { get; set; } = "";
        public string Name { get; set; } = "";
        public int Arity { get; set; }
        public string ContainingType { get; set; } = "";
        public string Namespace { get; set; } = "";
        public string Accessibility { get; set; } = "";
        public List<SiteDto> Sites { get; set; } = [];
        public List<string> Bases { get; set; } = [];
        public string? Parent { get; set; }
        public string? ParentWritten { get; set; }
        public List<string> Interfaces { get; set; } = [];
    }

    private sealed class SiteDto
    {
        public string File { get; set; } = "";
        public int Line { get; set; }
        public string Declaration { get; set; } = "";
    }

    private sealed class UsageFileDto
    {
        public int Schema { get; set; }
        public string Repo { get; set; } = "";
        public string Commit { get; set; } = "";
        public Dictionary<string, PostingDto> Postings { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class PostingDto
    {
        public int Count { get; set; }
        public List<HitDto> Hits { get; set; } = [];
    }

    private sealed class HitDto
    {
        public string File { get; set; } = "";
        public int Line { get; set; }
        public string Text { get; set; } = "";
    }
}
