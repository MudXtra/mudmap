#!/usr/bin/python3 -I
"""The next table unit differs from the live unit only in the allowed lines (design r2 §4 must 5, §12.4, §13.2, §13.3):
Description; ExecStart's driver path, --tables, --generator and --generator-sha256, plus an added --exclusive-with <root>;
BindPaths= and ReadWritePaths= naming <root>/t1-v<N>; and an added BindReadOnlyPaths=<root>. Every hardening line is
identical. The next timer is 03:00 America/Chicago with Persistent=false and starts only the next unit.

This is a build-time check of the repository's files. The installed units are re-proved at install (§12.4, §14.3).
Run: python3 -I tools/tablegen/test_units.py
"""

import ast
import os
import shlex
import subprocess
import sys
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))


def directives(path):
    """(section, key, value) for every non-comment, non-blank line, in order."""
    out, section = [], None
    with open(path) as f:
        for raw in f:
            line = raw.rstrip("\n")
            if not line.strip() or line.lstrip().startswith(("#", ";")):
                continue
            if line.startswith("[") and line.endswith("]"):
                section = line
                continue
            key, _, value = line.partition("=")
            out.append((section, key, value))
    return out


LOADER = open(os.path.join(HERE, "driver-loader.py"), encoding="utf-8").read()
BASE = "beb655a4d1807c2c3ed2a9cb0154aa66d94ac655"
HASH_PLACEHOLDER = "DRIVER-SHA256"


def without_loader(value):
    """B7 (DESIGN-B r2 \u00a72): `/usr/bin/python3 -I -c '<driver-loader.py>' <driver> DRIVER-SHA256 <options>` back to
    beb655a's form `/usr/bin/python3 -I <driver> <options>`; an AssertionError when the line is not exactly that form."""
    argv = shlex.split(value)
    assert argv[:3] == ["/usr/bin/python3", "-I", "-c"], value
    assert argv[3] == LOADER, "the loader text in the unit differs from driver-loader.py"
    assert argv[5] == HASH_PLACEHOLDER, value
    return [argv[0], argv[1], argv[4]] + argv[6:]


def exec_options(value):
    """ExecStart split into the interpreter part and an option dictionary (every option takes one value)."""
    argv = without_loader(value)
    i = argv.index("-I") + 2  # /usr/bin/python3 -I <driver>
    head, rest = argv[:i], argv[i:]
    assert len(rest) % 2 == 0 and all(k.startswith("--") for k in rest[::2]), value
    return head, dict(zip(rest[::2], rest[1::2]))


class UnitTests(unittest.TestCase):
    def setUp(self):
        self.live = directives(os.path.join(HERE, "mudmaps-tablegen.service"))
        self.next = directives(os.path.join(HERE, "mudmaps-tablegen-next.service"))

    def test_only_the_allowed_lines_differ(self):
        allowed_changed = {"Description", "ExecStart", "BindPaths", "ReadWritePaths"}
        live = [d for d in self.live if d[1] not in allowed_changed]
        nxt = [d for d in self.next if d[1] not in allowed_changed]
        root = dict((k, v) for _, k, v in self.live)["ReadWritePaths"]
        # The one added line, placed where the live unit's BindPaths= was.
        self.assertIn(("[Service]", "BindReadOnlyPaths", root), nxt)
        nxt.remove(("[Service]", "BindReadOnlyPaths", root))
        self.assertEqual(nxt, live)
        # Every allowed key appears once in each, in the same section.
        for key in allowed_changed:
            self.assertEqual([s for s, k, _ in self.live if k == key], [s for s, k, _ in self.next if k == key], key)

    def test_the_changed_values_are_the_identity_folder_and_the_new_generator(self):
        live = {k: v for _, k, v in self.live}
        nxt = {k: v for _, k, v in self.next}
        root = live["ReadWritePaths"]
        self.assertEqual(live["BindPaths"], root)
        folder = nxt["ReadWritePaths"]
        self.assertEqual(os.path.dirname(folder), root)
        self.assertRegex(os.path.basename(folder), r"^t1-v(N|[1-9][0-9]*)$")
        self.assertEqual(nxt["BindPaths"], folder)
        lh, lo = exec_options(live["ExecStart"])
        nh, no = exec_options(nxt["ExecStart"])
        self.assertEqual(lh[:2], nh[:2])  # the same interpreter and -I
        self.assertNotEqual(lh[2], nh[2])  # the new commit's driver
        self.assertEqual(lo["--tables"], root)
        self.assertEqual(no["--tables"], folder)
        self.assertEqual(no["--exclusive-with"], root)
        self.assertNotEqual(lo["--generator"], no["--generator"])
        changed = {"--tables", "--generator", "--generator-sha256"}
        self.assertEqual({k: v for k, v in lo.items() if k not in changed},
                         {k: v for k, v in no.items() if k not in changed | {"--exclusive-with"}})

    def test_the_next_timer_is_0300_not_persistent_and_starts_only_the_next_unit(self):
        live = {k: v for _, k, v in directives(os.path.join(HERE, "mudmaps-tablegen.timer"))}
        nxt = directives(os.path.join(HERE, "mudmaps-tablegen-next.timer"))
        t = {k: v for _, k, v in nxt}
        self.assertEqual(t["OnCalendar"], "*-*-* 03:00:00 America/Chicago")
        self.assertEqual(t["Persistent"], "false")
        self.assertEqual(t["Unit"], "mudmaps-tablegen-next.service")
        self.assertEqual(live["OnCalendar"], "*-*-* 03:30:00 America/Chicago")  # unchanged
        self.assertEqual(sorted(k for _, k, _ in nxt), sorted(["Description", "OnCalendar", "Persistent", "Unit", "WantedBy"]))
        self.assertNotIn("RandomizedDelaySec", t)
        self.assertNotIn("AccuracySec", t)


def at_base(name):
    """The file as it was at beb655a (git show), or None where git or the commit is not available."""
    try:
        r = subprocess.run(["git", "-C", HERE, "show", f"{BASE}:tools/tablegen/{name}"], capture_output=True, timeout=30)
    except (OSError, subprocess.TimeoutExpired):
        return None
    return r.stdout.decode() if r.returncode == 0 else None


def directives_text(text):
    out, section = [], None
    for line in text.split("\n"):
        if not line.strip() or line.lstrip().startswith(("#", ";")):
            continue
        if line.startswith("[") and line.endswith("]"):
            section = line
            continue
        key, _, value = line.partition("=")
        out.append((section, key, value))
    return out


class OptionBUnitTests(unittest.TestCase):
    """DESIGN-B r2 \u00a77, r3 \u00a77: only ExecStart changes against beb655a, and only by the loader and its hash."""

    UNITS = ("mudmaps-tablegen.service", "mudmaps-tablegen-next.service")

    def base(self, name):
        text = at_base(name)
        if text is None:
            if os.environ.get("MUDMAPS_REQUIRE_SANDBOX") == "1":
                self.fail("beb655a is not readable through git here (required under MUDMAPS_REQUIRE_SANDBOX=1)")
            self.skipTest("beb655a is not readable through git here")
        return text

    def test_every_service_line_but_execstart_is_beb655a_s_byte_for_byte(self):
        for name in self.UNITS:
            with open(os.path.join(HERE, name), encoding="utf-8") as f:
                now = directives_text(f.read())
            then = directives_text(self.base(name))
            self.assertEqual([d for d in now if d[1] != "ExecStart"], [d for d in then if d[1] != "ExecStart"], name)

    def test_execstart_is_beb655a_s_behind_the_loader(self):
        for name in self.UNITS:
            now = dict((k, v) for _, k, v in directives(os.path.join(HERE, name)))["ExecStart"]
            then = dict((k, v) for _, k, v in directives_text(self.base(name)))["ExecStart"]
            self.assertEqual(without_loader(now), shlex.split(then), name)

    def test_t_l1_the_loader_in_each_unit_is_driver_loader_py(self):
        for name in self.UNITS:
            value = dict((k, v) for _, k, v in directives(os.path.join(HERE, name)))["ExecStart"]
            self.assertEqual(shlex.split(value)[3], LOADER, name)
            self.assertIn("'" + LOADER + "'", value, name)

    def test_t_l4_the_loader_text_survives_systemd_s_parser(self):
        for c in "%$\\'\n":
            self.assertNotIn(c, LOADER, repr(c))

    def test_the_only_new_non_test_files_under_tablegen(self):
        listed = subprocess.run(["git", "-C", HERE, "ls-tree", "--full-tree", "--name-only", f"{BASE}:tools/tablegen"],
                                capture_output=True, text=True)
        if listed.returncode != 0:
            if os.environ.get("MUDMAPS_REQUIRE_SANDBOX") == "1":
                self.fail("beb655a is not readable through git here")
            self.skipTest("beb655a is not readable through git here")
        then = {os.path.basename(p) for p in listed.stdout.split()}
        now = set(os.listdir(HERE)) - {"__pycache__"}
        new = {n for n in now - then if not n.startswith("test_")}
        self.assertEqual(new, {"driver-loader.py", "tablegen-preflight.sh", "q6-copy.py", "q6-runbook.sh",
                               "ancestor-allowance-cases.json"})

    def test_the_driver_imports_only_the_standard_library(self):
        with open(os.path.join(HERE, "driver.py"), encoding="utf-8") as f:
            tree = ast.parse(f.read())
        names = set()
        for node in ast.walk(tree):
            if isinstance(node, ast.Import):
                names |= {a.name.split(".")[0] for a in node.names}
            elif isinstance(node, ast.ImportFrom):
                self.assertEqual(node.level, 0, "a relative import")
                names.add(node.module.split(".")[0])
        self.assertTrue(names)
        self.assertEqual(sorted(n for n in names if n not in sys.stdlib_module_names), [])


if __name__ == "__main__":
    unittest.main(verbosity=2)
