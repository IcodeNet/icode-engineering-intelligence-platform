"""The bootstrap review reads its secret patterns from the base policy, so it scans for the same shapes as the Review Host (every pattern in the base policy)."""
import importlib.util
import json
import os
import re
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
POLICY = ROOT / "review-host/policy/policy.yml"

spec = importlib.util.spec_from_file_location("eip_bootstrap_review", ROOT / ".github/scripts/eip-bootstrap-review.py")
bootstrap = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bootstrap)


def run_bootstrap(policy_file, added_line):
    """Run main() in a throwaway git repository whose last commit adds `added_line`; returns the rule/severity pairs."""
    with tempfile.TemporaryDirectory() as tmp:
        git = ["git", "-C", tmp, "-c", "user.name=t", "-c", "user.email=t@example.test"]
        subprocess.run(["git", "init", "-q", tmp], check=True)
        (Path(tmp) / "a.txt").write_text("start\n")
        subprocess.run(git + ["add", "."], check=True)
        subprocess.run(git + ["commit", "-q", "-m", "one"], check=True)
        (Path(tmp) / "a.txt").write_text("start\n" + added_line + "\n")
        subprocess.run(git + ["commit", "-q", "-am", "two"], check=True)
        old_cwd, old_policy = os.getcwd(), bootstrap.BASE_POLICY
        os.chdir(tmp)
        bootstrap.BASE_POLICY = policy_file
        try:
            with mock.patch.dict(os.environ, {"EIP_POLICY_PATH": str(policy_file)}, clear=False):
                os.environ.pop("GITHUB_OUTPUT", None)
                bootstrap.main()
            findings = json.loads(Path("findings.json").read_text())["findings"]
        finally:
            os.chdir(old_cwd)
            bootstrap.BASE_POLICY = old_policy
    return [(f["rule"], f["severity"], f["message"]) for f in findings]


def policy_patterns():
    return yaml.safe_load(POLICY.read_text())["secretScan"]["patterns"]


class BootstrapSecretPatterns(unittest.TestCase):
    def test_loads_every_pattern_of_the_base_policy_with_its_id_as_the_label(self):
        loaded = bootstrap.load_secret_patterns()

        self.assertEqual([(p["regex"], p["id"]) for p in policy_patterns()], loaded)
        self.assertEqual(len(policy_patterns()), len(loaded))

    def test_every_loaded_expression_compiles(self):
        for regex, label in bootstrap.load_secret_patterns():
            with self.subTest(label):
                re.compile(regex)

    def test_a_sample_of_each_new_shape_is_found(self):
        patterns = bootstrap.load_secret_patterns()
        samples = {
            "aws-access-key": "ASIA" + "Q" * 16,
            "openai-api-key": "sk-svcacct-" + "a" * 60,
            "slack-token": "xapp-1-" + "A" * 11 + "-" + "2" * 13 + "-" + "a" * 20,
            "anthropic-api-key": "sk-ant-api03-" + "a" * 60,
        }
        for label, text in samples.items():
            with self.subTest(label):
                hits = [name for regex, name in patterns if re.search(regex, "+value = " + text)]
                self.assertEqual([label], hits)

    def test_a_missing_file_gives_no_patterns(self):
        with tempfile.TemporaryDirectory() as tmp:
            self.assertEqual([], bootstrap.load_secret_patterns(Path(tmp) / "missing.yml"))

    def test_a_policy_without_a_secret_scan_section_gives_no_patterns(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "policy.yml"
            path.write_text('gate:\n  advisoryOnly: true\nother:\n  - id: x\n    regex: "x+"\n')
            self.assertEqual([], bootstrap.load_secret_patterns(path))

    def test_a_degenerate_megabyte_line_is_scanned_quickly(self):
        line = "eyJ" * (1_000_000 // 3)
        started = time.perf_counter()
        for regex, _ in bootstrap.load_secret_patterns():
            re.search(regex, line)
        self.assertLess(time.perf_counter() - started, 1.0)


def write_policy(directory, body):
    path = Path(directory) / "policy.yml"
    path.write_text("secretScan:\n  enabled: true\n  severity: Blocker\n  patterns:\n" + body)
    return path


class BootstrapPolicyParser(unittest.TestCase):
    def read(self, body):
        with tempfile.TemporaryDirectory() as tmp:
            return bootstrap.read_secret_policy_lines(
                ("secretScan:\n  severity: Blocker\n  patterns:\n" + body).splitlines()
            )

    def test_double_single_and_plain_scalars_with_comments_and_quoted_ids(self):
        body = (
            '    - id: "one"\n      regex: "a[0-9]+" # comment\n'
            "    - id: 'two' # comment\n      regex: 'b[0-9]+'\n"
            "    - id: three\n      regex: c[0-9]+ # comment\n"
            "    - id: four\n      regex: 'it''s#x'\n"
        )
        patterns, entries, _ = self.read(body)
        self.assertEqual(4, entries)
        self.assertEqual(
            [("a[0-9]+", "one", "Blocker"), ("b[0-9]+", "two", "Blocker"), ("c[0-9]+", "three", "Blocker"), ("it's#x", "four", "Blocker")],
            patterns,
        )

    def test_a_hash_inside_quotes_is_kept(self):
        patterns, _, _ = self.read('    - id: x\n      regex: "a#b" # c\n')
        self.assertEqual([("a#b", "x", "Blocker")], patterns)

    def test_double_quoted_escapes_follow_yaml_for_backslash_and_quote_only(self):
        patterns, _, _ = self.read('    - id: x\n      regex: "a\\\\d\\"\\n\\d"\n')
        self.assertEqual('a\\d"\\n\\d', patterns[0][0])

    def test_an_entry_the_reader_cannot_parse_still_counts(self):
        patterns, entries, _ = self.read('    - id: x\n      regex: "unterminated\n    - id: y\n      regex: ok\n')
        self.assertEqual(2, entries)
        self.assertEqual([("ok", "y", "Blocker")], patterns)

    def test_each_pattern_keeps_its_own_severity_and_defaults_to_the_section_severity(self):
        patterns, _, _ = self.read("    - id: x\n      severity: Minor\n      regex: a\n    - id: y\n      regex: b\n")
        self.assertEqual([("a", "x", "Minor"), ("b", "y", "Blocker")], patterns)

    def test_a_nested_id_item_is_not_counted_as_a_pattern(self):
        body = (
            "    - id: x\n      regex: a\n      examples:\n        - id: ex\n          regex: nested\n"
            "    - id: y\n      regex: b\n      notes:\n      - id: compact-nested\n"
        )
        patterns, entries, _ = self.read(body)
        self.assertEqual(2, entries)
        self.assertEqual([("a", "x", "Blocker"), ("b", "y", "Blocker")], patterns)

    def test_an_entry_whose_first_key_is_not_id_is_read_and_counted(self):
        body = (
            "    - regex: a[0-9]+\n      id: first\n"
            "    - severity: Minor\n      regex: b\n      id: second # comment\n"
            "    - id: third\n      regex: c\n"
        )
        patterns, entries, _ = self.read(body)
        self.assertEqual(3, entries)
        self.assertEqual([("a[0-9]+", "first", "Blocker"), ("b", "second", "Minor"), ("c", "third", "Blocker")], patterns)

    def test_an_entry_in_flow_style_counts_without_being_read(self):
        patterns, entries, _ = self.read("    - id: x\n      regex: a\n    - {id: y, regex: b}\n")
        self.assertEqual(2, entries)
        self.assertEqual([("a", "x", "Blocker")], patterns)

    def test_the_list_may_sit_at_the_indentation_of_its_key(self):
        text = "secretScan:\n  patterns:\n  - regex: a\n    id: x\n  - id: y\n    regex: b\nother:\n  - id: z\n    regex: c\n"
        patterns, entries, _ = bootstrap.read_secret_policy_lines(text.splitlines())
        self.assertEqual(2, entries)
        self.assertEqual([("a", "x", "Blocker"), ("b", "y", "Blocker")], patterns)

    def test_severity_is_a_section_default_only_at_the_indentation_of_the_section_keys(self):
        nested = (
            "secretScan:\n  options:\n    severity: Minor\n  patterns:\n    - id: x\n      regex: a\n"
            "  excludePaths:\n    nested:\n      severity: Info\n"
        )
        self.assertEqual("Blocker", bootstrap.read_secret_policy_lines(nested.splitlines())[2])
        _, _, own = bootstrap.read_secret_policy_lines("secretScan:\n  severity: Major\n  patterns:\n    - id: x\n      regex: a\n".splitlines())
        self.assertEqual("Major", own)
        after = "secretScan:\n  patterns:\n    - id: x\n      regex: a\n  severity: Minor\n"
        self.assertEqual("Minor", bootstrap.read_secret_policy_lines(after.splitlines())[2])
        deep_after = "secretScan:\n  patterns:\n    - id: x\n      regex: a\n  other:\n    severity: Info\n"
        self.assertEqual("Blocker", bootstrap.read_secret_policy_lines(deep_after.splitlines())[2])

    def test_the_line_reader_equals_pyyaml_on_the_base_policy(self):
        patterns, entries, _ = bootstrap.read_secret_policy_lines(POLICY.read_text().splitlines())
        self.assertEqual(len(policy_patterns()), entries)
        self.assertEqual(
            [(p["regex"], p["id"], p.get("severity", "Blocker")) for p in policy_patterns()], patterns
        )

    def test_read_secret_policy_has_no_problem_for_the_base_policy(self):
        patterns, problem = bootstrap.read_secret_policy()
        self.assertIsNone(problem)
        self.assertEqual(len(policy_patterns()), len(patterns))


class BootstrapWithoutPyYaml(unittest.TestCase):
    def test_the_line_reader_alone_gives_the_same_patterns(self):
        with mock.patch.dict(sys.modules, {"yaml": None}):
            patterns, problem = bootstrap.read_secret_policy()
        self.assertIsNone(problem)
        self.assertEqual([(p["regex"], p["id"]) for p in policy_patterns()], [(r, i) for r, i, _ in patterns])


class BootstrapSecretFindings(unittest.TestCase):
    def jwt(self):
        return "eyJ" + "a" * 12 + ".eyJ" + "b" * 12 + "." + "c" * 12

    def test_the_jwt_pattern_is_reported_at_its_own_severity(self):
        with tempfile.TemporaryDirectory() as tmp:
            findings = run_bootstrap(POLICY, "token = " + self.jwt())
        scan = [f for f in findings if f[0] == "SECRET_SCAN"]
        self.assertEqual([("SECRET_SCAN", "Minor")], [(f[0], f[1]) for f in scan])
        self.assertIn("(jwt)", scan[0][2])
        self.assertFalse([f for f in findings if f[0] == "SECRET_PATTERN_CONFIG"])

    def test_a_blocker_pattern_is_reported_as_a_blocker(self):
        sample = "AKIA" + "Q" * 16
        with tempfile.TemporaryDirectory() as tmp:
            findings = run_bootstrap(POLICY, "key = " + sample)
        self.assertIn(("SECRET_SCAN", "Blocker"), [(f[0], f[1]) for f in findings])

    def test_a_count_mismatch_is_a_major_finding_and_the_builtin_list_still_scans(self):
        with tempfile.TemporaryDirectory() as tmp:
            policy = write_policy(tmp, '    - id: broken\n      regex: "unterminated\n    - id: ok\n      regex: "zzz[0-9]+"\n')
            findings = run_bootstrap(policy, "key = " + "AKIA" + "Q" * 16)
        config = [f for f in findings if f[0] == "SECRET_PATTERN_CONFIG"]
        self.assertEqual(["Major"], [f[1] for f in config])
        self.assertIn(("SECRET_SCAN", "Blocker"), [(f[0], f[1]) for f in findings])

    def test_zero_patterns_is_a_major_finding_and_the_builtin_list_still_scans(self):
        with tempfile.TemporaryDirectory() as tmp:
            policy = Path(tmp) / "policy.yml"
            policy.write_text("gate:\n  advisoryOnly: true\n")
            findings = run_bootstrap(policy, "key = " + "AKIA" + "Q" * 16)
        self.assertEqual(["Major"], [f[1] for f in findings if f[0] == "SECRET_PATTERN_CONFIG"])
        self.assertIn(("SECRET_SCAN", "Blocker"), [(f[0], f[1]) for f in findings])

    def test_a_missing_policy_file_is_a_major_finding(self):
        with tempfile.TemporaryDirectory() as tmp:
            findings = run_bootstrap(Path(tmp) / "missing.yml", "key = " + "AKIA" + "Q" * 16)
        self.assertEqual(["Major"], [f[1] for f in findings if f[0] == "SECRET_PATTERN_CONFIG"])


class BootstrapTestFileRegex(unittest.TestCase):
    def test_the_default_regex_matches_test_and_spec_files_only(self):
        regex = bootstrap.DEFAULT_TEST_FILE_REGEX
        for path in ("foo.test.ts", "src/a.spec.tsx", "x.test.js", "y.spec.jsx"):
            with self.subTest(path):
                self.assertTrue(re.search(regex, path))
        for path in ("footest.ts", "foo.ts", "test.ts", "foo.test.ts.bak", "foo.testXts"):
            with self.subTest(path):
                self.assertFalse(re.search(regex, path))

    def test_the_script_holds_no_doubled_backslash_regex(self):
        source = (ROOT / ".github/scripts/eip-bootstrap-review.py").read_text()
        self.assertNotIn("(\\\\.test", source)


if __name__ == "__main__":
    unittest.main()
