"""Offline tests for eip-baseline-command.py with a fake GitHub client.

Covered: the comment parser (strict pattern, one line, length cap), the reason sanitiser (mentions, Markdown, HTML,
control and format characters, workflow commands, length), the bot and permission gates (mocked collaborators answers),
the finding id check against the findings artefact of the head commit, the decisions file edit, the decisions pull request
(never the default branch or the pull request branch) and the replies.
"""
import base64
import datetime
import importlib.util
import io
import json
import tempfile
import unittest
import zipfile
from contextlib import redirect_stdout
from pathlib import Path

HERE = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("eip_baseline_command", HERE.parent / "eip-baseline-command.py")
cmd = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(cmd)

REPO = "acme-co/acme-orders-web"
FP = "0123456789abcdef0123456789abcdef"
OTHER_FP = "fedcba9876543210fedcba9876543210"
HEAD = "a" * 40
BASE = "b" * 40
NOW = datetime.datetime(2030, 1, 2, 3, 4, 5, tzinfo=datetime.timezone.utc)


def findings_zip(findings, name="findings.json"):
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as zf:
        zf.writestr(name, json.dumps({"schemaVersion": "1.4", "findings": findings}))
    return buf.getvalue()


class FakeGh:
    """Answers by path; records every call. `answers` maps a path prefix (method, path) to a value or an exception."""

    def __init__(self, answers=None, artefact=None):
        self.answers = answers or {}
        self.artefact = artefact
        self.calls = []

    def api(self, path, method="GET", payload=None):
        self.calls.append((method, path, payload))
        for (m, prefix), value in self.answers.items():
            if m == method and path.startswith(prefix):
                if isinstance(value, Exception):
                    raise value
                return value
        return None

    def get_optional(self, path):
        self.calls.append(("GET", path, None))
        for (m, prefix), value in self.answers.items():
            if m == "GET" and path.startswith(prefix):
                if isinstance(value, Exception):
                    raise value
                return value
        return None

    def download(self, path, dest):
        self.calls.append(("DOWNLOAD", path, None))
        Path(dest).write_bytes(self.artefact)

    def writes(self):
        return [c for c in self.calls if c[0] in ("POST", "PUT", "PATCH", "DELETE")]


def check_env(body, login="dev-user", user_type="User"):
    return {
        "EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_ARTIFACT_PREFIX": "eip",
        "EIP_COMMENT_BODY": body, "EIP_COMMENTER": login, "EIP_COMMENTER_TYPE": user_type,
    }


def pr_entry(number=7, base_ref="main", base_sha=BASE):
    return {"id": 1000 + number, "number": number, "head": {"ref": "feature-x", "sha": HEAD},
            "base": {"ref": base_ref, "sha": base_sha}}


def review_run(**extra):
    """A completed pull_request run of the default review workflow on HEAD, from a branch of REPO."""
    run = {"id": 5, "head_sha": HEAD, "path": ".github/workflows/eip-review.yml", "event": "pull_request",
           "status": "completed", "conclusion": "success", "head_repository": {"full_name": "Acme-Co/Acme-Orders-Web"},
           "pull_requests": [pr_entry()]}
    run.update(extra)
    return run


WORKFLOW_BLOB = "d" * 40
DEFAULT_SHA = "f" * 40
CONTENTS = f"repos/{REPO}/contents/.github/workflows/eip-review.yml?ref="


def blob(sha=WORKFLOW_BLOB):
    return {"type": "file", "path": ".github/workflows/eip-review.yml", "sha": sha}


def check_gh(permission=None, state="open", artefacts=None, artefact=None, head_repo=None, runs=None,
             head_blob=None, default_blob=None, base_blob=None, base_ref="main"):
    if permission is None:
        permission = {"permission": "write", "role_name": "write"}
    if head_repo is None:
        head_repo = {"full_name": "Acme-Co/Acme-Orders-Web"}
    if runs is None:
        runs = [review_run()]
    if artefacts is None:
        artefacts = [{"id": 11, "name": "eip-findings", "expired": False, "size_in_bytes": 500,
                      "created_at": "2030-01-01T00:00:00Z", "workflow_run": {"id": 5, "head_sha": HEAD}}]
    if artefact is None:
        artefact = findings_zip([{"Rule": "Custom-no-console-log", "File": "src/server/debug.ts", "severity": "Major", "fingerprintV2": FP},
                                 {"Rule": "Arch", "fingerprintV2": OTHER_FP}])
    return FakeGh({
        ("GET", f"repos/{REPO}/collaborators/"): permission,
        ("GET", f"repos/{REPO}/pulls/7"): {"state": state, "head": {"sha": HEAD, "repo": head_repo},
                                           "base": {"ref": base_ref, "sha": BASE, "repo": {"full_name": REPO, "default_branch": "main"}}},
        ("GET", f"repos/{REPO}/git/ref/heads/main"): {"ref": "refs/heads/main", "object": {"type": "commit", "sha": DEFAULT_SHA}},
        ("GET", CONTENTS + HEAD): blob() if head_blob is None else head_blob,
        ("GET", CONTENTS + DEFAULT_SHA): blob() if default_blob is None else default_blob,
        ("GET", CONTENTS + BASE): blob() if base_blob is None else base_blob,
        ("GET", f"repos/{REPO}/actions/runs?head_sha={HEAD}"): {"workflow_runs": runs},
        ("GET", f"repos/{REPO}/actions/runs/5/artifacts"): {"artifacts": artefacts},
    }, artefact)


def run_check(gh, env):
    with tempfile.TemporaryDirectory() as work, redirect_stdout(io.StringIO()):
        return cmd.run_check(gh, env, work)


class ParseCommandTests(unittest.TestCase):
    def test_dismiss_with_reason(self):
        self.assertEqual(cmd.parse_command(f"/eip dismiss {FP} test fixture, not real"), ("dismiss", FP, "test fixture, not real"))

    def test_accept_without_reason_and_surrounding_white_space(self):
        self.assertEqual(cmd.parse_command(f"  /eip accept {FP}\n"), ("accept", FP, None))

    def test_not_commands(self):
        for body in (
            "", "LGTM", f"/eip dismiss {FP[:-1]} short id", f"/eip dismiss {FP.upper()} upper case",
            f"/eip ignore {FP} x", f"please /eip dismiss {FP} x", f"/eip dismiss {FP}x reason",
            f"/eip dismiss {FP} reason\nsecond line", f"/eip dismiss {FP} reason\r\n/eip accept {OTHER_FP}",
            f"/EIP dismiss {FP} x", f"/eip  dismiss{FP} x", None, 42,
        ):
            self.assertIsNone(cmd.parse_command(body), repr(body))

    def test_overlong_comment_is_not_a_command(self):
        self.assertIsNone(cmd.parse_command(f"/eip dismiss {FP} " + "x" * cmd.COMMENT_MAX))


class SanitiseReasonTests(unittest.TestCase):
    def test_plain_text_is_kept(self):
        self.assertEqual(cmd.sanitise_reason("Synthetic key in a test fixture (not real)."), "Synthetic key in a test fixture (not real).")

    def test_active_characters_are_removed(self):
        out = cmd.sanitise_reason("@octo-team <img src=x> `code` [link](https://example.test) | # * $(id) ::warning::x &#64;a &amp;")
        for bad in ("@", "&", "<", ">", "`", "[", "]", "|", "#", "*", "$"):
            self.assertNotIn(bad, out)
        self.assertNotIn("::warning::", out)

    def test_links_are_broken(self):
        out = cmd.sanitise_reason("see https://example.test/a//b and www.example.test or WWW.example.test, awww.ok "
                                  "_www.evil.example __www.evil.example a_www.evil.example GH-12 gh-3 GHX-4")
        self.assertNotIn("//", out)
        self.assertNotIn("www.", out.lower())
        self.assertNotIn("_", out)
        self.assertIn("https:/ /example.test/a/ /b", out)
        self.assertIn("www .example.test", out)
        self.assertIn("awww .ok", out)
        self.assertIn(" www .evil.example a www .evil.example", out)
        self.assertIn("GH -12 gh -3 GHX-4", out)

    def test_underscores_go_so_no_emphasis_forms(self):
        self.assertEqual(cmd.sanitise_reason("__bold__ _em_ snake_case"), "bold em snake case")

    def test_control_format_and_bidi_characters_are_removed(self):
        out = cmd.sanitise_reason("a\x00b‮c​d\x1b[31me")
        self.assertEqual(out, "a b c d 31me")

    def test_newlines_collapse_so_no_output_can_be_injected(self):
        self.assertEqual(cmd.sanitise_reason("one\ntwo=three\r\nfour"), "one two=three four")

    def test_length_is_capped(self):
        self.assertEqual(len(cmd.sanitise_reason("word " * 200)), cmd.REASON_MAX - 1)

    def test_nothing_readable_is_empty(self):
        for raw in ("", "   ", "@@@ ``` <>", "...", None):
            self.assertEqual(cmd.sanitise_reason(raw), "", repr(raw))


class GateTests(unittest.TestCase):
    def test_permission_answers(self):
        allowed = [{"permission": "admin"}, {"permission": "write"}, {"permission": "write", "role_name": "maintain"}]
        # role_name is not trusted: a custom role can carry any name.
        refused = [{"permission": "read", "role_name": "maintain"}, {"permission": "read", "role_name": "admin"},
                   {"role_name": "write"}, {"permission": "maintain"},
                   {"permission": "read"}, {"permission": "none"}, {"permission": "read", "role_name": "triage"},
                   {}, None, [], "write", {"permission": ["write"]}]
        for answer in allowed:
            self.assertTrue(cmd.permission_allows(answer), answer)
        for answer in refused:
            self.assertFalse(cmd.permission_allows(answer), answer)

    def test_bots(self):
        self.assertTrue(cmd.is_bot("dependabot[bot]", "Bot"))
        self.assertTrue(cmd.is_bot("helper[bot]", "User"))
        self.assertTrue(cmd.is_bot("dev-user", "Organization"))
        self.assertFalse(cmd.is_bot("dev-user", "User"))


class CheckModeTests(unittest.TestCase):
    def test_valid_dismiss_is_accepted_with_the_rule(self):
        gh = check_gh()
        out = run_check(gh, check_env(f"/eip dismiss {FP} Synthetic fixture @someone"))
        self.assertEqual(out["outcome"], "accepted")
        self.assertEqual((out["verb"], out["fingerprint"], out["rule"], out["login"], out["pr"], out["head-sha"]), ("dismiss", FP, "Custom-no-console-log", "dev-user", "7", HEAD))
        self.assertEqual(out["reason"], "Synthetic fixture someone")
        self.assertEqual(gh.writes(), [])
        self.assertIn(("GET", f"repos/{REPO}/collaborators/dev-user/permission", None), gh.calls)

    def test_managed_user_login_with_underscore_is_allowed(self):
        gh = check_gh()
        out = run_check(gh, check_env(f"/eip accept {FP}", login="dev-user_acme"))
        self.assertEqual((out["outcome"], out["login"]), ("accepted", "dev-user_acme"))

    def test_fork_pull_request_is_rejected_before_the_artefact_is_read(self):
        for head_repo in ({"full_name": "dev-user/acme-orders-web"}, {"full_name": None}, {}, "x"):
            gh = check_gh(head_repo=head_repo)
            out = run_check(gh, check_env(f"/eip dismiss {FP} reason"))
            self.assertEqual((out["outcome"], out["code"]), ("rejected", "fork-pr"), head_repo)
            self.assertFalse([c for c in gh.calls if "actions/" in c[1] or c[0] == "DOWNLOAD"], head_repo)
            self.assertEqual(gh.writes(), [])
        # A deleted head repository (null) counts as a fork.
        gh = FakeGh({
            ("GET", f"repos/{REPO}/collaborators/"): {"permission": "admin"},
            ("GET", f"repos/{REPO}/pulls/7"): {"state": "open", "head": {"sha": HEAD, "repo": None}},
        })
        self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["code"], "fork-pr")

    def test_fork_reply_is_the_fixed_message(self):
        gh = FakeGh()
        body = cmd.run_reply(gh, {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CODE": "fork-pr", "EIP_FINGERPRINT": FP})
        self.assertEqual(body, "Decisions cannot be recorded from a fork pull request; record it from a branch of this repository, or add the entry to the decisions file in a pull request.")

    def test_artefacts_are_looked_up_through_the_runs_of_the_head_commit(self):
        gh = check_gh()
        run_check(gh, check_env(f"/eip accept {FP}"))
        paths = [c[1] for c in gh.calls]
        self.assertIn(f"repos/{REPO}/actions/runs?head_sha={HEAD}&event=pull_request&status=completed&per_page=100&page=1", paths)
        self.assertIn(f"repos/{REPO}/actions/runs/5/artifacts?name=eip-findings&per_page=100", paths)
        self.assertFalse([p for p in paths if p.startswith(f"repos/{REPO}/actions/artifacts?")])

    def test_run_from_a_fork_on_the_same_commit_is_not_read(self):
        for head_repository in ({"full_name": "outsider/acme-orders-web"}, None, "acme-co/acme-orders-web"):
            gh = check_gh(runs=[review_run(head_repository=head_repository)])
            self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["code"], "no-review-run", head_repository)
            self.assertFalse([c for c in gh.calls if "/runs/5/artifacts" in c[1]])

    def test_run_of_another_commit_is_not_read(self):
        gh = check_gh(runs=[review_run(head_sha="c" * 40)])
        out = run_check(gh, check_env(f"/eip accept {FP}"))
        self.assertEqual((out["outcome"], out["code"]), ("rejected", "no-review-run"))
        self.assertFalse([c for c in gh.calls if "/runs/5/artifacts" in c[1] or c[0] == "DOWNLOAD"])

    def test_forged_artefact_from_another_workflow_is_refused(self):
        # A workflow added on the pull request's branch runs on the head commit and uploads its own eip-findings.
        for path in (".github/workflows/forge.yml", ".github/workflows/eip-review.yml.bak", "eip-review.yml",
                     ".github/workflows/sub/eip-review.yml", ".github/workflows/eip-review.yml@evil.yml",
                     ".github/workflows/eip-review.yml@refs/heads/feature-x", ".github/workflows/eip-review.yml ",
                     ".GITHUB/workflows/eip-review.yml", None, 5):
            gh = check_gh(runs=[review_run(path=path)])
            out = run_check(gh, check_env(f"/eip dismiss {FP} reason"))
            self.assertEqual((out["outcome"], out["code"]), ("rejected", "no-review-run"), path)
            self.assertFalse([c for c in gh.calls if "/artifacts" in c[1] or c[0] == "DOWNLOAD"], path)
            self.assertEqual(gh.writes(), [])

    def test_forged_run_beside_the_review_run_is_not_read(self):
        runs = [review_run(id=9, path=".github/workflows/forge.yml"), review_run()]
        gh = check_gh(runs=runs)
        self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["outcome"], "accepted")
        self.assertFalse([c for c in gh.calls if "/runs/9/" in c[1]])

    def test_run_of_another_event_is_refused(self):
        for event in ("push", "pull_request_target", "merge_group", "workflow_dispatch", "issue_comment", None):
            gh = check_gh(runs=[review_run(event=event)])
            self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["code"], "no-review-run", event)
            self.assertFalse([c for c in gh.calls if "/artifacts" in c[1]], event)

    def test_run_that_has_not_completed_is_refused(self):
        for status in ("in_progress", "queued", "waiting", None):
            gh = check_gh(runs=[review_run(status=status, conclusion=None)])
            self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["code"], "no-review-run", status)

    def test_matching_review_run_is_accepted_whatever_its_conclusion(self):
        # A gate that fails still uploads its findings, so a failed review run counts.
        for conclusion in ("success", "failure"):
            out = run_check(check_gh(runs=[review_run(conclusion=conclusion)]), check_env(f"/eip accept {FP}"))
            self.assertEqual((out["outcome"], out["head-sha"]), ("accepted", HEAD), conclusion)

    def test_review_workflow_input_selects_the_run(self):
        runs = [review_run(path=".github/workflows/quality.yaml")]
        env = {**check_env(f"/eip accept {FP}"), "EIP_REVIEW_WORKFLOW": ".github/workflows/quality.yaml"}
        gh = check_gh(runs=runs)
        gh.answers[("GET", f"repos/{REPO}/contents/.github/workflows/quality.yaml?ref=")] = blob()
        self.assertEqual(run_check(gh, env)["outcome"], "accepted")
        # A run of the default path is then refused.
        gh = check_gh()
        gh.answers[("GET", f"repos/{REPO}/contents/.github/workflows/quality.yaml?ref=")] = blob()
        self.assertEqual(run_check(gh, env)["code"], "no-review-run")
        # An empty value means the default.
        self.assertEqual(run_check(check_gh(), {**env, "EIP_REVIEW_WORKFLOW": ""})["outcome"], "accepted")

    def test_malformed_review_workflow_is_a_wiring_fault(self):
        for value in ("../evil.yml", ".github/workflows/../x.yml", "/abs/.github/workflows/x.yml", ".github/workflows/x.txt",
                      ".github/workflows/a b.yml", ".github/workflows/x.yml\n"):
            with self.assertRaises(cmd.ConfigError, msg=value):
                run_check(check_gh(), {**check_env(f"/eip accept {FP}"), "EIP_REVIEW_WORKFLOW": value})

    def test_identical_review_workflow_blob_is_accepted(self):
        gh = check_gh()
        self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["outcome"], "accepted")
        paths = [c[1] for c in gh.calls]
        self.assertIn(CONTENTS + HEAD, paths)
        self.assertIn(CONTENTS + DEFAULT_SHA, paths)

    def test_changed_review_workflow_is_refused_before_any_artefact_is_read(self):
        # The pull request edits its own copy of the review workflow, which a pull_request run uses before any review.
        gh = check_gh(head_blob=blob("e" * 40))
        out = run_check(gh, check_env(f"/eip dismiss {FP} reason"))
        self.assertEqual((out["outcome"], out["code"]), ("rejected", "review-workflow-changed"))
        self.assertFalse([c for c in gh.calls if "actions/" in c[1] or c[0] == "DOWNLOAD"])
        self.assertEqual(gh.writes(), [])

    def test_missing_review_workflow_is_refused(self):
        not_a_file = {"type": "dir", "sha": WORKFLOW_BLOB}
        for head_blob, default_blob in ((False, None), (None, False), (not_a_file, None), (blob("x"), None), (blob(None), blob(None))):
            # False stands for a 404 (get_optional answers None).
            gh = check_gh(head_blob=head_blob, default_blob=default_blob)
            for key, value in ((CONTENTS + HEAD, head_blob), (CONTENTS + DEFAULT_SHA, default_blob)):
                if value is False:
                    del gh.answers[("GET", key)]
            out = run_check(gh, check_env(f"/eip accept {FP}"))
            self.assertEqual(out["code"], "review-workflow-changed", (head_blob, default_blob))

    def test_missing_default_branch_is_refused(self):
        gh = check_gh()
        gh.answers[("GET", f"repos/{REPO}/pulls/7")] = {"state": "open", "head": {"sha": HEAD, "repo": {"full_name": REPO}}}
        self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["code"], "review-workflow-changed")

    def test_changed_review_workflow_reply_says_why(self):
        body = cmd.run_reply(FakeGh(), {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CODE": "review-workflow-changed",
                                        "EIP_VERB": "accept", "EIP_FINGERPRINT": FP})
        self.assertIn("is not the same file as on the default branch", body)

    def test_default_branch_is_read_by_commit_sha_not_by_name(self):
        gh = check_gh()
        self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["outcome"], "accepted")
        paths = [c[1] for c in gh.calls]
        self.assertIn(f"repos/{REPO}/git/ref/heads/main", paths)
        self.assertFalse([p for p in paths if p.endswith("?ref=main")])
        # A ref answer that is not the branch's commit (a tag ref, a tag object, no SHA, a 404) is refused.
        for answer in ({"ref": "refs/tags/main", "object": {"type": "commit", "sha": DEFAULT_SHA}},
                       {"ref": "refs/heads/main", "object": {"type": "tag", "sha": DEFAULT_SHA}},
                       {"ref": "refs/heads/main", "object": {"type": "commit", "sha": "main"}}, [], None):
            gh = check_gh()
            if answer is None:
                del gh.answers[("GET", f"repos/{REPO}/git/ref/heads/main")]
            else:
                gh.answers[("GET", f"repos/{REPO}/git/ref/heads/main")] = answer
            self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["code"], "review-workflow-changed", answer)

    def test_pull_request_not_into_the_default_branch_is_refused(self):
        gh = check_gh(base_ref="release-1")
        out = run_check(gh, check_env(f"/eip accept {FP}"))
        self.assertEqual((out["outcome"], out["code"]), ("rejected", "base-not-default"))
        self.assertFalse([c for c in gh.calls if "actions/" in c[1] or c[0] == "DOWNLOAD"])
        body = cmd.run_reply(FakeGh(), {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CODE": "base-not-default",
                                        "EIP_VERB": "accept", "EIP_FINGERPRINT": FP})
        self.assertIn("does not target the default branch", body)

    def test_run_into_an_edited_base_is_refused(self):
        # A write collaborator opens the pull request into `evil-base`, whose review workflow is edited; the merge ref of
        # the pull_request run takes that copy. The run's entry names another base.
        gh = check_gh(runs=[review_run(pull_requests=[pr_entry(base_ref="evil-base", base_sha="c" * 40)])])
        self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["code"], "no-review-run")
        self.assertFalse([c for c in gh.calls if "/artifacts" in c[1]])

    def test_run_of_another_pull_request_on_the_same_head_is_refused(self):
        for entries in ([pr_entry(number=8, base_ref="evil-base", base_sha="c" * 40)], [pr_entry(number=8)]):
            gh = check_gh(runs=[review_run(pull_requests=entries)])
            self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["code"], "no-review-run", entries)
        # Beside this pull request's own run, the other pull request's run is never read.
        runs = [review_run(id=9, pull_requests=[pr_entry(number=8, base_ref="evil-base", base_sha="c" * 40)]), review_run()]
        gh = check_gh(runs=runs)
        self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["outcome"], "accepted")
        self.assertFalse([c for c in gh.calls if "/runs/9/" in c[1]])

    def test_run_with_no_pull_requests_is_refused(self):
        for entries in ([], None, "7", [7], [{"number": "7", "base": {"ref": "main", "sha": BASE}}],
                        [{"number": 7, "base": {"ref": "main"}}], [{"number": 7}]):
            gh = check_gh(runs=[review_run(pull_requests=entries)])
            self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["code"], "no-review-run", entries)

    def test_base_commit_with_another_workflow_copy_is_refused(self):
        for base_blob in (blob("e" * 40), {"type": "dir"}):
            gh = check_gh(base_blob=base_blob)
            out = run_check(gh, check_env(f"/eip accept {FP}"))
            self.assertEqual((out["outcome"], out["code"]), ("rejected", "review-workflow-changed"), base_blob)
            self.assertFalse([c for c in gh.calls if "/artifacts" in c[1] or c[0] == "DOWNLOAD"])
        gh = check_gh()
        del gh.answers[("GET", CONTENTS + BASE)]
        self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["code"], "review-workflow-changed")

    def test_runs_are_read_across_pages(self):
        filler = [review_run(id=100 + n, path=".github/workflows/other.yml") for n in range(cmd.RUNS_PAGE_SIZE)]
        gh = check_gh()
        runs_key = ("GET", f"repos/{REPO}/actions/runs?head_sha={HEAD}")
        del gh.answers[runs_key]
        prefix = f"repos/{REPO}/actions/runs?head_sha={HEAD}&event=pull_request&status=completed&per_page={cmd.RUNS_PAGE_SIZE}&page="
        gh.answers = {("GET", prefix + "1"): {"workflow_runs": filler}, ("GET", prefix + "2"): {"workflow_runs": [review_run()]}, **gh.answers}
        self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["outcome"], "accepted")
        # The page loop stops at a cap.
        gh = check_gh(runs=filler)
        self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}"))["code"], "no-review-run")
        self.assertEqual(len([c for c in gh.calls if "/actions/runs?" in c[1]]), cmd.RUNS_MAX_PAGES)

    def test_artefact_of_another_run_is_not_used(self):
        artefacts = [{"id": 11, "name": "eip-findings", "expired": False, "size_in_bytes": 500,
                      "created_at": "2030-01-01T00:00:00Z", "workflow_run": {"id": 9, "head_sha": HEAD}}]
        self.assertEqual(run_check(check_gh(artefacts=artefacts), check_env(f"/eip accept {FP}"))["code"], "no-artefact")

    def test_no_matching_run_reply_says_why(self):
        body = cmd.run_reply(FakeGh(), {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CODE": "no-review-run",
                                        "EIP_VERB": "dismiss", "EIP_FINGERPRINT": FP})
        self.assertTrue(body.startswith(f"EIP did not record the decision on finding `{FP}`: no completed `pull_request` run of the EIP review workflow"), body)
        self.assertIn("`review-workflow`", body)
        body = cmd.run_reply(FakeGh(), {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CODE": "no-review-run",
                                        "EIP_VERB": "explain", "EIP_FINGERPRINT": FP})
        self.assertTrue(body.startswith(f"EIP could not explain finding `{FP}`: no completed `pull_request` run"), body)

    def test_maintain_role_is_allowed(self):
        out = run_check(check_gh(permission={"permission": "write", "role_name": "maintain"}), check_env(f"/eip accept {FP}"))
        self.assertEqual(out["outcome"], "accepted")

    def test_read_permission_is_ignored_before_any_other_call(self):
        gh = check_gh(permission={"permission": "read", "role_name": "read"})
        out = run_check(gh, check_env(f"/eip dismiss {FP} reason", login="drive-by-user"))
        self.assertEqual(out, {"outcome": "ignored"})
        self.assertEqual([c[1] for c in gh.calls], [f"repos/{REPO}/collaborators/drive-by-user/permission"])

    def test_permission_lookup_failure_is_ignored(self):
        gh = check_gh(permission=RuntimeError("gh api failed (HTTP 404)"))
        self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}")), {"outcome": "ignored"})

    def test_bot_is_ignored_without_any_call(self):
        gh = check_gh()
        self.assertEqual(run_check(gh, check_env(f"/eip accept {FP}", login="helper[bot]", user_type="Bot")), {"outcome": "ignored"})
        self.assertEqual(gh.calls, [])

    def test_non_command_is_ignored_without_any_call(self):
        gh = check_gh()
        self.assertEqual(run_check(gh, check_env("/eip please dismiss everything")), {"outcome": "ignored"})
        self.assertEqual(gh.calls, [])

    def test_unknown_id_is_rejected(self):
        out = run_check(check_gh(), check_env(f"/eip dismiss {'c' * 32} reason"))
        self.assertEqual((out["outcome"], out["code"]), ("rejected", "unknown-id"))

    def test_dismiss_without_a_readable_reason_is_rejected(self):
        out = run_check(check_gh(), check_env(f"/eip dismiss {FP} @@@"))
        self.assertEqual((out["outcome"], out["code"]), ("rejected", "no-reason"))

    def test_accept_with_a_reason_is_rejected(self):
        out = run_check(check_gh(), check_env(f"/eip accept {FP} because"))
        self.assertEqual((out["outcome"], out["code"]), ("rejected", "accept-reason"))

    def test_closed_pull_request_is_rejected(self):
        out = run_check(check_gh(state="closed"), check_env(f"/eip accept {FP}"))
        self.assertEqual(out["code"], "not-open")

    def test_artefact_of_another_commit_or_expired_is_not_used(self):
        artefacts = [
            {"id": 11, "name": "eip-findings", "expired": False, "size_in_bytes": 500, "workflow_run": {"head_sha": "c" * 40}},
            {"id": 12, "name": "eip-findings", "expired": True, "size_in_bytes": 500, "workflow_run": {"head_sha": HEAD}},
            {"id": 13, "name": "other-findings", "expired": False, "size_in_bytes": 500, "workflow_run": {"head_sha": HEAD}},
        ]
        out = run_check(check_gh(artefacts=artefacts), check_env(f"/eip accept {FP}"))
        self.assertEqual(out["code"], "no-artefact")

    def test_oversized_or_unexpected_artefact_is_rejected(self):
        big = [{"id": 11, "name": "eip-findings", "expired": False, "size_in_bytes": cmd.ZIP_CAP + 1, "workflow_run": {"id": 5, "head_sha": HEAD}}]
        self.assertEqual(run_check(check_gh(artefacts=big), check_env(f"/eip accept {FP}"))["code"], "bad-artefact")
        wrong = findings_zip([{"fingerprintV2": FP}], name="../findings.json")
        self.assertEqual(run_check(check_gh(artefact=wrong), check_env(f"/eip accept {FP}"))["code"], "bad-artefact")

    def test_rule_that_is_not_a_plain_name_is_dropped(self):
        artefact = findings_zip([{"Rule": "x`<b>", "fingerprintV2": FP}])
        out = run_check(check_gh(artefact=artefact), check_env(f"/eip accept {FP}"))
        self.assertEqual((out["outcome"], out["rule"]), ("accepted", ""))

    def test_outputs_are_single_lines(self):
        out = run_check(check_gh(), check_env(f"/eip dismiss {FP} a reason"))
        with tempfile.NamedTemporaryFile("r+") as handle:
            cmd.write_outputs(handle.name, out)
            lines = Path(handle.name).read_text().splitlines()
        self.assertIn("outcome=accepted", lines)
        self.assertIn("reason=a reason", lines)
        with self.assertRaises(cmd.ConfigError):
            cmd.write_outputs("/dev/null", {"reason": "a\nb=c"})


class NotDismissableTests(unittest.TestCase):
    """A SecretScan, Blocker or file-less finding cannot be dismissed: its v2 fingerprint can match a different finding later."""

    CASES = {
        "secret by rule": {"Rule": "SecretScan", "File": "cfg/settings.py", "severity": "Major"},
        "secret by plugin": {"Rule": "Custom-key", "sourcePlugin": "SecretScan", "File": "cfg/settings.py", "severity": "Minor"},
        "ingested secret": {"Rule": "gitleaks.generic-api-key", "sourcePlugin": "SarifIngest", "Category": "Ingest", "File": "cfg/settings.py", "severity": "Major", "secret": True},
        "blocker": {"Rule": "Custom-no-console-log", "File": "src/server/debug.ts", "severity": "Blocker"},
        "no file": {"Rule": "TestExpectation", "File": "", "severity": "Minor"},
        "file missing": {"Rule": "PrRisk", "severity": "Info"},
    }

    def artefact(self, finding):
        return findings_zip([{**finding, "fingerprintV2": FP}])

    def test_dismiss_is_rejected_with_a_fixed_code(self):
        for name, finding in self.CASES.items():
            with self.subTest(name):
                gh = check_gh(artefact=self.artefact(finding))
                out = run_check(gh, check_env(f"/eip dismiss {FP} Synthetic fixture"))
                self.assertEqual((out["outcome"], out["code"]), ("rejected", "not-dismissable"))
                self.assertEqual(gh.writes(), [])

    def test_accept_stays_allowed(self):
        for name, finding in self.CASES.items():
            with self.subTest(name):
                out = run_check(check_gh(artefact=self.artefact(finding)), check_env(f"/eip accept {FP}"))
                self.assertEqual(out["outcome"], "accepted")

    def test_a_file_finding_below_blocker_can_be_dismissed(self):
        finding = {"Rule": "ArchitectureBoundary", "File": "src/ui/cart.tsx", "severity": "Major", "sourcePlugin": "ArchitectureBoundary"}
        self.assertFalse(cmd.dismiss_refused(finding))
        self.assertTrue(cmd.dismiss_refused({**finding, "severity": "blocker"}))

    def test_an_ingested_finding_is_refused_only_when_marked_secret(self):
        ingested = {"Rule": "deps.DEP-0001", "sourcePlugin": "SarifIngest", "Category": "Ingest", "File": "package.json", "severity": "Major"}
        self.assertFalse(cmd.dismiss_refused(ingested))
        self.assertFalse(cmd.dismiss_refused({**ingested, "secret": False}))
        self.assertFalse(cmd.dismiss_refused({**ingested, "secret": "true"}))
        self.assertTrue(cmd.dismiss_refused({**ingested, "secret": True}))

    def test_the_reply_points_to_a_policy_suppression(self):
        gh = FakeGh()
        with redirect_stdout(io.StringIO()):
            body = cmd.run_reply(gh, {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CODE": "not-dismissable", "EIP_FINGERPRINT": FP, "EIP_VERB": "dismiss"})
        self.assertIn("cannot be dismissed", body)
        self.assertIn("policy suppression", body)


class OutOfScopeRefusalTests(unittest.TestCase):
    """`/eip dismiss` refuses PrHygiene-OutOfScope, however the id is spelled and whether it is named by id or by fingerprint."""

    ID_SPELLINGS = (
        "PrHygiene-OutOfScope", "prhygiene-outofscope", "PRHYGIENE-OUTOFSCOPE", "PrHygiene_OutOfScope", "PrHygiene.OutOfScope",
        "PrHygieneOutOfScope", "Pr-Hygiene-Out-Of-Scope", "PrHygiene\u200b-OutOfScope", "Pr\u00adHygiene-OutOfScope",
        "\ufeffPrHygiene-OutOfScope", "PrHygiene\u2060-Out\u200dOfScope", "PrHygiene\u202e-OutOfScope",
        "\uff30\uff52\uff28ygiene-OutOfScope", "PrHygiene-Scope", "prhygiene-scope",
    )

    def refused(self, body):
        gh = check_gh(artefact=findings_zip([{"Rule": "PrHygiene-Scope", "Id": "PrHygiene-OutOfScope", "File": "src/a.ts", "severity": "Minor", "fingerprintV2": FP}]))
        out = run_check(gh, check_env(body))
        self.assertEqual(gh.writes(), [])
        return out

    def test_the_exact_id_is_refused_with_a_fixed_code(self):
        out = self.refused("/eip dismiss PrHygiene-OutOfScope Synthetic fixture")
        self.assertEqual((out["outcome"], out["code"], out["fingerprint"]), ("rejected", "out-of-scope", ""))

    def test_case_punctuation_and_invisible_character_variants_are_refused(self):
        for spelling in self.ID_SPELLINGS:
            with self.subTest(spelling):
                out = self.refused(f"/eip dismiss {spelling} Synthetic fixture")
                self.assertEqual((out["outcome"], out.get("code")), ("rejected", "out-of-scope"))

    def test_white_space_variants_are_refused(self):
        for body in (
            "/eip  dismiss  PrHygiene-OutOfScope  reason", "/eip\tdismiss\tPrHygiene-OutOfScope\treason",
            "  /eip dismiss PrHygiene-OutOfScope reason \n", "/eip dismiss PrHygiene-OutOfScope",
        ):
            with self.subTest(body):
                self.assertEqual(self.refused(body)["code"], "out-of-scope")

    def test_the_refusal_comes_before_the_reason_check_and_needs_write_permission(self):
        self.assertEqual(self.refused("/eip dismiss PrHygiene-OutOfScope")["code"], "out-of-scope")
        gh = check_gh(permission={"permission": "read"})
        self.assertEqual(run_check(gh, check_env("/eip dismiss PrHygiene-OutOfScope reason"))["outcome"], "ignored")

    def test_a_finding_with_the_id_or_rule_is_refused_by_fingerprint(self):
        for name, finding in {
            "id": {"Id": "PrHygiene-OutOfScope", "Rule": "Other", "File": "src/a.ts", "severity": "Minor"},
            "id spelled differently": {"id": "prhygiene\u200b-OUTOFSCOPE", "File": "src/a.ts", "severity": "Minor"},
            "rule": {"Rule": "PrHygiene-Scope", "File": "src/a.ts", "severity": "Minor"},
        }.items():
            with self.subTest(name):
                gh = check_gh(artefact=findings_zip([{**finding, "fingerprintV2": FP}]))
                out = run_check(gh, check_env(f"/eip dismiss {FP} Synthetic fixture"))
                self.assertEqual((out["outcome"], out["code"]), ("rejected", "out-of-scope"))
                self.assertEqual(gh.writes(), [])

    def test_accept_and_other_findings_are_not_affected(self):
        scope = findings_zip([{"Rule": "PrHygiene-Scope", "Id": "PrHygiene-OutOfScope", "File": "src/a.ts", "severity": "Minor", "fingerprintV2": FP}])
        self.assertEqual(run_check(check_gh(artefact=scope), check_env(f"/eip accept {FP}"))["outcome"], "accepted")
        other = findings_zip([{"Rule": "PrHygiene-Title", "Id": "PrHygiene-TitleTooShort", "File": "src/a.ts", "severity": "Minor", "fingerprintV2": FP}])
        self.assertEqual(run_check(check_gh(artefact=other), check_env(f"/eip dismiss {FP} Synthetic fixture"))["outcome"], "accepted")

    def test_other_non_fingerprint_ids_are_not_commands(self):
        for body in ("/eip dismiss PrHygiene-Title reason", "/eip dismiss PrHygiene-OutOfScopeX reason", "/eip accept PrHygiene-OutOfScope",
                     "/eip explain PrHygiene-OutOfScope", "/eip dismiss PrHygiene-OutOfScope reason\nsecond line"):
            with self.subTest(body):
                self.assertIsNone(cmd.parse_command(body))

    def test_id_key_folds_every_spelling_and_nothing_else(self):
        self.assertEqual({cmd.id_key(s) for s in self.ID_SPELLINGS[:-2]}, {"prhygieneoutofscope"})
        self.assertEqual(cmd.id_key(None), "")
        self.assertFalse(cmd.is_out_of_scope_id("PrHygiene-Title"))
        self.assertFalse(cmd.is_out_of_scope_id(""))

    def test_the_reply_names_the_alternatives_and_has_no_fingerprint(self):
        gh = FakeGh()
        with redirect_stdout(io.StringIO()):
            body = cmd.run_reply(gh, {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CODE": "out-of-scope", "EIP_FINGERPRINT": "", "EIP_VERB": "dismiss"})
        self.assertIn("cannot be dismissed", body)
        self.assertIn("policy suppression", body)
        self.assertNotIn("on finding", body)


class ApplyDecisionTests(unittest.TestCase):
    ENTRY = {"fingerprint": FP, "decision": "dismissed", "reason": "Synthetic fixture", "rule": "SecretScan",
             "decidedBy": "dev-user", "sourcePullRequest": 7, "sourceHeadSha": HEAD, "recordedAt": "2030-01-02T03:04:05Z"}

    def test_new_file(self):
        doc = json.loads(cmd.apply_decision(None, self.ENTRY))
        self.assertEqual(doc, {"schemaVersion": "1.1", "kind": "eip-baseline-decisions", "decisions": [self.ENTRY]})

    def test_entry_is_added_sorted_and_unknown_properties_are_kept(self):
        existing = {"schemaVersion": "1.3", "kind": "eip-baseline-decisions", "note": "kept",
                    "decisions": [{"fingerprint": OTHER_FP, "decision": "accepted", "extra": 1}]}
        doc = json.loads(cmd.apply_decision(json.dumps(existing), self.ENTRY))
        self.assertEqual([d["fingerprint"] for d in doc["decisions"]], [FP, OTHER_FP])
        self.assertEqual(doc["note"], "kept")
        self.assertEqual(doc["decisions"][1]["extra"], 1)
        self.assertEqual(doc["schemaVersion"], "1.3")

    def test_a_later_decision_replaces_the_earlier_one(self):
        first = cmd.apply_decision(None, {**self.ENTRY, "decision": "accepted", "reason": None})
        doc = json.loads(cmd.apply_decision(first, self.ENTRY))
        self.assertEqual(doc["decisions"], [self.ENTRY])

    def test_a_new_dismissal_keeps_the_expiry_of_the_earlier_one(self):
        first = cmd.apply_decision(None, {**self.ENTRY, "expires": "2030-12-31"})
        entry = {**self.ENTRY, "reason": "Renewed"}
        doc = json.loads(cmd.apply_decision(first, entry, now=NOW))
        self.assertEqual(doc["decisions"][0]["expires"], "2030-12-31")
        self.assertEqual(doc["decisions"][0]["reason"], "Renewed")
        self.assertEqual(entry["expires"], "2030-12-31")

    def test_an_expired_expiry_is_dropped_when_the_dismissal_is_renewed(self):
        first = cmd.apply_decision(None, {**self.ENTRY, "expires": "2030-01-01"})
        entry = {**self.ENTRY, "reason": "Renewed"}
        doc = json.loads(cmd.apply_decision(first, entry, now=NOW))
        self.assertNotIn("expires", doc["decisions"][0])
        self.assertNotIn("expires", entry)
        self.assertEqual(doc["decisions"][0]["reason"], "Renewed")

    def test_an_expiry_on_the_current_day_is_still_kept(self):
        first = cmd.apply_decision(None, {**self.ENTRY, "expires": "2030-01-02"})
        doc = json.loads(cmd.apply_decision(first, dict(self.ENTRY), now=NOW))
        self.assertEqual(doc["decisions"][0]["expires"], "2030-01-02")

    def test_an_impossible_date_is_not_carried_over(self):
        first = cmd.apply_decision(None, {**self.ENTRY, "expires": "2030-02-31"})
        doc = json.loads(cmd.apply_decision(first, dict(self.ENTRY), now=NOW))
        self.assertNotIn("expires", doc["decisions"][0])

    def test_an_acceptance_or_a_malformed_expiry_is_not_carried_over(self):
        first = cmd.apply_decision(None, {**self.ENTRY, "expires": "2030-12-31"})
        doc = json.loads(cmd.apply_decision(first, {**self.ENTRY, "decision": "accepted", "reason": None}))
        self.assertNotIn("expires", doc["decisions"][0])
        bad = cmd.apply_decision(None, {**self.ENTRY, "expires": "soon\nnow"})
        self.assertNotIn("expires", json.loads(cmd.apply_decision(bad, dict(self.ENTRY)))["decisions"][0])

    def test_invalid_files_are_refused(self):
        for text in ("not json", "[]", '{"kind":"eip-baseline","schemaVersion":"1.0","fingerprints":[]}',
                     '{"kind":"eip-baseline-decisions","schemaVersion":"2.0","decisions":[]}',
                     '{"kind":"eip-baseline-decisions","decisions":[]}',
                     '{"kind":"eip-baseline-decisions","schemaVersion":"1.0","decisions":{}}',
                     '{"kind":"eip-baseline-decisions","schemaVersion":"1.0","decisions":[],"x":NaN}'):
            with self.assertRaises(cmd.Rejected, msg=text) as ctx:
                cmd.apply_decision(text, self.ENTRY)
            self.assertEqual(ctx.exception.code, "bad-decisions-file")


def record_env(**overrides):
    env = {
        "EIP_REPOSITORY": REPO, "EIP_RUN_ID": "99", "EIP_RUN_ATTEMPT": "2", "EIP_HEAD_SHA": HEAD, "EIP_PR_NUMBER": "7", "EIP_VERB": "dismiss", "EIP_FINGERPRINT": FP,
        "EIP_COMMENTER": "dev-user", "EIP_RULE": "SecretScan", "EIP_REASON": "Synthetic fixture",
        "EIP_DECISIONS_PATH": ".github/eip/baseline-decisions.json",
    }
    env.update(overrides)
    return env


def record_gh(existing=None, extra=None):
    contents = None  # get_optional answers None for a 404
    if existing is not None:
        raw = existing.encode("utf-8")
        contents = {"type": "file", "encoding": "base64", "size": len(raw), "sha": "f" * 40, "content": base64.b64encode(raw).decode()}
    return FakeGh({
        ("GET", f"repos/{REPO}/contents/"): contents,
        ("GET", f"repos/{REPO}/git/ref/heads/main"): {"object": {"sha": BASE}},
        ("GET", f"repos/{REPO}"): {"default_branch": "main"},
        ("POST", f"repos/{REPO}/pulls"): {"number": 8, "html_url": f"https://github.com/{REPO}/pull/8"},
        **(extra or {}),
    })


def open_pr(gh, env):
    with redirect_stdout(io.StringIO()):
        return cmd.run_open_pr(gh, env, now=NOW)


class OpenPullRequestTests(unittest.TestCase):
    def test_opens_a_pull_request_from_a_new_branch_and_replies(self):
        gh = record_gh()
        url = open_pr(gh, record_env())
        self.assertEqual(url, f"https://github.com/{REPO}/pull/8")
        writes = gh.writes()
        self.assertEqual([(m, p) for m, p, _ in writes], [
            ("POST", f"repos/{REPO}/git/refs"),
            ("PUT", f"repos/{REPO}/contents/.github/eip/baseline-decisions.json"),
            ("POST", f"repos/{REPO}/pulls"),
            ("POST", f"repos/{REPO}/issues/7/comments"),
        ])
        branch = writes[0][2]["ref"]
        self.assertEqual(branch, f"refs/heads/eip-baseline/dismiss-{FP[:12]}-99-2")
        self.assertEqual(writes[0][2]["sha"], BASE)
        put = writes[1][2]
        self.assertEqual(put["branch"], branch[len("refs/heads/"):])
        self.assertNotIn("sha", put)
        doc = json.loads(base64.b64decode(put["content"]))
        self.assertEqual(doc["decisions"], [{
            "fingerprint": FP, "decision": "dismissed", "reason": "Synthetic fixture", "rule": "SecretScan",
            "decidedBy": "dev-user", "sourcePullRequest": 7, "sourceHeadSha": HEAD, "recordedAt": "2030-01-02T03:04:05Z"}])
        pull = writes[2][2]
        self.assertEqual((pull["base"], pull["head"]), ("main", put["branch"]))
        self.assertIn("`dev-user`", pull["body"])
        self.assertNotIn("@dev-user", pull["body"])
        self.assertIn("pull request #8", writes[3][2]["body"])

    def test_a_kept_expiry_is_named_in_the_reply(self):
        existing = json.dumps({"schemaVersion": "1.1", "kind": "eip-baseline-decisions", "decisions": [
            {"fingerprint": FP, "decision": "dismissed", "reason": "Old", "decidedBy": "dev-user", "sourceHeadSha": HEAD, "expires": "2030-12-31"}]})
        gh = record_gh(existing)
        open_pr(gh, record_env())
        writes = gh.writes()
        self.assertEqual(json.loads(base64.b64decode(writes[1][2]["content"]))["decisions"][0]["expires"], "2030-12-31")
        self.assertIn("expiry date 2030-12-31 is kept", writes[3][2]["body"])

    def test_existing_file_is_updated_with_its_sha(self):
        existing = json.dumps({"schemaVersion": "1.0", "kind": "eip-baseline-decisions", "decisions": []})
        gh = record_gh(existing)
        open_pr(gh, record_env(EIP_VERB="accept", EIP_REASON="ignored for accept"))
        put = next(p for m, path, p in gh.calls if m == "PUT")
        self.assertEqual(put["sha"], "f" * 40)
        entry = json.loads(base64.b64decode(put["content"]))["decisions"][0]
        self.assertEqual((entry["decision"], entry["reason"]), ("accepted", None))

    def test_never_writes_to_the_default_or_the_pull_request_branch(self):
        gh = record_gh()
        open_pr(gh, record_env())
        for method, path, payload in gh.writes():
            self.assertNotIn("git/refs/heads/main", path)
            if payload and "branch" in payload:
                self.assertTrue(payload["branch"].startswith("eip-baseline/"))
            self.assertNotIn("merge", path)

    def test_branch_is_deleted_when_a_later_step_fails(self):
        for failing in (("PUT", f"repos/{REPO}/contents/"), ("POST", f"repos/{REPO}/pulls")):
            gh = record_gh(extra={failing: RuntimeError("gh api failed: HTTP 422")})
            with self.assertRaises(RuntimeError), redirect_stdout(io.StringIO()):
                cmd.run_open_pr(gh, record_env(), now=NOW)
            self.assertEqual(gh.writes()[-1][:2], ("DELETE", f"repos/{REPO}/git/refs/heads/eip-baseline/dismiss-{FP[:12]}-99-2"), failing)
            self.assertFalse([c for c in gh.writes() if c[1].endswith("/comments")], failing)

    def test_missing_pull_request_answer_deletes_the_branch(self):
        gh = record_gh(extra={("POST", f"repos/{REPO}/pulls"): {}})
        with self.assertRaises(cmd.ConfigError), redirect_stdout(io.StringIO()):
            cmd.run_open_pr(gh, record_env(), now=NOW)
        self.assertEqual(gh.writes()[-1][0], "DELETE")

    def test_values_are_revalidated(self):
        bad = [
            {"EIP_FINGERPRINT": "x" * 32}, {"EIP_VERB": "delete"}, {"EIP_PR_NUMBER": "7; rm"},
            {"EIP_COMMENTER": "a b"}, {"EIP_REASON": "@@"}, {"EIP_DECISIONS_PATH": "../outside.json"},
            {"EIP_DECISIONS_PATH": "/etc/x.json"}, {"EIP_DECISIONS_PATH": ".github/eip/decisions.yml"},
            {"EIP_HEAD_SHA": "abc"}, {"EIP_HEAD_SHA": ""},
        ]
        for override in bad:
            with self.assertRaises(cmd.ConfigError, msg=override):
                cmd.validate_values(record_env(**override))
        self.assertEqual(cmd.validate_values(record_env(EIP_RULE="x`y"))["rule"], "")

    def test_invalid_decisions_file_replies_and_fails(self):
        gh = record_gh('{"kind":"something-else"}')
        with redirect_stdout(io.StringIO()):
            code = cmd.main(["open-pr"], record_env(), gh)
        self.assertEqual(code, 1)
        writes = gh.writes()
        self.assertEqual(len(writes), 1)
        self.assertEqual(writes[0][1], f"repos/{REPO}/issues/7/comments")
        self.assertIn("not a valid decisions file", writes[0][2]["body"])


class IncludedResponseTests(unittest.TestCase):
    def test_status_and_body(self):
        self.assertEqual(cmd.parse_included('HTTP/2.0 404 Not Found\r\nContent-Type: application/json\r\n\r\n{"message":"Not Found"}'),
                         (404, '{"message":"Not Found"}'))
        self.assertEqual(cmd.parse_included("HTTP/2.0 200 OK\nX: y\n\n{}"), (200, "{}"))
        self.assertEqual(cmd.parse_included("not a response"), (None, ""))
        # A body that mentions 404 is not a 404.
        self.assertEqual(cmd.parse_included('HTTP/2.0 200 OK\n\n{"name":"404.json"}')[0], 200)


class GetOptionalTests(unittest.TestCase):
    """Gh.get_optional against a stub `gh` that prints an included response and exits like gh does."""

    def stub(self, output, code):
        import stat
        d = Path(tempfile.mkdtemp())
        self.addCleanup(lambda: [p.unlink() for p in d.iterdir()] and None or d.rmdir())
        (d / "out").write_text(output)
        path = d / "gh"
        path.write_text(f"#!/bin/sh\ncat '{d / 'out'}'\nexit {code}\n")
        path.chmod(path.stat().st_mode | stat.S_IEXEC)
        return cmd.Gh(str(path))

    def test_404_is_none(self):
        self.assertIsNone(self.stub('HTTP/2.0 404 Not Found\nA: b\n\n{"message":"Not Found"}', 1).get_optional("repos/x/y/contents/f"))

    def test_200_is_the_answer(self):
        self.assertEqual(self.stub('HTTP/2.0 200 OK\nA: b\n\n{"type":"file"}', 0).get_optional("repos/x/y/contents/f"), {"type": "file"})

    def test_other_failures_raise(self):
        for out, code in (('HTTP/2.0 403 Forbidden\n\n{"message":"404 in text"}', 1), ("", 1)):
            with self.assertRaises(RuntimeError):
                self.stub(out, code).get_optional("repos/x/y/contents/f")


class ReplyTests(unittest.TestCase):
    def test_reply_uses_a_fixed_message(self):
        gh = FakeGh()
        body = cmd.run_reply(gh, {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CODE": "unknown-id", "EIP_FINGERPRINT": FP})
        self.assertIn(f"`{FP}`", body)
        self.assertIn(cmd.REJECTIONS["unknown-id"], body)
        self.assertEqual(gh.writes()[0][1], f"repos/{REPO}/issues/7/comments")

    def test_unknown_code_is_a_wiring_fault(self):
        with redirect_stdout(io.StringIO()):
            self.assertEqual(cmd.main(["reply"], {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CODE": "made-up"}, FakeGh()), 1)

    def test_unknown_mode_fails(self):
        with redirect_stdout(io.StringIO()):
            self.assertEqual(cmd.main(["push"], {}, FakeGh()), 1)


if __name__ == "__main__":
    unittest.main()
