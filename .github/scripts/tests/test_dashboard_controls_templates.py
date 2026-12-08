"""Tests for the box "Write the PR template and issue forms" (`templates-sync`) of the EIP dashboard controls (step 8 of
docs/design/pre-merge-checks-wave-1.md): eip-dashboard-controls-act.py end to end against a fake GitHub client. The Review
Host is not run here: the tests write the folder it would write, so they cover what the act job does with it. Offered
only on drift and only with `eip-version` (also in test_dashboard_controls.py), refused for the repository's own file
(`templates-repo-file`), an open pull request linked instead of a second one, only the rendered allowed paths written,
never a path under .github/workflows, never the default branch, and every refusal in plain words. Synthetic names only
(acme-co/acme-orders-web)."""
import base64
import copy
import json
import os
import tempfile
import unittest
from pathlib import Path

import test_dashboard_controls_policy_pr as base

act, ctl = base.act, base.ctl
REPO, HEAD, DAY, ENV, PERSON = base.REPO, base.HEAD, base.DAY, base.ENV, base.PERSON
PR_TEMPLATE = ".github/pull_request_template.md"
BUG, FEATURE, CHORE = (".github/ISSUE_TEMPLATE/%s.yml" % n for n in ("bug", "feature", "chore"))
RENDERED = {PR_TEMPLATE: "<!-- Written by EIP from the templates policy section. Change the policy, not this file. -->\n## Summary\n",
            BUG: "# Written by EIP from the templates policy section. Change the policy, not this file.\nname: Bug report\n",
            FEATURE: "# Written by EIP from the templates policy section. Change the policy, not this file.\nname: Feature\n"}
FACTS = copy.deepcopy(base.FACTS)
FACTS["templates"] = {"version": "v1.9.0", "state": "drifted", "files": []}
POLICY_REPO_FILE = base.POLICY + "\ntemplates:\n  pullRequest:\n    source: repo-file\n"


class Gh(base.FakeGitHub):
    """The fake of the policy tests, plus the repository's files by path: text, or "dir" for a folder."""

    def __init__(self, repo_files=None, **kwargs):
        super().__init__(**kwargs)
        self.repo_files = dict(repo_files or {})

    def request(self, method, url, body=None):
        if method == "GET" and "/contents/" in url:
            path = url.split("/contents/", 1)[1].split("?")[0].replace("%2F", "/")
            self.calls.append((method, url, body))
            if path == ".github/eip/policy.yml":
                return super().request(method, url, body)
            if path not in self.repo_files:
                return 404, None
            if self.repo_files[path] == "dir":
                return 200, [{"name": "x"}]
            return 200, {"type": "file", "encoding": "base64",
                         "content": base64.b64encode(self.repo_files[path].encode("utf-8")).decode("ascii")}
        return super().request(method, url, body)


class Work:
    """A working folder of the box under a temporary RUNNER_TEMP, with the environment of the act step."""

    def __init__(self, case, rendered=RENDERED, exit_code="0", **env):
        tmp = tempfile.TemporaryDirectory()
        case.addCleanup(tmp.cleanup)
        self.temp = tmp.name
        self.env = dict(ENV, RUNNER_TEMP=self.temp, TEMPLATES_DIR=os.path.join(self.temp, "eip-templates"))
        self.env.update(dict({"EIP_VERSION": "v1.9.0", "HOST_OUTCOME": "success", "TAG_OUTCOME": "success"}, **env))
        self.dir = Path(self.env["TEMPLATES_DIR"])
        self.rendered, self.exit_code = rendered, exit_code

    def prepare(self, gh, facts=FACTS):
        code = act.templates_prepare(gh, self.env, facts)
        self.dir.mkdir(parents=True, exist_ok=True)
        (self.dir / "prepare.txt").write_text(code or "ok", encoding="utf-8")
        if not code:
            for path, text in (self.rendered or {}).items():
                target = self.dir / "out" / path
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_text(text, encoding="utf-8")
            (self.dir / "render-exit.txt").write_text(self.exit_code, encoding="utf-8")
        return code


def validate_record(case, record):
    """The record against schemas/controls-record.schema.json: every required field, the 1.1 version and, when jsonschema is
    installed, the schema itself, which also rejects a path outside the allowed template places."""
    schema = json.loads((Path(__file__).resolve().parents[3] / "schemas" / "controls-record.schema.json").read_text(encoding="utf-8"))
    case.assertEqual(schema["x-eip-schemaVersion"], act.RECORD_SCHEMA_VERSION)
    case.assertEqual(sorted(set(record) - set(schema["required"])), ["files"])
    jsonschema = base.load_jsonschema(case)
    if jsonschema is None:
        return
    jsonschema.validate(record, schema)
    for bad in ({"files": [".github/workflows/x.yml"]}, {"files": "README.md"}, {"files": []}, {"files": [PR_TEMPLATE, PR_TEMPLATE]}, {"files": [PR_TEMPLATE, BUG, FEATURE, CHORE, "pull_request_template.md"]}, {"target": "ai.enabled"}, {"value": "2"}):
        with case.assertRaises(jsonschema.ValidationError, msg=bad):
            jsonschema.validate(dict(record, **bad), schema)
    without = dict(record)
    del without["files"]
    with case.assertRaises(jsonschema.ValidationError):
        jsonschema.validate(without, schema)


def tick_event(cid="templates-sync", facts=FACTS):
    body = ctl.render_body(ctl.clean_facts(facts))
    after = base.tick(body, cid)
    return {"action": "edited", "issue": {"number": 7, "user": base.BOT, "body": after}, "sender": PERSON,
            "changes": {"body": {"from": body}}}


def run(case, gh=None, work=None, facts=FACTS, prepare=True, **env):
    gh = gh or Gh()
    work = work or Work(case, **env)
    if prepare:
        work.prepare(gh, facts)
    reply = act.act(gh, work.env, tick_event(facts=facts), "act", "", ["templates-sync"], "", facts, DAY)
    return gh, work, reply


class OfferedAndTickedTests(unittest.TestCase):
    def test_a_tick_on_the_box_is_read_as_a_workflow_tick(self):
        clean_before = ctl.clean_facts(FACTS)
        self.assertIn("templates-sync", [c for c, _ in ctl.controls(clean_before)])
        workflow_facts = dict(FACTS, templates={"version": "v1.9.0", "state": "none", "files": []})  # the workflow reads no record
        outcome, code, controls, setting = act.ticks(tick_event(), workflow_facts)
        self.assertEqual((outcome, code, controls, setting), ("act", "", ["templates-sync"], ""))

    def test_without_eip_version_the_box_is_not_there_and_a_forged_tick_is_refused(self):
        quiet = dict(FACTS, templates={"version": None, "state": "drifted", "files": []})
        self.assertNotIn("templates-sync", [c for c, _ in ctl.controls(ctl.clean_facts(quiet))])
        outcome, code, _, _ = act.ticks(tick_event(facts=FACTS), quiet)
        self.assertEqual((outcome, code), ("refuse", "block-mismatch-before"))

    def test_the_checked_values_accept_the_box(self):
        self.assertEqual(act.checked_values({"OUTCOME": "act", "CONTROLS": "templates-sync"})[2], ["templates-sync"])
        with self.assertRaises(SystemExit):
            act.checked_values({"OUTCOME": "act", "CONTROLS": "templates-sync upgrade"})


class PullRequestTests(unittest.TestCase):
    def test_drift_opens_one_pull_request_with_only_the_files_that_differ_and_one_record(self):
        gh = Gh({FEATURE: RENDERED[FEATURE], BUG: "name: an older bug form\n"})  # the feature form is in sync, the bug form differs
        gh, work, reply = run(self, gh)
        self.assertIn("eip-controls/templates-sync-%s" % DAY, gh.refs)
        files = gh.files()
        self.assertEqual(sorted(files), [BUG, ".github/eip/controls/templates-sync-5150.json", PR_TEMPLATE])
        self.assertEqual(files[BUG], RENDERED[BUG])
        record = json.loads(files[".github/eip/controls/templates-sync-5150.json"])
        validate_record(self, record)
        self.assertEqual(record, {"schema": "eip-controls-record", "schemaVersion": "1.1", "control": "templates-sync",
                                  "target": "templates", "setting": "templates", "value": 2, "policyFile": ".github/eip/policy.yml",
                                  "files": [BUG, PR_TEMPLATE], "tickedBy": "acme-dev", "issue": 7, "run": 5150,
                                  "baseCommit": HEAD, "date": DAY})
        (pull,) = gh.pulls
        self.assertEqual(pull["title"], "EIP controls: write the PR template and issue forms (2 files)")
        self.assertIn("| `%s` | updated |" % BUG, pull["body"])
        self.assertIn("| `%s` | added |" % PR_TEMPLATE, pull["body"])
        self.assertNotIn(FEATURE, pull["body"])
        for sentence in ("EIP never merges or approves it", "close and reopen this pull request", "waits for one"):
            self.assertIn(sentence, pull["body"])
        self.assertIn("An issue form is a YAML file that GitHub shows as a web form", pull["body"])
        self.assertIn("[pull request #15](https://github.com/%s/pull/15)" % REPO, reply)
        self.assertIn("`acme-dev` ticked **Write the PR template and issue forms** (the box `templates-sync`)", reply)

    def test_nothing_reaches_the_default_branch_workflows_or_the_review_of_a_pull_request(self):
        gh, _, _ = run(self)
        self.assertEqual(list(gh.refs), ["eip-controls/templates-sync-%s" % DAY])  # a new branch only, never main
        for path in gh.files():
            self.assertFalse(path.startswith(".github/workflows"), path)
            self.assertIn(path, set(act.TEMPLATE_TARGETS) | {".github/eip/controls/templates-sync-5150.json"})
        for method, url, _ in gh.calls:
            self.assertNotIn("/merge", url)
            self.assertNotIn("/reviews", url)
            self.assertNotEqual(method, "PATCH")
            if method != "GET":
                self.assertNotIn("/git/refs/heads/main", url)
        (commit,) = gh.commits.values()
        self.assertEqual(commit["parents"], [HEAD])

    def test_line_endings_and_trailing_spaces_do_not_count_as_drift(self):
        same = {path: text.replace("\n", "\r\n").replace("Summary", "Summary   ") for path, text in RENDERED.items()}
        gh, _, reply = run(self, Gh(same))
        self.assertEqual(gh.pulls, [])
        self.assertIn("(templates-in-sync)", reply)

    def test_an_open_pull_request_is_linked_not_duplicated(self):
        gh, work, _ = run(self)
        again = act.act(gh, work.env, tick_event(), "act", "", ["templates-sync"], "", FACTS, DAY)
        self.assertEqual(len(gh.pulls), 1)
        self.assertIn("A pull request for this box is already open, so EIP opened no other: see "
                      "[pull request #15](https://github.com/%s/pull/15)" % REPO, again)
        old = copy.deepcopy(gh.pulls[0])
        old["head"]["ref"] = "eip-controls/templates-sync-2026-01-30"  # an open pull request of an earlier day counts too
        later, _, reply = run(self, Gh(pulls=[old]))
        self.assertEqual(len(later.pulls), 1)
        self.assertIn("already open", reply)

    def test_a_pull_request_by_someone_else_or_for_a_setting_is_not_this_box(self):
        other = {"number": 3, "state": "open", "html_url": "https://github.com/%s/pull/3" % REPO,
                 "head": {"ref": "eip-controls/templates-sync-%s" % DAY, "repo": {"full_name": "acme-co/fork"}},
                 "user": {"login": "acme-dev"}}
        setting = {"number": 4, "state": "open", "html_url": "https://github.com/%s/pull/4" % REPO,
                   "head": {"ref": "eip-controls/ai-enabled-on-%s" % DAY, "repo": {"full_name": REPO}},
                   "user": {"login": "github-actions[bot]"}}
        for ref in ("eip-controls/templates-sync-%s-x" % DAY, "eip-controls/templates-sync-"):
            odd = dict(other, head={"ref": ref, "repo": {"full_name": REPO}}, user={"login": "github-actions[bot]"})
            self.assertIsNone(act.existing_templates_pull(Gh(pulls=[odd]), REPO), ref)
        gh, _, reply = run(self, Gh(pulls=[other, setting]))
        self.assertIn("EIP opened [pull request #17]", reply)

    def test_an_existing_branch_means_the_tick_is_handled(self):
        branch = "eip-controls/templates-sync-%s" % DAY
        closed = {"number": 9, "state": "closed", "html_url": "https://github.com/%s/pull/9" % REPO,
                  "head": {"ref": branch, "repo": {"full_name": REPO}}, "user": {"login": "github-actions[bot]"}}
        gh, _, reply = run(self, Gh(refs={branch: "c" * 40}, pulls=[closed]))
        self.assertIn("This tick was already handled today", reply)
        self.assertIn("(closed)", reply)
        self.assertEqual(gh.commits, {})

    def test_a_refused_pull_request_removes_its_branch_and_says_why(self):
        gh, _, reply = run(self, Gh(pull_status=403))
        self.assertEqual(gh.refs, {})
        self.assertIn("Allow GitHub Actions to create and approve pull requests", reply)
        self.assertIn("EIP removed the branch", reply)


class RepositoryFileTests(unittest.TestCase):
    def test_the_repositorys_own_template_as_the_only_drift_is_refused_with_its_code_in_words(self):
        facts = copy.deepcopy(FACTS)
        gh = Gh({BUG: RENDERED[BUG], FEATURE: RENDERED[FEATURE]}, policy=POLICY_REPO_FILE)
        rendered = {BUG: RENDERED[BUG], FEATURE: RENDERED[FEATURE]}  # the host writes no pull request template for repo-file
        gh, _, reply = run(self, gh, Work(self, rendered), facts)
        self.assertEqual((gh.pulls, gh.commits, gh.refs), ([], {}, {}))
        self.assertIn("EIP did nothing for this box: the only file that differs is the repository's own pull request "
                      "template, because `templates.pullRequest.source` is `repo-file`", reply)
        self.assertIn("(templates-repo-file)", reply)

    def test_a_form_that_drifts_is_still_written_and_the_own_template_is_named(self):
        rendered = {BUG: RENDERED[BUG]}
        gh = Gh(policy=POLICY_REPO_FILE)
        gh, _, reply = run(self, gh, Work(self, rendered))
        self.assertEqual(sorted(gh.files()), [BUG, ".github/eip/controls/templates-sync-5150.json"])
        self.assertIn("`templates.pullRequest.source` is `repo-file`, so that file is the definition", gh.pulls[0]["body"])
        self.assertIn("EIP opened", reply)

    def test_a_policy_without_a_repo_file_source_in_sync_says_so(self):
        gh, _, reply = run(self, Gh(dict(RENDERED)))
        self.assertIn("(templates-in-sync)", reply)
        self.assertIn("the files already match the policy, so there is nothing to write", reply)
        self.assertNotIn("templates-repo-file", reply)


class RefusalTests(unittest.TestCase):
    def refused(self, code, gh=None, work=None, facts=FACTS, prepare=True, **env):
        gh, work, reply = run(self, gh, work, facts, prepare, **env)
        self.assertEqual((gh.pulls, gh.commits, gh.refs), ([], {}, {}), code)
        self.assertIn("EIP did nothing for this box:", reply)
        self.assertIn("(%s)" % code, reply)
        self.assertIn(act.SETTING_REFUSALS[code], reply)  # the code comes with its plain-English explanation
        return reply

    def test_every_refusal_code_has_words(self):
        for code in act.TEMPLATES_REFUSALS:
            self.assertGreater(len(act.SETTING_REFUSALS[code]), 30, code)

    def test_no_eip_version(self):
        self.refused("templates-no-version", Gh(), Work(self, EIP_VERSION=""), prepare=False)
        for bad in ("1.9.0", "v1.9", "v1.9.0; echo", "${{ x }}"):
            self.refused("templates-no-version", Gh(), Work(self, EIP_VERSION=bad), prepare=False)

    def test_a_tag_check_that_did_not_succeed_is_a_mismatch_whatever_it_says(self):
        for outcome in ("failure", "skipped", "cancelled", "", None, "Success"):
            with self.subTest(outcome=outcome):
                work = Work(self)
                if outcome is None:
                    del work.env["TAG_OUTCOME"]
                else:
                    work.env["TAG_OUTCOME"] = outcome
                self.refused("templates-version-mismatch", Gh(), work)
        self.assertIn("the tag could not be read", act.SETTING_REFUSALS["templates-version-mismatch"])

    def test_a_missing_or_swapped_output_folder_is_unsafe_never_in_sync(self):
        import shutil
        work = Work(self)
        gh = Gh()
        work.prepare(gh)
        shutil.rmtree(work.dir / "out")  # the Review Host wrote nothing and made no folder
        reply = act.act(gh, work.env, tick_event(), "act", "", ["templates-sync"], "", FACTS, DAY)
        self.assertIn("(templates-render-unsafe)", reply)
        self.assertNotIn("templates-in-sync", reply)
        os.symlink(work.dir / "workspace", work.dir / "out")  # a link in place of the folder
        self.assertIsNone(act._read_rendered(work.dir / "out"))
        os.unlink(work.dir / "out")
        (work.dir / "out").write_text("x", encoding="utf-8")  # a file in place of the folder
        self.assertIsNone(act._read_rendered(work.dir / "out"))
        self.assertEqual(gh.commits, {})
        (work.dir / "out").unlink()
        (work.dir / "out").mkdir()  # an existing folder with nothing in it
        self.assertIsNone(act._read_rendered(work.dir / "out"))
        reply = act.act(gh, work.env, tick_event(), "act", "", ["templates-sync"], "", FACTS, DAY)
        self.assertIn("(templates-render-unsafe)", reply)
        self.assertNotIn("templates-in-sync", reply)
        self.assertIn("over 64 KB", act.SETTING_REFUSALS["templates-render-unsafe"])

    def test_the_host_could_not_be_fetched_or_the_tag_does_not_match(self):
        self.refused("templates-host-unavailable", Gh(), Work(self, HOST_OUTCOME="failure"))
        self.refused("templates-host-unavailable", Gh(), Work(self, HOST_OUTCOME="skipped"))
        self.refused("templates-version-mismatch", Gh(), Work(self, TAG_OUTCOME="failure"))

    def test_the_host_refused_to_render(self):
        self.refused("templates-render-refused", Gh(), Work(self, exit_code="1"))

    def test_the_policy_could_not_be_read(self):
        facts = copy.deepcopy(FACTS)
        facts["policy"] = {"readable": False, "path": None, "source": "base", "reason": "file-unreadable"}
        self.refused("policy-unreadable", Gh(), Work(self), facts, prepare=False)
        self.refused("facts-unreadable", Gh(), Work(self), None, prepare=False)
        no_layers = copy.deepcopy(FACTS)
        del no_layers["policy"]["layers"]
        self.refused("policy-layers-unreadable", Gh(), Work(self), no_layers, prepare=False)

    def test_an_unsafe_folder_writes_nothing(self):
        cases = {"a file under .github/workflows": dict(RENDERED, **{".github/workflows/x.yml": "on: push\n"}),
                 "a path that is not a template": dict(RENDERED, **{"README.md": "x"}),
                 "two pull request templates": dict(RENDERED, **{"docs/pull_request_template.md": "x"}),
                 "a file that is too large": dict(RENDERED, **{BUG: "x" * (act.MAX_TEMPLATE_BYTES + 1)}),
                 "a NUL character": dict(RENDERED, **{BUG: "a\x00b"})}
        for name, rendered in cases.items():
            with self.subTest(name):
                self.refused("templates-render-unsafe", Gh(), Work(self, rendered))

    def test_a_link_in_the_folder_is_refused(self):
        work = Work(self)
        gh = Gh()
        work.prepare(gh)
        (work.dir / "out" / BUG).unlink()
        os.symlink("/etc/passwd", work.dir / "out" / BUG)
        reply = act.act(gh, work.env, tick_event(), "act", "", ["templates-sync"], "", FACTS, DAY)
        self.assertIn("(templates-render-unsafe)", reply)
        self.assertEqual(gh.commits, {})

    def test_a_folder_or_link_at_a_target_path_is_never_replaced(self):
        self.refused("templates-path-not-file", Gh({BUG: "dir"}))

    def test_a_policy_file_that_cannot_be_read(self):
        class Broken(Gh):
            def request(self, method, url, body=None):
                if method == "GET" and url.split("?")[0].endswith("/policy.yml"):
                    return 500, None
                return super().request(method, url, body)
        self.refused("policy-file-unreadable", Broken(), Work(self))

    def test_the_person_or_the_run_cannot_be_read(self):
        gh, work = Gh(), Work(self)
        work.prepare(gh)
        event = tick_event()
        event["sender"] = {"login": "not a login!", "type": "User"}
        reply = act.act(gh, work.env, event, "act", "", ["templates-sync"], "", FACTS, DAY)
        self.assertIn("(sender-unknown)", reply)
        work.env["RUN_ID"] = "abc"
        reply = act.act(gh, work.env, tick_event(), "act", "", ["templates-sync"], "", FACTS, DAY)
        self.assertIn("(run-unknown)", reply)


class PrepareTests(unittest.TestCase):
    def test_the_policy_files_are_written_outside_any_checkout(self):
        work = Work(self)
        self.assertIsNone(work.prepare(Gh()))
        self.assertEqual((work.dir / "workspace" / "policy.yml").read_text(encoding="utf-8"), base.POLICY)
        self.assertFalse((work.dir / "org" / "org-policy.json").exists())
        self.assertEqual(os.listdir(work.dir / "out"), [".github"] if work.rendered else [])

    def test_a_repository_without_a_policy_file_renders_from_the_layers_below(self):
        work = Work(self)
        self.assertIsNone(work.prepare(Gh(policy=None)))
        self.assertEqual((work.dir / "workspace" / "policy.yml").read_text(encoding="utf-8"), "{}\n")

    def test_the_organisation_layer_is_written_as_json(self):
        facts = copy.deepcopy(FACTS)
        facts["policy"]["orgPolicy"] = True
        facts["policy"]["layers"]["org"] = {"locked": ["templates.areas"], "templates": {"areas": {"web": ["src/**"]}}}
        work = Work(self)
        self.assertIsNone(work.prepare(Gh(), facts))
        self.assertEqual(json.loads((work.dir / "org" / "org-policy.json").read_text(encoding="utf-8")),
                         facts["policy"]["layers"]["org"])
        facts["policy"]["layers"]["org"] = None  # in use but not carried over
        self.assertEqual(act.templates_prepare(Gh(), work.env, facts), "policy-layers-unreadable")

    def test_a_working_folder_outside_the_runner_temp_is_refused(self):
        work = Work(self)
        for folder in (work.temp, "/tmp/elsewhere-eip", ""):
            with self.assertRaises(SystemExit):
                act.templates_dir(dict(work.env, TEMPLATES_DIR=folder, RUNNER_TEMP=work.temp if folder else ""))

    def test_the_command_writes_the_outcome_for_the_next_step(self):
        work = Work(self)
        facts_file = Path(work.temp) / "facts.json"
        facts_file.write_text(json.dumps(FACTS), encoding="utf-8")
        out = Path(work.temp) / "output.txt"
        env = dict(work.env, GITHUB_OUTPUT=str(out), GITHUB_EVENT_PATH="")
        self.assertEqual(act.main(["templates-prepare", "--facts", str(facts_file)], env, Gh()), 0)
        self.assertIn("prepared=true", out.read_text(encoding="utf-8"))
        self.assertEqual((work.dir / "prepare.txt").read_text(encoding="utf-8"), "ok")
        self.assertEqual(act.main(["templates-prepare", "--facts", str(Path(work.temp) / "none.json")], env, Gh()), 0)
        self.assertEqual((work.dir / "prepare.txt").read_text(encoding="utf-8"), "facts-unreadable")


class NormaliseTests(unittest.TestCase):
    def test_it_is_the_drift_checks_comparison(self):
        self.assertEqual(act.normalise("﻿a  \r\nb\t\r\n\r\n"), "a\nb")
        self.assertEqual(act.normalise("a\rb"), "a\nb")
        self.assertNotEqual(act.normalise("a\n b"), act.normalise("a\nb"))


if __name__ == "__main__":
    unittest.main()
