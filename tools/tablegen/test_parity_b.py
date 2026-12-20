#!/usr/bin/python3 -I
"""tools/tables_b_parity.py against fixture generators (review findings 2 on 232bd06): a shared
failed generation, a missing release file, whitespace, key order and missing-versus-null are not parity; run-time values
alone are. Run: python3 -I tools/tablegen/test_parity_b.py
"""
import os
import shutil
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
import tables_b_parity as tp  # noqa: E402

FAKE = r'''#!/usr/bin/python3 -I
import os, sys, time
cmd, out = sys.argv[1], sys.argv[3]
style = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "style")).read().strip()
t = str(time.time_ns())
DK = {"dk": ("Partial", "|M 1"), "dkinc": ("Partial", "|M 1|incomplete:"), "dkpins": ("Partial", "|M 1|incomplete:A 2 (from 1)"),
      "dkother": ("Partial", "|M 2|incomplete:"), "dkready": ("Ready", "|M 1|incomplete:"), "dkincspace": ("Partial", "|M 1|incomplete:"),
      "dkr": ("Ready", "|M 1"), "dkinc2": ("Partial", "|M 1|incomplete:|incomplete:"), "dkquote": ("Partial", '|M 1|incomplete:\\"'),
      "plainp": ("Partial", None), "top": ("Partial", None), "topinc": ("Partial", None), "dkflip": ("Partial", "|M 1"),
      "shadow": ("Partial", None), "shadowinc": ("Partial", None), "dup": ("Partial", None), "dupinc": ("Partial", None),
      "dupst": ('Ready","state":"Partial', "|M 1"), "dupstinc": ('Ready","state":"Partial', "|M 1|incomplete:"),
      "dkload": ("Loading", "|M 1"), "dkloadinc": ("Loading", "|M 1|incomplete:A 2 (from 1)")}
RAW = {"shadow": ',"depKey" :"|M 1"', "shadowinc": ',"depKey" :"|M 1"', "dup": ',"depKey": "|M 1","depKey":"|M 1"',
       "dupinc": ',"depKey": "|M 1","depKey":"|M 1|incomplete:"'}
if cmd == "table":
    repo = sys.argv[5]
    if style == "fail":
        sys.exit(3)
    if style == "missing" and repo == "b/b":
        sys.exit(0)
    extra = {"space": ' ', "dkincspace": ' ', "order": '', "null": ',"x":null', "seq": ',"sequence":' + t[-6:], "top": ',"depKey":"old"',
             "topinc": ',"depKey":"old|incomplete:"', "shadow": ',"depKey":"|M 1"', "shadowinc": ',"depKey":"|M 1|incomplete:"'}.get(style, '')
    state, key = DK.get(style, ("Ready", None))
    if style == "dkflip":  # the part only from this generator's second run on (base2), a control-only difference
        seen = os.path.join(os.path.dirname(os.path.abspath(__file__)), "seen-" + repo.replace("/", "."))
        key = key + "|incomplete:" if os.path.exists(seen) else key
        open(seen, "a").close()
    dk = RAW.get(style, '' if key is None else ',"depKey":"%s"' % key)
    body = '{"repo":"%s","release":{"checkedAt":"%s"},"slot":{"table":{"state":"%s","builtAt":"%s","parseTimeTicks":%s}%s}%s}' % (
        repo, t, state, t, t[-6:], dk, extra)
    if style == "order":
        body = '{"release":{"checkedAt":"%s"},"repo":"%s","slot":{"table":{"state":"Ready","builtAt":"%s","parseTimeTicks":%s}}}' % (t, repo, t, t[-6:])
    open(os.path.join(out, repo.replace("/", ".") + ".api.json"), "w").write(body)
    sys.exit(0)
if style == "noindex":
    sys.exit(0)
if style != "nostate":
    open(os.path.join(out, "tablegen.state"), "w").write("build 1\nsequence %s\n" % t)
open(os.path.join(out, "index.json"), "w").write('{"generatedAt":"%s","sequence":%s,"files":[]}' % (t, t))
'''


class ParityTests(unittest.TestCase):
    def gen(self, style):
        d = tempfile.mkdtemp(prefix="mm-pgen-", dir=self.root)
        p = os.path.join(d, "MudMaps.TableGen")
        with open(p, "w") as f:
            f.write(FAKE)
        os.chmod(p, 0o755)
        with open(os.path.join(d, "style"), "w") as f:
            f.write(style)
        return d

    def setUp(self):
        self.root = tempfile.mkdtemp(prefix="mm-parity-")
        self.addCleanup(shutil.rmtree, self.root)

    def run_parity(self, base_style, new_style):
        scratch = tempfile.mkdtemp(prefix="mm-pscr-", dir=self.root)
        lines = []
        ok = tp.parity(self.gen(base_style), self.gen(new_style), scratch, repos=["a/a", "b/b"], log=lines.append)
        return ok, "\n".join(lines)

    def test_run_time_values_alone_are_parity(self):
        ok, log = self.run_parity("plain", "plain")
        self.assertTrue(ok, log)
        self.assertIn("byte-different before normalising: 4", log)

    def test_a_failed_generation_shared_by_all_three_runs_is_not_parity(self):
        ok, log = self.run_parity("fail", "fail")
        self.assertFalse(ok, log)
        self.assertIn("NOT SHOWN", log)

    def test_a_missing_release_file_is_not_parity(self):
        ok, log = self.run_parity("missing", "missing")
        self.assertFalse(ok, log)
        self.assertIn("required output missing", log)
        self.assertIn("b.b.api.json", log)

    def test_an_index_that_exits_zero_without_its_files_is_not_parity(self):
        # Review of 001d613: index.json and tablegen.state are required outputs of every run, not compared only if present.
        for style, name in (("noindex", "index.json"), ("nostate", "tablegen.state")):
            with self.subTest(style):
                ok, log = self.run_parity(style, style)
                self.assertFalse(ok, log)
                self.assertIn("NOT SHOWN", log)
                self.assertIn(name, log)

    def test_whitespace_key_order_and_null_are_differences(self):
        for style in ("space", "order", "null"):
            with self.subTest(style):
                ok, log = self.run_parity("plain", style)
                self.assertFalse(ok, log)
                self.assertIn("PARITY: DIFFERENT", log)

    def test_a_sequence_number_inside_a_table_is_not_a_run_time_field(self):
        ok, log = self.run_parity("seq", "seq")
        self.assertFalse(ok, log)
        self.assertIn("PARITY: DIFFERENT", log)

    def test_the_completeness_part_appended_to_depkey_alone_is_parity(self):
        # 164e9e7 (pin record a9caa52c): a Partial or Failed table's dependency key gains "|incomplete:<pins>".
        for style in ("dkinc", "dkpins"):
            with self.subTest(style):
                ok, log = self.run_parity("dk", style)
                self.assertTrue(ok, log)
                self.assertIn("only the depKey completeness part: ['a.a.api.json', 'b.b.api.json']", log)

    def test_any_other_depkey_change_or_a_ready_table_with_an_empty_part_is_a_difference(self):
        for base, new in (("dk", "dkother"), ("dkinc", "dkinc2"), ("dkr", "dkready"), ("dk", "dkincspace"), ("dk", "dkquote"), ("plainp", "dkinc"),
                          ("top", "topinc"), ("shadow", "shadowinc"), ("dup", "dupinc"), ("dupst", "dupstinc"), ("dkload", "dkloadinc")):
            with self.subTest(new):
                ok, log = self.run_parity(base, new)
                self.assertFalse(ok, log)
                self.assertIn("PARITY: DIFFERENT", log)

    def test_only_ready_partial_and_failed_tables_carry_the_part(self):
        # Review of b38e547: TableBuilder emits Loading; it, an unknown state and null never gain the part.
        def pair(state, part=b"A 2 (from 1)"):
            base = b'{"slot":{"depKey":"old","table":{"state":' + state + b'}}}'
            return base, base.replace(b'"old"', b'"old|incomplete:' + part + b'"')
        for state in (b'"Loading"', b'"Unknown"', b'null', b'""', b'["Partial"]'):
            for part in (b"", b"A 2 (from 1)"):
                with self.subTest(state=state, part=part):
                    self.assertIs(tp.completeness_only(*pair(state, part)), False)
        for state in (b'"Partial"', b'"Failed"'):
            with self.subTest(state=state):
                self.assertIs(tp.completeness_only(*pair(state, b"")), True)
        self.assertIs(tp.completeness_only(*pair(b'"Ready"')), True)
        self.assertIs(tp.completeness_only(*pair(b'"Ready"', b"")), False)

    def test_an_unencodable_depkey_is_an_ordinary_difference(self):
        # Review of b38e547: a lone-surrogate escape decodes to a str UTF-8 cannot encode; false, never an exception.
        base = rb'{"depKey":"other","slot":{"table":{"state":"Partial"},"depKey":"\ud800"}}'
        new = base.replace(rb'\ud800', rb'\ud800|incomplete:')
        self.assertIs(tp.completeness_only(base, new), False)
        lone = rb'{"slot":{"table":{"state":"Partial"},"depKey":"\udfff"}}'
        self.assertIs(tp.completeness_only(lone, lone.replace(rb'\udfff', rb'\udfff|incomplete:A 1')), False)

    def test_the_control_gets_no_completeness_allowance(self):
        ok, log = self.run_parity("dkflip", "dk")
        self.assertFalse(ok, log)
        self.assertIn("control ['a.a.api.json', 'b.b.api.json']", log)


if __name__ == "__main__":
    unittest.main(verbosity=2)
