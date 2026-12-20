#!/usr/bin/env python3
"""Tests for the publication contract (DESIGN-r2 §16.2, §17.1, §17.2). Run: python3 -I tools/build/test_commit_publish.py"""
from __future__ import annotations

import hashlib
import os
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
HELPER = HERE / "commit_publish.py"
VERIFY = HERE / "verify-published.sh"
COMMIT = "0123456789abcdef0123456789abcdef01234567"
NAME = f"generator-{COMMIT}.d"


def run_helper(*args: str, fault: str | None = None) -> subprocess.CompletedProcess:
    env = {"PATH": "/usr/bin:/bin", "LC_ALL": "C"}
    if fault:
        env["MUDMAPS_COMMIT_TEST_FAULT"] = fault
    return subprocess.run([sys.executable, "-I", str(HELPER), *args], env=env, capture_output=True, text=True)


def listing(root: Path) -> list[tuple[str, str]]:
    out = []
    for p in sorted(root.rglob("*")):
        rel = p.relative_to(root).as_posix()
        out.append((rel, "d" if p.is_dir() else hashlib.sha256(p.read_bytes()).hexdigest()))
    return out


def make_generator_stage(stage: Path) -> None:
    gen = stage / "gen"
    (gen / "sub").mkdir(parents=True)
    (gen / "MudMaps.TableGen").write_bytes(b"#!/bin/sh\necho gen\n")
    (gen / "MudMaps.TableGen").chmod(0o755)
    (gen / "MudMaps.Tables.dll").write_bytes(os.urandom(4096))
    (gen / "sub" / "x.json").write_text("{}\n")
    files = sorted(p.relative_to(gen).as_posix() for p in gen.rglob("*") if p.is_file())
    sums = "".join(f"{hashlib.sha256((gen / f).read_bytes()).hexdigest()}  {f}\n" for f in files)
    (gen / "SHA256SUMS").write_text(sums)
    (stage / "gen.sha256").write_text(hashlib.sha256(sums.encode()).hexdigest() + "\n")
    (stage / "PROVENANCE").write_text(f"commit {COMMIT}\ntable-identity 1/v2\n")
    (stage / "BUILD_ENV").write_text("sdk 10.0.115\n")


def make_writable(root: Path) -> None:
    for dirpath, dirnames, filenames in os.walk(root):
        os.chmod(dirpath, 0o755)
        for f in filenames:
            if not os.path.islink(os.path.join(dirpath, f)):
                os.chmod(os.path.join(dirpath, f), 0o644)


class PublishContract(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = Path(tempfile.mkdtemp())
        self.stage = self.tmp / "stage"
        self.stage.mkdir()
        make_generator_stage(self.stage)
        self.out = self.tmp / "out"
        self.out.mkdir()
        (self.out / "generator-ffffffffffffffffffffffffffffffffffffffff.d").mkdir()
        (self.out / "unrelated.txt").write_text("keep me\n")

    def tearDown(self) -> None:
        make_writable(self.tmp)
        shutil.rmtree(self.tmp)

    def publish(self, fault: str | None = None, name: str = NAME) -> subprocess.CompletedProcess:
        return run_helper("publish", "--stage", str(self.stage), "--out", str(self.out), "--name", name, fault=fault)

    def test_publish_complete_folder(self) -> None:
        r = self.publish()
        self.assertEqual(r.returncode, 0, r.stderr)
        final = self.out / NAME
        self.assertTrue((final / "gen" / "MudMaps.TableGen").is_file())
        self.assertEqual(stat.S_IMODE((final / "gen" / "MudMaps.TableGen").stat().st_mode), 0o555)
        self.assertEqual(stat.S_IMODE((final / "PROVENANCE").stat().st_mode), 0o444)
        self.assertEqual(stat.S_IMODE(final.stat().st_mode), 0o555)
        self.assertFalse([p for p in os.listdir(self.out) if p.startswith(".incoming-")])
        v = subprocess.run(["bash", str(VERIFY), str(final)], capture_output=True, text=True)
        self.assertEqual(v.returncode, 0, v.stderr)

    def test_each_failure_before_the_rename_leaves_no_final_name(self) -> None:
        before = listing(self.out)
        for fault in ("copy", "enospc", "fsync-file", "verify", "fsync-dir", "fsync-out-before", "rename", "no-renameat2"):
            with self.subTest(fault=fault):
                r = self.publish(fault=fault)
                self.assertEqual(r.returncode, 1, (fault, r.stdout, r.stderr))
                self.assertFalse((self.out / NAME).exists(), fault)
                self.assertEqual(listing(self.out), before, fault)

    def test_existing_final_name_is_refused_and_untouched(self) -> None:
        (self.out / NAME).mkdir()
        (self.out / NAME / "old").write_text("old\n")
        before = listing(self.out)
        r = self.publish()
        self.assertEqual(r.returncode, 1)
        self.assertIn("already exists", r.stderr)
        self.assertEqual(listing(self.out), before)

    def test_bad_names_are_refused(self) -> None:
        for name in (".incoming-x", "generator-abc.d", "../x", f"generator-{COMMIT}.d/x", f"generator-{COMMIT}.d.r0"):
            with self.subTest(name=name):
                self.assertEqual(self.publish(name=name).returncode, 1)
        self.assertEqual(self.publish(name=f"generator-{COMMIT}.d.r2").returncode, 0)

    def test_post_rename_fsync_failure_exits_5_keeps_a_complete_name_and_refuses_a_rerun(self) -> None:
        r = self.publish(fault="fsync-out")
        self.assertEqual(r.returncode, 5, r.stderr)
        self.assertIn(f"published, durability uncertain: {NAME}", r.stderr)
        final = self.out / NAME
        self.assertTrue(final.is_dir())
        v = subprocess.run(["bash", str(VERIFY), str(final)], capture_output=True, text=True)
        self.assertEqual(v.returncode, 0, v.stderr)
        snapshot = listing(final)
        again = self.publish()
        self.assertEqual(again.returncode, 1)
        self.assertIn("already exists", again.stderr)
        self.assertEqual(listing(final), snapshot)

    def test_a_stage_with_a_link_is_refused(self) -> None:
        os.symlink("/etc/passwd", self.stage / "gen" / "link")
        before = listing(self.out)
        self.assertEqual(self.publish().returncode, 1)
        self.assertEqual(listing(self.out), before)


class VerifyPublished(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = Path(tempfile.mkdtemp())
        stage = self.tmp / "stage"
        stage.mkdir()
        make_generator_stage(stage)
        self.out = self.tmp / "out"
        self.out.mkdir()
        r = run_helper("publish", "--stage", str(stage), "--out", str(self.out), "--name", NAME)
        assert r.returncode == 0, r.stderr
        self.final = self.out / NAME

    def tearDown(self) -> None:
        make_writable(self.tmp)
        shutil.rmtree(self.tmp)

    def verify(self) -> subprocess.CompletedProcess:
        return subprocess.run(["bash", str(VERIFY), str(self.final)], capture_output=True, text=True)

    def test_complete(self) -> None:
        self.assertEqual(self.verify().returncode, 0)

    def test_altered_file(self) -> None:
        make_writable(self.final)
        (self.final / "gen" / "sub" / "x.json").write_text("{\"x\":1}\n")
        r = self.verify()
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("gen/sub/x.json", r.stderr)

    def test_missing_file(self) -> None:
        make_writable(self.final)
        (self.final / "BUILD_ENV").unlink()
        self.assertNotEqual(self.verify().returncode, 0)

    def test_extra_file(self) -> None:
        make_writable(self.final)
        (self.final / "gen" / "extra").write_text("x\n")
        self.assertNotEqual(self.verify().returncode, 0)

    def test_absent_name(self) -> None:
        make_writable(self.final)
        shutil.rmtree(self.final)
        r = self.verify()
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("absent", r.stderr)

    def test_image_folder(self) -> None:
        stage = self.tmp / "img"
        stage.mkdir()
        (stage / "logs").mkdir()
        tar = stage / "mudmaps-0123456789ab-g0.9.108.tar.zst"
        tar.write_bytes(os.urandom(1000))
        (stage / "SHA256SUMS").write_text(f"{hashlib.sha256(tar.read_bytes()).hexdigest()}  {tar.name}\n")
        (stage / "IMAGE_ID").write_text("sha256:" + "a" * 64 + "\n")
        (stage / "COMMIT").write_text(COMMIT + "\n")
        (stage / "TABLES_IDENTITY").write_text("1/v2\n")
        (stage / "BUILD_ENV").write_text("sdk 10.0.115\n")
        (stage / "logs" / "docker-build.log").write_text("ok\n")
        r = run_helper("publish", "--stage", str(stage), "--out", str(self.out), "--name", "0123456789ab-g0.9.108")
        self.assertEqual(r.returncode, 0, r.stderr)
        final = self.out / "0123456789ab-g0.9.108"
        v = subprocess.run(["bash", str(VERIFY), str(final)], capture_output=True, text=True)
        self.assertEqual(v.returncode, 0, v.stderr)
        make_writable(final)
        tar2 = final / tar.name
        tar2.write_bytes(b"x")
        self.assertNotEqual(subprocess.run(["bash", str(VERIFY), str(final)], capture_output=True).returncode, 0)


if __name__ == "__main__":
    unittest.main()
