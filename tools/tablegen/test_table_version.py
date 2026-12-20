from __future__ import annotations
import hashlib
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

SCRIPT = Path(__file__).with_name("table_version.py")

class TableVersionGuardTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        (self.root / "tools/tablegen").mkdir(parents=True)
        shutil.copy2(SCRIPT, self.root / "tools/tablegen/table_version.py")
        for relative in (
            "src/MudMaps.Tables/T.cs", "src/MudMaps.Tables/packages.lock.json",
            "src/MudMaps.TableGen/G.cs", "src/MudMaps.TableGen/packages.lock.json", "nuget.config",
        ):
            path = self.root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("fixture\n", encoding="utf-8")
        self.pin = self.root / "src/MudMaps.Tables/table-version.txt"
        self.git("init", "-q")
        self.git("config", "user.email", "guard@example.invalid")
        self.git("config", "user.name", "Guard Test")
        (self.root / "README.md").write_text("outside the covered set\n", encoding="utf-8")
        self.git("add", "-A")
        self.git("commit", "-qm", "before the pin")
        self.refresh_pin()
        self.git("add", "-A")
        self.git("commit", "-qm", "pin")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def git(self, *args: str) -> None:
        subprocess.run(["git", *args], cwd=self.root, check=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE)

    def run_guard(self, *args: str) -> subprocess.CompletedProcess[str]:
        return subprocess.run(["python3", "tools/tablegen/table_version.py", *args], cwd=self.root, text=True, capture_output=True)

    def write_pin(self, record: str) -> None:
        self.pin.write_text(
            "# append-only table version history\n# Never rewrite a record.\n" + record + " code " + "0" * 64 + "\n",
            encoding="utf-8",
        )

    def independent_hash(self) -> str:
        files = []
        for project in (self.root / "src/MudMaps.Tables", self.root / "src/MudMaps.TableGen"):
            for path in project.rglob("*"):
                if path.is_file() and path.name != "table-version.txt" and path.relative_to(project).parts[0] not in {"bin", "obj"}:
                    files.append(path)
        files.extend((self.root / "src/MudMaps.Tables/packages.lock.json", self.root / "src/MudMaps.TableGen/packages.lock.json", self.root / "nuget.config"))
        rows = []
        for path in sorted(set(files), key=lambda p: p.relative_to(self.root).as_posix()):
            rows.append(path.relative_to(self.root).as_posix() + "\t" + hashlib.sha256(path.read_bytes()).hexdigest() + "\n")
        return hashlib.sha256("".join(rows).encode()).hexdigest()

    def refresh_pin(self) -> None:
        self.pin.write_text(
            "# append-only table version history\n# Never rewrite a record.\nversion 2 code " + self.independent_hash() + "\n",
            encoding="utf-8",
        )

    def test_pin_version_and_same_format_history_validation(self) -> None:
        self.pin.write_text(
            "# history\nversion 2 code " + self.independent_hash() + "\nsame-format 2 code " + self.independent_hash() + " note\n",
            encoding="utf-8",
        )
        self.assertEqual(self.run_guard("check", "--dev").returncode, 0)
        self.pin.write_text("version 2 code " + self.independent_hash() + "\nversion 4 code " + self.independent_hash() + "\n", encoding="utf-8")
        self.assertNotEqual(self.run_guard("check", "--dev").returncode, 0)
        self.pin.write_text("version 2 code " + self.independent_hash() + "\nsame-format 3 code " + self.independent_hash() + " note\n", encoding="utf-8")
        self.assertNotEqual(self.run_guard("check", "--dev").returncode, 0)

    def test_hash_walk_includes_untracked_source_but_excludes_build_outputs_and_outside(self) -> None:
        before = self.independent_hash()
        for relative in ("src/MudMaps.Tables/bin/out.dll", "src/MudMaps.Tables/obj/generated.cs", "README.md"):
            path = self.root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("ignored\n", encoding="utf-8")
        self.assertEqual(before, self.independent_hash())
        source = self.root / "src/MudMaps.Tables/untracked.cs"
        source.write_text("compiled\n", encoding="utf-8")
        self.assertNotEqual(before, self.independent_hash())

    def test_stale_pin_and_strict_untracked_guard(self) -> None:
        self.assertEqual(self.run_guard("check").returncode, 0)
        (self.root / "src/MudMaps.Tables/stale.cs").write_text("untracked\n", encoding="utf-8")
        self.refresh_pin()
        self.assertNotEqual(self.run_guard("check").returncode, 0)
        self.assertEqual(self.run_guard("check", "--dev").returncode, 0)
        (self.root / "src/MudMaps.Tables/T.cs").write_text("edited\n", encoding="utf-8")
        self.assertNotEqual(self.run_guard("check", "--dev").returncode, 0)

    def test_export_mode_needs_no_git_but_keeps_the_hash_and_build_file_checks(self) -> None:
        # In a git checkout --export is refused; it is only for build-entry.sh's verified export (no .git).
        self.assertNotEqual(self.run_guard("check", "--export").returncode, 0)
        shutil.rmtree(self.root / ".git")
        r = self.run_guard("check", "--export")
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertRegex(r.stdout, r"^table-version: v2 code [0-9a-f]{64}\n$")
        self.assertNotEqual(self.run_guard("check", "--export", "--dev").returncode, 0)
        (self.root / "Directory.Build.props").write_text("<Project />\n", encoding="utf-8")
        self.assertNotEqual(self.run_guard("check", "--export").returncode, 0)
        (self.root / "Directory.Build.props").unlink()
        (self.root / "src/MudMaps.Tables/T.cs").write_text("edited\n", encoding="utf-8")
        self.assertIn("stale code pin", self.run_guard("check", "--export").stderr)

    # ---- cross-review of 6e009bb, bug 2: the review of a COMMITTED re-pin (DESIGN-r2 §2.7) ----
    def commit_change(self, relative: str, content: str, record: str) -> None:
        path = self.root / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8")
        with self.pin.open("a", encoding="utf-8") as f:
            f.write(f"{record.split(' ', 2)[0]} {record.split(' ', 2)[1]} code {self.independent_hash()}" + (f" {record.split(' ', 2)[2]}" if record.count(" ") >= 2 else "") + "\n")
        self.git("add", "-A")
        self.git("commit", "-qm", f"change {relative}")

    def head(self) -> str:
        return subprocess.run(["git", "rev-parse", "HEAD"], cwd=self.root, text=True, capture_output=True, check=True).stdout.strip()

    def both_forms(self) -> list[subprocess.CompletedProcess[str]]:
        # The checkout's strict check, and the build entry's form: --repo/--commit read only git objects.
        return [self.run_guard("check"), self.run_guard("review", "--repo", str(self.root), "--commit", self.head())]

    def test_committed_same_format_over_a_table_meaning_file_warns_and_lists_it(self) -> None:
        self.commit_change("src/MudMaps.Tables/TableFile.cs", "changed contract\n", "same-format 2 claimed harmless")
        for r in self.both_forms():
            self.assertEqual(r.returncode, 0, r.stderr)
            self.assertIn("table-version: changed covered path src/MudMaps.Tables/TableFile.cs\n", r.stdout)
            self.assertIn("same-format claimed over table-meaning file src/MudMaps.Tables/TableFile.cs", r.stderr)

    def test_committed_same_format_over_a_lock_file_warns(self) -> None:
        for lock in ("src/MudMaps.TableGen/packages.lock.json", "src/MudMaps.Tables/packages.lock.json"):
            with self.subTest(lock=lock):
                self.commit_change(lock, f"bumped package {lock}\n", "same-format 2 package bump")
                for r in self.both_forms():
                    self.assertEqual(r.returncode, 0, r.stderr)
                    self.assertIn(f"same-format claimed over table-meaning file {lock}", r.stderr)

    def test_committed_nuget_prefixed_file_warns(self) -> None:
        self.commit_change("src/MudMaps.TableGen/NuGetCache.cs", "new\n", "same-format 2 cache")
        for r in self.both_forms():
            self.assertIn("same-format claimed over table-meaning file src/MudMaps.TableGen/NuGetCache.cs", r.stderr)

    def test_committed_harmless_same_format_lists_without_warning(self) -> None:
        self.commit_change("src/MudMaps.TableGen/LookupBuilder.cs", "lookup only\n", "same-format 2 lookup only")
        for r in self.both_forms():
            self.assertEqual(r.returncode, 0, r.stderr)
            self.assertIn("table-version: changed covered path src/MudMaps.TableGen/LookupBuilder.cs\n", r.stdout)
            self.assertNotIn("warning", r.stderr)

    def test_changes_in_earlier_commits_since_the_previous_record_are_listed(self) -> None:
        (self.root / "src/MudMaps.Tables/TableText.cs").write_text("earlier\n", encoding="utf-8")
        self.git("add", "-A")
        self.git("commit", "-qm", "unpinned step")
        self.commit_change("src/MudMaps.TableGen/LookupShard.cs", "later\n", "same-format 2 two commits")
        for r in self.both_forms():
            self.assertIn("changed covered path src/MudMaps.Tables/TableText.cs\n", r.stdout)
            self.assertIn("changed covered path src/MudMaps.TableGen/LookupShard.cs\n", r.stdout)
            self.assertIn("same-format claimed over table-meaning file src/MudMaps.Tables/TableText.cs", r.stderr)

    def test_committed_bump_lists_without_warning(self) -> None:
        self.commit_change("src/MudMaps.Tables/TableFile.cs", "new format\n", "version 3")
        for r in self.both_forms():
            self.assertEqual(r.returncode, 0, r.stderr)
            self.assertIn("changed covered path src/MudMaps.Tables/TableFile.cs\n", r.stdout)
            self.assertNotIn("warning", r.stderr)

    def test_a_rewritten_record_is_reported(self) -> None:
        (self.root / "src/MudMaps.Tables/TableFile.cs").write_text("silently changed\n", encoding="utf-8")
        self.refresh_pin()
        self.git("add", "-A")
        self.git("commit", "-qm", "rewrite the only record")
        for r in self.both_forms():
            self.assertEqual(r.returncode, 0, r.stderr)
            self.assertIn("warning: pin history is not an append", r.stderr)
            self.assertIn("changed covered path src/MudMaps.Tables/TableFile.cs\n", r.stdout)

    def test_first_record_has_no_earlier_record(self) -> None:
        for r in self.both_forms():
            self.assertEqual(r.returncode, 0, r.stderr)
            self.assertIn("first pin record", r.stdout)

    def test_review_refuses_a_stale_commit_and_reads_no_worktree(self) -> None:
        self.commit_change("src/MudMaps.Tables/TableFile.cs", "x\n", "same-format 2 ok")
        good = self.head()
        (self.root / "src/MudMaps.Tables/TableFile.cs").write_text("dirty worktree is ignored by review\n", encoding="utf-8")
        r = self.run_guard("review", "--repo", str(self.root), "--commit", good)
        self.assertEqual(r.returncode, 0, r.stderr)
        self.git("add", "-A")
        self.git("commit", "-qm", "stale")
        r = self.run_guard("review", "--repo", str(self.root), "--commit", self.head())
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("stale code pin", r.stderr)

if __name__ == "__main__":
    unittest.main()
