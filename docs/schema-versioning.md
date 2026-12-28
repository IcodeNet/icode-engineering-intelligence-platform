# Schema versioning

Every versioned EIP artefact states a schema version `<major>.<minor>`, and the policy file has a `schemaVersion` too. This page is the compatibility statement: what a minor version may change, what forces a major version, how long EIP's own readers keep accepting the previous major version, how a deprecation is announced, and how a consumer checks a version. The field reference of each artefact is in [Artefact schemas](artefact-schemas.md).

## Versions

| Artefact | Version | Written by | Casing of property names |
|----------|---------|------------|--------------------------|
| `findings.json` | `1.8` | Review Host (`ArtifactWriter.SchemaVersion`) | Mixed, see [Property casing](#property-casing) |
| `run-summary.json` | `1.17` | Review Host (`RunSummaryWriter`) | PascalCase at every level, `SchemaVersion` included |
| `routing.json` | `1.8` | Review Host, with the constant of `findings.json` | lower camel case |
| `baseline.json` | `1.0` | Review Host (`BaselineStore.SchemaVersion`) | lower camel case |
| `dashboard-record.json` | `1.2` | Review Host (`DashboardRecordWriter.SchemaVersion`) | lower camel case |
| `baseline-decisions.json` | `1.1` | Baseline command workflow (`SCHEMA_VERSION` in `.github/scripts/eip-baseline-command.py`); read by the Review Host (`BaselineDecisions`) | lower camel case |
| `controls-record.json` | `1.1` | Dashboard controls workflow (`RECORD_SCHEMA_VERSION` in `.github/scripts/eip-dashboard-controls-act.py`) | lower camel case |
| `outcomes.json` | `1.0` | Reporting module (`reporting/trend/outcomes.py`) | lower camel case |
| `trend-report.json` | `1.2` | Reporting module (`reporting/trend/aggregate.py`) | lower camel case |
| `delivery.json` | `1.0` | Reporting module (`reporting/trend/delivery.py`) | lower camel case |
| `repo-health-week.json` | `1.5` | Reporting module (`SCHEMA_VERSION` in `reporting/repo-health/delivery_flow.py`) | lower camel case |
| `policy.yml` | `1.0` | Written by `ReviewHost --init-policy` and the rollout kit | lower camel case |

`baseline-decisions.json` stands for the baseline decisions file (default `.github/eip/baseline-decisions.json`, see [Baseline decisions](baseline-decisions.md)). It is an input that reviewers change by pull request, not a run artefact. Its schema, `schemas/baseline-decisions.schema.json`, keeps the top level open but is strict for an entry (`additionalProperties: false`), so a misspelt property such as `expires` makes its entry invalid instead of being dropped. The Review Host validates each entry on its own and skips an invalid entry with an Info note; an invalid top level voids the whole file, with an Info note. The baseline command workflow keeps unknown properties when it edits the file, so an entry with an unknown property stays in the file and the Review Host skips it.

`controls-record.json` stands for the record file of one tick on a setting box of the dashboard controls issue (`.github/eip/controls/<control>-<target>-<run id>.json`, or `.github/eip/controls/templates-sync-<run id>.json` for the templates box, see [Setting boxes](dashboard-controls.md#setting-boxes) and [Write the PR template and issue forms](dashboard-controls.md#write-the-pr-template-and-issue-forms)). It is written once in a pull request and never read by EIP; its schema is `schemas/controls-record.schema.json`.

`results.sarif` follows SARIF 2.1.0 and `report.md` is for people; neither carries an EIP schema version. `setup-status.json` is not versioned for consumers: it has no published schema and is not a stable contract, so nothing on this page promises its layout. The documentation facts guard (`.github/scripts/check-doc-facts.py`) compares each version in this table with the constant in the code that writes it, so a page that states a stale version fails CI.

The `schemaVersion` of the policy file is informational: the Review Host does not accept or refuse a policy by it. The rules below apply to the policy layout all the same, and its version names the layout the file was written for.

## What a minor version allows

A minor version is additive only. It may add an optional property, an optional block, or a value to a documented set (a severity, a status, a reason code, a limit kind). It never removes, renames or retypes anything that exists, and it never changes what an existing value means.

A reader of a major version therefore:

- ignores every property it does not know;
- reads a value it does not know from a documented set as unknown, and does not fail;
- treats a property that it needs but the file lacks as absent. Only the properties that a published schema lists as `required` are always there, and the description of a property that was added later names the version that added it.

The published schemas set `additionalProperties: true` at the top level, so a file of a later minor version of the same major version still validates.

## What forces a major version

Any one of these raises the major version of the artefact and resets the minor version to `0`:

- removing a property or a block;
- renaming a property;
- changing the type of a property, or making a property that can be absent always required in a way that a reader of the old major version cannot parse;
- changing the meaning of a value, a unit, an ordering or a default that a reader depends on;
- changing the casing of property names (see [Property casing](#property-casing)).

A change to a value that only another EIP release can read, such as the fingerprint algorithm that `fingerprintV2` carries, is a change of meaning and follows the same rule: a new fingerprint is a new property, and the old one stays until a major version removes it.

## How long readers accept the previous major version

The readers that check the version today are the trend report (`reporting/trend/aggregate.py`: `findings.json` and `run-summary.json` of every run in the window), delivery metrics (`reporting/trend/delivery.py`: `run-summary.json`, its own pull request file and the optional deployment and incident event files), the Review Host baseline loader (`BaselineStore.Load` in `Baseline.cs`: `baseline.json`, or a `findings.json` used as a baseline), the Review Host decisions loader (`BaselineDecisions.Load` in `BaselineDecisions.cs`: the baseline decisions file), `.github/scripts/fetch-baseline.sh` (`baseline.json`) and the fork comment publisher (`.github/scripts/publish-fork-comment.py`: the gate line from `run-summary.json`). Each reads major version 1 only, because every artefact is at major version 1. A file of another major version is not read: the trend report counts the run as degraded (`findings-schema-unsupported` or `summary-schema-unsupported`), delivery metrics names the unsupported file, `BaselineStore.Load` and `fetch-baseline.sh` continue without a baseline (the Review Host adds one Info `EIP-Config` finding and treats every finding as new), `BaselineDecisions.Load` applies no decision (one Info `EIP-Config` finding), and the fork comment publisher leaves out the gate line.

Other scripts read fields of `findings.json` or `run-summary.json` without a version check: `findings-to-issues.sh`, `create-ado-work-items.sh`, `build-pr-comment.sh`, `post-suggestions.py` and `build-outcome-payload.sh`. That is safe within a major version, because a minor version only adds. The rollout kit (`tools/rollout/onboard.sh`) reads no artefact; it writes the minimal policy with its current `schemaVersion`.

**The N-1 commitment starts at the first major bump.** When an artefact moves to major version N+1:

- every reader above that reads the artefact accepts both N and N+1 from the release that writes N+1;
- support for N ends no earlier than the release after the one that introduced N+1, so there is at least one full release in which a consumer can move from N to N+1 while EIP's reports still read both;
- dropping support for N is announced in the CHANGELOG one release ahead, like any other removal (see the next section).

Until then there is no previous major version to read. The scripts that do not check the version (the list above) change in the release that raises a major version, so that they check it too.

`outcomes.json`, `trend-report.json`, `delivery.json` and `routing.json` are written for dashboards and follow-on workflows, and no EIP reader consumes them. The promise to a consumer of those files is the one in the rest of this page: a minor version only adds.

## Deprecation notice

EIP gives one release of notice before anything that a consumer reads is removed or renamed:

1. The release that deprecates a property, a value or a reader's support for a major version lists it in the CHANGELOG under Changed, in an entry that begins with "Deprecation:", and says what replaces it. The description of the property in the schema file says it is deprecated. The property is still written.
2. A later release may remove it, in a new major version of the artefact. The CHANGELOG entry of that release names the major version.

A minor version never removes anything, deprecated or not.

## How a consumer checks the version

Check the major part only.

- Read the part of `schemaVersion` before the first dot (`SchemaVersion` in `run-summary.json`) and accept the majors you support.
- Do not compare the whole string. A reader that requires `1.3` rejects `1.4` for no reason.
- Do not refuse a file because its minor version is higher than the one you know. Ignore what you do not know.
- Treat a version that is missing, not a string or not of the form `<major>.<minor>` as unsupported.

A shell check on the major:

```bash
jq -e '(.schemaVersion | type == "string") and (.schemaVersion | test("^1\\.[0-9]+"))' findings.json
jq -e '(.SchemaVersion | type == "string") and (.SchemaVersion | test("^1\\.[0-9]+"))' run-summary.json
```

A Python check with the same shape (a major version followed by a dot and a minor version):

```python
import re

def schema_major(value):
    match = re.match(r"^(\d{1,4})\.\d+", value.strip()) if isinstance(value, str) else None
    return int(match.group(1)) if match else None

assert schema_major("1.99") == 1
```

## Property casing

The names are written as the table above says, and the published schemas describe them exactly:

- `findings.json` mixes cases. The run metadata is lower camel case (`schemaVersion`, `runId`, `pullRequest`). A finding has `Id`, `Rule`, `Message`, `File`, `Category`, `Line`, `Suggestion`, `Confidence`, `Fingerprint`, `RuleDocUrl`, `IsSuppressed`, `SuppressionReason` and `SuppressionSource` in PascalCase, and `severity`, `fingerprintV2`, `status`, `sourcePlugin`, `advisoryOnly`, `standardCategory`, `fixEffort` and `fix` in lower camel case.
- `run-summary.json` is PascalCase at every level.
- The other artefacts are lower camel case.

The casing of an existing property is frozen within a major version. A minor version does not rename a property, and does not add a second spelling of an existing one (a camelCase alias beside a PascalCase name). Aliases and a uniform casing can arrive only with a new major version, together with the deprecation notice above. The reporting module reads property names without regard to case, so such a change does not break it; a consumer that matches names case-sensitively, as the schemas do, uses the casing of the major version it reads.
