"""Tests for tools/frozen-repos/build-frozen-root.sh. Run: python3 -I tools/frozen-repos/test_build_frozen_root.py
(no network needed: every repository is a local throwaway). The builder reads pins.txt from its own folder, so each test
copies it into a temporary folder beside its own pins.txt."""
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
BUILDER = HERE / "build-frozen-root.sh"
GIT_ENV = {
    **os.environ,
    "GIT_CONFIG_NOSYSTEM": "1",
    "GIT_CONFIG_GLOBAL": os.devnull,
    "GIT_TERMINAL_PROMPT": "0",
    "GIT_AUTHOR_NAME": "t", "GIT_AUTHOR_EMAIL": "t@example.invalid",
    "GIT_COMMITTER_NAME": "t", "GIT_COMMITTER_EMAIL": "t@example.invalid",
}


def git(*args, cwd=None):
    return subprocess.run(["git", *args], cwd=cwd, env=GIT_ENV, check=True, capture_output=True, text=True).stdout.strip()


class BuildFrozenRootTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, self.tmp, True)
        # An "upstream" with two files in two commits, so a blob-less clone has real blobs missing.
        self.upstream = self.tmp / "upstream"
        self.upstream.mkdir()
        git("init", "--quiet", "--initial-branch=main", cwd=self.upstream)
        git("config", "uploadpack.allowFilter", "true", cwd=self.upstream)
        (self.upstream / "a.txt").write_text("alpha\n")
        git("add", "a.txt", cwd=self.upstream)
        git("commit", "--quiet", "-m", "one", cwd=self.upstream)
        (self.upstream / "b.txt").write_text("beta\n")
        git("add", "b.txt", cwd=self.upstream)
        git("commit", "--quiet", "-m", "two", cwd=self.upstream)
        self.commit = git("rev-parse", "HEAD", cwd=self.upstream)
        self.tools = self.tmp / "tools"
        self.tools.mkdir()
        shutil.copy2(BUILDER, self.tools / BUILDER.name)
        (self.tools / "pins.txt").write_text(f"owner/repo {self.commit} main\n")
        self.source = self.tmp / "source"
        self.out = self.tmp / "out"

    def build(self):
        return subprocess.run(["bash", str(self.tools / BUILDER.name), str(self.out), str(self.source)],
                              env=GIT_ENV, capture_output=True, text=True)

    def test_a_full_content_source_gives_a_clean_pinned_checkout(self):
        git("clone", "--quiet", "--no-checkout", self.upstream.as_uri(), str(self.source / "owner" / "repo"))
        r = self.build()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        tree = self.out / "owner" / "repo"
        self.assertEqual(git("rev-parse", "HEAD", cwd=tree), self.commit)
        self.assertEqual(git("symbolic-ref", "--short", "HEAD", cwd=tree), "main")
        self.assertEqual(git("status", "--porcelain", cwd=tree), "")
        self.assertEqual((tree / "b.txt").read_text(), "beta\n")

    def test_a_shallow_full_content_source_at_the_pin_is_enough(self):
        src = self.source / "owner" / "repo"
        src.mkdir(parents=True)
        git("init", "--quiet", "--initial-branch=main", cwd=src)
        git("fetch", "--quiet", "--depth=1", "--no-tags", self.upstream.as_uri(), self.commit, cwd=src)
        git("update-ref", "refs/heads/main", self.commit, cwd=src)
        r = self.build()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertEqual(git("status", "--porcelain", cwd=self.out / "owner" / "repo"), "")

    def test_a_partial_blobless_source_is_refused(self):
        # What tools/refresh_repos.py leaves behind: --filter=blob:none clones. Used as SOURCE they once gave
        # 1,252 git errors, half-empty worktrees and exit 0.
        git("clone", "--quiet", "--filter=blob:none", "--no-checkout", self.upstream.as_uri(),
            str(self.source / "owner" / "repo"))
        r = self.build()
        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("partial clone", r.stderr)

    def test_a_source_with_a_missing_blob_fails_instead_of_exiting_zero(self):
        src = self.source / "owner" / "repo"
        git("clone", "--quiet", "--no-checkout", "--no-local", self.upstream.as_uri(), str(src))
        git("repack", "--quiet", "-a", "-d", cwd=src)
        # Explode the pack and drop the blob of b.txt: a source that has the commit but not all its content.
        blob = git("rev-parse", f"{self.commit}:b.txt", cwd=src)
        held = self.tmp / "held-packs"
        shutil.move(src / ".git" / "objects" / "pack", held)
        (src / ".git" / "objects" / "pack").mkdir()
        for p in held.glob("*.pack"):
            with open(p, "rb") as f:
                subprocess.run(["git", "unpack-objects", "-q"], cwd=src, env=GIT_ENV, stdin=f, check=True)
        (src / ".git" / "objects" / blob[:2] / blob[2:]).unlink()
        r = self.build()
        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("incomplete", r.stderr)


if __name__ == "__main__":
    unittest.main()
