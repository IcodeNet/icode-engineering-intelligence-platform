#!/usr/bin/env bash
# Build pr-comment.md from report.md: marker, title, one-line header (review effort, active findings by severity, gate
# result, EIP version and short commit), the merge risk line that report.md carries between its markers (the one risk
# headline of the comment), the change type section that report.md carries between its markers, run link, the hidden
# marker of the last reviewed commit (from EIP_HEAD_SHA and GITHUB_RUN_ID), the "Since last review" block that report.md
# carries between its markers, findings table (at most MAX_TABLE_ROWS rows), the walkthrough
# table that report.md carries between its markers, the collapsed risk rationale (a plain-English paragraph and the triggered
# signals) and "What is EIP?", then the rest of report.md. The PR risk tier badge (the rating from size and complexity
# signals) shows in the collapsed Dimensions block of report.md, as one input to the merge risk; when report.md has no merge
# risk line (report.mergeRisk.enabled false), the badge stays at the start of the header line instead. A comment over the
# size budget has its Findings list cut (eip_comment_budget.py).
# Requires report.md to exist. Reads GITHUB_RUN_URL and GITHUB_RUN_ID from env. When EIP_CALLER_BANNER_PATH names a
# regular file (written by caller-workflow-change.py outside the workspace), its text follows the marker.
# EIP_COMMENT_KEY (optional) names the review in the marker, so two reviews of one pull request keep a sticky comment each:
# empty gives the default marker <!-- REVIEW_HOST_REPORT -->, a key of letters, digits and '-' (at most 40 characters) gives
# <!-- REVIEW_HOST_REPORT:<key> --> (the same rule as eip_comment_marker.py). Any other key fails the script. The "." after
# the filter keeps a trailing newline in the key from being dropped by the command substitution, so it is refused too.
set -euo pipefail
comment_key="${EIP_COMMENT_KEY:-}"
if [[ -z "${comment_key}" ]]; then
  marker='<!-- REVIEW_HOST_REPORT -->'
elif (( ${#comment_key} <= 40 )) && [[ "$(printf '%s' "${comment_key}" | LC_ALL=C tr -d 'A-Za-z0-9-'; echo .)" == "." ]]; then
  marker="<!-- REVIEW_HOST_REPORT:${comment_key} -->"
else
  echo "::error title=EIP comment key::the comment key must be letters, digits and '-', at most 40 characters" >&2
  exit 1
fi
[[ -f report.md ]] || exit 0
script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
# report_part <block|rest> [start end]: a section of report.md (the lines between its start and end markers; the walkthrough by
# default), or the text on stdin without it (rest reads stdin when markers are given, so two sections can be taken out in turn).
# Only a whole-line start marker followed by a whole-line end marker makes a section; otherwise block is empty and rest is the
# text as it is. A trailing carriage return is ignored when the markers are matched.
since_start='<!-- eip-since-last-review:start -->'
since_end='<!-- eip-since-last-review:end -->'
merge_start='<!-- eip-merge-risk:start -->'
merge_end='<!-- eip-merge-risk:end -->'
change_start='<!-- eip-change-type:start -->'
change_end='<!-- eip-change-type:end -->'
report_part() {
  local source=report.md
  [[ $# -gt 1 && "$1" == rest ]] && source=-
  awk -v mode="$1" -v s="${2:-<!-- eip-walkthrough:start -->}" -v e="${3:-<!-- eip-walkthrough:end -->}" '
    { raw[NR] = $0; key = $0; sub(/\r$/, "", key); keys[NR] = key }
    END {
      a = 0; b = 0
      for (i = 1; i <= NR; i++) {
        if (!a && keys[i] == s) a = i
        else if (a && !b && keys[i] == e) b = i
      }
      if (!b) a = 0
      for (i = 1; i <= NR; i++) {
        inside = (a && i >= a && i <= b)
        if (mode == "block" && inside && i != a && i != b) print raw[i]
        else if (mode == "rest" && !inside && !(a && i == b + 1 && keys[i] == "")) print raw[i]
      }
    }' "${source}"
}
# Python helpers shared by the two summary steps below: a tolerant JSON reader and a one-line cut (md_escape, the escaping of
# untrusted text, comes from eip_markdown.py beside this script, the twin of MarkdownText.Escape). Output errors are replaced, so a lone surrogate in an artefact cannot stop a step.
read -r -d '' py_common <<'PY' || true
import json
import os
import sys
import unicodedata

sys.stdout.reconfigure(encoding="utf-8", errors="replace")

def read_json(path):
    if not os.path.exists(path):
        return {}
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
        return data if isinstance(data, dict) else {}
    except Exception:
        return {}

def one_line(text, limit):
    # Control characters become spaces, runs of white space fold to one, and the text is cut to limit characters.
    text = "".join(" " if unicodedata.category(ch) == "Cc" else ch for ch in str(text or ""))
    text = " ".join(text.split())
    return text if len(text) <= limit else text[: limit - 1].rstrip() + "\u2026"
PY
py_run() { # py_run: run the Python program on stdin after the shared helpers
  { cat "${script_dir}/eip_markdown.py"; printf '%s\n' "$py_common"; cat; } | "$python_bin" -I -
}
{
  risk_tier="Low"
  risk_paragraph="EIP rates this pull request **Low** risk."
  risk_reasons="No elevated deterministic risk signals were detected above configured thresholds."
  python_bin=""
  if command -v python3 >/dev/null 2>&1; then
    python_bin="python3"
  elif command -v python >/dev/null 2>&1; then
    python_bin="python"
  fi
  if [[ -n "$python_bin" ]]; then
    risk_payload="$(py_run <<'PY'
import re

# The collapsed "Why" section: a short deterministic paragraph built from run-summary.json and findings.json, then the
# same signals as bullets. Output: line 1 the tier, line 2 the paragraph, every later line one bullet.
PATH_MAX = 200
MAX_SENTENCES = 2
run_summary = read_json("run-summary.json")
findings_doc = read_json("findings.json")
pr_metrics = run_summary.get("PrRiskMetrics")
pr_metrics = pr_metrics if isinstance(pr_metrics, dict) else {}
raw_findings = findings_doc.get("findings")
raw_findings = [f for f in (raw_findings if isinstance(raw_findings, list) else []) if isinstance(f, dict)]

def get(obj, name):
    # findings.json writes some properties in PascalCase and the rest in lower camel case.
    value = obj.get(name)
    return obj.get(name[:1].lower() + name[1:]) if value is None else value

def whole(value, low=0, high=10**9):
    # A whole number in range, or None: no other value from an artefact reaches the paragraph.
    return value if type(value) is int and low <= value <= high else None

def no_format(text):
    # Format characters (such as a right-to-left override) can make text read differently from what it is.
    return "".join(ch for ch in str(text or "") if unicodedata.category(ch) != "Cf")

def code(text):
    # An untrusted path as a code span: one line, no backticks or format characters, at most PATH_MAX characters.
    text = one_line(no_format(text).replace("`", ""), PATH_MAX)
    return f"`{text}`" if text else ""

def plain(text, limit=PATH_MAX):
    # Untrusted text as literal Markdown on one line.
    return md_escape(one_line(no_format(text), limit))

def number(pattern, text):
    match = re.search(pattern, str(text or ""))
    return int(match.group(1)) if match else None

def plural(count, word, many=None):
    return f"{count} {word if count == 1 else (many or word + 's')}"

active = [f for f in raw_findings if not get(f, "IsSuppressed")]
prrisk = [f for f in active if str(get(f, "Rule") or "") == "PrRisk"]

def first_finding(signal, with_file=False):
    for f in prrisk:
        if str(get(f, "Id") or "") == signal and (not with_file or str(get(f, "File") or "").strip()):
            return f
    return None

def message(signal):
    f = first_finding(signal)
    return str(get(f, "Message") or "") if f else ""

def file_of(signal):
    f = first_finding(signal, with_file=True)
    return code(get(f, "File")) if f else ""

effort = run_summary.get("ReviewEffort")
effort = effort if isinstance(effort, dict) else {}

def scope():
    files = whole(effort.get("Files")) or whole(pr_metrics.get("ChangedFileCount")) or whole(run_summary.get("ChangedFileCount"))
    modules = whole(effort.get("Modules"))
    added, removed = whole(effort.get("LinesAdded")), whole(effort.get("LinesRemoved"))
    lines = added + removed if added is not None and removed is not None else (whole(pr_metrics.get("DiffLineCount")) or whole(run_summary.get("DiffLineCount")))
    return files, modules, lines

# Signal id -> dimension of the PrRisk skill.
DIMENSION = {
    "PrRisk-ChangedFilesOver": "FilesTouched", "PrRisk-DiffLinesOver": "FilesTouched", "PrRisk-DeletesUnderPath": "FilesTouched",
    "PrRisk-TestImpactGap": "TestImpact",
}

def dimension_of(signal):
    return DIMENSION.get(signal, signal[len("PrRisk-"):] if signal.startswith("PrRisk-") else signal)

# One sentence template per dimension: (sentence, file or area to review first). Only whole numbers and sanitised paths go in.
def s_files_touched(signals):
    sized = bool(signals & {"PrRisk-ChangedFilesOver", "PrRisk-DiffLinesOver"})
    text = ""
    if sized:
        files, modules, lines = scope()
        if files is None:
            text = "It is a large change"
        else:
            text = f"It changes {plural(files, 'file')}"
            if modules:
                text += f" across {plural(modules, 'module')}"
            if lines:
                text += f" ({plural(lines, 'line')})"
    if "PrRisk-DeletesUnderPath" in signals:
        prefix = code(next(iter(re.findall(r"(?:deletes files under|deletes or moves files out of) '(.*)'\.", message("PrRisk-DeletesUnderPath"))), ""))
        deletes = f"deletes or moves files out of {prefix}" if prefix else "deletes or moves files out of a sensitive path"
        text = f"{text} and {deletes}" if text else f"It {deletes}"
        return text + ".", prefix or "the deleted or moved files"
    return text + ".", "the scope of the change"

def s_hotspot(signals):
    msg = message("PrRisk-HotspotChurn")
    commits, days = number(r"has (\d+) commits", msg), number(r"in the last (\d+) days", msg)
    path = file_of("PrRisk-HotspotChurn")
    history = f"{plural(commits, 'time')} in the last {days} days" if commits and days else "often in recent history"
    subject = path or "A changed file"
    return f"{subject} changed {history}, so it is a hotspot where defects cluster.", path or "the hotspot file"

def s_interface(signals):
    count = number(r"the PR changes (\d+) in", message("PrRisk-InterfaceChangeRisk"))
    what = plural(count, "public interface or API surface", "public interfaces or API surfaces") if count else "public interfaces or API surfaces"
    return f"It changes {what}, so callers may break.", "the API changes"

def s_test_impact(signals):
    return "Source code changes without a matching test change.", "the untested source changes"

def s_unknowns(signals):
    msg, path = message("PrRisk-RiskUnknowns"), file_of("PrRisk-RiskUnknowns")
    if "Critical path(s) touched" in msg:
        return (f"It touches the critical path {path}." if path else "It touches a critical path."), path or "the critical paths"
    if "Sensitive deletes under" in msg:
        return "It deletes or moves files out of a sensitive path.", "the deleted or moved files"
    return (f"{path} changes without a test change." if path else "Source code changes without a test change."), path or "the untested source changes"

def s_blast(signals):
    count = number(r"blast radius: (\d+) file", message("PrRisk-BlastRadius"))
    who = f"About {plural(count, 'file imports', 'files import')}" if count else "Many files import"
    return f"{who} the changed modules, so the change can reach far.", "the shared modules"

def s_ownership(signals):
    count = number(r"touches (\d+) distinct", message("PrRisk-OwnershipDispersion"))
    areas = plural(count, "ownership area") if count else "several ownership areas"
    return f"It touches {areas}, so more than one owner may need to review it.", "the cross-team changes"

def s_data_api(signals):
    count = number(r"touches (\d+) data", message("PrRisk-DataApiDependency"))
    files = plural(count, "data or API dependency file") if count else "data or API dependency files"
    return f"It changes {files}, so data contracts may shift.", "the data and API changes"

def complexity(signal, label, aggregate=True):
    # Cyclomatic, cognitive, conditional and branching messages carry the PR-wide total and what each file contributes;
    # the sentence gives the total and names the file that contributes the most. Nesting depth is a maximum, so it names the file.
    def sentence(signals):
        msg = message(signal)
        threshold = number(r"threshold is (\d+)", msg)
        match = re.search(r"(?:\((\d+)\)|is (\d+))[;.]", msg)
        value = int(match.group(1) or match.group(2)) if match else None
        measure = f" of {value} against a threshold of {threshold}" if value is not None and threshold is not None else ""
        if not aggregate:
            path = file_of(signal)
            where = f"Added code in {path}" if path else "The added code"
            return f"{where} has a high {label}{measure}.", path or "the complex code"
        top, top_share = "", None
        for f in prrisk:
            if str(get(f, "Id") or "") != signal:
                continue
            share = number(r"contributes (\d+)", get(f, "Message"))
            path = code(get(f, "File"))
            if path and share is not None and (top_share is None or share > top_share):
                top, top_share = path, share
        text = f"The added code has a high {label}{measure}"
        if top:
            text += f"; {top} contributes the most ({top_share})"
        return text + ".", top or "the complex code"
    return sentence

def s_function(signals):
    path = file_of("PrRisk-FunctionComplexity")
    return (f"Functions in {path} are over the per-function complexity limits." if path else "Some functions are over the per-function complexity limits."), path or "the complex functions"

def s_skipped(signals):
    return "Some checks did not run, so the score counts them as unknown.", None

TEMPLATES = {
    "FilesTouched": s_files_touched, "HotspotChurn": s_hotspot, "InterfaceChangeRisk": s_interface,
    "TestImpact": s_test_impact, "RiskUnknowns": s_unknowns, "BlastRadius": s_blast,
    "OwnershipDispersion": s_ownership, "DataApiDependency": s_data_api,
    "CyclomaticComplexity": complexity("PrRisk-CyclomaticComplexity", "cyclomatic complexity"),
    "CognitiveComplexity": complexity("PrRisk-CognitiveComplexity", "cognitive complexity"),
    "NestingDepth": complexity("PrRisk-NestingDepth", "nesting depth", aggregate=False),
    "ConditionalLogic": complexity("PrRisk-ConditionalLogic", "count of conditionals"),
    "BranchingLogic": complexity("PrRisk-BranchingLogic", "count of branches"),
    "ComponentComplexity": complexity("PrRisk-ComponentComplexity", "component complexity", aggregate=False),
    "FunctionComplexity": s_function, "DimensionSkipped": s_skipped,
}

scores = {}
summaries = {}
for entry in pr_metrics.get("DimensionScores") or []:
    if isinstance(entry, dict) and isinstance(entry.get("Name"), str):
        raw = entry.get("RawScore")
        scores[entry["Name"]] = float(raw) if type(raw) in (int, float) and 0 <= raw <= 1 else 0.0
        summaries[entry["Name"]] = entry.get("Summary")

tier_raw = pr_metrics.get("RiskTier")
tier = next((t for t in ("Low", "Medium", "High") if isinstance(tier_raw, str) and tier_raw.strip().lower() == t.lower()), None)
triggered = pr_metrics.get("TriggeredSignals")
triggered = [s.strip() for s in (triggered if isinstance(triggered, list) else []) if isinstance(s, str) and s.strip()]

head = str(run_summary.get("HeadSha") or "")
if not re.fullmatch(r"[0-9a-f]{7,40}", head):
    head = os.environ.get("EIP_HEAD_SHA", "")
commit = f" at commit `{head[:7]}`" if re.fullmatch(r"[0-9a-f]{7,40}", head) else ""
risk_score = whole(pr_metrics.get("RiskScore"), 0, 100)

sentences, bullets = [], []
if tier:
    rated = f" (score {risk_score}/100)" if risk_score is not None and triggered else ""
    opening = f"EIP rates this pull request **{tier}** risk{rated}{commit}."
    # Group the signals by dimension; a dimension ranks by its score, ties by name.
    groups = {}
    for sig in triggered:
        if sig != "PrRisk-RiskScore":
            groups.setdefault(dimension_of(sig), []).append(sig)
    ranked = sorted(groups, key=lambda d: (-scores.get(d, 0.0), d))
    focus = []
    for dim in ranked:
        template = TEMPLATES.get(dim)
        if template is None or len(sentences) >= MAX_SENTENCES:
            continue
        text, area = template(set(groups[dim]))
        sentences.append(text)
        if area and area not in focus:
            focus.append(area)
    if sentences:
        names = focus[:2]
        if names:
            sentences.append("Review " + " and ".join(names) + " first.")
        paragraph = " ".join([opening] + sentences)
    elif risk_score is not None:
        paragraph = f"{opening} No risk dimension reached its threshold, and the risk score is {risk_score}/100."
    else:
        paragraph = f"{opening} No risk dimension reached its threshold."
    # Bullets: every triggered signal in the same order, with its dimension score and summary.
    order = {d: i for i, d in enumerate(ranked)}
    summarised = set()  # a dimension's summary shows on its first bullet only
    for sig in sorted(triggered, key=lambda s: (order.get(dimension_of(s), len(order)), s)):
        dim = dimension_of(sig)
        line = code(sig) or "`PrRisk`"
        if dim in scores:
            line += f" ({plain(dim, 60)}, score {scores[dim]:.2f})"
        summary = summaries.get(dim) if dim not in summarised else None
        summarised.add(dim)
        if isinstance(summary, str) and summary.strip():
            line += ": " + plain(summary)
        bullets.append(line)

# Cross-repo / architecture drift summary (advisory)
cross_repo_findings = [f for f in active if get(f, "Rule") == "CrossRepo-BoundaryViolation"]
if cross_repo_findings:
    bullets.append(f"Cross-repo/architecture drift: {len(cross_repo_findings)} boundary violation(s).")

# Fallback for a run without PrRiskMetrics: derive tier and reasons from findings and counts.
if not tier:
    prrisk_ids = set(str(get(f, "Id") or "").strip() for f in prrisk)
    changed_file_count = whole(run_summary.get("ChangedFileCount")) or whole(findings_doc.get("changedFileCount")) or 0
    diff_line_count = whole(run_summary.get("DiffLineCount")) or whole(findings_doc.get("diffLineCount")) or 0
    reasons = []
    if changed_file_count >= 80:
        reasons.append(f"Broad change scope ({changed_file_count} files touched).")
    elif changed_file_count >= 40:
        reasons.append(f"Medium-to-large scope ({changed_file_count} files touched).")
    if diff_line_count >= 2500:
        reasons.append(f"Very large diff volume ({diff_line_count} lines).")
    elif diff_line_count >= 1200:
        reasons.append(f"Elevated diff volume ({diff_line_count} lines).")
    if "PrRisk-DeletesUnderPath" in prrisk_ids:
        reasons.append("Deletes under sensitive paths were detected.")
    if "PrRisk-ChangedFilesOver" in prrisk_ids:
        reasons.append("Changed-file threshold was exceeded.")
    if "PrRisk-DiffLinesOver" in prrisk_ids:
        reasons.append("Diff-line threshold was exceeded.")
    if len(prrisk) >= 4 or changed_file_count >= 80 or diff_line_count >= 2500:
        tier = "High"
    elif len(prrisk) >= 2 or changed_file_count >= 40 or diff_line_count >= 1200:
        tier = "Medium"
    else:
        tier = "Low"
    paragraph = f"EIP rates this pull request **{tier}** risk{commit}. No risk tier is available, so the rating comes from the findings and the size of the change."
    if not reasons and not bullets:
        reasons.append("No elevated deterministic risk signals were detected above configured thresholds.")
    bullets = reasons + bullets

print(tier)
print(paragraph.replace("\n", " "))
for b in bullets:
    print(b.replace("\n", " "))
PY
)" || risk_payload=""
    if [[ -n "${risk_payload:-}" ]]; then
      risk_tier="$(printf '%s\n' "$risk_payload" | sed -n '1p')"
      risk_paragraph="$(printf '%s\n' "$risk_payload" | sed -n '2p')"
      risk_reasons="$(printf '%s\n' "$risk_payload" | sed -n '3,$p')"
    fi
  fi
  risk_label="eip-risk-${risk_tier,,}"
  # Write label for workflow step "Apply EIP risk label to PR" (visible in PR list)
  echo "$risk_label" > .eip-risk-label
  risk_badge_color="2ea043"
  risk_badge_message="${risk_tier,,}"
  case "${risk_tier,,}" in
    low)
      risk_badge_color="2ea043"   # green
      ;;
    medium)
      risk_badge_color="fb8c00"   # orange
      ;;
    high)
      risk_badge_color="d73a49"   # red
      ;;
  esac
  risk_badge_url="https://img.shields.io/badge/eip--risk-${risk_badge_message}-${risk_badge_color}?style=flat-square"

  echo "$marker"
  if [[ -n "${EIP_CALLER_BANNER_PATH:-}" && -f "${EIP_CALLER_BANNER_PATH}" && ! -L "${EIP_CALLER_BANNER_PATH}" ]]; then
    cat "${EIP_CALLER_BANNER_PATH}"
  fi
  echo "# iCode Engineering Intelligence Platform (EIP) Report"
  echo ""
  risk_badge="![${risk_label}](${risk_badge_url})"
  # The merge risk line (report.mergeRisk.enabled) is the one risk headline at the top of the comment. When report.md has it, the
  # PR risk tier badge leaves the header line and shows in the Dimensions block below; without it the badge starts the header line.
  merge_md="$(report_part block "${merge_start}" "${merge_end}")"
  merge_shown=""
  [[ -n "${merge_md//[[:space:]]/}" ]] && merge_shown=1
  summary_md=""
  if [[ -n "$python_bin" ]]; then
    summary_md="$(EIP_RISK_BADGE="$risk_badge" EIP_RISK_TIER="$risk_tier" EIP_MERGE_RISK_SHOWN="$merge_shown" EIP_MAX_TABLE_ROWS=20 py_run <<'PY'
import re

SEVERITIES = ["Blocker", "Major", "Minor", "Info"]
MESSAGE_MAX = 120
PATH_MAX = 200

def field(obj, name):
    # findings.json writes some finding properties in PascalCase and the rest in lower camel case.
    if not isinstance(obj, dict):
        return None
    value = obj.get(name)
    if value is None:
        value = obj.get(name[:1].lower() + name[1:])
    if value is None:
        value = obj.get(name[:1].upper() + name[1:])
    return value


run_summary = read_json("run-summary.json")
findings_doc = read_json("findings.json")
raw = findings_doc.get("findings")
active = [f for f in (raw if isinstance(raw, list) else []) if isinstance(f, dict) and not field(f, "IsSuppressed")]

def severity_of(f):
    value = str(field(f, "severity") or "")
    return next((s for s in SEVERITIES if s.lower() == value.lower()), "Info")

counts = {s: 0 for s in SEVERITIES}
for f in active:
    counts[severity_of(f)] += 1
by_severity = ", ".join(f"{counts[s]} {s}" for s in SEVERITIES if counts[s])

# The PR risk tier badge starts the line only when the comment has no merge risk line, so the top shows one risk headline.
parts = [] if os.environ.get("EIP_MERGE_RISK_SHOWN") else [f"**Risk:** {os.environ['EIP_RISK_BADGE']} {os.environ['EIP_RISK_TIER']}"]
# Review effort (run-summary.json 1.7): left out when the block is missing (an older summary, report.reviewEffort.enabled false) or not whole numbers in range.
effort = run_summary.get("ReviewEffort")
if isinstance(effort, dict):
    score, minutes = effort.get("Score"), effort.get("Minutes")
    if type(score) is int and 1 <= score <= 5 and type(minutes) is int and 5 <= minutes <= 240:
        parts.append(f"**Effort:** {score}/5 (~{minutes} min)")
parts.append(f"**Findings:** {by_severity or 'none'}")
gate = run_summary.get("GatePassed")
if isinstance(gate, bool):
    parts.append("**Gate:** " + ("passed" if gate else "failed"))
stamp = run_summary.get("Eip") or findings_doc.get("eip") or {}
version = str(field(stamp, "Version") or "").split("+", 1)[0]
commit = str(field(stamp, "Commit") or "")
if re.fullmatch(r"[0-9A-Za-z.-]{1,40}", version):
    label = f"EIP {version}"
    if re.fullmatch(r"[0-9a-f]{7,40}", commit):
        label += f" ({commit[:7]})"
    parts.append(label)
print(" · ".join(parts))

if active:
    try:
        max_rows = max(1, int(os.environ.get("EIP_MAX_TABLE_ROWS", "20")))
    except ValueError:
        max_rows = 20
    rank = {s: i for i, s in enumerate(SEVERITIES)}
    ordered = sorted(active, key=lambda f: (rank[severity_of(f)], str(field(f, "File") or ""), field(f, "Line") if type(field(f, "Line")) is int else 0))
    print("")
    print("| Severity | Rule | File:line | Message | Id |")
    print("|----------|------|-----------|---------|----|")
    for f in ordered[:max_rows]:
        path = str(field(f, "File") or "")
        line = field(f, "Line")
        where = md_escape(one_line(path, PATH_MAX)) if path else "—"
        if path and type(line) is int and line > 0:
            where += f":{line}"
        rule = md_escape(one_line(field(f, "Rule"), MESSAGE_MAX))
        # The finding id is the v2 fingerprint, shown only in its exact form, so a reviewer can quote it in /eip dismiss or /eip accept.
        fingerprint = field(f, "fingerprintV2")
        finding_id = f"`{fingerprint}`" if isinstance(fingerprint, str) and re.fullmatch(r"[0-9a-f]{32}", fingerprint) else "—"
        print(f"| {severity_of(f)} | {rule} | {where} | {md_escape(one_line(field(f, 'Message'), MESSAGE_MAX))} | {finding_id} |")
    if len(ordered) > max_rows:
        print("")
        print(f"…and {len(ordered) - max_rows} more in `findings.json`.")
PY
)" || summary_md=""
  fi
  if [[ -n "$summary_md" ]]; then
    printf '%s\n' "$summary_md" | sed -n '1p'
    echo ""
  elif [[ -z "${merge_shown}" ]]; then
    echo "**Risk:** ${risk_badge} ${risk_tier}"
    echo ""
  fi
  # The merge risk line (report.mergeRisk.enabled), written by the Review Host into report.md between its markers, goes right after the
  # header line, so the level and the commit it covers are the first thing a reviewer reads. The markers are not repeated in the comment.
  if [[ -n "${merge_shown}" ]]; then
    printf '%s\n\n' "${merge_md}"
  fi
  # The change type section (report.changeType.enabled), written by the Review Host into report.md between its markers, goes right
  # after the merge risk line, so the kind of change is read with the risk. The markers are not repeated in the comment.
  change_md="$(report_part block "${change_start}" "${change_end}")"
  if [[ -n "${change_md//[[:space:]]/}" ]]; then
    printf '%s\n\n' "${change_md}"
  fi
  # Explicit run link so the comment clearly reflects this run (avoids stale display).
  if [[ -n "${GITHUB_RUN_URL:-}" ]]; then
    if [[ -n "${GITHUB_RUN_ID:-}" ]]; then
      echo "**Run:** [\`${GITHUB_RUN_ID}\`](${GITHUB_RUN_URL}) (artifacts: \`findings.json\`, \`report.md\`)"
    else
      echo "**Run:** [View workflow run](${GITHUB_RUN_URL}) (artifacts: \`findings.json\`, \`report.md\`)"
    fi
    echo ""
  fi
  # The hidden marker of the last reviewed commit: the head commit and run id of this run, from the trusted event, so the next run's
  # lookup (fetch-previous-review.py) can try this run first. It is only a hint: anyone with write access can edit the comment, so
  # the lookup checks the run it names through the Actions API like any other candidate.
  if [[ "${EIP_HEAD_SHA:-}" =~ ^[0-9a-f]{40}$ && "${GITHUB_RUN_ID:-}" =~ ^[0-9]{1,20}$ ]]; then
    echo "<!-- eip-last-reviewed head=${EIP_HEAD_SHA} run=${GITHUB_RUN_ID} -->"
    echo ""
  fi
  # The "Since last review" block (report.sinceLastReview.enabled), written by the Review Host into report.md between its markers,
  # goes after the header and run link and before the findings table. The markers stay, so eip_comment_budget.py can replace the
  # block with its one-line summary when the comment is over its size budget.
  since_md="$(report_part block "${since_start}" "${since_end}")"
  if [[ -n "${since_md//[[:space:]]/}" ]]; then
    printf '%s\n%s\n%s\n\n' "${since_start}" "${since_md}" "${since_end}"
  fi
  # Findings table (lines after the header line); empty when there is no active finding.
  summary_table="$(printf '%s\n' "$summary_md" | sed -n '2,$p')"
  if [[ -n "${summary_table//[[:space:]]/}" ]]; then
    printf '%s\n' "$summary_table" | sed '/./,$!d'
    echo ""
  fi
  # The walkthrough of the changed files by area (report.walkthrough.enabled), written by the Review Host into report.md.
  walkthrough_md="$(report_part block)"
  if [[ -n "${walkthrough_md//[[:space:]]/}" ]]; then
    printf '%s\n' "$walkthrough_md"
    echo ""
  fi
  echo "<details>"
  echo "<summary>Why EIP identified this PR as <strong>${risk_tier}</strong> risk</summary>"
  echo ""
  echo "${risk_paragraph}"
  echo ""
  while IFS= read -r line; do
    [[ -z "$line" ]] && continue
    echo "- $line"
  done <<< "${risk_reasons:-}"
  echo ""
  echo "These signals are advisory by default and help reviewers prioritize where to inspect and test first."
  echo "</details>"
  echo ""
  echo "<details>"
  echo "<summary>What is EIP?</summary>"
  echo ""
  echo "**Engineering Intelligence** = policy checks, heuristics (e.g. PR size), and expectations (e.g. test-with-source). Complementary to lint, tests, E2E, and security. Not a replacement."
  echo ""
  echo "EIP is an **inspection and policy** layer that runs alongside your existing CI. It does not run your app, linters, or tests. It adds:"
  echo ""
  echo "- **Policy:** e.g. policy file present, severity thresholds."
  echo "- **Heuristics:** e.g. PR size (file count), risk signals."
  echo "- **Expectations:** e.g. when UI source changes, a test file change is expected."
  echo "- **Secret-in-diff scan** and **architecture boundary** checks (e.g. no forbidden imports in app code)."
  echo ""
  echo "Findings are advisory by default. This check complements lint, unit tests, end-to-end tests, security scanners and your CI pipelines."
  echo "</details>"
  echo ""
  # A section that holds only white space is treated as absent here too, so report.md follows as it is.
  if [[ -n "${walkthrough_md//[[:space:]]/}" ]]; then
    rest_md="$(report_part rest)"
  else
    rest_md="$(cat report.md)"
  fi
  if [[ -n "${since_md//[[:space:]]/}" ]]; then
    rest_md="$(printf '%s\n' "${rest_md}" | report_part rest "${since_start}" "${since_end}")"
  fi
  if [[ -n "${merge_shown}" ]]; then
    rest_md="$(printf '%s\n' "${rest_md}" | report_part rest "${merge_start}" "${merge_end}")"
    # The PR risk tier is one input to the merge risk: the "**Risk tier:**" line of the first Dimensions block, when it names the same
    # tier as the badge, becomes the badge and the tier with that note, ending in a full stop. A blank line follows it when the next
    # line has text (the "**Risk score:**" line), so the two do not run into one line. Any other line, and a report without the
    # block, stays as it is.
    rest_md="$(printf '%s\n' "${rest_md}" | EIP_TIER_LINE="**PR risk tier:** ${risk_badge} ${risk_tier}, one input to the merge risk above." \
      EIP_TIER="${risk_tier}" awk '
      BEGIN { want = "**Risk tier:** " ENVIRON["EIP_TIER"] }
      {
        key = $0; sub(/\r$/, "", key)
        if (gap) { if (key != "") print ""; gap = 0 }
        if (!done && key == "<summary><strong>Dimensions</strong></summary>") inside = 1
        else if (inside && key == "</details>") { inside = 0; done = 1 }
        else if (inside && !done && tolower(key) == tolower(want)) { print ENVIRON["EIP_TIER_LINE"]; inside = 0; done = 1; gap = 1; next }
        print
      }')"
  fi
  if [[ -n "${change_md//[[:space:]]/}" ]]; then
    rest_md="$(printf '%s\n' "${rest_md}" | report_part rest "${change_start}" "${change_end}")"
  fi
  printf '%s\n' "${rest_md}"
  echo ""
} > pr-comment.md
# A keyed comment carries no "EIP Review Report": EIP 1.7.0 and earlier take any bot comment with that text for their own
# comment, so a review of such a release would overwrite or delete it. The report title line becomes "# EIP review (<key>)",
# and any other occurrence becomes "EIP review report" (eip_comment_marker.without_legacy_signature does the same). The key is
# validated above (letters, digits and '-'), so it is safe in the sed replacement. Those releases also take any comment that
# contains the default marker, and a finding's file path reaches report.md as a code span that keeps "<", so after the first
# line every "<!-- REVIEW_HOST_REPORT" (the default marker and the marker of any key) becomes "&lt;!-- REVIEW_HOST_REPORT".
if [[ -n "${comment_key}" ]]; then
  sed -i -e "s/^# EIP Review Report\r\{0,1\}\$/# EIP review (${comment_key})/" -e 's/EIP Review Report/EIP review report/g' \
    -e '2,$ s/<!-- REVIEW_HOST_REPORT/\&lt;!-- REVIEW_HOST_REPORT/g' pr-comment.md
fi
# Keep the comment under the GitHub comment limit: a long Findings list is cut at a whole finding, with one line that counts the
# rest (eip_comment_budget.py). A comment within the budget is left as it is, and report.md is never changed.
if [[ -n "$python_bin" ]]; then
  "$python_bin" -I "${script_dir}/eip_comment_budget.py" pr-comment.md
fi
