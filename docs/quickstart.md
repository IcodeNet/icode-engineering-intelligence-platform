# Quickstart: a first advisory review in ten minutes

This page takes one GitHub repository from nothing to an advisory EIP review on a pull request. Advisory means no finding fails the job and no merge is blocked. It is the one canonical setup page; the other guides link here.

Examples use the invented repository `acme-co/acme-orders-web`.

**You need:** admin rights on the repository (to add a workflow file), GitHub Actions enabled, and the `gh` CLI signed in (`gh auth status`).

## 1. Pin the EIP release (two minutes)

The caller workflow names one full 40-character commit SHA twice: in `uses:` and in `eip-ref:`.

The [rollout kit](wiki/Organisation-policy.md#rollout-kit) looks up the latest stable release and its commit SHA for you and writes `uses: ...@<sha> # <tag>`, `eip-ref: <sha>` and `eip-version: <tag>` into the workflow it adds, so you never look one up. It opens a pull request with the workflow and a minimal policy (steps 2 and 3) in each repository of a list:

```bash
printf 'acme-co/acme-orders-web\n' > repos.txt
tools/rollout/onboard.sh --repos repos.txt --dry-run   # prints the resolved release and commit, makes no change
tools/rollout/onboard.sh --repos repos.txt
```

`--eip-version <tag>` pins another release and `--eip-ref <sha>` pins an explicit commit. A release without the `eip-review-host-linux-x64.tar.gz` asset needs `--eip-ref` alone ([the EIP pin](wiki/Organisation-policy.md#the-eip-pin)). To add the workflow by hand instead, resolve the SHA of the latest release tag with `gh`:

```bash
EIP=IcodeNet/icode-engineering-intelligence-platform
TAG=$(gh api repos/$EIP/releases/latest --jq .tag_name)
SHA=$(gh api repos/$EIP/commits/$TAG --jq .sha)
echo "$TAG $SHA"
```

The `commits/<tag>` endpoint resolves a tag to the commit it points at, whether the tag is lightweight or annotated. The explicit two-step form shows the same thing:

```bash
gh api repos/$EIP/git/ref/tags/$TAG --jq '.object.type + " " + .object.sha'
# "commit <sha>": a lightweight tag; the SHA is the commit.
# "tag <sha>": an annotated tag; resolve the tag object to its commit:
gh api repos/$EIP/git/tags/<sha-from-above> --jq .object.sha
```

Use the commit SHA, not the tag name, so a moved tag fails the check instead of changing what runs. Keep the tag as a comment for readers.

Check that the release carries the prebuilt Review Host:

```bash
gh release view "$TAG" --repo $EIP --json assets --jq '.assets[].name'
```

When the list includes the asset of your runner's architecture (`eip-review-host-linux-x64.tar.gz` for an x64 runner such as `ubuntu-latest`, `eip-review-host-linux-arm64.tar.gz` for an arm64 runner), set `eip-version` to the tag (below): the run downloads and verifies the binary and needs no build. Otherwise leave `eip-version` out and the run builds the Review Host from `eip-ref`.

## 2. Add the caller workflow (two minutes)

Copy [workflow-template.yml](workflow-template.yml) to `.github/workflows/eip-review.yml` in your repository. The smallest working file is:

```yaml
name: EIP Review

on:
  pull_request:
    types: [opened, synchronize, reopened, ready_for_review]

permissions:
  contents: read
  pull-requests: write
  issues: write
  security-events: write

jobs:
  eip:
    if: ${{ !github.event.pull_request.draft }}
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<commit-sha>  # <tag>
    with:
      eip-ref: <commit-sha>
      eip-version: <tag>   # only when the release lists the prebuilt asset
      policy-path: .github/eip/policy.yml
      policy-source: base
      advisory-only: true
      artifact-prefix: eip
```

Replace `<commit-sha>` with `$SHA` and `<tag>` with `$TAG` from step 1.

- Set `eip-ref` to a full commit SHA. An empty `eip-ref` fails the run; the deprecated bootstrap engine runs only with `engine: bootstrap` and `advisory-only: true`, and lacks most of the review (see [Troubleshooting](wiki/Troubleshooting.md#eip-ref-and-version-pinning)).
- Grant all four permissions: a called workflow gets at most what its caller grants. The reasons are in [Prerequisites](cross-repo-consumption.md#2-prerequisites).
- A public EIP repository needs no secret. A private one, or one in another organisation, needs `eip-repo-token` ([Cross-organisation token](cross-repo-consumption.md#5-cross-organisation-token)).

## 3. Add a minimal policy (one minute)

Create `.github/eip/policy.yml`. It is an overlay on the [default policy](../review-host/policy/policy.yml): sections you omit inherit the default.

```yaml
schemaVersion: "1.0"

gate:
  advisoryOnly: true
```

`advisoryOnly: true` keeps findings from failing the job. AI review, persistence and incident feedback are off until you turn them on.

The Review Host can also write a commented starter file, as an alternative to the copy-paste above. Run it at the repository root, with the release binary or from an EIP checkout:

```bash
ReviewHost --init-policy                     # advisory profile: findings never block a merge
ReviewHost --init-policy --profile enforce   # gate at Major and above, inline eip-ignore markers ignored
dotnet run --project <eip-checkout>/review-host/src/ReviewHost -c Release -- --init-policy   # from an EIP checkout
```

The file is `.github/eip/policy.yml`. It starts with the editor-completion line, carries a comment for each section with a link to its documentation, and keeps AI review off. The command refuses to overwrite an existing file (add `--force`), and refuses an output path outside the current directory or under a symbolic link (`--output <path>` names another file inside it). It exits 0 when it writes the file, 1 when it refuses and 2 for invalid arguments. `ReviewHost --explain-policy` prints the policy that EIP reads and the layer that set each key; see [Policy not picked up](wiki/Troubleshooting.md#policy-not-picked-up).

To check that a change to source files comes with a change to a test, name the stacks of the repository. The test expectation is off by default; `--stack` turns it on for the stacks `dotnet`, `node`, `python`, `java` and `go` (separate several with commas or repeat the option), and the policy key `testExpectation.stacks` does the same without the command:

```bash
ReviewHost --init-policy --stack dotnet            # .NET: .cs, .fs and .vb files, tests under Tests folders or named *Tests.cs
ReviewHost --init-policy --stack node              # JavaScript and TypeScript: *.test.ts, *.spec.js, __tests__/, tests/
ReviewHost --init-policy --stack python            # Python: tests/, test_*.py, *_test.py
ReviewHost --init-policy --stack java              # Java, Kotlin and Scala: src/test/, *Test.java, *IT.java
ReviewHost --init-policy --stack go                # Go: *_test.go
ReviewHost --init-policy --stack dotnet,node       # a repository with two stacks
```

```yaml
testExpectation:
  enabled: true
  stacks: [dotnet, node]
```

The finding is `Minor`, so it is advisory under the default policy and the enforce profile and gates a merge only when `gate.failThreshold` is `Minor` or lower and `advisoryOnly` is `false`. The regexes of each stack are in the [Policy cookbook](wiki/Policy-cookbook.md#stacks).

To give the repository a pull request template and issue forms (bug, feature and chore) that match the policy, describe them in the [`templates`](wiki/Policy-cookbook.md#templates) section and write the files; EIP never pushes them itself, so add them to a pull request:

```bash
dir=$(mktemp -d)   # a new, empty folder for the rendered files
ReviewHost --render-templates "$dir"   # .github/pull_request_template.md, and the issue forms when templates.issueForms.enabled is true
cp -R "$dir"/. .   # copies every rendered file, also a template written to docs/ or the repository root
```

A repository without the policy file on its base branch is normal for this first pull request: an advisory run reads the policy from the pull request and logs a notice. Once the pull request merges, the base branch holds the policy and later runs read it from there ([Policy location and overlay](cross-repo-consumption.md#8-policy-location-and-overlay)).

## 4. Open a pull request (one minute)

Commit both files on a branch and open a pull request against the default branch, or push to an existing one.

```bash
git switch -c add-eip
git add .github/workflows/eip-review.yml .github/eip/policy.yml
git commit -m "Add EIP advisory review"
git push -u origin add-eip
gh pr create --fill
```

The **EIP Review** check starts within a minute. Its log names the EIP ref and commit it ran.

## 5. Read the result (three minutes)

| Where | What you see |
|-------|--------------|
| The pull request conversation | One sticky EIP comment, updated in place on each push: the merge risk (EIP's overall verdict for the commit, which combines the PR risk tier with the findings), the findings by severity and a link to the run. An `eip-risk-low`, `eip-risk-medium` or `eip-risk-high` label sits beside it. |
| **Security → Code scanning**, and annotations in the diff | Findings from `results.sarif`, when Code Scanning is on for the repository. |
| The run's **Artifacts** | `eip-findings` (`findings.json`), `eip-report` (`report.md`), `eip-routing` (`routing.json`), `eip-run-summary` (`run-summary.json`), `eip-dashboard-record` (`dashboard-record.json`), `eip-sarif` (`results.sarif`) and `eip-setup-status` (`setup-status.json` and `setup-status.md`). The prefix is your `artifact-prefix`. |

```bash
gh run list --workflow eip-review.yml --limit 1
gh run download <run-id> -n eip-run-summary
jq '{active: .ActiveFindings, suppressed: .SuppressedFindings, rules: .CountsByRule}' run-summary.json
```

Each finding in the comment names a rule, a severity and a file and line. Fork pull requests get no comment, label or SARIF upload; read `report.md` in the job summary or the artefact instead, or add the [fork comment publisher](wiki/Fork-pull-requests.md).

## If something goes wrong

| Symptom | Where to look |
|---------|---------------|
| No sticky comment | [No comment appears](wiki/Troubleshooting.md#no-comment-appears) |
| No risk label | [The risk label is missing](wiki/Troubleshooting.md#the-risk-label-is-missing) |
| SARIF upload skipped or failing | [SARIF upload is skipped or fails](wiki/Troubleshooting.md#sarif-upload-is-skipped-or-fails) |
| Policy ignored | [Policy not picked up](wiki/Troubleshooting.md#policy-not-picked-up) |
| `workflow was not found`, or checkout of EIP fails with exit code 128 | [Checkout of EIP fails with exit code 128](wiki/Troubleshooting.md#checkout-of-eip-fails-with-exit-code-128) and [Troubleshooting in the consumption guide](cross-repo-consumption.md#6-troubleshooting) |
| The pinned ref or version is rejected | [EIP ref and version pinning](wiki/Troubleshooting.md#eip-ref-and-version-pinning) |

## Alternative: run EIP as a step

A team that prefers a step in its own job to a reusable workflow can use the composite action. It runs the verified prebuilt Review Host of a release and exposes the gate result and artefact paths as outputs; the caller posts the comment and uploads SARIF.

```yaml
      - uses: IcodeNet/icode-engineering-intelligence-platform@<commit-sha>  # <tag>
        with:
          eip-version: <tag>
          advisory-only: "true"
```

Inputs, outputs, permissions and a complete job are in [Use as a step](cross-repo-consumption.md#13-use-as-a-step).

## Next steps

1. **Observe.** [Adoption 1: Observe](wiki/Adoption-1-Observe.md) adds the secret scan, an architecture rule and a test expectation, and says what to measure over the first 20 pull requests.
2. **Enforce.** [Adoption 2: Enforce](wiki/Adoption-2-Enforce.md) turns on the gate and requires the check. If the repository uses a merge queue, add `merge_group:` to the caller's `on:` before switching to gating (see [Merge queue](cross-repo-consumption.md#merge-queue)), so the required check also runs on queued commits.
3. **Organisation.** [Adoption 3: Organisation](wiki/Adoption-3-Organisation.md) and [Organisation policy](wiki/Organisation-policy.md) roll EIP out across many repositories under one policy.
4. **AI review.** [Adoption 4: AI-assisted](wiki/Adoption-4-AI-assisted.md) adds advisory AI. [Choose your model provider](wiki/Choose-your-model-provider.md) compares the providers; [AI providers](ai-providers.md) is the reference.

Reference pages: [Cross-repo consumption](cross-repo-consumption.md) (inputs, secrets, tokens, baseline, merge queue), [Policy cookbook](wiki/Policy-cookbook.md) and [FAQ](wiki/FAQ.md).
