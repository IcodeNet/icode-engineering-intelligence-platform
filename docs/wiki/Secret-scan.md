# Secret scan

The `SecretScan` check matches regular expressions against the lines that a pull request adds. Each pattern is a fixed prefix with a length and a character set, so a match is the shape of a provider credential and not a guess from randomness. The base policy ships 21 named patterns. A dedicated secret scanner, run through [`ingest`](Ingest-scanner-results.md), is the recommended control; the built-in scan is a fast first check that needs no extra job.

## What a finding holds

- The id is `SecretScan-<pattern id>`, for example `SecretScan-aws-access-key`, at the file and the line in the file at the pull request head.
- The message names the pattern, `Potential secret detected (pattern: <id>).`, and never the matched text. `findings.json`, `report.md`, `results.sarif`, the sticky comment and the run log carry no part of the secret. The fingerprint is made from the rule, the file, the line and the message, not from the line's text.
- A `SecretScan` finding never carries a fix, so a pull request suggestion never copies the line.
- A secret on a line that the pull request did not add is not reported. A file that the diff parser cannot follow is read whole, and its secrets are reported once. A file whose name is not valid UTF-8 (git writes it in quotes with escapes that do not form text, such as `"src/caf\351.js"`) is not read whole, because opening it by that name could open a different file: its added lines in the diff are still scanned, and an Analysis limits entry says the file was not read whole. This applies only to a diff that git wrote with quoted names. The host's own runs call git with `core.quotePath` off, so git writes such a byte as it is, and it becomes U+FFFD when the host reads git's output as text; in those runs such a file is still merged with a file whose name holds U+FFFD. Reading git's output as bytes, so that the host's own runs keep such names apart too, is planned.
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
| `slack-token` | A Slack token: `xoxb-`, `xoxa-`, `xoxp-`, `xoxr-`, `xoxs-` or `xoxe-`, or an app-level `xapp-`, a digit and a hyphen, then at least 10 letters, digits or hyphens. A rotating token such as `xoxe.xoxb-1-...` or `xoxe.xoxp-1-...` matches through its `xoxb-` or `xoxp-` part | `Blocker` |
| `stripe-secret-key` | A Stripe live secret key (`sk_live_`) or restricted key (`rk_live_`) and 24 to 99 letters or digits | `Blocker` |
| `google-api-key` | A Google API key: `AIza` and 35 letters, digits, hyphens or underscores | `Blocker` |
| `private-key` | A PEM private key header: RSA, DSA, EC, OpenSSH, encrypted or PGP private key, or a plain PKCS#8 private key | `Blocker` |
| `jwt` | A JSON Web Token: three base64url segments, the header and the payload each starting `eyJ`. The header must not follow a letter, digit, `_` or `-`, so `xeyJ...` is not matched | `Minor` |
| `npm-token` | An npm access token: `npm_` and 36 letters or digits | `Blocker` |
| `azure-storage-account-key` | A storage account key in a connection string: `AccountKey=` and 86 base64 characters followed by `==` | `Blocker` |
| `openai-api-key` | An OpenAI API key: `sk-` and 32 to 64 letters or digits, or `sk-proj-`, `sk-svcacct-` (service account) or `sk-admin-` (admin) and 40 to 200 letters, digits, hyphens or underscores, not inside a longer word | `Blocker` |
| `anthropic-api-key` | An Anthropic API key: `sk-ant-` and 40 to 200 letters, digits, hyphens or underscores, not inside a longer word | `Blocker` |
| `gitlab-pat` | A GitLab personal, project, group or impersonation access token: `glpat-` and 20 to 300 letters, digits, hyphens or underscores. The older shape has 20 characters after the prefix; the newer routable shape, which carries routing data and a checksum, is longer and ends in a dotted suffix (a dot, a 2-character version, a dot, then 9 lower-case letters or digits that hold the payload length and the checksum, with no letter, digit, hyphen or underscore straight after), which the match includes so that redaction hides the whole token | `Blocker` |
| `slack-webhook-url` | A Slack incoming webhook address, which lets anyone who has it post to a channel: `hooks.slack.com/services/`, a workspace id (`T` and 8 to 12 upper-case letters or digits), a webhook id (`B` and 8 to 12) and a 24-character secret | `Blocker` |
| `pypi-token` | A PyPI upload token: `pypi-`, then `AgEIcHlwaS5vcmc` (the fixed start of every token that pypi.org issues: it is the encoded name `pypi.org`), then at least 110 URL-safe base64 characters, so at least 130 characters in all | `Blocker` |
| `huggingface-token` | A Hugging Face user access token: `hf_` and 34 letters, not inside a longer word, so a name such as `hf_hub_download` is not matched | `Blocker` |
| `dotenvx-private-key` | A dotenvx private key, which decrypts an encrypted `.env` file: a `DOTENV_PRIVATE_KEY` variable, optionally with an environment suffix such as `_PRODUCTION`, set with `=` or `:` to 64 hexadecimal characters, with or without the `DOTENV-PRIVATE-KEY-` prefix of the newer shape | `Blocker` |
| `dotenv-vault-key` | A dotenv-vault decryption key (`DOTENV_KEY`), which decrypts a `.env.vault` file: `dotenv://:key_`, 64 hexadecimal characters and `@` | `Blocker` |
| `sendgrid-api-key` | A SendGrid (Twilio) API key, 69 characters in all: `SG.`, 22 URL-safe base64 characters, a dot and 43 more | `Blocker` |
| `digitalocean-token` | A DigitalOcean personal access token (`dop_v1_`), OAuth access token (`doo_v1_`) or OAuth refresh token (`dor_v1_`): the prefix and 64 lower-case hexadecimal characters | `Blocker` |

`jwt` is `Minor` because many tokens in a repository are short-lived or belong to a test. The other patterns are `Blocker`, the default of `secretScan.severity`. The definitions, with a description for each, are in [`review-host/policy/policy.yml`](../../review-host/policy/policy.yml).

Every quantifier in the built-in patterns has a fixed or bounded length, and none is nested, so a pattern cannot backtrack catastrophically. The `jwt` pattern starts only where `eyJ` does not follow a base64url character, so a line that repeats `eyJ` a million times is scanned in a few milliseconds, not in time that grows with the square of its length. Each pattern is built once per run with a one-second match timeout. Redaction before an AI call also builds each pattern once and reuses it for every text of the run, with its own two-second match timeout.

### Where the shapes come from

Each prefix is the one the provider documents. Where the provider gives a prefix but no length, the length is the one that dedicated secret scanners use for the same provider.

| Id | Source |
|----|--------|
| `gitlab-pat` | GitLab: [token overview](https://docs.gitlab.com/security/tokens/) (prefixes) and [routable tokens](https://handbook.gitlab.com/handbook/engineering/architecture/design-documents/cells/routable_tokens/) (the longer shape, at most 333 characters with a prefix) |
| `slack-webhook-url` | Slack: [sending messages using incoming webhooks](https://docs.slack.dev/messaging/sending-messages-using-incoming-webhooks/), which says the address contains a secret |
| `pypi-token` | PyPI: [token scanning](https://warehouse.pypa.io/development/token-scanning.html) (the `pypi-` prefix, then a serialised macaroon: a signed token format that carries its own limits, such as one project; anyone holding it can add a limit but cannot remove one). PyPI does not set a length; "at least 130 characters" is the length that GitHub's secret scanning looks for |
| `huggingface-token` | Hugging Face: [user access tokens](https://huggingface.co/docs/hub/security-tokens) (the `hf_` prefix) |
| `dotenvx-private-key` | dotenvx: [the .env.keys file](https://dotenvx.com/docs/env-keys-file/) and [private keys](https://dotenvx.com/docs/learn/private-keys/introduction) (the variable names and 64 hexadecimal characters) |
| `dotenv-vault-key` | The `dotenv` package for Node.js reads the last 64 hexadecimal characters of the key as the decryption key; the [dotenv-vault README](https://www.npmjs.com/package/dotenv-vault) shows the `dotenv://:key_...@` form |
| `sendgrid-api-key` | SendGrid: [API key size](https://support.sendgrid.com/hc/en-us/articles/44146758703387-Can-I-Use-a-Reduced-Shorter-API-Key-Size-in-SendGrid) (always 69 characters) |
| `digitalocean-token` | DigitalOcean: [API token format](https://docs.digitalocean.com/notes/2022/api-token-format/) (the three prefixes) |

### When a pattern times out

A pattern that runs past its match timeout is skipped for that line, and a secret on that line is not reported by that pattern. The run records this once per pattern, not once per line, as an entry in the [analysis limits](Troubleshooting.md#why-does-my-report-say-analysis-was-limited): area `SecretScan`, kind `timeout`, a detail of the form `Pattern '<id>' ran past its match timeout on <n> line(s) and was skipped for them, so a secret on those lines is not reported.`, and the number of lines as the count. The entry appears in the "Analysis limits" section of `report.md` and in `Limits` of `run-summary.json`. It carries the pattern id and a count, never a line's text, and it is not a finding, so it does not gate. A custom pattern with nested or overlapping quantifiers, such as `(a+)+$`, is the usual cause: rewrite it with a bounded length.

## Limits

- **No entropy detection.** A secret with no known prefix, such as a database password, a signing key in a variable or a random token from an in-house service, is not found. Add a pattern for a prefix that you control, or use a dedicated scanner.
- **No validity checks.** A match is the shape of a credential. EIP does not call the provider, so it cannot tell a live key from a revoked or a made-up one, and a documentation example in the right shape is reported (see [Documented examples](#documented-examples)).
- **Shapes change.** A provider can change a prefix or a length. A token in a new format is not found until a pattern describes it.
- **Not covered.** The pack has no pattern for a Slack web client token (`xoxc-` or `xoxd-`), a Slack workflow webhook (`hooks.slack.com/workflows/`), a GitLab token other than `glpat-` (for example a deploy token, `gldt-`), a GitLab instance that sets its own personal access token prefix, a token from TestPyPI (PyPI's separate test site, test.pypi.org, whose tokens start differently from pypi.org tokens), or a provider that is not in the table. Add a pattern for a shape you use, or use a dedicated scanner.
- **Added lines only.** A secret that is already in the history is not found, and the scan does not read the history.
- **A pattern is a regular expression on one line.** A secret split over several lines, except the private key header, is not found. An encoded or encrypted secret is not found.

## Documented examples

Providers publish example credentials in their documentation, and projects commit them in tests and samples. The scan cannot tell them from a live credential, so each one is reported as a finding:

- The AWS documentation example access key id, which is `AKIA` followed by `IOSFODNN7EXAMPLE` (20 characters in all), is reported as `SecretScan-aws-access-key`, a `Blocker`.
- The Azurite development storage account key, the key the Azure Storage emulator documents for `devstoreaccount1`, is reported as `SecretScan-azure-storage-account-key`, a `Blocker`, when it appears in a connection string as `AccountKey=` and the 88 characters of the key.
- The Slack documentation example incoming webhook address, whose workspace id is `T` and eight zeros, whose webhook id is `B` and eight zeros and whose secret is 24 upper-case `X` characters, is reported as `SecretScan-slack-webhook-url`, a `Blocker`.

These names are written in parts on purpose: this page holds no credential-shaped value, so that it passes the scan itself and secret push protection.

To keep documentation and fixtures out of the findings, choose one of these:

1. A policy suppression for the paths. It keeps the built-in patterns for every other path and the pattern list stays in the base policy:

   ```yaml
   suppressions:
     - rule: SecretScan-aws-access-key
       file: docs/**
       reason: Documentation example key
       expires: 2027-06-30
     - rule: SecretScan-azure-storage-account-key
       file: "**/fixtures/**"
       reason: Azurite development key in test fixtures
       expires: 2027-06-30
   ```

2. `secretScan.excludePaths`, which removes whole paths from the scan. `paths.exclude` does not do this, because the secret scan reads the files that `paths.exclude` removes. A `secretScan` section replaces the base section as a whole, so the section must list every pattern you want, copied from the base policy ([Change the patterns](#change-the-patterns)):

   ```yaml
   secretScan:
     enabled: true
     severity: Blocker
     excludePaths:
       - "docs/**"
       - "**/fixtures/**"
     patterns:
       # every pattern from review-host/policy/policy.yml, then your own
   ```

3. A line marker, for one line, while `inlineSuppressions.enabled` is true: `// eip-ignore:SecretScan-aws-access-key` on or above the line. A pull request can add its own marker, so prefer a policy suppression for anything that must hold.

A path that is excluded or suppressed is not scanned for a real secret either. Keep the paths narrow, and keep real credentials out of them.

## Change the patterns

The `secretScan` section of a repository policy replaces the base section as a whole. A policy that omits the section uses the 21 built-in patterns. A policy that sets `secretScan` lists every pattern it wants, so copy the list from the base policy and add your own. An invalid custom regular expression fails the `SecretScan` plugin on every run in which the section is enabled: the patterns are built before any file is read, so the run reports a `Major` `PluginFailure` finding and the secret scan does not run, even for a pull request with no scannable lines. Fix or remove the pattern.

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
    secrets: true
    scope: changed
    severityMap:
      error: Blocker
      warning: Blocker
```

- Use the scanner's option that redacts the matched text, and check its message text: EIP copies the message of a result (at most 500 characters) after it hides credential shapes, and does not read code snippets.
- `advisory: false` makes the source gate, and a missing or unreadable file then raises `secrets.ingest-incomplete`, which gates. Keep the caller workflow and the scanner configuration protected, as [Scanners run on the pull request](Ingest-scanner-results.md#scanners-run-on-the-pull-request) describes.
- `scope: changed` reports results in the files that the pull request changes. `scope: lines` reports only results on added lines, like the built-in scan.
- A result of a secret scanner is a secret finding, like `SecretScan`: `secrets: true` on the source marks every result, and a source or tool named `gitleaks`, `trufflehog` or `secret...` is marked without it (see [Secret scanners](Ingest-scanner-results.md#secret-scanners)). It is never dismissed by a recorded decision, never written as a SARIF suppression, not suppressed by a file marker, and `gate.newFindingsOnly` does not exempt it.
- A secret that reached a commit is exposed whatever the gate says: revoke and rotate it, then remove it.
