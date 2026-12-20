#!/usr/bin/python3 -I
"""Q6's decisions (DESIGN-B r2 §7 T-S6 with H2 mocked as r3.2 E1 says) on a real fixture tree, and the runbook helper
(r3.4 G1, G2; r3.5 H1; r3.6 J1) with a fixture systemctl. The fixture tree is also used by test_sandbox.py.

The fixture lives under /mnt/mudmaps/tmp/mm-sbx-<pid>-<n>/ (mudmaps 775 ancestors, like the real ones) and is removed after.
No unit file is written into the user manager; the manager is never asked to load, start or stop anything here.
Run: python3 -I tools/tablegen/test_q6.py
"""

import datetime
import hashlib
import json
import os
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
import zoneinfo

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import driver  # noqa: E402

FIXTURE_BASE = os.environ.get("MUDMAPS_FIXTURE_BASE", "/mnt/mudmaps/tmp")  # a folder whose ancestors are like the real ones
COMMIT = "c" * 40
CHI = zoneinfo.ZoneInfo("America/Chicago")
REQUIRED = os.environ.get("MUDMAPS_REQUIRE_SANDBOX") == "1"


def sha(b):
    return hashlib.sha256(b).hexdigest()


def read(path, mode="rb"):
    with open(path, mode) as f:
        return f.read()


class Fixture:
    """A fixture install: <base>/state/mudmaps-tables (root, lock, t1-v2), <base>/tools/mudmaps-tablegen (driver-C.py,
    generator-C.d/gen), <base>/units (the installed unit files), <base>/private (the Q6 private copies)."""

    def __init__(self, generator=None):
        if not os.path.isdir(FIXTURE_BASE):
            raise unittest.SkipTest(f"{FIXTURE_BASE} is missing")
        self.base = tempfile.mkdtemp(prefix=f"mm-sbx-{os.getpid()}-", dir=FIXTURE_BASE)
        os.chmod(self.base, 0o755)
        self.state = os.path.join(self.base, "state")
        self.root = os.path.join(self.state, "mudmaps-tables")
        self.tables = os.path.join(self.root, "t1-v2")
        self.tools_parent = os.path.join(self.base, "tools")
        self.tools = os.path.join(self.tools_parent, "mudmaps-tablegen")
        self.units = os.path.join(self.base, "units")
        self.private = os.path.join(self.base, "private")
        for d in (self.state, self.root, self.tables, self.tools_parent, self.tools, self.units, self.private):
            os.makedirs(d, exist_ok=True)
            os.chmod(d, 0o755)
        os.chmod(self.private, 0o700)
        fd = os.open(os.path.join(self.root, driver.LOCK_NAME), os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        os.close(fd)
        # The private copies (what the Q6 command would have checked against the anchors).
        for name in ("driver.py", "driver-loader.py", driver.NEXT_UNIT, driver.LIVE_UNIT):
            data = read(os.path.join(HERE, name))
            if name.endswith(".service"):
                data = data.replace(b"/mnt/mudmaps/tools/mudmaps-tablegen", self.tools.encode()) \
                           .replace(b"/mnt/mudmaps/state/mudmaps-tables", self.root.encode())
            with open(os.path.join(self.private, name), "wb") as f:
                f.write(data)
        self.driver_bytes = read(os.path.join(HERE, "driver.py"))
        self.driver_sha = sha(self.driver_bytes)
        # The installed driver.
        self.driver_path = os.path.join(self.tools, f"driver-{COMMIT}.py")
        with open(self.driver_path, "wb") as f:
            f.write(self.driver_bytes)
        os.chmod(self.driver_path, 0o444)
        # The installed generator: a real published folder when given, else a fixture one (A1 only).
        self.gen = os.path.join(self.tools, f"generator-{COMMIT}.d", "gen")
        if generator:
            shutil.copytree(generator, os.path.dirname(self.gen), symlinks=True)
            self.gen_sha = read(os.path.join(os.path.dirname(self.gen), "gen.sha256"), "r").split()[0]
        else:
            os.makedirs(self.gen)
            exe = b"#!/bin/sh\nexit 0\n"
            with open(os.path.join(self.gen, driver.GEN_EXE), "wb") as f:
                f.write(exe)
            os.chmod(os.path.join(self.gen, driver.GEN_EXE), 0o755)
            sums = f"{sha(exe)}  {driver.GEN_EXE}\n".encode()
            with open(os.path.join(self.gen, driver.SUMS_NAME), "wb") as f:
                f.write(sums)
            self.gen_sha = sha(sums)
        self.saved = {k: getattr(driver, k) for k in ("TOOLS", "STATE_ROOT", "unit_dir", "q6_now", "q6_monotonic",
                                                      "show_unit", "manager_identity", "run_inside")}
        driver.TOOLS, driver.STATE_ROOT = self.tools, self.root
        driver.unit_dir = lambda: self.units

    def close(self):
        for k, v in self.saved.items():
            setattr(driver, k, v)
        for dirpath, dirs, files in os.walk(self.base):
            for n in dirs + files:
                p = os.path.join(dirpath, n)
                if not os.path.islink(p):
                    os.chmod(p, 0o755 if os.path.isdir(p) else 0o644)
        shutil.rmtree(self.base)

    def render(self, unit, live=False, gen_sha=None, driver_sha=None):
        tpl = read(os.path.join(self.private, unit), "r")
        return driver.render_unit(tpl, COMMIT, driver_sha or self.driver_sha, gen_sha or self.gen_sha, "t1-v2", live)

    def install(self, unit, text):
        path = os.path.join(self.units, unit)
        if os.path.exists(path):
            os.chmod(path, 0o644)
        with open(path, "w", encoding="utf-8") as f:
            f.write(text)
        return path

    def argv(self, text):
        return driver.parse_exec([v for k, v in driver.service_lines(text) if k == "ExecStart"][0])

    def good_props(self, unit, text):
        argv = self.argv(text)
        joined = " ".join(argv)
        return {"LoadState": ["loaded"], "FragmentPath": [os.path.join(self.units, unit)], "DropInPaths": [""],
                "NeedDaemonReload": ["no"], "Transient": ["no"], "ActiveState": ["inactive"],
                "ExecStart": [f"{{ path={argv[0]} ; argv[]={joined} ; ignore_errors=no ; start_time=[n/a] ; "
                              f"stop_time=[n/a] ; pid=0 ; code=(null) ; status=0/0 }}"],
                "ExecStartEx": [f"{{ path={argv[0]} ; argv[]={joined} ; flags= ; start_time=[n/a] ; "
                                f"stop_time=[n/a] ; pid=0 ; code=(null) ; status=0/0 }}"]}

    def args(self, unit, live=False):
        a = ["--private", self.private, "--commit", COMMIT, "--generator-sha256", self.gen_sha, "--unit", unit,
             "--tables-dir", "t1-v2", "--started", "2026-12-11 10:00:00"]
        return a + (["--live-repointed"] if live else [])


def at(hour, minute=0, second=0):
    return lambda: datetime.datetime(2026, 12, 11, hour, minute, second, tzinfo=CHI)


def devino(path):
    st = os.stat(path, follow_symlinks=False)
    return f"{st.st_dev}:{st.st_ino}"


class Q6Harness(unittest.TestCase):
    """Q6 with the manager mocked (show_unit, manager_identity) and the sandbox half replaced by a report built from the
    fixture as a good transient unit would see it. test_sandbox.py runs the real sandbox half."""

    live = False

    def setUp(self):
        self.f = Fixture()
        self.addCleanup(self.f.close)
        self.unit = driver.LIVE_UNIT if self.live else driver.NEXT_UNIT
        self.text = self.f.render(self.unit, self.live)
        self.f.install(self.unit, self.text)
        self.props = self.f.good_props(self.unit, self.text)
        driver.q6_now = at(10)
        driver.show_unit = lambda name: self.props
        driver.manager_identity = lambda: ("259.9", "396")
        self.inside_calls = []
        self.inside_override = None
        driver.run_inside = self.fake_inside
        self.out = []
        orig_log = driver.log
        driver.log = self.out.append
        self.addCleanup(setattr, driver, "log", orig_log)
        self.execs = []
        real_popen = subprocess.Popen

        def popen(argv, *a, **k):
            self.execs.append(list(argv))
            return real_popen(argv, *a, **k)
        subprocess.Popen = popen
        self.addCleanup(setattr, subprocess, "Popen", real_popen)

    def fake_inside(self, argv):
        self.inside_calls.append(argv)
        spec = json.loads(argv[-1])
        paths = {p: devino(p) for p in spec["binds"] + [spec["tables"]] + ([spec["exclusive"]] if spec["exclusive"] else [])}
        lock = os.path.join(spec["exclusive"] or spec["tables"], driver.LOCK_NAME)
        key = "shared" if spec["exclusive"] else "own"
        rep = {"paths": paths, "locks": {key: devino(lock) if os.path.exists(lock) else None},
               "generator": devino(spec["generator"]), "driver": devino(argv[argv.index("--q6-inside") - 2])}
        if self.inside_override:
            self.inside_override(rep)
        out = f"out walk passed: {devino(spec['tables'])}\n{driver.Q6_INSIDE_MARK}{json.dumps(rep)}\n"
        return 0, out.encode(), b""

    def q6(self):
        rc = driver.q6_main(self.f.args(self.unit, self.live))
        return rc, "\n".join(self.out)

    def assert_failed(self, step, text=None):
        rc, out = self.q6()
        self.assertEqual(rc, driver.Q6_FAILED, out)
        self.assertIn(f"Q6 FAILED: {step}:", out)
        if text:
            self.assertIn(text, out)
        return out

    def assert_passed(self):
        rc, out = self.q6()
        self.assertEqual(rc, 0, out)
        self.assertIn(f"Q6 passed (an observation at 2026-12-11T10:00:00-06:00; commit label {COMMIT}):", out)
        return out


class Q6NextUnitTests(Q6Harness):
    def test_passes(self):
        out = self.assert_passed()
        self.assertIn("started 2026-12-11 10:00:00", out)
        self.assertEqual(len(self.inside_calls), 1)
        argv = self.inside_calls[0]
        self.assertEqual(argv[:8], [driver.SYSTEMD_RUN, "--user", "--wait", "--pipe", "--collect", "--quiet",
                                    argv[6], "-p"])
        self.assertTrue(argv[6].startswith("--unit=mm-q6-in-"))
        props = [argv[i + 1] for i, a in enumerate(argv[:argv.index("--")]) if a == "-p"]
        self.assertIn("RuntimeMaxSec=600", props)
        self.assertFalse(any(p.startswith(("BindPaths=", "ReadWritePaths=")) for p in props), props)
        self.assertIn(f"BindReadOnlyPaths={self.f.tables}", props)
        # Q6 never runs an installed copy on the host.
        self.assertFalse(any(self.f.driver_path in a for a in self.execs), self.execs)

    # H1
    def test_h1_a_changed_sandbox_line(self):
        self.f.install(self.unit, self.text.replace("ProtectHome=tmpfs", "ProtectHome=read-only"))
        self.assert_failed("H1", "differs from the reviewed render")

    def test_h1_an_added_bind_with_a_colon_mapping(self):
        self.f.install(self.unit, self.text.replace("PrivateTmp=yes", f"BindPaths={self.f.base}:/x\nPrivateTmp=yes"))
        self.assert_failed("H1")

    def test_h1_an_extra_option(self):
        self.f.install(self.unit, self.text.replace("--heap-mb 1024", "--heap-mb 1024 --max-passes 1"))
        self.assert_failed("H1")

    def test_h1_the_unit_s_hash_differs_from_the_anchor(self):
        self.f.install(self.unit, self.f.render(self.unit, self.live, driver_sha="0" * 64))
        self.assert_failed("H1")

    def test_h1_a_link_in_place_of_the_unit_file(self):
        real = os.path.join(self.f.base, "real.service")
        with open(real, "w") as fh:
            fh.write(self.text)
        os.unlink(os.path.join(self.f.units, self.unit))
        os.symlink(real, os.path.join(self.f.units, self.unit))
        self.assert_failed("H1", "could not be read")

    # H2
    def test_h2_each_field_wrong(self):
        cases = {"LoadState": "not-found", "FragmentPath": "/elsewhere.service", "DropInPaths": "/x/override.conf",
                 "NeedDaemonReload": "yes", "Transient": "yes", "ActiveState": "activating"}
        for key, value in cases.items():
            with self.subTest(key):
                good = self.props[key]
                self.props[key] = [value]
                self.out.clear()
                self.assert_failed("H2")
                self.props[key] = good
        self.props["ActiveState"] = ["active"]
        self.out.clear()
        self.assert_failed("H2")

    def test_h2_a_control_drop_in(self):
        self.props["DropInPaths"] = ["/run/user/1000/systemd/user.control/x.service.d/50-MemoryMax.conf"]
        self.assert_failed("H2", "drop-ins")

    def test_h2_execstart_one_word_off_a_flag_a_second_entry_or_missing(self):
        good = dict(self.props)
        for name, change in (
                ("one word off", lambda p: p.update(ExecStart=[p["ExecStart"][0].replace("--heap-mb 1024", "--heap-mb 1023")])),
                ("ex flags", lambda p: p.update(ExecStartEx=[p["ExecStartEx"][0].replace("flags= ;", "flags=ignore-failure ;")])),
                ("second entry", lambda p: p.update(ExecStart=[p["ExecStart"][0] + " ; " + p["ExecStart"][0]])),
                ("second line", lambda p: p.update(ExecStart=p["ExecStart"] * 2)),
                ("missing", lambda p: p.pop("ExecStartEx"))):
            with self.subTest(name):
                self.props = dict(good)
                change(self.props)
                self.out.clear()
                self.assert_failed("H2")

    def test_h2_the_manager_changed_between_h2_and_h9(self):
        ids = iter([("259.9", "396"), ("259.9", "397")])
        driver.manager_identity = lambda: next(ids)
        self.assert_failed("H9", "the user manager changed")

    # H3
    def test_h3_the_installed_driver_differs(self):
        os.chmod(self.f.driver_path, 0o644)
        with open(self.f.driver_path, "ab") as fh:
            fh.write(b"\n# changed\n")
        self.assert_failed("H3", "differs from the anchored driver")

    def test_h3_a_link_or_a_hard_link_in_place_of_the_driver(self):
        os.link(self.f.driver_path, os.path.join(self.f.base, "hard.py"))
        self.assert_failed("H3", "one link")

    # H4
    def test_h4_a_wrong_generator_hash(self):
        with open(os.path.join(self.f.gen, driver.GEN_EXE), "ab") as fh:
            fh.write(b"# changed\n")
        self.assert_failed("H4", "generator check failed")

    # H5
    def test_h5_an_ancestor_above_the_bind_is_0777(self):
        os.chmod(self.f.state, 0o777)
        self.assert_failed("H5", "writable by group or other")

    def test_h5_a_link_in_place_of_a_bind_source(self):
        real = os.path.join(self.f.base, "realroot")
        os.rename(self.f.root, real)
        os.symlink(real, self.f.root)
        self.assert_failed("H5", "a component is missing, a link or not a directory")

    # H6
    def test_h6_the_shared_lock_missing_or_0644(self):
        lock = os.path.join(self.f.root, driver.LOCK_NAME)
        os.chmod(lock, 0o644)
        self.assert_failed("H6", "mode 0600")
        os.unlink(lock)
        self.out.clear()
        self.assert_failed("H6", "the shared lock is missing")

    # H9
    def test_h9_a_bind_source_swapped_between_h5_and_h8(self):
        other = devino(self.f.base)
        self.inside_override = lambda rep: rep["paths"].__setitem__(self.f.tables, other)
        self.assert_failed("H9", self.f.tables)

    def test_h9_the_generator_s_check_out_names_another_folder(self):
        def fake(argv):
            rc, out, err = Q6Harness.fake_inside(self, argv)
            return rc, out.replace(b"out walk passed: ", b"out walk passed: 1"), err
        driver.run_inside = fake
        self.assert_failed("H9", "--check-out")

    def test_h8_the_sandbox_half_failing(self):
        driver.run_inside = lambda argv: (5, b"Q6 FAILED: inside: x\n", b"")
        self.assert_failed("H8")

    # H0
    def test_h0_the_window(self):
        for when, ok in ((at(7, 59, 59), False), (at(8), True), (at(20, 59, 59), True), (at(21), False), (at(3), False)):
            with self.subTest(when().isoformat()):
                driver.q6_now = when
                self.out.clear()
                rc, out = self.q6()
                if ok:
                    self.assertEqual(rc, 0, out)
                else:
                    self.assertEqual(rc, driver.Q6_FAILED)
                    self.assertIn("Q6 FAILED: H0: window", out)

    def test_h0_the_monotonic_step_limit_is_not_extended_by_the_wall_clock(self):
        ticks = iter([0.0] + [100.0] * 4 + [600.0] * 50)
        driver.q6_monotonic = lambda: next(ticks)
        walls = iter([at(10)()] * 3 + [at(9)()] * 50)  # the wall clock steps back an hour: no help
        driver.q6_now = lambda: next(walls)
        out = self.assert_failed("H0", "more than 9 minutes")
        self.assertNotIn("Q6 passed", out)


class Q6LiveUnitTests(Q6Harness):
    live = True

    def test_passes_as_part_3_installs_it(self):
        out = self.assert_passed()
        self.assertIn("driver lock: absent", out)
        rendered = self.f.render(driver.LIVE_UNIT, True)
        self.assertIn(f"{self.f.tools}/driver-{COMMIT}.py {self.f.driver_sha} --tables {self.f.root}/t1-v2 ", rendered)
        self.assertIn(f"--generator {self.f.tools}/generator-{COMMIT}.d/gen ", rendered)

    def test_the_live_unit_s_own_lock_when_present_must_be_0600(self):
        lock = os.path.join(self.f.tables, driver.LOCK_NAME)
        fd = os.open(lock, os.O_WRONLY | os.O_CREAT, 0o644)
        os.close(fd)
        os.chmod(lock, 0o644)
        self.assert_failed("H6")

    def test_the_live_unit_needs_live_repointed(self):
        rc = driver.q6_main([a for a in self.f.args(self.unit, True) if a != "--live-repointed"])
        self.assertEqual(rc, driver.Q6_FAILED)


# ---- the runbook helper ---------------------------------------------------------------------------------------------

RUNBOOK = os.path.join(HERE, "q6-runbook.sh")


def bash(script, path_dir=None, timeout=300):
    env = {"PATH": "/usr/bin:/bin", "HOME": os.environ.get("HOME", "/tmp")}
    if os.environ.get("XDG_RUNTIME_DIR"):
        env["XDG_RUNTIME_DIR"] = os.environ["XDG_RUNTIME_DIR"]
    return subprocess.run(["/usr/bin/bash", "--noprofile", "--norc", "-c", f"source {RUNBOOK}\n{script}"],
                          capture_output=True, text=True, timeout=timeout, env=env)


class WatchTests(unittest.TestCase):
    def test_q6_watch(self):
        cases = [("2026-12-11 08:00:00", "2026-12-11 08:09:00", "ok"), ("2026-12-11 20:59:00", "2026-12-11 21:09:00", "ok"),
                 ("2026-12-11 21:00:00", "2026-12-11 21:16:00", "stop"), ("2026-12-11 10:00:00", "2026-12-11 10:16:00", "stop"),
                 ("2026-12-11 10:00:00", "2026-12-11 09:59:00", "stop"), ("2026-12-11 23:59:00", "2026-12-12 00:01:00", "stop"),
                 ("2026-12-11 10:00:00", "2026-12-12 03:00:00", "stop"), ("2026-12-11 10:00:00", "2026-12-11 10:15:00", "ok"),
                 ("garbage", "2026-12-11 10:00:00", "stop")]
        for s, n, want in cases:
            with self.subTest(f"{s} -> {n}"):
                self.assertEqual(bash(f'q6_watch "{s}" "{n}"').stdout.strip(), want)

    def test_the_helper_contains_no_kill_with_a_numeric_argument(self):
        import re
        text = read(RUNBOOK, "r")
        code = "\n".join(l for l in text.splitlines() if not l.lstrip().startswith("#"))
        self.assertIsNone(re.search(r"(?<![-\w])kill\s+[^\n]*?(?<![\w=-])-?[0-9]+\b", code))
        self.assertNotIn("pkill", "\n".join(l for l in text.splitlines() if not l.lstrip().startswith("#")))


FAKE_SYSTEMCTL = r"""#!/usr/bin/bash
# A fixture systemctl: behaviour from $FIX/<verb>.{rc,out,hang}; every call is logged to $FIX/calls.
FIX=__FIX__
shift  # --user
args=("$@"); verb=${args[0]}; [[ $verb == --no-block ]] && verb=${args[1]}
echo "$*" >> "$FIX/calls"
n=$(grep -c "^$verb\$" "$FIX/seen" 2>/dev/null); echo "$verb" >> "$FIX/seen"
[[ -e "$FIX/$verb.hang" ]] && exec sleep 600
if [[ -e "$FIX/$verb.$((n+1)).out" ]]; then cat "$FIX/$verb.$((n+1)).out"; elif [[ -e "$FIX/$verb.out" ]]; then cat "$FIX/$verb.out"; fi
if [[ -e "$FIX/$verb.$((n+1)).rc" ]]; then exit "$(cat "$FIX/$verb.$((n+1)).rc")"; fi
[[ -e "$FIX/$verb.rc" ]] && exit "$(cat "$FIX/$verb.rc")"
exit 0
"""

# A fixture filter in front of the real od, tr, sed or awk. It drains its input first (so the client has exited and logged
# its verb), then acts as the real tool unless $FIX/<tool>.<verb>.<n> or $FIX/<tool>.<verb> names a fault for the n-th call
# of that systemctl verb: fail (print nothing, exit 1), exit1 (the real output, then exit 1), cut (the real output less its
# last byte, exit 0), upper (the real output upper-cased, exit 0).
STUB_FILTER = r"""#!/usr/bin/bash
FIX=__FIX__ me=__TOOL__
in=$(/usr/bin/mktemp "$FIX/in.XXXXXX"); /usr/bin/cat > "$in"
verb=$(/usr/bin/tail -n1 "$FIX/seen" 2>/dev/null); n=$(/usr/bin/grep -c "^$verb\$" "$FIX/seen" 2>/dev/null)
mode=; for f in "$FIX/$me.$verb.$n" "$FIX/$me.$verb"; do [[ -e $f ]] && { mode=$(/usr/bin/cat "$f"); break; }; done
case $mode in
  fail) rc=1 ;;
  exit1) /usr/bin/$me "$@" < "$in"; rc=1 ;;
  cut) /usr/bin/$me "$@" < "$in" | /usr/bin/head -c -1; rc=0 ;;
  upper) /usr/bin/$me "$@" < "$in" | /usr/bin/tr a-f A-F; rc=0 ;;
  *) /usr/bin/$me "$@" < "$in"; rc=$? ;;
esac
/usr/bin/rm -f "$in"; exit $rc
"""

# The builtin printf cannot be reached by a PATH stub. After the runbook is sourced, this function shadows it and names
# each printf the capture path makes: footer (the raw capture's status footer), decfooter (the decode's status footer),
# decode (printf %b), sentinel (printf x), names (the name list's producer). $Q6T_FIX/printf.<name>.<verb>.<n> or
# $Q6T_FIX/printf.<name>.<verb> names a fault for the n-th call of that systemctl verb: fail (write nothing, return 1),
# exit1 (write everything, return 1), part (write the first half, return 1). Every other printf is the builtin.
PRINTF_SHADOW = r"""
printf() {
  local key= mode= verb n f out
  case "${FUNCNAME[1]}:$1:$#" in
    "q6__call: %s:4") key=footer ;;
    "q6__call: %s:2") key=decfooter ;;
    "q6__call:%b:2") key=decode ;;
    "q6__call:x:1") key=sentinel ;;
    "q6__end_check_with:%s:2") key=names ;;
  esac
  if [[ -n $key ]]; then
    verb=$(/usr/bin/tail -n1 "$Q6T_FIX/seen" 2>/dev/null); n=$(/usr/bin/grep -c "^$verb\$" "$Q6T_FIX/seen" 2>/dev/null)
    for f in "$Q6T_FIX/printf.$key.$verb.$n" "$Q6T_FIX/printf.$key.$verb"; do [[ -e $f ]] && { mode=$(<"$f"); break; }; done
  fi
  case $mode in
    fail) return 1 ;;
    exit1) builtin printf "$@"; return 1 ;;
    part) out=$(builtin printf "$@"; builtin printf x); out=${out%x}; builtin printf '%s' "${out:0:$(( ${#out} / 2 ))}"; return 1 ;;
    *) builtin printf "$@" ;;
  esac
}
"""


class CleanupTests(unittest.TestCase):
    def setUp(self):
        self.shadow = ""
        self.fix = tempfile.mkdtemp(prefix="mm-q6fix-")
        self.addCleanup(shutil.rmtree, self.fix)
        self.bin = os.path.join(self.fix, "bin")
        os.mkdir(self.bin)
        p = os.path.join(self.bin, "systemctl")
        with open(p, "w") as f:
            f.write(FAKE_SYSTEMCTL.replace("__FIX__", self.fix))
        os.chmod(p, 0o755)

    def set(self, name, value):
        with open(os.path.join(self.fix, name), "w") as f:
            f.write(value)

    def stubs(self):
        for tool in ("od", "tr", "sed", "awk"):
            p = os.path.join(self.bin, tool)
            with open(p, "w") as f:
                f.write(STUB_FILTER.replace("__FIX__", self.fix).replace("__TOOL__", tool))
            os.chmod(p, 0o755)

    def fault_printf(self, key, mode, verb):
        self.shadow = PRINTF_SHADOW + f"Q6T_FIX={self.fix}\n"
        self.set(f"printf.{key}.{verb}", mode)

    def reset(self):
        for n in os.listdir(self.fix):
            if n != "bin":
                os.unlink(os.path.join(self.fix, n))

    def end_check(self, prev="mm-q6-old"):
        r = bash(f'{self.shadow}Q6_UNITS={prev} Q6_REPORT=""; q6__end_check_with "{self.bin}:/usr/bin:/bin"; echo "rc=$?"; '
                 f'echo "units=$(echo $Q6_UNITS)"; printf "%s" "$Q6_REPORT"')
        lines = r.stdout.splitlines()
        return lines[0], lines[1], r.stdout

    def cleanup(self, timeout=300):
        r = bash(f'{self.shadow}q6__cleanup_with "{self.bin}:/usr/bin:/bin" 0', timeout=timeout)
        calls = read(os.path.join(self.fix, "calls"), "r").splitlines() if os.path.exists(os.path.join(self.fix, "calls")) else []
        return r, calls

    def test_d_clean_after_a(self):
        r, calls = self.cleanup()
        self.assertEqual(r.returncode, 0)
        self.assertIn("clean after step A", r.stdout)
        self.assertEqual([c.split()[0] if not c.startswith("--no-block") else c.split()[1] for c in calls], ["stop", "list-units"])

    def test_c_list_units_failing_goes_to_d(self):
        self.set("list-units.rc", "1")
        self.set("is-enabled.out", "disabled\ndisabled\n")
        self.set("is-enabled.rc", "1")
        r, calls = self.cleanup()
        self.assertEqual(r.returncode, 1)
        self.assertEqual(r.stdout.splitlines()[0], "timers disabled and confirmed")
        self.assertFalse(any("kill" in c for c in calls), calls)

    def test_not_clean_after_a_then_clean_after_b(self):
        self.set("list-units.1.out", "mm-q6-in-ab loaded active running x\n")
        r, calls = self.cleanup()
        self.assertIn("clean after step B", r.stdout)
        self.assertIn("--no-block kill --signal=KILL mm-q6-*", calls)

    def test_m_reset_failed_exit_1_is_informational(self):
        self.set("list-units.1.out", "mm-q6-in-ab loaded failed failed x\n")
        self.set("reset-failed.rc", "1")
        r, calls = self.cleanup()
        self.assertIn("clean after step B", r.stdout)
        self.assertIn("reset-failed mm-q6-*", r.stdout)
        self.assertIn("exit 1", r.stdout)

    def is_enabled_case(self, rc, out, want, disable_rc=None):
        self.set("list-units.out", "mm-q6-in-ab loaded active running x\n")
        if rc is None:
            self.set("is-enabled.hang", "")
        else:
            self.set("is-enabled.rc", str(rc))
            self.set("is-enabled.out", out)
        if disable_rc is not None:
            self.set("disable.rc", str(disable_rc))
        r, calls = self.cleanup()
        self.assertEqual(r.returncode, 1)
        self.assertEqual(r.stdout.splitlines()[0], want, r.stdout)
        self.assertIn("units in the last end check: mm-q6-in-ab", r.stdout)
        return r

    def test_e_to_n_is_enabled_judged_per_call(self):
        confirmed, not_confirmed = "timers disabled and confirmed", "timer disable returned but not confirmed"
        for name, rc, out, want in (("e", 1, "disabled\ndisabled\n", confirmed), ("f", 0, "disabled\ndisabled\n", confirmed),
                                    ("g", 0, "enabled\ndisabled\n", not_confirmed), ("h", 1, "masked\ndisabled\n", not_confirmed),
                                    ("i", 1, "disabled\n", not_confirmed), ("j", 1, "disabled\ndisabled\ndisabled\n", not_confirmed),
                                    ("k", 4, "not-found\nnot-found\n", not_confirmed)):
            with self.subTest(name):
                for n in os.listdir(self.fix):
                    if n != "bin":
                        os.unlink(os.path.join(self.fix, n))
                self.is_enabled_case(rc, out, want)

    def test_is_enabled_output_compared_byte_for_byte(self):
        not_confirmed = "timer disable returned but not confirmed"
        for name, out in (("extra final newline", "disabled\ndisabled\n\n"), ("no final newline", "disabled\ndisabled"),
                          ("trailing space", "disabled\ndisabled \n"), ("a NUL byte", "disabled\ndisa\x00bled\n"),
                          ("a trailing NUL byte", "disabled\ndisabled\n\x00")):
            with self.subTest(name):
                for n in os.listdir(self.fix):
                    if n != "bin":
                        os.unlink(os.path.join(self.fix, n))
                self.is_enabled_case(1, out, not_confirmed)

    def test_the_last_returned_unit_names_survive_a_later_failed_end_check(self):
        self.set("list-units.1.out", "mm-q6-in-ab loaded active running x\n")
        self.set("list-units.2.rc", "1")
        self.set("is-enabled.out", "disabled\ndisabled\n")
        self.set("is-enabled.rc", "1")
        r, calls = self.cleanup()
        self.assertEqual(r.returncode, 1)
        self.assertIn("units in the last end check: mm-q6-in-ab", r.stdout)
        self.assertIn("$ systemctl --user status --no-pager --lines=0 mm-q6-in-ab", r.stdout)

    # ---- the capture of q6__call: every stage that can fail on its own (the failure-path list in the review brief) ----
    def test_a_failed_od_during_cleanup_is_not_clean_keeps_the_names(self):
        # Review of 5777f9f: the client exits 0 with a listing, od drains it and exits 1. That must not read as clean.
        self.stubs()
        self.set("list-units.out", "mm-q6-in-ab loaded active running x\n")
        self.set("od.list-units.2", "fail")
        self.set("is-enabled.out", "disabled\ndisabled\n")
        self.set("is-enabled.rc", "1")
        r, calls = self.cleanup()
        self.assertEqual(r.returncode, 1, r.stdout)
        self.assertNotIn("clean after step", r.stdout)
        self.assertIn("units in the last end check: mm-q6-in-ab", r.stdout)
        self.assertIn("disable --now mudmaps-tablegen.timer mudmaps-tablegen-next.timer", calls)

    def test_end_check_a_failed_capture_or_decode_is_not_clean_and_keeps_the_names(self):
        listing = "mm-q6-new loaded active running x\n"
        for name, out, fault in (("od fails, a listing", listing, ("od", "fail")),
                                 ("od fails, an empty listing", "", ("od", "fail")),
                                 ("od prints all, exits 1", listing, ("od", "exit1")),
                                 ("tr fails", listing, ("tr", "fail")),
                                 ("tr prints all, exits 1", listing, ("tr", "exit1")),
                                 ("tr exits 1 on an empty listing", "", ("tr", "exit1")),
                                 ("odd-length hex", listing, ("tr", "cut")),
                                 ("upper-case hex", listing, ("tr", "upper")),
                                 ("the text decode fails", listing, ("sed", "fail")),
                                 ("the name list fails", listing, ("awk", "fail"))):
            with self.subTest(name):
                self.reset()
                self.stubs()
                self.set("list-units.out", out)
                self.set(f"{fault[0]}.list-units", fault[1])
                rc, units, text = self.end_check()
                self.assertEqual(rc, "rc=1", text)
                self.assertEqual(units, "units=mm-q6-old", text)

    def test_end_check_a_valid_capture_still_decides(self):
        self.stubs()
        for name, out, want_rc, want_units in (("empty", "", "rc=0", "units="),
                                               ("a unit", "mm-q6-new loaded active running x\n", "rc=1", "units=mm-q6-new")):
            with self.subTest(name):
                self.reset()
                self.set("list-units.out", out)
                rc, units, text = self.end_check()
                self.assertEqual((rc, units), (want_rc, want_units), text)

    def test_is_enabled_confirmed_only_on_a_valid_capture(self):
        confirmed, not_confirmed = "timers disabled and confirmed", "timer disable returned but not confirmed"
        for name, fault, want in (("od prints all, exits 1", ("od", "exit1"), not_confirmed),
                                  ("od fails", ("od", "fail"), not_confirmed),
                                  ("tr prints all, exits 1", ("tr", "exit1"), not_confirmed),
                                  ("odd-length hex", ("tr", "cut"), not_confirmed),
                                  ("upper-case hex", ("tr", "upper"), not_confirmed),
                                  ("only the text decode fails", ("sed", "fail"), confirmed)):
            with self.subTest(name):
                self.reset()
                self.stubs()
                self.set(f"{fault[0]}.is-enabled", fault[1])
                self.is_enabled_case(1, "disabled\ndisabled\n", want)

    # ---- the builtin writers (Review of f899269): a failed printf, after all, part or none of its output ----
    def test_end_check_a_failed_builtin_write_is_not_clean_and_keeps_the_names(self):
        listing = "mm-q6-new loaded active running x\n"
        for name, out, key, mode in (("the raw footer written in full, then exit 1, an empty listing", "", "footer", "exit1"),
                                     ("the raw footer written in full, then exit 1, a listing", listing, "footer", "exit1"),
                                     ("the decode writes nothing, exit 1", listing, "decode", "fail"),
                                     ("the decode writes a prefix, exit 1", listing, "decode", "part"),
                                     ("the decode sentinel fails", listing, "sentinel", "fail"),
                                     ("the decode footer written in full, then exit 1", listing, "decfooter", "exit1"),
                                     ("the name producer writes nothing, exit 1", listing, "names", "fail"),
                                     ("the name producer writes a prefix, exit 1", listing, "names", "part")):
            with self.subTest(name):
                self.reset()
                self.set("list-units.out", out)
                self.fault_printf(key, mode, "list-units")
                rc, units, text = self.end_check()
                self.assertEqual((rc, units), ("rc=1", "units=mm-q6-old"), text)

    def test_a_failed_text_path_does_not_gate_the_raw_bytes(self):
        for key, mode in (("decode", "fail"), ("sentinel", "fail"), ("decfooter", "exit1"), ("names", "fail")):
            with self.subTest(f"{key} {mode}, an empty listing is clean"):
                self.reset()
                self.set("list-units.out", "")
                self.fault_printf(key, mode, "list-units")
                rc, units, text = self.end_check()
                self.assertEqual((rc, units), ("rc=0", "units="), text)

    def test_is_enabled_not_confirmed_when_the_raw_footer_write_fails(self):
        confirmed, not_confirmed = "timers disabled and confirmed", "timer disable returned but not confirmed"
        for name, key, mode, want in (("the raw footer written in full, then exit 1", "footer", "exit1", not_confirmed),
                                      ("only the decode fails", "decode", "fail", confirmed),
                                      ("only the decode sentinel fails", "sentinel", "fail", confirmed)):
            with self.subTest(name):
                self.reset()
                self.fault_printf(key, mode, "is-enabled")
                self.is_enabled_case(1, "disabled\ndisabled\n", want)

    def test_n_disable_failing_is_never_confirmed_on_its_own(self):
        r = self.is_enabled_case(1, "enabled\nenabled\n", "timer disable returned but not confirmed", disable_rc=1)
        self.assertIn("disable exit 1", r.stdout)

    def test_l_is_enabled_never_returning(self):
        import time
        t0 = time.monotonic()
        self.is_enabled_case(None, "", "timer state unknown: the user manager did not answer; the next 03:30 start may still happen")
        self.assertLess(time.monotonic() - t0, 90)

    def test_a_stop_never_returning_reaches_d_within_its_bound(self):
        import time
        self.set("stop.hang", "")
        self.set("is-enabled.out", "disabled\ndisabled\n")
        self.set("is-enabled.rc", "1")
        t0 = time.monotonic()
        r, calls = self.cleanup()
        self.assertLess(time.monotonic() - t0, 45)
        self.assertEqual(r.stdout.splitlines()[0], "timers disabled and confirmed")
        self.assertIn("(timed out)", r.stdout)

    def test_b_every_call_never_returning(self):
        import time
        for verb in ("stop", "list-units", "reset-failed", "kill", "disable", "is-enabled"):
            self.set(f"{verb}.hang", "")
        t0 = time.monotonic()
        r, _ = self.cleanup(timeout=400)
        self.assertLess(time.monotonic() - t0, 4 * 60 + 30)
        self.assertTrue(r.stdout.startswith("timer state unknown"), r.stdout)


if __name__ == "__main__":
    unittest.main(verbosity=2)
