"""Tests for tools/refresh_repos.py. Run: python3 -I tools/test_refresh_repos.py (no network needed)."""
import contextlib
import io
import os
import re
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import refresh_repos  # noqa: E402


class RefreshReposTests(unittest.TestCase):
    def test_the_repository_list_is_the_servers(self):
        text = (HERE.parent / "src" / "MudMaps.Server" / "MapsOptions.cs").read_text(encoding="utf-8")
        server = re.findall(r'new\("([^"]+/[^"]+)", "[^"]*", \d+\)', text)
        self.assertEqual(server, refresh_repos.REPOS)

    def run_main(self, *args):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            rc = refresh_repos.main(list(args))
        return rc, out.getvalue()

    def test_a_dry_run_prints_every_step_and_writes_nothing(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d) / "repos"
            rc, out = self.run_main("--root", str(root), "--graphify", "/opt/g/graphify", "--generator", "/opt/t/gen",
                                    "--lookup", str(Path(d) / "lookup"), "--dry-run")
            self.assertEqual(rc, 0, out)
            self.assertFalse(root.exists())
            self.assertFalse((Path(d) / "lookup").exists())
        self.assertEqual(out.count("would run: git clone "), len(refresh_repos.REPOS))
        self.assertIn("would run: git clone --filter=blob:none --single-branch --no-checkout "
                      "https://github.com/MudBlazor/MudBlazor.git", out)
        self.assertIn("would run: git config --local core.hooksPath /dev/null", out)
        self.assertEqual(out.count("would run: /opt/g/graphify update "), len(refresh_repos.REPOS))
        self.assertIn("would run: /opt/g/graphify merge-graphs ", out)
        self.assertIn(f"{root.resolve()}/_merged/mud/graph.json", out)
        self.assertRegex(out, r"would run: /opt/t/gen lookup --out \S+/lookup --root \S+/repos --timeout-seconds 120 --repo ")

    def test_one_repository_can_be_refreshed_alone(self):
        with tempfile.TemporaryDirectory() as d:
            rc, out = self.run_main("--root", d, "--repo", "MudBlazor/MudBlazor.Icons", "--skip-merge", "--dry-run")
        self.assertEqual(rc, 0, out)
        self.assertEqual(out.count("would run: git clone "), 1)
        self.assertNotIn("merge-graphs", out)

    def test_an_unmapped_repository_or_a_half_lookup_setting_is_refused(self):
        with tempfile.TemporaryDirectory() as d, contextlib.redirect_stderr(io.StringIO()):
            with self.assertRaises(SystemExit):
                refresh_repos.main(["--root", d, "--repo", "someone/else", "--dry-run"])
            with self.assertRaises(SystemExit):
                refresh_repos.main(["--root", d, "--generator", "/x", "--dry-run"])

    def test_a_symlinked_clone_is_refused(self):
        with tempfile.TemporaryDirectory() as d:
            (Path(d) / "MudBlazor").mkdir()
            os.symlink(d, Path(d) / "MudBlazor" / "MudBlazor.Icons")
            rc, out = self.run_main("--root", d, "--repo", "MudBlazor/MudBlazor.Icons", "--skip-merge", "--dry-run")
        self.assertEqual(rc, 1)
        self.assertIn("is a symbolic link", out)


if __name__ == "__main__":
    unittest.main()
