#!/usr/bin/python3 -I
"""Byte parity, table and index (DESIGN-B r2 §8; build departure 5 as corrected after the reviews of 232bd06).

  python3 -I tools/tables_b_parity.py <baseline gen folder> <new gen folder> <scratch>

Runs, back to back, the baseline generator twice (base, base2: the control) and the new one once (new): every manifest
repository's release `table`, then `index`, each into its own fresh `<scratch>/<run>/t1-v2`. Fails when:
  * any `table` or `index` exits non-zero (in any run), or a run lacks, as a regular file, a repository's release file
    `<owner>.<name>.api.json`, index.json or tablegen.state, or the three file sets differ;
  * after normalising ONLY these run-time values, in the raw bytes, any file of base and new (or of base and base2)
    differs: the string values of "checkedAt", "builtAt", "generatedAt", "listedAt"; the number of "parseTimeTicks";
    in index.json only, "sequence" and each entry's "sha256" and "bytes" (derived from the table files, which are
    compared byte for byte themselves); in tablegen.state, the number on its "sequence" line. A "sequence" number
    inside a table file is not normalised. One exception, base against new only (never the control): a table file whose
    /slot/depKey is base's (without the part) plus "|incomplete:<pins>" (164e9e7; not empty on a Ready table), all else equal.
Whitespace, key order, duplicate keys and missing-versus-null all remain visible: the comparison is of bytes. Online
(codeload and NuGet): no offline fixture is reachable through the published command line. Exit 0 parity, 1 not.
"""
import json
import os
import re
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "tablegen"))
import driver  # noqa: E402

STRINGS = re.compile(rb'"(checkedAt|builtAt|generatedAt|listedAt)":"[^"\\]*"')
TICKS = re.compile(rb'"parseTimeTicks":-?[0-9]+')
INDEX_SEQUENCE = re.compile(rb'"sequence":-?[0-9]+')
INDEX_DERIVED = re.compile(rb'"(sha256)":"[0-9a-f]{64}"|"(bytes)":[0-9]+')
STATE_SEQ = re.compile(rb"^sequence [0-9]+$", re.M)
DEPKEY = re.compile(rb'"depKey":"([^"\\]*)"')
COMPLETENESS = "|incomplete:"
STATES = ("Ready", "Partial", "Failed")  # states that carry the completeness part (164e9e7); Loading, Unknown, null never do


def normalise(name, data):
    """Named run-time values only. `sequence` is one of them in index.json and tablegen.state, not in a table."""
    data = STRINGS.sub(lambda m: b'"' + m.group(1) + b'":""', data)
    data = TICKS.sub(b'"parseTimeTicks":0', data)
    if name == "index.json":
        data = INDEX_DERIVED.sub(lambda m: b'"sha256":""' if m.group(1) else b'"bytes":0', data)
        data = INDEX_SEQUENCE.sub(b'"sequence":0', data)
    if name == "tablegen.state":
        data = STATE_SEQ.sub(b"sequence 0", data)
    return data


def unique(pairs):
    if len({k for k, _ in pairs}) != len(pairs):
        raise ValueError("duplicate key")
    return dict(pairs)


def completeness_only(x, y):
    """True when normalised y is x with only "|incomplete:<pins>" appended to /slot/depKey, which lacked the part, and y's
    table is Ready, Partial or Failed and not Ready with an empty part (the generator fix 164e9e7, pin record a9caa52c). No duplicate key anywhere; putting
    base's value back into the first "depKey":"…" of y gives x byte for byte, so the change is that path's and nothing else."""
    try:
        jx, jy = (json.loads(d, object_pairs_hook=unique) for d in (x, y))
        kx, ky, state = jx["slot"]["depKey"], jy["slot"]["depKey"], jy["slot"]["table"]["state"]
    except (ValueError, KeyError, TypeError):
        return False
    if not isinstance(kx, str) or not isinstance(ky, str) or COMPLETENESS in kx or not ky.startswith(kx + COMPLETENESS):
        return False
    if state not in STATES or state == "Ready" and ky == kx + COMPLETENESS:
        return False
    try:
        raw = kx.encode("utf-8")
    except UnicodeEncodeError:  # a lone surrogate (malformed \ud800 escape) has no bytes to splice back: not this change
        return False
    return DEPKEY.sub(lambda m: b'"depKey":"' + raw + b'"', y, count=1) == x


RUN_FILES = ("index.json", "tablegen.state")  # every run's index writes both (Program.cs StateName, TableFile.IndexName)


def regular(path):
    return os.path.isfile(path) and not os.path.islink(path)


def release_file(repo):
    return repo.replace("/", ".") + ".api.json"


def generate(gen, out, repos, env, log):
    ok = True
    for repo in repos:
        r = subprocess.run([os.path.join(gen, driver.GEN_EXE), "table", "--out", out, "--repo", repo, "--slot", "release"],
                           capture_output=True, text=True, env=env, timeout=900)
        log(f"{out}: table {repo}: exit {r.returncode} {r.stderr.strip()[-160:]!r}")
        ok &= r.returncode == 0
    r = subprocess.run([os.path.join(gen, driver.GEN_EXE), "index", "--out", out], capture_output=True, text=True, env=env, timeout=900)
    log(f"{out}: index: exit {r.returncode} {r.stderr.strip()[-160:]!r}")
    return ok and r.returncode == 0


def read(path):
    with open(path, "rb") as f:
        return f.read()


def files(d):
    return sorted(n for n in os.listdir(d) if not n.startswith("."))


def compare(a, b, log, allowed=None):
    """The names that differ after normalisation; None when the file sets differ. With `allowed` (a list), a table file
    that differs only by the depKey completeness part goes there instead (base against new only, never the control)."""
    fa, fb = files(a), files(b)
    if fa != fb:
        log(f"file sets differ: only in {a}: {sorted(set(fa) - set(fb))}; only in {b}: {sorted(set(fb) - set(fa))}")
        return None
    out = []
    for n in fa:
        x, y = (normalise(n, read(os.path.join(d, n))) for d in (a, b))
        if x == y:
            continue
        if allowed is not None and n.endswith(".api.json") and completeness_only(x, y):
            allowed.append(n)
        else:
            out.append(n)
    return out


def parity(base, new, scratch, repos=None, log=print):
    repos = list(repos or driver.REPOS)
    env = {"PATH": "/usr/bin:/bin", "HOME": scratch, "TMPDIR": scratch, "LANG": "C.UTF-8", "DOTNET_gcServer": "0"}
    runs = (("base", base), ("base2", base), ("new", new))
    ok = True
    for name, gen in runs:
        out = os.path.join(scratch, name, "t1-v2")
        os.makedirs(out, mode=0o755)
        os.chmod(os.path.dirname(out), 0o755)
        os.chmod(out, 0o755)
        ok &= generate(gen, out, repos, env, log)
        required = [release_file(r) for r in repos] + list(RUN_FILES)
        missing = [f for f in required if not regular(os.path.join(out, f))]
        if missing:
            log(f"{name}: required output missing or not a regular file: {missing}")
            ok = False
    if not ok:
        log("PARITY: NOT SHOWN (a generation failed or is incomplete)")
        return False
    d = {n: os.path.join(scratch, n, "t1-v2") for n, _ in runs}
    control = compare(d["base"], d["base2"], log)
    allowed = []
    diff = compare(d["base"], d["new"], log, allowed)
    raw = sum(read(os.path.join(d["base"], n)) != read(os.path.join(d["new"], n)) for n in files(d["base"]))
    log(f"{len(files(d['base']))} files; byte-different before normalising: {raw}; after: control {control}, new {diff}; "
        f"new differs by only the depKey completeness part: {allowed}")
    if control != [] or diff != []:
        log("PARITY: DIFFERENT (stop: reported, not normalised further)")
        return False
    log(f"PARITY: {len(files(d['base']))} files byte-identical after normalising only the named run-time values, "
        f"{len(allowed)} of them after also removing the depKey completeness part (164e9e7); "
        f"the beb655a generator run twice agrees the same way")
    return True


if __name__ == "__main__":
    if len(sys.argv) != 4:
        sys.exit("usage: tables_b_parity.py <baseline gen> <new gen> <scratch>")
    sys.exit(0 if parity(*sys.argv[1:]) else 1)
