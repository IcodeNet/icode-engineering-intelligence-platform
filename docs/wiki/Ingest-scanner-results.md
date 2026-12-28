# Ingest scanner results

Many teams already run scanners for dependencies, licences, infrastructure as code and secrets. EIP reads the SARIF 2.1.0 files those scanners write and treats each result as a finding. One suppression policy, one fingerprint scheme and one gate then cover the built-in checks and the scanners together.

EIP does not run the scanners and does not choose them. A scanner is a job that you run before the review and that writes a `.sarif` file.

## How it works

1. A scanner job writes SARIF to a directory outside the checkout, or uploads it as an artefact for the reusable workflow.
2. `EIP_INGEST_DIR` names that directory when the Review Host runs.
3. The `ingest:` section of the policy lists the sources: a name, a file or glob inside the directory, and how to treat the results.
4. The `SarifIngest` plugin reads each file and reports every result in scope as a finding. The rule is `<name>.<scanner rule id>`, for example `deps.DEP-0001`.

The directory must be outside the checkout. A pull request can change any file in the checkout, so EIP refuses an ingest directory that lies inside it, that contains it, or that reaches it through a symbolic link. A pull request therefore cannot place or edit files in the ingest directory by changing the checkout. What the scanners write into that directory still depends on what they scan and how they are configured: see [Scanners run on the pull request](#scanners-run-on-the-pull-request). Policy is read from the base commit by default, so a pull request cannot add a source either. See [Policy cookbook](Policy-cookbook.md#how-the-overlay-works).

Set `EIP_INGEST_DIR` where you run the Review Host. The reusable workflow sets it for you when you pass the `ingest-artifacts` input.

## Use the reusable workflow

The `ingest-artifacts` input of the reusable review workflow names artefacts that your scanner jobs upload earlier in the same workflow run. The workflow downloads each one to `$RUNNER_TEMP/eip-ingest/<name>`, outside the checkout, and sets `EIP_INGEST_DIR` to `$RUNNER_TEMP/eip-ingest` for the Review Host. The input needs `eip-ref` and defaults to empty, which ingests nothing.

```yaml
jobs:
  scan-deps:
    runs-on: ubuntu-latest
    permissions:
      contents: read
    steps:
      # The pull request head is what gets scanned.
      - uses: actions/checkout@<full-sha> # vX.Y.Z
        with:
          persist-credentials: false
      # Scanner configuration, rule sets and ignore files come from the base commit, in a separate path.
      - uses: actions/checkout@<full-sha> # vX.Y.Z
        with:
          ref: ${{ github.event.pull_request.base.sha }}
          path: base-config
          persist-credentials: false
      - run: |
          mkdir -p scan-out
          <scanner command> --config base-config/<config file> --ignore-file base-config/<ignore file> \
            --format sarif --output scan-out/dependencies.sarif .
      - uses: actions/upload-artifact@<full-sha> # vX.Y.Z
        with:
          name: scan-deps
          path: scan-out/dependencies.sarif
          retention-days: 1

  eip:
    needs: scan-deps
    if: ${{ !cancelled() && !github.event.pull_request.draft }}
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@EIP_REF
    with:
      eip-ref: EIP_REF
      ingest-artifacts: scan-deps
```

Each artefact lands in a directory named after it, so the policy `path` starts with the artefact name:

```yaml
ingest:
  - name: deps
    path: scan-deps/dependencies.sarif   # or scan-deps/*.sarif
    advisory: true
    scope: changed
```

- `ingest-artifacts` is a comma-separated list of at most 10 names. A name has at most 64 characters: letters, digits, `.`, `_` and `-`, starting with a letter or digit. The names are configuration of the calling workflow, not of the pull request; an invalid name fails the step with an error that names the problem.
- List the scanner jobs in `needs` of the job that calls the workflow, so the artefacts exist when the review starts. `!cancelled()` lets the review run when a scanner job fails, and a scanner job that fails to upload leaves the artefact missing.
- A missing artefact does not fail the job. Each named artefact has its own download step, which continues when the artefact is missing; a later step logs a notice, the source then finds no file, and the Review Host reports an Info note for an advisory source and `<name>.ingest-incomplete` for a source with `advisory: false`, which gates.
- A download step that does not succeed, for example when the downloaded file does not match its recorded fingerprint (a digest mismatch), has its folder removed before the Review Host reads the ingest directory, so files it left behind are never read. The workflow logs a warning, and the artefact then counts as missing.
- The download reads only artefacts of the current run. It needs no scope beyond the four the caller already grants (`contents`, `pull-requests`, `issues`, `security-events`): the action reads same-run artefacts with the runner's own artefact credential, not the `GITHUB_TOKEN` scopes. A caller needs no `actions: read` for it.
- The directory is emptied before the download, so only the named artefacts are read. Artefacts are extracted as files, and any symbolic link that an artefact contains is removed before the Review Host runs; the Review Host also refuses a symbolic link.
- The artefact content is written by the scanner job, which usually scans the pull request. See [Scanners run on the pull request](#scanners-run-on-the-pull-request); the scanner job, not the review job, is where the boundary matters. Do not give the scanner job write access to anything beyond its artefact.
- **The artefacts are as trusted as the caller workflow and the scanner jobs.** On a `pull_request` event the caller workflow file comes from the pull request's merge ref, so a pull request can change `ingest-artifacts`, remove or edit a scanner job, or add a job that uploads an artefact under a listed name. Artefact names are unique within a run and the first upload wins, so a job of the pull request that runs before the real scanner can supply the content. A fork pull request has no secrets, but the review still ingests what its same-run jobs produced. To keep the boundary meaningful:
  - Keep scanner configuration, rule sets and ignore files on the base branch, as in the example above.
  - Protect the caller workflow so a pull request cannot change which jobs run or what they upload: a required workflow or a ruleset that requires the workflow from the base branch, and CODEOWNERS on `.github/workflows/` with required code-owner review.
  - Leave a source `advisory: true` unless the caller workflow is protected. Set `advisory: false` only for a source whose artefact comes from a protected scanner job.
- The workflow's own artefacts use the `artifact-prefix` (`eip-findings`, `eip-report` and so on); choose scanner artefact names that do not start with it.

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
| `advisory` | `true` (default): the source's findings are reported and never gate. `false`: they gate like the deterministic checks. `findings.json` shows `advisoryOnly: true` for an advisory source. A value that is not a boolean is read as `true` and reported in an Info note, so a typo such as `flase` leaves the source advisory: check the note when you turn a source into a gate. |
| `scope` | `changed` (default): results in files the pull request changes. `lines`: results on lines the pull request adds. `all`: every result inside the repository. |
| `severityMap` | SARIF level to `Info`, `Minor`, `Major` or `Blocker`. Defaults: `error` is `Major`, `warning` is `Minor`, `note` and `none` are `Info`. |
| `maxFindings` | Findings reported from the source, the most severe first. Results with the same rule, file, line, message and secret flag are reported once, at the most severe of their levels, and count once. Default 200, at most 2000. The cap applies before suppressions and the baseline, so for a source with `advisory: false` an overflow is an incomplete read (see below); set it above the number of results the scanner can produce. |
| `secrets` | `true`: the source is a dedicated secret scanner, so every finding it reports is a secret finding (see [Secret scanners](#secret-scanners)). Default `false`, but a known secret scanner is marked without it. A value that is not a boolean is read as `true` and reported in an Info note. |
| `allowInlineSuppression` | Whether an `eip-ignore` marker in a changed file can suppress the source's findings. The default follows `advisory`: `true` for an advisory source, `false` for a gating one. A gating source defaults to `false` because with `scope: changed` every finding sits in a file the pull request controls, so a marker could hide the finding that blocks the merge; only a policy suppression, read from the base commit, can suppress it. Set `true` on a gating source only when its findings are not security relevant. A value that is not a boolean is read as `false`. |

A SARIF location reads a backslash as a folder separator, because Windows scanners write one, so a result on `src\config.js` arrives as `src/config.js`. Git keeps a backslash as part of a file name, so `src\config.js` and `src/config.js` can be two changed files, and the location cannot say which it means. Ingest counts the result for both: with `scope: lines` it is kept when its line is added in either file, so it is never dropped for being on the other one. This can keep a result on a line that the pull request added only to the other file, which is the safe direction.

With the default `gate.failThreshold` of `Blocker`, a source gates only when `severityMap` maps a level to `Blocker`, or when you lower the threshold.

`gate.newFindingsOnly` treats an ingested finding that is in the baseline as existing, so it does not gate. The built-in `SecretScan` check is exempt from that rule, and so is a secret finding of an ingested source (see [Secret scanners](#secret-scanners)); an ingested finding that is not a secret finding is not. The `<name>.ingest-incomplete` finding of a gating source always gates, even when a baseline already holds it, so a scanner that stays broken keeps failing the gate.

## Secret scanners

A result of a dedicated secret scanner (Gitleaks, TruffleHog, detect-secrets, GitHub secret scanning) is a secret finding, treated like a finding of the built-in `SecretScan` check:

- no recorded dismissal applies to it, and `/eip dismiss` refuses it;
- `results.sarif` never records a suppression for it, so a consumer that honours SARIF suppressions never hides it;
- an `eip-ignore-file` marker does not suppress it; a policy suppression, which is read from the base commit, can. A marker entry that names its rule has no effect, and one Info `EIP-Config` note reports how many such entries the run found;
- `gate.newFindingsOnly` does not exempt it when it is in the baseline;
- no fix or suggestion is written on its line.

`findings.json` marks it with `secret: true` (since schema 1.6). A result is a secret finding when any of these holds:

1. the source sets `secrets: true`;
2. the source name or the SARIF `tool.driver.name` is a known secret scanner: after removing everything but letters and digits and lower-casing, it is or contains `gitleaks`, `trufflehog` or `secret` (so `Gitleaks-pr`, `detect-secrets` and `github-secret-scanning` match);
3. the SARIF rule or the result has a `properties.tags` entry that contains `secret` after the same normalisation as the names: letters and digits only, lower-case (so `Secrets`, `sec-ret` and a tag with a zero-width character inside the word match). Every tag is read, however many there are; the size limit of the file bounds the work.

The three tests are combined and cannot be switched off, so a policy that leaves out `secrets` never makes a known scanner dismissable. The marking is by name and tag because the scanner output comes from outside the pull request, and a list of names is enough for the common scanners; `secrets: true` covers the rest. A source that is not a secret scanner is unaffected, and a name that contains `secret` for another reason is marked too, which only makes its findings harder to dismiss.

## What is read

- Results from every run in the file. The level comes from the result, then from the rule's default level, then `warning`.
- The message text, or the rule's short description when the result has no message text. Control and invisible characters are removed first, then the text is taken back to a whitespace break within 2,000 characters (a longer text with no whitespace becomes `***`), then credential shapes (cloud keys, tokens, private key headers, connection string secrets, credentials in URLs and long mixed runs of letters and digits) are replaced by `***`, then the text is cut to at most 500 characters. The mask runs before the cut, so a secret that straddles the cut is still hidden. Every ingested finding is masked this way, a secret finding and any other.
- The rule id. It is not masked, because it is part of the finding rule and its fingerprint; the finding rule keeps its ASCII letters, digits, `.`, `_` and `-`, every other character becomes `_`, and the rule is cut to a bounded length.
- The first location: the artefact URI and the start line. A `file:` URI or an absolute path counts when it lies under the checkout; any `uriBaseId` is read as the checkout root. Percent-encoding is decoded first. A path with a `..` segment, a URI with a query or a fragment (a literal `?` or `#`; the percent-encoded `%3F` and `%23` are file name characters), another URI scheme or a path outside the checkout is refused, and the run reports how many results were skipped.
- The artefact path, decoded and made relative to the checkout, becomes the finding's `File` value. It is not masked, because it names the file that the finding, its fingerprint, the annotations and suppressions refer to. A path with a control character is refused, and any other path, including one that looks like a credential, reaches the artefacts unchanged.
- Results the scanner marks as suppressed, and results of kind `pass` or `notApplicable`, are not findings.

Code snippets, region text and rule help text in the SARIF file are not read, so the code a scanner quotes is not copied into the EIP artefacts, for a secret finding or any other. A secret that a scanner echoes in its message is hidden when it has a known credential shape; a secret with no recognisable shape is not, so also keep the matched text out of the scanner's report (for example with `--redact`).

## Limits and notes

Each file is at most 10 MB, a run reads at most 50 files, at most 20000 results are read from a file and at most 20000 are held per source. When a limit applies, the most severe results are kept, so a flood of minor results cannot push a severe one out. A matching file that is not safe to read is refused, without waiting on it, and named with the reason: "it is a symbolic link or under one" for a symbolic link, "it is not a regular file" for a directory, a named pipe (a file that passes data from one program to another), a socket or a device, and "it is outside the ingest directory" for a path that leaves it. A file that passes these checks but is swapped for a named pipe or another special file before it is opened is refused by the open, and named as a file that "cannot be read or is larger than 10 MB". For an advisory source the reason is an Info `EIP-Config` note; for a gating source it is part of the `<name>.ingest-incomplete` finding, which says that the results were not fully read. Paths in `path` match case-sensitively.

What happens when results were not fully read depends on the source:

- An **advisory** source reports an Info `EIP-Config` note and carries on. It never gates.
- A source with `advisory: false` fails closed. When its results were not fully read, the run reports one finding `<name>.ingest-incomplete` that is not advisory and has the source's highest mapped severity, at least `Major`. The cases are: `EIP_INGEST_DIR` unset or refused, no file matching `path`, a refused, oversize, unreadable or malformed file, a file with no `runs` array, a file or result limit reached, more than `maxFindings` results in scope, an ingest directory listing cut at 2000 entries or 5 levels, and a result whose location is outside the repository. When the listing is cut at 2000 entries, the entries it keeps are not simply the first 2000 by name, nor the first 2000 the file system returned. From each folder the listing reads at most 2001 entries (one more than the cap, so it can tell that the cap was passed) in the order the file system returns them, sorts those by name, and counts them, folders included, against one cap of 2000 for the whole walk. Within one folder the entries are counted in name order, and its subfolders are opened after it in reverse name order (the walk keeps the folders still to open on a stack, so the last one added is opened first), so the entries of a subfolder that sorts later count before those of one that sorts earlier. So which entries are kept depends first on the file system's order and then on their names, and an entry that was not read can have a name that sorts before entries that were kept. That order is not specified: on ext4 (the usual Linux file system) it follows a hash of each name, and on Windows it is often by name, ignoring upper and lower case, but Windows does not promise any order. The note says so: "the ingest directory holds more than 2000 entries; 2000 were listed (folders included), chosen by the order the file system returned them in and then by name, so not necessarily the first 2000 by name". The listing is marked as cut either way, so a source with `advisory: false` still gets its `ingest-incomplete` finding. The finding cannot be suppressed by an `eip-ignore` marker; a policy suppression for `<name>.ingest-incomplete` can, for example when a scanner is retired.

Configuration problems in the `ingest:` list itself (a bad name, an unusable path) are Info notes for every source.

Suppressions, fingerprints, the baseline and `gate.newFindingsOnly` apply as they do to every other finding. A policy suppression names the rule, for example:

```yaml
suppressions:
  - rule: deps.DEP-0001
    file: src/legacy/**
    reason: Fix scheduled with the package owner
    expires: 2027-03-31
```

## Scanners run on the pull request

The ingest directory is outside the checkout, but a scanner usually scans the pull request, and the pull request can steer what it reports. EIP ingests what the scanner wrote, and drops results the scanner marks as suppressed, so these all hide results from EIP too:

- In-source suppressions: `# nosemgrep`, `checkov:skip`, `gitleaks:allow` and similar comments in a changed file.
- Ignore files and baselines in the checkout: `.gitleaksignore`, `.trivyignore`, a scanner's own baseline file.
- Scanner configuration and rule sets in the checkout, including which paths are scanned.
- Custom checks. Checkov can load custom checks from the directory it scans; a custom check is code from the pull request that runs in the scanner job and can write to any path that job can write to, including the ingest directory.

To keep the boundary meaningful:

- Run the scanner with configuration, rule sets and ignore files from the base commit or from a pinned location, not from the pull request. Disable loading of checks or rules from the scanned tree where the scanner allows it.
- Run the scanner in a separate job that has no write access to the ingest directory from the pull request's code, and pass the SARIF file to the review as an artefact.
- Treat an in-source suppression as author-controlled. A reviewer, or a code owner for the file, decides whether it is acceptable.

## Recipes

Each recipe runs the scanner so that it writes SARIF with repository-relative paths into the ingest directory. The commands show the usual shape; check the scanner's own documentation for the current flags. Several scanners exit non-zero when they find something; the recipes turn that off, because the review decides the outcome. Run each from the base commit's configuration, as described above. These are recipes, not recommendations: use the scanners your team already runs.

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

Dependency findings sit in the lock file, so `scope: changed` reports them when the pull request changes that file. Trivy honours a `.trivyignore` file; take it from the base commit.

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

`scope: lines` keeps results on added lines, which suits rules about new code. Semgrep honours `# nosemgrep` comments in the scanned files.

### Infrastructure as code (Checkov)

```bash
checkov -d infra --output sarif --output-file-path "$RUNNER_TEMP/eip-ingest" --soft-fail
```

`--soft-fail` stops a non-zero exit when checks fail. Checkov's SARIF documentation does not state the output file name, so point `path` at a glob rather than a fixed name, and check the file the scanner wrote:

```yaml
ingest:
  - name: iac
    path: "results*.sarif"
    scope: changed
    severityMap: { error: Major, warning: Minor }
```

### Secrets (Gitleaks)

```bash
gitleaks git --report-format sarif --report-path "$RUNNER_TEMP/eip-ingest/secrets.sarif" --redact --exit-code 0 .
```

`gitleaks dir` scans a directory instead of git history. `--exit-code 0` stops a non-zero exit when leaks are found, and `--redact` keeps the secret out of the report.

```yaml
ingest:
  - name: secrets
    path: secrets.sarif
    advisory: false
    allowInlineSuppression: false
    secrets: true
    severityMap: { error: Blocker, warning: Blocker, note: Blocker }
```

`allowInlineSuppression: false` stops an `eip-ignore` marker from hiding a finding. It does not stop Gitleaks itself from dropping a result because of a `gitleaks:allow` comment or a `.gitleaksignore` file in the pull request, so run Gitleaks with the base commit's ignore file and configuration. Only a policy suppression, which is read from the base commit, can suppress the finding in EIP.

## Check a source

1. Run the scanner and look at the SARIF file: it should have `runs[].results[]` with `locations[0].physicalLocation.artifactLocation.uri` set.
2. Set `EIP_INGEST_DIR` to the directory and run the Review Host with the policy.
3. Read `findings.json`: the findings have `sourcePlugin: "SarifIngest"` and the rule `<name>.<id>`. Any Info `EIP-Config` finding says why a file or result was skipped.
4. Start with `advisory: true`. Set `advisory: false` for a source when its results are trusted.
