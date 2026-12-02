# Secret scan

The `SecretScan` check matches regular expressions against the lines that a pull request adds. Each pattern is a fixed prefix with a length and a character set, so a match is the shape of a provider credential and not a guess from randomness. The base policy ships 13 named patterns. A dedicated secret scanner, run through [`ingest`](Ingest-scanner-results.md), is the recommended control; the built-in scan is a fast first check that needs no extra job.

## What a finding holds

- The id is `SecretScan-<pattern id>`, for example `SecretScan-aws-access-key`, at the file and the line in the file at the pull request head.
- The message names the pattern, `Potential secret detected (pattern: <id>).`, and never the matched text. `findings.json`, `report.md`, `results.sarif`, the sticky comment and the run log carry no part of the secret. The fingerprint is made from the rule, the file, the line and the message, not from the line's text.
- A `SecretScan` finding never carries a fix, so a pull request suggestion never copies the line.
- A secret on a line that the pull request did not add is not reported. A file that the diff parser cannot follow is read whole, and its secrets are reported once.
- The secret scan reads files that [`paths.exclude`](Policy-cookbook.md#exclude-paths) removes from the other checks. `secretScan.excludePaths` skips a path in the scan.
- With `gate.newFindingsOnly`, `SecretScan` findings still gate when they are in the baseline.
- Before any AI call, every pattern also redacts the diff, the pull request text and the work-item text: the match becomes `[REDACTED:<id>]`.

## Built-in patterns

| Id | Matches | Severity |
|----|---------|----------|
| `aws-access-key` | An AWS access key id: `AKIA` (long-term) or `ASIA` (temporary) and 16 upper-case letters or digits | `Blocker` |
| `github-pat` | A GitHub classic personal access token: `ghp_` and at least 36 letters or digits | `Blocker` |
| `github-token` | A GitHub OAuth (`gho_`), user-to-server (`ghu_`), server-to-server (`ghs_`) or refresh (`ghr_`) token: the prefix and 36 to 255 letters or digits | `Blocker` |
| `github-fine-grained-pat` | A GitHub fine-grained personal access token: `github_pat_` and 60 to 255 letters, digits or underscores | `Blocker` |
| `slack-token` | A Slack token: `xoxb-`, `xoxa-`, `xoxp-`, `xoxr-` or `xoxs-` and at least 10 letters, digits or hyphens | `Blocker` |
| `stripe-secret-key` | A Stripe live secret key (`sk_live_`) or restricted key (`rk_live_`) and 24 to 99 letters or digits | `Blocker` |
| `google-api-key` | A Google API key: `AIza` and 35 letters, digits, hyphens or underscores | `Blocker` |
| `private-key` | A PEM private key header: RSA, DSA, EC, OpenSSH, encrypted or PGP private key, or a plain PKCS#8 private key | `Blocker` |
| `jwt` | A JSON Web Token: three base64url segments, the header and the payload each starting `eyJ` | `Minor` |
| `npm-token` | An npm access token: `npm_` and 36 letters or digits | `Blocker` |
| `azure-storage-account-key` | A storage account key in a connection string: `AccountKey=` and 86 base64 characters followed by `==` | `Blocker` |
| `openai-api-key` | An OpenAI API key: `sk-` and 32 to 64 letters or digits, or `sk-proj-` and 40 to 200 letters, digits, hyphens or underscores, not inside a longer word | `Blocker` |
| `anthropic-api-key` | An Anthropic API key: `sk-ant-` and 40 to 200 letters, digits, hyphens or underscores, not inside a longer word | `Blocker` |

`jwt` is `Minor` because many tokens in a repository are short-lived or belong to a test. The other patterns are `Blocker`, the default of `secretScan.severity`. The definitions, with a description for each, are in [`review-host/policy/policy.yml`](../../review-host/policy/policy.yml).

Every quantifier in the built-in patterns has a fixed or bounded length, and none is nested, so a pattern cannot backtrack catastrophically. Each pattern is built once per run with a one-second match timeout; a pattern that times out is skipped for that line.

## Limits

- **No entropy detection.** A secret with no known prefix, such as a database password, a signing key in a variable or a random token from an in-house service, is not found. Add a pattern for a prefix that you control, or use a dedicated scanner.
- **No validity checks.** A match is the shape of a credential. EIP does not call the provider, so it cannot tell a live key from a revoked or a made-up one, and a documentation example in the right shape is reported.
- **Shapes change.** A provider can change a prefix or a length. A token in a new format is not found until a pattern describes it.
- **Added lines only.** A secret that is already in the history is not found, and the scan does not read the history.
- **A pattern is a regular expression on one line.** A secret split over several lines, except the private key header, is not found. An encoded or encrypted secret is not found.

## Change the patterns

The `secretScan` section of a repository policy replaces the base section as a whole. A policy that omits the section uses the 13 built-in patterns. A policy that sets `secretScan` lists every pattern it wants, so copy the list from the base policy and add your own.

Each pattern has these keys:

| Key | Meaning |
|-----|---------|
| `id` | The name in the finding id and in `[REDACTED:<id>]`. Keep it stable: suppressions, baselines and fingerprints use it. |
| `regex` | A .NET regular expression, matched against one added line. Keep it bounded: a fixed prefix, a character class and a length range. |
| `severity` | `Info`, `Minor`, `Major` or `Blocker` (case-insensitive). Optional: the pattern uses `secretScan.severity` when it is absent. A value that is not one of the four raises an Info note and the pattern uses the section severity. |
| `description` | What the pattern matches, for the people who read the policy. Optional; it is not written to any artefact. |

```yaml
secretScan:
  enabled: true
  severity: Blocker
  patterns:
    - id: acme-live-key
      description: "Live key of the acme payments service: acme_live_ and 24 letters or digits."
      regex: "acme_live_[A-Za-z0-9]{24}"
    - id: acme-sandbox-key
      description: "Sandbox key; it opens no real account."
      severity: Minor
      regex: "acme_test_[A-Za-z0-9]{24}"
  excludePaths:
    - "docs/samples/**"
```

To silence a finding, use a policy suppression with the finding id, which comes from the base commit:

```yaml
suppressions:
  - rule: SecretScan-jwt
    file: tests/fixtures/**
    reason: Test tokens with a one-minute lifetime
    expires: 2027-06-30
```

A `// eip-ignore:SecretScan-jwt` marker on or above the line also works while `inlineSuppressions.enabled` is true, but a pull request can add its own marker. An `eip-ignore-file` entry that names `SecretScan` is not honoured. See [Suppressions with expiry](Policy-cookbook.md#suppressions-with-expiry).

## Recommended control: a dedicated scanner through `ingest`

Run a dedicated secret scanner in its own job, write its SARIF file, and let EIP read it with [`ingest`](Ingest-scanner-results.md). A dedicated scanner typically reads the history, detects by entropy and context, and can verify a credential with its provider. The built-in scan does none of the three. EIP then gates on the scanner's results with the same suppressions, fingerprints and baseline as every other finding. Keep the built-in scan on: it needs no job, runs in the review itself and catches the common shapes even when the scanner job fails.

The scanner job, in outline (see [Use the reusable workflow](Ingest-scanner-results.md#use-the-reusable-workflow) for the whole caller workflow and [Recipes](Ingest-scanner-results.md#recipes) for a worked secrets recipe):

```yaml
jobs:
  scan-secrets:
    runs-on: ubuntu-latest
    permissions:
      contents: read
    steps:
      - uses: actions/checkout@<full-sha> # vX.Y.Z
        with:
          persist-credentials: false
      # Scanner configuration and ignore files come from the base commit, in a separate path.
      - uses: actions/checkout@<full-sha> # vX.Y.Z
        with:
          ref: ${{ github.event.pull_request.base.sha }}
          path: base-config
          persist-credentials: false
      - run: |
          mkdir -p scan-out
          <secret scanner command> --config base-config/<config file> \
            --format sarif --output scan-out/secrets.sarif --redact .
      - uses: actions/upload-artifact@<full-sha> # vX.Y.Z
        with:
          name: scan-secrets
          path: scan-out/secrets.sarif
          retention-days: 1

  eip:
    needs: scan-secrets
    if: ${{ !cancelled() && !github.event.pull_request.draft }}
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@EIP_REF
    with:
      eip-ref: EIP_REF
      ingest-artifacts: scan-secrets
```

The policy lists the artefact as a gating source and maps both SARIF levels of a secret result to `Blocker`:

```yaml
ingest:
  - name: secrets
    path: scan-secrets/secrets.sarif
    advisory: false
    allowInlineSuppression: false
    scope: changed
    severityMap:
      error: Blocker
      warning: Blocker
```

- Use the scanner's option that redacts the matched text, and check its message text: EIP copies the message of a result (at most 500 characters), and does not read code snippets.
- `advisory: false` makes the source gate, and a missing or unreadable file then raises `secrets.ingest-incomplete`, which gates. Keep the caller workflow and the scanner configuration protected, as [Scanners run on the pull request](Ingest-scanner-results.md#scanners-run-on-the-pull-request) describes.
- `scope: changed` reports results in the files that the pull request changes. `scope: lines` reports only results on added lines, like the built-in scan.
- `gate.newFindingsOnly` exempts the built-in `SecretScan` from the baseline but not an ingested source, so do not rely on it to keep gating on an existing secret in a scanner's results.
- A secret that reached a commit is exposed whatever the gate says: revoke and rotate it, then remove it.
