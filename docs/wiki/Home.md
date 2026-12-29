# EIP wiki

The iCode Engineering Intelligence Platform (EIP) reviews every pull request with deterministic rules and optional advisory AI, publishes the result as a job status that a branch rule can require, a sticky comment and Code Scanning annotations, and writes structured artefacts for every run.

- It runs in your GitHub Actions, on your runners, with a policy file in your repository.
- Deterministic rules decide the gate. AI findings never gate a merge.
- Each run leaves `findings.json`, `report.md`, `results.sarif`, `routing.json`, `run-summary.json` and `dashboard-record.json`.
- Adoption is staged: observe first, enforce when the signal is trusted.

Why enterprises pick it: [Why EIP](../why-eip.md). Project overview: [README](../../README.md).

## Fastest path to a first run

1. Follow the [Quickstart](../quickstart.md): add the caller workflow ([workflow-template.yml](../workflow-template.yml)) and a policy file.
2. Open a pull request. Read the sticky comment and download the `eip-run-summary` artefact.
3. Follow [Adoption 1: Observe](Adoption-1-Observe.md).

## Page index

| Page | Use it to |
|------|-----------|
| [Install in your own company](../install-for-another-company.md) | Choose between the public action and your own fork, and see what a fork must change |
| [Adoption 1: Observe](Adoption-1-Observe.md) | Run EIP advisory-only on one repository, tune the rules and decide what to trust |
| [Adoption 2: Enforce](Adoption-2-Enforce.md) | Turn on the gate in two steps and require the check |
| [Adoption 3: Organisation](Adoption-3-Organisation.md) | Roll EIP out across many repositories with pinned versions and cross-boundary rules |
| [Adoption 4: AI-assisted](Adoption-4-AI-assisted.md) | Add advisory AI review with the model provider you choose |
| [Choose your model provider](Choose-your-model-provider.md) | Decide between Azure OpenAI, OpenAI, Anthropic, an OpenAI-compatible server and Ollama by data destination, cost, local use and governance |
| [Gateway safety](Gateway-safety.md) | Run a gateway or a self-hosted inference server safely: pin by digest, isolate the network, keep the keys apart |
| [Organisation policy](Organisation-policy.md) | Govern many repositories from one policy file, lock keys and roll the workflow out with a script |
| [Policy cookbook](Policy-cookbook.md) | Copy working policy sections |
| [Secret scan](Secret-scan.md) | Read the built-in secret patterns, their ids and severities, the limits of a regex scan and the recommended dedicated scanner through `ingest` |
| [Ingest scanner results](Ingest-scanner-results.md) | Read SARIF from the dependency, licence, infrastructure and secret scanners you already run, under one policy and gate |
| [Artefact schemas](../artefact-schemas.md) | Validate `findings.json`, `run-summary.json`, `routing.json`, `baseline.json`, `dashboard-record.json` and the weekly `repo-health-week.json` against published JSON Schemas, and read the versioning rules |
| [Schema versioning](../schema-versioning.md) | Read the version of every artefact, the additive-only rule for minor versions, when a major version happens, the previous-major promise of EIP's readers and how to check a version |
| [Weekly repo health report](../../reporting/repo-health/README.md) | Open a GitHub issue each week with delivery health, blockages, quality and stability, at most three recommended actions and the file checks, from the GitHub REST API with no AI |
| [EIP dashboard issue](../dashboard-issue.md) | Keep one living status issue per repository with the repo health score, the EIP review results, the EIP version you run and the setup checks |
| [AI fix command](../fix-command.md) | Let a maintainer comment `/eip fix` to get AI-proposed fixes for rule-based findings as suggestions on the pull request (opt-in, advisory) |
| [Auto-fix eligibility](Auto-fix-eligibility.md) | Read which findings an automatic fixer may take, and why: only Info and Minor style or hygiene findings with a file and line, never security findings, and never generated, locked, vendored or migration files, with no automatic merge. EIP has no auto-fix mode today, and no finding is eligible yet |
| [Trend report](Trend-report.md) | Report gate pass rate, rules, files, risk tiers and AI status across runs, as an issue or an HTML dashboard |
| [Delivery metrics](Delivery-metrics.md) | Report pull request lead time, time to first review, size, merge rate, gate pass rate and findings per pull request, with the DORA keys it covers |
| [Fork pull requests](Fork-pull-requests.md) | Post the sticky comment for pull requests from forks with a second workflow, and read the trust boundary |
| [GitHub Enterprise Server](GitHub-Enterprise-Server.md) | Run EIP from a mirror on GitHub Enterprise Server or an internal mirror, and read what works, what is stub-tested only and what is not verified |
| [Verification status](../verification-status.md) | See how each capability is verified today and which paths a live run has not covered |
| [Upgrade to 1.11](../upgrade-to-1.11.md) | Upgrade to 1.11: how the new dependency review, when turned on with only `deniedLicences` set, treats private npm packages marked `UNLICENSED`, what to check when the policy lists a plain word in `prRisk.componentPathIndicators` (the list of UI component paths), how to pin the release, and a link to every other 1.11 change |
| [Upgrade to 1.10](../upgrade-to-1.10.md) | See who must act in 1.10 (move the pin for the review result fix; Actions Runner 2.327.1 or later on self-hosted runners; the merge risk line in the comment) and the new opt-in pre-merge checks |
| [Upgrade to 1.9](../upgrade-to-1.9.md) | See who must act in 1.9 (the breaking change: the repo health caller must also grant `pull-requests: read` and `actions: read`; the new repo health issue layout, the "Since last review" block and the deprecated `baseline.resolved` of the trend report), the opt-in dashboard controls issue, controls workflow and setting boxes with the "Allow GitHub Actions to create and approve pull requests" caveat, and how to pin the release |
| [Upgrade to 1.8](../upgrade-to-1.8.md) | See who must act in 1.8 (the breaking change: with the `security` lock preset and `lockViolation: block`, a repository policy that carries `ai.autofix.enabled` or `ai.autofix.ciFiles` fails the review; dashboard issue callers that grant fewer than four permissions; anyone who shares the fleet view, which lists file paths and rule ids), the opt-in AI fix command and dashboard issue, how to switch each new part off and how to pin the release |
| [Upgrade to 1.7](../upgrade-to-1.7.md) | See who must act in 1.7 (repositories whose `/eip` commands read a review caller workflow at another path than `.github/workflows/eip-review.yml`), the new `dashboard-record.json` artefact and how to keep it to counts, the opt-in dashboard aggregate and repo health workflows, and how to pin the release |
| [Upgrade to 1.6](../upgrade-to-1.6.md) | See who must act in 1.6 (policy paths with `..` or a link into the checkout, ingested secret-scanner findings under `gate.newFindingsOnly`), the findings schema 1.6, the new report blocks and how to switch them off, and how to pin the release |
| [Upgrade to 1.5](../upgrade-to-1.5.md) | See what changes in 1.5 (run summary schema 1.8, the new comment layout, opt-in and default-on policy keys), how to switch each part off and how to pin the release. No caller that follows the documented contracts has to act. A consumer that compares `SchemaVersion` with one exact value, or that scrapes the comment text, must change; the page says how |
| [Upgrade to 1.4](../upgrade-to-1.4.md) | See who must act in 1.4 (composite action callers, callers that relied on the bootstrap engine by default) and how to pin the release |
| [Upgrade to 1.3](../upgrade-to-1.3.md) | See which defaults change in a run (annotations, secret patterns, PR risk, artefacts), who is affected and what to do, and how to pin the release |
| [Upgrade to 1.2](../upgrade-to-1.2.md) | See the new optional inputs, secrets and policy keys, the behaviour to check and how to pin the release. The [changelog](../../CHANGELOG.md) lists every release |
| [FAQ](FAQ.md) | Data flow, AI providers, permissions, forks, cost, pinning |
| [Troubleshooting](Troubleshooting.md) | Fix missing comments, skipped SARIF uploads, ignored policy, read-only tokens and AI review reason codes |

## Stages at a glance

| Stage | Gate | AI | Goal |
|-------|------|----|------|
| 1. Observe | Advisory | Off | Learn which rules are accurate for your code |
| 2. Enforce | Blocks at `Blocker`, then `Major` | Off | Stop the violations the team trusts EIP to find |
| 3. Organisation | Per repository | Optional | Many repositories at stage 2 on one pinned version |
| 4. AI-assisted | Unchanged | Advisory | Extra signal for reviewers, never a gate |

Stages 3 and 4 are independent: a single team can reach stage 4 without stage 3.

## Reading the policy

The policy is YAML. The base file is [review-host/policy/policy.yml](../../review-host/policy/policy.yml); your repository adds `.github/eip/policy.yml`. A section in your file replaces the whole base section unless an organisation policy is set, so every snippet in this wiki is a complete section. With an organisation policy the layers merge key by key; see [Organisation policy](Organisation-policy.md). See [Policy cookbook](Policy-cookbook.md#how-the-overlay-works).

## Capabilities that are not built

Work that is not built is listed in the [roadmap](../roadmap.md); the other pages describe what EIP does now. The leadership dashboard across repositories is delivered: see [Dashboard aggregate](../dashboard-aggregate.md).

## Where these pages come from

The folder [docs/wiki](.) in the repository is the source of this wiki. The Wiki tab is a published copy: the workflow [`eip-wiki-publish.yml`](../../.github/workflows/eip-wiki-publish.yml) copies `docs/wiki` to it after every merge to `master` that changes `docs/wiki`. It can also be run by hand from the Actions tab, but only a run on `master` publishes; a run started from another branch is skipped, so the Wiki tab always shows `master`. Each publish overwrites every page and deletes pages that `docs/wiki` no longer has, so an edit made in the Wiki tab is lost. To change a page, open a pull request that changes `docs/wiki`.

When the pages are copied, a link to another wiki page becomes the page name without `.md` (the page name matches in any letter case, with a warning in the run log when the case differs), and a link to any other file or folder of the repository, relative or starting with `/`, becomes a full link to it on `master`. The `?query` and `#anchor` parts of a link are kept. Links in code blocks and in inline code, however many backticks it is written with, are left as written. The menu beside each page (`_Sidebar.md`) is built from the page list unless `docs/wiki` has its own. A page in `docs/wiki` that is a symbolic link (a file that only points at another file) stops the publish. Each wiki commit names the repository commit it was published from.

The publish reads Markdown more simply than GitHub does, so in these cases a link keeps the form it has in the repository and may not work in the Wiki tab, or a link shown as code changes:

- Links written in HTML (`<a href>`, `<img src>`), links that span more than one line, and link targets that hold a space or a `)` without `<...>` around them are not rewritten. Use Markdown links on one line in `docs/wiki`.
- Inside a list item, including an item of a nested list, a fenced code block (a block between two lines of three backticks or three tildes) whose fence is indented by 4 or more spaces is not seen as code. A link written inside it is rewritten, so the code shown in the Wiki tab changes. Outside a list, a block indented by 4 or more spaces is an indented code block and is kept as written. When the item's text starts within the first 3 columns, as it does in a top-level item with one space after the marker (`- ` or `1. `), indent the fence as far as the item's text (2 or 3 spaces) and it is seen as code. In any other item, for example an item numbered 10 or higher, an item with more than one space after its marker, or an item of a nested list, the fence must be indented by 4 or more spaces to stay in the item, so put a code block that holds a Markdown link after the list instead.
- Inline code that continues onto the next line (a code span whose closing backtick is on a later line) is not seen as code, so a link in it is rewritten.
- A backtick escaped with a backslash (written `` \` `` and shown as a plain backtick) is read as the start of inline code. When a later backtick follows on the same line, the text between them is treated as code, so a real link there is not rewritten.
- Both of the cases above also move the pairing of the later backticks on the line along by one: a backtick that closes inline code is read as opening it, and the other way round. A real link between two pieces of inline code later on that line is then treated as code and not rewritten either. For example, on the line ``An escaped \` a, `x` then [f](FAQ.md) and `y` `` the link to `FAQ.md` is not rewritten, and nor is it on the second line of a code span that started on the line before.
- A reference-style image, written `![text][label]` with its target on a separate `[label]: ...` line, gets a link to the GitHub page of the file instead of the file itself, so the image does not show. Write the image with its target in place: `![text](../images/flow.png)`.

GitHub creates the wiki's own git repository only when its first page is saved. If the workflow fails with "The wiki repository could not be cloned", check that Wikis is turned on in the repository's Settings, under Features. Then open the Wiki tab, click "Create the first page", save any text, and rerun the workflow.
