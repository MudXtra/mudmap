#!/usr/bin/env python3
"""Validate the reviewed table-format pin and its covered source tree."""
from __future__ import annotations
import argparse
import hashlib
from pathlib import Path
import re
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]
PIN = ROOT / "src/MudMaps.Tables/table-version.txt"
VERSION = re.compile(r"^version ([1-9][0-9]*) code ([0-9a-f]{64})$")
SAME = re.compile(r"^same-format ([1-9][0-9]*) code ([0-9a-f]{64}) (.+)$")
WARNING_PATHS = {
    "TableFile.cs", "TableFileIo.cs", "ComponentModel.cs", "ReleaseModel.cs", "ComponentSnapshot.cs",
    "Certainty.cs", "TableText.cs", "UpstreamText.cs", "ComponentManifest.cs", "external-bases.json",
    "TableBuilder.cs", "ComponentTableService.cs", "CSharpReader.cs", "RazorReader.cs", "RazorMarkup.cs",
    "DocText.cs", "FrameworkCondition.cs", "NuGetMap.cs", "NuGetReader.cs", "SemVersion.cs",
    "ProjectFacts.cs", "ArchiveFetcher.cs", "BraceScanner.cs",
}
# The lock files are table-meaning too (DESIGN-r2 §2.7; cross-review of 6e009bb, bug 2).
WARNING_FULL_PATHS = {"src/MudMaps.Tables/packages.lock.json", "src/MudMaps.TableGen/packages.lock.json"}
PIN_REL = "src/MudMaps.Tables/table-version.txt"
COVERED_DIRS = ("src/MudMaps.Tables", "src/MudMaps.TableGen")
COVERED_FILES = ("nuget.config",)
OUTSIDE_BUILD_FILES = {"Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json"}

def fail(message: str) -> None:
    print(f"table-version: error: {message}", file=sys.stderr)
    raise SystemExit(1)

def table_meaning(rel: str) -> bool:
    """A covered path whose change a same-format record must not carry (DESIGN-r2 §2.7)."""
    name = rel.rsplit("/", 1)[-1]
    return rel in WARNING_FULL_PATHS or (rel.startswith(tuple(d + "/" for d in COVERED_DIRS))
                                         and (name in WARNING_PATHS or (name.startswith("NuGet") and name.endswith(".cs"))))

def parse_pin() -> tuple[int, str]:
    try:
        text = PIN.read_text(encoding="utf-8")
    except OSError as exc:
        fail(f"cannot read pin: {exc}")
    return parse_records(text)[-1][:2]

def parse_records(text: str) -> list[tuple[int, str, str]]:
    """Every record as (N, code, line); fails on any rule of DESIGN-r2 §2.1."""
    lines = text.splitlines()
    history: list[tuple[int, str, str]] = []
    current: int | None = None
    for number, line in enumerate(lines, 1):
        if not line.strip() or line.startswith("#"):
            continue
        match = VERSION.fullmatch(line)
        if match:
            n, digest = int(match[1]), match[2]
            if current is not None and n != current + 1:
                fail(f"line {number}: version must increase by exactly one")
            current = n
            history.append((n, digest, line))
            continue
        match = SAME.fullmatch(line)
        if match:
            n, digest = int(match[1]), match[2]
            if current is None or n != current:
                fail(f"line {number}: same-format must name the version in force")
            if not match[3].strip() or any(ch in match[3] for ch in "\r\n"):
                fail(f"line {number}: same-format reason must be a non-empty single line")
            history.append((n, digest, line))
            continue
        fail(f"line {number}: malformed pin record")
    if not history:
        fail("pin has no records")
    return history

def covered_files() -> list[Path]:
    paths: list[Path] = []
    for project in (ROOT / "src/MudMaps.Tables", ROOT / "src/MudMaps.TableGen"):
        for path in project.rglob("*"):
            if not path.is_file() or path.is_symlink():
                if path.is_symlink():
                    fail(f"link in covered tree: {path.relative_to(ROOT)}")
                continue
            rel = path.relative_to(project)
            if rel.parts[0] in {"bin", "obj"}:
                continue
            if path == PIN:
                continue
            paths.append(path)
    paths.extend((ROOT / "src/MudMaps.Tables/packages.lock.json", ROOT / "src/MudMaps.TableGen/packages.lock.json", ROOT / "nuget.config"))
    return sorted(set(paths), key=lambda p: p.relative_to(ROOT).as_posix())

def source_hash() -> str:
    entries = []
    for path in covered_files():
        rel = path.relative_to(ROOT).as_posix()
        digest = hashlib.sha256(path.read_bytes()).hexdigest()
        entries.append(f"{rel}\t{digest}\n")
    return hashlib.sha256("".join(entries).encode("utf-8")).hexdigest()

def check_outside_build_files() -> None:
    unexpected = [name for name in OUTSIDE_BUILD_FILES if (ROOT / name).exists()]
    if unexpected:
        fail(f"unnamed repository build file(s): {', '.join(sorted(unexpected))}")

def check_git(dev: bool) -> None:
    if dev:
        return
    check_outside_build_files()
    try:
        result = subprocess.run(["git", "status", "--porcelain", "--untracked-files=all", "--", "src/MudMaps.Tables", "src/MudMaps.TableGen"], cwd=ROOT, text=True, capture_output=True, check=True)
    except (OSError, subprocess.CalledProcessError) as exc:
        fail(f"git status failed: {exc}")
    if result.stdout:
        fail("covered tree has modifications or untracked files (use --dev only for tests)")

def git(repo: Path, *args: str, check: bool = True) -> subprocess.CompletedProcess[bytes]:
    """git with no inherited configuration, attributes, replacement objects or GIT_* (as tools/build-entry.sh's G)."""
    env = {"PATH": "/usr/bin:/bin", "HOME": "/nonexistent", "LC_ALL": "C", "GIT_CONFIG_NOSYSTEM": "1",
           "GIT_CONFIG_GLOBAL": "/dev/null", "GIT_ATTR_NOSYSTEM": "1", "GIT_NO_REPLACE_OBJECTS": "1"}
    try:
        r = subprocess.run(["git", "--no-replace-objects", "-C", str(repo), *args], env=env, capture_output=True)
    except OSError as exc:
        fail(f"git failed: {exc}")
    if check and r.returncode != 0:
        fail(f"git {args[0]} failed: {r.stderr.decode('utf-8', 'replace').strip()[:300]}")
    return r

def pin_at(repo: Path, commit: str) -> str | None:
    r = git(repo, "cat-file", "blob", f"{commit}:{PIN_REL}", check=False)
    return r.stdout.decode("utf-8") if r.returncode == 0 else None

def committed_hash(repo: Path, commit: str) -> str:
    """source_hash() over the commit's blobs (no worktree): the covered set as committed."""
    out = git(repo, "ls-tree", "-r", "-z", "--full-tree", commit, "--", *COVERED_DIRS, *COVERED_FILES).stdout
    entries = []
    for rec in out.split(b"\0"):
        if not rec:
            continue
        meta, path = rec.decode("utf-8").split("\t", 1)
        mode, kind, oid = meta.split(" ")
        if kind != "blob" or mode not in ("100644", "100755"):
            fail(f"covered tree entry {path} is a {kind} {mode} at {commit}")
        if path == PIN_REL:
            continue
        parts = path.split("/")
        if path.startswith(tuple(d + "/" for d in COVERED_DIRS)) and parts[2] in {"bin", "obj"}:
            continue
        entries.append((path, hashlib.sha256(git(repo, "cat-file", "blob", oid).stdout).hexdigest()))
    return hashlib.sha256("".join(f"{p}\t{d}\n" for p, d in sorted(entries)).encode("utf-8")).hexdigest()

def review(repo: Path, commit: str) -> None:
    """DESIGN-r2 §2.7 for a COMMITTED candidate (cross-review of 6e009bb, bug 2).

    Base: on the first-parent line, the earlier commit that changed the pin before the commit that last changed it, that
    is where the previous record took effect. Every covered change from there to the candidate belongs to the new
    record(s), so all of them are listed, whichever commit made them. When the latest record is same-format, a listed
    table-meaning path is a warning. A pin that is not an append of the base's is a warning (the reviewer refuses it).
    Reads git objects only; the worktree is never consulted."""
    commit = git(repo, "rev-parse", "--verify", f"{commit}^{{commit}}").stdout.decode().strip()
    text = pin_at(repo, commit)
    if text is None:
        fail(f"no {PIN_REL} at {commit}")
    records = parse_records(text)
    actual = committed_hash(repo, commit)
    if actual != records[-1][1]:
        fail(f"stale code pin at {commit[:12]}: recorded {records[-1][1]}, actual {actual}")
    changes = git(repo, "log", "--first-parent", "--format=%H", commit, "--", PIN_REL).stdout.decode().split()
    base = changes[1] if len(changes) > 1 else None
    if base is None or pin_at(repo, base) is None:
        print(f"table-version: review {commit[:12]}: first pin record on this history; no earlier record to compare")
        return
    base_records = parse_records(pin_at(repo, base) or "")
    print(f"table-version: review {commit[:12]} against {base[:12]}, where the previous record took effect")
    if [r[2] for r in records[:len(base_records)]] != [r[2] for r in base_records] or len(records) <= len(base_records):
        print(f"table-version: warning: pin history is not an append over {base[:12]}: a record was removed or changed "
              "(refused in review, DESIGN-r2 §2.7)", file=sys.stderr)
    changed = git(repo, "diff", "--no-renames", "--name-only", "-z", base, commit, "--", *COVERED_DIRS, *COVERED_FILES).stdout
    paths = sorted(p for p in changed.decode("utf-8").split("\0") if p and p != PIN_REL)
    for path in paths:
        print(f"table-version: changed covered path {path}")
    if not paths:
        print("table-version: no covered path changed")
    if SAME.fullmatch(records[-1][2]):
        for path in paths:
            if table_meaning(path):
                print(f"table-version: warning: same-format claimed over table-meaning file {path}", file=sys.stderr)

def main() -> int:
    parser = argparse.ArgumentParser()
    commands = parser.add_subparsers(dest="command", required=True)
    check = commands.add_parser("check")
    check.add_argument("--dev", action="store_true")
    # --export: run by tools/build-entry.sh inside a verified export (blob ids checked, no .git); no git status there.
    check.add_argument("--export", action="store_true")
    commands.add_parser("print")
    # review: run by tools/build-entry.sh against the repository and the reviewed commit, before the export is built.
    rev = commands.add_parser("review")
    rev.add_argument("--repo", required=True)
    rev.add_argument("--commit", required=True)
    args = parser.parse_args()
    if args.command == "review":
        review(Path(args.repo), args.commit)
        return 0
    version, pinned = parse_pin()
    actual = source_hash()
    if args.command == "print":
        print(f"1/v{version}")
        return 0
    if args.export:
        if args.dev or (ROOT / ".git").exists():
            fail("--export is only for a verified export (no .git, no --dev)")
        check_outside_build_files()
    else:
        check_git(args.dev)
    if actual != pinned:
        fail(f"stale code pin: recorded {pinned}, actual {actual}")
    if args.export:
        print(f"table-version: v{version} code {actual}")
        return 0
    # Strict mode: the covered tree is clean, so HEAD is the candidate; review it as committed (bug 2). --dev skips it.
    if not args.dev:
        review(ROOT, "HEAD")
    print(f"table-version: v{version} code {actual}")
    return 0

if __name__ == "__main__":
    # Running by path, not importing this working-copy script as a module, avoids module-name shadowing.
    if __name__ != "__main__":
        fail("refusing import")
    raise SystemExit(main())
