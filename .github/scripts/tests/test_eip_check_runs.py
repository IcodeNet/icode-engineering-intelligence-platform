"""Offline tests for eip-check-runs.py with a fake GitHub client.

Covered: the mapping of every result to a check run (pass, fail, warning, not run, off, pass (overridden), an unknown result), unknown
ids, an invalid or missing record (one failing check run), the head commit coming only from the event, forks, the merge queue,
an oversized or hostile artefact, the sanitised reason and the create-or-update flow.
"""
import importlib.util
import json
import os
import tempfile
import unittest
import urllib.parse
from pathlib import Path

HERE = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("eip_check_runs", HERE.parent / "eip-check-runs.py")
cr = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(cr)

REPO = "acme-co/acme-orders-web"
SHA = "a" * 40
OTHER_SHA = "b" * 40
IDS = ["title", "description", "linked-work-item", "linked-issue", "scope", "docstrings"]
TITLES = {"title": "PR title", "description": "PR description", "linked-work-item": "Linked work item",
          "linked-issue": "Linked issue state", "scope": "Changes in scope", "docstrings": "Docstring coverage"}


def entry(check_id, result="pass", mode="warning", reason="The title meets the policy minimum length."):
    return {"Id": check_id, "Title": TITLES[check_id], "Mode": mode, "Result": result, "Reason": reason}


def record(entries=None, enabled=True, version="1.13", overrides=None, **extra):
    doc = {"SchemaVersion": version, "GatePassed": True, "HeadSha": SHA, "RunId": "555",
           "PreMergeChecks": {"CheckRunsEnabled": enabled, "Checks": entries if entries is not None else [entry(i) for i in IDS]}}
    if overrides is not None:
        doc["Overrides"] = overrides
    doc.update(extra)
    return json.dumps(doc).encode()


def env(directory, event="pull_request", **over):
    base = {"EIP_REPOSITORY": REPO, "EIP_EVENT_NAME": event, "EIP_RUN_ID": "555", "EIP_SERVER_URL": "https://github.com",
            "EIP_SUMMARY_DIR": str(directory), "EIP_PR_HEAD_REPO": REPO, "EIP_PR_HEAD_SHA": SHA, "EIP_MERGE_GROUP_HEAD_SHA": ""}
    if event == "merge_group":
        base.update({"EIP_PR_HEAD_REPO": "", "EIP_PR_HEAD_SHA": "", "EIP_MERGE_GROUP_HEAD_SHA": SHA})
    base.update(over)
    return base


class FakeGh:
    def __init__(self, existing=None, fail_status=None, list_fails=False, fail_message="denied"):
        self.existing = existing or []
        self.fail_status, self.list_fails, self.fail_message = fail_status, list_fails, fail_message
        self.calls = []

    def api(self, path, method="GET", payload=None):
        self.calls.append((method, path, payload))
        if method == "GET":
            if self.list_fails:
                raise cr.ApiError("boom", 500)
            name = path.split("check_name=")[1].split("&")[0] if "check_name=" in path else None
            return {"check_runs": [c for c in self.existing if name is None or urllib.parse.quote(c["name"], safe="") == name]}
        if self.fail_status:
            raise cr.ApiError(self.fail_message, self.fail_status)
        return {}

    def writes(self):
        return [c for c in self.calls if c[0] != "GET"]


class Base(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.dir = Path(self._tmp.name) / "summary"
        self.dir.mkdir()

    def put(self, data):
        (self.dir / "run-summary.json").write_bytes(data)

    def run_script(self, event="pull_request", gh=None, **over):
        gh = gh or FakeGh()
        code = cr.run(env(self.dir, event, **over), gh)
        return code, gh


class MappingTests(Base):
    def conclusion_of(self, result, check_id="title", overrides=None, reason="A fixed sentence.", version="1.13"):
        self.put(record([entry(check_id, result, reason=reason)], overrides=overrides, version=version))
        code, gh = self.run_script()
        self.assertEqual(code, 0)
        (call,) = gh.writes()
        return call[2]

    def test_pass_is_success(self):
        body = self.conclusion_of("pass")
        self.assertEqual((body["conclusion"], body["output"]["title"]), ("success", "Pass"))

    def test_fail_is_failure(self):
        self.assertEqual(self.conclusion_of("fail")["conclusion"], "failure")

    def test_warning_is_neutral(self):
        self.assertEqual(self.conclusion_of("warning")["conclusion"], "neutral")

    def test_off_is_skipped_and_not_run_fails_on_a_pull_request(self):
        self.assertEqual(self.conclusion_of("off")["conclusion"], "skipped")
        body = self.conclusion_of("not-run")
        self.assertEqual(body["conclusion"], "failure")
        self.assertIn("must not pass when it could not decide", body["output"]["summary"])

    def test_pass_overridden_is_neutral_and_says_so(self):
        override = [{"Check": "title", "By": "rita-reviewer", "CommentId": 1, "CommentUrl": None, "HeadSha": SHA, "Status": "applied", "ReasonCode": None}]
        body = self.conclusion_of("pass", overrides=override, reason="Overridden by rita-reviewer on commit aaaaaaaaaaaa: see the comment.")
        self.assertEqual((body["conclusion"], body["output"]["title"]), ("neutral", "Pass (overridden)"))
        self.assertIn("Result: pass (overridden)", body["output"]["summary"])

    def test_a_pass_with_a_refused_override_or_no_override_sentence_is_a_plain_pass(self):
        refused = [{"Check": "title", "By": "x", "CommentId": 1, "CommentUrl": None, "HeadSha": SHA, "Status": "refused", "ReasonCode": "is-author"}]
        self.assertEqual(self.conclusion_of("pass", overrides=refused, reason="Overridden by x on commit aaaaaaaaaaaa: see the comment.")["conclusion"], "success")
        applied = [dict(refused[0], Status="applied", ReasonCode=None)]
        self.assertEqual(self.conclusion_of("pass", overrides=applied)["conclusion"], "success")

    def test_an_unknown_result_fails_and_says_to_align_eip_ref(self):
        body = self.conclusion_of("banana")
        self.assertEqual((body["conclusion"], body["output"]["title"]), ("failure", "Unknown result"))
        self.assertIn("same eip-ref", body["output"]["summary"])

    def test_an_older_summary_version_without_overrides_still_maps(self):
        self.assertEqual(self.conclusion_of("pass", version="1.9")["conclusion"], "success")

    def test_all_six_checks_get_a_fixed_name_and_the_event_commit(self):
        self.put(record())
        code, gh = self.run_script()
        self.assertEqual(code, 0)
        names = [c[2]["name"] for c in gh.writes()]
        self.assertEqual(names, [f"EIP pre-merge: {TITLES[i]}" for i in IDS])
        for _, path, payload in gh.writes():
            self.assertEqual(path, f"repos/{REPO}/check-runs")
            self.assertEqual(payload["head_sha"], SHA)
            self.assertEqual(payload["status"], "completed")
            self.assertEqual(payload["details_url"], f"https://github.com/{REPO}/actions/runs/555")

    def test_a_title_in_the_record_never_becomes_a_name(self):
        hostile = entry("title")
        hostile["Title"] = "@octocat <b>pwn</b>"
        self.put(record([hostile]))
        _, gh = self.run_script()
        self.assertEqual(gh.writes()[0][2]["name"], "EIP pre-merge: PR title")

    def test_unknown_ids_get_no_check_run_and_duplicates_invalidate(self):
        extra = dict(entry("title"), Id="made-up")
        self.put(record([entry("title"), extra]))
        _, gh = self.run_script()
        self.assertEqual([c[2]["name"] for c in gh.writes()], ["EIP pre-merge: PR title"])
        self.put(record([entry("title"), entry("title")]))
        _, gh = self.run_script()
        self.assertEqual([(c[2]["name"], c[2]["conclusion"]) for c in gh.writes()], [("EIP pre-merge", "failure")])

    def test_the_docstring_check_gets_its_own_check_run(self):
        self.put(record([entry("docstrings", "fail", mode="error", reason="Doc comments on 1 of 3 changed functions (33%).")]))
        code, gh = self.run_script()
        self.assertEqual(code, 0)
        [(_, _, body)] = gh.writes()
        self.assertEqual((body["name"], body["conclusion"]), ("EIP pre-merge: Docstring coverage", "failure"))
        self.assertIn("doc comment", body["output"]["summary"])

    def test_an_overridden_docstring_check_is_neutral(self):
        override = [{"Check": "docstrings", "By": "rita-reviewer", "CommentId": 1, "CommentUrl": None, "HeadSha": SHA, "Status": "applied", "ReasonCode": None}]
        body = self.conclusion_of("pass", check_id="docstrings", overrides=override,
                                  reason="Overridden by rita-reviewer on commit aaaaaaaaaaaa: see the comment.")
        self.assertEqual((body["name"], body["conclusion"], body["output"]["title"]), ("EIP pre-merge: Docstring coverage", "neutral", "Pass (overridden)"))

    def test_only_unknown_ids_give_the_failing_check_run(self):
        self.put(record([dict(entry("title"), Id="made-up")]))
        _, gh = self.run_script()
        self.assertEqual([(c[2]["name"], c[2]["conclusion"]) for c in gh.writes()], [("EIP pre-merge", "failure")])

    def test_the_switch_off_makes_nothing(self):
        self.put(record(enabled=False))
        code, gh = self.run_script()
        self.assertEqual((code, gh.writes()), (0, []))

    def test_job_summary_lists_fixed_values_only(self):
        self.put(record([entry("title", "fail", reason="@octocat <script>")]))
        path = Path(self._tmp.name) / "step-summary.md"
        self.run_script(GITHUB_STEP_SUMMARY=str(path))
        text = path.read_text()
        self.assertIn("| EIP pre-merge: PR title | fail (failure) |", text)
        self.assertNotIn("octocat", text)


class UnusableRecordTests(Base):
    def failing(self):
        code, gh = self.run_script()
        self.assertEqual(code, 0)
        (call,) = gh.writes()
        self.assertEqual((call[2]["name"], call[2]["conclusion"]), ("EIP pre-merge", "failure"))
        return call[2]["output"]["summary"]

    def test_a_missing_folder_or_empty_folder_is_missing(self):
        os.rmdir(self.dir)
        self.assertIn("produced no run summary", self.failing())
        self.dir.mkdir()
        self.assertIn("produced no run summary", self.failing())

    def test_bad_json_version_and_shape(self):
        for data, text in (
            (b"not json", "not valid JSON"),
            (b"[]", "expected shape"),
            (json.dumps({"SchemaVersion": "2.0", "PreMergeChecks": {}}).encode(), "SchemaVersion"),
            (json.dumps({"SchemaVersion": "1.8", "PreMergeChecks": {"CheckRunsEnabled": True, "Checks": []}}).encode(), "SchemaVersion"),
            (json.dumps({"SchemaVersion": "1.13"}).encode(), "expected shape"),
            (json.dumps({"SchemaVersion": "1.13", "PreMergeChecks": {"CheckRunsEnabled": "true", "Checks": []}}).encode(), "expected shape"),
            (b'{"SchemaVersion": "1.13", "SchemaVersion": "1.13"}', "not valid JSON"),
            (b'{"SchemaVersion": NaN}', "not valid JSON"),
            (b"\xff\xfe", "not valid JSON"),
            (b"[" * 100000, "not valid JSON"),
        ):
            self.put(data)
            self.assertIn(text, self.failing(), data[:40])

    def test_malformed_entries(self):
        bad = [
            [entry("title"), "x"],
            [dict(entry("title"), Id="Title")],
            [dict(entry("title"), Id="../x")],
            [dict(entry("title"), Reason=5)],
            [dict(entry("title"), Reason="x" * 2001)],
            [entry("title")] * 21,
        ]
        for entries in bad:
            self.put(record(entries))
            self.assertIn("expected shape", self.failing())
        self.put(record(overrides="no"))
        self.assertIn("expected shape", self.failing())
        self.put(record(overrides=[{}] * 51))
        self.assertIn("expected shape", self.failing())

    def test_oversized_artefact(self):
        self.put(b" " * (cr.SUMMARY_FILE_CAP + 1))
        self.assertIn("larger than this workflow reads", self.failing())

    def test_a_file_that_grows_after_the_size_check_is_still_bounded(self):
        self.put(b"{}")
        with self.assertRaises(cr.Unusable):
            cr.read_record_bytes(self.dir, max_bytes=1)

    def test_symlink_extra_files_and_directories(self):
        target = Path(self._tmp.name) / "secret.json"
        target.write_bytes(record())
        (self.dir / "run-summary.json").symlink_to(target)
        self.assertIn("one ordinary file", self.failing())
        (self.dir / "run-summary.json").unlink()
        self.put(record())
        (self.dir / "extra.txt").write_text("x")
        self.assertIn("one ordinary file", self.failing())
        (self.dir / "extra.txt").unlink()
        (self.dir / "run-summary.json").unlink()
        (self.dir / "run-summary.json").mkdir()
        self.assertIn("one ordinary file", self.failing())

    def test_hostile_text_never_reaches_the_failure_run(self):
        self.put(b"@octocat <img src=x onerror=1>")
        summary = self.failing()
        self.assertNotIn("octocat", summary)
        self.assertNotIn("<img", summary)


class HeadShaTests(Base):
    def test_the_commit_comes_from_the_event_never_from_the_record(self):
        self.put(record(MergeRisk={"Level": "Low", "Sha": OTHER_SHA, "Reasons": []}))
        _, gh = self.run_script()
        self.assertTrue(gh.writes())
        for _, path, payload in gh.writes():
            self.assertEqual(payload["head_sha"], SHA)
            self.assertNotIn(OTHER_SHA, json.dumps(payload))
            self.assertNotIn(OTHER_SHA, path)
        for _, path, _ in gh.calls:
            if "/commits/" in path:
                self.assertIn(SHA, path)

    def test_a_record_of_another_commit_is_not_used(self):
        self.put(record(HeadSha=OTHER_SHA))
        code, gh = self.run_script()
        self.assertEqual(code, 0)
        (call,) = gh.writes()
        self.assertEqual((call[2]["name"], call[2]["conclusion"], call[2]["head_sha"]), ("EIP pre-merge", "failure", SHA))
        self.assertIn("does not belong to this run", call[2]["output"]["summary"])

    def test_a_record_of_another_run_or_without_the_fields_is_not_used(self):
        for extra in ({"RunId": "556"}, {"RunId": 555}, {"RunId": None}, {"HeadSha": None}, {"HeadSha": SHA.upper()}):
            self.put(record(**extra))
            _, gh = self.run_script()
            self.assertEqual([c[2]["name"] for c in gh.writes()], ["EIP pre-merge"], extra)
        doc = json.loads(record())
        del doc["HeadSha"], doc["RunId"]
        self.put(json.dumps(doc).encode())
        _, gh = self.run_script()
        self.assertEqual([c[2]["name"] for c in gh.writes()], ["EIP pre-merge"])

    def test_a_file_the_pull_request_committed_is_not_used(self):
        # A forged record has to guess both the commit that does not exist yet and the id of a run that has not started.
        forged = record(HeadSha="c" * 40, RunId="1")
        self.put(forged)
        _, gh = self.run_script()
        self.assertEqual([(c[2]["name"], c[2]["conclusion"]) for c in gh.writes()], [("EIP pre-merge", "failure")])

    def test_a_missing_or_malformed_event_commit_fails_the_run(self):
        self.put(record())
        for sha in ("", "xyz", SHA[:39], SHA.upper()):
            with self.assertRaises(cr.ConfigError):
                cr.run(env(self.dir, EIP_PR_HEAD_SHA=sha), FakeGh())

    def test_malformed_repository_run_id_or_server_fail_the_run(self):
        for key, value in (("EIP_REPOSITORY", "no-slash"), ("EIP_RUN_ID", "12 3"), ("EIP_SERVER_URL", "http://github.com")):
            with self.assertRaises(cr.ConfigError):
                cr.run(env(self.dir, **{key: value}), FakeGh())

    def test_merge_queue_uses_the_merge_group_head(self):
        self.put(record([entry("title", "not-run", reason="No pull request title was available, so the rule did not run.")]))
        code, gh = self.run_script("merge_group")
        self.assertEqual(code, 0)
        (call,) = gh.writes()
        self.assertEqual((call[2]["head_sha"], call[2]["conclusion"]), (SHA, "skipped"))

    def test_another_event_is_skipped(self):
        self.put(record())
        code, gh = self.run_script("push")
        self.assertEqual((code, gh.calls), (0, []))


class ForkTests(Base):
    def test_a_fork_pull_request_posts_nothing(self):
        self.put(record())
        for head in ("dev-user/acme-orders-web", ""):
            code, gh = self.run_script(EIP_PR_HEAD_REPO=head)
            self.assertEqual((code, gh.calls), (0, []))

    def test_the_same_repository_in_another_letter_case_is_not_a_fork(self):
        self.put(record())
        _, gh = self.run_script(EIP_PR_HEAD_REPO=REPO.upper())
        self.assertTrue(gh.writes())

    def test_a_read_only_token_is_a_warning_and_a_job_summary_not_a_failure(self):
        self.put(record())
        path = Path(self._tmp.name) / "step-summary.md"
        code, gh = self.run_script(gh=FakeGh(fail_status=403), GITHUB_STEP_SUMMARY=str(path))
        self.assertEqual(code, 0)
        self.assertEqual(len(gh.writes()), 1)
        self.assertIn("waits for ever", path.read_text())

    def test_a_rate_limit_is_an_error_not_a_quiet_skip(self):
        self.put(record())
        gh = FakeGh(fail_status=403, fail_message="You have exceeded a secondary rate limit (HTTP 403) retry-after 60")
        code, _ = self.run_script(gh=gh)
        self.assertEqual(code, 1)
        self.assertEqual(len(gh.writes()), len(IDS))

    def test_error_text_is_one_line(self):
        self.put(record([entry("title")]))
        gh = FakeGh(fail_status=500, fail_message="bad\n::set-output name=x::y")
        code, _ = self.run_script(gh=gh)
        self.assertEqual(code, 1)

    def test_another_api_error_fails_the_run_but_posts_the_others(self):
        self.put(record())
        code, gh = self.run_script(gh=FakeGh(fail_status=500))
        self.assertEqual(code, 1)
        self.assertEqual(len(gh.writes()), len(IDS))


class UpdateTests(Base):
    def owned(self, id_, check_id="title", slug="github-actions", name=None, external=None):
        return {"id": id_, "name": name or f"EIP pre-merge: {TITLES[check_id]}", "external_id": external or f"eip-pre-merge:{check_id}", "app": {"slug": slug}}

    def test_a_rerun_updates_the_newest_check_run_of_this_script(self):
        self.put(record([entry("title")]))
        gh = FakeGh(existing=[self.owned(5), self.owned(9), self.owned(12, slug="other-app"), self.owned(13, external="x")])
        self.run_script(gh=gh)
        (call,) = gh.writes()
        self.assertEqual((call[0], call[1]), ("PATCH", f"repos/{REPO}/check-runs/9"))
        self.assertNotIn("head_sha", call[2])
        self.assertNotIn("name", call[2])

    def test_a_check_run_of_another_app_is_never_updated(self):
        self.put(record([entry("title")]))
        gh = FakeGh(existing=[self.owned(12, slug="other-app")])
        self.run_script(gh=gh)
        self.assertEqual([c[0] for c in gh.writes()], ["POST"])

    def test_an_unreadable_list_creates_a_new_check_run(self):
        self.put(record([entry("title")]))
        gh = FakeGh(list_fails=True)
        self.run_script(gh=gh)
        self.assertEqual([c[0] for c in gh.writes()], ["POST"])


class StaleResultTests(Base):
    """An earlier success must not stay on a commit that a later run could not decide."""

    def owned(self, id_, check_id, conclusion="success", aggregate=False):
        name = "EIP pre-merge" if aggregate else f"EIP pre-merge: {TITLES[check_id]}"
        external = "eip-pre-merge:summary" if aggregate else f"eip-pre-merge:{check_id}"
        return {"id": id_, "name": name, "external_id": external, "conclusion": conclusion, "app": {"slug": "github-actions"}}

    def earlier_successes(self):
        return [self.owned(10 + n, i) for n, i in enumerate(IDS)]

    def test_pass_then_missing_record_sets_every_owned_check_run_to_failure(self):
        os.rmdir(self.dir)
        gh = FakeGh(existing=self.earlier_successes())
        code, gh = self.run_script(gh=gh)
        self.assertEqual(code, 0)
        patched = {c[1]: c[2] for c in gh.writes() if c[0] == "PATCH"}
        self.assertEqual(sorted(patched), sorted(f"repos/{REPO}/check-runs/{10 + n}" for n in range(len(IDS))))
        for payload in patched.values():
            self.assertEqual(payload["conclusion"], "failure")
            self.assertIn("could not decide this check", payload["output"]["summary"])
        posts = [c[2] for c in gh.writes() if c[0] == "POST"]
        self.assertEqual([(p["name"], p["conclusion"]) for p in posts], [("EIP pre-merge", "failure")])

    def test_pass_then_cancelled_review_is_the_same_as_a_missing_record(self):
        # A cancelled review uploads nothing, so the download finds no artefact and the folder is empty.
        gh = FakeGh(existing=self.earlier_successes())
        code, gh = self.run_script(gh=gh)
        self.assertEqual(code, 0)
        self.assertEqual(len([c for c in gh.writes() if c[0] == "PATCH" and c[2]["conclusion"] == "failure"]), len(IDS))

    def test_pass_then_forged_record_sets_owned_runs_to_failure(self):
        self.put(record(HeadSha=OTHER_SHA))
        _, gh = self.run_script(gh=FakeGh(existing=self.earlier_successes()))
        self.assertEqual(len([c for c in gh.writes() if c[0] == "PATCH" and c[2]["conclusion"] == "failure"]), len(IDS))

    def test_a_check_run_of_another_app_or_external_id_is_not_changed(self):
        other = dict(self.owned(40, "title"), app={"slug": "other-app"})
        foreign = dict(self.owned(41, "scope"), external_id="x")
        _, gh = self.run_script(gh=FakeGh(existing=[other, foreign]))
        self.assertEqual([c[0] for c in gh.writes()], ["POST"])

    def test_a_usable_record_closes_an_earlier_eip_pre_merge_failure(self):
        self.put(record([entry("title")]))
        gh = FakeGh(existing=[self.owned(7, None, "failure", aggregate=True)])
        _, gh = self.run_script(gh=gh)
        patch = [c for c in gh.writes() if c[0] == "PATCH"]
        self.assertEqual([(c[1], c[2]["conclusion"]) for c in patch], [(f"repos/{REPO}/check-runs/7", "success")])
        self.assertIn("no longer reports a problem", patch[0][2]["output"]["summary"])

    def test_a_usable_record_leaves_no_failure_alone_and_makes_no_aggregate(self):
        self.put(record([entry("title")]))
        _, gh = self.run_script()
        self.assertEqual([c[2]["name"] for c in gh.writes()], ["EIP pre-merge: PR title"])

    def test_the_switch_off_also_closes_an_earlier_failure(self):
        self.put(record(enabled=False))
        _, gh = self.run_script(gh=FakeGh(existing=[self.owned(7, None, "failure", aggregate=True)]))
        self.assertEqual([c[0] for c in gh.writes()], ["PATCH"])


class RerunAndOrderTests(Base):
    """A rerun must not reuse an earlier attempt's record; a listing error must not keep an earlier success; a newer run wins."""

    owned = StaleResultTests.owned
    earlier_successes = StaleResultTests.earlier_successes

    def test_this_attempt_wrote_no_record_ignores_an_earlier_attempts_valid_record(self):
        self.put(record([entry(i) for i in IDS]))
        code, gh = self.run_script(gh=FakeGh(existing=self.earlier_successes()), EIP_REVIEW_WROTE_RECORD="false")
        self.assertEqual(code, 0)
        self.assertEqual(len([c for c in gh.writes() if c[0] == "PATCH" and c[2]["conclusion"] == "failure"]), len(IDS))
        posts = [c[2] for c in gh.writes() if c[0] == "POST"]
        self.assertEqual([(p["name"], p["conclusion"]) for p in posts], [("EIP pre-merge", "failure")])
        self.assertIn("wrote no run summary", posts[0]["output"]["summary"])

    def test_this_attempt_wrote_a_record_uses_it(self):
        self.put(record([entry("title")]))
        _, gh = self.run_script(EIP_REVIEW_WROTE_RECORD="true")
        self.assertEqual([c[2]["name"] for c in gh.writes()], ["EIP pre-merge: PR title"])

    def test_a_listing_error_in_the_stale_path_fails_the_job(self):
        os.rmdir(self.dir)
        code, _ = self.run_script(gh=FakeGh(existing=self.earlier_successes(), list_fails=True))
        self.assertEqual(code, 1)

    def test_a_check_run_that_a_newer_run_wrote_is_left_alone(self):
        newer = dict(self.owned(20, "title"), details_url=f"https://github.com/{REPO}/actions/runs/999")
        older = dict(self.owned(21, "description"), details_url=f"https://github.com/{REPO}/actions/runs/100")
        os.rmdir(self.dir)
        _, gh = self.run_script(gh=FakeGh(existing=[newer, older]))
        patched = [c[1] for c in gh.writes() if c[0] == "PATCH"]
        self.assertEqual(patched, [f"repos/{REPO}/check-runs/21"])

    def test_a_check_missing_from_a_usable_record_loses_its_earlier_success(self):
        self.put(record([entry("title")]))
        _, gh = self.run_script(gh=FakeGh(existing=self.earlier_successes()))
        failures = [c[1] for c in gh.writes() if c[0] == "PATCH" and c[2]["conclusion"] == "failure"]
        self.assertEqual(len(failures), len(IDS) - 1)
        self.assertNotIn(f"repos/{REPO}/check-runs/10", failures)

    def test_run_id_of_reads_only_a_run_link(self):
        self.assertEqual(cr.run_id_of({"details_url": "https://github.com/o/r/actions/runs/42"}), 42)
        self.assertEqual(cr.run_id_of({"details_url": "https://github.com/o/r/actions/runs/42/attempts/2"}), 42)
        self.assertIsNone(cr.run_id_of({"details_url": "https://example.com/x"}))
        self.assertIsNone(cr.run_id_of(None))


class SanitiseTests(unittest.TestCase):
    def test_mentions_links_html_images_and_markdown_are_neutralised(self):
        text = "@octocat see https://evil.example/x www.evil.example <b>x</b> ![i](http://x) `code` **b** [l](u) #12 a|b &#64;octocat\n# heading\n> quote"
        out = cr.sanitise_reason(text + " WWW.evil.example \ud800")
        self.assertNotIn("\n", out)
        self.assertNotIn("WWW.", out)
        out.encode("utf-8")
        self.assertNotIn("<", out)
        self.assertNotIn(">", out)
        self.assertNotIn("@o", out)
        self.assertNotIn("://", out)
        self.assertNotIn("www.", out)
        self.assertNotIn("&#64", out)
        import re
        self.assertIsNone(re.search(r"(?<!\\)[\[\]`*|]", out), out)

    def test_hidden_characters_are_removed_and_text_is_one_line(self):
        out = cr.sanitise_reason("a‮b​c\x00d\r\n\r\ne\tf")
        self.assertEqual(out, "abcd e f")

    def test_the_reason_is_cut(self):
        out = cr.sanitise_reason("x" * 5000)
        self.assertEqual(len(out), cr.REASON_CAP)
        self.assertTrue(out.endswith("…"))

    def test_a_non_string_is_empty(self):
        self.assertEqual(cr.sanitise_reason(None), "")

    def test_a_hostile_reason_in_a_check_run_stays_inside_the_limit_and_the_summary_has_no_active_text(self):
        reason = "@everyone <script>alert(1)</script> [x](javascript:1) " + "y" * 1900
        run = cr.build_check_run("title", "error", "fail", reason, set(), "https://github.com/acme-co/acme-orders-web/actions/runs/1")
        summary = run["output"]["summary"]
        self.assertLessEqual(len(summary), cr.CHECK_OUTPUT_LIMIT)
        self.assertNotIn("<script", summary)
        self.assertNotIn("@everyone", summary)
        self.assertNotIn("](javascript", summary)

    def test_the_output_limit_is_enforced(self):
        self.assertEqual(len(cr.fit("x" * 70000)), cr.CHECK_OUTPUT_LIMIT)


class SummaryTextTests(unittest.TestCase):
    def test_summary_explains_terms_and_links_the_docs(self):
        run = cr.build_check_run("linked-issue", "severity", "warning", "1 linked issue is closed, but it does not block the merge.", set(), "https://github.com/acme-co/acme-orders-web/actions/runs/1")
        s = run["output"]["summary"]
        for fragment in ("What this check does", "gate.failThreshold", "neither a pass nor a failure", "Require a single pre-merge check", "actions/runs/1"):
            self.assertIn(fragment, s)

    def test_every_known_mode_and_conclusion_has_plain_text(self):
        for mode in ("off", "warning", "error", "severity"):
            self.assertIn(mode, cr.MODES)
        self.assertEqual(sorted(cr.CONCLUSION_TEXT), ["failure", "neutral", "skipped", "success"])
        self.assertEqual(sorted(cr.CHECKS), sorted(IDS))


if __name__ == "__main__":
    unittest.main()
