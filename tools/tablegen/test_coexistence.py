#!/usr/bin/python3 -I
"""Coexistence (design r2 §4 must 3, §8 item 5, §12.2): the live 28981e2 driver, run against a root that holds the new
identity folder t1-v2/, leaves every byte, mode and mtime under t1-v2/ unchanged.

The driver is 28981e2's own file, kept as legacy/driver-28981e2.py and checked here against its git blob id, so the code
that runs is the code the live unit runs. The generator is the fake one of test_driver.py, writing top-level files of the
root as 28981e2's generator does. 28981e2's generator code paths (LoadAll, the index clean-up, the leftover-temporary
clean-up, WriteAtomic's size sum and Delete) are covered by LegacyCoexistenceTests in the C# suite.

Run: python3 -I tools/tablegen/test_coexistence.py
"""

import hashlib
import json
import os
import stat
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
LEGACY = os.path.join(HERE, "legacy", "driver-28981e2.py")
LEGACY_BLOB = "9b52c1a3ed5f658cd8f55c45b80b3c897c468de8"  # git rev-parse 28981e2:tools/tablegen/driver.py
sys.path.insert(0, HERE)
import test_driver  # noqa: E402  (the fake generator)
import driver  # noqa: E402


def blob_id(path):
    with open(path, "rb") as f:
        data = f.read()
    return hashlib.sha1(b"blob %d\0" % len(data) + data).hexdigest()


def snapshot(top):
    """Every entry under top (top included): kind, mode, mtime in ns, and the sha256 of a file's bytes."""
    out = {}
    for base, dirs, files in os.walk(top, followlinks=False):
        for name in [""] if base == top else []:
            pass
        st = os.lstat(base)
        out[os.path.relpath(base, top)] = ("d", stat.S_IMODE(st.st_mode), st.st_mtime_ns, None)
        for name in sorted(files + [d for d in dirs if os.path.islink(os.path.join(base, d))]):
            p = os.path.join(base, name)
            st = os.lstat(p)
            if stat.S_ISREG(st.st_mode):
                with open(p, "rb") as f:
                    digest = hashlib.sha256(f.read()).hexdigest()
                out[os.path.relpath(p, top)] = ("f", stat.S_IMODE(st.st_mode), st.st_mtime_ns, digest)
            else:
                out[os.path.relpath(p, top)] = ("l" if stat.S_ISLNK(st.st_mode) else "o", stat.S_IMODE(st.st_mode), st.st_mtime_ns, None)
    return out


class CoexistenceTests(unittest.TestCase):
    def setUp(self):
        self.base = tempfile.mkdtemp(prefix="tablegen-coexist-")
        self.root = os.path.join(self.base, "root")
        self.gen = os.path.join(self.base, "gen")
        self.scratch = os.path.join(self.base, "scratch")
        for d in (self.root, self.gen, self.scratch):
            os.mkdir(d)
        self.plan_path = os.path.join(self.base, "plan.json")
        self.calls_path = os.path.join(self.base, "calls.jsonl")
        with open(self.plan_path, "w") as f:
            json.dump({}, f)
        exe = os.path.join(self.gen, driver.GEN_EXE)
        with open(exe, "w") as f:
            f.write(test_driver.FAKE.replace("__PLAN__", repr(self.plan_path)).replace("__CALLS__", repr(self.calls_path)))
        os.chmod(exe, 0o755)
        lines = []
        for name in sorted(os.listdir(self.gen)):
            with open(os.path.join(self.gen, name), "rb") as f:
                lines.append(hashlib.sha256(f.read()).hexdigest() + "  " + name)
        sums = ("\n".join(lines) + "\n").encode()
        with open(os.path.join(self.gen, driver.SUMS_NAME), "wb") as f:
            f.write(sums)
        self.sha = hashlib.sha256(sums).hexdigest()
        # The new identity folder, holding every kind of name the legacy code could act on if it looked inside.
        self.t = os.path.join(self.root, "t1-v2")
        os.mkdir(self.t, 0o755)
        names = {
            "index.json": b'{"schema":1}',
            "MudBlazor.MudBlazor.api.json": b'{"repo":1}',
            "MudBlazor.MudBlazor@1.0.0.api.json": b'{"version":1}',
            "MudBlazor.MudBlazor.api.json." + "a" * 64: b"retained",
            "MudBlazor.MudBlazor.api.json.tmp-1-" + "0" * 32: b'{"half',
            "tablegen.state": b"build 1\nsequence 1\n",
            ".tablegen.lock": b"",
            ".tablegen-driver.lock": b"",
            ".tablegen-driver.inflight": json.dumps({"repo": "MudBlazor/MudBlazor", "job": "x"}).encode(),
            ".tablegen-driver.skip": json.dumps({"MudBlazor/MudBlazor": {"strikes": 1, "skip": 1}}).encode(),
            ".tablegen-off": b"",
        }
        for name, data in names.items():
            with open(os.path.join(self.t, name), "wb") as f:
                f.write(data)
            os.chmod(os.path.join(self.t, name), 0o640)
        os.mkdir(os.path.join(self.t, "nested"), 0o750)
        with open(os.path.join(self.t, "nested", "x.api.json"), "wb") as f:
            f.write(b"nested")
        # Old mtimes, so a touch would show.
        for base, dirs, files in os.walk(self.t):
            for name in files:
                os.utime(os.path.join(base, name), ns=(1_600_000_000_000_000_000, 1_600_000_000_000_000_000))
        for base, dirs, files in sorted(os.walk(self.t), reverse=True):
            os.utime(base, ns=(1_600_000_000_000_000_000, 1_600_000_000_000_000_000))
        self.before = snapshot(self.t)

    def tearDown(self):
        subprocess.run(["rm", "-rf", self.base], check=False)

    def run_legacy(self, *extra):
        return subprocess.run([sys.executable, "-I", LEGACY, "--tables", self.root, "--generator", self.gen,
                               "--generator-sha256", self.sha, "--scratch", self.scratch, "--child-timeout", "30",
                               "--deadline-minutes", "5", *extra], capture_output=True, text=True, timeout=300)

    def test_the_fixture_is_28981e2s_own_driver(self):
        self.assertEqual(blob_id(LEGACY), LEGACY_BLOB)

    def test_a_full_legacy_run_leaves_t1_v2_unchanged(self):
        r = self.run_legacy()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("indexed;", r.stdout)
        # The run really wrote top-level files beside t1-v2/.
        self.assertTrue(os.path.exists(os.path.join(self.root, "index.json")))
        self.assertTrue(os.path.exists(os.path.join(self.root, ".tablegen-driver.lock")))
        self.assertEqual(snapshot(self.t), self.before)

    def test_a_killed_child_and_its_skip_files_leave_t1_v2_unchanged(self):
        with open(self.plan_path, "w") as f:
            json.dump({"MudBlazor/MudBlazor release": {"kill_mid_write": True}}, f)
        # A driver killed during a child left its inflight marker at the root; this run turns it into a skip (written and
        # then cleared at the root), and its own killed child leaves a temporary file at the root.
        with open(os.path.join(self.root, ".tablegen-driver.inflight"), "w") as f:
            json.dump({"repo": "MudXtra/MudX", "job": "MudXtra/MudX release"}, f)
        r1 = self.run_legacy()
        self.assertIn(r1.returncode, (0, 10, 11), r1.stdout + r1.stderr)
        self.assertIn("skipped this run: MudXtra/MudX", r1.stdout)
        self.assertTrue(os.path.exists(os.path.join(self.root, ".tablegen-driver.skip")))
        r2 = self.run_legacy()
        self.assertIn(r2.returncode, (0, 10, 11), r2.stdout + r2.stderr)
        self.assertEqual(snapshot(self.t), self.before)

    def test_the_off_switch_and_a_busy_lock_leave_t1_v2_unchanged(self):
        open(os.path.join(self.root, ".tablegen-off"), "w").close()
        r = self.run_legacy()
        self.assertEqual(r.returncode, 0)
        self.assertIn("off:", r.stdout)
        os.unlink(os.path.join(self.root, ".tablegen-off"))
        import fcntl
        fd = os.open(os.path.join(self.root, ".tablegen-driver.lock"), os.O_RDWR | os.O_CREAT, 0o600)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX)
            r = self.run_legacy()
            self.assertEqual(r.returncode, 3)
        finally:
            os.close(fd)
        self.assertEqual(snapshot(self.t), self.before)


if __name__ == "__main__":
    unittest.main(verbosity=2)
