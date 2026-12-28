# EIP golden test set

## What it is and why it exists

**In one sentence:** a set of synthetic PRs is run through EIP on every build, and the results must match the recorded expectations, so any change to EIP that alters behaviour is caught straight away.

- **Safety net:** each case is a small, invented PR (diff, changed files, optional file contents, PR text and policy) with the findings EIP must report and, where relevant, the gate result.
- **Coverage of every path:** the cases exercise architecture boundaries, secrets, test expectations, API contracts, PR risk and the AI-advisory path (advisory-only plugins never fail the gate).
- **No real code:** every case uses an invented app, `acme-orders-web`. Diffs, keys and file names are made up. Never copy code, PR text, branch names or ticket IDs from a real repository into this folder.

## The cases

| Case | Skills | What it proves |
|------|--------|----------------|
| `case-01-boundary-violation` | ArchitectureBoundary | A UI file importing the database layer is a Major finding and fails a Major gate. |
| `case-02-boundary-respected` | ArchitectureBoundary | The same component going through the UI API layer is clean. |
| `case-03-secret-in-diff` | SecretScan | Hard-coded (invented) key and webhook secret are found at the right file and line; the Blocker gate fails. |
| `case-04-secret-from-environment` | SecretScan | Reading secrets from the environment is clean. |
| `case-05-missing-test` | TestExpectation | Logic changes without a matching test give a Minor finding, which does not fail a Major gate. |
| `case-06-test-included` | TestExpectation | A matching test file satisfies the expectation. |
| `case-07-api-contract-change` | PrRisk | Public contract changes trigger the interface-change and data/API-dependency dimensions. |
| `case-08-high-risk-change` | PrRisk | Low thresholds make the complexity, dependency, test-impact and risk-score signals fire; a strict Minor gate fails. |
| `case-09-deletes-under-critical-path` | PrRisk | A delete under a sensitive path is flagged with the related test-impact and unknowns signals; these are Minor, so a Major gate passes. |
| `case-10-ai-advisory-stub` | ReasoningStub, WorkItemLinkage | The AI stub adds nothing; a missing work-item reference is Info and advisory; the gate passes. |
| `case-11-advisory-findings-never-gate` | SecretScan, ReasoningStub | A Major finding from an advisory-only plugin is reported but excluded from the gate. |
| `case-12-custom-rule-hit` | CustomRules | A `customRules` rule matches an added line and reports `Custom-no-console-log` at the true line in the new file; the Major gate fails. |
| `case-13-custom-rule-path-scoped-miss` | CustomRules | The same rule, scoped by `include` and `exclude`, ignores a script outside `src` and a test file under `src`; the gate passes. |
| `case-14-custom-rule-suppressed` | CustomRules | An inline `eip-ignore:Custom-no-console-log` marker suppresses the match; the finding leaves the active list and the gate passes. |
| `case-15-custom-rule-bad-regex` | CustomRules | A rule with an invalid regular expression is an `EIP-Config` finding and is skipped; a valid rule in the same policy still reports. |
| `case-16-file-level-suppression` | ArchitectureBoundary | An `eip-ignore-file: ArchitectureBoundary` marker in the first lines of the file suppresses a finding that has no line number; the gate passes. |
| `case-17-secret-in-modified-file` | SecretScan | A secret added to an existing file is reported at its line in the file at the pull request head, not at its position among the added lines; the Blocker gate fails. |
| `case-18-line-shift-fingerprint` | SecretScan | The key of case 17 at line 42 (`case.json`) and at line 45 (`case.shifted.json`): the line moves, the v1 fingerprint changes and the v2 fingerprint holds. `GoldenSetTests` runs both files; the drift check reads `case.json`. |
| `case-19-ai-refused-by-allow-list` | AICodeReview | The policy lets only `anthropic` serve the AI review and asks for `azure-openai`: the provider is refused before any request is built, the run adds one Info `EIP-Config` note and no AI finding, and the gate (threshold `Info`, not advisory) passes. |
| `case-20-ai-unreadable-allow-list` | AICodeReview | The policy writes `allowedProviders` as one value instead of a list: the unreadable restriction skips the AI review before any request is built, the run adds one Info `EIP-Config` note that names the key and no AI finding, and the gate (threshold `Info`, not advisory) passes. |
| `case-21-import-mode-comment-is-clean` | ArchitectureBoundary | With `matchMode: imports`, a component that only mentions `src/server/db` in comments is clean. |
| `case-22-import-mode-aliased-import-caught` | ArchitectureBoundary | A namespace import aliased as `ordersDb` is caught at its line; the Major gate fails. |
| `case-23-import-mode-tsconfig-path-alias-caught` | ArchitectureBoundary | The tsconfig path alias `@db/*` resolves to `src/server/db`, so `@db/ordersRepository` is caught; `@ui/*` is not. |
| `case-24-import-mode-string-literal-is-clean` | ArchitectureBoundary | String literals, a template literal and a regular expression that mention `src/server/db` are not imports. |
| `case-25-import-mode-substring-fallback` | ArchitectureBoundary | A Ruby file has no import reader, so imports mode falls back to substring matching and reports the file without a line. |
| `case-26-import-mode-added-lines-only` | ArchitectureBoundary | A forbidden import that is not on an added line is not reported. |
| `case-27-custom-rule-replacement` | CustomRules | Two rules with a `replacement` give their findings an expected patch: `Custom-no-var` rewrites line 4 and keeps its indentation through capture groups, `Custom-no-debugger` removes line 7 with an empty replacement. `Custom-no-todo` has no replacement and no patch. `GoldenSetTests` also checks the patch in `findings.json` and `results.sarif`. |
| `case-28-function-below-limit-is-clean` | PrRisk | A function with cyclomatic complexity 7 is below the per-function limit of 15, so it has no finding although the PR totals are above their low PR-wide thresholds; the Minor gate passes. |
| `case-29-only-the-function-over-its-limit-is-flagged` | PrRisk | In one file, `shippingBand` (below the limit) gets no finding and `classifyOrder` (over the limit) gets one finding on each of four dimensions, anchored at its first line. |
| `case-30-excluded-path-is-not-analysed` | PrRisk | With no `paths` section the default `paths.exclude` list removes `src/generated/ordersClient.ts`; only the hand-written file with the same over-limit function gets findings. |
| `case-31-paths-exclude-keeps-the-secret-scan` | CustomRules, SecretScan | `paths.exclude: [src/legacy/**]` hides the folder from the custom rule, but the secret scan still finds the invented key in it; the Blocker gate fails. |
| `case-32-pattern-severity-overrides-the-section` | SecretScan | A pattern with its own `severity: Minor` under a section severity of `Blocker` reports the invented sandbox key at its line in the file at the pull request head as a Minor finding; the Blocker gate passes. |
| `case-33-stack-source-without-test` | TestExpectation | `testExpectation.stacks: [dotnet, python]` with no path prefixes: a changed C# service without a test file gives a Minor finding, which does not fail a Major gate. |
| `case-34-stack-test-included` | TestExpectation | A test under a `*.Tests` project satisfies the dotnet stack. |
| `case-35-index-ts-change-has-no-blast-radius` | PrRisk | `src/orders/index.ts` and `README.md` change while twenty-six other files import a different `index` module; blast radius matches by resolved module path, not by the word `index`, so there is no finding and the README is not analysed. |
| `case-36-index-ts-importers-resolve-by-path` | PrRisk | Twenty files import `../orders`, which resolves to the changed `src/orders/index.ts` by path (high confidence), so one Info `PrRisk-BlastRadius` finding is reported; a twenty-first file that imports `../billing` is not counted. |
| `case-37-docs-and-config-changes-have-no-blast-radius` | PrRisk | `README.md`, `docs/guide.md` and `config/app.json` change while twenty-five files import `app.json`; documentation and config-only files are skipped, so there is no finding. |
| `case-70-docs-only-change-has-no-cognitive-complexity` | PrRisk | Three design notes under `docs/design/` change and nothing else; their prose holds the words `if`, `do`, `for` and `while`, which the cognitive complexity diff proxy would score above its threshold of 30. Documentation files are left out of the proxy as they are left out of hotspot churn, so there is no `PrRisk-CognitiveComplexity` finding and the strict `Minor` gate passes. |
| `case-38-pr-hygiene-rules-fail` | PrHygiene | Every `prHygiene` rule is on: a title that does not follow the conventional style, a short description without the required heading and checkbox, and a work item reference only inside an HTML comment give five findings; the Minor gate fails. |
| `case-39-pr-hygiene-rules-pass` | PrHygiene | The same rules pass a conventional title, a description with the required heading and a ticked checkbox, and an `ACME-77` reference that a policy pattern accepts. |
| `case-40-call-view-typescript-checkout` | PrRisk, call view | A changed `checkout` function: the call view draws its calls into the parsed `pricing.ts` and `reservations.ts` modules and to its own helper, in source order; `forEach` and `console.log` are not declared in a parsed file and are not drawn (`expected_call_view.md`). |
| `case-41-call-view-csharp-changed-callee` | PrRisk, call view | A changed `PaymentGateway.Capture`: the view draws its caller in `OrderService` and its own two callees, three steps in all, and leaves out the other calls of `OrderService`. |
| `case-42-call-view-over-the-participant-cap` | PrRisk, call view | A changed Python function calls nine classes: ten lifelines are over the cap of eight, so there is no diagram and one `Report.CallView` cap limit. |
| `case-43-call-view-nothing-resolves` | PrRisk, call view | A changed function calls only `toFixed`, which no parsed file declares: no diagram and one `Report.CallView` skip limit. |
| `case-44-call-view-off-by-policy` | PrRisk, call view | The change of case 40 with `report.sequenceDiagram.enabled: false`: no call view and no limit. |
| `case-65-call-view-under-three-steps` | PrRisk, call view | The change of case 41 with only two steps (the caller's `Capture` call and its own `Authorise` call): a view needs at least three steps, so there is no call view and no limit (an empty `expected_call_view.md`). |
| `case-67-docstrings-coverage-passes` | PrHygiene, pre-merge checks | The docstring check (`prHygiene.docstrings`, `mode: error`) on a new TypeScript module: the exported function and the class method each have a `/** */` doc comment, so 2 of 2 changed functions (100%) meet the minimum of 80% and the Pre-merge checks row passes (`expected_pre_merge_checks.md`). The arrow function inside the module is not a named function, and the new test file is left out by the default `excludePaths`; no finding, and the Minor gate passes. |
| `case-68-docstrings-coverage-warning` | PrHygiene, pre-merge checks | The docstring check in `warning` mode on a new C# service: one of its two methods has a `///` doc comment, so the coverage of 50% is below 80%. One advisory `PrHygiene-DocstringCoverage` finding names the other method; the row is a warning and the Minor gate passes. |
| `case-69-docstrings-coverage-fails` | PrHygiene, pre-merge checks | The docstring check in `error` mode with `minCoverage: 50` on a new Python module: one decorated function has a docstring, one has none and one has only a `#` comment, so 1 of 3 (33%) is below 50%. The Info finding blocks at any severity, so the row fails and the Major gate fails. |
| `case-45-walkthrough-groups-files-by-area` | PrHygiene | The walkthrough of `report.md` (`expected_walkthrough.md`) has a row per module ordered by changed lines, a CI definition shown as config, a module whose only file is deleted, and one combined row for documentation and config; no PR hygiene rule is on, so there is no finding. |
| `case-46-walkthrough-over-the-row-cap` | PrHygiene | Twelve modules change: the walkthrough shows the ten with the most changed lines and counts the other two. |
| `case-47-walkthrough-off-by-policy` | PrHygiene | `report.walkthrough.enabled: false` leaves the walkthrough out (an empty `expected_walkthrough.md`). |
| `case-48-related-prs-ranked-by-shared-files` | PrHygiene, related pull requests | A synthetic base-branch history (`gitHistory`): the related pull requests (`expected_related_prs.md`) are ranked by shared files, then shared modules, then the most recent, and capped at five. A commit older than 90 days, a commit without a number, the pull request under review, a documentation-only pull request and one in another module are left out; a merge commit takes its title from its body, and hostile titles are cut and escaped, with their URLs, `www.` prefixes, e-mail addresses and issue references broken so they do not link. |
| `case-49-related-prs-off-by-policy` | PrHygiene, related pull requests | The history of case 48 with `report.relatedPullRequests.enabled: false`: no section (an empty `expected_related_prs.md`). |
| `case-66-related-prs-from-changed-lines` | PrHygiene, related pull requests | A change that edits four lines of a file, deletes another and edits the README, with a history that builds those lines: `git blame` at the merge base charges two lines to a merge commit (marked as most likely bringing in the changed code), one to a squash commit and one to a commit without a number; the deleted file and the README are not blamed, the blamed numbers are not repeated in the files list, and only numbers show. |
| `case-50-dismissal-takes-effect` | CustomRules, baseline decisions | The decisions file (`decisions`) dismisses the finding in one file, so it is suppressed; the dismissal of the finding in the other file has passed its `expires` date, so that finding stays active and the run adds one Info `EIP-Config` note; an accepted entry has no effect, and the Major gate fails. |
| `case-51-review-details-lists-files-and-reasons` | PrHygiene, review details | The "Review details" block of `report.md` (`expected_review_details.md`): the files reviewed after the default `paths.exclude`, sorted, with a hostile name normalised and an e-mail-shaped name redacted, and the files skipped with each reason (binary, too large, deleted, not a regular file, generated, vendored, excluded by policy), where a binary file under `node_modules` shows the policy reason first. |
| `case-52-review-details-off-by-policy` | PrHygiene, review details, pre-merge checks | `report.reviewDetails.enabled: false` leaves the block out (an empty `expected_review_details.md`); with no `prHygiene` rule on there is no Pre-merge checks block either (an empty `expected_pre_merge_checks.md`). |
| `case-53-agent-prompt-lists-active-findings` | SecretScan, CustomRules, agent prompt | The "Prompt for AI agents" block of `report.md` (`expected_agent_prompt.md`): the active findings grouped by file and line, a message with a run of three backticks, an instruction, a mention and a URL kept inside a four-backtick fence, a finding suppressed by an inline marker left out, and a SecretScan finding shown only as a possible secret at its file and line. |
| `case-54-agent-prompt-off-by-policy` | CustomRules, agent prompt | `report.agentPrompt.enabled: false` leaves the block out (an empty `expected_agent_prompt.md`). |
| `case-55-pre-merge-checks-mixed-results` | PrHygiene, pre-merge checks | The "Pre-merge checks" block of `report.md` (`expected_pre_merge_checks.md`) with three rules on: a hostile title that misses the title pattern fails the Minor gate (fail), a short description with severity Info is below the gate (warning), and a referenced work item passes. No pull request text appears in the block. |
| `case-56-pre-merge-checks-off-by-policy` | PrHygiene, pre-merge checks | The change and rules of case 55 with `report.preMergeChecks.enabled: false`: no block (an empty `expected_pre_merge_checks.md`), and the rule findings still fail the gate. |
| `case-57-out-of-scope-files-with-issue-areas` | PrHygiene, pre-merge checks | The scope check (`prHygiene.scope`, `mode: error`) with the areas `web`, `api` and `docs`: the description's Scope section declares `web`, and a recorded issue body (`linkedIssues`) declares `api` and `payments`. The files under `src/web` and `src/api` and `README.md` are in scope; `src/billing/invoice.ts` matches no declared area, so it is one `PrHygiene-OutOfScope` finding on that file, and `payments`, which is not an area of the policy, is one `PrHygiene-ScopeUnknownArea` finding. The Pre-merge checks row (`expected_pre_merge_checks.md`) fails and the Minor gate fails. |
| `case-61-security-surface-signals` | ActionPinning, security surface | A change that edits CODEOWNERS, adds a release workflow granting `contents: write` with an action named by a tag, and adds a network call under `src/auth` gives the security surface High with five signals, High ones first; a commented-out call does not count (`expected_security_surface.md`). |
| `case-62-security-surface-off-by-policy` | ActionPinning, security surface | The change of case 61 with `report.securitySurface.enabled: false` writes no security surface section (an empty `expected_security_surface.md`). |
| `case-63-change-type-bug-fix-with-severity` | PrRisk, change type | The change type line of `report.md` (`expected_change_type.md`): the title prefix `fix(totals):` and the label `bug` of a recorded issue agree on `Bug fix`, and its label `severity: high` gives the severity of the issue fixed; AI review is off, so the AI reading is not checked. |
| `case-64-change-type-off-by-policy` | PrRisk, change type | The change of case 63 with `report.changeType.enabled: false`: no line (an empty `expected_change_type.md`). |
| `case-71-change-type-and-related-issue-from-branch` | PrRisk, change type, related issues | A title with no type prefix on the branch `refactor/split-order-reader` gives `Refactor` from the branch name, and the description's `Part of #41`, which closes nothing, is the one related issue, a link named in the description (`expected_change_type.md` holds the change type line and the related issues section). |
| `case-72-related-issues-kept-apart-from-closing` | PrRisk, change type, related issues | The description closes #7 (a recorded issue labelled `bug`), names #3 with `Related to` and #5 in a list item, and has `See #9` only in a code block. The branch `fix/12-rounding` gives `Bug fix`, which the label agrees with, and the related issue #12. The related issues are #3, #5 and #12; #7 stays with the linked issue check and #9 is not read. |

## Case format

Each case is a folder under `Cases/` with two files, and an optional third.

**`case.json`**

| Field | Required | Meaning |
|-------|----------|---------|
| `description` | no | What the case shows (documentation only). |
| `skills` | no | Skills or plugins to run: `PrRisk`, `ArchitectureBoundary`, `SecretScan`, `CustomRules`, `TestExpectation`, `CrossRepoBoundary`, `WorkItemLinkage`, `PrHygiene`, `ReasoningStub`, `AICodeReview`. Empty means `PrRisk`. |
| `repoRoot` | no | Repository root (default `"."`). Ignored when `files` is set. |
| `changedFiles` | yes | Changed file paths. |
| `files` | no | Map of repository-relative path to file content; written to a temporary repository root (needed by checks that read files, such as ArchitectureBoundary). |
| `prTitle`, `prBody` | no | PR text (work-item linkage, PR hygiene, AI context). |
| `branch` | no | Head branch name (`GITHUB_HEAD_REF` in a run), which the change type and the related issues read. |
| `unifiedDiff` | no | Unified diff, as a string or an array of lines. |
| `policyYaml` | yes | Policy for the run, including `gate:` when `expectGatePass` is set. |
| `expectGatePass` | no | Expected gate result, evaluated with the policy's gate and advisory-only plugins. |
| `expectSuppressed` | no | Number of findings that suppressions (inline `eip-ignore` markers when enabled, and policy `suppressions`) must remove from the active list. Cases apply suppressions as the host does, and `expected_findings.json` lists only the active findings. |
| `pullRequestNumber`, `repository` | no | The number of the pull request under review, which the related pull requests leave out, and the `owner/name` slug that their links and the related issue links point to. |
| `gitHistory` | no | Base-branch commits, oldest first: `daysAgo` (before the fixed reference time of the engine), `subject`, optional `body`, `files`, `contents` (the text of some of those files, by path, so the case's diff can remove or change single lines; any other file is written as one line) and `merge` (the files change on a side branch merged with `--no-ff`). The engine builds them into a new git repository and lists the related pull requests with its tip as the base commit, which also stands for the merge base where the removed lines of the diff are blamed. |
| `decisions` | no | Content of the baseline decisions file (`docs/baseline-decisions.md`). The engine computes the fingerprints, writes the file outside the repository root and applies it as the host does, with the engine's fixed reference date for `expires`; its notes are Info `EIP-Config` findings and dismissed findings count towards `expectSuppressed`. |
| `linkedIssues` | no | Recorded issues that the pull request closes, each with the `reference` (`#12`) and the issue `body` as GitHub returned it. The engine keeps only the text under the body's `### Affected areas` heading, as the host does, so the scope check reads the same text as in a run, and an optional `labels` list of label names, which the change type reads. Each is open and is not a pull request. |
| `policySource` | no | The policy source the decisions file is read under: `base` (default) or `head`, which ignores the file with a note. |

**`expected_call_view.md`** (optional): the call view section of `report.md` that the case must produce, followed by its `Report.CallView` analysis limit lines, as the report lists them. An empty file means no call view and no limit. A case without the file does not check the call view. The bootstrap tool rewrites the file only when it exists.

**`expected_walkthrough.md`** (optional): the walkthrough section of `report.md`, markers included, that the case must produce; an empty file means no section. A case without the file does not check the walkthrough.

**`expected_related_prs.md`** (optional): the related pull requests section of `report.md` that the case must produce from its `gitHistory`, followed by its `Report.RelatedPullRequests` analysis limit lines; an empty file means neither. A case without the file does not check it.

**`expected_review_details.md`** (optional): the "Review details" block of `report.md` that the case must produce; an empty file means no block. The engine fixes the commits (`1111111…` and `2222222…`), the EIP version (`0.0.0-dev`) and the run id (`1001`); the rest comes from the case and its policy. A case without the file does not check it.

**`expected_pre_merge_checks.md`** (optional): the "Pre-merge checks" block of `report.md` that the case must produce; an empty file means no block. The PrHygiene plugin counts as run with `success` when the case names it in `skills`. A case without the file does not check it.

**`expected_change_type.md`** (optional): the change type line of `report.md`, followed by the related issues section when the case names one, that the case must produce from its title, description, branch, recorded issues and changed files, with AI review off; an empty file means no line. A case without the file does not check it.

**`expected_agent_prompt.md`** (optional): the "Prompt for AI agents" block of `report.md` that the case must produce from all its findings (suppressed ones included, which the block leaves out), with every text redacted with the policy's secret patterns; an empty file means no block. A case without the file does not check it.

**`expected_findings.json`**: an array of `{ "Id": "...", "File": "..." | null, "Line": n | null }`, each with an optional `"Fix": { "StartLine": n, "EndLine": n, "ReplacementText": "..." }` for the expected patch. Matching is one-to-one by `Id`; `File`, `Line` and `Fix` are checked when not null (a `Fix` must equal the finding's patch).

## Running

```bash
cd review-host
dotnet test src/ReviewHost.Tests/ReviewHost.Tests.csproj --filter GoldenSetTests
```

`GoldenSetTests` checks that every case matches exactly (no unexpected or missing findings, and the expected gate result), that every case names only known skills, and reports precision and recall.

Check or regenerate expectations with the bootstrap tool:

```bash
# Report any case whose actual findings differ from expected_findings.json (changes nothing)
dotnet run --project tools/BootstrapGolden -- --cases src/ReviewHost.Tests/Golden/Cases --check

# Overwrite expected_findings.json with the current output (review the diff before committing)
dotnet run --project tools/BootstrapGolden -- --cases src/ReviewHost.Tests/Golden/Cases
```

## Adding a case

1. Create `Cases/case-NN-short-name/` with a neutral name.
2. Write `case.json` with invented paths and content (keep to the `acme-orders-web` style).
3. Write `expected_findings.json` by hand from what the rule should report, then confirm with `--check`.
4. Run the tests.

## Using real PRs privately

The scripts in `review-host/scripts/` (`export-pr-to-golden.sh`, `export-10-closed-prs.sh` and the PowerShell versions) export real PRs with the GitHub CLI into the same case format. Use them only in a private copy, for calibrating thresholds on your own code. Do not commit exported cases to this repository.

## Precision and recall

- **Precision** = matched actual findings / total actual findings. High precision means few false positives.
- **Recall** = matched actual findings / total expected findings. High recall means few missed findings.
