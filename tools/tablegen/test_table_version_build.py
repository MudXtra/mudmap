"""Bug 1 (cross-review of 6e009bb): a real MSBuild of the table projects with a multi-record pin history.

The runtime identity of the built generator must be the FINAL record's version. Gated: MM_A2_DOTNET=1 (needs the SDK
and the NuGet cache). Each case copies src/MudMaps.Tables, src/MudMaps.TableGen and nuget.config into a temp folder,
writes the pin, builds the generator and runs `MudMaps.TableGen --check-identity`.
"""
from __future__ import annotations
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
DOTNET = os.environ.get("MM_DOTNET", "/usr/lib/dotnet/dotnet")
H = "a" * 64
HEADER = "# Table format history. Append records only.\n# fixture\n"


@unittest.skipUnless(os.environ.get("MM_A2_DOTNET") == "1", "set MM_A2_DOTNET=1 for the real-build tests")
class MultiRecordBuildTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.temp = tempfile.TemporaryDirectory(prefix="mm-pin-build-")
        cls.base = Path(cls.temp.name)

    @classmethod
    def tearDownClass(cls) -> None:
        cls.temp.cleanup()

    def build(self, name: str, pin: str) -> tuple[subprocess.CompletedProcess[str], Path]:
        root = self.base / name
        for project in ("MudMaps.Tables", "MudMaps.TableGen"):
            shutil.copytree(ROOT / "src" / project, root / "src" / project, ignore=shutil.ignore_patterns("bin", "obj"))
        shutil.copy2(ROOT / "nuget.config", root / "nuget.config")
        (root / "src/MudMaps.Tables/table-version.txt").write_text(HEADER + pin, encoding="utf-8")
        art = root / "artifacts"
        build = subprocess.run(
            [DOTNET, "build", "src/MudMaps.TableGen/MudMaps.TableGen.csproj", "-c", "Release", "--artifacts-path", str(art),
             "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false", "-p:UseSharedCompilation=false", "-nodeReuse:false", "-nologo", "-v", "q"],
            cwd=root, text=True, capture_output=True)
        self.assertEqual(build.returncode, 0, build.stdout[-3000:] + build.stderr[-3000:])
        dll = next(art.rglob("bin/MudMaps.TableGen/release*/MudMaps.TableGen.dll"))
        run = subprocess.run([DOTNET, str(dll), "--check-identity"], text=True, capture_output=True)
        return run, art

    def generated(self, art: Path) -> str:
        return next(art.rglob("obj/MudMaps.Tables/release*/MudMapsTableVersion.cs")).read_text(encoding="utf-8")

    def test_version_3_after_version_2_runs_as_v3(self) -> None:
        run, art = self.build("two", f"version 2 code {H}\nversion 3 code {H}\n")
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertIn("identity 1/v3\n", run.stdout)
        self.assertEqual(self.generated(art).count("MudMaps.TableVersion"), 1)

    def test_same_format_after_a_bump_keeps_the_bumped_version(self) -> None:
        run, _ = self.build("three", f"version 2 code {H}\nsame-format 2 code {H} lookup only\nversion 3 code {H}\nsame-format 3 code {H} comments; v9 code {H}\n")
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertIn("identity 1/v3\n", run.stdout)

    def test_no_record_fails_closed(self) -> None:
        run, _ = self.build("none", "")
        self.assertEqual(run.returncode, 3, run.stdout + run.stderr)
        self.assertNotIn("identity", run.stdout)


if __name__ == "__main__":
    unittest.main()
