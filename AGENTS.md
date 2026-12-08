# AGENTS.md

Rules for any agent (or person) working in this repository.

## What this repository is

The iCode Engineering Intelligence Platform (EIP) is a GitHub-native engineering quality and governance system. A .NET Review Host runs deterministic checks, with optional advisory AI review, on pull requests. It writes structured findings artefacts, publishes a sticky PR comment and Code Scanning annotations, and gates merges through native GitHub checks. Reporting workflows add scheduled reports.

## Layout

| Path | Contents |
|------|----------|
| `review-host/` | .NET solution `ReviewHost.slnx`: console host, contracts, core, deterministic plugins, AI plugins, tests (including the synthetic golden set), default policy, `VERIFICATION.md` |
| `eval/ai/` | AI evaluation data: labelled synthetic cases and recorded provider replies (the harness is under `review-host/src/ReviewHost.Tests/AiEval`) |
| `reporting/` | Python reporting module: weekly repo health, daily delivery digest, trend report, Teams playbook, unit tests in `reporting/tests` |
| `.github/workflows/` | Reusable review workflow (`eip-pr-review.yml`), outcome recording, trend report, the opt-in findings-to-issues and work items workflow (`eip-findings-to-workitems.yml`), the opt-in baseline command workflow (`eip-baseline-command.yml`, which also answers `/eip explain`), the opt-in AI fix command workflow (`eip-fix-command.yml`), the opt-in recheck command workflow (`eip-recheck-command.yml`, `/eip recheck`, the only command workflow with `actions: write`), the opt-in check runs workflow (`eip-check-runs.yml`, one GitHub check run per pre-merge check, the only workflow with `checks: write`), the dashboard issue workflow (`eip-dashboard-issue.yml`) and its opt-in controls workflow (`eip-dashboard-controls.yml`), the wiki publish workflow (`eip-wiki-publish.yml`, which copies `docs/wiki/` to the Wiki tab), and the repository's own CI (`ci.yml`) |
| `action.yml` | Composite action that runs the prebuilt Review Host as a step; its scripts are in `.github/scripts/` |
| `.github/scripts/` | Helpers for the PR comment, baseline, ingest, outcome payload and the composite action, `eip-recheck-command.py` and `eip-current-pr-text.py` (the recheck command and the current title and description on a rerun), `eip-check-runs.py` (the check runs from the pre-merge checks record), and `wiki-publish.py`, which copies `docs/wiki/` into the wiki checkout for `eip-wiki-publish.yml` |
| `tools/rollout/` | Rollout kit: `onboard.sh` opens the onboarding pull request across a repository list, and ruleset recipes that require the EIP check |
| `tools/integrations/` | `findings-to-issues.sh` opens GitHub issues from `findings.json`; `findings-to-boards.sh` runs `.github/scripts/create-ado-work-items.sh` for Azure Boards |
| `schemas/` | JSON Schemas of the run artefacts `findings.json`, `run-summary.json`, `routing.json`, `baseline.json` and `dashboard-record.json`, of the weekly repo health report's `repo-health-week.json`, and of the fix proposal command's `fix-proposals.json` and `fix-summary.json` (all in `docs/artefact-schemas.md`), and of the baseline decisions file (`baseline-decisions.schema.json`, `docs/baseline-decisions.md`) and the dashboard controls record file (`controls-record.schema.json`, `docs/dashboard-controls.md`) |
| `PRD-Consolidated.md` | A pointer to the pages that describe the product; it holds no requirements, so change the code and `docs/` instead |
| `docs/` | Onboarding, integrations, AI providers, Azure AI setup, AI evaluation, roadmap, workflow template, design notes for planned work under `docs/design/`, and the wiki pages under `docs/wiki/`, the source of the Wiki tab: `eip-wiki-publish.yml` copies them there after each merge, so change `docs/wiki/`, not the Wiki tab |

## Build and test

Run these from the repository root. They are the commands CI runs.

```bash
dotnet build review-host/ReviewHost.slnx -c Release
dotnet run --project review-host/tools/BootstrapGolden -c Release -- --cases review-host/src/ReviewHost.Tests/Golden/Cases --check
dotnet test review-host/ReviewHost.slnx -c Release --no-build --logger "console;verbosity=normal"
```

```bash
python3 -m pip install pyyaml   # only if `import yaml` fails
python3 -m unittest discover -s reporting/tests -v
python3 .github/scripts/check-doc-links.py docs README.md   # relative Markdown links and anchors resolve
python3 .github/scripts/check-doc-facts.py   # docs agree with the code: schema versions, workflow and action inputs, reason codes, providers
```

Warnings are errors in the .NET build. Run the golden drift check whenever plugin output or golden cases change.

The self-test workflow (`.github/workflows/eip-self-test.yml`) calls `.github/workflows/eip-pr-review.yml` from the same pull request with the fixture policy `.github/eip-self-test/policy.yml`, builds the Review Host from the PR head and asserts that `findings.json`, `run-summary.json` and `dashboard-record.json` are uploaded and parse. It runs on PRs that touch the workflow, its scripts, `review-host/` or the fixture, and skips fork PRs and Dependabot PRs, whose tokens are read-only. The same file self-tests the composite action (`uses: ./`, building from the PR head) and asserts its outputs and artefacts. Consumer repositories that call the workflow exercise it further. Keep inputs, outputs and permissions backward compatible with the caller template in `docs/workflow-template.yml`, and describe how you checked the change in the PR.

Every pull request is also reviewed by the newest EIP release (`.github/workflows/eip-review.yml`, policy `.github/eip/policy.yml`), which the pull request's own code cannot weaken. The self-test reviews set `comment-key: self-test`, so the two keep a sticky comment each. Move the pin after each release ([EIP reviews itself with its newest release](docs/releasing.md#eip-reviews-itself-with-its-newest-release)).

## Rules

- **Deterministic first.** Deterministic checks decide. AI review is advisory only and never gates a merge.
- **Small PRs.** Keep each PR small and focused on one change.
- **Pin actions.** Pin every third-party GitHub Action to a full commit SHA and add the version as a comment, for example `uses: owner/action@<full-sha> # v1.2.3`.
- **No secrets.** Never commit secrets, tokens, keys, connection strings or personal email addresses. Credentials are read from environment variables or CI secrets only, and are never logged or written to artefacts.
- **Contracts need tests.** A change to the findings schema or to an artefact (`findings.json`, `report.md`, `results.sarif`, `routing.json`, `run-summary.json`, `dashboard-record.json`) needs tests, an entry in `review-host/VERIFICATION.md` and, for `findings.json`, `run-summary.json`, `routing.json`, `baseline.json` and `dashboard-record.json`, the matching file in `schemas/` (a new property is described there and raises the minor version).
- **Evaluation data.** A change to the built-in AI prompt changes `AICodeReviewPlugin.PromptVersion`, and the recordings under `eval/ai/recordings` are refreshed in the same PR (`docs/ai-evaluation.md`). Cases, recordings and fixtures hold no secret-shaped value: seeded secrets are `{{canary:name}}` tokens that the test code expands.
- **Roadmap.** When a candidate capability is delivered, update `docs/roadmap.md` in the same PR.

## Writing rules for this public repository

- **Present tense.** Describe what exists now. Do not narrate change over time: no "used to", "no longer", "now does X rather than Y", and no references to old commits or earlier names. Planned work appears only as clearly labelled plans.
- **Examples are synthetic.** All examples, test cases, fixtures and docs use generic, invented names, for example the app `acme-orders-web` in the organisation `acme-co`. Do not name or hint at real companies, clients, employers, pull request numbers, ticket keys, milestone numbering, or internal repository or branch names. Use placeholders such as `<org>` and `<repo>` where a value is needed.
- **Changelog.** `CHANGELOG.md` is the only file that may describe changes per version, under Added, Changed, Security and Fixed headings. Every other writing rule applies to it: no pull request numbers, author names, dates, employer hints or secrets, and synthetic names only.
- **Style.** Write plain, concise British English.

## Integrations

EIP connects to the tools teams already use:

- **GitHub CLI (`gh`)** opens issues and comments.
- **Azure DevOps CLI (`az boards`)** creates and reads work items.
- **GitHub Actions workflows** carry the review and reports, and the run summary (`run-summary.json`) feeds dashboards and follow-on workflows.
- **n8n** is an optional extra for teams that already run it. Nothing in the platform needs it.

See `docs/integrations.md` for the details.
