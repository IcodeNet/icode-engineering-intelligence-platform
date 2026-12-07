#!/usr/bin/env bash
# Structure test for action.yml: it parses, every third-party step is pinned to a full commit SHA, no `run:` body
# interpolates an expression (values reach scripts through env), every run step names a shell, and the inputs and
# outputs the documentation lists exist. It also checks that every actions/checkout step of action.yml and of the
# reusable and reporting workflows sets persist-credentials: false (a later step that needs a credential passes it to
# that one command; every workflow under .github/workflows is checked), that the tag fetch masks and scopes its
# credential, and that allow-head-policy-gating is declared and documented.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
python3 -I - "${here}/../../../action.yml" "${here}/../../.." <<'PY'
import glob, os, re, sys, yaml
doc = yaml.safe_load(open(sys.argv[1]))
root = sys.argv[2]
errors = []
assert doc["runs"]["using"] == "composite"
for name in ("eip-version", "eip-ref", "eip-repo-token", "policy-path", "policy-source", "advisory-only",
             "artifact-prefix", "upload-artifacts", "build-comment", "ingest-dir", "baseline-path", "allow-head-policy-gating"):
    if name not in doc["inputs"]:
        errors.append(f"missing input {name}")
for name in ("gate-passed", "risk-tier", "active-findings", "policy-source-used", "eip-commit", "output-dir", "findings-path",
             "report-path", "sarif-path", "routing-path", "run-summary-path", "dashboard-record-path", "comment-path", "risk-label", "caller-workflow-changed",
             "merge-risk", "merge-risk-sha"):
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
    for path in sorted(glob.glob(os.path.join(root, ".github", "workflows", "*.yml"))):
        yield path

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

# The eip-version tag fetch masks the credential first, passes it through the environment of the one git command, scopes
# it to the server URL of the run, and no plain tag fetch remains.
wf_text = open(os.path.join(root, ".github", "workflows", "eip-pr-review.yml")).read()
fetches = re.findall(r'git fetch[^\n]*"refs/tags/[^\n]*', wf_text)
if len(fetches) < 2:
    errors.append("expected the eip-version tag fetch in both bootstrap and review-host jobs")
for m in re.finditer(r'git fetch[^\n]*refs/tags/', wf_text):
    prefix = wf_text[max(0, m.start() - 600):m.start()]
    mask = prefix.rfind("::add-mask::${auth}")
    cfg = prefix.rfind("GIT_CONFIG_COUNT=1")
    if mask < 0 or cfg < 0 or mask > cfg or "GIT_CONFIG_VALUE_0=" not in prefix[cfg:]:
        errors.append("a tag fetch runs without a preceding ::add-mask:: and GIT_CONFIG credential")
    if "GIT_CONFIG_KEY_0=\"http.${EIP_SERVER_URL}/.extraheader\"" not in prefix[cfg:]:
        errors.append("the tag fetch credential is not scoped to ${EIP_SERVER_URL}")
if "https://github.com/.extraheader" in wf_text:
    errors.append("the extraheader key hard-codes https://github.com/")
# The shallow-checkout fetch of the base and head commits is authenticated the same way (mask first, scoped to the server URL,
# token through the environment of the one command), does not hide a failure with "|| true", and every plain fetch of those
# commits runs only when the checkout is not shallow.
shallow_texts = {"eip-pr-review.yml": wf_text, "resolve-policy.sh": open(os.path.join(root, ".github", "scripts", "resolve-policy.sh")).read()}
shallow_fetches = 0
for name, text in shallow_texts.items():
    for m in re.finditer(r'git fetch --no-tags --depth=1 origin', text):
        shallow_fetches += 1
        prefix = text[max(0, m.start() - 700):m.start()]
        mask = prefix.rfind("::add-mask::${auth}")
        cfg = prefix.rfind("GIT_CONFIG_COUNT=1")
        if mask < 0 or cfg < 0 or mask > cfg or "GIT_CONFIG_VALUE_0=" not in prefix[cfg:]:
            errors.append(f"{name}: a shallow fetch runs without a preceding ::add-mask:: and GIT_CONFIG credential")
        if "GIT_CONFIG_KEY_0=\"http.${EIP_SERVER_URL" not in prefix[cfg:]:
            errors.append(f"{name}: the shallow fetch credential is not scoped to the server URL")
        line_end = text.find("\n", m.start())
        if "|| true" in text[m.start():line_end]:
            errors.append(f"{name}: a shallow fetch hides its failure with || true")
        if "could not be fetched" not in text[m.start():m.start() + 400]:
            errors.append(f"{name}: a shallow fetch has no explicit error message")
    for m in re.finditer(r'git fetch --no-tags origin "\$\{(?:BASE|base)_(?:SHA|sha)\}"', text):
        prefix = text[max(0, m.start() - 400):m.start()]
        if "is-shallow-repository" not in prefix:
            errors.append(f"{name}: a plain fetch of the base or head commit is not guarded by the shallow check")
if shallow_fetches < 2:
    errors.append("expected the shallow fetch in the workflow and in resolve-policy.sh")
if wf_text.count("EIP_SERVER_URL: ${{ github.server_url }}") != len(fetches) + 1:
    errors.append("each fetch step that sends a token must set EIP_SERVER_URL from github.server_url")
action_text = open(os.path.join(root, "action.yml")).read()
if "EIP_FETCH_TOKEN: ${{ github.token }}" not in action_text or "EIP_SERVER_URL: ${{ github.server_url }}" not in action_text:
    errors.append("action.yml: the policy step must pass EIP_FETCH_TOKEN and EIP_SERVER_URL for the shallow fetch")
if '"${FETCH_DEPTH}" =~ ^[0-9]+$' not in wf_text:
    errors.append("the workflow must validate fetch-depth as a non-negative whole number")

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
