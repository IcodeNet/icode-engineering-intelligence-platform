#!/usr/bin/env python3
"""EIP trend report: fetch recent run artefacts and build the Markdown, HTML and JSON reports.

Usage:
  trend_report.py fetch --repo <owner>/<repo> --prefix eip --days 28 --dest DIR
  trend_report.py build --runs DIR --out DIR [--days N] [--top 15] [--now 2026-01-05T09:00:00Z]
                        [--title TEXT] [--repository <owner>/<repo>]

``fetch`` needs the gh CLI and GH_TOKEN with ``actions: read``. ``build`` makes no network calls and
writes ``trend-report.md``, ``trend-report.html``, ``trend-report.json`` and ``outcomes.json`` (per-finding
outcomes) to the output folder.
Standard library only.
"""
import argparse
import datetime
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import aggregate  # noqa: E402
import fetch_artifacts  # noqa: E402
import render_html  # noqa: E402
import render_markdown  # noqa: E402


def build(runs_dir, out_dir, days, top, now, title, repository):
    details = {}
    report = aggregate.aggregate(runs_dir, now, days=days, top=top, details=details)
    os.makedirs(out_dir, exist_ok=True)
    outputs = {
        "trend-report.md": render_markdown.render(report, title, repository),
        "trend-report.html": render_html.render(report, title, repository),
        "trend-report.json": json.dumps(report, indent=2, sort_keys=True) + "\n",
        "outcomes.json": json.dumps(details["outcomes"], indent=2, sort_keys=True) + "\n",
    }
    for name, text in outputs.items():
        with open(os.path.join(out_dir, name), "w", encoding="utf-8", newline="\n") as handle:
            handle.write(text)
    return report


def parse_now(value):
    if not value:
        return datetime.datetime.now(datetime.timezone.utc).replace(microsecond=0)
    moment = aggregate.parse_timestamp(value)
    if moment is None:
        raise SystemExit("--now must be an ISO 8601 timestamp such as 2026-01-05T09:00:00Z")
    return moment


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)

    fetch = sub.add_parser("fetch", help="download recent run artefacts")
    fetch.add_argument("--repo", required=True)
    fetch.add_argument("--prefix", default="eip")
    fetch.add_argument("--days", type=int, default=28)
    fetch.add_argument("--dest", required=True)
    fetch.add_argument("--max-runs", type=int, default=300)

    make = sub.add_parser("build", help="aggregate downloaded runs and write the reports")
    make.add_argument("--runs", required=True)
    make.add_argument("--out", required=True)
    make.add_argument("--days", type=int, default=None)
    make.add_argument("--top", type=int, default=15)
    make.add_argument("--now", default=None)
    make.add_argument("--title", default="EIP trend report")
    make.add_argument("--repository", default=None)

    args = parser.parse_args(argv)
    if args.command == "fetch":
        try:
            counts = fetch_artifacts.fetch(args.repo, args.prefix, args.days, args.dest, max_runs=args.max_runs)
        except fetch_artifacts.FetchError as error:
            print("::error title=EIP trend report::{} (the token needs actions: read)".format(error), file=sys.stderr)
            return 1
        print("Fetched {runs} runs ({findingsMissing} without findings.json, {summaryFailed} summaries and "
              "{findingsFailed} findings files not used, {overLimit} over the run limit; {pullRequests} pull request "
              "branches, {pullRequestStatesUnknown} with an unknown state).".format(**counts))
        return 0

    if args.top < 1 or args.top > 100:
        raise SystemExit("--top must be from 1 to 100")
    if args.days is not None and not 1 <= args.days <= 3650:
        raise SystemExit("--days must be from 1 to 3650")
    report = build(args.runs, args.out, args.days, args.top, parse_now(args.now), args.title, args.repository)
    print("Wrote the trend report for {} runs to {}".format(report["runs"]["analysed"], args.out))
    return 0


if __name__ == "__main__":
    sys.exit(main())
