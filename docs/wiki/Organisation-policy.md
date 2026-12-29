# Organisation policy

One policy file governs many repositories. The effective policy has three layers: the EIP base policy, the organisation policy and the repository policy. The organisation policy can lock keys, so a repository cannot change them.

[Wiki home](Home.md) | [Adoption 3: Organisation](Adoption-3-Organisation.md) | [Policy cookbook](Policy-cookbook.md)

## The three layers

| Layer | Source | Who owns it |
|-------|--------|-------------|
| EIP base | `review-host/policy/policy.yml` in the EIP release | EIP |
| Organisation | A file in a repository of your organisation, pinned to a full commit SHA | The organisation policy owner |
| Repository | `.github/eip/policy.yml` of the repository under review | The repository team |

The host builds the effective policy in this order: base, then organisation, then repository. A higher layer wins, except for the keys the organisation locks.

Without an organisation policy (`org-policy-repo` unset) there are two layers, and a section in the repository policy replaces the whole base section. See [How the overlay works](Policy-cookbook.md#how-the-overlay-works).

## How layers merge

When an organisation policy is set, every step merges key by key:

- A map (a section, or a map inside a section) merges: keys of the higher layer replace the same keys of the lower layer, and keys it leaves out keep the lower value.
- A scalar or a list is replaced whole by the higher layer. A list is never combined with the list below it. This holds for `secretScan.patterns`, `architecture.forbiddenDependencies`, `customRules.rules`, `suppressions`, `ingest` and `crossRepo.forbiddenCrossings`, so a repository that sets one of these lists replaces the organisation list unless the organisation locks it.
- A key with no value is ignored.
- `plugins` and `prRisk.dimensions.analyzers` merge by entry name, then by key.
- `EIP_POLICY_OVERLAY=false` does not apply when an organisation policy is set; the host logs an Info note and merges the layers.

Example. The base policy has `gate: { failThreshold: Blocker, advisoryOnly: true, pluginTimeoutSeconds: 30 }`.

```yaml
# Organisation policy
gate:
  failThreshold: Major
```

```yaml
# Repository policy
gate:
  advisoryOnly: false
```

The effective gate is `failThreshold: Major`, `advisoryOnly: false`, `pluginTimeoutSeconds: 30`.

## The organisation policy file

The file is an ordinary policy file plus three settings that belong to the layer: `locked`, `lockPresets` and `lockViolation`. They are not part of the effective policy.

```yaml
# eip/org-policy.yml in the repository acme-co/eip-policy
lockViolation: block       # warn (default) or block
lockPresets: [security]    # the lock bundle below; add locked: for more keys

gate:
  advisoryOnly: false      # a lock freezes a value; the policy still has to set it
  failThreshold: Major
  newFindingsOnly: true

inlineSuppressions:
  enabled: false           # eip-ignore markers hide nothing

secretScan:
  enabled: true
  severity: Blocker
  patterns:
    - id: acme-token
      regex: "acme_[A-Za-z0-9]{32}"

ai:
  allowedProviders: [azure-openai]
  allowedModels: [gpt-4o*]
  maxCostPerRun: 0.5
```

The file is at most 256 KB. Once its YAML aliases are expanded, a policy layer may hold at most 50,000 nodes and nest at most 64 levels. A layer over either limit is refused: a gating run fails and an advisory run continues without the layer, with an Info `EIP-Config` finding. The limit applies to the organisation, repository and base layers when an organisation policy is set.

## Locks

`locked` lists dotted policy keys. A key is a path through the policy, such as `ai.allowedProviders`, or a whole section, such as `secretScan`. A lock on a section covers every key inside it. Entries for named maps use the name: `plugins.SarifIngest.enabled`, `prRisk.dimensions.analyzers.BlastRadius.enabled`.

Before the repository policy is merged, the host removes every locked key from it. The value that applies is the organisation value, or the base value when the organisation sets none. A repository cannot change a locked key.

- Setting a locked key is a violation, even to the same value as the organisation.
- Names match without regard to case, so `plugins.sarifingest.enabled` is caught by a lock on `plugins.SarifIngest.enabled`.
- A repository value of the wrong shape that would replace a map holding a locked key (for example `ai: off` with `ai.allowedProviders` locked) is removed whole and counts as a violation.
- A lock whose key is not a policy key (a misspelling, or a key of a later EIP version) still applies, and the host reports an Info note.
- `locked`, `lockPresets` and `lockViolation` in a repository policy are unknown sections: they have no effect and the validator reports them.

A lock freezes a value; it does not choose it. The value that applies is the organisation value, else the base value, and the base policy is advisory (`gate.advisoryOnly: true`) with inline markers on. Set the values you rely on in the organisation policy, as in the example above.

### Lock the mode of a pull request rule

Each [PR hygiene](Policy-cookbook.md#pr-hygiene) rule has a `mode`: `off`, `warning` (reported, never blocks a merge) or `error` (blocks a gating run whatever its severity); see [Modes](Policy-cookbook.md#modes). To make every repository run a rule in one mode, set the mode in the organisation policy and lock it:

```yaml
locked:
  - prHygiene.title.mode
  - prHygiene.linkedWorkItem.mode
prHygiene:
  title: { mode: error, minLength: 12 }
  linkedWorkItem: { mode: warning }
```

A repository can still set the rule's other keys, such as `prHygiene.title.minLength`, unless those are locked too. A repository that sets a locked `mode` commits a violation ([What a violation causes](#what-a-violation-causes)). A lock on a rule's `enabled`, such as `prHygiene.title.enabled`, also locks its `mode`: `mode` wins over `enabled`, so otherwise a repository could switch the rule with `mode`. A repository `mode` under such a lock is ignored and listed as a violation of `prHygiene.title.mode`.

### Templates and locks

The [`templates`](Policy-cookbook.md#templates) section describes the pull request template, the three issue forms (bug, feature and chore) and the areas of the code. An organisation sets them once for every repository, and `ReviewHost --render-templates <dir>` writes the files from the effective policy, so a person can merge them through a pull request. Each repository can override them in two ways:

- **Through its policy.** The repository sets keys of `templates`, merged key by key over the organisation and base layers. `templates.areas` is a map, so a repository can add an area or change one area's globs; `templates.pullRequest.sections` is a list, so the repository's list replaces the organisation's.
- **With its own file.** `templates.pullRequest.source: repo-file` makes the repository's file at `templates.pullRequest.path` the definition. EIP never writes that file and reads it at the base commit of each pull request (`git cat-file blob "$EIP_BASE_SHA:<path>"`), so a pull request cannot change the template it is judged by.

Lock the keys a repository must not change:

```yaml
locked:
  - templates.pullRequest.source     # every repository uses the organisation's template; repo-file is not allowed
  - templates.pullRequest.sections   # the policy's sections cannot be changed (fixed only together with the source lock above)
  - templates.areas.api              # one area keeps the organisation's globs; others can still be added
templates:
  pullRequest:
    source: policy
    sections:
      - { heading: Summary, required: true, hint: "What does the change do, and why?" }
      - { heading: Testing, required: true, placeholder: Describe how you tested the change. }
  issueForms: { enabled: true }
  areas:
    web: ['src/web/**']
    api: ['src/api/**']
```

Lock `templates.pullRequest.sections` together with `templates.pullRequest.source`: a sections lock alone does not fix the sections, because a repository could still set `source: repo-file` and use its own file instead. Locks also cannot widen where files go: `path` and `directory` are accepted only at the places GitHub reads them ([Paths that are refused](Policy-cookbook.md#paths-that-are-refused)). A repository that sets a locked key, for example `source: repo-file` under the first lock, commits a violation ([What a violation causes](#what-a-violation-causes)); the organisation value applies. Lock `templates` to fix the whole section.

### Lock presets

`lockPresets: [security]` locks the keys through which a repository policy can switch off or weaken the checks the organisation relies on:

| Locked key | Route it closes |
|------------|-----------------|
| `secretScan` | Turning off or weakening the secret scan section (`enabled`, `severity`, `patterns`) |
| `plugins.SecretScan` | Disabling the plugin (`enabled: false`) or removing it from the gate (`advisoryOnly: true`). A section lock covers only the keys of its own section, so the plugin entry needs its own lock. Lock the entry of any other plugin the organisation relies on. |
| `gate.advisoryOnly` | Making the gate advisory. With `advisoryOnly: true` in the effective policy, `lockViolation: block` never fails a run either. |
| `gate.failThreshold` | Raising the threshold so that nothing fails |
| `gate.newFindingsOnly` | Ignoring findings that are already in the baseline |
| `inlineSuppressions` | `eip-ignore` markers in changed files, which hide findings (a secret scan finding too) unless the organisation policy sets `inlineSuppressions.enabled: false` |
| `suppressions` | Policy suppressions that hide organisation findings |
| `ai.allowedProviders`, `ai.allowedModels`, `ai.allowedHosts`, `ai.maxCostPerRun` | The governance of the AI review |
| `ai.autofix.enabled`, `ai.autofix.ciFiles` | Turning on the [AI fix command](../fix-command.md) from a repository, or narrowing its list of files that a build, test or CI step runs, which a fix never changes. The command stays off unless the organisation policy sets `ai.autofix.enabled: true` |
| `paths.exclude` | Excluding files from every check except the secret scan and ingested scanner results. A repository list of `**` hides the findings of architecture rules, organisation custom rules, PR risk and AI review. |

The preset does not lock `report.annotations.minSeverity`, because that key changes only which findings Code Scanning shows (see [Code Scanning annotations](Policy-cookbook.md#code-scanning-annotations)); the gate and every other artefact keep every finding. List the key under `locked` to fix it across repositories.

Without the preset, list `ai.autofix.enabled` (with `ai.autofix.enabled: false` in the organisation policy) and `ai.autofix.ciFiles` under `locked` to get the same effect for the [AI fix command](../fix-command.md). A lock on `ai.autofix` covers every key of the command, its limits included.

The preset adds to `locked`; both can be used together. `Locked` in `run-summary.json` lists the keys of the preset too. Without the preset, list each of these keys under `locked`.

### Protect the caller workflow

The organisation layer constrains a repository only while the repository cannot change the caller workflow and `.github/eip/`. On a `pull_request` trigger the caller workflow comes from the merge ref, so a pull request that edits it can set `advisory-only: true`, which makes every gate advisory, or drop the `org-policy-*` inputs, which removes the layer. Without protection the organisation policy is advisory in practice. Protect it with:

- A required workflow or a ruleset that requires the EIP check and applies the workflow from the policy repository, so a pull request cannot edit it.
- CODEOWNERS entries for `.github/workflows/` and `.github/eip/`, with code owner review required by a ruleset.

See [Require the check with a ruleset](#require-the-check-with-a-ruleset) and [cross-repo-consumption.md](../cross-repo-consumption.md#12-organisation-policy).

### What a violation causes

| `lockViolation` | Finding | Gate |
|-----------------|---------|------|
| `warn` (default) | Info `EIP-Config`, one per locked key the repository set | Never gates |
| `block` | Major `EIP-Policy-Lock`, one per locked key, marked as always gating | A gating run fails, even when `gate.failThreshold` is above Major |

A run gates when `advisory-only` is false in the workflow and the effective policy has `gate.advisoryOnly: false`. In an advisory run a `block` violation is reported as a Major finding and the run does not fail. When the run fails, `run-summary.json` has `GatePassed: false` and `Organisation.LockViolations` lists the keys.

A policy suppression for `EIP-Policy-Lock` hides the finding but does not stop the run from failing. Lock `suppressions` as well when repositories must not hide organisation findings.

## Where the organisation policy comes from

The file comes from outside the pull request. The workflow checks out a repository at a full commit SHA that the caller sets, copies the one file to `$RUNNER_TEMP/eip-org-policy/policy.yml`, removes the checkout from the workspace and gives the host the path in `EIP_ORG_POLICY_PATH`. The host refuses a path inside the pull request checkout, a symbolic link, a file over 256 KB, a file that is not a YAML map, an empty file, a file over the node or depth limit, a `locked` that is not a list of dotted keys, a `lockPresets` entry that is not a preset, and a `lockViolation` that is not `warn` or `block`.

| Input | Meaning |
|-------|---------|
| `org-policy-repo` | `<owner>/<repository>` that holds the file. Needs `eip-ref`. |
| `org-policy-ref` | Full 40-character lower-case commit SHA. A branch or tag is refused. |
| `org-policy-path` | Path of the file in that repository. Default `eip/org-policy.yml`. |

Pass the `org-policy-token` secret (contents read access) when the repository is private. See [cross-repo-consumption.md](../cross-repo-consumption.md#12-organisation-policy).

```yaml
    with:
      eip-ref: <tag-or-sha>
      org-policy-repo: acme-co/eip-policy
      org-policy-ref: 0123456789abcdef0123456789abcdef01234567
      org-policy-path: eip/org-policy.yml
```

The caller workflow is in the repository under review, so protect `.github/workflows/` with CODEOWNERS before relying on the layer: on a `pull_request` trigger the workflow file comes from the merge ref, and a pull request that edits it could drop the inputs.

To change the organisation policy, merge a change in the policy repository and raise `org-policy-ref` in each caller workflow. The rollout kit below does that for a repository list.

### A policy that cannot be used

A configured organisation policy that cannot be read is never replaced by a weaker policy in a gating run:

- Gating run (`advisory-only: false`): the run fails with the reason in the log. A file that the workflow cannot fetch or copy fails the workflow step. A file that the host refuses is an Info `EIP-Config` finding, and `run-summary.json` has `Organisation.Applied: false` and `GatePassed: false`.
- Advisory run: the run continues with the base and repository layers, and one Info `EIP-Config` finding gives the reason.

## What the run records

`run-summary.json` has an `Organisation` block, null when no organisation policy is set:

| Field | Meaning |
|-------|---------|
| `Applied` | `true` when the layer was read and merged |
| `Source` | `<owner>/<repository>@<commit>:<path>` as the workflow states it |
| `Sha256` | Hash of the organisation policy file |
| `LockViolation` | `warn` or `block` |
| `LockPresets` | The lock presets the file names |
| `Locked` | The locked keys, including those of the presets |
| `LockViolations` | The locked keys the repository policy set |

`Policy.Sha256` is the hash of the effective policy of all layers.

## Rollout kit

`tools/rollout/onboard.sh` opens the onboarding pull request in every repository of a list. It uses `gh api` (REST) and adds two files, plus the pull request template and issue forms when you ask for them with `--templates-from` ([below](#add-the-pull-request-template-and-issue-forms)):

- `.github/workflows/eip-review.yml`, from [workflow-template.yml](../workflow-template.yml), pinned to a release commit and, when given, with the organisation policy inputs filled in.
- `.github/eip/policy.yml`, a minimal repository policy (advisory gate).

```bash
printf 'acme-co/orders-web\nacme-co/orders-api\n' > repos.txt

# Print the pin and the planned calls; nothing is written.
tools/rollout/onboard.sh --repos repos.txt \
  --org-policy-repo acme-co/eip-policy \
  --org-policy-ref 0123456789abcdef0123456789abcdef01234567 \
  --dry-run

# Open the pull requests.
tools/rollout/onboard.sh --repos repos.txt \
  --org-policy-repo acme-co/eip-policy \
  --org-policy-ref 0123456789abcdef0123456789abcdef01234567
```

### Add the pull request template and issue forms

By default the onboarding pull request holds the two files above and nothing else. `--templates-from <dir>` adds the template files that the `templates` policy section describes ([Templates](Policy-cookbook.md#templates)) to the same pull request. First write the files from your policy into an empty folder with the Review Host command, which makes no network call, then name that folder:

```bash
dir=$(mktemp -d)
ReviewHost --render-templates "$dir" --org-policy path/to/org-policy.yml
tools/rollout/onboard.sh --repos repos.txt --templates-from "$dir" --dry-run
tools/rollout/onboard.sh --repos repos.txt --templates-from "$dir"
```

The folder may hold only the files that `--render-templates` writes, at exactly these paths: one pull request template (`.github/pull_request_template.md`, `docs/pull_request_template.md` or `pull_request_template.md`, the three places where GitHub reads it) and the issue forms `.github/ISSUE_TEMPLATE/bug.yml`, `feature.yml` and `chore.yml`. The script checks the whole folder before it reads any repository and refuses, with a message that names each file and nothing written, when the folder:

- is missing, is empty or holds no template file;
- holds any other file or folder, a second pull request template, or a path at another letter case than the list above;
- holds a symbolic link (a file that only points at another file, which could lead out of the folder), or has one as its own name;
- holds a path with `..` (a step up to the parent folder; this is a safety net, because a listed folder never contains `..`, so it cannot normally happen), a `.git` part (the folder where Git keeps its data) or a part under `.github/workflows` (the folder of GitHub Actions workflows, which a template pull request must never change);
- holds a name with a character other than the ASCII letters, digits, `.`, `_`, `-` and `/` (ASCII is plain English letters, digits and punctuation; a lookalike letter from another alphabet could pass for a letter of an allowed path).

A refusal exits with status 2, the script's code for a mistake in the options. These are the same places and refusals as [Paths that are refused](Policy-cookbook.md#paths-that-are-refused).

Each file is checked again when it is sent. If it has changed since the folder was checked (it is now a symbolic link, a named pipe or another file that is not a regular file, it is gone, empty or cannot be opened), it is not sent: that repository fails with a line that gives the reason, for example `.github/ISSUE_TEMPLATE/bug.yml in the templates folder was not sent: it is a symbolic link now`, and the next repository is tried. A named pipe (a file that passes data from one program to another) would make the read wait for a writer, so the script gives up on a file that has not been opened and read within 5 seconds rather than wait for ever. The script needs bash 4 or later; macOS ships bash 3.2, so install a newer bash there (for example with Homebrew) and run the script with it.

**The repository's own file wins.** A template file that the repository already has on its default branch is never overwritten: the script skips it and prints why, for example `.github/ISSUE_TEMPLATE/bug.yml: skipped, the repository already has .github/ISSUE_TEMPLATE/bug.yml on main, and the repository's own file is kept`. GitHub reads only one pull request template, so any of its three places counts as the repository's own. This is how a repository overrides the templates; see [Templates](Policy-cookbook.md#templates) for the other two ways (its policy, and `source: repo-file`). The pull request body lists the files that were added. A repository that is already onboarded (both files on its default branch) is skipped as before, and no template is added to it; the script says so plainly ("no templates were added"). For such a repository, use the templates-sync box on the EIP controls issue (**Write the PR template and issue forms**, see [Write the PR template and issue forms](../dashboard-controls.md#write-the-pr-template-and-issue-forms)), or run `ReviewHost --render-templates` and open a pull request by hand. A dry run prints the folder and the planned calls, and makes none. The options `--branch`, `--dry-run` and the others work as without `--templates-from`. A person reviews and merges the pull request; EIP never pushes the files to the default branch.

### The EIP pin

The script resolves the EIP version once, before it touches any repository, and writes the same pin into every workflow:

- With no pin option it reads the latest stable release (`gh api repos/<eip-repo>/releases/latest`, which skips pre-releases and drafts) and the commit of its tag (`git/ref/tags/<tag>`; an annotated tag is followed through `git/tags/<sha>` to its commit).
- `--eip-version <tag>` pins a release tag instead, such as `v1.11.0` or `v1.11.0-rc.1` (it must match `^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$`); its commit is looked up the same way.
- `--eip-ref <sha>` pins an explicit 40-character lower-case commit SHA. Alone, it makes no lookup and leaves `eip-version` out, so the Review Host is built from source. With `--eip-version`, the SHA must be the commit of that tag.

The workflow gets `uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<sha> # <tag>`, `eip-ref: <sha>` and `eip-version: <tag>`. The reference is always a commit SHA, so a moved tag cannot change what runs. A dry run makes the lookups, which only read, and prints `EIP pin: <tag> -> <sha>`. When a lookup fails, the script stops with an error before any repository is read or written; it never falls back to a branch or a tag name. `eip-version` selects the prebuilt Review Host, so a release without the `eip-review-host-linux-x64.tar.gz` asset needs `--eip-ref` alone.

The script is safe to run again:

- A repository with both files on its default branch is skipped (also with `--templates-from`).
- A repository with an open pull request from the branch (default `eip/onboard`, set with `--branch`) is skipped.
- A file already on the branch is not written again, so a repeated run finishes an interrupted one.

The token that `gh` uses needs contents and pull requests write access to each repository. The kit changes no repository setting.

### Require the check with a ruleset

A repository ruleset can require the EIP check before merge. The recipe is [tools/rollout/ruleset-require-eip.json](../../tools/rollout/ruleset-require-eip.json). An organisation owner applies it to the repositories that have the workflow:

```bash
# One repository
gh api -X POST repos/acme-co/orders-web/rulesets --input tools/rollout/ruleset-require-eip.json

# Many repositories: an organisation ruleset that targets them by name.
# Edit repository_name.include in the JSON first; it lists the example names orders-web and orders-api.
gh api -X POST orgs/acme-co/rulesets --input tools/rollout/ruleset-require-eip-org.json
```

The check name is the caller job name, a slash, then the called job name. With the workflow template it is `EIP deterministic review / EIP deterministic review`. Open one pull request first and copy the name from its checks, because a required check that no workflow reports blocks every merge. The check passes in an advisory run, so require it from the first day and move to gating when the findings are trusted ([Adoption 2](Adoption-2-Enforce.md)).

Combine the ruleset with CODEOWNERS on `.github/workflows/` and `.github/eip/`, so a pull request cannot change the caller workflow or the repository policy it is judged by.
