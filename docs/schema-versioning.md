# Schema versioning

Every versioned EIP artefact states a schema version `<major>.<minor>`, and the policy file has a `schemaVersion` too. This page is the compatibility statement: what a minor version may change, what forces a major version, how long EIP's own readers keep accepting the previous major version, how a deprecation is announced, and how a consumer checks a version. The field reference of each artefact is in [Artefact schemas](artefact-schemas.md).

## Versions

| Artefact | Version | Written by | Casing of property names |
|----------|---------|------------|--------------------------|
| `findings.json` | `1.4` | Review Host (`ArtifactWriter.SchemaVersion`) | Mixed, see [Property casing](#property-casing) |
| `run-summary.json` | `1.5` | Review Host (`RunSummaryWriter`) | PascalCase at every level, `SchemaVersion` included |
| `routing.json` | `1.4` | Review Host, with the constant of `findings.json` | lower camel case |
| `baseline.json` | `1.0` | Review Host (`BaselineStore.SchemaVersion`) | lower camel case |
| `outcomes.json` | `1.0` | Reporting module (`reporting/trend/outcomes.py`) | lower camel case |
| `trend-report.json` | `1.2` | Reporting module (`reporting/trend/aggregate.py`) | lower camel case |
| `delivery.json` | `1.0` | Reporting module (`reporting/trend/delivery.py`) | lower camel case |
| `policy.yml` | `1.0` | Written by `ReviewHost --init-policy` and the rollout kit | lower camel case |

`results.sarif` follows SARIF 2.1.0 and `report.md` is for people; neither carries an EIP schema version. The documentation facts guard (`.github/scripts/check-doc-facts.py`) compares each version in this table with the constant in the code that writes it, so a page that states a stale version fails CI.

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

EIP's own readers accept the current major version and the previous one (N-1). The readers are:

| Reader | Reads |
|--------|-------|
| Trend report (`reporting/trend/aggregate.py`) | `findings.json` and `run-summary.json` of every run in the window |
| Delivery metrics (`reporting/trend/delivery.py`) | `run-summary.json`, its own pull request file and the optional deployment and incident event files |
| Review Host baseline loader (`Baseline.Load`) | `baseline.json`, or a previous `findings.json` used as a baseline |
| Fork comment publisher (`publish-fork-comment.py`) | Strictly typed fields of `run-summary.json` only |
| Rollout kit (`tools/rollout/onboard.sh`) | No artefact; it writes the minimal policy with its current `schemaVersion` |

The promise:

- When an artefact moves to major version N+1, every reader above accepts both N and N+1 from the release that writes N+1.
- Support for N ends no earlier than the release after the one that introduced N+1, so there is at least one full release in which a consumer can move from N to N+1 while EIP's reports still read both.
- Dropping support for N is announced in the CHANGELOG one release ahead, like any other removal (see the next section).

Every artefact is at major version 1 today, so there is no previous major version to read yet and the readers accept major version 1. A reader that meets a major version that it does not support does not read the file: the trend report counts the run as degraded (`findings-schema-unsupported` or `summary-schema-unsupported`), and the delivery metrics report names the unsupported file.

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
jq -e '(.schemaVersion | split(".")[0]) == "1"' findings.json
jq -e '(.SchemaVersion | split(".")[0]) == "1"' run-summary.json
```

A Python check, as the reporting module does it:

```python
import re

def schema_major(value):
    match = re.match(r"^(\d{1,4})(?:\.|$)", value.strip()) if isinstance(value, str) else None
    return int(match.group(1)) if match else None

assert schema_major("1.99") == 1
```

## Property casing

The names are written as the table above says, and the published schemas describe them exactly:

- `findings.json` mixes cases. The run metadata is lower camel case (`schemaVersion`, `runId`, `pullRequest`). A finding has `Id`, `Rule`, `Message`, `File`, `Category`, `Line`, `Suggestion`, `Confidence`, `Fingerprint`, `RuleDocUrl`, `IsSuppressed`, `SuppressionReason` and `SuppressionSource` in PascalCase, and `severity`, `fingerprintV2`, `status`, `sourcePlugin`, `advisoryOnly` and `fix` in lower camel case.
- `run-summary.json` is PascalCase at every level.
- The other artefacts are lower camel case.

The casing of an existing property is frozen within a major version. A minor version does not rename a property, and does not add a second spelling of an existing one (a camelCase alias beside a PascalCase name). Aliases and a uniform casing can arrive only with a new major version, together with the deprecation notice above. The reporting module reads property names without regard to case, so such a change does not break it; a consumer that matches names case-sensitively, as the schemas do, uses the casing of the major version it reads.
