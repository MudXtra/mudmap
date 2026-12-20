#!/usr/bin/env python3
"""The ADVISORY import detector and the executed command-line check (DESIGN-r2 §15.2 as amended by §16.3, §16.4, §17.3).

Run by tools/build-entry.sh with `python3 -I`, inside the verified export, after the build phase and before anything is
published. For every binlog the build recorded (one locked restore and one --no-restore publish per top project), it
replays the binlog to a diagnostic text log and reads:

  * the executed MSBuild command line ("Command line arguments = ...") and the MSBuild that ran it: the argument list
    must equal, as a multiset, the exact list the recorded SDK produces for the mode script's arguments (no duplicate,
    no extra or conflicting argument, every path exactly the entry's own); each passing list is appended to
    <scratch>/build/executed-commands.txt, which build-entry.sh keeps with the published artifact;
  * every `Importing project "<X>" into project "<Y>" at (l,c).` record. <X> must be normalised, have no link on its
    path, and lie under one of the allowed roots:
      1. the export, and be named in NAMED_EXPORT_IMPORTS;
      2. the recorded SDK: <dotnet root>/sdk/<version>/, <dotnet root>/packs/ or <dotnet root>/sdk-manifests/;
      3. the scratch NUGET_PACKAGES, under <id>/<version>/build*/ for an id and version a committed lock file names;
      4. the scratch obj (<scratch>/build/artifacts/<top project>/obj/<project>/), only the SDK-generated <project>.csproj.nuget.g.props/.targets
         and <project>.csproj.EntityFrameworkCore.targets, for an expected project.
    <Y> must be an expected project file of this build or an allowed import. The set of export projects with import
    records must equal the committed expected-project list (tools/build/expected-projects.txt).
  * fail-closed: a replay error, no import record, an expected project with no record, a line that looks like an import
    record but does not parse, an unexpected or missing project.

This is a detector, not a guarantee: it makes no claim that MSBuild logs every input. The guarantee rests on the
verified export (tools/build-entry.sh); see the trust-assumption sentence in tools/tablegen/README.md.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
from dataclasses import dataclass, field
from pathlib import Path

# The reviewed list of export files a project may import (MudMaps.City and MudMaps.Stars import the shared CSS stamp).
NAMED_EXPORT_IMPORTS: frozenset[str] = frozenset({"src/MudMaps.Shared/StampSharedCss.targets"})
OBJ_SUFFIXES = (".csproj.nuget.g.props", ".csproj.nuget.g.targets", ".csproj.EntityFrameworkCore.targets")
PREFIX = r'^\s*(?:\d\d:\d\d:\d\d\.\d{3}\s+)?(?:\d+>)?'
IMPORT = re.compile(PREFIX + r'Importing project "([^"]+)" into project "([^"]+)" at \((\d+),(\d+)\)\.$')
IMPORT_LIKE = re.compile(r'Importing project\b')
NOT_IMPORTED = re.compile(PREFIX + r'Project "[^"]*" was not imported by "[^"]*" at \(\d+,\d+\), due to ')
CMDLINE = re.compile(r'^\s*Command line arguments = "(.*)"$')
PROCESS = re.compile(r'^\s*Process = "(.*)"$')
MSBUILD_EXE = re.compile(r'^\s*MSBuild executable path = "(.*)"$')
NUGET_BUILD_DIRS = ("build", "buildTransitive", "buildMultiTargeting")

# What each top project is published as: (runtime identifier or None, self-contained).
PUBLISH_SHAPE = {
    "MudMaps.TableGen": ("linux-x64", True),
    "MudMaps.Server": ("linux-x64", True),
    "MudMaps.City": (None, False),
    "MudMaps.Stars": (None, False),
}


@dataclass
class Ctx:
    export: str
    scratch: str
    dotnet_root: str
    sdk: str
    locked: set[tuple[str, str]]
    expected: dict[str, list[str]]  # top project -> evaluated projects
    errors: list[str] = field(default_factory=list)

    def artifacts(self, top: str) -> str:
        return f"{self.scratch}/build/artifacts/{top}"

    def project_file(self, name: str) -> str:
        return f"{self.export}/src/{name}/{name}.csproj"


def under(path: str, root: str) -> str | None:
    root = root.rstrip("/") + "/"
    return path[len(root):] if path.startswith(root) else None


def classify(ctx: Ctx, x: str, top: str) -> str | None:
    projects = ctx.expected[top]
    """Returns None when the import path is allowed, else the reason."""
    if not os.path.isabs(x) or os.path.normpath(x) != x:
        return "not a normalised absolute path"
    if os.path.realpath(x) != x:
        return "a link on its path"
    rel = under(x, ctx.export)
    if rel is not None:
        return None if rel in NAMED_EXPORT_IMPORTS else "an export file that is not named"
    for root in (f"{ctx.dotnet_root}/sdk/{ctx.sdk}", f"{ctx.dotnet_root}/packs", f"{ctx.dotnet_root}/sdk-manifests"):
        if under(x, root) is not None:
            return None
    rel = under(x, f"{ctx.scratch}/nuget")
    if rel is not None:
        parts = rel.split("/")
        if len(parts) < 4 or parts[2] not in NUGET_BUILD_DIRS:
            return "a package file outside build*/"
        if (parts[0], parts[1].lower()) not in ctx.locked:
            return f"package {parts[0]} {parts[1]} is not in a committed lock file"
        return None
    rel = under(x, f"{ctx.artifacts(top)}/obj")
    if rel is not None:
        parts = rel.split("/")
        if len(parts) == 2 and parts[0] in projects and parts[1] in {parts[0] + s for s in OBJ_SUFFIXES}:
            return None
        return "a generated obj file that is not one of the SDK's fixed names"
    return "outside every allowed root"


def expected_cmdline(ctx: Ctx, kind: str, top: str) -> list[str]:
    """The exact MSBuild argument list the recorded SDK's `dotnet restore`/`dotnet publish` produces for the mode script's
    arguments (security review of 6e009bb, should 3). Every path in it is built from the entry's own scratch and export
    and is compared as a string, so a traversal or a second spelling of a path does not match."""
    rid, sc = PUBLISH_SHAPE[top]
    s = ctx.scratch
    out = [f"{ctx.dotnet_root}/sdk/{ctx.sdk}/MSBuild.dll", "-maxcpucount", "--verbosity:m", "-tlp:default=auto",
           "--property:Configuration=Release", "--property:ImportDirectoryBuildProps=false",
           "--property:ImportDirectoryBuildTargets=false", "--property:ImportDirectoryPackagesProps=false",
           "--property:NuGetInteractive=false", f"--property:ArtifactsPath={ctx.artifacts(top)}", "--verbosity:q",
           f"src/{top}/{top}.csproj", f"-bl:{s}/logs/{kind}-{top}.binlog", "-nologo"]
    if sc:
        out.append("--property:SelfContained=true")
    if kind == "restore":
        out += [f"--property:RestoreConfigFile={ctx.export}/nuget.config", "--property:RestoreLockedMode=true", "--target:Restore"]
        if rid:
            out.append(f"--property:RuntimeIdentifiers={rid}")
    else:
        out += [f"--property:PublishDir={s}/build/{top}", "--property:_CommandLineDefinedOutputPath=true",
                "--property:_IsPublishing=true", "--property:DOTNET_CLI_DISABLE_PUBLISH_AND_PACK_RELEASE=true",
                "--target:Publish", "-restore:false", "-m:1"]
        if sc:
            out.append("--property:_CommandLineDefinedSelfContained=true")
        if rid:
            out += [f"--property:RuntimeIdentifier={rid}", "--property:_CommandLineDefinedRuntimeIdentifier=true"]
    return out


def check_cmdline(ctx: Ctx, kind: str, top: str, cmd: str) -> list[str]:
    """Exact check: the executed argument list must equal the expected one as a multiset. A duplicate, an extra (for
    example a conflicting second --property:Configuration) or a missing argument fails; order is the SDK's and not
    checked. The tokens are split on single spaces; an empty token (a doubled space) is itself a mismatch."""
    from collections import Counter
    tokens = cmd.split(" ")
    want = expected_cmdline(ctx, kind, top)
    errs = []
    if not tokens or tokens[0] != want[0]:
        errs.append(f"command line does not start with the recorded SDK's MSBuild ({want[0]})")
    for path in (ctx.scratch, ctx.export, ctx.dotnet_root):
        if os.path.normpath(path) != path or not os.path.isabs(path):
            errs.append(f"entry path {path!r} is not a normalised absolute path")
    have, need = Counter(tokens), Counter(want)
    for t, n in sorted((have - need).items()):
        errs.append(f"{kind} command line carries unexpected {t!r}" + (f" x{n}" if n > 1 else ""))
    for t, n in sorted((need - have).items()):
        errs.append(f"{kind} command line lacks {t!r}" + (f" x{n}" if n > 1 else ""))
    return errs


def check_replay(ctx: Ctx, kind: str, top: str, text: str) -> list[str]:
    errs: list[str] = []
    projects = ctx.expected[top]
    project_files = {ctx.project_file(p): p for p in projects}
    allowed_seen: set[str] = set()
    records = 0
    with_records: set[str] = set()
    cmds, procs, exes = [], [], []
    for line in text.splitlines():
        m = CMDLINE.match(line)
        if m:
            cmds.append(m[1])
            continue
        m = PROCESS.match(line)
        if m:
            procs.append(m[1])
            continue
        m = MSBUILD_EXE.match(line)
        if m:
            exes.append(m[1])
            continue
        if NOT_IMPORTED.match(line):
            continue
        if not IMPORT_LIKE.search(line):
            continue
        m = IMPORT.match(line)
        if not m:
            errs.append(f"unrecognised import-like line: {line.strip()[:200]}")
            continue
        x, y = m[1], m[2]
        records += 1
        reason = classify(ctx, x, top)
        if reason:
            errs.append(f"import {x} ({reason}) into {y}")
        else:
            allowed_seen.add(x)
        if y in project_files:
            with_records.add(y)
        elif under(y, ctx.export) is not None:
            errs.append(f"unexpected project {y}")
        elif y not in allowed_seen and classify(ctx, y, top):
            errs.append(f"import into a file that is not an allowed import: {y}")
    if records == 0:
        errs.append("no import record in the replay")
    for f in sorted(set(project_files) - with_records):
        errs.append(f"expected project {f} has no import record")
    if len(cmds) != 1:
        errs.append(f"expected one command line in the replay, found {len(cmds)}")
    else:
        errs += check_cmdline(ctx, kind, top, cmds[0])
    if procs != [f"{ctx.dotnet_root}/dotnet"]:
        errs.append(f"the build process was {procs}, not {ctx.dotnet_root}/dotnet")
    if exes != [f"{ctx.dotnet_root}/sdk/{ctx.sdk}/MSBuild.dll"]:
        errs.append(f"MSBuild ran from {exes}, not the recorded SDK {ctx.sdk}")
    return errs


def locked_packages(export: str) -> set[tuple[str, str]]:
    locked = set()
    for lock in sorted(Path(export, "src").glob("*/packages.lock.json")):
        data = json.loads(lock.read_text(encoding="utf-8"))
        for deps in data.get("dependencies", {}).values():
            for pkg, info in deps.items():
                if info.get("type") == "Project":
                    continue
                resolved = info.get("resolved")
                if not isinstance(resolved, str) or not info.get("contentHash"):
                    raise ValueError(f"{lock}: {pkg} has no resolved version or content hash")
                locked.add((pkg.lower(), resolved.lower()))
    return locked


def expected_projects(export: str, mode: str) -> dict[str, list[str]]:
    out: dict[str, list[str]] = {}
    for line in Path(export, "tools/build/expected-projects.txt").read_text(encoding="utf-8").splitlines():
        if not line.strip() or line.startswith("#"):
            continue
        m = re.fullmatch(r"(publish-generator|build-image) (MudMaps\.[A-Za-z]+): ((?:MudMaps\.[A-Za-z]+ ?)+)", line)
        if not m:
            raise ValueError(f"malformed expected-projects line: {line!r}")
        if m[1] == mode:
            out[m[2]] = m[3].split()
    return out


def replay(ctx: Ctx, binlog: str, log: str) -> str:
    if not os.path.isfile(binlog) or os.path.getsize(binlog) == 0:
        raise RuntimeError(f"empty or missing binlog {binlog}")
    r = subprocess.run([f"{ctx.dotnet_root}/dotnet", "msbuild", binlog, "-noconlog", f"-flp:logfile={log};verbosity=diagnostic"],
                       cwd=ctx.export, capture_output=True, text=True)
    if r.returncode != 0:
        raise RuntimeError(f"replay of {binlog} failed ({r.returncode}): {(r.stdout + r.stderr)[-2000:]}")
    return Path(log).read_text(encoding="utf-8", errors="strict")


def main() -> int:
    p = argparse.ArgumentParser()
    for a in ("--export", "--scratch", "--dotnet-root", "--sdk-version", "--mode", "--binlogs"):
        p.add_argument(a, required=True)
    a = p.parse_args()
    try:
        ctx = Ctx(a.export, a.scratch, a.dotnet_root, a.sdk_version, locked_packages(a.export), expected_projects(a.export, a.mode))
        seen = set()
        failed = False
        for n, line in enumerate(Path(a.binlogs).read_text(encoding="utf-8").splitlines()):
            kind, top, binlog = line.split(" ")
            if kind not in ("restore", "publish") or top not in ctx.expected:
                raise ValueError(f"unexpected binlog record {line!r}")
            if (kind, top) in seen:
                raise ValueError(f"second binlog record for {kind} {top}")
            if binlog != f"{ctx.scratch}/logs/{kind}-{top}.binlog":
                raise ValueError(f"binlog record {line!r} is not the scratch's own {kind}-{top}.binlog")
            seen.add((kind, top))
            text = replay(ctx, binlog, f"{ctx.scratch}/logs/{n:02d}-{kind}-{top}.replay.log")
            errs = check_replay(ctx, kind, top, text)
            for e in errs:
                print(f"imports-check: {kind} {top}: {e}", file=sys.stderr)
            failed |= bool(errs)
            if not errs:
                print(f"imports-check: {kind} {top}: passed")
                cmd = next(m[1] for m in map(CMDLINE.match, text.splitlines()) if m)
                with open(f"{ctx.scratch}/build/executed-commands.txt", "a", encoding="utf-8") as f:
                    f.write(f"{kind} {top} {binlog}\n  {cmd}\n")
        missing = {(k, t) for t in ctx.expected for k in ("restore", "publish")} - seen
        if missing:
            print(f"imports-check: no binlog for {sorted(missing)}", file=sys.stderr)
            failed = True
        return 1 if failed else 0
    except (OSError, ValueError, RuntimeError, UnicodeDecodeError) as e:
        print(f"imports-check: error: {e}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
