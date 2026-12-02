"""Render the delivery metrics data as Markdown and as one static HTML page (Python 3 standard library only).

Escaping follows the trend report: a value that does not come from this module (the repository name and the
deployment environment from a caller's file) reaches Markdown only through ``render_markdown.code`` and HTML
only through ``render_html.esc``. Numbers are formatted here. The HTML page has no script, no external
resource and no inline style attribute, and uses the trend report's style block and Content-Security-Policy.
"""
import html
import re

import render_html
from aggregate import SKIP_REASONS
from render_markdown import clean, code, pct, table as md_table

MAX_BODY_BYTES = 60000
STATUS_TEXT = {"covered": "Covered", "proxy": "Proxy only", "not covered": "Not covered"}


MARKDOWN_SPECIAL = re.compile(r"([\\`*_\[\]<>|#&~@!()])")


def heading(text):
    """A one-line Markdown heading text: control characters become spaces and Markdown characters are escaped."""
    return MARKDOWN_SPECIAL.sub(r"\\\1", clean(text, 120)) or "Delivery metrics"


def num(value):
    return "–" if value is None else ("{:g}".format(value))


def hnum(value):
    return "&ndash;" if value is None else "{:g}".format(value)


def measure_rows(report, cell):
    """Rows of the distribution table: Measure, Median, 90th percentile, Samples."""
    lead, review = report["leadTimeHours"], report["firstReviewHours"]
    size, found = report["size"], report["findingsPerPullRequest"]
    return [
        ["Pull request lead time (hours, opened to merged)", cell(lead["median"]), cell(lead["p90"]), lead["samples"]],
        ["Time to first review (hours)", cell(review["median"]), cell(review["p90"]), review["samples"]],
        ["Pull request size (lines changed)", cell(size["lines"]["median"]), cell(size["lines"]["p90"]), size["lines"]["samples"]],
        ["Pull request size (files)", cell(size["files"]["median"]), cell(size["files"]["p90"]), size["files"]["samples"]],
        ["Findings per pull request (active, last run)", cell(found["median"]), cell(found["p90"]), found["samples"]],
    ]


def rate_rows(report, cell):
    merge, gate, sup = report["mergeRate"], report["gate"], report["suppression"]
    return [
        ["Merge rate", cell(merge["rate"], True), "{} merged of {} closed".format(merge["merged"], merge["closed"])],
        ["Gate pass rate", cell(gate["passRate"], True), "{} passed of {} runs".format(gate["passed"], gate["runs"])],
        ["Suppression rate", cell(sup["rate"], True),
         "{} suppressed of {} findings in the last run of {} pull requests".format(sup["suppressed"], sup["findings"], sup["pullRequests"])],
    ]


def week_rows(report, cell, text):
    rows = []
    for w in report["weeks"]:
        row = [text(w["weekStart"]), w["merged"], w["closedUnmerged"], cell(w["mergeRate"], True),
               cell(w["leadTimeHours"]["median"]), cell(w["leadTimeHours"]["p90"]),
               cell(w["firstReviewHours"]["median"]), cell(w["sizeLines"]["median"]),
               w["runs"], cell(w["gatePassRate"], True)]
        if report["deliveryEvents"]["deploymentsProvided"]:
            row.append(w.get("deployments", 0))
        rows.append(row)
    return rows


def week_headers(report):
    heads = ["Week starting (Monday, UTC)", "Merged", "Closed unmerged", "Merge rate", "Lead time median (h)",
             "Lead time p90 (h)", "First review median (h)", "Size median (lines)", "Runs", "Gate pass rate"]
    if report["deliveryEvents"]["deploymentsProvided"]:
        heads.append("Deployments")
    return heads


def events_rows(report):
    ev = report["deliveryEvents"]
    rows = []
    if ev["deployments"]:
        d = ev["deployments"]
        rows += [["Deployments to the environment", d["total"]], ["Successful", d["succeeded"]], ["Failed", d["failed"]],
                 ["Successful deployments per week", num(d["perWeek"])], ["Entries left out as invalid", d["invalid"]]]
        if "causedFailure" in d:
            rows.append(["Deployments with a failure or a linked incident", d["causedFailure"]])
    if ev["incidents"]:
        i = ev["incidents"]
        rows += [["Incidents in the window", i["inWindow"]], ["Linked to a deployment in the window", i["linkedToDeployments"]],
                 ["Not linked", i["notLinked"]], ["Incident entries left out as invalid", i["invalid"]]]
    return rows


def quality_rows(report):
    prs = report["pullRequests"]
    rows = [[e["reason"], e["pullRequests"]] for e in prs["excluded"]]
    return prs, rows


def render_markdown(report, title="Delivery metrics", repository=None):
    def cell(value, percent=False):
        return pct(value) if percent else num(value)

    prs, ev = report["pullRequests"], report["deliveryEvents"]
    lines = ["# " + heading(title), ""]
    if repository:
        lines += ["Repository: " + code(repository), ""]
    window = "the last {} days".format(report["windowDays"])
    lines.append("Generated {} from {} closed pull requests ({} merged, {} closed without merge) and {} run summaries ({})."
                 .format(report["generatedAt"], prs["analysed"], prs["merged"], prs["closedUnmerged"],
                         report["runs"]["analysed"], window))
    lines.append("")
    if prs["analysed"] == 0:
        lines += ["No closed pull requests by people were found in this window.", ""]
    lines += ["## Flow", ""]
    lines += md_table(["Measure", "Median", "90th percentile", "Samples"], measure_rows(report, cell))
    lines += [""]
    lines += md_table(["Rate", "Value", "Basis"], rate_rows(report, cell))
    lines += ["",
              "Medians and 90th percentiles use the nearest-rank method. Time to first review covers pull requests that "
              "have a review by someone other than the author: {} of {} pull requests whose reviews were read. "
              "Findings and suppressions come from the last review run of each pull request.".format(
                  report["firstReviewHours"]["samples"], report["firstReviewHours"]["checked"]), ""]

    lines += ["## Pull request size", ""]
    lines += md_table(["Size", "Up to (lines)", "Pull requests"],
                      [[b["bucket"], b["upToLines"] if b["upToLines"] is not None else "over 1000", b["pullRequests"]]
                       for b in report["size"]["buckets"]])
    lines.append("")

    lines += ["## By week", ""]
    if report["weeks"]:
        lines += md_table(week_headers(report), week_rows(report, cell, str))
    else:
        lines.append("No weeks to show.")
    lines += ["", "Pull request measures belong to the week the pull request closed. Run measures belong to the week of the run.", ""]

    lines += ["## DORA keys", ""]
    lines += md_table(["Key", "Status", "Basis"], [[d["name"], STATUS_TEXT[d["status"]], d["basis"]] for d in report["dora"]])
    lines.append("")
    if ev["deploymentsProvided"] or ev["incidentsProvided"]:
        lines += ["## Deployments and incidents", "", "Environment: " + code(ev["environment"], 64), ""]
        lines += md_table(["Measure", "Value"], events_rows(report))
        lines.append("")
        if ev["changeFailureRate"] is not None:
            lines += ["Change failure rate: " + pct(ev["changeFailureRate"]), ""]

    lines += ["## Data quality", ""]
    lines += md_table(["Measure", "Value"], data_quality(report))
    lines.append("")
    body = "\n".join(lines).rstrip() + "\n"
    raw = body.encode("utf-8")
    if len(raw) > MAX_BODY_BYTES:
        body = raw[:MAX_BODY_BYTES].decode("utf-8", "ignore").rsplit("\n", 1)[0] + "\n"
    return body


def data_quality(report):
    prs, gate = report["pullRequests"], report["gate"]
    from delivery import EXCLUDE_REASONS
    rows = [["Pull requests analysed", prs["analysed"]], ["With a size", prs["withSize"]],
            ["With reviews read", prs["withReviewCheck"]]]
    rows += [["Left out: " + EXCLUDE_REASONS[e["reason"]], e["pullRequests"]] for e in prs["excluded"]]
    rows += [["Runs without a matching pull request (kept in the gate pass rate)", gate["runsWithoutPullRequest"]],
             ["Runs of left-out pull requests (not counted)", gate["runsOfExcludedPullRequests"]]]
    rows += [["Runs skipped: " + SKIP_REASONS[s["reason"]], s["runs"]] for s in report["runs"]["skipped"]]
    if prs["listTruncated"]:
        rows.append(["The pull request list reached its page limit", "yes"])
    if prs["overLimit"]:
        rows.append(["Pull requests over the record limit", prs["overLimit"]])
    return rows


def render_html_page(report, title="Delivery metrics", repository=None):
    def cell(value, percent=False):
        return render_html.pct(value) if percent else hnum(value)

    esc, table = render_html.esc, render_html.table
    prs, ev = report["pullRequests"], report["deliveryEvents"]
    out = ["<!DOCTYPE html>", '<html lang="en-GB">', "<head>", '<meta charset="utf-8">',
           '<meta http-equiv="Content-Security-Policy" content="{}">'.format(html.escape(render_html.CSP, quote=True)),
           '<meta name="viewport" content="width=device-width, initial-scale=1">',
           "<title>{}</title>".format(html.escape(title)), "<style>{}</style>".format(render_html.STYLE),
           "</head>", "<body>", "<main>", "<h1>{}</h1>".format(html.escape(title))]
    if repository:
        out.append("<p>Repository: {}</p>".format(esc(repository)))
    out.append("<p>Generated {} from {} closed pull requests ({} merged, {} closed without merge) and {} run summaries "
               "(the last {} days).</p>".format(esc(report["generatedAt"], 20), prs["analysed"], prs["merged"],
                                                prs["closedUnmerged"], report["runs"]["analysed"], report["windowDays"]))
    tiles = [("Median lead time (h)", cell(report["leadTimeHours"]["median"])),
             ("Median first review (h)", cell(report["firstReviewHours"]["median"])),
             ("Merge rate", cell(report["mergeRate"]["rate"], True)),
             ("Gate pass rate", cell(report["gate"]["passRate"], True))]
    out.append('<div class="tiles">' + "".join('<div class="tile"><b>{}</b><span>{}</span></div>'.format(v, html.escape(n))
                                                for n, v in tiles) + "</div>")
    out.append("<h2>Flow</h2>")
    out.append(table("Flow measures", ["Measure", "Median", "90th percentile", "Samples"],
                     [[html.escape(r[0])] + r[1:] for r in measure_rows(report, cell)], numeric=(1, 2, 3)))
    out.append(table("Rates", ["Rate", "Value", "Basis"], [[html.escape(r[0]), r[1], html.escape(r[2])] for r in rate_rows(report, cell)],
                     numeric=(1,)))
    out.append("<p>Medians and 90th percentiles use the nearest-rank method. Time to first review covers pull requests "
               "that have a review by someone other than the author: {} of {} pull requests whose reviews were read. "
               "Findings and suppressions come from the last review run of each pull request.</p>".format(
                   report["firstReviewHours"]["samples"], report["firstReviewHours"]["checked"]))
    out.append("<h2>Pull request size</h2>")
    out.append(table("Pull requests by size", ["Size", "Up to (lines)", "Pull requests"],
                     [[html.escape(b["bucket"]), b["upToLines"] if b["upToLines"] is not None else "over 1000", b["pullRequests"]]
                      for b in report["size"]["buckets"]], numeric=(1, 2)))
    out.append("<h2>By week</h2>")
    if report["weeks"]:
        out.append(table("Delivery by week (weeks start on Monday, UTC)", week_headers(report),
                         week_rows(report, cell, lambda w: esc(w, 10)), numeric=tuple(range(1, len(week_headers(report))))))
    else:
        out.append("<p>No weeks to show.</p>")
    out.append("<h2>DORA keys</h2>")
    out.append(table("Which DORA keys this report covers", ["Key", "Status", "Basis"],
                     [[html.escape(d["name"]), html.escape(STATUS_TEXT[d["status"]]), html.escape(d["basis"])] for d in report["dora"]]))
    if ev["deploymentsProvided"] or ev["incidentsProvided"]:
        out.append("<h2>Deployments and incidents</h2>")
        out.append("<p>Environment: {}</p>".format(esc(ev["environment"], 64)))
        out.append(table("Deployments and incidents", ["Measure", "Value"],
                         [[html.escape(r[0]), r[1]] for r in events_rows(report)], numeric=(1,)))
        if ev["changeFailureRate"] is not None:
            out.append("<p>Change failure rate: {}</p>".format(render_html.pct(ev["changeFailureRate"])))
    out.append("<h2>Data quality</h2>")
    out.append(table("Data quality", ["Measure", "Value"], [[html.escape(str(r[0])), r[1]] for r in data_quality(report)], numeric=(1,)))
    out += ["</main>", "</body>", "</html>", ""]
    return "\n".join(out)
