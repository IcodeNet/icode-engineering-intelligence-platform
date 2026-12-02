"""Per-finding outcomes for the trend report (Python 3 standard library only).

A pull request is the set of review runs that ``fetch`` recorded for one head branch (see ``run-meta.json``
in aggregate.py). For each finding that any run of the pull request reported, the outcome is decided by
comparing it with the last run:

    fixed        the finding was reported by an earlier run and is absent from the last run
    suppressed   the last run reports it as suppressed (or it was only ever reported as suppressed)
    present      the last run reports it unsuppressed

The state of the pull request (merged, closed, open or unknown) turns ``present`` into "present at merge"
or "present at close". Only pull requests that are merged or closed are settled; the rates use settled
findings alone, so a pull request that is still open cannot flatter or depress them.

The fix rate is the share of findings that disappeared. A finding disappears when its code is corrected,
but also when the code or file is removed, when a pull request is split, or when a policy change stops the
rule from firing. It is a proxy for how often a rule leads to a change, not a measure of true positives.

Findings are matched by ``fingerprintV2`` (independent of line numbers) when every finding of the pull
request has one, and by ``fingerprint`` otherwise. Findings whose status is ``existing`` (already on the
baseline) are counted apart and take no part in the rates.
"""
from collections import namedtuple

SCHEMA_VERSION = "1.0"
MIN_SAMPLE = 5
MAX_FINDING_RECORDS = 5000
MAX_PR_RECORDS = 500
MAX_RULE_RECORDS = 500

# Rule health (see rule_health). The shares are over the settled findings of a rule. Every comparison uses
# whole counts, so a share of exactly 50% or 80% meets its threshold whatever the rounding of the report.
HEALTH_MIN_FINDINGS = 10          # fewer settled findings than this: "too little data" instead of a judgement
HEALTH_MIN_PULL_REQUESTS = 3      # fewer pull requests than this: "too little data" instead of a judgement
HEALTH_SUPPRESSED_PERCENT = 50    # suppressed share at or above this: "often suppressed"
HEALTH_PRESENT_PERCENT = 80       # present-at-merge share at or above this: "rarely acted on"
HEALTH_FIXED_PERCENT = 50         # fixed share at or above this: "effective"
HEALTH_MAX_ROWS = 50
HEALTH_HINTS = {
    "too-little-data": "too little data",
    "often-suppressed": "often suppressed: review the rule or its threshold",
    "rarely-acted-on": "rarely acted on",
    "effective": "effective",
}

Item = namedtuple("Item", "v1 v2 rule suppressed advisory existing")

EXCLUDE_REASONS = {
    "last-run-without-findings": "the last run of the pull request has no usable findings.json (missing, over the limit, a plugin failed or timed out, or its counts disagree with the run summary)",
    "findings-without-fingerprint": "findings without a fingerprint, so they cannot be matched between runs",
}

SETTLED_STATES = ("merged", "closed")


def percent(part, whole):
    return round(100.0 * part / whole, 1) if whole else None


def new_counts():
    return {"raised": 0, "fixed": 0, "suppressed": 0, "presentAtMerge": 0, "presentAtClose": 0,
            "unsettled": 0, "advisory": 0}


def add_outcome(counts, outcome, state, advisory):
    counts["raised"] += 1
    if advisory:
        counts["advisory"] += 1
    if state not in SETTLED_STATES:
        counts["unsettled"] += 1
    elif outcome == "fixed":
        counts["fixed"] += 1
    elif outcome == "suppressed":
        counts["suppressed"] += 1
    elif state == "merged":
        counts["presentAtMerge"] += 1
    else:
        counts["presentAtClose"] += 1


def finish(rule, counts):
    """Return a report row: the counts plus the settled total and the rates over it."""
    settled = counts["fixed"] + counts["suppressed"] + counts["presentAtMerge"] + counts["presentAtClose"]
    row = dict(counts)
    row["settled"] = settled
    row["fixRate"] = percent(counts["fixed"], settled)
    row["suppressionRate"] = percent(counts["suppressed"], settled)
    row["presentAtMergeRate"] = percent(counts["presentAtMerge"], settled)
    row["lowSample"] = settled < MIN_SAMPLE
    if rule is not None:
        row = dict(row, rule=rule)
    return row


def analyse(group_runs):
    """Return (records, fingerprint-version, existing-count) for one pull request, or (None, reason, 0).

    records is a list of (rule, key, outcome, advisory).
    """
    last = group_runs[-1]
    if not last.items_ok:
        return None, "last-run-without-findings", 0
    detail = [run for run in group_runs if run.items_ok]
    every = [item for run in detail for item in run.items]
    if all(item.v2 for item in every):
        pick, version = (lambda item: item.v2), "v2"
    elif all(item.v1 for item in every):
        pick, version = (lambda item: item.v1), "v1"
    else:
        return None, "findings-without-fingerprint", 0

    seen = {}
    for run in detail:
        per_run = {}
        for item in run.items:
            key = pick(item)
            if key in per_run:
                previous = per_run[key]
                per_run[key] = previous._replace(suppressed=previous.suppressed and item.suppressed)
            else:
                per_run[key] = item
        for key, item in per_run.items():
            record = seen.setdefault(key, {"ever_active": False, "all_existing": True})
            record["rule"] = item.rule
            record["advisory"] = item.advisory
            record["ever_active"] = record["ever_active"] or not item.suppressed
            record["all_existing"] = record["all_existing"] and item.existing
            record["last"] = item if run is last else record.get("last")
    records, existing = [], 0
    for key in sorted(seen):
        record = seen[key]
        if record["all_existing"]:
            existing += 1
            continue
        final = record["last"]
        if final is None:
            outcome = "fixed" if record["ever_active"] else "suppressed"
        elif final.suppressed:
            outcome = "suppressed"
        else:
            outcome = "present"
        records.append((record["rule"], key, outcome, record["advisory"]))
    return records, version, existing


def derive(runs, top):
    """Return (summary, document) for the runs. summary goes into the trend report; document is the
    outcomes.json content (without generatedAt and windowDays, which the caller adds)."""
    groups = {}
    for run in runs:
        if run.group is not None:
            groups.setdefault(run.group, []).append(run)

    excluded, states = {}, {"merged": 0, "closed": 0, "open": 0, "unknown": 0}
    totals, per_rule = new_counts(), {}
    pr_records, finding_records = [], []
    existing_total = single_run = v1_only = 0
    for group in sorted(groups):
        group_runs = groups[group]
        records, version, existing = analyse(group_runs)
        if records is None:
            excluded[version] = excluded.get(version, 0) + 1
            continue
        state = group_runs[-1].pr_state
        number = next((run.pr_number for run in reversed(group_runs) if run.pr_number is not None), None)
        states[state] += 1
        existing_total += existing
        single_run += 1 if len(group_runs) == 1 else 0
        v1_only += 1 if version == "v1" else 0
        pr_counts = new_counts()
        for rule, key, outcome, advisory in records:
            add_outcome(totals, outcome, state, advisory)
            add_outcome(per_rule.setdefault(rule, new_counts()), outcome, state, advisory)
            add_outcome(pr_counts, outcome, state, advisory)
            finding_records.append({"headRepositoryId": group[0], "pullRequest": group[1], "rule": rule, "fingerprint": key,
                                    "outcome": outcome, "state": state, "advisory": advisory})
        pr_records.append({
            "headRepositoryId": group[0], "branch": group[1], "number": number, "state": state, "runs": len(group_runs),
            "firstRun": group_runs[0].moment.strftime("%Y-%m-%dT%H:%M:%SZ"),
            "lastRun": group_runs[-1].moment.strftime("%Y-%m-%dT%H:%M:%SZ"),
            "fingerprint": version, "existingExcluded": existing,
            "raised": pr_counts["raised"], "fixed": pr_counts["fixed"], "suppressed": pr_counts["suppressed"],
            "presentAtMerge": pr_counts["presentAtMerge"], "presentAtClose": pr_counts["presentAtClose"],
            "unsettled": pr_counts["unsettled"],
        })

    rows = [finish(rule, counts) for rule, counts in per_rule.items()]
    rows.sort(key=lambda row: (-row["raised"], row["rule"]))
    total_row = finish(None, totals)
    analysed = sum(states.values())
    summary = {
        "pullRequests": {
            "seen": len(groups), "analysed": analysed, "merged": states["merged"], "closed": states["closed"],
            "open": states["open"], "unknown": states["unknown"], "singleRun": single_run, "v1Only": v1_only,
            "excluded": [{"reason": code, "pullRequests": excluded[code]}
                         for code in EXCLUDE_REASONS if code in excluded],
        },
        "findings": dict(total_row, existingExcluded=existing_total),
        "rules": {"top": rows[:top], "distinct": len(rows)},
    }
    pr_records.sort(key=lambda item: (item["lastRun"], item["headRepositoryId"], item["branch"]), reverse=True)
    finding_records.sort(key=lambda item: (item["headRepositoryId"], item["pullRequest"], item["rule"], item["fingerprint"]))
    document = {
        "schemaVersion": SCHEMA_VERSION,
        "pullRequests": summary["pullRequests"],
        "findings": summary["findings"],
        "rules": rows[:MAX_RULE_RECORDS],
        "pullRequestDetails": pr_records[:MAX_PR_RECORDS],
        "findingDetails": finding_records[:MAX_FINDING_RECORDS],
        "truncated": {
            "rules": len(rows) > MAX_RULE_RECORDS,
            "pullRequestDetails": len(pr_records) > MAX_PR_RECORDS,
            "findingDetails": len(finding_records) > MAX_FINDING_RECORDS,
        },
    }
    return summary, document


def health_hint(findings, pull_requests, fixed, suppressed, present_at_merge):
    """Return the hint code for one rule, or None when no judgement applies.

    A rule needs at least HEALTH_MIN_FINDINGS settled findings from at least HEALTH_MIN_PULL_REQUESTS pull
    requests to be judged; below either minimum the code is "too-little-data", which is a note and not a
    judgement, and no other hint is given. Otherwise the checks run in order and the first that holds wins:
    often suppressed, rarely acted on, effective; None when none holds.
    """
    if findings < HEALTH_MIN_FINDINGS or pull_requests < HEALTH_MIN_PULL_REQUESTS:
        return "too-little-data"
    if suppressed * 100 >= HEALTH_SUPPRESSED_PERCENT * findings:
        return "often-suppressed"
    if present_at_merge * 100 >= HEALTH_PRESENT_PERCENT * findings:
        return "rarely-acted-on"
    if fixed * 100 >= HEALTH_FIXED_PERCENT * findings:
        return "effective"
    return None


def rule_health(runs):
    """Return the rule-health section: one row per rule with settled findings.

    A finding is settled when its pull request is merged or closed (see the module note); findings of open
    or unknown pull requests, and findings already on the baseline, are not counted. The shares are
    percentages of the rule's settled findings. Present at close is part of the findings but has no column,
    so the three shares can add up to less than 100%. Rows are ordered by findings descending, then by rule,
    and cut at HEALTH_MAX_ROWS.
    """
    groups = {}
    for run in runs:
        if run.group is not None:
            groups.setdefault(run.group, []).append(run)
    per_rule, pull_requests = {}, {}
    for group in sorted(groups):
        group_runs = groups[group]
        records, _, _ = analyse(group_runs)
        state = group_runs[-1].pr_state
        if records is None or state not in SETTLED_STATES:
            continue
        for rule, _, outcome, _ in records:
            counts = per_rule.setdefault(rule, new_counts())
            add_outcome(counts, outcome, state, False)
            pull_requests.setdefault(rule, set()).add(group)
    rows = []
    for rule, counts in per_rule.items():
        findings = counts["fixed"] + counts["suppressed"] + counts["presentAtMerge"] + counts["presentAtClose"]
        code = health_hint(findings, len(pull_requests[rule]), counts["fixed"], counts["suppressed"],
                           counts["presentAtMerge"])
        rows.append({
            "rule": rule, "findings": findings, "pullRequests": len(pull_requests[rule]),
            "suppressedShare": percent(counts["suppressed"], findings),
            "fixedShare": percent(counts["fixed"], findings),
            "presentAtMergeShare": percent(counts["presentAtMerge"], findings),
            "hint": code, "hintText": HEALTH_HINTS.get(code, ""),
        })
    rows.sort(key=lambda row: (-row["findings"], row["rule"]))
    return {
        "minFindings": HEALTH_MIN_FINDINGS,
        "minPullRequests": HEALTH_MIN_PULL_REQUESTS,
        "thresholds": {"suppressedPercent": HEALTH_SUPPRESSED_PERCENT, "presentAtMergePercent": HEALTH_PRESENT_PERCENT,
                       "fixedPercent": HEALTH_FIXED_PERCENT},
        "distinct": len(rows),
        "maxRows": HEALTH_MAX_ROWS,
        "truncated": len(rows) > HEALTH_MAX_ROWS,
        "rows": rows[:HEALTH_MAX_ROWS],
    }
