# EIP Review Host

.NET 10 console runtime for the iCode Engineering Intelligence Platform (EIP): loads policy, runs deterministic and AI plugins in parallel, writes findings, report, SARIF, routing, and run summary artefacts.

## Structure

```
review-host/
├── src/
│   ├── ReviewHost/              # Main console app (Program.cs entry point)
│   ├── ReviewHost.Contracts/    # Finding, Severity, IReviewPlugin, IAIReviewPlugin, IReviewSkill, ReviewContext
│   ├── ReviewHost.Core/         # GateLogic, PolicyLoader, PluginRunner, ArtifactWriter, SarifWriter,
│   │                            # SuppressionEngine, FingerprintHelper, RunSummaryWriter,
│   │                            # BlobPersistenceService, CodeownersParser, DiffService
│   ├── ReviewHost.Plugins/      # V1 deterministic plugins + skills
│   │   ├── Plugins/             # ArchitectureBoundary, SecretScan, CustomRules, TestExpectation, PrRisk
│   │   └── Skills/              # Extracted skill logic
│   ├── ReviewHost.Plugins.AI/   # AI plugins: AICodeReviewPlugin, ReasoningStubPlugin
│   │                            # SecretRedactionService
│   └── ReviewHost.Tests/        # xUnit tests and the synthetic golden set
├── policy/
│   └── policy.yml               # Default EIP policy (base for overlay)
├── ReviewHost.slnx              # Solution file
└── VERIFICATION.md              # Verification criteria per capability
```

## Run locally

```bash
cd review-host/src/ReviewHost
dotnet build
dotnet run
```

### Where the host finds the policy file

- **Locally** from `review-host/src/ReviewHost`: resolves `policy/policy.yml` relative to the review-host folder.
- **In GitHub Actions**: `GITHUB_WORKSPACE` is the repo root; `EIP_POLICY_PATH` points to the repo's policy (e.g. `.github/eip/policy.yml`).
- **Policy overlay**: effective policy = EIP default (base) merged with repo policy. Per section, repo wins when present; missing sections inherit from base. With an organisation policy (`EIP_ORG_POLICY_PATH`, set by the workflow inputs `org-policy-repo`, `org-policy-ref` and `org-policy-path`) the layers are base, organisation and repository, maps merge key by key, and keys that the organisation policy locks cannot be set by the repository. See `docs/wiki/Organisation-policy.md`.

Set `EIP_POLICY_PATH` to override the policy path in any environment.

### Policy commands

Four commands read the policy, or write a file from it, or try a rule, and exit before any review run. They make no network call and read no credential.

```bash
ReviewHost --init-policy [--profile advisory|enforce] [--stack <name>[,<name>...]] [--output <path>] [--force]
ReviewHost --explain-policy [--policy <path>] [--org-policy <path>]
ReviewHost --render-templates <dir> [--policy <path>] [--org-policy <path>]
ReviewHost --dry-run-pr-hygiene <rule.yml> --title-file <file> --body-file <file>
```

- `--init-policy` writes a commented starter policy: profile `advisory` (the default: `gate.advisoryOnly: true`, AI review off) or `enforce` (`failThreshold: Major`, `advisoryOnly: false`, `inlineSuppressions.enabled: false`, AI review off). The default output is `.github/eip/policy.yml`. The output must be a file inside the current directory: a path with `..` segments, an absolute path elsewhere, a directory, a symbolic link and a path under a symbolic link are refused. An existing file is kept unless `--force` is given. The file starts with the `yaml-language-server` modeline and the starter loads with no validator note.
- `--explain-policy` prints the effective policy with the layer that set each key (`base`, `org` or `repo`), the locks of the organisation policy, the keys that no layer sets, the notes that a run reports as `EIP-Config` findings and the AI provider and governance settings. It composes the layers with the same code as a run (`PolicyComposer`) and reads the same settings: `GITHUB_WORKSPACE`, `EIP_POLICY_PATH` (default `.github/eip/policy.yml`), `EIP_BASE_POLICY_PATH`, `EIP_ORG_POLICY_PATH`, `EIP_ORG_POLICY_SOURCE`, `EIP_POLICY_SOURCE`, `EIP_POLICY_OVERLAY` and `EIP_ADVISORY_ONLY`; `--policy` and `--org-policy` take precedence over the first and the third, relative to the current directory. An organisation policy file must lie outside the checkout, as in a run. A value that looks like a credential, or sits under a key named like one, prints as `***`; an endpoint prints as scheme, host and port.

- `--render-templates <dir>` writes the pull request template and the issue forms that the [`templates`](../docs/wiki/Policy-cookbook.md#templates) section of the effective policy describes; see [Write the PR template and issue forms](#write-the-pr-template-and-issue-forms).
- `--dry-run-pr-hygiene <rule.yml>` tries the `prHygiene` rules of a policy file on a title and a description saved in two text files (`--title-file`, `--body-file`) and prints the "Pre-merge checks" table and the findings, so a rule can be tested before it is committed; see [Try a rule before you commit it](#try-a-rule-before-you-commit-it).

| Exit code | Meaning |
|-----------|---------|
| 0 | `--init-policy` wrote the file; `--explain-policy` read the policy without a refusal; `--render-templates` wrote its files (or had none to write) |
| 1 | Refused: an existing file, an unsafe output path, a policy file that is missing (`--policy`) or not YAML, a refused policy layer, a locked key set under `lockViolation: block` in a gating run (`--explain-policy`), a target of `--render-templates` that is not a place GitHub reads, or has a symbolic link, a file or a folder in the way, or a file that could not be written, or (`--dry-run-pr-hygiene`) an input file that is missing, too large, a symbolic link or not a regular file, a title file that is empty or has several lines, or a rule file that is not YAML or turns no rule on |
| 2 | Invalid arguments; the usage text is printed |
| 3 | `--dry-run-pr-hygiene` only: the dry run worked and at least one check fails, which means a review run that gates would block the merge |

#### Try a rule before you commit it

`ReviewHost --dry-run-pr-hygiene <rule.yml> --title-file <file> --body-file <file>` runs the PR hygiene checks of the `prHygiene` section of `<rule.yml>` on a pull request title and description that you saved in two text files. It uses the code of a review run (`PrHygieneSkill` and the table builder), so for the checks it can run the findings are those of a run for the same text. It reads the rule file alone: the EIP base and organisation layers are not merged in. It makes no network call, runs no git command, reads no setting from the environment, and writes only to the terminal.

- **Input files.** Each of the three files must exist, be a regular file and not be a symbolic link (a shortcut to another file), and be at most 256 KB (`MaxTextFileBytes`; the most the command reads). The title file holds one line. The description is cut to its first 8,192 characters, the cut that the review workflow makes, and invisible characters are removed as in a run.
- **Fail and warning** follow the `gate` section of the file (`failThreshold`, `newFindingsOnly`), with `advisoryOnly` treated as `false`, so the table shows what a gating run decides; `plugins.PrHygiene.advisoryOnly` in the file is ignored. Only the rule file is read: a rule that the base or organisation policy sets or locks may give a different result in a real run.
- **Not run, with the reason:** the linked issue state (reading an issue needs the GitHub API), the comparison of changed files with the declared scope (the file list comes from git), the areas that only a linked issue declares (the GitHub API), and the sections of the repository's own pull request template, `templates.pullRequest.source: repo-file` (read at the base commit with git). They print under "Not run in a dry run" and are never guessed.
- **Exit codes** are in the table above: 3 means at least one check fails; 1 also covers an input file that is missing, too large, a symbolic link or not a regular file, a title file that is empty or has several lines, and a rule file that is not YAML or turns no rule on.

There is no comment form such as `/eip dry-run`: a comment would run a rule written by any commenter inside a workflow with write permissions. See [Try a rule before you commit it](../docs/wiki/Policy-cookbook.md#try-a-rule-before-you-commit-it) for an example.

#### Write the PR template and issue forms

`ReviewHost --render-templates <dir>` composes the policy layers like `--explain-policy` (the same settings, and `--policy` and `--org-policy` take precedence in the same way), reads the `templates` section and writes into `<dir>`, at their paths in the repository:

- `.github/pull_request_template.md` (or `templates.pullRequest.path`), unless `templates.pullRequest.source` is `repo-file`: then the repository's own file is the definition and nothing is written for it;
- `.github/ISSUE_TEMPLATE/bug.yml`, `feature.yml` and `chore.yml` (or `templates.issueForms.directory` and `templates.issueForms.forms`), only when `templates.issueForms.enabled` is true. These are GitHub issue forms: YAML files that GitHub shows as a web form.

```bash
dir=$(mktemp -d)   # a new, empty folder for the rendered files
ReviewHost --render-templates "$dir"
cp -R "$dir"/. .   # every rendered file, also a template at docs/ or the root; then commit on a branch and open a pull request
```

The output is deterministic: the same policy always gives the same bytes (UTF-8 without a byte order mark, line feeds, one line feed at the end), and each file starts with a comment that says EIP wrote it. Every file is checked before the first is written, and the command stops with exit 1 and writes nothing when:

- a file is not at a place GitHub reads (`.github/pull_request_template.md`, `docs/pull_request_template.md` or `pull_request_template.md` for the template; `bug.yml`, `feature.yml` or `chore.yml` directly in `.github/ISSUE_TEMPLATE` for the forms), or two files are the same file or one lies inside the other (letter case ignored);
- a symbolic link is anywhere on the way, the file itself included;
- a file is where a folder is needed, or a folder is where the file goes.

When the disk refuses a write, the command stops with exit 1; the files it printed as written are complete. The configuration notes of the section print as `Note:` lines: among them each refused path, with the reason (the full list of refused paths is in [Paths that are refused](../docs/wiki/Policy-cookbook.md#paths-that-are-refused): for example one under `.git` or `.github/workflows/`, one that starts with `-`, contains `..` or is absolute). The command never opens a pull request; a person adds the files to one and merges it. Without a `templates` section it writes the default template (Summary, Scope, Testing and Checklist) and no issue form.

### Fix proposal command

`--fix` proposes AI fixes for findings of a review run and exits. It is steps 3a and 3d of the planned [AI autofix](../docs/design/ai-autofix.md). The opt-in workflow `eip-fix-command.yml` calls it on `/eip fix` ([AI fix command](../docs/fix-command.md)). It pushes nothing, posts nothing and runs nothing from the checkout.

```bash
ReviewHost --fix --findings <findings.json> --head-sha <sha> --output <dir> (--all | --finding <id> [--finding <id> ...]) [--checkout <dir>] [--requested-by <login>]
```

- `--findings` is the `findings.json` of the head commit's review run. It may hold at most 5,000 findings.
- `--finding` names one finding by its `fingerprintV2` value from `findings.json`: an id of 32 lower-case hexadecimal characters that stays the same when the finding's lines move (see [Artefact schemas](../docs/artefact-schemas.md)). `--all` takes every finding of the run.
- `--head-sha` is required. It must equal the `headSha` of `findings.json` and, when the checkout has a `.git` folder, the commit the checkout is at (read from `.git/HEAD` without running git).
- `--output` (or `EIP_OUTPUT`) is required and must be a folder outside the checkout with no symbolic link on its path, because the checkout comes from the pull request and a link in it could redirect a write. Each file is written to a temporary file and then moved into place, and files of an earlier run are deleted first.
- `--checkout` is the head checkout, read as data (default `GITHUB_WORKSPACE`, else the current directory). `--requested-by` is recorded in `fix-summary.json`.
- The policy must come from a trusted commit, never from the pull request, so that a pull request cannot turn AI on or send its code and the model key to a host of its choosing (the fix command workflow reads it at the default branch's head commit). `EIP_POLICY_SOURCE` must be `base` (the label for a trusted policy), and `EIP_POLICY_PATH` and `EIP_BASE_POLICY_PATH` (when set) must be absolute paths outside the checkout, also after following symbolic links. The layers are then composed as in a run (with `EIP_ORG_POLICY_PATH`, `EIP_ORG_POLICY_SOURCE` and `EIP_POLICY_OVERLAY`).
- `ai.enabled` and `ai.autofix.enabled` must both be true; `ai.autofix.enabled` is false unless the policy sets it. The provider, model, allow-lists (`ai.allowedProviders`, `ai.allowedModels`, `ai.allowedHosts`: the policy's [AI governance](../docs/ai-providers.md#governance), which limits which providers, models and hosts may be called), `ai.maxCostPerRun`, `ai.timeoutSeconds` (one deadline for the whole run) and the secret patterns come from that policy, and the model key from the environment. Only the provider of the policy is called; `ai.fallback` entries are not tried.
- Only deterministic (rule-based) findings are eligible, with the rules of [Never in scope](../docs/design/ai-autofix.md#never-in-scope); a run with no eligible finding is refused before any call. Each eligible finding gets one call with the redacted `fix-v1` prompt, and the reply goes through the fix contract ([Fix cases](../docs/ai-evaluation.md#fix-cases)). The caps come from the policy: `ai.autofix.maxFiles` (default 5, at most 20) files and `ai.autofix.maxChangedLines` (default 100, at most 800) changed lines per run, and `ai.autofix.lineWindow` (default 3, at most 10) lines either side of the finding's line. A value outside its range is kept within it. Fixed caps add 40 changed lines per finding, one fix per file and at most 20 calls per run. `ai.autofix.ciFiles` replaces the built-in list of files that a build, test or CI step runs, which a fix never changes ([Diff limits](../docs/design/ai-autofix.md#diff-limits)). The call cap counts the requests EIP makes; retries inside a provider's SDK are not counted.
- It writes `fix-proposals.json` (per finding `accepted` with its validated patch, or `rejected` with a reason code, plus the AI record) and `fix-summary.json` (the same outcomes and AI record, with no rule, path, code or patch). Neither holds the endpoint, the key or the prompt. Rules, paths, the repository, the SHA and the run id are written without control or invisible characters and cut to 300 characters; a patch whose path would change that way is not proposed. Schemas: [`schemas/fix-proposals.schema.json`](../schemas/fix-proposals.schema.json) and [`schemas/fix-summary.schema.json`](../schemas/fix-summary.schema.json). The per-finding reason codes are explained in [Records](../docs/design/ai-autofix.md#records).

| Exit code | Meaning |
|-----------|---------|
| 0 | The files are written, also when every finding is rejected |
| 1 | Refused. The reason is in both files, unless the output folder itself is the problem or the run failed with an error (then only the error type is printed). The reasons are listed below |
| 2 | Invalid arguments, or no output folder; the usage text is printed |

| Refusal reason | What it means |
|----------------|---------------|
| `no-eligible-finding` | None of the requested findings may be sent to a model (for example all are secret, `Blocker` or security findings) |
| `ai-disabled` | `ai.enabled` is false in the effective policy |
| `autofix-disabled` | `ai.enabled` is true but `ai.autofix.enabled` is not true in the effective policy, so the AI fix command is off |
| `no-secret-patterns` | The effective policy has no secret patterns (for example a repository `secretScan` section without `patterns` replaced EIP's built-in ones), so code could not be cleaned of secrets before it is sent; no call is made |
| `policy-not-base` | `EIP_POLICY_SOURCE` is not `base`, a policy path is unset, relative or inside the checkout, or a policy layer was refused |
| `findings-unreadable` | `findings.json` is missing, over 32 MB or 5,000 findings, not JSON, or not of schema major 1 |
| `head-moved` | `--head-sha` is not the head of the `findings.json` run, or the checkout is at another commit (or its HEAD cannot be read) |
| `provider-not-allowed`, `model-not-allowed`, `host-not-allowed` | The policy's allow-lists do not list the provider, the model or the endpoint's host |
| `governance-invalid` | An allow-list or `ai.maxCostPerRun` in the policy cannot be read, so no call is made |
| `cost-rates-missing` | `ai.maxCostPerRun` is set without both cost rates, so a call cannot be priced |
| `not-configured` | The AI client cannot be set up, for example because its key or endpoint variable is missing |

The governance reasons are the `Ai.Reason` codes of [Troubleshooting](../docs/wiki/Troubleshooting.md).

### Where the host writes artefacts

Output goes to `EIP_OUTPUT` if set, otherwise `{repo root}/.eip/out`. Artefacts written:

- `findings.json` — machine-readable findings (schema v1.8)
- `report.md` — human-readable summary
- `results.sarif` — SARIF 2.1.0 for GitHub Code Scanning inline annotations
- `routing.json` — suggested reviewers from CODEOWNERS
- `baseline.json` — fingerprints of the active findings, for new-findings-only gating
- `run-summary.json` — lightweight per-run digest for dashboards and integrations

### Environment variables

| Variable | Purpose |
|----------|---------|
| `GITHUB_WORKSPACE` | Repo root for analysis |
| `EIP_POLICY_PATH` | Path to repo policy file |
| `EIP_BASE_POLICY_PATH` | Path to base policy (for policy overlay) |
| `EIP_OUTPUT` | Output directory for artefacts |
| `EIP_BASE_SHA` / `EIP_HEAD_SHA` | Git refs for diff computation |
| `EIP_PR_TITLE` / `EIP_PR_BODY` | Pull request title and description, set by the reusable workflow and the composite action from the `pull_request` event (the description cut to 8,192 characters); read by `prHygiene`, `WorkItemLinkage`, work-item context and the AI review. Without a title the `prHygiene` rules do not run |
| `EIP_POLICY_SOURCE` | Where the repository policy came from: `base`, `head` or `head-fallback`; recorded in the run stamp |
| `EIP_ADVISORY_ONLY` | `true` makes the run advisory; any other value or none is a gating run, which fails on a refused repository policy |
| `EIP_ORG_POLICY_PATH` | Path to an organisation policy file outside the checkout, merged between the base policy and the repository policy |
| `EIP_BASELINE_PATH` | A previous `baseline.json` or `findings.json` outside the checkout; findings in it are `existing`, others `new` |
| `EIP_POLICY_OVERLAY` | Set `false` (or `no`, `off`, `0`) to disable overlay |
| `EIP_MAX_FILE_BYTES` | File size limit (default 1 MiB) |
| `EIP_INGEST_DIR` | Directory of scanner SARIF files read by the `ingest:` policy section. Must be outside the checkout; unset means nothing is ingested |
| `EIP_RULE_DOC_BASE_URL` | Base URL for PrRisk rule documentation (e.g. wiki); when set, findings include `RuleDocUrl` and report.md/SARIF show a docs link per rule |
| `AZURE_AI_ENDPOINT` | Azure AI Foundry / OpenAI endpoint (`azure-openai`) |
| `AZURE_AI_KEY` | Azure AI API key |
| `AZURE_AI_DEPLOYMENT` | Model deployment name (default: gpt-4o) |
| `OPENAI_API_KEY` | API key for the `openai` provider |
| `EIP_AI_API_KEY` | API key for the `openai-compatible` provider (optional for a server that needs none) |
| `ANTHROPIC_API_KEY` | API key for the `anthropic` provider |
| `AZURE_STORAGE_CONNECTION_STRING` | Azure Blob Storage for persistence; used only when the policy sets `persistence.enabled: true` |
| `EIP_AZURE_DEVOPS_ORG` | Azure DevOps organisation (or in policy) |
| `EIP_AZURE_DEVOPS_PROJECT` | Azure DevOps project (or in policy) |
| `EIP_AZURE_DEVOPS_PAT` / `AZURE_DEVOPS_PAT` | Azure DevOps PAT for work-item context; if unset, host uses `az account get-access-token` when available |
| `EIP_INCIDENT_API_KEY` | API key of your incident tool (for example incident.io) for the **job** that builds the incident hotspot file; not read by the Review Host itself. See VERIFICATION.md for setup. |

### Secrets (do not commit or log)

- **Credentials are only read from environment variables** (or CI secrets mapped to env). Never put PATs, API keys, or connection strings in `policy.yml` or any committed file.
- **Azure DevOps:** Use `EIP_AZURE_DEVOPS_PAT` or `AZURE_DEVOPS_PAT` in CI; locally you can rely on `az login` and the host will use `az account get-access-token` when PAT is not set. Org/project may be in policy (they are not secret).
- **AI providers:** `AZURE_AI_ENDPOINT` and `AZURE_AI_KEY` (`azure-openai`), `OPENAI_API_KEY` (`openai`), `EIP_AI_API_KEY` (`openai-compatible`) and `ANTHROPIC_API_KEY` (`anthropic`) from env only. `ollama` needs no key. See [AI providers](../docs/ai-providers.md).
- **Persistence:** `AZURE_STORAGE_CONNECTION_STRING` from env only. Artefacts upload only when the policy has `persistence.enabled: true` and the variable is set; with persistence off the variable is ignored.
- The host never logs or writes credentials to artifacts (findings.json, report.md, run-summary.json).
- **Incident data (hotspot job):** `EIP_INCIDENT_API_KEY` is used by the **pipeline or script** that calls your incident tool's API and writes the file at `incidentDataPath`. The Review Host only reads that file; it does not use this key. Store the key as a secret where that job runs (e.g. GitHub Actions secret, Azure Key Vault reference).

### Credentials: how they work and how to set them up

EIP follows a **secrets-outside-config** model so credentials are not in policy or code and are not logged or written to any artifact.

| Concern | Source | Used for | Never |
|--------|--------|----------|--------|
| **Azure DevOps (work items)** | Env: `EIP_AZURE_DEVOPS_PAT` or `AZURE_DEVOPS_PAT`; or `az account get-access-token` when PAT not set | Setting `Authorization` on REST calls to Azure DevOps (work items, relations, comments) | Policy, logs, findings, report, SARIF, run-summary |
| **AI provider (code review)** | Env: `AZURE_AI_ENDPOINT` and `AZURE_AI_KEY`, `OPENAI_API_KEY`, `EIP_AI_API_KEY` or `ANTHROPIC_API_KEY`, by provider | Calling the AI model with a redacted diff | Policy, logs (only token counts), artifacts |
| **Persistence (Blob)** | Env: `AZURE_STORAGE_CONNECTION_STRING` | Uploading findings/run-summary to Azure Blob | Policy, logs, artifacts |

**Flow (Azure DevOps example):**

1. **Resolve** — At startup, the host calls `AzureDevOpsCredentialResolver.GetCredential()`: read PAT from env, or run `az account get-access-token --resource 499b84ac-1321-427f-aa17-267ca6975798` and use the token. No credential is ever logged or printed.
2. **Use** — The credential object is passed only into the work-item provider. It is used solely to call `ApplyTo(HttpRequestMessage)`, which sets the `Authorization` header (Basic for PAT, Bearer for `az` token). The token is never serialized or written to disk.
3. **When missing** — If no credential is available, work-item context is skipped and the host adds one Info `EIP-Config` note (`WorkItemContextSetup.NoCredentialNote`) that names `EIP_AZURE_DEVOPS_PAT`, the `azure-devops-pat` secret and `az login`. A missing organisation or project adds one more note when the pull request links work items. No crash; other plugins still run.

**Setup:**

- **Local:** Either set `EIP_AZURE_DEVOPS_PAT` (or `AZURE_DEVOPS_PAT`) in your environment, or run `az login` and leave PAT unset — the host will use the Azure CLI token. Org/project can come from policy (`businessContext.azureDevOpsOrg` / `azureDevOpsProject`) or from `EIP_AZURE_DEVOPS_ORG` / `EIP_AZURE_DEVOPS_PROJECT`.
- **CI (GitHub Actions):** With the reusable workflow, pass a repository or organisation secret as `azure-devops-pat` (scope Work Items: Read); the workflow maps it to `EIP_AZURE_DEVOPS_PAT` for the host step on pull request runs only. With the composite action, set `EIP_AZURE_DEVOPS_PAT` in the `env:` of the step that uses it. Do not put the PAT in the workflow YAML or in policy.

**Security alignment:**

- **No secrets in config** — Policy files may contain org/project names and URLs; they must not contain PATs, API keys, or connection strings.
- **No secrets in artifacts** — findings.json, report.md, results.sarif, run-summary.json, and routing.json never include credentials.
- **No credential logging** — The host does not log the PAT, the `az` token, or any part of them. `AzureDevOpsCredential.ToString()` returns a fixed text, so an interpolated credential shows no token. Only presence/absence of credential can be inferred from messages like "Work item context skipped" or "fetch returned no data".
- **Short-lived tokens** — When using `az`, the token is from `get-access-token` and is short-lived; when using a PAT, use a PAT with the minimum scope needed (e.g. Work Items Read) and rotate it regularly.

```bash
dotnet build ReviewHost.slnx -c Release
```

Uses `TreatWarningsAsErrors=true` across all projects.

## Tests

```bash
dotnet test ReviewHost.slnx
```

xUnit tests cover all plugins, skills, core services, SARIF, suppressions, fingerprints, AI parsing, secret redaction, run summary, trend aggregates, work-item linkage, full work-item context and policy loading.

The **golden set** (`src/ReviewHost.Tests/Golden/Cases/`) holds synthetic PRs from an invented app (`acme-orders-web`) that exercise the architecture, secrets, custom-rule, test-expectation, API-contract, risk and AI-advisory paths end to end. Check that the committed expectations still match with:

```bash
dotnet run --project tools/BootstrapGolden -- --cases src/ReviewHost.Tests/Golden/Cases --check
```

## Capabilities by roadmap phase

- **Deterministic foundation:** runnable host and policy file; `Finding`, `Severity`, `IReviewPlugin` contracts; `ArtifactWriter` and gate logic; `DiffService` and `ReviewContext`; `PluginRunner` (parallel, isolated, time-limited); architecture, secret, test-expectation and PR-risk plugins; GitHub Actions workflow, sticky PR comment, hardening and the reusable workflow for any repository.
- **Enterprise trust:** `routing.json` from CODEOWNERS; policy overlay; SARIF 2.1.0 and Code Scanning; suppression engine; fingerprints; schema v1.1 metadata; automated tests and the golden set.
- **Extensibility:** `IReviewSkill` and extracted skills; policy-driven plugin enablement; advisory-only plugins and `Finding.SourcePlugin`; `ReasoningStubPlugin`; multi-assembly split; `crossRepo:` boundaries; `customRules:` house rules written in policy; `businessContext:` and `incidentFeedback:` hooks; `prHygiene:` rules for the pull request title, description and linked work item.
- **AI and analytics:** `AICodeReviewPlugin` with secret redaction and cost limits; Azure Blob persistence; `run-summary.json` with trend aggregates and the weekly trend report; PR title/body in context; full Azure DevOps work-item context.

Future candidates are listed in [docs/roadmap.md](../docs/roadmap.md).

## Policy

See `policy/policy.yml` for schema. The base policy leaves `businessContext.workItemRequireRef` and `businessContext.fetchFullContext` off (the loader also treats absent keys as off); set either to `true` in your repo policy to opt in. A section in the repo policy replaces the base section as a whole, so include `enabled: true` and any other `businessContext` keys you need. Key sections: `gate`, `architecture`, `paths`, `secretScan`, `testExpectation`, `prRisk`, `suppressions`, `plugins`, `ai`, `persistence`, `crossRepo`, `businessContext`, `prHygiene`, `incidentFeedback`. Consuming repos supply their own policy (e.g. `.github/eip/policy.yml`) when calling the reusable workflow.

### PR Risk dimensions (deterministic)

`prRisk` now supports dimension-style signals and weighted scoring for advisory review:

- `warnIfComponentComplexityOver` (component-focused complexity proxy)
- `warnIfChangedFilesOver` / `warnIfDiffLinesOver` (scope and size)
- `warnIfConditionalLogicOver` / `warnIfBranchingLogicOver` (branch growth)
- `warnIfCyclomaticComplexityOver` (cyclomatic proxy from diff additions)
- `warnIfFunctionCyclomaticOver` / `warnIfFunctionCognitiveOver` / `warnIfFunctionConditionalOver` / `warnIfFunctionBranchingOver` (the limit for one function, default 15 each: a finding exists only for a function over its limit, and its message states the function's value and the limit; the PR totals above only score the dimensions, and with AST metrics they leave out the functions of test files)
- `warnIfDataApiDependencyFilesOver` (API/data dependency touch count)
- `warnIfRiskScoreOver` (aggregate weighted score threshold)
- `componentPathIndicators`, `testPathIndicators`, `apiPathIndicators`, `criticalPathPrefixes`
- `weights` for `componentComplexity`, `filesTouched`, `conditionalLogic`, `branchingLogic`, `cyclomaticComplexity`, `dataApiDependency`, `testImpact`, `riskUnknowns`

Example:

```yaml
prRisk:
  enabled: true
  warnIfChangedFilesOver: 50
  warnIfDiffLinesOver: 1500
  warnIfComponentComplexityOver: 20
  warnIfConditionalLogicOver: 20
  warnIfBranchingLogicOver: 10
  warnIfCyclomaticComplexityOver: 30
  warnIfFunctionCyclomaticOver: 15
  warnIfFunctionCognitiveOver: 15
  warnIfFunctionConditionalOver: 15
  warnIfFunctionBranchingOver: 15
  warnIfDataApiDependencyFilesOver: 3
  warnIfRiskScoreOver: 70
  componentPathIndicators: [.tsx, .jsx, .vue, .svelte, components]
  testPathIndicators: [test, tests, spec, __tests__]
  apiPathIndicators: [api, client, controller, endpoint, contract, swagger, openapi]
  criticalPathPrefixes: [src/security, src/payments]
  weights:
    componentComplexity: 0.12
    filesTouched: 0.16
    conditionalLogic: 0.12
    branchingLogic: 0.10
    cyclomaticComplexity: 0.14
    dataApiDependency: 0.12
    testImpact: 0.14
    riskUnknowns: 0.10
```

Files that `paths.exclude` removes (generated, vendored and lock files and build output by default) take no part in any dimension: they add nothing to the file count, the totals, the hotspot or the blast radius. See [Exclude paths](../docs/wiki/Policy-cookbook.md#exclude-paths).

### Best-practice alignment

EIP's deterministic PR risk model intentionally aligns with common industry patterns:

- **Diff-aware signal scope** (Semgrep diff-aware scans, CodeQL incremental PR analysis): evaluate what changed in the PR, not full-repo noise.
- **Complexity + change risk** (Sonar-style new-code focus, CodeScene hotspot thinking): surface branch and complexity growth where review effort is highest.
- **Maintainability deltas** (PyDriller OS-DMM concepts): treat complexity/size/interfacing changes as measurable risk indicators.
- **PR governance automation** (Danger/reviewdog-style practices): keep review feedback actionable and visible directly in PR checks/comments.
