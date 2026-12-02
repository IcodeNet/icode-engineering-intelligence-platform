"""Tests for caller-workflow-change.py: parsing github.workflow_ref, matching changed paths, the banner and the outputs,
and the way the reusable workflow and the composite action call the script."""
import importlib.util
import os
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / ".github" / "scripts" / "caller-workflow-change.py"
spec = importlib.util.spec_from_file_location("caller_workflow_change", SCRIPT)
cwc = importlib.util.module_from_spec(spec)
spec.loader.exec_module(cwc)

CALLER = "acme-co/acme-orders-web/.github/workflows/eip.yml@refs/pull/12/merge"


class ParseWorkflowRef(unittest.TestCase):
    def test_pull_request_merge_ref(self):
        self.assertEqual(cwc.parse_workflow_ref(CALLER),
                         ("acme-co", "acme-orders-web", ".github/workflows/eip.yml", "refs/pull/12/merge"))

    def test_branch_ref_with_slashes_and_yaml_extension(self):
        parsed = cwc.parse_workflow_ref("acme-co/web.app/.github/workflows/review-pr.yaml@refs/heads/feat/x+y")
        self.assertEqual(parsed[2:], (".github/workflows/review-pr.yaml", "refs/heads/feat/x+y"))

    def test_malformed_values_are_rejected(self):
        for value in (
            "", None, 42,
            "acme-co/acme-orders-web/.github/workflows/eip.yml",              # no ref
            "acme-co/acme-orders-web/.github/workflows/eip.yml@main",         # ref is not a full ref
            "acme-co/acme-orders-web/.github/workflows/eip.yml@refs/heads/../x",
            "acme-co/acme-orders-web/.github/workflows/../eip.yml@refs/heads/main",
            "acme-co/acme-orders-web/.github/workflows/sub/eip.yml@refs/heads/main",
            "acme-co/acme-orders-web/workflows/eip.yml@refs/heads/main",
            "acme-co/acme-orders-web/.github/workflows/eip.txt@refs/heads/main",
            "acme-co/acme orders/.github/workflows/eip.yml@refs/heads/main",
            "acme-co/acme-orders-web/.github/workflows/e`id`.yml@refs/heads/main",
            "acme-co/acme-orders-web/.github/workflows/eip.yml@refs/heads/a;b",
            "acme-co/acme-orders-web/.github/workflows/eip.yml@refs/heads/a\nb",
            "acme-co/acme-orders-web/.github/workflows/eip.yml@refs/heads/a$(id)",
            "acme-co/acme-orders-web/.github/workflows/eip.yml@refs/heads/main\n::set-output",
            "a" * 400,
        ):
            self.assertIsNone(cwc.parse_workflow_ref(value), repr(value))


class MatchChanged(unittest.TestCase):
    CALLER_PATH = ".github/workflows/eip.yml"

    def kinds(self, changed, policy=""):
        return cwc.match_changed(changed, self.CALLER_PATH, policy)

    def test_caller_file(self):
        self.assertEqual(self.kinds(["src/a.cs", ".github/workflows/eip.yml"]), [(".github/workflows/eip.yml", "caller")])

    def test_other_workflow_and_policy_directory(self):
        self.assertEqual(self.kinds([".github/workflows/ci.yml", ".github/eip/policy.yml"]),
                         [(".github/workflows/ci.yml", "workflow"), (".github/eip/policy.yml", "policy")])

    def test_custom_policy_path(self):
        self.assertEqual(self.kinds(["config/eip.yml"], "./config/eip.yml"), [("config/eip.yml", "policy")])
        self.assertEqual(self.kinds(["config/eip.yml"], ""), [])

    def test_unrelated_and_lookalike_paths_do_not_match(self):
        for path in ("README.md", ".github/workflows", ".github/workflowsx/a.yml", ".github/eipx/policy.yml",
                     "docs/.github/workflows/eip.yml", ".github/CODEOWNERS", "src/.github/eip/policy.yml"):
            self.assertEqual(self.kinds([path]), [], path)

    def test_unsafe_policy_paths_are_ignored(self):
        for policy in ("/etc/passwd", "../x.yml", "a/../b.yml", "a//b.yml"):
            self.assertEqual(cwc.match_changed(["etc/passwd", "x.yml", "b.yml"], "", policy), [], policy)

    def test_unparsed_caller_still_checks_directories(self):
        self.assertEqual(cwc.match_changed([".github/workflows/x.yml"], "", ""), [(".github/workflows/x.yml", "workflow")])

    def test_caller_sorts_first(self):
        kinds = [k for _, k in self.kinds([".github/eip/p.yml", ".github/workflows/a.yml", ".github/workflows/eip.yml"])]
        self.assertEqual(kinds, ["caller", "workflow", "policy"])


class ChangedFileParsing(unittest.TestCase):
    def test_lines_and_quoted_paths(self):
        raw = 'a.txt\n".github/workflows/\\303\\251.yml"\n"with\\ttab.txt"\n'
        self.assertEqual(cwc.split_changed(raw), ["a.txt", ".github/workflows/é.yml", "with\ttab.txt"])

    def test_nul_separated(self):
        self.assertEqual(cwc.split_changed(b".github/eip/p.yml\x00src/a b.cs\x00"), [".github/eip/p.yml", "src/a b.cs"])

    def test_dot_slash_and_traversal_are_normalised_or_dropped(self):
        self.assertEqual(cwc.split_changed("./.github/eip/p.yml\n../x\n"), [".github/eip/p.yml"])


class Banner(unittest.TestCase):
    def test_caller_banner_names_the_file_and_the_risk(self):
        banner = cwc.build_banner([(".github/workflows/eip.yml", "caller")])
        self.assertIn("This pull request changes the workflow that runs EIP (`.github/workflows/eip.yml`).", banner)
        self.assertIn("comes from the pull request's own version of that workflow", banner)
        self.assertIn("review the workflow change before trusting the check", banner)
        self.assertIn("signal for reviewers, not a control", banner)
        self.assertIn("CODEOWNERS", banner)

    def test_other_files_banner(self):
        banner = cwc.build_banner([(".github/eip/policy.yml", "policy")])
        self.assertIn("changes files that run or configure EIP (`.github/eip/policy.yml`)", banner)

    def test_no_match_no_banner(self):
        self.assertEqual(cwc.build_banner([]), "")

    def test_odd_characters_cannot_break_out_of_the_code_span(self):
        banner = cwc.build_banner([(".github/workflows/a`b<img>\n::error::x.yml", "workflow")])
        self.assertNotIn("<img>", banner)
        self.assertNotIn("a`b", banner)
        self.assertEqual(len([line for line in banner.splitlines() if line.startswith("> **")]), 1)

    def test_long_lists_are_cut(self):
        banner = cwc.build_banner([(f".github/workflows/w{i}.yml", "workflow") for i in range(8)])
        self.assertIn("and 3 more", banner)


class RunScript(unittest.TestCase):
    def run_script(self, tmp, extra):
        out, banner = tmp / "out.txt", tmp / "banner.md"
        env = {"PATH": os.environ["PATH"], "GITHUB_OUTPUT": str(out), "EIP_BANNER_PATH": str(banner), **extra}
        result = subprocess.run(["python3", "-I", str(SCRIPT)], env=env, cwd=tmp, capture_output=True, text=True)
        values = dict(line.split("=", 1) for line in out.read_text().splitlines()) if out.exists() else {}
        return result, values, banner

    def test_listing_with_caller_change(self):
        with tempfile.TemporaryDirectory() as d:
            tmp = Path(d)
            (tmp / "files.txt").write_text("src/a.cs\n.github/workflows/eip.yml\n")
            result, values, banner = self.run_script(tmp, {"EIP_WORKFLOW_REF": CALLER, "EIP_CHANGED_FILES_PATH": str(tmp / "files.txt")})
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(values, {"caller-workflow-changed": "true", "caller-workflow-path": ".github/workflows/eip.yml"})
            self.assertIn("changes the workflow that runs EIP", banner.read_text())
            self.assertIn("::warning title=EIP caller workflow changed::", result.stdout)

    def test_listing_without_change_removes_a_stale_banner(self):
        with tempfile.TemporaryDirectory() as d:
            tmp = Path(d)
            (tmp / "files.txt").write_text("src/a.cs\nREADME.md\n")
            (tmp / "banner.md").write_text("stale")
            result, values, banner = self.run_script(tmp, {"EIP_WORKFLOW_REF": CALLER, "EIP_CHANGED_FILES_PATH": str(tmp / "files.txt")})
            self.assertEqual(values["caller-workflow-changed"], "false")
            self.assertFalse(banner.exists())

    def test_unparseable_ref_still_checks_directories(self):
        with tempfile.TemporaryDirectory() as d:
            tmp = Path(d)
            (tmp / "files.txt").write_text(".github/eip/policy.yml\n")
            result, values, banner = self.run_script(tmp, {"EIP_WORKFLOW_REF": "garbage;rm -rf /", "EIP_CHANGED_FILES_PATH": str(tmp / "files.txt")})
            self.assertEqual(values, {"caller-workflow-changed": "true", "caller-workflow-path": ""})
            self.assertIn("::notice title=EIP caller workflow::", result.stdout)

    def test_unknown_range_gives_an_empty_output(self):
        with tempfile.TemporaryDirectory() as d:
            result, values, banner = self.run_script(Path(d), {"EIP_WORKFLOW_REF": CALLER})
            self.assertEqual(result.returncode, 0)
            self.assertEqual(values["caller-workflow-changed"], "")
            self.assertIn("could not check whether this pull request changes the workflow that runs EIP", banner.read_text())

    def test_non_hex_shas_are_not_passed_to_git(self):
        with tempfile.TemporaryDirectory() as d:
            result, values, _ = self.run_script(Path(d), {"EIP_WORKFLOW_REF": CALLER, "EIP_BASE_SHA": "--output=x", "EIP_HEAD_SHA": "HEAD"})
            self.assertEqual(values["caller-workflow-changed"], "")
            self.assertFalse((Path(d) / "x").exists())

    def git(self, cwd, *args):
        subprocess.run(["git", "-c", "user.name=t", "-c", "user.email=t@example.test", *args], cwd=cwd, check=True, capture_output=True)

    def rev(self, cwd):
        return subprocess.run(["git", "rev-parse", "HEAD"], cwd=cwd, check=True, capture_output=True, text=True).stdout.strip()

    def test_git_range_sees_edit_delete_and_rename_away(self):
        with tempfile.TemporaryDirectory() as d:
            repo = Path(d)
            self.git(repo, "init", "-q")
            (repo / ".github/workflows").mkdir(parents=True)
            body = "name: eip\non: pull_request\njobs:\n  eip:\n    runs-on: ubuntu-latest\n    steps:\n      - run: echo one two three four five six\n"
            (repo / ".github/workflows/eip.yml").write_text(body)
            (repo / "README.md").write_text("x\n")
            self.git(repo, "add", "-A")
            self.git(repo, "commit", "-q", "-m", "base")
            base = self.rev(repo)
            # Rename away: git reports only the new name unless renames are switched off.
            self.git(repo, "mv", ".github/workflows/eip.yml", "docs-eip.yml")
            self.git(repo, "commit", "-q", "-m", "head")
            head = self.rev(repo)
            result, values, banner = self.run_script(repo, {"EIP_WORKFLOW_REF": CALLER, "EIP_BASE_SHA": base, "EIP_HEAD_SHA": head})
            self.assertEqual(values["caller-workflow-changed"], "true", result.stdout + result.stderr)
            self.assertIn(".github/workflows/eip.yml", banner.read_text())

    def test_file_named_like_the_base_commit_is_not_read_as_a_revision(self):
        with tempfile.TemporaryDirectory() as d:
            repo = Path(d)
            self.git(repo, "init", "-q")
            (repo / "README.md").write_text("x\n")
            self.git(repo, "add", "-A")
            self.git(repo, "commit", "-q", "-m", "base")
            base = self.rev(repo)
            (repo / base).write_text("a file named like the base commit\n")
            (repo / "README.md").write_text("y\n")
            self.git(repo, "add", "-A")
            self.git(repo, "commit", "-q", "-m", "head")
            head = self.rev(repo)
            _, values, banner = self.run_script(repo, {"EIP_WORKFLOW_REF": CALLER, "EIP_BASE_SHA": base, "EIP_HEAD_SHA": head})
            self.assertEqual(values["caller-workflow-changed"], "false")
            self.assertFalse(banner.exists())

    def test_a_stuck_git_command_times_out(self):
        with tempfile.TemporaryDirectory() as d:
            fake = Path(d) / "bin"
            fake.mkdir()
            (fake / "git").write_text("#!/bin/sh\nsleep 30\n")
            (fake / "git").chmod(0o755)
            old_path, old_timeout = os.environ["PATH"], cwc.GIT_TIMEOUT_SECONDS
            os.environ["PATH"] = f"{fake}:{old_path}"
            cwc.GIT_TIMEOUT_SECONDS = 1
            try:
                self.assertIsNone(cwc.list_changed("a" * 40, "b" * 40))
            finally:
                os.environ["PATH"], cwc.GIT_TIMEOUT_SECONDS = old_path, old_timeout

    def test_git_range_without_workflow_change(self):
        with tempfile.TemporaryDirectory() as d:
            repo = Path(d)
            self.git(repo, "init", "-q")
            (repo / "README.md").write_text("x\n")
            self.git(repo, "add", "-A")
            self.git(repo, "commit", "-q", "-m", "base")
            base = self.rev(repo)
            (repo / "README.md").write_text("y\n")
            self.git(repo, "commit", "-q", "-am", "head")
            head = self.rev(repo)
            _, values, banner = self.run_script(repo, {"EIP_WORKFLOW_REF": CALLER, "EIP_BASE_SHA": base, "EIP_HEAD_SHA": head})
            self.assertEqual(values["caller-workflow-changed"], "false")
            self.assertFalse(banner.exists())


class Wiring(unittest.TestCase):
    """The workflow and the action pass values through env only and keep the banner outside the checkout."""

    def test_workflow_step(self):
        text = (ROOT / ".github/workflows/eip-pr-review.yml").read_text()
        step = text[text.index("- name: Detect a change to the caller workflow"):text.index("- name: Prepare PR comment body")]
        self.assertIn("EIP_WORKFLOW_REF: ${{ github.workflow_ref }}", step)
        self.assertIn("EIP_BANNER_PATH: ${{ runner.temp }}/eip-caller-banner.md", step)
        self.assertIn("continue-on-error: true", step)
        run = step[step.index("run:"):]
        self.assertNotIn("${{", run)
        self.assertIn("timeout-minutes: 2", step)
        self.assertIn("caller-workflow-changed: ${{ steps.caller.outputs.caller-workflow-changed }}", text)
        self.assertIn("value: ${{ jobs.review.outputs.caller-workflow-changed }}", text)
        comment = text[text.index("- name: Prepare PR comment body"):]
        self.assertIn("EIP_CALLER_BANNER_PATH: ${{ runner.temp }}/eip-caller-banner.md", comment[:400])

    def test_action_step(self):
        text = (ROOT / "action.yml").read_text()
        step = text[text.index("- name: Detect a change to the caller workflow"):text.index("- name: Run Review Host")]
        self.assertIn("EIP_WORKFLOW_REF: ${{ github.workflow_ref }}", step)
        self.assertNotIn("${{", step[step.index("run:"):])
        self.assertIn("value: ${{ steps.caller.outputs.caller-workflow-changed }}", text)
        self.assertIn("EIP_CALLER_BANNER_PATH: ${{ runner.temp }}/eip-caller-banner.md", text)


if __name__ == "__main__":
    unittest.main()
