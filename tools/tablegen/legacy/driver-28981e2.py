#!/usr/bin/python3 -I
"""The nightly driver of the component tables (merrick:02411).

One run builds every library's table from its latest stable NuGet release through the generator's one-shot commands
(`table`, then `index` last), and writes nothing itself except its own dot-named files in the table directory:

  .tablegen-off              the off switch (sentinel:02407 A7): present, the run logs, exits 0 and writes nothing
  .tablegen-driver.lock      one driver run at a time, for the whole transaction (codebringer:02404 section 8)
  .tablegen-driver.inflight  the durable skip marker (sentinel:02395 G7), written and fsynced before each child
  .tablegen-driver.skip      which library a killed run was building, and for how many runs it is skipped

The server never opens these: it refuses every name that starts with a dot (TableFileIo.PlainName).

Order of a run (sentinel:02398 A1, sentinel:02403 section 4, sentinel:02407 section 4):
  1. the off switch, first;
  2. the table directory checked (U-5) and the driver lock taken;
  3. the generator's files checked against the sha256 the unit names (A1), before any child; a mismatch exits 2;
  4. passes, at most --max-passes: every needed version (dependency first), then every repository's release; a pass
     that changed no file, found no new need, hit no 64-need cap and had every child exit 0 is settled;
  5. each failed job retried once at the end; if that changed something the passes go on (within the cap);
  6. `index`, only for a settled set.

Every child runs alone, in its own process group, with an environment built from nothing (U-4), a scratch directory,
DOTNET_GCHeapHardLimit, a timeout (killed and reaped with its whole group) and capped output.

Exit codes: 0 settled and indexed (or off); 2 generator check failed (A1); 3 another run holds the lock; 4 the table
directory or a setting is refused; 10 indexed, with libraries left for the next night; 11 not settled, no index.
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

STABLE = re.compile(r"(0|[1-9][0-9]{0,8})(\.(0|[1-9][0-9]{0,8})){2,3}")  # sentinel:02407 N-6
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
    p = argparse.ArgumentParser(prog="driver.py", description="Build the component tables once (merrick:02411).")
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
    a = p.parse_args(argv)
    if not (1 <= a.max_passes <= 12 and 1 <= a.child_timeout <= 1800 and 1 <= a.deadline_minutes <= 60
            and 1 <= a.file_timeout <= 600 and 128 <= a.heap_mb <= 1800 and 1024 <= a.log_cap <= 1 << 20):
        p.error("a setting is out of range")
    a.scratch = a.scratch or tempfile.gettempdir()
    return a


def main(argv):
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
    # 2. The table directory (U-5) and the driver lock (one run at a time, for the whole run).
    try:
        check_directory(a.tables)
        dirfd = os.open(a.tables, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC)
    except (OSError, ValueError) as e:
        log(f"refused: the table directory: {e}")
        return REFUSED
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
    d.load_skips()
    settled, failed = d.build()
    if not settled:
        log(f"no index: the set did not settle; the served index stays ({d.children} children, {time.monotonic() - start:.0f}s)")
        return UNSETTLED
    if d.remaining() < 30:
        log("no index: the run cap is reached; the served index stays")
        return UNSETTLED
    r, _ = d.run(None)
    if r.rc != GEN_OK:
        log("no index: the index child failed; the served index stays")
        return UNSETTLED
    left = sorted(f"{j[0]} {j[1] or 'release'} ({why})" for j, why in failed.items())
    left += sorted(f"{repo} (skipped)" for repo in d.skipped)
    log(f"indexed; {d.children} children; {time.monotonic() - start:.0f}s")
    if left:
        log("left for the next night: " + "; ".join(left))
        return PARTIAL
    return OK


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
