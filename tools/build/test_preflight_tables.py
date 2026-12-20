#!/usr/bin/python3 -I
"""deploy/preflight-tables.sh (design r2 §8 item 7, §12.3, §13.4 item 3): image by recorded ID, the compose user and
mount, --read-only --network none, legacy mode only for the 28981e2805b9 image, no retry in the script.

The docker CLI is replaced by a fake on PATH that records every call and answers from a plan. With MM_A34_DOCKER=1 and
MM_A34_IMAGE=<sha256:id of an image built from this branch> plus MM_A34_TABLES=<a host table root that holds a fresh
t1-v2/>, one more test runs the real script with real docker.

Run: python3 -I tools/build/test_preflight_tables.py
"""

import json
import os
import shutil
import subprocess
import tempfile
import textwrap
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
SCRIPT = os.path.join(REPO, "deploy", "preflight-tables.sh")
LEGACY = "sha256:0a81aaafd0f234877d344ef48c0c8f2cc943e12e2499839440223604fe3adf41"
NEW = "sha256:" + "1" * 64
OTHER = "sha256:" + "2" * 64

FAKE = textwrap.dedent(r'''
    #!/usr/bin/python3 -I
    import json, sys
    PLAN = __PLAN__
    CALLS = __CALLS__
    args = sys.argv[1:]
    with open(CALLS, "a") as f:
        f.write(json.dumps(args) + "\n")
    with open(PLAN) as f:
        plan = json.load(f)
    images = plan["images"]
    if args[:2] == ["image", "inspect"]:
        fmt, ref = args[3], args[4]
        if ref not in images:
            sys.exit(1)
        print(ref if fmt == "{{.Id}}" else images[ref]["user"])
        sys.exit(0)
    if args[0] == "run":
        i = 1
        while args[i].startswith("--"):
            i += 1 if args[i] in ("--rm", "--read-only") else 2
        image, rest = args[i], args[i + 1:]
        info = images[image]
        if rest == ["--check-identity"]:
            if not info.get("checks", True):
                sys.exit(124)  # an image without check modes would serve until the timeout
            print("identity 1/v2\nfolder t1-v2\nsdk 10.0.115\nruntime .NET 10.0.15")
            sys.exit(0)
        sys.stdout.write(info.get("out", "check-tables: pass\n"))
        sys.exit(info.get("rc", 0))
    sys.exit(99)
''').lstrip()


class PreflightTests(unittest.TestCase):
    def setUp(self):
        self.base = tempfile.mkdtemp(prefix="mm-preflight-")
        self.bin = os.path.join(self.base, "bin")
        os.mkdir(self.bin)
        self.tables = os.path.join(self.base, "tables")
        os.mkdir(self.tables)
        self.plan_path = os.path.join(self.base, "plan.json")
        self.calls_path = os.path.join(self.base, "calls.jsonl")
        with open(os.path.join(self.bin, "docker"), "w") as f:
            f.write(FAKE.replace("__PLAN__", repr(self.plan_path)).replace("__CALLS__", repr(self.calls_path)))
        os.chmod(os.path.join(self.bin, "docker"), 0o755)
        self.record = self.write("IMAGE_ID", NEW + "\n")
        self.plan({NEW: {"user": "1654:1654"}, LEGACY: {"user": "1654:1654", "checks": False}, OTHER: {"user": "1654:1654"}})

    def tearDown(self):
        shutil.rmtree(self.base, ignore_errors=True)

    def write(self, name, text):
        p = os.path.join(self.base, name)
        with open(p, "w") as f:
            f.write(text)
        return p

    def plan(self, images):
        with open(self.plan_path, "w") as f:
            json.dump({"images": images}, f)

    def calls(self):
        if not os.path.exists(self.calls_path):
            return []
        with open(self.calls_path) as f:
            return [json.loads(line) for line in f]

    def runs(self):
        return [c for c in self.calls() if c and c[0] == "run"]

    def preflight(self, *args):
        env = {"PATH": self.bin + ":/usr/bin:/bin", "LC_ALL": "C"}
        p = subprocess.run(["bash", SCRIPT, *args], capture_output=True, text=True, env=env, timeout=60)
        self.out = p.stdout + p.stderr
        return p.returncode

    # ---- the new image -------------------------------------------------------------------------------------------

    def test_a_recorded_image_is_checked_by_id_as_the_compose_user_on_the_read_only_mount(self):
        self.assertEqual(self.preflight("--image", NEW, "--recorded-id", self.record, "--tables", self.tables), 0, self.out)
        run = self.runs()[-1]
        self.assertEqual(run[-3:], ["--check-tables", "--tables", "/mnt/mudmaps-tables-ro"])
        self.assertIn(NEW, run)
        for flag in ("--rm", "--read-only"):
            self.assertIn(flag, run)
        self.assertEqual(run[run.index("--network") + 1], "none")
        self.assertEqual(run[run.index("--user") + 1], "1654:1654")
        self.assertEqual(run[run.index("--mount") + 1], f"type=bind,source={self.tables},target=/mnt/mudmaps-tables-ro,readonly")
        # The identity mode ran first, and nothing was named by tag.
        self.assertEqual(self.runs()[0][-1], "--check-identity")
        self.assertFalse(any(":" in a and a.startswith("mudmaps") for c in self.calls() for a in c))

    def test_an_image_not_on_record_is_refused_before_any_run(self):
        self.assertEqual(self.preflight("--image", OTHER, "--recorded-id", self.record, "--tables", self.tables), 1)
        self.assertIn("is not on record", self.out)
        self.assertEqual(self.runs(), [])
        self.assertEqual(self.preflight("--image", NEW, "--tables", self.tables), 1)
        self.assertIn("no record file", self.out)
        bad = self.write("BAD", "mudmaps:tag\n")
        self.assertEqual(self.preflight("--image", NEW, "--recorded-id", bad, "--tables", self.tables), 1)
        self.assertIn("does not hold an image ID", self.out)

    def test_a_tag_or_a_missing_image_is_refused(self):
        self.write("TAGREC", "mudmaps:15ab13c5e938-g0.9.108\n")
        self.assertEqual(self.preflight("--image", "mudmaps:15ab13c5e938-g0.9.108", "--recorded-id", self.record, "--tables", self.tables), 1)
        self.assertIn("tags are never used", self.out)
        self.plan({LEGACY: {"user": "1654:1654"}})
        self.assertEqual(self.preflight("--image", NEW, "--recorded-id", self.record, "--tables", self.tables), 1)
        self.assertIn("is not loaded", self.out)
        self.assertEqual(self.runs(), [])

    def test_an_image_whose_user_is_not_the_compose_user_is_refused(self):
        self.plan({NEW: {"user": "0:0"}})
        self.assertEqual(self.preflight("--image", NEW, "--recorded-id", self.record, "--tables", self.tables), 1)
        self.assertIn("not the compose user", self.out)
        self.assertEqual(self.runs(), [])

    def test_a_failed_check_fails_once_and_is_not_retried_by_the_script(self):
        self.plan({NEW: {"user": "1654:1654", "rc": 1, "out": "check-tables: entry x: missing\n"}})
        self.assertEqual(self.preflight("--image", NEW, "--recorded-id", self.record, "--tables", self.tables), 1)
        self.assertIn("failed the strict check", self.out)
        self.assertEqual(len([r for r in self.runs() if "--check-tables" in r]), 1)

    def test_the_legacy_image_is_refused_in_normal_mode(self):
        rec = self.write("LEGACY_ID", LEGACY + "\n")
        self.assertEqual(self.preflight("--image", LEGACY, "--recorded-id", rec, "--tables", self.tables), 1)
        self.assertIn("use --legacy", self.out)
        self.assertEqual(self.runs(), [])

    def test_an_image_without_check_modes_fails_at_the_identity_step(self):
        self.plan({NEW: {"user": "1654:1654", "checks": False}})
        self.assertEqual(self.preflight("--image", NEW, "--recorded-id", self.record, "--tables", self.tables), 1)
        self.assertIn("no working --check-identity", self.out)
        self.assertFalse(any("--check-tables" in r for r in self.runs()))

    # ---- legacy mode -----------------------------------------------------------------------------------------------

    def test_legacy_mode_runs_the_new_reader_with_the_old_identity_on_the_flat_set(self):
        self.assertEqual(self.preflight("--legacy", "--image", LEGACY, "--checker", NEW, "--checker-recorded-id", self.record,
                                        "--tables", self.tables), 0, self.out)
        run = self.runs()[-1]
        self.assertEqual(run[run.index(NEW) + 1:], ["--check-tables", "--tables", "/mnt/mudmaps-tables-ro", "--legacy-identity",
                                                    "1/28981e2805b938e7d51d9d3d72f2236d118e1888", "--flat"])
        self.assertEqual(run[run.index("--user") + 1], "1654:1654")
        # The old image itself is never run.
        self.assertFalse(any(LEGACY in r for r in self.runs()))

    def test_legacy_mode_is_allowed_only_for_the_28981e2805b9_image(self):
        self.assertEqual(self.preflight("--legacy", "--image", OTHER, "--checker", NEW, "--checker-recorded-id", self.record,
                                        "--tables", self.tables), 1)
        self.assertIn("allowed only for the 28981e2805b9 image", self.out)
        self.assertEqual(self.runs(), [])

    def test_legacy_mode_needs_a_recorded_checker_that_is_not_the_old_image(self):
        self.assertEqual(self.preflight("--legacy", "--image", LEGACY, "--checker", OTHER, "--checker-recorded-id", self.record,
                                        "--tables", self.tables), 1)
        self.assertIn("is not on record", self.out)
        rec = self.write("LEGACY_ID", LEGACY + "\n")
        self.assertEqual(self.preflight("--legacy", "--image", LEGACY, "--checker", LEGACY, "--checker-recorded-id", rec,
                                        "--tables", self.tables), 1)
        self.assertIn("must be the new image", self.out)
        self.assertEqual(self.preflight("--legacy", "--image", LEGACY, "--tables", self.tables), 2)
        self.assertEqual(self.runs(), [])

    def test_legacy_mode_refuses_when_the_rollback_image_is_not_loaded(self):
        self.plan({NEW: {"user": "1654:1654"}})
        self.assertEqual(self.preflight("--legacy", "--image", LEGACY, "--checker", NEW, "--checker-recorded-id", self.record,
                                        "--tables", self.tables), 1)
        self.assertIn(f"image {LEGACY} is not loaded", self.out)

    # ---- usage -----------------------------------------------------------------------------------------------------

    def test_usage_and_paths(self):
        self.assertEqual(self.preflight("--image", NEW), 2)
        self.assertEqual(self.preflight("--image", NEW, "--recorded-id", self.record, "--tables", "relative"), 1)
        link = os.path.join(self.base, "link")
        os.symlink(self.tables, link)
        self.assertEqual(self.preflight("--image", NEW, "--recorded-id", self.record, "--tables", link), 1)
        self.assertEqual(self.preflight("--image", NEW, "--recorded-id", self.record, "--tables", self.tables, "--target", "/a/../b"), 2)
        self.assertEqual(self.preflight("--image", NEW, "--recorded-id", self.record, "--tables", self.tables, "--user", "root"), 2)
        self.assertEqual(self.preflight("--image", NEW, "--recorded-id", self.record, "--tables", self.tables, "--checker", OTHER), 2)
        self.assertEqual(self.runs(), [])

    # ---- real docker (opt-in) --------------------------------------------------------------------------------------

    @unittest.skipUnless(os.environ.get("MM_A34_DOCKER") == "1", "MM_A34_DOCKER=1 with MM_A34_IMAGE and MM_A34_TABLES")
    def test_real_docker_preflight_of_a_built_image(self):
        image, tables = os.environ["MM_A34_IMAGE"], os.environ["MM_A34_TABLES"]
        rec = self.write("REAL_ID", image + "\n")
        env = {"PATH": "/usr/bin:/bin", "LC_ALL": "C"}
        p = subprocess.run(["bash", SCRIPT, "--image", image, "--recorded-id", rec, "--tables", tables], capture_output=True,
                           text=True, env=env, timeout=900)
        self.assertEqual(p.returncode, 0, p.stdout + p.stderr)
        self.assertIn("check-tables: pass", p.stdout)


if __name__ == "__main__":
    unittest.main(verbosity=2)
