"""page-parity: security review S1 and T1, checked after compare.py and kept out of it (C5).

    python3 -P s1t1.py <A1> <A2> <A3> <A4> <B1> <B2> <B3> <compare report dir>

S1: at every map step, every run's recorded page state (capture.mjs `state`: the window scroll, the focused element's
tag, class and aria-label, and the scroll offsets of .mm-board and its scroll containers) must equal A1's. Any difference,
or a missing state, makes the whole set invalid: re-run the whole set, never single runs.
T1: compare.py's verdict per map step, read from its report.json, with one tightening: any map step whose mask M is
not empty is WEAK (a person looks), even under 2% and under 3x.
Writes s1t1.json and s1t1.md into the compare report dir.
security review K1-K3: the report must be for these runs. report.json's dirs (run name -> directory) must equal the 7
arguments in A1..B3 order, compared as strings, so give compare.py and s1t1.py the same 7 strings; otherwise exit 1
("report.json is for different runs"). Exit 2 when S1 is INVALID (re-run the whole set; not a parity result). Exit 1
when T1 fails or compare.py recorded any failure (report.json failures not empty). Exit 0 only when S1 holds, every
map step is PASS or the named EXCEPTION with an empty mask, and report.json has no failures.
"""
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from compare import A_NAMES, B_NAMES, MAP_STEPS, key, load  # noqa: E402  (constants only; compare.py is unchanged)


def main(*args):
    dirs = [Path(x) for x in args[:7]]
    out = Path(args[7])
    rep = json.loads((out / "report.json").read_text())
    rep_dirs = rep.get("dirs") or {}
    names = A_NAMES + B_NAMES
    if [str(rep_dirs.get(nm)) for nm in names] != [str(x) for x in args[:7]]:
        print(f"report.json is for different runs: {rep_dirs} != {list(args[:7])}")
        return 1
    runs = [load(d) for d in dirs]
    index = [{key(s): s for s in r["steps"]} for r in runs]
    map_keys = [key(s) for s in runs[0]["steps"] if s.get("kind", "map") == "map" and s["name"] in MAP_STEPS]

    s1 = []
    for k in map_keys:
        a1 = index[0][k].get("state")
        differ = [nm for ix, nm in zip(index, names) if ix.get(k) is None or ix[k].get("state") is None or ix[k].get("state") != a1]
        s1.append({"step": "-".join(k), "A1": a1, "differ": differ,
                   "states": {nm: (ix.get(k) or {}).get("state") for ix, nm in zip(index, names)} if differ else None})
    s1_valid = bool(map_keys) and not any(r["differ"] for r in s1)

    rows = {r["step"]: r for r in rep["steps"]}
    t1 = []
    for k in map_keys:
        tag = "-".join(k)
        px = (rows.get(tag) or {}).get("pixels") or {}
        verdict, mask = px.get("verdict"), px.get("mask")
        t1_verdict = verdict if verdict in ("FAIL", None) else "WEAK" if mask else verdict
        t1.append({"step": tag, "compare_verdict": verdict, "mask_px": mask, "t1_verdict": t1_verdict})
    counts = {v: sum(1 for r in t1 if r["t1_verdict"] == v) for v in ("PASS", "FAIL", "WEAK", "EXCEPTION", None)}
    t1_pass = all(r["t1_verdict"] in ("PASS", "EXCEPTION") for r in t1)

    compare_failures = len(rep.get("failures") or [])
    result = {"s1_valid": s1_valid, "compare_failures": compare_failures, "s1": s1, "t1_pass": t1_pass, "t1_counts": {str(k): v for k, v in counts.items()}, "t1": t1}
    (out / "s1t1.json").write_text(json.dumps(result, indent=1))
    lines = ["# page-parity S1 and T1 (security review)", "",
             f"S1 page state, all 7 runs equal to A1 at every map step: **{'VALID' if s1_valid else 'INVALID: re-run the whole set'}**", "",
             f"T1 map verdicts: {result['t1_counts']}", "",
             f"compare.py failures (report.json): {compare_failures}", "",
             "| step | compare.py verdict | mask px | T1 verdict | S1 runs differing from A1 | A1 state |", "|---|---|---|---|---|---|"]
    for a, b in zip(t1, s1):
        lines.append(f"| {a['step']} | {a['compare_verdict']} | {a['mask_px']} | {a['t1_verdict']} | {', '.join(b['differ']) or 'none'} | `{json.dumps(b['A1'])}` |")
    (out / "s1t1.md").write_text("\n".join(lines) + "\n")
    print(f"S1 {'VALID' if s1_valid else 'INVALID'}; T1 {result['t1_counts']}; compare.py failures {compare_failures}")
    if not s1_valid:
        print("exit 2: S1 INVALID, re-run the whole set (not a parity result)")
        return 2
    if not t1_pass or compare_failures:
        print(f"exit 1: {'T1 failure' if not t1_pass else ''}{' and ' if not t1_pass and compare_failures else ''}{f'{compare_failures} compare.py failure(s)' if compare_failures else ''}")
        return 1
    print("exit 0: S1 VALID, T1 PASS, no compare.py failures")
    return 0


if __name__ == "__main__":
    if len(sys.argv) != 9:
        sys.exit(__doc__)
    sys.exit(main(*sys.argv[1:]))
