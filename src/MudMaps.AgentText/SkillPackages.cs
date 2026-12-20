using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MudMaps.Shared;

namespace MudMaps.AgentText;

/// <summary>One built skill package: the record it was built for, its zip bytes and the SKILL.md bytes.</summary>
public sealed record SkillPackage(SkillRelease Release, byte[] Zip, string Sha256, byte[] SkillMd)
{
    /// <summary>
    /// Each reference with the exact bytes written into the zip, checked against its record, and served (F6). Empty for a
    /// package with no references.
    /// </summary>
    public IReadOnlyList<(SkillReference Reference, byte[] Data)> References { get; init; } = [];

    /// <summary>Why the package could not be built from its record; null when it was. A package with a problem is not served.</summary>
    public string? Problem { get; init; }

    /// <summary>True when the bytes built from the frozen source equal what <c>published.json</c> records (R4-2).</summary>
    public bool MatchesRecord => Problem is null && Zip.LongLength == Release.Size && Sha256 == Release.Sha256;
}

/// <summary>
/// The skill zips, built by our own code from the frozen source folders embedded in this assembly
/// (<c>skills/{name}/{version}/</c>), byte for byte the same on every build (security review R4-1):
/// <list type="bullet">
/// <item>exactly these entries in this order, and no directory entries: <c>{name}/SKILL.md</c>, <c>{name}/agents/openai.yaml</c>,
/// then each <c>references/</c> file in the order <c>published.json</c> lists it (F6);</item>
/// <item>stored, not deflated, so the bytes cannot move with a runtime's compressor;</item>
/// <item>a fixed time of 1980-01-01 00:00, Unix mode 0644, no extra fields, no comment, no data descriptors.</item>
/// </list>
/// </summary>
public static class SkillPackages
{
    public static readonly string[] EntryFiles = ["SKILL.md", "agents/openai.yaml"];

    /// <summary>At most this many references a skill (F6, design r2 §12.6).</summary>
    public const int MaxReferences = 8;

    /// <summary>A reference is 1 byte to this many.</summary>
    public const int MaxReferenceBytes = 64 * 1024;

    /// <summary>Every entry together, uncompressed, before the zip is built: SKILL.md, openai.yaml and every reference.</summary>
    public const int MaxPackageBytes = 512 * 1024;

    /// <summary>The only reference name allowed: one plain Markdown file directly under <c>references/</c>, letters, digits,
    /// <c>-</c> and <c>_</c>, starting with a letter or digit. Names equal ignoring case are refused together (see
    /// <c>CheckReferenceList</c>), and so are Windows device names (<see cref="IsDeviceName"/>); the server matches paths
    /// ordinally. <c>\z</c>, not <c>$</c>: <c>$</c> would also accept a name ending in a newline (security review of 801dc4b).</summary>
    public static readonly Regex ReferencePath = new(@"^references/[A-Za-z0-9][A-Za-z0-9_-]{0,62}\.md\z", RegexOptions.CultureInvariant);

    private static readonly Regex DeviceStem = new(@"^references/(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\.md\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>True for a name Windows reserves as a device even with an extension (<c>CON.md</c>, <c>nul.md</c>), which
    /// would fail or misbehave when the zip is unpacked there (security review of 801dc4b).</summary>
    public static bool IsDeviceName(string path) => DeviceStem.IsMatch(path);

    /// <summary>Every published version, built once.</summary>
    public static IReadOnlyList<SkillPackage> All => LazyAll.Value;

    // Lazy, so the CRC table below is initialised before the first build.
    private static readonly Lazy<IReadOnlyList<SkillPackage>> LazyAll = new(() => SkillIndex.Releases.Select(Build).ToList());

    public static SkillPackage Build(SkillRelease release) => Build(release, SourceCapped);

    /// <summary>
    /// Builds <paramref name="release"/> from the files <paramref name="read"/> returns, given a name, version, file and cap; a
    /// read returns at most the cap plus one byte. Every bound is checked on the one byte array each file is read into,
    /// and that array is what the zip holds and the server serves; nothing is read twice. A package that breaks a bound
    /// comes back with <see cref="SkillPackage.Problem"/> set and no bytes, so it does not match its record.
    /// </summary>
    internal static SkillPackage Build(SkillRelease release, Func<string, string, string, int, byte[]> read)
    {
        try
        {
            CheckReferenceList(release.References);
            var entries = new List<(string Name, byte[] Data)>();
            long total = 0;
            foreach (var f in EntryFiles)
            {
                var data = read(release.Name, release.Version, f, MaxPackageBytes);
                total += data.LongLength;
                if (total > MaxPackageBytes) throw new SkillPackageException("over 512 KiB uncompressed");
                entries.Add(($"{release.Name}/{f}", data));
            }
            var references = new List<(SkillReference, byte[])>();
            foreach (var r in release.References)
            {
                var data = read(release.Name, release.Version, r.Path, MaxReferenceBytes);
                if (data.Length == 0) throw new SkillPackageException($"{r.Path} is empty");
                if (data.Length > MaxReferenceBytes) throw new SkillPackageException($"{r.Path} is over 64 KiB");
                if (data.LongLength != r.Size || Convert.ToHexStringLower(SHA256.HashData(data)) != r.Sha256)
                    throw new SkillPackageException($"{r.Path} does not match its size and sha256 in published.json");
                total += data.LongLength;
                if (total > MaxPackageBytes) throw new SkillPackageException("over 512 KiB uncompressed");
                entries.Add(($"{release.Name}/{r.Path}", data));
                references.Add((r, data));
            }
            var zip = Zip(entries);
            return new SkillPackage(release, zip, Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant(), entries[0].Data)
            {
                References = references,
            };
        }
        catch (SkillPackageException e)
        {
            return new SkillPackage(release, [], "", []) { Problem = e.Message };
        }
    }

    /// <summary>The recorded list: at most 8, each name allowed, unique and in ordinal order, each size 1 byte to 64 KiB.</summary>
    private static void CheckReferenceList(IReadOnlyList<SkillReference> references)
    {
        if (references.Count > MaxReferences) throw new SkillPackageException("more than 8 references");
        // Two names equal ignoring case would overwrite each other when the zip is unpacked on a case-insensitive file system.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < references.Count; i++)
        {
            var r = references[i];
            if (!ReferencePath.IsMatch(r.Path) || IsDeviceName(r.Path)) throw new SkillPackageException($"{r.Path} is not an allowed reference name");
            if (r.Size is < 1 or > MaxReferenceBytes) throw new SkillPackageException($"{r.Path}: recorded size out of bounds");
            if (!seen.Add(r.Path)) throw new SkillPackageException($"{r.Path} collides ignoring case");
            if (i > 0)
            {
                var order = string.CompareOrdinal(references[i - 1].Path, r.Path);
                if (order > 0) throw new SkillPackageException("references are not in ordinal order");
            }
        }
    }

    /// <summary>A package bound broken: a reason for the log, never a crash of the server.</summary>
    internal sealed class SkillPackageException(string reason) : Exception(reason);

    /// <summary>
    /// A frozen source file's bytes, read from the embedded resource up to <paramref name="cap"/> plus one byte and no
    /// further. The embed is the one read of the source file (at build time, behind the CheckSkillSources gate); at run
    /// time nothing outside this assembly is read.
    /// </summary>
    internal static byte[] SourceCapped(string name, string version, string file, int cap)
    {
        using var s = OpenSource(name, version, file) ?? throw new SkillPackageException($"{file} is not embedded");
        return ReadCapped(s, cap);
    }

    /// <summary>At most <paramref name="cap"/> plus one byte of <paramref name="s"/>: a longer source is cut there, and the caller refuses it.</summary>
    internal static byte[] ReadCapped(Stream s, int cap)
    {
        var buffer = new byte[cap + 1];
        var read = 0;
        int n;
        while (read < buffer.Length && (n = s.Read(buffer, read, buffer.Length - read)) > 0) read += n;
        return buffer.AsSpan(0, read).ToArray();
    }

    private static Stream? OpenSource(string name, string version, string file)
    {
        var resource = $"skills/{name}/{version}/{file}";
        var asm = typeof(SkillPackages).Assembly;
        var actual = asm.GetManifestResourceNames().SingleOrDefault(n => n.Replace('\\', '/') == resource);
        return actual is null ? null : asm.GetManifestResourceStream(actual);
    }

    /// <summary>A frozen source file's bytes, or an exception when it is not embedded.</summary>
    public static byte[] Source(string name, string version, string file)
    {
        var resource = $"skills/{name}/{version}/{file}";
        var asm = typeof(SkillPackages).Assembly;
        // RecursiveDir may carry a backslash on Windows builds; resources are looked up with forward slashes.
        var actual = asm.GetManifestResourceNames().SingleOrDefault(n => n.Replace('\\', '/') == resource)
            ?? throw new InvalidOperationException($"{resource} is not embedded");
        using var s = asm.GetManifestResourceStream(actual)!;
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    /// <summary>The embedded source files of every skill, as <c>skills/...</c> names, for the scanner.</summary>
    public static IReadOnlyList<string> SourceNames() =>
        typeof(SkillPackages).Assembly.GetManifestResourceNames().Select(n => n.Replace('\\', '/'))
            .Where(n => n.StartsWith("skills/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();

    // DOS date of 1980-01-01, time 00:00:00.
    private const ushort DosDate = (0 << 9) | (1 << 5) | 1;
    private const ushort DosTime = 0;
    private const ushort VersionNeeded = 20;
    private const ushort VersionMadeBy = (3 << 8) | 20; // Unix, so the external attributes are a Unix mode
    private const uint UnixMode0644 = 0x81A4u << 16;    // regular file, rw-r--r--

    /// <summary>A stored zip of the given entries in the given order.</summary>
    public static byte[] Zip(IReadOnlyList<(string Name, byte[] Data)> entries)
    {
        using var out_ = new MemoryStream();
        var central = new MemoryStream();
        foreach (var (name, data) in entries)
        {
            // Only printable ASCII, never a leading slash, a backslash or "..": a name cannot leave the folder it is
            // unpacked into or be read two ways (security review Q5).
            if (name.Length == 0 || name.Contains("..", StringComparison.Ordinal) || name.StartsWith('/') || name.Contains('\\')
                || name.Any(c => c is < (char)0x20 or > (char)0x7E))
                throw new ArgumentException("entry name", nameof(entries));
            var nameBytes = Encoding.ASCII.GetBytes(name);
            var crc = Crc32(data);
            var offset = (uint)out_.Position;
            Write32(out_, 0x04034b50);
            Write16(out_, VersionNeeded);
            Write16(out_, 0); // flags
            Write16(out_, 0); // stored
            Write16(out_, DosTime);
            Write16(out_, DosDate);
            Write32(out_, crc);
            Write32(out_, (uint)data.Length);
            Write32(out_, (uint)data.Length);
            Write16(out_, (ushort)nameBytes.Length);
            Write16(out_, 0); // extra
            out_.Write(nameBytes);
            out_.Write(data);

            Write32(central, 0x02014b50);
            Write16(central, VersionMadeBy);
            Write16(central, VersionNeeded);
            Write16(central, 0);
            Write16(central, 0);
            Write16(central, DosTime);
            Write16(central, DosDate);
            Write32(central, crc);
            Write32(central, (uint)data.Length);
            Write32(central, (uint)data.Length);
            Write16(central, (ushort)nameBytes.Length);
            Write16(central, 0); // extra
            Write16(central, 0); // comment
            Write16(central, 0); // disk
            Write16(central, 0); // internal attributes
            Write32(central, UnixMode0644);
            Write32(central, offset);
            central.Write(nameBytes);
        }
        var cdOffset = (uint)out_.Position;
        central.Position = 0;
        central.CopyTo(out_);
        Write32(out_, 0x06054b50);
        Write16(out_, 0);
        Write16(out_, 0);
        Write16(out_, (ushort)entries.Count);
        Write16(out_, (ushort)entries.Count);
        Write32(out_, (uint)central.Length);
        Write32(out_, cdOffset);
        Write16(out_, 0);
        return out_.ToArray();
    }

    private static void Write16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        s.Write(b);
    }

    private static void Write32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        s.Write(b);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    /// <summary>
    /// <c>/skills/index.json</c>: every served version with its size, checksum and addresses, and which is latest.
    /// Built from the <see cref="SkillIndex"/> records the server serves (all of them, or none while <c>/skills</c> is
    /// off), with absolute addresses on the primary public name.
    /// </summary>
    public static byte[] IndexJson() => IndexJson(SkillIndex.Releases);

    /// <summary><c>/skills/index.json</c> for exactly <paramref name="served"/>.</summary>
    public static byte[] IndexJson(IEnumerable<SkillRelease> served)
    {
        // The latest of a name is the last of it served, as SkillIndex.Latest is the last listed.
        var list = served.ToList();
        using var m = new MemoryStream();
        using (var w = new Utf8JsonWriter(m, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteStartArray("skills");
            foreach (var r in list)
            {
                w.WriteStartObject();
                w.WriteString("name", r.Name);
                w.WriteString("version", r.Version);
                w.WriteString("description", r.Description);
                w.WriteNumber("size", r.Size);
                w.WriteString("sha256", r.Sha256);
                w.WriteString("zip", $"{AgentText.Primary}/skills/{r.Name}/{r.Version}.zip");
                w.WriteBoolean("latest", ReferenceEquals(list.LastOrDefault(x => x.Name == r.Name), r));
                if (r.References.Count > 0)
                {
                    // Only a version that has references carries the key, so the 1.0.0 entries stay as they were.
                    w.WriteStartArray("references");
                    foreach (var x in r.References)
                    {
                        w.WriteStartObject();
                        w.WriteString("path", x.Path);
                        w.WriteNumber("size", x.Size);
                        w.WriteString("sha256", x.Sha256);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteString("licence", AgentText.Licence);
            w.WriteEndObject();
        }
        m.WriteByte((byte)'\n');
        return m.ToArray();
    }
}
