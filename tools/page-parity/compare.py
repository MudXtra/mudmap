#!/usr/bin/env python3
"""page-parity compare over seven captures: A1 to A4 (the before image, four fresh runs) and B1 to B3 (the after image,
three fresh runs), all from one host, in one window, with the same render flags (security review R4c-P).

    python3 -P compare.py <A1> <A2> <A3> <A4> <B1> <B2> <B3> <report dir>

Map-page steps (security review N2, N10; security review R4c-P, which replaces R4b-4). For each step:
  (a) requests: every B run equals A1: every /api/research* request with its body, reply status and reply JSON; every
      other /api/* and /skills/* request by method, address and request body; every fulfilled, fetched and aborted
      request by method and URL. Static files are logged but not compared (their build fingerprints differ by design).
      A research reply that could not be fetched fails the step in the capture, and any run with one fails here.
  (b) the computed style of every element in the style list, and the page markup outside the map SVG: every B run
      equals A1. At the load and room-community steps the map SVG's subtree (tags, attributes, computed fill, stroke,
      opacity and colour) is compared too: every B run against A1, and the A runs among themselves for reference.
  (c) pixels, R4c-P. The map SVG is hidden for the screenshot (security review Q3 method (b)), so the whole frame is
      compared and the denominator is the whole frame.
      - mask M: the union of the pixels that differ in each of the 6 pairs among A1 to A4, dilated by 1 px;
      - channel bound C: the largest channel difference in any of those 6 pairs;
      - persistent difference P: the pixels that differ in all 12 Ai x Bj pairs;
      - FAIL (change): a pixel of P outside M, or a pixel of P inside M whose smallest channel difference over the 12
        pairs exceeds C;
      - FAIL (B unstable): a pixel that differs in any of the 3 pairs among B1 to B3 lies outside M;
      - WEAK (not a pass): M covers more than 2% of the frame, or M is more than 3 times the A1-vs-A2 mask alone;
      - reported, not failed: Ai x Bj pixels outside M that are not persistent, and the A1-vs-A2-only figures.
      The one named exception, R4a-chip-corner, applies to step space-1440-room-community only: up to 13 failing
      pixels, all inside the box of the .mm-scope-chip "In MudBlazor" (A1's box, rounded outwards), each with a channel
      difference of at most 1 in every pair. It is reported as an exception, not as a pass. Nothing else is excepted.
Pass for the map pages: 0 FAIL and 0 WEAK on all 48 map steps.

The old Connect step (reached by the MCP link) is the intended change: each section A has is compared on its own by
the same rule, by heading. The Connect tab steps exist only in B: B1, B2 and B3 must have equal requests, styles,
markup and pixels, no video request, and A1's Connect fonts.

Nothing is tolerated beyond this rule; do not loosen it, or change a threshold, the dilation, the run counts or the
flags, after seeing a result. Exit 0 when everything passes, 1 otherwise. The report dir gets report.json, report.md and
images for every failing or weak step.
"""
import json
import sys
from itertools import combinations
from pathlib import Path

import numpy as np
from PIL import Image

WEAK_SHARE = 0.02
WEAK_FACTOR = 3
MAP_STEPS = ["load", "search", "room-community", "drawer-open", "query", "node", "neighbors", "path", "hubs",
             "pr-impact", "pr-board", "pr-detail"]
EXCEPTION = {"step": "space-1440-room-community", "name": "R4a-chip-corner", "max_px": 13, "max_channel": 1,
             "chip": "In MudBlazor"}
A_NAMES = ["A1", "A2", "A3", "A4"]
B_NAMES = ["B1", "B2", "B3"]


def load(d):
    return json.loads((Path(d) / "report.json").read_text())


def key(s):
    return (s["app"], s["viewport"], s["name"])


def canon(items):
    return sorted(json.dumps(r, sort_keys=True) for r in items)


def compared_requests(step):
    """What (a) compares for one step: the research records, and the logged requests that are not static files."""
    research = step.get("requests", [])
    log = [{k: v for k, v in r.items() if k != "host"} for r in step.get("log", []) if r["disposition"] != "asset"]
    return {"research": canon(research), "log": canon(log)}


def arr(p):
    return np.asarray(Image.open(p).convert("RGB"), dtype=np.int16)


def chan(x, y):
    """Per pixel, the largest channel difference between two images."""
    return np.abs(x - y).max(axis=2)


def dilate(m):
    """1 px dilation (3x3 square), the MaxFilter(3) of the earlier rule."""
    out = m.copy()
    h, w = m.shape
    for dy in (-1, 0, 1):
        for dx in (-1, 0, 1):
            src = m[max(0, -dy):h - max(0, dy), max(0, -dx):w - max(0, dx)]
            out[max(0, dy):h - max(0, -dy), max(0, dx):w - max(0, -dx)] |= src
    return out


def save_overlay(base, mask, path):
    img = base.astype(np.uint8).copy()
    img[mask] = (255, 0, 0)
    Image.fromarray(img).save(path)


def pixel_rule(paths, out, tag, chip_box=None):
    """R4c-P over one image in A1-A4 and B1-B3. Returns the figures and the failures; fig['verdict'] is
    PASS, FAIL, WEAK or EXCEPTION."""
    A = [arr(p) for p in paths[:4]]
    B = [arr(p) for p in paths[4:]]
    shapes = {x.shape for x in A + B}
    if len(shapes) != 1:
        return {"sizes": [list(x.shape[:2]) for x in A + B], "verdict": "FAIL"}, [f"{tag}: image sizes differ {[x.shape[:2] for x in A + B]}"]
    h, w, _ = A[0].shape
    frame = h * w
    a_pairs = {f"{A_NAMES[i]}-{A_NAMES[j]}": chan(A[i], A[j]) for i, j in combinations(range(4), 2)}
    b_pairs = {f"{B_NAMES[i]}-{B_NAMES[j]}": chan(B[i], B[j]) for i, j in combinations(range(3), 2)}
    ab_pairs = {f"{A_NAMES[i]}-{B_NAMES[j]}": chan(A[i], B[j]) for i in range(4) for j in range(3)}
    union_a = np.zeros((h, w), bool)
    for d in a_pairs.values():
        union_a |= d > 0
    M = dilate(union_a) if union_a.any() else union_a
    C = int(max(d.max() for d in a_pairs.values()))
    stack = np.stack(list(ab_pairs.values()))           # 12 x h x w
    P = (stack > 0).all(axis=0)
    min_ab = stack.min(axis=0)
    max_ab = stack.max(axis=0)
    p_out = P & ~M
    p_over = P & M & (min_ab > C)
    fail_change = p_out | p_over
    union_b = np.zeros((h, w), bool)
    for d in b_pairs.values():
        union_b |= d > 0
    b_out = union_b & ~M
    union_ab = (stack > 0).any(axis=0)
    nonpersistent_out = union_ab & ~P & ~M
    # A1 vs A2 alone: the earlier one-pair figures, beside the four-run ones.
    d12 = a_pairs["A1-A2"]
    M12 = dilate(d12 > 0) if (d12 > 0).any() else (d12 > 0)
    one_ab = ab_pairs["A1-B1"] > 0
    one_bb = b_pairs["B1-B2"] > 0
    fig = {
        "size": [w, h], "frame_pixels": frame,
        "mask": int(M.sum()), "mask_share": round(float(M.sum()) / frame, 6), "channel_bound": C,
        "persistent": int(P.sum()), "persistent_outside_mask": int(p_out.sum()), "persistent_over_bound": int(p_over.sum()),
        "b_outside_mask": int(b_out.sum()), "nonpersistent_ab_outside_mask": int(nonpersistent_out.sum()),
        "max_channel_ab": int(max_ab.max()),
        "pairs_a": {k: int((d > 0).sum()) for k, d in a_pairs.items()},
        "pairs_b": {k: int((d > 0).sum()) for k, d in b_pairs.items()},
        "pairs_ab": {k: int((d > 0).sum()) for k, d in ab_pairs.items()},
        "one_pair": {"mask_a1_a2": int(M12.sum()), "mask_share_a1_a2": round(float(M12.sum()) / frame, 6),
                     "channel_bound_a1_a2": int(d12.max()), "a1_b1": int(one_ab.sum()), "b1_b2": int(one_bb.sum()),
                     "a1_b1_outside_mask_a1_a2": int((one_ab & ~M12).sum()), "b1_b2_outside_mask_a1_a2": int((one_bb & ~M12).sum())},
    }
    weak_reasons = []
    if fig["mask_share"] > WEAK_SHARE:
        weak_reasons.append(f"mask {fig['mask_share']:.4%} of the frame > {WEAK_SHARE:.0%}")
    if M.sum() > WEAK_FACTOR * M12.sum():
        weak_reasons.append(f"mask {int(M.sum())} px > {WEAK_FACTOR} x the A1-vs-A2 mask {int(M12.sum())} px")
    failures = []
    exception = None
    n_fail = int(fail_change.sum())
    if n_fail and tag == EXCEPTION["step"] and chip_box is not None:
        ys, xs = np.nonzero(fail_change)
        x0, y0, x1, y1 = chip_box
        inside = bool(((xs >= x0) & (xs < x1) & (ys >= y0) & (ys < y1)).all())
        top = int(max_ab[fail_change].max())
        if n_fail <= EXCEPTION["max_px"] and inside and top <= EXCEPTION["max_channel"]:
            exception = {"name": EXCEPTION["name"], "pixels": n_fail, "max_channel": top, "box": list(chip_box),
                         "rows": [int(ys.min()), int(ys.max())], "cols": [int(xs.min()), int(xs.max())]}
        else:
            fig["exception_refused"] = {"pixels": n_fail, "inside_box": inside, "max_channel": top, "box": list(chip_box)}
    if n_fail and exception is None:
        failures.append(f"{tag}: FAIL (change): {int(p_out.sum())} persistent px outside M, {int(p_over.sum())} persistent px in M over C={C}")
    if fig["b_outside_mask"]:
        failures.append(f"{tag}: FAIL (B unstable): {fig['b_outside_mask']} px differ among B1-B3 outside M")
    fig["exception"] = exception
    fig["weak_reasons"] = weak_reasons
    fig["verdict"] = "FAIL" if failures else "WEAK" if weak_reasons else "EXCEPTION" if exception else "PASS"
    if fig["verdict"] != "PASS":
        if n_fail:
            save_overlay(A[0], fail_change, out / f"{tag}-fail-change.png")
        if fig["b_outside_mask"]:
            save_overlay(B[0], b_out, out / f"{tag}-b-unstable.png")
        if M.any():
            save_overlay(A[0], M, out / f"{tag}-mask.png")
        if union_ab.any():
            save_overlay(A[0], union_ab, out / f"{tag}-any-a-vs-b.png")
    return fig, failures


def chip_box(step):
    for c in step.get("chips") or []:
        if c["text"] == EXCEPTION["chip"]:
            import math
            return (math.floor(c["x"]), math.floor(c["y"]), math.ceil(c["x"] + c["width"]), math.ceil(c["y"] + c["height"]))
    return None


def same_pixels(paths, out, tag):
    imgs = [arr(p) for p in paths]
    if len({x.shape for x in imgs}) != 1:
        return f"sizes {[x.shape[:2] for x in imgs]}"
    counts = {}
    for i, j in combinations(range(len(imgs)), 2):
        n = int((chan(imgs[i], imgs[j]) > 0).sum())
        if n:
            counts[f"{B_NAMES[i]}-{B_NAMES[j]}"] = n
            save_overlay(imgs[i], chan(imgs[i], imgs[j]) > 0, out / f"{tag}-{B_NAMES[i]}-vs-{B_NAMES[j]}.png")
    return f"{counts}" if counts else None


def fonts(step):
    return canon([{"method": r["method"], "url": r["url"]} for r in step.get("log", []) if r["disposition"] == "aborted"
                  and any(f in r["host"] for f in ("fonts.googleapis.com", "fonts.gstatic.com", "fontshare.com"))])


def svg_compare(a_runs, b_runs):
    """The map SVG subtree: every B run against A1, and the A runs against A1 for reference."""
    ref = a_runs[0].get("svg")
    res = {"elements": sum(len(t) for t in ref or []), "b_equal_a1": [b.get("svg") == ref for b in b_runs],
           "a_equal_a1": [a.get("svg") == ref for a in a_runs[1:]]}
    if ref:
        flat = [e for t in ref for e in t]
        res["tags"] = sorted({e["tag"] for e in flat})
        res["fills"] = len({e["fill"] for e in flat})
        res["strokes"] = len({e["stroke"] for e in flat})
        res["attribute_names"] = sorted({n for e in flat for n, _ in e["attrs"]})
    return res


def main(*args):
    dirs = [Path(x) for x in args[:7]]
    out = Path(args[7])
    out.mkdir(parents=True, exist_ok=True)
    runs = [load(d) for d in dirs]
    names = A_NAMES + B_NAMES
    failures, notes, rows, weak, exceptions, section_findings = [], [], [], [], [], []
    index = [{key(s): s for s in r["steps"]} for r in runs]
    render = [r.get("render") for r in runs]
    if any(x != render[0] for x in render) or render[0] is None:
        failures.append(f"render settings differ between runs or are missing: {render}")
    for r, name in zip(runs, names):
        if r.get("unfixtured"):
            failures.append(f"{name}: requests to a fixture path with no fixture entry (aborted): {r['unfixtured']}")
        if r.get("unavailable"):
            failures.append(f"{name}: research replies unavailable: {r['unavailable']}")
    B1 = runs[4]
    order = [key(s) for s in B1["steps"]]
    for k in [key(s) for s in runs[0]["steps"]]:
        if k not in index[4]:
            failures.append(f"{'-'.join(k)}: in A1 but not in B1")
    connect_fonts_a = {(s["app"], s["viewport"]): fonts(s) for s in runs[0]["steps"] if s["name"] == "connect"}

    for k in order:
        tag = "-".join(k)
        steps = [ix.get(k) for ix in index]
        a_runs, b_runs = steps[:4], steps[4:]
        b = b_runs[0]
        kind = b.get("kind", "map")
        row = {"step": tag, "kind": kind}
        if any(s is None for s in b_runs):
            failures.append(f"{tag}: missing in a B run")
            continue
        for s, nm in zip(b_runs, B_NAMES):
            if not s["ok"]:
                failures.append(f"{tag}: did not complete in {nm}: {s['error']}")
        if kind == "connect":
            reqs = [compared_requests(s) for s in b_runs]
            row["requests_same"] = all(r == reqs[0] for r in reqs)
            row["styles_same"] = all(s["styles"] == b["styles"] for s in b_runs)
            row["dom_same"] = all(s.get("dom") == b.get("dom") for s in b_runs)
            px = same_pixels([d / s["screenshot"] for d, s in zip(dirs[4:], b_runs)], out, tag)
            row["pixels_same"] = px is None
            row["b_pairs_px"] = px or 0
            for what in ("requests_same", "styles_same", "dom_same", "pixels_same"):
                if not row[what]:
                    failures.append(f"{tag}: B1-B3 {what.replace('_same', '')} differ" + (f" ({px})" if what == "pixels_same" else ""))
            if not row["dom_same"]:
                for s, nm in zip(b_runs[1:], B_NAMES[1:]):
                    if s.get("dom") != b.get("dom"):
                        (out / f"{tag}-dom-B1-vs-{nm}.txt").write_text(dom_diff(b.get("dom") or "", s.get("dom") or ""))
            video = [r for s in b_runs for r in s.get("log", []) if any(h in r["host"] for h in ("youtube.com", "youtu.be", "ytimg.com", "googlevideo.com", "google.com"))]
            row["video_requests"] = len(video)
            if video:
                failures.append(f"{tag}: requests to a video host: {[r['url'] for r in video]}")
            fa = connect_fonts_a.get((b["app"], b["viewport"])) or []
            loads = any(r["disposition"] == "asset" and r["url"].split("?")[0].rstrip("/").endswith(("/connect", "/connect/components", "/connect/mcp")) for r in b.get("log", []))
            want = fa if loads else []
            row["page_load"] = loads
            row["fonts_equal_a"] = all(fonts(s) == want for s in b_runs)
            if not row["fonts_equal_a"]:
                failures.append(f"{tag}: font requests {[fonts(s) for s in b_runs]}, expected {want} (A1's Connect page {fa}, page load {loads})")
            row["aborted"] = sorted({r["url"] for r in b.get("log", []) if r["disposition"].startswith("aborted")})
            rows.append(row)
            continue
        if any(s is None for s in a_runs):
            failures.append(f"{tag}: missing in an A run")
            continue
        a1 = a_runs[0]
        for s, nm in zip(a_runs + b_runs, names):
            if s["ok"] != a1["ok"] or s["error"] != a1["error"]:
                failures.append(f"{tag}: outcome differs, {nm} {s['error']!r} vs A1 {a1['error']!r}")
        req_a = compared_requests(a1)
        row["requests_same"] = all(compared_requests(s) == req_a for s in b_runs)
        row["requests_same_in_a"] = all(compared_requests(s) == req_a for s in a_runs[1:])
        if not row["requests_same"]:
            failures.append(f"{tag}: requests differ, A1 vs a B run")
            (out / f"{tag}-requests.json").write_text(json.dumps({"A1": req_a, **{nm: compared_requests(s) for s, nm in zip(b_runs, B_NAMES)}}, indent=1))
        row["fulfilled"] = sum(1 for r in b.get("log", []) if r["disposition"] == "fulfilled")
        row["fetched"] = sum(1 for r in b.get("log", []) if r["disposition"] == "fetched")
        row["aborted"] = sum(1 for r in b.get("log", []) if r["disposition"].startswith("aborted"))
        row["passed"] = sum(1 for r in b.get("log", []) if r["disposition"] == "passed")
        row["styles_same"] = all(s["styles"] == a1["styles"] for s in b_runs)
        if not row["styles_same"]:
            diffs = {kk: {"A1": a1["styles"].get(kk), "B": [s["styles"].get(kk) for s in b_runs]} for kk in a1["styles"] if any(s["styles"].get(kk) != a1["styles"].get(kk) for s in b_runs)}
            (out / f"{tag}-styles.json").write_text(json.dumps(diffs, indent=1))
            if k[2] == "connect":
                notes.append(f"{tag}: computed styles differ on the Connect page (intended change): {sorted(diffs)}")
            else:
                failures.append(f"{tag}: computed styles differ: {sorted(diffs)}")
        row["dom_same"] = all(s.get("dom") == a1.get("dom") for s in b_runs)
        row["dom_same_in_a"] = all(s.get("dom") == a1.get("dom") for s in a_runs[1:])
        if not row["dom_same"]:
            (out / f"{tag}-dom.txt").write_text(dom_diff(a1.get("dom") or "", next(s.get("dom") for s in b_runs if s.get("dom") != a1.get("dom")) or ""))
            if k[2] == "connect":
                notes.append(f"{tag}: Connect page markup differs (intended change); see {tag}-dom.txt")
            else:
                failures.append(f"{tag}: page markup differs outside the map SVG; see {tag}-dom.txt")
        if a1.get("svg") is not None:
            sv = svg_compare(a_runs, b_runs)
            row["svg"] = sv
            if not all(sv["b_equal_a1"]):
                failures.append(f"{tag}: map SVG subtree differs, A1 vs B runs {sv['b_equal_a1']}")
                (out / f"{tag}-svg.json").write_text(json.dumps({"A1": a1.get("svg"), "B1": b.get("svg")}))
        if k[2] == "pr-board":
            row["pr_rows"] = {nm: s.get("prRows") for s, nm in zip(a_runs + b_runs, names)}
            if min((s.get("prRows") or 0) for s in a_runs + b_runs) < 10:
                failures.append(f"{tag}: fewer than 10 PR rows: {row['pr_rows']}")
        if k[2] == "pr-detail":
            row["pr_opened"] = b.get("prOpened")
            if any(s.get("prOpened") != a1.get("prOpened") for s in a_runs + b_runs) or not b.get("prOpened"):
                failures.append(f"{tag}: opened PR differs or is missing")
        if k[2] == "connect":
            notes.append(f"{tag}: whole Connect page compared by section (intended change)")
            row["sections"] = connect_sections(dirs, a_runs, b_runs, out, tag, failures, notes, weak, section_findings)
            rows.append(row)
            continue
        fig, fails = pixel_rule([d / s["screenshot"] for d, s in zip(dirs, a_runs + b_runs)], out, tag,
                                chip_box(a1) if tag == EXCEPTION["step"] else None)
        row["pixels"] = fig
        failures.extend(fails)
        if fig["verdict"] == "WEAK":
            weak.append(tag)
        if fig["verdict"] == "EXCEPTION":
            exceptions.append(f"{tag}: exception {fig['exception']['name']}: {fig['exception']}")
        rows.append(row)

    map_rows = [r for r in rows if r["kind"] == "map" and r["step"].split("-", 2)[2] in MAP_STEPS]
    verdicts = {v: sum(1 for r in map_rows if r.get("pixels", {}).get("verdict") == v) for v in ("PASS", "FAIL", "WEAK", "EXCEPTION")}
    result = {"runs": {nm: r["base"] for nm, r in zip(names, runs)}, "dirs": {nm: str(d) for nm, d in zip(names, dirs)},
              "render": render[0], "fixture": B1.get("fixture"), "map_steps": len(map_rows), "map_verdicts": verdicts,
              "steps": rows, "weak": weak, "exceptions": exceptions, "failures": failures, "notes": notes, "connect_section_findings": section_findings,
              "blocked_origins": {nm: r["blocked"] for nm, r in zip(names, runs)}}
    (out / "report.json").write_text(json.dumps(result, indent=1))
    rd = render[0] or {}
    lines = ["# page-parity report, R4c-P (A1-A4, B1-B3)", "",
             *(f"- {nm}: {d} (started {r.get('startedAt')}, finished {r.get('finishedAt')})" for nm, d, r in zip(names, dirs, runs)),
             f"- launch args: {' '.join(rd.get('launchArgs', []))}", f"- deviceScaleFactor: {rd.get('deviceScaleFactor')}",
             f"- settle: {rd.get('settle')}", f"- canvas: {rd.get('canvas')}; denominator: the whole frame", "",
             f"## Map-page verdicts ({len(map_rows)} steps): " + ", ".join(f"{v} {n}" for v, n in verdicts.items()), "",
             "| step | req | styles | markup | mask px | mask share | C | P | P out M | P over C | B out M | non-persistent A×B out M | one pair: mask A1-A2 / C / A1-B1 out / B1-B2 out | verdict |",
             "|---|---|---|---|---|---|---|---|---|---|---|---|---|---|"]
    for r in map_rows:
        p = r.get("pixels", {})
        o = p.get("one_pair", {})
        lines.append(f"| {r['step']} | {r['requests_same']} | {r['styles_same']} | {r['dom_same']} | {p.get('mask')} | {p.get('mask_share', 0):.4%} | {p.get('channel_bound')} | "
                     f"{p.get('persistent')} | {p.get('persistent_outside_mask')} | {p.get('persistent_over_bound')} | {p.get('b_outside_mask')} | {p.get('nonpersistent_ab_outside_mask')} | "
                     f"{o.get('mask_a1_a2')} / {o.get('channel_bound_a1_a2')} / {o.get('a1_b1_outside_mask_a1_a2')} / {o.get('b1_b2_outside_mask_a1_a2')} | "
                     f"{p.get('verdict')}{' (' + '; '.join(p.get('weak_reasons') or []) + ')' if p.get('weak_reasons') else ''} |")
    lines += ["", "## Map SVG subtree (load and room-community)", "", "| step | elements | B1-B3 equal A1 | A2-A4 equal A1 | tags | distinct fills | distinct strokes |", "|---|---|---|---|---|---|---|"]
    for r in rows:
        if "svg" in r:
            sv = r["svg"]
            lines.append(f"| {r['step']} | {sv['elements']} | {sv['b_equal_a1']} | {sv['a_equal_a1']} | {', '.join(sv.get('tags', []))} | {sv.get('fills')} | {sv.get('strokes')} |")
    lines += ["", "## Old Connect step, by section", "", "| step | section | mask px | P out M | P over C | B out M | verdict | text same |", "|---|---|---|---|---|---|---|---|"]
    for r in rows:
        for sec in r.get("sections", []):
            p = sec.get("pixels", {})
            lines.append(f"| {r['step']} | {sec['heading']} | {p.get('mask')} | {p.get('persistent_outside_mask')} | {p.get('persistent_over_bound')} | {p.get('b_outside_mask')} | {p.get('verdict')} | {sec.get('text_same')} |")
    lines += ["", "## Connect tab steps (B1-B3)", "", "| step | page load | requests | styles | markup | pixels | video requests | fonts as A1 | aborted |", "|---|---|---|---|---|---|---|---|---|"]
    for r in rows:
        if r["kind"] == "connect":
            lines.append(f"| {r['step']} | {r['page_load']} | {r['requests_same']} | {r['styles_same']} | {r['dom_same']} | {r['pixels_same']} | {r['video_requests']} | {r['fonts_equal_a']} | {', '.join(r['aborted'])} |")
    lines += ["", f"## Exceptions ({len(exceptions)})", *[f"- {x}" for x in exceptions],
              "", f"## Weak steps ({len(weak)})", *[f"- {w}" for w in weak], "", f"## Failures ({len(failures)})", *[f"- {f}" for f in failures], "",
              f"## Old Connect step section findings ({len(section_findings)}, intended change, not map pages)", *[f"- {x}" for x in section_findings], "",
              f"## Notes ({len(notes)})", *[f"- {n}" for n in notes]]
    (out / "report.md").write_text("\n".join(lines) + "\n")
    print(f"page-parity: {len(rows)} steps compared; map steps {len(map_rows)}: {verdicts}; {len(failures)} failures, {len(weak)} weak")
    return 0 if not failures and not weak else 1


def connect_sections(dirs, a_runs, b_runs, out, tag, failures, notes, weak, section_findings):
    """The old Connect step's sections, matched by heading, under the same rule. The tool list's heading carries its count."""
    def by_heading(s):
        return {("Tools (" if x["heading"].startswith("Tools (") else x["heading"]): x for x in s.get("sections", [])}
    sec_a = [by_heading(s) for s in a_runs]
    sec_b = [by_heading(s) for s in b_runs]
    rows = []
    for h, x in sec_a[0].items():
        if any(h not in s for s in sec_a + sec_b):
            failures.append(f"{tag}: section {h!r} missing in a run")
            continue
        sec = {"heading": h, "text_same": all(x["text"] == s[h]["text"] for s in sec_b)}
        if not sec["text_same"]:
            failures.append(f"{tag}: section {h!r} text differs")
        fig, fails = pixel_rule([d / s[h]["screenshot"] for d, s in zip(dirs, sec_a + sec_b)], out, f"{tag}-section-{x['index']}")
        sec["pixels"] = fig
        # The Connect page is the intended change: its sections' pixel findings are listed apart, not counted as
        # map-page failures (their text must still be equal).
        section_findings.extend(fails)
        if fig["verdict"] == "WEAK":
            section_findings.append(f"{tag} section {h}: weak {fig['weak_reasons']}")
        rows.append(sec)
    extra = [h for h in sec_b[0] if h not in sec_a[0]]
    if extra:
        notes.append(f"{tag}: sections only B has (intended): {extra}")
    return rows


def dom_diff(before, after):
    import difflib
    split = lambda h: h.replace("><", ">\n<").splitlines()
    return "\n".join(difflib.unified_diff(split(before), split(after), "before", "after", n=2, lineterm=""))


if __name__ == "__main__":
    if len(sys.argv) != 9:
        sys.exit(__doc__)
    sys.exit(main(*sys.argv[1:]))
