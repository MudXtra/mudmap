#!/usr/bin/python3 -I
"""The nightly driver of the component tables .

One run builds every library's table from its latest stable NuGet release through the generator's one-shot commands
(`table`, then `index` last), and writes nothing itself except its own dot-named files in the table directory:

  .tablegen-off              the off switch (security review A7): present, the run logs, exits 0 and writes nothing
  .tablegen-driver.lock      one driver run at a time, for the whole transaction (cross-review section 8)
  .tablegen-driver.inflight  the durable skip marker (security review G7), written and fsynced before each child
  .tablegen-driver.skip      which library a killed run was building, and for how many runs it is skipped

The server never opens these: it refuses every name that starts with a dot (TableFileIo.PlainName).

Order of a run (security review A1, security review section 4, security review section 4):
  1. the off switch, first;
  2. the table directory checked (U-5) and the driver lock taken;
  3. the generator's files checked against the sha256 the unit names (A1), before any child; a mismatch exits 2;
  4. passes, at most --max-passes: every needed version (dependency first), then every repository's release; a pass
     that changed no file, found no new need, hit no 64-need cap and had every child exit 0 is settled;
  5. each failed job retried once at the end; if that changed something the passes go on (within the cap);
  6. `index`, only for a settled set.

Every child runs alone, in its own process group, with an environment built from nothing (U-4), a scratch directory,
DOTNET_GCHeapHardLimit, a timeout (killed and reaped with its whole group) and capped output.

Exit codes: 0 settled and indexed (or off); 2 generator check failed (A1); 3 another run holds the lock, or the shared
lock of --exclusive-with is refused or was replaced; 4 the table directory or a setting is refused, or the table directory
moved during the run; 10 indexed, with libraries left for the next night; 11 not settled, no index.

The table directory is opened component by component from / (design r2 §13.0): every component owned by root or this
user and not writable by other, no link anywhere, no sticky exception; not writable by group either, unless the group is
this process's own private group (§13.0 as amended at integration: the component's gid is the process's primary gid, the
group lists no members, and no other user has it as primary group; unreadable user or group databases refuse). At the end of the run the directory's
name is re-checked through its parent's handle; a different device or inode exits 4 ("published path moved").

--exclusive-with <root> (design r2 §12.4, §13.2), used by the next unit beside the live one: before its own lock the
driver opens <root>/.tablegen-driver.lock read-only through a handle on <root> (the same ancestor rule), requires a regular
file owned by this user, mode 0600, link count 1, takes flock(LOCK_EX|LOCK_NB) on it (busy: exit 3), and then checks
that the name still holds the locked inode, once at once and again before the index is written (replaced: exit 3, no
index). The legacy driver at 28981e2 holds that lock for its whole run and never replaces it, so the two never overlap.
That file is on the "never delete or replace" list (tools/tablegen/README.md).
"""

import argparse
import errno
import fcntl
import hashlib
import json
import os
import re
import selectors
import shutil
import signal
import stat
import subprocess
import sys
import tempfile
import time

# The manifest's repositories in its own order (src/MudMaps.Tables/ComponentManifest.cs), dependency first: the core
# library is first and every other library depends only on it. test_driver.py asserts the list equals the manifest.
REPOS = [
    "MudBlazor/MudBlazor",
    "fgilde/MudBlazor.Extensions",
    "CodeBeamOrg/CodeBeam.MudBlazor.Extensions",
    "MudXtra/MudX",
    "MudBlazor/TryMudBlazor",
    "danheron/Heron.MudCalendar",
    "MudBlazor/Templates",
    "0phois/MudBlazor.StaticInput",
    "CodeBeamOrg/UltimateAuth",
    "fgilde/MudExRichTextEditor",
    "MudXtra/LottiePlayer",
    "MudBlazor/MudBlazor.Icons",
    "MyNihongo/MudBlazor.Markdown",
]
CORE = "MudBlazor/MudBlazor"

OK, A1_FAILED, BUSY, REFUSED, PARTIAL, UNSETTLED = 0, 2, 3, 4, 10, 11

# The generator's exit codes (src/MudMaps.TableGen/Program.cs): 2 is transient while settling, 3 is final for the round.
GEN_OK, GEN_UNKNOWN, GEN_REFUSED = 0, 2, 3
MAX_NEED_LINES = 64  # TableGenCommand.MaxNeedLines: a child printing this many may have more (saturated)

OFF_NAME = ".tablegen-off"
LOCK_NAME = ".tablegen-driver.lock"
INFLIGHT_NAME = ".tablegen-driver.inflight"
SKIP_NAME = ".tablegen-driver.skip"
SUMS_NAME = "SHA256SUMS"
GEN_EXE = "MudMaps.TableGen"

STABLE = re.compile(r"(0|[1-9][0-9]{0,8})(\.(0|[1-9][0-9]{0,8})){2,3}")  # security review N-6
HEX64 = re.compile(r"[0-9a-f]{64}")
SUM_LINE = re.compile(r"([0-9a-f]{64})  ([A-Za-z0-9._+-]+(?:/[A-Za-z0-9._+-]+)*)")
CHECKED_AT = re.compile(rb'"checkedAt":"[^"]*"')
TABLE_FILE = re.compile(r"[^.][^/]*\.api\.json")
MAX_TABLE_BYTES = 8 << 20
MAX_SUMS_BYTES = 1 << 20
MAX_SKIP_BYTES = 4096
MAX_SKIP_RUNS = 8


def log(msg):
    print(msg, flush=True)


def printable(data, limit):
    """Child output for the journal: control characters replaced, cut at the cap (the log cap)."""
    text = data[:limit].decode("utf-8", "replace")
    text = "".join(c if c == "\n" or (c.isprintable() and c != "\x7f") else "?" for c in text)
    return text + ("\n[cut]" if len(data) > limit else "")


# ---- files ------------------------------------------------------------------------------------------------------------

def read_bounded(dirfd, name, cap):
    """A regular file in the directory, never through a link, refused past the cap."""
    fd = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_CLOEXEC, dir_fd=dirfd)
    try:
        if not stat.S_ISREG(os.fstat(fd).st_mode):
            raise OSError(errno.EINVAL, "not a regular file")
        chunks, size = [], 0
        while True:
            b = os.read(fd, 65536)
            if not b:
                return b"".join(chunks)
            size += len(b)
            if size > cap:
                raise OSError(errno.EFBIG, "over the cap")
            chunks.append(b)
    finally:
        os.close(fd)


def write_durable(dirfd, name, data):
    """Written to a temporary name, fsynced, renamed, and the directory fsynced: present whole or not at all."""
    tmp = name + ".new"
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC | os.O_NOFOLLOW | os.O_CLOEXEC, 0o600, dir_fd=dirfd)
    try:
        os.write(fd, data)
        os.fsync(fd)
    finally:
        os.close(fd)
    os.rename(tmp, name, src_dir_fd=dirfd, dst_dir_fd=dirfd)
    os.fsync(dirfd)


def remove_durable(dirfd, name):
    try:
        os.unlink(name, dir_fd=dirfd)
    except FileNotFoundError:
        return
    os.fsync(dirfd)


def check_directory(path):
    """U-5: an absolute path, an existing directory owned by this user, with no link anywhere on it."""
    if not os.path.isabs(path) or os.path.normpath(path) != path:
        raise ValueError("not an absolute, normal path")
    cur = "/"
    for part in path.strip("/").split("/"):
        cur = os.path.join(cur, part)
        if stat.S_ISLNK(os.lstat(cur).st_mode):
            raise ValueError("a component is a link")
    st = os.lstat(path)
    if not stat.S_ISDIR(st.st_mode):
        raise ValueError("not a directory")
    if st.st_uid != os.getuid():
        raise ValueError("not owned by this user")


def open_strict(path, walk=None):
    """§13.0: the directory opened component by component from / without following a link, each component owned by root
    or this user and not writable by other (no sticky exception), nor by group unless the group is the process's own private
    group (own_private_group). The one exception is option B's allowance on the first component / (root_allowance).
    Returns (parent fd, directory fd, final name); the caller closes both. When walk is a dict, walk["allowance"] is set
    to "used" or "not used" and walk["components"] lists (dev, ino, uid, gid, mode) per component, / first."""
    if not os.path.isabs(path) or os.path.normpath(path) != path or path == "/":
        raise ValueError("not an absolute, normal path")
    flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC
    fd = os.open("/", flags)
    parent = None
    if walk is not None:
        walk["allowance"] = "not used"
        walk["components"] = []
    try:
        check_component(fd, first=True, walk=walk)
        for part in path.strip("/").split("/"):
            try:
                nxt = os.open(part, flags, dir_fd=fd)
            except OSError as e:
                raise ValueError("a component is missing, a link or not a directory") from e
            if parent is not None:
                os.close(parent)
            parent, fd = fd, nxt
            check_component(fd, walk=walk)
        return parent, fd, os.path.basename(path)
    except BaseException:
        os.close(fd)
        if parent is not None:
            os.close(parent)
        raise


# POSIX ACLs (security review of 6e009bb, must 1). An entry's effective rights are masked by the ACL mask, and
# stat reports the mask as the group bits: no named user or group can write a component whose group bits lack w. A
# group-writable component that carries an extended (or default) ACL may grant write to principals other than its owning
# group, so it is refused whatever its group. Any other ACL model (NFSv4, richacl) is not reflected in the mode bits and
# is refused on every component (explicit unsupported-ACL policy).
POSIX_ACL_NAMES = ("system.posix_acl_access", "system.posix_acl_default")


def acl_present(fd):
    """True when the component carries a POSIX extended or default ACL; refuses any other ACL model or an unreadable list."""
    try:
        names = os.listxattr(fd)
    except OSError as e:
        if e.errno in (errno.ENOTSUP, errno.EOPNOTSUPP):
            return False
        raise ValueError("a component's extended attributes could not be read") from e
    if any(n.startswith("system.") and "acl" in n.lower() and n not in POSIX_ACL_NAMES for n in names):
        raise ValueError("a component carries an ACL model this check does not support")
    return any(n in POSIX_ACL_NAMES for n in names)


def check_component(fd, first=False, walk=None):
    st = os.fstat(fd)
    if not stat.S_ISDIR(st.st_mode):
        raise ValueError("a component is not a directory")
    if walk is not None:
        walk["components"].append((st.st_dev, st.st_ino, st.st_uid, st.st_gid, stat.S_IMODE(st.st_mode)))
    if st.st_uid not in (0, os.getuid()):
        if not first:
            raise ValueError("a component is not owned by root or this user")
        reason, used = root_allowance(fd, st.st_uid)
        if reason is not None:
            raise ValueError(f"a component is not owned by root or this user (/ allowance: {reason})")
        log(f"ancestor rule: / is owned by the overflow uid {st.st_uid} in a single-uid user namespace "
            f"(uid_map {used[0]} {used[1]} {used[2]}); its real owner is not checked here "
            f"(option B: checked only by the Q6 preflight)")
        if walk is not None:
            walk["allowance"] = "used"
            walk["uid_map"] = used
    acl = acl_present(fd)
    if st.st_mode & 0o002:
        raise ValueError("a component is writable by group or other")
    if st.st_mode & 0o020:
        if acl:
            raise ValueError("a component is writable by group and carries an extended ACL")
        if not own_private_group(st.st_gid):
            raise ValueError("a component is writable by group or other")


def process_gid():
    """The process's primary (effective) gid. A function so tests can change it."""
    return os.getegid()


# ---- option B: the allowance on / (DESIGN-B r1 §1 as r2 §1 corrects it; owner decision 2026-12-11) ------------------------------
# Inside the table units' sandbox (a user namespace that maps only this user), the real / shows its owner as the overflow
# uid. / is then accepted only when all of these hold; any doubt refuses, nothing is retried and no default applies:
#   identity  uid == euid and gid == egid, on x86-64;
#   A1        /proc/self/uid_map is exactly one line "euid euid 1";
#   A2        /proc/self/gid_map is exactly one line "egid egid 1";
#   A3        /proc/sys/kernel/overflowuid is one number, not 0, not the euid, and equal to /'s owner;
#   A4        / is a read-only mount in this namespace (fstatvfs ST_RDONLY on the open descriptor).
# It cannot tell root from any other account that is not this user: all of them read as the overflow uid here. The real
# owner of / is checked only by the Q6 preflight on the host (tools/tablegen/README.md, "Not checked at a nightly start").
# Every later component keeps the unchanged rule; the allowance never looks at what lies below /. The same rule, with the
# same cases (ancestor-allowance-cases.json), is in src/MudMaps.Tables/TableDirectoryHandle.cs.
# Test seams (module attributes; no argument and no environment variable reaches them):
PROC_ROOT = "/proc"
PROC_MAX = 4096


def proc_read(fd, n):
    return os.read(fd, n)


def root_mount_flags(fd):
    return os.fstatvfs(fd).f_flag


def process_ids():
    return os.getuid(), os.geteuid(), os.getgid(), os.getegid()


def machine():
    return os.uname().machine


U32 = re.compile(rb"[0-9]{1,10}")


def _proc_file(rel):
    """The whole file, read to EOF through one descriptor; more than PROC_MAX bytes refuses. EINTR is retried by
    Python itself (PEP 475); any other error refuses."""
    try:
        fd = os.open(os.path.join(PROC_ROOT, rel), os.O_RDONLY | os.O_CLOEXEC)
    except OSError:
        return None, f"{rel} could not be opened"
    try:
        data = b""
        while True:
            try:
                b = proc_read(fd, PROC_MAX + 1 - len(data))
            except OSError:
                return None, f"{rel} could not be read"
            if not b:
                return data, None
            data += b
            if len(data) > PROC_MAX:
                return None, f"{rel} is longer than {PROC_MAX} bytes"
    finally:
        os.close(fd)


def _one_line(data, rel, fields):
    """Exactly one line ending in a newline, with exactly `fields` decimal fields, each at most 4294967295."""
    if not data.endswith(b"\n") or data.count(b"\n") != 1:
        return None, f"{rel} is not exactly one line"
    parts = data[:-1].split()
    if len(parts) != fields:
        return None, f"{rel} does not have {fields} field(s)"
    if not all(U32.fullmatch(p) and int(p) <= 0xFFFFFFFF for p in parts):
        return None, f"{rel} has a field that is not a 32-bit decimal number"
    return [int(p) for p in parts], None


def root_allowance(fd, owner):
    """(None, uid_map fields) when / (owned by `owner`, open as fd) may be accepted; (reason, None) otherwise."""
    if machine() != "x86_64":
        return "architecture not supported", None
    uid, euid, gid, egid = process_ids()
    if uid != euid:
        return "uid is not euid", None
    if gid != egid:
        return "gid is not egid", None
    maps = {}
    for rel, want in (("self/uid_map", euid), ("self/gid_map", egid)):
        data, why = _proc_file(rel)
        if why:
            return why, None
        line, why = _one_line(data, rel, 3)
        if why:
            return why, None
        if line != [want, want, 1]:
            return f"{rel} is not the single identity line of this process", None
        maps[rel] = line
    data, why = _proc_file("sys/kernel/overflowuid")
    if why:
        return why, None
    line, why = _one_line(data, "sys/kernel/overflowuid", 1)
    if why:
        return why, None
    overflow = line[0]
    if overflow == 0 or overflow == euid:
        return "the overflow uid is 0 or this user", None
    if owner != overflow:
        return "/ is not owned by the overflow uid", None
    try:
        flags = root_mount_flags(fd)
    except OSError:
        return "fstatvfs failed", None
    if not flags & os.ST_RDONLY:
        return "/ is not a read-only mount here", None
    return None, tuple(maps["self/uid_map"])


# The account sources (security review of 6e009bb, must 2). An NSS enumeration that ends normally does not prove
# every source was read, so the exception does not use one. It is available only when the sources are a set whose
# records can all be read here, and every one of them is read in full:
#   * nsswitch.conf names only "files" and "systemd" for passwd, group and (if present) initgroups, with no [action];
#   * "files": /etc/passwd and /etc/group, read directly and completely; an unreadable file, a malformed line or a
#     compat (+/-) line refuses;
#   * "systemd" (nss-systemd): its record stores must be empty or absent (the userdb drop-in folders and systemd-homed's
#     store), only the known userdb services may be registered, and the gid must be below 60001, under every id range
#     nss-systemd allocates (homed 60001-60513, dynamic users 61184-65519, nobody 65534, containers 524288 and up).
# Anything else refuses. Group membership granted outside the account databases (a unit's SupplementaryGroups=, a
# setgid program, a group password in gshadow, an id mapping) is configuration by root, inside the stated root trust
# boundary; root and the same uid are trusted (tools/tablegen/README.md).
ACCOUNT_ROOT = "/"  # tests replace it with a fake root holding etc/, run/, usr/ and var/
NSS_SOURCES = {"files", "systemd"}
SYSTEMD_RECORD_STORES = ("etc/userdb", "run/userdb", "run/host/userdb", "usr/local/lib/userdb", "usr/lib/userdb",
                         "var/lib/systemd/home")
SYSTEMD_SERVICES = {"io.systemd.DynamicUser", "io.systemd.Multiplexer", "io.systemd.NameServiceSwitch"}
SYSTEMD_FIRST_ID = 60001


def _account_file(rel):
    try:
        with open(os.path.join(ACCOUNT_ROOT, rel), encoding="utf-8") as f:
            text = f.read((16 << 20) + 1)
            if len(text) > (16 << 20):
                raise OSError("too large")
            return text
    except (OSError, UnicodeDecodeError) as e:
        raise ValueError(f"the account source /{rel} could not be read") from e


def _id(text):
    return re.fullmatch(r"[0-9]{1,10}", text) is not None and int(text) <= 0xFFFFFFFF


def _account_lines(rel, fields):
    lines = []
    for raw in _account_file(rel).split("\n"):
        line = raw.rstrip("\r")
        if not line.strip() or line.startswith("#"):
            continue
        if line[0] in "+-":
            raise ValueError(f"/{rel} has a compat (+/-) line; that source is not verified")
        parts = line.split(":")
        if len(parts) != fields or not _id(parts[2]) or (fields == 7 and not _id(parts[3])):
            raise ValueError(f"/{rel} has a malformed line")
        lines.append(parts)
    return lines


def account_facts(gid):
    """(the group's listed members, [(uid, primary gid)] of every account) from the verified sources; refuses
    (ValueError, its own text) when the sources are not the verified set or cannot be read in full. A function so tests
    can replace it."""
    dbs = {}
    for raw in _account_file("etc/nsswitch.conf").split("\n"):
        line = raw.split("#", 1)[0].strip()
        key, sep, rest = line.partition(":")
        if sep and key.strip() in ("passwd", "group", "initgroups"):
            if key.strip() in dbs:
                raise ValueError(f"nsswitch.conf names {key.strip()} twice")
            dbs[key.strip()] = rest.split()
    for key in ("passwd", "group"):
        if key not in dbs:
            raise ValueError(f"nsswitch.conf has no {key} line")
    for key, sources in dbs.items():
        if "files" not in sources or any(s not in NSS_SOURCES for s in sources):
            raise ValueError(f"nsswitch.conf {key}: {' '.join(sources)} is not a verified account source set (files, systemd)")
    if any("systemd" in sources for sources in dbs.values()):
        if gid >= SYSTEMD_FIRST_ID:
            raise ValueError(f"gid {gid} is in an id range nss-systemd allocates")
        for rel in SYSTEMD_RECORD_STORES:
            try:
                if os.listdir(os.path.join(ACCOUNT_ROOT, rel)):
                    raise ValueError(f"the nss-systemd record store /{rel} is not empty")
            except FileNotFoundError:
                continue
            except OSError as e:
                raise ValueError(f"the nss-systemd record store /{rel} could not be read") from e
        try:
            services = os.listdir(os.path.join(ACCOUNT_ROOT, "run/systemd/userdb"))
        except FileNotFoundError:
            services = []
        except OSError as e:
            raise ValueError("the userdb service folder could not be read") from e
        unknown = sorted(set(services) - SYSTEMD_SERVICES)
        if unknown:
            raise ValueError(f"an unverified userdb service is registered: {', '.join(unknown)}")
    users = [(int(p[2]), int(p[3])) for p in _account_lines("etc/passwd", 7)]
    members = [m for p in _account_lines("etc/group", 4) if int(p[2]) == gid for m in p[3].split(",") if m]
    return members, users


def own_private_group(gid):
    """§13.0 as amended: a group-writable component is allowed only in the process's own private group. Only that gid
    reads the account sources; unverified or unreadable sources refuse (fail closed)."""
    if gid != process_gid():
        return False
    try:
        facts = account_facts(gid)
    except ValueError as e:
        raise ValueError(f"a component is writable by group and its account sources are not verified: {e}") from e
    if facts is None:
        raise ValueError("a component is writable by group and the user and group databases could not be read")
    members, users = facts
    me = os.geteuid()
    return not members and all(u == me for u, g in users if g == gid)


def same_inode(dirfd, name, fd):
    """Whether name in dirfd (not followed) is the inode fd holds."""
    try:
        a = os.stat(name, dir_fd=dirfd, follow_symlinks=False)
    except FileNotFoundError:
        return False
    b = os.fstat(fd)
    return (a.st_dev, a.st_ino) == (b.st_dev, b.st_ino)


class LockRefused(Exception):
    pass


def lock_owner():
    """The uid the shared lock must belong to: this user (the live unit's, the same user on main)."""
    return os.getuid()


def exclusive_lock(root, before_flock=None):
    """§13.2 steps 1-5: (root fd, lock fd) with the shared lock held; LockRefused (exit 3) when it is busy, missing,
    not a regular file owned by this user with mode 0600 and one link, or replaced after it was locked."""
    parent, rootfd, _ = open_strict(root)
    os.close(parent)
    try:
        try:
            lockfd = os.open(LOCK_NAME, os.O_RDONLY | os.O_NOFOLLOW | os.O_CLOEXEC, dir_fd=rootfd)
        except OSError as e:
            raise LockRefused(f"the shared lock could not be opened: {e.strerror}") from e
        try:
            st = os.fstat(lockfd)
            if not stat.S_ISREG(st.st_mode):
                raise LockRefused("the shared lock is not a regular file")
            if st.st_uid != lock_owner():
                raise LockRefused("the shared lock is not owned by this user")
            if stat.S_IMODE(st.st_mode) != 0o600:
                raise LockRefused("the shared lock's mode is not 0600")
            if st.st_nlink != 1:
                raise LockRefused("the shared lock has more than one link")
            if before_flock:
                before_flock()
            try:
                fcntl.flock(lockfd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError as e:
                raise LockRefused("busy: the live table unit holds the shared lock") from e
            if not same_inode(rootfd, LOCK_NAME, lockfd):
                raise LockRefused("the shared lock was replaced")
            log(f"shared lock {LOCK_NAME} held: dev:inode {st.st_dev}:{st.st_ino}")
            return rootfd, lockfd
        except BaseException:
            os.close(lockfd)
            raise
    except BaseException:
        os.close(rootfd)
        raise


def fingerprint(dirfd):
    """The table files as the next pass will see them, without the check time each run stamps."""
    out = {}
    for name in sorted(os.listdir(dirfd)):
        if TABLE_FILE.fullmatch(name):
            try:
                out[name] = hashlib.sha256(CHECKED_AT.sub(b"", read_bounded(dirfd, name, MAX_TABLE_BYTES))).hexdigest()
            except OSError as e:
                out[name] = f"unreadable {e.errno}"
    return out


# ---- the generator check (A1) -----------------------------------------------------------------------------------------

def verify_generator(gen_dir, expected):
    """The generator's SHA256SUMS hashes to the value the unit names, and every file there is exactly what it lists."""
    if not HEX64.fullmatch(expected):
        raise ValueError("the expected sha256 is not 64 lower-case hex")
    check_directory(gen_dir)
    dirfd = os.open(gen_dir, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC)
    try:
        sums = read_bounded(dirfd, SUMS_NAME, MAX_SUMS_BYTES)
    finally:
        os.close(dirfd)
    if hashlib.sha256(sums).hexdigest() != expected:
        raise ValueError(f"{SUMS_NAME} does not hash to the expected sha256")
    listed = {}
    for line in sums.decode("ascii").splitlines():
        m = SUM_LINE.fullmatch(line)
        if not m or ".." in m.group(2).split("/") or m.group(2) in listed:
            raise ValueError("a line of SHA256SUMS is refused")
        listed[m.group(2)] = m.group(1)
    found = set()
    for base, dirs, files in os.walk(gen_dir, followlinks=False):
        for name in dirs + files:
            full = os.path.join(base, name)
            st = os.lstat(full)
            if stat.S_ISLNK(st.st_mode):
                raise ValueError("a link in the generator folder")
            if stat.S_ISREG(st.st_mode):
                rel = os.path.relpath(full, gen_dir)
                if rel != SUMS_NAME:
                    found.add(rel)
            elif not stat.S_ISDIR(st.st_mode):
                raise ValueError("an entry that is not a file or a directory")
    if found != set(listed):
        raise ValueError("the generator folder's files differ from SHA256SUMS")
    for rel, want in listed.items():
        h = hashlib.sha256()
        with open(os.path.join(gen_dir, rel), "rb") as f:
            for b in iter(lambda: f.read(1 << 20), b""):
                h.update(b)
        if h.hexdigest() != want:
            raise ValueError("a generator file does not match SHA256SUMS")
    if GEN_EXE not in listed:
        raise ValueError("no generator executable")


# ---- one child --------------------------------------------------------------------------------------------------------

class Result:
    def __init__(self, rc, out, err, timed_out, cut, out_cut=False):
        self.rc, self.out, self.err, self.timed_out, self.cut, self.out_cut = rc, out, err, timed_out, cut, out_cut


def child_env(scratch, heap_bytes):
    """U-4: nothing inherited; only these keys."""
    return {
        "PATH": "/usr/bin:/bin",
        "HOME": scratch,
        "TMPDIR": scratch,
        "LANG": "C.UTF-8",
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "DOTNET_NOLOGO": "1",
        "DOTNET_gcServer": "0",
        "DOTNET_GCHeapHardLimit": format(heap_bytes, "x"),
    }


def stop(p, grace):
    """A timed-out child: SIGTERM to its group, then SIGKILL after the grace; the leader is reaped either way."""
    try:
        os.killpg(p.pid, signal.SIGTERM)
    except ProcessLookupError:
        pass
    try:
        p.wait(timeout=grace)
    except subprocess.TimeoutExpired:
        try:
            os.killpg(p.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        p.wait()


def kill_stragglers(pgid):
    """Whatever the child left in its group (its leader already reaped) is killed."""
    try:
        os.killpg(pgid, signal.SIGKILL)
    except ProcessLookupError:
        pass


def run_child(argv, timeout, heap_bytes, log_cap, scratch_root):
    """Runs alone in its own group; killed with its whole group at the timeout; the group is always reaped and killed."""
    scratch = tempfile.mkdtemp(prefix="tablegen-child-", dir=scratch_root)
    try:
        p = subprocess.Popen(argv, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                             env=child_env(scratch, heap_bytes), cwd=scratch, start_new_session=True, close_fds=True)
        bufs = {p.stdout: bytearray(), p.stderr: bytearray()}
        cut = False
        out_cut = False
        sel = selectors.DefaultSelector()
        for f in bufs:
            os.set_blocking(f.fileno(), False)
            sel.register(f, selectors.EVENT_READ)
        deadline = time.monotonic() + timeout
        timed_out = False
        exited_at = None
        while sel.get_map():
            now = time.monotonic()
            if now >= deadline:
                timed_out = p.poll() is None
                break
            if exited_at is None and p.poll() is not None:
                exited_at = now
            if exited_at is not None and now - exited_at > 2:
                break  # the child is gone; whatever still holds its pipes is its group, killed below
            for key, _ in sel.select(timeout=0.2):
                try:
                    b = os.read(key.fileobj.fileno(), 65536)
                except BlockingIOError:
                    continue
                if not b:
                    sel.unregister(key.fileobj)
                    continue
                buf = bufs[key.fileobj]
                room = log_cap - len(buf)
                if room > 0:
                    buf += b[:room]
                if len(b) > room:
                    cut = True
                    out_cut = out_cut or key.fileobj is p.stdout
        sel.close()
        if not timed_out and p.poll() is None:
            # Both pipes closed (or the read loop left) with the child still alive: the deadline still holds until it exits.
            try:
                p.wait(timeout=max(0.0, deadline - time.monotonic()))
            except subprocess.TimeoutExpired:
                timed_out = True
        if timed_out:
            stop(p, 5)
        rc = p.wait()
        kill_stragglers(p.pid)
        for f in bufs:
            f.close()
        return Result(None if timed_out else rc, bytes(bufs[p.stdout]), bytes(bufs[p.stderr]), timed_out, cut, out_cut)
    finally:
        shutil.rmtree(scratch, ignore_errors=True)


def parse_needs(out):
    """The child's standard output: only `needs <manifest repository> <stable version>` lines, at most 64; else garbage."""
    try:
        text = out.decode("ascii")
    except UnicodeDecodeError:
        return None
    needs = []
    for line in text.splitlines():
        parts = line.split(" ")
        if len(parts) != 3 or parts[0] != "needs" or parts[1] not in REPOS or not STABLE.fullmatch(parts[2]):
            return None
        needs.append((parts[1], parts[2]))
    if len(needs) > MAX_NEED_LINES or (text and not text.endswith("\n")):
        return None
    return needs


# ---- the run ----------------------------------------------------------------------------------------------------------

class Driver:
    def __init__(self, a, dirfd):
        self.a = a
        self.dirfd = dirfd
        self.before_index = None  # the --exclusive-with recheck (§13.2 step 6)
        self.exe = os.path.join(a.generator, GEN_EXE)
        self.deadline = time.monotonic() + a.deadline_minutes * 60
        self.skip_state = {}
        self.skipped = set()
        self.children = 0

    # The durable skip marker (G7).
    def load_skips(self):
        try:
            data = json.loads(read_bounded(self.dirfd, SKIP_NAME, MAX_SKIP_BYTES))
            if not isinstance(data, dict):
                raise ValueError
            for repo, v in data.items():
                if repo in REPOS and isinstance(v, dict) and all(isinstance(v.get(k), int) and 0 <= v[k] <= 64 for k in ("strikes", "skip")):
                    self.skip_state[repo] = {"strikes": v["strikes"], "skip": v["skip"]}
        except FileNotFoundError:
            pass
        except (OSError, ValueError):
            log("driver skip state not read; no library is skipped for it")
        try:
            inflight = json.loads(read_bounded(self.dirfd, INFLIGHT_NAME, MAX_SKIP_BYTES))
        except FileNotFoundError:
            inflight = None
        except (OSError, ValueError):
            inflight = {}
        if inflight is not None:
            repo = inflight.get("repo") if isinstance(inflight, dict) else None
            if repo in REPOS:
                s = self.skip_state.setdefault(repo, {"strikes": 0, "skip": 0})
                s["strikes"] = min(s["strikes"] + 1, 64)
                s["skip"] = min(2 ** (s["strikes"] - 1), MAX_SKIP_RUNS)
                log(f"the previous run stopped while building {repo}; it is skipped for {s['skip']} run(s)")
            else:
                log("the previous run stopped during a child that names no library; nothing is skipped for it")
            self.save_skips()
            remove_durable(self.dirfd, INFLIGHT_NAME)
        for repo, s in self.skip_state.items():
            if s["skip"] > 0:
                s["skip"] -= 1
                self.skipped.add(repo)
                log(f"skipped this run: {repo} (a previous run stopped while building it)")
        self.save_skips()

    def save_skips(self):
        live = {r: s for r, s in self.skip_state.items() if s["strikes"] or s["skip"]}
        if live:
            write_durable(self.dirfd, SKIP_NAME, json.dumps(live, sort_keys=True).encode())
        else:
            remove_durable(self.dirfd, SKIP_NAME)

    def cleared(self, repo):
        if repo in self.skip_state:
            del self.skip_state[repo]
            self.save_skips()

    def remaining(self):
        return self.deadline - time.monotonic()

    def run(self, job):
        """One child: (repo, None) is a release table, (repo, version) a version table, None the index."""
        if job is None:
            args, name, repo = ["index", "--out", self.a.tables], "index", None
        else:
            repo, ver = job
            args = ["table", "--out", self.a.tables, "--repo", repo, "--slot", "release" if ver is None else "version"]
            if ver is not None:
                args += ["--version", ver]
            args += ["--file-timeout-seconds", str(self.a.file_timeout)]
            name = f"{repo} {ver or 'release'}"
        timeout = min(self.a.child_timeout, self.remaining())
        write_durable(self.dirfd, INFLIGHT_NAME, json.dumps({"repo": repo, "job": name}).encode())
        t0 = time.monotonic()
        r = run_child([self.exe] + args, timeout, self.a.heap_mb << 20, self.a.log_cap, self.a.scratch)
        remove_durable(self.dirfd, INFLIGHT_NAME)
        self.children += 1
        # A standard output cut at the cap is not read: what was kept may parse, but it is not what the child said.
        needs = (None if r.out_cut else parse_needs(r.out)) if r.rc == GEN_OK else []
        state = ("timeout" if r.timed_out else "garbage" if needs is None else f"exit {r.rc}")
        log(f"child {self.children}: {name}: {state} in {time.monotonic() - t0:.1f}s"
            + (f", {len(needs)} needs" if needs else "") + (" (output cut)" if r.cut else ""))
        if r.err and (r.rc != GEN_OK or r.timed_out or needs is None):
            for line in printable(r.err, self.a.log_cap).splitlines()[:40]:
                log(f"  | {line}")
        return r, needs

    def can_start(self):
        # A child is started only when its whole timeout fits before the deadline.
        return self.remaining() >= self.a.child_timeout

    def build(self):
        """The passes, then one retry of each failed job; (settled, failed jobs)."""
        version_jobs, known = [], set()
        failed, retried = {}, set()  # a failed job is dropped from the rest of the round
        releases = [(r, None) for r in REPOS if r not in self.skipped]
        passes = 0

        def take(needs):
            new = 0
            for need in needs:
                if need not in known and need[0] not in self.skipped:
                    known.add(need)
                    version_jobs.append(need)
                    new += 1
            return new

        while True:
            settled = False
            while passes < self.a.max_passes:
                passes += 1
                before = fingerprint(self.dirfd)
                transient, saturated, new = [], False, 0
                # Needed versions first, the core's before the others', then every repository's release.
                order = sorted(version_jobs, key=lambda j: REPOS.index(j[0])) + releases
                for job in order:
                    if job in failed:
                        continue
                    if not self.can_start():
                        log("the run cap is reached; no more children start")
                        return False, failed
                    r, needs = self.run(job)
                    if r.timed_out or needs is None:
                        failed[job] = "timeout" if r.timed_out else "garbage"
                    elif r.rc == GEN_UNKNOWN:
                        transient.append(job)  # tolerated while settling: run again next pass
                    elif r.rc != GEN_OK:
                        failed[job] = f"exit {r.rc}"  # exit 3 (and anything else) is final for the round
                    else:
                        if job[1] is None:
                            self.cleared(job[0])
                        saturated |= len(needs) >= MAX_NEED_LINES
                        new += take(needs)
                changed = fingerprint(self.dirfd) != before
                log(f"pass {passes}: {new} new needs, files changed={int(changed)}, saturated={int(saturated)}, "
                    f"exit 2={len(transient)}, failed={len(failed)}")
                if not changed and new == 0 and not saturated:
                    # Nothing moved: a job still exiting 2 will not settle by itself.
                    for job in transient:
                        failed[job] = "exit 2"
                    settled = True
                    break
                if passes == self.a.max_passes:
                    for job in transient:
                        failed[job] = "exit 2"
            if not settled:
                log(f"not settled after {passes} passes")
                return False, failed
            to_retry = [j for j in failed if j not in retried]
            if not to_retry:
                return True, failed
            log("retrying once: " + "; ".join(f"{j[0]} {j[1] or 'release'}" for j in to_retry))
            progressed = False
            for job in to_retry:
                retried.add(job)
                if not self.can_start():
                    log("the run cap is reached; no more children start")
                    return False, failed
                r, needs = self.run(job)
                if r.rc == GEN_OK and needs is not None:
                    del failed[job]
                    progressed = True
                    if job[1] is None:
                        self.cleared(job[0])
                    take(needs)
            if not progressed:
                return True, failed
            # Something changed: the passes go on to settle it (and fail closed at the pass cap).


def parse_args(argv):
    p = argparse.ArgumentParser(prog="driver.py", description="Build the component tables once.")
    p.add_argument("--tables", required=True, help="the table directory (a setting of the unit; never created here)")
    p.add_argument("--generator", required=True, help="the published generator folder (holds SHA256SUMS)")
    p.add_argument("--generator-sha256", required=True, help="sha256 of the generator's SHA256SUMS (A1)")
    p.add_argument("--scratch", default=None, help="where children's scratch directories go (default: $TMPDIR or /tmp)")
    p.add_argument("--deadline-minutes", type=float, default=20)
    p.add_argument("--child-timeout", type=float, default=300, help="seconds; covers a 180 s archive stall")
    p.add_argument("--file-timeout", type=int, default=120)
    p.add_argument("--max-passes", type=int, default=8)
    p.add_argument("--heap-mb", type=int, default=1024, help="DOTNET_GCHeapHardLimit per child")
    p.add_argument("--log-cap", type=int, default=64 * 1024, help="bytes kept of each child stream")
    p.add_argument("--exclusive-with", default=None,
                   help="a root whose .tablegen-driver.lock (the live unit's) is held for the whole run (§13.2)")
    a = p.parse_args(argv)
    if not (1 <= a.max_passes <= 12 and 1 <= a.child_timeout <= 1800 and 1 <= a.deadline_minutes <= 60
            and 1 <= a.file_timeout <= 600 and 128 <= a.heap_mb <= 1800 and 1024 <= a.log_cap <= 1 << 20):
        p.error("a setting is out of range")
    a.scratch = a.scratch or tempfile.gettempdir()
    return a


def main(argv):
    if argv[:1] == ["--q6"]:
        return q6_main(argv[1:])
    if argv[:1] == ["--q6-inside"]:
        return q6_inside_main(argv[1:])
    a = parse_args(argv)
    start = time.monotonic()
    log(f"start {time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime())}")
    # 1. The off switch, before anything else is opened or written (A7).
    try:
        if os.path.lexists(os.path.join(a.tables, OFF_NAME)):
            log("off: the off switch is set; nothing built, nothing written")
            return OK
    except OSError:
        pass
    # 2. The table directory (U-5, §13.0), the shared lock of --exclusive-with before our own (§12.4, §13.2), then the
    # driver lock (one run at a time, for the whole run).
    try:
        check_directory(a.tables)
        parentfd, dirfd, dirname = open_strict(a.tables)
    except (OSError, ValueError) as e:
        log(f"refused: the table directory: {e}")
        return REFUSED
    shared = None
    if a.exclusive_with is not None:
        try:
            shared = exclusive_lock(a.exclusive_with)
        except LockRefused as e:
            log(f"refused: {e}; nothing done")
            return BUSY
        except (OSError, ValueError) as e:
            log(f"refused: the shared lock's directory: {e}; nothing done")
            return BUSY
    try:
        lockfd = os.open(LOCK_NAME, os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW | os.O_CLOEXEC, 0o600, dir_fd=dirfd)
    except OSError as e:
        log(f"refused: the driver lock: {e}")
        return REFUSED
    try:
        fcntl.flock(lockfd, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        log("busy: another run holds the table directory; nothing done")
        return BUSY
    # 3. The generator (A1), before any child.
    try:
        verify_generator(a.generator, a.generator_sha256)
    except (OSError, ValueError, UnicodeDecodeError) as e:
        log(f"skipped: the generator check failed: {e}; no child started")
        return A1_FAILED
    log("generator check passed")
    d = Driver(a, dirfd)
    if shared is not None:
        d.before_index = lambda: same_inode(shared[0], LOCK_NAME, shared[1])
    d.load_skips()
    settled, failed = d.build()
    if not settled:
        log(f"no index: the set did not settle; the served index stays ({d.children} children, {time.monotonic() - start:.0f}s)")
        return UNSETTLED
    if d.remaining() < 30:
        log("no index: the run cap is reached; the served index stays")
        return UNSETTLED
    if d.before_index is not None and not d.before_index():
        log("no index: the shared lock was replaced during the run; the served index stays")
        return BUSY
    r, _ = d.run(None)
    if r.rc != GEN_OK:
        log("no index: the index child failed; the served index stays")
        return UNSETTLED
    # §13.0: the directory's name still holds the inode the run wrote through; otherwise the published path moved.
    if not same_inode(parentfd, dirname, dirfd):
        log("published path moved: the table directory's name no longer holds the directory this run wrote")
        return REFUSED
    left = sorted(f"{j[0]} {j[1] or 'release'} ({why})" for j, why in failed.items())
    left += sorted(f"{repo} (skipped)" for repo in d.skipped)
    log(f"indexed; {d.children} children; {time.monotonic() - start:.0f}s")
    if left:
        log("left for the next night: " + "; ".join(left))
        return PARTIAL
    return OK


# ---- Q6: the preflight at install and before a first night (DESIGN-B r2 §4 as r3 to r3.6 amend it) --------------------
# Run only through tablegen-preflight.sh, from a private copy checked against its literal anchor. The host half (H0 to H7,
# H9) reads; the sandbox half (H8) is a transient user unit mm-q6-in-<random> built from the same reviewed lines, every
# bind read-only and ReadWritePaths= dropped, running the INSTALLED driver through the unit's own loader and hash with
# --q6-inside. Q6's own code takes no lock and writes nothing (the generator's --check-out path likewise); substituted
# code is outside that claim (README, "What the driver's fingerprint does not cover"). Every refusal prints
# "Q6 FAILED: <step>: <text>" and exits 5.

Q6_FAILED = 5
Q6_WINDOW = (8, 21)  # Q6 runs only from 08:00 to before 21:00 America/Chicago (r3.2 E3)
Q6_STEP_LIMIT = 9 * 60  # no new step after 9 minutes of monotonic time (r3.2 E3)
UNIT_MAX = 64 << 10
DRIVER_MAX = 1 << 20
TOOLS = "/mnt/mudmaps/tools/mudmaps-tablegen"
STATE_ROOT = "/mnt/mudmaps/state/mudmaps-tables"
NEXT_UNIT, LIVE_UNIT = "mudmaps-tablegen-next.service", "mudmaps-tablegen.service"
Q6_INSIDE_MARK = "Q6-INSIDE "
SHOW_PROPS = ("LoadState", "FragmentPath", "DropInPaths", "NeedDaemonReload", "Transient", "ActiveState",
              "ExecStart", "ExecStartEx")
BIND_KEYS = ("BindPaths", "BindReadOnlyPaths")


class Q6Refused(Exception):
    def __init__(self, step, text):
        super().__init__(f"{step}: {text}")
        self.step, self.text = step, text


# Test seams (module attributes; no argument and no environment variable reaches them).
def unit_dir():
    import pwd
    return os.path.join(pwd.getpwuid(os.getuid()).pw_dir, ".config", "systemd", "user")


def q6_now():
    import datetime
    import zoneinfo
    return datetime.datetime.now(zoneinfo.ZoneInfo("America/Chicago"))


def q6_monotonic():
    return time.monotonic()


SYSTEMCTL = "/usr/bin/systemctl"
SYSTEMD_RUN = "/usr/bin/systemd-run"


def _manager_env():
    env = {"PATH": "/usr/bin:/bin", "LANG": "C.UTF-8"}
    if os.environ.get("XDG_RUNTIME_DIR"):
        env["XDG_RUNTIME_DIR"] = os.environ["XDG_RUNTIME_DIR"]
    return env


def _systemctl(args, timeout=30):
    r = subprocess.run([SYSTEMCTL, *args], stdin=subprocess.DEVNULL, capture_output=True, timeout=timeout,
                       env=_manager_env())
    if r.returncode != 0:
        raise OSError(f"systemctl {' '.join(args[:2])} exited {r.returncode}: {r.stderr.decode(errors='replace').strip()}")
    return r.stdout.decode("utf-8", "strict")


def show_unit(name):
    """The H2 properties of a unit, read through a fixed argv with no shell, parsed exactly: split at the first "=",
    one property per line, a repeated key kept in order."""
    out = _systemctl(["--user", "show", name, "-p", ",".join(SHOW_PROPS)])
    props = {}
    for line in out.split("\n"):
        if not line:
            continue
        key, sep, value = line.partition("=")
        if not sep:
            raise ValueError("a line of systemctl show has no '='")
        props.setdefault(key, []).append(value)
    return props


def manager_identity():
    """(the user manager's Version, its PID from the system manager)."""
    version = _systemctl(["--user", "show", "-P", "Version"]).strip()
    pid = _systemctl(["show", f"user@{os.getuid()}.service", "-P", "MainPID"]).strip()
    return version, pid


def run_inside(argv):
    """H8: the transient unit. Returns (exit code, stdout bytes, stderr bytes)."""
    r = subprocess.run(argv, stdin=subprocess.DEVNULL, capture_output=True, timeout=660, env=_manager_env())
    return r.returncode, r.stdout, r.stderr


def _read_nofollow(dirfd, name, cap):
    """The loader's own rules: opened once, no link, non-blocking, a regular file with one link, read to EOF, capped."""
    fd = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK | os.O_CLOEXEC, dir_fd=dirfd)
    try:
        st = os.fstat(fd)
        if not stat.S_ISREG(st.st_mode) or st.st_nlink != 1:
            raise ValueError(f"{name} is not a regular file with one link")
        data = bytearray()
        while True:
            b = os.read(fd, 65536)
            if not b:
                return bytes(data), st
            data += b
            if len(data) > cap:
                raise ValueError(f"{name} is larger than {cap} bytes")
    finally:
        os.close(fd)


def read_strict_file(path, cap):
    """A file read through open_strict on its folder (§13.0) and the loader's open rules."""
    parent, dirfd, _ = open_strict(os.path.dirname(path))
    try:
        return _read_nofollow(dirfd, os.path.basename(path), cap)
    finally:
        os.close(parent)
        os.close(dirfd)


def service_lines(text):
    """[(key, value)] of the [Service] section, comments and blank lines left out."""
    out, section = [], None
    for line in text.split("\n"):
        if not line.strip() or line.lstrip().startswith(("#", ";")):
            continue
        if line.startswith("[") and line.endswith("]"):
            section = line
            continue
        if section == "[Service]":
            key, sep, value = line.partition("=")
            if not sep:
                raise ValueError("a [Service] line has no '='")
            out.append((key, value))
    return out


def _plain_path(value, what):
    if not value.startswith("/") or os.path.normpath(value) != value or any(c in value for c in " :\t\"'\\%$"):
        raise Q6Refused("H1", f"{what} is not one plain absolute path: {value!r}")
    return value


def render_unit(template, commit, driver_sha, gen_sha, tables_dir, live):
    """The reviewed template with its settings filled (r2 §4.3 H1). For the live unit as Part 3 installs it, exactly three
    values of ExecStart change (driver path, generator path, --tables), then the placeholders are filled."""
    text = template
    if live:
        lines = text.split("\n")
        idx = [i for i, l in enumerate(lines) if l.startswith("ExecStart=")]
        if len(idx) != 1:
            raise Q6Refused("H1", "the live template has not exactly one ExecStart=")
        line = lines[idx[0]]
        for old, new in ((f" {TOOLS}/driver.py ", f" {TOOLS}/driver-{commit}.py "),
                         (f" --generator {TOOLS}/generator-COMMIT ", f" --generator {TOOLS}/generator-{commit}.d/gen "),
                         (f" --tables {STATE_ROOT} ", f" --tables {STATE_ROOT}/{tables_dir} ")):
            if line.count(old) != 1:
                raise Q6Refused("H1", "the live template's ExecStart is not the reviewed one")
            line = line.replace(old, new)
        lines[idx[0]] = line
        text = "\n".join(lines)
    for old, new in (("DRIVER-SHA256", driver_sha), ("SHA256-OF-SHA256SUMS", gen_sha), ("NEXT-COMMIT", commit),
                     ("t1-vN", tables_dir)):
        text = text.replace(old, new)
    return text


def parse_exec(value):
    """The rendered ExecStart split the way systemd splits these lines: words, single quotes, no escapes (the template
    has none; H1's byte equality holds the rest)."""
    import shlex
    if any(c in value for c in "\\%$"):
        raise Q6Refused("H1", "ExecStart has a character this check does not split")
    return shlex.split(value, posix=True)


def exec_entries(values):
    """The { path=… ; argv[]=… ; … } entries systemctl show prints for one Exec property."""
    joined = " ".join(values)
    entries = []
    for raw in re.findall(r"\{ path=(.*?) \}", joined):
        fields = raw.split(" ; ")
        argv = [f[len("argv[]="):] for f in fields if f.startswith("argv[]=")]
        flags = [f[len("flags="):] for f in fields if f.startswith("flags=")]
        entries.append({"path": fields[0], "argv": argv[0] if len(argv) == 1 else None,
                        "flags": flags[0] if len(flags) == 1 else None})
    if joined.count("{ path=") != len(entries):
        raise ValueError("an Exec entry could not be parsed")
    return entries


def h2_check(props, fragment, argv):
    """r3.2 E1 as r3.3 F1 words it: the manager loaded the installed unit from the file Q6 read, with no drop-in, no
    runtime property change, no pending reload and the reviewed ExecStart with no prefix flags. No effective-settings
    comparison."""
    def one(key):
        v = props.get(key)
        if v is None or len(v) != 1:
            raise Q6Refused("H2", f"{key} is missing or repeated")
        return v[0]
    if one("LoadState") != "loaded":
        raise Q6Refused("H2", "not loaded: install it, daemon-reload, run Q6 again")
    if one("FragmentPath") != fragment:
        raise Q6Refused("H2", f"FragmentPath is {one('FragmentPath')!r}, not the file Q6 read")
    if one("DropInPaths") != "":
        raise Q6Refused("H2", f"drop-ins are registered: {one('DropInPaths')}")
    if one("NeedDaemonReload") != "no":
        raise Q6Refused("H2", "a reload is pending")
    if one("Transient") != "no":
        raise Q6Refused("H2", "the unit is transient")
    if one("ActiveState") in ("active", "activating"):
        raise Q6Refused("H2", f"the unit is {one('ActiveState')}")
    want = " ".join(argv)
    for key, flagged in (("ExecStart", False), ("ExecStartEx", True)):
        try:
            entries = exec_entries(props.get(key, []))
        except ValueError as e:
            raise Q6Refused("H2", f"{key}: {e}") from e
        if len(entries) != 1:
            raise Q6Refused("H2", f"{key} has {len(entries)} entries, not one")
        e = entries[0]
        if e["path"] != argv[0] or e["argv"] != want:
            raise Q6Refused("H2", f"{key} is not the reviewed command")
        if flagged and e["flags"] != "":
            raise Q6Refused("H2", f"{key} carries prefix flags: {e['flags']!r}")


def _devino(st):
    return f"{st.st_dev}:{st.st_ino}"


def _lock_check(rootfd, step, required):
    """H6: fstatat only; the lock is never opened or flocked."""
    try:
        st = os.stat(LOCK_NAME, dir_fd=rootfd, follow_symlinks=False)
    except FileNotFoundError:
        if required:
            raise Q6Refused(step, "the shared lock is missing: create it as DEPLOY-CHECKLIST §D says")
        return None
    if not stat.S_ISREG(st.st_mode) or st.st_uid != os.getuid() or stat.S_IMODE(st.st_mode) != 0o600 or st.st_nlink != 1:
        raise Q6Refused(step, "a lock is not a regular file owned by this user with mode 0600 and one link")
    return _devino(st)


def _walk(path, step, want_allowance):
    """open_strict with the walk recorded; (dev:ino of the folder, fds closed)."""
    walk = {}
    try:
        parent, fd, _ = open_strict(path, walk)
    except (OSError, ValueError) as e:
        raise Q6Refused(step, f"{path}: {e}") from e
    try:
        if walk["allowance"] != want_allowance:
            raise Q6Refused(step, f"{path}: the allowance was {walk['allowance']}, expected {want_allowance}")
        return _devino(os.fstat(fd)), fd, parent
    except BaseException:
        os.close(fd)
        os.close(parent)
        raise


def q6_parse(argv):
    p = argparse.ArgumentParser(prog="driver.py --q6")
    p.add_argument("--private", required=True)
    p.add_argument("--commit", required=True)
    p.add_argument("--generator-sha256", required=True)
    p.add_argument("--unit", required=True, choices=(NEXT_UNIT, LIVE_UNIT))
    p.add_argument("--tables-dir", default="t1-v2")
    p.add_argument("--live-repointed", action="store_true")
    p.add_argument("--started", required=True, help="the gate's date and time, printed again on the last line")
    a = p.parse_args(argv)
    if not re.fullmatch(r"[0-9a-f]{40}", a.commit) or not HEX64.fullmatch(a.generator_sha256):
        p.error("--commit must be 40 hex and --generator-sha256 64 hex")
    if not re.fullmatch(r"t1-v[1-9][0-9]{0,3}", a.tables_dir):
        p.error("--tables-dir must be t1-v<N>")
    if (a.unit == LIVE_UNIT) != a.live_repointed:
        p.error("the live unit is checked only as Part 3 installs it: --unit mudmaps-tablegen.service --live-repointed")
    return a


def q6_main(argv):
    try:
        a = q6_parse(argv)
    except SystemExit:
        log("Q6 FAILED: arguments: see the usage above")
        return Q6_FAILED
    try:
        return q6_run(a)
    except Q6Refused as e:
        log(f"Q6 FAILED: {e.step}: {e.text}")
        return Q6_FAILED
    except Exception as e:  # anything unexpected refuses, with its type
        log(f"Q6 FAILED: unexpected: {type(e).__name__}: {e}")
        return Q6_FAILED


def q6_run(a):
    t0 = q6_monotonic()

    def step(name):
        # H0: the window again (the shell's gate is first), and no new step after 9 minutes of monotonic time.
        now = q6_now()
        if not (Q6_WINDOW[0] <= now.hour < Q6_WINDOW[1]):
            raise Q6Refused("H0", "window: Q6 runs only between 08:00 and 21:00 America/Chicago")
        if q6_monotonic() - t0 > Q6_STEP_LIMIT:
            raise Q6Refused("H0", f"more than {Q6_STEP_LIMIT // 60} minutes since the start; no new step ({name})")
        log(f"Q6 {name}")

    step("H0")
    private = a.private
    with open(os.path.join(private, "driver.py"), "rb") as f:
        driver_sha = hashlib.sha256(f.read()).hexdigest()
    with open(os.path.join(private, "driver-loader.py"), "rb") as f:
        loader = f.read().decode("ascii")
    with open(os.path.join(private, a.unit), encoding="utf-8") as f:
        template = f.read()

    # H1: render and compare byte for byte with the installed file.
    step("H1")
    rendered = render_unit(template, a.commit, driver_sha, a.generator_sha256, a.tables_dir, a.live_repointed)
    udir = unit_dir()
    fragment = os.path.join(udir, a.unit)
    try:
        installed, _ = read_strict_file(fragment, UNIT_MAX)
    except (OSError, ValueError) as e:
        raise Q6Refused("H1", f"the installed unit could not be read: {e}") from e
    if installed != rendered.encode("utf-8"):
        raise Q6Refused("H1", "the installed unit differs from the reviewed render")
    lines = service_lines(rendered)
    execs = [v for k, v in lines if k == "ExecStart"]
    if len(execs) != 1:
        raise Q6Refused("H1", "not exactly one ExecStart=")
    argv = parse_exec(execs[0])
    if argv[:3] != ["/usr/bin/python3", "-I", "-c"] or argv[3] != loader or argv[5] != driver_sha:
        raise Q6Refused("H1", "ExecStart is not the loader, the driver and its hash")
    driver_path = _plain_path(argv[4], "the driver path")
    opts = argv[6:]
    if len(opts) % 2 or not all(k.startswith("--") for k in opts[::2]):
        raise Q6Refused("H1", "the driver's options are not --key value pairs")
    o = dict(zip(opts[::2], opts[1::2]))
    tables = _plain_path(o.get("--tables", ""), "--tables")
    generator = _plain_path(o.get("--generator", ""), "--generator")
    exclusive = _plain_path(o["--exclusive-with"], "--exclusive-with") if "--exclusive-with" in o else None
    if o.get("--generator-sha256") != a.generator_sha256:
        raise Q6Refused("H4", "the unit's generator hash is not the anchor")
    binds = [(k, _plain_path(v, k)) for k, v in lines if k in BIND_KEYS]
    rw = [_plain_path(v, "ReadWritePaths") for k, v in lines if k == "ReadWritePaths"]
    inaccessible = [w for k, v in lines if k == "InaccessiblePaths" for w in v.split()]

    # H2: what the manager loaded, and the manager's identity before.
    step("H2")
    try:
        ident_before = manager_identity()
        props = show_unit(a.unit)
    except (OSError, ValueError, UnicodeDecodeError, subprocess.TimeoutExpired) as e:
        raise Q6Refused("H2", f"the user manager could not be read: {e}") from e
    h2_check(props, fragment, argv)

    # H3: the installed driver, read with the loader's rules, never run.
    step("H3")
    try:
        data, dst = read_strict_file(driver_path, DRIVER_MAX)
    except (OSError, ValueError) as e:
        raise Q6Refused("H3", f"the installed driver could not be read: {e}") from e
    if hashlib.sha256(data).hexdigest() != driver_sha:
        raise Q6Refused("H3", "the installed driver differs from the anchored driver")

    # H4: the installed generator, never run on the host.
    step("H4")
    try:
        verify_generator(generator, a.generator_sha256)
    except (OSError, ValueError, UnicodeDecodeError) as e:
        raise Q6Refused("H4", f"the generator check failed: {e}") from e

    # H5: the real path. / must be 0:0, then the full rule on every path the unit uses; the allowance never used here.
    step("H5")
    rst = os.stat("/", follow_symlinks=False)
    if (rst.st_uid, rst.st_gid) != (0, 0):
        raise Q6Refused("H5", f"/ is {rst.st_uid}:{rst.st_gid}, not 0:0")
    host = {}
    held = []
    try:
        for path in [p for _, p in binds] + rw + [tables] + ([exclusive] if exclusive else []):
            if path not in host:
                devino, fd, parent = _walk(path, "H5", "not used")
                held.append((path, fd, parent))
                host[path] = devino
        # H6: locks, never opened.
        step("H6")
        fds = {p: fd for p, fd, _ in held}
        locks = {}
        if exclusive:
            locks["shared"] = _lock_check(fds[exclusive], "H6", True)
        else:
            own = _lock_check(fds[tables], "H6", False)
            if own is None:
                log("Q6 H6 driver lock: absent (the driver creates it at its first run)")
            locks["own"] = own
    finally:
        for _, fd, parent in held:
            os.close(fd)
            os.close(parent)
    # H7: recorded.
    step("H7")
    host["generator"] = _devino(os.stat(generator, follow_symlinks=False))
    host["driver"] = _devino(dst)
    log("Q6 H7 host: " + json.dumps({"paths": host, "locks": locks}, sort_keys=True))

    # H8: the sandbox half, in a transient unit from the same reviewed lines.
    step("H8")
    unit = "mm-q6-in-" + os.urandom(6).hex()
    props_args = []
    for k, v in lines:
        if k == "ExecStart" or k == "ReadWritePaths":
            continue
        if k == "BindPaths":
            k = "BindReadOnlyPaths"
        props_args += ["-p", f"{k}={v}"]
    spec = {"binds": [p for _, p in binds], "tables": tables, "exclusive": exclusive, "generator": generator,
            "generator_sha256": a.generator_sha256, "inaccessible": inaccessible}
    inside = [SYSTEMD_RUN, "--user", "--wait", "--pipe", "--collect", "--quiet", f"--unit={unit}",
              "-p", "RuntimeMaxSec=600", *props_args, "--", "/usr/bin/python3", "-I", "-c", loader, driver_path,
              driver_sha, "--q6-inside", json.dumps(spec, sort_keys=True)]
    try:
        rc, out, err = run_inside(inside)
    except (OSError, subprocess.TimeoutExpired) as e:
        raise Q6Refused("H8", f"the transient unit could not be run: {e}") from e
    text = out.decode("utf-8", "replace")
    for line in text.splitlines():
        log(f"  inside | {line}")
    for line in printable(err, 16384).splitlines():
        log(f"  inside ! {line}")
    reports = [l[len(Q6_INSIDE_MARK):] for l in text.splitlines() if l.startswith(Q6_INSIDE_MARK)]
    checkouts = [l for l in text.splitlines() if l.startswith("out walk passed: ")]
    if rc != 0 or len(reports) != 1:
        raise Q6Refused("H8", f"the sandbox half did not pass (exit {rc})")
    try:
        rep = json.loads(reports[0])
    except ValueError as e:
        raise Q6Refused("H8", "the sandbox half's report is not JSON") from e

    # H9: host and sandbox agree, and the manager is the same one.
    step("H9")
    for path in [p for _, p in binds] + [tables] + ([exclusive] if exclusive else []):
        if rep["paths"].get(path) != host[path]:
            raise Q6Refused("H9", f"{path}: host {host[path]} but the unit sees {rep['paths'].get(path)}")
    if rep["locks"] != locks:
        raise Q6Refused("H9", f"the locks differ: host {locks}, unit {rep['locks']}")
    if rep["generator"] != host["generator"] or rep["driver"] != host["driver"]:
        raise Q6Refused("H9", "the generator folder or the driver file differs between host and unit")
    if len(checkouts) != 1 or checkouts[0] != f"out walk passed: {host[tables]}":
        raise Q6Refused("H9", "the generator's --check-out did not report the table folder")
    try:
        ident_after = manager_identity()
    except (OSError, subprocess.TimeoutExpired) as e:
        raise Q6Refused("H9", f"the user manager could not be read: {e}") from e
    if ident_after != ident_before:
        raise Q6Refused("H9", f"the user manager changed during Q6: {ident_before} -> {ident_after}")
    log(f"Q6 passed (an observation at {q6_now().isoformat(timespec='seconds')}; commit label {a.commit}): "
        f"started {a.started}; {a.unit} sha256 {hashlib.sha256(installed).hexdigest()}; driver sha256 {driver_sha} "
        f"(unit, installed and anchored agree); generator {a.generator_sha256}; binds {len(binds)} matched; / 0:0; "
        f"allowance not used on host, used in the transient unit; driver and generator past the ancestor walk")
    return OK


def _proc_status():
    out = {}
    with open("/proc/self/status", encoding="ascii") as f:
        for line in f:
            k, _, v = line.partition(":")
            out[k] = v.strip()
    return out


def q6_inside_main(argv):
    """The sandbox half, inside the transient unit: reads only. Prints one line "Q6-INSIDE <json>" and exits 0, or
    "Q6 FAILED: inside: <text>" and exits 5."""
    try:
        if len(argv) != 1:
            raise Q6Refused("inside", "one JSON argument expected")
        spec = json.loads(argv[0])
        ids = process_ids()
        with open("/proc/self/uid_map", encoding="ascii") as f:
            uid_map = f.read().split()
        log(f"Q6 inside: uid_map {' '.join(uid_map)}; uid euid gid egid {' '.join(map(str, ids))}")
        paths, held = {}, []
        try:
            for path in list(spec["binds"]) + [spec["tables"]] + ([spec["exclusive"]] if spec["exclusive"] else []):
                if path in paths:
                    continue
                devino, fd, parent = _walk(path, "inside", "used")
                held.append((path, fd, parent))
                paths[path] = devino
                if not root_mount_flags(fd) & os.ST_RDONLY:
                    raise Q6Refused("inside", f"{path} is not read-only in the transient unit")
            fds = {p: fd for p, fd, _ in held}
            locks = {"shared": _lock_check(fds[spec["exclusive"]], "inside", True)} if spec["exclusive"] else \
                {"own": _lock_check(fds[spec["tables"]], "inside", False)}
        finally:
            for _, fd, parent in held:
                os.close(fd)
                os.close(parent)
        for p in spec["inaccessible"]:
            p = p.lstrip("-")
            try:
                os.close(os.open(p, os.O_RDONLY | os.O_CLOEXEC | os.O_NONBLOCK))
                raise Q6Refused("inside", f"{p} is accessible in the transient unit")
            except (PermissionError, FileNotFoundError):
                pass
        status = _proc_status()
        if status.get("NoNewPrivs") != "1" or int(status.get("CapBnd", "1"), 16) != 0 or status.get("Seccomp") != "2":
            raise Q6Refused("inside", f"NoNewPrivs {status.get('NoNewPrivs')}, CapBnd {status.get('CapBnd')}, "
                                      f"Seccomp {status.get('Seccomp')}: not the units' hardening")
        try:
            verify_generator(spec["generator"], spec["generator_sha256"])
        except (OSError, ValueError, UnicodeDecodeError) as e:
            raise Q6Refused("inside", f"the generator check failed: {e}") from e
        report = {"paths": paths, "locks": locks,
                  "generator": _devino(os.stat(spec["generator"], follow_symlinks=False)),
                  "driver": _devino(os.stat(sys.argv[0], follow_symlinks=False)),
                  "uid_map": uid_map, "no_new_privs": status.get("NoNewPrivs"), "cap_bnd": status.get("CapBnd"),
                  "seccomp": status.get("Seccomp")}
        # The generator's --check-out: stdout and stderr are this process's own (no redirection), so its one line
        # "out walk passed: <dev>:<ino>" reaches the host directly; stdin is inherited too (no open of /dev/null).
        env = child_env(os.environ.get("TMPDIR") or "/tmp", 256 << 20)
        env["DOTNET_EnableDiagnostics"] = "0"
        sys.stdout.flush()
        rc = subprocess.run([os.path.join(spec["generator"], GEN_EXE), "--check-out", spec["tables"]], env=env,
                            timeout=120, close_fds=True).returncode
        if rc != 0:
            raise Q6Refused("inside", f"the generator's --check-out exited {rc}")
        log(Q6_INSIDE_MARK + json.dumps(report, sort_keys=True))
        return OK
    except Q6Refused as e:
        log(f"Q6 FAILED: {e.step}: {e.text}")
        return Q6_FAILED
    except Exception as e:
        log(f"Q6 FAILED: inside: unexpected: {type(e).__name__}: {e}")
        return Q6_FAILED


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
