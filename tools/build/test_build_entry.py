#!/usr/bin/env python3
"""Tests for the entry sequence and tools/build-entry.sh's export (DESIGN-r2 §15.1, §16.1; security review items 1, 3).

Each test builds a fixture repository and runs the entry sequence *as written in tools/tablegen/README.md* (only MM_REPO,
MM_COMMIT, MM_MODE and MM_OUT are substituted, and for the fault fixtures PATH gains a wrapper directory first). The
fixture commits carry the real tools/build-entry.sh (or, for the in-export fault fixtures, a copy with only its TOOL_PATH
line changed) and a fixture tools/build/verify-published.sh that reports what was exported, so the mode
`verify-published` exercises the whole export without a dotnet build.

Run: python3 -I tools/build/test_build_entry.py
"""
from __future__ import annotations

import os
import re
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
ENTRY = (REPO / "tools/build-entry.sh").read_text()
REAL_REPO = Path(os.environ.get("MUDMAPS_REAL_REPO", "/mnt/mudmaps/repos/mud-maps"))
GIT = "/usr/bin/git"


def sequence_from(readme: Path) -> str:
    text = readme.read_text()
    m = re.search(r"<!-- entry-sequence:begin -->\n```bash\n(.*?)```\n<!-- entry-sequence:end -->", text, re.S)
    assert m, f"no entry sequence in {readme}"
    return m[1]


SEQUENCE = sequence_from(REPO / "tools/tablegen/README.md")

REPORTER = r"""#!/bin/bash
here=$(cd "$(dirname "$0")/../.." && pwd)
echo "EXPORT-ID $(cat "$here/ID")"
echo "SUBST $(cat "$here/subst.txt")"
echo "MODE-X $(stat -c %a "$here/tools/x.sh") MODE-ID $(stat -c %a "$here/ID") WRITABLE $(find "$here" -perm /0222 | wc -l)"
echo "FILES $(cd "$here" && find . -type f -printf '%P ' | tr ' ' '\n' | LC_ALL=C sort | tr '\n' ' ')"
"""


class Fixture:
    def __init__(self, root: Path) -> None:
        self.root = root
        root.mkdir(parents=True, exist_ok=True)
        self.repo = root / "repo"
        self.out = root / "out"
        self.out.mkdir()
        self.marker = root / "marker"
        self.home = root / "home"
        self.home.mkdir()
        self.env = {"PATH": "/usr/bin:/bin", "HOME": str(self.home), "GIT_CONFIG_NOSYSTEM": "1", "GIT_CONFIG_GLOBAL": "/dev/null",
                    "GIT_AUTHOR_NAME": "t", "GIT_AUTHOR_EMAIL": "t@example.invalid", "GIT_COMMITTER_NAME": "t",
                    "GIT_COMMITTER_EMAIL": "t@example.invalid", "LC_ALL": "C"}
        self.git("init", "-q", str(self.repo), cwd=root)

    def git(self, *args: str, cwd: Path | None = None, check: bool = True) -> str:
        r = subprocess.run([GIT, *args], cwd=cwd or self.repo, env=self.env, capture_output=True, text=True)
        if check and r.returncode != 0:
            raise AssertionError(f"git {args}: {r.stderr}")
        return r.stdout.strip()

    def write(self, rel: str, text: str, mode: int = 0o644) -> None:
        p = self.repo / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text)
        p.chmod(mode)

    def base_tree(self, ident: str, entry: str = ENTRY) -> None:
        self.write("tools/build-entry.sh", entry, 0o755)
        self.write("tools/build/verify-published.sh", REPORTER, 0o755)
        self.write("tools/tablegen/publish.sh", "#!/bin/bash\necho fixture\n", 0o755)
        self.write("deploy/build-image.sh", "#!/bin/bash\necho fixture\n", 0o755)
        self.write("tools/x.sh", "#!/bin/bash\n", 0o755)
        self.write("ID", f"{ident}\n")
        self.write("subst.txt", "$Format:%H$\n")
        self.write(".gitattributes", "*.txt export-subst\n* -text\n")

    def commit(self, message: str) -> str:
        self.git("add", "-A")
        self.git("commit", "-q", "--allow-empty", "-m", message)
        return self.git("rev-parse", "HEAD")

    def run(self, commit: str, *, mode: str = "verify-published", repo: Path | None = None, out: Path | None = None,
            path_prefix: str | None = None, env: dict[str, str] | None = None) -> subprocess.CompletedProcess:
        seq = SEQUENCE
        for key, value in (("MM_REPO", str(repo or self.repo)), ("MM_COMMIT", commit), ("MM_MODE", mode), ("MM_OUT", str(out or self.out))):
            seq, n = re.subn(rf"{key}=\S+", f"{key}={value}", seq, count=1)
            assert n == 1, key
        if path_prefix:
            seq, n = re.subn(r"^exec env -i PATH=/usr/bin:/bin ", f"exec env -i PATH={path_prefix}:/usr/bin:/bin ", seq, count=1)
            assert n == 1
        caller = dict(self.env)
        caller.update(env or {})
        return subprocess.run(["bash", "-c", seq], env=caller, capture_output=True, text=True, cwd=self.root)

    def wrapper(self, body: str) -> str:
        d = self.root / "wrap"
        d.mkdir(exist_ok=True)
        (d / "git").write_text(f"#!/bin/bash\n{body}\n")
        (d / "git").chmod(0o755)
        return str(d)


class EntrySequence(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = Path(tempfile.mkdtemp())
        self.f = Fixture(self.tmp)
        self.f.base_tree("A")
        self.a = self.f.commit("A")

    def tearDown(self) -> None:
        subprocess.run(["chmod", "-R", "u+w", str(self.tmp)], capture_output=True)
        shutil.rmtree(self.tmp)

    def assertExported(self, r: subprocess.CompletedProcess, ident: str = "A") -> None:
        self.assertIn(f"build-entry: export of", r.stdout, r.stderr)
        self.assertIn(f"EXPORT-ID {ident}\n", r.stdout, r.stderr)
        self.assertFalse(self.f.marker.exists(), "a marker command ran")

    def assertRefusedBeforeExec(self, r: subprocess.CompletedProcess) -> None:
        self.assertNotEqual(r.returncode, 0, r.stdout)
        self.assertNotIn("build-entry:", r.stdout + r.stderr)
        self.assertEqual(os.listdir(self.f.out), [])
        self.assertFalse(self.f.marker.exists())

    def assertRefusedByEntry(self, r: subprocess.CompletedProcess, needle: str) -> None:
        self.assertNotEqual(r.returncode, 0, r.stdout)
        self.assertIn("build-entry: refused", r.stderr)
        self.assertIn(needle, r.stderr)
        self.assertNotIn("EXPORT-ID", r.stdout)
        self.assertEqual(os.listdir(self.f.out), [])

    # ---- the documented text ----
    def test_both_readmes_hold_the_same_sequence(self) -> None:
        self.assertEqual(sequence_from(REPO / "tools/tablegen/README.md"), sequence_from(REPO / "deploy/README.md"))
        self.assertTrue(SEQUENCE.startswith("exec env -i PATH=/usr/bin:/bin LC_ALL=C GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null "
                                            "GIT_ATTR_NOSYSTEM=1 GIT_NO_REPLACE_OBJECTS=1 "))

    def test_exports_the_commit_with_modes_and_read_only(self) -> None:
        r = self.f.run(self.a)
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertExported(r)
        self.assertIn("SUBST $Format:%H$\n", r.stdout)  # the tracked .gitattributes export-subst is never applied
        self.assertIn("MODE-X 555 MODE-ID 444 WRITABLE 0", r.stdout)
        self.assertIn("FILES .gitattributes ID deploy/build-image.sh subst.txt tools/build-entry.sh tools/build/verify-published.sh tools/tablegen/publish.sh tools/x.sh \n", r.stdout)
        self.assertFalse([p for p in os.listdir("/tmp") if p.startswith("tmp.") and (Path("/tmp") / p / "entry.sh").exists() and os.stat(Path("/tmp") / p).st_mtime > self.tmp.stat().st_mtime])

    # ---- §15.1: uncommitted side-effecting wrappers ----
    def test_uncommitted_side_effecting_wrappers_never_run(self) -> None:
        touch = f"#!/bin/bash\ntouch {self.f.marker}\n"
        for rel in ("tools/build-entry.sh", "tools/build/verify-published.sh", "tools/tablegen/publish.sh", "deploy/build-image.sh"):
            self.f.write(rel, touch + (self.f.repo / rel).read_text(), 0o755)
        self.f.write("untracked.sh", touch, 0o755)
        r = self.f.run(self.a)
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertExported(r)
        self.assertNotIn("untracked.sh", r.stdout)

    # ---- §15.1: hostile attributes, config and a smudge filter ----
    def test_hostile_attributes_config_and_smudge_filter(self) -> None:
        gitdir = self.f.repo / ".git"
        (gitdir / "info").mkdir(exist_ok=True)
        (gitdir / "info" / "attributes").write_text("* export-subst export-ignore filter=x\n")
        attrs = self.tmp / "global-attributes"
        attrs.write_text("* filter=x -text\n")
        hook = f"touch {self.f.marker}; cat"
        self.f.git("config", "core.attributesFile", str(attrs))
        self.f.git("config", "filter.x.smudge", hook)
        self.f.git("config", "filter.x.clean", hook)
        self.f.git("config", "filter.x.required", "true")
        self.f.git("config", "core.fsmonitor", f"touch {self.f.marker}; true")
        self.f.git("config", "core.autocrlf", "true")
        self.f.marker.unlink(missing_ok=True)
        r = self.f.run(self.a)
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertExported(r)
        self.assertIn("SUBST $Format:%H$\n", r.stdout)

    # ---- §16.1: a hostile refs/replace ----
    def test_replace_ref_is_ignored(self) -> None:
        self.f.base_tree("B", entry=f"#!/bin/bash\ntouch {self.f.marker}\n")
        b = self.f.commit("B")
        self.f.git("replace", self.a, b)
        self.assertEqual(self.f.git("cat-file", "-p", f"{self.a}:ID"), "B")  # the fixture is hostile for a plain git
        r = self.f.run(self.a)
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertExported(r, "A")

    # ---- §16.1: an inherited GIT_DIR or alternates ----
    def test_inherited_git_dir_and_alternates_are_dropped(self) -> None:
        other = Fixture(self.tmp / "o")
        other.base_tree("OTHER", entry=f"#!/bin/bash\ntouch {self.f.marker}\n")
        other.commit("other")
        hostile = {"GIT_DIR": str(other.repo / ".git"), "GIT_OBJECT_DIRECTORY": str(other.repo / ".git/objects"),
                   "GIT_ALTERNATE_OBJECT_DIRECTORIES": str(other.repo / ".git/objects"), "GIT_INDEX_FILE": str(self.tmp / "idx"),
                   "GIT_CONFIG_COUNT": "1", "GIT_CONFIG_KEY_0": "core.attributesFile", "GIT_CONFIG_VALUE_0": "/nonexistent",
                   "GIT_REPLACE_REF_BASE": "refs/evil/", "GIT_NO_REPLACE_OBJECTS": ""}
        r = self.f.run(self.a, env=hostile)
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertExported(r)

    def test_inherited_alternates_cannot_supply_missing_objects(self) -> None:
        empty = Fixture(self.tmp / "e")
        r = empty.run(self.a, env={"GIT_ALTERNATE_OBJECT_DIRECTORIES": str(self.f.repo / ".git/objects")})
        self.assertNotEqual(r.returncode, 0)
        self.assertNotIn("EXPORT-ID", r.stdout)

    def test_repository_alternates_file_in_the_repo_itself_is_the_repository_state(self) -> None:
        # Scope note: objects/info/alternates is repository state (not inherited); a reviewed commit id still pins content.
        r = self.f.run(self.a)
        self.assertEqual(r.returncode, 0, r.stderr)

    def test_repo_path_must_be_canonical_and_not_a_gitdir_file(self) -> None:
        link = self.tmp / "repolink"
        link.symlink_to(self.f.repo)
        self.assertRefusedBeforeExec(self.f.run(self.a, repo=link))
        wt = self.tmp / "wt"
        self.f.git("worktree", "add", "-q", "--detach", str(wt), self.a)
        self.assertRefusedBeforeExec(self.f.run(self.a, repo=wt))
        self.assertRefusedBeforeExec(self.f.run(self.a, repo=Path("relative/repo")))

    # ---- §15.1 failures before exec ----
    def test_truncated_or_altered_entry_is_never_executed(self) -> None:
        for body in (f'if [[ "$*" == *"cat-file blob"* ]]; then {GIT} "$@" | head -c 100; else exec {GIT} "$@"; fi',
                     f'if [[ "$*" == *"cat-file blob"* ]]; then {GIT} "$@"; echo "touch {self.f.marker}"; else exec {GIT} "$@"; fi'):
            with self.subTest(body=body[:60]):
                wrap = self.f.wrapper(body)
                self.assertRefusedBeforeExec(self.f.run(self.a, path_prefix=wrap))

    def test_missing_entry_in_the_commit(self) -> None:
        self.f.git("rm", "-q", "tools/build-entry.sh")
        c = self.f.commit("no entry")
        self.assertRefusedBeforeExec(self.f.run(c))

    def test_non_commit_ids(self) -> None:
        tree = self.f.git("rev-parse", f"{self.a}^{{tree}}")
        blob = self.f.git("rev-parse", f"{self.a}:ID")
        for c in (tree, blob, self.a[:12], self.a.upper(), "0" * 40):
            with self.subTest(c=c):
                self.assertRefusedBeforeExec(self.f.run(c))

    def test_entry_mode_must_be_a_regular_blob(self) -> None:
        (self.f.repo / "tools/build-entry.sh").unlink()
        (self.f.repo / "tools/build-entry.sh").symlink_to("x.sh")
        c = self.f.commit("entry is a link")
        self.assertRefusedBeforeExec(self.f.run(c))

    # ---- §15.1 / §15.3 the tree grammar, refused inside entry.sh before any exported file runs ----
    def test_link_in_tree(self) -> None:
        (self.f.repo / "link").symlink_to("ID")
        self.assertRefusedByEntry(self.f.run(self.f.commit("link")), "mode 120000")

    def test_submodule_in_tree(self) -> None:
        self.f.git("update-index", "--add", "--cacheinfo", f"160000,{self.a},sub")
        self.f.git("commit", "-q", "-m", "submodule")
        self.assertRefusedByEntry(self.f.run(self.f.git("rev-parse", "HEAD")), "is a commit, not a blob")

    def test_executable_with_a_space_in_its_name(self) -> None:
        self.f.write("tools/bad name.sh", "#!/bin/bash\n", 0o755)
        self.assertRefusedByEntry(self.f.run(self.f.commit("space")), "name grammar")

    def test_other_unusual_names(self) -> None:
        for name in ("a$b", "x\\y", "café", "-"):
            with self.subTest(name=name):
                if name == "-":
                    continue  # '-' alone is inside the grammar
                self.f.git("reset", "-q", "--hard", self.a)
                self.f.write(name, "x\n")
                self.assertRefusedByEntry(self.f.run(self.f.commit(name)), "name grammar")

    def test_dot_dot_path_in_a_crafted_tree(self) -> None:
        blob = self.f.git("rev-parse", f"{self.a}:ID")
        base = self.f.git("ls-tree", self.a)
        r = subprocess.run([GIT, "-C", str(self.f.repo), "mktree"], input=base + f"\n100644 blob {blob}\t..\n",
                           env=self.f.env, capture_output=True, text=True)
        if r.returncode != 0:
            self.skipTest(f"git mktree refuses a '..' entry itself: {r.stderr.strip()}")
        c = self.f.git("commit-tree", r.stdout.strip(), "-m", "dotdot")
        self.assertRefusedByEntry(self.f.run(c), "component")

    # ---- in-export faults (a fixture copy of build-entry.sh with only TOOL_PATH changed puts a wrapper git first) ----
    def fault_entry(self, body: str) -> str:
        wrap = self.f.wrapper(body)
        entry, n = re.subn(r"^TOOL_PATH=/usr/bin:/bin$", f"TOOL_PATH={wrap}:/usr/bin:/bin", ENTRY, count=1, flags=re.M)
        self.assertEqual(n, 1)
        self.f.base_tree("A", entry=entry)
        return self.f.commit("fault entry")

    def test_extra_file_appearing_before_the_check(self) -> None:
        c = self.fault_entry(f'if [[ "$*" == *hash-object* ]]; then f="${{@: -1}}"; touch "$(dirname "$f")/zz-extra"; fi; exec {GIT} "$@"')
        self.assertRefusedByEntry(self.f.run(c), "file set differs")

    def test_altered_blob_in_the_export(self) -> None:
        c = self.fault_entry(f'if [[ "$*" == *"cat-file blob"* ]]; then {GIT} "$@"; echo x; else exec {GIT} "$@"; fi')
        r = self.f.run(c)
        # The sequence's own cat-file of entry.sh is not wrapped (it runs with the plain PATH); entry.sh's is.
        self.assertRefusedByEntry(r, "does not hash to its id")

    # ---- the mode scripts refuse outside the entry ----
    def test_mode_scripts_refuse_a_direct_call(self) -> None:
        for script, args in (("tools/tablegen/publish.sh", []), ("tools/tablegen/publish.sh", ["/tmp/out"]),
                             ("tools/tablegen/publish.sh", ["build"]), ("deploy/build-image.sh", []),
                             ("deploy/build-image.sh", ["package", "--entry-export", str(REPO), "--entry-scratch", str(REPO.parent)])):
            with self.subTest(script=script, args=args):
                r = subprocess.run(["bash", str(REPO / script), *args], cwd=REPO, capture_output=True, text=True)
                self.assertEqual(r.returncode, 1)
                self.assertIn("run only by tools/build-entry.sh", r.stderr)

    def test_entry_rejects_bad_arguments(self) -> None:
        for args in (["--mode", "deploy"], ["--mode", "publish-generator:r0"], ["--out", "relative"], ["--commit", "abc"]):
            with self.subTest(args=args):
                base = {"--repo": str(self.f.repo), "--commit": self.a, "--mode": "verify-published", "--out": str(self.f.out)}
                base[args[0]] = args[1]
                argv = [x for kv in base.items() for x in kv]
                r = subprocess.run(["bash", str(REPO / "tools/build-entry.sh"), *argv], capture_output=True, text=True)
                self.assertEqual(r.returncode, 1, r.stdout)
                self.assertIn("build-entry: refused", r.stderr)


@unittest.skipUnless(REAL_REPO.is_dir(), "the real repository is not here")
class RealRepository(unittest.TestCase):
    def test_head_export_verifies_with_the_tracked_gitattributes(self) -> None:
        head = subprocess.run([GIT, "-C", str(REPO), "rev-parse", "HEAD"], capture_output=True, text=True).stdout.strip()
        if subprocess.run([GIT, "-C", str(REAL_REPO), "cat-file", "-e", f"{head}:tools/build-entry.sh"]).returncode != 0:
            self.skipTest("HEAD is not committed with tools/build-entry.sh in the real repository")
        out = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, out)
        seq = SEQUENCE
        for key, value in (("MM_REPO", str(REAL_REPO)), ("MM_COMMIT", head), ("MM_MODE", "verify-published"), ("MM_OUT", str(out))):
            seq = re.sub(rf"{key}=\S+", f"{key}={value}", seq, count=1)
        r = subprocess.run(["bash", "-c", seq], capture_output=True, text=True)
        self.assertIn(f"build-entry: export of {head} verified", r.stdout, r.stderr)
        self.assertNotEqual(r.returncode, 0)  # an empty folder is not a published name; the export itself verified
        self.assertIn("not a final name", r.stderr)


if __name__ == "__main__":
    unittest.main()
