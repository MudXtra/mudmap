using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;

namespace MudMaps.Server.Components;

/// <summary>Caps on one release archive (design 1.6, sentinel:02314 F3).</summary>
public sealed record ArchiveLimits
{
    /// <summary>Design 1.6 said 64 MiB; measured 2026-11-26, fgilde/MudBlazor.Extensions 9.13.1 is 94,825,006 bytes
    /// compressed (192,665,600 uncompressed), so 64 MiB would reject a real release. 128 MiB covers every archive
    /// the manifest resolves to; the cap still rejects a wrong or bloated download.</summary>
    public long MaxCompressedBytes { get; init; } = 128L * 1024 * 1024;
    public long MaxUncompressedBytes { get; init; } = 256L * 1024 * 1024;
    public int MaxEntries { get; init; } = 20_000;
    public int MaxFileBytes { get; init; } = 2 * 1024 * 1024;
    public int MaxHeaderBytes { get; init; } = 64 * 1024;
    public long MaxKeptBytes { get; init; } = 64L * 1024 * 1024;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(180);
    public long MinBytesPerSecond { get; init; } = 16 * 1024;
    public TimeSpan ThroughputGrace { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>A release archive held in memory: the kept files of one commit, never written to disk (Q6).</summary>
public sealed record Archive(string Commit, IReadOnlyList<SourceFile> Files, IReadOnlyList<FileFailure> Failures, long CompressedBytes, int Entries);

/// <summary>An archive refused, with a fixed reason. The reason never carries upstream text.</summary>
public sealed class ArchiveRejectedException(string reason) : Exception(reason);

/// <summary>
/// Fetches a repository's source archive by commit sha from codeload (sentinel:02314 F3): no token, no redirects,
/// HTTPS with default certificate validation; streamed through gzip and a tar reader that enforces every cap before it
/// allocates, reads only regular files under the manifest's paths, and checks the archive's commit against the sha it
/// asked for. Nothing is written to disk, so no entry path can reach the file system; unsafe paths are still refused.
/// </summary>
public sealed class ArchiveFetcher(HttpClient http, ArchiveLimits limits)
{
    /// <summary>The named client: its own handler with no auth, distinct from the GitHub API client (F8).</summary>
    public const string ClientName = "codeload";

    public static readonly Uri CodeloadBase = new("https://codeload.github.com/");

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
        c.Timeout = Timeout.InfiniteTimeSpan; // the fetch sets its own deadline
        c.DefaultRequestHeaders.UserAgent.ParseAdd("MudMaps/1.0");
    }

    /// <summary>Requests made, for the call count in the result.</summary>
    public int Requests => _requests;

    private int _requests;

    public async Task<Archive> FetchAsync(ManifestEntry entry, string commit, CancellationToken ct)
    {
        if (UpstreamText.Sha(commit) is null) throw new ArchiveRejectedException("not a commit sha");
        var parts = entry.Repo.Split('/');
        if (parts.Length != 2 || parts.Any(p => p.Length == 0 || !p.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')))
            throw new ArchiveRejectedException("not a repository name");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(limits.Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{Uri.EscapeDataString(parts[0])}/{Uri.EscapeDataString(parts[1])}/tar.gz/{commit}");
            Interlocked.Increment(ref _requests);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400) throw new ArchiveRejectedException("redirect refused");
            if (status != 200) throw new ArchiveRejectedException($"HTTP {status}");
            if (response.Content.Headers.ContentLength is { } len && len > limits.MaxCompressedBytes)
                throw new ArchiveRejectedException("over the compressed cap");
            await using var raw = await response.Content.ReadAsStreamAsync(deadline.Token);
            var compressed = new CappedStream(raw, limits.MaxCompressedBytes, "over the compressed cap", limits.MinBytesPerSecond, limits.ThroughputGrace);
            await using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
            var uncompressed = new CappedStream(gzip, limits.MaxUncompressedBytes, "over the uncompressed cap", 0, TimeSpan.Zero);
            var reader = new TarReaderCapped(uncompressed, limits, entry.Paths);
            var (files, failures, archiveCommit, entries) = await reader.ReadAllAsync(deadline.Token);
            if (archiveCommit != commit) throw new ArchiveRejectedException(archiveCommit is null ? "archive carries no commit" : "archive commit does not match");
            return new Archive(commit, files, failures, compressed.Total, entries);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ArchiveRejectedException("timed out");
        }
        catch (HttpRequestException)
        {
            throw new ArchiveRejectedException("could not be fetched");
        }
        catch (InvalidDataException)
        {
            throw new ArchiveRejectedException("not a gzip stream");
        }
        catch (EndOfStreamException)
        {
            throw new ArchiveRejectedException("truncated");
        }
        catch (IOException) when (!ct.IsCancellationRequested)
        {
            throw new ArchiveRejectedException("could not be fetched");
        }
    }
}

/// <summary>A read-only stream that fails once more than a cap has been read, or when it is slower than a minimum rate.</summary>
internal sealed class CappedStream(Stream inner, long cap, string reason, long minBytesPerSecond, TimeSpan grace) : Stream
{
    private readonly long _started = Stopwatch.GetTimestamp();

    public long Total { get; private set; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = await inner.ReadAsync(buffer, ct);
        Account(n);
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = inner.Read(buffer, offset, count);
        Account(n);
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    private void Account(int n)
    {
        Total += n;
        if (Total > cap) throw new ArchiveRejectedException(reason);
        if (minBytesPerSecond > 0)
        {
            var elapsed = Stopwatch.GetElapsedTime(_started);
            if (elapsed > grace && Total / elapsed.TotalSeconds < minBytesPerSecond) throw new ArchiveRejectedException("too slow");
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => Total; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// A minimal ustar/pax/GNU tar reader that checks every size before allocating: pax and long-name headers are capped,
/// file data is read only for kept regular files under the cap, everything else is skipped by reading and discarding.
/// Links, devices and FIFOs are never kept. Paths are normalised in memory; absolute paths and <c>..</c> are refused.
/// </summary>
internal sealed class TarReaderCapped(Stream stream, ArchiveLimits limits, IReadOnlyList<string> libraryPaths)
{
    private readonly byte[] _block = new byte[512];
    private readonly byte[] _skip = new byte[64 * 1024];

    public async Task<(List<SourceFile> Files, List<FileFailure> Failures, string? Commit, int Entries)> ReadAllAsync(CancellationToken ct)
    {
        var files = new List<SourceFile>();
        var failures = new List<FileFailure>();
        string? commit = null;
        string? paxPath = null;
        long? paxSize = null;
        string? longName = null;
        long kept = 0;
        var entries = 0;
        var zeroBlocks = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await stream.ReadExactlyAsync(_block, ct);
            if (_block.All(b => b == 0))
            {
                if (++zeroBlocks == 2) break;
                continue;
            }
            zeroBlocks = 0;
            if (!ChecksumOk(_block)) throw new ArchiveRejectedException("bad tar header");
            var type = (char)_block[156];
            var size = paxSize ?? ParseSize(_block.AsSpan(124, 12));
            paxSize = null;
            if (size < 0 || size > limits.MaxUncompressedBytes) throw new ArchiveRejectedException("bad tar header");
            var padded = (size + 511) / 512 * 512;

            switch (type)
            {
                case 'g' or 'x':
                {
                    if (size > limits.MaxHeaderBytes) throw new ArchiveRejectedException("over the header cap");
                    var data = await ReadDataAsync(size, padded, ct);
                    foreach (var (key, value) in ParsePax(data))
                    {
                        if (type == 'g' && key == "comment") commit = value.Trim();
                        if (type == 'x' && key == "path") paxPath = value;
                        if (type == 'x' && key == "size" && long.TryParse(value, out var s)) paxSize = s;
                    }
                    continue;
                }
                case 'L':
                {
                    if (size > limits.MaxHeaderBytes) throw new ArchiveRejectedException("over the header cap");
                    var data = await ReadDataAsync(size, padded, ct);
                    longName = Encoding.UTF8.GetString(data).TrimEnd('\0');
                    continue;
                }
                case 'K':
                {
                    if (size > limits.MaxHeaderBytes) throw new ArchiveRejectedException("over the header cap");
                    await SkipAsync(padded, ct);
                    continue;
                }
            }

            if (++entries > limits.MaxEntries) throw new ArchiveRejectedException("over the entry cap");
            var name = paxPath ?? longName ?? HeaderName(_block);
            paxPath = null;
            longName = null;
            var regular = type is '0' or '\0' or '7';
            var path = Normalise(name);
            if (!regular || path is null)
            {
                if (regular && path is null) failures.Add(new FileFailure("(unsafe path)", "entry path refused"));
                // A link or special entry where a wanted file would be is never followed, and never skipped silently (02354 F4).
                else if (!regular && type != '5' && path is not null && Wanted(path))
                    failures.Add(new FileFailure(path, type is '1' or '2' ? "is a link, not read" : "is not a regular file"));
                await SkipAsync(padded, ct);
                continue;
            }
            if (!Wanted(path))
            {
                await SkipAsync(padded, ct);
                continue;
            }
            if (size > limits.MaxFileBytes)
            {
                failures.Add(new FileFailure(path, "over the per-file size cap"));
                await SkipAsync(padded, ct);
                continue;
            }
            kept += size;
            if (kept > limits.MaxKeptBytes) throw new ArchiveRejectedException("over the kept-bytes cap");
            var bytes = await ReadDataAsync(size, padded, ct);
            files.Add(new SourceFile(path, Decode(bytes)));
        }
        return (files, failures, commit, entries);
    }

    private bool Wanted(string path)
    {
        if (LicenseDetector.IsLicenseFile(path)) return true;
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (!SourceKinds.Kept(name)) return false;
        if (ProjectFacts.UnderAny(path, libraryPaths)) return true;
        // .props in a directory at or above a library path.
        if (!name.EndsWith(".props", StringComparison.OrdinalIgnoreCase)) return false;
        var dir = path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
        return libraryPaths.Any(l => dir.Length == 0 || l.StartsWith(dir + "/", StringComparison.Ordinal));
    }

    // The archive's single top directory ("Repo-sha/") is removed; the rest must be a clean relative path.
    private static string? Normalise(string name)
    {
        if (name.Length == 0 || name.Length > 4096 || name.Contains('\0') || name.Contains('\\')) return null;
        if (name.StartsWith('/')) return null;
        var segs = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Any(s => s is "." or "..")) return null;
        if (segs.Length < 2) return null;
        return string.Join('/', segs.Skip(1));
    }

    private static string HeaderName(byte[] h)
    {
        var name = Cstr(h.AsSpan(0, 100));
        var magic = Cstr(h.AsSpan(257, 6));
        var prefix = magic.StartsWith("ustar", StringComparison.Ordinal) ? Cstr(h.AsSpan(345, 155)) : "";
        return prefix.Length > 0 ? prefix + "/" + name : name;
    }

    private static string Cstr(ReadOnlySpan<byte> s)
    {
        var end = s.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? s : s[..end]);
    }

    private static long ParseSize(ReadOnlySpan<byte> f)
    {
        if ((f[0] & 0x80) != 0)
        {
            // base-256
            long v = 0;
            for (var i = 1; i < f.Length; i++)
            {
                if (v > (long.MaxValue >> 8)) return -1;
                v = (v << 8) | f[i];
            }
            return v;
        }
        long n = 0;
        foreach (var b in f)
        {
            if (b is 0 or (byte)' ') { if (n > 0) break; continue; }
            if (b < '0' || b > '7') return -1;
            n = n * 8 + (b - '0');
            if (n > (long.MaxValue >> 3)) return -1;
        }
        return n;
    }

    private static bool ChecksumOk(byte[] h)
    {
        long sum = 0;
        for (var i = 0; i < 512; i++) sum += i is >= 148 and < 156 ? ' ' : h[i];
        var stored = ParseSize(h.AsSpan(148, 8));
        return stored == sum;
    }

    // Pax records are "<byte length> <key>=<value>\n"; lengths count bytes, so parse bytes, not characters.
    private static List<(string, string)> ParsePax(byte[] data)
    {
        var result = new List<(string, string)>();
        var i = 0;
        while (i < data.Length && result.Count < 1024)
        {
            var space = Array.IndexOf(data, (byte)' ', i);
            if (space < 0 || space - i > 10) break;
            if (!int.TryParse(Encoding.ASCII.GetString(data, i, space - i), out var len) || len <= space - i + 1 || i + len > data.Length) break;
            var record = Encoding.UTF8.GetString(data, space + 1, len - (space - i) - 1).TrimEnd('\n');
            var eq = record.IndexOf('=');
            if (eq > 0) result.Add((record[..eq], record[(eq + 1)..]));
            i += len;
        }
        return result;
    }

    private async Task<byte[]> ReadDataAsync(long size, long padded, CancellationToken ct)
    {
        var data = new byte[size];
        await stream.ReadExactlyAsync(data, ct);
        await SkipAsync(padded - size, ct);
        return data;
    }

    private async Task SkipAsync(long count, CancellationToken ct)
    {
        while (count > 0)
        {
            var n = (int)Math.Min(count, _skip.Length);
            await stream.ReadExactlyAsync(_skip.AsMemory(0, n), ct);
            count -= n;
        }
    }

    private static string Decode(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
