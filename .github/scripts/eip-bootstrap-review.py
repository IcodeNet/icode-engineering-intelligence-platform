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

DEFAULT_TEST_FILE_REGEX = r"(\.test\.(ts|tsx|js|jsx)$|\.spec\.(ts|tsx|js|jsx)$)"

SEVERITIES = ("Blocker", "Major", "Minor", "Info")

# A minimal list that keeps the scan alive when the policy patterns cannot be read in full.
BUILTIN_SECRET_PATTERNS = [
    ("(?:AKIA|ASIA)[0-9A-Z]{16}", "aws-access-key", "Blocker"),
    ("gh[pousr]_[A-Za-z0-9]{36}", "github-token", "Blocker"),
    ("-----BEGIN ((RSA|DSA|EC|OPENSSH|ENCRYPTED|PGP) )?PRIVATE KEY( BLOCK)?-----", "private-key", "Blocker"),
    ("sk_live_[A-Za-z0-9]{24,}", "stripe-secret-key", "Blocker"),
]


def parse_scalar(text):
    """The value of a YAML scalar on one line: double-quoted (only `\\\\` and `\\"` are unescaped, so `\\n` stays as written),
    single-quoted (`''` is a quote) or plain. A trailing `# comment` outside quotes is dropped. Returns None for text that is
    not a single complete scalar (an unterminated quote, text after the closing quote)."""
    text = text.strip()
    if not text:
        return ""
    if text[0] == '"':
        out = []
        i = 1
        while i < len(text):
            ch = text[i]
            if ch == "\\" and i + 1 < len(text):
                nxt = text[i + 1]
                out.append(nxt if nxt in ('\\', '"') else ch + nxt)
                i += 2
                continue
            if ch == '"':
                rest = text[i + 1:].strip()
                return "".join(out) if not rest or rest.startswith("#") else None
            out.append(ch)
            i += 1
        return None
    if text[0] == "'":
        out = []
        i = 1
        while i < len(text):
            ch = text[i]
            if ch == "'":
                if text[i + 1:i + 2] == "'":
                    out.append("'")
                    i += 2
                    continue
                rest = text[i + 1:].strip()
                return "".join(out) if not rest or rest.startswith("#") else None
            out.append(ch)
            i += 1
        return None
    if text[0] == "#":
        return ""
    return re.split(r"\s#", text, maxsplit=1)[0].strip()


def read_secret_policy_lines(lines):
    """Line reader for `secretScan` (no YAML library is needed on the runner). Returns (patterns, entry_count, default_severity):
    `entry_count` is the number of list items of `secretScan.patterns` (the items at the list's own indentation, whatever key
    comes first), whether or not each could be read. A nested list, such as `examples:` with its own `- id:` item, is not counted,
    and a `severity:` counts as the section default only at the indentation of the section's own keys."""
    patterns = []
    entries = 0
    default_severity = "Blocker"
    in_section = False
    section_indent = None
    patterns_indent = None
    item_indent = None
    key_indent = None
    current = None

    def close():
        if current and current.get("id") and current.get("regex"):
            patterns.append((current["regex"], current["id"], current.get("severity") or default_severity))

    def read_key(text):
        found = re.match(r"^(id|regex|severity):\s*(.*)$", text)
        if not found or current is None:
            return
        value = parse_scalar(found.group(2))
        if value is None:
            if found.group(1) == "id":
                current["id"] = None
            return
        if found.group(1) == "severity":
            value = value.capitalize() if value.capitalize() in SEVERITIES else None
        if value:
            current[found.group(1)] = value

    for line in lines:
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        indent = len(line) - len(line.lstrip())
        if indent == 0:
            close()
            current = None
            in_section = line.startswith("secretScan:")
            section_indent = None
            patterns_indent = None
            item_indent = None
            continue
        if not in_section:
            continue
        if section_indent is None:
            section_indent = indent
        if patterns_indent is None:
            found = re.match(r"^(\s+)patterns:\s*(#.*)?$", line)
            if found and indent == section_indent:
                patterns_indent = len(found.group(1))
                item_indent = None
                continue
            found = re.match(r"^\s+severity:\s*(.*)$", line)
            if found and indent == section_indent:
                value = parse_scalar(found.group(1))
                if value and value.capitalize() in SEVERITIES:
                    default_severity = value.capitalize()
            continue
        is_item = line.lstrip().startswith("-")
        if (indent <= patterns_indent and not is_item) or (is_item and item_indent is not None and indent < item_indent):
            close()
            current = None
            patterns_indent = None
            item_indent = None
            # The line that ends the list can be a section key such as `severity:`; read it as one.
            if indent == section_indent:
                found = re.match(r"^\s+severity:\s*(.*)$", line)
                if found:
                    value = parse_scalar(found.group(1))
                    if value and value.capitalize() in SEVERITIES:
                        default_severity = value.capitalize()
            continue
        if is_item:
            if item_indent is None:
                item_indent = indent
            if indent != item_indent:
                continue  # an item of a nested list belongs to its entry and is not a pattern
            close()
            entries += 1
            current = {}
            after = re.match(r"^\s*-(\s+)(\S.*)$", line)
            if after:
                key_indent = indent + 1 + len(after.group(1))
                read_key(after.group(2))
            else:
                key_indent = None
            continue
        if current is not None and (key_indent is None or indent == key_indent):
            if key_indent is None:
                key_indent = indent
            read_key(line.strip())
    close()
    return patterns, entries, default_severity


def read_secret_policy(policy_path=None):
    """Read `secretScan.patterns` of the base policy. Returns (patterns, problem): `patterns` is a list of (regex, id, severity);
    `problem` is None when every entry of the patterns list was read, otherwise a sentence that says what went wrong.

    PyYAML reads the file when it is importable; the line reader is the fallback and also counts the list items, so a
    pattern that is dropped (for any reason) shows as a mismatch instead of silently shrinking the scan."""
    path = Path(policy_path or BASE_POLICY)
    try:
        text = path.read_text(encoding="utf-8")
    except OSError:
        return [], f"'{path}' cannot be read"
    line_patterns, entries, default_severity = read_secret_policy_lines(text.splitlines())
    patterns = line_patterns
    try:
        import yaml  # type: ignore

        section = (yaml.safe_load(text) or {}).get("secretScan") or {}
        fallback = str(section.get("severity") or default_severity)
        loaded = []
        for item in section.get("patterns") or []:
            if isinstance(item, dict) and item.get("id") and item.get("regex"):
                severity = str(item.get("severity") or fallback).capitalize()
                loaded.append((str(item["regex"]), str(item["id"]), severity if severity in SEVERITIES else "Blocker"))
        patterns = loaded
    except Exception:
        patterns = line_patterns
    if not patterns:
        return [], f"no secret patterns were read from '{path}' ({entries} entries)"
    if len(patterns) != entries:
        return patterns, f"{len(patterns)} of {entries} secret patterns were read from '{path}'"
    return patterns, None


def load_secret_patterns(policy_path=None):
    """The (regex, label) pairs of `secretScan.patterns` in the base policy, so the bootstrap scan and the Review Host name the same shapes.
    Returns an empty list when the file cannot be read."""
    return [(regex, label) for regex, label, _ in read_secret_policy(policy_path)[0]]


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
    test_file_regex = os.environ.get("EIP_TEST_FILE_REGEX", DEFAULT_TEST_FILE_REGEX)
    try:
        re.compile(test_file_regex)
    except re.error:
        add_finding(
            "Minor",
            "TEST_REGEX_CONFIG",
            "Invalid test-file-regex input. Falling back to default test matcher.",
            suggestion="Pass a valid regular expression in test-file-regex.",
        )
        test_file_regex = DEFAULT_TEST_FILE_REGEX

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
    if secret_pattern_overrides:
        secret_patterns = [(pattern, label, "Blocker") for pattern, label in secret_pattern_overrides]
    else:
        secret_patterns, problem = read_secret_policy()
        if problem:
            known = {label for _, label, _ in secret_patterns}
            secret_patterns = secret_patterns + [item for item in BUILTIN_SECRET_PATTERNS if item[1] not in known]
            add_finding(
                "Major",
                "SECRET_PATTERN_CONFIG",
                f"The built-in secret patterns were not read in full: {problem}. The scan used {len(secret_patterns)} patterns, "
                "including a minimal built-in list.",
                suggestion="Check that the EIP checkout holds a valid review-host/policy/policy.yml, or pass secret-regex-overrides.",
            )
    for pattern, label, pattern_severity in secret_patterns:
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
                pattern_severity,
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
