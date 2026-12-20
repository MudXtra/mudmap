#!/usr/bin/python3 -I
"""Tests of the nightly driver , against a fake generator. Run: python3 -I -m unittest -v test_driver.py
(from this folder, or with this folder on the command line: python3 -I tools/tablegen/test_driver.py)."""

import fcntl
import hashlib
import json
import os
import re
import signal
import subprocess
import sys
import tempfile
import textwrap
import time
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
REPO_ROOT = os.path.dirname(os.path.dirname(HERE))
DRIVER = os.path.join(HERE, "driver.py")
sys.path.insert(0, HERE)
import driver  # noqa: E402


def _strict_tempdir():
    """The driver opens the table directory with the ancestor rule (design r2 §13.0): no group- or other-writable
    component, no sticky exception, so /tmp cannot hold a fixture. Fixtures go under a private folder in the user's cache
    (or MUDMAPS_TEST_TMP)."""
    base = os.environ.get("MUDMAPS_TEST_TMP") or os.path.join(os.path.expanduser("~"), ".cache", "mudmaps-tests")
    os.makedirs(base, mode=0o700, exist_ok=True)
    os.chmod(base, 0o700)
    return base


tempfile.tempdir = _strict_tempdir()
os.umask(0o022)  # fixture folders made with mkdir must not be group-writable either

# The fake generator: behaves like the one-shot commands; what it does per job comes from a JSON plan file whose path
# is written into the script (children get no environment to carry it). Every call is appended to calls.jsonl.
FAKE = textwrap.dedent(r'''
    #!/usr/bin/python3 -I
    import json, os, signal, subprocess, sys, time
    PLAN = __PLAN__
    CALLS = __CALLS__
    args = sys.argv[1:]
    cmd = args[0]
    opts = dict(zip(args[1::2], args[2::2]))
    out = opts["--out"]
    repo = opts.get("--repo")
    job = "index" if cmd == "index" else f"{repo} {opts.get('--version', 'release')}"
    with open(CALLS, "a") as f:
        f.write(json.dumps({"job": job, "pid": os.getpid(), "env": sorted(os.environ), "cwd": os.getcwd(),
                            "heap": os.environ.get("DOTNET_GCHeapHardLimit")}) + "\n")
    with open(PLAN) as f:
        plan = json.load(f).get(job, {})
    if "py" in plan:
        exec(plan["py"])  # a test's own action during this child (test_exclusive.py)
    if plan.get("hang"):
        subprocess.Popen(["/usr/bin/sleep", "300"])  # a grandchild in the same group
        time.sleep(300)
    if plan.get("close_pipes"):
        subprocess.Popen(["/usr/bin/sleep", "300"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)  # same group
        os.close(1)
        os.close(2)
        time.sleep(300)
    if "raw_stdout" in plan:
        sys.stdout.write(plan["raw_stdout"])
        sys.exit(0)
    if plan.get("kill_mid_write"):
        with open(os.path.join(out, repo.replace("/", ".") + ".api.json.tmp-1-" + "0" * 32), "w") as f:
            f.write('{"half')
            f.flush()
        os.kill(os.getpid(), signal.SIGKILL)
    if plan.get("garbage"):
        sys.stdout.write("hello \x1b[31m world\nneeds ../etc 1.0.0\n")
        sys.exit(0)
    if "exit" in plan:
        sys.exit(plan["exit"])
    if cmd == "index":
        names = sorted(n for n in os.listdir(out) if n.endswith(".api.json"))
        with open(os.path.join(out, "index.json"), "w") as f:
            json.dump(names, f)
        sys.exit(0)
    name = repo.replace("/", ".") + ("@" + opts["--version"] if "--version" in opts else "") + ".api.json"
    for need in plan.get("needs", []):
        n_repo, n_ver = need.split(" ")
        if not os.path.exists(os.path.join(out, n_repo.replace("/", ".") + "@" + n_ver + ".api.json")):
            print("needs " + need)
    with open(os.path.join(out, name), "w") as f:
        f.write(json.dumps({"job": job, "checkedAt": str(time.time())}, separators=(",", ":")))
    sys.exit(0)
''').lstrip()


class DriverTests(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.mkdtemp(prefix="tablegen-test-")
        self.tables = os.path.join(self.root, "tables")
        self.gen = os.path.join(self.root, "gen")
        self.scratch = os.path.join(self.root, "scratch")
        for d in (self.tables, self.gen, self.scratch):
            os.mkdir(d)
        self.plan_path = os.path.join(self.root, "plan.json")
        self.calls_path = os.path.join(self.root, "calls.jsonl")
        self.plan({})
        exe = os.path.join(self.gen, driver.GEN_EXE)
        with open(exe, "w") as f:
            f.write(FAKE.replace("__PLAN__", repr(self.plan_path)).replace("__CALLS__", repr(self.calls_path)))
        os.chmod(exe, 0o755)
        self.sha = self.write_sums()

    def tearDown(self):
        subprocess.run(["rm", "-rf", self.root], check=False)

    def write_sums(self):
        lines = []
        for name in sorted(os.listdir(self.gen)):
            if name != driver.SUMS_NAME:
                lines.append(hashlib.sha256(self.bytes_of(name)).hexdigest() + "  " + name)
        data = ("\n".join(lines) + "\n").encode()
        with open(os.path.join(self.gen, driver.SUMS_NAME), "wb") as f:
            f.write(data)
        return hashlib.sha256(data).hexdigest()

    def bytes_of(self, name):
        with open(os.path.join(self.gen, name), "rb") as f:
            return f.read()

    def plan(self, p):
        with open(self.plan_path, "w") as f:
            json.dump(p, f)

    def calls(self):
        if not os.path.exists(self.calls_path):
            return []
        with open(self.calls_path) as f:
            return [json.loads(line) for line in f]

    def args(self, **over):
        a = {"--tables": self.tables, "--generator": self.gen, "--generator-sha256": self.sha, "--scratch": self.scratch,
             "--child-timeout": "5", "--deadline-minutes": "5"}
        a.update(over)
        return [x for k, v in a.items() for x in (k, v)]

    def drive(self, **over):
        p = subprocess.run([sys.executable, "-I", DRIVER] + self.args(**over), capture_output=True, text=True, timeout=240)
        self.log = p.stdout + p.stderr
        return p.returncode

    def jobs(self):
        return [c["job"] for c in self.calls()]

    # ---- the happy path -------------------------------------------------------------------------------------------

    def test_settles_dependency_first_index_last_with_a_scrubbed_environment(self):
        self.plan({"fgilde/MudBlazor.Extensions release": {"needs": ["MudBlazor/MudBlazor 9.11.0"]}})
        self.assertEqual(self.drive(), driver.OK, self.log)
        jobs = self.jobs()
        self.assertEqual(jobs[-1], "index")
        self.assertEqual(jobs.count("index"), 1)
        # Pass 2 builds the need before every release (dependency first), and re-runs the dependent after it.
        need = jobs.index("MudBlazor/MudBlazor 9.11.0")
        self.assertEqual(jobs[need + 1], "MudBlazor/MudBlazor release")
        self.assertIn("fgilde/MudBlazor.Extensions release", jobs[need:])
        allowed = sorted(driver.child_env("x", 1))
        for c in self.calls():
            self.assertEqual(c["env"], allowed)  # U-4: only these keys
            self.assertEqual(c["heap"], format(1024 << 20, "x"))
            self.assertTrue(c["cwd"].startswith(self.scratch))
        self.assertEqual(os.listdir(self.scratch), [])  # scratch directories removed
        self.assertFalse(os.path.exists(os.path.join(self.tables, driver.INFLIGHT_NAME)))

    def test_a_settled_directory_takes_one_pass(self):
        self.assertEqual(self.drive(), driver.OK, self.log)
        os.remove(self.calls_path)
        self.assertEqual(self.drive(), driver.OK, self.log)
        self.assertEqual(len(self.jobs()), len(driver.REPOS) + 1, self.log)

    # ---- the seven required cases -----------------------------------------------------------------------------------

    def test_a_child_killed_mid_write_fails_only_its_library_and_is_retried_once(self):
        self.plan({"MudXtra/MudX release": {"kill_mid_write": True}})
        self.assertEqual(self.drive(), driver.PARTIAL, self.log)
        jobs = self.jobs()
        self.assertEqual(jobs.count("MudXtra/MudX release"), 2)  # once in the pass, once at the end
        self.assertEqual(jobs[-1], "index")
        self.assertIn("left for the next night: MudXtra/MudX release (exit -9)", self.log)
        with open(os.path.join(self.tables, "index.json")) as f:
            index = json.load(f)
        self.assertEqual(len(index), len(driver.REPOS) - 1)

    def test_a_child_that_hangs_is_killed_with_its_group_and_the_run_goes_on(self):
        self.plan({"danheron/Heron.MudCalendar release": {"hang": True}})
        t0 = time.monotonic()
        self.assertEqual(self.drive(**{"--child-timeout": "2"}), driver.PARTIAL, self.log)
        self.assertLess(time.monotonic() - t0, 60)
        self.assertIn("danheron/Heron.MudCalendar release: timeout", self.log)
        self.assertEqual(self.jobs()[-1], "index")
        # Neither the child nor the grandchild it started is left running (a killed member can stay a zombie for a
        # moment until whoever adopted it reaps it, so no live member, then the group gone).
        for c in self.calls():
            if c["job"] == "danheron/Heron.MudCalendar release":
                deadline = time.monotonic() + 10
                while self.group_alive(c["pid"]):
                    self.assertLess(time.monotonic(), deadline, "a member of the child's group is still running")
                    time.sleep(0.1)

    def test_a_child_that_closes_both_pipes_and_stays_alive_is_killed_at_the_timeout_with_its_group(self):
        self.plan({"danheron/Heron.MudCalendar release": {"close_pipes": True}})
        t0 = time.monotonic()
        self.assertEqual(self.drive(**{"--child-timeout": "2"}), driver.PARTIAL, self.log)
        self.assertLess(time.monotonic() - t0, 60)
        self.assertIn("danheron/Heron.MudCalendar release: timeout", self.log)
        self.assertEqual(self.jobs().count("danheron/Heron.MudCalendar release"), 2)  # retried once, timed out again
        self.assertEqual(self.jobs()[-1], "index")
        for c in self.calls():
            if c["job"] == "danheron/Heron.MudCalendar release":
                deadline = time.monotonic() + 10
                while self.group_alive(c["pid"]):
                    self.assertLess(time.monotonic(), deadline, "a member of the child's group is still running")
                    time.sleep(0.1)

    def test_a_standard_output_cut_at_the_cap_is_garbage_even_when_what_was_kept_parses(self):
        # 32 lines of 32 bytes fill the 1024-byte cap exactly with valid needs lines; the 33rd is cut off.
        line = "needs MudBlazor/MudBlazor 7.7.7\n"
        self.assertEqual(len(line), 32)
        self.assertEqual(driver.parse_needs((line * 32).encode()), [("MudBlazor/MudBlazor", "7.7.7")] * 32)
        self.plan({"MudXtra/LottiePlayer release": {"raw_stdout": line * 33}})
        self.assertEqual(self.drive(**{"--log-cap": "1024"}), driver.PARTIAL, self.log)
        self.assertIn("MudXtra/LottiePlayer release: garbage", self.log)
        self.assertIn("(output cut)", self.log)
        self.assertNotIn("MudBlazor/MudBlazor 7.7.7", self.jobs())

    @staticmethod
    def group_alive(pgid):
        for pid in os.listdir("/proc"):
            if pid.isdigit():
                try:
                    with open(f"/proc/{pid}/stat") as f:
                        fields = f.read().rsplit(")", 1)[1].split()
                except OSError:
                    continue
                if int(fields[2]) == pgid and fields[0] != "Z":
                    return True
        return False

    def test_a_child_that_returns_garbage_is_a_failure_and_its_output_is_not_used(self):
        self.plan({"MudXtra/LottiePlayer release": {"garbage": True}})
        self.assertEqual(self.drive(), driver.PARTIAL, self.log)
        self.assertIn("MudXtra/LottiePlayer release: garbage", self.log)
        self.assertNotIn("../etc", self.jobs())
        self.assertNotIn("\x1b", self.log)
        self.assertEqual(self.jobs().count("MudXtra/LottiePlayer release"), 2)

    def test_a_driver_killed_mid_run_skips_that_library_when_started_again(self):
        self.plan({"CodeBeamOrg/UltimateAuth release": {"hang": True}})
        p = subprocess.Popen([sys.executable, "-I", DRIVER] + self.args(**{"--child-timeout": "60"}),
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)
        deadline = time.monotonic() + 60
        while "CodeBeamOrg/UltimateAuth release" not in self.jobs():
            self.assertLess(time.monotonic(), deadline)
            time.sleep(0.1)
        child = [c for c in self.calls() if c["job"] == "CodeBeamOrg/UltimateAuth release"][0]["pid"]
        # As systemd stops the unit's control group: the driver and the child's group are killed together.
        os.killpg(p.pid, signal.SIGKILL)
        os.killpg(child, signal.SIGKILL)
        p.wait()
        with open(os.path.join(self.tables, driver.INFLIGHT_NAME)) as f:
            marker = json.load(f)
        self.assertEqual(marker["repo"], "CodeBeamOrg/UltimateAuth")
        os.remove(self.calls_path)
        self.assertEqual(self.drive(), driver.PARTIAL, self.log)
        self.assertNotIn("CodeBeamOrg/UltimateAuth release", self.jobs())
        self.assertIn("left for the next night: CodeBeamOrg/UltimateAuth (skipped)", self.log)
        self.assertEqual(self.jobs()[-1], "index")
        # The next run tries it again, and a success clears the record.
        self.plan({})
        os.remove(self.calls_path)
        self.assertEqual(self.drive(), driver.OK, self.log)
        self.assertIn("CodeBeamOrg/UltimateAuth release", self.jobs())
        self.assertFalse(os.path.exists(os.path.join(self.tables, driver.SKIP_NAME)))

    def test_the_off_switch_writes_nothing(self):
        open(os.path.join(self.tables, driver.OFF_NAME), "w").close()
        self.assertEqual(self.drive(), driver.OK, self.log)
        self.assertIn("off:", self.log)
        self.assertEqual(os.listdir(self.tables), [driver.OFF_NAME])
        self.assertEqual(self.calls(), [])

    def test_a_sha256_mismatch_starts_no_child(self):
        self.assertEqual(self.drive(**{"--generator-sha256": "0" * 64}), driver.A1_FAILED, self.log)
        with open(os.path.join(self.gen, driver.GEN_EXE), "a") as f:
            f.write("# changed\n")
        self.assertEqual(self.drive(), driver.A1_FAILED, self.log)
        open(os.path.join(self.gen, "extra.dll"), "w").close()
        self.write_sums()  # an unlisted file, with the old expected sha: still refused
        self.assertEqual(self.drive(), driver.A1_FAILED, self.log)
        self.assertEqual(self.calls(), [])
        self.assertFalse(any(n.endswith(".api.json") for n in os.listdir(self.tables)))

    def test_two_runs_at_once_the_second_does_nothing(self):
        fd = os.open(os.path.join(self.tables, driver.LOCK_NAME), os.O_RDWR | os.O_CREAT, 0o600)
        fcntl.flock(fd, fcntl.LOCK_EX)
        try:
            self.assertEqual(self.drive(), driver.BUSY, self.log)
        finally:
            os.close(fd)
        self.assertEqual(self.calls(), [])
        # And two real driver runs started together: one builds, the other exits 3.
        self.plan({"MudBlazor/MudBlazor release": {"needs": []}})
        procs = [subprocess.Popen([sys.executable, "-I", DRIVER] + self.args(), stdout=subprocess.PIPE, text=True) for _ in range(2)]
        codes = sorted(p.wait(timeout=120) for p in procs)
        for p in procs:
            p.stdout.close()
        self.assertEqual(codes, [driver.OK, driver.BUSY])
        self.assertEqual(self.jobs().count("index"), 1)

    # ---- settling rules --------------------------------------------------------------------------------------------

    def test_exit_2_is_tolerated_while_settling_and_exit_3_is_final_for_the_round(self):
        self.plan({"MudXtra/MudX release": {"exit": 3}, "0phois/MudBlazor.StaticInput release": {"exit": 2}})
        self.assertEqual(self.drive(), driver.PARTIAL, self.log)
        jobs = self.jobs()
        self.assertEqual(jobs.count("MudXtra/MudX release"), 2)  # pass 1, then the one retry
        self.assertGreaterEqual(jobs.count("0phois/MudBlazor.StaticInput release"), 3)  # each pass, then the retry
        self.assertEqual(jobs[-1], "index")

    def test_no_index_when_the_set_does_not_settle_within_the_pass_cap(self):
        # A need that is never satisfied keeps changing nothing but stays new each pass? Use the pass cap: a version
        # child that never writes its file keeps the dependent printing a new need each pass.
        plan = {"fgilde/MudBlazor.Extensions release": {"needs": [f"MudBlazor/MudBlazor 9.{i}.0" for i in range(1, 20)]}}
        for i in range(1, 20):
            plan[f"MudBlazor/MudBlazor 9.{i}.0"] = {"needs": [f"MudBlazor/MudBlazor 9.{i + 20}.0"]}
            plan[f"MudBlazor/MudBlazor 9.{i + 20}.0"] = {"needs": [f"MudBlazor/MudBlazor 9.{i + 40}.0"]}
        self.plan(plan)
        self.assertEqual(self.drive(**{"--max-passes": "2"}), driver.UNSETTLED, self.log)
        self.assertNotIn("index", self.jobs())
        self.assertFalse(os.path.exists(os.path.join(self.tables, "index.json")))

    def test_the_table_directory_is_refused_through_a_link(self):
        link = os.path.join(self.root, "link")
        os.symlink(self.tables, link)
        self.assertEqual(self.drive(**{"--tables": link}), driver.REFUSED, self.log)
        self.assertEqual(self.calls(), [])


class ParseTests(unittest.TestCase):
    def test_needs_lines(self):
        self.assertEqual(driver.parse_needs(b"needs MudBlazor/MudBlazor 9.12.0\n"), [("MudBlazor/MudBlazor", "9.12.0")])
        for bad in (b"needs MudBlazor/MudBlazor v9.12.0\n", b"needs MudBlazor/MudBlazor 9.12.0+x\n", b"needs Other/Repo 1.0.0\n",
                    b"needs MudBlazor/MudBlazor 9.12.0-preview\n", b"needs MudBlazor/MudBlazor 1.2.3.4.5\n", b"noise\n",
                    b"needs MudBlazor/MudBlazor 9.12.0", "needs MudBlazor/MudBlazor 9.1².0\n".encode()):
            self.assertIsNone(driver.parse_needs(bad), bad)
        self.assertIsNone(driver.parse_needs(b"needs MudBlazor/MudBlazor 9.12.0\n" * 65))


class ManifestTests(unittest.TestCase):
    def test_the_repository_list_is_the_manifest_in_its_order(self):
        with open(os.path.join(REPO_ROOT, "src/MudMaps.Tables/ComponentManifest.cs")) as f:
            src = f.read()
        start = src.index("Default")
        manifest = re.findall(r'new\("([^"]+/[^"]+)", RepoKind\.', src[start:])
        self.assertEqual(manifest, driver.REPOS)
        self.assertEqual(driver.REPOS[0], driver.CORE)


class UnitFileTests(unittest.TestCase):
    def read(self, name):
        with open(os.path.join(HERE, name)) as f:
            return f.read()

    def test_the_table_directory_setting_is_the_same_in_both_places(self):
        unit = self.read("mudmaps-tablegen.service")
        rw = re.findall(r"^ReadWritePaths=(\S+)$", unit, re.M)
        tables = re.findall(r"^ExecStart=.* --tables (\S+) ", unit, re.M)
        self.assertEqual(len(rw), 1)
        self.assertEqual(rw, tables)
        self.assertFalse(rw[0].startswith("/mnt/mudmaps/InternalRepos"))
        self.assertNotIn("EnvironmentFile", unit)
        self.assertNotIn("Restart=", unit)

    def test_the_timer(self):
        timer = self.read("mudmaps-tablegen.timer")
        self.assertIn("OnCalendar=*-*-* 03:30:00 America/Chicago\n", timer)
        self.assertIn("Persistent=true\n", timer)
        self.assertNotIn("Restart=", timer)

    def test_the_hard_cap_is_above_the_drivers_deadline(self):
        unit = self.read("mudmaps-tablegen.service")
        cap = int(re.search(r"^TimeoutStartSec=(\d+)min$", unit, re.M).group(1))
        start = re.search(r"^ExecStart=.*$", unit, re.M).group(0)
        deadline = float(re.search(r" --deadline-minutes (\S+)", start).group(1))
        child = float(re.search(r" --child-timeout (\S+)", start).group(1))
        self.assertLessEqual(cap, 25)  # security review U-2: a 03:30 run ends by 03:55
        self.assertGreaterEqual(cap * 60, deadline * 60 + 60)  # the driver stops itself first
        self.assertGreater(child, 180 + 60)  # one 180 s archive stall fits in a child


if __name__ == "__main__":
    unittest.main(verbosity=2)
