#!/usr/bin/env python3
"""Checks one Review Host run of the performance harness (.github/workflows/eip-perf.yml) against its time budget.

Reads run-summary.json, compares the wall time of the host process and the host's own clock (Cost.HostDurationMs)
with the budget (a run in which a time limit stopped work or a plugin did not succeed fails too, because its timing
is that of a run that did less than it should), writes a Markdown table of the timings, the files analysed, the PR risk dimension summaries, the
slowest plugins and the Limits array, and exits 1 when either time is over the budget.

  check-perf-budget.py --summary run-summary.json --wall-ms 41230 --budget-seconds 30 [--expect-changed 600]
                       [--markdown FILE]

Exit codes: 0 within budget, 1 over budget or a run that analysed nothing, 2 unusable input.
Standard library only. The Markdown goes to --markdown, and is also printed.
"""
import argparse
import json
import re
import sys

# The blast radius scan stops at this many importers, so a count at or above it is a scan that did not finish.
MAX_IMPORTERS = 100
IMPORTER_COUNT = re.compile(r"~(\d+) downstream importer")


def load(path):
    try:
        with open(path, encoding="utf-8") as handle:
            data = json.load(handle)
    except (OSError, ValueError) as error:
        print(f"::error::run-summary.json cannot be read: {error}")
        raise SystemExit(2)
    if not isinstance(data, dict):
        print("::error::run-summary.json is not a JSON object")
        raise SystemExit(2)
    return data


def seconds(ms):
    return f"{ms / 1000:.1f} s"


def cell(text):
    return str(text).replace("|", "\\|").replace("\n", " ")


def blast_radius_importers(summary):
    """The importer count in the BlastRadius dimension summary ("~60 downstream importer(s) of changed modules."), or None."""
    for dim in ((summary.get("PrRiskMetrics") or {}).get("DimensionScores")) or []:
        if dim.get("Name") == "BlastRadius":
            match = IMPORTER_COUNT.search(str(dim.get("Summary") or ""))
            return int(match.group(1)) if match else None
    return None


def build_report(summary, wall_ms, budget_s, expect_changed):
    """Returns (markdown, problems). `problems` is a list of sentences that make the run fail."""
    cost = summary.get("Cost") or {}
    host_ms = cost.get("HostDurationMs")
    problems = []
    budget_ms = budget_s * 1000
    if host_ms is None:
        problems.append("run-summary.json has no Cost.HostDurationMs")
        host_ms = 0
    if wall_ms > budget_ms:
        problems.append(f"The host process took {seconds(wall_ms)}, over the budget of {budget_s:g} s.")
    if host_ms > budget_ms:
        problems.append(f"Cost.HostDurationMs is {seconds(host_ms)}, over the budget of {budget_s:g} s.")
    changed = summary.get("ChangedFileCount") or 0
    analysed = summary.get("AnalysedFileCount") or 0
    if analysed <= 0:
        problems.append("The host analysed no files, so the timing says nothing.")
    elif expect_changed and analysed < expect_changed * 0.9:
        problems.append(f"The host analysed {analysed} files for {expect_changed} changed files; the run is not the intended size.")

    # A time limit that stopped work, or a plugin that did not succeed, means the timing is of a run that did less than it should.
    stopped = sorted({str(l.get("Area")) for l in (summary.get("Limits") or []) if l.get("Kind") == "timeout"})
    if stopped:
        problems.append("A time limit stopped work in: " + ", ".join(stopped) + ".")
    broken = sorted(str(p.get("Name")) for p in (summary.get("PluginOutcomes") or []) if p.get("Status") != "success")
    if broken:
        problems.append("These plugins did not succeed: " + ", ".join(broken) + ".")

    # The scan has to have run to completion: some importers found, and fewer than the cap that stops it early.
    importers = blast_radius_importers(summary)
    if importers is None:
        problems.append("The BlastRadius summary has no importer count, so the scan cannot be shown to have completed.")
    elif not 0 < importers < MAX_IMPORTERS:
        problems.append(f"The blast radius scan found {importers} importers; it must find more than 0 and fewer than {MAX_IMPORTERS} to have completed without a cap.")

    lines = ["## EIP performance run", ""]
    lines.append("**Result:** " + ("within budget" if not problems else "over budget or invalid") + f" (budget {budget_s:g} s)")
    lines += ["", "| Measure | Value |", "|---------|-------|"]
    lines.append(f"| Host process wall time | {seconds(wall_ms)} ({wall_ms} ms) |")
    lines.append(f"| Cost.HostDurationMs | {seconds(host_ms)} ({host_ms} ms) |")
    if cost.get("JobElapsedMsAtHostEnd") is not None:
        lines.append(f"| Job elapsed at the end of the host | {seconds(cost['JobElapsedMsAtHostEnd'])} |")
    lines.append(f"| Changed files | {changed} |")
    lines.append(f"| Files analysed | {analysed} |")
    lines.append(f"| Diff lines | {summary.get('DiffLineCount', 0)} |")
    lines.append(f"| Artefact bytes | {cost.get('ArtefactBytes', 0)} |")
    lines.append(f"| Gate passed | {summary.get('GatePassed')} |")

    plugins = sorted(summary.get("PluginOutcomes") or [], key=lambda p: -(p.get("DurationMs") or 0))
    if plugins:
        lines += ["", "### Slowest plugins", "", "| Plugin | Status | Duration | Findings |", "|--------|--------|----------|----------|"]
        for plugin in plugins[:6]:
            lines.append(f"| {cell(plugin.get('Name'))} | {cell(plugin.get('Status'))} | {seconds(plugin.get('DurationMs') or 0)} | {plugin.get('FindingCount', 0)} |")

    dimensions = ((summary.get("PrRiskMetrics") or {}).get("DimensionScores")) or []
    if dimensions:
        lines += ["", "### PR risk dimensions", "", "| Dimension | Level | Summary |", "|-----------|-------|---------|"]
        for dim in dimensions:
            lines.append(f"| {cell(dim.get('Name'))} | {cell(dim.get('Level'))} | {cell(dim.get('Summary'))} |")

    limits = summary.get("Limits") or []
    lines += ["", f"### Limits ({len(limits)})", ""]
    if limits:
        lines += ["| Area | Kind | Count | Detail |", "|------|------|-------|--------|"]
        for limit in limits:
            lines.append(f"| {cell(limit.get('Area'))} | {cell(limit.get('Kind'))} | {cell(limit.get('Count', ''))} | {cell(limit.get('Detail'))} |")
    else:
        lines.append("None recorded.")
    if problems:
        lines += ["", "### Problems", ""] + [f"- {p}" for p in problems]
    return "\n".join(lines) + "\n", problems


def main(argv=None):
    parser = argparse.ArgumentParser(description="Check a Review Host performance run against its budget.")
    parser.add_argument("--summary", required=True, help="path of run-summary.json")
    parser.add_argument("--wall-ms", required=True, type=int, help="wall time of the host process in milliseconds")
    parser.add_argument("--budget-seconds", required=True, type=float, help="the budget in seconds")
    parser.add_argument("--expect-changed", type=int, default=0, help="changed files the generated repository holds (0 skips the size check)")
    parser.add_argument("--markdown", default=None, help="append the Markdown report to this file (for example GITHUB_STEP_SUMMARY)")
    args = parser.parse_args(argv)
    if args.budget_seconds <= 0 or args.wall_ms < 0:
        print("::error::the budget must be above 0 and the wall time must not be negative")
        return 2
    summary = load(args.summary)
    markdown, problems = build_report(summary, args.wall_ms, args.budget_seconds, args.expect_changed)
    print(markdown)
    if args.markdown:
        with open(args.markdown, "a", encoding="utf-8") as handle:
            handle.write(markdown)
    for problem in problems:
        print(f"::error title=EIP performance budget::{problem}")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
