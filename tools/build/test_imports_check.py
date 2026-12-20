#!/usr/bin/env python3
"""Tests for the advisory import detector and the executed command-line check (DESIGN-r2 §15.2 fixtures, §16.3, §16.4,
§17.3). Run: python3 -I tools/build/test_imports_check.py

The real-binlog tests (a real locked restore and --no-restore publish of the table projects, with and without an outside
import in MudMaps.Tables) run only with MM_A2_DOTNET=1, because they need the recorded SDK and the network."""
from __future__ import annotations

import importlib.util
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
spec = importlib.util.spec_from_file_location("imports_check", HERE / "imports_check.py")
ic = importlib.util.module_from_spec(spec)
sys.modules["imports_check"] = ic
spec.loader.exec_module(ic)

D, V = "/usr/lib/dotnet", "10.0.115"

# The executed argument lists of a real entry build at 6e009bb (generator and image modes), "<S>" for the scratch.
_HEAD = f"{D}/sdk/{V}/MSBuild.dll -maxcpucount --verbosity:m -tlp:default=auto"
_IMPORTS = ("--property:ImportDirectoryBuildProps=false --property:ImportDirectoryBuildTargets=false "
            "--property:ImportDirectoryPackagesProps=false")
REAL_CMDLINES = {
    ("restore", "MudMaps.TableGen"): f"{_HEAD} --property:RestoreConfigFile=<S>/src/nuget.config --property:Configuration=Release --property:SelfContained=true {_IMPORTS} --property:RuntimeIdentifiers=linux-x64 --property:NuGetInteractive=false --property:ArtifactsPath=<S>/build/artifacts/MudMaps.TableGen --property:RestoreLockedMode=true --target:Restore --verbosity:q src/MudMaps.TableGen/MudMaps.TableGen.csproj -bl:<S>/logs/restore-MudMaps.TableGen.binlog -nologo",
    ("publish", "MudMaps.TableGen"): f"{_HEAD} --property:Configuration=Release --property:SelfContained=true {_IMPORTS} --property:PublishDir=<S>/build/MudMaps.TableGen --property:_CommandLineDefinedOutputPath=true --property:ArtifactsPath=<S>/build/artifacts/MudMaps.TableGen --property:_CommandLineDefinedSelfContained=true --property:RuntimeIdentifier=linux-x64 --property:_CommandLineDefinedRuntimeIdentifier=true --property:NuGetInteractive=false --property:_IsPublishing=true --property:DOTNET_CLI_DISABLE_PUBLISH_AND_PACK_RELEASE=true --target:Publish --verbosity:q -restore:false src/MudMaps.TableGen/MudMaps.TableGen.csproj -m:1 -bl:<S>/logs/publish-MudMaps.TableGen.binlog -nologo",
    ("restore", "MudMaps.City"): f"{_HEAD} --property:RestoreConfigFile=<S>/src/nuget.config --property:Configuration=Release {_IMPORTS} --property:NuGetInteractive=false --property:ArtifactsPath=<S>/build/artifacts/MudMaps.City --property:RestoreLockedMode=true --target:Restore --verbosity:q src/MudMaps.City/MudMaps.City.csproj -bl:<S>/logs/restore-MudMaps.City.binlog -nologo",
    ("publish", "MudMaps.City"): f"{_HEAD} --property:Configuration=Release {_IMPORTS} --property:PublishDir=<S>/build/MudMaps.City --property:_CommandLineDefinedOutputPath=true --property:ArtifactsPath=<S>/build/artifacts/MudMaps.City --property:NuGetInteractive=false --property:_IsPublishing=true --property:DOTNET_CLI_DISABLE_PUBLISH_AND_PACK_RELEASE=true --target:Publish --verbosity:q -restore:false src/MudMaps.City/MudMaps.City.csproj -m:1 -bl:<S>/logs/publish-MudMaps.City.binlog -nologo",
    ("restore", "MudMaps.Stars"): f"{_HEAD} --property:RestoreConfigFile=<S>/src/nuget.config --property:Configuration=Release {_IMPORTS} --property:NuGetInteractive=false --property:ArtifactsPath=<S>/build/artifacts/MudMaps.Stars --property:RestoreLockedMode=true --target:Restore --verbosity:q src/MudMaps.Stars/MudMaps.Stars.csproj -bl:<S>/logs/restore-MudMaps.Stars.binlog -nologo",
    ("publish", "MudMaps.Stars"): f"{_HEAD} --property:Configuration=Release {_IMPORTS} --property:PublishDir=<S>/build/MudMaps.Stars --property:_CommandLineDefinedOutputPath=true --property:ArtifactsPath=<S>/build/artifacts/MudMaps.Stars --property:NuGetInteractive=false --property:_IsPublishing=true --property:DOTNET_CLI_DISABLE_PUBLISH_AND_PACK_RELEASE=true --target:Publish --verbosity:q -restore:false src/MudMaps.Stars/MudMaps.Stars.csproj -m:1 -bl:<S>/logs/publish-MudMaps.Stars.binlog -nologo",
    ("restore", "MudMaps.Server"): f"{_HEAD} --property:RestoreConfigFile=<S>/src/nuget.config --property:Configuration=Release {_IMPORTS} --property:SelfContained=true --property:RuntimeIdentifiers=linux-x64 --property:NuGetInteractive=false --property:ArtifactsPath=<S>/build/artifacts/MudMaps.Server --property:RestoreLockedMode=true --target:Restore --verbosity:q src/MudMaps.Server/MudMaps.Server.csproj -bl:<S>/logs/restore-MudMaps.Server.binlog -nologo",
    ("publish", "MudMaps.Server"): f"{_HEAD} --property:Configuration=Release {_IMPORTS} --property:SelfContained=true --property:PublishDir=<S>/build/MudMaps.Server --property:_CommandLineDefinedOutputPath=true --property:ArtifactsPath=<S>/build/artifacts/MudMaps.Server --property:_CommandLineDefinedSelfContained=true --property:RuntimeIdentifier=linux-x64 --property:_CommandLineDefinedRuntimeIdentifier=true --property:NuGetInteractive=false --property:_IsPublishing=true --property:DOTNET_CLI_DISABLE_PUBLISH_AND_PACK_RELEASE=true --target:Publish --verbosity:q -restore:false src/MudMaps.Server/MudMaps.Server.csproj -m:1 -bl:<S>/logs/publish-MudMaps.Server.binlog -nologo",
}


class Fixture:
    def __init__(self, root: Path) -> None:
        self.export = str(root / "src")
        self.scratch = str(root)
        for p in ("MudMaps.TableGen", "MudMaps.Tables", "MudMaps.Extra"):
            os.makedirs(f"{self.export}/src/{p}", exist_ok=True)
            Path(f"{self.export}/src/{p}/{p}.csproj").write_text("<Project />")
        Path(f"{self.export}/src/MudMaps.Shared").mkdir()
        Path(f"{self.export}/src/MudMaps.Shared/StampSharedCss.targets").write_text("<Project />")
        Path(f"{self.export}/src/unnamed.targets").write_text("<Project />")
        os.makedirs(f"{self.scratch}/nuget/microsoft.extensions.options/10.0.15/buildTransitive/net8.0")
        os.symlink(f"{self.export}/src/MudMaps.Shared", f"{self.export}/src/linkdir")
        self.ctx = ic.Ctx(self.export, self.scratch, D, V,
                          {("microsoft.extensions.options", "10.0.15"), ("microsoft.codeanalysis.analyzers", "3.11.0")},
                          {"MudMaps.TableGen": ["MudMaps.TableGen", "MudMaps.Tables"]})

    def proj(self, p: str) -> str:
        return f"{self.export}/src/{p}/{p}.csproj"

    def cmdline(self, kind: str, top: str = "MudMaps.TableGen") -> str:
        # Recorded verbatim from the real SDK 10.0.115 binlogs of the 6e009bb probe builds (scratch path substituted).
        return REAL_CMDLINES[(kind, top)].replace("<S>", self.scratch)

    def replay(self, kind: str = "publish", extra: list[str] = (), drop_tables: bool = False, cmd: str | None = None,
               exe: str | None = None) -> str:
        art = f"{self.scratch}/build/artifacts/MudMaps.TableGen"
        lines = [
            "Build started 12/10/2026 05:31:44.",
            f'                   Process = "{D}/dotnet"',
            f'                   MSBuild executable path = "{exe or f"{D}/sdk/{V}/MSBuild.dll"}"',
            f'                   Command line arguments = "{cmd if cmd is not None else self.cmdline(kind)}"',
            f'05:31:44.649     0>Importing project "{D}/sdk/{V}/Sdks/Microsoft.NET.Sdk/Sdk/Sdk.props" into project "{self.proj("MudMaps.TableGen")}" at (0,0).',
            f'                   Importing project "{D}/sdk/{V}/Current/Microsoft.Common.props" into project "{D}/sdk/{V}/Sdks/Microsoft.NET.Sdk/Sdk/Sdk.props" at (1,1).',
            f'                   Importing project "{D}/sdk-manifests/10.0.100/x/WorkloadManifest.targets" into project "{D}/sdk/{V}/Current/Microsoft.Common.props" at (2,2).',
            f'                   Importing project "{art}/obj/MudMaps.TableGen/MudMaps.TableGen.csproj.nuget.g.props" into project "{D}/sdk/{V}/Current/Microsoft.Common.props" at (74,3).',
            f'                   Importing project "{self.scratch}/nuget/microsoft.extensions.options/10.0.15/buildTransitive/net8.0/Microsoft.Extensions.Options.targets" into project "{art}/obj/MudMaps.TableGen/MudMaps.TableGen.csproj.nuget.g.props" at (4,5).',
            f'                   Project "{D}/sdk/{V}/x.props" was not imported by "{D}/sdk/{V}/y.props" at (3,3), due to false condition; ...',
        ]
        if not drop_tables:
            lines.append(f'     0>Importing project "{D}/sdk/{V}/Sdks/Microsoft.NET.Sdk/Sdk/Sdk.props" into project "{self.proj("MudMaps.Tables")}" at (0,0).')
        return "\n".join(lines + list(extra)) + "\n"

    def errors(self, text: str, kind: str = "publish") -> list[str]:
        return ic.check_replay(self.ctx, kind, "MudMaps.TableGen", text)


class Detector(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = Path(tempfile.mkdtemp())
        self.f = Fixture(self.tmp)

    def tearDown(self) -> None:
        shutil.rmtree(self.tmp)

    def imp(self, x: str, y: str | None = None) -> str:
        return f'                   Importing project "{x}" into project "{y or self.f.proj("MudMaps.Tables")}" at (9,9).'

    def assertFails(self, text: str, needle: str, kind: str = "publish") -> None:
        errs = self.f.errors(text, kind)
        self.assertTrue(any(needle in e for e in errs), errs)

    def test_today_shape_passes(self) -> None:
        self.assertEqual(self.f.errors(self.f.replay()), [])
        self.assertEqual(self.f.errors(self.f.replay("restore"), "restore"), [])

    def test_named_export_import_passes(self) -> None:
        self.assertEqual(self.f.errors(self.f.replay(extra=[self.imp(f"{self.f.export}/src/MudMaps.Shared/StampSharedCss.targets")])), [])

    def test_outside_import_in_tables(self) -> None:
        self.assertFails(self.f.replay(extra=[self.imp(f"{self.tmp}/outside.targets")]), "outside every allowed root")

    def test_unnamed_export_file(self) -> None:
        self.assertFails(self.f.replay(extra=[self.imp(f"{self.f.export}/src/unnamed.targets")]), "not named")

    def test_import_through_a_link(self) -> None:
        self.assertFails(self.f.replay(extra=[self.imp(f"{self.f.export}/src/linkdir/StampSharedCss.targets")]), "a link on its path")

    def test_unnormalised_path(self) -> None:
        self.assertFails(self.f.replay(extra=[self.imp(f"{D}/sdk/{V}/../9.0.100/Sdk.props")]), "not a normalised")

    def test_unlocked_package(self) -> None:
        self.assertFails(self.f.replay(extra=[self.imp(f"{self.f.scratch}/nuget/evil.package/1.0.0/build/evil.targets")]), "not in a committed lock file")
        self.assertFails(self.f.replay(extra=[self.imp(f"{self.f.scratch}/nuget/microsoft.extensions.options/10.0.16/build/x.targets")]), "not in a committed lock file")

    def test_package_file_outside_build_dirs(self) -> None:
        self.assertFails(self.f.replay(extra=[self.imp(f"{self.f.scratch}/nuget/microsoft.extensions.options/10.0.15/lib/x.targets")]), "outside build*/")

    def test_unexpected_generated_obj_file(self) -> None:
        art = f"{self.f.scratch}/build/artifacts/MudMaps.TableGen"
        self.assertFails(self.f.replay(extra=[self.imp(f"{art}/obj/MudMaps.TableGen/evil.g.targets")]), "fixed names")

    def test_another_sdk(self) -> None:
        self.assertFails(self.f.replay(extra=[self.imp(f"{D}/sdk/10.0.200/Sdks/x.props")]), "outside every allowed root")
        self.assertFails(self.f.replay(exe=f"{D}/sdk/10.0.200/MSBuild.dll"), "not the recorded SDK")

    def test_damaged_line(self) -> None:
        self.assertFails(self.f.replay(extra=['     0>Importing project "/x/y.props" into project at (1,1).']), "unrecognised import-like line")

    def test_no_records(self) -> None:
        self.assertFails("Build started.\n", "no import record")

    def test_expected_project_without_records(self) -> None:
        self.assertFails(self.f.replay(drop_tables=True), "has no import record")

    def test_unexpected_project(self) -> None:
        self.assertFails(self.f.replay(extra=[self.imp(f"{D}/sdk/{V}/Sdks/Microsoft.NET.Sdk/Sdk/Sdk.props", self.f.proj("MudMaps.Extra"))]), "unexpected project")

    def test_import_into_an_unallowed_file(self) -> None:
        self.assertFails(self.f.replay(extra=[self.imp(f"{D}/sdk/{V}/a.props", f"{self.tmp}/elsewhere.props")]), "not an allowed import")

    def test_publish_that_restores(self) -> None:
        cmd = self.f.cmdline("publish").replace(" -restore:false", " -restore")
        self.assertFails(self.f.replay(cmd=cmd), "carries unexpected '-restore'")

    def test_restore_not_locked(self) -> None:
        cmd = self.f.cmdline("restore").replace(" --property:RestoreLockedMode=true", "")
        self.assertFails(self.f.replay("restore", cmd=cmd), "lacks '--property:RestoreLockedMode=true'", "restore")

    def test_wrong_runtime_or_configuration(self) -> None:
        cmd = self.f.cmdline("publish").replace("RuntimeIdentifier=linux-x64", "RuntimeIdentifier=linux-arm64")
        self.assertFails(self.f.replay(cmd=cmd), "lacks '--property:RuntimeIdentifier=linux-x64'")
        cmd = self.f.cmdline("publish").replace("Configuration=Release", "Configuration=Debug")
        self.assertFails(self.f.replay(cmd=cmd), "lacks '--property:Configuration=Release'")

    def test_publish_output_outside_scratch(self) -> None:
        cmd = self.f.cmdline("publish").replace(f"PublishDir={self.f.scratch}/build/", "PublishDir=/srv/out/")
        self.assertFails(self.f.replay(cmd=cmd), "carries unexpected '--property:PublishDir=/srv/out/MudMaps.TableGen'")

    # security review of 6e009bb, should 3: the check is exact.
    def test_every_real_command_line_is_exact(self) -> None:
        for (kind, top), cmd in REAL_CMDLINES.items():
            with self.subTest(kind=kind, top=top):
                self.assertEqual(ic.check_cmdline(self.f.ctx, kind, top, cmd.replace("<S>", self.f.scratch)), [])

    def test_duplicate_argument(self) -> None:
        cmd = self.f.cmdline("publish").replace(" -restore:false", " -restore:false -restore:false")
        self.assertFails(self.f.replay(cmd=cmd), "carries unexpected '-restore:false'")

    def test_conflicting_property_beside_the_required_one(self) -> None:
        for extra in ("--property:Configuration=Debug", "--property:SelfContained=false", "-p:Configuration=Debug",
                      "--property:RuntimeIdentifier=linux-arm64", "--property:PublishDir=/srv/out", "-restore",
                      "--property:ImportDirectoryBuildProps=true"):
            with self.subTest(extra=extra):
                cmd = self.f.cmdline("publish").replace(" -nologo", f" {extra} -nologo")
                self.assertFails(self.f.replay(cmd=cmd), f"carries unexpected {extra!r}")

    def test_publish_dir_traversal_and_second_spelling(self) -> None:
        for alt in (f"{self.f.scratch}/build/../../srv/MudMaps.TableGen", f"{self.f.scratch}/build/./MudMaps.TableGen",
                    f"{self.f.scratch}//build/MudMaps.TableGen", f"{self.f.scratch}/build/MudMaps.TableGen/"):
            with self.subTest(alt=alt):
                cmd = self.f.cmdline("publish").replace(f"PublishDir={self.f.scratch}/build/MudMaps.TableGen", f"PublishDir={alt}")
                self.assertFails(self.f.replay(cmd=cmd), "lacks '--property:PublishDir=")

    def test_doubled_space_is_a_mismatch(self) -> None:
        cmd = self.f.cmdline("publish").replace(" -nologo", "  -nologo")
        self.assertFails(self.f.replay(cmd=cmd), "carries unexpected ''")

    def test_two_command_lines(self) -> None:
        text = self.f.replay() + f'                   Command line arguments = "{self.f.cmdline("publish")}"\n'
        self.assertFails(text, "expected one command line")


class CommittedLists(unittest.TestCase):
    def closure(self, top: str) -> list[str]:
        seen, todo = [], [top]
        while todo:
            p = todo.pop()
            if p in seen:
                continue
            seen.append(p)
            text = (REPO / "src" / p / f"{p}.csproj").read_text(encoding="utf-8-sig")
            for ref in re.findall(r'<ProjectReference\s+Include="([^"]+)"', text):
                todo.append(Path(ref.replace("\\", "/")).stem)
        return sorted(seen)

    def test_expected_projects_equal_the_project_reference_closure(self) -> None:
        for mode in ("publish-generator", "build-image"):
            for top, projects in ic.expected_projects(str(REPO), mode).items():
                with self.subTest(top=top):
                    self.assertEqual(sorted(projects), self.closure(top))
        self.assertEqual(set(ic.expected_projects(str(REPO), "build-image")), {"MudMaps.City", "MudMaps.Stars", "MudMaps.Server"})

    def test_every_published_project_has_a_lock_file_with_content_hashes(self) -> None:
        locked = ic.locked_packages(str(REPO))
        self.assertIn(("microsoft.codeanalysis.csharp", "5.0.0"), locked)
        for mode in ("publish-generator", "build-image"):
            for projects in ic.expected_projects(str(REPO), mode).values():
                for p in projects:
                    self.assertTrue((REPO / "src" / p / "packages.lock.json").is_file(), p)

    def test_every_publish_is_no_restore_after_a_locked_restore(self) -> None:
        # The grep half of §16.4; the executed arguments are checked from each binlog by check_cmdline.
        for script in ("tools/tablegen/publish.sh", "deploy/build-image.sh"):
            text = (REPO / script).read_text()
            publishes = [l for l in text.splitlines() if re.search(r"^\s*dotnet publish\b", l)]
            restores = [l for l in text.splitlines() if re.search(r"^\s*dotnet restore\b", l)]
            self.assertTrue(publishes, script)
            self.assertEqual(len(publishes), len(restores), script)
            for l in publishes:
                self.assertIn("--no-restore", l, script)
            for l in restores:
                self.assertIn("--locked-mode", l, script)
                self.assertIn("--configfile", l, script)


@unittest.skipUnless(os.environ.get("MM_A2_DOTNET") == "1", "real-binlog tests need MM_A2_DOTNET=1")
class RealBinlogs(unittest.TestCase):
    """A real locked restore and --no-restore publish of the table projects with the entry's arguments, then the detector."""

    def build(self, outside: bool, alter_lock: bool = False) -> tuple[ic.Ctx, list[str]]:
        root = Path(tempfile.mkdtemp())
        self.addCleanup(lambda: (subprocess.run(["chmod", "-R", "u+w", str(root)]), shutil.rmtree(root)))
        export = root / "src"
        for rel in ("nuget.config", "tools/build/expected-projects.txt"):
            (export / rel).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy(REPO / rel, export / rel)
        for p in ("MudMaps.Tables", "MudMaps.TableGen"):
            shutil.copytree(REPO / "src" / p, export / "src" / p, ignore=shutil.ignore_patterns("bin", "obj"))
        if outside:
            (root / "outside.props").write_text("<Project><PropertyGroup><Outside>1</Outside></PropertyGroup></Project>\n")
            csproj = export / "src/MudMaps.Tables/MudMaps.Tables.csproj"
            csproj.write_text(csproj.read_text().replace("</Project>", '  <Import Project="../../../outside.props" />\n</Project>'))
        if alter_lock:
            lock = export / "src/MudMaps.TableGen/packages.lock.json"
            text = lock.read_text()
            first = re.search(r'"contentHash": "([A-Za-z0-9+/=]+)"', text)[1]
            altered = ("A" if first[0] != "A" else "B") + first[1:]
            lock.write_text(text.replace(first, altered, 1))
        subprocess.run(["chmod", "-R", "a-w", str(export)], check=True)
        (root / "global.json").write_text(f'{{"sdk":{{"version":"{V}","rollForward":"disable"}}}}\n')
        for d in ("home", "tmp", "nuget", "logs"):
            (root / d).mkdir()
        env = {"PATH": f"{D}:/usr/bin:/bin", "HOME": f"{root}/home", "DOTNET_CLI_HOME": f"{root}/home", "NUGET_PACKAGES": f"{root}/nuget",
               "TMPDIR": f"{root}/tmp", "DOTNET_ROOT": D, "DOTNET_NOLOGO": "1", "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
               "MSBUILDDISABLENODEREUSE": "1", "DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER": "1", "UseSharedCompilation": "false", "LC_ALL": "C"}
        props = ["-p:Configuration=Release", "-r", "linux-x64", "-p:SelfContained=true", "--artifacts-path", f"{root}/build/artifacts/MudMaps.TableGen",
                 "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false", "-p:ImportDirectoryPackagesProps=false"]
        proj = "src/MudMaps.TableGen/MudMaps.TableGen.csproj"
        subprocess.run(["dotnet", "restore", proj, "--locked-mode", "--configfile", f"{export}/nuget.config", *props,
                        f"-bl:{root}/logs/restore.binlog", "-nologo", "-v", "q"], cwd=export, env=env, check=True)
        subprocess.run(["dotnet", "publish", proj, "--no-restore", *props, "--self-contained", "-o", f"{root}/build/MudMaps.TableGen", "-m:1",
                        f"-bl:{root}/logs/publish.binlog", "-nologo", "-v", "q"], cwd=export, env=env, check=True)
        ctx = ic.Ctx(str(export), str(root), D, V, ic.locked_packages(str(export)), ic.expected_projects(str(export), "publish-generator"))
        errs = []
        old = dict(os.environ)
        os.environ.clear()
        os.environ.update(env)
        try:
            for kind in ("restore", "publish"):
                text = ic.replay(ctx, f"{root}/logs/{kind}.binlog", f"{root}/logs/{kind}.replay.log")
                errs += [f"{kind}: {e}" for e in ic.check_replay(ctx, kind, "MudMaps.TableGen", text)]
        finally:
            os.environ.clear()
            os.environ.update(old)
        return ctx, errs

    def test_altered_lock_hash_fails_the_restore(self) -> None:
        # §16.4: the exact restore command line, with one lock-file contentHash altered, must fail.
        with self.assertRaises(subprocess.CalledProcessError) as cm:
            self.build(outside=False, alter_lock=True)
        self.assertIn("restore", cm.exception.cmd)

    def test_today_passes(self) -> None:
        _, errs = self.build(outside=False)
        self.assertEqual(errs, [])

    def test_outside_import_in_tables_is_detected(self) -> None:
        ctx, errs = self.build(outside=True)
        self.assertTrue(any("outside.props (outside every allowed root)" in e and "MudMaps.Tables.csproj" in e for e in errs), errs)
        self.assertTrue(any(e.startswith("restore:") for e in errs) and any(e.startswith("publish:") for e in errs), errs)


if __name__ == "__main__":
    unittest.main()
