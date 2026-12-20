using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MudMaps.Server.Components;

/// <summary>
/// An open table directory (design r2 §4 must 3, §12.2, §13.0). It is opened component by component from <c>/</c>, each
/// component with <c>openat(parent, name, O_DIRECTORY|O_NOFOLLOW|O_CLOEXEC)</c>, and every component is checked on its
/// descriptor with <c>fstat</c>:
/// <list type="bullet">
/// <item>owned by root or by the process user (the owner rule; waived for the server, whose mount shows mapped uids);</item>
/// <item>not writable by other, with no sticky exception (§13.0);</item>
/// <item>not writable by group, unless the group is the process's own private group (§13.0 as amended at integration): the
/// component's gid is the process's primary gid, that group lists no members, and no other user has it as their primary
/// group. Where the user and group databases cannot be read, a group-writable component is refused.</item>
/// </list>
/// After the open no path string is resolved again: every read, write, rename, delete and lock goes through the held
/// descriptor (<c>openat</c>, <c>renameat</c>, <c>unlinkat</c>, <c>fstatat</c>), and the directory is enumerated through
/// <c>/proc/self/fd/&lt;fd&gt;</c>, which is the opened inode. A folder renamed away after the open keeps receiving the
/// writes, and a link put in its place is never followed.
/// <para>Trust model (§13.0): this protects against other UIDs, accidental links and operator mistakes. It does not
/// protect against a hostile process running as the same user.</para>
/// </summary>
public sealed class TableDirectoryHandle : IDisposable
{
    private readonly SafeFileHandle _fd;

    /// <summary>The device and inode of the opened directory, as <c>fstat</c> gave them at the open.</summary>
    public (ulong Dev, ulong Ino) Identity { get; }

    /// <summary>The path this handle was opened from: for messages and for nothing else.</summary>
    public string OpenedPath { get; }

    private TableDirectoryHandle(SafeFileHandle fd, (ulong, ulong) identity, string openedPath)
    {
        _fd = fd;
        Identity = identity;
        OpenedPath = openedPath;
    }

    /// <summary>The raw descriptor (tests only, and the generator's lock).</summary>
    internal int Fd => (int)_fd.DangerousGetHandle();

    /// <summary>The opened inode as a path, for enumeration only (never for an open).</summary>
    private string ProcPath => $"/proc/self/fd/{Fd}";

    public void Dispose() => _fd.Dispose();

    // ---- libc ------------------------------------------------------------------------------------------------------------

    private const int ORdOnly = 0, OWrOnly = 1, ORdWr = 2, OCreat = 0x40, OExcl = 0x80, ONonBlock = 0x800, OCloExec = 0x80000;
    private const int AtSymlinkNoFollow = 0x100;
    private const int LockEx = 2, LockNb = 4;
    private const int SIfMt = 0xF000, SIfDir = 0x4000, SIfReg = 0x8000;
    private const int Enoent = 2;

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int FStat(int fd, byte[] buf);

    [DllImport("libc", EntryPoint = "fstatat", SetLastError = true)]
    private static extern int FStatAt(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buf, int flags);

    [DllImport("libc", EntryPoint = "renameat", SetLastError = true)]
    private static extern int RenameAt(int olddirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string oldpath, int newdirfd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newpath);

    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAt(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int FSync(int fd);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int FLock(int fd, int operation);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEuid();

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint GetUid();

    [DllImport("libc", EntryPoint = "getgid")]
    private static extern uint GetGid();

    [DllImport("libc", EntryPoint = "fstatvfs", SetLastError = true)]
    private static extern int FStatVfs(int fd, byte[] buf);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint ReadFd(int fd, byte[] buf, nint count);

    [DllImport("libc", EntryPoint = "getegid")]
    private static extern uint GetEgid();

    [DllImport("libc", EntryPoint = "flistxattr", SetLastError = true)]
    private static extern nint FListXattr(int fd, byte[]? list, nint size);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern nint WriteAt(int fd, ref byte buf, nint count);

    /// <summary>The process's effective uid (the owner rule's "the process user").</summary>
    public static uint ProcessUid => OperatingSystem.IsLinux() ? GetEuid() : throw new TableFileIo.RefusedException("platform not supported");

    private static (int NoFollow, int Directory) Flags() => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 or Architecture.X86 => (0x20000, 0x10000),
        Architecture.Arm64 or Architecture.Arm => (0x8000, 0x4000),
        _ => throw new TableFileIo.RefusedException("platform not supported"),
    };

    /// <summary>The fields of a <c>struct stat</c> the checks use.</summary>
    internal readonly record struct Stat(ulong Dev, ulong Ino, ulong NLink, uint Mode, uint Uid, uint Gid, long Size, DateTimeOffset MTime)
    {
        public bool IsDirectory => (Mode & SIfMt) == SIfDir;
        public bool IsRegular => (Mode & SIfMt) == SIfReg;
    }

    // glibc's struct stat: x86-64 and the asm-generic layout (arm64) differ in where nlink and mode sit.
    private static Stat Parse(byte[] b)
    {
        var x64 = RuntimeInformation.OSArchitecture is Architecture.X64;
        if (!x64 && RuntimeInformation.OSArchitecture is not Architecture.Arm64) throw new TableFileIo.RefusedException("platform not supported");
        var dev = BitConverter.ToUInt64(b, 0);
        var ino = BitConverter.ToUInt64(b, 8);
        var nlink = x64 ? BitConverter.ToUInt64(b, 16) : BitConverter.ToUInt32(b, 20);
        var mode = x64 ? BitConverter.ToUInt32(b, 24) : BitConverter.ToUInt32(b, 16);
        var uid = x64 ? BitConverter.ToUInt32(b, 28) : BitConverter.ToUInt32(b, 24);
        var gid = x64 ? BitConverter.ToUInt32(b, 32) : BitConverter.ToUInt32(b, 28);
        var size = BitConverter.ToInt64(b, 48);
        var mtime = DateTimeOffset.FromUnixTimeSeconds(BitConverter.ToInt64(b, 88)).AddTicks(BitConverter.ToInt64(b, 96) / 100);
        return new Stat(dev, ino, nlink, mode, uid, gid, size, mtime);
    }

    internal static Stat FStatOf(int fd)
    {
        var buf = new byte[256];
        if (FStat(fd, buf) != 0) throw new TableFileIo.RefusedException("could not be checked");
        return Parse(buf);
    }

    /// <summary><c>fstatat(dirfd, name, AT_SYMLINK_NOFOLLOW)</c>; null when the name does not exist.</summary>
    internal Stat? StatAt(string name)
    {
        var buf = new byte[256];
        if (FStatAt(Fd, name, buf, AtSymlinkNoFollow) == 0) return Parse(buf);
        return Marshal.GetLastPInvokeError() == Enoent ? null : throw new TableFileIo.RefusedException("could not be checked");
    }

    // ---- opening ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Opens the absolute, normal <paramref name="path"/> component by component from <c>/</c> (the ancestor rule on every
    /// component, <c>/</c> included). With <paramref name="ownerRule"/> each component must be owned by root or by the
    /// process user; without it (the server) the owner is not checked. Refused, with fixed text, otherwise.
    /// </summary>
    public static TableDirectoryHandle Open(string path, bool ownerRule)
    {
        if (!OperatingSystem.IsLinux()) throw new TableFileIo.RefusedException("platform not supported");
        if (!Path.IsPathRooted(path) || path[0] != '/') throw new TableFileIo.RefusedException("not an absolute path");
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p is "." or "..")) throw new TableFileIo.RefusedException("not a normal path");
        var (noFollow, directory) = Flags();
        var fd = OpenAt(-100 /* AT_FDCWD */, "/", ORdOnly | directory | noFollow | OCloExec, 0);
        if (fd < 0) throw new TableFileIo.RefusedException("could not be opened");
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            // The allowance applies to / only, and only when / is not the last component (DESIGN-B r1 §1).
            var st = CheckComponent(fd, ownerRule, rootWithNext: parts.Length > 0);
            foreach (var part in parts)
            {
                var next = OpenAt(fd, part, ORdOnly | directory | noFollow | OCloExec, 0);
                if (next < 0)
                {
                    var err = Marshal.GetLastPInvokeError();
                    throw new TableFileIo.RefusedException(err == Enoent ? "missing" : "a component is a link or not a directory");
                }
                handle.Dispose();
                handle = new SafeFileHandle(next, ownsHandle: true);
                fd = next;
                st = CheckComponent(fd, ownerRule);
            }
            return new TableDirectoryHandle(handle, (st.Dev, st.Ino), path);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens the plain-named child folder <paramref name="name"/> through this handle, under the same component rule;
    /// null when it does not exist (the server's not-ready answer).
    /// </summary>
    public TableDirectoryHandle? OpenChild(string name, bool ownerRule)
    {
        if (!TableFileIo.PlainName(name)) throw new TableFileIo.RefusedException("not a plain file name");
        var (noFollow, directory) = Flags();
        var fd = OpenAt(Fd, name, ORdOnly | directory | noFollow | OCloExec, 0);
        if (fd < 0)
        {
            if (Marshal.GetLastPInvokeError() == Enoent) return null;
            throw new TableFileIo.RefusedException("a component is a link or not a directory");
        }
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            var st = CheckComponent(fd, ownerRule);
            return new TableDirectoryHandle(handle, (st.Dev, st.Ino), OpenedPath.TrimEnd('/') + "/" + name);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Tests only: opens <paramref name="path"/> as a directory without any check.</summary>
    internal static TableDirectoryHandle OpenRawForTests(string path)
    {
        var (noFollow, directory) = Flags();
        var fd = OpenAt(-100, path, ORdOnly | directory | noFollow | OCloExec, 0);
        if (fd < 0) throw new TableFileIo.RefusedException("could not be opened");
        var st = FStatOf(fd);
        return new TableDirectoryHandle(new SafeFileHandle(fd, ownsHandle: true), (st.Dev, st.Ino), path);
    }

    /// <summary>Tests only: opens <paramref name="path"/> and checks it as the first component of a longer walk.</summary>
    internal static TableDirectoryHandle OpenFirstForTests(string path)
    {
        var h = OpenRawForTests(path);
        try
        {
            CheckComponent(h.Fd, ownerRule: true, rootWithNext: true);
            return h;
        }
        catch
        {
            h.Dispose();
            throw;
        }
    }

    /// <summary>Test seam: replaces a component's fstat (the allowance's baseline tests). Not reachable from arguments or the environment.</summary>
    internal static readonly AsyncLocal<Func<int, Stat?>?> ComponentStatForTests = new();

    private static Stat CheckComponent(int fd, bool ownerRule, bool rootWithNext = false)
    {
        var st = ComponentStatForTests.Value?.Invoke(fd) ?? FStatOf(fd);
        if (!st.IsDirectory) throw new TableFileIo.RefusedException("a component is not a directory");
        if (ownerRule && st.Uid != 0 && st.Uid != GetEuid())
        {
            if (!rootWithNext) throw new TableFileIo.RefusedException("a component is not owned by root or this user");
            if (RootAllowance(fd, st.Uid) is { } reason)
                throw new TableFileIo.RefusedException($"a component is not owned by root or this user (/ allowance: {reason})");
        }
        var acl = AclPresent(fd);
        // No sticky exception (§13.0): an other-writable component is refused whatever its sticky bit, and a group-writable
        // one unless it carries no extended ACL and its group is the process's own private group (§13.0 as amended at
        // integration; Sentinel code review of 6e009bb, musts 1 and 2).
        if ((st.Mode & Convert.ToUInt32("002", 8)) != 0)
            throw new TableFileIo.RefusedException("a component is writable by group or other");
        if ((st.Mode & Convert.ToUInt32("020", 8)) != 0)
        {
            if (acl) throw new TableFileIo.RefusedException("a component is writable by group and carries an extended ACL");
            if (!IsOwnPrivateGroup(st.Gid)) throw new TableFileIo.RefusedException("a component is writable by group or other");
        }
        return st;
    }

    // ---- option B: the allowance on / (DESIGN-B r1 §1 as r2 §1 corrects it; Ray 2026-12-11) --------------------------------
    // Inside the table units' sandbox (a user namespace that maps only this user) the real / shows its owner as the overflow
    // uid. / is then accepted only when all of these hold; any doubt refuses, nothing is retried and no default applies:
    //   identity  uid == euid and gid == egid, on x86-64 only;
    //   A1        /proc/self/uid_map is exactly one line "euid euid 1";
    //   A2        /proc/self/gid_map is exactly one line "egid egid 1";
    //   A3        /proc/sys/kernel/overflowuid is one number, not 0, not the euid, and equal to /'s owner;
    //   A4        / is a read-only mount in this namespace (fstatvfs ST_RDONLY on the open descriptor).
    // It cannot tell root from any other account that is not this user. The real owner of / is checked only by the Q6
    // preflight on the host (tools/tablegen/README.md). Every later component keeps the unchanged rule. The same rule, with
    // the same cases (tools/tablegen/ancestor-allowance-cases.json), is in tools/tablegen/driver.py. The generator logs
    // nothing for it: its stderr is the driver's log.

    /// <summary>Test seam: the /proc root read by the allowance (default "/proc"). Not reachable from arguments or the environment.</summary>
    internal static readonly AsyncLocal<string?> ProcRootForTests = new();

    /// <summary>Test seam: replaces fstatvfs's f_flag for a descriptor (null = fstatvfs failed). Not reachable from arguments or the environment.</summary>
    internal static readonly AsyncLocal<Func<int, ulong?>?> StatvfsFlagsForTests = new();

    /// <summary>Test seam: replaces (uid, euid, gid, egid). Not reachable from arguments or the environment.</summary>
    internal static readonly AsyncLocal<(uint Uid, uint Euid, uint Gid, uint Egid)?> IdsForTests = new();

    /// <summary>Test seam: replaces the architecture. Not reachable from arguments or the environment.</summary>
    internal static readonly AsyncLocal<Architecture?> ArchitectureForTests = new();

    /// <summary>Test seam: the most bytes one read of a /proc file returns (short reads). Not reachable from arguments or the environment.</summary>
    internal static readonly AsyncLocal<int?> ProcReadChunkForTests = new();

    internal const int ProcMax = 4096;

    // glibc x86-64 struct statvfs: 112 bytes, f_flag an unsigned long at offset 72 (pinned by tests/native/statvfs_layout.c).
    internal const int StatvfsSize = 112, StatvfsFlagOffset = 72;
    internal const ulong StRdOnly = 1;

    /// <summary>fstatvfs's f_flag for <paramref name="fd"/>; null when the call fails. x86-64 layout only.</summary>
    internal static ulong? MountFlags(int fd)
    {
        if (StatvfsFlagsForTests.Value is { } seam) return seam(fd);
        var buf = new byte[256];
        return FStatVfs(fd, buf) == 0 ? BitConverter.ToUInt64(buf, StatvfsFlagOffset) : null;
    }

    private static (byte[]? Data, string? Why) ProcFile(string rel)
    {
        var path = Path.Combine(ProcRootForTests.Value ?? "/proc", rel);
        var fd = OpenAt(-100, path, ORdOnly | OCloExec, 0);
        if (fd < 0) return (null, $"{rel} could not be opened");
        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        var data = new List<byte>();
        var chunk = ProcReadChunkForTests.Value ?? (ProcMax + 1);
        while (true)
        {
            var buf = new byte[Math.Min(chunk, ProcMax + 1 - data.Count)];
            var n = ReadFd(fd, buf, buf.Length);
            if (n < 0)
            {
                if (Marshal.GetLastPInvokeError() == 4 /* EINTR */) continue;
                return (null, $"{rel} could not be read");
            }
            if (n == 0) return (data.ToArray(), null);
            data.AddRange(buf.AsSpan(0, (int)n).ToArray());
            if (data.Count > ProcMax) return (null, $"{rel} is longer than {ProcMax} bytes");
        }
    }

    private static (ulong[]? Fields, string? Why) OneLine(byte[] data, string rel, int fields)
    {
        if (data.Length == 0 || data[^1] != (byte)'\n' || data.Count(b => b == (byte)'\n') != 1)
            return (null, $"{rel} is not exactly one line");
        // ASCII whitespace, as Python's bytes.split(): space, \t, \n, \v, \f, \r.
        var text = System.Text.Encoding.Latin1.GetString(data, 0, data.Length - 1);
        var parts = text.Split([' ', '\t', '\n', '\v', '\f', '\r'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != fields) return (null, $"{rel} does not have {fields} field(s)");
        var values = new ulong[fields];
        for (var i = 0; i < fields; i++)
        {
            var p = parts[i];
            if (p.Length is < 1 or > 10 || !p.All(char.IsAsciiDigit) || ulong.Parse(p) > uint.MaxValue)
                return (null, $"{rel} has a field that is not a 32-bit decimal number");
            values[i] = ulong.Parse(p);
        }
        return (values, null);
    }

    /// <summary>Null when / (owned by <paramref name="owner"/>, open as <paramref name="fd"/>) may be accepted; the reason otherwise.</summary>
    internal static string? RootAllowance(int fd, uint owner)
    {
        if ((ArchitectureForTests.Value ?? RuntimeInformation.OSArchitecture) != Architecture.X64) return "architecture not supported";
        var (uid, euid, gid, egid) = IdsForTests.Value ?? (GetUid(), GetEuid(), GetGid(), GetEgid());
        if (uid != euid) return "uid is not euid";
        if (gid != egid) return "gid is not egid";
        foreach (var (rel, want) in new[] { ("self/uid_map", euid), ("self/gid_map", egid) })
        {
            var (data, why) = ProcFile(rel);
            if (why is not null) return why;
            var (line, why2) = OneLine(data!, rel, 3);
            if (why2 is not null) return why2;
            if (line![0] != want || line[1] != want || line[2] != 1) return $"{rel} is not the single identity line of this process";
        }
        var (odata, owhy) = ProcFile("sys/kernel/overflowuid");
        if (owhy is not null) return owhy;
        var (oline, owhy2) = OneLine(odata!, "sys/kernel/overflowuid", 1);
        if (owhy2 is not null) return owhy2;
        var overflow = oline![0];
        if (overflow == 0 || overflow == euid) return "the overflow uid is 0 or this user";
        if (owner != overflow) return "/ is not owned by the overflow uid";
        if (MountFlags(fd) is not { } flags) return "fstatvfs failed";
        if ((flags & StRdOnly) == 0) return "/ is not a read-only mount here";
        return null;
    }

    // ---- ACLs (Sentinel code review of 6e009bb, must 1) -------------------------------------------------------------------
    // An ACL entry's effective rights are masked by the ACL mask, which stat reports as the group bits: no named user or group
    // can write a component whose group bits lack w. A group-writable component with an extended (or default) POSIX ACL may
    // grant write beyond its owning group, so it is refused whatever its group. Any other ACL model (NFSv4, richacl) is not
    // reflected in the mode bits and is refused on every component. The same policy is in tools/tablegen/driver.py.

    private static readonly string[] PosixAclNames = ["system.posix_acl_access", "system.posix_acl_default"];
    private const int Enotsup = 95, Erange = 34;

    /// <summary>Test seam: replaces the extended attribute names read for a descriptor. Not reachable from arguments or the environment.</summary>
    internal static readonly AsyncLocal<Func<int, IReadOnlyList<string>?>?> XattrNamesForTests = new();

    private static bool AclPresent(int fd)
    {
        var names = XattrNamesForTests.Value?.Invoke(fd) ?? XattrNames(fd);
        if (names.Any(n => n.StartsWith("system.", StringComparison.Ordinal) && n.Contains("acl", StringComparison.OrdinalIgnoreCase) && !PosixAclNames.Contains(n)))
            throw new TableFileIo.RefusedException("a component carries an ACL model this check does not support");
        return names.Any(PosixAclNames.Contains);
    }

    private static IReadOnlyList<string> XattrNames(int fd)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var size = FListXattr(fd, null, 0);
            if (size < 0)
            {
                if (Marshal.GetLastPInvokeError() == Enotsup) return [];
                throw new TableFileIo.RefusedException("a component's extended attributes could not be read");
            }
            if (size == 0) return [];
            if (size > 1 << 20) throw new TableFileIo.RefusedException("a component's extended attributes could not be read");
            var buf = new byte[size];
            var got = FListXattr(fd, buf, size);
            if (got < 0 && Marshal.GetLastPInvokeError() == Erange) continue; // the list grew between the two calls
            if (got < 0) throw new TableFileIo.RefusedException("a component's extended attributes could not be read");
            return System.Text.Encoding.UTF8.GetString(buf, 0, (int)got).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
        throw new TableFileIo.RefusedException("a component's extended attributes could not be read");
    }

    // ---- the private-group exception (§13.0 as amended) ------------------------------------------------------------------

    /// <summary>What the user and group databases say about one group: its listed members and every user's uid and primary gid.</summary>
    internal sealed record AccountFacts(IReadOnlyList<string> GroupMembers, IReadOnlyList<(uint Uid, uint Gid)> Users);

    /// <summary>Test seam: replaces the database read (null facts = unreadable). Not reachable from arguments or the environment.</summary>
    internal static readonly AsyncLocal<Func<uint, AccountFacts?>?> AccountsForTests = new();

    /// <summary>Test seam: replaces the process's primary gid. Not reachable from arguments or the environment.</summary>
    internal static readonly AsyncLocal<uint?> ProcessGidForTests = new();

    /// <summary>
    /// Whether a group-writable component's group <paramref name="gid"/> is the process's own private group: it is the
    /// process's primary (effective) gid, its group entries list no members, and no account other than the process
    /// user's own has it as the primary group, read from verified account sources only (<see cref="ReadAccounts"/>).
    /// Only consulted for that gid. Unverified or unreadable sources refuse (fail closed), with their own text.
    /// </summary>
    internal static bool IsOwnPrivateGroup(uint gid)
    {
        if (gid != (ProcessGidForTests.Value ?? GetEgid())) return false;
        AccountFacts? facts;
        try
        {
            facts = (AccountsForTests.Value ?? ReadAccounts)(gid);
        }
        catch (TableFileIo.RefusedException e)
        {
            throw new TableFileIo.RefusedException($"a component is writable by group and its account sources are not verified: {e.Message}");
        }
        if (facts is null) throw new TableFileIo.RefusedException("a component is writable by group and the user and group databases could not be read");
        var self = GetEuid();
        return facts.GroupMembers.Count == 0 && facts.Users.All(u => u.Gid != gid || u.Uid == self);
    }

    // ---- the account sources (Sentinel code review of 6e009bb, must 2) ----------------------------------------------------
    // An NSS enumeration that ends normally does not prove every source was read, so none is used. The exception is
    // available only when the sources are a set whose records can all be read here, and each is read in full:
    //   * nsswitch.conf names only "files" and "systemd" for passwd, group and (if present) initgroups, with no [action];
    //   * "files": /etc/passwd and /etc/group read directly and completely; unreadable, malformed or compat (+/-) refuses;
    //   * "systemd" (nss-systemd): its record stores are empty or absent (userdb drop-in folders, systemd-homed's store),
    //     only the known userdb services are registered, and the gid is below 60001, under every id range nss-systemd
    //     allocates (homed 60001-60513, dynamic users 61184-65519, nobody 65534, containers 524288 and up).
    // Anything else refuses. Membership granted outside the account databases (SupplementaryGroups=, setgid programs, a
    // gshadow group password, id mappings) is root's configuration, inside the stated root trust boundary. The same rule
    // is in tools/tablegen/driver.py (account_facts).

    /// <summary>Test seam: the root the account sources are read under (default "/"). Not reachable from arguments or the environment.</summary>
    internal static readonly AsyncLocal<string?> AccountRootForTests = new();

    private static readonly string[] NssSources = ["files", "systemd"];
    internal static readonly string[] SystemdRecordStores =
        ["etc/userdb", "run/userdb", "run/host/userdb", "usr/local/lib/userdb", "usr/lib/userdb", "var/lib/systemd/home"];
    private static readonly string[] SystemdServices = ["io.systemd.DynamicUser", "io.systemd.Multiplexer", "io.systemd.NameServiceSwitch"];
    internal const uint SystemdFirstId = 60001;
    private const long MaxAccountFile = 16L << 20;

    /// <summary>
    /// The group's listed members and every account's uid and primary gid, from the verified sources above. Throws
    /// <see cref="TableFileIo.RefusedException"/> (its own text) when the sources are not that set or cannot be read in full.
    /// </summary>
    internal static AccountFacts? ReadAccounts(uint gid)
    {
        var root = AccountRootForTests.Value ?? "/";
        var dbs = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var raw in AccountFile(root, "etc/nsswitch.conf").Split('\n'))
        {
            var line = raw.Split('#', 2)[0].Trim();
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var key = line[..colon].Trim();
            if (key is not ("passwd" or "group" or "initgroups")) continue;
            if (!dbs.TryAdd(key, line[(colon + 1)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
                throw new TableFileIo.RefusedException($"nsswitch.conf names {key} twice");
        }
        foreach (var key in new[] { "passwd", "group" })
            if (!dbs.ContainsKey(key)) throw new TableFileIo.RefusedException($"nsswitch.conf has no {key} line");
        foreach (var (key, sources) in dbs)
            if (!sources.Contains("files") || sources.Any(x => !NssSources.Contains(x)))
                throw new TableFileIo.RefusedException($"nsswitch.conf {key}: {string.Join(' ', sources)} is not a verified account source set (files, systemd)");
        if (dbs.Values.Any(v => v.Contains("systemd")))
        {
            if (gid >= SystemdFirstId) throw new TableFileIo.RefusedException($"gid {gid} is in an id range nss-systemd allocates");
            foreach (var rel in SystemdRecordStores)
                if (ListOrNull(root, rel, $"the nss-systemd record store /{rel} could not be read") is { Length: > 0 })
                    throw new TableFileIo.RefusedException($"the nss-systemd record store /{rel} is not empty");
            var unknown = (ListOrNull(root, "run/systemd/userdb", "the userdb service folder could not be read") ?? [])
                .Where(n => !SystemdServices.Contains(n)).Order(StringComparer.Ordinal).ToList();
            if (unknown.Count > 0) throw new TableFileIo.RefusedException($"an unverified userdb service is registered: {string.Join(", ", unknown)}");
        }
        var users = AccountLines(root, "etc/passwd", 7).Select(p => (uint.Parse(p[2]), uint.Parse(p[3]))).ToList();
        var members = AccountLines(root, "etc/group", 4).Where(p => uint.Parse(p[2]) == gid)
            .SelectMany(p => p[3].Split(',', StringSplitOptions.RemoveEmptyEntries)).ToList();
        return new AccountFacts(members, users);
    }

    // Read through openat and read(2), not a FileStream: .NET's FileStream takes flock(LOCK_SH) on every file it opens for
    // reading, and the walk takes no lock of any kind (DESIGN-B r2 §4.5; found by the T-G1 syscall trace at build).
    private static string AccountFile(string root, string rel)
    {
        var path = Path.Combine(root, rel);
        var fd = OpenAt(-100, path, ORdOnly | OCloExec | ONonBlock, 0);
        if (fd < 0) throw new TableFileIo.RefusedException($"the account source /{rel} could not be read");
        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            if (!FStatOf(fd).IsRegular) throw new IOException("not a regular file");
            using var data = new MemoryStream();
            var buf = new byte[65536];
            while (true)
            {
                var n = ReadFd(fd, buf, buf.Length);
                if (n < 0)
                {
                    if (Marshal.GetLastPInvokeError() == 4 /* EINTR */) continue;
                    throw new IOException("read failed");
                }
                if (n == 0) break;
                data.Write(buf, 0, (int)n);
                if (data.Length > MaxAccountFile) throw new IOException("too large");
            }
            return new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetString(data.GetBuffer(), 0, (int)data.Length);
        }
        catch (Exception e) when (e is IOException or System.Text.DecoderFallbackException or TableFileIo.RefusedException)
        {
            throw new TableFileIo.RefusedException($"the account source /{rel} could not be read");
        }
    }

    private static string[]? ListOrNull(string root, string rel, string unreadable)
    {
        var path = Path.Combine(root, rel);
        try
        {
            return Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).OfType<string>().ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            return File.Exists(path) || Directory.Exists(path) ? throw new TableFileIo.RefusedException(unreadable) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new TableFileIo.RefusedException(unreadable);
        }
    }

    private static IEnumerable<string[]> AccountLines(string root, string rel, int fields)
    {
        var list = new List<string[]>();
        foreach (var raw in AccountFile(root, rel).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Trim().Length == 0 || line.StartsWith('#')) continue;
            if (line[0] is '+' or '-') throw new TableFileIo.RefusedException($"/{rel} has a compat (+/-) line; that source is not verified");
            var parts = line.Split(':');
            if (parts.Length != fields || !Digits(parts[2]) || (fields == 7 && !Digits(parts[3])))
                throw new TableFileIo.RefusedException($"/{rel} has a malformed line");
            list.Add(parts);
        }
        return list;
    }

    private static bool Digits(string s) => s.Length is > 0 and <= 10 && s.All(char.IsAsciiDigit) && ulong.Parse(s) <= uint.MaxValue;

    /// <summary>
    /// The generator's own rule for its final folder (§12.2): owned by the process user, and not writable by group or
    /// other (§13.0's mode rule). Read and search for group and other stay allowed, because CT104's container user reads
    /// the folder through the mount as "other", as it reads the root folder (0755) today.
    /// </summary>
    public void RequireOwnedBySelf()
    {
        var st = FStatOf(Fd);
        if (st.Uid != GetEuid()) throw new TableFileIo.RefusedException("the folder is not owned by this user");
        if ((st.Mode & Convert.ToUInt32("022", 8)) != 0) throw new TableFileIo.RefusedException("the folder is writable by group or other");
    }

    /// <summary>The device and inode of <paramref name="name"/> in this folder now (no link followed); null when absent.</summary>
    public (ulong Dev, ulong Ino)? IdentityOf(string name) => StatAt(name) is { } s ? (s.Dev, s.Ino) : null;

    // ---- reading ---------------------------------------------------------------------------------------------------------

    /// <summary>Whether a regular file <paramref name="name"/> exists here (no link followed).</summary>
    public bool FileExists(string name) => TableFileIo.PlainName(name) && StatAt(name) is { IsRegular: true };

    /// <summary>
    /// The bytes of the plain-named regular file <paramref name="name"/>: <c>openat(dirfd, name,
    /// O_RDONLY|O_NOFOLLOW|O_NONBLOCK|O_CLOEXEC)</c>, then <c>fstat</c> for a regular file and its size, at most
    /// <paramref name="maxBytes"/>, refused when it changes while read.
    /// </summary>
    public byte[] ReadBounded(string name, long maxBytes) => ReadBounded(name, maxBytes, out _);

    /// <summary>As <see cref="ReadBounded(string, long)"/>, with the file's last write time from the same descriptor.</summary>
    public byte[] ReadBounded(string name, long maxBytes, out DateTimeOffset lastWriteUtc)
    {
        if (!TableFileIo.PlainName(name)) throw new TableFileIo.RefusedException("not a plain file name");
        var (noFollow, _) = Flags();
        var fd = OpenAt(Fd, name, ORdOnly | ONonBlock | OCloExec | noFollow, 0);
        if (fd < 0) throw new TableFileIo.RefusedException(Marshal.GetLastPInvokeError() == Enoent ? "missing" : "could not be opened");
        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        var st = FStatOf(fd);
        if (!st.IsRegular) throw new TableFileIo.RefusedException("not a regular file");
        if (st.Size > maxBytes) throw new TableFileIo.RefusedException("over the size cap");
        lastWriteUtc = st.MTime;
        using var fs = new FileStream(handle, FileAccess.Read, 1, isAsync: false);
        return TableFileIo.ReadExactly(fs, st.Size);
    }

    /// <summary>
    /// The names of the regular files here, enumerated through <c>/proc/self/fd/&lt;fd&gt;</c> and each checked with
    /// <c>fstatat</c> (no link followed), with their sizes. Links and other kinds are left out.
    /// </summary>
    public IReadOnlyList<(string Name, long Size)> RegularFiles()
    {
        var list = new List<(string, long)>();
        foreach (var full in Directory.EnumerateFileSystemEntries(ProcPath))
        {
            var name = Path.GetFileName(full);
            if (StatAt(name) is { IsRegular: true } st) list.Add((name, st.Size));
        }
        return list;
    }

    // ---- writing (the generator only) ------------------------------------------------------------------------------------

    /// <summary>Called between a temporary file's sync and its rename; tests stop a write there.</summary>
    internal static readonly AsyncLocal<Action?> BeforeRenameForTests = new();

    /// <summary>
    /// Writes <paramref name="bytes"/> as <paramref name="name"/> (G10, §12.2): <c>openat(dirfd, tmp,
    /// O_WRONLY|O_CREAT|O_EXCL|O_NOFOLLOW|O_CLOEXEC, 0644)</c> (the unit's umask applies; the installed
    /// unit uses 0022, so CT104's container reads the files as "other", as it reads today's flat set), written and <c>fsync</c>ed, <c>renameat</c> over the name,
    /// then <c>fsync(dirfd)</c>. Refused when the folder's regular files would pass <paramref name="directoryCap"/> bytes in
    /// total (G11); the old file stays.
    /// </summary>
    public void WriteAtomic(string name, byte[] bytes, long directoryCap, Action? beforeRename = null)
    {
        if (!TableFileIo.PlainName(name)) throw new TableFileIo.RefusedException("not a plain file name");
        var others = RegularFiles().Where(f => f.Name != name).Sum(f => f.Size);
        if (others + bytes.LongLength > directoryCap) throw new TableFileIo.RefusedException("table directory over its size cap");
        var tmp = $"{name}.tmp-{Environment.ProcessId}-{Guid.NewGuid():N}";
        var (noFollow, _) = Flags();
        var renamed = false;
        var fd = OpenAt(Fd, tmp, OWrOnly | OCreat | OExcl | noFollow | OCloExec, Convert.ToInt32("644", 8));
        if (fd < 0) throw new TableFileIo.RefusedException("temporary file could not be created");
        try
        {
            using (var handle = new SafeFileHandle(fd, ownsHandle: true))
            {
                var done = 0;
                while (done < bytes.Length)
                {
                    var n = bytes.Length == 0 ? 0 : (int)WriteAt(fd, ref bytes[done], bytes.Length - done);
                    if (n <= 0) throw new TableFileIo.RefusedException("write failed");
                    done += n;
                }
                if (FSync(fd) != 0) throw new TableFileIo.RefusedException("sync failed");
            }
            beforeRename?.Invoke();
            BeforeRenameForTests.Value?.Invoke();
            if (RenameAt(Fd, tmp, Fd, name) != 0) throw new TableFileIo.RefusedException("rename failed");
            renamed = true;
            Sync();
        }
        finally
        {
            if (!renamed) UnlinkAt(Fd, tmp, 0);
        }
    }

    /// <summary>Deletes <paramref name="name"/> with <c>unlinkat</c> and syncs the folder; an absent name is not an error.</summary>
    public void Delete(string name)
    {
        if (!TableFileIo.PlainName(name)) throw new TableFileIo.RefusedException("not a plain file name");
        if (UnlinkAt(Fd, name, 0) != 0 && Marshal.GetLastPInvokeError() != Enoent) throw new TableFileIo.RefusedException("delete failed");
        Sync();
    }

    /// <summary>
    /// Deletes every temporary file a killed run left (sentinel:02400 R3), by the names <see cref="WriteAtomic"/> makes,
    /// enumerated through the handle. Call it only under <see cref="TryLock"/>, before anything is written.
    /// </summary>
    public int DeleteLeftoverTemporaryFiles()
    {
        var n = 0;
        foreach (var (name, _) in RegularFiles().Where(f => TableFileIo.IsTemporaryName(f.Name)))
        {
            if (UnlinkAt(Fd, name, 0) != 0 && Marshal.GetLastPInvokeError() != Enoent) throw new TableFileIo.RefusedException("delete failed");
            n++;
        }
        if (n > 0) Sync();
        return n;
    }

    /// <summary>
    /// The exclusive, non-blocking run lock on <paramref name="lockName"/>, opened with <c>openat(O_RDWR|O_CREAT|O_NOFOLLOW)</c>
    /// mode 0600 through this handle; null when another run holds it.
    /// </summary>
    public IDisposable? TryLock(string lockName = TableFileIo.LockName)
    {
        if (lockName != TableFileIo.LockName && !TableFileIo.PlainName(lockName)) throw new TableFileIo.RefusedException("not a plain file name");
        var (noFollow, _) = Flags();
        var fd = OpenAt(Fd, lockName, ORdWr | OCreat | noFollow | OCloExec, Convert.ToInt32("600", 8));
        if (fd < 0) throw new TableFileIo.RefusedException("lock file could not be opened");
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (!FStatOf(fd).IsRegular || FLock(fd, LockEx | LockNb) != 0)
        {
            handle.Dispose();
            return null;
        }
        return handle;
    }

    /// <summary><c>fsync</c> of the folder through its descriptor.</summary>
    public void Sync()
    {
        if (FSync(Fd) != 0) throw new TableFileIo.RefusedException("directory sync failed");
    }
}
