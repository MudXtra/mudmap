#!/usr/bin/env python3
"""The ancestor rule's ACL policy and verified account sources (security review of 6e009bb, musts 1 and 2).

Run: python3 -I tools/tablegen/test_ancestor_rule.py. The ACL tests set real POSIX ACLs with setfacl on a temporary
folder (skipped if setfacl is missing or the filesystem has no ACL support). The account tests run the REAL reader
(driver.account_facts) against a fake root of etc/, run/, usr/ and var/ files, not an injected result.
"""
from __future__ import annotations
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import driver  # noqa: E402

ME, MYGID = os.geteuid(), os.getegid()
SETFACL = shutil.which("setfacl")


def acl_supported(path: str) -> bool:
    if not SETFACL:
        return False
    probe = tempfile.mkdtemp(dir=path)
    try:
        return subprocess.run([SETFACL, "-m", f"u:{ME}:rwx", probe], capture_output=True).returncode == 0
    finally:
        shutil.rmtree(probe)


class Base(unittest.TestCase):
    def setUp(self) -> None:
        self.base = tempfile.mkdtemp(prefix="mm-ancestor-", dir=os.environ.get("MM_ACL_TMP"))
        os.chmod(self.base, 0o700)
        self.mid = os.path.join(self.base, "mid")
        self.leaf = os.path.join(self.mid, "leaf")
        os.makedirs(self.leaf, 0o700)
        os.chmod(self.mid, 0o700)
        self.addCleanup(shutil.rmtree, self.base)

    def opens(self) -> None:
        parent, fd, _ = driver.open_strict(self.leaf)
        os.close(parent)
        os.close(fd)

    def refusal(self) -> str:
        with self.assertRaises(ValueError) as e:
            self.opens()
        return str(e.exception)

    def private_group(self) -> None:
        orig = driver.account_facts
        driver.account_facts = lambda g: ([], [(ME, g)])
        self.addCleanup(setattr, driver, "account_facts", orig)

    def setfacl(self, *spec: str) -> None:
        subprocess.run([SETFACL, *spec, self.mid], check=True, capture_output=True)


class AclPolicy(Base):
    """Must 1: a group-writable component with any extended ACL is refused, also in the process's private group."""

    def setUp(self) -> None:
        super().setUp()
        if not acl_supported(self.base):
            self.skipTest("no setfacl or no ACL support on this filesystem")
        self.private_group()

    def test_private_group_without_acl_opens(self) -> None:
        os.chmod(self.mid, 0o775)
        self.opens()

    def test_named_user_with_write_is_refused(self) -> None:
        os.chmod(self.mid, 0o755)
        self.setfacl("-m", "u:65534:rwx")  # the mask becomes rwx, so the group bits show w
        self.assertEqual(os.stat(self.mid).st_mode & 0o070, 0o070)
        self.assertEqual(self.refusal(), "a component is writable by group and carries an extended ACL")

    def test_named_group_with_write_is_refused(self) -> None:
        os.chmod(self.mid, 0o755)
        self.setfacl("-m", "g:65534:rwx")
        self.assertEqual(self.refusal(), "a component is writable by group and carries an extended ACL")

    def test_owning_group_entry_only_via_acl_mask_is_refused(self) -> None:
        # Owning group r-x, a named user rwx: the mask (shown as group bits) is rwx, the group entry itself is not.
        os.chmod(self.mid, 0o755)
        self.setfacl("-m", "u:65534:rwx,g::r-x,m::rwx")
        self.assertEqual(self.refusal(), "a component is writable by group and carries an extended ACL")

    def test_masked_named_write_is_not_effective_and_opens(self) -> None:
        # A named user rwx under a mask of r-x has no effective write; stat shows the mask: not group-writable.
        os.chmod(self.mid, 0o755)
        self.setfacl("-m", "u:65534:rwx,m::r-x")
        self.assertEqual(os.stat(self.mid).st_mode & 0o020, 0)
        self.opens()

    def test_default_acl_on_a_group_writable_component_is_refused(self) -> None:
        os.chmod(self.mid, 0o775)
        self.setfacl("-d", "-m", "u:65534:rwx")
        self.assertEqual(self.refusal(), "a component is writable by group and carries an extended ACL")

    def test_an_unsupported_acl_model_is_refused_on_any_component(self) -> None:
        orig = os.listxattr
        os.listxattr = lambda fd: ["system.nfs4_acl"] if os.fstat(fd).st_ino == os.stat(self.mid).st_ino else orig(fd)
        self.addCleanup(setattr, os, "listxattr", orig)
        os.chmod(self.mid, 0o755)
        self.assertEqual(self.refusal(), "a component carries an ACL model this check does not support")


class AccountSources(Base):
    """Must 2: the real reader over a fake root; the exception needs a verified, fully read account source set."""

    def setUp(self) -> None:
        super().setUp()
        os.chmod(self.mid, 0o775)
        self.root = tempfile.mkdtemp(prefix="mm-accounts-")
        self.addCleanup(shutil.rmtree, self.root)
        orig = driver.ACCOUNT_ROOT
        driver.ACCOUNT_ROOT = self.root
        self.addCleanup(setattr, driver, "ACCOUNT_ROOT", orig)
        self.write("etc/nsswitch.conf", "# fixture\npasswd:         files systemd\ngroup:          files systemd\nshadow: files\n")
        self.write("etc/passwd", f"root:x:0:0:root:/root:/bin/bash\nme:x:{ME}:{MYGID}::/home/me:/bin/sh\n"
                                 "nobody:x:65534:65534::/:/usr/sbin/nologin\n")
        self.write("etc/group", f"root:x:0:\nme:x:{MYGID}:\nsudo:x:27:me\n")
        self.write("run/systemd/userdb/io.systemd.DynamicUser", "")

    def write(self, rel: str, text: str) -> None:
        path = os.path.join(self.root, rel)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8") as f:
            f.write(text)

    def test_verified_sources_with_a_private_group_open(self) -> None:
        if MYGID >= driver.SYSTEMD_FIRST_ID:
            self.skipTest("this process's gid is in an nss-systemd range")
        self.opens()

    def test_files_only_opens(self) -> None:
        self.write("etc/nsswitch.conf", "passwd: files\ngroup: files\n")
        self.opens()

    def refused_with(self, needle: str) -> None:
        text = self.refusal()
        self.assertTrue(text.startswith("a component is writable by group and its account sources are not verified: "), text)
        self.assertIn(needle, text)

    def test_unenumerable_or_unknown_nss_sources_refuse(self) -> None:
        for line, needle in (("passwd: files sss", "not a verified account source set"),
                             ("passwd: files ldap", "not a verified account source set"),
                             ("passwd: compat", "not a verified account source set"),
                             ("passwd: files [NOTFOUND=return] systemd", "not a verified account source set"),
                             ("passwd: systemd", "not a verified account source set")):
            with self.subTest(line=line):
                self.write("etc/nsswitch.conf", f"{line}\ngroup: files\n")
                self.refused_with(needle)
        self.write("etc/nsswitch.conf", "passwd: files\ngroup: files\ninitgroups: files winbind\n")
        self.refused_with("initgroups")
        self.write("etc/nsswitch.conf", "passwd: files\n")
        self.refused_with("no group line")
        self.write("etc/nsswitch.conf", "passwd: files\npasswd: files sss\ngroup: files\n")
        self.refused_with("twice")

    def test_an_unreadable_source_refuses(self) -> None:
        for rel in ("etc/nsswitch.conf", "etc/passwd", "etc/group"):
            with self.subTest(rel=rel):
                path = os.path.join(self.root, rel)
                os.rename(path, path + ".away")
                try:
                    self.refused_with(f"/{rel} could not be read")
                finally:
                    os.rename(path + ".away", path)
        if os.geteuid() != 0:
            os.chmod(os.path.join(self.root, "etc/passwd"), 0)
            self.refused_with("/etc/passwd could not be read")

    def test_malformed_or_compat_lines_refuse(self) -> None:
        self.write("etc/passwd", f"me:x:{ME}:{MYGID}::/home/me:/bin/sh\nbroken:x:1\n")
        self.refused_with("/etc/passwd has a malformed line")
        self.write("etc/passwd", f"me:x:{ME}:{MYGID}::/home/me:/bin/sh\n+@netgroup::::::\n")
        self.refused_with("compat (+/-) line")
        self.write("etc/passwd", f"me:x:{ME}:{MYGID}::/home/me:/bin/sh\n")
        self.write("etc/group", f"me:x:{MYGID}:\n-somegroup\n")
        self.refused_with("compat (+/-) line")

    def test_another_account_in_the_group_is_refused_by_the_rule(self) -> None:
        self.write("etc/passwd", f"me:x:{ME}:{MYGID}::/h:/bin/sh\nother:x:{ME + 7}:{MYGID}::/h:/bin/sh\n")
        self.assertEqual(self.refusal(), "a component is writable by group or other")
        self.write("etc/passwd", f"me:x:{ME}:{MYGID}::/h:/bin/sh\n")
        self.write("etc/group", f"me:x:{MYGID}:\nalias:x:{MYGID}:someone\n")  # a second entry with the same gid
        self.assertEqual(self.refusal(), "a component is writable by group or other")

    def test_nss_systemd_records_or_services_beyond_the_verified_set_refuse(self) -> None:
        for rel in driver.SYSTEMD_RECORD_STORES:
            with self.subTest(store=rel):
                self.write(f"{rel}/x.user", "{}")
                try:
                    self.refused_with(f"record store /{rel} is not empty")
                finally:
                    shutil.rmtree(os.path.join(self.root, rel))
        self.write("run/systemd/userdb/io.systemd.Home", "")
        self.refused_with("unverified userdb service is registered: io.systemd.Home")

    def test_a_gid_in_an_nss_systemd_range_refuses(self) -> None:
        orig = driver.process_gid
        driver.process_gid = lambda: 61200
        self.addCleanup(setattr, driver, "process_gid", orig)
        self.assertEqual(driver.process_gid(), 61200)
        with self.assertRaises(ValueError) as e:
            driver.own_private_group(61200)
        self.assertIn("in an id range nss-systemd allocates", str(e.exception))

    def test_this_host_is_a_verified_source_set(self) -> None:
        # C3: main as it is today (files systemd, no userdb records, DynamicUser only) passes.
        driver.ACCOUNT_ROOT = "/"
        members, users = driver.account_facts(MYGID)
        self.assertIn((ME, MYGID), users)
        self.assertEqual(members, [])


# ---- option B: the allowance on / (DESIGN-B r1 §6, r2 §7), from the shared case table -----------------------------------
import json  # noqa: E402

CASES = os.path.join(os.path.dirname(os.path.abspath(__file__)), "ancestor-allowance-cases.json")
DEFAULTS = {"ids": [1000, 1000, 1000, 1000], "uid_map": "1000 1000 1\n", "gid_map": "1000 1000 1\n",
            "overflowuid": "65534\n", "owner": 65534, "ro": True, "arch": "x86_64"}


def content(v):
    if isinstance(v, dict):
        return v["line"].rjust(v["pad_to"])
    return v


class AllowanceBase(unittest.TestCase):
    def fake(self, case):
        """Point the seams at a fake /proc and fake ids for one case; returns the owner to test."""
        c = dict(DEFAULTS, **case)
        proc = tempfile.mkdtemp(prefix="mm-proc-")
        self.addCleanup(shutil.rmtree, proc)
        os.makedirs(os.path.join(proc, "self"))
        os.makedirs(os.path.join(proc, "sys", "kernel"))
        for key, rel in (("uid_map", "self/uid_map"), ("gid_map", "self/gid_map"), ("overflowuid", "sys/kernel/overflowuid")):
            if c[key] is not None:
                with open(os.path.join(proc, rel), "wb") as f:
                    f.write(content(c[key]).encode("latin-1"))
        saved = {k: getattr(driver, k) for k in ("PROC_ROOT", "process_ids", "machine", "root_mount_flags", "proc_read")}
        self.addCleanup(lambda: [setattr(driver, k, v) for k, v in saved.items()])
        driver.PROC_ROOT = proc
        driver.process_ids = lambda: tuple(c["ids"])
        driver.machine = lambda: c["arch"]

        def flags(fd):
            if c["ro"] is None:
                raise OSError(5, "EIO")
            return os.ST_RDONLY if c["ro"] else 0
        driver.root_mount_flags = flags
        return c["owner"]


class AllowanceCaseTests(AllowanceBase):
    def test_every_shared_case(self):
        with open(CASES, encoding="utf-8") as f:
            cases = json.load(f)["cases"]
        self.assertGreaterEqual(len(cases), 50)
        for case in cases:
            with self.subTest(case["name"]):
                owner = self.fake(case)
                reason, used = driver.root_allowance(None, owner)
                if case["expect"] == "accept":
                    self.assertIsNone(reason)
                    self.assertEqual(used, (1000, 1000, 1))
                else:
                    self.assertIsNotNone(reason)
                    self.assertIn(case["expect"], reason)
                    self.assertIsNone(used)
                self.doCleanups()

    def test_short_reads_one_byte_at_a_time_are_read_to_eof(self):
        self.fake({})
        driver.proc_read = lambda fd, n: os.read(fd, 1)
        self.assertEqual(driver.root_allowance(None, 65534), (None, (1000, 1000, 1)))

    def test_a_read_error_mid_file_refuses(self):
        self.fake({})
        calls = []

        def broken(fd, n):
            calls.append(n)
            if len(calls) == 3:
                raise OSError(5, "EIO")
            return os.read(fd, 1)
        driver.proc_read = broken
        reason, _ = driver.root_allowance(None, 65534)
        self.assertIn("could not be read", reason)


class AllowanceInTheWalkTests(AllowanceBase):
    """The allowance only on /, then the unchanged baseline (mode, ACL) on the same component (r2 §1 ACL wording)."""

    def setUp(self):
        self.dir = tempfile.mkdtemp(prefix="mm-root-")
        self.addCleanup(shutil.rmtree, self.dir)
        self.overflow = 65534

    def as_overflow(self, mode):
        os.chmod(self.dir, mode)
        real = os.fstat
        ino = os.stat(self.dir).st_ino

        def fake(fd, *a):
            st = real(fd, *a)
            if st.st_ino != ino:
                return st
            v = list(st)
            v[0] = (st.st_mode & ~0o7777) | mode
            v[4], v[5] = self.overflow, self.overflow
            return os.stat_result(v)
        os.fstat = fake
        self.addCleanup(setattr, os, "fstat", real)

    def check(self, first=True):
        fd = os.open(self.dir, os.O_RDONLY | os.O_DIRECTORY)
        try:
            driver.check_component(fd, first=first)
        finally:
            os.close(fd)

    def test_an_overflow_owned_first_component_meeting_a1_to_a4_is_accepted_and_logged(self):
        self.fake({})
        self.as_overflow(0o755)
        lines = []
        orig = driver.log
        driver.log = lines.append
        self.addCleanup(setattr, driver, "log", orig)
        walk = {"allowance": "not used", "components": []}
        fd = os.open(self.dir, os.O_RDONLY | os.O_DIRECTORY)
        try:
            driver.check_component(fd, first=True, walk=walk)
        finally:
            os.close(fd)
        self.assertEqual(walk["allowance"], "used")
        self.assertEqual(lines, ["ancestor rule: / is owned by the overflow uid 65534 in a single-uid user namespace "
                                 "(uid_map 1000 1000 1); its real owner is not checked here (option B: checked only by "
                                 "the Q6 preflight)"])

    def test_a_later_component_never_gets_the_allowance(self):
        self.fake({})
        self.as_overflow(0o755)
        with self.assertRaises(ValueError) as e:
            self.check(first=False)
        self.assertEqual(str(e.exception), "a component is not owned by root or this user")

    def test_a_failed_condition_gives_today_s_text_plus_the_reason(self):
        self.fake({"ro": False})
        self.as_overflow(0o755)
        with self.assertRaises(ValueError) as e:
            self.check()
        self.assertEqual(str(e.exception), "a component is not owned by root or this user "
                                           "(/ allowance: / is not a read-only mount here)")

    def test_overflow_owned_0777_and_0775_are_refused_by_the_baseline(self):
        self.fake({})
        for mode in (0o777, 0o775):
            with self.subTest(oct(mode)):
                self.as_overflow(mode)
                with self.assertRaises(ValueError) as e:
                    self.check()
                self.assertIn("writable by group or other", str(e.exception))

    def test_acl_baseline_on_an_overflow_owned_root(self):
        if not acl_supported(self.dir):
            if os.environ.get("MUDMAPS_REQUIRE_SANDBOX") == "1":
                self.fail("setfacl or ACL support is missing (required under MUDMAPS_REQUIRE_SANDBOX=1)")
            self.skipTest("setfacl or ACL support is missing")
        self.fake({})
        # 0755 with a named-user ACL whose mask is not writable: accepted.
        subprocess.run([SETFACL, "-m", "u:65533:rwx,m::r-x", self.dir], check=True, capture_output=True)
        self.as_overflow(0o755)
        self.check()
        # 0775 with an ACL: refused.
        self.as_overflow(0o775)
        with self.assertRaises(ValueError) as e:
            self.check()
        self.assertIn("carries an extended ACL", str(e.exception))

    def test_xattr_enotsup_reads_as_no_acl_and_eio_refuses(self):
        self.fake({})
        self.as_overflow(0o755)
        real = os.listxattr
        for err, ok in ((95, True), (5, False)):
            with self.subTest(err):
                def fake(fd, err=err):
                    raise OSError(err, os.strerror(err))
                os.listxattr = fake
                try:
                    if ok:
                        self.check()
                    else:
                        with self.assertRaises(ValueError) as e:
                            self.check()
                        self.assertIn("extended attributes could not be read", str(e.exception))
                finally:
                    os.listxattr = real


if __name__ == "__main__":
    unittest.main()
