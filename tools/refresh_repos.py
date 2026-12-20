#!/usr/bin/env python3
"""Refresh the data Mud Maps reads: clones of the mapped repositories, their graphify graphs, the merged graph and the
component lookup index. Every place is an argument; nothing here knows a host.

  <root>/<owner>/<repo>/              a clone, reset to its default branch (code is never run)
  <root>/<owner>/<repo>/graphify-out/ graph.json, written by `graphify update`
  <root>/_merged/mud/graph.json       every mapped graph merged (`graphify merge-graphs`)
  <lookup>/                           the component lookup index (`MudMaps.TableGen lookup`), when --generator is given

The server mounts <root> read-only as Maps:ReposRoot and the lookup folder as Maps:Lookup:IndexDirectory.

  python3 tools/refresh_repos.py --root DIR [--graphify PATH] [--generator PATH --lookup DIR] [--dry-run]

--dry-run prints every command it would run and changes nothing. Exit 0 when every step passed, 1 otherwise.
"""
import argparse
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

# The mapped repositories, in the order of MapsOptions.Repos (a test keeps the two lists equal).
REPOS = [
    "MudBlazor/MudBlazor", "fgilde/MudBlazor.Extensions", "CodeBeamOrg/CodeBeam.MudBlazor.Extensions", "MudXtra/MudX",
    "MudBlazor/TryMudBlazor", "danheron/Heron.MudCalendar", "MudBlazor/Templates", "0phois/MudBlazor.StaticInput",
    "MudBlazor/ThemeManager", "CodeBeamOrg/UltimateAuth", "fgilde/MudExRichTextEditor", "MudXtra/MudXThemeCreator",
    "MyNihongo/MudBlazor.Markdown", "MudXtra/LottiePlayer", "MudBlazor/MudBlazor.Icons",
]
# Clone settings that keep repository content inert: no hooks, no fsmonitor, no symlinks, no submodules.
SAFE_CONFIG = [("core.hooksPath", "/dev/null"), ("core.fsmonitor", "false"), ("core.symlinks", "false"),
               ("submodule.recurse", "false")]
LOOKUP_REPO_TIMEOUT = 120


def child_env():
    env = {"PATH": "/usr/bin:/bin", "LANG": "C.UTF-8", "HOME": os.environ.get("HOME", "/tmp"),
           "GIT_CONFIG_NOSYSTEM": "1", "GIT_CONFIG_GLOBAL": "/dev/null", "GIT_TERMINAL_PROMPT": "0",
           "GIT_LFS_SKIP_SMUDGE": "1", "GRAPHIFY_NO_TIPS": "1", "PYTHONNOUSERSITE": "1"}
    return env


class Runner:
    def __init__(self, dry_run):
        self.dry_run = dry_run

    def run(self, argv, cwd=None, timeout=3600):
        argv = [str(a) for a in argv]
        if self.dry_run:
            print("would run:", " ".join(argv), f"(in {cwd})" if cwd else "", flush=True)
            return 0
        print("run:", " ".join(argv), flush=True)
        return subprocess.run(argv, cwd=cwd, env=child_env(), timeout=timeout, stdin=subprocess.DEVNULL).returncode

    def value(self, argv, cwd):
        if self.dry_run:
            return "origin/HEAD"
        return subprocess.check_output([str(a) for a in argv], cwd=cwd, env=child_env(), text=True).strip()


def refresh_repo(r, root, repo, graphify):
    owner, name = repo.split("/")
    path = root / owner / name
    if path.is_symlink():
        raise RuntimeError(f"{path} is a symbolic link")
    if not path.exists():
        if not r.dry_run:
            path.parent.mkdir(parents=True, exist_ok=True)
        if r.run(["git", "clone", "--filter=blob:none", "--single-branch", "--no-checkout",
                  f"https://github.com/{repo}.git", path]):
            raise RuntimeError("clone failed")
    for key, value in SAFE_CONFIG:
        if r.run(["git", "config", "--local", key, value], cwd=path):
            raise RuntimeError("git config failed")
    branch = r.value(["git", "symbolic-ref", "--short", "refs/remotes/origin/HEAD"], path)
    if not branch.startswith("origin/"):
        raise RuntimeError(f"unexpected default branch {branch!r}")
    for argv in (["git", "fetch", "--filter=blob:none", "--prune", "origin"], ["git", "reset", "--hard", branch],
                 ["git", "clean", "-fdx", "-e", "graphify-out"]):
        if r.run(argv, cwd=path):
            raise RuntimeError(f"{argv[1]} failed")
    if not r.dry_run:
        exclude = path / ".git" / "info" / "exclude"
        exclude.parent.mkdir(parents=True, exist_ok=True)
        text = exclude.read_text() if exclude.exists() else ""
        if "/graphify-out/" not in text.splitlines():
            exclude.write_text(text + "\n/graphify-out/\n")
        out = path / "graphify-out"
        out.mkdir(exist_ok=True)
        (out / ".graphify_build.json").write_text('{"code_only":true}')
    if r.run([graphify, "update", path], cwd=path):
        raise RuntimeError("graphify update failed")
    if not r.dry_run and not (path / "graphify-out" / "graph.json").is_file():
        raise RuntimeError("graphify wrote no graph.json")


def merge(r, root, graphify):
    out = root / "_merged" / "mud"
    inputs = [root / repo / "graphify-out" / "graph.json" for repo in REPOS]
    if not r.dry_run:
        missing = [str(p) for p in inputs if not p.is_file()]
        if missing:
            raise RuntimeError(f"no graph for: {', '.join(missing)}")
        out.mkdir(parents=True, exist_ok=True)
    return r.run([graphify, "merge-graphs", *inputs, "--out", out / "graph.json"], cwd=root)


def lookup(r, root, generator, out):
    if not r.dry_run:
        out.mkdir(parents=True, exist_ok=True)
    argv = [generator, "lookup", "--out", out, "--root", root, "--timeout-seconds", LOOKUP_REPO_TIMEOUT]
    for repo in REPOS:
        argv += ["--repo", repo]
    return r.run(argv, timeout=900)


def main(argv=None):
    p = argparse.ArgumentParser(description="Refresh the Mud Maps clones, graphs, merged graph and lookup index.")
    p.add_argument("--root", required=True, type=Path, help="clone root (the server's Maps:ReposRoot)")
    p.add_argument("--graphify", default=shutil.which("graphify") or "graphify", help="graphify executable")
    p.add_argument("--generator", type=Path, help="published MudMaps.TableGen executable, for the lookup index")
    p.add_argument("--lookup", type=Path, help="lookup index folder (the server's Maps:Lookup:IndexDirectory)")
    p.add_argument("--repo", action="append", help="refresh only this owner/name (repeatable); the merge still uses all")
    p.add_argument("--skip-merge", action="store_true")
    p.add_argument("--dry-run", action="store_true", help="print the commands, change nothing")
    a = p.parse_args(argv)
    if (a.generator is None) != (a.lookup is None):
        p.error("--generator and --lookup go together")
    unknown = sorted(set(a.repo or []) - set(REPOS))
    if unknown:
        p.error(f"not a mapped repository: {', '.join(unknown)}")
    root = a.root.resolve()
    r = Runner(a.dry_run)
    report = {"root": str(root), "repos": {}, "merge": None, "lookup": None}
    for repo in a.repo or REPOS:
        try:
            refresh_repo(r, root, repo, a.graphify)
            report["repos"][repo] = "ok"
        except (RuntimeError, OSError, subprocess.SubprocessError) as e:
            report["repos"][repo] = f"failed: {e}"
    if not a.skip_merge:
        try:
            report["merge"] = "ok" if merge(r, root, a.graphify) == 0 else "failed"
        except (RuntimeError, OSError, subprocess.SubprocessError) as e:
            report["merge"] = f"failed: {e}"
    if a.generator:
        report["lookup"] = "ok" if lookup(r, root, a.generator, a.lookup.resolve()) == 0 else "failed"
    print(json.dumps(report, indent=2))
    failed = [v for v in [*report["repos"].values(), report["merge"], report["lookup"]] if v and v != "ok"]
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
