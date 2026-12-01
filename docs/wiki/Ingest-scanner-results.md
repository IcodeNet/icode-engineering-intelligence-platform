# Ingest scanner results

Many teams already run scanners for dependencies, licences, infrastructure as code and secrets. EIP reads the SARIF 2.1.0 files those scanners write and treats each result as a finding. One suppression policy, one fingerprint scheme and one gate then cover the built-in checks and the scanners together.

EIP does not run the scanners and does not choose them. A scanner is a job that you run before the review and that writes a `.sarif` file.

## How it works

1. A scanner job writes SARIF to a directory outside the checkout.
2. `EIP_INGEST_DIR` names that directory when the Review Host runs.
3. The `ingest:` section of the policy lists the sources: a name, a file or glob inside the directory, and how to treat the results.
4. The `SarifIngest` plugin reads each file and reports every result in scope as a finding. The rule is `<name>.<scanner rule id>`, for example `deps.DEP-0001`.

The directory must be outside the checkout. A pull request can change any file in the checkout, so EIP refuses an ingest directory that lies inside it or that contains it, and refuses a directory that is a symbolic link. A pull request therefore cannot add, change or hide scanner output. Policy is read from the base commit by default, so a pull request cannot add a source either. See [Policy cookbook](Policy-cookbook.md#how-the-overlay-works).

The `ingest-artifacts` input of the reusable workflow, which downloads scanner artefacts from the same run into the ingest directory, is planned and not built yet. Until it exists, set `EIP_INGEST_DIR` where you run the Review Host.

## Policy

```yaml
ingest:
  - name: deps
    path: scans/dependencies.sarif
    advisory: true
    scope: changed
    severityMap:
      error: Major
      warning: Minor
      note: Info
  - name: secrets
    path: scans/secrets.sarif
    advisory: false
    allowInlineSuppression: false
    severityMap:
      error: Blocker
      warning: Blocker
```

| Key | Meaning |
|-----|---------|
| `name` | A letter, then letters, digits, `_` or `-`, at most 32 characters. It prefixes every rule id, so it appears in suppressions and `eip-ignore` markers. |
| `path` | A file or glob, relative to the ingest directory. `**` matches any number of directories, `*` stays inside one. |
| `advisory` | `true` (default): the source's findings are reported and never gate. `false`: they gate like the deterministic checks. `findings.json` shows `advisoryOnly: true` for an advisory source. |
| `scope` | `changed` (default): results in files the pull request changes. `lines`: results on lines the pull request adds. `all`: every result inside the repository. |
| `severityMap` | SARIF level to `Info`, `Minor`, `Major` or `Blocker`. Defaults: `error` is `Major`, `warning` is `Minor`, `note` and `none` are `Info`. |
| `maxFindings` | Findings reported from the source, the most severe first. Default 200, at most 2000. |
| `allowInlineSuppression` | `true` (default): an `eip-ignore` marker in a changed file can suppress the source's findings. `false`: only policy suppressions can. |

With the default `gate.failThreshold` of `Blocker`, a source gates only when `severityMap` maps a level to `Blocker`, or when you lower the threshold.

## What is read

- Results from every run in the file. The level comes from the result, then from the rule's default level, then `warning`.
- The message text, with control and invisible characters removed and at most 500 characters.
- The first location: the artefact URI and the start line. A `file:` URI or an absolute path counts when it lies under the checkout; any `uriBaseId` is read as the checkout root. Percent-encoding is decoded first. A path with a `..` segment, another URI scheme or a path outside the checkout is refused, and the run reports how many results were skipped.
- Results the scanner marks as suppressed, and results of kind `pass` or `notApplicable`, are not findings.

Code snippets in the SARIF file are not read, so a secret that a scanner quotes in its output is not copied into the EIP artefacts. Check what the scanner puts in its message text and report format: keep message text free of matched secrets.

## Limits and notes

Each file is at most 10 MB, a run reads at most 50 files, and a symbolic link, a directory or a file outside the ingest directory is refused. A file that is not valid JSON or has no `runs` array, a source whose path matches no file, and every refusal become Info `EIP-Config` findings. They never gate. A scanner that did not run therefore does not fail the gate on its own; require the scanner job as a separate check if its absence must block a merge.

Suppressions, fingerprints, the baseline and `gate.newFindingsOnly` apply as they do to every other finding. A policy suppression names the rule, for example:

```yaml
suppressions:
  - rule: deps.DEP-0001
    file: src/legacy/**
    reason: Fix scheduled with the package owner
    expires: 2027-03-31
```

## Recipes

Each recipe runs the scanner so that it writes SARIF with repository-relative paths, then copies the file into the ingest directory. The commands show the usual shape; check the scanner's own documentation for the current flags. These are recipes, not recommendations: use the scanners your team already runs.

### A dependency scanner that emits SARIF (Trivy)

```bash
mkdir -p "$RUNNER_TEMP/eip-ingest"
trivy fs --scanners vuln --format sarif --output "$RUNNER_TEMP/eip-ingest/dependencies.sarif" .
```

```yaml
ingest:
  - name: deps
    path: dependencies.sarif
    scope: changed
    severityMap: { error: Major, warning: Minor, note: Info }
```

Dependency findings sit in the lock file, so `scope: changed` reports them when the pull request changes that file.

### Static analysis rules (Semgrep OSS)

```bash
semgrep scan --config <ruleset> --sarif --output "$RUNNER_TEMP/eip-ingest/semgrep.sarif" .
```

```yaml
ingest:
  - name: semgrep
    path: semgrep.sarif
    scope: lines
```

`scope: lines` keeps results on added lines, which suits rules about new code.

### Infrastructure as code (Checkov)

```bash
checkov -d infra --output sarif --output-file-path "$RUNNER_TEMP/eip-ingest"
```

Checkov writes `results_sarif.sarif` into that directory.

```yaml
ingest:
  - name: iac
    path: results_sarif.sarif
    scope: changed
    severityMap: { error: Major, warning: Minor }
```

### Secrets (Gitleaks)

```bash
gitleaks detect --source . --report-format sarif --report-path "$RUNNER_TEMP/eip-ingest/secrets.sarif" --redact
```

```yaml
ingest:
  - name: secrets
    path: secrets.sarif
    advisory: false
    allowInlineSuppression: false
    severityMap: { error: Blocker, warning: Blocker, note: Blocker }
```

A secret is a finding that a marker in the pull request must not hide, so the recipe sets `allowInlineSuppression: false`. Only a policy suppression, which is read from the base commit, can suppress it. Ask the scanner to redact the secret in its output.

## Check a source

1. Run the scanner and look at the SARIF file: it should have `runs[].results[]` with `locations[0].physicalLocation.artifactLocation.uri` set.
2. Set `EIP_INGEST_DIR` to the directory and run the Review Host with the policy.
3. Read `findings.json`: the findings have `sourcePlugin: "SarifIngest"` and the rule `<name>.<id>`. Any Info `EIP-Config` finding says why a file or result was skipped.
4. Start with `advisory: true`. Set `advisory: false` for a source when its results are trusted.
