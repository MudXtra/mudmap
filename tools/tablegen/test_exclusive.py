#!/usr/bin/python3 -I
"""The next unit's exclusion and path checks (design r2 §12.4, §13.0, §13.2): driver.py --exclusive-with <root> against
the live unit's lock, the lock-identity checks, and the end-of-run recheck of the table directory.

Run: python3 -I tools/tablegen/test_exclusive.py
"""

import fcntl
import json
import os
import subprocess
import sys
import time
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import test_driver  # noqa: E402  (the fake generator, and the strict temporary folder)
import driver  # noqa: E402

LEGACY = os.path.join(HERE, "legacy", "driver-28981e2.py")
D = test_driver.DriverTests


class ExclusiveTests(unittest.TestCase):
    setUp_base = D.setUp
    tearDown = D.tearDown
    write_sums = D.write_sums
    bytes_of = D.bytes_of
    plan = D.plan
    calls = D.calls
    jobs = D.jobs

    def setUp(self):
        self.setUp_base()
        # The layout of the next unit: the live root (self.root_t) and its identity folder t1-v2/ inside it.
        self.root_t = os.path.join(self.root, "live")
        os.mkdir(self.root_t, 0o755)
        self.lock = os.path.join(self.root_t, driver.LOCK_NAME)
        fd = os.open(self.lock, os.O_RDWR | os.O_CREAT, 0o600)
        os.close(fd)
        os.chmod(self.lock, 0o600)
        self.tables = os.path.join(self.root_t, "t1-v2")
        os.mkdir(self.tables, 0o755)

    def args(self, **over):
        a = {"--tables": self.tables, "--generator": self.gen, "--generator-sha256": self.sha, "--scratch": self.scratch,
             "--child-timeout": "10", "--deadline-minutes": "5", "--exclusive-with": self.root_t}
        a.update(over)
        return [x for k, v in a.items() if v is not None for x in (k, v)]

    def drive(self, **over):
        p = subprocess.run([sys.executable, "-I", os.path.join(HERE, "driver.py")] + self.args(**over),
                           capture_output=True, text=True, timeout=240)
        self.log = p.stdout + p.stderr
        return p.returncode

    def replace_lock(self, mode=0o600):
        new = self.lock + ".new"
        fd = os.open(new, os.O_RDWR | os.O_CREAT | os.O_EXCL, mode)
        os.close(fd)
        os.chmod(new, mode)
        os.rename(new, self.lock)

    # ---- the happy path and both orders -------------------------------------------------------------------------

    def test_a_free_shared_lock_is_held_and_its_inode_logged(self):
        self.assertEqual(self.drive(), driver.OK, self.log)
        st = os.stat(self.lock)
        self.assertIn(f"shared lock {driver.LOCK_NAME} held: dev:inode {st.st_dev}:{st.st_ino}", self.log)
        self.assertTrue(os.path.exists(os.path.join(self.tables, "index.json")))
        # Nothing written at the root but what was there.
        self.assertEqual(sorted(os.listdir(self.root_t)), sorted([driver.LOCK_NAME, "t1-v2"]))

    def test_while_the_live_unit_holds_the_lock_the_next_run_exits_3_and_does_nothing(self):
        fd = os.open(self.lock, os.O_RDWR)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX)
            self.assertEqual(self.drive(), driver.BUSY, self.log)
            self.assertIn("busy: the live table unit holds the shared lock", self.log)
        finally:
            os.close(fd)
        self.assertEqual(self.calls(), [])
        self.assertEqual(os.listdir(self.tables), [])

    def test_a_live_28981e2_run_started_during_a_next_run_exits_3(self):
        # The next run holds the shared lock while its first child sleeps; the legacy driver (28981e2's own file) then
        # starts on the root, as a 03:30 timer start or a boot catch-up would, and finds the lock busy.
        self.plan({"MudBlazor/MudBlazor release": {"py": "time.sleep(4)"}})
        nxt = subprocess.Popen([sys.executable, "-I", os.path.join(HERE, "driver.py")] + self.args(),
                               stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        try:
            deadline = time.time() + 20
            while time.time() < deadline and not self.calls():
                time.sleep(0.1)
            self.assertTrue(self.calls(), "the next run never started a child")
            legacy = subprocess.run([sys.executable, "-I", LEGACY, "--tables", self.root_t, "--generator", self.gen,
                                     "--generator-sha256", self.sha, "--scratch", self.scratch],
                                    capture_output=True, text=True, timeout=60)
            self.assertEqual(legacy.returncode, 3, legacy.stdout + legacy.stderr)
            self.assertIn("busy: another run holds the table directory", legacy.stdout)
        finally:
            out, _ = nxt.communicate(timeout=240)
        self.assertEqual(nxt.returncode, driver.OK, out)

    def test_a_next_run_started_during_a_live_28981e2_run_exits_3(self):
        # The other order: the legacy driver (28981e2's own file) runs on the root with a sleeping child; the next run
        # starts meanwhile and finds the shared lock busy.
        self.plan({"MudBlazor/MudBlazor release": {"py": "time.sleep(4)"}})
        legacy = subprocess.Popen([sys.executable, "-I", LEGACY, "--tables", self.root_t, "--generator", self.gen,
                                   "--generator-sha256", self.sha, "--scratch", self.scratch],
                                  stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        try:
            deadline = time.time() + 20
            while time.time() < deadline and not self.calls():
                time.sleep(0.1)
            self.assertTrue(self.calls(), "the legacy run never started a child")
            self.assertEqual(self.drive(), driver.BUSY, self.log)
            self.assertIn("busy: the live table unit holds the shared lock", self.log)
            self.assertEqual(os.listdir(self.tables), [])
        finally:
            out, _ = legacy.communicate(timeout=240)
        self.assertEqual(legacy.returncode, 0, out)

    # ---- the lock's identity (§13.2 step 3) ---------------------------------------------------------------------

    def test_a_missing_lock_is_refused_it_is_never_created(self):
        os.unlink(self.lock)
        self.assertEqual(self.drive(), driver.BUSY, self.log)
        self.assertIn("the shared lock could not be opened", self.log)
        self.assertFalse(os.path.exists(self.lock))

    def test_a_link_at_the_lock_is_refused(self):
        target = os.path.join(self.root, "elsewhere.lock")
        fd = os.open(target, os.O_RDWR | os.O_CREAT, 0o600)
        os.close(fd)
        os.unlink(self.lock)
        os.symlink(target, self.lock)
        self.assertEqual(self.drive(), driver.BUSY, self.log)
        self.assertIn("the shared lock could not be opened", self.log)

    def test_a_lock_replaced_before_the_open_with_a_wrong_mode_is_refused(self):
        self.replace_lock(0o644)
        self.assertEqual(self.drive(), driver.BUSY, self.log)
        self.assertIn("mode is not 0600", self.log)

    def test_a_lock_with_two_links_is_refused(self):
        os.link(self.lock, os.path.join(self.root_t, "second-name"))
        self.assertEqual(self.drive(), driver.BUSY, self.log)
        self.assertIn("more than one link", self.log)

    def test_a_lock_that_is_not_a_regular_file_is_refused(self):
        os.unlink(self.lock)
        os.mkdir(self.lock, 0o700)
        self.assertEqual(self.drive(), driver.BUSY, self.log)
        self.assertIn("not a regular file", self.log)

    def test_a_lock_owned_by_another_user_is_refused(self):
        # Changing a file's owner needs root; the check's input is replaced instead (the uid it requires).
        orig = driver.lock_owner
        driver.lock_owner = lambda: os.getuid() + 1
        try:
            with self.assertRaises(driver.LockRefused) as e:
                driver.exclusive_lock(self.root_t)
            self.assertIn("not owned by this user", str(e.exception))
        finally:
            driver.lock_owner = orig

    def test_an_other_writable_root_is_refused(self):
        os.chmod(self.root_t, 0o757)
        self.assertEqual(self.drive(), driver.REFUSED, self.log)  # the tables' own ancestor check comes first
        os.chmod(self.root_t, 0o755)
        with self.assertRaises(ValueError):
            os.chmod(self.root, 0o707)
            try:
                driver.exclusive_lock(self.root_t)
            finally:
                os.chmod(self.root, 0o700)

    # ---- the private-group exception (§13.0 as amended at integration) -------------------------------------------

    def with_accounts(self, facts, gid=None):
        """Replace the database read (and optionally the process gid) for an in-process open_strict."""
        orig = driver.account_facts, driver.process_gid
        driver.account_facts = facts
        if gid is not None:
            driver.process_gid = lambda: gid
        self.addCleanup(lambda: (setattr(driver, "account_facts", orig[0]), setattr(driver, "process_gid", orig[1])))

    def open_strict(self, path):
        parent, fd, _ = driver.open_strict(path)
        os.close(parent)
        os.close(fd)

    def test_a_group_writable_root_in_the_own_private_group_opens(self):
        me = os.geteuid()
        self.with_accounts(lambda g: ([], [(me, g)]))
        for mode in (0o775, 0o770, 0o1775):
            os.chmod(self.root_t, mode)
            self.open_strict(self.tables)
            for fd in driver.exclusive_lock(self.root_t):
                os.close(fd)

    def test_a_group_writable_root_in_a_shared_group_is_refused(self):
        os.chmod(self.root_t, 0o775)
        me = os.geteuid()
        for facts in (lambda g: (["someone"], [(me, g)]),             # a listed member
                      lambda g: ([], [(me, g), (me + 1, g)])):        # a second user with it as primary group
            self.with_accounts(facts)
            with self.assertRaises(ValueError) as e:
                self.open_strict(self.tables)
            self.assertEqual(str(e.exception), "a component is writable by group or other")
            with self.assertRaises(ValueError):
                driver.exclusive_lock(self.root_t)

    def test_a_group_writable_root_of_another_gid_is_refused_without_reading_the_databases(self):
        os.chmod(self.root_t, 0o775)
        read = []
        self.with_accounts(lambda g: read.append(g) or ([], []), gid=os.getegid() + 100000)
        with self.assertRaises(ValueError):
            self.open_strict(self.tables)
        self.assertEqual(read, [])

    def test_a_group_writable_root_is_refused_when_the_databases_cannot_be_read(self):
        os.chmod(self.root_t, 0o775)
        self.with_accounts(lambda g: None)
        with self.assertRaises(ValueError) as e:
            self.open_strict(self.tables)
        self.assertIn("could not be read", str(e.exception))

    def test_an_other_writable_root_is_refused_in_the_own_private_group(self):
        me = os.geteuid()
        self.with_accounts(lambda g: ([], [(me, g)]))
        os.chmod(self.root_t, 0o777)
        with self.assertRaises(ValueError):
            self.open_strict(self.tables)

    def test_the_real_databases_are_read_for_the_own_gid(self):
        facts = driver.account_facts(os.getegid())
        self.assertIsNotNone(facts)
        self.assertIn(os.geteuid(), [u for u, _ in facts[1]])

    # ---- replacement after the open (§13.2 steps 5 and 6) -------------------------------------------------------

    def test_a_lock_replaced_between_open_and_flock_is_refused(self):
        with self.assertRaises(driver.LockRefused) as e:
            driver.exclusive_lock(self.root_t, before_flock=self.replace_lock)
        self.assertIn("replaced", str(e.exception))

    def test_a_lock_replaced_after_flock_writes_no_index(self):
        # During a child (after the lock was taken and checked) the lock's name gets a new inode: no index, exit 3.
        py = ("n = %r\nfd = os.open(n + '.new', os.O_RDWR | os.O_CREAT, 0o600)\nos.close(fd)\nos.rename(n + '.new', n)\n" % self.lock)
        self.plan({"MudBlazor/MudBlazor release": {"py": py}})
        self.assertEqual(self.drive(), driver.BUSY, self.log)
        self.assertIn("no index: the shared lock was replaced during the run", self.log)
        self.assertNotIn("index", self.jobs())
        self.assertFalse(os.path.exists(os.path.join(self.tables, "index.json")))

    # ---- the end-of-run recheck (§13.0) -------------------------------------------------------------------------

    def test_a_table_directory_moved_during_the_run_exits_4(self):
        moved = os.path.join(self.root_t, "moved")
        py = "os.rename(%r, %r)\nos.mkdir(%r, 0o755)\n" % (self.tables, moved, self.tables)
        self.plan({"MudBlazor/MudBlazor release": {"py": py}})
        self.assertEqual(self.drive(), driver.REFUSED, self.log)
        self.assertIn("published path moved", self.log)

    def test_without_exclusive_with_the_run_and_the_recheck_still_work(self):
        self.assertEqual(self.drive(**{"--exclusive-with": None}), driver.OK, self.log)
        self.assertNotIn("shared lock", self.log)


del D  # only ExclusiveTests runs from this file


if __name__ == "__main__":
    unittest.main(verbosity=2)
