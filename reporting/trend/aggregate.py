"""Aggregate downloaded EIP run artefacts into trend data (Python 3 standard library only).

Input is a directory with one sub-directory per run. Each holds ``run-summary.json`` (required) and
``findings.json`` (optional):

    <runs-dir>/<run-id>/run-summary.json
    <runs-dir>/<run-id>/findings.json

Everything read from those files is untrusted: sizes are capped, symbolic links are never followed,
unknown or older schema versions are skipped or degraded with a counted reason, and no value is
trusted to be the type the schema promises.

Pull request identity comes only from ``run-meta.json``, which ``fetch`` writes from the Actions API next to
the two artefact files; a run without it belongs to no pull request. Nothing inside an artefact decides which
pull request a run is part of.

Extension point: ``SECTIONS`` lists the report sections in order. Each entry maps a section name to a
function of ``(runs, options)`` that returns a JSON-serialisable value, and the renderers draw the
sections they know by name. A new section is one function here plus one renderer function per output.
"""
import datetime
import json
import os
import re
import stat
from decimal import Decimal, InvalidOperation

import outcomes

REPORT_SCHEMA_VERSION = "1.2"
SUPPORTED_MAJOR = 1

MAX_SUMMARY_BYTES = 1024 * 1024
MAX_FINDINGS_BYTES = 5 * 1024 * 1024
MAX_RUNS = 2000
MAX_FINDINGS_PER_RUN = 50000
MAX_WEEKS = 104
MAX_TEXT = 200
MAX_META_BYTES = 16 * 1024
MAX_ITEMS_PER_RUN = 5000

SUMMARY_NAME = "run-summary.json"
FINDINGS_NAME = "findings.json"
META_NAME = "run-meta.json"
FAILED_PLUGIN_STATUSES = ("failure", "failed", "timeout", "error", "aborted")
PR_STATES = ("merged", "closed", "open")

TIER_ORDER = ["Low", "Medium", "High", "Critical"]
SEVERITY_ORDER = ["Blocker", "Major", "Minor", "Info"]
AI_STATUSES = ["completed", "skipped", "failed", "disabled", "unrecorded", "other"]

SKIP_REASONS = {
    "symlink": "run folder or artefact file is a symbolic link",
    "summary-missing": "no run-summary.json",
    "summary-too-large": "run-summary.json is larger than the size limit",
    "summary-unreadable": "run-summary.json is not a readable JSON object",
    "summary-schema-unsupported": "run-summary.json has an unsupported schema version",
    "summary-fields-missing": "run-summary.json has no usable timestamp or gate result",
    "outside-window": "run is outside the reporting window",
    "over-run-limit": "more runs than the run limit",
}

DEGRADED_REASONS = {
    "findings-missing": "no findings.json; rule and file counts come from the run summary",
    "findings-too-large": "findings.json is larger than the size limit",
    "findings-unreadable": "findings.json is not a readable JSON object",
    "findings-schema-unsupported": "findings.json has an unsupported schema version",
    "findings-truncated": "findings.json has more findings than the per-run limit",
}

TS_PATTERN = re.compile(
    r"^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2}):(\d{2})(?:\.\d+)?(Z|[+-]\d{2}:?\d{2})?$"
)


def ci_get(obj, name):
    """Return obj[name] ignoring the case of the key, or None when obj is not a mapping or lacks it."""
    if not isinstance(obj, dict):
        return None
    if name in obj:
        return obj[name]
    lowered = name.lower()
    for key, value in obj.items():
        if isinstance(key, str) and key.lower() == lowered:
            return value
    return None


def path_get(obj, *names):
    for name in names:
        obj = ci_get(obj, name)
        if obj is None:
            return None
    return obj


def as_int(value):
    """Return value as a non-negative int, or None for anything else (booleans are not numbers here)."""
    if isinstance(value, bool):
        return None
    if isinstance(value, int) and value >= 0:
        return value
    if isinstance(value, Decimal) and value == value.to_integral_value() and value >= 0:
        return int(value)
    return None


def as_decimal(value):
    if isinstance(value, bool) or not isinstance(value, (int, Decimal)):
        return None
    try:
        number = Decimal(value)
    except InvalidOperation:
        return None
    if not number.is_finite() or number < 0 or number > Decimal(10) ** 9:
        return None
    return number


def as_text(value, limit=MAX_TEXT):
    if not isinstance(value, str):
        return None
    cleaned = " ".join(value.split())
    return cleaned[:limit] if cleaned else None


def schema_major(value):
    """Return the major version of a schema string such as '1.3' or '1.0.0-bootstrap', or None."""
    if not isinstance(value, str):
        return None
    match = re.match(r"^(\d{1,4})(?:\.|$)", value.strip())
    return int(match.group(1)) if match else None


def parse_timestamp(value):
    """Parse an ISO 8601 timestamp (any fraction length, optional offset) to an aware UTC datetime."""
    if not isinstance(value, str):
        return None
    match = TS_PATTERN.match(value.strip())
    if not match:
        return None
    year, month, day, hour, minute, second = (int(match.group(i)) for i in range(1, 7))
    try:
        moment = datetime.datetime(year, month, day, hour, minute, second, tzinfo=datetime.timezone.utc)
    except ValueError:
        return None
    zone = match.group(7)
    if zone and zone != "Z":
        sign = 1 if zone[0] == "+" else -1
        digits = zone[1:].replace(":", "")
        offset = datetime.timedelta(hours=int(digits[:2]), minutes=int(digits[2:]))
        moment = moment - sign * offset
    return moment


def week_start(moment):
    """Monday (UTC) of the week that holds moment, as a date."""
    day = moment.date()
    return day - datetime.timedelta(days=day.weekday())


def read_json_file(path, limit):
    """Read a regular, non-symlink JSON file of at most limit bytes. Returns (value, error-code)."""
    try:
        info = os.lstat(path)
    except FileNotFoundError:
        return None, "missing"
    except OSError:
        return None, "unreadable"
    if stat.S_ISLNK(info.st_mode):
        return None, "symlink"
    if not stat.S_ISREG(info.st_mode):
        return None, "unreadable"
    if info.st_size > limit:
        return None, "too-large"
    try:
        flags = os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0)
        descriptor = os.open(path, flags)
        with os.fdopen(descriptor, "rb") as handle:
            raw = handle.read(limit + 1)
    except OSError:
        return None, "unreadable"
    if len(raw) > limit:
        return None, "too-large"
    try:
        value = json.loads(raw.decode("utf-8"), parse_float=Decimal)
    except (ValueError, RecursionError):
        return None, "unreadable"
    if not isinstance(value, dict):
        return None, "unreadable"
    return value, None


class Run:
    """The fields of one run that the report uses."""

    def __init__(self):
        self.key = None
        self.moment = None
        self.week = None
        self.gate_passed = False
        self.active = 0
        self.suppressed = 0
        self.tier = None
        self.score = None
        self.rules = {}
        self.severities = {}
        self.files = {}
        self.files_partial = False
        self.detail = False
        self.suppressed_by_source = {}
        self.advisory = None
        self.ai_status = "unrecorded"
        self.ai_reason = None
        self.cost = None
        self.currency = None
        self.input_tokens = None
        self.output_tokens = None
        self.baseline = None
        self.degraded = []
        self.group = None
        self.pr_number = None
        self.pr_state = "unknown"
        self.items = None
        self.items_ok = False


def count_map(value):
    """Return {text: int} for a JSON object of counts, dropping entries that are not (text, count)."""
    out = {}
    if isinstance(value, dict):
        for key, count in value.items():
            name = as_text(key)
            number = as_int(count)
            if name is not None and number is not None:
                out[name] = out.get(name, 0) + number
    return out


def load_findings(path, run):
    """Fill rule, file, suppression and advisory data from findings.json. Returns False on any problem."""
    data, error = read_json_file(path, MAX_FINDINGS_BYTES)
    if error == "missing":
        run.degraded.append("findings-missing")
        return False
    if error == "too-large":
        run.degraded.append("findings-too-large")
        return False
    if error is not None:
        run.degraded.append("findings-unreadable")
        return False
    major = schema_major(ci_get(data, "schemaVersion"))
    items = ci_get(data, "findings")
    if major != SUPPORTED_MAJOR or not isinstance(items, list):
        run.degraded.append("findings-schema-unsupported")
        return False
    if len(items) > MAX_FINDINGS_PER_RUN:
        run.degraded.append("findings-truncated")
        items = items[:MAX_FINDINGS_PER_RUN]
    rules, files, severities, by_source = {}, {}, {}, {}
    active = suppressed = advisory = 0
    kept = [] if run.group is not None else None
    for item in items:
        if not isinstance(item, dict):
            continue
        if kept is not None and len(kept) <= MAX_ITEMS_PER_RUN:
            kept.append(outcomes.Item(
                v1=as_text(ci_get(item, "fingerprint"), 128),
                v2=as_text(ci_get(item, "fingerprintV2"), 128),
                rule=as_text(ci_get(item, "rule")) or "unrecorded",
                suppressed=ci_get(item, "isSuppressed") is True,
                advisory=ci_get(item, "advisoryOnly") is True,
                existing=(as_text(ci_get(item, "status"), 16) or "").lower() == "existing",
            ))
        if ci_get(item, "isSuppressed") is True:
            suppressed += 1
            source = as_text(ci_get(item, "suppressionSource"), 64) or "unrecorded"
            by_source[source] = by_source.get(source, 0) + 1
            continue
        active += 1
        rule = as_text(ci_get(item, "rule")) or "unrecorded"
        rules[rule] = rules.get(rule, 0) + 1
        file_name = as_text(ci_get(item, "file"))
        if file_name:
            files[file_name] = files.get(file_name, 0) + 1
        severity = as_text(ci_get(item, "severity"), 32) or "unrecorded"
        severities[severity] = severities.get(severity, 0) + 1
        if ci_get(item, "advisoryOnly") is True:
            advisory += 1
    run.rules, run.files, run.severities = rules, files, severities
    run.files_partial = False
    run.suppressed_by_source = by_source
    run.advisory = advisory
    run.detail = True
    if kept is not None and len(kept) <= MAX_ITEMS_PER_RUN:
        run.items = kept
        run.items_ok = True
    return True


def load_meta(directory, run):
    """Read run-meta.json (written by fetch from the Actions API) and set the run's pull request group."""
    meta, error = read_json_file(os.path.join(directory, META_NAME), MAX_META_BYTES)
    if error is not None:
        return
    branch = as_text(ci_get(meta, "headBranch"), 255)
    if not branch:
        return
    repo_id = as_text(ci_get(meta, "headRepositoryId"), 20) or ""
    run.group = (repo_id if repo_id.isdigit() else "", branch)
    state = as_text(ci_get(meta, "pullRequestState"), 16)
    run.pr_state = state if state in PR_STATES else "unknown"
    run.pr_number = as_int(ci_get(meta, "pullRequestNumber"))


def load_run(directory, key):
    """Load one run directory. Returns (Run, None) or (None, skip-reason).

    The folder is the run's identity: it is named by the fetcher from the artefact's workflow run, so a
    RunId inside the summary never decides which runs count.
    """
    summary, error = read_json_file(os.path.join(directory, SUMMARY_NAME), MAX_SUMMARY_BYTES)
    if error == "symlink":
        return None, "symlink"
    if error == "missing":
        return None, "summary-missing"
    if error == "too-large":
        return None, "summary-too-large"
    if error is not None:
        return None, "summary-unreadable"
    if schema_major(ci_get(summary, "SchemaVersion")) != SUPPORTED_MAJOR:
        return None, "summary-schema-unsupported"
    moment = parse_timestamp(ci_get(summary, "Timestamp"))
    gate = ci_get(summary, "GatePassed")
    if moment is None or not isinstance(gate, bool):
        return None, "summary-fields-missing"

    run = Run()
    run.key = key
    run.moment = moment
    run.week = week_start(moment)
    run.gate_passed = gate
    stated_active = as_int(ci_get(summary, "ActiveFindings"))
    stated_suppressed = as_int(ci_get(summary, "SuppressedFindings"))
    run.active = stated_active or 0
    run.suppressed = stated_suppressed or 0
    plugins = ci_get(summary, "PluginOutcomes")
    incomplete = isinstance(plugins, list) and any(
        (as_text(ci_get(entry, "Status"), 16) or "").lower() in FAILED_PLUGIN_STATUSES for entry in plugins)
    run.severities = count_map(ci_get(summary, "CountsBySeverity"))
    run.rules = count_map(ci_get(summary, "CountsByRule"))

    risk = ci_get(summary, "PrRiskMetrics")
    trend = ci_get(summary, "Trend")
    run.tier = as_text(ci_get(risk, "RiskTier"), 32) or as_text(ci_get(trend, "RiskTier"), 32)
    run.score = as_int(ci_get(risk, "RiskScore"))
    if run.score is None:
        run.score = as_int(ci_get(trend, "RiskScore"))

    top_files = ci_get(trend, "TopFilesByFindings")
    if isinstance(top_files, list):
        for entry in top_files:
            name = as_text(ci_get(entry, "File"))
            number = as_int(ci_get(entry, "Count"))
            if name and number is not None:
                run.files[name] = run.files.get(name, 0) + number
    run.files_partial = True

    ai = ci_get(summary, "Ai")
    if isinstance(ai, dict):
        status = as_text(ci_get(ai, "Status"), 32)
        status = status.lower() if status else None
        run.ai_status = status if status in AI_STATUSES else "other"
        run.ai_reason = as_text(ci_get(ai, "Reason"), 64)
        run.cost = as_decimal(ci_get(ai, "EstimatedCost"))
        run.currency = as_text(ci_get(ai, "Currency"), 8)
        run.input_tokens = as_int(ci_get(ai, "InputTokens"))
        run.output_tokens = as_int(ci_get(ai, "OutputTokens"))

    baseline = ci_get(summary, "Baseline")
    if isinstance(baseline, dict) and ci_get(baseline, "Provided") is True:
        run.baseline = (
            as_int(ci_get(baseline, "NewFindings")) or 0,
            as_int(ci_get(baseline, "ExistingFindings")) or 0,
            as_int(ci_get(baseline, "ResolvedCount")) or 0,
        )

    load_meta(directory, run)
    findings_path = os.path.join(directory, FINDINGS_NAME)
    previous = (run.rules, run.files, run.severities, run.files_partial)
    if not load_findings(findings_path, run):
        run.rules, run.files, run.severities, run.files_partial = previous
    elif run.items_ok:
        # A file that disagrees with its own summary, or a run in which a plugin failed or timed out, may be
        # missing findings; treating its absences as fixes would be wrong.
        filed_active = sum(run.rules.values())
        filed_suppressed = sum(run.suppressed_by_source.values())
        disagrees = (stated_active is not None and stated_active != filed_active) or (
            stated_suppressed is not None and stated_suppressed != filed_suppressed)
        if incomplete or disagrees:
            run.items, run.items_ok = None, False
    return run, None


def entry_order(entry):
    """Order run folders by number when the name is a run id, then by name."""
    name = entry.name
    if name.isascii() and name.isdigit():
        return (0, int(name), name)
    return (1, 0, name)


def load_runs(runs_dir, now, days):
    """Load every run under runs_dir. Returns (runs, skipped, degraded, entries_seen)."""
    skipped, degraded = {}, {}
    runs = []
    entries_seen = 0
    try:
        entries = sorted(os.scandir(runs_dir), key=entry_order)
    except OSError:
        entries = []
    cutoff = now - datetime.timedelta(days=days) if days else None
    for entry in entries:
        try:
            is_link = entry.is_symlink()
            is_dir = entry.is_dir(follow_symlinks=False)
        except OSError:
            continue
        if not is_link and not is_dir:
            continue
        entries_seen += 1
        if is_link:
            skipped["symlink"] = skipped.get("symlink", 0) + 1
            continue
        if len(runs) >= MAX_RUNS:
            skipped["over-run-limit"] = skipped.get("over-run-limit", 0) + 1
            continue
        run, reason = load_run(entry.path, ("", entry.name))
        if run is None:
            skipped[reason] = skipped.get(reason, 0) + 1
            continue
        if (cutoff and run.moment < cutoff) or run.moment > now + datetime.timedelta(days=1):
            skipped["outside-window"] = skipped.get("outside-window", 0) + 1
            continue
        for code in run.degraded:
            degraded[code] = degraded.get(code, 0) + 1
        runs.append(run)
    runs.sort(key=lambda r: (r.moment, str(r.key)))
    return runs, skipped, degraded, entries_seen


def ranked(counter, limit=None):
    """Return [(name, count)] by count descending then name ascending."""
    items = sorted(counter.items(), key=lambda item: (-item[1], item[0]))
    return items[:limit] if limit else items


def ordered(counter, order):
    """Return [(name, count)] with names from order first, then the rest by name."""
    known = [(name, counter[name]) for name in order if name in counter]
    rest = sorted((name, count) for name, count in counter.items() if name not in order)
    return known + rest


def percent(part, whole):
    return round(100.0 * part / whole, 1) if whole else None


def section_gate(runs, options):
    passed = sum(1 for run in runs if run.gate_passed)
    return {"passed": passed, "failed": len(runs) - passed, "passRate": percent(passed, len(runs))}


def section_weeks(runs, options):
    if not runs:
        return []
    buckets = {}
    for run in runs:
        bucket = buckets.setdefault(run.week, {"runs": 0, "passed": 0, "active": 0})
        bucket["runs"] += 1
        bucket["passed"] += 1 if run.gate_passed else 0
        bucket["active"] += run.active
    first, last = min(buckets), max(buckets)
    first = max(first, last - datetime.timedelta(weeks=MAX_WEEKS - 1))
    weeks, day = [], first
    while day <= last:
        bucket = buckets.get(day, {"runs": 0, "passed": 0, "active": 0})
        weeks.append({
            "weekStart": day.isoformat(),
            "runs": bucket["runs"],
            "passed": bucket["passed"],
            "failed": bucket["runs"] - bucket["passed"],
            "passRate": percent(bucket["passed"], bucket["runs"]),
            "activeFindings": bucket["active"],
        })
        day += datetime.timedelta(weeks=1)
    return weeks


def section_risk_tiers(runs, options):
    counts, scores = {}, {}
    for run in runs:
        tier = run.tier or "unrecorded"
        counts[tier] = counts.get(tier, 0) + 1
        if run.score is not None:
            scores.setdefault(tier, []).append(run.score)
    out = []
    for tier, count in ordered(counts, TIER_ORDER + ["unrecorded"]):
        values = scores.get(tier)
        average = round(sum(values) / len(values), 1) if values else None
        out.append({"tier": tier, "runs": count, "averageScore": average})
    return out


def section_severities(runs, options):
    totals = {}
    for run in runs:
        for name, count in run.severities.items():
            totals[name] = totals.get(name, 0) + count
    return [{"severity": name, "findings": count} for name, count in ordered(totals, SEVERITY_ORDER)]


def top_table(runs, attribute, key_name, limit):
    totals, affected = {}, {}
    for run in runs:
        for name, count in getattr(run, attribute).items():
            if count <= 0:
                continue
            totals[name] = totals.get(name, 0) + count
            affected[name] = affected.get(name, 0) + 1
    rows = [{key_name: name, "findings": count, "runs": affected[name]} for name, count in ranked(totals, limit)]
    return {"top": rows, "distinct": len(totals), "total": sum(totals.values())}


def section_rules(runs, options):
    return top_table(runs, "rules", "rule", options["top"])


def section_files(runs, options):
    table = top_table(runs, "files", "file", options["top"])
    table["partialRuns"] = sum(1 for run in runs if run.files_partial)
    return table


def section_suppression(runs, options):
    by_source = {}
    for run in runs:
        for name, count in run.suppressed_by_source.items():
            by_source[name] = by_source.get(name, 0) + count
    detail_runs = [run for run in runs if run.advisory is not None]
    advisory = sum(run.advisory for run in detail_runs)
    active_in_detail = sum(run.active for run in detail_runs)
    return {
        "suppressed": sum(run.suppressed for run in runs),
        "suppressedBySource": [{"source": n, "findings": c} for n, c in ranked(by_source)],
        "advisory": advisory,
        "gating": active_in_detail - advisory,
        "detailRuns": len(detail_runs),
    }


def section_ai(runs, options):
    statuses, reasons, costs = {}, {}, {}
    input_tokens = output_tokens = 0
    for run in runs:
        statuses[run.ai_status] = statuses.get(run.ai_status, 0) + 1
        if run.ai_reason and run.ai_status in ("skipped", "failed"):
            key = (run.ai_status, run.ai_reason)
            reasons[key] = reasons.get(key, 0) + 1
        if run.cost is not None:
            currency = run.currency or "unrecorded"
            total, count = costs.get(currency, (Decimal(0), 0))
            costs[currency] = (total + run.cost, count + 1)
        input_tokens += run.input_tokens or 0
        output_tokens += run.output_tokens or 0
    quantum = Decimal("0.0001")
    return {
        "status": [{"status": name, "runs": statuses[name]} for name in AI_STATUSES if name in statuses],
        "reasons": [
            {"status": status, "reason": reason, "runs": count}
            for (status, reason), count in sorted(reasons.items(), key=lambda kv: (-kv[1], kv[0]))
        ],
        "cost": [
            {"currency": currency, "total": format(total.quantize(quantum), "f"), "runs": count}
            for currency, (total, count) in sorted(costs.items())
        ],
        "inputTokens": input_tokens,
        "outputTokens": output_tokens,
    }


def section_baseline(runs, options):
    # Only pull request (and merge queue) runs compare against a baseline, and each checks only the files its pull request touched.
    # The baseline lists every finding of the default branch, so a run's ResolvedCount also counts baseline findings
    # in files it did not check. "resolved" keeps that sum for readers of trend-report.json 1.x, is deprecated, and
    # is not rendered; findings a pull request fixed are in the outcomes section.
    with_baseline = [run.baseline for run in runs if run.baseline]
    return {
        "runs": len(with_baseline),
        "new": sum(item[0] for item in with_baseline),
        "existing": sum(item[1] for item in with_baseline),
        "resolved": sum(item[2] for item in with_baseline),
    }


def section_outcomes(runs, options):
    summary, document = outcomes.derive(runs, options["top"])
    options["outcomes-document"] = document
    return summary


def section_rule_health(runs, options):
    return outcomes.rule_health(runs)


SECTIONS = [
    ("gate", section_gate),
    ("weeks", section_weeks),
    ("riskTiers", section_risk_tiers),
    ("severities", section_severities),
    ("rules", section_rules),
    ("files", section_files),
    ("suppression", section_suppression),
    ("ai", section_ai),
    ("baseline", section_baseline),
    ("outcomes", section_outcomes),
    ("ruleHealth", section_rule_health),
]


def aggregate(runs_dir, now, days=None, top=15, details=None):
    """Return the trend report data for the runs under runs_dir.

    now is an aware datetime (the report clock). days limits the window to runs at most that old. When
    details is a dict, details["outcomes"] receives the full per-finding outcomes document.
    """
    runs, skipped, degraded, entries_seen = load_runs(runs_dir, now, days)
    options = {"top": top}
    report = {
        "schemaVersion": REPORT_SCHEMA_VERSION,
        "generatedAt": now.strftime("%Y-%m-%dT%H:%M:%SZ"),
        "windowDays": days,
        "runs": {
            "analysed": len(runs),
            "seen": entries_seen,
            "skipped": [{"reason": code, "runs": skipped[code]} for code in SKIP_REASONS if code in skipped],
            "summaryOnly": [{"reason": code, "runs": degraded[code]} for code in DEGRADED_REASONS if code in degraded],
            "detailRuns": sum(1 for run in runs if run.detail),
            "firstRun": runs[0].moment.strftime("%Y-%m-%dT%H:%M:%SZ") if runs else None,
            "lastRun": runs[-1].moment.strftime("%Y-%m-%dT%H:%M:%SZ") if runs else None,
        },
    }
    for name, builder in SECTIONS:
        report[name] = builder(runs, options)
    if details is not None:
        document = options.get("outcomes-document") or {}
        document.update({"generatedAt": report["generatedAt"], "windowDays": days})
        details["outcomes"] = document
    return report
