# Verifying the EIP Review Host

This page lists what "working" means for each capability of the iCode Engineering Intelligence Platform (EIP) Review Host, and how to check it locally and in CI. It is organised by roadmap phase: **Deterministic foundation**, **Enterprise trust**, **Extensibility**, and **AI and analytics**.

Throughout, the "repository under review" is any company's GitHub repository that calls the EIP reusable workflow. Examples use the invented app `acme-orders-web` in the organisation `acme-co`.

---

## Process

1. Work on a feature branch in the EIP repo.
2. Run `dotnet build` and `dotnet test` from `review-host/` (warnings are errors).
3. Run the golden check: `dotnet run --project tools/BootstrapGolden -- --cases src/ReviewHost.Tests/Golden/Cases --check`.
4. Open a PR. The repository's own CI (`.github/workflows/ci.yml`) builds, tests and runs the golden check.
5. Optionally verify end to end on a repository under review (section "CI verification" below).

---

## Deterministic foundation

**Runtime and contracts**

- The host builds and runs with no plugins configured and still writes `findings.json` and `report.md`.
- `Finding`, `Severity` and `IReviewPlugin` are the plugin contract; the gate compares the worst active finding with `gate.failThreshold`. With `gate.advisoryOnly: true` the gate always passes.

**Diff and context**

- With `EIP_BASE_SHA` and `EIP_HEAD_SHA` set, `ReviewContext` carries `ChangedFiles` and `UnifiedDiff` for the PR.

**Plugin runtime**

- Plugins run in parallel. Each run is limited by `gate.pluginTimeoutSeconds` (default 30).
- If a plugin throws or times out, the host adds one `PluginFailure` finding (Major) and continues; artefacts are still written.

**Built-in deterministic plugins**

- **ArchitectureBoundary:** a file under `fromPrefix` that references `toPrefix` produces `ArchitectureBoundary-<from>-<to>` (Major).
- **Path prefixes:** `fromPrefix` (ArchitectureBoundary and cross-repo boundaries), `watchPathPrefixes` and `testPathPrefixes` (TestExpectation), `criticalPathPrefixes` and `warnIfDeletesUnderPaths` (PrRisk) match whole path segments, case-insensitively. `packages/web/src` matches `packages/web/src/a.ts` and `packages/web/src`, not `packages/web/src-legacy/a.ts`; trailing `/` and `\` separators are normalised.
- **SecretScan:** an added line matching a configured pattern produces `SecretScan-<pattern-id>` at that file and line.
- **TestExpectation:** a change under a watched path with no matching test file produces `TestExpectation-MissingTest` (Minor).
- **PrRisk:** dimension analysers (size, complexity, branching, data/API dependency, interface change, test impact, unknowns, blast radius and more) produce `PrRisk-*` findings and a weighted risk score.
- **PrRisk blast radius:** the importer scan skips `.git`, `.eip-repo`, `.eip-out`, `node_modules`, `bin` and `obj` directories and does not follow symlinked directories, so EIP's own checkout is never counted.

**GitHub Actions, comment and hardening**

- The reusable workflow checks out the merge ref, runs the host, copies the host output to the workspace root and uploads artefacts (both also when the gate fails) and upserts one sticky PR comment marked `<!-- REVIEW_HOST_REPORT -->`.
- Binaries and files over `EIP_MAX_FILE_BYTES` are skipped; job and step timeouts apply; actions are pinned by SHA; fork PRs get no comment.

- `report.md` and the PR comment escape untrusted text (finding messages, suggestions, file paths, rule ids, dimension summaries, risk signals): backticks, pipes, links, images, `<!--` and `</details>` render as literal text, `@` is written as `&#64;` so a finding cannot @-mention a user or team (bare URLs are left as they are), file links percent-encode each path segment, and `MarkdownTextTests` covers each token. `build-pr-comment.sh` escapes the PR risk score it prints, and `.github/scripts/tests/test-build-pr-comment.sh` covers it.
**Any repository can adopt EIP**

- A repository that adds the caller workflow and a policy file gets the run, the artefacts and the sticky comment without EIP-specific help (see `docs/add-eip-to-your-repo.md`).

---

## Enterprise trust

- **Reviewer routing:** with a CODEOWNERS file that matches changed paths, the host writes `routing.json`; the workflow uploads it; with `request-reviewers: true` (non-fork) reviewers are requested from it.
- **Policy overlay:** with a repository policy that omits a section (for example `secretScan`), the effective policy uses the EIP base section. `EIP_POLICY_OVERLAY=false` disables the merge.
- **SARIF:** `results.sarif` is SARIF 2.1.0 with EIP as the tool driver; the workflow uploads it to Code Scanning so findings show inline on the PR diff.
- **Suppressions:** `// eip-ignore:RULE_ID` on or above the line, or a policy `suppressions:` entry, marks the finding `isSuppressed: true` and keeps it out of the gate. An expired policy suppression no longer applies.
- **File-level marker:** `eip-ignore-file: RULE[, RULE...]` in a `//`, `#` or `/* */` comment in the first 10 lines of a changed file (`SuppressionEngine.FileMarkerWindowLines`) suppresses the listed rules for every finding in that file, with or without a line, so it covers `ArchitectureBoundary` and `TestExpectation`. `SecretScan` is not honoured in a file marker (one Info `EIP-Config` finding says so and points to policy suppressions, which come from the base commit), and the same finding counts entries dropped as invalid ids. Entries are validated with the custom rule id shape (`^[A-Za-z][A-Za-z0-9._-]{0,63}$`); an invalid entry, `*` included, is dropped and the others apply. The marker is honoured only when `inlineSuppressions.enabled` is true, is counted with the other `eip-ignore` markers when the switch is off (only markers inside the window count), has source `inline` and reason `Inline eip-ignore-file:<Rule>`, and is checked after a line marker and before policy suppressions. Tests: `SuppressionEngineTests` (`FileMarker_*`, `ParseFileMarkerRules_*`); golden case `case-16-file-level-suppression`.
- **SecretScan line numbers:** `SecretScan` reads added lines through `UnifiedDiffLines.ParseAddedLines` (`ReviewHost.Core`, shared with custom rules), which follows the hunk headers, so a finding's `line` is the line in the file at the pull request head for new and modified files, with CRLF diffs and `\ No newline at end of file` markers handled. A fingerprint includes the line, so a `SecretScan` fingerprint follows the file line: the same secret on a different line has a different fingerprint. The line equals the position among added lines for a new file, so those fingerprints are the same under both numberings. `AddedLines.UnparsedFiles` lists files whose diff the parser cannot follow (an added line outside a hunk, hunk counts that do not match, a truncated or combined diff); `SecretScan` reads those files whole through `SafeFileReader` and does not report a result twice. `DiffService.GetUnifiedDiff` runs `git -c core.quotepath=false diff --no-color --no-ext-diff --no-textconv --src-prefix=a/ --dst-prefix=b/`, so runner configuration cannot change the headers. Tests: `UnifiedDiffLinesTests`, `SecretScanSkillTests` (`SecretInAModifiedFile_*`, `SecretsInSeveralHunksAndFiles_*`, `SecretOnACrLfLine*`); golden case `case-17-secret-in-modified-file`.
- **Inline suppressions switch:** with `inlineSuppressions.enabled: false` in the effective policy, `eip-ignore` markers do not suppress, policy suppressions still apply, and one Info `EIP-Config` finding reports the number of ignored markers; a missing section or key means enabled, and a value that is not a boolean means disabled (with an `EIP-Config` warning that says `using false`).
- **Policy booleans:** every policy boolean (`gate.advisoryOnly`, `*.enabled`, `plugins.<Name>.enabled` and `advisoryOnly`, `businessContext.*`) is read by one parser, `PolicyLoader.ParseBool`, which accepts `true`/`false`, `yes`/`no`, `on`/`off` and `1`/`0` in any case with surrounding spaces ignored. An unrecognised value keeps the key's documented default (`true` for `gate.advisoryOnly`, `secretScan.enabled`, `prRisk.enabled` and `plugins.<Name>.enabled`; `inlineSuppressions.enabled` is the exception and becomes `false`) and produces one Info `EIP-Config` finding per key: `<key>: '<value>' is not a boolean; using <default>`, where the echoed key and value are cut to 40 characters with control, format (bidirectional, zero-width) and separator characters replaced by `?` and no surrogate pair split (`PolicyLoader.SanitiseForMessage`). `EIP_POLICY_OVERLAY` uses the same parser (`PolicyLoader.ParseOverlayEnabled`) and an unrecognised non-blank value produces the same finding (`PolicyLoader.GetOverlayWarning`); a key with no value or an unset variable produces none, and `ConfigFindings.FromWarnings` turns the warnings into the findings. Tests: `PolicyBooleanParsingTests`.
- **Fingerprints:** the same rule on the same file and line in two runs gives the same fingerprint (v1, `Fingerprint`).
- **Fingerprint v2, status and baseline (schema 1.4):** each finding in `findings.json` also has `fingerprintV2` and `status` (`new` or `existing`), and `results.sarif` carries `partialFingerprints["eip/v2"]` beside `eip/v1`. v2 is `SHA256("v2:" + rule + ":" + file + ":" + SHA256(normalised text) + ":" + occurrence)` truncated to 32 hex characters (`FingerprintHelper.PopulateFingerprintsV2`). It has no line number, so a finding keeps its v2 fingerprint when lines shift. The normalised text is the finding message with numbers, hashes and GUIDs replaced by `X`, whitespace collapsed and at most 200 characters; it is never a source snippet and is hashed before it is combined, so a secret value cannot enter the input. The occurrence is the zero-based position among findings with the same rule, file and normalised text, ordered by line, so identical findings in one file stay distinct. The host writes `baseline.json` (`schemaVersion`, `kind: "eip-baseline"`, `repository`, `headSha`, `branch`, `timestamp`, sorted `fingerprints` of the active findings). `EIP_BASELINE_PATH` names a previous `baseline.json` or `findings.json`: a finding whose v2 fingerprint is in it is `existing`, any other is `new`, and every finding is `new` without a baseline. A baseline that cannot be read adds one Info `EIP-Config` finding and every finding is `new`. `run-summary.json` has `Baseline` (`Provided`, `NewFindings`, `ExistingFindings`, `ResolvedCount`, `ResolvedFingerprints` capped at 100, sorted); resolved findings are baseline fingerprints with no active finding in the run. `Baseline` is the schema 1.3 addition to `run-summary.json` and is null when a run did not compare. `gate.newFindingsOnly: true` removes `existing` findings from the gate; suppression, AI, `EIP-Config` and advisory-only exclusions still apply, `gate.advisoryOnly` still decides whether the gate can fail, and a finding without a status counts as new. Tests: `FingerprintV2Tests`, `BaselineTests` (round trip, status, resolved and its cap, `findings.json` as a baseline, `fingerprintV2` and `status` in `findings.json`, SARIF `eip/v2`), `GateLogicTests.NewFindingsOnly_*`, `PolicyLoaderTests.LoadGate_ReadsNewFindingsOnly_DefaultingToFalse`, `GoldenSetTests.LineShiftCase_KeepsTheV2FingerprintWhileTheLineAndV1Move`; golden case `case-18-line-shift-fingerprint` (`case.json` and `case.shifted.json`: the line moves from 42 to 45, v1 changes, v2 holds); the self-test checks `fingerprintV2`, `status` and `Baseline.Provided` end to end. Producing and publishing the baseline from the default branch in the reusable workflow is planned, not delivered.
- **Metadata:** `findings.json` has `schemaVersion: "1.4"`, `pluginOutcomes`, `executionDurationMs`, `baseSha`, `headSha`, `branch` and `changedFileCount`.
- **Policy validation:** the host checks the effective (merged) policy once against one declarative table of sections and keys (`PolicySchema`) and reports each unknown section (`Policy: unknown section '<name>'; ignored`), unknown key (`<path>: unknown key; ignored`) and wrong type (`<path>: expected a map, found a list; using the default`, `<path>: '<value>' is not a whole number; using the default`) as one Info `EIP-Config` finding through `ConfigFindings.FromWarnings`. The check lists at most 20 problems (`PolicyValidator.MaxWarnings`) and then one `Policy: N more problems not listed` finding. A map or list on a boolean key is reported once, by the validator (`<path>: expected a boolean, found a map; using the default`), not also as boolean text. Whole-number keys are the `gate` timeout and the `prRisk.warnIf*` thresholds; number keys are `prRisk.weights.*`, `ai.costBudgetPerRun`, `ai.minConfidence` and the two `ai.costPerMillion*Tokens` rates. The validator and the loaders read numbers with the same rule (`NumberStyles.Float`, invariant culture: an optional sign, a decimal point and an exponent; no thousands separators, currency symbols or parentheses), so text the validator rejects is text the loader ignores. Echoed names and values pass through `PolicyLoader.SanitiseForMessage`. A policy that is not a YAML map produces one `Policy: could not be read` finding and the validator never throws. Unknown sections of the repository policy stay in the merged policy so they are reported. The loaders read policies exactly as before, and the findings never gate. Tests: `PolicyValidatorTests`.
- **Policy schema file:** `review-host/policy/policy.schema.json` (JSON Schema draft 2020-12) lists the same sections and keys with closed objects, for editor completion and checks (see `docs/wiki/Policy-cookbook.md`). `PolicySchemaFileTests` fail when a key is in the table and not the file, or the other way round, or when a type differs.
- **Finding source and gate influence:** each finding in `findings.json` (schema 1.3) has `sourcePlugin` (string, or `null` for host and configuration findings) and `advisoryOnly` (boolean). `advisoryOnly` is `!GateLogic.IsGating(finding, advisoryOnlyPlugins)`, the same method `GateLogic.Passes` uses, so it is `true` for AI plugin findings, `EIP-Config` findings and findings from plugins in the policy's advisory-only set. `results.sarif` results carry `properties.sourcePlugin` when it is set. The change is additive. Tests: `ArtifactWriterTests.FindingsJson_CarriesSourcePluginAndAdvisoryOnly_MatchingTheGate`, `GateLogicTests.IsGating_*` and `Passes_AgreesWithIsGating`, `SarifWriterTests.Write_SourcePlugin_IsAResultProperty_WhenPresent`; the self-test asserts schema 1.3 and the two fields end to end. The golden expected files list only `Id`, `File` and `Line`, so they are unchanged.
- **Run stamp:** `findings.json` (schema 1.3) and `run-summary.json` (schema 1.3) carry `policy` (`sha256` of the effective (merged) policy file bytes, lower-case hex, which matches no checked-in file when the base and repository policies are merged; `repoSha256`, the same hash of the repository policy file as read (the base-branch or head copy named by `source`), which can be matched to a checked-in file; `source` from `EIP_POLICY_SOURCE`: `base`, `head` or `head-fallback`) and `eip` (`version`, the host assembly informational version; `commit`, from `EIP_COMMIT`, else `EIP_REF`). `findings.json` uses lower-case property names and `run-summary.json` uses `Policy.Sha256`, `Policy.RepoSha256`, `Policy.Source`, `Eip.Version` and `Eip.Commit`. A value that is not available is `null`. The change is additive: existing properties are unchanged. The workflow sets the three variables in the "Run Review Host" step. Tests: `RunStampTests`; the self-test checks the stamp end to end.
- **Workflow outputs:** the reusable workflow's `gate-passed` (`true` or `false`), `risk-tier` (`Low`, `Medium` or `High`) and `active-findings` (a number) come from `run-summary.json` with `jq`, also when the gate fails the job. They are empty when no `run-summary.json` exists (bootstrap path). The self-test asserts all three against the uploaded artefact.
- **Safe file reads:** `SafeFileReader` (`ReviewHost.Core`) reads changed files from the pull request checkout for custom rules, the inline `eip-ignore` scans, `SecretScan`, `ArchitectureBoundary`, `CrossRepoBoundary`, AST metrics, the blast-radius importer scan and CODEOWNERS. A path must stay inside the repository root, no component may be a symbolic link or reparse point, and the file must be a regular file of at most 2 MB; the reader keeps at most 2,001 characters of a line (2,000 plus one, so a caller can tell that a line is longer than 2,000) and lines split on `\n`. Anything else is skipped without a sound. A run shares one `SafeReadSkips` (`ReviewContext.ReadSkips`) between `SecretScan`, `ArchitectureBoundary`, AST metrics, custom rules and the `eip-ignore` scan, and the host reports one combined Info `EIP-Config` note, `Safe file reads: N changed file(s) were not read (symbolic link or under one: A; larger than 2 MB: B)`, counting each file once per path; no check adds a note of its own. `CrossRepoBoundary`, the blast-radius importer scan (which reads unchanged files) and CODEOWNERS skip unsafe files without a count. `SecretScan` reads the unified diff, which the size and link checks do not affect; only its fallback, which reads whole changed files when no diff exists, does not read files over 2 MB or symbolic links, so a secret in one of them is not reported on that path. Custom rules on the backtracking regex engine check their time budget on every line, the linear-time engine every 256 lines. Tests: `SafeFileReaderTests`, plus symlink, oversize and budget cases in `SuppressionEngineTests`, `CustomRulesSkillTests` and `SecretScanSkillTests`.
- **Repository policy reads:** a repository policy path inside the pull request checkout is part of the pull request, and `RepositoryPolicyGuard` (`ReviewHost.Core`) applies the `SafeFileReader` checks to it before the host reads or hashes it: no symbolic link or reparse point in the path, a regular file, and at most 256 KB. The guard applies for the policy sources `head` and `head-fallback` and for an unset or unrecognised `EIP_POLICY_SOURCE`; only the source `base` is exempt, because that policy is written under `runner.temp`, outside the checkout. A path outside the checkout and the EIP base policy that ships with EIP are not checked. A file that fails is treated as no repository policy (`RepoSha256` is null) with one Info `EIP-Config` note that names the reason; the host never crashes. The workflow passes its `advisory-only` input as `EIP_ADVISORY_ONLY`. An advisory run (`true`) uses the EIP base policy. A gating run (any other value, including unset) does not fall back: the host writes every artefact, records `gate-passed` as false in `run-summary.json`, prints a console error and exits 1. The host makes this decision itself, not through a finding, because `EIP-Config` findings never gate and a policy suppression could hide a new rule. Tests: `RepositoryPolicyGuardTests`.
- **Tests:** `dotnet test` passes, including the synthetic golden set.

---

## Extensibility

- **Skills:** each deterministic plugin delegates to an `IReviewSkill` that can be tested on its own.
- **Plugin enablement:** `plugins.<Name>.enabled: false` removes a plugin from the run; a missing entry means enabled.
- **Advisory-only plugins:** findings from a plugin with `plugins.<Name>.advisoryOnly: true` appear in every artefact but are excluded from the gate.
- **AI never gates:** findings from AI plugins (`AICodeReview`, `ReasoningStub`) never affect the gate, whatever the policy says. `plugins.<Name>.advisoryOnly: false` is ignored for them and reported as a configuration warning.
- **Configuration findings never gate:** findings with rule `EIP-Config` describe EIP's setup, not the code under review, so they are excluded from the gate even with `gate.failThreshold: info`.
- **Cross-repo boundaries:** with `crossRepo.enabled: true`, a changed file under `fromPrefix` that references `toPrefix` produces `CrossRepo-BoundaryViolation`. The section reads `enabled` and `forbiddenCrossings` only. A `crossRepo.repositories` key is not in `PolicySchema`; the validator reports it as one Info `EIP-Config` finding (`crossRepo.repositories: has no effect; no check reads it. Remove it; use forbiddenCrossings to declare boundaries.`), the loader ignores it, and the crossings still apply (`PolicySchema.NoEffectKeys`, the only such key). Tests: `PolicyValidatorTests.CrossRepoRepositories_*`, `PolicyLoaderTests.LoadCrossRepo_RepositoriesKey_IsIgnoredAndCrossingsStillLoad`.
- **Custom rules:** a `customRules.rules` entry (`id`, `pattern`, `include`, `exclude`, `severity`, `message`, `suggestion`, `addedLinesOnly`) produces `Custom-<id>` findings from the `CustomRules` plugin (default severity Minor, message `Custom rule '<id>' matched.`, category `CustomRule`, `SourcePlugin: CustomRules`).
  - **Scope and lines:** with `addedLinesOnly: true` (default) only the added lines of the diff are matched, at their line number in the new file across hunks; deleted lines and deleted files give nothing, and an added line that begins `++` is still matched. With `false`, every line of each changed file is matched. Globs match the whole repository-relative path case-insensitively (`*` within a segment, `**` across segments; `**/*.ts` matches `a.ts`); a file is in scope when it matches `include` (or `include` is empty) and no `exclude`.
  - **Validation (Info `EIP-Config`, never gates, rule skipped, other rules still run):** an id that is missing, not `^[A-Za-z][A-Za-z0-9._-]{0,63}$` or repeated (case-insensitive); a pattern that is missing, over 500 characters or not a valid regular expression (`pattern is not a valid regular expression (<reason>); rule skipped`); more than 20 globs in a list or a glob over 200 characters. An unknown `severity` uses Minor and a non-boolean `addedLinesOnly` uses true, each with a finding. Rules from the 51st are ignored with one finding. The section replaces the whole base section in the overlay.
  - **Safety:** every pattern is compiled culture-invariant with a 250 ms match timeout. A timeout produces one Info `EIP-Config` finding for that rule and skips the rule for the rest of the run; the host never crashes. Caps: 20 findings per rule and file, 20 000 lines per file, 2,000 characters per line, 500 findings per run, with one `EIP-Config` note for each cap that is hit.
  - **Time budgets:** each rule has 5 s in total per run and all rules have 30 s, checked before each rule and file and every 256 lines. A rule over budget is skipped for the rest of the run with one Info `EIP-Config` finding; an exhausted run budget skips the remaining rules with one finding. With `EIP_POLICY_SOURCE` of `head` or `head-fallback` the budgets are 1 s per rule and 10 s in total, and one Info `EIP-Config` note says so. A pattern that the non-backtracking engine supports is compiled with `RegexOptions.NonBacktracking`; lookarounds, backreferences and atomic groups use the backtracking engine.
  - **File reads:** whole-file mode reads only regular files of at most 2 MB inside the repository, rejects a path with a symbolic link or reparse point in any component (counted in the combined `Safe file reads` note), reads through a bounded reader that keeps at most 2,001 characters of a line and matches the first 2,000, and numbers lines by `\n` as git does. The diff-based path reads no files. Message and suggestion lose control, bidirectional and zero-width characters.
  - **Globs:** custom rules and policy suppressions share one dialect (`CustomRuleGlob`): `**/` matches zero or more directories, `?` is one character, a leading `./` is ignored. For suppressions this widens `a/**/b` to match `a/b` and makes `?` a wildcard instead of a literal.
  - **Pipeline:** findings pass through `PluginRunner`, inline `eip-ignore:Custom-<id>` markers (only with `inlineSuppressions.enabled`), policy suppressions, fingerprints, the gate (`plugins.CustomRules.advisoryOnly` applies) and `results.sarif` (`ruleId` `Custom-<id>`, the line, and the suggestion) as for the other plugins; the message and suggestion are escaped once, at the `report.md` and PR comment sink.
  - **Tests:** `CustomRulesLoaderTests` (parsing, defaults, validation, limits, globs, overlay, validator), `CustomRulesSkillTests` (line numbers, scope, bad regex, timeout, caps, path containment) and `CustomRulesPipelineTests` (runner, suppression, fingerprint, gate, SARIF). Golden cases `case-12-custom-rule-hit`, `case-13-custom-rule-path-scoped-miss`, `case-14-custom-rule-suppressed` and `case-15-custom-rule-bad-regex` run in `GoldenSetTests` and the golden drift check; a case may set `expectSuppressed`, and the golden engine applies suppressions as the host does. `PolicySchemaFileTests` keeps `policy.schema.json` in step with the `customRules` entry in `PolicySchema`.
- **Business context and incident hooks:** `businessContext` and `incidentFeedback` load from policy; with `workItemRequireRef: true` and no reference such as `#123` or `AB#456` in the PR title or body, `WorkItemLinkage-NoRef` (Info) is reported.

---

## AI and analytics

- **AI code review:** with `AZURE_AI_ENDPOINT` and `AZURE_AI_KEY` set and `ai.enabled: true`, the redacted diff is sent to the model and structured findings return with `SourcePlugin: "AICodeReview"`, advisory only. Without credentials the plugin returns no findings and makes no external calls.
- **Secret redaction:** policy secret patterns and common PII are replaced with `[REDACTED:<pattern-id>]` before any AI call. The diff, the pull request title, the pull request body and linked work-item text (titles, types, states, comment authors and comment text) all pass through `SecretRedactionService`, and redaction runs before any text is truncated, so a cut never leaves part of a secret. `SecretRedactionService.RedactCounted` returns the number of replacements. Tests: `AiAuditTests.Review_RedactsASecretInThePrBody_BeforeTheModelSeesIt`, `Review_RedactsASecretInTheTitleAndInWorkItemText_CountedBySource`, `Review_RedactsBeforeTruncating_SoACutNeverLeavesPartOfASecret`, `SecretRedactionServiceTests`.
- **Cost control:** `ai.maxTokens` and `ai.costBudgetPerRun` are respected; truncation is noted in the audit block (`Ai.Truncated`). The budget check uses `ai.costPerMillionInputTokens`, or a planning rate of 2.50 per million input tokens when the policy sets none; that planning rate is never reported as a cost. A diff shorter than the 500-character truncation floor is sent whole. Tests: `AiAuditTests.Review_TruncatesTheDiffToTheBudget_AndSaysSo`, `Review_ADiffShorterThanTheTruncationFloor_DoesNotThrow`, `Review_PolicyInputRateDrivesTheBudget`.
- **AI audit block:** `run-summary.json` (schema 1.2) has an `Ai` object on every run, additive to schema 1.1. Properties use the file's PascalCase names: `Enabled`, `Status` (`disabled`, `skipped`, `completed`, `failed`), `Provider` (a short label such as `azure-openai`), `Model` (the model or deployment name), `PromptVersion` (the `AICodeReviewPlugin.PromptVersion` constant), `PromptSha256` (SHA-256, lower-case hex, of the effective system prompt and the user-message templates; not of PR content, so a repository prompt override changes it), `InputTokens`, `OutputTokens` (from the response usage; null when no response arrived), `EstimatedCost`, `Currency`, `Truncated`, `Redactions` (`Diff`, `PrTitle`, `PrBody`, `WorkItems`, counted before truncation), `FindingsReturned`, `FindingsKept`, `MinConfidence` and `FindingsBelowMinConfidence`. When `ai.enabled` is false the block is `{ "Enabled": false, "Status": "disabled" }` and every other property is null. When the policy enables AI but no call is made (no credentials, no diff, plugin off) `Status` is `skipped`; a call that throws, or a plugin that times out, is `failed`. The block never holds the endpoint, the key, a prompt, PR content or an exception message; the console logs only the model name and, for a failed call, the exception type. The model client is behind `IAiChatClient`, which returns the reply text and a provider-neutral `AiUsage` (`InputTokens`, `OutputTokens`) and names its `Provider`; redaction, truncation and `ai.minConfidence` run in the host and the plugin, never in a client. The plugin records an `AiCallRecord` on `ReviewContext.AiAudit`; the host builds the block with `AiAuditBuilder.Build`. Tests: `AiAuditTests` (stub client, no network), `AiAuditBuilderTests`, `RunSummaryWriterTests`, `RunStampTests`.
- **Confidence threshold:** `ai.minConfidence` (0 to 1, default 0) is applied by the host, not the plugin (`AiAuditBuilder.DropBelowMinConfidence`). It drops AI findings (`SourcePlugin` is an AI plugin, rule is not `PluginFailure`) whose `Confidence` is below the value; a finding with no confidence counts as 0; a finding at exactly the value is kept; deterministic and `EIP-Config` findings are never dropped. The audit counts them in `FindingsReturned`, `FindingsKept` and `FindingsBelowMinConfidence`. A value outside 0 to 1 is limited to that range with one `EIP-Config` note (`PolicyLoader.GetAIConfigWarnings`). Tests: `AiAuditBuilderTests.DropBelowMinConfidence_*`, `AiAuditTests.EndToEnd_StubReview_MinConfidenceAndAuditBlock`, `PolicyLoaderAIConfigTests`.
- **Cost rates in policy:** `ai.costPerMillionInputTokens` and `ai.costPerMillionOutputTokens` (numbers, no default) and `ai.costCurrency` (default `USD`). `EstimatedCost` is `(input * inputRate + output * outputRate) / 1,000,000`, rounded to six decimal places, and is null when either rate is missing (with one `EIP-Config` note when only one is set), when a rate is negative (ignored, with a note), or when the response reported no usage; `Currency` is null when the cost is null. Tests: `AiAuditBuilderTests.EstimatedCost_*`, `EstimateCost_RoundsToSixDecimalPlaces`, `PolicyLoaderAIConfigTests`.
- **Policy schema:** `PolicySchema` and `review-host/policy/policy.schema.json` list `ai.minConfidence`, `ai.costPerMillionInputTokens`, `ai.costPerMillionOutputTokens` and `ai.costCurrency`; `PolicySchemaFileTests` keeps the two in step. Number keys include `ai.minConfidence` and the two rates.
- **Persistence:** with `persistence.enabled: true` and `AZURE_STORAGE_CONNECTION_STRING` set, artefacts upload to `{repo}/{year-month}/{run-id}/`; with persistence enabled and no connection string, the upload is skipped with a configuration warning; with persistence off (or no `persistence` section) the connection string is ignored and nothing uploads. `ShouldPersist` covers the four combinations in `PolicyLoaderAIConfigTests`.
- **Run summary and trends:** `run-summary.json` (schema 1.3) includes counts by severity and rule, gate result, duration, the run stamp, the `Ai` audit block and a `Trend` block (`RiskTier`, `RiskScore`, `TopRecurringRules`, `TopFilesByFindings`). `.github/scripts/build-trend-report.sh` turns it into `trend-report.md`.
- **Work-item context:** with `businessContext.fetchFullContext: true`, Azure DevOps organisation and project set (policy or `EIP_AZURE_DEVOPS_ORG` / `EIP_AZURE_DEVOPS_PROJECT`) and a credential (`EIP_AZURE_DEVOPS_PAT` or `az login`), the host loads the linked work items into `ReviewContext.LinkedWorkItemSummary`.

**Missing optional settings never fail the run.** They are printed under "EIP configuration warnings" and emitted as Info findings (rule `EIP-Config`). Exit code 1 only happens when the gate fails.

---

## Local verification

### 1. Host on its own

```bash
cd review-host/src/ReviewHost
dotnet build
dotnet run
```

Check that the exit code is 0 and that `.eip/out` (or `EIP_OUTPUT`) contains `findings.json` (schema 1.3), `report.md` and `results.sarif` (version 2.1.0).

### 2. Host against a repository under review

```bash
export GITHUB_WORKSPACE=/path/to/acme-orders-web
export EIP_POLICY_PATH=.github/eip/policy.yml
export EIP_OUTPUT=./.eip/out-acme
cd review-host/src/ReviewHost
dotnet run
```

The policy is loaded from `{GITHUB_WORKSPACE}/{EIP_POLICY_PATH}`, overlaid on the EIP base policy.

---

## CI verification (end to end)

1. In the repository under review, add the caller workflow from `docs/workflow-template.yml`, with `uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<ref>` and the same `<ref>` in `eip-ref`.
2. Open or update a PR. In the run, check that "Build Review Host" and "Run Review Host" succeed, and use "Log EIP ref and commit" to see which EIP commit ran.
3. Fetch the sticky comment without a browser:

   ```bash
   gh api repos/acme-co/acme-orders-web/issues/<PR_NUMBER>/comments \
     --jq '.[] | select(.body | contains("REVIEW_HOST_REPORT")) | .body'
   ```

4. Download the artefacts (`gh run download <RUN_ID>`) and confirm `findings.json`, `report.md`, `results.sarif` and `run-summary.json` are present.

The EIP repository runs this end to end on its own PRs: `.github/workflows/eip-self-test.yml` calls the reusable workflow with `eip-ref` set to the PR head and the fixture policy `.github/eip-self-test/policy.yml`, then checks that the findings and run-summary artefacts exist and parse, carry the policy and EIP stamp, and agree with the workflow outputs.

**Branch, tag or SHA:** a branch ref picks up new EIP commits on the next run; a pinned tag or SHA needs the caller to update it. Prefer a tag or SHA in production.

### Cross-organisation token

When the repository under review is in a different GitHub organisation from the EIP repo, the default `GITHUB_TOKEN` cannot read the EIP repo and "Checkout EIP" fails with "repository not found". Pass a read token:

1. Create a fine-grained personal access token (or a GitHub App token) restricted to `IcodeNet/icode-engineering-intelligence-platform` with **Contents: Read-only**.
2. In the repository under review: **Settings → Secrets and variables → Actions → New repository secret**, named `EIP_REPO_READ_TOKEN`.
3. In the caller workflow, pass it under `secrets:` (not `with:`): `eip-repo-token: ${{ secrets.EIP_REPO_READ_TOKEN }}`.

---

## Future capabilities

Candidates for later phases are described in [docs/roadmap.md](../docs/roadmap.md). Each one should add its own section to this page when it is implemented.
