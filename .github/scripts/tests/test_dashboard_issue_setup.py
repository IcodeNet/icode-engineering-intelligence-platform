"""Tests for the EIP version currency and setup checks of the dashboard issue (step 3 of
docs/design/eip-dashboard-issue.md): .github/scripts/eip_dashboard_setup.py and its use in eip-dashboard-issue.py.
Parsing of hostile workflow lines, several callers, a missing or mismatched version comment, the permission
comparison, the semantic version comparison with prereleases left out, the reading through a fake GitHub client, the
rendered sections and the "Needs you now" lines. Synthetic names only (acme-co/acme-orders-web, acme-co/eip)."""
import base64
import datetime
import importlib.util
import json
import os
import re
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("eip_dashboard_issue", HERE.parent / "eip-dashboard-issue.py")
dash = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(dash)
setup = dash.setup_checks

REPO = "acme-co/acme-orders-web"
EIP = "acme-co/eip"
NOW = datetime.datetime(2030, 1, 31, 12, 0, 0, tzinfo=datetime.timezone.utc)
SHA_170, SHA_180, SHA_181, SHA_RC = "a" * 40, "b" * 40, "c" * 40, "d" * 40
TAGS = {"v1.7.0": SHA_170, "v1.8.0": SHA_180, "v1.8.1": SHA_181, "v1.9.0-rc.1": SHA_RC}
LINKS = setup.Links("https://github.com", EIP, "e" * 40)
ENV = {"EIP_REPO": REPO, "DEFAULT_BRANCH": "main", "RUN_ID": "5000", "SERVER_URL": "https://github.com",
       "EIP_REPOSITORY": EIP, "EIP_REF": "e" * 40, "BUILD_TIME": "2030-01-31T12:00:00Z"}
REPORT = {"score": 80, "categories": [{"name": "Documentation", "score": 80, "checks": []}]}

REVIEW = """name: EIP Review
on:
  pull_request:
permissions:
  contents: read           # check out
  pull-requests: write
  issues: write
  security-events: write
jobs:
  eip:
    name: EIP deterministic review
    uses: acme-co/eip/.github/workflows/eip-pr-review.yml@%s # v1.7.0
    with:
      eip-ref: %s
      eip-version: v1.7.0
      policy-path: .github/eip/policy.yml
""" % (SHA_170, SHA_170)


def caller(text, path=".github/workflows/eip-review.yml"):
    found, _ = setup.parse_callers(path, text, EIP)
    return found


def state(callers=(), releases=None, tags=None, baseline=None, ruleset="none", error=None, guide=None):
    return setup.clean_setup({"callers": list(callers), "workflowsError": error, "filesRead": 1, "filesUnreadable": 0,
                              "filesCapped": False, "releases": releases, "tags": tags, "guide": guide,
                              "baseline": baseline or {"state": "none", "createdAt": None},
                              "ruleset": {"state": ruleset}})


def releases(*tags, security=()):
    return [{"tag": t, "security": t in security} for t in tags]


class ParseTests(unittest.TestCase):
    def test_a_review_caller_is_read(self):
        [c] = caller(REVIEW)
        self.assertEqual((c["workflow"], c["sha"], c["comment"], c["commentState"], c["eipRef"], c["eipVersion"]),
                         ("eip-pr-review.yml", SHA_170, "v1.7.0", "version", SHA_170, "v1.7.0"))
        self.assertEqual(c["permissions"], {"status": "pass", "missing": [], "extra": [], "granted": {}, "reason": None})
        self.assertEqual((c["publishBaseline"], c["useBaseline"]), (False, False))

    def test_hostile_lines_are_not_read_or_copied(self):
        text = "\n".join([
            "jobs:",
            "  a:",
            "    uses: acme-co/eip/.github/workflows/eip-pr-review.yml@%s # v1.7.0 [x](https://evil.example)" % SHA_170,
            "  b:",
            "    uses: acme-co/eip/.github/workflows/eip-pr-review.yml@%s  # v1.7.0" % SHA_170,
            "  c:",
            "    uses: acme-co/eip/.github/workflows/eip-pr-review.yml@%s # v1.7.0\r# v9.9.9" % SHA_170,
            "  d:",
            "    uses: acme-co/eip/.github/workflows/eip-pr-review.yml@main # <img src=x>",
            "    with:",
            "      eip-ref: ${{ github.sha }}",
            "      eip-version: v1.7.0`](https://evil.example)",
            "      publish-baseline: ${{ github.event_name == 'push' }}",
            "  e:",
            "    uses: other-co/eip/.github/workflows/eip-pr-review.yml@%s # v1.7.0" % SHA_170,
            "  f:",
            "    uses: ./.github/workflows/eip-pr-review.yml"])
        found = caller(text)
        self.assertEqual(len(found), 2)  # a and d; b and c hold a separator, e calls another repository
        a, d = found
        self.assertEqual((a["comment"], a["commentState"]), (None, "invalid"))
        self.assertEqual((d["sha"], d["commentState"], d["eipRef"], d["eipVersion"], d["publishBaseline"]),
                         (None, "invalid", "other", "other", None))
        self.assertNotIn("evil", json.dumps(found))
        self.assertNotIn("img", json.dumps(found))

    def test_quoted_uses_and_repository_case(self):
        [c] = caller('    - uses: "ACME-CO/EIP/.github/workflows/eip-dashboard-issue.yml@%s" # v1.8.0\n' % SHA_180)
        self.assertEqual((c["workflow"], c["sha"], c["comment"]), ("eip-dashboard-issue.yml", SHA_180, "v1.8.0"))
        self.assertNotIn("permissions", c)  # only review callers carry the permission comparison

    def test_several_callers_keep_their_own_values(self):
        text = REVIEW + """  dashboard:
    uses: acme-co/eip/.github/workflows/eip-repo-health.yml@%s
    with:
      eip-ref: %s
""" % (SHA_180, SHA_181)
        review, health = caller(text)
        self.assertEqual((review["eipRef"], review["eipVersion"]), (SHA_170, "v1.7.0"))
        self.assertEqual((health["commentState"], health["eipRef"], health["eipVersion"]), ("missing", SHA_181, "absent"))

    def test_missing_comment(self):
        [c] = caller("    uses: acme-co/eip/.github/workflows/eip-pr-review.yml@%s\n" % SHA_170)
        self.assertEqual((c["comment"], c["commentState"]), (None, "missing"))

    def test_baseline_flags(self):
        [c] = caller(REVIEW + "      publish-baseline: true\n      use-baseline: 'true'\n")
        self.assertEqual((c["publishBaseline"], c["useBaseline"]), (True, True))


class StructureTests(unittest.TestCase):
    def test_uses_lines_inside_block_scalars_are_skipped(self):
        text = REVIEW + """  other:
    runs-on: ubuntu-latest
    steps:
      - run: |
          echo "uses: acme-co/eip/.github/workflows/eip-pr-review.yml@main"
          uses: acme-co/eip/.github/workflows/eip-repo-health.yml@%s # v1.8.0
      - name: note
        run: >-
          uses: acme-co/eip/.github/workflows/eip-trend-report.yml@main
""" % SHA_180
        found, unparsed = setup.parse_callers(".github/workflows/eip-review.yml", text, EIP)
        self.assertEqual([c["workflow"] for c in found], ["eip-pr-review.yml"])
        self.assertEqual(unparsed, 0)

    def test_values_stop_at_the_end_of_the_job(self):
        text = """jobs:
  health:
    uses: acme-co/eip/.github/workflows/eip-repo-health.yml@%s # v1.8.0
  build:
    runs-on: ubuntu-latest
    env:
      eip-ref: main
      eip-version: latest
""" % SHA_180
        [c] = caller(text)
        self.assertEqual((c["eipRef"], c["eipVersion"]), ("absent", "absent"))
        self.assertFalse(setup._pin_problems(c, TAGS)[1:])

    def test_unparsed_eip_lines_are_counted_and_make_checks_unknown(self):
        text = REVIEW.replace("# v1.7.0\n", "# v1.7.0 \u2014 pinned\n")
        found, unparsed = setup.parse_callers(".github/workflows/eip-review.yml", text, EIP)
        self.assertEqual((found, unparsed), ([], 1))
        raw = {"callers": caller(REVIEW), "unparsedLines": 1, "releases": releases("v1.7.0"), "tags": TAGS,
               "baseline": {"state": "none"}, "ruleset": {"state": "none"}}
        doc = setup.clean_setup(raw)
        statuses = {c["id"]: c["status"] for c in setup.checks(doc, 30)}
        self.assertEqual(statuses, {"pins": "unknown", "same-release": "unknown", "review-permissions": "unknown",
                                    "baseline": "unknown", "workflow-protection": "unknown",
                                    "templates": "unknown"})
        self.assertIn("1 `uses:` line that names the EIP repository could not be read",
                      " ".join(setup.checks(doc, 30)[0]["details"]))
        self.assertIn("may be incomplete", "\n".join(setup.section_currency(doc, LINKS)))

    def test_a_found_baseline_without_a_valid_time_is_unknown(self):
        raw = {"callers": caller(REVIEW + "      publish-baseline: true\n"), "releases": releases("v1.7.0"), "tags": TAGS,
               "baseline": {"state": "found", "createdAt": "yesterday"}, "ruleset": {"state": "none"}}
        doc = setup.clean_setup(raw)
        self.assertEqual(doc["baseline"]["state"], "unknown")
        baseline = next(c for c in setup.checks(doc, 30) if c["id"] == "baseline")
        self.assertEqual(baseline["status"], "unknown")
        dash.build_body(REPORT, ENV, records=records_doc(raw))  # no TypeError

    def test_no_releases_is_said_as_such(self):
        doc = state(caller(REVIEW), releases=[], tags=TAGS)
        self.assertEqual(setup.currency(doc)["reason"], "no-releases")
        text = "\n".join(setup.section_currency(doc, LINKS))
        self.assertIn("the EIP repository has no releases", text)
        self.assertNotIn("could not be read", text)


class PermissionTests(unittest.TestCase):
    def perms(self, text):
        return caller(text)[0]["permissions"]

    def test_job_level_permissions_take_precedence(self):
        text = REVIEW.replace("    name: EIP deterministic review\n",
                              "    name: EIP deterministic review\n    permissions:\n      contents: read\n")
        self.assertEqual(self.perms(text)["missing"], ["issues", "pull-requests", "security-events"])
        self.assertEqual(self.perms(text)["status"], "fail")

    def test_more_than_the_template_fails(self):
        extra = self.perms(REVIEW.replace("  issues: write\n", "  issues: write\n  actions: write\n"))
        self.assertEqual((extra["extra"], extra["granted"]), (["actions"], {"actions": "write"}))
        doc = state(caller(REVIEW.replace("  issues: write\n", "  issues: write\n  actions: write\n")), tags=TAGS)
        perms = next(c for c in setup.checks(doc, 30) if c["id"] == "review-permissions")
        self.assertIn("grants `actions: write`; the template does not grant `actions`", perms["details"][0])
        write_all = re.sub(r"permissions:\n(  .*\n)+", "permissions: write-all\n", REVIEW)
        self.assertEqual(self.perms(write_all)["status"], "fail")
        self.assertIn("contents", self.perms(write_all)["extra"])

    def test_flow_mapping_and_read_all(self):
        flow = re.sub(r"permissions:\n(  .*\n)+", "permissions: { contents: read, pull-requests: write, issues: write, "
                      "security-events: write }\n", REVIEW)
        self.assertEqual(self.perms(flow)["status"], "pass")
        read_all = re.sub(r"permissions:\n(  .*\n)+", "permissions: read-all\n", REVIEW)
        self.assertEqual(self.perms(read_all)["missing"], ["issues", "pull-requests", "security-events"])

    def test_absent_or_unreadable_permissions_are_unknown(self):
        absent = re.sub(r"permissions:\n(  .*\n)+", "", REVIEW)
        self.assertEqual((self.perms(absent)["status"], self.perms(absent)["reason"]), ("unknown", "no-permissions"))
        odd = REVIEW.replace("  issues: write\n", "  issues: ${{ x }}\n")
        self.assertEqual(self.perms(odd)["reason"], "unreadable-permissions")


class CurrencyTests(unittest.TestCase):
    def test_semantic_versions_compare_by_number(self):
        self.assertGreater(setup.key("v1.10.0"), setup.key("v1.9.0"))
        self.assertEqual(setup.latest_release(releases("v1.9.0", "v1.10.0", "v1.2.3"))["tag"], "v1.10.0")
        self.assertIsNone(setup.parse_version("1.8"))
        self.assertIsNone(setup.parse_version("v01.8.0"))

    def test_prereleases_are_ignored(self):
        doc = state(caller(REVIEW), releases=releases("v1.7.0", "v1.9.0-rc.1"), tags=TAGS)
        self.assertEqual([r["tag"] for r in doc["releases"]], ["v1.7.0"])
        self.assertEqual(setup.currency(doc)["state"], "current")

    def test_a_minor_release_behind_needs_you(self):
        doc = state(caller(REVIEW), releases=releases("v1.8.1", "v1.8.0", "v1.7.0"), tags=TAGS,
                    guide={"tag": "v1.8.1", "exists": True})
        cur = setup.currency(doc)
        self.assertEqual((cur["running"], cur["latest"], cur["state"], cur["behind"], cur["guide"]),
                         ("1.7.0", "v1.8.1", "minor", 2, True))
        [line] = [i for i in setup.needs_you_items(doc, 30, LINKS) if i.startswith("You run")]
        self.assertIn("You run EIP [1.7.0](https://github.com/acme-co/eip/releases/tag/v1.7.0)", line)
        self.assertIn("[1.8.1](https://github.com/acme-co/eip/releases/tag/v1.8.1) is out, 2 releases newer", line)
        self.assertIn("[upgrade guide](https://github.com/acme-co/eip/blob/v1.8.1/docs/upgrade-to-1.8.md)", line)
        self.assertIn("[commit aaaaaaa](https://github.com/acme-co/eip/commit/%s)" % SHA_170, line)

    def test_a_patch_behind_needs_you_only_for_a_security_release(self):
        text = REVIEW.replace(SHA_170, SHA_180).replace("v1.7.0", "v1.8.0")
        plain_patch = state(caller(text), releases=releases("v1.8.1", "v1.8.0"), tags=TAGS)
        self.assertEqual(setup.currency(plain_patch)["state"], "patch")
        self.assertFalse([i for i in setup.needs_you_items(plain_patch, 30, LINKS) if i.startswith("You run")])
        security = state(caller(text), releases=releases("v1.8.1", "v1.8.0", security=("v1.8.1",)), tags=TAGS)
        [line] = [i for i in setup.needs_you_items(security, 30, LINKS) if i.startswith("You run")]
        self.assertIn("fixes a security problem", line)
        self.assertNotIn("upgrade guide", line)

    def test_unreadable_releases_say_unknown(self):
        doc = state(caller(REVIEW), releases=None, tags=None)
        cur = setup.currency(doc)
        self.assertEqual((cur["state"], cur["running"]), ("unknown", "1.7.0"))
        self.assertFalse([i for i in setup.needs_you_items(doc, 30, LINKS) if i.startswith("You run")])
        self.assertIn("the latest EIP release could not be read", "\n".join(setup.section_currency(doc, LINKS)))

    def test_the_commit_decides_the_version_not_the_comment(self):
        lying = REVIEW.replace("@%s # v1.7.0" % SHA_170, "@%s # v1.8.0" % SHA_170)
        doc = state(caller(lying), releases=releases("v1.8.0", "v1.7.0"), tags=TAGS)
        self.assertEqual(setup.pinned(doc["callers"][0], TAGS), ("mismatch", "1.7.0"))
        self.assertEqual(setup.currency(doc)["state"], "minor")
        no_comment = state(caller("    uses: acme-co/eip/.github/workflows/eip-pr-review.yml@%s\n" % SHA_180),
                           releases=releases("v1.8.0"), tags=TAGS)
        self.assertEqual(setup.pinned(no_comment["callers"][0], TAGS), ("derived", "1.8.0"))

    def test_a_commit_that_is_no_release(self):
        text = REVIEW.replace(SHA_170, "f" * 40)
        doc = state(caller(text), releases=releases("v1.8.0"), tags=TAGS)
        cur = setup.currency(doc)
        self.assertEqual((cur["running"], cur["reason"]), (None, "not-a-release"))
        self.assertIn("not a release", "\n".join(setup.section_currency(doc, LINKS)))


CONTROLS = """name: EIP dashboard controls
on:
  issues:
    types: [edited]
jobs:
  controls:
    uses: acme-co/eip/.github/workflows/eip-dashboard-controls.yml@%s # v1.7.0
    with:
      eip-ref: %s
%s""" % (SHA_170, SHA_170, "%s")
PR_TEMPLATE = ".github/pull_request_template.md"
BUG_FORM = ".github/ISSUE_TEMPLATE/bug.yml"


def tmpl(state_name, *files):
    """The templates part of the setup: a state and (path, source, status, reason) files."""
    return {"state": state_name, "files": [{"path": p, "source": s, "status": st, "reason": r} for p, s, st, r in files]}


class TemplatesCheckTests(unittest.TestCase):
    """The setup check "PR template and issue forms match the policy": in sync, drifted, missing, unknown, not used."""

    def result(self, templates, controls_with="      eip-version: v1.7.0\n"):
        callers = caller(REVIEW) + caller(CONTROLS % controls_with, ".github/workflows/eip-dashboard-controls.yml")
        doc = setup.clean_setup({"callers": callers, "releases": releases("v1.7.0"), "tags": TAGS,
                                 "baseline": {"state": "none"}, "ruleset": {"state": "none"}, "templates": templates})
        return doc, {c["id"]: c for c in setup.checks(doc, 30)}["templates"]

    def test_in_sync_passes(self):
        _, check = self.result(tmpl("in-sync", (PR_TEMPLATE, "policy", "InSync", None)))
        self.assertEqual(check["status"], "pass")
        self.assertIn("match the `templates` policy section", check["details"][0])

    def test_drifted_fails_and_names_the_box_when_it_is_offered(self):
        doc, check = self.result(tmpl("drifted", (PR_TEMPLATE, "policy", "Drifted", None), (BUG_FORM, "policy", "InSync", None)))
        self.assertEqual(check["status"], "fail")
        self.assertIn("`%s` differs from the policy" % PR_TEMPLATE, check["details"][0])
        self.assertNotIn(BUG_FORM, check["details"][0])
        self.assertIn('tick "Write the PR template and issue forms" in the EIP dashboard controls issue', check["details"][1])
        links = setup.Links("https://github.com", EIP, "e" * 40, REPO)
        item = [i for i in setup.needs_you_items(doc, 30, links) if "PR template" in i][0]
        self.assertIn("Setup check failed: PR template and issue forms match the policy.", item)
        self.assertIn("label%3Aeip-dashboard-controls", item)  # a link to the controls issue

    def test_missing_fails_in_words(self):
        _, check = self.result(tmpl("missing", (BUG_FORM, "policy", "Missing", None)))
        self.assertEqual(check["status"], "fail")
        self.assertIn("`%s` is missing" % BUG_FORM, check["details"][0])

    def test_without_eip_version_the_box_is_not_named(self):
        doc, check = self.result(tmpl("missing", (BUG_FORM, "policy", "Missing", None)), controls_with="")
        self.assertIsNone(setup.controls_version(doc))
        self.assertIn("add `eip-version:", check["details"][1])
        self.assertNotIn("tick", check["details"][1])
        # an expression is never read as a version
        doc, _ = self.result(tmpl("none"), controls_with="      eip-version: ${{ vars.EIP }}\n")
        self.assertIsNone(setup.controls_version(doc))

    def test_only_the_repositorys_own_file_is_explained_not_offered(self):
        _, check = self.result(tmpl("missing", (PR_TEMPLATE, "repo-file", "Missing", None)))
        self.assertEqual(check["status"], "fail")
        self.assertIn("the repository's own template `%s` is missing" % PR_TEMPLATE, check["details"][0])
        self.assertIn("`templates-repo-file`", check["details"][1])
        self.assertNotIn("tick", check["details"][1])

    def test_a_drifted_own_file_is_worded_by_its_reason_code(self):
        for reason, words in (("no-required-section", "has no required section (`no-required-section`)"),
                              ("too-large", "is over 512 KB (`too-large`)")):
            _, check = self.result(tmpl("drifted", (PR_TEMPLATE, "repo-file", "Drifted", reason)))
            self.assertIn("the repository's own template `%s` %s" % (PR_TEMPLATE, words), check["details"][0])
            self.assertNotIn("or is too large", check["details"][0])

    def test_unknown_names_the_reason_in_words(self):
        _, check = self.result(tmpl("unknown", (PR_TEMPLATE, "policy", "Unknown", "base-unavailable")))
        self.assertEqual(check["status"], "unknown")
        self.assertIn("the base commit was not in the review's checkout", check["details"][0])

    def test_no_record_is_unknown_and_no_section_is_not_used(self):
        self.assertEqual(self.result(tmpl("none"))[1]["status"], "unknown")
        _, check = self.result(tmpl("not-used"))
        self.assertEqual(check["status"], "not-used")
        self.assertIn("no `templates` section", check["details"][0])

    def test_values_of_another_form_are_dropped(self):
        clean = setup.clean_templates({"state": "<b>", "files": [{"path": "../../x", "source": "policy"},
                                                                {"path": PR_TEMPLATE, "status": "bad", "reason": "x y"}]})
        self.assertEqual(clean, {"state": "none", "files": [{"path": PR_TEMPLATE, "source": "policy", "status": "Unknown",
                                                              "reason": None}]})

    def test_the_failed_check_is_not_listed_twice_and_the_other_checks_keep_their_form(self):
        doc, _ = self.result(tmpl("drifted", (PR_TEMPLATE, "policy", "Drifted", None)))
        items = setup.needs_you_items(doc, 30, LINKS)
        self.assertEqual(len([i for i in items if "PR template" in i]), 1)


class CheckTests(unittest.TestCase):
    def by_id(self, doc):
        return {c["id"]: c for c in setup.checks(doc, 30)}

    def test_a_good_setup_passes(self):
        doc = state(caller(REVIEW + "      publish-baseline: true\n"), releases=releases("v1.7.0"), tags=TAGS,
                    baseline={"state": "found", "createdAt": "2030-01-30T08:00:00Z"}, ruleset="pass")
        self.assertEqual({k: v["status"] for k, v in self.by_id(doc).items()},
                         {"pins": "pass", "same-release": "pass", "review-permissions": "pass", "baseline": "pass",
                          "workflow-protection": "pass", "templates": "unknown"})

    def test_mismatched_comment_and_unpinned_callers_fail_in_words(self):
        text = REVIEW.replace("@%s # v1.7.0" % SHA_170, "@%s # v1.8.0" % SHA_170) + \
            "  health:\n    uses: acme-co/eip/.github/workflows/eip-repo-health.yml@main\n"
        pins = self.by_id(state(caller(text), releases=releases("v1.8.0"), tags=TAGS))["pins"]
        self.assertEqual(pins["status"], "fail")
        text = " ".join(pins["details"])
        self.assertIn("names release 1.8.0 in its comment, but its pinned commit is release 1.7.0", text)
        self.assertIn("sets `eip-version` to release 1.7.0 but its comment names release 1.8.0", text)
        self.assertIn("pins a branch or tag name, not a full 40-character commit SHA", text)

    def test_eip_ref_must_equal_the_uses_commit(self):
        text = REVIEW.replace("      eip-ref: %s" % SHA_170, "      eip-ref: %s" % SHA_180)
        pins = self.by_id(state(caller(text), releases=releases("v1.7.0"), tags=TAGS))["pins"]
        self.assertIn("sets `eip-ref` to another commit than its `uses:` line", pins["details"][0])

    def test_dashboard_and_other_callers_on_another_release_fail(self):
        dash_text = "    uses: acme-co/eip/.github/workflows/eip-dashboard-issue.yml@%s # v1.8.0\n" \
                    "    with:\n      eip-ref: %s\n" % (SHA_180, SHA_180)
        callers = caller(REVIEW) + caller(dash_text, ".github/workflows/eip-dashboard-issue.yml")
        checks = self.by_id(state(callers, releases=releases("v1.8.0", "v1.7.0"), tags=TAGS))
        self.assertEqual(checks["pins"]["status"], "pass")
        self.assertEqual(checks["same-release"]["status"], "fail")
        self.assertIn("`.github/workflows/eip-dashboard-issue.yml` pins release 1.8.0", checks["same-release"]["details"])

    def test_unreadable_tags_leave_the_pins_unknown(self):
        self.assertEqual(self.by_id(state(caller(REVIEW), tags=None))["pins"]["status"], "unknown")

    def test_baseline_states(self):
        publish = caller(REVIEW + "      publish-baseline: true\n")
        self.assertEqual(self.by_id(state(publish, tags=TAGS))["baseline"]["status"], "fail")
        self.assertEqual(self.by_id(state(publish, tags=TAGS, baseline={"state": "unknown"}))["baseline"]["status"],
                         "unknown")
        use_only = caller(REVIEW + "      use-baseline: true\n")
        self.assertEqual(self.by_id(state(use_only, tags=TAGS))["baseline"]["status"], "fail")
        self.assertEqual(self.by_id(state(caller(REVIEW), tags=TAGS))["baseline"]["status"], "not-used")

    def test_no_ruleset_or_classic_protection_is_unknown_never_fail(self):
        for ruleset in ("none", "unknown", "<b>"):
            self.assertEqual(self.by_id(state(caller(REVIEW), tags=TAGS, ruleset=ruleset))["workflow-protection"]["status"],
                             "unknown")

    def test_no_caller_or_unreadable_files(self):
        checks = self.by_id(state([], error="listing-failed"))
        self.assertTrue(all(c["status"] in ("unknown",) for k, c in checks.items() if k != "workflow-protection"))
        self.assertIn("could not be read", checks["pins"]["details"][0])


class FakeGh:
    def __init__(self, files, rulesets=None, fail=()):
        self.files, self.rulesets, self.fail, self.calls = files, rulesets, set(fail), []

    def get_json(self, path):
        self.calls.append(path)
        for key in self.fail:
            if key in path:
                raise dash.agg.AggregateError("HTTP 403")
        if path == "repos/%s" % REPO:
            raise dash.agg.AggregateError("HTTP 500: synthetic failure of the run listing")
        if path.startswith("repos/%s/contents/.github/workflows?" % REPO):
            return [{"type": "file", "name": n, "size": len(t)} for n, t in self.files.items()] + [
                {"type": "dir", "name": "sub", "size": 0}, {"type": "file", "name": "notes.txt", "size": 3}]
        if path.startswith("repos/%s/contents/.github/workflows/" % REPO):
            name = path.split("?")[0].rsplit("/", 1)[1]
            return {"encoding": "base64", "content": base64.b64encode(self.files[name].encode("utf-8")).decode("ascii")}
        if path.startswith("repos/%s/releases?" % EIP):
            return [{"tag_name": "v1.9.0", "draft": True, "prerelease": False, "body": ""},
                    {"tag_name": "v1.9.0-rc.1", "draft": False, "prerelease": True, "body": ""},
                    {"tag_name": "v1.8.1-rc.2", "draft": False, "prerelease": False, "body": ""},
                    {"tag_name": "v1.8.0", "draft": False, "prerelease": False, "body": "## Notes\r\n### Security\r\n- x"},
                    {"tag_name": "v1.7.0", "draft": False, "prerelease": False, "body": "### Added"},
                    {"tag_name": "<b>", "draft": False, "prerelease": False}]
        if path == "repos/%s/git/matching-refs/tags" % EIP:  # every tag, lightweight and annotated, beyond 100
            refs = [{"ref": "refs/tags/v0.%d.0" % n, "object": {"type": "commit", "sha": "%040x" % (n + 1)}}
                    for n in range(150)]
            refs += [{"ref": "refs/tags/" + t, "object": {"type": "commit", "sha": s}} for t, s in TAGS.items()
                     if t != "v1.7.0"]
            return refs + [{"ref": "refs/tags/v1.7.0", "object": {"type": "tag", "sha": "9" * 40}},
                           {"ref": "refs/tags/x", "object": {"type": "commit", "sha": "1" * 40}},
                           {"ref": "refs/heads/v1.0.0", "object": {"type": "commit", "sha": "2" * 40}}]
        if path == "repos/%s/git/tags/%s" % (EIP, "9" * 40):
            return {"object": {"type": "commit", "sha": SHA_170}}
        if path.startswith("repos/%s/contents/docs/upgrade-to-1.8.md?ref=v1.8.0" % EIP):
            return {"type": "file"}
        if "/actions/artifacts?name=eip-baseline" in path:
            return {"artifacts": [{"name": "eip-baseline", "expired": False, "created_at": "2030-01-29T03:00:00Z"},
                                  {"name": "eip-baseline", "expired": True, "created_at": "2030-01-30T03:00:00Z"}]}
        if path.startswith("repos/%s/rulesets?" % REPO):
            return [{"id": r["id"], "target": "push", "enforcement": r["enforcement"]} for r in self.rulesets or []]
        if path.startswith("repos/%s/rulesets/" % REPO):
            ruleset = next(r for r in self.rulesets if str(r["id"]) == path.rsplit("/", 1)[1])
            return {"target": "push", "enforcement": ruleset["enforcement"], "rules": [
                {"type": "file_path_restriction", "parameters": {"restricted_file_paths": ruleset["paths"]}}]}
        raise AssertionError(path)


class ReadTests(unittest.TestCase):
    def test_everything_is_read_with_rest_calls(self):
        gh = FakeGh({"eip-review.yml": REVIEW + "      publish-baseline: true\n", "ci.yml": "name: CI\n"},
                    rulesets=[{"id": 1, "enforcement": "evaluate", "paths": [".github/workflows/**"]},
                              {"id": 2, "enforcement": "active", "paths": ["docs/**"]},
                              {"id": 3, "enforcement": "active", "paths": [".github/workflows/**"]}])
        doc = setup.read_setup(gh, REPO, "main", EIP, "eip", 30, NOW)
        self.assertEqual((doc["filesRead"], len(doc["callers"])), (2, 1))
        self.assertEqual([r["tag"] for r in doc["releases"]], ["v1.8.0", "v1.7.0"])
        self.assertEqual([r["security"] for r in doc["releases"]], [True, False])
        self.assertNotIn("x", doc["tags"])
        self.assertEqual(doc["tags"]["v1.7.0"], SHA_170)  # an annotated tag is resolved to its commit
        self.assertEqual(doc["tags"]["v0.0.0"], "%040x" % 1)  # tags beyond the newest 100 are read
        self.assertEqual(len(doc["tags"]), 154)
        self.assertEqual(doc["guide"], {"tag": "v1.8.0", "exists": True})
        self.assertEqual(doc["baseline"], {"state": "found", "createdAt": "2030-01-29T03:00:00Z"})
        self.assertEqual(doc["ruleset"], {"state": "pass"})
        self.assertNotIn("repos/%s/rulesets/1" % REPO, gh.calls)  # an evaluate-only ruleset blocks nothing
        self.assertFalse([c for c in gh.calls if "graphql" in c])

    def test_failures_become_unknown_and_never_raise(self):
        gh = FakeGh({"eip-review.yml": REVIEW}, fail=("contents/.github", "releases?", "matching-refs", "rulesets", "artifacts"))
        doc = setup.clean_setup(setup.read_setup(gh, REPO, "main", EIP, "eip", 30, NOW))
        self.assertEqual((doc["workflowsError"], doc["releases"], doc["tags"]), ("listing-failed", None, None))
        self.assertEqual((doc["baseline"]["state"], doc["ruleset"]["state"]), ("unknown", "unknown"))

    def test_collect_adds_the_setup_part_only_with_branch_and_eip_repository(self):
        schema = {"type": "object"}
        gh = FakeGh({"eip-review.yml": REVIEW}, fail=("/pulls?",))
        self.assertNotIn("setup", dash.collect(gh, REPO, ".github/workflows/eip-review.yml", "eip", 30, schema, now=NOW))
        doc = dash.collect(gh, REPO, ".github/workflows/eip-review.yml", "eip", 30, schema, now=NOW, branch="main",
                           eip_repository=EIP)
        self.assertEqual(doc["schemaVersion"], "1.1")
        self.assertEqual(doc["setup"]["callers"][0]["sha"], SHA_170)

    def test_malformed_branch_or_eip_repository_fail(self):
        with tempfile.TemporaryDirectory() as tmp:
            args = type("Args", (), {"out": os.path.join(tmp, "r.json")})()
            for change in ({"DEFAULT_BRANCH": "a b"}, {"EIP_REPOSITORY": "../x"}):
                with self.assertRaises(SystemExit):
                    dash.run_collect(args, dict(ENV, **change), REPO, gh=FakeGh({}))


def records_doc(setup_part):
    return {"schemaVersion": "1.1", "repository": REPO, "reviewWorkflow": ".github/workflows/eip-review.yml", "days": 30,
            "collectedAt": "2030-01-31T12:00:00Z", "records": [], "refusals": [], "capped": [], "overLimit": 0,
            "error": None, "openPullRequests": [], "pullRequestsError": None, "setup": setup_part}


class RenderTests(unittest.TestCase):
    RAW = {"callers": caller(REVIEW.replace("contents: read", "contents: write")),
           "workflowsError": None, "filesRead": 3, "filesUnreadable": 0, "filesCapped": False,
           "releases": releases("v1.8.0", "v1.7.0"), "tags": TAGS, "guide": {"tag": "v1.8.0", "exists": True},
           "baseline": {"state": "none", "createdAt": None}, "ruleset": {"state": "none"}}

    def body(self, raw):
        return dash.build_body(REPORT, ENV, records=records_doc(raw))[0]

    def test_sections_and_needs_you_lines(self):
        body = self.body(self.RAW)
        needs = body.split("## Needs you now")[1].split("Review data:")[0]
        self.assertIn("- You run EIP [1.7.0]", needs)
        self.assertIn("1.8.0](https://github.com/acme-co/eip/releases/tag/v1.8.0) is out, 1 release newer", needs)
        self.assertIn("- Setup check failed: The review caller grants the template's permissions. "
                      "`.github/workflows/eip-review.yml` grants `contents: write`; the template grants `contents: read`.", needs)
        self.assertIn("#setup-checks)", needs)
        self.assertIn("<summary><b>EIP version: you run 1.7.0; 1.8.0 is out</b></summary>", body)
        self.assertIn("<summary><b>Setup checks: 2 pass, 1 fail, 2 unknown, 1 not used</b></summary>", body)
        self.assertLess(body.index("Open pull requests:"), body.index("EIP version:"))
        self.assertLess(body.index("EIP version:"), body.index("Setup checks:"))

    def test_an_up_to_date_setup_needs_nothing(self):
        raw = dict(self.RAW, callers=caller(REVIEW), releases=releases("v1.7.0"))
        body = self.body(raw)
        self.assertIn("EIP version: 1.7.0, the latest release", body)
        self.assertNotIn("Setup check failed", body)

    def test_hostile_document_values_are_dropped(self):
        evil = dict(self.RAW["callers"][0], file=".github/workflows/x.yml`](https://evil.example)")
        evil2 = dict(self.RAW["callers"][0], comment="v1.7.0 <img src=x>")
        raw = dict(self.RAW, callers=[evil, evil2, "<b>"], releases=[{"tag": "<script>"}],
                   tags={"v1.7.0": "<b>"}, guide={"tag": "](evil)", "exists": True}, ruleset={"state": "pass<b>"})
        body = self.body(raw)
        self.assertNotIn("evil", body)
        self.assertNotIn("<img", body)
        self.assertNotIn("<script>", body)
        self.assertIn("EIP version: unknown", body)

    def test_rendered_links_point_only_at_the_repository_and_eip(self):
        try:
            from markdown_it import MarkdownIt
        except ImportError:
            self.skipTest("markdown-it-py is not installed")
        html = MarkdownIt("commonmark").enable("table").render(self.body(self.RAW))
        for href in re.findall(r'href="([^"]+)"', html):
            self.assertRegex(href, r"^https://github\.com/acme-co/(acme-orders-web/|eip/(blob|releases/tag|commit)/)")

    def test_every_sha_in_the_sections_is_a_commit_link(self):
        body = self.body(self.RAW)
        for match in re.finditer(r"[0-9a-f]{40}", body):
            before = body[max(0, match.start() - 40):match.start()]
            self.assertTrue(before.endswith("/commit/") or before.endswith("/blob/"), before)

    def test_without_a_setup_part_the_sections_are_left_out(self):
        doc = records_doc(None)
        del doc["setup"]
        body = dash.build_body(REPORT, ENV, records=doc)[0]
        self.assertNotIn("EIP version", body)
        self.assertNotIn("Setup checks", body)


if __name__ == "__main__":
    unittest.main()
