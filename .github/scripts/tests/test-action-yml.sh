#!/usr/bin/env bash
# Structure test for action.yml: it parses, every third-party step is pinned to a full commit SHA, no `run:` body
# interpolates an expression (values reach scripts through env), every run step names a shell, and the inputs and
# outputs the documentation lists exist. It also checks that every actions/checkout step of action.yml and of the
# reusable and reporting workflows sets persist-credentials: false (a later step that needs a credential passes it to
# that one command), and that allow-head-policy-gating is declared and documented.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
python3 -I - "${here}/../../../action.yml" "${here}/../../.." <<'PY'
import os, re, sys, yaml
doc = yaml.safe_load(open(sys.argv[1]))
root = sys.argv[2]
errors = []
assert doc["runs"]["using"] == "composite"
for name in ("eip-version", "eip-ref", "eip-repo-token", "policy-path", "policy-source", "advisory-only",
             "artifact-prefix", "upload-artifacts", "build-comment", "ingest-dir", "baseline-path", "allow-head-policy-gating"):
    if name not in doc["inputs"]:
        errors.append(f"missing input {name}")
for name in ("gate-passed", "risk-tier", "active-findings", "policy-source-used", "eip-commit", "output-dir", "findings-path",
             "report-path", "sarif-path", "routing-path", "run-summary-path", "comment-path", "risk-label"):
    if name not in doc["outputs"]:
        errors.append(f"missing output {name}")
for name, spec in doc["inputs"].items():
    if "secret" in name or "key" in name:
        errors.append(f"input {name} looks like a secret")
ids = set()
for step in doc["runs"]["steps"]:
    label = step.get("name", "?")
    if "id" in step:
        ids.add(step["id"])
    if "run" in step:
        if "${{" in step["run"]:
            errors.append(f"{label}: an expression inside run")
        if step.get("shell") != "bash":
            errors.append(f"{label}: run step without shell: bash")
    if "uses" in step and not re.search(r"@[0-9a-f]{40}$", step["uses"]):
        errors.append(f"{label}: uses is not pinned to a full SHA: {step['uses']}")
for out in doc["outputs"].values():
    for ref in re.findall(r"steps\.([a-z]+)\.outputs", out["value"]):
        if ref not in ids:
            errors.append(f"output refers to unknown step {ref}")
if doc["inputs"]["allow-head-policy-gating"].get("default") != "false":
    errors.append("allow-head-policy-gating must default to \"false\"")

# Every checkout leaves no credential on disk.
def checkout_files():
    yield os.path.join(root, "action.yml")
    wf = os.path.join(root, ".github", "workflows")
    for name in ("eip-pr-review.yml", "eip-trend-report.yml", "eip-trend-issue.yml", "eip-ai-eval.yml",
                 "eip-self-test.yml", "eip-record-pr-outcome.yml", "release.yml", "eip-release-dry-run.yml", "ci.yml"):
        yield os.path.join(wf, name)

def all_steps(node):
    if isinstance(node, dict):
        if "uses" in node and isinstance(node["uses"], str):
            yield node
        for value in node.values():
            yield from all_steps(value)
    elif isinstance(node, list):
        for item in node:
            yield from all_steps(item)

checkouts = 0
for path in checkout_files():
    for step in all_steps(yaml.safe_load(open(path))):
        if step["uses"].startswith("actions/checkout@"):
            checkouts += 1
            if (step.get("with") or {}).get("persist-credentials") is not False:
                errors.append(f"{os.path.basename(path)}: checkout '{step.get('name', '?')}' does not set persist-credentials: false")
if checkouts == 0:
    errors.append("no checkout step found; the persist-credentials check is not running")

# The reusable workflow declares the opt-in and the documentation lists it.
review = yaml.safe_load(open(os.path.join(root, ".github", "workflows", "eip-pr-review.yml")))
inputs = review[True]["workflow_call"]["inputs"]
gating = inputs.get("allow-head-policy-gating", {})
if gating.get("type") != "boolean" or gating.get("default") is not False:
    errors.append("workflow input allow-head-policy-gating must be a boolean that defaults to false")
for name in ("test-watch-paths", "test-file-regex", "architecture-scan-prefixes", "architecture-forbidden-text", "secret-regex-overrides"):
    if not inputs[name]["description"].startswith("Deprecated:"):
        errors.append(f"workflow input {name} must describe itself as deprecated")
docs = open(os.path.join(root, "docs", "cross-repo-consumption.md")).read()
if docs.count("allow-head-policy-gating") < 2:
    errors.append("docs/cross-repo-consumption.md must document allow-head-policy-gating for the workflow and the action")
if errors:
    print("\n".join("FAIL - " + e for e in errors)); sys.exit(1)
print("ok   - action.yml and workflow structure")
PY
