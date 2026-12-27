"""Offline tests for `/eip explain` in eip-baseline-command.py and its rule catalogue eip-rule-explanations.json.

Covered: the parser (strict pattern, no trailing text), the read permission gate, the lookup of the finding in the findings
artefact of the head commit (fork pull requests refused, unknown ids rejected), the reduction of the finding to allow-listed
and sanitised values, the fixed reply template with hostile evidence, the rejected replies, and rule coverage: every rule
and finding id that the Review Host's production code emits has a curated entry or falls back on purpose, and every docs
path in the catalogue exists with its anchor.
"""
import importlib.util
import json
import re
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]


def _load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


cmd = _load("eip_baseline_command_explain", HERE.parent / "eip-baseline-command.py")
base = _load("test_eip_baseline_command_helpers", HERE / "test_eip_baseline_command.py")
links = _load("check_doc_links_for_explain", HERE.parent / "check-doc-links.py")

REPO, FP, OTHER_FP, HEAD = base.REPO, base.FP, base.OTHER_FP, base.HEAD
CATALOGUE = cmd.load_catalogue()

HOSTILE_MESSAGE = (
    "@octo-team <img src=x onerror=alert(1)> `code` [click](https://evil.example/x) ![i](https://evil.example/i.png) "
    "| col | # Heading **bold** $(id) ::set-output name=x::y ::error::boom www.evil.example javascript:alert(1) "
    "&#64;team &lt;b&gt; \u202egnp.exe \u200b _www.evil.example __www.evil.example a_www.evil.example GH-12 __bold__"
)


def finding(**extra):
    item = {"Id": "PrRisk-CyclomaticComplexity", "Rule": "PrRisk", "severity": "Minor", "Message": "Cyclomatic complexity in added code is 31; threshold is 30.",
            "File": "src/orders/route.ts", "Line": 12, "fingerprintV2": FP, "status": "new", "IsSuppressed": False, "advisoryOnly": False}
    item.update(extra)
    return item


def explain_gh(items=None, **kwargs):
    artefact = base.findings_zip(items if items is not None else [finding(), {"Rule": "SecretScan", "fingerprintV2": OTHER_FP}])
    permission = kwargs.pop("permission", {"permission": "read", "role_name": "read"})
    return base.check_gh(permission=permission, artefact=artefact, **kwargs)


def reply_env(outputs):
    env = {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": outputs.get("pr", "7")}
    for key, name in (("fingerprint", "EIP_FINGERPRINT"), ("head-sha", "EIP_HEAD_SHA"), ("explain-key", "EIP_EXPLAIN_KEY"),
                      ("severity", "EIP_SEVERITY"), ("file", "EIP_FILE"), ("line", "EIP_LINE"), ("status", "EIP_STATUS"),
                      ("suppressed", "EIP_SUPPRESSED"), ("advisory", "EIP_ADVISORY"), ("blocks-any-severity", "EIP_BLOCKS_ANY_SEVERITY"), ("dismissable", "EIP_DISMISSABLE"), ("message", "EIP_MESSAGE")):
        env[name] = outputs.get(key, "")
    return env


def assert_inert(test, body):
    """The reply holds no mention, HTML other than the fixed <sub>, workflow command, image or link off the EIP docs."""
    test.assertNotIn("@", body)
    test.assertNotIn("::", body)
    test.assertNotIn("<img", body)
    test.assertNotIn("![", body)
    test.assertNotIn("](javascript", body)
    outside_code = re.sub(r"`[^`\n]*`", "", body)
    test.assertEqual(re.findall(r"<(/?)([a-z]+)", outside_code), [("", "sub"), ("/", "sub")])
    for url in re.findall(r"\]\(([^)]*)\)", body):
        test.assertTrue(url.startswith(cmd.DOC_BASE + "docs/"), url)
    test.assertNotRegex(body, r"https?://(?!github\.com/IcodeNet/icode-engineering-intelligence-platform/blob/master/docs/)")
    test.assertNotIn("www.", body.lower())
    test.assertNotRegex(body, r"(?i)\bGH-[0-9]")
    test.assertNotIn("__", body)
    test.assertNotIn("‮", body)
    test.assertNotIn("​", body)


class ParseExplainTests(unittest.TestCase):
    def test_explain_with_id(self):
        self.assertEqual(cmd.parse_command(f"/eip explain {FP}"), ("explain", FP, None))
        self.assertEqual(cmd.parse_command(f"  /eip\texplain {FP}\n"), ("explain", FP, None))

    def test_not_explain_commands(self):
        for body in (f"/eip explain {FP[:-1]}", f"/eip explain {FP.upper()}", f"/eip explain", f"/eip explains {FP}",
                     f"/eip explain {FP}\n/eip explain {OTHER_FP}", f"text /eip explain {FP}", f"/EIP explain {FP}"):
            self.assertIsNone(cmd.parse_command(body), body)

    def test_trailing_text_is_parsed_so_it_can_be_rejected(self):
        self.assertEqual(cmd.parse_command(f"/eip explain {FP} please"), ("explain", FP, "please"))


class ExplainCheckTests(unittest.TestCase):
    def test_reader_gets_an_explanation_with_safe_fields(self):
        out = base.run_check(explain_gh(), base.check_env(f"/eip explain {FP}"))
        self.assertEqual(out["outcome"], "explain")
        self.assertEqual(out["verb"], "explain")
        self.assertEqual(out["head-sha"], HEAD)
        self.assertEqual(out["explain-key"], "PrRisk-CyclomaticComplexity")
        self.assertEqual((out["severity"], out["file"], out["line"], out["status"], out["suppressed"], out["advisory"]),
                         ("Minor", "src/orders/route.ts", "12", "new", "false", "false"))
        self.assertEqual(out["message"], "Cyclomatic complexity in added code is 31; threshold is 30.")
        self.assertNotIn("rule", out)
        self.assertNotIn("reason", out)

    def test_read_permission_is_enough_for_explain_but_not_for_dismiss(self):
        self.assertEqual(base.run_check(explain_gh(), base.check_env(f"/eip explain {FP}"))["outcome"], "explain")
        self.assertEqual(base.run_check(explain_gh(), base.check_env(f"/eip dismiss {FP} test fixture"))["outcome"], "ignored")

    def test_no_access_and_bots_are_ignored(self):
        for permission in ({"permission": "none"}, {"permission": "triage"}, {"role_name": "read"}, None, RuntimeError("404")):
            gh = explain_gh()
            gh.answers[("GET", f"repos/{REPO}/collaborators/")] = permission
            out = base.run_check(gh, base.check_env(f"/eip explain {FP}"))
            self.assertEqual(out, {"outcome": "ignored"}, permission)
        for login, user_type in (("ci-helper[bot]", "Bot"), ("ci-helper[bot]", "User"), ("dev-user", "Bot")):
            gh = explain_gh()
            self.assertEqual(base.run_check(gh, base.check_env(f"/eip explain {FP}", login, user_type)), {"outcome": "ignored"})
            self.assertEqual(gh.calls, [])

    def test_fork_pull_request_is_refused(self):
        gh = explain_gh(head_repo={"full_name": "outsider/acme-orders-web"})
        out = base.run_check(gh, base.check_env(f"/eip explain {FP}"))
        self.assertEqual((out["outcome"], out["code"], out["verb"]), ("rejected", "fork-pr", "explain"))
        self.assertFalse([c for c in gh.calls if c[0] == "DOWNLOAD"])

    def test_unknown_id_trailing_text_and_closed_pull_request_are_rejected(self):
        self.assertEqual(base.run_check(explain_gh(), base.check_env(f"/eip explain {'1' * 32}"))["code"], "unknown-id")
        self.assertEqual(base.run_check(explain_gh(), base.check_env(f"/eip explain {FP} why"))["code"], "explain-reason")
        self.assertEqual(base.run_check(explain_gh(state="closed"), base.check_env(f"/eip explain {FP}"))["code"], "not-open")
        self.assertEqual(base.run_check(explain_gh(runs=[]), base.check_env(f"/eip explain {FP}"))["code"], "no-review-run")
        self.assertEqual(base.run_check(explain_gh(artefacts=[]), base.check_env(f"/eip explain {FP}"))["code"], "no-artefact")

    def test_forged_artefact_from_another_workflow_is_not_explained(self):
        gh = explain_gh([finding(Message="forged text")], runs=[base.review_run(path=".github/workflows/forge.yml")])
        out = base.run_check(gh, base.check_env(f"/eip explain {FP}"))
        self.assertEqual((out["outcome"], out["code"]), ("rejected", "no-review-run"))
        self.assertFalse([c for c in gh.calls if c[0] == "DOWNLOAD"])

    def test_changed_review_workflow_is_not_explained(self):
        gh = explain_gh(head_blob=base.blob("e" * 40))
        out = base.run_check(gh, base.check_env(f"/eip explain {FP}"))
        self.assertEqual((out["outcome"], out["code"], out["verb"]), ("rejected", "review-workflow-changed", "explain"))
        self.assertFalse([c for c in gh.calls if c[0] == "DOWNLOAD"])

    def test_outputs_are_one_line_each(self):
        out = base.run_check(explain_gh([finding(Message=HOSTILE_MESSAGE + "\nsecond line\r\n::warning::x", File="a\nb")]),
                             base.check_env(f"/eip explain {FP}"))
        self.assertEqual(out["outcome"], "explain")
        for key, value in out.items():
            self.assertNotRegex(str(value), r"[\r\n]", key)
        self.assertEqual(out["file"], "")


class ExplainFieldsTests(unittest.TestCase):
    def fields(self, **extra):
        return cmd.explain_fields(finding(**extra), CATALOGUE)

    def test_key_prefers_the_finding_id_then_the_rule(self):
        self.assertEqual(self.fields()["explain-key"], "PrRisk-CyclomaticComplexity")
        self.assertEqual(self.fields(Id="SecretScan-aws-access-key", Rule="SecretScan")["explain-key"], "SecretScan")
        self.assertEqual(self.fields(Id="ArchitectureBoundary-src/ui-src/db", Rule="ArchitectureBoundary")["explain-key"], "ArchitectureBoundary")
        self.assertEqual(self.fields(Id="PrHygiene-TitleTooShort", Rule="PrHygiene-Title")["explain-key"], "PrHygiene-TitleTooShort")
        self.assertEqual(self.fields(Id="PrRisk-SomethingNew", Rule="PrRisk")["explain-key"], "PrRisk")

    def test_families_and_fallback_never_echo_the_rule(self):
        self.assertEqual(self.fields(Id="Custom-no-console-log", Rule="Custom-no-console-log")["explain-key"], "custom")
        self.assertEqual(self.fields(Id="SarifIngest-trivy.CVE-2030-0001", Rule="trivy.CVE-2030-0001")["explain-key"], "ingest")
        self.assertEqual(self.fields(Id="AICodeReview-3", Rule="AI-Security")["explain-key"], "ai")
        for rule in ("Rule`x`|<b>", "@octo-team", "", None, 42):
            self.assertEqual(self.fields(Id=rule, Rule=rule)["explain-key"], "fallback", rule)

    def test_values_outside_the_allow_lists_are_dropped(self):
        out = self.fields(severity="Critical<script>", File="../../etc/passwd`|", Line="12", status="<b>new</b>",
                          IsSuppressed="yes", advisoryOnly="no", Message=None)
        self.assertEqual((out["severity"], out["line"], out["status"], out["suppressed"], out["advisory"], out["message"]),
                         ("", "", "", "false", "", ""))
        self.assertEqual(out["file"], "")
        for line in (0, -1, True, 10.5, cmd.LINE_MAX + 1):
            self.assertEqual(self.fields(Line=line)["line"], "", line)
        self.assertEqual(self.fields(File="https://evil.example/x")["file"], "")
        self.assertEqual(self.fields(File="")["file"], "")

    def test_one_parser_serves_the_id_check_and_the_lookup(self):
        data = json.dumps({"findings": [finding(), finding(Message="second copy"), {"Rule": "SecretScan", "fingerprintV2": OTHER_FP},
                                        {"Rule": "x", "fingerprintV2": "NOT-HEX"}, "junk"]}).encode()
        parsed = cmd.parse_findings(data)
        self.assertEqual(sorted(parsed), sorted([FP, OTHER_FP]))
        self.assertEqual(cmd.finding_ids(parsed), cmd.finding_ids(data))
        self.assertEqual(cmd.finding_ids(parsed), {FP: "PrRisk", OTHER_FP: "SecretScan"})
        self.assertEqual(cmd.find_finding(parsed, FP)["Message"], finding()["Message"])
        self.assertIs(cmd.find_finding(data, "1" * 32), None)
        for bad in (b"{", b'{"findings": {}}', b"[]"):
            with self.assertRaises(cmd.Rejected):
                cmd.parse_findings(bad)

    def test_missing_finding_is_an_unknown_id(self):
        with self.assertRaises(cmd.Rejected) as ctx:
            cmd.explain_fields(None, CATALOGUE)
        self.assertEqual(ctx.exception.code, "unknown-id")


class RenderTests(unittest.TestCase):
    def outputs(self, item):
        out = base.run_check(explain_gh([item]), base.check_env(f"/eip explain {FP}"))
        self.assertEqual(out["outcome"], "explain")
        return out

    def test_reply_template(self):
        gh = base.FakeGh()
        body = cmd.run_explain(gh, reply_env(self.outputs(finding())))
        self.assertEqual(gh.writes(), [("POST", f"repos/{REPO}/issues/7/comments", {"body": body})])
        entry = CATALOGUE["rules"]["PrRisk-CyclomaticComplexity"]
        for part in (f"**EIP explain** for finding `{FP}`", f"| Rule | `PrRisk-CyclomaticComplexity`: {entry['title']} |",
                     "| Severity | Minor |", "| Status | new |", "| Location | `src/orders/route.ts` line 12 |",
                     "| Gate | can gate, at or above `gate.failThreshold` |", f"**What the rule checks.** {entry['checks']}",
                     "**Why it fired.** The finding says: Cyclomatic complexity in added code is 31; threshold is 30.",
                     f"**How to fix it.** {entry['fix']} See [the rule documentation]({cmd.DOC_BASE}{entry['doc']}).",
                     "`rule: PrRisk`", f"`/eip dismiss {FP} <reason>`", f"commit `{HEAD}`", "no AI is involved"):
            self.assertIn(part, body)
        assert_inert(self, body)

    def test_error_mode_finding_says_it_blocks_at_any_severity(self):
        item = finding(Id="PrHygiene-TitleTooShort", Rule="PrHygiene-Title", severity="Info", File="", Line=None, blocksAtAnySeverity=True)
        out = self.outputs(item)
        self.assertEqual(out["blocks-any-severity"], "true")
        body = cmd.run_explain(base.FakeGh(), reply_env(out))
        self.assertIn(f"| Gate | blocks at any severity: a PR hygiene rule in `error` mode ([Modes]({cmd.MODES_DOC_URL})) |", body)
        self.assertNotIn("at or above `gate.failThreshold`", body)
        assert_inert(self, body)
        # Suppressed or advisory wins, and a value that is not the boolean true counts as false.
        self.assertIn("| Gate | suppressed: it does not gate |", cmd.run_explain(base.FakeGh(), reply_env(self.outputs(dict(item, IsSuppressed=True)))))
        self.assertEqual(self.outputs(dict(item, blocksAtAnySeverity="true"))["blocks-any-severity"], "false")
        self.assertEqual(self.outputs(finding())["blocks-any-severity"], "false")

    def test_a_finding_that_cannot_be_dismissed_gets_no_dismissal_sentence(self):
        cases = {
            "out-of-scope": finding(Id="PrHygiene-OutOfScope", Rule="PrHygiene-Scope", severity="Minor", File="src/a.ts"),
            "scope finding without a file": finding(Id="PrHygiene-ScopeUnknownArea", Rule="PrHygiene-Scope", severity="Minor", File=""),
            "secret": finding(Id="SecretScan-Token", Rule="SecretScan", severity="Major", File="cfg/settings.py"),
            "ingested secret": finding(Id="SarifIngest-x", Rule="gitleaks.key", severity="Major", File="cfg/a.py", secret=True),
            "blocker": finding(Id="PrRisk-CyclomaticComplexity", Rule="PrRisk", severity="Blocker", File="src/a.ts"),
        }
        for name, item in cases.items():
            with self.subTest(name):
                out = self.outputs(item)
                self.assertEqual(out["dismissable"], "false")
                body = cmd.run_explain(base.FakeGh(), reply_env(out))
                self.assertIn("This finding cannot be dismissed with `/eip dismiss`", body)
                self.assertNotIn("<reason>", body)
                assert_inert(self, body)

    def test_a_dismissable_finding_keeps_the_dismissal_sentence(self):
        out = self.outputs(finding())
        self.assertEqual(out["dismissable"], "true")
        self.assertIn(f"`/eip dismiss {FP} <reason>`", cmd.run_explain(base.FakeGh(), reply_env(out)))

    def test_hostile_evidence_is_inert(self):
        item = finding(Id="Rule`x`|<b>@team", Rule="<img src=x>", severity="Blocker\n| x |", File="src/<b>/@x.ts",
                       Line=10 ** 12, status="new\n## injected", Message=HOSTILE_MESSAGE)
        body = cmd.run_explain(base.FakeGh(), reply_env(self.outputs(item)))
        assert_inert(self, body)
        self.assertIn(f"| Rule | {CATALOGUE['fallback']['label']} |", body)
        self.assertIn("| Severity | not reported |", body)
        self.assertNotIn("Location", body)
        self.assertNotIn("Status", body)
        self.assertNotIn("**bold**", body)
        self.assertNotIn("# Heading", body)
        self.assertEqual(sum(1 for line in body.splitlines() if line.startswith("|")), 5)  # header, separator, rule, severity, gate

    def test_tampered_env_is_checked_again(self):
        good = reply_env(self.outputs(finding()))
        for name, value in (("EIP_EXPLAIN_KEY", "NotARule"), ("EIP_FINGERPRINT", "x"), ("EIP_HEAD_SHA", "main"),
                            ("EIP_PR_NUMBER", "7; rm -rf"), ("EIP_REPOSITORY", "a/b/c")):
            gh = base.FakeGh()
            with self.assertRaises(cmd.ConfigError, msg=name):
                cmd.run_explain(gh, {**good, name: value})
            self.assertEqual(gh.writes(), [])
        body = cmd.run_explain(base.FakeGh(), {**good, "EIP_MESSAGE": HOSTILE_MESSAGE, "EIP_FILE": "a`|b", "EIP_LINE": "1e9",
                                                "EIP_SEVERITY": "<b>", "EIP_STATUS": "| x"})
        assert_inert(self, body)
        self.assertNotIn("Location", body)
        self.assertIn("| Severity | not reported |", body)

    def test_gate_rows(self):
        suppressed = cmd.run_explain(base.FakeGh(), reply_env(self.outputs(finding(IsSuppressed=True))))
        self.assertIn("| Gate | suppressed: it does not gate |", suppressed)
        advisory = cmd.run_explain(base.FakeGh(), reply_env(self.outputs(finding(advisoryOnly=True))))
        self.assertIn("| Gate | advisory only: it never gates |", advisory)
        unknown = cmd.run_explain(base.FakeGh(), reply_env(self.outputs(finding(advisoryOnly=None))))
        self.assertNotIn("| Gate |", unknown)

    def test_note_rules_take_no_suppression_and_families_name_no_rule(self):
        note = cmd.run_explain(base.FakeGh(), reply_env(self.outputs(finding(Id="EIP-Config", Rule="EIP-Config", File="", Line=None))))
        self.assertIn("does not take a suppression", note)
        self.assertNotIn("Location", note)
        custom = cmd.run_explain(base.FakeGh(), reply_env(self.outputs(finding(Id="Custom-no-var", Rule="Custom-no-var"))))
        self.assertIn(CATALOGUE["families"][0]["label"], custom)
        self.assertNotIn("Custom-no-var", custom)
        self.assertIn("names the finding's rule", custom)

    def test_rejected_explain_replies(self):
        for code, expected in (("fork-pr", cmd.EXPLAIN_FORK), ("unknown-id", f"EIP could not explain finding `{FP}`"),
                               ("explain-reason", "`/eip explain` takes only the finding id")):
            gh = base.FakeGh()
            body = cmd.run_reply(gh, {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_CODE": code, "EIP_VERB": "explain", "EIP_FINGERPRINT": FP})
            self.assertIn(expected, body)
            self.assertNotIn("record", body)
            self.assertEqual(len(gh.writes()), 1)
        self.assertIn("fork controls", cmd.EXPLAIN_FORK)

    def test_main_explain_mode(self):
        gh = base.FakeGh()
        with base.redirect_stdout(base.io.StringIO()):
            self.assertEqual(cmd.main(["explain"], reply_env(self.outputs(finding())), gh), 0)
            self.assertEqual(cmd.main(["explain"], {**reply_env(self.outputs(finding())), "EIP_EXPLAIN_KEY": "x"}, base.FakeGh()), 1)
        self.assertEqual(len(gh.writes()), 1)


# ---------------------------------------------------------------------------------------------------------------------
# Rule coverage
# ---------------------------------------------------------------------------------------------------------------------

SRC = ROOT / "review-host/src"
LITERAL_PATTERNS = (
    re.compile(r'\bRule\s*=\s*"([^"]+)"'),
    re.compile(r'\bId\s*=\s*"([^"]+)"'),
    re.compile(r'\bconst\s+string\s+\w*(?:Rule|FindingId)\s*=\s*"([^"]+)"'),
    re.compile(r'\bMake\(\s*"([^"]+)"'),
    re.compile(r'\bGetUrl\(\s*"([^"]+)"'),
    re.compile(r'\[\s*"((?:PrRisk|PrHygiene)-[A-Za-z]+)"\s*\]\s*='),
)
RULE_LIKE = re.compile(r"[A-Z][A-Za-z]+(?:-[A-Z][A-Za-z]+)*")
CONSTS = re.compile(r'\bconst\s+string\s+(\w+)\s*=\s*"([^"]+)"')
INTERPOLATED_ID = re.compile(r'\bId\s*=\s*\$"((?:\{\w+\})?[^"{]*)')


def production_sources():
    return [p for p in SRC.rglob("*.cs") if "ReviewHost.Tests" not in p.parts and "obj" not in p.parts and "bin" not in p.parts]


def emitted_literals():
    found = set()
    for path in production_sources():
        text = path.read_text(encoding="utf-8")
        for pattern in LITERAL_PATTERNS:
            found.update(v for v in pattern.findall(text) if RULE_LIKE.fullmatch(v))
    return found


def interpolated_prefixes():
    consts = {}
    texts = [p.read_text(encoding="utf-8") for p in production_sources()]
    for text in texts:
        consts.update(CONSTS.findall(text))
    prefixes = set()
    for text in texts:
        for raw in INTERPOLATED_ID.findall(text):
            prefixes.add(re.sub(r"\{(\w+)\}", lambda m: consts.get(m.group(1), m.group(0)), raw))
    return prefixes


class RuleCoverageTests(unittest.TestCase):
    def test_the_scan_finds_the_built_in_rules(self):
        literals = emitted_literals()
        for expected in ("SecretScan", "ArchitectureBoundary", "TestExpectation", "PrRisk", "PrRisk-FunctionComplexity",
                         "PrRisk-RiskScore", "PrHygiene-Title", "PrHygiene-NoWorkItem", "EIP-Config", "PluginFailure"):
            self.assertIn(expected, literals)
        self.assertGreater(len(literals), 35)

    def test_every_emitted_rule_and_finding_id_has_a_curated_entry(self):
        missing = sorted(emitted_literals() - set(CATALOGUE["rules"]))
        self.assertEqual(missing, [], "add an entry to .github/scripts/eip-rule-explanations.json")

    def test_every_interpolated_finding_id_is_covered_by_a_rule_or_a_family(self):
        covered = {key + "-" for key in CATALOGUE["rules"]} | {f["idPrefix"] for f in CATALOGUE["families"] if f.get("idPrefix")}
        prefixes = interpolated_prefixes()
        self.assertIn("SecretScan-", prefixes)
        self.assertIn("PluginFailure-", prefixes)
        for prefix in prefixes:
            self.assertTrue(any(prefix.startswith(c) for c in covered), prefix)

    def test_rule_names_from_policy_scanner_or_ai_fall_back_on_purpose(self):
        families = {f["name"]: f for f in CATALOGUE["families"]}
        self.assertEqual(sorted(families), ["ai", "custom", "ingest"])
        self.assertEqual(families["custom"]["rulePrefix"], "Custom-")
        self.assertEqual(families["ingest"]["idPrefix"], "SarifIngest-")
        self.assertEqual(families["ai"]["idPrefix"], "AICodeReview-")
        self.assertIn("fallback", CATALOGUE)

    def test_common_rules_have_curated_texts(self):
        rules = CATALOGUE["rules"]
        for key in ("SecretScan", "ArchitectureBoundary", "TestExpectation", "TestExpectation-MissingTest"):
            self.assertIn(key, rules)
        self.assertGreaterEqual(len([k for k in rules if k.startswith("PrRisk-")]), 19)
        self.assertGreaterEqual(len([k for k in rules if k.startswith("PrHygiene-")]), 9)

    def test_texts_are_one_short_paragraph(self):
        for key, entry in CATALOGUE["rules"].items():
            for field in ("title", "checks", "fix"):
                self.assertLessEqual(len(entry[field]), 400, f"{key}.{field}")
                self.assertNotRegex(entry[field], r"[@<>\[\]|]", f"{key}.{field}")

    def test_suppress_rules_are_policy_rule_names(self):
        allowed = {"PrRisk", "SecretScan", "ArchitectureBoundary", "TestExpectation", "CrossRepo-BoundaryViolation",
                   "WorkItemLinkage", "PrHygiene-Title", "PrHygiene-Description", "PrHygiene-WorkItem", "PrHygiene-LinkedIssue", "PrHygiene-Scope", "PrHygiene-Docstrings", "Templates", "AI-General"}
        for key, entry in CATALOGUE["rules"].items():
            self.assertTrue(entry["suppress"] is None or entry["suppress"] in allowed, key)
            if key.startswith("PrRisk"):
                self.assertEqual(entry["suppress"], "PrRisk", key)

    def test_every_docs_path_exists_with_its_anchor(self):
        entries = list(CATALOGUE["rules"].values()) + CATALOGUE["families"] + [CATALOGUE["fallback"]]
        paths = {e["doc"] for e in entries} | {"docs/eip-commands.md", "docs/baseline-decisions.md",
                                               "docs/wiki/Policy-cookbook.md#suppressions-with-expiry"}
        for doc in paths:
            path, _, anchor = doc.partition("#")
            self.assertTrue((ROOT / path).is_file(), doc)
            if anchor:
                self.assertIn(anchor, links.anchors(ROOT / path), doc)

    def test_catalogue_validation_refuses_bad_entries(self):
        good = json.loads(cmd.CATALOGUE_PATH.read_text(encoding="utf-8"))
        bad_docs = ("https://evil.example/x.md", "docs/../SECRET.md", "/docs/a.md", "docs/a.md#Bad Anchor", "README.md")
        import tempfile
        with tempfile.TemporaryDirectory() as tmp:
            for doc in bad_docs:
                broken = json.loads(json.dumps(good))
                broken["rules"]["SecretScan"]["doc"] = doc
                path = Path(tmp) / "c.json"
                path.write_text(json.dumps(broken))
                with self.assertRaises(cmd.ConfigError, msg=doc):
                    cmd.load_catalogue(path)
            broken = json.loads(json.dumps(good))
            broken["rules"]["SecretScan"]["checks"] = "two\nlines"
            path = Path(tmp) / "c.json"
            path.write_text(json.dumps(broken))
            with self.assertRaises(cmd.ConfigError):
                cmd.load_catalogue(path)


if __name__ == "__main__":
    unittest.main()
