#!/usr/bin/env python3
"""Check that the documentation agrees with the facts in the code.

Usage: check-doc-facts.py [--root DIR]   (default: the repository root)

Facts are read from the source of truth with regular expressions on well-known
patterns, then compared with what the Markdown pages state:

  1. Schema versions: `ArtifactWriter.SchemaVersion` (findings.json) and the
     `SchemaVersion` that `RunSummaryWriter` writes (run-summary.json) against
     every "schema 1.x" mention that belongs to those files.
  2. Reusable workflow inputs, secrets and outputs (`workflow_call` of
     eip-pr-review.yml) against docs/cross-repo-consumption.md: every input,
     secret and output is documented, no documented one is missing from the workflow, and
     the deprecated inputs are the ones the page calls deprecated. The `with:`
     and `secrets:` keys of every workflow call in the docs must exist.
  3. The inputs and secrets of eip-findings-to-workitems.yml against the tables
     of section 14 of the same page, and the `with:` and `secrets:` keys of every
     call of that workflow in the docs.
  4. Composite action inputs and outputs (action.yml) against the tables of the
     "Use as a step" section, and the `with:` keys of every action call in the docs.
  5. AI audit reason codes (`AiAuditReasons` in AiAudit.cs) against the
     `Ai.Reason` tables of docs/wiki/Troubleshooting.md.
  6. Policy top-level sections (policy.schema.json) against the list in the
     overlay section of docs/wiki/Policy-cookbook.md.
  7. Provider names and key variables (AiClientFactory.cs) against the
     provider tables of docs/ai-providers.md, and every `ai.provider: <name>`
     written in the docs.
  8. The published JSON Schemas (schemas/*.schema.json): the `x-eip-schemaVersion`
     of each file against the version its writer stamps (findings.json and
     routing.json: `ArtifactWriter.SchemaVersion`; run-summary.json:
     `RunSummaryWriter`; baseline.json: `BaselineStore.SchemaVersion`;
     dashboard-record.json: `DashboardRecordWriter.SchemaVersion`; the
     baseline decisions file: `SCHEMA_VERSION` of eip-baseline-command.py;
     repo-health-week.json: `SCHEMA_VERSION` of delivery_flow.py), and
     each `$id` against the file's path in the repository.
  9. The version table of docs/schema-versioning.md: one row per versioned
     artefact (including outcomes.json, delivery.json and the policy file) with
     the version that the code writes.
  10. The artefact table of docs/artefact-schemas.md: one row per run artefact
      with a published schema, with the version that its writer stamps.
  11. The inputs of eip-repo-health.yml against the Inputs table of
      reporting/repo-health/README.md, and the `with:` keys of every call of
      that workflow in the docs and in docs/repo-health-template.yml; the same
      for eip-dashboard-issue.yml (with its `secrets:` keys), docs/dashboard-issue.md and
      docs/dashboard-issue-template.yml, and for eip-dashboard-controls.yml,
      docs/dashboard-controls.md and docs/dashboard-controls-template.yml.
  12. The release pins of the caller templates: the version comment of the
      `uses:` line in docs/repo-health-template.yml, in the set-up block of
      reporting/repo-health/README.md, in docs/dashboard-aggregate-template.yml,
      in docs/baseline-command-template.yml, in the caller example of
      docs/baseline-decisions.md, in docs/dashboard-issue-template.yml, in
      docs/dashboard-controls-template.yml,
      docs/fix-command-template.yml, docs/recheck-command-template.yml, the
      copy of it in docs/eip-commands.md and in the fork comment caller of
      docs/wiki/Fork-pull-requests.md, and the `eip-version:` value of
      docs/fix-command-template.yml, against the latest versioned heading of CHANGELOG.md (`## [X.Y.Z]`), the
      release being prepared or the latest release.

A fact that cannot be extracted (a pattern no longer matches after a refactor)
fails the run with the file and line to look at, so a check is never silently
off. A documentation line that must keep an old or different value (a
historical mention) carries the marker `<!-- facts: ignore -->`. CHANGELOG.md
and PRD-Consolidated.md are not scanned. Exit code 1 on any problem. Standard
library only.

Not covered: mentions of a schema version that name no file on the same line
are not attributed to a file, and prose such as "the first Ai property" is not
read.
"""
import argparse
import re
import sys
from pathlib import Path

IGNORE_MARKER = "facts: ignore"
EXCLUDED_DOCS = {"CHANGELOG.md", "PRD-Consolidated.md"}
DOC_ROOTS = ["README.md", "AGENTS.md", "docs", "review-host", "reporting"]

ARTIFACT_WRITER = "review-host/src/ReviewHost.Core/ArtifactWriter.cs"
RUN_SUMMARY_WRITER = "review-host/src/ReviewHost.Core/RunSummaryWriter.cs"
DASHBOARD_WRITER = "review-host/src/ReviewHost.Core/DashboardRecordWriter.cs"
BASELINE_STORE = "review-host/src/ReviewHost.Core/Baseline.cs"
DECISIONS_WRITER = ".github/scripts/eip-baseline-command.py"
TREND_AGGREGATE = "reporting/trend/aggregate.py"
TREND_OUTCOMES = "reporting/trend/outcomes.py"
TREND_DELIVERY = "reporting/trend/delivery.py"
REPO_HEALTH_FLOW = "reporting/repo-health/delivery_flow.py"
CONTROLS_ACT = ".github/scripts/eip-dashboard-controls-act.py"
POLICY_STARTER = "review-host/src/ReviewHost/PolicyStarter.cs"
VERSIONING_DOC = "docs/schema-versioning.md"
SCHEMAS_DOC = "docs/artefact-schemas.md"
SCHEMA_FILES = {
    "findings.json": "schemas/findings.schema.json",
    "run-summary.json": "schemas/run-summary.schema.json",
    "routing.json": "schemas/routing.schema.json",
    "baseline.json": "schemas/baseline.schema.json",
    "baseline-decisions.json": "schemas/baseline-decisions.schema.json",
    "dashboard-record.json": "schemas/dashboard-record.schema.json",
    "repo-health-week.json": "schemas/repo-health-week.schema.json",
    "controls-record.json": "schemas/controls-record.schema.json",
}
SCHEMA_ID_BASE = "https://raw.githubusercontent.com/IcodeNet/icode-engineering-intelligence-platform/master/"
AI_AUDIT = "review-host/src/ReviewHost.Core/AiAudit.cs"
AI_FACTORY = "review-host/src/ReviewHost.Plugins.AI/Providers/AiClientFactory.cs"
POLICY_SCHEMA = "review-host/policy/policy.schema.json"
WORKFLOW = ".github/workflows/eip-pr-review.yml"
WORKITEMS_WORKFLOW = ".github/workflows/eip-findings-to-workitems.yml"
REPO_HEALTH_WORKFLOW = ".github/workflows/eip-repo-health.yml"
REPO_HEALTH_DOC = "reporting/repo-health/README.md"
REPO_HEALTH_TEMPLATE = "docs/repo-health-template.yml"
DASHBOARD_TEMPLATE = "docs/dashboard-aggregate-template.yml"
DASHBOARD_ISSUE_WORKFLOW = ".github/workflows/eip-dashboard-issue.yml"
DASHBOARD_ISSUE_DOC = "docs/dashboard-issue.md"
DASHBOARD_ISSUE_TEMPLATE = "docs/dashboard-issue-template.yml"
DASHBOARD_CONTROLS_WORKFLOW = ".github/workflows/eip-dashboard-controls.yml"
DASHBOARD_CONTROLS_DOC = "docs/dashboard-controls.md"
DASHBOARD_CONTROLS_TEMPLATE = "docs/dashboard-controls-template.yml"
BASELINE_COMMAND_TEMPLATE = "docs/baseline-command-template.yml"
BASELINE_DECISIONS_DOC = "docs/baseline-decisions.md"
FIX_COMMAND_TEMPLATE = "docs/fix-command-template.yml"
RECHECK_COMMAND_TEMPLATE = "docs/recheck-command-template.yml"
EIP_COMMANDS_DOC = "docs/eip-commands.md"
FORK_COMMENT_DOC = "docs/wiki/Fork-pull-requests.md"
CHANGELOG = "CHANGELOG.md"
# Caller templates whose `uses:` line pins the latest release: (file, called workflow).
TEMPLATE_PINS = (
    (REPO_HEALTH_TEMPLATE, "eip-repo-health.yml"),
    (REPO_HEALTH_DOC, "eip-repo-health.yml"),
    (DASHBOARD_TEMPLATE, "eip-dashboard-aggregate.yml"),
    (BASELINE_COMMAND_TEMPLATE, "eip-baseline-command.yml"),
    (BASELINE_DECISIONS_DOC, "eip-baseline-command.yml"),
    (DASHBOARD_ISSUE_TEMPLATE, "eip-dashboard-issue.yml"),
    (DASHBOARD_CONTROLS_TEMPLATE, "eip-dashboard-controls.yml"),
    (FIX_COMMAND_TEMPLATE, "eip-fix-command.yml"),
    (RECHECK_COMMAND_TEMPLATE, "eip-recheck-command.yml"),
    (EIP_COMMANDS_DOC, "eip-recheck-command.yml"),
    (FORK_COMMENT_DOC, "eip-publish-fork-comment.yml"),
)
# Caller templates whose `eip-version:` input names the latest release.
TEMPLATE_VERSIONS = (FIX_COMMAND_TEMPLATE,)
ACTION = "action.yml"
CONSUMPTION_DOC = "docs/cross-repo-consumption.md"
TROUBLESHOOTING_DOC = "docs/wiki/Troubleshooting.md"
COOKBOOK_DOC = "docs/wiki/Policy-cookbook.md"
PROVIDERS_DOC = "docs/ai-providers.md"


class Unreadable(Exception):
    """A fact could not be extracted: names the file and, where known, the line."""


def fail(path, line, what):
    where = f"{path}:{line}" if line else str(path)
    raise Unreadable(f"{where}: cannot extract {what}; the pattern in .github/scripts/check-doc-facts.py needs updating")


def read_lines(root, rel):
    path = Path(root) / rel
    if not path.is_file():
        raise Unreadable(f"{rel}: the source of a fact is missing; update .github/scripts/check-doc-facts.py")
    return path.read_text(encoding="utf-8").splitlines()


def version_key(text):
    return tuple(int(part) for part in text.split("."))


# ---------------------------------------------------------------- sources

def schema_versions(root):
    """The schema version each artefact is written with, as {file: (version, where)}."""
    found = {}
    for file, rel, pattern in (
        ("findings.json", ARTIFACT_WRITER, r'public\s+const\s+string\s+SchemaVersion\s*=\s*"(\d+\.\d+)"'),
        ("run-summary.json", RUN_SUMMARY_WRITER, r'\bSchemaVersion\s*=\s*"(\d+\.\d+)"'),
        ("dashboard-record.json", DASHBOARD_WRITER, r'public\s+const\s+string\s+SchemaVersion\s*=\s*"(\d+\.\d+)"'),
    ):
        lines = read_lines(root, rel)
        hits = [(n, m.group(1)) for n, line in enumerate(lines, 1) for m in [re.search(pattern, line)] if m]
        if not hits:
            fail(rel, None, f"the schema version of {file}")
        if len({v for _, v in hits}) != 1:
            fail(rel, hits[1][0], f"one schema version of {file} (found {sorted({v for _, v in hits})})")
        found[file] = (hits[0][1], f"{rel}:{hits[0][0]}")
    lines = read_lines(root, TREND_AGGREGATE)
    hits = [(n, m.group(1)) for n, line in enumerate(lines, 1)
            for m in [re.match(r'REPORT_SCHEMA_VERSION\s*=\s*"(\d+\.\d+)"', line)] if m]
    if len(hits) != 1:
        fail(TREND_AGGREGATE, None, "the one REPORT_SCHEMA_VERSION of trend-report.json")
    found["trend-report.json"] = (hits[0][1], f"{TREND_AGGREGATE}:{hits[0][0]}")
    for file, rel, pattern in (
        ("outcomes.json", TREND_OUTCOMES, r'SCHEMA_VERSION\s*=\s*"(\d+\.\d+)"'),
        ("delivery.json", TREND_DELIVERY, r'SCHEMA_VERSION\s*=\s*"(\d+\.\d+)"'),
        ("policy.yml", POLICY_STARTER, r'^schemaVersion:\s*"(\d+\.\d+)"'),
        ("baseline-decisions.json", DECISIONS_WRITER, r'^SCHEMA_VERSION\s*=\s*"(\d+\.\d+)"'),
        ("repo-health-week.json", REPO_HEALTH_FLOW, r'^SCHEMA_VERSION\s*=\s*"(\d+\.\d+)"'),
        ("controls-record.json", CONTROLS_ACT, r'^RECORD_SCHEMA_VERSION\s*=\s*"(\d+\.\d+)"'),
    ):
        lines = read_lines(root, rel)
        hits = [(n, m.group(1)) for n, line in enumerate(lines, 1) for m in [re.match(pattern, line)] if m]
        if len(hits) != 1:
            fail(rel, None, f"the one schema version of {file}")
        found[file] = (hits[0][1], f"{rel}:{hits[0][0]}")
    return found


def schema_file_versions(root):
    """The version of every artefact that has a published schema file, as {file: (version, where)}.

    routing.json is written with the constant of findings.json. baseline.json has its own constant.
    """
    found = dict(schema_versions(root))
    found["routing.json"] = found["findings.json"]
    lines = read_lines(root, BASELINE_STORE)
    hits = [(n, m.group(1)) for n, line in enumerate(lines, 1)
            for m in [re.search(r'public\s+const\s+string\s+SchemaVersion\s*=\s*"(\d+\.\d+)"', line)] if m]
    if len(hits) != 1:
        fail(BASELINE_STORE, None, "the one SchemaVersion constant of baseline.json")
    found["baseline.json"] = (hits[0][1], f"{BASELINE_STORE}:{hits[0][0]}")
    return found


def yaml_block_keys(lines, rel, start_pattern, key_indent):
    """Keys at `key_indent` below the first line that matches `start_pattern`, with their line and description.

    The block ends at the first non-blank line indented less than `key_indent`.
    Returns {key: {"line": n, "deprecated": bool}}.
    """
    start = next((i for i, line in enumerate(lines) if re.match(start_pattern, line)), None)
    if start is None:
        fail(rel, None, f"the block matching {start_pattern!r}")
    keys, current = {}, None
    for i in range(start + 1, len(lines)):
        line = lines[i]
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        indent = len(line) - len(line.lstrip(" "))
        if indent < key_indent:
            break
        match = re.match(r"^ {%d}([A-Za-z0-9_-]+):\s*(?:#.*)?$" % key_indent, line)
        if match:
            current = match.group(1)
            keys[current] = {"line": i + 1, "deprecated": False}
        elif current and re.match(r"^\s+description:\s*[\"']?Deprecated", line):
            keys[current]["deprecated"] = True
    if not keys:
        fail(rel, start + 1, f"any key under {start_pattern!r}")
    return keys


def workflow_facts(root, workflow=WORKFLOW):
    lines = read_lines(root, workflow)
    call = next((i for i, line in enumerate(lines) if re.match(r"^  workflow_call:\s*$", line)), None)
    if call is None:
        fail(workflow, None, "the workflow_call trigger")
    sub = lines[call:]

    def block(name):
        return yaml_block_keys(sub, workflow, r"^    %s:\s*$" % name, 6)

    result = {name: block(name) for name in ("inputs", "secrets")}
    for keys in result.values():
        for info in keys.values():
            info["line"] += call
    return result


def action_facts(root):
    lines = read_lines(root, ACTION)
    return {name: yaml_block_keys(lines, ACTION, r"^%s:\s*$" % name, 2) for name in ("inputs", "outputs")}


def const_strings(root, rel, class_pattern):
    """`public/internal const string Name = "value";` of one class, as {Name: (value, line)}."""
    lines = read_lines(root, rel)
    start = next((i for i, line in enumerate(lines) if re.search(class_pattern, line)), None)
    if start is None:
        fail(rel, None, f"the class matching {class_pattern!r}")
    found = {}
    declared = 0
    for i in range(start, len(lines)):
        if re.search(r"\bconst\s+string\s+\w+", lines[i]) and not lines[i].lstrip().startswith("//"):
            declared += 1
        match = re.search(r'\bconst\s+string\s+(\w+)\s*=\s*"([^"]*)"\s*;', lines[i])
        if match:
            found[match.group(1)] = (match.group(2), i + 1)
        elif i > start and re.match(r"^}", lines[i]):
            break
    if len(found) < declared:
        # A constant split over several lines, or built from an expression, would otherwise be skipped without a word.
        fail(rel, start + 1, f"every `const string` of the class ({declared} declared, {len(found)} read)")
    return found


def provider_facts(root):
    """Providers and the variables each reads, as {provider: set(variable)}."""
    consts = const_strings(root, AI_FACTORY, r"class\s+AiClientFactory\b")
    lines = read_lines(root, AI_FACTORY)
    listed = next(((n, line) for n, line in enumerate(lines, 1) if "SupportedProviders" in line and "[" in line and "=" in line), None)
    if not listed:
        fail(AI_FACTORY, None, "the SupportedProviders list")
    names = re.search(r"\[(.*)\]", listed[1])
    if not names:
        fail(AI_FACTORY, listed[0], "the SupportedProviders entries")
    providers = {}
    for ident in [part.strip() for part in names.group(1).split(",") if part.strip()]:
        if ident not in consts:
            fail(AI_FACTORY, listed[0], f"the provider constant {ident}")
        providers[ident] = consts[ident][0]
    # Which key variables each provider reads is code logic, so it is named here by constant.
    wanted = {
        "AzureOpenAi": ["AzureEndpointVariable", "AzureKeyVariable", "AzureDeploymentVariable"],
        "OpenAi": ["OpenAiKeyVariable"],
        "OpenAiCompatible": ["CompatibleKeyVariable"],
        "Anthropic": ["AnthropicKeyVariable"],
        "Ollama": [],
    }
    variables = {}
    for ident, name in providers.items():
        if ident not in wanted:
            raise Unreadable(
                f"{AI_FACTORY}:{consts[ident][1]}: provider constant {ident} has no key-variable mapping in "
                ".github/scripts/check-doc-facts.py; add it (and document the provider)")
        variables[name] = set()
        for const in wanted[ident]:
            if const not in consts:
                fail(AI_FACTORY, None, f"the key variable constant {const} of {name}")
            variables[name].add(consts[const][0])
    return variables


def reason_codes(root):
    consts = const_strings(root, AI_AUDIT, r"static\s+class\s+AiAuditReasons\b")
    if not consts:
        fail(AI_AUDIT, None, "the AiAuditReasons constants")
    return {value: (name, line) for name, (value, line) in consts.items()}


def policy_sections(root):
    import json
    rel = POLICY_SCHEMA
    try:
        data = json.loads("\n".join(read_lines(root, rel)))
        return set(data["properties"])
    except (ValueError, KeyError, TypeError):
        fail(rel, None, "the top-level properties of the policy schema")


# ---------------------------------------------------------------- docs

def doc_files(root):
    files = []
    for entry in DOC_ROOTS:
        path = Path(root) / entry
        if path.is_file():
            files.append(path)
        elif path.is_dir():
            files.extend(sorted(p for p in path.rglob("*.md") if "node_modules" not in p.parts))
    return [p for p in files if p.name not in EXCLUDED_DOCS or p.parent != Path(root)]


def rel(root, path):
    return str(Path(path).relative_to(root))


def split_row(line):
    cells = [c.strip() for c in line.strip().strip("|").split("|")]
    return cells


def tables(lines):
    """Markdown tables as (heading, header cells, [(line number, cells)]), outside code fences."""
    found, heading, in_fence, i = [], "", False, 0
    while i < len(lines):
        line = lines[i]
        if re.match(r"^\s*(```|~~~)", line):
            in_fence = not in_fence
        elif not in_fence:
            h = re.match(r"^#{1,6}\s+(.*?)\s*$", line)
            if h:
                heading = h.group(1)
            elif line.lstrip().startswith("|") and i + 1 < len(lines) and re.match(r"^\s*\|[\s:|-]+\|\s*$", lines[i + 1]):
                header, rows = split_row(line), []
                i += 2
                while i < len(lines) and lines[i].lstrip().startswith("|"):
                    rows.append((i + 1, split_row(lines[i])))
                    i += 1
                found.append((heading, header, rows))
                continue
        i += 1
    return found


def ticks(cell):
    return re.findall(r"`([^`]+)`", cell)


def doc_lines(root, relpath):
    return read_lines(root, relpath)


def mentioned(lines, name):
    return any(f"`{name}`" in line for line in lines)


# ---------------------------------------------------------------- checks

ARTIFACT_NAME = re.compile(r"(findings\.json|run-summary\.json|dashboard-record\.json|baseline-decisions\.json|baseline\.json|outcomes\.json|trend-report\.json|"
                           r"routing\.json|results\.sarif|report\.md|policy\.ya?ml|run-meta\.json)")
VERSION_MENTION = re.compile(r"(?:\bschema(?:\s+version)?\s+v?|\bschemaVersion[\"']?:\s*[\"'])(\d+\.\d+)")


def check_schema_versions(root, problems):
    truth = schema_versions(root)
    for path in doc_files(root):
        for number, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
            if IGNORE_MARKER in line:
                continue
            names = [(m.start(), m.group(1)) for m in ARTIFACT_NAME.finditer(line)]
            for match in VERSION_MENTION.finditer(line):
                owner = next((n for pos, n in reversed(names) if pos < match.start()), None)
                if owner not in truth:
                    continue
                expected, source = truth[owner]
                stated = match.group(1)
                before, after = line[:match.start()].rstrip().lower(), line[match.end():].lower()
                since = bool(re.search(r"(since|from|added in|in|and)$", before)) and re.search(r"(since|from|added in)$", before)
                open_ended = since or re.match(r"\s*(or later|or newer|addition)", after)
                if open_ended:
                    if version_key(stated) > version_key(expected):
                        problems.append(f"{rel(root, path)}:{number}: {owner} schema {stated} is newer than the {expected} that {source} writes")
                elif stated != expected:
                    problems.append(f"{rel(root, path)}:{number}: {owner} is documented as schema {stated}; {source} writes {expected}"
                                    f" (mark a historical mention with <!-- {IGNORE_MARKER} -->)")


def called_keys(lines, uses_pattern):
    """Keys under `with:` and `secrets:` of every step or job whose `uses:` line matches, with line numbers."""
    calls = []
    for i, line in enumerate(lines):
        match = re.match(r"^(\s*)(?:-\s+)?uses:\s*(\S+)", line)
        if not (match and re.search(uses_pattern, match.group(2))):
            continue
        base = len(match.group(1)) + (2 if re.match(r"^\s*-\s", line) else 0)
        section = None
        for j in range(i + 1, len(lines)):
            text = lines[j]
            if not text.strip() or text.lstrip().startswith("#"):
                continue
            indent = len(text) - len(text.lstrip(" "))
            if indent < base or re.match(r"^\s*-\s", text) and indent <= base:
                break
            head = re.match(r"^\s*(with|secrets):\s*$", text)
            if head and indent == base:
                section = head.group(1)
                continue
            key = re.match(r"^\s*([A-Za-z0-9_-]+):", text)
            if section and key and indent == base + 2:
                calls.append((section, key.group(1), j + 1))
            elif indent == base and not head:
                section = None
    return calls


def check_workflow(root, problems):
    facts = workflow_facts(root)
    doc = doc_lines(root, CONSUMPTION_DOC)
    inputs, secrets = facts["inputs"], facts["secrets"]
    action_start = next((n for n, line in enumerate(doc, 1) if re.match(r"^###\s+Inputs\s*$", line)), None)
    if action_start is None:
        fail(CONSUMPTION_DOC, None, "the '### Inputs' heading of the action section")
    workflow_doc = doc[:action_start - 1]

    documented_inputs, documented_secrets = {}, {}
    for heading, header, rows in tables(workflow_doc):
        first = header[0].lower() if header else ""
        target = documented_inputs if first == "input" else documented_secrets if first == "secret" else None
        if target is None:
            continue
        for number, cells in rows:
            if IGNORE_MARKER in workflow_doc[number - 1]:
                continue
            for name in ticks(cells[0]):
                target[name] = number

    for kind, source, documented in (("input", inputs, documented_inputs), ("secret", secrets, documented_secrets)):
        for name, info in source.items():
            if not mentioned(workflow_doc, name):
                problems.append(f"{WORKFLOW}:{info['line']}: workflow {kind} `{name}` is not documented in {CONSUMPTION_DOC}")
        for name, number in documented.items():
            if name not in source:
                problems.append(f"{CONSUMPTION_DOC}:{number}: documents workflow {kind} `{name}`, which {WORKFLOW} does not define")

    # Outputs: every output of the reusable workflow is named, as a code span, in the workflow part of the page.
    lines = read_lines(root, WORKFLOW)
    call = next(i for i, line in enumerate(lines) if re.match(r"^  workflow_call:\s*$", line))
    for name, info in yaml_block_keys(lines[call:], WORKFLOW, r"^    outputs:\s*$", 6).items():
        if not mentioned(workflow_doc, name):
            problems.append(f"{WORKFLOW}:{info['line'] + call}: workflow output `{name}` is not documented in {CONSUMPTION_DOC}")

    # Deprecated inputs: the page's deprecated section names exactly the inputs the workflow marks deprecated.
    heading = next((n for n, line in enumerate(doc, 1) if re.match(r"^#{2,4}\s+Deprecated bootstrap engine", line)), None)
    if heading is None:
        fail(CONSUMPTION_DOC, None, "the 'Deprecated bootstrap engine' heading")
    end = next((n for n in range(heading + 1, len(doc) + 1) if re.match(r"^(#{1,4}\s|---\s*$)", doc[n - 1])), len(doc) + 1)
    section = doc[heading:end - 1]
    named = [line for line in section if re.search(r"inputs are read only by", line)]
    if not named:
        fail(CONSUMPTION_DOC, heading, "the sentence '<N> inputs are read only by the bootstrap engine'")
    in_workflow = {name for line in named for name in re.findall(r"`([^`]+)`", line) if name in inputs}
    deprecated = {name for name, info in inputs.items() if info["deprecated"]}
    if not deprecated:
        fail(WORKFLOW, None, "any input whose description starts with 'Deprecated'")
    for name in sorted(deprecated - in_workflow):
        problems.append(f"{CONSUMPTION_DOC}:{heading}: input `{name}` is deprecated in {WORKFLOW}:{inputs[name]['line']} but the deprecated-inputs section does not name it")
    for name in sorted(in_workflow - deprecated):
        problems.append(f"{CONSUMPTION_DOC}:{heading}: the deprecated-inputs section names `{name}`, which {WORKFLOW} does not mark deprecated")

    # Every `with:` and `secrets:` key of a workflow call in the docs exists.
    for path in doc_files(root) + [Path(root) / "docs" / "workflow-template.yml"]:
        lines = path.read_text(encoding="utf-8").splitlines()
        for section, key, number in called_keys(lines, r"eip-pr-review\.yml"):
            known = inputs if section == "with" else secrets
            if key not in known and IGNORE_MARKER not in lines[number - 1]:
                problems.append(f"{rel(root, path)}:{number}: the call of the reusable workflow passes {section} `{key}`, which {WORKFLOW} does not define")


def check_workitems_workflow(root, problems):
    facts = workflow_facts(root, WORKITEMS_WORKFLOW)
    inputs, secrets = facts["inputs"], facts["secrets"]
    doc = doc_lines(root, CONSUMPTION_DOC)
    start = next((n for n, line in enumerate(doc, 1) if re.match(r"^## 14\)", line)), None)
    if start is None:
        fail(CONSUMPTION_DOC, None, "the '## 14)' heading of the findings-to-work-items section")
    end = next((n for n in range(start, len(doc)) if re.match(r"^## ", doc[n])), len(doc))
    section = doc[start - 1:end]
    documented = {"input": {}, "secret": {}}
    for heading, header, rows in tables(section):
        kind = header[0].lower() if header else ""
        if kind in documented:
            for number, cells in rows:
                for name in ticks(cells[0]):
                    documented[kind][name] = start + number - 1
    for kind, source in (("input", inputs), ("secret", secrets)):
        if not documented[kind]:
            fail(CONSUMPTION_DOC, start, f"the {kind} table of the findings-to-work-items section")
        for name, info in source.items():
            if name not in documented[kind]:
                problems.append(f"{WORKITEMS_WORKFLOW}:{info['line']}: workflow {kind} `{name}` is not in the {kind} table of section 14 of {CONSUMPTION_DOC}")
        for name, number in documented[kind].items():
            if name not in source:
                problems.append(f"{CONSUMPTION_DOC}:{number}: documents workflow {kind} `{name}`, which {WORKITEMS_WORKFLOW} does not define")
    for path in doc_files(root):
        lines = path.read_text(encoding="utf-8").splitlines()
        for section_name, key, number in called_keys(lines, r"eip-findings-to-workitems\.yml"):
            known = inputs if section_name == "with" else secrets
            if key not in known and IGNORE_MARKER not in lines[number - 1]:
                problems.append(f"{rel(root, path)}:{number}: the call of the reusable workflow passes {section_name} `{key}`, which {WORKITEMS_WORKFLOW} does not define")


def check_called_inputs(root, problems, workflow, doc_path, template):
    """The inputs of a called workflow against the Inputs table of its page, and every call of it in the docs."""
    lines = read_lines(root, workflow)
    call = next((i for i, line in enumerate(lines) if re.match(r"^  workflow_call:\s*$", line)), None)
    if call is None:
        fail(workflow, None, "the workflow_call trigger")
    inputs = yaml_block_keys(lines[call:], workflow, r"^    inputs:\s*$", 6)
    has_secrets = any(re.match(r"^    secrets:\s*$", line) for line in lines[call:])
    secrets = yaml_block_keys(lines[call:], workflow, r"^    secrets:\s*$", 6) if has_secrets else {}
    doc = doc_lines(root, doc_path)
    documented = {}
    for heading, header, rows in tables(doc):
        if heading == "Inputs" and header and header[0].lower() == "input":
            for number, cells in rows:
                for name in ticks(cells[0]):
                    documented[name] = number
    if not documented:
        fail(doc_path, None, "the input table under the '## Inputs' heading")
    for name, info in inputs.items():
        if name not in documented:
            problems.append(f"{workflow}:{info['line'] + call}: workflow input `{name}` is not in the Inputs table of {doc_path}")
    for name, number in documented.items():
        if name not in inputs:
            problems.append(f"{doc_path}:{number}: documents workflow input `{name}`, which {workflow} does not define")
    called = re.escape(workflow.rsplit("/", 1)[-1])
    for path in doc_files(root) + [Path(root) / template]:
        text = path.read_text(encoding="utf-8").splitlines()
        for section_name, key, number in called_keys(text, called):
            if key not in (secrets if section_name == "secrets" else inputs):
                if IGNORE_MARKER not in text[number - 1]:
                    problems.append(f"{rel(root, path)}:{number}: the call of the reusable workflow passes {section_name} `{key}`, which {workflow} does not define")


def check_repo_health_workflow(root, problems):
    check_called_inputs(root, problems, REPO_HEALTH_WORKFLOW, REPO_HEALTH_DOC, REPO_HEALTH_TEMPLATE)


def check_dashboard_issue_workflow(root, problems):
    check_called_inputs(root, problems, DASHBOARD_ISSUE_WORKFLOW, DASHBOARD_ISSUE_DOC, DASHBOARD_ISSUE_TEMPLATE)
    check_called_inputs(root, problems, DASHBOARD_CONTROLS_WORKFLOW, DASHBOARD_CONTROLS_DOC, DASHBOARD_CONTROLS_TEMPLATE)


def latest_release(root):
    """The version of the first `## [X.Y.Z]` heading of CHANGELOG.md, as (version, line)."""
    for number, line in enumerate(read_lines(root, CHANGELOG), 1):
        match = re.match(r"^## \[(\d+\.\d+\.\d+)\]", line)
        if match:
            return match.group(1), number
    fail(CHANGELOG, None, "a versioned heading `## [X.Y.Z]`")


def check_template_pins(root, problems):
    version, heading = latest_release(root)
    for relpath, workflow in TEMPLATE_PINS:
        lines = read_lines(root, relpath)
        pins = 0
        for number, line in enumerate(lines, 1):
            if not re.search(r"\buses:\s*\S*/\.github/workflows/" + re.escape(workflow) + r"@", line):
                continue
            pins += 1
            if IGNORE_MARKER in line:
                continue
            match = re.search(r"@\S+\s+#\s*v(\S+)\s*$", line)
            if not match:
                problems.append(f"{relpath}:{number}: the call of {workflow} has no release version comment (`# v{version}`)")
            elif match.group(1) != version:
                problems.append(f"{relpath}:{number}: the call of {workflow} names v{match.group(1)}; the latest release in {CHANGELOG}:{heading} is {version}")
        if not pins:
            fail(relpath, None, f"the `uses:` line that calls {workflow}")
    for relpath in TEMPLATE_VERSIONS:
        found = 0
        for number, line in enumerate(read_lines(root, relpath), 1):
            match = re.match(r"^\s*eip-version:\s*(\S+)\s*$", line)
            if not match:
                continue
            found += 1
            if match.group(1) != f"v{version}":
                problems.append(f"{relpath}:{number}: eip-version is {match.group(1)}; the latest release in {CHANGELOG}:{heading} is v{version}")
        if not found:
            fail(relpath, None, "the `eip-version:` input")


def check_action(root, problems):
    facts = action_facts(root)
    doc = doc_lines(root, CONSUMPTION_DOC)
    start = next((n for n, line in enumerate(doc, 1) if re.match(r"^###\s+Inputs\s*$", line)), None)
    if start is None:
        fail(CONSUMPTION_DOC, None, "the '### Inputs' heading of the action section")
    end = next((n for n in range(start, len(doc)) if re.match(r"^## ", doc[n])), len(doc))
    section = doc[start - 1:end]
    documented = {"inputs": {}, "outputs": {}}
    for heading, header, rows in tables(section):
        first = header[0].lower() if header else ""
        kind = {"input": "inputs", "output": "outputs"}.get(first)
        if not kind:
            continue
        for number, cells in rows:
            for name in ticks(cells[0]):
                documented[kind][name] = start + number - 1
    for kind in ("inputs", "outputs"):
        if not documented[kind]:
            fail(CONSUMPTION_DOC, start, f"the action {kind} table")
        for name, info in facts[kind].items():
            if name not in documented[kind]:
                problems.append(f"{ACTION}:{info['line']}: action {kind[:-1]} `{name}` is not in the {kind} table of {CONSUMPTION_DOC}")
        for name, number in documented[kind].items():
            if name not in facts[kind]:
                problems.append(f"{CONSUMPTION_DOC}:{number}: documents action {kind[:-1]} `{name}`, which {ACTION} does not define")
    for path in doc_files(root):
        lines = path.read_text(encoding="utf-8").splitlines()
        for section_name, key, number in called_keys(lines, r"icode-engineering-intelligence-platform@|^\./?$"):
            if section_name == "with" and key not in facts["inputs"] and IGNORE_MARKER not in lines[number - 1]:
                problems.append(f"{rel(root, path)}:{number}: the call of the action passes `{key}`, which {ACTION} does not define")


def check_reasons(root, problems):
    codes = reason_codes(root)
    doc = doc_lines(root, TROUBLESHOOTING_DOC)
    documented = {}
    for heading, header, rows in tables(doc):
        if header and header[0].replace("`", "") == "Ai.Reason":
            for number, cells in rows:
                for name in ticks(cells[0]):
                    documented[name] = number
    if not documented:
        fail(TROUBLESHOOTING_DOC, None, "the Ai.Reason tables")
    for value, (name, line) in codes.items():
        if value == "completed":  # the outcome of the provider that answered, not an Ai.Reason
            continue
        if not mentioned(doc, value):
            problems.append(f"{AI_AUDIT}:{line}: reason code `{value}` ({name}) is not documented in {TROUBLESHOOTING_DOC}")
    for name, number in documented.items():
        if name not in codes and not re.fullmatch(r"http-(<status>|\d+|30x)(, for example.*)?", name) and not name.startswith("http-"):
            problems.append(f"{TROUBLESHOOTING_DOC}:{number}: documents reason `{name}`, which is not a constant of AiAuditReasons in {AI_AUDIT}")


def check_policy_sections(root, problems):
    schema = policy_sections(root) - {"schemaVersion"}
    doc = doc_lines(root, COOKBOOK_DOC)
    found = next(((n, line) for n, line in enumerate(doc, 1) if re.match(r"^- The sections are ", line)), None)
    if not found:
        fail(COOKBOOK_DOC, None, "the line that starts '- The sections are' in the overlay section")
    listed = set(ticks(found[1]))
    if not listed:
        fail(COOKBOOK_DOC, found[0], "the policy sections in backticks")
    for name in sorted(schema - listed):
        problems.append(f"{COOKBOOK_DOC}:{found[0]}: the list of sections lacks `{name}`, a top-level property of {POLICY_SCHEMA}")
    for name in sorted(listed - schema):
        problems.append(f"{COOKBOOK_DOC}:{found[0]}: the list of sections names `{name}`, which {POLICY_SCHEMA} does not define")


def check_providers(root, problems):
    providers = provider_facts(root)
    doc = doc_lines(root, PROVIDERS_DOC)
    endpoint_rows, secret_rows = {}, {}
    for heading, header, rows in tables(doc):
        first = header[0].replace("`", "") if header else ""
        if first == "ai.provider":
            for number, cells in rows:
                names = ticks(cells[0])
                if names:
                    endpoint_rows[names[0]] = (number, cells)
        elif first == "Provider" and len(header) > 2 and "environment" in header[2].lower():
            for number, cells in rows:
                names = ticks(cells[0])
                if names:
                    secret_rows[names[0]] = (number, cells)
    if not endpoint_rows:
        fail(PROVIDERS_DOC, None, "the ai.provider table")
    if not secret_rows:
        fail(PROVIDERS_DOC, None, "the Provider / Workflow secret / Environment variable table")
    for table, label in ((endpoint_rows, "ai.provider table"), (secret_rows, "environment variable table")):
        for name in providers:
            if name not in table:
                problems.append(f"{PROVIDERS_DOC}: provider `{name}` from {AI_FACTORY} is missing from the {label}")
        for name, (number, _) in table.items():
            if name not in providers:
                problems.append(f"{PROVIDERS_DOC}:{number}: the {label} lists provider `{name}`, which {AI_FACTORY} does not support")
    for name, (number, cells) in secret_rows.items():
        if name in providers:
            stated = set(ticks(cells[2]))
            if stated != providers[name]:
                problems.append(f"{PROVIDERS_DOC}:{number}: `{name}` reads {sorted(providers[name]) or 'no variable'} in {AI_FACTORY} but the page lists {sorted(stated) or 'none'}")
    for name, (number, cells) in endpoint_rows.items():
        if name in providers:
            key_cell = set(re.findall(r"`([A-Z][A-Z0-9_]+_(?:KEY))`", cells[2]))
            expected = {v for v in providers[name] if v.endswith("_KEY")}
            if key_cell != expected:
                problems.append(f"{PROVIDERS_DOC}:{number}: the key variable of `{name}` is {sorted(key_cell) or 'none'}; {AI_FACTORY} reads {sorted(expected) or 'none'}")
    for path in doc_files(root):
        for number, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
            if IGNORE_MARKER in line:
                continue
            for match in re.finditer(r"\bai\.provider:\s*[\"']?([a-z][a-z-]*)", line):
                if match.group(1) not in providers:
                    problems.append(f"{rel(root, path)}:{number}: `ai.provider: {match.group(1)}` is not a provider of {AI_FACTORY} ({', '.join(providers)})")


def check_schema_files(root, problems):
    import json
    truth = schema_file_versions(root)
    for artefact, relpath in SCHEMA_FILES.items():
        path = Path(root) / relpath
        if not path.is_file():
            problems.append(f"{relpath}: the published schema of {artefact} is missing")
            continue
        try:
            data = json.loads(path.read_text(encoding="utf-8"))
        except ValueError as error:
            problems.append(f"{relpath}: not valid JSON ({error})")
            continue
        expected, source = truth[artefact]
        stated = data.get("x-eip-schemaVersion")
        if stated != expected:
            problems.append(f"{relpath}: x-eip-schemaVersion is {stated!r}; {source} writes {expected!r} for {artefact}")
        if data.get("$id") != SCHEMA_ID_BASE + relpath:
            problems.append(f"{relpath}: $id is {data.get('$id')!r}; expected {SCHEMA_ID_BASE + relpath!r}")


def check_versioning_page(root, problems):
    """The version table of docs/schema-versioning.md against the constants of the code, one row per versioned artefact."""
    truth = dict(schema_file_versions(root))  # every artefact with a schema file, and the three below
    versions = schema_versions(root)
    for name in ("outcomes.json", "delivery.json", "policy.yml"):
        truth[name] = versions[name]
    lines = read_lines(root, VERSIONING_DOC)
    seen = set()
    for heading, header, rows in tables(lines):
        if not header or header[0] != "Artefact" or "Version" not in header:
            continue
        column = header.index("Version")
        for number, cells in rows:
            names = ticks(cells[0])
            if not names or len(cells) <= column:
                continue
            name, versions = names[0], ticks(cells[column])
            if name not in truth:
                problems.append(f"{VERSIONING_DOC}:{number}: `{name}` is not a versioned artefact that the code writes")
                continue
            seen.add(name)
            expected, source = truth[name]
            if versions != [expected]:
                problems.append(f"{VERSIONING_DOC}:{number}: {name} is documented as version {versions[0] if versions else 'none'}; {source} writes {expected}")
    for name in sorted(set(truth) - seen):
        problems.append(f"{VERSIONING_DOC}: the version table has no row for {name}")


def check_schemas_page(root, problems):
    """The artefact table of docs/artefact-schemas.md: the schema version of each run artefact against the constant of its writer."""
    truth = {name: value for name, value in schema_file_versions(root).items() if name in SCHEMA_FILES and name not in ("baseline-decisions.json", "controls-record.json")}
    lines = read_lines(root, SCHEMAS_DOC)
    seen = set()
    for heading, header, rows in tables(lines):
        if not header or header[0] != "Artefact" or "Schema version" not in header:
            continue
        column = header.index("Schema version")
        for number, cells in rows:
            names = ticks(cells[0])
            if not names or len(cells) <= column or names[0] not in truth:
                continue
            seen.add(names[0])
            expected, source = truth[names[0]]
            stated = cells[column].strip().strip("`")
            if stated != expected:
                problems.append(f"{SCHEMAS_DOC}:{number}: {names[0]} is listed as schema version {stated}; {source} writes {expected}")
    for name in sorted(set(truth) - seen):
        problems.append(f"{SCHEMAS_DOC}: the artefact table has no row for {name}")


CHECKS = (check_schema_versions, check_schema_files, check_versioning_page, check_schemas_page, check_workflow, check_workitems_workflow, check_repo_health_workflow, check_dashboard_issue_workflow, check_template_pins, check_action, check_reasons, check_policy_sections, check_providers)


def run(root):
    problems = []
    for check in CHECKS:
        try:
            check(root, problems)
        except Unreadable as error:
            problems.append(str(error))
    return problems


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--root", default=str(Path(__file__).resolve().parents[2]))
    args = parser.parse_args(argv)
    problems = run(Path(args.root))
    for problem in problems:
        print(problem)
    print(f"Checked {len(CHECKS)} fact group(s) against the documentation: {len(problems)} problem(s).")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
