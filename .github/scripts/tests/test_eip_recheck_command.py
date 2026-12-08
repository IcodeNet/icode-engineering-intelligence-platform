"""Offline tests for eip-recheck-command.py (`/eip recheck`) with a fake GitHub client.

Covered: the comment parser, the bot and permission gates (permission refused), the pull request checks (closed, fork), the
choice of the run (the wrong commit, another workflow, another pull request, no run found, the newest run, a run in progress, a
run older than 30 days), the `rerun` job (success, the head commit or the run changed, GitHub refusing, the request it sends and
that it never sends another) and the replies.
"""
import datetime
import importlib.util
import io
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path

HERE = Path(__file__).resolve().parent


def _load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


cmd = _load("eip_recheck_command", HERE.parent / "eip-recheck-command.py")
base = _load("test_eip_baseline_command_for_recheck", HERE / "test_eip_baseline_command.py")

REPO, HEAD, BASE = base.REPO, base.HEAD, base.BASE
OTHER_HEAD = "c" * 40
NOW = datetime.datetime(2030, 1, 20, 0, 0, 0, tzinfo=datetime.timezone.utc)
RUNS = f"repos/{REPO}/actions/runs?head_sha="
RERUN = f"repos/{REPO}/actions/runs/5/rerun"


def run(**extra):
    item = base.review_run(status="completed", created_at="2030-01-19T00:00:00Z")
    item.update(extra)
    return item


NO_ANSWER = object()


def make_gh(permission=NO_ANSWER, state="open", head_sha=HEAD, head_repo=None, runs=None, rerun=None, base_ref="main"):
    if permission is NO_ANSWER:
        permission = {"permission": "write", "role_name": "write"}
    if head_repo is None:
        head_repo = {"full_name": "Acme-Co/Acme-Orders-Web"}
    answers = {
        ("GET", f"repos/{REPO}/collaborators/"): permission,
        ("GET", f"repos/{REPO}/pulls/7"): {"state": state, "head": {"sha": head_sha, "repo": head_repo}, "base": {"ref": base_ref}},
        ("GET", RUNS + head_sha): {"workflow_runs": [run()] if runs is None else runs},
    }
    if rerun is not None:
        answers[("POST", RERUN)] = rerun
    return base.FakeGh(answers)


def check_env(body="/eip recheck", login="dev-user", user_type="User", **extra):
    env = base.check_env(body, login, user_type)
    env.pop("EIP_ARTIFACT_PREFIX")
    env.update(extra)
    return env


def do_check(gh, env=None, now=NOW):
    with redirect_stdout(io.StringIO()):
        return cmd.run_check(gh, env or check_env(), now)


def rerun_env(**extra):
    env = {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_COMMENTER": "dev-user", "EIP_HEAD_SHA": HEAD, "EIP_RUN_ID": "5"}
    env.update(extra)
    return env


def do_rerun(gh, env=None, now=NOW):
    with redirect_stdout(io.StringIO()):
        return cmd.run_rerun(gh, env or rerun_env(), now)


def posted(gh):
    return [c for c in gh.writes() if c[1].endswith("/comments")]


class ParseCommandTests(unittest.TestCase):
    def test_the_bare_command(self):
        self.assertEqual(cmd.parse_command("/eip recheck"), "")
        self.assertEqual(cmd.parse_command("  /eip \t recheck \n"), "")

    def test_text_after_the_command_is_returned_to_be_refused(self):
        self.assertEqual(cmd.parse_command("/eip recheck 12345"), "12345")

    def test_other_comments_are_not_commands(self):
        for body in ("/eip recheckx", "/eip", "please /eip recheck", "/eip recheck\n/eip recheck", "/eip recheck\r\nmore",
                     "/eip dismiss " + "a" * 32, "/EIP recheck", "/eip recheck " + "x" * 2000, None, 5):
            self.assertIsNone(cmd.parse_command(body), body)


class PermissionTests(unittest.TestCase):
    def test_permission_refused_for_read_triage_and_none(self):
        for answer in ({"permission": "read"}, {"permission": "none"}, {}, None, "write", {"permission": ["write"]}):
            gh = make_gh(permission=answer)
            self.assertEqual(do_check(gh), {"outcome": "ignored"}, answer)
            self.assertEqual(gh.writes(), [])
            self.assertFalse([c for c in gh.calls if "actions/runs" in c[1]], "no run is read for a refused commenter")

    def test_a_failed_permission_lookup_is_a_refusal(self):
        gh = make_gh(permission=RuntimeError("boom"))
        self.assertEqual(do_check(gh), {"outcome": "ignored"})

    def test_bots_and_other_account_types_are_ignored(self):
        for login, user_type in (("ci-bot[bot]", "Bot"), ("dev-user", "Bot"), ("dev-user", "Organization"), ("bad login!", "User")):
            gh = make_gh()
            self.assertEqual(do_check(gh, check_env(login=login, user_type=user_type)), {"outcome": "ignored"}, login)
            self.assertEqual(gh.calls, [])

    def test_a_comment_that_is_not_the_command_is_ignored_without_any_call(self):
        gh = make_gh()
        self.assertEqual(do_check(gh, check_env(body="/eip dismiss " + "a" * 32 + " reason")), {"outcome": "ignored"})
        self.assertEqual(gh.calls, [])

    def test_write_maintain_and_admin_are_allowed(self):
        for permission in ("write", "admin"):
            out = do_check(make_gh(permission={"permission": permission}))
            self.assertEqual(out["outcome"], "accepted", permission)

    def test_text_after_the_command_is_refused_after_the_permission_check(self):
        self.assertEqual(do_check(make_gh(), check_env(body="/eip recheck 99"))["code"], "extra-text")
        self.assertEqual(do_check(make_gh(permission={"permission": "read"}), check_env(body="/eip recheck 99")), {"outcome": "ignored"})


class CheckTests(unittest.TestCase):
    def test_success_names_the_head_and_the_run_from_the_api(self):
        gh = make_gh()
        out = do_check(gh)
        self.assertEqual(out, {"outcome": "accepted", "pr": "7", "login": "dev-user", "head-sha": HEAD, "run-id": 5})
        self.assertEqual(gh.writes(), [], "the check job never writes")

    def test_the_comment_text_never_reaches_the_api(self):
        gh = make_gh()
        do_check(gh, check_env(body="/eip recheck"))
        self.assertTrue(all("recheck" not in c[1] for c in gh.calls))

    def test_closed_pull_request(self):
        self.assertEqual(do_check(make_gh(state="closed"))["code"], "not-open")

    def test_fork_pull_request(self):
        gh = make_gh(head_repo={"full_name": "fork-owner/acme-orders-web"})
        self.assertEqual(do_check(gh)["code"], "fork-pr")
        self.assertFalse([c for c in gh.calls if "actions/runs" in c[1]], "a fork's runs are never read")
        self.assertEqual(do_check(make_gh(head_repo={"full_name": None}))["code"], "fork-pr")

    def test_a_deleted_head_repository_is_not_this_repository(self):
        gh = make_gh()
        gh.answers[("GET", f"repos/{REPO}/pulls/7")]["head"]["repo"] = None
        self.assertEqual(do_check(gh)["code"], "fork-pr")

    def test_no_run_found(self):
        self.assertEqual(do_check(make_gh(runs=[]))["code"], "no-review-run")

    def test_runs_of_other_things_are_not_found(self):
        others = [
            run(head_sha=OTHER_HEAD),                                              # the wrong commit
            run(path=".github/workflows/other.yml"),                               # another workflow
            run(path=".github/workflows/eip-review.yml@x.yml"),
            run(event="push"),
            run(head_repository={"full_name": "fork-owner/acme-orders-web"}),      # a fork's run on the same commit
            run(pull_requests=[base.pr_entry(number=8)]),                          # another pull request
            run(pull_requests=[]),
            run(pull_requests=[base.pr_entry(base_ref="release")]),                # another base branch
        ]
        for item in others:
            self.assertEqual(do_check(make_gh(runs=[item]))["code"], "no-review-run", item)

    def test_a_run_of_another_commit_is_not_taken_even_when_the_api_lists_it(self):
        gh = make_gh(runs=[run(id=9, head_sha=OTHER_HEAD), run(id=5)])
        self.assertEqual(do_check(gh)["run-id"], 5)

    def test_a_pull_request_into_another_branch_matches_its_own_base(self):
        gh = make_gh(base_ref="release", runs=[run(pull_requests=[base.pr_entry(base_ref="release")])])
        self.assertEqual(do_check(gh)["outcome"], "accepted")

    def test_the_newest_run_wins(self):
        gh = make_gh(runs=[run(id=5), run(id=12), run(id=8)])
        self.assertEqual(do_check(gh)["run-id"], 12)

    def test_a_run_in_progress_is_not_started_again(self):
        for status in ("in_progress", "queued", "waiting", "requested", "pending", None, 5):
            self.assertEqual(do_check(make_gh(runs=[run(status=status)]))["code"], "in-progress", status)

    def test_the_newest_run_decides_when_an_older_one_finished(self):
        gh = make_gh(runs=[run(id=5), run(id=6, status="in_progress")])
        self.assertEqual(do_check(gh)["code"], "in-progress")

    def test_a_cancelled_or_failed_finished_run_can_run_again(self):
        for conclusion in ("cancelled", "failure", "success"):
            self.assertEqual(do_check(make_gh(runs=[run(conclusion=conclusion)]))["outcome"], "accepted")

    def test_a_run_older_than_30_days_asks_for_a_push(self):
        gh = make_gh(runs=[run(created_at="2029-12-01T00:00:00Z")])
        self.assertEqual(do_check(gh)["code"], "too-old")
        self.assertEqual(do_check(make_gh(runs=[run(created_at="2029-12-21T00:00:00Z")]))["outcome"], "accepted")

    def test_listing_pages_are_followed(self):
        page1 = [run(id=1000 + i, head_sha=OTHER_HEAD) for i in range(100)]
        gh = make_gh()
        pages = {("GET", RUNS + HEAD + "&event=pull_request&per_page=100&page=1"): {"workflow_runs": page1},
                 ("GET", RUNS + HEAD + "&event=pull_request&per_page=100&page=2"): {"workflow_runs": [run(id=7)]}}
        gh.answers = {**pages, **gh.answers}
        self.assertEqual(do_check(gh)["run-id"], 7)

    def test_a_custom_review_workflow_path(self):
        gh = make_gh(runs=[run(path=".github/workflows/review.yml")])
        self.assertEqual(do_check(gh, check_env(EIP_REVIEW_WORKFLOW=".github/workflows/review.yml"))["outcome"], "accepted")
        self.assertEqual(do_check(gh)["code"], "no-review-run")

    def test_wiring_faults(self):
        for env in (check_env(EIP_REPOSITORY="not a repo"), check_env(EIP_PR_NUMBER="07"), check_env(EIP_PR_NUMBER="7;id"),
                    check_env(EIP_REVIEW_WORKFLOW="../x.yml"), check_env(EIP_REVIEW_WORKFLOW=".github/workflows/a b.yml")):
            with self.assertRaises(cmd.ConfigError):
                do_check(make_gh(), env)


class RerunTests(unittest.TestCase):
    def test_success_posts_one_rerun_of_the_run_found_and_one_reply(self):
        gh = make_gh()
        body = do_rerun(gh)
        self.assertEqual([c[:2] for c in gh.writes()], [("POST", RERUN), ("POST", f"repos/{REPO}/issues/7/comments")])
        reply = gh.writes()[1][2]["body"]
        self.assertEqual(reply, body)
        self.assertIn("`" + HEAD[:12] + "`", reply)
        self.assertIn(f"https://github.com/{REPO}/actions/runs/5", reply)
        self.assertIn("current title and description", reply)
        self.assertIn("50 reruns", cmd.REJECTIONS["rerun-failed"])
        self.assertIn("`dev-user`", reply)
        self.assertNotIn("@", reply)

    def test_the_run_id_of_the_environment_is_never_used_to_choose_the_run(self):
        # The environment says run 99; the API's newest run for the head commit is 5. Nothing is started.
        gh = make_gh()
        with self.assertRaises(cmd.Rejected) as caught:
            do_rerun(gh, rerun_env(EIP_RUN_ID="99"))
        self.assertEqual(caught.exception.code, "changed")
        self.assertEqual(gh.writes(), [])

    def test_a_run_that_is_not_a_review_run_is_never_started(self):
        for item in (run(path=".github/workflows/other.yml"), run(head_sha=OTHER_HEAD), run(event="push"),
                     run(head_repository={"full_name": "fork-owner/x"}), run(pull_requests=[base.pr_entry(number=8)])):
            gh = make_gh(runs=[item])
            with self.assertRaises(cmd.Rejected):
                do_rerun(gh)
            self.assertEqual(gh.writes(), [])

    def test_a_newer_head_commit_stops_it(self):
        gh = make_gh(head_sha=OTHER_HEAD, runs=[run(head_sha=OTHER_HEAD)])
        gh.answers[("GET", RUNS + OTHER_HEAD)] = {"workflow_runs": [run(head_sha=OTHER_HEAD)]}
        with self.assertRaises(cmd.Rejected) as caught:
            do_rerun(gh)
        self.assertEqual(caught.exception.code, "changed")
        self.assertEqual(gh.writes(), [])

    def test_a_newer_run_stops_it(self):
        gh = make_gh(runs=[run(id=5), run(id=6)])
        with self.assertRaises(cmd.Rejected) as caught:
            do_rerun(gh)
        self.assertEqual(caught.exception.code, "changed")
        self.assertEqual(gh.writes(), [])

    def test_a_run_that_started_since_the_check_is_not_started_again(self):
        gh = make_gh(runs=[run(status="in_progress")])
        with self.assertRaises(cmd.Rejected) as caught:
            do_rerun(gh)
        self.assertEqual(caught.exception.code, "in-progress")
        self.assertEqual(gh.writes(), [])

    def test_a_pull_request_that_became_a_fork_or_closed_is_refused(self):
        for gh, code in ((make_gh(state="closed"), "not-open"), (make_gh(head_repo={"full_name": "x/y"}), "fork-pr")):
            with self.assertRaises(cmd.Rejected) as caught:
                do_rerun(gh)
            self.assertEqual(caught.exception.code, code)
            self.assertEqual(gh.writes(), [])

    def test_a_run_older_than_30_days(self):
        gh = make_gh(runs=[run(created_at="2029-12-01T00:00:00Z")])
        with self.assertRaises(cmd.Rejected) as caught:
            do_rerun(gh)
        self.assertEqual(caught.exception.code, "too-old")
        self.assertEqual(gh.writes(), [])

    def test_github_refusing_the_rerun_is_reported(self):
        gh = make_gh(rerun=RuntimeError("gh api POST failed: 403 Forbidden"))
        with self.assertRaises(cmd.Rejected) as caught:
            do_rerun(gh)
        self.assertEqual(caught.exception.code, "rerun-failed")
        self.assertEqual(posted(gh), [])

    def test_malformed_values_are_wiring_faults_and_nothing_is_called(self):
        for name, value in (("EIP_RUN_ID", "5/../9"), ("EIP_RUN_ID", "0"), ("EIP_RUN_ID", ""), ("EIP_HEAD_SHA", "abc"),
                            ("EIP_HEAD_SHA", HEAD.upper()), ("EIP_PR_NUMBER", "7 "), ("EIP_COMMENTER", "a b"),
                            ("EIP_REPOSITORY", "a/b/c"), ("EIP_SERVER_URL", "http://github.com"), ("EIP_SERVER_URL", "https://x.y/z"),
                            ("EIP_REVIEW_WORKFLOW", "../../x.yml")):
            gh = make_gh()
            with self.assertRaises(cmd.ConfigError, msg=(name, value)):
                do_rerun(gh, rerun_env(**{name: value}))
            self.assertEqual(gh.calls, [])

    def test_an_enterprise_server_address_is_used_in_the_link(self):
        reply = do_rerun(make_gh(), rerun_env(EIP_SERVER_URL="https://ghe.acme-co.example"))
        self.assertIn(f"https://ghe.acme-co.example/{REPO}/actions/runs/5", reply)


class LogTests(unittest.TestCase):
    def test_api_errors_are_one_line_in_workflow_commands(self):
        gh = make_gh(rerun=RuntimeError("bad\n::error::injected\r\nmore"))
        buf = io.StringIO()
        with redirect_stdout(buf):
            with self.assertRaises(cmd.Rejected):
                cmd.run_rerun(gh, rerun_env(), NOW)
        for line in buf.getvalue().splitlines():
            self.assertFalse(line.startswith("::error::injected"), line)

    def test_success_reply_is_conditional_on_the_reusable_workflow(self):
        self.assertIn("When the review uses the reusable workflow", cmd.render_started({"server_url": "https://github.com", "repo": REPO, "run_id": "5", "head_sha": HEAD, "login": "dev-user"}))


class ReplyTests(unittest.TestCase):
    def test_every_rejection_has_a_fixed_reply_with_a_link(self):
        for code in cmd.REJECTIONS:
            gh = make_gh()
            with redirect_stdout(io.StringIO()):
                body = cmd.run_reply(gh, {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CODE": code})
            self.assertEqual(gh.writes(), [("POST", f"repos/{REPO}/issues/7/comments", {"body": body})])
            self.assertIn("did not run the review again", body)
            self.assertIn("docs/eip-commands.md#run-the-review-again-with-eip-recheck", body)

    def test_the_fork_reply_says_what_to_do_and_the_old_run_reply_says_to_push(self):
        self.assertIn("Push a new commit to the fork's branch", cmd.render_rejection("fork-pr"))
        self.assertIn("Push a commit to start a new review", cmd.render_rejection("too-old"))

    def test_an_unknown_code_is_a_wiring_fault(self):
        with self.assertRaises(cmd.ConfigError):
            cmd.run_reply(make_gh(), {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CODE": "x`y"})


class MainTests(unittest.TestCase):
    def test_check_writes_outputs_one_per_line(self):
        gh = make_gh()
        with tempfile.TemporaryDirectory() as tmp, redirect_stdout(io.StringIO()):
            out = Path(tmp) / "out"
            env = check_env()
            env["GITHUB_OUTPUT"] = str(out)
            self.assertEqual(cmd.main(["check"], env, gh), 0)
            lines = out.read_text().splitlines()
        self.assertEqual(sorted(lines), sorted(["outcome=accepted", "pr=7", "login=dev-user", f"head-sha={HEAD}", "run-id=5"]))

    def test_rerun_replies_on_a_refusal_and_succeeds_quietly(self):
        gh = make_gh(runs=[run(status="in_progress")])
        with redirect_stdout(io.StringIO()):
            self.assertEqual(cmd.main(["rerun"], rerun_env(), gh), 0)
        self.assertEqual(len(posted(gh)), 1)
        self.assertIn("still running", posted(gh)[0][2]["body"])
        self.assertEqual([c for c in gh.writes() if "rerun" in c[1]], [])

    def test_a_refused_rerun_fails_the_job_after_replying(self):
        gh = make_gh(rerun=RuntimeError("403"))
        with redirect_stdout(io.StringIO()):
            self.assertEqual(cmd.main(["rerun"], rerun_env(), gh), 1)
        self.assertEqual(len(posted(gh)), 1)

    def test_unknown_mode(self):
        with redirect_stdout(io.StringIO()):
            self.assertEqual(cmd.main(["bogus"], {}, make_gh()), 1)
            self.assertEqual(cmd.main([], {}, make_gh()), 1)


if __name__ == "__main__":
    unittest.main()
