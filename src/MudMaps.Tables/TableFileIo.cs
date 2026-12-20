using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MudMaps.Server.Components;

/// <summary>
/// File access for the table directory, shared by the generator and the server (merrick:02399). Reads open a name with
/// <c>O_NOFOLLOW</c>, refuse anything but a regular file, check the size before reading and refuse a file that grows
/// during the read (sentinel:02395 F2, F3). Writes go to a temporary file in the same directory, are synced, renamed
/// over the old name and the directory is synced, so a kill at any point leaves the old file or the new one (G10).
/// Only the generator writes; the server's loader calls <see cref="ReadBounded"/> only.
/// </summary>
public static class TableFileIo
{
    /// <summary>Why a file was not read, as fixed text (never a path or an exception message).</summary>
    public sealed class RefusedException(string reason) : Exception(reason);

    private const int ORdOnly = 0;
    private const int ONonBlock = 0x800;
    private const int OCloExec = 0x80000;

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int FSync(int fd);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int fd);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenMode([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int FLock(int fd, int operation);

    private const int ORdWr = 2;
    private const int OCreat = 0x40;
    private const int LockEx = 2;
    private const int LockNb = 4;

    /// <summary>The lock file every one-shot command holds for its whole run (sentinel:02400 R4); never a table file.</summary>
    public const string LockName = ".tablegen.lock";

    /// <summary>
    /// An exclusive, non-blocking lock on <see cref="LockName"/> in <paramref name="dir"/> (flock), held until disposed or the
    /// process ends; null when another run holds it. The lock file is opened without following a link.
    /// </summary>
    public static IDisposable? TryLockDirectory(string dir) => TryLockNamed(dir, LockName);

    /// <summary>The same exclusive lock as <see cref="TryLockDirectory"/>, on a caller-chosen plain file name.</summary>
    public static IDisposable? TryLockNamed(string dir, string lockName)
    {
        if (!PlainName(lockName) && lockName != LockName && lockName != ".lookup.lock") throw new RefusedException("not a plain file name");
        var path = Path.Combine(dir, lockName);
        if (!OperatingSystem.IsLinux())
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                return null;
            }
        }
        var fd = OpenMode(path, ORdWr | OCreat | OCloExec | LinuxFlags().NoFollow, Convert.ToInt32("600", 8));
        if (fd < 0) throw new RefusedException("lock file could not be opened");
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (FLock(fd, LockEx | LockNb) != 0)
        {
            handle.Dispose();
            return null;
        }
        return handle;
    }


    // O_NOFOLLOW and O_DIRECTORY differ by architecture on Linux: x86 uses the classic values, arm the asm-generic ones.
    private static (int NoFollow, int Directory) LinuxFlags() => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 or Architecture.X86 => (0x20000, 0x10000),
        Architecture.Arm64 or Architecture.Arm => (0x8000, 0x4000),
        _ => throw new RefusedException("platform not supported"),
    };

    /// <summary>
    /// The bytes of <paramref name="dir"/>/<paramref name="name"/>: a plain name (no separator, no <c>..</c>), opened without
    /// following a link, a regular file of at most <paramref name="maxBytes"/> bytes that does not grow while it is read.
    /// </summary>
    public static byte[] ReadBounded(string dir, string name, long maxBytes) => ReadBounded(dir, name, maxBytes, out _);

    /// <summary>As <see cref="ReadBounded(string, string, long)"/>, with the file's last write time from the same open descriptor.</summary>
    public static byte[] ReadBounded(string dir, string name, long maxBytes, out DateTimeOffset lastWriteUtc)
    {
        if (!PlainName(name)) throw new RefusedException("not a plain file name");
        var path = Path.Combine(dir, name);
        var info = new FileInfo(path);
        if (!info.Exists) throw new RefusedException("missing");
        if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new RefusedException("is a link");
        if (info.Length > maxBytes) throw new RefusedException("over the size cap");
        using var handle = OpenNoFollow(path);
        lastWriteUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(handle), TimeSpan.Zero);
        var length = RandomAccess.GetLength(handle);
        if (length > maxBytes) throw new RefusedException("over the size cap");
        using var fs = new FileStream(handle, FileAccess.Read, 1, isAsync: false);
        if (!fs.CanSeek) throw new RefusedException("not a regular file");
        return ReadExactly(fs, length);
    }

    /// <summary>
    /// A read-only stream over <paramref name="dir"/>/<paramref name="name"/> under the same rules as <see cref="ReadBounded(string, string, long)"/>
    /// (a plain name, opened without following a link, a regular file) but with no size cap and no buffering of its own,
    /// for a caller that streams the bytes, such as the lookup integrity pass (F5). The caller bounds what it reads.
    /// </summary>
    public static Stream OpenReadNoFollow(string dir, string name)
    {
        if (!PlainName(name)) throw new RefusedException("not a plain file name");
        var path = Path.Combine(dir, name);
        var info = new FileInfo(path);
        if (!info.Exists) throw new RefusedException("missing");
        if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new RefusedException("is a link");
        var handle = OpenNoFollow(path);
        try
        {
            var fs = new FileStream(handle, FileAccess.Read, 1, isAsync: false);
            if (!fs.CanSeek)
            {
                fs.Dispose();
                throw new RefusedException("not a regular file");
            }
            return fs;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Exactly <paramref name="length"/> bytes into one array of that size, then a one-byte probe: fewer bytes means the file
    /// shrank, and a byte past the end means it grew while it was read (F3). Either is refused. The array is returned as
    /// read, never copied.
    /// </summary>
    internal static byte[] ReadExactly(Stream fs, long length)
    {
        var buffer = new byte[length];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = fs.Read(buffer, read, buffer.Length - read);
            if (n == 0) break;
            read += n;
        }
        if (read != length) throw new RefusedException("changed while read");
        Span<byte> probe = stackalloc byte[1];
        if (fs.Read(probe) != 0) throw new RefusedException("changed while read");
        return buffer;
    }

    private static SafeFileHandle OpenNoFollow(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            // Development hosts only: the server and the generator run on Linux, where the name is opened with O_NOFOLLOW.
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        var (noFollow, _) = LinuxFlags();
        var fd = Open(path, ORdOnly | ONonBlock | OCloExec | noFollow);
        if (fd < 0) throw new RefusedException("could not be opened");
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            // A directory opens read-only on Linux; its "length" is not a file's.
            if (Directory.Exists(path)) throw new RefusedException("not a regular file");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Deletes every temporary file a run killed before its rename left in <paramref name="dir"/> (sentinel:02400 R3). Call it
    /// only under <see cref="TryLockDirectory"/>, before anything is written, so no live run's temporary file is touched.
    /// Only the names <see cref="WriteAtomic"/> makes are deleted: ending in <c>.tmp-&lt;digits&gt;-&lt;32 lower-case hex&gt;</c>
    /// (sentinel:02403 M10). A computed name always ends in <c>.api.json</c>, so a version whose tag holds <c>.tmp-</c> stays.
    /// </summary>
    public static int DeleteLeftoverTemporaryFiles(string dir)
    {
        var n = 0;
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*.tmp-*").Where(f => IsTemporaryName(f.Name)))
        {
            f.Delete();
            n++;
        }
        if (n > 0) SyncDirectory(dir);
        return n;
    }

    /// <summary>Whether <paramref name="name"/> is one <see cref="WriteAtomic"/> makes for its temporary file.</summary>
    internal static bool IsTemporaryName(string name)
    {
        var tmp = name.LastIndexOf(".tmp-", StringComparison.Ordinal);
        if (tmp <= 0) return false;
        var rest = name[(tmp + ".tmp-".Length)..];
        var dash = rest.IndexOf('-', StringComparison.Ordinal);
        return dash > 0 && rest[..dash].All(char.IsAsciiDigit) && rest[(dash + 1)..] is { Length: 32 } hex
            && hex.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    /// <summary>A name with no directory part: letters, digits and <c>.-_@+</c>, not starting with a dot, at most 255 bytes.</summary>
    public static bool PlainName(string name) =>
        name.Length is > 0 and <= 255 && name[0] != '.' && !name.Contains("..", StringComparison.Ordinal)
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '@' or '+');

    /// <summary>
    /// Writes <paramref name="bytes"/> as <paramref name="name"/> in <paramref name="dir"/> (G10): a temporary file in the same
    /// directory, synced, renamed over the old one, then the directory synced. Refused when the directory would pass
    /// <paramref name="directoryCap"/> bytes in total (G11); the old file stays.
    /// </summary>
    public static void WriteAtomic(string dir, string name, byte[] bytes, long directoryCap, Action? beforeRename = null)
    {
        if (!PlainName(name)) throw new RefusedException("not a plain file name");
        var final = Path.Combine(dir, name);
        var others = new DirectoryInfo(dir).EnumerateFiles().Where(f => f.Name != name).Sum(f => f.Length);
        if (others + bytes.LongLength > directoryCap) throw new RefusedException("table directory over its size cap");
        var tmp = Path.Combine(dir, $"{name}.tmp-{Environment.ProcessId}-{Guid.NewGuid():N}");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            beforeRename?.Invoke();
            File.Move(tmp, final, overwrite: true);
            SyncDirectory(dir);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    /// <summary>Deletes <paramref name="name"/> (the generator only, after the index that drops it is in place) and syncs the directory.</summary>
    public static void Delete(string dir, string name)
    {
        if (!PlainName(name)) throw new RefusedException("not a plain file name");
        File.Delete(Path.Combine(dir, name));
        SyncDirectory(dir);
    }

    private static void SyncDirectory(string dir)
    {
        if (!OperatingSystem.IsLinux()) return;
        var fd = Open(dir, ORdOnly | OCloExec | LinuxFlags().Directory);
        if (fd < 0) throw new RefusedException("directory could not be opened");
        try
        {
            if (FSync(fd) != 0) throw new RefusedException("directory sync failed");
        }
        finally
        {
            Close(fd);
        }
    }

    /// <summary>
    /// Declared table format identity. It is embedded by the project from the final pin-file record. Missing or malformed
    /// metadata fails closed: the server refuses every index and file and the generator refuses to write (exit 3). More than
    /// one <c>MudMaps.TableVersion</c> attribute is malformed too: the build cannot say which record is in force.
    /// </summary>
    public static string? BuildIdentity { get; } = IdentityFromAttributes(
        typeof(TableFileIo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Select(a => (a.Key, a.Value)));

    /// <summary>The identity from an assembly's metadata: exactly one <c>MudMaps.TableVersion</c> entry, else null.</summary>
    internal static string? IdentityFromAttributes(IEnumerable<(string Key, string? Value)> metadata)
    {
        var versions = metadata.Where(m => m.Key == "MudMaps.TableVersion").Take(2).ToList();
        return versions.Count == 1 ? IdentityFrom(versions[0].Value) : null;
    }

    /// <summary>The identity for a declared table format version; null when missing or malformed.</summary>
    internal static string? IdentityFrom(string? version)
    {
        return version is not null && System.Text.RegularExpressions.Regex.IsMatch(version, @"^[1-9][0-9]{0,8}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            ? $"{TableFile.Schema}/v{version}"
            : null;
    }

    /// <summary>The directory containing this build's versioned table set, or null without a valid identity.</summary>
    public static string? IdentityDir => BuildIdentity is { } identity && PlainName($"t{identity.Replace('/', '-') }")
        ? $"t{identity.Replace('/', '-') }"
        : null;

    /// <summary>Whether a file's recorded build is this one: never when this build has no identity (no file can match it).</summary>
    public static bool SameBuild(string? recorded) => SameBuild(recorded, BuildIdentity);

    internal static bool SameBuild(string? recorded, string? own) => own is not null && string.Equals(recorded, own, StringComparison.Ordinal);

    /// <summary>The identity to write with; refused (fixed text) when this build has none.</summary>
    public static string RequireBuildIdentity() => BuildIdentity ?? throw new RefusedException("build identity");
}
