#!/usr/bin/env bash
# Drift test: resolve-policy.sh (used by action.yml) and the "Resolve repository policy" step of
# .github/workflows/eip-pr-review.yml implement the same decisions. The step's script is extracted from the workflow with
# a YAML parser, so the workflow keeps its own inline copy (a pinned eip-ref can predate resolve-policy.sh). Both run
# against the same synthetic repositories for every combination of policy on the base commit, policy on the head commit,
# advisory-only, policy-source and allow-head-policy-gating, and must agree on the exit status, the outputs, the policy copy and the notices.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
python3 -I - "${here}/../resolve-policy.sh" "${here}/../../workflows/eip-pr-review.yml" <<'PY'
import itertools, os, subprocess, sys, tempfile, yaml

resolve_script, workflow = sys.argv[1], sys.argv[2]
doc = yaml.safe_load(open(workflow))
steps = [s for s in doc["jobs"]["review"]["steps"] if s.get("id") == "policy"]
if len(steps) != 1 or "run" not in steps[0]:
    print("FAIL - the workflow has no single step with id 'policy'"); sys.exit(1)
inline = steps[0]["run"]
policy_path = ".github/eip/policy.yml"
failures = []

def git(cwd, *args):
    return subprocess.run(["git", *args], cwd=cwd, check=True, capture_output=True, text=True).stdout.strip()

repos = {}

def make_repo(root, on_base, on_head):
    if (on_base, on_head) in repos:
        return repos[(on_base, on_head)]
    repo = os.path.join(root, f"repo-{int(on_base)}{int(on_head)}")
    os.makedirs(repo)
    git(repo, "init", "-q", "."); git(repo, "config", "user.email", "t@example.com"); git(repo, "config", "user.name", "t")
    os.makedirs(os.path.join(repo, ".github/eip"))
    target = os.path.join(repo, policy_path)
    open(os.path.join(repo, "readme"), "w").write("x\n")
    if on_base:
        open(target, "w").write("gate: base\n")
    git(repo, "add", "-A"); git(repo, "commit", "-qm", "base")
    base = git(repo, "rev-parse", "HEAD")
    if on_head:
        open(target, "w").write("gate: head\n")
    elif on_base:
        os.remove(target)
    open(os.path.join(repo, "readme"), "w").write("y\n")
    git(repo, "add", "-A"); git(repo, "commit", "-qm", "head")
    repos[(on_base, on_head)] = (repo, base, git(repo, "rev-parse", "HEAD"))
    return repos[(on_base, on_head)]

def normalise(result, out_file, gh_output, root):
    outputs = sorted(l.replace(out_file, "<OUT>") for l in open(gh_output).read().splitlines() if l)
    copy = open(out_file).read() if os.path.exists(out_file) else None
    lines = (result.stdout + result.stderr).splitlines()
    notices = sorted(l.split("::", 2)[1] for l in lines if l.startswith("::notice"))
    errors = sum(1 for l in lines if l.startswith("::error"))
    return {"rc": result.returncode, "outputs": outputs, "copy": copy, "notices": notices, "errors": errors}

with tempfile.TemporaryDirectory() as root:
    cases = 0
    for on_base, on_head, advisory, source, allow in itertools.product((True, False), (True, False), ("true", "false"), ("base", "head"), ("true", "false")):
        repo, base, head = make_repo(root, on_base, on_head)
        label = f"base={'yes' if on_base else 'no'} head={'yes' if on_head else 'no'} advisory={advisory} source={source} allow-head-gating={allow}"
        results = {}
        for name in ("resolve-policy.sh", "workflow step"):
            out_file = os.path.join(root, "out.yml")
            gh_output = os.path.join(root, "gh-output")
            for f in (out_file, gh_output):
                if os.path.exists(f):
                    os.remove(f)
            open(gh_output, "w").close()
            changed = git(repo, "diff", "--name-only", base, head)
            open(os.path.join(repo, ".eip_changed_files.txt"), "w").write(changed + "\n")
            env = {"PATH": os.environ["PATH"], "HOME": root, "POLICY_SOURCE": source, "POLICY_PATH": policy_path,
                   "ADVISORY_ONLY": advisory, "ALLOW_HEAD_POLICY_GATING": allow, "BASE_SHA": base, "OUT_FILE": out_file, "GITHUB_OUTPUT": gh_output}
            if name == "resolve-policy.sh":
                env["HEAD_SHA"] = head
                cmd = ["bash", resolve_script]
            else:
                cmd = ["bash", "-c", inline]
            done = subprocess.run(cmd, cwd=repo, env=env, capture_output=True, text=True)
            results[name] = normalise(done, out_file, gh_output, root)
        cases += 1
        if results["resolve-policy.sh"] != results["workflow step"]:
            failures.append(f"{label}\n  resolve-policy.sh: {results['resolve-policy.sh']}\n  workflow step:     {results['workflow step']}")
        else:
            print(f"ok   - {label}: exit {results['workflow step']['rc']}, {', '.join(results['workflow step']['outputs']) or 'no outputs'}")
if failures:
    print("\n".join("FAIL - " + f for f in failures)); sys.exit(1)
print(f"all {cases} cases agree")
PY
