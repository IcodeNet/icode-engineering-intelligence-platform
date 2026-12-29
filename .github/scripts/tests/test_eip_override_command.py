"""Offline tests for `/eip override` and `/eip override-clear` in eip-baseline-command.py, with a fake GitHub client.

Covered: the command parser (one line, the commit and the reason), the check name folding (case, invisible characters,
full-width letters, names that are not one of the six checks), the commit rule (12 to 40 hexadecimal characters that start the
head commit), the permission, bot, author, fork and closed pull request refusals, the reason rules, that the check job
writes nothing, the confirmation reply with its hidden line (and that the line matches what the Review Host reads), and the
rejection replies.
"""
import importlib.util
import io
import re
import unittest
from contextlib import redirect_stdout
from pathlib import Path

HERE = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("eip_baseline_command", HERE.parent / "eip-baseline-command.py")
cmd = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(cmd)

REPO = "acme-co/acme-orders-web"
HEAD = "a1b2c3d4e5f60718293a4b5c6d7e8f9012345678"
REASON = "Release train, the scope is declared in the linked ticket"
COMMENT_ID = "1234567"
AUTHOR = "sam-author"


class FakeGh:
    def __init__(self, permission="write", state="open", head_repo=REPO, author=AUTHOR, head=HEAD, fail_permission=False):
        self.calls = []
        self.permission = permission
        self.state = state
        self.head_repo = head_repo
        self.author = author
        self.head = head
        self.fail_permission = fail_permission

    def api(self, path, method="GET", payload=None):
        self.calls.append((method, path, payload))
        if "/collaborators/" in path:
            if self.fail_permission:
                raise RuntimeError("404")
            return {"permission": self.permission}
        if path == f"repos/{REPO}/pulls/7":
            return {"state": self.state, "user": {"login": self.author},
                    "head": {"sha": self.head, "repo": {"full_name": self.head_repo} if self.head_repo else None}}
        return None

    def writes(self):
        return [c for c in self.calls if c[0] != "GET"]


def env(body, login="rita-reviewer", user_type="User"):
    return {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_ARTIFACT_PREFIX": "eip", "EIP_COMMENT_BODY": body,
            "EIP_COMMENTER": login, "EIP_COMMENTER_TYPE": user_type, "EIP_COMMENT_ID": COMMENT_ID}


def check(gh, body, **kwargs):
    with io.StringIO() as out, redirect_stdout(out):
        return cmd.run_check(gh, env(body, **kwargs), "/nonexistent")


def command(check_name="scope", commit="a1b2c3d4e5f6", reason=REASON):
    return f"/eip override {check_name}@{commit} {reason}"


class ParserTests(unittest.TestCase):
    def test_reads_an_override_and_a_clear(self):
        self.assertEqual(cmd.parse_override(f"  {command('Scope')}  \n"), ("override", "Scope", "a1b2c3d4e5f6", REASON))
        self.assertEqual(cmd.parse_override("/eip override-clear scope"), ("override-clear", "scope", "", ""))
        self.assertEqual(cmd.parse_override("/eip   override\tscope@a1b2c3d4e5f6  a reason that is long"),
                         ("override", "scope", "a1b2c3d4e5f6", "a reason that is long"))

    def test_a_missing_commit_or_reason_is_still_read_so_that_it_gets_a_reply(self):
        self.assertEqual(cmd.parse_override("/eip override scope"), ("override", "scope", "", ""))
        self.assertEqual(cmd.parse_override("/eip override scope@a1b2c3d4e5f6"), ("override", "scope", "a1b2c3d4e5f6", ""))

    def test_other_comments_and_other_verbs_are_not_overrides(self):
        for body in (None, "", "looks good", "/eip dismiss " + "a" * 32 + " reason", "/eip accept " + "a" * 32,
                     "/eip explain " + "a" * 32, "/eip overridescope@a1b2c3d4e5f6 reason", "/eip override",
                     "thanks /eip override scope@a1b2c3d4e5f6 " + REASON, "/eip override-clear", "/eip override-clear scope extra words"):
            self.assertIsNone(cmd.parse_override(body), body)

    def test_one_line_and_a_length_cap(self):
        self.assertIsNone(cmd.parse_override(command() + "\nsecond line"))
        self.assertIsNone(cmd.parse_override("first\n" + command()))
        self.assertIsNone(cmd.parse_override(command(reason="r" * cmd.COMMENT_MAX)))

    def test_the_existing_parser_still_ignores_overrides(self):
        self.assertIsNone(cmd.parse_command(command()))
        self.assertIsNone(cmd.parse_command("/eip override-clear scope"))


class CheckNameTests(unittest.TestCase):
    def test_every_spelling_that_folds_to_a_check_is_that_check(self):
        for token, expected in (("scope", "scope"), ("SCOPE", "scope"), ("Scope", "scope"), ("sc​ope", "scope"),
                                ("s‍c⁠o﻿pe", "scope"), ("ｓｃｏｐｅ", "scope"),
                                ("linked-work-item", "linked-work-item"), ("linked_work_item", "linked-work-item"),
                                ("LinkedWorkItem", "linked-work-item"), ("linked-ISSUE", "linked-issue"),
                                ("Title", "title"), ("DESCRIPTION", "description"), ("docstrings", "docstrings"),
                                ("Docstrings", "docstrings"), ("DOC_STRINGS", "docstrings")):
            self.assertEqual(cmd.override_check_id(token), expected, token)

    def test_a_name_that_is_not_one_of_the_six_is_none_however_it_is_written(self):
        for token in ("", "secrets", "SecretScan", "secret-scan", "EIP-Policy-Lock", "policy-lock", "gate", "all", "*",
                      "scopes", "​", "PrHygiene-Scope", "PrHygiene-OutOfScope", "docstring", "PrHygiene-Docstrings",
                      "PrHygiene-DocstringCoverage"):
            self.assertIsNone(cmd.override_check_id(token), token)

    def test_the_check_ids_are_the_ones_of_the_review_host(self):
        self.assertEqual(sorted(cmd.OVERRIDE_CHECKS.values()), ["description", "docstrings", "linked-issue", "linked-work-item", "scope", "title"])


class CheckTests(unittest.TestCase):
    def accepted(self, body=None, **kwargs):
        gh = FakeGh(**kwargs)
        result = check(gh, body or command())
        return gh, result

    def test_a_writer_overrides_the_current_head(self):
        gh, result = self.accepted()
        self.assertEqual(result, {"outcome": "override", "pr": "7", "verb": "override", "fingerprint": "", "login": "rita-reviewer",
                                  "override-check": "scope", "comment-id": COMMENT_ID, "head-sha": HEAD})
        self.assertEqual(gh.writes(), [])

    def test_a_full_hash_an_uppercase_hash_and_a_spoofed_check_name_are_accepted(self):
        for body in (command(commit=HEAD), command(commit="A1B2C3D4E5F6"), command("SC​OPE"), command("Ｓcope"),
                     command("Linked_Work_Item")):
            _, result = self.accepted(body)
            self.assertEqual(result["outcome"], "override", body)
        _, result = self.accepted(command("SC​OPE"))
        self.assertEqual(result["override-check"], "scope")

    def assert_rejected(self, code, body=None, **kwargs):
        gh, result = self.accepted(body, **kwargs)
        self.assertEqual((result["outcome"], result.get("code")), ("rejected", code), result)
        self.assertEqual(result["verb"], "override" if "override-clear" not in (body or "") else "override-clear")
        self.assertEqual(gh.writes(), [])
        return result

    def test_a_wrong_commit_is_not_head(self):
        self.assert_rejected("not-head", command(commit="0123456789ab"))
        self.assert_rejected("not-head", command(commit="a1b2c3d4e5f0"))

    def test_a_new_push_is_not_head(self):
        self.assert_rejected("not-head", head="b" * 40)

    def test_a_short_or_malformed_commit_is_refused(self):
        for commit in ("a1b2c3d", "a1b2c3d4e5f", "", "not-a-hash", "a1b2c3d4e5f6zz", "HEAD", HEAD + "0"):
            self.assert_rejected("bad-commit", command(commit=commit) if commit else "/eip override scope " + REASON)

    def test_a_commit_that_is_not_in_the_command_at_all_is_refused(self):
        self.assert_rejected("bad-commit", "/eip override scope " + REASON)

    def test_names_that_are_not_one_of_the_six_checks_are_refused(self):
        for name in ("secrets", "SecretScan", "EIP-Policy-Lock", "policy-lock", "all", "*", "gate", "PrHygiene-OutOfScope"):
            self.assert_rejected("unknown-check", command(name))

    def test_the_docstring_check_can_be_overridden(self):
        _, result = self.accepted(command("Docstrings"))
        self.assertEqual((result["outcome"], result["override-check"]), ("override", "docstrings"))

    def test_the_unknown_check_message_names_all_six_checks(self):
        text = cmd.REJECTIONS["unknown-check"]
        for check_id in ("title", "description", "linked-work-item", "linked-issue", "scope", "docstrings"):
            self.assertIn(f"`{check_id}`", text)

    def test_a_missing_or_short_or_unreadable_reason_is_refused(self):
        for body in ("/eip override scope@a1b2c3d4e5f6", command(reason="too short"), command(reason="@@@@@@@@@@@@"),
                     command(reason="r" * 301), command(reason="\U0001f600" * 12)):
            self.assert_rejected("override-reason", body)

    def test_the_longest_reason_is_accepted(self):
        _, result = self.accepted(command(reason="r" * 300))
        self.assertEqual(result["outcome"], "override")

    def test_permission_refused_is_silent(self):
        for kwargs in ({"permission": "read"}, {"permission": "triage"}, {"permission": "none"}, {"permission": ""}, {"fail_permission": True}):
            gh = FakeGh(**kwargs)
            self.assertEqual(check(gh, command()), {"outcome": "ignored"})
            self.assertEqual(gh.writes(), [])
            self.assertEqual([c[1] for c in gh.calls], [f"repos/{REPO}/collaborators/rita-reviewer/permission"])

    def test_maintain_and_admin_are_writers(self):
        for permission in ("admin", "write"):
            _, result = self.accepted(permission=permission)
            self.assertEqual(result["outcome"], "override")

    def test_the_author_is_refused_whatever_the_case(self):
        self.assert_rejected("override-author", author="rita-reviewer")
        self.assert_rejected("override-author", author="Rita-Reviewer")

    def test_a_pull_request_without_a_known_author_is_refused(self):
        self.assert_rejected("override-author", author=None)

    def test_a_fork_and_a_deleted_fork_are_refused(self):
        self.assert_rejected("fork-pr", head_repo="mallory/acme-orders-web")
        self.assert_rejected("fork-pr", head_repo="")

    def test_a_closed_pull_request_is_refused(self):
        self.assert_rejected("not-open", state="closed")

    def test_a_bot_or_a_bad_login_is_ignored_without_any_call(self):
        for login, user_type in (("dependabot[bot]", "Bot"), ("rita-reviewer", "Bot"), ("bad login", "User"), ("x[bot]", "User")):
            gh = FakeGh()
            self.assertEqual(check(gh, command(), login=login, user_type=user_type), {"outcome": "ignored"})
            self.assertEqual(gh.calls, [])

    def test_a_comment_that_is_not_a_command_is_ignored_without_any_call(self):
        gh = FakeGh()
        self.assertEqual(check(gh, "/eip override\nscope@a1b2c3d4e5f6 " + REASON), {"outcome": "ignored"})
        self.assertEqual(gh.calls, [])

    def test_the_comment_number_must_be_a_number(self):
        for value in ("", "abc", "0", "12 34", "1" * 19):
            environ = env(command())
            environ["EIP_COMMENT_ID"] = value
            with self.assertRaises(cmd.ConfigError):
                with io.StringIO() as out, redirect_stdout(out):
                    cmd.run_check(FakeGh(), environ, "/nonexistent")

    def test_the_check_job_writes_nothing_and_reads_no_artefact(self):
        gh, _ = self.accepted()
        self.assertTrue(all(c[0] == "GET" for c in gh.calls))
        self.assertFalse(any("artifacts" in c[1] or "actions/runs" in c[1] for c in gh.calls))


class ClearTests(unittest.TestCase):
    def test_a_writer_clears_without_naming_a_commit(self):
        gh = FakeGh()
        result = check(gh, "/eip override-clear Scope")
        self.assertEqual(result["outcome"], "override-clear")
        self.assertEqual(result["override-check"], "scope")
        self.assertEqual(result["head-sha"], HEAD)
        self.assertEqual(gh.writes(), [])

    def test_clear_has_the_same_refusals(self):
        self.assertEqual(check(FakeGh(permission="read"), "/eip override-clear scope"), {"outcome": "ignored"})
        self.assertEqual(check(FakeGh(), "/eip override-clear secrets")["code"], "unknown-check")
        self.assertEqual(check(FakeGh(author="rita-reviewer"), "/eip override-clear scope")["code"], "override-author")
        self.assertEqual(check(FakeGh(head_repo="x/y"), "/eip override-clear scope")["code"], "fork-pr")
        self.assertEqual(check(FakeGh(head="c" * 40), "/eip override-clear scope")["outcome"], "override-clear")


def confirm_env(**extra):
    base = {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_VERB": "override", "EIP_COMMENTER": "rita-reviewer",
            "EIP_OVERRIDE_CHECK": "scope", "EIP_COMMENT_ID": COMMENT_ID, "EIP_HEAD_SHA": HEAD}
    base.update(extra)
    return base


class ConfirmTests(unittest.TestCase):
    def test_the_confirmation_holds_the_hidden_line_and_the_short_commit(self):
        gh = FakeGh()
        body = cmd.run_confirm(gh, confirm_env())
        self.assertEqual(gh.writes(), [("POST", f"repos/{REPO}/issues/7/comments", {"body": body})])
        self.assertIn("`a1b2c3d4e5f6`", body)
        self.assertIn("`scope`", body)
        self.assertTrue(body.endswith(f"\n\n<!-- eip-override v1 check=scope comment={COMMENT_ID} head={HEAD} -->"))
        # The Review Host reads exactly this line: on a line of its own, with a 40-character commit.
        marker = re.compile(r"^<!-- eip-override v1 check=(?P<check>[a-z-]{1,32}) comment=(?P<comment>[0-9]{1,18}) head=(?P<head>[0-9a-f]{40}) -->[ \t]*\r?$", re.M)
        found = marker.findall(body)
        self.assertEqual(found, [("scope", COMMENT_ID, HEAD)])

    def test_the_confirmation_names_the_three_routes_and_who_decides(self):
        body = cmd.run_confirm(FakeGh(), confirm_env())
        for text in ("edited", "/eip recheck", "Re-run all jobs", "The review run decides", "a new push ends it"):
            self.assertIn(text, body)

    def test_a_clear_has_no_hidden_line(self):
        body = cmd.run_confirm(FakeGh(), confirm_env(EIP_VERB="override-clear"))
        self.assertNotIn("<!--", body)
        self.assertIn("cleared the override of the `scope` check", body)

    def test_every_value_is_checked_again(self):
        for name, value in (("EIP_OVERRIDE_CHECK", "secrets"), ("EIP_OVERRIDE_CHECK", "Scope"), ("EIP_COMMENT_ID", "1 -->"),
                            ("EIP_HEAD_SHA", HEAD[:12]), ("EIP_HEAD_SHA", HEAD.upper()), ("EIP_VERB", "dismiss"),
                            ("EIP_COMMENTER", "bad login\n"), ("EIP_PR_NUMBER", "x")):
            with self.assertRaises(cmd.ConfigError, msg=(name, value)):
                cmd.run_confirm(FakeGh(), confirm_env(**{name: value}))

    def test_no_text_of_the_comment_reaches_the_reply(self):
        body = cmd.run_confirm(FakeGh(), confirm_env())
        self.assertNotIn(REASON, body)

    def test_main_confirm_returns_0_and_a_wiring_fault_returns_1(self):
        with io.StringIO() as out, redirect_stdout(out):
            self.assertEqual(cmd.main(["confirm"], confirm_env(), FakeGh()), 0)
            self.assertEqual(cmd.main(["confirm"], confirm_env(EIP_HEAD_SHA="x"), FakeGh()), 1)


class RejectionReplyTests(unittest.TestCase):
    def reply(self, code, verb="override"):
        gh = FakeGh()
        body = cmd.run_reply(gh, {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CODE": code, "EIP_VERB": verb})
        self.assertEqual(gh.writes(), [("POST", f"repos/{REPO}/issues/7/comments", {"body": body})])
        return body

    def test_every_override_code_has_a_fixed_reply_that_links_to_the_docs(self):
        for code in ("override-reason", "bad-commit", "unknown-check", "not-head", "override-author", "fork-pr", "not-open"):
            body = self.reply(code)
            self.assertTrue(body.startswith("EIP did not accept the override: "), body)
            self.assertIn("#override-a-check-for-one-pull-request", body)
            self.assertNotIn("decision", body.lower().replace("decisions", ""))  # not the wording of a baseline decision

    def test_the_clear_reply_says_clear(self):
        self.assertTrue(self.reply("not-head", "override-clear").startswith("EIP did not accept the override clear: "))

    def test_the_fork_reply_is_about_overrides(self):
        self.assertIn("overrides never apply to a pull request from a fork", self.reply("fork-pr"))

    def test_the_head_reply_tells_the_person_what_to_do(self):
        self.assertIn("comment again with the new head commit", self.reply("not-head"))

    def test_other_verbs_keep_their_replies(self):
        gh = FakeGh()
        body = cmd.run_reply(gh, {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CODE": "no-reason", "EIP_VERB": "dismiss"})
        self.assertTrue(body.startswith("EIP did not record the decision"))


class SanitiserTests(unittest.TestCase):
    def test_the_limit_is_configurable_and_the_default_is_unchanged(self):
        long = "word " * 100
        self.assertLessEqual(len(cmd.sanitise_reason(long)), cmd.REASON_MAX)
        self.assertGreater(len(cmd.sanitise_reason(long, cmd.OVERRIDE_REASON_MAX)), cmd.REASON_MAX)
        self.assertLessEqual(len(cmd.sanitise_reason(long, cmd.OVERRIDE_REASON_MAX)), cmd.OVERRIDE_REASON_MAX)


if __name__ == "__main__":
    unittest.main()
