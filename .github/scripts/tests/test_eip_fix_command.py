"""Offline tests for eip-fix-command.py (step 3c of the AI autofix design) with a fake GitHub client.

Covered: the comment parser, the eligibility of findings (deterministic findings only), the check job's gates (bots,
permission, fork, default branch, the matching review run as the baseline command finds it, one run per head commit and
finding set), artefacts downloaded by id and checked for their run and SHA-256, the base policy read as data, the `.git`
folder check and the Review Host call (no GitHub token, policy from the base commit, output outside the checkout), and
the reply: refusals when a job failed or the head moved, the review posted through the renderer, and a plain-English
label for every reason code the Review Host writes.
"""
import contextlib
import hashlib
import importlib.util
import io
import json
import re
import tempfile
import unittest
import zipfile
from pathlib import Path
from types import SimpleNamespace

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]


def _load(name, filename):
    spec = importlib.util.spec_from_file_location(name, HERE.parent / filename)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


fix = _load("eip_fix_command", "eip-fix-command.py")
render = _load("render_fix_suggestions_for_fix_tests", "render-fix-suggestions.py")

REPO = "acme-co/acme-orders-web"
FP = "0123456789abcdef0123456789abcdef"
FP2 = "fedcba9876543210fedcba9876543210"
FP3 = "00112233445566778899aabbccddeeff"
HEAD = "a" * 40
BASE = "b" * 40
DEFAULT_SHA = "f" * 40
WORKFLOW_BLOB = "d" * 40
FILE = "src/orders/total.ts"
CONTENTS = f"repos/{REPO}/contents/.github/workflows/eip-review.yml?ref="
PR_PATCH = "@@ -1,2 +1,4 @@\n import { Order } from './order';\n+export function total(order: Order) {\n+  var sum = 0;\n }"
FIX_PATCH = f"--- a/{FILE}\n+++ b/{FILE}\n@@ -3,1 +3,1 @@\n-  var sum = 0;\n+  let sum = 0;\n"


def finding(fp=FP, **extra):
    item = {"Id": "Custom-no-var", "Rule": "Custom-no-var", "fingerprintV2": fp, "File": FILE, "Line": 3, "severity": "Minor",
            "Message": "Use let or const instead of var.", "IsSuppressed": False, "sourcePlugin": "CustomRules", "fix": None}
    item.update(extra)
    return item


def findings_bytes(findings=None):
    doc = {"schemaVersion": "1.6", "headSha": HEAD, "findings": findings if findings is not None else [finding()]}
    return json.dumps(doc).encode("utf-8")


def zipped(name, data):
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as zf:
        zf.writestr(name, data)
    return buf.getvalue()


def proposals_bytes(entries=None, **extra):
    entries = entries if entries is not None else [
        {"FindingId": FP, "Status": "accepted", "Reason": None, "Detail": None, "Rule": "Custom-no-var", "File": FILE,
         "Line": 3, "ChangedLines": 2, "Patch": FIX_PATCH}]
    doc = {"SchemaVersion": "1.0", "Mode": "proposal", "Status": "completed", "Reason": None, "Repository": REPO,
           "PullRequest": 7, "HeadSha": HEAD, "ReviewRunId": "5",
           "Limits": {"MaxFiles": 5, "MaxChangedLines": 100, "MaxChangedLinesPerFinding": 40, "LineWindow": 3},
           "Ai": {"Status": "completed", "Reason": None, "Provider": "azure-openai", "Model": "m", "PromptVersion": "fix-v1",
                  "PromptSha256": "0" * 64, "Calls": 1, "InputTokens": 1, "OutputTokens": 1, "EstimatedCost": None,
                  "Currency": None, "Redactions": 0, "Chain": None},
           "Accepted": sum(1 for e in entries if e["Status"] == "accepted"),
           "Rejected": sum(1 for e in entries if e["Status"] == "rejected"), "Findings": entries}
    doc.update(extra)
    return json.dumps(doc).encode("utf-8")


class FakeGh:
    """Answers GET and POST by path prefix (the longest matching prefix wins); downloads by artefact id."""

    def __init__(self, answers, downloads=None):
        self.answers = answers
        self.downloads = downloads or {}
        self.calls = []

    def _answer(self, method, path):
        best = None
        for (m, prefix), value in self.answers.items():
            if m == method and path.startswith(prefix) and (best is None or len(prefix) > len(best[0])):
                best = (prefix, value)
        if best is None:
            return None
        value = best[1]
        if callable(value):
            value = value()
        if isinstance(value, Exception):
            raise value
        return value

    def api(self, path, method="GET", payload=None):
        self.calls.append((method, path, payload))
        return self._answer(method, path)

    def get_optional(self, path):
        self.calls.append(("GET", path, None))
        return self._answer("GET", path)

    def download(self, path, dest):
        self.calls.append(("DOWNLOAD", path, None))
        artefact_id = re.search(r"artifacts/([0-9]+)/zip", path).group(1)
        Path(dest).write_bytes(self.downloads[artefact_id])

    def posts(self, fragment=""):
        return [c for c in self.calls if c[0] == "POST" and fragment in c[1]]


def pull(head_sha=HEAD, state="open", head_repo=REPO, head_ref="feature-x", base_ref="main"):
    return {"state": state, "head": {"sha": head_sha, "ref": head_ref, "repo": {"full_name": head_repo}},
            "base": {"ref": base_ref, "sha": BASE, "repo": {"full_name": REPO, "default_branch": "main"}}}


def review_run():
    return {"id": 5, "head_sha": HEAD, "path": ".github/workflows/eip-review.yml", "event": "pull_request",
            "status": "completed", "head_repository": {"full_name": REPO},
            "pull_requests": [{"number": 7, "base": {"ref": "main", "sha": BASE}}]}


def findings_meta(**extra):
    meta = {"id": 11, "name": "eip-findings", "expired": False, "size_in_bytes": 500, "created_at": "2030-01-01T00:00:00Z",
            "workflow_run": {"id": 5, "head_sha": HEAD}}
    meta.update(extra)
    return meta


def check_gh(findings=None, permission="write", pr=None, comments=None):
    data = findings_bytes(findings)
    return FakeGh({
        ("GET", f"repos/{REPO}/collaborators/"): {"permission": permission},
        ("GET", f"repos/{REPO}/pulls/7"): pr or pull(),
        ("GET", f"repos/{REPO}/git/ref/heads/main"): {"ref": "refs/heads/main", "object": {"type": "commit", "sha": DEFAULT_SHA}},
        ("GET", CONTENTS): {"type": "file", "sha": WORKFLOW_BLOB},
        ("GET", f"repos/{REPO}/actions/runs?head_sha={HEAD}"): {"workflow_runs": [review_run()]},
        ("GET", f"repos/{REPO}/actions/runs/5/artifacts"): {"artifacts": [findings_meta()]},
        ("GET", f"repos/{REPO}/issues/7/comments"): comments or [],
    }, {"11": zipped("findings.json", data)})


def check_env(body="/eip fix", login="dev-user", user_type="User"):
    return {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_ARTIFACT_PREFIX": "eip", "EIP_COMMENT_BODY": body,
            "EIP_COMMENTER": login, "EIP_COMMENTER_TYPE": user_type}


def run_check(gh, env):
    with tempfile.TemporaryDirectory() as work, contextlib.redirect_stdout(io.StringIO()):
        return fix.run_check(gh, env, work)


class ParseCommandTests(unittest.TestCase):
    def test_bare_command_asks_for_every_eligible_finding(self):
        self.assertEqual(fix.parse_command("/eip fix"), [])
        self.assertEqual(fix.parse_command("  /eip\tfix \n"), [])

    def test_ids_are_kept_in_order_without_duplicates(self):
        self.assertEqual(fix.parse_command(f"/eip fix {FP} {FP2} {FP}"), [FP, FP2])

    def test_anything_else_is_not_a_command(self):
        for body in ("/eip fix please", f"/eip fix {FP.upper()}", f"/eip fix {FP}\n/eip fix", "/eip fixes", "/eip dismiss",
                     f"please /eip fix {FP}", "/eip fix " + "a" * 31, None, "/eip fix" + " " * 1000):
            self.assertIsNone(fix.parse_command(body), body)


class EligibilityTests(unittest.TestCase):
    def test_a_rule_based_finding_with_a_line_is_eligible(self):
        self.assertIsNone(fix.ineligible_reason(finding()))

    def test_each_group_that_is_never_in_scope_has_its_reason(self):
        cases = {
            "not-eligible-secret": [finding(Rule="SecretScan"), finding(sourcePlugin="SecretScan"), finding(secret=True)],
            "not-eligible-blocker": [finding(severity="Blocker")],
            "not-eligible-security": [finding(Category="Security")],
            "not-eligible-ingested": [finding(sourcePlugin="SarifIngest")],
            "not-eligible-ai": [finding(sourcePlugin="AICodeReview"), finding(Rule="AI-naming")],
            "not-eligible-suppressed": [finding(IsSuppressed=True)],
            "not-eligible-no-location": [finding(File=""), finding(Line=None), finding(Line=0), finding(Line=True)],
            "not-eligible-has-fix": [finding(fix={"file": FILE, "start": 3, "end": 3, "text": "x"})],
        }
        for reason, findings in cases.items():
            for f in findings:
                self.assertEqual(fix.ineligible_reason(f), reason, f)

    def test_unknown_requested_id_is_rejected(self):
        with self.assertRaises(fix.Rejected) as caught:
            fix.select_findings({FP: finding()}, [FP2])
        self.assertEqual(caught.exception.code, "unknown-id")

    def test_selection_caps_at_twenty_and_lists_the_rest(self):
        parsed = {f"{n:032x}": finding(f"{n:032x}") for n in range(25)}
        parsed[FP] = finding(severity="Blocker")
        eligible, skipped = fix.select_findings(parsed, [])
        self.assertEqual(len(eligible), 20)
        self.assertEqual([r for _, r in skipped].count("cap-exceeded"), 5)
        self.assertIn((FP, "not-eligible-blocker"), skipped)


class CheckTests(unittest.TestCase):
    def test_accepted_command_records_the_head_the_artefact_and_the_selection(self):
        out = run_check(check_gh([finding(), finding(FP2, severity="Blocker")]), check_env())
        self.assertEqual(out["outcome"], "accepted")
        self.assertEqual(out["head-sha"], HEAD)
        self.assertEqual(out["policy-sha"], DEFAULT_SHA)  # the policy is read at the default branch's head
        self.assertEqual(out["findings-artifact-id"], "11")
        self.assertEqual(out["review-run-id"], "5")
        self.assertEqual(out["findings-sha256"], hashlib.sha256(findings_bytes([finding(), finding(FP2, severity="Blocker")])).hexdigest())
        self.assertEqual(out["finding-ids"], FP)
        self.assertEqual(out["skipped"], f"{FP2}:not-eligible-blocker")
        self.assertEqual(out["selection-key"], fix.selection_key([FP]))

    def test_bots_and_readers_are_ignored_without_a_reply(self):
        self.assertEqual(run_check(check_gh(), check_env(login="ci-bot[bot]"))["outcome"], "ignored")
        self.assertEqual(run_check(check_gh(), check_env(user_type="Bot"))["outcome"], "ignored")
        for permission in ("read", "triage", "none"):
            self.assertEqual(run_check(check_gh(permission=permission), check_env())["outcome"], "ignored")
        self.assertEqual(run_check(check_gh(), check_env(body="/eip explain " + FP))["outcome"], "ignored")

    def test_refusals_carry_their_code(self):
        cases = [
            (check_gh(pr=pull(state="closed")), check_env(), "not-open"),
            (check_gh(pr=pull(head_repo="fork-user/acme-orders-web")), check_env(), "fork-pr"),
            (check_gh(pr=pull(head_ref="main")), check_env(), "default-branch-head"),
            (check_gh(pr=pull(base_ref="release")), check_env(), "base-not-default"),
            (check_gh(), check_env(f"/eip fix {FP2}"), "unknown-id"),
            (check_gh(), check_env("/eip fix " + " ".join(f"{n:032x}" for n in range(21))), "too-many-ids"),
            (check_gh([finding(Category="Security")]), check_env(), "no-eligible-finding"),
        ]
        for gh, env, code in cases:
            out = run_check(gh, env)
            self.assertEqual((out["outcome"], out["code"]), ("rejected", code), code)

    def test_no_eligible_finding_lists_the_reasons(self):
        out = run_check(check_gh([finding(Category="Security")]), check_env())
        self.assertEqual(out["skipped"], f"{FP}:not-eligible-security")

    def test_a_changed_review_workflow_is_refused_as_by_the_baseline_command(self):
        gh = check_gh()
        gh.answers[("GET", CONTENTS + HEAD)] = {"type": "file", "sha": "e" * 40}
        self.assertEqual(run_check(gh, check_env())["code"], "review-workflow-changed")

    def test_one_run_per_head_commit_and_finding_set(self):
        marker = fix.RUN_MARKER.format(head=HEAD, key=fix.selection_key([FP]))
        bot = {"login": "github-actions[bot]", "type": "Bot"}
        self.assertEqual(run_check(check_gh(comments=[{"user": bot, "body": marker + "\n\ntext"}]), check_env())["code"], "already-run")
        # Another head, a person's copy of the marker or the marker later in the body does not count.
        other = fix.RUN_MARKER.format(head="c" * 40, key=fix.selection_key([FP]))
        for comment in ({"user": bot, "body": other}, {"user": {"login": "dev-user", "type": "User"}, "body": marker},
                        {"user": bot, "body": "text\n" + marker}):
            self.assertEqual(run_check(check_gh(comments=[comment]), check_env())["outcome"], "accepted", comment)


class ArtefactTests(unittest.TestCase):
    def gh(self, meta, data):
        return FakeGh({("GET", f"repos/{REPO}/actions/artifacts/11"): meta}, {"11": zipped("findings.json", data)})

    def fetch(self, gh, sha256, head_sha=HEAD):
        with tempfile.TemporaryDirectory() as work:
            return fix.verified_artefact(gh, REPO, "11", "eip-findings", "5", sha256, "findings.json", 1024 * 1024, work, head_sha)

    def test_matching_artefact_is_returned(self):
        data = findings_bytes()
        self.assertEqual(self.fetch(self.gh(findings_meta(), data), hashlib.sha256(data).hexdigest()), data)

    def test_any_difference_is_a_mismatch(self):
        data = findings_bytes()
        good = hashlib.sha256(data).hexdigest()
        cases = [(findings_meta(workflow_run={"id": 6, "head_sha": HEAD}), good), (findings_meta(workflow_run={"id": 5, "head_sha": "c" * 40}), good),
                 (findings_meta(name="eip-findings-x"), good), (findings_meta(expired=True), good), (findings_meta(id=12), good),
                 (findings_meta(), "0" * 64)]
        for meta, sha in cases:
            with self.assertRaises(fix.Rejected, msg=str(meta)) as caught:
                self.fetch(self.gh(meta, data), sha)
            self.assertEqual(caught.exception.code, "artefact-mismatch")


def prepare_env(fix_dir, eip_policy):
    return {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_RUN_ID": "900", "EIP_SELECTION_KEY": fix.selection_key([FP]),
            "EIP_HEAD_SHA": HEAD, "EIP_POLICY_SHA": DEFAULT_SHA, "EIP_RELEASE_BASE_POLICY": str(eip_policy), "EIP_ARTIFACT_PREFIX": "eip",
            "EIP_FINDINGS_ARTIFACT_ID": "11", "EIP_FINDINGS_SHA256": hashlib.sha256(findings_bytes()).hexdigest(),
            "EIP_REVIEW_RUN_ID": "5", "EIP_POLICY_REPO_PATH": ".github/eip/policy.yml", "EIP_FIX_DIR": str(fix_dir)}


def eip_policy_file(root):
    path = Path(root) / "eip-repo/review-host/policy/policy.yml"
    path.parent.mkdir(parents=True)
    path.write_text("secretScan:\n  patterns: []\n")
    return path


class PrepareTests(unittest.TestCase):
    def test_findings_and_the_base_policy_are_written_outside_the_checkout(self):
        import base64
        gh = FakeGh({("GET", f"repos/{REPO}/actions/artifacts/11"): findings_meta(),
                     ("GET", f"repos/{REPO}/contents/.github/eip/policy.yml?ref={DEFAULT_SHA}"):
                         {"type": "file", "encoding": "base64", "size": 12, "content": base64.b64encode(b"ai:\n  enabled: true\n").decode()}},
                    {"11": zipped("findings.json", findings_bytes())})
        with tempfile.TemporaryDirectory() as tmp, contextlib.redirect_stdout(io.StringIO()):
            out = fix.run_prepare(gh, prepare_env(Path(tmp) / "fix", eip_policy_file(tmp)))
            claim = f"eip-fix-claim-7-{HEAD}-{fix.selection_key([FP])}"
            self.assertEqual(out, {"outcome": "ready", "code": "", "claim-name": claim})
            self.assertEqual((Path(tmp) / "fix/claim.txt").read_text(), f"head={HEAD} set={fix.selection_key([FP])}\n")
            self.assertEqual((Path(tmp) / "fix/eip-base-policy.yml").read_text(), "secretScan:\n  patterns: []\n")
            self.assertEqual((Path(tmp) / "fix/policy.yml").read_bytes(), b"ai:\n  enabled: true\n")
            self.assertEqual((Path(tmp) / "fix/findings.json").read_bytes(), findings_bytes())

    def test_no_policy_on_the_base_commit_is_refused(self):
        gh = FakeGh({("GET", f"repos/{REPO}/actions/artifacts/11"): findings_meta()}, {"11": zipped("findings.json", findings_bytes())})
        with tempfile.TemporaryDirectory() as tmp, contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(fix.run_prepare(gh, prepare_env(Path(tmp) / "fix", eip_policy_file(tmp))), {"outcome": "refused", "code": "no-base-policy"})

    def test_a_missing_eip_base_policy_is_refused_before_anything_is_fetched(self):
        gh = FakeGh({})
        with tempfile.TemporaryDirectory() as tmp, contextlib.redirect_stdout(io.StringIO()):
            out = fix.run_prepare(gh, prepare_env(Path(tmp) / "fix", Path(tmp) / "eip-repo/review-host/policy/policy.yml"))
        self.assertEqual(out, {"outcome": "refused", "code": "no-eip-base-policy"})
        self.assertEqual(gh.calls, [])


def repeat_gh(claims=(), comments=None):
    """A prepare FakeGh with the runs of other claims: (run id, status, path, event) per claim artefact."""
    import base64
    answers = {
        ("GET", f"repos/{REPO}/actions/artifacts/11"): findings_meta(),
        ("GET", f"repos/{REPO}/contents/.github/eip/policy.yml?ref={DEFAULT_SHA}"):
            {"type": "file", "encoding": "base64", "size": 12, "content": base64.b64encode(b"ai:\n  enabled: true\n").decode()},
        ("GET", f"repos/{REPO}/actions/runs/900"): {"id": 900, "status": "in_progress", "event": "issue_comment", "path": CALLER},
        ("GET", f"repos/{REPO}/issues/7/comments"): comments or [],
    }
    name = f"eip-fix-claim-7-{HEAD}-{fix.selection_key([FP])}"
    artefacts = []
    for run_id, status, path, event, *rest in claims:
        artefacts.append({"id": 3000 + run_id, "name": rest[0] if rest else name, "expired": False, "workflow_run": {"id": run_id}})
        answers[("GET", f"repos/{REPO}/actions/runs/{run_id}")] = {"id": run_id, "status": status, "event": event, "path": path}
    answers[("GET", f"repos/{REPO}/actions/artifacts?name=")] = {"artifacts": artefacts}
    return FakeGh(answers, {"11": zipped("findings.json", findings_bytes())})


CALLER = ".github/workflows/eip-fix-command.yml"


class RepeatTests(unittest.TestCase):
    """Two identical commands close together: the second one's prepare step, inside the concurrency group, asks the model nothing."""

    def prepare(self, gh):
        with tempfile.TemporaryDirectory() as tmp, contextlib.redirect_stdout(io.StringIO()):
            return fix.run_prepare(gh, prepare_env(Path(tmp) / "fix", eip_policy_file(tmp)))

    def test_a_claim_of_an_unfinished_run_of_the_same_workflow_is_refused_before_anything_is_downloaded(self):
        gh = repeat_gh(claims=[(901, "in_progress", CALLER, "issue_comment")])
        self.assertEqual(self.prepare(gh), {"outcome": "refused", "code": "already-running"})
        self.assertFalse([c for c in gh.calls if c[0] == "DOWNLOAD"])
        self.assertFalse([c for c in gh.calls if "/contents/" in c[1]])

    def test_a_reply_posted_while_this_run_waited_is_refused(self):
        bot = {"login": "github-actions[bot]", "type": "Bot"}
        marker = fix.RUN_MARKER.format(head=HEAD, key=fix.selection_key([FP]))
        gh = repeat_gh(comments=[{"user": bot, "body": marker + "\n\ntext"}])
        self.assertEqual(self.prepare(gh), {"outcome": "refused", "code": "already-run"})
        self.assertFalse([c for c in gh.calls if c[0] == "DOWNLOAD"])

    def test_claims_that_do_not_count(self):
        name = f"eip-fix-claim-7-{HEAD}-{fix.selection_key([FP])}"
        for claim in ((901, "completed", CALLER, "issue_comment"),          # finished without a reply: a retry is allowed
                      (900, "in_progress", CALLER, "issue_comment"),        # this run's own claim
                      (902, "in_progress", ".github/workflows/other.yml", "issue_comment"),
                      (903, "in_progress", CALLER, "pull_request"),
                      (904, "in_progress", CALLER, "issue_comment", name + "-x")):
            self.assertEqual(self.prepare(repeat_gh(claims=[claim]))["outcome"], "ready", claim)

    def test_the_refusal_is_replied_with_a_plain_reason(self):
        gh = reply_gh()
        body = ReplyTests.reply(None, gh, reply_env(EIP_PROPOSE_OUTCOME="refused", EIP_PROPOSE_CODE="already-running"))
        self.assertIn("still working, and its reply follows", body)
        self.assertIn("(`already-running`)", body)
        self.assertEqual(gh.posts("/pulls/7/reviews"), [])


class ProposeTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.checkout = self.root / "work/head"
        (self.checkout / ".git").mkdir(parents=True)
        (self.root / "fix").mkdir()
        (self.root / "fix/eip-base-policy.yml").write_text("secretScan:\n  patterns: []\n")
        self.env = {"EIP_HEAD_SHA": HEAD, "EIP_FINDING_IDS": f"{FP} {FP2}", "EIP_COMMENTER": "dev-user",
                    "EIP_CHECKOUT": str(self.checkout), "EIP_FIX_DIR": str(self.root / "fix"),
                    "EIP_FIX_OUTPUT": str(self.root / "out"), "EIP_HOST_BIN": str(self.root / "host/ReviewHost"),
                    "AZURE_AI_KEY": "test-key", "GH_TOKEN": "should-not-pass"}
        self.calls = []

    def fake_run(self, returncode=0, write=True):
        def run(args, env, cwd, check, timeout):
            self.calls.append((args, env))
            if write:
                Path(env["EIP_OUTPUT"]).mkdir(parents=True, exist_ok=True)
                (Path(env["EIP_OUTPUT"]) / "fix-proposals.json").write_bytes(proposals_bytes())
            return SimpleNamespace(returncode=returncode)
        return run

    def propose(self, run):
        with contextlib.redirect_stdout(io.StringIO()):
            return fix.run_propose(self.env, run)

    def test_review_host_runs_with_the_base_policy_and_no_github_token(self):
        out = self.propose(self.fake_run())
        self.assertEqual(out, {"outcome": "proposed", "code": "", "proposals-sha256": hashlib.sha256(proposals_bytes()).hexdigest()})
        args, env = self.calls[0]
        self.assertEqual(args[:2], [self.env["EIP_HOST_BIN"], "--fix"])
        self.assertEqual(args[args.index("--output") + 1], self.env["EIP_FIX_OUTPUT"])
        self.assertEqual([args[i + 1] for i, a in enumerate(args) if a == "--finding"], [FP, FP2])
        self.assertNotIn("--all", args)
        self.assertEqual(env["EIP_POLICY_SOURCE"], "base")
        self.assertEqual(env["EIP_POLICY_PATH"], str(self.root / "fix/policy.yml"))
        # EIP's base policy carries the built-in secret patterns, so redaction is never silently off.
        self.assertEqual(env["EIP_BASE_POLICY_PATH"], str(self.root / "fix/eip-base-policy.yml"))
        self.assertNotIn("EIP_ORG_POLICY_PATH", env)
        self.assertNotIn("GH_TOKEN", env)
        self.assertEqual(env["AZURE_AI_KEY"], "test-key")

    def test_refused_run_still_yields_the_proposals_file(self):
        self.assertEqual(self.propose(self.fake_run(returncode=1))["outcome"], "proposed")

    def test_a_host_error_or_a_missing_file_is_host_failed(self):
        self.assertEqual(self.propose(self.fake_run(returncode=2))["code"], "host-failed")
        self.assertEqual(self.propose(self.fake_run(write=False))["code"], "host-failed")

    def test_a_git_file_a_link_or_no_git_folder_is_refused_before_the_host_runs(self):
        git = self.checkout / ".git"
        git.rmdir()
        self.assertEqual(self.propose(self.fake_run())["code"], "no-git-folder")
        git.write_text("gitdir: /elsewhere\n")
        self.assertEqual(self.propose(self.fake_run())["code"], "no-git-folder")
        git.unlink()
        (self.root / "real-git").mkdir()
        git.symlink_to(self.root / "real-git")
        self.assertEqual(self.propose(self.fake_run())["code"], "no-git-folder")
        self.assertEqual(self.calls, [])

    def test_no_eip_base_policy_is_refused_before_the_host_runs(self):
        (self.root / "fix/eip-base-policy.yml").unlink()
        self.assertEqual(self.propose(self.fake_run())["code"], "no-eip-base-policy")
        self.assertEqual(self.calls, [])

    def test_the_organisation_policy_layer_reaches_the_host(self):
        self.env.update({"EIP_ORG_POLICY_PATH": str(self.root / "org/policy.yml"), "EIP_ORG_POLICY_SOURCE": "acme-co/eip-policy@" + "c" * 40 + ":eip/org-policy.yml"})
        self.propose(self.fake_run())
        env = self.calls[0][1]
        self.assertEqual(env["EIP_ORG_POLICY_PATH"], str(self.root / "org/policy.yml"))
        self.assertEqual(env["EIP_ORG_POLICY_SOURCE"], self.env["EIP_ORG_POLICY_SOURCE"])

    def test_an_organisation_policy_inside_the_checkout_is_a_wiring_fault(self):
        self.env["EIP_ORG_POLICY_PATH"] = str(self.checkout / "org.yml")
        with self.assertRaises(fix.ConfigError):
            self.propose(self.fake_run())

    def test_output_inside_the_checkout_is_a_wiring_fault(self):
        self.env["EIP_FIX_OUTPUT"] = str(self.checkout / "out")
        with self.assertRaises(fix.ConfigError):
            self.propose(self.fake_run())


def reply_env(**extra):
    env = {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_HEAD_SHA": HEAD, "EIP_ARTIFACT_PREFIX": "eip",
           "EIP_FINDINGS_ARTIFACT_ID": "11", "EIP_FINDINGS_SHA256": hashlib.sha256(findings_bytes()).hexdigest(),
           "EIP_REVIEW_RUN_ID": "5", "EIP_RUN_ID": "900", "EIP_SELECTION_KEY": fix.selection_key([FP]),
           "EIP_COMMENTER": "dev-user", "EIP_CHECK_OUTCOME": "accepted", "EIP_PROPOSE_RESULT": "success",
           "EIP_PROPOSE_OUTCOME": "proposed", "EIP_PROPOSE_CODE": "", "EIP_PROPOSALS_ARTIFACT_ID": "21",
           "EIP_PROPOSALS_SHA256": hashlib.sha256(proposals_bytes()).hexdigest(), "EIP_SKIPPED": f"{FP2}:not-eligible-blocker"}
    env.update(extra)
    return env


def reply_gh(proposals=None, heads=None, proposals_run=900):
    heads = list(heads or [HEAD, HEAD])
    return FakeGh({
        ("GET", f"repos/{REPO}/pulls/7"): lambda: pull(head_sha=heads.pop(0) if len(heads) > 1 else heads[0]),
        ("GET", f"repos/{REPO}/actions/artifacts/11"): findings_meta(),
        ("GET", f"repos/{REPO}/actions/artifacts/21"): {"id": 21, "name": "eip-fix-proposals", "expired": False, "size_in_bytes": 900,
                                                         "workflow_run": {"id": proposals_run, "head_sha": HEAD}},
        ("GET", f"repos/{REPO}/pulls/7/files"): [{"filename": FILE, "status": "modified", "patch": PR_PATCH}],
        ("GET", f"repos/{REPO}/pulls/7/comments"): [],
    }, {"11": zipped("findings.json", findings_bytes()), "21": zipped("fix-proposals.json", proposals or proposals_bytes())})


def in_process_render(args):
    with contextlib.redirect_stdout(io.StringIO()):
        return render.main(args)


class ReplyTests(unittest.TestCase):
    def reply(self, gh, env):
        with contextlib.redirect_stdout(io.StringIO()):
            return fix.run_reply(gh, env, render=in_process_render)

    def test_suggestions_are_posted_in_one_review_and_the_reply_lists_what_was_skipped(self):
        gh = reply_gh()
        body = self.reply(gh, reply_env())
        reviews = gh.posts("/pulls/7/reviews")
        self.assertEqual(len(reviews), 1)
        review = reviews[0][2]
        self.assertEqual(review["commit_id"], HEAD)
        self.assertIn("```suggestion\n  let sum = 0;\n```", review["comments"][0]["body"])
        self.assertTrue(body.startswith(fix.RUN_MARKER.format(head=HEAD, key=fix.selection_key([FP])) + "\n"))
        self.assertIn(f": {FILE} line 3", body)
        self.assertIn(f"finding `{FP2}`", body)
        self.assertIn("`Blocker` finding (the highest severity)", body)
        self.assertIn("(`not-eligible-blocker`)", body)
        self.assertEqual(gh.posts("/issues/7/comments")[0][2]["body"], body)

    def test_a_hostile_path_is_shown_as_escaped_text(self):
        v = {"EIP_HEAD_SHA": HEAD, "EIP_SELECTION_KEY": "0" * 16, "EIP_COMMENTER": "dev-user"}
        hostile = "src/`x`[a](https://evil.example)@team.ts"
        body = fix.reply_body(v, [{"findingId": FP, "path": hostile, "startLine": 3, "line": 3}], [], {FP: finding()},
                              render, fix.base.load_catalogue())
        line = next(l for l in body.splitlines() if l.startswith("- ")).split(")): ", 1)[1]  # the text after the rule link
        self.assertNotIn("`x`", line)
        self.assertNotIn("](https://", line)
        self.assertNotIn("https://evil", line)
        self.assertNotIn("@team", line)
        self.assertIn("\\`x\\`", line)
        self.assertIn("&#64;team", line)

    def test_host_rejections_are_explained(self):
        entries = [{"FindingId": FP, "Status": "rejected", "Reason": "outside-finding-range", "Detail": None, "Rule": "Custom-no-var",
                    "File": FILE, "Line": 3, "ChangedLines": 2, "Patch": None}]
        data = proposals_bytes(entries)
        gh = reply_gh(proposals=data)
        body = self.reply(gh, reply_env(EIP_PROPOSALS_SHA256=hashlib.sha256(data).hexdigest()))
        self.assertEqual(gh.posts("/pulls/7/reviews"), [])
        self.assertIn("too far from the finding", body)
        self.assertIn("(`outside-finding-range`)", body)

    def test_a_refused_run_is_explained_without_a_review(self):
        data = proposals_bytes([], Status="refused", Reason="ai-disabled")
        gh = reply_gh(proposals=data)
        body = self.reply(gh, reply_env(EIP_PROPOSALS_SHA256=hashlib.sha256(data).hexdigest()))
        self.assertIn("AI is off in the policy", body)
        self.assertEqual(gh.posts("/pulls/7/reviews"), [])

    def test_propose_failures_and_refusals_get_a_reply(self):
        for env, text in ((reply_env(EIP_PROPOSE_RESULT="failure"), "(`propose-failed`)"),
                          (reply_env(EIP_PROPOSE_RESULT="cancelled"), "(`propose-failed`)"),
                          (reply_env(EIP_PROPOSE_OUTCOME="refused", EIP_PROPOSE_CODE="no-git-folder"), "(`no-git-folder`)"),
                          (reply_env(EIP_PROPOSE_OUTCOME="refused", EIP_PROPOSE_CODE="no-base-policy"), "(`no-base-policy`)")):
            gh = reply_gh()
            self.assertIn(text, self.reply(gh, env))
            self.assertEqual(gh.posts("/pulls/7/reviews"), [])

    def test_head_moved_before_or_during_the_reply_posts_no_review(self):
        for heads in (["c" * 40], [HEAD, "c" * 40]):
            gh = reply_gh(heads=heads)
            self.assertIn("(`head-moved`)", self.reply(gh, reply_env()))
            self.assertEqual(gh.posts("/pulls/7/reviews"), [])

    def test_proposals_from_another_run_or_with_another_checksum_are_refused(self):
        for gh, env in ((reply_gh(proposals_run=901), reply_env()), (reply_gh(), reply_env(EIP_PROPOSALS_SHA256="0" * 64))):
            with self.assertRaises(fix.ConfigError):
                self.reply(gh, env)
            self.assertEqual(gh.posts("/pulls/7/reviews"), [])
            self.assertIn("(`artefact-mismatch`)", gh.posts("/issues/7/comments")[0][2]["body"])

    def test_rejected_check_gets_its_reason_and_the_ineligible_findings(self):
        gh = reply_gh()
        env = {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CHECK_OUTCOME": "rejected", "EIP_CODE": "no-eligible-finding",
               "EIP_SKIPPED": f"{FP}:not-eligible-security"}
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(fix.main(["reply"], env, gh), 0)
        body = gh.posts("/issues/7/comments")[0][2]["body"]
        self.assertIn("(`no-eligible-finding`)", body)
        self.assertIn("its category is `Security`", body)


class ReasonLabelTests(unittest.TestCase):
    """Every reason code the Review Host writes, and every code of this script, has a plain-English label."""

    def constants(self, path, cls):
        text = (ROOT / path).read_text(encoding="utf-8")
        body = text[text.index(f"class {cls}"):]
        body = body[:body.index("\n}\n")]
        return set(re.findall(r'const string \w+ = "([a-z-]+)";', body))

    def test_finding_reasons(self):
        codes = self.constants("review-host/src/ReviewHost.Plugins.AI/Autofix/FixRules.cs", "FixReasons")
        self.assertTrue(codes)
        self.assertEqual(codes - set(fix.FINDING_REASONS), set())

    def test_run_reasons(self):
        codes = self.constants("review-host/src/ReviewHost.Plugins.AI/Autofix/FixRun.cs", "FixRunReasons")
        self.assertTrue(codes)
        self.assertEqual(codes - set(fix.RUN_REASONS), set())
        schema = json.loads((ROOT / "schemas/fix-proposals.schema.json").read_text(encoding="utf-8"))
        named = set(re.findall(r"[a-z]+(?:-[a-z]+)+", schema["properties"]["Reason"]["description"]))
        self.assertEqual(named - set(fix.RUN_REASONS), set())

    def test_rejections_are_sentences_without_line_breaks(self):
        for table in (fix.REJECTIONS, fix.RUN_REASONS, fix.FINDING_REASONS):
            for code, label in table.items():
                self.assertRegex(code, r"^[a-z]+(?:-[a-z]+)*$")
                self.assertNotIn("\n", label)


if __name__ == "__main__":
    unittest.main()
