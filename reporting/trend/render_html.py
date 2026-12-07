"""Render the trend report data as one static, self-contained HTML page (Python 3 standard library only).

The page has no script, no external stylesheet, font or image, and no inline style attributes. Its
Content-Security-Policy meta tag allows only the single inline style block, by SHA-256 hash. Every value
from a run artefact is shortened, stripped of control characters and HTML-escaped before it is written.
Charts are inline SVG whose dimensions come from integers computed here.
"""
import base64
import hashlib
import html

from aggregate import DEGRADED_REASONS, SKIP_REASONS
from outcomes import EXCLUDE_REASONS
from render_markdown import clean

STYLE = """
:root { color-scheme: light dark; --fg: #1f2328; --bg: #ffffff; --muted: #59636e; --line: #d1d9e0;
  --pass: #0072b2; --fail: #d55e00; --bar: #56667a; }
@media (prefers-color-scheme: dark) { :root { --fg: #e6edf3; --bg: #0d1117; --muted: #9198a1;
  --line: #3d444d; --pass: #56b4e9; --fail: #e69f00; --bar: #8b98a8; } }
body { margin: 0 auto; max-width: 62rem; padding: 1.5rem 1rem 3rem; background: var(--bg); color: var(--fg);
  font: 16px/1.5 system-ui, sans-serif; }
h1 { font-size: 1.6rem; margin: 0 0 .25rem; }
h2 { font-size: 1.2rem; margin: 2rem 0 .5rem; border-bottom: 1px solid var(--line); padding-bottom: .25rem; }
p, caption { color: var(--muted); }
caption { text-align: left; padding: .25rem 0; }
table { border-collapse: collapse; width: 100%; margin: .5rem 0 1rem; }
th, td { text-align: left; padding: .3rem .6rem; border-bottom: 1px solid var(--line); vertical-align: top; }
td.n, th.n { text-align: right; font-variant-numeric: tabular-nums; }
td.t { font-family: ui-monospace, monospace; font-size: .9rem; overflow-wrap: anywhere; }
.tiles { display: flex; flex-wrap: wrap; gap: .75rem; margin: 1rem 0; }
.tile { border: 1px solid var(--line); border-radius: 6px; padding: .5rem .9rem; min-width: 8rem; }
.tile b { display: block; font-size: 1.5rem; color: var(--fg); }
.tile span { color: var(--muted); font-size: .85rem; }
svg { max-width: 100%; height: auto; }
svg text { fill: var(--fg); font: 12px system-ui, sans-serif; }
.pass { fill: var(--pass); } .fail { fill: var(--fail); } .bar { fill: var(--bar); }
"""

STYLE_HASH = "sha256-" + base64.b64encode(hashlib.sha256(STYLE.encode("utf-8")).digest()).decode("ascii")
CSP = ("default-src 'none'; style-src '{}'; img-src data:; base-uri 'none'; form-action 'none'"
       .format(STYLE_HASH))


def esc(value, limit=120):
    return html.escape(clean(value, limit), quote=True)


def pct(value):
    return "&ndash;" if value is None else "{:.1f}%".format(value)


def table(caption, headers, rows, numeric=(), text=()):
    """Return a table. headers are literal; rows hold already-escaped cell strings."""
    out = ["<table>", "<caption>{}</caption>".format(html.escape(caption)), "<thead><tr>"]
    for index, head in enumerate(headers):
        out.append('<th scope="col"{}>{}</th>'.format(' class="n"' if index in numeric else "", html.escape(head)))
    out.append("</tr></thead><tbody>")
    for row in rows:
        out.append("<tr>")
        for index, value in enumerate(row):
            css = ' class="n"' if index in numeric else (' class="t"' if index in text else "")
            out.append("<td{}>{}</td>".format(css, value))
        out.append("</tr>")
    out.append("</tbody></table>")
    return "\n".join(out)


def week_chart(weeks):
    """Stacked bars per week: passed runs and failed runs. A table below carries the same numbers."""
    if not weeks:
        return ""
    peak = max(w["runs"] for w in weeks) or 1
    slot, height, top, label = 56, 140, 12, 32
    width = slot * len(weeks) + 8
    parts = ['<svg role="img" aria-label="Runs per week, passed and failed" viewBox="0 0 {} {}" width="{}">'
             .format(width, height + top + label, width)]
    for index, w in enumerate(weeks):
        x = 8 + index * slot
        passed_h = round(height * w["passed"] / peak)
        failed_h = round(height * w["failed"] / peak)
        base = top + height
        if passed_h:
            parts.append('<rect class="pass" x="{}" y="{}" width="36" height="{}"><title>{}: {} passed</title></rect>'
                         .format(x, base - passed_h, passed_h, esc(w["weekStart"], 10), w["passed"]))
        if failed_h:
            parts.append('<rect class="fail" x="{}" y="{}" width="36" height="{}"><title>{}: {} failed</title></rect>'
                         .format(x, base - passed_h - failed_h, failed_h, esc(w["weekStart"], 10), w["failed"]))
        parts.append('<text x="{}" y="{}" text-anchor="middle">{}</text>'.format(x + 18, base + 14, esc(w["weekStart"][5:], 5)))
    parts.append("</svg>")
    return "\n".join(parts)


def bar_chart(label, rows, key):
    """Horizontal bars for the top rows. Names are text elements, so they are escaped like any text."""
    if not rows:
        return ""
    peak = max(r["findings"] for r in rows) or 1
    row_h, name_w, bar_w = 22, 260, 280
    parts = ['<svg role="img" aria-label="{}" viewBox="0 0 {} {}" width="{}">'.format(
        html.escape(label, quote=True), name_w + bar_w + 60, row_h * len(rows) + 4, name_w + bar_w + 60)]
    for index, row in enumerate(rows):
        y = 2 + index * row_h
        length = max(1, round(bar_w * row["findings"] / peak))
        parts.append('<text x="{}" y="{}" text-anchor="end">{}</text>'.format(name_w, y + 14, esc(row[key], 36)))
        parts.append('<rect class="bar" x="{}" y="{}" width="{}" height="{}"/>'.format(name_w + 6, y + 2, length, row_h - 8))
        parts.append('<text x="{}" y="{}">{}</text>'.format(name_w + 12 + length, y + 14, row["findings"]))
    parts.append("</svg>")
    return "\n".join(parts)


def rate(value, low):
    return pct(value) + (" (few)" if low and value is not None else "")


def outcomes_html(out):
    """HTML fragments for the per-finding outcomes section."""
    prs, found = out["pullRequests"], out["findings"]
    parts = ["<h2>Per-finding outcomes</h2>"]
    if prs["seen"] == 0:
        parts.append("<p>No pull request data was found. <code>fetch</code> records it beside each run; a folder "
                     "of runs that you collected yourself needs a <code>run-meta.json</code> in each run folder.</p>")
        return parts
    parts.append(table("Per-finding outcomes", ["Measure", "Value"], [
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
        ["Present-at-merge rate", rate(found["presentAtMergeRate"], found["lowSample"])]], numeric=(1,)))
    parts.append("<p>Rates cover the {} findings of merged and closed pull requests. The fix rate is the share "
                 "that was absent from the last review. It is a proxy, not precision: a finding also disappears "
                 "when its code is removed or a rule is changed. A rate marked (few) rests on fewer than 5 "
                 "findings.</p>".format(found["settled"]))
    if prs["v1Only"] or prs["singleRun"]:
        parts.append("<p>Pull requests matched by the line-dependent fingerprint: {}. Pull requests with a single "
                     "run: {}.</p>".format(prs["v1Only"], prs["singleRun"]))
    if out["rules"]["top"]:
        parts.append(table("Outcomes per rule",
                           ["Rule", "Raised", "Fixed", "Suppressed", "At merge", "At close", "Open or unknown",
                            "Advisory", "Fix rate", "Suppression rate"],
                           [[esc(r["rule"]), r["raised"], r["fixed"], r["suppressed"], r["presentAtMerge"],
                             r["presentAtClose"], r["unsettled"], r["advisory"], rate(r["fixRate"], r["lowSample"]),
                             rate(r["suppressionRate"], r["lowSample"])] for r in out["rules"]["top"]],
                           numeric=(1, 2, 3, 4, 5, 6, 7, 8, 9), text=(0,)))
    if prs["excluded"]:
        parts.append(table("Pull requests left out", ["Reason", "Pull requests"],
                           [[html.escape(EXCLUDE_REASONS[e["reason"]]), e["pullRequests"]] for e in prs["excluded"]],
                           numeric=(1,)))
    return parts


def rule_health_html(health, outcomes_seen):
    """HTML fragments for the rule-health section."""
    parts = ["<h2>Rule health</h2>"]
    if not health["rows"]:
        parts.append("<p>{}</p>".format(
            "No rule has findings in a merged or closed pull request yet, so there is nothing to rate."
            if outcomes_seen else "No pull request data was found, so there is nothing to rate."))
        return parts
    parts.append(table("Rule health",
                       ["Rule", "Findings", "Pull requests", "Suppressed", "Fixed", "Present at merge", "Hint"],
                       [[esc(r["rule"]), r["findings"], r["pullRequests"], pct(r["suppressedShare"]),
                         pct(r["fixedShare"]), pct(r["presentAtMergeShare"]),
                         html.escape(r["hintText"]) or "&ndash;"] for r in health["rows"]],
                       numeric=(1, 2, 3, 4, 5), text=(0,)))
    parts.append("<p>Findings are those of merged and closed pull requests. The shares are of those findings. A hint "
                 "needs at least {} findings of a rule from at least {} pull requests; a rule with less reads "
                 "&ldquo;too little data&rdquo;.</p>".format(health["minFindings"], health["minPullRequests"]))
    if health["truncated"]:
        parts.append("<p>Showing the {} rules with the most findings of {}.</p>".format(
            len(health["rows"]), health["distinct"]))
    return parts


def render(report, title="EIP trend report", repository=None):
    """Return the complete HTML document for the aggregate data."""
    runs, gate = report["runs"], report["gate"]
    window = "the last {} days".format(report["windowDays"]) if report["windowDays"] else "all downloaded runs"
    out = [
        "<!DOCTYPE html>",
        '<html lang="en-GB">',
        "<head>",
        '<meta charset="utf-8">',
        '<meta http-equiv="Content-Security-Policy" content="{}">'.format(html.escape(CSP, quote=True)),
        '<meta name="viewport" content="width=device-width, initial-scale=1">',
        "<title>{}</title>".format(html.escape(title)),
        "<style>{}</style>".format(STYLE),
        "</head>",
        "<body>",
        "<main>",
        "<h1>{}</h1>".format(html.escape(title)),
    ]
    if repository:
        out.append("<p>Repository: {}</p>".format(esc(repository)))
    out.append("<p>Generated {} from {} of {} runs ({}).</p>".format(
        esc(report["generatedAt"], 20), runs["analysed"], runs["seen"], window))

    if runs["analysed"] == 0:
        out.append("<p>No run summaries were found in this window. Check that the review workflow ran and that "
                   "its artefacts are still retained.</p>")
    else:
        tiles = [("Runs", runs["analysed"]), ("Gate pass rate", pct(gate["passRate"])),
                 ("Active findings", report["rules"]["total"]), ("Suppressed", report["suppression"]["suppressed"])]
        out.append('<div class="tiles">' + "".join(
            '<div class="tile"><b>{}</b><span>{}</span></div>'.format(value, html.escape(name))
            for name, value in tiles) + "</div>")

        out.append("<h2>Gate result by week</h2>")
        out.append(week_chart(report["weeks"]))
        out.append(table("Gate result by week (weeks start on Monday, UTC)",
                         ["Week starting", "Runs", "Passed", "Failed", "Pass rate", "Active findings"],
                         [[esc(w["weekStart"], 10), w["runs"], w["passed"], w["failed"], pct(w["passRate"]),
                           w["activeFindings"]] for w in report["weeks"]], numeric=(1, 2, 3, 4, 5)))

        out.append("<h2>Risk tiers</h2>")
        out.append(table("Runs by risk tier", ["Tier", "Runs", "Average score"],
                         [[esc(t["tier"], 32), t["runs"], "&ndash;" if t["averageScore"] is None else t["averageScore"]]
                          for t in report["riskTiers"]], numeric=(1, 2)))

        if report["severities"]:
            out.append("<h2>Active findings by severity</h2>")
            out.append(table("Active findings by severity", ["Severity", "Findings"],
                             [[esc(s["severity"], 32), s["findings"]] for s in report["severities"]], numeric=(1,)))

        rules = report["rules"]
        out.append("<h2>Top rules</h2>")
        if rules["top"]:
            out.append("<p>{} distinct rules, {} active findings.</p>".format(rules["distinct"], rules["total"]))
            out.append(bar_chart("Active findings per rule", rules["top"], "rule"))
            out.append(table("Top rules", ["Rule", "Findings", "Runs affected"],
                             [[esc(r["rule"]), r["findings"], r["runs"]] for r in rules["top"]],
                             numeric=(1, 2), text=(0,)))
        else:
            out.append("<p>No active findings.</p>")

        files = report["files"]
        out.append("<h2>Top files</h2>")
        if files["top"]:
            out.append("<p>{} distinct files, {} active findings.{}</p>".format(
                files["distinct"], files["total"],
                " {} runs have no findings detail, so their files come from the run summary's own top-file list."
                .format(files["partialRuns"]) if files["partialRuns"] else ""))
            out.append(bar_chart("Active findings per file", files["top"], "file"))
            out.append(table("Top files", ["File", "Findings", "Runs affected"],
                             [[esc(f["file"]), f["findings"], f["runs"]] for f in files["top"]],
                             numeric=(1, 2), text=(0,)))
        else:
            out.append("<p>No active findings in files.</p>")

        sup = report["suppression"]
        out.append("<h2>Suppressions and advisory findings</h2>")
        out.append(table("Suppressions and advisory findings", ["Measure", "Value"], [
            ["Suppressed findings", sup["suppressed"]], ["Advisory active findings", sup["advisory"]],
            ["Gating active findings", sup["gating"]], ["Runs with findings detail", sup["detailRuns"]]],
            numeric=(1,)))
        out.append("<p>Advisory and gating counts cover the runs with findings detail only.</p>")
        if sup["suppressedBySource"]:
            out.append(table("Suppressed findings by source", ["Source", "Findings"],
                             [[esc(s["source"], 64), s["findings"]] for s in sup["suppressedBySource"]], numeric=(1,)))

        ai = report["ai"]
        out.append("<h2>AI review</h2>")
        out.append(table("AI review status per run", ["Status", "Runs"],
                         [[esc(s["status"], 32), s["runs"]] for s in ai["status"]], numeric=(1,)))
        if ai["reasons"]:
            out.append(table("Reasons for skipped and failed AI reviews", ["Status", "Reason", "Runs"],
                             [[esc(r["status"], 32), esc(r["reason"], 64), r["runs"]] for r in ai["reasons"]],
                             numeric=(2,)))
        if ai["cost"]:
            out.append(table("Estimated AI cost", ["Currency", "Estimated cost", "Runs with a cost"],
                             [[esc(c["currency"], 8), esc(c["total"], 24), c["runs"]] for c in ai["cost"]],
                             numeric=(1, 2)))
        out.append("<p>Tokens: {} in, {} out.</p>".format(ai["inputTokens"], ai["outputTokens"]))

        base = report["baseline"]
        if base["runs"]:
            out.append("<h2>Baseline comparison</h2>")
            out.append(table("Findings against the baseline, over {} runs".format(base["runs"]),
                             ["Measure", "Findings"],
                             [["New", base["new"]], ["Existing", base["existing"]]],
                             numeric=(1,)))
            out.append("<p>The baseline is the findings already on the default branch. Each run counts the findings in "
                       "the files its pull request touched, and a pull request with several runs counts once per run. "
                       "New: findings in those files that are not on the baseline. Existing: findings that are. "
                       "No EIP report counts the baseline findings that pull requests fixed. Per-finding outcomes "
                       "shows what happened to findings that pull requests raised; it leaves out findings already on "
                       "the baseline.</p>")

        out += outcomes_html(report["outcomes"])
        out += rule_health_html(report["ruleHealth"], report["outcomes"]["pullRequests"]["seen"] > 0)

    if runs["skipped"] or runs["summaryOnly"]:
        out.append("<h2>Data quality</h2>")
        rows = [[html.escape(SKIP_REASONS[s["reason"]]), "skipped", s["runs"]] for s in runs["skipped"]]
        rows += [[html.escape(DEGRADED_REASONS[s["reason"]]), "summary only", s["runs"]] for s in runs["summaryOnly"]]
        out.append(table("Runs skipped or read from the run summary alone", ["Reason", "Effect", "Runs"], rows,
                         numeric=(2,)))

    out += ["</main>", "</body>", "</html>", ""]
    return "\n".join(out)
