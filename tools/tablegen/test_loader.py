#!/usr/bin/python3 -I
"""B7, the driver's fingerprint at every start (DESIGN-B r2 §2, r3 §2): the loader text in driver-loader.py.

T-L2 a matching hash runs the driver with argv, __name__, __file__ and the exit code passed through; T-L3 every refusal
is one plain line on stderr starting "driver fingerprint check refused:", exit 1, and the fixture driver never runs (it
would create a marker file); T-L4 systemd's unit parser leaves the text intact (systemd-analyze --user verify of a
filled-in copy of each unit). T-L1 is in test_units.py; T-L5 and T-L6 run in the real sandbox lines (test_sandbox.py).
Run: python3 -I tools/tablegen/test_loader.py
"""

import hashlib
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
LOADER = open(os.path.join(HERE, "driver-loader.py"), encoding="utf-8").read()
PY = "/usr/bin/python3"
REQUIRED = os.environ.get("MUDMAPS_REQUIRE_SANDBOX") == "1"

FIXTURE = b"""import os, sys
open(os.environ["MARKER"], "w").write(repr((sys.argv, __name__, __file__)))
sys.exit(int(sys.argv[1]) if len(sys.argv) > 1 and sys.argv[1].isdigit() else 0)
"""


def sha(b):
    return hashlib.sha256(b).hexdigest()


class LoaderTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp(prefix="mm-loader-")
        self.addCleanup(shutil.rmtree, self.dir)
        self.marker = os.path.join(self.dir, "ran")
        self.driver = os.path.join(self.dir, "driver.py")
        with open(self.driver, "wb") as f:
            f.write(FIXTURE)

    def run_loader(self, *args, text=LOADER, timeout=5, env_extra=None, pre=None):
        env = {"PATH": "/usr/bin:/bin", "MARKER": self.marker}
        if env_extra:
            env.update(env_extra)
        argv = [PY, "-I", "-c", text if pre is None else pre + text, *args]
        return subprocess.run(argv, capture_output=True, timeout=timeout, env=env)

    def assert_refused(self, r, why=None):
        lines = r.stderr.decode().splitlines()
        self.assertEqual(r.returncode, 1, r.stderr)
        self.assertEqual(len(lines), 1, r.stderr)
        self.assertTrue(lines[0].startswith("driver fingerprint check refused:"), lines[0])
        self.assertTrue(lines[0].endswith("; nothing started"), lines[0])
        if why:
            self.assertIn(why, lines[0])
        self.assertFalse(os.path.exists(self.marker), "the fixture driver ran")

    # T-L2
    def test_a_matching_hash_runs_the_driver_with_its_argv_name_file_and_exit_code(self):
        r = self.run_loader(self.driver, sha(FIXTURE), "7", "--x")
        self.assertEqual(r.returncode, 7, r.stderr)
        with open(self.marker) as f:
            argv, name, file = eval(f.read())
        self.assertEqual(argv, [self.driver, "7", "--x"])
        self.assertEqual(name, "__main__")
        self.assertEqual(file, self.driver)

    # T-L3
    def test_hash_refusals(self):
        h = sha(FIXTURE)
        for bad in (sha(b"other"), h.upper(), h[:63], "g" * 64):
            with self.subTest(bad):
                self.assert_refused(self.run_loader(self.driver, bad))

    def test_a_link_and_a_hard_link_refuse(self):
        link = os.path.join(self.dir, "link.py")
        os.symlink(self.driver, link)
        self.assert_refused(self.run_loader(link, sha(FIXTURE)), "OSError")  # ELOOP from O_NOFOLLOW
        hard = os.path.join(self.dir, "hard.py")
        os.link(self.driver, hard)
        self.assert_refused(self.run_loader(hard, sha(FIXTURE)), "one link")

    def test_a_fifo_does_not_block_and_refuses(self):
        fifo = os.path.join(self.dir, "fifo")
        os.mkfifo(fifo)
        self.assert_refused(self.run_loader(fifo, sha(FIXTURE), timeout=5), "regular file")

    def test_a_directory_a_missing_file_and_mode_000_refuse(self):
        self.assert_refused(self.run_loader(self.dir, sha(FIXTURE)), "regular file")
        self.assert_refused(self.run_loader(os.path.join(self.dir, "none.py"), sha(FIXTURE)), "FileNotFoundError")
        locked = os.path.join(self.dir, "locked.py")
        shutil.copy(self.driver, locked)
        os.chmod(locked, 0)
        self.assert_refused(self.run_loader(locked, sha(FIXTURE)), "PermissionError")

    def test_larger_than_1_mib_refuses(self):
        big = os.path.join(self.dir, "big.py")
        data = b"#" * (1048576 + 1)
        with open(big, "wb") as f:
            f.write(data)
        self.assert_refused(self.run_loader(big, sha(data)), "larger than 1 MiB")

    def test_no_argument_and_one_argument_refuse(self):
        self.assert_refused(self.run_loader(), "IndexError")
        self.assert_refused(self.run_loader(self.driver), "IndexError")

    def test_matching_bytes_that_are_not_python_refuse_in_one_line(self):
        bad = os.path.join(self.dir, "bad.py")
        data = b"open(__import__('os').environ['MARKER'],'w')\ndef (:\n"
        with open(bad, "wb") as f:
            f.write(data)
        self.assert_refused(self.run_loader(bad, sha(data)), "SyntaxError")

    def test_an_import_failure_refuses_in_one_line(self):
        # The loader text in a child interpreter whose sys.modules["hashlib"] is None before the text runs.
        r = self.run_loader(self.driver, sha(FIXTURE), pre='import sys;sys.modules["hashlib"]=None;')
        self.assert_refused(r, "import of hashlib halted")  # ModuleNotFoundError, an ImportError

    # T-L4
    def test_the_text_survives_systemd_s_unit_parser(self):
        for c in "%$\\'\n":
            self.assertNotIn(c, LOADER)
        sa = shutil.which("systemd-analyze") or "/usr/bin/systemd-analyze"
        if not os.path.exists(sa):
            if REQUIRED:
                self.fail("systemd-analyze is missing (required under MUDMAPS_REQUIRE_SANDBOX=1)")
            self.skipTest("systemd-analyze is missing")
        for name in ("mudmaps-tablegen.service", "mudmaps-tablegen-next.service"):
            with self.subTest(name):
                with open(os.path.join(HERE, name), encoding="utf-8") as f:
                    text = f.read()
                text = (text.replace("DRIVER-SHA256", "0" * 64).replace("SHA256-OF-SHA256SUMS", "1" * 64)
                        .replace("NEXT-COMMIT", "c" * 40).replace("generator-COMMIT", "generator-" + "c" * 40)
                        .replace("t1-vN", "t1-v2"))
                unit = os.path.join(self.dir, "mm-tl4-" + name)
                with open(unit, "w", encoding="utf-8") as f:
                    f.write(text)
                r = subprocess.run([sa, "--user", "verify", "--man=no", unit], capture_output=True, text=True, timeout=60)
                # Every line that names this unit file fails the test (a clean copy prints none). Lines about other
                # units the host's user manager loads (a distro unit with an unknown key, say) are not this test's.
                bad = [l for l in (r.stdout + r.stderr).splitlines() if os.path.basename(unit) in l]
                self.assertEqual(bad, [], r.stdout + r.stderr)


if __name__ == "__main__":
    unittest.main(verbosity=2)
