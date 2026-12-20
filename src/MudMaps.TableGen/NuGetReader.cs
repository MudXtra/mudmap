using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Xml;

namespace MudMaps.Server.Components;

/// <summary>
/// Where the generator learns a library's latest stable release and the commit each release names (Ray 2026-11-29:
/// tables only from the latest release on NuGet). The deployed generator uses <see cref="NuGetReader"/>; tests use a
/// frozen <see cref="NuGetMap"/>, selectable only through a test hook (sentinel:02407 N-9).
/// </summary>
public interface INuGetSource
{
    /// <summary>
    /// The stable versions the flat-container index lists for <paramref name="id"/>, oldest first, each passing
    /// <see cref="NuGetVersion.IsStable"/>; any other listed string is skipped. Empty when NuGet does not know the id.
    /// </summary>
    Task<IReadOnlyList<string>> StableVersionsAsync(string id, CancellationToken ct);

    /// <summary>Whether the registration leaf of <paramref name="id"/> at <paramref name="version"/> says <c>listed: true</c>.</summary>
    Task<bool> ListedAsync(string id, string version, CancellationToken ct);

    /// <summary>The source commit the package's nuspec names, checked against <paramref name="repo"/> (N-3 to N-5).</summary>
    Task<string> CommitAsync(string id, string version, string repo, CancellationToken ct);
}

/// <summary>The fixed reasons a NuGet check fails with (STRINGS.md section 6). No NuGet or nuspec text is ever one.</summary>
public static class NuGetReasons
{
    public const string NoAnswer = "NuGet did not answer";
    public const string Unexpected = "unexpected answer from NuGet";
    public const string NoCommit = "the package names no source commit";
    public const string OtherRepository = "the package names another repository";
    public const string Off = "NuGet checks are off";
    public const string NotInMap = "not in the NuGet map";
}

/// <summary>A NuGet check that could not finish, with a fixed reason (<see cref="NuGetReasons"/>).</summary>
public sealed class NuGetCheckException(string reason) : Exception(reason);

/// <summary>
/// The NuGet reader (sentinel:02407 N-1 to N-6). One pinned client for <c>https://api.nuget.org/</c>: redirects off, no
/// cookies, no automatic decompression, no auth handler and no token, default certificate validation, one deadline per
/// request. Base paths are fixed constants, never read from the service index. Every body is read through a capped
/// stream before it is parsed; JSON with <c>MaxDepth</c> 32 and duplicate keys refused, reading only the fields used; the
/// nuspec with an <see cref="XmlReader"/> that prohibits DTDs and resolves nothing. A 3xx, 403, 429 or any other status
/// but 200 (and 404 on the index) is a failed check for that library, never retried here.
/// </summary>
public sealed class NuGetReader(HttpClient http) : INuGetSource
{
    /// <summary>The named client: its own handler with no auth, distinct from codeload's.</summary>
    public const string ClientName = "nuget";

    public static readonly Uri NuGetBase = new("https://api.nuget.org/");

    public const string FlatContainer = "v3-flatcontainer/";
    public const string Registration = "v3/registration5-gz-semver2/";

    public const int MaxIndexBytes = 1024 * 1024;
    public const int MaxLeafBytes = 256 * 1024;
    public const int MaxNuspecBytes = 256 * 1024;
    public const int MaxVersions = 2_000;

    /// <summary>The deadline for one request, headers and body together.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    private static readonly JsonDocumentOptions Json = new() { MaxDepth = 32, AllowDuplicateProperties = false };

    private readonly Dictionary<string, IReadOnlyList<string>> _versions = new(StringComparer.OrdinalIgnoreCase);
    private int _requests;

    /// <summary>Requests made, for the call count in the log.</summary>
    public int Requests => _requests;

    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ActivityHeadersPropagator = DistributedContextPropagator.CreateNoOutputPropagator(),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    public static void Configure(HttpClient c, Uri baseAddress)
    {
        c.BaseAddress = baseAddress;
        c.Timeout = Timeout.InfiniteTimeSpan; // each request sets its own deadline
        c.DefaultRequestHeaders.UserAgent.ParseAdd("MudMaps/1.0");
    }

    /// <summary>An id as the manifest writes it (N-7), lowercased for URLs only.</summary>
    private static string UrlId(string id) =>
        ManifestIds.IsValid(id) ? id.ToLowerInvariant() : throw new NuGetCheckException(NuGetReasons.Unexpected);

    private static string UrlVersion(string v) => NuGetVersion.IsStable(v) ? v : throw new NuGetCheckException(NuGetReasons.Unexpected);

    public async Task<IReadOnlyList<string>> StableVersionsAsync(string id, CancellationToken ct)
    {
        if (_versions.TryGetValue(id, out var cached)) return cached;
        var body = await GetAsync($"{FlatContainer}{UrlId(id)}/index.json", MaxIndexBytes, allowNotFound: true, gzip: false, ct);
        IReadOnlyList<string> result = body is null ? [] : ReadIndex(body);
        _versions[id] = result;
        return result;
    }

    /// <summary>The stable versions of a flat-container index body, oldest first (N-2, N-6).</summary>
    internal static IReadOnlyList<string> ReadIndex(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body, Json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("versions", out var vs)
                || vs.ValueKind != JsonValueKind.Array || vs.GetArrayLength() > MaxVersions)
                throw new NuGetCheckException(NuGetReasons.Unexpected);
            var list = new List<string>();
            foreach (var v in vs.EnumerateArray())
            {
                if (v.ValueKind != JsonValueKind.String) throw new NuGetCheckException(NuGetReasons.Unexpected);
                // Any other string (a pre-release, build metadata, a leading v, five parts) is not a stable version: skipped.
                if (v.GetString() is { } s && NuGetVersion.IsStable(s)) list.Add(s);
            }
            return list.Distinct(StringComparer.Ordinal).Order(Comparer<string>.Create(NuGetVersion.Compare)).ToList();
        }
        catch (JsonException)
        {
            throw new NuGetCheckException(NuGetReasons.Unexpected);
        }
    }

    public async Task<bool> ListedAsync(string id, string version, CancellationToken ct)
    {
        var body = await GetAsync($"{Registration}{UrlId(id)}/{UrlVersion(version)}.json", MaxLeafBytes, allowNotFound: false, gzip: true, ct)
                   ?? throw new NuGetCheckException(NuGetReasons.Unexpected);
        return ReadListed(body);
    }

    /// <summary>The <c>listed</c> field of a registration leaf; a leaf without it is listed (NuGet's own default).</summary>
    internal static bool ReadListed(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body, Json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new NuGetCheckException(NuGetReasons.Unexpected);
            if (!doc.RootElement.TryGetProperty("listed", out var l)) return true;
            return l.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new NuGetCheckException(NuGetReasons.Unexpected),
            };
        }
        catch (JsonException)
        {
            throw new NuGetCheckException(NuGetReasons.Unexpected);
        }
    }

    public async Task<string> CommitAsync(string id, string version, string repo, CancellationToken ct)
    {
        var lower = UrlId(id);
        var body = await GetAsync($"{FlatContainer}{lower}/{UrlVersion(version)}/{lower}.nuspec", MaxNuspecBytes, allowNotFound: false, gzip: false, ct)
                   ?? throw new NuGetCheckException(NuGetReasons.Unexpected);
        return ReadCommit(body, repo);
    }

    /// <summary>
    /// The commit of a nuspec's one <c>/package/metadata/repository</c> element (by local name, any namespace), when its
    /// <c>url</c> names <paramref name="repo"/> exactly (N-4) and its <c>commit</c> is 40 lowercase hex (N-5).
    /// </summary>
    internal static string ReadCommit(byte[] body, string repo)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxNuspecBytes,
            MaxCharactersFromEntities = 0,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            CloseInput = true,
        };
        string? url = null, type = null, commit = null;
        var found = 0;
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(body, writable: false), settings);
            var path = new List<string>();
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    var empty = reader.IsEmptyElement;
                    path.Add(reader.LocalName);
                    if (path is ["package", "metadata", "repository"])
                    {
                        if (++found > 1) throw new NuGetCheckException(NuGetReasons.Unexpected);
                        url = Attr(reader, "url");
                        type = Attr(reader, "type");
                        commit = Attr(reader, "commit");
                    }
                    if (empty) path.RemoveAt(path.Count - 1);
                }
                else if (reader.NodeType == XmlNodeType.EndElement && path.Count > 0)
                {
                    path.RemoveAt(path.Count - 1);
                }
            }
        }
        catch (XmlException)
        {
            throw new NuGetCheckException(NuGetReasons.Unexpected);
        }
        if (found == 0 || url is null || !NamesRepository(url, repo) || type is not null && !string.Equals(type, "git", StringComparison.OrdinalIgnoreCase))
            throw new NuGetCheckException(found == 0 ? NuGetReasons.NoCommit : NuGetReasons.OtherRepository);
        if (commit is null || UpstreamText.Sha(commit) != commit) throw new NuGetCheckException(NuGetReasons.NoCommit);
        return commit;
    }

    // An attribute by local name in no namespace; a second one of the same local name is refused.
    private static string? Attr(XmlReader reader, string name)
    {
        string? value = null;
        if (!reader.MoveToFirstAttribute()) return null;
        do
        {
            if (reader.LocalName == name && reader.NamespaceURI.Length == 0)
            {
                if (value is not null) throw new NuGetCheckException(NuGetReasons.Unexpected);
                value = reader.Value;
            }
        } while (reader.MoveToNextAttribute());
        reader.MoveToElement();
        return value;
    }

    /// <summary>
    /// N-4: <c>https://github.com/{owner}/{repo}</c> or the same with <c>.git</c>, exactly: no port, userinfo, query,
    /// fragment, percent-encoding or other path; each segment by the archive fetcher's repository-name rule; the pair equal
    /// to the manifest's repository, ignoring case (ordinal).
    /// </summary>
    internal static bool NamesRepository(string url, string repo)
    {
        const string prefix = "https://github.com/";
        if (url.Length > 512 || !url.StartsWith(prefix, StringComparison.Ordinal)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps || u.Host != "github.com" || !u.IsDefaultPort
            || u.UserInfo.Length > 0 || u.Query.Length > 0 || u.Fragment.Length > 0)
            return false;
        var rest = url[prefix.Length..];
        if (rest.EndsWith(".git", StringComparison.Ordinal)) rest = rest[..^4];
        var parts = rest.Split('/');
        if (parts.Length != 2 || parts.Any(p => !RepoSegment(p))) return false;
        return string.Equals($"{parts[0]}/{parts[1]}", repo, StringComparison.OrdinalIgnoreCase);
    }

    private static bool RepoSegment(string p) =>
        p.Length is > 0 and <= 100 && p is not ("." or "..") && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    // No credential parameter: no code path can set an Authorization header.
    private async Task<byte[]?> GetAsync(string path, int cap, bool allowNotFound, bool gzip, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RequestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            Interlocked.Increment(ref _requests);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400) throw new NuGetCheckException(NuGetReasons.Unexpected);
            if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound) return null;
            if (status != 200) throw new NuGetCheckException(NuGetReasons.NoAnswer);
            if (response.Content.Headers.ContentLength is { } len && len > cap) throw new NuGetCheckException(NuGetReasons.Unexpected);
            await using var raw = await response.Content.ReadAsStreamAsync(deadline.Token);
            var bytes = await ReadCappedAsync(raw, cap, deadline.Token);
            var encoded = response.Content.Headers.ContentEncoding;
            if (encoded.Count == 0) return bytes;
            // The registration leaf is served gzip-encoded: decompressed here, through a second cap, never by the handler.
            if (!gzip || encoded.Count != 1 || !string.Equals(encoded.First(), "gzip", StringComparison.OrdinalIgnoreCase))
                throw new NuGetCheckException(NuGetReasons.Unexpected);
            await using var unzip = new GZipStream(new MemoryStream(bytes, writable: false), CompressionMode.Decompress);
            return await ReadCappedAsync(unzip, cap, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new NuGetCheckException(NuGetReasons.NoAnswer);
        }
        catch (HttpRequestException) when (!ct.IsCancellationRequested)
        {
            throw new NuGetCheckException(NuGetReasons.NoAnswer);
        }
        catch (InvalidDataException)
        {
            throw new NuGetCheckException(NuGetReasons.Unexpected);
        }
        catch (IOException) when (!ct.IsCancellationRequested)
        {
            throw new NuGetCheckException(NuGetReasons.NoAnswer);
        }
    }

    /// <summary>Reads at most <paramref name="cap"/> bytes; one byte more refuses the body (N-2).</summary>
    internal static async Task<byte[]> ReadCappedAsync(Stream s, int cap, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int n;
        while ((n = await s.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > cap) throw new NuGetCheckException(NuGetReasons.Unexpected);
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }
}

/// <summary>
/// A library's latest release on NuGet (design 02406 section 1): the newest stable version of its primary package that
/// the registration says is listed, and the commit its nuspec names. An unlisted version is skipped, not failed.
/// </summary>
public static class NuGetRelease
{
    /// <summary>(version, commit), or null when the package has no listed stable version on NuGet.</summary>
    public static async Task<(string Version, string Commit)?> LatestAsync(INuGetSource source, string id, string repo, CancellationToken ct)
    {
        var versions = await source.StableVersionsAsync(id, ct);
        foreach (var v in versions.Reverse())
        {
            if (!await source.ListedAsync(id, v, ct)) continue;
            return (v, await source.CommitAsync(id, v, repo, ct));
        }
        return null;
    }

    /// <summary>
    /// The stable version of <paramref name="id"/> a fresh restore picks for <paramref name="spec"/>, and the commit its
    /// nuspec names; null when no stable version satisfies it. As a restore does: a floating spec (<c>9.14.*</c>, <c>*</c>)
    /// takes the highest version it matches; any other spec takes the lowest version it allows, a bare version
    /// (<c>9.12.0</c>) meaning "at least" that version, so it is 9.12.0 when NuGet has it and otherwise the next higher one
    /// (a restore warns NU1603 and uses it). The listing status is not consulted: a restore reads the same flat-container
    /// index, unlisted versions included.
    /// </summary>
    public static async Task<(string Version, string Commit)?> PinnedAsync(INuGetSource source, string id, string spec, string repo, CancellationToken ct)
    {
        var versions = await source.StableVersionsAsync(id, ct);
        var floating = SemVersion.IsFloating(spec);
        var range = SemVersion.IsBare(spec) ? $"[{spec.Trim()},)" : spec;
        foreach (var v in floating ? versions.Reverse() : versions)
        {
            if (SemVersion.Parse(v) is not { } sv || !sv.Satisfies(range)) continue;
            return (v, await source.CommitAsync(id, v, repo, ct));
        }
        return null;
    }
}
