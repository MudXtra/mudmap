using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;

namespace MudMaps.Server.Components;

/// <summary>
/// The server's two check modes (design r2 §2.3, §4 must 4 as superseded by §12.3, §12.7 and §13.4 item 3). Each runs once
/// and exits; neither builds the web host or starts Kestrel.
/// <list type="bullet">
/// <item><c>--check-identity</c>: prints this build's table identity, the SDK it was built with and its runtime; exit 0
/// only with an identity. <c>deploy/build-image.sh</c> compares it with the pin.</item>
/// <item><c>--check-tables --tables &lt;root&gt; [--legacy-identity 1/&lt;40 hex&gt; --flat]</c>: the strict preflight over
/// the reader primitives (<see cref="TableFile.ReadIndex"/>, <see cref="TableFile.ReadRepo"/>,
/// <see cref="TableFile.ReadVersion"/>, the folder handle). It does not call <see cref="TableFileLoader"/>, which keeps a
/// previous state and tolerates refusals by design; this check refuses on any of them.</item>
/// </list>
/// Exit codes: 0 pass; 1 a check failed (named on standard error); 2 usage.
/// </summary>
public static class TableCheck
{
    public const int Pass = 0;
    public const int Failed = 1;
    public const int Usage = 2;

    /// <summary>The preflight's freshness cap: a missed nightly run plus two hours (§4 should 7, §12.7).</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(26);

    /// <summary>The clock-skew allowance for an index time in the future (§12.7).</summary>
    public static readonly TimeSpan MaxFuture = TimeSpan.FromMinutes(5);

    /// <summary>How many times a torn snapshot is read again, and how long apart (§12.3 step 4).</summary>
    public const int TornRetries = 3;

    public static readonly TimeSpan TornDelay = TimeSpan.FromSeconds(30);

    /// <summary>Whether <paramref name="args"/> asks for a check mode.</summary>
    public static bool IsCheck(string[] args) => args.Length > 0 && args[0] is "--check-identity" or "--check-tables";

    /// <summary>The SDK version the server was built with (recorded at build, §12.1), or "unknown".</summary>
    public static string BuildSdk => typeof(TableCheck).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "MudMaps.BuildSdk")?.Value is { Length: > 0 } v ? v : "unknown";

    /// <summary>Runs the check mode <paramref name="args"/> names.</summary>
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, TimeProvider? clock = null, IReadOnlyList<ManifestEntry>? manifest = null,
        TimeSpan? tornDelay = null)
    {
        if (args.Length == 0) return Fail(stderr, "usage: --check-identity | --check-tables --tables <root> [--legacy-identity 1/<sha> --flat]", Usage);
        if (args[0] == "--check-identity")
        {
            if (args.Length != 1) return Fail(stderr, "usage: --check-identity takes no arguments", Usage);
            if (TableFileIo.BuildIdentity is not { } identity) return Fail(stderr, "no table identity in this build");
            stdout.WriteLine($"identity {identity}");
            stdout.WriteLine($"folder {TableFileIo.IdentityDir}");
            stdout.WriteLine($"sdk {BuildSdk}");
            stdout.WriteLine($"runtime {RuntimeInformation.FrameworkDescription}");
            return Pass;
        }
        if (args[0] != "--check-tables") return Fail(stderr, "usage: unknown check mode", Usage);
        string? root = null, legacy = null;
        var flat = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--tables" when i + 1 < args.Length && root is null:
                    root = args[++i];
                    break;
                case "--legacy-identity" when i + 1 < args.Length && legacy is null:
                    legacy = args[++i];
                    break;
                case "--flat" when !flat:
                    flat = true;
                    break;
                default:
                    return Fail(stderr, "usage: unknown or repeated argument", Usage);
            }
        }
        if (root is null) return Fail(stderr, "usage: --tables <root> is required", Usage);
        // The legacy mode reads a rollback image's flat set as that image would: both switches together, a commit identity.
        if ((legacy is null) != !flat) return Fail(stderr, "usage: --legacy-identity and --flat go together", Usage);
        if (legacy is not null && !System.Text.RegularExpressions.Regex.IsMatch(legacy, $"^{TableFile.Schema}/[0-9a-f]{{40}}$"))
            return Fail(stderr, "usage: --legacy-identity must be <schema>/<40 lower-case hex>", Usage);
        var expected = legacy ?? TableFileIo.BuildIdentity;
        if (expected is null) return Fail(stderr, "no table identity in this build");
        var folder = flat ? null : TableFileIo.IdentityDir;
        clock ??= TimeProvider.System;
        manifest ??= ComponentManifest.Default;
        var delay = tornDelay ?? TornDelay;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var r = CheckOnce(root, folder, expected, manifest, clock);
                stdout.WriteLine($"identity {expected}");
                stdout.WriteLine($"folder {folder ?? "(flat)"}");
                stdout.WriteLine($"sequence {r.Sequence.ToString(CultureInfo.InvariantCulture)}");
                stdout.WriteLine($"generatedAt {r.GeneratedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}");
                stdout.WriteLine($"files {r.Files.ToString(CultureInfo.InvariantCulture)}");
                stdout.WriteLine($"sdk {BuildSdk}");
                stdout.WriteLine($"runtime {RuntimeInformation.FrameworkDescription}");
                stdout.WriteLine("check-tables: pass");
                return Pass;
            }
            catch (TornException t)
            {
                if (attempt >= TornRetries) return Fail(stderr, $"check-tables: {t.Message}; still torn after {TornRetries} retries");
                stderr.WriteLine($"check-tables: {t.Message}; retrying in {delay.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s");
                if (delay > TimeSpan.Zero) Thread.Sleep(delay);
            }
            catch (CheckException c)
            {
                return Fail(stderr, $"check-tables: {c.Message}");
            }
            catch (TableFileIo.RefusedException r)
            {
                return Fail(stderr, $"check-tables: {r.Message}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Fail(stderr, "check-tables: could not be read");
            }
        }
    }

    private static int Fail(TextWriter stderr, string message, int code = Failed)
    {
        stderr.WriteLine(message);
        return code;
    }

    /// <summary>A failure that names the entry; never retried.</summary>
    private sealed class CheckException(string message) : Exception(message);

    /// <summary>A snapshot that changed during the check, or a file that changed while read: retried.</summary>
    private sealed class TornException(string message) : Exception(message);

    private readonly record struct Result(long Sequence, DateTimeOffset GeneratedAt, int Files);

    private static Result CheckOnce(string root, string? folder, string expected, IReadOnlyList<ManifestEntry> manifest, TimeProvider clock)
    {
        // The root without the owner rule (the production host's mount shows mapped uids, §12.2), then this build's own folder.
        using var rootHandle = TableDirectoryHandle.Open(root, ownerRule: false);
        using var dir = folder is null ? null : rootHandle.OpenChild(folder, ownerRule: false) ?? throw new CheckException($"no folder {folder}");
        var h = dir ?? rootHandle;

        // 1. The index, parsed strictly: schema, build equal to the expected identity, plain unique names.
        var indexBytes = Torn(() => h.ReadBounded(TableFile.IndexName, TableFile.MaxIndexBytes), TableFile.IndexName);
        var index = Named(TableFile.IndexName, () => TableFile.ReadIndex(indexBytes, expected));
        try
        {
            CheckEntries(h, index, expected, manifest);
        }
        catch (CheckException)
        {
            // An entry that does not match an index which has since been replaced is a snapshot change, not a bad set.
            var now2 = Torn(() => h.ReadBounded(TableFile.IndexName, TableFile.MaxIndexBytes), TableFile.IndexName);
            if (!now2.AsSpan().SequenceEqual(indexBytes)) throw new TornException("the index changed during the check");
            throw;
        }

        // 3. Freshness (§12.7): at most 26 h old, at most 5 minutes ahead; both bounds inclusive.
        var now = clock.GetUtcNow();
        if (now - index.GeneratedAt > MaxAge) throw new CheckException("index older than 26 h");
        if (index.GeneratedAt - now > MaxFuture) throw new CheckException("index time more than 5 minutes in the future");

        // 4. The snapshot did not move: the same index bytes, and the folder's name still holds the opened inode.
        BeforeRecheckForTests?.Invoke();
        var again = Torn(() => h.ReadBounded(TableFile.IndexName, TableFile.MaxIndexBytes), TableFile.IndexName);
        if (!again.AsSpan().SequenceEqual(indexBytes)) throw new TornException("the index changed during the check");
        if (folder is not null)
        {
            if (rootHandle.IdentityOf(folder) != dir!.Identity) throw new TornException("the folder was replaced during the check");
        }
        else
        {
            using var reopened = TableDirectoryHandle.Open(root, ownerRule: false);
            if (reopened.Identity != rootHandle.Identity) throw new TornException("the folder was replaced during the check");
        }
        return new Result(index.Sequence, index.GeneratedAt, index.Files.Count);
    }

    /// <summary>Tests only: called before step 4's second read, to move the snapshot under the check.</summary>
    internal static Action? BeforeRecheckForTests;

    private static T Named<T>(string name, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (TableFileIo.RefusedException r)
        {
            throw new CheckException($"entry {name}: {r.Message}");
        }
    }

    private static void CheckEntries(TableDirectoryHandle h, TableFile.Index index, string expected, IReadOnlyList<ManifestEntry> manifest)
    {
        // 2. Every entry is a name computed from the manifest (no unknown entry), and the required set is there.
        var entries = new Dictionary<string, TableFile.IndexEntry>(StringComparer.Ordinal);
        foreach (var f in index.Files)
        {
            if (!entries.TryAdd(f.Name, f)) throw new CheckException($"duplicate entry {f.Name}");
            var isRepo = manifest.Any(e => TableFile.RepoFileName(e.Repo) == f.Name);
            if (!isRepo && TableFile.ParseVersionFileName(manifest, f.Name) is null) throw new CheckException($"unknown entry {f.Name}");
        }
        var loaded = new List<TableFile.Loaded>();
        var required = new List<string>();
        foreach (var e in manifest)
        {
            var name = TableFile.RepoFileName(e.Repo);
            if (!entries.TryGetValue(name, out var entry)) throw new CheckException($"missing entry {name}");
            var file = Named(name, () => TableFile.ReadRepo(ReadEntry(h, entry), e, expected));
            loaded.Add(file);
            // The version entries the repository file names: its current release and its last published release.
            var release = file.Repo?.Release;
            if (release?.Info is { Kind: nameof(ReleaseKind.Release), Tag: { } tag }) required.Add(TableFile.VersionFileName(e.Repo, tag) ?? throw new CheckException($"bad release in {name}"));
            if (release?.LastRelease is { } last) required.Add(TableFile.VersionFileName(e.Repo, last.Version) ?? throw new CheckException($"bad last release in {name}"));
        }
        foreach (var name in required.Distinct(StringComparer.Ordinal))
        {
            if (!entries.ContainsKey(name)) throw new CheckException($"missing entry {name}");
        }
        foreach (var f in index.Files)
        {
            if (TableFile.ParseVersionFileName(manifest, f.Name) is not { } v) continue;
            loaded.Add(Named(f.Name, () => TableFile.ReadVersion(ReadEntry(h, f), v.Entry, v.Tag, expected)));
        }
        // Every table's dependencies are among the files read: a table built on one that is not there is refused.
        var bad = new List<(ManifestEntry Entry, string? Tag)>();
        TableFile.Link(loaded, bad);
        if (bad.Count > 0)
        {
            var (be, bt) = bad[0];
            throw new CheckException($"entry {(bt is null ? TableFile.RepoFileName(be.Repo) : TableFile.VersionFileName(be.Repo, bt))}: tables it was built on are not listed");
        }
    }

    /// <summary>The bytes an entry lists: exactly its size and its sha256, read through the handle (§13.4 item 3).</summary>
    private static byte[] ReadEntry(TableDirectoryHandle h, TableFile.IndexEntry entry)
    {
        if (entry.Bytes > TableFile.MaxTableBytes) throw new CheckException($"entry {entry.Name}: over the size cap");
        byte[] bytes;
        try
        {
            bytes = Torn(() => h.ReadBounded(entry.Name, entry.Bytes), entry.Name);
        }
        catch (TableFileIo.RefusedException r)
        {
            throw new CheckException($"entry {entry.Name}: {r.Message}");
        }
        if (bytes.LongLength != entry.Bytes) throw new CheckException($"entry {entry.Name}: size differs from the index");
        if (TableFile.Sha256(bytes) != entry.Sha256) throw new CheckException($"entry {entry.Name}: sha256 differs from the index");
        return bytes;
    }

    private static byte[] Torn(Func<byte[]> read, string name)
    {
        try
        {
            return read();
        }
        catch (TableFileIo.RefusedException r) when (r.Message == "changed while read")
        {
            throw new TornException($"entry {name}: changed while read");
        }
    }
}
