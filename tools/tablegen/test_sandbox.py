#!/usr/bin/python3 -I
"""Option B as installed (DESIGN-B r1 §6, r2 §7, r3 §2.3 and §7, r3.1 D2 and D4, r3.2 E2 to E4, r3.3 F2, r3.4 G2, r3.5
H1 and H2): the driver and the generator in the units' real sandbox lines, in transient user units on fixtures.

  T-S1/T-S2  the driver through the loader gets past both walks and takes its locks, then stops at the generator check
  T-S3       flock across the two units' namespaces, both ways (deterministic, FIFOs)
  T-S4       the real published generator: --check-out passes; `table` gets past the walk, takes its lock and stops
             offline; the beb655a generator, as control, is refused by the walk
  T-S5       negative cases: a 0777 table root, a deeper overflow owner, a / that is not read-only
  T-S6       Q6 on fixture units with the real sandbox half (H8 runs; H2 mocked: no unit is loaded into the manager)
  T-L5/T-L6  the loader in the real lines (changed driver, link), and what start-up opens before the driver's first statement
  T-Q0       the Q6 command's gate and bound; Q6 inputs (FIFO, oversize, directory, link, changed byte)
  T-Q4/T-G   syscall traces of --q6-inside and `gen --check-out`, checked by the trace checker (with its own synthetic tests)
  placement  where each process of a Q6 command run sits (cgroups); the real-unit cleanup fixture

Environment: MUDMAPS_SANDBOX_GENERATOR=<published generator-<C>.d folder> (required for T-S4, T-S6, T-G);
MUDMAPS_BASELINE_GENERATOR=<beb655a's generator-<commit>.d folder> (the T-S4 control; default: the installed one on main);
MUDMAPS_REQUIRE_SANDBOX=1 turns every skip into a failure. Transient units are named mm-t*/mm-q6-*, use --collect and
RuntimeMaxSec, bind only fixtures under /mnt/mudmaps/tmp (read-only except where a case needs a writable fixture) and
never touch the real table root, the real units or the real timers. Never run between 02:55 and 04:30 America/Chicago.
Run: python3 -I tools/tablegen/test_sandbox.py
"""

import datetime
import fcntl
import hashlib
import json
import os
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import threading
import time
import unittest
import zoneinfo

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
sys.path.insert(0, HERE)
import driver  # noqa: E402
import test_q6  # noqa: E402
from test_q6 import COMMIT, Fixture, devino, read, sha  # noqa: E402

REQUIRED = os.environ.get("MUDMAPS_REQUIRE_SANDBOX") == "1"
GENERATOR = os.environ.get("MUDMAPS_SANDBOX_GENERATOR")
BASELINE = os.environ.get("MUDMAPS_BASELINE_GENERATOR",
                          "/mnt/mudmaps/tools/mudmaps-tablegen/generator-beb655a4d1807c2c3ed2a9cb0154aa66d94ac655.d")
LOADER = read(os.path.join(HERE, "driver-loader.py"), "r")
STRACE = "/usr/bin/strace"
CHI = zoneinfo.ZoneInfo("America/Chicago")


def skip_or_fail(why):
    if REQUIRED:
        raise AssertionError(f"{why} (a skip is a failure under MUDMAPS_REQUIRE_SANDBOX=1)")
    raise unittest.SkipTest(why)


def manager_env():
    env = {"PATH": "/usr/bin:/bin", "LANG": "C.UTF-8", "HOME": os.environ.get("HOME", "/tmp")}
    for k in ("XDG_RUNTIME_DIR", "DBUS_SESSION_BUS_ADDRESS"):
        if os.environ.get(k):
            env[k] = os.environ[k]
    return env


def window_guard():
    now = datetime.datetime.now(CHI)
    if (now.hour, now.minute) >= (2, 55) and (now.hour, now.minute) < (4, 30):
        raise AssertionError("sandbox tests never run between 02:55 and 04:30 America/Chicago")


def have_manager():
    try:
        r = subprocess.run(["systemctl", "--user", "show", "-P", "Version"], capture_output=True, timeout=20, env=manager_env())
        return r.returncode == 0
    except (OSError, subprocess.TimeoutExpired):
        return False


def unit_lines(f, unit, live, extra=None, drop=(), ro_binds=False, gen_sha=None, driver_sha=None):
    """The [Service] lines of a fixture-rendered unit (paths substituted, placeholders filled), minus ExecStart."""
    text = f.render(unit, live, gen_sha=gen_sha, driver_sha=driver_sha)
    out = []
    for k, v in driver.service_lines(text):
        if k == "ExecStart" or k in drop:
            continue
        if ro_binds and k == "BindPaths":
            k = "BindReadOnlyPaths"
        if ro_binds and k == "ReadWritePaths":
            continue
        out.append((k, v))
    return out + list(extra or []), text


def run_unit(lines, argv, name=None, timeout=300, block=True):
    """A transient user unit with these [Service] lines; (rc, stdout, stderr). Block=False returns the Popen."""
    name = name or "mm-t-" + os.urandom(5).hex()
    cmd = ["systemd-run", "--user", "--wait", "--pipe", "--collect", "--quiet", f"--unit={name}", "-p", "RuntimeMaxSec=300"]
    for k, v in lines:
        cmd += ["-p", f"{k}={v}"]
    cmd += ["--", *argv]
    if not block:
        return subprocess.Popen(cmd, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=manager_env())
    r = subprocess.run(cmd, stdin=subprocess.DEVNULL, capture_output=True, timeout=timeout, env=manager_env())
    return r.returncode, r.stdout.decode(errors="replace"), r.stderr.decode(errors="replace")


def tree_state(root):
    """(relative path, mode, size, mtime_ns) for everything under root (no link followed)."""
    out = []
    for dirpath, dirs, files in os.walk(root):
        for n in sorted(dirs + files):
            p = os.path.join(dirpath, n)
            st = os.lstat(p)
            out.append((os.path.relpath(p, root), st.st_mode, st.st_size, st.st_mtime_ns))
    st = os.lstat(root)
    return sorted(out) + [(".", st.st_mode, st.st_size, st.st_mtime_ns)]


class SandboxBase(unittest.TestCase):
    generator = False  # True: the fixture installs the real published generator

    def setUp(self):
        window_guard()
        if not have_manager():
            skip_or_fail("no user manager (systemctl --user)")
        if self.generator and not (GENERATOR and os.path.isdir(GENERATOR)):
            skip_or_fail("MUDMAPS_SANDBOX_GENERATOR is not set to a published generator folder")
        self.f = Fixture(generator=GENERATOR if self.generator else None)
        self.addCleanup(self.f.close)

    def loader_argv(self, args, driver_path=None, driver_sha=None):
        return ["/usr/bin/python3", "-I", "-c", LOADER, driver_path or self.f.driver_path, driver_sha or self.f.driver_sha, *args]

    def driver_args(self, live):
        tables = self.f.tables
        args = ["--tables", tables, "--generator", self.f.gen, "--generator-sha256", self.f.gen_sha,
                "--deadline-minutes", "20", "--child-timeout", "300", "--max-passes", "8", "--heap-mb", "1024"]
        return args if live else args + ["--exclusive-with", self.f.root]


# ---- T-S1/T-S2, T-L5: the driver through the loader, in both units' lines ----------------------------------------------

class DriverInSandboxTests(SandboxBase):
    def corrupt_generator(self):
        with open(os.path.join(self.f.gen, driver.GEN_EXE), "ab") as fh:
            fh.write(b"# not what SHA256SUMS says\n")

    def test_s2_both_units_get_past_both_walks_take_their_locks_and_stop_at_the_generator_check(self):
        self.corrupt_generator()
        for live in (False, True):
            with self.subTest("live" if live else "next"):
                unit = driver.LIVE_UNIT if live else driver.NEXT_UNIT
                lines, _ = unit_lines(self.f, unit, live)
                rc, out, err = run_unit(lines, self.loader_argv(self.driver_args(live)))
                self.assertEqual(rc, 2, out + err)
                self.assertIn("skipped: the generator check failed", out)
                self.assertIn("ancestor rule: / is owned by the overflow uid 65534 in a single-uid user namespace "
                              "(uid_map 1000 1000 1)", out)
                self.assertNotIn("not owned by root or this user", out + err)
                if not live:
                    self.assertIn("shared lock .tablegen-driver.lock held", out)
                self.assertTrue(os.path.exists(os.path.join(self.f.tables, driver.LOCK_NAME)))

    def test_l5_a_changed_driver_or_a_link_stops_before_anything_is_opened(self):
        lines, _ = unit_lines(self.f, driver.NEXT_UNIT, False)
        before = tree_state(self.f.root)
        os.chmod(self.f.driver_path, 0o644)
        with open(self.f.driver_path, "ab") as fh:
            fh.write(b"\n# replaced after the unit was written\n")
        rc, out, err = run_unit(lines, self.loader_argv(self.driver_args(False)))
        self.assertEqual(rc, 1, out + err)
        self.assertIn("driver fingerprint check refused: sha256 does not match the unit; nothing started", err)
        self.assertEqual(tree_state(self.f.root), before)
        real = os.path.join(self.f.tools, "real-driver.py")
        os.rename(self.f.driver_path, real)
        os.symlink(real, self.f.driver_path)
        rc, out, err = run_unit(lines, self.loader_argv(self.driver_args(False)))
        self.assertEqual(rc, 1, out + err)
        self.assertIn("driver fingerprint check refused:", err)
        self.assertEqual(tree_state(self.f.root), before)


# ---- T-S3: flock across the two units' namespaces -------------------------------------------------------------------

class FlockAcrossNamespacesTests(SandboxBase):
    def test_a_the_host_holds_the_lock_and_the_sandboxed_next_driver_is_busy(self):
        lockfd = os.open(os.path.join(self.f.root, driver.LOCK_NAME), os.O_RDONLY)
        self.addCleanup(os.close, lockfd)
        fcntl.flock(lockfd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        lines, _ = unit_lines(self.f, driver.NEXT_UNIT, False)
        rc, out, err = run_unit(lines, self.loader_argv(self.driver_args(False)))
        self.assertEqual(rc, 3, out + err)
        self.assertIn("busy: the live table unit holds the shared lock", out)

    def test_b_a_sandboxed_holder_in_the_live_lines_and_the_host_is_refused(self):
        ready, release = os.path.join(self.f.root, "ready.fifo"), os.path.join(self.f.root, "release.fifo")
        os.mkfifo(ready, 0o600)
        os.mkfifo(release, 0o600)
        lock = os.path.join(self.f.root, driver.LOCK_NAME)
        holder = ("import fcntl,os\nfd=os.open(%r,os.O_RDONLY)\nfcntl.flock(fd,fcntl.LOCK_EX)\n"
                  "open(%r,'w').write('locked\\n')\nopen(%r).read()\n") % (lock, ready, release)
        lines, _ = unit_lines(self.f, driver.LIVE_UNIT, True)
        p = run_unit(lines, ["/usr/bin/python3", "-I", "-c", holder], block=False)
        result = {}

        def wait_ready():
            with open(ready) as fh:
                result["line"] = fh.read()
        t = threading.Thread(target=wait_ready, daemon=True)
        t.start()
        t.join(30)
        try:
            self.assertEqual(result.get("line"), "locked\n", "the holder did not report the lock within 30 s")
            fd = os.open(lock, os.O_RDONLY)
            try:
                with self.assertRaises(BlockingIOError):
                    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            finally:
                os.close(fd)
        finally:
            with open(release, "w") as fh:
                fh.write("go\n")
            p.communicate(timeout=60)
        self.assertEqual(p.returncode, 0)


# ---- T-S4: the real published generator -----------------------------------------------------------------------------

def gen_env(tmp):
    env = driver.child_env(tmp, 512 << 20)
    env["DOTNET_EnableDiagnostics"] = "0"
    return env


class GeneratorInSandboxTests(SandboxBase):
    generator = True

    def gen_argv(self, *args, gen=None):
        return [os.path.join(gen or self.f.gen, driver.GEN_EXE), *args]

    def test_s4_check_out_passes_in_both_units_lines(self):
        for live in (False, True):
            with self.subTest("live" if live else "next"):
                unit = driver.LIVE_UNIT if live else driver.NEXT_UNIT
                lines, _ = unit_lines(self.f, unit, live, extra=[("Environment", "DOTNET_EnableDiagnostics=0")])
                rc, out, err = run_unit(lines, self.gen_argv("--check-out", self.f.tables))
                self.assertEqual(rc, 0, out + err)
                self.assertEqual(out.strip(), f"out walk passed: {devino(self.f.tables)}")

    def test_s4_table_gets_past_the_walk_takes_its_lock_and_stops_offline(self):
        lines, _ = unit_lines(self.f, driver.NEXT_UNIT, False, extra=[("Environment", "DOTNET_EnableDiagnostics=0")])
        rc, out, err = run_unit(lines, self.gen_argv("table", "--out", self.f.tables, "--repo", "MudBlazor/MudBlazor",
                                                     "--slot", "release", "--no-nuget-checks", "--no-archive-fetch"))
        print(f"\nT-S4 offline stop: exit {rc}; stderr: {err.strip()[:600]!r}; stdout: {out.strip()[:300]!r}", file=sys.stderr)
        self.assertNotIn("--out refused", err)
        self.assertNotIn("table directory not locked", err)
        self.assertNotIn("another run holds", err)
        self.assertTrue(os.path.exists(os.path.join(self.f.tables, ".tablegen.lock"))
                        or any(n.startswith(".") and "lock" in n for n in os.listdir(self.f.tables)),
                        os.listdir(self.f.tables))

    def test_s4_control_the_beb655a_generator_is_refused_by_the_walk(self):
        if not os.path.isdir(os.path.join(BASELINE, "gen")):
            skip_or_fail(f"the beb655a generator is not at {BASELINE}")
        base = os.path.join(self.f.tools, "generator-base.d")
        shutil.copytree(BASELINE, base, symlinks=True)
        lines, _ = unit_lines(self.f, driver.NEXT_UNIT, False, extra=[("Environment", "DOTNET_EnableDiagnostics=0")])
        rc, out, err = run_unit(lines, self.gen_argv("table", "--out", self.f.tables, "--repo", "MudBlazor/MudBlazor",
                                                     "--slot", "release", gen=os.path.join(base, "gen")))
        self.assertEqual(rc, 3, out + err)
        self.assertIn("--out refused: a component is not owned by root or this user", err)


# ---- T-S5: negative cases in the sandbox ------------------------------------------------------------------------------

class NegativeInSandboxTests(SandboxBase):
    generator = True

    def both(self, lines, expect_driver=4):
        rc, out, err = run_unit(lines, self.loader_argv(self.driver_args(True)))
        self.assertEqual(rc, expect_driver, out + err)
        self.assertIn("refused: the table directory", out)
        rc, out, err = run_unit(lines + [("Environment", "DOTNET_EnableDiagnostics=0")],
                                [os.path.join(self.f.gen, driver.GEN_EXE), "--check-out", self.f.tables])
        self.assertEqual(rc, 3, out + err)
        self.assertIn("--out refused:", err)
        return err

    def test_s5_a_0777_table_root(self):
        os.chmod(self.f.root, 0o777)
        lines, _ = unit_lines(self.f, driver.LIVE_UNIT, True)
        self.assertIn("writable by group or other", self.both(lines))

    def test_s5_a_deeper_overflow_owner(self):
        lines, _ = unit_lines(self.f, driver.LIVE_UNIT, True, extra=[("BindReadOnlyPaths", f"/usr/share:{self.f.tables}")])
        self.assertIn("not owned by root or this user", self.both(lines))

    def test_s5_a_slash_that_is_not_read_only(self):
        lines, _ = unit_lines(self.f, driver.LIVE_UNIT, True, drop=("ProtectSystem",))
        self.assertIn("(/ allowance: / is not a read-only mount here)", self.both(lines))


# ---- T-S6: Q6 on fixture units, the sandbox half real ------------------------------------------------------------------

class Q6RealSandboxTests(SandboxBase):
    generator = True

    def setUp(self):
        super().setUp()
        driver.q6_now = lambda: datetime.datetime(2026, 12, 11, 10, 0, tzinfo=CHI)
        driver.manager_identity = lambda: ("259.9", "396")
        self.out = []
        orig = driver.log
        driver.log = self.out.append
        self.addCleanup(setattr, driver, "log", orig)

    def q6(self, live):
        unit = driver.LIVE_UNIT if live else driver.NEXT_UNIT
        text = self.f.render(unit, live)
        self.f.install(unit, text)
        props = self.f.good_props(unit, text)
        driver.show_unit = lambda name: props
        self.out.clear()
        rc = driver.q6_main(self.f.args(unit, live))
        return rc, "\n".join(self.out)

    def test_s6_passes_for_the_next_unit_and_the_repointed_live_unit(self):
        for live in (False, True):
            with self.subTest("live" if live else "next"):
                rc, out = self.q6(live)
                print(f"\nT-S6 {'live' if live else 'next'}:\n" + "\n".join(l for l in out.splitlines() if "inside" in l or "passed" in l)[:3000], file=sys.stderr)
                self.assertEqual(rc, 0, out)
                self.assertIn("Q6 passed (an observation at", out)
                self.assertIn("ancestor rule: / is owned by the overflow uid", out)
                self.assertIn("Q6 inside: uid_map 1000 1000 1", out)

    def test_s6_an_ancestor_above_the_bind_0777_fails_on_the_host_while_the_sandbox_would_pass(self):
        os.chmod(self.f.state, 0o777)
        rc, out = self.q6(False)
        self.assertEqual(rc, driver.Q6_FAILED)
        self.assertIn("Q6 FAILED: H5:", out)

    def test_s6_no_mm_q6_unit_is_left(self):
        self.q6(False)
        r = subprocess.run(["systemctl", "--user", "list-units", "--all", "--plain", "--no-legend", "--no-pager", "mm-q6-*"],
                           capture_output=True, text=True, env=manager_env())
        self.assertEqual((r.returncode, r.stdout), (0, ""))


# ---- the trace checker (r3.1 D4, r3.2 E4, r3.3 F2) ----------------------------------------------------------------------

O_WRITE_BITS = 0x1 | 0x2 | 0x40 | 0x200 | 0x400000  # O_WRONLY O_RDWR O_CREAT O_TRUNC __O_TMPFILE
OUTRIGHT = {"flock", "splice", "tee", "vmsplice", "sendfile", "sendfile64", "copy_file_range", "io_uring_setup",
            "io_uring_enter", "io_uring_register", "process_vm_writev", "pidfd_getfd", "msync",
            "rename", "renameat", "renameat2", "unlink", "unlinkat", "rmdir", "mkdir", "mkdirat", "link", "linkat",
            "symlink", "symlinkat", "chmod", "fchmod", "fchmodat", "fchmodat2", "chown", "fchown", "lchown", "fchownat",
            "truncate", "mknod", "mknodat", "utimensat", "utimes", "futimesat", "utime",
            "setxattr", "fsetxattr", "lsetxattr", "removexattr", "fremovexattr", "lremovexattr", "setxattrat",
            "removexattrat"}
FD_WRITES = {"write", "pwrite64", "writev", "pwritev", "pwritev2", "ftruncate", "fallocate"}
LINE = re.compile(r"^(?:\[pid\s+)?(\d+)\]?\s+(.*)$")
CALL = re.compile(r"^([a-z_0-9]+)\((.*)\)\s+=\s+(-?\d+|0x[0-9a-f]+|\?)")


def _int(s):
    s = s.strip()
    return int(s, 16) if s.startswith(("0x", "-0x")) else int(s)


def _args(raw):
    """Top-level comma-separated arguments (strings and braces kept whole)."""
    out, depth, cur, q = [], 0, "", False
    i = 0
    while i < len(raw):
        c = raw[i]
        if q:
            cur += c
            if c == "\\":
                cur += raw[i + 1]
                i += 1
            elif c == '"':
                q = False
        elif c == '"':
            q, cur = True, cur + c
        elif c in "{[(":
            depth, cur = depth + 1, cur + c
        elif c in "}])":
            depth, cur = depth - 1, cur + c
        elif c == "," and depth == 0:
            out.append(cur.strip())
            cur = ""
        else:
            cur += c
        i += 1
    if cur.strip():
        out.append(cur.strip())
    return out


COMM_SELF = re.compile(r'^"/proc/self/task/\d+/comm"$')
COMM_PID = re.compile(r'^"/proc/(\d+)/task/\d+/comm"$')
CLONE_FILES, CLONE_THREAD, CLOSE_RANGE_UNSHARE = 0x400, 0x10000, 0x2
# Every call that can return a new descriptor; its return number loses any origin it had.
FD_RETURNING = {"open", "openat", "openat2", "creat", "dup", "socket", "accept", "accept4", "epoll_create",
                "epoll_create1", "signalfd", "signalfd4", "timerfd_create", "inotify_init", "inotify_init1",
                "fanotify_init", "pidfd_open", "pidfd_getfd", "memfd_secret", "userfaultfd", "perf_event_open", "bpf",
                "io_uring_setup", "open_tree", "fsopen", "fsmount", "fspick", "open_by_handle_at", "mq_open",
                "eventfd", "eventfd2", "memfd_create", "landlock_create_ruleset"}


class FdTables:
    """Descriptor origins per descriptor table (DESIGN-B build departure 2, as corrected after the reviews of 232bd06).

    Each traced process has a table; clone/fork/vfork/clone3 copy the parent's table, or share it with CLONE_FILES; a
    successful execve starts the process on an empty table (CLOEXEC descriptors close, a shared table is unshared; the
    origins of inherited descriptors are not carried, which can only refuse more). A successful unshare(CLONE_FILES) or
    close_range(CLOSE_RANGE_UNSHARE) gives the caller its own copy of its table. A process first seen without its
    clone has an empty table. An origin ends at close, at a close_range covering it, when the number is the target of
    dup2/dup3/fcntl-dup, and when any descriptor-returning call returns that number. Nothing is keyed by number alone
    across processes."""

    def __init__(self):
        self.of_pid, self.next_id, self.tables = {}, 0, {}

    def _new(self, origins=None):
        self.next_id += 1
        self.tables[self.next_id] = dict(origins or {})
        return self.next_id

    def table(self, pid):
        if pid not in self.of_pid:
            self.of_pid[pid] = self._new()
        return self.tables[self.of_pid[pid]]

    def cloned(self, parent, child, shared):
        if parent not in self.of_pid:
            self.of_pid[parent] = self._new()
        if shared:
            self.of_pid[child] = self.of_pid[parent]
        else:
            self.of_pid[child] = self._new(self.tables[self.of_pid[parent]])

    def unshared(self, pid):
        # A successful unshare(CLONE_FILES) or close_range(CLOSE_RANGE_UNSHARE): the caller gets a copy; the peers keep theirs.
        self.of_pid[pid] = self._new(self.table(pid))

    def execed(self, pid):
        self.of_pid[pid] = self._new()

    def exited(self, pid):
        # The table itself stays while another process still shares it. A reused pid starts empty.
        self.of_pid.pop(pid, None)


def _clone_flags(name, args):
    if name in ("fork", "vfork"):
        return 0
    if name == "clone3":
        m = re.search(r"flags=(0x[0-9a-f]+|\d+)", args[0]) if args else None
        return _int(m.group(1)) if m else None
    if name == "clone":
        m = re.search(r"flags=(0x[0-9a-f]+|\d+)", args[1]) if len(args) > 1 else None
        if m:
            return _int(m.group(1))
        try:
            return _int(args[1])  # -X raw prints clone(child_stack, flags, …) positionally on x86-64
        except (ValueError, IndexError):
            return None
    return None


def check_trace(text):
    """The list of refused calls in strace -f -qq -e trace=all -X raw output (pid-prefixed or not); empty is clean.

    One exception to r3.2 E4 / r3.3 F2 (build departure 2; the .NET runtime of `gen --check-out` does these whatever its
    settings, and none of them can reach a file): a write-type call is allowed on a descriptor whose origin, in the same
    process's descriptor table as this trace shows it (FdTables), is memfd_create (the runtime's W^X double mapping:
    ftruncate, mmap shared-writable), pipe/pipe2 or eventfd (internal wake-ups), a duplicate of fd 1 or 2 (Console), or
    an open of exactly /proc/self/task/<tid>/comm, or /proc/<this process's own pid>/task/<tid>/comm, without O_CREAT,
    O_TRUNC or O_TMPFILE (thread names). A clone whose flags cannot be read is refused. Nothing is attributed by fixture path."""
    refused, pending, fds = [], {}, FdTables()
    for raw in text.splitlines():
        m = LINE.match(raw)
        pid, body = (int(m.group(1)), m.group(2)) if m else (0, raw)
        if body.endswith("<unfinished ...>"):
            pending[pid] = body[: -len("<unfinished ...>")].rstrip()
            continue
        r = re.match(r"^<\.\.\. ([a-z_0-9]+) resumed>(.*)$", body)
        if r:
            body = pending.pop(pid, r.group(1) + "(") + r.group(2)
        if body.startswith(("+++", "---")) or not body:
            if "exited" in body or "killed" in body:
                fds.exited(pid)
            continue
        c = CALL.match(body)
        if not c:
            if body.startswith("syscall_"):
                refused.append(raw)
            continue
        name, args, ret = c.group(1), _args(c.group(2)), c.group(3)
        ok_ret = ret != "?" and not ret.startswith("-")
        tab = fds.table(pid)
        if ok_ret and name in FD_RETURNING:
            tab.pop(_int(ret), None)
        bad = False
        if name.startswith("syscall_") or name in OUTRIGHT:
            bad = True
        elif name in ("clone", "clone3", "fork", "vfork"):
            flags = _clone_flags(name, args)
            if flags is None:
                bad = True
            elif ok_ret and _int(ret) > 0:
                fds.cloned(pid, _int(ret), bool(flags & CLONE_FILES))
        elif name in ("execve", "execveat"):
            if ok_ret:
                fds.execed(pid)
        elif name in ("exit", "exit_group"):
            fds.exited(pid)
        elif name in ("open", "openat", "openat2", "creat"):
            if name == "creat":
                bad = True
            else:
                if name == "open":
                    path, flags = args[0], _int(args[1])
                elif name == "openat":
                    path, flags = args[1], _int(args[2])
                else:
                    fm = re.search(r"flags=(0x[0-9a-f]+|\d+)", args[2])
                    path, flags = args[1], (_int(fm.group(1)) if fm else -1)
                own = COMM_SELF.match(path) or (m.group(1) == str(pid) if (m := COMM_PID.match(path)) else False)
                comm = flags >= 0 and own and not flags & (0x40 | 0x200 | 0x400000)
                bad = flags < 0 or (bool(flags & O_WRITE_BITS) and not comm)
                if ok_ret and comm and flags & 0x3:
                    tab[_int(ret)] = "comm"
        elif name == "memfd_create":
            if ok_ret:
                tab[_int(ret)] = "memfd"
        elif name in ("pipe", "pipe2"):
            if ok_ret:
                for fd in re.findall(r"\d+", args[0]):
                    tab[int(fd)] = "pipe"
        elif name in ("eventfd", "eventfd2"):
            if ok_ret:
                tab[_int(ret)] = "eventfd"
        elif name in FD_WRITES:
            fd = _int(args[0])
            allowed = {"ftruncate": ("memfd",), "fallocate": ("memfd",)}.get(name, ("memfd", "pipe", "eventfd", "comm", "std"))
            bad = fd not in (1, 2) and tab.get(fd) not in allowed
        elif name == "close":
            bad = _int(args[0]) in (1, 2)
            if ok_ret:
                tab.pop(_int(args[0]), None)
        elif name == "unshare":
            if ok_ret and _int(args[0]) & CLONE_FILES:
                fds.unshared(pid)
        elif name == "close_range":
            lo, hi = _int(args[0]), _int(args[1]) & 0xFFFFFFFF
            bad = lo <= 2 and hi >= 1
            if ok_ret:
                if _int(args[2]) & CLOSE_RANGE_UNSHARE:
                    fds.unshared(pid)
                    tab = fds.table(pid)
                for fd in [f for f in tab if lo <= f <= hi]:
                    del tab[fd]
        elif name == "dup":
            if ok_ret:
                src = _int(args[0])
                origin = "std" if src in (1, 2) else tab.get(src)
                if origin:
                    tab[_int(ret)] = origin
        elif name in ("dup2", "dup3"):
            src, dst = _int(args[0]), _int(args[1])
            bad = dst in (1, 2)
            if ok_ret:
                origin = "std" if src in (1, 2) else tab.get(src)
                tab.pop(dst, None)
                if origin:
                    tab[dst] = origin
        elif name == "fcntl" or name == "fcntl64":
            cmd = _int(args[1])
            if cmd in (6, 7, 37, 38):  # F_SETLK F_SETLKW F_OFD_SETLK F_OFD_SETLKW
                bad = True
            elif cmd in (0, 1030):  # F_DUPFD F_DUPFD_CLOEXEC
                bad = ret != "?" and _int(ret) in (1, 2)
                if ok_ret:
                    src = _int(args[0])
                    origin = "std" if src in (1, 2) else tab.get(src)
                    tab.pop(_int(ret), None)
                    if origin:
                        tab[_int(ret)] = origin
            elif cmd == 2:  # F_SETFD
                bad = _int(args[0]) in (1, 2) and bool(_int(args[2]) & 1)
        elif name == "mmap":
            prot, flags, fd = _int(args[2]), _int(args[3]), _int(args[4])
            bad = bool(prot & 2) and bool(flags & 1) and (fd & 0xFFFFFFFF) != 0xFFFFFFFF and tab.get(fd) != "memfd"
        if bad:
            refused.append(raw)
    return refused


class TraceCheckerTests(unittest.TestCase):
    """r3.2 E4 and r3.3 F2's synthetic lines."""

    def refused(self, lines):
        return check_trace("\n".join(lines))

    def test_synthetic(self):
        cases = [
            (["dup2(0x5, 0x1) = 1", "write(0x1, \"x\", 0x1) = 1"], True),
            (["close(0x2) = 0", "openat(0xffffff9c, \"/x\", 0) = 2"], True),
            (["close(0x7) = 0", "write(0x7, \"x\", 0x1) = 1"], True),
            (["write(0x1, \"x\", 0x1) = 1", "write(0x2, \"y\", 0x1) = 1"], False),
            (["close_range(0, 0xffffffff, 0) = 0"], True),
            (["close_range(0x3, 0xffffffff, 0x4) = 0"], False),
            (["[pid  1234] dup2(0x5, 0x2) = 2"], True),
            (["splice(0x5, NULL, 0x1, NULL, 0x10, 0) = 16"], True),
            (["sendfile(0x1, 0x5, NULL, 0x10) = 16"], True),
            (["io_uring_setup(0x8, 0x7ffd) = 5"], True),
            (["openat(0xffffff9c, \"/f\", 0x80241) = 3"], True),
            (["openat(0xffffff9c, \"/f\", 0x80000) = 3"], False),
            (["openat2(0xffffff9c, \"/f\", {flags=0x42, mode=0, resolve=0}, 0x18) = 3"], True),
            (["flock(0x3, 0x6) = 0"], True),
            (["fcntl(0x3, 0x6, 0x7ffd) = 0"], True),
            (["fcntl(0x3, 0x406, 0x1) = 1"], True),
            (["fcntl(0x3, 0x406, 0x3) = 4"], False),
            (["fcntl(0x1, 0x2, 0x1) = 0"], True),
            (["mmap(NULL, 0x1000, 0x3, 0x1, 0x5, 0) = 0x7f00"], True),
            (["mmap(NULL, 0x1000, 0x3, 0x22, 0xffffffff, 0) = 0x7f00"], False),
            (["syscall_0x1c3(0x1, 0x2) = -1 ENOSYS"], True),
            (["rename(\"/a\", \"/b\") = -1 EROFS"], True),
            (["1234 openat(0xffffff9c, \"/f\", 0x241 <unfinished ...>", "1234 <... openat resumed>) = 3"], True),
            # The build-time exception: descriptors whose origin the trace shows.
            (["memfd_create(\"doublemapper\", 0x1) = 10", "ftruncate(10, 50278928384) = 0",
              "mmap(NULL, 0x1000, 0x3, 0x1, 10, 0) = 0x7f00"], False),
            (["pipe2([11, 12], 0x80000) = 0", "write(12, \"*\", 1) = 1"], False),
            (["openat(-100, \"/proc/self/task/77/comm\", 0x2) = 13", "write(13, \".NET\", 4) = 4"], False),
            (["openat(-100, \"/proc/self/task/77/comm\", 0x242) = 13"], True),
            (["openat(-100, \"/proc/self/task/77/environ\", 0x2) = 13"], True),
            (["pipe2([11, 12], 0x80000) = 0", "close(12) = 0", "openat(-100, \"/f\", 0) = 12", "write(12, \"x\", 1) = -1 EBADF"], True),
            (["memfd_create(\"m\", 0x1) = 10", "dup2(5, 10) = 10", "ftruncate(10, 1) = 0"], True),
            (["pipe2([11, 12], 0x80000) = 0", "ftruncate(12, 1) = 0"], True),
            (["openat(-100, \"/f\", 0) = 9", "mmap(NULL, 0x1000, 0x3, 0x1, 9, 0) = 0x7f00"], True),
            (["fcntl(1, 0x406, 0) = 25", "write(25, \"out\", 3) = 3"], False),
            (["fcntl(5, 0x406, 0) = 25", "write(25, \"out\", 3) = 3"], True),
            (["dup(2) = 9", "write(9, \"x\", 1) = 1"], False),
            (["flock(31, 0x5) = 0"], True),
            # After the reviews of 232bd06: origins never cross descriptor tables, and every close form ends them.
            (["100 memfd_create(\"m\", 0x1) = 10", "200 write(10, \"x\", 1) = 1"], True),
            (["100 memfd_create(\"x\", 0) = 5", "100 close_range(3, 10, 0) = 0", "100 write(5, \"x\", 1) = 1"], True),
            (["100 memfd_create(\"m\", 0x1) = 10", "100 close_range(10, 10, 0) = 0", "100 write(10, \"x\", 1) = 1"], True),
            (["openat(-100, \"/proc/1/task/1/comm\", 0x2) = 13", "write(13, \"x\", 1) = 1"], True),
            (["openat(-100, \"/proc/thread-self/comm\", 0x2) = 13"], True),
            # A thread (CLONE_FILES) shares its table; a fork copies it; an execve starts empty.
            (["100 pipe2([11, 12], 0x80000) = 0", "100 clone3({flags=0x3d0f00, exit_signal=0}, 88) = 101",
              "101 write(12, \"*\", 1) = 1"], False),
            (["100 pipe2([11, 12], 0x80000) = 0", "100 clone(0, 0x1200011, 0, 0, 0) = 102", "102 write(12, \"*\", 1) = 1"], False),
            (["100 clone(0, 0x1200011, 0, 0, 0) = 102", "102 pipe2([11, 12], 0x80000) = 0", "100 write(12, \"*\", 1) = 1"], True),
            (["100 pipe2([11, 12], 0x80000) = 0", "100 execve(\"/x\", [], []) = 0", "100 write(12, \"*\", 1) = 1"], True),
            (["100 clone3(0x7ffd, 88) = 103"], True),
            (["100 memfd_create(\"m\", 0x1) = 10", "100 dup2(10, 20) = 20", "100 ftruncate(20, 1) = 0"], False),
            (["100 memfd_create(\"m\", 0x1) = 10", "100 socket(1, 1, 0) = 10", "100 write(10, \"x\", 1) = 1"], True),
            # Own pid only. A failed close does not free the number. Exit drops the process's table.
            (["100 openat(-100, \"/proc/100/task/7/comm\", 0x2) = 13", "100 write(13, \"x\", 1) = 1"], False),
            (["100 openat(-100, \"/proc/101/task/7/comm\", 0x2) = 13"], True),
            (["100 memfd_create(\"m\", 0) = 5", "100 close(5) = -1 EINTR", "100 write(5, \"x\", 1) = 1"], False),
            (["100 memfd_create(\"m\", 0) = 5", "100 close_range(5, 5, 0) = -1 EINVAL", "100 write(5, \"x\", 1) = 1"], False),
            (["100 memfd_create(\"m\", 0) = 5", "100 +++ exited with 0 +++", "100 write(5, \"x\", 1) = 1"], True),
            (["100 memfd_create(\"m\", 0) = 5", "100 exit_group(0) = ?", "100 write(5, \"x\", 1) = 1"], True),
            # After the review of 001d613: a successful unshare(CLONE_FILES) or close_range(CLOSE_RANGE_UNSHARE) gives the
            # caller its own copy of the table; later origins in the former peer are not the caller's.
            (["100 clone3({flags=0x3d0f00, exit_signal=0}, 88) = 101", "101 unshare(0x400) = 0",
              "100 pipe2([11, 12], 0x80000) = 0", "101 write(12, \"*\", 1) = 1"], True),
            (["100 clone3({flags=0x3d0f00, exit_signal=0}, 88) = 101", "101 close_range(40, 50, 0x2) = 0",
              "100 pipe2([11, 12], 0x80000) = 0", "101 write(12, \"*\", 1) = 1"], True),
            (["100 clone3({flags=0x3d0f00, exit_signal=0}, 88) = 101", "101 unshare(0x400) = 0",
              "101 pipe2([11, 12], 0x80000) = 0", "100 write(12, \"*\", 1) = 1"], True),
            (["100 pipe2([11, 12], 0x80000) = 0", "100 clone3({flags=0x3d0f00, exit_signal=0}, 88) = 101",
              "101 unshare(0x400) = 0", "101 write(12, \"*\", 1) = 1"], False),
            (["100 clone3({flags=0x3d0f00, exit_signal=0}, 88) = 101", "101 unshare(0x400) = -1 EPERM",
              "100 pipe2([11, 12], 0x80000) = 0", "101 write(12, \"*\", 1) = 1"], False),
            (["100 pipe2([11, 12], 0x80000) = 0", "100 clone3({flags=0x3d0f00, exit_signal=0}, 88) = 101",
              "101 close_range(12, 12, 0x2) = 0", "100 write(12, \"*\", 1) = 1"], False),
            (["100 pipe2([11, 12], 0x80000) = 0", "100 clone3({flags=0x3d0f00, exit_signal=0}, 88) = 101",
              "101 close_range(12, 12, 0x2) = 0", "101 write(12, \"*\", 1) = 1"], True),
        ]
        for lines, bad in cases:
            with self.subTest(lines):
                self.assertEqual(bool(self.refused(lines)), bad, self.refused(lines))


# ---- T-L6, T-Q4, T-G: traced runs -----------------------------------------------------------------------------------

TRACE_FILTER = [("SystemCallFilter", "ptrace process_vm_readv")]  # strace needs ptrace inside the unit (a named test difference)


class TracedTests(SandboxBase):
    generator = True

    def setUp(self):
        super().setUp()
        if not os.path.exists(STRACE):
            skip_or_fail("strace is missing")
        self.tmp = os.path.join(self.f.base, "tmp")
        os.mkdir(self.tmp, 0o700)

    def strace_in_unit(self, lines, argv, extra_binds=()):
        trace = os.path.join(self.f.base, "trace-" + os.urandom(3).hex())
        os.mkdir(trace, 0o755)
        lines = lines + TRACE_FILTER + [("BindPaths", trace), ("ReadWritePaths", trace)] + list(extra_binds)
        rc, out, err = run_unit(lines, [STRACE, "-f", "-qq", "-e", "trace=all", "-X", "raw", "-o",
                                        os.path.join(trace, "t"), "--", *argv])
        return rc, out, err, read(os.path.join(trace, "t"), "r")

    def test_l6_what_start_up_opens_before_the_driver_s_first_statement(self):
        first = b"import os\nos.stat('/mm-t-l6-first-statement')\n" if False else b"open('/mm-t-l6-first-statement')\n"
        fixture = os.path.join(self.f.tools, "l6-driver.py")
        with open(fixture, "wb") as fh:
            fh.write(first)
        lines, _ = unit_lines(self.f, driver.NEXT_UNIT, False)
        trace = os.path.join(self.f.base, "l6trace")
        os.mkdir(trace, 0o755)
        lines = lines + TRACE_FILTER + [("BindPaths", trace), ("ReadWritePaths", trace)]
        rc, out, err = run_unit(lines, [STRACE, "-f", "-qq", "-e", "trace=open,openat,openat2", "-o",
                                        os.path.join(trace, "t"), "--", "/usr/bin/python3", "-I", "-c", LOADER, fixture,
                                        sha(first)])
        text = read(os.path.join(trace, "t"), "r")
        paths = []
        for line in text.splitlines():
            m = re.search(r'open(?:at2?)?\((?:[^,]+, )?"([^"]*)"', line)
            if m:
                if m.group(1) == "/mm-t-l6-first-statement":
                    break
                paths.append(m.group(1))
        else:
            self.fail("the fixture driver's first statement was not reached:\n" + text[-2000:] + err)
        # r3 §2.3 listed /usr, /etc/python3.14, /etc/ld.so.cache and /proc/self. Found at build: start-up (the time zone,
        # OpenSSL's FIPS probe for hashlib, the allocator) also reads exactly these root-owned files, read-only in the
        # sandbox; they are named as trust assumptions beside the interpreter (RESULT-B.md). Nothing else is allowed.
        allowed = ("/usr/", "/etc/python3.14/", "/proc/self/")
        exact = {"/etc/ld.so.cache", "/etc/localtime", "/etc/ubuntu-fips", "/proc/sys/crypto/fips_enabled",
                 "/proc/sys/vm/overcommit_memory", fixture}
        outside = sorted({p for p in paths if not p.startswith(allowed) and p not in exact})
        print("\nT-L6 opened before the first statement:\n" + "\n".join(sorted(set(paths))), file=sys.stderr)
        self.assertEqual(outside, [])

    def test_q4_q6_inside_success_and_refusal_traces(self):
        lines, _ = unit_lines(self.f, driver.NEXT_UNIT, False, ro_binds=True)
        spec = {"binds": [p for k, p in lines if k == "BindReadOnlyPaths"], "tables": self.f.tables,
                "exclusive": self.f.root, "generator": self.f.gen, "generator_sha256": self.f.gen_sha,
                "inaccessible": ["-/mnt/mudmaps/InternalRepos"]}
        before = tree_state(self.f.root)
        # Success.
        rc, out, err, text = self.strace_in_unit(lines, self.loader_argv(["--q6-inside", json.dumps(spec)]))
        self.assertEqual(rc, 0, out + err)
        self.assertIn(driver.Q6_INSIDE_MARK, out)
        self.assertEqual(check_trace(text), [], "q6-inside success")
        # Refusal at its first step (a malformed argument) and at its last (--check-out refusing).
        rc, out, err, text = self.strace_in_unit(lines, self.loader_argv(["--q6-inside", "{"]))
        self.assertEqual(rc, driver.Q6_FAILED, out + err)
        self.assertEqual(check_trace(text), [], "q6-inside first-step refusal")
        bad = os.path.join(self.f.tools, "badgen")
        os.makedirs(bad)
        exe = b"#!/usr/bin/python3 -I\nimport sys\nsys.stderr.write('--out refused: fixture\\n')\nsys.exit(3)\n"
        with open(os.path.join(bad, driver.GEN_EXE), "wb") as fh:
            fh.write(exe)
        os.chmod(os.path.join(bad, driver.GEN_EXE), 0o755)
        sums = f"{sha(exe)}  {driver.GEN_EXE}\n".encode()
        with open(os.path.join(bad, driver.SUMS_NAME), "wb") as fh:
            fh.write(sums)
        spec2 = dict(spec, generator=bad, generator_sha256=sha(sums))
        rc, out, err, text = self.strace_in_unit(lines, self.loader_argv(["--q6-inside", json.dumps(spec2)]))
        self.assertEqual(rc, driver.Q6_FAILED, out + err)
        self.assertIn("--check-out exited 3", out)
        self.assertEqual(check_trace(text), [], "q6-inside last-step refusal")
        self.assertEqual(tree_state(self.f.root), before)

    def test_g1_check_out_success_and_refusal_traces_on_a_writable_fixture(self):
        before = tree_state(self.f.root)
        tmp = os.path.join(self.f.base, "gtmp")
        os.mkdir(tmp, 0o700)
        argv = [STRACE, "-f", "-qq", "-e", "trace=all", "-X", "raw", "-o", os.path.join(self.f.base, "g1"), "--",
                os.path.join(self.f.gen, driver.GEN_EXE), "--check-out", self.f.tables]
        env = gen_env(tmp)
        # Outside a namespace / is root's, so the walk passes without the allowance; the trace is of the code path.
        r = subprocess.run(argv, capture_output=True, env=env, timeout=120)
        self.assertEqual(r.returncode, 0, r.stderr)
        refused = check_trace(read(os.path.join(self.f.base, "g1"), "r"))
        print(f"\nT-G1 check-out success: {len(refused)} refused call(s): {refused[:10]}", file=sys.stderr)
        self.assertEqual(refused, [])
        self.assertEqual(os.listdir(tmp), [], "the runtime wrote into TMPDIR")
        os.chmod(self.f.state, 0o777)
        argv[8] = os.path.join(self.f.base, "g2")
        r = subprocess.run(argv, capture_output=True, env=env, timeout=120)
        os.chmod(self.f.state, 0o755)
        self.assertEqual(r.returncode, 3, r.stderr)
        self.assertIn(b"--out refused:", r.stderr)
        refused = check_trace(read(os.path.join(self.f.base, "g2"), "r"))
        self.assertEqual(refused, [], refused[:10])
        self.assertEqual(os.listdir(tmp), [])
        after = tree_state(self.f.root)
        self.assertEqual(after, before)


# ---- T-Q0 and the Q6 inputs: the command text itself ----------------------------------------------------------------

def command_text():
    t = read(os.path.join(REPO, "deploy", "DEPLOY-CHECKLIST.md"), "r")
    return re.search(r"<!-- Q6-COMMAND-BEGIN -->\n```\n(.*?)```\n<!-- Q6-COMMAND-END -->", t, re.S).group(1)


class CommandTests(unittest.TestCase):
    """The full command text, with three test-only substitutions: the worktree path (a fixture folder), the date program
    (a fixture that prints a chosen time; r3.2 E3 used an unshare bind, which leaves systemd-run unusable, so the path is
    replaced instead) and, for the bound test, 600 s. Every anchor is the fixture file's real sha256."""

    def setUp(self):
        window_guard()
        if not have_manager():
            skip_or_fail("no user manager (systemctl --user)")
        if not os.path.isdir(test_q6.FIXTURE_BASE):
            skip_or_fail(f"{test_q6.FIXTURE_BASE} is missing (set MUDMAPS_FIXTURE_BASE)")
        self.base = tempfile.mkdtemp(prefix=f"mm-sbx-{os.getpid()}-cmd-", dir=test_q6.FIXTURE_BASE)
        self.addCleanup(shutil.rmtree, self.base, True)
        self.w = os.path.join(self.base, "tablegen")
        os.mkdir(self.w)
        self.marker = os.path.join(self.base, "preflight-ran")
        for name in ("q6-copy.py", "driver.py", "driver-loader.py", driver.NEXT_UNIT, driver.LIVE_UNIT):
            shutil.copy(os.path.join(HERE, name), os.path.join(self.w, name))
        self.preflight(f"echo ran \"$@\" > {self.marker}\necho \"cgroup $(cat /proc/self/cgroup)\"\n"
                       f"echo \"parent $(cat /proc/$PPID/cgroup)\"\n")
        self.date = os.path.join(self.base, "date")

    def preflight(self, body):
        with open(os.path.join(self.w, "tablegen-preflight.sh"), "w") as fh:
            fh.write("#!/usr/bin/bash\n" + body)

    def command(self, when, bound=None):
        with open(self.date, "w") as fh:
            fh.write(f"#!/usr/bin/bash\necho \"{when}\"\n")
        os.chmod(self.date, 0o755)
        c = command_text()
        c = c.replace("/mnt/mudmaps/worktrees/mud-maps/tools/tablegen", self.w)
        c = c.replace("TZ=America/Chicago /usr/bin/date", f"TZ=America/Chicago {self.date}")
        if bound:
            c = c.replace("/usr/bin/timeout --kill-after=10 600 ", f"/usr/bin/timeout --kill-after=10 {bound} ")
        h = {n: sha(read(os.path.join(self.w, n))) for n in os.listdir(self.w) if os.path.isfile(os.path.join(self.w, n))}
        for ph, n in (("<Q6-COPY SHA256>", "q6-copy.py"), ("<PREFLIGHT SHA256>", "tablegen-preflight.sh"),
                      ("<DRIVER SHA256>", "driver.py"), ("<LOADER SHA256>", "driver-loader.py"),
                      ("<NEXT TEMPLATE SHA256>", driver.NEXT_UNIT), ("<LIVE TEMPLATE SHA256>", driver.LIVE_UNIT)):
            c = c.replace(ph, h.get(n, "0" * 64))
        return c.replace("<C>", COMMIT).replace("<GEN SHA256>", "1" * 64)

    def run_cmd(self, text, timeout=120, trace=None):
        argv = ["/usr/bin/bash", "-c", text]
        if trace:
            argv = [STRACE, "-f", "-qq", "-e", "trace=execve,open,openat,openat2", "-o", trace, "--"] + argv
        r = subprocess.run(argv, capture_output=True, text=True, timeout=timeout, env=manager_env())
        return r

    def leftovers(self, settle=10.0):
        # A transient scope is stopped by the manager asynchronously after its last process exits, so a just-returned
        # command's scope can still list as active for a moment (seen on 001d613: 2 of 4 runs). Poll up to `settle`
        # seconds for both to be gone; whatever remains then is returned and fails the test (the runbook's end check
        # waits 15 s for the same reason).
        deadline = time.monotonic() + settle
        while True:
            q = [n for n in os.listdir(os.environ.get("XDG_RUNTIME_DIR", "/nonexistent")) if n.startswith("mm-q6.")]
            # A listing that fails or does not answer within the remaining budget is never read as empty.
            try:
                p = subprocess.run(["systemctl", "--user", "list-units", "--all", "--plain", "--no-legend", "--no-pager", "mm-q6-*"],
                                   capture_output=True, text=True, env=manager_env(),
                                   timeout=max(1.0, deadline - time.monotonic()))
                u = p.stdout if p.returncode == 0 else f"list-units exit {p.returncode}: {p.stdout}{p.stderr}"
            except subprocess.TimeoutExpired:
                u = "list-units did not answer"
            if (not q and not u) or time.monotonic() >= deadline:
                return q, u
            time.sleep(0.2)

    def test_q0_the_gate(self):
        if not os.path.exists(STRACE):
            skip_or_fail("strace is missing")
        for when, ok in (("2026-12-11 07:59:59", False), ("2026-12-11 08:00:00", True), ("2026-12-11 20:59:59", True),
                         ("2026-12-11 21:00:00", False), ("2026-12-11 03:00:00", False)):
            with self.subTest(when):
                if os.path.exists(self.marker):
                    os.unlink(self.marker)
                trace = os.path.join(self.base, "q0trace")
                r = self.run_cmd(self.command(when), trace=None if ok else trace)
                if ok:
                    self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
                    self.assertTrue(os.path.exists(self.marker), r.stdout + r.stderr)
                else:
                    self.assertEqual(r.returncode, 7, r.stdout + r.stderr)
                    self.assertIn("Q6 FAILED: window: Q6 runs only between 08:00 and 21:00 America/Chicago", r.stdout)
                    t = read(trace, "r")
                    self.assertNotIn(self.base + "/tablegen", t)
                    self.assertNotIn('"/mnt/mudmaps/worktrees', t)
                    self.assertNotIn("mm-q6.", t)
                    self.assertIsNone(re.search(r'execve\("[^"]*(systemctl|systemd-run|mktemp|python3)"', t), t[-2000:])
                    self.assertFalse(os.path.exists(self.marker))
                self.assertEqual(self.leftovers(), ([], ""))

    def test_q0_the_bound(self):
        self.preflight("sleep 60\n")
        t0 = time.monotonic()
        r = self.run_cmd(self.command("2026-12-11 10:00:00", bound=5), timeout=60)
        self.assertLess(time.monotonic() - t0, 5 + 10 + 5, r.stdout + r.stderr)
        self.assertNotEqual(r.returncode, 0)
        time.sleep(1)
        self.assertEqual(self.leftovers(), ([], ""))

    def test_inputs_a_bad_input_never_reaches_the_preflight(self):
        names = ["tablegen-preflight.sh", "driver.py", "driver-loader.py", driver.NEXT_UNIT, driver.LIVE_UNIT]
        for name in names:
            for kind in ("fifo", "oversize", "directory", "link", "changed byte"):
                with self.subTest(f"{name}: {kind}"):
                    if os.path.exists(self.marker):
                        os.unlink(self.marker)
                    good = self.command("2026-12-11 10:00:00")  # anchors of the good files
                    p = os.path.join(self.w, name)
                    keep = read(p)
                    os.unlink(p)
                    if kind == "fifo":
                        os.mkfifo(p)
                    elif kind == "oversize":
                        with open(p, "wb") as fh:
                            fh.write(b"#" * (2097152 + 1))
                    elif kind == "directory":
                        os.mkdir(p)
                    elif kind == "link":
                        real = os.path.join(self.base, "real-" + name)
                        with open(real, "wb") as fh:
                            fh.write(keep)
                        os.symlink(real, p)
                    else:
                        with open(p, "wb") as fh:
                            fh.write(keep[:-1] + bytes([keep[-1] ^ 1]))
                    t0 = time.monotonic()
                    r = self.run_cmd(good, timeout=90)
                    self.assertLess(time.monotonic() - t0, 60)
                    self.assertNotEqual(r.returncode, 0)
                    self.assertTrue("Q6 FAILED: copy:" in r.stdout or "FAILED" in r.stdout + r.stderr, r.stdout + r.stderr)
                    self.assertFalse(os.path.exists(self.marker), f"{name} {kind}: the preflight ran")
                    self.assertEqual(self.leftovers(), ([], ""))
                    if os.path.isdir(p) and not os.path.islink(p):
                        os.rmdir(p)
                    else:
                        os.unlink(p)
                    with open(p, "wb") as fh:
                        fh.write(keep)

    def test_inputs_q6_copy_py_as_a_fifo_a_link_or_changed(self):
        p = os.path.join(self.w, "q6-copy.py")
        keep = read(p)
        good = self.command("2026-12-11 10:00:00")
        for kind in ("fifo", "link", "changed byte"):
            with self.subTest(kind):
                os.unlink(p)
                if kind == "fifo":
                    os.mkfifo(p)
                elif kind == "link":
                    real = os.path.join(self.base, "real-q6-copy.py")
                    with open(real, "wb") as fh:
                        fh.write(keep)
                    os.symlink(real, p)
                else:
                    with open(p, "wb") as fh:
                        fh.write(keep + b"#")
                r = self.run_cmd(good, timeout=60)
                self.assertNotEqual(r.returncode, 0)
                self.assertFalse(os.path.exists(self.marker))
                self.assertEqual(self.leftovers(), ([], ""))
                os.unlink(p)
                with open(p, "wb") as fh:
                    fh.write(keep)

    def test_placement_and_a_good_run(self):
        r = self.run_cmd(self.command("2026-12-11 10:00:00"))
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("Q6 start: 2026-12-11 10:00:00 America/Chicago", r.stdout)
        self.assertIn(f"--commit {COMMIT}", read(self.marker, "r"))
        cg = [l for l in r.stdout.splitlines() if l.startswith(("cgroup ", "parent "))]
        print("\nplacement (the fixture preflight and its parent, the scope's bash):\n" + "\n".join(cg), file=sys.stderr)
        self.assertTrue(all("/mm-q6-cmd-" in l and l.endswith(".scope") for l in cg), cg)
        self.assertEqual(self.leftovers(), ([], ""))


# ---- the cleanup helper against real units (r3.4 G2, r3.5 H1) -------------------------------------------------------

GUARD_SYSTEMCTL = """#!/usr/bin/bash
# Test guard: the real systemctl, except that the timers are never disabled or read here (the helper's step D).
for a in "$@"; do case $a in disable|is-enabled|enable|mask|start) echo "guard: $a refused in the test" >&2; exit 1 ;; esac; done
exec /usr/bin/systemctl "$@"
"""


class CleanupRealTests(unittest.TestCase):
    def setUp(self):
        window_guard()
        if not have_manager():
            skip_or_fail("no user manager (systemctl --user)")
        self.dir = tempfile.mkdtemp(prefix="mm-t-clean-")
        self.addCleanup(shutil.rmtree, self.dir, True)
        with open(os.path.join(self.dir, "systemctl"), "w") as fh:
            fh.write(GUARD_SYSTEMCTL)
        os.chmod(os.path.join(self.dir, "systemctl"), 0o755)

    def test_a_real_scope_is_cleaned_and_an_unrelated_process_lives(self):
        unrelated = subprocess.Popen(["/usr/bin/bash", "-c", "exec -a 'sleep 300 # mm-q6 q6-copy.py' sleep 300"],
                                     env=manager_env())
        self.addCleanup(lambda: (unrelated.kill(), unrelated.wait()))
        scope = subprocess.Popen(["systemd-run", "--user", "--scope", "--collect", "--quiet", "--unit=mm-q6-cmd-t", "--",
                                  "sleep", "300"], env=manager_env())
        self.addCleanup(lambda: scope.poll() is None and (scope.kill(), scope.wait()))
        for _ in range(50):
            if subprocess.run(["systemctl", "--user", "is-active", "mm-q6-cmd-t.scope"], capture_output=True,
                              env=manager_env()).returncode == 0:
                break
            time.sleep(0.1)
        r = subprocess.run(["/usr/bin/bash", "--noprofile", "--norc", "-c",
                            f"source {test_q6.RUNBOOK}\nq6__cleanup_with '{self.dir}:/usr/bin:/bin' 3"],
                           capture_output=True, text=True, timeout=300, env=manager_env())
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertRegex(r.stdout, r"clean after step [AB]")
        scope.wait(timeout=30)
        self.assertIsNone(unrelated.poll(), "the unrelated process was signalled")


if __name__ == "__main__":
    unittest.main(verbosity=2)
