"""Tests for the act workflow's script of the EIP dashboard controls (step 4, part 3, of
docs/design/eip-dashboard-issue.md): .github/scripts/eip-dashboard-controls-act.py. The event checks (a title-only edit,
another issue, a person's issue with the marker, a bot, an app and a reader), the tamper check against rebuilt facts,
ticks and unticks, the workflow starts, the replies, and a dry run of check, ticks and act end to end against a fake
GitHub client that shows the issue body is never edited. Synthetic names only (acme-co/acme-orders-web)."""
import copy
import importlib.util
import json
import os
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("eip_dashboard_controls_act", HERE.parent / "eip-dashboard-controls-act.py")
act = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(act)
ctl = act.ctl

REPO = "acme-co/acme-orders-web"
BOT = {"login": "github-actions[bot]", "type": "Bot"}
PERSON = {"login": "acme-dev", "type": "User"}
FACTS = {
    "repository": REPO, "serverUrl": "https://github.com", "statusIssue": 12,
    "eipDocs": {"repository": "acme-co/eip", "ref": "e" * 40},
    "actions": {"acting": True, "reviewDispatch": True, "publishBaseline": True, "appToken": False},
    "policy": {"readable": True, "path": ".github/eip/policy.yml", "source": "base", "advisoryOnlyInput": True,
               "locked": [], "ai": {"enabled": False}, "gate": {"advisoryOnly": True, "newFindingsOnly": False},
               "dashboard": {"details": True}},
    "secrets": []}
BODY = ctl.render_body(ctl.clean_facts(FACTS))
ENV = {"EIP_REPO": REPO, "DEFAULT_BRANCH": "main", "SERVER_URL": "https://github.com"}


def tick(body, *cids):
    out = []
    for line in body.split("\n"):
        if any(line.endswith("<!-- eip-control:%s -->" % cid) for cid in cids):
            line = "- [x] " + line[6:]
        out.append(line)
    return "\n".join(out)


def event(before=BODY, after=None, sender=PERSON, user=BOT, action="edited", changes=None):
    issue = {"number": 7, "user": user, "body": tick(BODY, "rerun-health") if after is None else after}
    return {"action": action, "issue": issue, "sender": sender,
            "changes": {"body": {"from": before}} if changes is None else changes}


class FakeGitHub:
    def __init__(self, permission="write", dispatch=(200, {"workflow_run_id": 4242}), queued=None):
        self.permission, self.dispatch, self.queued, self.calls = permission, dispatch, queued or [], []

    def request(self, method, url, body=None):
        self.calls.append((method, url, body))
        if url.endswith("/permission"):
            return 200, {"permission": self.permission}
        if method == "GET" and "/runs?" in url:
            return 200, {"workflow_runs": self.queued}
        if url.endswith("/dispatches"):
            return self.dispatch
        if method == "POST" and url.endswith("/comments"):
            return 201, {}
        return 404, None


class CheckTests(unittest.TestCase):
    def allowed(self, permission="write"):
        return lambda login: permission

    def test_a_tick_by_a_writer_goes_on(self):
        self.assertEqual(act.check(event(), self.allowed()), ("go", ""))
        self.assertEqual(act.check(event(), self.allowed("admin")), ("go", ""))

    def test_a_title_only_edit_is_ignored(self):
        self.assertEqual(act.check(event(changes={"title": {"from": "x"}}), self.allowed())[0], "ignore")
        self.assertEqual(act.check(event(action="opened"), self.allowed())[0], "ignore")

    def test_only_the_bots_controls_issue_counts(self):
        self.assertEqual(act.check(event(user=PERSON), self.allowed()), ("ignore", "not-the-controls-issue"))
        self.assertEqual(act.check(event(after="no marker"), self.allowed()), ("ignore", "not-the-controls-issue"))

    def test_bots_and_apps_are_ignored_and_readers_refused(self):
        self.assertEqual(act.check(event(sender=BOT), self.allowed())[1], "sender-not-a-person")
        app = {"login": "acme-app[bot]", "type": "User"}
        self.assertEqual(act.check(event(sender=app), self.allowed())[1], "sender-not-a-person")
        self.assertEqual(act.check(event(), self.allowed("read")), ("refuse", "sender-not-allowed"))
        self.assertEqual(act.check(event(), self.allowed(None)), ("refuse", "sender-not-allowed"))


class TickTests(unittest.TestCase):
    def test_new_tick_acts(self):
        self.assertEqual(act.ticks(event(), FACTS), ("act", "", ["rerun-health"], ""))

    def test_an_untick_or_an_old_tick_does_nothing(self):
        ticked = tick(BODY, "rerun-health")
        self.assertEqual(act.ticks(event(before=ticked, after=BODY), FACTS)[0], "ignore")
        self.assertEqual(act.ticks(event(before=ticked, after=ticked), FACTS)[0], "ignore")

    def test_a_relabelled_control_is_refused(self):
        forged = tick(BODY, "rerun-health").replace("Rebuild the dashboard now", "Rebuild it", 1)
        self.assertEqual(act.ticks(event(after=forged), FACTS)[:2], ("refuse", "block-mismatch-after"))

    def test_a_list_that_no_longer_matches_the_facts_is_refused(self):
        facts = copy.deepcopy(FACTS)
        facts["actions"]["reviewDispatch"] = False  # the refresh-baseline box is gone from the current data
        self.assertEqual(act.ticks(event(), facts)[:2], ("refuse", "block-mismatch-before"))

    def test_a_forged_line_behind_a_line_separator_is_refused(self):
        forged = tick(BODY, "rerun-health").replace(ctl.BLOCK_END, " - [x] x <!-- eip-control:upgrade -->" + ctl.BLOCK_END)
        self.assertEqual(act.ticks(event(after=forged), FACTS)[0], "refuse")

    def test_a_setting_tick_is_reported(self):
        self.assertEqual(act.ticks(event(after=tick(BODY, "ai-enabled=on")), FACTS), ("act", "", [], "ai-enabled=on"))


class StartTests(unittest.TestCase):
    def test_start_links_the_new_run(self):
        gh = FakeGitHub()
        self.assertEqual(act.start(gh, REPO, "https://github.com", ".github/workflows/eip-review.yml", "main"),
                         ("started", "https://github.com/%s/actions/runs/4242" % REPO))
        post = [c for c in gh.calls if c[0] == "POST"][0]
        self.assertEqual(post[1], "/repos/%s/actions/workflows/eip-review.yml/dispatches" % REPO)
        self.assertEqual(post[2], {"ref": "main", "return_run_details": True})

    def test_a_waiting_run_is_linked_not_repeated(self):
        gh = FakeGitHub(queued=[{"id": 99}])
        self.assertEqual(act.start(gh, REPO, "https://github.com", ".github/workflows/eip-review.yml", "main"),
                         ("queued", "https://github.com/%s/actions/runs/99" % REPO))
        self.assertFalse(any(c[0] == "POST" for c in gh.calls))

    def test_start_without_a_run_id_and_failures(self):
        self.assertEqual(act.start(FakeGitHub(dispatch=(204, None)), REPO, "https://github.com",
                                   ".github/workflows/eip-review.yml", "main"), ("started", None))
        gh = FakeGitHub(dispatch=(422, None))
        self.assertEqual(act.start(gh, REPO, "https://github.com", ".github/workflows/eip-review.yml", "main"),
                         ("failed", 422))
        self.assertEqual([c[2] for c in gh.calls if c[0] == "POST"], [{"ref": "main", "return_run_details": True},
                                                                      {"ref": "main"}])


class ReplyTests(unittest.TestCase):
    def test_success_reply_names_who_which_box_and_the_run(self):
        reply = act.act(FakeGitHub(), ENV, event(), "act", "", ["rerun-health"], "")
        self.assertEqual(reply.split("\n")[0], act.REPLY_MARKER)
        self.assertIn("`acme-dev` ticked **Rebuild the dashboard now** (the box `rerun-health`)", reply)
        self.assertIn("[this run](https://github.com/%s/actions/runs/4242) of the dashboard issue workflow "
                      "(`.github/workflows/eip-dashboard-issue.yml`)" % REPO, reply)

    def test_refusal_reply_uses_refusal_reply(self):
        reply = act.act(FakeGitHub(), ENV, event(), "refuse", "sender-not-allowed", [], "")
        self.assertIn(ctl.refusal_reply("sender-not-allowed"), reply)
        self.assertIn("write or admin access", reply)
        reply = act.act(FakeGitHub(), ENV, event(), "refuse", "block-mismatch-after", [], "")
        self.assertIn("tick again after the refresh", reply)

    def test_failed_start_and_setting_are_explained(self):
        reply = act.act(FakeGitHub(dispatch=(403, None)), ENV, event(), "act", "", ["refresh-baseline"], "ai-enabled=on")
        self.assertIn("HTTP status 403, which means the run's token may not start workflows", reply)
        # an acting setting box without facts read in the act job is refused; a provider box does not act yet
        self.assertIn("**Turn AI review on** (the box `ai-enabled=on`). EIP did nothing for this box: EIP could not "
                      "read the current settings of the default branch (facts-unreadable).", reply)
        reply = act.act(FakeGitHub(), ENV, event(), "act", "", [], "ai-provider=openai")
        self.assertIn("**Use the AI provider `openai`** (the box `ai-provider=openai`). EIP did nothing for this box: "
                      "EIP could not read the current settings of the default branch (facts-unreadable).", reply)
        reply = act.act(FakeGitHub(), ENV, event(), "act", "", [], "ai-max-cost=0.30")
        self.assertIn("does not carry a value of the fixed form EIP writes", reply)
        refused = act.act(FakeGitHub(dispatch=(422, None)), ENV, event(), "act", "", ["rerun-health"], "")
        self.assertIn("does not list `workflow_dispatch`, or its `workflow_dispatch` has a required input", refused)

    def test_mismatch_reply_shows_the_way_out(self):
        env = dict(ENV, EIP_REPOSITORY="acme-co/eip", EIP_REF="e" * 40)
        reply = act.act(FakeGitHub(), env, event(), "refuse", "block-mismatch-before", [], "")
        self.assertIn("[the dashboard issue workflow](https://github.com/%s/actions/workflows/eip-dashboard-issue.yml)"
                      % REPO, reply)
        self.assertIn("Untick the box, then tick it again once the list is redrawn.", reply)
        self.assertIn("If this keeps happening, check that your controls caller pins the same EIP release as your "
                      "dashboard issue caller ([set up](https://github.com/acme-co/eip/blob/%s/docs/dashboard-controls.md"
                      "#set-up))" % ("e" * 40), reply)
        other = act.act(FakeGitHub(), env, event(), "refuse", "sender-not-allowed", [], "")
        self.assertNotIn("Untick the box", other)

    def test_unknown_status_and_network_error_link_this_run(self):
        env = dict(ENV, RUN_ID="5150")
        reply = act.act(FakeGitHub(dispatch=(500, None)), env, event(), "act", "", ["rerun-health"], "")
        self.assertIn("GitHub answered with HTTP status 500. See [the controls workflow run]"
                      "(https://github.com/%s/actions/runs/5150) for details." % REPO, reply)

        class Offline(FakeGitHub):
            def request(self, method, url, body=None):
                if "/actions/" in url:
                    raise act.urllib.error.URLError("no route")
                return super().request(method, url, body)
        reply = act.act(Offline(), env, event(), "act", "", ["rerun-health"], "")
        self.assertIn("EIP could not reach GitHub (a network error), so the run may not have started; check "
                      "[the workflow's runs page](https://github.com/%s/actions/workflows/eip-dashboard-issue.yml)."
                      % REPO, reply)
        bad = act.act(FakeGitHub(dispatch=(500, None)), dict(ENV, RUN_ID="12; x"), event(), "act", "", ["rerun-health"], "")
        self.assertNotIn("12; x", bad)

    def test_unreadable_facts_get_a_reply_only_for_a_new_tick_and_start_nothing(self):
        gh = FakeGitHub()
        reply = act.act(gh, dict(ENV, RUN_ID="7"), event(), "go", "", [], "")
        self.assertIn("EIP could not read the current settings, so nothing started.", reply)
        self.assertIn("Untick the box, then tick it again to retry.", reply)
        self.assertEqual(gh.calls, [])
        # an untick, or an edit that ticks nothing, gets no reply
        self.assertIsNone(act.act(gh, ENV, event(before=tick(BODY, "rerun-health"), after=BODY), "go", "", [], ""))
        self.assertIsNone(act.act(gh, ENV, event(before=BODY, after=BODY), "go", "", [], ""))
        # a list that cannot be read: the reply cannot tell whether a box was ticked
        broken = tick(BODY, "rerun-health").replace(ctl.BLOCK_END, "")
        reply = act.act(gh, ENV, event(after=broken), "go", "", [], "")
        self.assertIn("If you ticked a box, untick it and tick it again to retry.", reply)
        self.assertEqual(gh.calls, [])
        self.assertEqual(act.checked_values({"OUTCOME": "go"}), ("go", "", [], ""))
        with self.assertRaises(SystemExit):
            act.checked_values({"OUTCOME": "go", "CONTROLS": "rerun-health"})

    def test_titles_match_the_box_texts(self):
        for cid, text in ctl.action_controls(ctl.clean_facts(FACTS)):
            self.assertTrue(text.startswith(ctl.ACTION_TITLES[cid] + ":"), cid)

    def test_values_from_earlier_steps_are_checked_again(self):
        good = {"OUTCOME": "act", "CODE": "", "CONTROLS": "rerun-health", "SETTING": ""}
        self.assertEqual(act.checked_values(good), ("act", "", ["rerun-health"], ""))
        for bad in ({"CONTROLS": "upgrade"}, {"CONTROLS": "rerun-health rerun-health"}, {"OUTCOME": "skip"},
                    {"SETTING": "ai-enabled=on; rm"}, {"SETTING": "ai-enabled"}, {"OUTCOME": "refuse", "CODE": "x"},
                    {"CONTROLS": "", "SETTING": ""}):
            with self.assertRaises(SystemExit, msg=bad):
                act.checked_values(dict(good, **bad))


def outputs(path):
    with open(path, encoding="utf-8") as handle:
        return dict(line.split("=", 1) for line in handle.read().split("\n") if line)


class DryRunTests(unittest.TestCase):
    """check, ticks and act end to end, as the workflow runs them, against a fake GitHub client."""

    def run_all(self, ev, gh):
        with tempfile.TemporaryDirectory() as tmp:
            paths = {n: os.path.join(tmp, n) for n in ("event.json", "facts.json", "out1", "out2", "summary")}
            with open(paths["event.json"], "w", encoding="utf-8") as handle:
                json.dump(ev, handle)
            with open(paths["facts.json"], "w", encoding="utf-8") as handle:
                json.dump(FACTS, handle)
            env = dict(ENV, GITHUB_EVENT_PATH=paths["event.json"], GITHUB_STEP_SUMMARY=paths["summary"])
            act.main(["check"], env=dict(env, GITHUB_OUTPUT=paths["out1"]), gh=gh)
            out = outputs(paths["out1"])
            if out["outcome"] == "go":
                act.main(["ticks", "--facts", paths["facts.json"]], env=dict(env, GITHUB_OUTPUT=paths["out2"]), gh=gh)
                out = outputs(paths["out2"])
            if out["outcome"] in ("refuse", "act"):
                act.main(["act"], env=dict(env, OUTCOME=out["outcome"], CODE=out["code"],
                                           CONTROLS=out.get("controls", ""), SETTING=out.get("setting", "")), gh=gh)
            return out

    def test_tick_starts_the_run_and_only_comments(self):
        gh = FakeGitHub()
        out = self.run_all(event(after=tick(BODY, "rerun-health", "refresh-baseline")), gh)
        self.assertEqual(out["controls"], "rerun-health refresh-baseline")
        posts = [c for c in gh.calls if c[0] in ("POST", "PATCH", "PUT", "DELETE")]
        self.assertEqual([c[1] for c in posts], ["/repos/%s/actions/workflows/eip-dashboard-issue.yml/dispatches" % REPO,
                                                 "/repos/%s/actions/workflows/eip-review.yml/dispatches" % REPO,
                                                 "/repos/%s/issues/7/comments" % REPO])

    def test_reader_gets_a_refusal_and_nothing_starts(self):
        gh = FakeGitHub(permission="read")
        self.run_all(event(), gh)
        writes = [c for c in gh.calls if c[0] != "GET"]
        self.assertEqual(len(writes), 1)
        self.assertTrue(writes[0][1].endswith("/issues/7/comments"))
        self.assertIn("sender-not-allowed", writes[0][2]["body"])

    def test_unreadable_facts_and_an_untick_write_nothing(self):
        gh = FakeGitHub()
        with tempfile.TemporaryDirectory() as tmp:
            path = os.path.join(tmp, "event.json")
            with open(path, "w", encoding="utf-8") as handle:
                json.dump(event(before=tick(BODY, "rerun-health"), after=BODY), handle)
            act.main(["act"], env=dict(ENV, GITHUB_EVENT_PATH=path, OUTCOME="go"), gh=gh)
        self.assertEqual(gh.calls, [])

    def test_an_untick_writes_nothing(self):
        gh = FakeGitHub()
        self.run_all(event(before=tick(BODY, "rerun-health"), after=BODY), gh)
        self.assertEqual([c for c in gh.calls if c[0] != "GET"], [])

    def test_script_never_edits_an_issue_or_uses_splitlines(self):
        text = (HERE.parent / "eip-dashboard-controls-act.py").read_text(encoding="utf-8")
        self.assertNotIn(".splitlines(", text)
        self.assertNotIn('"PATCH"', text)


if __name__ == "__main__":
    unittest.main()
