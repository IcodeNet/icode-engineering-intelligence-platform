"""Tests for the performance harness scripts under .github/scripts/perf: the synthetic repository generator and the budget check.

The generator runs with small counts (a few hundred files); the real run uses 20,000 files and 600 changed (eip-perf.yml).
Needs git and Python only, no .NET SDK.
"""
import importlib.util
import json
import os
import posixpath
import re
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
PERF = ROOT / ".github" / "scripts" / "perf"
GENERATOR = PERF / "make-synthetic-repo.py"
CHECKER = PERF / "check-perf-budget.py"


def load(path, name):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def git(repo, *args):
    return subprocess.run(["git", *args], cwd=repo, check=True, capture_output=True, text=True).stdout.strip()


class GeneratorTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.tmp.cleanup)

    def generate(self, name, **options):
        args = {"files": 240, "changed": 24, "seed": 7, "history-commits": 3, "importers": 8, "epoch": 1800000000}
        args.update(options)
        out = os.path.join(self.tmp.name, name)
        command = [sys.executable, "-I", str(GENERATOR), out]
        for key, value in args.items():
            command += [f"--{key}", str(value)]
        result = subprocess.run(command, capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        return out, json.loads(result.stdout)

    def test_same_seed_gives_the_same_tree_and_commits(self):
        _, first = self.generate("a")
        _, second = self.generate("b")
        self.assertEqual(first["headTree"], second["headTree"])
        self.assertEqual(first["baseTree"], second["baseTree"])
        self.assertEqual(first["headSha"], second["headSha"])

    def test_the_tree_does_not_depend_on_the_commit_dates(self):
        _, first = self.generate("c", epoch=1800000000)
        _, second = self.generate("d", epoch=1900000000)
        self.assertEqual(first["headTree"], second["headTree"])
        self.assertNotEqual(first["headSha"], second["headSha"])

    def test_another_seed_gives_another_tree(self):
        _, first = self.generate("e", seed=7)
        _, second = self.generate("f", seed=8)
        self.assertNotEqual(first["headTree"], second["headTree"])

    def test_the_counts_are_the_ones_asked_for(self):
        repo, summary = self.generate("g", files=300, changed=30)
        self.assertEqual(summary["files"], 300)
        self.assertEqual(len(git(repo, "ls-files").splitlines()), 300)
        self.assertEqual(summary["changedFiles"], 30)
        diff = git(repo, "diff", "--name-only", summary["baseSha"], summary["headSha"]).splitlines()
        self.assertEqual(len(diff), 30)
        self.assertEqual(sum(summary["filesByKind"].values()), 300)

    def test_every_language_is_present_and_most_files_are_source(self):
        _, summary = self.generate("h")
        kinds = summary["filesByKind"]
        for kind in ("ts", "cs", "py", "java", "md", "json"):
            self.assertGreater(kinds.get(kind, 0), 0, kind)
        source = sum(kinds[k] for k in ("ts", "cs", "py", "java"))
        self.assertGreaterEqual(source, 0.9 * summary["files"])

    def test_the_history_sits_between_the_first_commit_and_the_base(self):
        repo, summary = self.generate("i", **{"history-commits": 4})
        self.assertEqual(git(repo, "rev-list", "--count", summary["headSha"]), "6")  # initial import, 4 history commits, head
        self.assertEqual(git(repo, "rev-parse", summary["headSha"] + "~1"), summary["baseSha"])
        log = git(repo, "log", "--name-only", "--format=", summary["baseSha"], "--", *git(repo, "diff", "--name-only", summary["baseSha"], summary["headSha"]).splitlines()[:3])
        self.assertTrue(log, "the changed files have a history for hotspot churn")

    def test_the_changed_files_are_modified_and_the_rest_are_not(self):
        repo, summary = self.generate("j")
        status = git(repo, "diff", "--name-status", summary["baseSha"], summary["headSha"]).splitlines()
        self.assertTrue(all(line.startswith("M\t") for line in status), status[:3])

    def test_imports_resolve_to_files_of_the_tree(self):
        repo, summary = self.generate("k", files=400, changed=20, importers=10)
        files = set(git(repo, "ls-files").splitlines())
        by_class = {Path(f).stem: f for f in files if f.endswith((".java", ".cs"))}
        checked = {"ts": 0, "py": 0, "java": 0, "cs": 0}
        for path in sorted(files):
            text = Path(repo, path).read_text(encoding="utf-8")
            if path.endswith(".ts"):
                for spec in re.findall(r'from "(\.[^"]+)"', text):
                    checked["ts"] += 1
                    self.assertIn(posixpath.normpath(posixpath.join(posixpath.dirname(path), spec)) + ".ts", files, path)
            elif path.endswith(".py"):
                for module in re.findall(r"^from (\S+) import", text, re.M):
                    checked["py"] += 1
                    self.assertIn(module.replace(".", "/") + ".py", files, path)
            elif path.endswith(".java"):
                for qualified in re.findall(r"^import ([\w.]+);", text, re.M):
                    checked["java"] += 1
                    self.assertEqual("java/src/main/java/" + qualified.replace(".", "/") + ".java", by_class[qualified.rsplit(".", 1)[1]], path)
            elif path.endswith(".cs"):
                for qualified in re.findall(r"^using static ([\w.]+);", text, re.M):
                    checked["cs"] += 1
                    name = qualified.rsplit(".", 1)[1]
                    self.assertIn(name, by_class, path)
                    namespace = re.search(r"^namespace ([\w.]+);", Path(repo, by_class[name]).read_text(encoding="utf-8"), re.M).group(1)
                    self.assertEqual(qualified, f"{namespace}.{name}", path)
        for kind, count in checked.items():
            self.assertGreater(count, 0, f"no {kind} imports")

    def test_a_controlled_number_of_unchanged_files_import_a_changed_file(self):
        repo, summary = self.generate("l", files=400, changed=20, importers=10)
        changed = set(git(repo, "diff", "--name-only", summary["baseSha"], summary["headSha"]).splitlines())
        names = {Path(f).stem for f in changed if f.endswith((".ts", ".py", ".java", ".cs"))}
        importers = 0
        for path in git(repo, "ls-files").splitlines():
            if path in changed or not path.endswith((".ts", ".py", ".java", ".cs")):
                continue
            text = Path(repo, path).read_text(encoding="utf-8")
            if any(re.search(r"(?<![\w])" + re.escape(name) + r"(?![\w])", text) for name in names):
                importers += 1
        self.assertEqual(summary["importersOfChanged"], 10)
        self.assertEqual(importers, 10)

    def test_the_contents_of_a_file_differ_between_revisions_only_in_the_body(self):
        repo, summary = self.generate("s")
        name = next(n for n in git(repo, "diff", "--name-only", summary["baseSha"], summary["headSha"]).splitlines() if n.endswith((".ts", ".py", ".java", ".cs")))
        before = git(repo, "show", f"{summary['baseSha']}:{name}").splitlines()
        after = git(repo, "show", f"{summary['headSha']}:{name}").splitlines()
        self.assertEqual([l for l in before if l.startswith(("import ", "using ", "from ", "package ", "namespace "))],
                         [l for l in after if l.startswith(("import ", "using ", "from ", "package ", "namespace "))])
        self.assertGreater(len(after), len(before))

    def test_the_contents_hold_no_secret_shaped_value(self):
        repo, _ = self.generate("m")
        pattern = re.compile(r"AKIA[0-9A-Z]{16}|-----BEGIN|ghp_[A-Za-z0-9]{20}|(?i:password|secret|token|api[_-]?key)\s*[:=]")
        for path in git(repo, "ls-files").splitlines():
            self.assertIsNone(pattern.search(Path(repo, path).read_text(encoding="utf-8")), path)

    def test_a_non_empty_directory_and_bad_counts_are_refused(self):
        out = os.path.join(self.tmp.name, "n")
        os.makedirs(out)
        Path(out, "file.txt").write_text("x", encoding="utf-8")
        for args in ([out], [os.path.join(self.tmp.name, "o"), "--files", "5"], [os.path.join(self.tmp.name, "p"), "--changed", "0"],
                     [os.path.join(self.tmp.name, "q"), "--files", "50", "--changed", "51"]):
            result = subprocess.run([sys.executable, "-I", str(GENERATOR), *args], capture_output=True, text=True)
            self.assertNotEqual(result.returncode, 0, args)

    def test_all_files_are_changed_when_asked(self):
        repo, summary = self.generate("r", files=50, changed=50, importers=0, **{"history-commits": 0})
        self.assertEqual(summary["changedFiles"], 50)
        self.assertEqual(git(repo, "rev-list", "--count", summary["headSha"]), "2")


class BudgetCheckTests(unittest.TestCase):
    def setUp(self):
        self.module = load(CHECKER, "check_perf_budget")
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)

    def summary(self, host_ms=30000, analysed=590, changed=600, limits=None):
        return {
            "ChangedFileCount": changed, "AnalysedFileCount": analysed, "DiffLineCount": 1200, "GatePassed": True,
            "Cost": {"HostDurationMs": host_ms, "ArtefactBytes": 4096},
            "PluginOutcomes": [{"Name": "PrRisk", "Status": "success", "FindingCount": 3, "DurationMs": 12000},
                               {"Name": "SecretScan", "Status": "success", "FindingCount": 0, "DurationMs": 800}],
            "PrRiskMetrics": {"DimensionScores": [{"Name": "BlastRadius", "Level": "Low", "Summary": "~60 downstream importer(s) | of changed modules."}]},
            "Limits": limits or [],
        }

    def run_cli(self, summary, wall_ms, budget="120", expect="600"):
        path = Path(self.tmp.name, "run-summary.json")
        path.write_text(json.dumps(summary), encoding="utf-8")
        markdown = Path(self.tmp.name, "summary.md")
        result = subprocess.run([sys.executable, "-I", str(CHECKER), "--summary", str(path), "--wall-ms", str(wall_ms),
                                 "--budget-seconds", budget, "--expect-changed", expect, "--markdown", str(markdown)],
                                capture_output=True, text=True)
        return result, markdown.read_text(encoding="utf-8") if markdown.exists() else ""

    def test_a_run_inside_the_budget_passes_and_reports_the_timings(self):
        result, markdown = self.run_cli(self.summary(), 41000)
        self.assertEqual(result.returncode, 0, result.stdout)
        self.assertIn("within budget", markdown)
        self.assertIn("41.0 s", markdown)
        self.assertIn("Cost.HostDurationMs", markdown)
        self.assertIn("| Files analysed | 590 |", markdown)
        self.assertIn("None recorded.", markdown)
        self.assertIn("PrRisk", markdown)

    def test_a_wall_time_over_the_budget_fails(self):
        result, markdown = self.run_cli(self.summary(), 121000)
        self.assertEqual(result.returncode, 1)
        self.assertIn("::error title=EIP performance budget::The host process took 121.0 s", result.stdout)
        self.assertIn("over budget", markdown)

    def test_a_host_duration_over_the_budget_fails(self):
        result, _ = self.run_cli(self.summary(host_ms=130000), 50000)
        self.assertEqual(result.returncode, 1)
        self.assertIn("Cost.HostDurationMs is 130.0 s", result.stdout)

    def test_the_budget_is_inclusive(self):
        result, _ = self.run_cli(self.summary(host_ms=120000), 120000)
        self.assertEqual(result.returncode, 0, result.stdout)

    def test_a_run_that_analysed_nothing_fails(self):
        result, _ = self.run_cli(self.summary(analysed=0), 1000)
        self.assertEqual(result.returncode, 1)
        self.assertIn("analysed no files", result.stdout)

    def test_the_blast_radius_scan_must_have_found_importers_below_the_cap(self):
        def with_summary(text):
            data = self.summary()
            data["PrRiskMetrics"]["DimensionScores"][0]["Summary"] = text
            return data
        for text in ("~1 downstream importer(s) of changed modules.", "~99 downstream importer(s) of changed modules."):
            result, _ = self.run_cli(with_summary(text), 1000)
            self.assertEqual(result.returncode, 0, text + result.stdout)
        for text in ("~0 downstream importer(s) of changed modules.", "~100 downstream importer(s) of changed modules.",
                     "~250 downstream importer(s) of changed modules.", "no count here"):
            result, markdown = self.run_cli(with_summary(text), 1000)
            self.assertEqual(result.returncode, 1, text)
            self.assertTrue("blast radius scan found" in markdown or "no importer count" in markdown, text)

    def test_a_summary_without_a_blast_radius_dimension_fails(self):
        data = self.summary()
        data["PrRiskMetrics"]["DimensionScores"] = []
        result, markdown = self.run_cli(data, 1000)
        self.assertEqual(result.returncode, 1)
        self.assertIn("no importer count", markdown)

    def test_a_run_far_below_the_intended_size_fails(self):
        result, _ = self.run_cli(self.summary(analysed=100), 1000)
        self.assertEqual(result.returncode, 1)
        self.assertIn("not the intended size", result.stdout)

    def test_limits_are_listed_with_their_text_escaped(self):
        limits = [{"Area": "PrRisk.BlastRadius", "Kind": "cap", "Detail": "Stopped | at the limit.", "Count": 20000}]
        result, markdown = self.run_cli(self.summary(limits=limits), 1000)
        self.assertEqual(result.returncode, 0)
        self.assertIn("### Limits (1)", markdown)
        self.assertIn("| PrRisk.BlastRadius | cap | 20000 | Stopped \\| at the limit. |", markdown)

    def test_a_time_limit_that_stopped_work_fails_the_run(self):
        limits = [{"Area": "PrRisk.BlastRadius", "Kind": "timeout", "Detail": "The importer scan stopped at its time budget.", "Count": 900}]
        result, _ = self.run_cli(self.summary(limits=limits), 1000)
        self.assertEqual(result.returncode, 1)
        self.assertIn("A time limit stopped work in: PrRisk.BlastRadius", result.stdout)

    def test_a_cap_is_reported_without_failing_the_run(self):
        limits = [{"Area": "PrRisk.BlastRadius", "Kind": "cap", "Detail": "The scan stopped at its limit.", "Count": 20000}]
        result, _ = self.run_cli(self.summary(limits=limits), 1000)
        self.assertEqual(result.returncode, 0, result.stdout)

    def test_a_plugin_that_did_not_succeed_fails_the_run(self):
        summary = self.summary()
        summary["PluginOutcomes"][0]["Status"] = "timeout"
        result, _ = self.run_cli(summary, 1000)
        self.assertEqual(result.returncode, 1)
        self.assertIn("did not succeed: PrRisk", result.stdout)

    def test_an_unreadable_summary_is_an_input_error(self):
        result = subprocess.run([sys.executable, "-I", str(CHECKER), "--summary", os.path.join(self.tmp.name, "missing.json"),
                                 "--wall-ms", "1", "--budget-seconds", "10"], capture_output=True, text=True)
        self.assertEqual(result.returncode, 2)

    def test_a_missing_host_duration_fails(self):
        summary = self.summary()
        del summary["Cost"]
        result, _ = self.run_cli(summary, 1000)
        self.assertEqual(result.returncode, 1)
        self.assertIn("no Cost.HostDurationMs", result.stdout)


if __name__ == "__main__":
    unittest.main()
