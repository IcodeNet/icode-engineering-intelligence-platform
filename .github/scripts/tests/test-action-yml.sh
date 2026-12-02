#!/usr/bin/env bash
# Structure test for action.yml: it parses, every third-party step is pinned to a full commit SHA, no `run:` body
# interpolates an expression (values reach scripts through env), every run step names a shell, and the inputs and
# outputs the documentation lists exist.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
python3 -I - "${here}/../../../action.yml" <<'PY'
import re, sys, yaml
doc = yaml.safe_load(open(sys.argv[1]))
errors = []
assert doc["runs"]["using"] == "composite"
for name in ("eip-version", "eip-ref", "eip-repo-token", "policy-path", "policy-source", "advisory-only",
             "artifact-prefix", "upload-artifacts", "build-comment", "ingest-dir", "baseline-path"):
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
if errors:
    print("\n".join("FAIL - " + e for e in errors)); sys.exit(1)
print("ok   - action.yml structure")
PY
