#!/usr/bin/env python3
"""
EIP bootstrap deterministic checks: policy, test expectation, secret scan, architecture.
Reads .eip_changed_files.txt and env (EIP_*, BASE_SHA, HEAD_SHA, GITHUB_RUN_URL).
Writes findings.json, report.md, and step outputs (GITHUB_OUTPUT) when in Actions.
"""
import json
import os
import re
import subprocess
from pathlib import Path


def run(cmd):
    return subprocess.check_output(cmd, text=True)


BASE_POLICY = Path(__file__).resolve().parents[2] / "review-host" / "policy" / "policy.yml"


def load_secret_patterns(policy_path=BASE_POLICY):
    """The (regex, label) pairs of `secretScan.patterns` in the base policy, so the bootstrap scan and the Review Host name the same shapes.

    The file is read line by line (no YAML library is needed on the runner): inside the `secretScan:` section, each `- id: <id>`
    starts a pattern and the next `regex: "<text>"` line is its expression. The label is the pattern id.
    Returns an empty list when the file cannot be read.
    """
    try:
        lines = Path(policy_path).read_text(encoding="utf-8").splitlines()
    except OSError:
        return []
    patterns = []
    in_section = False
    current_id = None
    for line in lines:
        if re.match(r"^\S", line) and not line.startswith("#"):
            in_section = line.startswith("secretScan:")
            current_id = None
            continue
        if not in_section:
            continue
        found = re.match(r"^\s*-\s+id:\s*(\S+)\s*$", line)
        if found:
            current_id = found.group(1)
            continue
        found = re.match(r'^\s+regex:\s*"((?:[^"\\]|\\.)*)"\s*$', line)
        if found and current_id:
            patterns.append((re.sub(r"\\(.)", r"\1", found.group(1)), current_id))
            current_id = None
    return patterns


def main():
    changed_file_list = Path(".eip_changed_files.txt")
    changed_files = []
    if changed_file_list.exists():
        changed_files = [line.strip() for line in changed_file_list.read_text().splitlines() if line.strip()]

    findings = []

    def add_finding(severity, rule, message, file_path="", line=None, suggestion=""):
        nonlocal findings
        findings.append({
            "id": f"bootstrap-{rule.lower().replace('_', '-')}-{len(findings)+1}",
            "severity": severity,
            "rule": rule,
            "message": message,
            "file": file_path,
            "line": line,
            "suggestion": suggestion,
            "confidence": "high" if severity in ("Major", "Blocker") else "medium",
            "category": "bootstrap",
        })

    policy_path = Path(os.environ.get("EIP_POLICY_PATH", ".github/eip/policy.yml"))
    if not policy_path.exists():
        add_finding(
            "Major",
            "POLICY_MISSING",
            f"Policy file not found at '{policy_path}'.",
            str(policy_path),
            suggestion="Add a policy file (or pass a valid policy-path input).",
        )

    test_watch_paths = [
        value.strip()
        for value in os.environ.get("EIP_TEST_WATCH_PATHS", "").split(",")
        if value.strip()
    ]
    test_file_regex = os.environ.get(
        "EIP_TEST_FILE_REGEX",
        r"(\\.test\\.(ts|tsx|js|jsx)$|\\.spec\\.(ts|tsx|js|jsx)$)",
    )
    try:
        re.compile(test_file_regex)
    except re.error:
        add_finding(
            "Minor",
            "TEST_REGEX_CONFIG",
            "Invalid test-file-regex input. Falling back to default test matcher.",
            suggestion="Pass a valid regular expression in test-file-regex.",
        )
        test_file_regex = r"(\\.test\\.(ts|tsx|js|jsx)$|\\.spec\\.(ts|tsx|js|jsx)$)"

    arch_scan_prefixes = [
        value.strip()
        for value in os.environ.get("EIP_ARCHITECTURE_SCAN_PREFIXES", "").split(",")
        if value.strip()
    ]
    arch_forbidden_text = os.environ.get("EIP_ARCHITECTURE_FORBIDDEN_TEXT", "").strip()

    secret_pattern_overrides = []
    secret_regex_overrides_raw = os.environ.get("EIP_SECRET_REGEX_OVERRIDES", "").strip()
    if secret_regex_overrides_raw:
        try:
            parsed = json.loads(secret_regex_overrides_raw)
            if isinstance(parsed, list):
                for item in parsed:
                    if isinstance(item, dict) and item.get("pattern"):
                        secret_pattern_overrides.append(
                            (str(item["pattern"]), str(item.get("label", "Custom secret pattern")))
                        )
        except Exception:
            add_finding(
                "Minor",
                "SECRET_PATTERN_CONFIG",
                "Invalid secret-regex-overrides JSON. Falling back to built-in secret patterns.",
                suggestion="Pass a valid JSON array, for example: [{\"pattern\":\"...\",\"label\":\"...\"}]",
            )

    # PR risk heuristic
    if len(changed_files) > 40:
        add_finding(
            "Minor",
            "PR_RISK_FILES",
            f"PR changes {len(changed_files)} files (> 40).",
            suggestion="Split the PR into smaller slices where possible.",
        )

    # Test expectation (input-driven so it is reusable across repositories).
    watched_src_changed = bool(test_watch_paths) and any(
        any(path.startswith(prefix) for prefix in test_watch_paths) for path in changed_files
    )
    test_changed = any(re.search(test_file_regex, path) for path in changed_files)
    if watched_src_changed and not test_changed:
        add_finding(
            "Major",
            "TEST_EXPECTATION",
            "Watched source paths changed without a matching test file change.",
            ",".join(test_watch_paths),
            suggestion="Add or update tests, or adjust test-watch-paths/test-file-regex input for this repository.",
        )

    # Lightweight secret signal from added lines in this PR.
    base_sha = os.environ.get("BASE_SHA", "").strip()
    head_sha = os.environ.get("HEAD_SHA", "").strip()
    if base_sha and head_sha:
        diff_text = run(["git", "diff", "-U0", base_sha, head_sha])
    else:
        diff_text = run(["git", "diff", "-U0", "HEAD^1", "HEAD"])
    secret_patterns = secret_pattern_overrides or load_secret_patterns()
    if not secret_patterns:
        add_finding(
            "Minor",
            "SECRET_PATTERN_CONFIG",
            "The built-in secret patterns could not be read from review-host/policy/policy.yml. The secret scan did not run.",
            suggestion="Check that the EIP checkout holds review-host/policy/policy.yml, or pass secret-regex-overrides.",
        )
    for pattern, label in secret_patterns:
        try:
            matched = re.search(pattern, diff_text)
        except re.error:
            add_finding(
                "Minor",
                "SECRET_PATTERN_CONFIG",
                f"Invalid secret regex pattern '{pattern}'. Pattern skipped.",
                suggestion="Use valid regex syntax in secret-regex-overrides.",
            )
            continue
        if matched:
            add_finding(
                "Blocker",
                "SECRET_SCAN",
                f"Possible secret detected in added diff ({label}).",
                suggestion="Remove the secret and rotate credentials.",
            )

    # Lightweight architecture boundary signal (input-driven for cross-repo reuse).
    if arch_scan_prefixes and arch_forbidden_text:
        scan_files = [
            path
            for path in changed_files
            if any(path.startswith(prefix) for prefix in arch_scan_prefixes)
            and path.endswith((".ts", ".tsx", ".js", ".jsx", ".py", ".cs", ".go", ".java"))
        ]
        for file_path in scan_files:
            p = Path(file_path)
            if not p.exists():
                continue
            text = p.read_text(encoding="utf-8", errors="ignore")
            try:
                matched = re.search(arch_forbidden_text, text)
            except re.error:
                add_finding(
                    "Minor",
                    "ARCHITECTURE_PATTERN_CONFIG",
                    "Invalid architecture-forbidden-text regex. Architecture scan skipped.",
                    suggestion="Pass valid regex syntax for architecture-forbidden-text.",
                )
                break
            if matched:
                add_finding(
                    "Major",
                    "ARCHITECTURE_BOUNDARY",
                    f"File matches forbidden architecture pattern '{arch_forbidden_text}'.",
                    file_path,
                    suggestion="Replace direct dependency with an allowed abstraction or boundary-safe contract.",
                )

    schema = {
        "schemaVersion": "1.0.0-bootstrap",
        "meta": {
            "policyPath": str(policy_path),
            "changedFilesCount": len(changed_files),
            "testWatchPaths": test_watch_paths,
            "architectureScanPrefixes": arch_scan_prefixes,
            "advisoryOnly": os.environ.get("EIP_ADVISORY_ONLY", "true").lower() == "true",
        },
        "findings": findings,
    }

    Path("findings.json").write_text(json.dumps(schema, indent=2) + "\n", encoding="utf-8")

    counts = {"Blocker": 0, "Major": 0, "Minor": 0, "Info": 0}
    for finding in findings:
        if finding["severity"] in counts:
            counts[finding["severity"]] += 1

    lines = []
    lines.append("<!-- REVIEW_HOST_REPORT -->")
    lines.append("# iCode Engineering Intelligence Platform (EIP) Report")
    lines.append("")
    lines.append(
        "**Engineering Intelligence** = policy checks, heuristics (e.g. PR size), and expectations (e.g. test-with-source). "
        "Complementary to lint, tests, E2E, and security — not a replacement."
    )
    lines.append("")
    lines.append("<details>")
    lines.append("<summary>What is EIP?</summary>")
    lines.append("")
    lines.append("EIP is an **inspection and policy** layer that runs alongside your existing CI. It does not run your app, linters, or tests. It adds:")
    lines.append("")
    lines.append("- **Policy:** e.g. policy file present, severity thresholds.")
    lines.append("- **Heuristics:** e.g. PR size (file count), risk signals.")
    lines.append("- **Expectations:** e.g. when UI source changes, a test file change is expected.")
    lines.append("- **Secret-in-diff scan** and **architecture boundary** checks (e.g. no forbidden imports in app code).")
    lines.append("")
    lines.append("Findings are advisory by default. This check complements lint, unit tests, end-to-end tests, security scanners and your CI pipelines.")
    lines.append("</details>")
    lines.append("")
    lines.append(
        f"Bootstrap run: **{len(findings)} finding(s)** "
        f"(Blocker: {counts['Blocker']}, Major: {counts['Major']}, Minor: {counts['Minor']}, Info: {counts['Info']})."
    )
    lines.append("")
    lines.append("## Top Findings")
    if findings:
        for finding in findings[:20]:
            file_part = f"`{finding['file']}` - " if finding.get("file") else ""
            lines.append(f"- **{finding['severity']}** `{finding['rule']}`: {file_part}{finding['message']}")
    else:
        lines.append("- No findings detected by bootstrap checks.")

    lines.append("")
    lines.append("## Artifacts")
    run_url = os.environ.get("GITHUB_RUN_URL", "").strip()
    if run_url:
        lines.append(f"- **Download:** [View workflow run]({run_url}) (artifacts: `findings.json`, `report.md`)")
    else:
        lines.append("- `findings.json`")
        lines.append("- `report.md`")

    Path("report.md").write_text("\n".join(lines) + "\n", encoding="utf-8")

    advisory_only = os.environ.get("EIP_ADVISORY_ONLY", "true").lower() == "true"
    should_fail = (not advisory_only) and counts["Blocker"] > 0

    github_output = os.environ.get("GITHUB_OUTPUT")
    if github_output:
        with open(github_output, "a", encoding="utf-8") as out:
            out.write(f"blocker_count={counts['Blocker']}\n")
            out.write(f"finding_count={len(findings)}\n")
            out.write(f"should_fail={'true' if should_fail else 'false'}\n")


if __name__ == "__main__":
    main()
