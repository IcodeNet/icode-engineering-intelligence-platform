"""Render the trend report data as GitHub-flavoured Markdown (Python 3 standard library only).

Every value that comes from a run artefact (rule ids, file paths, reason codes, currencies, repository
names) is untrusted. ``code()`` is the only way such a value reaches the output: control and format
characters are replaced, the text is shortened, backticks and pipes are neutralised and the result sits
in an inline code span, where Markdown, HTML, @mentions, issue references and autolinks are not
interpreted. Numbers are formatted from integers and decimals.
"""
import unicodedata

from aggregate import DEGRADED_REASONS, SKIP_REASONS
from outcomes import EXCLUDE_REASONS

MAX_CELL = 120
MAX_BODY_BYTES = 60000


def clean(text, limit=MAX_CELL):
    """Replace control, format and line-separator characters with spaces, collapse spaces, shorten."""
    text = str(text)
    replaced = "".join(
        " " if unicodedata.category(ch) in ("Cc", "Cf", "Zl", "Zp", "Cs", "Co", "Cn") else ch for ch in text
    )
    replaced = " ".join(replaced.split())
    if len(replaced) > limit:
        replaced = replaced[: limit - 1] + "…"
    return replaced


def code(text, limit=MAX_CELL):
    """Return text as a safe inline code span for a paragraph, list item or table cell."""
    value = clean(text, limit).replace("`", "'").replace("|", "\\|")
    return "`" + value + "`" if value else "(none)"


def cell(value):
    return "–" if value is None else str(value)


def pct(value):
    return "–" if value is None else "{:.1f}%".format(value)


def table(headers, rows):
    lines = ["| " + " | ".join(headers) + " |", "|" + "|".join(" --- " for _ in headers) + "|"]
    for row in rows:
        lines.append("| " + " | ".join(str(c) for c in row) + " |")
    return lines


def rate(value, low):
    return pct(value) + (" (few)" if low and value is not None else "")


def outcomes_lines(out):
    """Markdown lines for the per-finding outcomes section."""
    prs, found = out["pullRequests"], out["findings"]
    lines = ["## Per-finding outcomes", ""]
    if prs["seen"] == 0:
        lines += ["No pull request data was found. `fetch` records it beside each run; a folder of runs that you "
                  "collected yourself needs a `run-meta.json` in each run folder.", ""]
        return lines
    lines += table(["Measure", "Value"], [
        ["Pull requests with outcomes", prs["analysed"]],
        ["Merged", prs["merged"]], ["Closed without merge", prs["closed"]],
        ["Open", prs["open"]], ["State unknown", prs["unknown"]],
        ["Findings tracked", found["raised"]],
        ["Fixed", found["fixed"]], ["Suppressed", found["suppressed"]],
        ["Present at merge", found["presentAtMerge"]], ["Present at close", found["presentAtClose"]],
        ["In open or unknown pull requests", found["unsettled"]],
        ["Advisory (included above)", found["advisory"]],
        ["Already on the baseline (not tracked)", found["existingExcluded"]],
        ["Fix rate", rate(found["fixRate"], found["lowSample"])],
        ["Suppression rate", rate(found["suppressionRate"], found["lowSample"])],
        ["Present-at-merge rate", rate(found["presentAtMergeRate"], found["lowSample"])],
    ])
    lines.append("")
    lines.append("Rates cover the {} findings of merged and closed pull requests. The fix rate is the share that "
                 "was absent from the last review. It is a proxy, not precision: a finding also disappears when "
                 "its code is removed or a rule is changed. A rate marked (few) rests on fewer than 5 findings."
                 .format(found["settled"]))
    if prs["v1Only"] or prs["singleRun"]:
        lines.append("")
        lines.append("Pull requests matched by the line-dependent fingerprint: {}. Pull requests with a single run: {}."
                     .format(prs["v1Only"], prs["singleRun"]))
    lines.append("")
    if out["rules"]["top"]:
        lines += table(["Rule", "Raised", "Fixed", "Suppressed", "At merge", "At close", "Open or unknown",
                        "Advisory", "Fix rate", "Suppression rate"],
                       [[code(r["rule"]), r["raised"], r["fixed"], r["suppressed"], r["presentAtMerge"],
                         r["presentAtClose"], r["unsettled"], r["advisory"], rate(r["fixRate"], r["lowSample"]),
                         rate(r["suppressionRate"], r["lowSample"])] for r in out["rules"]["top"]])
        lines.append("")
    if prs["excluded"]:
        lines += table(["Reason", "Pull requests"],
                       [[EXCLUDE_REASONS[e["reason"]], e["pullRequests"]] for e in prs["excluded"]])
        lines.append("")
    return lines


def rule_health_lines(health, outcomes_seen):
    """Markdown lines for the rule-health section."""
    lines = ["## Rule health", ""]
    if not health["rows"]:
        lines += ["No rule has findings in a merged or closed pull request yet, so there is nothing to rate."
                  if outcomes_seen else
                  "No pull request data was found, so there is nothing to rate.", ""]
        return lines
    lines += table(["Rule", "Findings", "Pull requests", "Suppressed", "Fixed", "Present at merge", "Hint"],
                   [[code(r["rule"]), r["findings"], r["pullRequests"], pct(r["suppressedShare"]), pct(r["fixedShare"]),
                     pct(r["presentAtMergeShare"]), r["hintText"] or "–"] for r in health["rows"]])
    lines.append("")
    lines.append("Findings are those of merged and closed pull requests. The shares are of those findings. A hint "
                 "needs at least {} findings of a rule from at least {} pull requests; a rule with less reads "
                 "\"too little data\".".format(health["minFindings"], health["minPullRequests"]))
    if health["truncated"]:
        lines.append("")
        lines.append("Showing the {} rules with the most findings of {}.".format(len(health["rows"]), health["distinct"]))
    lines.append("")
    return lines


def render(report, title="EIP trend report", repository=None):
    """Return the Markdown report for the aggregate data."""
    runs = report["runs"]
    gate = report["gate"]
    lines = ["# " + title, ""]
    if repository:
        lines += ["Repository: " + code(repository), ""]
    window = "the last {} days".format(report["windowDays"]) if report["windowDays"] else "all downloaded runs"
    lines.append("Generated {} from {} of {} runs ({}).".format(
        report["generatedAt"], runs["analysed"], runs["seen"], window))
    lines.append("")

    if runs["analysed"] == 0:
        lines += ["No run summaries were found in this window. Check that the review workflow ran and that its "
                  "artefacts are still retained.", ""]
    else:
        lines += table(["Measure", "Value"], [
            ["Runs analysed", runs["analysed"]],
            ["Gate passed", gate["passed"]],
            ["Gate failed", gate["failed"]],
            ["Gate pass rate", pct(gate["passRate"])],
            ["Active findings", report["rules"]["total"]],
            ["Suppressed findings", report["suppression"]["suppressed"]],
        ])
        lines.append("")

        lines += ["## Gate result by week", ""]
        lines += table(["Week starting (Monday, UTC)", "Runs", "Passed", "Failed", "Pass rate", "Active findings"],
                       [[w["weekStart"], w["runs"], w["passed"], w["failed"], pct(w["passRate"]),
                         w["activeFindings"]] for w in report["weeks"]])
        lines.append("")

        lines += ["## Risk tiers", ""]
        lines += table(["Tier", "Runs", "Average score"],
                       [[code(t["tier"], 32), t["runs"], cell(t["averageScore"])] for t in report["riskTiers"]])
        lines.append("")

        if report["severities"]:
            lines += ["## Active findings by severity", ""]
            lines += table(["Severity", "Findings"],
                           [[code(s["severity"], 32), s["findings"]] for s in report["severities"]])
            lines.append("")

        rules = report["rules"]
        lines += ["## Top rules", ""]
        if rules["top"]:
            lines.append("{} distinct rules, {} active findings.".format(rules["distinct"], rules["total"]))
            lines.append("")
            lines += table(["Rule", "Findings", "Runs affected"],
                           [[code(r["rule"]), r["findings"], r["runs"]] for r in rules["top"]])
        else:
            lines.append("No active findings.")
        lines.append("")

        files = report["files"]
        lines += ["## Top files", ""]
        if files["top"]:
            lines.append("{} distinct files, {} active findings.".format(files["distinct"], files["total"]))
            if files["partialRuns"]:
                lines.append("{} runs have no findings detail, so their files come from the run summary's "
                             "own top-file list.".format(files["partialRuns"]))
            lines.append("")
            lines += table(["File", "Findings", "Runs affected"],
                           [[code(f["file"]), f["findings"], f["runs"]] for f in files["top"]])
        else:
            lines.append("No active findings in files.")
        lines.append("")

        sup = report["suppression"]
        lines += ["## Suppressions and advisory findings", ""]
        lines += table(["Measure", "Value"], [
            ["Suppressed findings", sup["suppressed"]],
            ["Advisory active findings", sup["advisory"]],
            ["Gating active findings", sup["gating"]],
            ["Runs with findings detail", sup["detailRuns"]],
        ])
        lines.append("")
        lines.append("Advisory and gating counts cover the runs with findings detail only.")
        lines.append("")
        if sup["suppressedBySource"]:
            lines += table(["Suppression source", "Findings"],
                           [[code(s["source"], 64), s["findings"]] for s in sup["suppressedBySource"]])
            lines.append("")

        ai = report["ai"]
        lines += ["## AI review", ""]
        lines += table(["Status", "Runs"], [[code(s["status"], 32), s["runs"]] for s in ai["status"]])
        lines.append("")
        if ai["reasons"]:
            lines += table(["Status", "Reason", "Runs"],
                           [[code(r["status"], 32), code(r["reason"], 64), r["runs"]] for r in ai["reasons"]])
            lines.append("")
        if ai["cost"]:
            lines += table(["Currency", "Estimated cost", "Runs with a cost"],
                           [[code(c["currency"], 8), c["total"], c["runs"]] for c in ai["cost"]])
            lines.append("")
        lines.append("Tokens: {} in, {} out.".format(ai["inputTokens"], ai["outputTokens"]))
        lines.append("")

        base = report["baseline"]
        if base["runs"]:
            lines += ["## Baseline comparison", ""]
            lines += table(["Measure", "Findings"], [["New", base["new"]], ["Existing", base["existing"]]])
            lines.append("")
            lines.append("Totals over {} runs that compared against a baseline (the findings already on the default "
                         "branch). Each run counts the findings in the files its pull request touched, and a pull "
                         "request with several runs counts once per run. New: findings in those files that are not on "
                         "the baseline. Existing: findings that are. No EIP report counts the baseline findings that "
                         "pull requests fixed. Per-finding outcomes shows what happened to findings that pull requests "
                         "raised; it leaves out findings already on the baseline.".format(base["runs"]))
            lines.append("")

        lines += outcomes_lines(report["outcomes"])

    if runs["skipped"] or runs["summaryOnly"]:
        lines += ["## Data quality", ""]
        rows = [[SKIP_REASONS[s["reason"]], "skipped", s["runs"]] for s in runs["skipped"]]
        rows += [[DEGRADED_REASONS[s["reason"]], "summary only", s["runs"]] for s in runs["summaryOnly"]]
        lines += table(["Reason", "Effect", "Runs"], rows)
        lines.append("")

    # Last, so that the 60,000-byte cut of an issue body removes rule-health rows before it removes Data quality.
    if runs["analysed"] != 0:
        lines += rule_health_lines(report["ruleHealth"], report["outcomes"]["pullRequests"]["seen"] > 0)

    body = "\n".join(lines).rstrip() + "\n"
    raw = body.encode("utf-8")
    if len(raw) > MAX_BODY_BYTES:
        body = raw[:MAX_BODY_BYTES].decode("utf-8", "ignore").rsplit("\n", 1)[0] + "\n"
    return body
