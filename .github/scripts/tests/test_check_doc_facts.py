"""Tests for check-doc-facts.py: the real repository passes, and each fact group fails when a doc or a source drifts.

Each test copies the files the guard reads into a temporary tree, changes one thing and checks the message.
"""

import contextlib
import importlib.util
import io
import shutil
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
SPEC = importlib.util.spec_from_file_location("check_doc_facts", HERE.parent / "check-doc-facts.py")
facts = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(facts)

COPIED = ["README.md", "AGENTS.md", "CHANGELOG.md", "docs", "action.yml", ".github/workflows/eip-pr-review.yml", ".github/workflows/eip-findings-to-workitems.yml",
          facts.REPO_HEALTH_WORKFLOW, facts.REPO_HEALTH_DOC, facts.DASHBOARD_ISSUE_WORKFLOW, facts.DASHBOARD_CONTROLS_WORKFLOW,
          "review-host/VERIFICATION.md", "review-host/policy/policy.schema.json",
          facts.ARTIFACT_WRITER, facts.RUN_SUMMARY_WRITER, facts.DASHBOARD_WRITER, facts.BASELINE_STORE, facts.TREND_AGGREGATE, facts.TREND_OUTCOMES, facts.TREND_DELIVERY, facts.REPO_HEALTH_FLOW, facts.CONTROLS_ACT, facts.POLICY_STARTER, facts.DECISIONS_WRITER, facts.AI_AUDIT, facts.AI_FACTORY, "schemas"]


class Tree:
    def __init__(self, test):
        self.root = Path(tempfile.mkdtemp())
        test.addCleanup(shutil.rmtree, self.root, True)
        for rel in COPIED:
            src, dst = REPO / rel, self.root / rel
            dst.parent.mkdir(parents=True, exist_ok=True)
            if src.is_dir():
                shutil.copytree(src, dst)
            else:
                shutil.copy(src, dst)

    def edit(self, rel, old, new, count=1):
        path = self.root / rel
        text = path.read_text(encoding="utf-8")
        assert old in text, f"{old!r} not in {rel}"
        path.write_text(text.replace(old, new, count), encoding="utf-8")

    def problems(self):
        return facts.run(self.root)


class FactsGuardTests(unittest.TestCase):
    def test_the_repository_agrees_with_its_code(self):
        self.assertEqual(facts.run(REPO), [])

    def test_main_reports_and_exits_zero_on_a_clean_tree(self):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            self.assertEqual(facts.main(["--root", str(REPO)]), 0)
        self.assertIn("0 problem(s)", out.getvalue())

    def test_stale_findings_schema_is_reported_with_file_and_line(self):
        tree = Tree(self)
        tree.edit("README.md", "(schema v1.7,", "(schema v1.3,")
        problems = tree.problems()
        self.assertEqual(len(problems), 1)
        self.assertRegex(problems[0], r"^README\.md:\d+: findings\.json is documented as schema 1\.3")

    def test_stale_run_summary_schema_is_reported(self):
        tree = Tree(self)
        tree.edit("README.md", "(schema 1.10, with an `Ai`", "(schema 1.2, with an `Ai`")
        self.assertTrue(any("run-summary.json is documented as schema 1.2" in p for p in tree.problems()))

    def test_since_and_or_later_mentions_pass_unless_newer_than_the_code(self):
        tree = Tree(self)
        tree.edit("README.md", "(schema v1.7,", "(since schema 1.2, schema 1.3 or later,")
        self.assertEqual(tree.problems(), [])
        tree.edit("README.md", "since schema 1.2", "since schema 1.11")
        self.assertTrue(any("newer than" in p for p in tree.problems()))

    def test_stale_version_in_the_artefact_schemas_table_is_reported(self):
        tree = Tree(self)
        tree.edit("docs/artefact-schemas.md", "run-summary.schema.json) | 1.10 |", "run-summary.schema.json) | 1.7 |")
        problems = tree.problems()
        self.assertTrue(any(p.startswith("docs/artefact-schemas.md:") and "run-summary.json is listed as schema version 1.7" in p for p in problems), problems)

    def test_missing_row_in_the_artefact_schemas_table_is_reported(self):
        tree = Tree(self)
        tree.edit("docs/artefact-schemas.md", "| `dashboard-record.json` |", "| `dashboard-record-file` |")
        self.assertIn("docs/artefact-schemas.md: the artefact table has no row for dashboard-record.json", tree.problems())

    def test_workitems_workflow_input_missing_from_the_docs_is_reported(self):
        tree = Tree(self)
        tree.edit("docs/cross-repo-consumption.md", "| `work-item-type` | `Bug` |", "| `work-item-kind` | `Bug` |")
        problems = tree.problems()
        self.assertTrue(any("workflow input `work-item-type` is not in the input table of section 14" in p for p in problems), problems)
        self.assertTrue(any("documents workflow input `work-item-kind`" in p for p in problems), problems)

    def test_workitems_workflow_secret_missing_from_the_docs_is_reported(self):
        tree = Tree(self)
        tree.edit("docs/cross-repo-consumption.md", "| `azure-devops-pat` | Azure DevOps token with the scope **Work Items: Read & write**", "| `ado-pat` | Azure DevOps token with the scope **Work Items: Read & write**")
        problems = tree.problems()
        self.assertTrue(any("workflow secret `azure-devops-pat` is not in the secret table of section 14" in p for p in problems), problems)

    def test_a_call_of_the_workitems_workflow_with_an_unknown_key_is_reported(self):
        tree = Tree(self)
        tree.edit("docs/integrations.md", "      target: issues\n", "      target: issues\n      bogus-input: x\n")
        self.assertTrue(any("passes with `bogus-input`" in p for p in tree.problems()))

    def test_repo_health_input_missing_from_its_inputs_table_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.REPO_HEALTH_DOC, "| `close-previous` |", "| `close-old` |")
        problems = tree.problems()
        self.assertTrue(any("workflow input `close-previous` is not in the Inputs table" in p for p in problems), problems)
        self.assertTrue(any("documents workflow input `close-old`" in p for p in problems), problems)

    def test_a_call_of_the_repo_health_workflow_with_an_unknown_key_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.REPO_HEALTH_TEMPLATE, "      eip-ref: <sha>\n", "      eip-ref: <sha>\n      no-such-input: x\n")
        problems = tree.problems()
        self.assertTrue(any(p.startswith("docs/repo-health-template.yml:") and "passes with `no-such-input`" in p for p in problems), problems)

    def test_dashboard_issue_input_drift_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.DASHBOARD_ISSUE_DOC, "| `pin` |", "| `pin-issue` |")
        tree.edit(facts.DASHBOARD_ISSUE_TEMPLATE, "      eip-ref: <sha>\n", "      eip-ref: <sha>\n      no-such-input: x\n")
        problems = tree.problems()
        self.assertTrue(any("workflow input `pin` is not in the Inputs table of docs/dashboard-issue.md" in p for p in problems), problems)
        self.assertTrue(any("documents workflow input `pin-issue`" in p for p in problems), problems)
        self.assertTrue(any(p.startswith("docs/dashboard-issue-template.yml:") and "passes with `no-such-input`" in p for p in problems), problems)

    def test_ignore_marker_silences_a_historical_line(self):
        tree = Tree(self)
        tree.edit("README.md", "(schema v1.7,", "(schema v1.0, <!-- facts: ignore -->")
        self.assertEqual(tree.problems(), [])

    def test_changelog_is_not_scanned(self):
        tree = Tree(self)
        heading = next(line for line in (REPO / "CHANGELOG.md").read_text(encoding="utf-8").splitlines() if line.startswith("## [") and line[4].isdigit())
        (tree.root / "CHANGELOG.md").write_text(f"{heading}\n\n`findings.json` schema 1.0\n", encoding="utf-8")
        self.assertEqual(tree.problems(), [])

    def latest(self):
        version, _ = facts.latest_release(REPO)
        return version

    def test_template_pins_name_the_latest_release(self):
        version = self.latest()
        for relpath, workflow in facts.TEMPLATE_PINS:
            text = (REPO / relpath).read_text(encoding="utf-8")
            self.assertIn(f"/.github/workflows/{workflow}@", text, relpath)
            self.assertRegex(text, rf"{workflow}@\S+\s+# v{version.replace('.', '[.]')}\n", relpath)

    def test_a_stale_repo_health_template_pin_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.REPO_HEALTH_TEMPLATE, f"# v{self.latest()}\n", "# v1.0.0\n")
        problems = tree.problems()
        self.assertTrue(any(p.startswith("docs/repo-health-template.yml:") and "names v1.0.0" in p and f"is {self.latest()}" in p for p in problems), problems)

    def test_a_placeholder_version_comment_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.REPO_HEALTH_TEMPLATE, f"# v{self.latest()}\n", "# vX.Y.Z\n")
        self.assertTrue(any(p.startswith("docs/repo-health-template.yml:") and "names vX.Y.Z" in p for p in tree.problems()))

    def test_a_missing_version_comment_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.REPO_HEALTH_TEMPLATE, f" # v{self.latest()}\n", "\n")
        self.assertTrue(any(p.startswith("docs/repo-health-template.yml:") and "has no release version comment" in p for p in tree.problems()))

    def test_a_stale_pin_in_the_repo_health_readme_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.REPO_HEALTH_DOC, f"eip-repo-health.yml@<sha> # v{self.latest()}", "eip-repo-health.yml@<sha> # v1.0.0")
        self.assertTrue(any(p.startswith(f"{facts.REPO_HEALTH_DOC}:") and "names v1.0.0" in p for p in tree.problems()))

    def test_a_stale_dashboard_template_pin_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.DASHBOARD_TEMPLATE, f"# v{self.latest()}\n", "# v1.0.0\n")
        self.assertTrue(any(p.startswith(f"{facts.DASHBOARD_TEMPLATE}:") and "names v1.0.0" in p for p in tree.problems()))

    def test_a_stale_baseline_command_template_pin_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.BASELINE_COMMAND_TEMPLATE, f"# v{self.latest()}\n", "# v1.0.0\n")
        problems = tree.problems()
        self.assertTrue(any(p.startswith(f"{facts.BASELINE_COMMAND_TEMPLATE}:") and "eip-baseline-command.yml names v1.0.0" in p for p in problems), problems)

    def test_a_stale_pin_in_the_baseline_decisions_example_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.BASELINE_DECISIONS_DOC, f"eip-baseline-command.yml@0123456789abcdef0123456789abcdef01234567 # v{self.latest()}", "eip-baseline-command.yml@0123456789abcdef0123456789abcdef01234567 # v1.0.0")
        problems = tree.problems()
        self.assertTrue(any(p.startswith(f"{facts.BASELINE_DECISIONS_DOC}:") and "names v1.0.0" in p for p in problems), problems)

    def test_a_stale_dashboard_issue_template_pin_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.DASHBOARD_ISSUE_TEMPLATE, f"eip-dashboard-issue.yml@<sha> # v{self.latest()}\n", "eip-dashboard-issue.yml@<sha> # v1.0.0\n")
        problems = tree.problems()
        self.assertTrue(any(p.startswith(f"{facts.DASHBOARD_ISSUE_TEMPLATE}:") and "eip-dashboard-issue.yml names v1.0.0" in p for p in problems), problems)

    def test_a_placeholder_in_the_dashboard_issue_template_pin_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.DASHBOARD_ISSUE_TEMPLATE, f"eip-dashboard-issue.yml@<sha> # v{self.latest()}\n", "eip-dashboard-issue.yml@<sha> # <release tag>\n")
        problems = tree.problems()
        self.assertTrue(any(p.startswith(f"{facts.DASHBOARD_ISSUE_TEMPLATE}:") and "has no release version comment" in p for p in problems), problems)

    def test_a_stale_fix_command_template_pin_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.FIX_COMMAND_TEMPLATE, f"# v{self.latest()}\n", "# v1.0.0\n")
        problems = tree.problems()
        self.assertTrue(any(p.startswith(f"{facts.FIX_COMMAND_TEMPLATE}:") and "eip-fix-command.yml names v1.0.0" in p for p in problems), problems)

    def test_a_stale_eip_version_in_the_fix_command_template_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.FIX_COMMAND_TEMPLATE, f"eip-version: v{self.latest()}\n", "eip-version: v1.0.0\n")
        problems = tree.problems()
        self.assertTrue(any(p.startswith(f"{facts.FIX_COMMAND_TEMPLATE}:") and "eip-version is v1.0.0" in p for p in problems), problems)

    def test_a_stale_pin_in_the_fork_comment_caller_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.FORK_COMMENT_DOC, f"eip-publish-fork-comment.yml@0123456789abcdef0123456789abcdef01234567 # v{self.latest()}", "eip-publish-fork-comment.yml@0123456789abcdef0123456789abcdef01234567 # v1.0.0")
        problems = tree.problems()
        self.assertTrue(any(p.startswith(f"{facts.FORK_COMMENT_DOC}:") and "eip-publish-fork-comment.yml names v1.0.0" in p for p in problems), problems)

    def test_a_new_release_heading_requires_new_template_pins(self):
        tree = Tree(self)
        tree.edit("CHANGELOG.md", "## [Unreleased]\n", "## [Unreleased]\n\n## [99.0.0]\n")
        problems = [p for p in tree.problems() if "the latest release in CHANGELOG.md" in p]
        self.assertEqual(len(problems), len(facts.TEMPLATE_PINS) + len(facts.TEMPLATE_VERSIONS), problems)
        self.assertTrue(all("is 99.0.0" in p or "is v99.0.0" in p for p in problems), problems)

    def test_the_ignore_marker_silences_a_template_pin(self):
        tree = Tree(self)
        tree.edit(facts.REPO_HEALTH_DOC, f"eip-repo-health.yml@<sha> # v{self.latest()}", "eip-repo-health.yml@<sha> # v1.0.0 <!-- facts: ignore -->")
        self.assertEqual(tree.problems(), [])

    def test_a_changelog_without_a_versioned_heading_is_a_problem(self):
        tree = Tree(self)
        (tree.root / "CHANGELOG.md").write_text("# Changelog\n\n## [Unreleased]\n", encoding="utf-8")
        self.assertTrue(any(p.startswith("CHANGELOG.md") and "versioned heading" in p for p in tree.problems()))

    def test_a_template_without_its_call_is_a_problem(self):
        tree = Tree(self)
        tree.edit(facts.DASHBOARD_TEMPLATE, "eip-dashboard-aggregate.yml@", "eip-dashboard-other.yml@")
        self.assertTrue(any(p.startswith(facts.DASHBOARD_TEMPLATE) and "cannot extract the `uses:` line" in p for p in tree.problems()))

    def test_undocumented_workflow_input_and_unknown_documented_input(self):
        tree = Tree(self)
        tree.edit(facts.CONSUMPTION_DOC, "`baseline-retention-days` | `30`", "`baseline-retention-dayz` | `30`")
        problems = tree.problems()
        self.assertTrue(any("input `baseline-retention-days` is not documented" in p for p in problems))
        self.assertTrue(any("documents workflow input `baseline-retention-dayz`" in p for p in problems))

    def test_undocumented_workflow_output_is_reported(self):
        tree = Tree(self)
        tree.edit(facts.CONSUMPTION_DOC, "`merge-risk-sha`", "`merge-risk-commit`", count=50)
        problems = tree.problems()
        self.assertTrue(any(p.startswith(facts.WORKFLOW) and "workflow output `merge-risk-sha` is not documented" in p for p in problems), problems)

    def test_deprecated_input_missing_from_the_deprecated_section(self):
        tree = Tree(self)
        tree.edit(facts.CONSUMPTION_DOC, "`secret-regex-overrides`.", "`secret-regex-override`.")
        self.assertTrue(any("`secret-regex-overrides` is deprecated" in p for p in tree.problems()))

    def test_unknown_with_key_in_a_workflow_call_example(self):
        tree = Tree(self)
        tree.edit("docs/workflow-template.yml", "    with:\n", "    with:\n      no-such-input: true\n")
        self.assertTrue(any("passes with `no-such-input`" in p for p in tree.problems()))

    def test_undocumented_secret(self):
        tree = Tree(self)
        tree.edit(facts.CONSUMPTION_DOC, "`baseline-token`", "`baseline-tokn`", count=10)
        self.assertTrue(any("secret `baseline-token` is not documented" in p for p in tree.problems()))

    def test_action_input_and_output_drift(self):
        tree = Tree(self)
        tree.edit(facts.CONSUMPTION_DOC, "| `build-comment` |", "| `build-comments` |")
        tree.edit(facts.CONSUMPTION_DOC, "| `policy-source-used` |", "| `policy-source-usd` |")
        problems = "\n".join(tree.problems())
        self.assertIn("action input `build-comment` is not in the inputs table", problems)
        self.assertIn("documents action input `build-comments`", problems)
        self.assertIn("action output `policy-source-used` is not in the outputs table", problems)

    def test_reason_code_missing_and_extra(self):
        tree = Tree(self)
        tree.edit(facts.AI_AUDIT, 'Timeout = "timeout";', 'Timeout = "timed-out";')
        problems = "\n".join(tree.problems())
        self.assertIn("reason code `timed-out` (Timeout) is not documented", problems)
        self.assertIn("documents reason `timeout`", problems)

    def test_policy_section_drift_both_ways(self):
        tree = Tree(self)
        tree.edit(facts.COOKBOOK_DOC, "`ingest`, ", "`bogus`, ")
        problems = "\n".join(tree.problems())
        self.assertIn("lacks `ingest`", problems)
        self.assertIn("names `bogus`", problems)

    def test_provider_env_var_and_name_drift(self):
        tree = Tree(self)
        tree.edit(facts.PROVIDERS_DOC, "| `anthropic` | `anthropic-api-key` | `ANTHROPIC_API_KEY` |", "| `anthropic` | `anthropic-api-key` | `CLAUDE_API_KEY` |")
        problems = "\n".join(tree.problems())
        self.assertIn("`anthropic` reads ['ANTHROPIC_API_KEY']", problems)

    def test_unknown_provider_written_in_a_doc(self):
        tree = Tree(self)
        (tree.root / "docs" / "extra.md").write_text("Set `ai.provider: mistral` here.\n", encoding="utf-8")
        self.assertTrue(any("docs/extra.md:1" in p and "mistral" in p for p in tree.problems()))

    def test_new_provider_in_code_must_be_documented(self):
        tree = Tree(self)
        tree.edit(facts.AI_FACTORY, "AzureOpenAi, OpenAi, OpenAiCompatible, Anthropic, Ollama]", "AzureOpenAi, OpenAi, OpenAiCompatible, Anthropic]")
        self.assertTrue(any("lists provider `ollama`, which" in p for p in tree.problems()))

    def test_unextractable_fact_names_the_file(self):
        tree = Tree(self)
        tree.edit(facts.ARTIFACT_WRITER, 'SchemaVersion = "1.7"', "SchemaVersion = Compute()")
        problems = tree.problems()
        self.assertTrue(any(p.startswith(facts.ARTIFACT_WRITER) and "cannot extract" in p for p in problems), problems)

    def test_a_constant_split_over_two_lines_is_not_skipped_silently(self):
        tree = Tree(self)
        tree.edit(facts.AI_AUDIT, 'public const string Timeout = "timeout";', 'public const string Timeout =\n        "timeout";')
        problems = tree.problems()
        self.assertTrue(any(p.startswith(facts.AI_AUDIT) and "cannot extract every `const string`" in p for p in problems), problems)

    def test_missing_source_file_is_a_problem_not_a_skip(self):
        tree = Tree(self)
        (tree.root / facts.AI_AUDIT).unlink()
        self.assertTrue(any(p.startswith(facts.AI_AUDIT) and "missing" in p for p in tree.problems()))

    def test_unextractable_doc_table_names_the_file(self):
        tree = Tree(self)
        tree.edit(facts.TROUBLESHOOTING_DOC, "| `Ai.Reason` |", "| Reason |", count=2)
        self.assertTrue(any(p.startswith(facts.TROUBLESHOOTING_DOC) and "cannot extract" in p for p in tree.problems()))

    def test_schema_file_version_must_match_the_writer(self):
        tree = Tree(self)
        tree.edit("schemas/findings.schema.json", '"x-eip-schemaVersion": "1.7"', '"x-eip-schemaVersion": "1.3"')
        problems = tree.problems()
        self.assertEqual(len(problems), 1, problems)
        self.assertRegex(problems[0], r"^schemas/findings\.schema\.json: x-eip-schemaVersion is '1\.3'; .*ArtifactWriter\.cs:\d+ writes '1\.7'")

    def test_routing_schema_follows_the_findings_constant(self):
        tree = Tree(self)
        tree.edit(facts.ARTIFACT_WRITER, 'SchemaVersion = "1.7"', 'SchemaVersion = "1.8"')
        problems = [p for p in tree.problems() if p.startswith("schemas/")]
        self.assertEqual(sorted(p.split(":")[0] for p in problems), ["schemas/findings.schema.json", "schemas/routing.schema.json"])

    def test_run_summary_and_baseline_schema_versions_follow_their_own_constants(self):
        tree = Tree(self)
        tree.edit(facts.RUN_SUMMARY_WRITER, 'SchemaVersion = "1.10"', 'SchemaVersion = "1.11"')
        tree.edit(facts.BASELINE_STORE, 'SchemaVersion = "1.0"', 'SchemaVersion = "1.1"')
        files = sorted(p.split(":")[0] for p in tree.problems() if p.startswith("schemas/"))
        self.assertEqual(files, ["schemas/baseline.schema.json", "schemas/run-summary.schema.json"])

    def test_trend_report_schema_version_follows_the_aggregator(self):
        tree = Tree(self)
        tree.edit(facts.TREND_AGGREGATE, 'REPORT_SCHEMA_VERSION = "1.2"', 'REPORT_SCHEMA_VERSION = "1.3"')
        problems = tree.problems()
        self.assertEqual(sorted(p.split(":")[0] for p in problems), ["docs/artefact-schemas.md", "docs/schema-versioning.md", "docs/wiki/Trend-report.md"], problems)
        self.assertRegex(problems[0], r"trend-report\.json is documented as schema 1\.2; .*aggregate\.py:\d+ writes 1\.3")

    def test_versioning_page_follows_every_constant(self):
        for rel, old, new, name in (
            (facts.ARTIFACT_WRITER, 'SchemaVersion = "1.7"', 'SchemaVersion = "1.8"', "findings.json"),
            (facts.RUN_SUMMARY_WRITER, 'SchemaVersion = "1.10"', 'SchemaVersion = "1.11"', "run-summary.json"),
            (facts.BASELINE_STORE, 'SchemaVersion = "1.0"', 'SchemaVersion = "1.1"', "baseline.json"),
            (facts.TREND_OUTCOMES, 'SCHEMA_VERSION = "1.0"', 'SCHEMA_VERSION = "1.1"', "outcomes.json"),
            (facts.TREND_DELIVERY, 'SCHEMA_VERSION = "1.0"', 'SCHEMA_VERSION = "1.1"', "delivery.json"),
            (facts.POLICY_STARTER, 'schemaVersion: "1.0"', 'schemaVersion: "1.1"', "policy.yml"),
            (facts.DECISIONS_WRITER, 'SCHEMA_VERSION = "1.1"', 'SCHEMA_VERSION = "1.2"', "baseline-decisions.json"),
            (facts.REPO_HEALTH_FLOW, 'SCHEMA_VERSION = "1.5"', 'SCHEMA_VERSION = "1.6"', "repo-health-week.json"),
        ):
            with self.subTest(name):
                tree = Tree(self)
                tree.edit(rel, old, new)
                problems = [p for p in tree.problems() if p.startswith("docs/schema-versioning.md")]
                self.assertTrue(any(f"{name} is documented as version" in p for p in problems), problems)

    def test_versioning_page_needs_a_row_per_artefact(self):
        tree = Tree(self)
        text = (tree.root / "docs/schema-versioning.md").read_text(encoding="utf-8")
        row = next(line for line in text.splitlines() if line.startswith("| `delivery.json`"))
        tree.edit("docs/schema-versioning.md", row + "\n", "")
        self.assertIn("docs/schema-versioning.md: the version table has no row for delivery.json", tree.problems())

    def test_schema_id_must_name_its_path(self):
        tree = Tree(self)
        tree.edit("schemas/baseline.schema.json", "/master/schemas/baseline.schema.json", "/main/schemas/baseline.schema.json")
        self.assertTrue(any(p.startswith("schemas/baseline.schema.json: $id is") for p in tree.problems()))

    def test_a_missing_schema_file_is_a_problem(self):
        tree = Tree(self)
        (tree.root / "schemas" / "routing.schema.json").unlink()
        self.assertIn("schemas/routing.schema.json: the published schema of routing.json is missing", tree.problems())


if __name__ == "__main__":
    unittest.main()
