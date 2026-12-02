#!/usr/bin/env python3
"""Build the "Setup status" block of an EIP run from environment values and step outcomes.

Every value arrives through the environment (EIP_SS_*); nothing is read from the command line, and no secret is read:
the AI keys arrive as the strings "true" or "false" (present or not), never as values. Every value that reaches the
output is escaped, so a crafted input cannot inject Markdown or HTML into the job summary or the pull request comment.

The script runs on the Review Host path only (the workflow needs eip-ref to have the script); the deprecated bootstrap engine
(empty eip-ref) produces no block.

Writes (paths from EIP_SS_MD_PATH and EIP_SS_JSON_PATH, defaults setup-status.md and setup-status.json; the workflow points
them at a directory under runner.temp, outside the pull request checkout):
  setup-status.md    a collapsed <details> block with one table row per check
  setup-status.json  the same rows as data (schemaVersion 1.0, unescaped text), uploaded as the <prefix>-setup-status artefact

When GITHUB_OUTPUT is set the script also writes needs-attention=<number of rows that need attention>.
Each row is OK, needs attention or not used. A row that is not used is an opt-in feature that is off; it is not a fault.
"""
import json
import os
import re
import sys

MARKER = "<!-- EIP_SETUP_STATUS -->"
DOCS_PAGE = "https://github.com/IcodeNet/icode-engineering-intelligence-platform/blob/master/docs/wiki/Troubleshooting.md"
OK, ATTENTION, NOT_USED = "ok", "attention", "not-used"
LABELS = {OK: "OK", ATTENTION: "Needs attention", NOT_USED: "Not used"}
MAX_VALUE = 200
SHA40 = re.compile(r"^[0-9a-f]{40}$")
TAG = re.compile(r"^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$")

# row id -> (heading anchor in docs/wiki/Troubleshooting.md, display name)
ROWS = {
    "code-scanning": ("setup-status-code-scanning", "Code Scanning (SARIF upload)"),
    "policy-file": ("setup-status-repository-policy-file", "Repository policy file"),
    "policy-source": ("setup-status-policy-source-and-gating-mode", "Policy source and gating mode"),
    "baseline": ("setup-status-baseline", "Baseline"),
    "ai-review": ("setup-status-ai-review", "AI review"),
    "org-policy": ("setup-status-organisation-policy", "Organisation policy"),
    "eip-version": ("setup-status-eip-version-and-binary", "EIP version and binary"),
}


STRIPPED = set(range(0x200B, 0x2010)) | set(range(0x202A, 0x202F)) | set(range(0x2060, 0x2065)) | set(range(0x2066, 0x206A)) | {0xFEFF}


def clean(text, limit=MAX_VALUE):
    """Sanitise one dynamic value: cut it, turn control characters into spaces and drop bidirectional and zero-width characters."""
    out = []
    for ch in str(text)[:limit]:
        if ord(ch) in STRIPPED:
            continue
        out.append(" " if ch in "\r\n\t" or ord(ch) < 32 or ord(ch) == 127 else ch)
    return "".join(out)


def md_escape(text, limit=700):
    """Escape text for a Markdown table cell: no HTML, no links, no mentions, no table breaks, no hidden characters."""
    out = []
    for ch in clean(text, limit):
        if ch == "&":
            out.append("&amp;")
        elif ch == "<":
            out.append("&lt;")
        elif ch == ">":
            out.append("&gt;")
        elif ch == "@":
            out.append("&#64;")
        elif ch in "\\`*_{}[]()#+!|~":
            out.append("\\" + ch)
        else:
            out.append(ch)
    return "".join(out)


def env(name):
    return os.environ.get(name, "").strip()


def flag(name):
    return env(name).lower() == "true"


def read_ai_summary(path):
    """Return the Ai block of run-summary.json, or None when the file is missing or unreadable."""
    if not path or not os.path.isfile(path):
        return None
    try:
        with open(path, "r", encoding="utf-8") as handle:
            doc = json.load(handle)
    except (OSError, ValueError):
        return None
    ai = doc.get("Ai") if isinstance(doc, dict) else None
    return ai if isinstance(ai, dict) else {}


def row(row_id, status, detail, fix=""):
    anchor, name = ROWS[row_id]
    return {"id": row_id, "name": name, "status": status, "detail": detail, "fix": fix, "docs": f"{DOCS_PAGE}#{anchor}"}


def code_scanning_row():
    outcome = env("EIP_SS_SARIF_OUTCOME")
    fork = flag("EIP_SS_REPO_FORK")
    private = flag("EIP_SS_REPO_PRIVATE")
    if outcome == "success":
        return row("code-scanning", OK, "The SARIF upload to Code Scanning succeeded (category eip-review).")
    if outcome == "failure":
        cause = "Code Scanning is off, this private repository has no GitHub Advanced Security, or the caller lacks security-events: write"
        if not private:
            cause = "Code Scanning is off for this repository, or the caller lacks security-events: write"
        return row("code-scanning", ATTENTION, f"The SARIF upload failed ({cause}). The run continued without annotations.",
                   "Turn on Code Scanning (Settings, Advanced Security) and grant security-events: write; results.sarif stays in the sarif artefact.")
    if env("EIP_SS_EVENT_NAME") == "merge_group":
        return row("code-scanning", NOT_USED, "A merge queue run does not upload SARIF.")
    if fork:
        return row("code-scanning", NOT_USED, "A pull request from a fork has a read-only token, so the upload is skipped.")
    return row("code-scanning", NOT_USED, "The upload step did not run (outcome: %s)." % clean(outcome or "none"))


def policy_rows():
    source = env("EIP_SS_POLICY_SOURCE")
    advisory = flag("EIP_SS_ADVISORY_ONLY")
    path = env("EIP_SS_POLICY_PATH")
    workspace = env("EIP_SS_WORKSPACE") or "."
    present = source == "base" or (bool(path) and os.path.isfile(os.path.join(workspace, path)))
    shown = clean(path or ".github/eip/policy.yml")
    if present:
        file_row = row("policy-file", OK, f"The repository policy {shown} is present.")
    else:
        file_row = row("policy-file", ATTENTION, f"No repository policy at {shown}; the base defaults apply.",
                       "Run ReviewHost --init-policy and commit the file to the default branch, or set policy-path.")
    mode = "advisory (a failed gate never fails the job)" if advisory else "gating (a failed gate fails the job)"
    if source == "base":
        source_row = row("policy-source", OK, f"The policy is read from the base commit; mode: {mode}.")
    elif source == "head-fallback":
        source_row = row("policy-source", ATTENTION,
                         f"The base commit has no policy file, so this run read the pull request copy; mode: {mode}.",
                         "Merge the policy file to the default branch; later runs then read it from the base commit.")
    elif source == "head":
        if advisory:
            source_row = row("policy-source", OK, f"The policy is read from the pull request merge ref (policy-source head); mode: {mode}.")
        else:
            source_row = row("policy-source", ATTENTION,
                             f"The pull request can change the policy that gates it (policy-source head); mode: {mode}.",
                             "Use policy-source: base so a pull request cannot loosen the policy it is judged by.")
    else:
        source_row = row("policy-source", NOT_USED, f"No policy source was reported; mode: {mode}.")
    return [file_row, source_row]


def baseline_row():
    use = flag("EIP_SS_USE_BASELINE")
    publish = flag("EIP_SS_PUBLISH_BASELINE")
    found = flag("EIP_SS_BASELINE_FOUND")
    if use and found:
        return row("baseline", OK, "A default-branch baseline is in use; findings already on the default branch are marked existing.")
    if use:
        return row("baseline", ATTENTION, "use-baseline is on but no baseline was found: none is published, it has expired, or it could not be read.",
                   "Set publish-baseline: true on the default branch (and baseline-token if artefacts need a token), then re-run.")
    if publish:
        return row("baseline", NOT_USED, "This repository publishes a baseline, but this run does not use one.", "Set use-baseline: true to compare pull requests with it.")
    return row("baseline", NOT_USED, "No baseline is published or used (opt-in).",
               "Set publish-baseline: true on the default branch and use-baseline: true on pull requests.")


def ai_row():
    summary = read_ai_summary(env("EIP_SS_RUN_SUMMARY_PATH"))
    known = ("azure-openai", "openai", "openai-compatible", "anthropic")
    present = [name.strip() for name in env("EIP_SS_AI_KEYS").split(",") if name.strip() in known]
    shown_keys = clean(", ".join(present)) if present else "none"
    if summary is None:
        return row("ai-review", NOT_USED, "No readable run summary, so the AI state is unknown.")
    if not summary.get("Enabled"):
        return row("ai-review", NOT_USED, "AI review is off (ai.enabled is false in the policy). Provider keys present: %s." % shown_keys,
                   "Set ai.enabled: true in the policy and pass one provider key secret to turn on advisory AI review.")
    status = str(summary.get("Status") or "")
    provider = clean(summary.get("Provider") or "")
    reason = clean(summary.get("Reason") or "")
    if status == "completed":
        return row("ai-review", OK, "AI review ran%s; it is advisory and never gates." % (f" with provider {provider}" if provider else ""))
    if env("EIP_SS_EVENT_NAME") == "merge_group":
        return row("ai-review", NOT_USED, "A merge queue run passes no AI key, so AI review is skipped there.")
    if flag("EIP_SS_REPO_FORK"):
        return row("ai-review", NOT_USED, "A pull request from a fork gets no secrets, so AI review does not run.")
    if status != "failed" and not reason:
        # A skip without a reason code covers a missing key and also a run with nothing to review, so it is not a fault by itself.
        return row("ai-review", NOT_USED,
                   f"AI review is enabled but did not run. Provider keys present: {shown_keys}.",
                   "If your provider needs a key, pass its secret (ollama and a keyless openai-compatible endpoint need none) and read the AI note in the report.")
    detail = f"AI review is enabled but its status is {clean(status or 'unknown')}"
    if reason:
        detail += f" (reason: {reason})"
    detail += f". Provider keys present: {shown_keys}."
    return row("ai-review", ATTENTION, detail, "Read the reason code in the AI review reason codes table; pass the key secret only if the provider needs one.")


def org_row():
    repo = env("EIP_SS_ORG_POLICY_REPO")
    source = env("EIP_SS_ORG_POLICY_SOURCE")
    if not repo:
        return row("org-policy", NOT_USED, "No organisation policy is configured (opt-in).",
                   "Set org-policy-repo, org-policy-ref (a full commit SHA) and optionally org-policy-path.")
    if source:
        return row("org-policy", OK, f"The organisation policy is in use ({clean(source)}).")
    return row("org-policy", ATTENTION, "org-policy-repo is set but no organisation policy was loaded.",
               "Check org-policy-ref (a full commit SHA), org-policy-path and the org-policy-token secret for a private repository.")


def version_row():
    ref = env("EIP_SS_EIP_REF")
    version = env("EIP_SS_EIP_VERSION")
    commit = env("EIP_SS_EIP_COMMIT")[:12]
    if version:
        if env("EIP_SS_FETCH_OUTCOME") == "success":
            return row("eip-version", OK, f"{clean(version)}: prebuilt binary, checksum and build provenance verified.")
        return row("eip-version", ATTENTION, f"{clean(version)} was requested but the binary was not verified in this run.",
                   "Read the Download and verify prebuilt Review Host step.")
    pinned = bool(SHA40.match(ref) or TAG.match(ref))
    where = f"commit {clean(commit)}" if commit else clean(ref)
    if not pinned:
        return row("eip-version", ATTENTION, f"Built from source at {where}; eip-ref is a branch or other moving ref.",
                   "Pin eip-ref to a release tag or full commit SHA, and set eip-version to run a verified prebuilt binary.")
    return row("eip-version", OK, f"Built from source at {where} (no prebuilt binary; set eip-version to run a verified one).")


def build_rows():
    rows = [code_scanning_row()]
    rows.extend(policy_rows())
    rows.append(baseline_row())
    rows.append(ai_row())
    rows.append(org_row())
    rows.append(version_row())
    return rows


def render(rows):
    counts = {state: sum(1 for r in rows if r["status"] == state) for state in (OK, ATTENTION, NOT_USED)}
    title = "Setup status: %d need attention, %d OK, %d not used" % (counts[ATTENTION], counts[OK], counts[NOT_USED])
    lines = [MARKER, "<details>", f"<summary>{title}</summary>", "",
             "| Check | Status | Detail | Fix | Docs |", "|---|---|---|---|---|"]
    for r in rows:
        # Rows hold raw text (JSON consumers read it as is); the Markdown output escapes detail and fix here.
        fix = md_escape(r["fix"]) if r["fix"] and r["status"] != OK else "-"
        link = "[%s](%s)" % ("how to read this row", r["docs"])
        lines.append("| %s | %s | %s | %s | %s |" % (r["name"], LABELS[r["status"]], md_escape(r["detail"]), fix, link))
    lines += ["", "</details>", ""]
    return "\n".join(lines), counts


def main():
    rows = build_rows()
    md, counts = render(rows)
    md_path = env("EIP_SS_MD_PATH") or "setup-status.md"
    json_path = env("EIP_SS_JSON_PATH") or "setup-status.json"
    with open(md_path, "w", encoding="utf-8") as handle:
        handle.write(md)
    doc = {"schemaVersion": "1.0", "needsAttention": counts[ATTENTION], "rows": rows}
    with open(json_path, "w", encoding="utf-8") as handle:
        json.dump(doc, handle, indent=2)
        handle.write("\n")
    out = env("GITHUB_OUTPUT")
    if out:
        with open(out, "a", encoding="utf-8") as handle:
            handle.write("needs-attention=%d\n" % counts[ATTENTION])
    print("Setup status: %d need attention, %d OK, %d not used" % (counts[ATTENTION], counts[OK], counts[NOT_USED]))
    return 0


if __name__ == "__main__":
    sys.exit(main())
