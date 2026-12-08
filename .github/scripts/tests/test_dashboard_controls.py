"""Tests for the controls issue of the EIP dashboard, rendering and tamper check (step 4, part 1, of
docs/design/eip-dashboard-issue.md): .github/scripts/eip_dashboard_controls.py. The fixed control list and when each
box shows, the config choices from the default-branch policy and its allow-lists, locked keys, the policy source, the
secrets shown as present or missing only, the tamper check (relabelled control, forged line, a choice not in the
rendered list, forged lines behind CRLF, a lone carriage return, NEL, U+2028 and U+2029), the sender check (a bot, an
app and a reader), the tick transitions and the change detection. Synthetic names only (acme-co/acme-orders-web)."""
import copy
import importlib.util
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("eip_dashboard_controls", HERE.parent / "eip_dashboard_controls.py")
ctl = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(ctl)

FACTS = {
    "repository": "acme-co/acme-orders-web", "serverUrl": "https://github.com", "statusIssue": 12,
    "eipDocs": {"repository": "acme-co/eip", "ref": "e" * 40},
    "actions": {"reviewDispatch": True, "publishBaseline": True, "appToken": True,
                "latestRelease": "1.9.0", "pinnedRelease": "1.8.0"},
    "policy": {"readable": True, "path": ".github/eip/policy.yml", "source": "base", "advisoryOnlyInput": True,
               "locked": [],
               "ai": {"enabled": True, "provider": "anthropic", "model": "acme-model-small",
                      "allowedProviders": ["anthropic"], "allowedModels": ["acme-model-small", "acme-model-large",
                                                                                     "acme-*"],
                      "maxCostPerRun": 0.25, "costBudgetPerRun": 0.10, "ratesSet": True, "costCurrency": "USD"},
               "gate": {"advisoryOnly": True, "newFindingsOnly": False},
               "dashboard": {"details": True}},
    "secrets": [{"name": "ANTHROPIC_API_KEY", "present": True}, {"name": "OPENAI_API_KEY", "present": False}]}


MISSING = object()


def facts(**changes):
    """Clean facts with changes; a value of MISSING removes the key, as when no policy layer sets it."""
    raw = copy.deepcopy(FACTS)
    for path, value in changes.items():
        node = raw
        keys = path.split("__")
        for key in keys[:-1]:
            node = node[key]
        if value is MISSING:
            node.pop(keys[-1], None)
        else:
            node[keys[-1]] = value
    return ctl.clean_facts(raw)


def ids(clean):
    return [cid for cid, _ in ctl.controls(clean)]


def tick(body, cid):
    """The body with the box of cid ticked, as GitHub writes it when a person ticks it."""
    out = []
    for line in body.split("\n"):
        if line.endswith("<!-- eip-control:%s -->" % cid):
            line = "- [x] " + line[6:]
        out.append(line)
    return "\n".join(out)


class ControlListTests(unittest.TestCase):
    def test_full_list_in_fixed_order(self):
        self.assertEqual(ids(facts()), [
            "rerun-health", "refresh-baseline", "upgrade", "ai-enabled=off", "ai-model=acme-model-large", "ai-max-cost=0.10", "ai-max-cost=0.50", "ai-max-cost=1.00",
            "gate-advisory=off", "gate-new-findings-only=on", "dashboard-details=off"])

    def test_every_id_is_on_the_fixed_list(self):
        for cid in ids(facts()):
            base = cid.split("=")[0]
            self.assertTrue(base in ctl.ACTION_IDS or base in ctl.CONFIG_KEYS, cid)
            self.assertNotIn("approve", cid)  # a release approval is never a box

    def test_refresh_baseline_needs_dispatch_and_publish(self):
        self.assertNotIn("refresh-baseline", ids(facts(actions__reviewDispatch=False)))
        self.assertNotIn("refresh-baseline", ids(facts(actions__publishBaseline=False)))

    def test_upgrade_needs_app_token_and_newer_release(self):
        self.assertNotIn("upgrade", ids(facts(actions__appToken=False)))
        self.assertNotIn("upgrade", ids(facts(actions__pinnedRelease="1.9.0")))
        self.assertNotIn("upgrade", ids(facts(actions__latestRelease="1.9.0; rm -rf")))
        self.assertNotIn("upgrade", ids(facts(actions__appToken="true")))  # only the boolean true counts

    def test_patterns_and_unlisted_providers_are_not_offered(self):
        clean = facts(policy__ai__allowedProviders=["anthropic", "acme-llm", "openai"], policy__ai__model=MISSING,
                      policy__ai__allowedModels=["*", "gpt-4o*", "acme-model-small", "bad name", "x--y", "a" * 65])
        offered = ids(clean)
        self.assertIn("ai-provider=openai", offered)
        self.assertNotIn("ai-provider=acme-llm", offered)  # not a provider EIP knows
        self.assertFalse([c for c in offered if c.startswith("ai-model=")])

    def test_no_model_list_offers_no_model(self):
        clean = facts(policy__ai__allowedModels=None)
        self.assertFalse([c for c in ids(clean) if c.startswith("ai-model=")])
        self.assertIn("no model restriction", ctl.render_body(clean))

    def test_cost_presets_need_the_rates(self):
        self.assertFalse([c for c in ids(facts(policy__ai__ratesSet=False)) if c.startswith("ai-max-cost=")])
        self.assertFalse([c for c in ids(facts(policy__ai__costCurrency="dollars")) if c.startswith("ai-max-cost=")])
        self.assertFalse([c for c in ids(facts(policy__ai__costCurrency=None)) if c.startswith("ai-max-cost=")])

    def test_currency_defaults_to_usd_and_is_read_in_upper_case(self):
        self.assertEqual(facts(policy__ai__costCurrency=MISSING)["policy"]["ai"]["costCurrency"], "USD")
        self.assertEqual(facts(policy__ai__costCurrency=" eur ")["policy"]["ai"]["costCurrency"], "EUR")
        self.assertEqual(facts(policy__ai__costCurrency="  ")["policy"]["ai"]["costCurrency"], "USD")
        self.assertIn("ai-max-cost=0.10", ids(facts(policy__ai__costCurrency=MISSING)))

    def test_locks_cover_sections_in_any_letter_case(self):
        ai_off = facts(policy__locked=["ai"])
        self.assertFalse([c for c in ids(ai_off) if c.startswith("ai-")])
        self.assertIn("AI model: `acme-model-small`. Locked by the organisation policy", ctl.render_body(ai_off))
        gate_off = facts(policy__locked=["gate"])
        self.assertFalse([c for c in ids(gate_off) if c.startswith("gate-")])
        self.assertIn("ai-enabled=off", ids(gate_off))
        mixed = facts(policy__locked=["AI.Enabled"])
        self.assertNotIn("ai-enabled=off", ids(mixed))
        self.assertIn("ai-model=acme-model-large", ids(mixed))
        self.assertIn("ai-enabled=off", ids(facts(policy__locked=["ai.enabled.extra", "ai.enab"])))
        self.assertTrue(ctl._is_locked("ai.model", ["AI"]))
        self.assertFalse(ctl._is_locked("ai", ["ai.model"]))

    def test_locked_keys_are_shown_not_offered(self):
        clean = facts(policy__locked=["ai.enabled", "gate.advisoryOnly"])
        self.assertNotIn("ai-enabled=off", ids(clean))
        self.assertNotIn("gate-advisory=off", ids(clean))
        self.assertIn("AI review (advisory findings from an AI model): on. Locked by the organisation policy",
                      ctl.render_body(clean))

    def test_head_policy_source_offers_no_setting(self):
        for source in ("head", "head-fallback", "anything"):
            clean = facts(policy__source=source)
            self.assertEqual(ids(clean), ["rerun-health", "refresh-baseline", "upgrade"])
            self.assertIn("No setting is offered", ctl.render_body(clean))

    def test_unreadable_policy_offers_no_setting(self):
        for change in ({"policy__readable": False}, {"policy__path": "../policy.yml"}, {"policy__path": None}):
            self.assertFalse([c for c in ids(facts(**change)) if "=" in c])

    def test_unreadable_value_offers_no_box(self):
        clean = facts(policy__gate__newFindingsOnly="yes", policy__gate__advisoryOnly=1)
        self.assertFalse([c for c in ids(clean) if c.startswith("gate-")])
        self.assertIn("(`gate.newFindingsOnly`): unknown (the value could not be read)", ctl.render_body(clean))
        self.assertFalse([c for c in ids(facts(policy__dashboard="on")) if c.startswith("dashboard-")])

    def test_missing_keys_take_the_host_defaults(self):
        clean = facts(policy__gate=MISSING, policy__dashboard={}, policy__ai__enabled=MISSING)
        self.assertEqual(clean["policy"]["gate"], {"advisoryOnly": True, "newFindingsOnly": False})
        self.assertTrue(clean["policy"]["dashboard"]["details"])
        self.assertFalse(clean["policy"]["ai"]["enabled"])
        offered = ids(clean)
        for cid in ("gate-advisory=off", "gate-new-findings-only=on", "dashboard-details=off", "ai-enabled=on"):
            self.assertIn(cid, offered)
        for cid in ("gate-advisory=on", "gate-new-findings-only=off", "dashboard-details=on", "ai-enabled=off"):
            self.assertNotIn(cid, offered)  # never a box that changes nothing
        body = ctl.render_body(clean)
        self.assertIn("(`gate.advisoryOnly`): on (the default).", body)
        self.assertIn("(`gate.newFindingsOnly`): off (the default).", body)
        self.assertIn("(`dashboard.details`): on (the default).", body)
        self.assertIn("AI model): off (the default).", body)
        self.assertNotIn("(the default)", ctl.render_body(facts()))

    def test_ai_section_that_is_not_a_mapping_offers_no_ai_box(self):
        clean = facts(policy__ai="oops")
        self.assertIsNone(clean["policy"]["ai"]["enabled"])
        self.assertFalse([c for c in ids(clean) if c.startswith("ai-")])
        self.assertIn("AI model): unknown (the value could not be read).", ctl.render_body(clean))
        self.assertIn("gate-advisory=off", ids(clean))

    def test_input_budget_default_and_zero(self):
        missing = ctl.render_body(facts(policy__ai__costBudgetPerRun=MISSING))
        self.assertIn("estimated cost stays under this amount: 0.10 USD (the default).", missing)
        zero = ctl.render_body(facts(policy__ai__costBudgetPerRun=0))
        self.assertIn("0.00 USD (the change sent is cut to its first 500 characters)", zero)
        self.assertNotIn("this amount: 0.00 USD (no AI call is made)", zero)
        self.assertIn("this amount: unknown (the value could not be read)",
                      ctl.render_body(facts(policy__ai__costBudgetPerRun="ten cents")))
        # a quoted number counts as that number
        self.assertIn("this amount: 0.10 USD.", ctl.render_body(facts(policy__ai__costBudgetPerRun="0.10")))

    def test_one_box_per_on_off_setting(self):
        for key in ("ai-enabled", "gate-advisory", "gate-new-findings-only", "dashboard-details"):
            self.assertEqual(len([c for c in ids(facts()) if c.startswith(key + "=")]), 1, key)

    def test_wildcard_entries_are_dropped_when_cleaned(self):
        clean = facts(policy__ai__allowedModels=["*", "gpt-4o*", "acme-model-large"])
        self.assertEqual(clean["policy"]["ai"]["allowedModels"], ["acme-model-large"])

    def test_names_compare_in_any_letter_case(self):
        clean = facts(policy__ai__allowedModels=["ACME-Model-Small", "acme-model-small", "Acme-Model-Large",
                                                 "acme-model-large"],
                      policy__ai__allowedProviders=["Anthropic"], policy__ai__provider="ANTHROPIC")
        self.assertEqual(clean["policy"]["ai"]["allowedModels"], ["ACME-Model-Small", "Acme-Model-Large"])
        self.assertEqual([c for c in ids(clean) if c.startswith("ai-model=")], ["ai-model=Acme-Model-Large"])
        providers = facts(policy__ai__allowedProviders=["Anthropic", "OpenAI", "openai"], policy__ai__provider="ANTHROPIC",
                          policy__ai__model=MISSING)
        self.assertEqual(providers["policy"]["ai"]["allowedProviders"], ["anthropic", "openai"])
        self.assertEqual([c for c in ids(providers) if c.startswith("ai-provider=")], ["ai-provider=openai"])

    def test_provider_and_model_are_offered_only_when_the_pair_can_be_checked(self):
        # a named model: EIP cannot tell whether it works with another provider, so no provider box
        both = facts(policy__ai__allowedProviders=["anthropic", "openai"])
        self.assertFalse([c for c in ids(both) if c.startswith(("ai-provider=", "ai-model="))])
        body = ctl.render_body(both)
        self.assertIn("No provider is offered: the policy names an AI model (`ai.model`)", body)
        self.assertIn("(provider-model-unchecked)", body)
        self.assertIn("No model is offered: models are offered only when the policy sets the provider", body)
        # no model named: the provider boxes are offered, but an endpoint for the current provider stops them
        free = facts(policy__ai__allowedProviders=["anthropic", "openai"], policy__ai__model=MISSING)
        self.assertIn("ai-provider=openai", ids(free))
        endpoint = facts(policy__ai__allowedProviders=["anthropic", "openai"], policy__ai__model=MISSING,
                         policy__ai__baseUrlSet=True)
        self.assertNotIn("ai-provider=openai", ids(endpoint))
        self.assertIn("(provider-endpoint-unchecked)", ctl.render_body(endpoint))
        # one allowed provider that is the current one: models are offered
        self.assertIn("ai-model=acme-model-large", ids(facts()))
        self.assertNotIn("ai-model=acme-model-large", ids(facts(policy__ai__provider=MISSING)))
        self.assertNotIn("ai-model=acme-model-large", ids(facts(policy__ai__allowedProviders=MISSING)))
        # Azure OpenAI with the deployment secret: the secret decides the model, so a model box would change nothing
        azure = facts(policy__ai__provider="azure-openai", policy__ai__allowedProviders=["azure-openai"],
                      policy__deploymentSecret=True)
        self.assertNotIn("ai-model=acme-model-large", ids(azure))
        self.assertIn("(model-deployment-secret)", ctl.render_body(azure))
        self.assertIn("ai-model=acme-model-large", ids(facts(policy__ai__provider="azure-openai",
                                                            policy__ai__allowedProviders=["azure-openai"])))
        self.assertIs(facts(policy__deploymentSecret="yes")["policy"]["deploymentSecret"], False)

    def test_providers_that_need_a_model_are_not_offered_without_one(self):
        # without ai.model reviews use gpt-4o, which anthropic, ollama and openai-compatible refuse
        clean = facts(policy__ai__provider="openai", policy__ai__model=MISSING,
                      policy__ai__allowedProviders=["openai", "anthropic", "ollama", "openai-compatible", "azure-openai"])
        self.assertEqual([c for c in ids(clean) if c.startswith("ai-provider=")], ["ai-provider=azure-openai"])
        body = ctl.render_body(clean)
        self.assertIn("- Not offered: `anthropic`, `ollama`, `openai-compatible`, because the policy names no AI model, so "
                      "reviews would use `gpt-4o`, the policy reader's default", body)
        self.assertIn("(provider-needs-model)", body)
        self.assertIn("`anthropic` and `ollama` refuse to run without `ai.model`, and `openai-compatible` also needs an "
                      "endpoint (`ai.baseUrl`) and a model its gateway serves", body)
        self.assertEqual(ctl.pairing_problem(clean, "ai-provider", "anthropic"), "provider-needs-model")
        self.assertIsNone(ctl.pairing_problem(clean, "ai-provider", "azure-openai"))

    def test_a_quoted_cost_counts_as_that_amount(self):
        clean = facts(policy__ai__maxCostPerRun="0.10")
        self.assertEqual(clean["policy"]["ai"]["maxCostPerRun"], 0.10)
        self.assertNotIn("ai-max-cost=0.10", ids(clean))  # never a box that writes the same amount again
        self.assertIn("ai-max-cost=0.25", ids(clean))
        self.assertIsNone(facts(policy__ai__maxCostPerRun="0.10 USD")["policy"]["ai"]["maxCostPerRun"])

    def test_gating_box_names_the_threshold_and_the_input(self):
        text = dict(ctl.controls(facts()))["gate-advisory=off"]
        self.assertIn("[`gate.failThreshold`](https://github.com/acme-co/eip/blob/%s/docs/wiki/Adoption-2-Enforce.md"
                      "#how-the-gate-works)" % ("e" * 40), text)
        self.assertIn("(only once the review caller's `advisory-only` input is false)", text)
        plain = dict(ctl.controls(facts(policy__advisoryOnlyInput=False, eipDocs=None)))["gate-advisory=off"]
        self.assertNotIn("advisory-only", plain)
        self.assertIn("`gate.failThreshold`", plain)
        self.assertNotIn("](", plain)


class BodyTests(unittest.TestCase):
    def test_body_shape(self):
        body = ctl.render_body(facts())
        lines = body.split("\n")
        self.assertEqual(lines[0], ctl.MARKER)
        self.assertIn("[EIP dashboard status issue](https://github.com/acme-co/acme-orders-web/issues/12)", body)
        self.assertIn("[Review deployments](https://docs.github.com/", body)
        self.assertEqual(lines[2], "**No workflow acts on these boxes yet; ticking one does nothing.**")
        self.assertIn("EIP (Engineering Intelligence Platform)", lines[4])
        self.assertNotIn("Tick a box to start one action.", body)

        self.assertEqual(body.count(ctl.BLOCK_START), 1)
        self.assertNotIn("- [x]", body)
        block, outside = ctl.parse_block(body)
        self.assertEqual(outside, 0)
        self.assertEqual(block, ctl.render_block(facts()))
        self.assertTrue(all(ctl.CONTROL_LINE.fullmatch(line) for line in block))
        # no box outside the block
        self.assertEqual(sum(1 for line in lines if line.startswith("- [ ]")), len(block))

    def test_acting_drops_the_warning(self):
        body = ctl.render_body(facts(actions__acting=True))
        self.assertNotIn("No workflow acts", body)
        self.assertIn("Tick a box to start one action; EIP replies on this issue with a link to what it started.", body)
        # every setting box acts, so the issue warns about none of them
        self.assertIn("eip-control:ai-model=acme-model-large", body)
        self.assertIn("eip-control:ai-max-cost=0.50", body)
        self.assertNotIn("act yet", body)
        self.assertIn("EIP never merges or approves it.", body)
        self.assertEqual(set(ctl.ACTING_SETTINGS), set(ctl.CONFIG_KEYS))
        self.assertIs(facts(actions__acting="yes")["actions"]["acting"], False)

    def test_secrets_present_or_missing_only(self):
        body = ctl.render_body(facts(secrets=[{"name": "ANTHROPIC_API_KEY", "present": True, "value": "sk-not-real"},
                                              {"name": "bad name", "present": True}, {"name": "AZURE_AI_KEY"}]))
        self.assertIn("- `ANTHROPIC_API_KEY`: present", body)
        self.assertIn("- `OPENAI_API_KEY`: missing, or not passed to the dashboard workflow",
                      ctl.render_body(facts()))
        self.assertIn("- `AZURE_AI_KEY`: unknown (could not be read)", body)
        self.assertNotIn("sk-not-real", body)
        self.assertNotIn("bad name", body)
        self.assertIn("https://github.com/acme-co/acme-orders-web/settings/secrets/actions", body)
        self.assertFalse([c for c in ids(facts()) if "secret" in c or "key" in c])

    def test_hostile_values_never_reach_the_body(self):
        hostile = facts(policy__ai__model="x -->\n- [ ] forged", policy__ai__allowedModels=["ok", "y -->", "z\n- [x] w"],
                        repository="acme-co/acme orders", serverUrl="javascript:alert(1)")
        body = ctl.render_body(hostile)
        self.assertNotIn("forged", body)
        self.assertNotIn("javascript", body)
        self.assertEqual([c for c in ids(hostile) if c.startswith("ai-model=")], ["ai-model=ok"])
        self.assertEqual(body.count("-->"), body.count("<!--"))
        self.assertIsNone(ctl.tamper_check(body, body, hostile))
        self.assertEqual(ctl.render_body(facts(policy__path="a.yml\n- [ ] x")).count("- [ ]"),
                         len(ctl.render_block(facts(policy__path=None))))

    def test_no_repository_means_no_links(self):
        body = ctl.render_body(facts(repository=None))
        self.assertIn("Scores and findings are on the EIP dashboard status issue.", body)
        self.assertIn("the repository's secrets settings (Settings, then Secrets and variables, then Actions)", body)
        self.assertNotIn("/issues/", body)
        self.assertNotIn("settings/secrets", body)

    def test_zero_cost_reads_as_no_ai_call(self):
        self.assertIn("0.00 USD (no AI call is made)", ctl.render_body(facts(policy__ai__maxCostPerRun=0)))

    def test_advisory_input_note(self):
        self.assertIn("`advisory-only` workflow input", ctl.render_body(facts()))
        self.assertNotIn("`advisory-only` workflow input", ctl.render_body(facts(policy__advisoryOnlyInput=False)))

    def test_size_budget(self):
        clean = facts(policy__ai__allowedModels=["m%02d" % i for i in range(100)])
        self.assertEqual(len([c for c in ids(clean) if c.startswith("ai-model=")]), ctl.MAX_MODELS)
        self.assertLess(len(ctl.render_body(clean).encode("utf-8")), ctl.MAX_BYTES)


PR_TEMPLATE = ".github/pull_request_template.md"


def templates(state, version="v1.9.0", *files):
    return {"version": version, "state": state, "files": [
        {"path": path, "source": source, "status": status, "reason": None} for path, source, status in files]}


class TemplatesBoxTests(unittest.TestCase):
    """The box "Write the PR template and issue forms" (templates-sync): offered only on drift and only with eip-version."""

    def test_offered_on_drift_and_missing_only(self):
        for state in ("drifted", "missing"):
            clean = facts(templates=templates(state, "v1.9.0", (PR_TEMPLATE, "policy", "Drifted")))
            self.assertIn("templates-sync", ids(clean), state)
        for state in ("in-sync", "unknown", "not-used", "none"):
            self.assertNotIn("templates-sync", ids(facts(templates=templates(state))), state)

    def test_not_offered_without_eip_version(self):
        for version in (None, "1.9.0", "v1.9", "${{ inputs.v }}", "v1.9.0; rm"):
            clean = facts(templates=templates("drifted", version))
            self.assertNotIn("templates-sync", ids(clean), version)
        self.assertNotIn("templates-sync", ids(facts()))  # no templates facts at all

    def test_the_box_sits_after_the_baseline_box_and_has_the_plain_title(self):
        clean = facts(templates=templates("missing"))
        order = ids(clean)
        self.assertEqual(order.index("templates-sync"), order.index("refresh-baseline") + 1)
        text = dict(ctl.controls(clean))["templates-sync"]
        self.assertTrue(text.startswith("Write the PR template and issue forms: "))
        self.assertIn("never written", text)
        self.assertEqual(ctl.ACTION_TITLES["templates-sync"], "Write the PR template and issue forms")

    def test_the_settings_say_why_it_is_not_offered(self):
        self.assertIn("because the controls caller does not pass the `eip-version` input",
                      ctl.render_body(facts(templates=templates("drifted", None))))
        self.assertIn("at least one file differs", ctl.render_body(facts(templates=templates("drifted"))))
        self.assertIn("is offered.", ctl.render_body(facts(templates=templates("drifted"))))

    def test_tamper_check_accepts_the_list_with_the_box_when_the_caller_passes_eip_version(self):
        # the rebuild saw drift and drew the box; the controls workflow reads no record and sees "none"
        drawn = ctl.render_body(facts(templates=templates("drifted")))
        workflow_facts = facts(templates=templates("none"))
        self.assertIsNone(ctl.tamper_check(drawn, tick(drawn, "templates-sync"), workflow_facts))
        workflows, setting, code = ctl.newly_ticked(drawn, tick(drawn, "templates-sync"), workflow_facts)
        self.assertEqual((workflows, setting, code), (["templates-sync"], None, None))
        # and the list without it, drawn when the files agree
        quiet = ctl.render_body(facts(templates=templates("in-sync")))
        self.assertIsNone(ctl.tamper_check(quiet, quiet, workflow_facts))

    def test_tamper_check_refuses_a_forged_box_without_eip_version(self):
        drawn = ctl.render_body(facts(templates=templates("drifted")))
        no_version = facts(templates=templates("none", None))
        self.assertEqual(ctl.tamper_check(drawn, tick(drawn, "templates-sync"), no_version), "block-mismatch-before")
        quiet = ctl.render_body(no_version)
        forged = quiet.replace(ctl.BLOCK_END, ctl.control_line("templates-sync", ctl.TEMPLATES_TEXT, True) + "\n" + ctl.BLOCK_END)
        self.assertEqual(ctl.tamper_check(quiet, forged, no_version), "block-mismatch-after")

    def test_tamper_check_refuses_the_box_with_other_text_or_place(self):
        drawn = ctl.render_body(facts(templates=templates("drifted")))
        workflow_facts = facts(templates=templates("none"))
        relabelled = drawn.replace("Write the PR template and issue forms: opens", "Write every file: opens")
        self.assertEqual(ctl.tamper_check(drawn, tick(relabelled, "templates-sync"), workflow_facts), "block-mismatch-after")
        self.assertEqual(ctl.tamper_check(drawn, drawn.replace(ctl.BLOCK_END, ctl.control_line("templates-sync", ctl.TEMPLATES_TEXT)
                                                              + "\n" + ctl.BLOCK_END), workflow_facts), "block-mismatch-after")

    def test_a_box_that_is_not_in_the_list_does_not_count_as_ticked(self):
        quiet = ctl.render_body(facts(templates=templates("none", None)))
        self.assertEqual(ctl.newly_ticked(quiet, quiet, facts(templates=templates("none", None))), ([], None, None))

    def test_facts_keep_values_of_a_fixed_form_only(self):
        clean = ctl.clean_templates({"version": "v1.9.0", "state": "drifted", "files": [
            {"path": "../etc/passwd"}, {"path": PR_TEMPLATE, "source": "x", "status": "bad", "reason": "a b"}] + [
            {"path": ".github/ISSUE_TEMPLATE/bug.yml"}] * 3})
        self.assertEqual(clean, {"version": "v1.9.0", "state": "drifted", "files": [
            {"path": PR_TEMPLATE, "source": "policy", "status": "Unknown", "reason": None},
            {"path": ".github/ISSUE_TEMPLATE/bug.yml", "source": "policy", "status": "Unknown", "reason": None}]})
        self.assertEqual(ctl.clean_templates("x"), {"version": None, "state": "none", "files": []})


class TamperTests(unittest.TestCase):
    def setUp(self):
        self.facts = facts()
        self.body = ctl.render_body(self.facts)

    def test_untouched_and_ticked_bodies_pass(self):
        self.assertIsNone(ctl.tamper_check(self.body, self.body, self.facts))
        self.assertIsNone(ctl.tamper_check(self.body, tick(self.body, "rerun-health"), self.facts))
        ticked_upper = self.body.replace("- [ ] Rebuild", "- [X] Rebuild")
        self.assertIsNone(ctl.tamper_check(self.body, ticked_upper, self.facts))

    def test_crlf_body_from_the_browser_passes(self):
        self.assertIsNone(ctl.tamper_check(self.body.replace("\n", "\r\n"),
                                           tick(self.body, "upgrade").replace("\n", "\r\n"), self.facts))

    def test_relabelled_control_is_refused(self):
        relabelled = self.body.replace("Rebuild the dashboard now", "Upgrade EIP now")
        self.assertEqual(ctl.tamper_check(self.body, tick(relabelled, "rerun-health"), self.facts), "block-mismatch-after")
        swapped = self.body.replace("eip-control:rerun-health", "eip-control:upgrade", 1)
        self.assertEqual(ctl.tamper_check(swapped, swapped, self.facts), "block-mismatch-before")

    def test_choice_not_in_the_rendered_list_is_refused(self):
        forged = ctl.control_line("ai-model=acme-model-huge", "Use the AI model `acme-model-huge`.", True)
        after = self.body.replace(ctl.BLOCK_END, forged + "\n" + ctl.BLOCK_END)
        self.assertEqual(ctl.tamper_check(self.body, after, self.facts), "block-mismatch-after")

    def test_box_the_data_does_not_show_is_refused(self):
        clean = facts(actions__appToken=False)
        body = ctl.render_body(clean)
        forged = body.replace(ctl.BLOCK_END, ctl.control_line("upgrade", "Upgrade EIP.", True) + "\n" + ctl.BLOCK_END)
        self.assertEqual(ctl.tamper_check(body, forged, clean), "block-mismatch-after")

    def test_stale_body_is_refused_after_the_data_changes(self):
        newer = facts(actions__latestRelease="1.10.0")
        self.assertEqual(ctl.tamper_check(self.body, tick(self.body, "upgrade"), newer), "block-mismatch-before")

    def test_control_outside_the_block_is_refused(self):
        after = self.body + "\n" + ctl.control_line("upgrade", "Upgrade EIP.", True)
        self.assertEqual(ctl.tamper_check(self.body, after, self.facts), "control-outside-block-after")

    def test_missing_or_repeated_block_is_refused(self):
        self.assertEqual(ctl.tamper_check("", self.body, self.facts), "block-missing-before")
        self.assertEqual(ctl.tamper_check(None, self.body, self.facts), "block-missing-before")
        twice = self.body + "\n" + ctl.BLOCK_START + "\n" + ctl.BLOCK_END
        self.assertEqual(ctl.tamper_check(self.body, twice, self.facts), "block-missing-after")
        inline = self.body.replace("## Current settings", "## Current settings " + ctl.BLOCK_END)
        self.assertEqual(ctl.tamper_check(self.body, inline, self.facts), "block-missing-after")

    def test_forged_line_behind_other_line_separators_is_refused(self):
        forged = ctl.control_line("upgrade", "Upgrade EIP.", True)
        for separator in ("\r", "\x0b", "\x0c", "\x1c", "\x1d", "\x1e", "\x85", " ", " "):
            line = ctl.render_block(self.facts)[0]
            after = self.body.replace(line, line.replace("- [ ]", "- [x]") + separator + forged)
            self.assertEqual(ctl.tamper_check(self.body, after, self.facts), "block-mismatch-after", repr(separator))
            self.assertNotIn("upgrade", [c for c, t in ctl.ticks(after).items() if t], repr(separator))

    def test_forged_line_behind_crlf_is_refused(self):
        forged = ctl.control_line("ai-enabled=on", "Turn AI review on.", True)
        line = ctl.render_block(self.facts)[0]
        after = self.body.replace(line, line + "\r\n" + forged).replace("\n", "\r\n")
        self.assertEqual(ctl.tamper_check(self.body, after, self.facts), "block-mismatch-after")

    def test_split_lines_splits_on_line_feed_only(self):
        self.assertEqual(ctl.split_lines("a\r\nb\rc\x85d e\nf"), ["a", "b\rc\x85d e", "f"])


class TransitionTests(unittest.TestCase):
    def setUp(self):
        self.facts = facts()
        self.body = ctl.render_body(self.facts)

    def test_forged_choice_gives_no_choice(self):
        forged = "- [x] x <!-- eip-control:ai-model=evil -->"
        after = self.body.replace(ctl.BLOCK_END, forged + "\n" + ctl.BLOCK_END)
        self.assertEqual(ctl.newly_ticked(self.body, after, self.facts), ([], None, "block-mismatch-after"))
        self.assertEqual(ctl.newly_ticked(self.body, tick(self.body, "upgrade"), facts(actions__appToken=False)),
                         ([], None, "block-mismatch-before"))

    def test_new_tick_counts(self):
        self.assertEqual(ctl.newly_ticked(self.body, tick(self.body, "rerun-health"), self.facts), (["rerun-health"], None, None))
        self.assertEqual(ctl.newly_ticked(self.body, tick(self.body, "ai-model=acme-model-large"), self.facts),
                         ([], "ai-model=acme-model-large", None))

    def test_box_ticked_before_the_edit_does_nothing(self):
        before = tick(self.body, "rerun-health")
        self.assertEqual(ctl.newly_ticked(before, before, self.facts), ([], None, None))

    def test_repeated_id_never_counts_as_ticked(self):
        line = ctl.control_line("upgrade", "Upgrade EIP.", True)
        after = self.body.replace(ctl.BLOCK_END, line + "\n" + line + "\n" + ctl.BLOCK_END)
        self.assertFalse(ctl.ticks(after)["upgrade"])

    def test_untick_does_nothing(self):
        self.assertEqual(ctl.newly_ticked(tick(self.body, "upgrade"), self.body, self.facts), ([], None, None))

    def test_two_settings_in_one_edit_are_refused(self):
        after = tick(tick(self.body, "ai-enabled=off"), "gate-advisory=off")
        self.assertEqual(ctl.newly_ticked(self.body, after, self.facts), ([], None, "more-than-one-setting"))
        self.assertIn("(more-than-one-setting)", ctl.refusal_reply("more-than-one-setting"))

    def test_two_ticks_in_quick_succession_are_two_edits(self):
        first = tick(self.body, "rerun-health")
        second = tick(first, "ai-enabled=off")
        self.assertEqual(ctl.newly_ticked(self.body, first, self.facts), (["rerun-health"], None, None))
        self.assertEqual(ctl.newly_ticked(first, second, self.facts), ([], "ai-enabled=off", None))

    def test_refusal_reply_names_the_reason(self):
        for code in ("block-missing-after", "control-outside-block-before"):
            self.assertTrue(ctl.refusal_reply(code).startswith("The controls list was edited by hand; the next rebuild "
                                                               "restores it."), code)
            self.assertIn("(%s)" % code, ctl.refusal_reply(code))
        self.assertTrue(ctl.refusal_reply(None).startswith("The controls changed or do not match the current data"))
        self.assertIn("the edit was refused", ctl.refusal_reply(7))
        reply = ctl.refusal_reply("block-mismatch-after")
        self.assertTrue(reply.startswith("The controls changed or do not match the current data; tick again after the "
                                         "refresh."))
        self.assertIn("(block-mismatch-after)", reply)


class SenderAndOwnershipTests(unittest.TestCase):
    def test_sender(self):
        self.assertTrue(ctl.sender_allowed({"type": "User"}, "write"))
        self.assertTrue(ctl.sender_allowed({"type": "User"}, "admin"))
        self.assertFalse(ctl.sender_allowed({"type": "User"}, "read"))  # a reader
        self.assertFalse(ctl.sender_allowed({"type": "User"}, "triage"))
        self.assertFalse(ctl.sender_allowed({"type": "Bot"}, "admin"))  # a bot or an app
        self.assertFalse(ctl.sender_allowed({"type": "Organization"}, "admin"))
        self.assertFalse(ctl.sender_allowed(None, "admin"))

    def test_controls_issue_ownership(self):
        body = ctl.render_body(facts())
        bot = {"login": "github-actions[bot]", "type": "Bot"}
        self.assertTrue(ctl.is_controls_issue({"user": bot, "body": body}))
        self.assertTrue(ctl.is_controls_issue({"user": bot, "body": body.replace("\n", "\r\n")}))
        self.assertFalse(ctl.is_controls_issue({"user": {"login": "acme-dev", "type": "User"}, "body": body}))
        self.assertFalse(ctl.is_controls_issue({"user": {"login": "acme-app[bot]", "type": "Bot"}, "body": body}))
        self.assertFalse(ctl.is_controls_issue({"user": bot, "body": "text\n" + body}))
        self.assertFalse(ctl.is_controls_issue({"user": bot, "body": body, "pull_request": {}}))

    def test_tick_alone_is_not_a_change(self):
        body = ctl.render_body(facts())
        self.assertEqual(ctl.controls_key(body), ctl.controls_key(tick(body, "upgrade")))
        self.assertNotEqual(ctl.controls_key(body), ctl.controls_key(ctl.render_body(facts(actions__latestRelease="1.10.0"))))


if __name__ == "__main__":
    unittest.main()
