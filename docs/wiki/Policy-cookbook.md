# Policy cookbook

Working policy sections to copy into `.github/eip/policy.yml`. Each snippet is complete and uses keys the Review Host reads.

[Wiki home](Home.md)

## How the overlay works

The effective policy is the EIP base policy ([review-host/policy/policy.yml](../../review-host/policy/policy.yml)) plus your repository policy. The merge works per top-level section:

- **A section in your file replaces the whole base section.** Keys are not merged. A key you leave out takes the default of the code that reads the section, not the value in the base policy.
- A section you leave out uses the base section.
- The sections are `gate`, `architecture`, `paths`, `secretScan`, `customRules`, `actionPinning`, `testExpectation`, `changedLineCoverage`, `dependencyReview`, `aiInventory`, `portability`, `prRisk`, `suppressions`, `inlineSuppressions`, `ingest`, `plugins`, `ai`, `persistence`, `crossRepo`, `businessContext`, `prHygiene`, `incidentFeedback`, `review`, `report`, `dashboard` and `templates`.
- `EIP_POLICY_OVERLAY=false` (or `no`, `off`, `0`) makes the host read only your file. See [Booleans](#booleans).
- With an organisation policy (`org-policy-repo`) the merge is different: the layers are the base, the organisation policy and your file, maps merge key by key, and lists and scalars are replaced. Keys the organisation locks cannot be set in your file. See [Organisation policy](Organisation-policy.md).

Defaults that matter when you write a section:

| Section | Key you must set | Default when the section is present and the key is absent |
|---------|------------------|-----------------------------------------------------------|
| `paths` | `exclude` | The built-in list of [excluded paths](#exclude-paths) |
| `secretScan` | `patterns` | No patterns, so nothing is scanned |
| `customRules` | `rules` | No rules, so nothing is checked (`enabled` defaults to on) |
| `testExpectation` | `enabled` | Off |
| `portability` | `platforms` | Off: the check needs two or more platforms; see [Tests that depend on one operating system](#tests-that-depend-on-one-operating-system) |
| `ai` | `enabled` | Off |
| `persistence` | `enabled` | Off |
| `crossRepo` | `enabled` | Off |
| `businessContext` | `enabled` | Off |
| `incidentFeedback` | `enabled` | Off |
| `review` | `suggestions.enabled` | Off |
| `report` | `annotations.minSeverity` | `Minor`: Code Scanning receives [Minor and above](#code-scanning-annotations) |
| `report` | `sequenceDiagram.enabled` | On: `report.md` carries the [call view of changed code](#call-view-of-changed-code) |
| `report` | `reviewEffort.enabled` | On: the run writes the [review effort](#review-effort) estimate |
| `report` | `walkthrough.enabled` | On: `report.md` and the comment carry the [walkthrough](#walkthrough) table |
| `report` | `relatedPullRequests.enabled` | On: `report.md` and the comment list [related pull requests](#related-pull-requests) |
| `report` | `preMergeChecks.enabled` | On: `report.md` and the comment carry the [pre-merge checks](#pre-merge-checks) table when a `prHygiene` rule is on |
| `report` | `checkRuns.enabled` | Off: `run-summary.json` records `PreMergeChecks.CheckRunsEnabled: false`, and the opt-in `eip-check-runs.yml` makes no check run; see [pre-merge checks](#pre-merge-checks) |
| `report` | `mergeRisk.enabled` | On: `report.md` and the comment carry the [merge risk](#merge-risk) line, and the workflow outputs `merge-risk` and `merge-risk-sha` are set |
| `report` | `securitySurface.enabled` | On: `report.md` and the comment carry the folded [security surface](#security-surface) rating with the [callers and operators](#callers-and-operators) line under it, and `run-summary.json` has `SecuritySurface` |
| `report` | `reviewDetails.enabled` | On: `report.md` and the comment end with the [review details](#review-details) block |
| `report` | `changeType.enabled` | On: `report.md` and the comment carry the [change type](#change-type) line and the [related issues](#related-issues) list |
| `report` | `agentPrompt.enabled` | On: `report.md` and the comment carry the [prompt for AI agents](#prompt-for-ai-agents) block |
| `report` | `sinceLastReview.enabled` | On: `report.md` and the comment carry the [since last review](#since-last-review) block on pull request runs |
| `dashboard` | `details` | On: `dashboard-record.json` lists every finding; see [Dashboard record](../dashboard-record.md) |
| `businessContext` | `workItemRequireRef`, `fetchFullContext` | Off (both are opt-in) |
| `templates` | `issueForms.enabled` | Off: `ReviewHost --render-templates` writes only the pull request template; see [Templates](#templates) |
| `prHygiene` | `title.enabled`, `description.enabled`, `linkedWorkItem.enabled` | Off: each rule is [opt-in](#pr-hygiene) |
| `gate` | `advisoryOnly` | `true` (advisory) |
| `gate` | `newFindingsOnly` | `false` |

The run log lists which sections come from your repository and which from the base.

## Booleans

One parser reads every policy boolean, and the `EIP_POLICY_OVERLAY` environment variable.

- **Accepted spellings:** `true`/`false`, `yes`/`no`, `on`/`off` and `1`/`0`, in any case, with surrounding spaces ignored. `enabled: 0` therefore disables `secretScan` and `prRisk`, and `enabled: 1` enables a section.
- **An unrecognised value** (for example `fasle` or `maybe`) takes the fallback for its key group and produces one Info `EIP-Config` finding: `<key>: '<value>' is not a boolean; using <fallback>`. The finding never gates.

| Key group | Unrecognised value means |
|-----------|--------------------------|
| `gate.advisoryOnly`, `dashboard.details`, `secretScan.enabled`, `customRules.enabled`, `customRules.rules[].addedLinesOnly`, `prRisk.enabled`, `prRisk.dimensions.analyzers.<n>.enabled`, `plugins.<n>.enabled`, `businessContext.workItemLinkCheckEnabled` | `true` |
| `testExpectation`, `ai`, `persistence`, `crossRepo`, `incidentFeedback` and `businessContext` `enabled`; `businessContext.workItemRequireRef` and `fetchFullContext`; `prHygiene.title.enabled`, `prHygiene.description.enabled` and `prHygiene.linkedWorkItem.enabled`; `plugins.<n>.advisoryOnly` | `false` |
| `inlineSuppressions.enabled` | `false`: inline markers are ignored |
| `EIP_POLICY_OVERLAY` | `true`: the overlay stays on, and the same Info `EIP-Config` finding names the variable |

A missing key, a key with no value (`enabled:`), and an unset or blank `EIP_POLICY_OVERLAY` take the documented default and produce no finding. The documented default for `inlineSuppressions.enabled` is `true`. The finding echoes at most 40 characters of the value, with control characters, newlines, bidirectional and zero-width characters and line separators shown as `?`, because the policy can come from a pull request.

## Validation and editor completion

The host checks the merged policy once per run against the list of sections and keys it reads. Each problem becomes one Info `EIP-Config` finding, never a failure, and the loaders read the policy as before:

- `Policy: unknown section 'secretScann'; ignored`
- `secretScan.enabeld: unknown key; ignored`
- `gate: expected a map, found a list; using the default`
- `prRisk.warnIfRiskScoreOver: 'high' is not a whole number; using the default`

Boolean text that is not a boolean is reported as described under [Booleans](#booleans). Echoed names and values are cut to 40 characters and stripped of control characters.

[review-host/policy/policy.schema.json](../../review-host/policy/policy.schema.json) is a JSON Schema (draft 2020-12) of the same sections and keys. With the YAML extension for VS Code (`redhat.vscode-yaml`), add a modeline as the first line of `.github/eip/policy.yml` for completion, hover text and underlining of unknown keys:

```yaml
# yaml-language-server: $schema=https://raw.githubusercontent.com/IcodeNet/icode-engineering-intelligence-platform/master/review-host/policy/policy.schema.json
```

`ReviewHost --init-policy` writes a starter policy that begins with this line (see the [quickstart](../quickstart.md#3-add-a-minimal-policy-one-minute)). Pin the URL to a release tag or commit SHA to match the `eip-ref` you run. A local copy works too: `# yaml-language-server: $schema=../../path/to/policy.schema.json`.

## Architecture boundaries

`fromPrefix` selects changed files by whole path segments, case-insensitively. Older names still work for the same keys: `fromPathPrefix` or `from` for `fromPrefix`, and `forbiddenTextPattern` or `to` for `toPrefix`. When an entry has more than one of them, the first in that order wins (`fromPathPrefix`, then `fromPrefix`, then `from`; `toPrefix`, then `forbiddenTextPattern`, then `to`). Use `fromPrefix` and `toPrefix` in new policies. `architecture.matchMode` chooses how a reference to `toPrefix` is found.

- `substring` (the default): a file is flagged when its content contains the exact, case-sensitive `toPrefix` text anywhere, comments and strings included. The finding has no line number.
- `imports`: the import statements of C#, TypeScript, JavaScript, Python and Java files are read, and an import on an added line that names `toPrefix` is flagged at that line. Comments and string literals that are not import specifiers are ignored. Files of other languages are checked as text, as in `substring` mode.

`toPrefix` in `imports` mode matches whole segments of the import, split on `/`, `\` and `.`, case-sensitively and anywhere in it: `src/server/db` matches `src/server/db/orders`, not `src/server/dbx`, and `Acme.Server.Db` matches `Acme.Server.Db.Orders`. Write it as the import says it (for example `Microsoft.EntityFrameworkCore` or `node:fs`), not as a fragment of source text.

What `imports` mode reads:

- C#: `using X;`, `global using X;`, `using static X;` and `using A = X.Y;` (the alias target and any type name inside it are checked).
- TypeScript and JavaScript: `import ... from '...'`, `import '...'`, `export ... from '...'`, `import x = require('...')`, `require('...')` and `import('...')` with a literal specifier, including multi-line imports and `import * as x`.
- Python: `import a.b`, `import a.b as c`, `from a.b import c` (checked as `a.b.c`) and relative imports.
- Java: `import a.b.C;`, `import a.b.*;` and `import static a.b.C.m;`.

A relative import is resolved against the folder of the importing file before it is matched, so `../../server/db/orders` in `src/ui/orders/View.ts` is `src/server/db/orders`. A TypeScript or JavaScript import is also resolved through the `baseUrl` and `paths` of the nearest `tsconfig.json` at or above the file (read from the pull request checkout, not the base commit; `extends` is not followed), so `@db/orders` is caught when `@db/*` maps to `src/server/db/*`. The finding message carries the resolved import and, when it differs, the specifier as written and the alias. Imports that the reader cannot see are not found, so `imports` mode is not a hard boundary. Use `substring` mode where the boundary must hold whatever the code looks like. Not detected:

- a fully qualified name used in code without an import (C# `Acme.Server.Db.Repo r;`, Java `acme.server.db.Repo r;`);
- Python `importlib.import_module('x')` and `__import__('x')`;
- `require` or `import` reached through an alias (`const r = require; r('x')`) or `module.require('x')`, and `require()` or `import()` of a template literal with `${}` or of a concatenation;
- `\uXXXX` escapes inside identifiers (C#, Java), and a computed `require(name)`;
- a `<script>` tag, a project reference or a package reference.

The JavaScript reader tells a regular expression from a division by the token before the slash, which is approximate. When a misread leaves a template literal unclosed, the file is checked as text instead; a misread that stays balanced can hide later imports in that file.

`imports` mode checks added lines only; `substring` mode checks the whole of every changed file under `fromPrefix`, so it also reports a reference that was already there. In `imports` mode: an import is reported when one of its lines is added by the pull request, at the first such line. When the diff is not available for a file, the whole file is checked. An `eip-ignore:ArchitectureBoundary` marker on that line suppresses the finding.

The `tsconfig.json` that resolves path aliases comes from the pull request checkout, so a pull request can change `paths` to re-map an alias and hide an import from an `imports` rule. The rule still sees the specifier as written, so an import of `src/server/db` itself is caught whatever `paths` says. To close the gap, review changes to `tsconfig.json` (for example with a CODEOWNERS entry or a `customRules` rule on that file), or use `substring` mode for the boundary, which does not depend on `tsconfig.json`.

```yaml
architecture:
  matchMode: imports
  forbiddenDependencies:
    - fromPrefix: src/ui
      toPrefix: src/server/db
```

A rule that matches text rather than an import, such as `from "node:`, belongs in `substring` mode:

```yaml
architecture:
  matchMode: substring
  forbiddenDependencies:
    - fromPrefix: src/ui
      toPrefix: src/server/db
    - fromPrefix: packages/web/src
      toPrefix: 'from "node:'
    - fromPrefix: src/domain
      toPrefix: Microsoft.EntityFrameworkCore
```

Each violation is a `Major` finding with the rule `ArchitectureBoundary`. For boundaries that should only advise, use the `crossRepo` section, whose findings are `Minor`:

```yaml
crossRepo:
  enabled: true
  forbiddenCrossings:
    - fromPrefix: src/ui
      toPrefix: acme-payments-internal
```

`fromLayer` and `toLayer` are older names for `fromPrefix` and `toPrefix` in `crossRepo.forbiddenCrossings`, and still work; when an entry has both, `fromPrefix` and `toPrefix` win. Use `fromPrefix` and `toPrefix` in new policies.

## Exclude paths

`paths.exclude` lists globs of the files that no check analyses: generated, vendored and lock files and build output. A matching file is removed from the changed file list and from the diff before any check runs, so it produces no finding from architecture rules, custom rules, test expectation, cross-repo boundaries, PR risk (file counts, complexity, hotspot and blast radius) or AI review, and it counts towards no PR total.

The base policy lists these globs:

```yaml
paths:
  exclude:
    - "**/node_modules/**"
    - "**/dist/**"
    - "**/vendor/**"
    - "**/generated/**"
    - "**/*.lock"
    - "**/package-lock.json"
    - "**/pnpm-lock.yaml"
    - "**/*.snap"
    - "**/*.min.js"
```

- **Glob dialect:** the one custom rules use. `**` spans directories, `*` and `?` stay inside one path segment, the whole repository-relative path must match and case is ignored. `**/dist/**` matches `dist/app.js` and `web/dist/app.js`; `dist/**` matches only the top-level folder. `**` also matches a line break in a name. `paths.exclude`, policy suppressions (`suppressions[].file`), custom rule `include` and `exclude`, and the areas of the pull request scope check match a changed file's path as git writes it: only `/` separates folders, so `vendor\evil.js` (a file whose name holds a backslash) is not under `vendor/`. AI path notes (`ai.pathNotes`), the CI files of the fix command and SARIF ingest's file patterns read a backslash as `/`; they only choose prompt notes, refuse fixes or pick scanner files, so they never hide a finding.
- **Your list replaces the base list.** To keep the defaults and add a path, copy the list and add your glob. `exclude: []` excludes nothing. A key you leave out, or a `paths` section without `exclude`, uses the base list. At most 100 globs of 200 characters each count; the rest are ignored with an Info `EIP-Config` note.
- **The secret scan still reads excluded files.** A secret in a generated file leaks all the same, so `SecretScan` and [ingested scanner results](Ingest-scanner-results.md) see the whole change. To skip a path in the secret scan, list it under `secretScan.excludePaths` (see [Secret scan](#secret-scan)).
- **Folder names match without regard to case.** `**/vendor/**` also removes `src/Vendor/` and `**/generated/**` removes `src/Generated/`, so first-party code in a folder with such a name gets no check except the secret scan. Narrow the list for a repository that has one.
- **Go repositories that commit and review `vendor/`** lose the coverage of that folder unless the list overrides the default. Copy the list without `**/vendor/**`.
- **Exclusion comes before the other checks.** A file that `paths.exclude` removes takes no part in architecture rules either, so a forbidden import in an excluded path is not reported. Treat the list as a security-relevant setting.
- **Organisation policy:** the `security` lock preset locks `paths.exclude`. Without the preset, lock `paths.exclude` (or the whole `paths` section) with `locked`. A repository list of `**` otherwise hides every finding except the secret scan and ingested scanner results, including organisation custom rules and architecture rules. See [Organisation policy](Organisation-policy.md).
- **Run log and run summary:** the final line of the Review Host reports the changed files, how many were analysed and how many `paths.exclude` removed. `run-summary.json` has `ChangedFileCount` (every changed file the host reads) and `AnalysedFileCount` (that count less the excluded files).

```yaml
paths:
  exclude:
    - "**/node_modules/**"
    - "**/dist/**"
    - "**/*.lock"
    - "src/legacy/**"
    - "**/*.g.cs"
```

## Test expectations

When a changed file is under a `watchPathPrefixes` entry, at least one changed file must lie under a `testPathPrefixes` entry and match a `testFileNameRegexes` entry (a regular expression matched against the file name; the built-in `__tests__` pattern also reads the folder, so it matches the path). With no `testFileNameRegexes`, built-in patterns recognise the test files of common languages: `OrderTests.cs`, `OrderTest.java`, `TestOrder.java`, `OrderTestCase.java`, `OrderServiceIT.java`, `OrderSpec.scala`, `test_order.py`, `order_test.py`, `order_test.go`, `order.test.ts`, `order.spec.js`, `order.cy.ts` and `order_spec.rb` (also `.fs`, `.vb`, `.kt`, `.tsx`, `.mjs` and `test_order.rb`), and a JavaScript or TypeScript file under a `__tests__` folder. An interface such as `ITest.cs` is not a test. A file under a test prefix that matches no pattern, such as a fixture or a README, is not a test. Set `testFileNameRegexes` to use your own patterns instead of the built-in ones. Otherwise EIP raises one `Minor` finding.

```yaml
testExpectation:
  enabled: true
  watchPathPrefixes: [src, packages/api/src]
  testPathPrefixes: [tests, packages/api/tests]
  testFileNameRegexes:
    - "\\.(test|spec)\\.(ts|tsx|js|jsx)$"
    - "Tests?\\.cs$"
```

### Stacks

Name the stacks of the repository and the check needs no path prefixes. `testExpectation.stacks` takes one or more of `dotnet`, `node` (also written `js` or `ts`), `python`, `java` and `go`:

```yaml
testExpectation:
  enabled: true
  stacks: [dotnet, python]
```

A changed source file of a listed stack, with no changed test file of a listed stack, raises the `Minor` finding. A source file is a file of the stack that is not a test file; a test file alone never asks for another test. Each stack has a source regex and a test regex, both matched against the whole repository-relative path (case-sensitive, `/` separators):

| Stack | Source file | Test file |
|-------|-------------|-----------|
| `dotnet` | `.cs`, `.fs`, `.vb`, except `*.Designer.*`, `*.g.*` and `*.g.i.*` | A file under a `tests/`, `test/` or `*Tests/` folder, or a name ending `Test`, `Tests`, `Spec` or `Specs` (`src/Orders.Tests/OrderTests.cs`; an interface `ITests.cs` is not a test) |
| `node` | `.js`, `.jsx`, `.mjs`, `.cjs`, `.ts`, `.tsx`, `.mts`, `.cts`, except declaration files (`*.d.ts`, `*.d.mts`, `*.d.cts`) | `order.test.ts`, `order.spec.js`, `order.cy.ts`, or a file under `__tests__/`, `tests/` or `test/` |
| `python` | `\.py$` | A file under `tests/` or `test/`, `test_order.py`, `order_test.py`, `order_tests.py` |
| `java` | `.java`, `.kt`, `.kts`, `.scala` | A file under `src/test/`, `OrderTest.java`, `OrderTestCase.java`, `OrderSpec.scala`, `OrderIT.java`, `TestOrder.java` |
| `go` | `\.go$` | `order_test.go` |

With a stack, an empty `watchPathPrefixes` or `testPathPrefixes` means the whole repository, and an entry narrows the check to that folder (`watchPathPrefixes: [src]` ignores a changed `tools/build.py`). A `testFileNameRegexes` entry adds a file name pattern to the stack's test regex instead of replacing it. A name that is not a stack is ignored and reported as an Info `EIP-Config` note. Without a known stack, the prefix rules above decide: both prefix lists need an entry, and the built-in file name patterns of every language decide what a test file is. Stack names are case-insensitive (`DotNet` and `dotnet` name the same stack).

The finding is `Minor`. With the default `failThreshold` (`Blocker`) and `advisoryOnly: true`, and with the `--init-policy` enforce profile (`failThreshold: Major`), it stays advisory: it gates a merge only when `gate.failThreshold` is `Minor` or lower and `advisoryOnly` is `false`. Turning on `stacks` therefore adds a finding to the comment and the annotations without blocking anything until the gate is lowered.

A stack counts every file that its source regex matches, so some files that nobody writes by hand count as source: configuration (`vite.config.ts`), Storybook stories (`OrderCard.stories.tsx`), migrations, `AssemblyInfo.cs` and `setup.py`. Generated sources `*.Designer.cs`, `*.g.cs` and `*.g.i.cs` are not source for the `dotnet` stack, and `*.d.ts` declaration files are not source for `node`; any other generated file counts as source unless `paths.exclude` lists it (`paths.exclude: ["**/Migrations/**"]`). `watchPathPrefixes` narrows the check to the folders that hold hand-written code.

`ReviewHost --init-policy --stack dotnet,python` writes the section above into the starter policy (the option can be repeated: `--stack dotnet --stack python`). `ReviewHost --explain-policy` prints a `Test expectation` block that says whether the check is on, which stacks it reads and, when it is off, a hint with the stack names.

## Changed-line coverage

"Did the change come with tests that run it?" A changed test file does not answer that; a coverage report does. A **coverage report** is a file that your test tool writes while the tests run, listing each line of code that could run and how many times it did. EIP reads two common formats:

- **Cobertura** is an XML format written by coverlet and `dotnet-coverage` for .NET, coverage.py (`coverage xml`) for Python, JaCoCo converters for Java and many others.
- **LCOV** is a plain-text format (usually `lcov.info`) written by Istanbul and nyc for JavaScript and TypeScript (Jest, Vitest), by `cargo llvm-cov` for Rust and by many others.

The check is off by default:

```yaml
changedLineCoverage:
  enabled: true
  minimumPercent: 80      # 0 to 100; default 80
  severity: Major         # Info, Minor, Major or Blocker; default Major
  reports: ["coverage/**/*cobertura*.xml", "coverage/**/lcov.info"]  # the default
  exclude: ["**/Migrations/**", "**/*.generated.cs"]                 # default none
```

- **EIP never runs your tests.** Run them, with coverage switched on, in a step before the EIP step of the same job, so the report is in the checkout when EIP runs. For example `dotnet test --collect:"XPlat Code Coverage" --results-directory coverage` or `npx jest --coverage --coverageReporters=lcov`.
- **Today this needs the composite action.** The report must be in the checkout that EIP reads, so use EIP as a step (`uses: <owner>/<repo>@<ref>`) in the same job as your tests. The reusable workflow `eip-pr-review.yml` runs in a job of its own with a fresh checkout, so it cannot see a report that your test job wrote, and you will always get the "No coverage report matches" note. The reusable workflow has no input that passes it such a report; such an input is listed on the [roadmap](../roadmap.md).
- **Check out the pull request's head commit.** The changed line numbers come from the diff of the head commit's files. On a `pull_request` event, `actions/checkout` checks out a test merge of the pull request into its base by default, and if the base has changed the same file, the report's line numbers are shifted. Set `ref: ${{ github.event.pull_request.head.sha }}` on the checkout step of that job. When the checkout is not the head commit (`EIP_HEAD_SHA`, which the EIP action and workflow set from the pull request), EIP does not measure coverage and says so under Analysis limits, rather than measure the wrong lines. If git cannot say which commit is checked out within 10 seconds, or `EIP_HEAD_SHA` is not set, coverage is measured as usual.
- **A quality signal, not a security control.** The pull request's own test code runs before EIP and can write any numbers into the report, so treat the share as a guide to how well a change is tested, not as proof.
- **Executable lines.** An executable line is a line that the coverage report lists: a statement that can run. Blank lines, comments, braces and most declarations are not listed, so they are not counted. Of the lines that the pull request adds or changes (in a diff a changed line is a removed line plus an added one), EIP counts only the executable ones, and a line counts as covered when the report says the tests ran it at least once.
- **Unusual file names.** Git writes a file name in double quotes, with C-style escapes, when it holds a tab or another control character, a double quote, a backslash or a non-ASCII letter (with `core.quotePath` on, the default, `café.cs` becomes `"caf\303\251.cs"`). EIP decodes these names, so the changed lines of such a file are matched to the file and counted. A name with a space at the end keeps its space. An escape that git does not write is kept as written, and so is a name whose bytes are not valid UTF-8 (the usual way of writing text as bytes), quotes and escapes included, so that it is not taken for a file whose name holds the replacement character U+FFFD (the host reads git's output as bytes and writes such a name in git's quoted form, in the diff and in the file list); such a file matches no report and is counted under Analysis limits like any file that no report lists. A report path is read as written, without trimming, because a file name can end with a space: `SF: src/x.cs` with a space after `SF:` or at the end names another file than `src/x.cs` and matches nothing. A backslash in a file name is part of the name, so `src\x.js` and `src/x.js` are two files; in a coverage report a backslash is read as a folder separator, because reports from Windows machines use it, so a report entry for such a file can match the other one.
- **What `minimumPercent` means.** It is the lowest share of the changed executable lines, across the whole pull request, that the tests must run. With 80, a pull request that changes 50 executable lines passes when the tests run at least 40 of them. The share is shown rounded down to one decimal place, so 79.96% shows as 79.9%, not 80%.
- **What is reported.** One finding for the share, under the rule `ChangedLineCoverage`: `ChangedLineCoverage-BelowMinimum` at `severity` when the share is below the minimum, which gates like any other finding of that severity, or `ChangedLineCoverage-Total` at Info when it meets the minimum. Then one Info finding per file, `ChangedLineCoverage-Uncovered`, at the first line that did not run, listing those lines as ranges (`lines 12-15, 40`); at most 50 files per run, with the rest counted under Analysis limits. A pull request with no changed executable line gets no finding.
- **Report paths.** Reports are often written on another machine or from another folder, so EIP matches the paths in them to your repository's paths by these rules, in order, after turning back slashes into forward slashes:
  1. A relative path (such as `src/Orders/Cart.cs` or `./src/Orders/Cart.cs`) is tried as it is, from the repository root.
  2. From an absolute path (one starting with `/`, `\` or a drive letter such as `D:`), leading folders are dropped one at a time until what is left names a file in the checkout: `/home/runner/work/acme-orders/acme-orders/src/Orders/Cart.cs` becomes `src/Orders/Cart.cs`. A Cobertura file name is also tried joined to each `<source>` folder of the report.
  3. Otherwise the path matches the one changed file that ends with it at a folder boundary, ignoring letter case, so `Orders/Cart.cs` matches `src/Orders/Cart.cs`. If several changed files end with it, it is not used, and Analysis limits says so.

  Lines that several reports give for one file are merged: a line counts as covered when any report ran it.
- **When there is no usable report, nothing fails.** No report matching `reports`, a report that cannot be read or is not Cobertura or LCOV, and changed files that no report lists (documentation, configuration, code the tests never load) each give a plain-English entry under Analysis limits, such as "No coverage report matches changedLineCoverage.reports ..., so the coverage of the changed lines was not measured." Changed files missing from every report are not counted as uncovered, because a tool that leaves out files it never loaded cannot tell EIP whether they hold executable lines.
- **A report the pull request changes is not trusted.** A report committed in the pull request could hold any numbers, so a report that the pull request adds, changes or renames is not read, and Analysis limits says so. Keep reports out of version control (for example `coverage/` in `.gitignore`).
- **Safe reading.** Reports are read only from inside the checkout, never through a symbolic link, only when they are regular files (a named pipe, a socket or a device is refused without waiting on it and named in an Analysis limits entry that says it is not a regular file), at most 20 of them and 16 MB each. The search for reports starts at the fixed folders at the front of each glob (`coverage/` for `coverage/**/lcov.info`), goes at most 12 folder levels down and skips `.git` and `node_modules`. An XML document type (`<!DOCTYPE`) is refused, so a report cannot make the reader expand entities or open other files. An LCOV line longer than 4,000 characters is skipped; if it is a file line (`SF:`), the lines after it are not credited to any file until the next file line.
- **`exclude`** leaves changed files out of the count, for example generated code or database migrations. `paths.exclude` applies as well.

To start, set `severity: Minor` with an advisory gate and watch the share for a few weeks before you choose a minimum that gates.

## Secret scan

The scan matches each regex against added lines of the diff. The default severity is `Blocker`, and a pattern can set its own `severity` and a `description`. The base policy ships 21 named patterns, listed on the [Secret scan](Secret-scan.md) page. A `secretScan` section replaces the base section, so keep the built-in patterns by copying all 21 of them from [`review-host/policy/policy.yml`](../../review-host/policy/policy.yml) and add your own. Omit the section to use the built-in patterns as they are. The same list drives redaction before any AI call.

The example below is partial: it shows 2 of the 21 built-in patterns and 2 custom ones. A policy that lists only these four scans for only these four shapes.

```yaml
secretScan:
  enabled: true
  severity: Blocker
  patterns:
    # Partial: copy the other 11 patterns from review-host/policy/policy.yml.
    - id: aws-access-key
      regex: "(AKIA|ASIA)[0-9A-Z]{16}"
    - id: github-pat
      regex: "ghp_[A-Za-z0-9]{36,}"
    - id: acme-live-key
      description: "Live key of the acme payments service."
      regex: "acme_live_[A-Za-z0-9]{24}"
    - id: acme-sandbox-key
      description: "Sandbox key; it opens no real account."
      severity: Minor
      regex: "acme_test_[A-Za-z0-9]{24}"
```

The scan is regex-based. It does not detect secrets by entropy and does not check that a match is a live credential. A dedicated scanner run through [`ingest`](Ingest-scanner-results.md) is the recommended control; see [Secret scan](Secret-scan.md#recommended-control-a-dedicated-scanner-through-ingest).

The scan reads every changed file, including those that [`paths.exclude`](#exclude-paths) removes from the other checks. `excludePaths` lists globs (the dialect of `paths.exclude`) of files the scan skips. It is empty by default.

```yaml
secretScan:
  enabled: true
  severity: Blocker
  patterns:
    - id: aws-access-key
      regex: "AKIA[0-9A-Z]{16}"
  excludePaths:
    - "docs/samples/**"
```

## Custom rules

`customRules` holds house rules written in policy, with no C# to write. Each rule is a regular expression matched against one line at a time, with an optional path scope, a severity, a message and a suggestion. The base policy ships no custom rules.

```yaml
customRules:
  enabled: true
  rules:
    - id: no-console-log
      pattern: 'console\.log\('
      include: ['src/**']
      exclude: ['**/*.test.ts', 'src/tools/**']
      severity: Major
      message: 'console.log is not allowed in server code.'
      suggestion: 'Use the structured logger.'
      addedLinesOnly: true
```

| Key | Meaning | Default |
|-----|---------|---------|
| `enabled` | Turns the section on or off. | `true` |
| `rules[].id` | Starts with a letter, then letters, digits, `.`, `_` or `-`; at most 64 characters; unique in the section (case-insensitive). | Required |
| `rules[].pattern` | A .NET regular expression, at most 500 characters. It is case-sensitive; start it with `(?i)` to ignore case. | Required |
| `rules[].include` | Path globs a changed file must match. | Every file |
| `rules[].exclude` | Path globs that remove a file from the rule. | None |
| `rules[].severity` | `Info`, `Minor`, `Major` or `Blocker`, in any case. | `Minor` |
| `rules[].message` | The finding message. | `Custom rule '<id>' matched.` |
| `rules[].suggestion` | How to fix it. | None |
| `rules[].replacement` | A regular expression replacement that gives the finding a fix. See [Fixes and suggestions](#fixes-and-suggestions). | None |
| `rules[].addedLinesOnly` | `true`: match the lines the pull request adds. `false`: match every line of each changed file. | `true` |

How a rule runs:

- **Finding.** A match reports the rule `Custom-<id>` at the file and the line number in the new file, so `console.log` on line 4 of `src/orders.ts` is `Custom-no-console-log` at `src/orders.ts:4`. The prefix keeps a custom rule from colliding with a built-in rule or with `EIP-Config`. One finding is reported per matching line and rule.
- **Added lines.** With `addedLinesOnly: true` the rule reads the added lines of the pull request diff. A match that was already in the file is not reported, and neither is a deleted line. When no diff is available (a local run without `EIP_BASE_SHA` and `EIP_HEAD_SHA`), the rule reads the whole changed file.
- **Whole files.** With `addedLinesOnly: false` the rule reads every line of each changed file, so a pull request that touches a file also reports the matches already in it. Use it for rules about a file's state, such as a banned import.
- **Globs.** A glob matches the whole repository-relative path, case-insensitively, with `/` as the separator. `*` and `?` stay inside one path segment. `**` matches any number of segments, and `**/` also matches none, so `**/*.ts` matches `a.ts` and `src/deep/a.ts`, while `*.md` matches `README.md` but not `docs/README.md`. A file is in scope when it matches an `include` glob (or `include` is empty) and no `exclude` glob.
- **Pipeline.** Findings carry `SourcePlugin: CustomRules`, so they gate by `gate.failThreshold` like the other deterministic checks, appear in `report.md`, the PR comment, `findings.json` and `results.sarif`, and have fingerprints. `plugins.CustomRules.advisoryOnly: true` makes them advisory, and `plugins.CustomRules.enabled: false` removes the plugin.
- **Suppressions.** `// eip-ignore:Custom-no-console-log` on the line, or on the line above it, suppresses the finding when `inlineSuppressions.enabled` is on, and a policy suppression with `rule: Custom-no-console-log` suppresses it too (see [Suppressions with expiry](#suppressions-with-expiry)).
- **Overlay.** A `customRules` section in your repository policy replaces the whole base section, so list every rule you want in your file.

Configuration problems are reported, never thrown. Each one is an Info `EIP-Config` finding that never gates:

- A rule with a missing, malformed or repeated `id`, a missing, over-long or invalid `pattern`, or too many or over-long globs is skipped, and the other rules still run. A bad regular expression reads `customRules.rules[1] (id 'x'): pattern is not a valid regular expression (<reason>); rule skipped`.
- An unknown `severity` becomes `Minor`, and an `addedLinesOnly` value that is not a boolean becomes `true`, each with a finding.
- A `replacement` that cannot be used is dropped with a finding (`replacement is not usable (<reason>); the rule runs without a fix`), and the rule still reports.
- A rule whose pattern runs past the match timeout on one line is skipped for the rest of the run, with one finding for that rule.

Safety limits, because the policy can come from a pull request:

| Limit | Value |
|-------|-------|
| Rules read | 50; later rules are ignored and reported |
| Pattern length | 500 characters |
| Globs | 20 per list, 200 characters each |
| Match timeout | 250 ms per line, with culture-invariant matching |
| Time per rule | 5 s in total per run; a rule over budget is skipped for the rest of the run, with one `EIP-Config` note |
| Time for all rules | 30 s per run; the remaining rules are skipped, with one `EIP-Config` note |
| Whole-file reads | Regular files of at most 2 MB inside the repository; a symbolic link, or a file under one, is skipped and counted in the one combined `Safe file reads` note; a named pipe, a socket or a device is skipped without waiting on it |
| Findings per rule and file | 20, with one `EIP-Config` note |
| Lines scanned per file | 20 000, with one `EIP-Config` note |
| Characters matched per line | The first 2,000 |
| Custom findings per run | 500 |
| Message and suggestion | Cut to 500 characters; control characters become spaces, and bidirectional and zero-width characters are removed |
| Replacement | 500 characters and 10 lines; a replacement with a control, bidirectional or zero-width character is dropped |
| Fix | 4,000 characters and 10 lines after the replacement is applied; a longer fix is not reported, and the finding still is |

Patterns that the linear-time (non-backtracking) regular expression engine supports run on it. Patterns with lookarounds, backreferences or atomic groups, such as `todo-without-ticket` below, run on the backtracking engine, where the match timeout and the time budgets are the protection.

When the policy comes from the pull request head (`policy-source: head`, or the advisory `head-fallback`), the author of the pull request writes the rules. The host then runs them with a stricter budget of 1 s per rule and 10 s in total, and reports one Info `EIP-Config` note that says so. The budgets, the match timeout and the file containment are the protections in that mode; use the default `policy-source: base` for gating runs.

More rules, each a complete section to copy:

```yaml
customRules:
  enabled: true
  rules:
    - id: todo-without-ticket
      pattern: '\bTODO\b(?!\([A-Z]+-\d+\))'
      severity: Minor
      message: 'A TODO needs a ticket reference, for example TODO(ORD-123).'
      suggestion: 'Add the ticket key or remove the comment.'
    - id: no-moment-dependency
      pattern: '"moment"\s*:'
      include: ['**/package.json']
      severity: Major
      message: 'Do not add the moment dependency.'
      suggestion: 'Use date-fns, which tree-shakes.'
    - id: no-legacy-client
      pattern: "from ['\"]@acme/legacy-client['\"]"
      exclude: ['src/legacy/**']
      addedLinesOnly: false
      severity: Major
      message: 'Files that import @acme/legacy-client must move to the orders client.'
```

### Fixes and suggestions

A rule with a `replacement` knows the fix. The replacement is a .NET regular expression replacement that is applied to the matched line, and the result is a fix that travels with the finding:

```yaml
customRules:
  enabled: true
  rules:
    - id: no-var
      pattern: '^(\s*)var\s+(\w+)'
      severity: Minor
      message: 'Use let or const instead of var.'
      replacement: '${1}let $2'
    - id: no-debugger
      pattern: '^\s*debugger;\s*$'
      severity: Major
      message: 'Remove debugger statements.'
      replacement: ''
review:
  suggestions:
    enabled: true
```

- **Substitutions.** `$1` and `${name}` insert a group of the pattern, `$&` inserts the whole match and `$$` inserts a dollar sign. A reference to a group that the pattern does not have, and the substitutions `` $` ``, `$'`, `$+` and `$_` (which paste text from outside the match), are refused. Only the matched part of the line changes, so the indentation and the rest of the line stay as written. Every match in the line is replaced.
- **Empty replacement.** `replacement: ''` removes the line. A replacement can hold line breaks (`"first\nsecond"`), up to 10 lines. One trailing line break, as a YAML block scalar leaves, is dropped.
- **Added lines only.** A fix is reported only for a matched line that the pull request adds, because a suggestion can be placed only on added lines. A whole-file rule (`addedLinesOnly: false`) that matches a line the pull request did not add reports the finding without a fix, and so does a rule that runs without a diff, a line over 2,000 characters, a replacement that changes nothing and a result over the fix limits.
- **Never a secret.** A `SecretScan` finding never has a fix, and no finding has one on a line that `SecretScan` flags, because a fix repeats the text of its line. `SecretScan` only knows the secrets it detects: a replacement that uses `$&` or a group echoes the matched text, so a secret that `SecretScan` does not detect would be repeated in the artefacts and in the suggestion. Write replacements that match only the code you change.
- **Artefacts.** `findings.json` gives the finding a `fix` object (`startLine`, `endLine`, `replacementText`, `description`; present only when there is a fix), and `results.sarif` gives the result a `fixes` entry with an `artifactChanges` replacement whose `deletedRegion` covers the lines with their line breaks. Both stay at schema 1.4 because the field is optional.

To show the fixes on the pull request, turn on both opt-ins:

1. Set `review.suggestions.enabled: true` in the policy.
2. Set `suggestions: true` under `with:` in the caller of the reusable workflow, next to `eip-ref` (the Review Host path).

The workflow then posts the fixes as `suggestion` blocks in one review, at most 20, so the author can apply each with GitHub's "Commit suggestion". It posts nothing, and logs a notice, when:

- the pull request comes from a fork, because the token cannot write there;
- the policy does not come from the base commit (`policy-source: base`, the default), so a pull request cannot switch the feature on for itself;
- the token cannot write pull requests (a Dependabot run, or a caller that grants `pull-requests: read` only);
- the same fix was already posted for the head commit, so a re-run does not repeat it; a new commit gets its own comments, and GitHub marks the old ones outdated.

Two limits come from what the artefacts record. The host drops the carriage return at the end of each line it reads and `findings.json` does not record the line ending of the file, so a suggestion always uses line feeds; applying one to a line of a file with CRLF line endings can turn that line to LF, so check the diff after you commit it. In `results.sarif` the `deletedRegion` of a fix ends at column 1 of the line after the replaced lines. For a fix on the last line of a file that has no final line break (the diff marks it with `\ No newline at end of file`), the region ends after the last character of that line and the inserted content has no line break, so no point lies past the end of the file.

The `suggestions` input belongs to the reusable workflow; the composite action does not post suggestions, though it still writes `fix` and `fixes` to the artefacts. A finding that is suppressed gets no comment. The comment text is escaped, and a replacement that contains backticks is placed inside a longer fence, so it cannot close the block early. If GitHub refuses the review because a line is outside the diff, the script posts the comments one by one and skips the ones GitHub refuses.

### AI fixes on request

A finding without a rule-based fix can get an AI-proposed one, posted as a suggestion, when a maintainer comments `/eip fix` on the pull request. The command has its own opt-in workflow and stays off until the policy on the default branch turns it on:

```yaml
ai:
  enabled: true            # with the provider, model and allow-lists of the AI review
  autofix:
    enabled: true          # default false
    maxFiles: 5            # 1 to 20
    maxChangedLines: 100   # 1 to 800
    lineWindow: 3          # 0 to 10
```

`ai.autofix.ciFiles` replaces the built-in list of files that a build, test or CI step runs, which a fix never changes; leave it unset unless you have a reason. The setup, the limits and every reply are in [AI fix command](../fix-command.md).

## Action pinning

A GitHub Actions step that names another repository's action by a tag or branch (`uses: owner/action@v4`, `@main`) runs whatever commit that tag points to when the job starts. Whoever controls the other repository can move the tag, so the code that runs in your workflow can change with no change in your repository. A full 40-character commit SHA cannot be moved. The action pinning check reports a reference on an added line that is not pinned, so a reviewer sees it on the line before the merge. It is off by default:

```yaml
actionPinning:
  enabled: true
  severity: Major          # Info, Minor, Major or Blocker (by name, any letter case); any other value, a number included, gives Major
  allowedOwners: [acme-co] # owners whose actions may name a tag or branch, for example your own organisation; default none
  honourLockfile: true     # default true; see below
```

- **Files checked.** Workflow files directly under `.github/workflows/` (`.yml` or `.yaml`) and composite action files named `action.yml` or `action.yaml` in any folder. Only the lines the pull request adds are read; a file whose diff the host cannot follow is read whole. `paths.exclude` applies.
- **What passes.** A reference whose part after the last `@` is a full 40-character commit SHA (`uses: owner/action@<sha> # v4.2.0`); a local action (`./` or `../`); a `docker://` image with an `@sha256:` digest (a digest names exactly one image); an action of an owner in `allowedOwners` (letter case ignored). A commented-out line and the text of a `run:` step are not read; for a multi-line `run: |` or `run: >` block (or any other block scalar, a multi-line text value, of a key other than `uses`, with the key plain or in quotes, such as `'run': >-`), the host finds the block in the file as it is at the head of the pull request (or, if it cannot read the file, from the added lines alone). A call to a reusable workflow in another repository (`uses: owner/repo/.github/workflows/build.yml@main`) is checked like an action. A `uses` key in quotes (`"uses":` or `'uses':`), a `uses` key inside a flow mapping (a map written inline in braces, such as `- { uses: owner/action@v4 }`), every `uses` key of a flow list with several steps on one line (`steps: [ {uses: owner/a@<sha>}, {uses: owner/b@main} ]`) and a value after an anchor (YAML's way to name a value for reuse, such as `uses: &setup owner/action@v4`) are read and checked like any other.
- **How a file is read.** The host reads the workflow or action file as it is at the head of the pull request as YAML, with the same YAML library and the same limits as the lockfile (at most 2 MB, no symbolic link, anchors and aliases within the complexity budget), and takes every key that YAML reads as `uses`, however it is written, in the places where GitHub reads it as a reference: directly in a job (`jobs.<id>.uses`, a call to a reusable workflow), in a step of a job (`jobs.<id>.steps`), and in a step of a composite action (`runs.steps`). A `uses` key anywhere else, such as an `env:` variable or a `with:` input called `uses`, is not a reference, so it is not checked. The key can be written in any form: a tag on the key (`!!str uses:`), escapes in a double-quoted key (`"u\x73es":`, `"\u0075ses":`), YAML's explicit key (`? uses` with `: value` on the next line) and an alias as the key (`*k :`, where `k` names the text `uses`). A key is checked when the pull request adds any line of the key or of its value (every key, for a file read whole), so a change to only the second line of a multi-line value, such as the reference under `uses: >-`, is reported. A map or list that holds a `uses` key at any depth, brought into a job or a step by an alias, is reported as `ActionPinning-Unreadable` where the alias is used, even when it reaches there through another anchor built somewhere else (for example under `strategy.matrix`). This can give a false alarm for a key that is too deep to be a reference, never a missed one. The host reads the added lines as text instead in four cases: the file cannot be read safely (a symbolic link, or not a regular file such as a named pipe, which is refused without waiting on it), it is not well-formed YAML, it is over the 2 MB size cap, or its anchors and aliases are over the YAML complexity budget (they expand to more than 50,000 nodes or nest deeper than 64 levels). The text pass fails closed. An Analysis limits entry (area `ActionPinning`) names the file and says it was read as text. It reports as `ActionPinning-Unreadable` any added line whose key the text reader cannot resolve (a key with a tag, which starts with `!`, an explicit key `?`, an alias as the key, or a double-quoted key with a backslash), any added line with an alias (`*name`, outside quotes and comments) or a merge key (`<<:`), and any added line that starts with a comma (the rest of a flow mapping from the line before) and holds `uses`, a tag, `?` or a backslash. For a file over the size cap, over the complexity budget or not safe to read, it also reports one `ActionPinning-Unreadable` finding on the file's first added line: "This file could not be read as YAML (too large or too complex), so its uses: references could not all be checked." So a pull request cannot push a file over a limit on purpose to bring in an unpinned step by alias. A file that is not well-formed YAML gets the text rules but not this extra finding, because GitHub cannot run it either.
- **Values that cannot be read are reported.** A pull request must not be able to hide an unpinned reference by the way it writes it, so a `uses` key whose value the check cannot read on that line is reported as `ActionPinning-Unreadable`, at the same severity, with the suggestion "Write the uses: reference on one line, as owner/repo@<full commit SHA>, so it can be checked." That covers a block scalar on `uses` itself (`uses: >-` with the reference on the next line), a value on the next line (`uses:` alone), a quoted value that runs on to the next line (a double-quoted value can end a line with a backslash and carry on below; only a value that starts and ends on the key's line is read), an alias (`uses: *setup`, a reuse of a value named elsewhere), an expression (`${{ ... }}`, which GitHub does not expand in `uses`), a YAML tag (`!!str`), extra words after the reference, a reference over 200 characters, a map or list as the value, and an alias of a step or map that holds a `uses` key (`- *setup` or `<<: *setup`), reported on the line of the alias, because it brings in a reference from another line. Such a line is reported even in a workflow file that the lockfile names, because the check cannot tell what it pins. A `uses` key inside the text of another key's block scalar (for example a heredoc in `run: |`) is still not read, so script text does not cause a finding.
- **What is reported.** One finding per line (for a line with several references, the first one that is unpinned or unreadable), `ActionPinning-Unpinned` (or `ActionPinning-Unreadable`, above) under the rule `ActionPinning`, category Security, at most 100 per run (the rest are counted under Analysis limits). The message names the reference, which holds only letters, digits and `. _ - / @ : +`. A short SHA (fewer than 40 characters) is reported, because GitHub does not accept it as a pin, and so is a SHA in upper-case letters, because GitHub and git expect lower-case. For a `docker://` image the message and the suggestion ask for an `@sha256:` digest instead. A tag whose name is itself 40 hex characters looks like a SHA and passes; a text check cannot tell the two apart.
- **Actions lockfile.** GitHub can record the commit of every action a workflow uses in `.github/workflows/actions.lock` ([workflow dependency lockfiles](https://docs.github.com/en/actions/concepts/security/workflow-dependency-lockfiles)), so tags stay readable in the workflow and the lockfile decides the commit. Workflows are added to the lockfile one at a time or all at once, and its `workflows` section lists the ones it covers. With `honourLockfile: true` (the default) and that file in the checkout:
  - In a workflow file that the `workflows` section names, action references are not checked.
  - Calls to reusable workflows in other repositories (`jobs.<id>.uses: owner/repo/.github/workflows/build.yml@main`) are still checked in those files, because the lockfile does not pin them. GitHub's advice is to pin them by full commit SHA.
  - `docker://` images are still checked in those files too: the lockfile records a commit for each action, and a container image has no commit, so only an `@sha256:` digest pins it.
  - Every workflow file the lockfile does not name is checked as usual, and so is every composite action file.
  - A lockfile that cannot be read (not well-formed YAML, too large, or with no `workflows` map) is not used: every workflow file is checked, and an Analysis limits entry says the lockfile was not used.
  - A lockfile that the pull request adds, changes or renames is not trusted, because the pull request could name its own new workflow in it and so hide that workflow's unpinned references. The host also reads the lockfile as it is on the base commit, and skips a workflow only when both versions name it: the base commit's, so the pull request cannot add a workflow of its own, and the pull request's, because the runner pins only the workflows the lockfile at head names. So a workflow the pull request takes out of the lockfile is checked, and a lockfile the pull request deletes, renames or makes unreadable skips nothing. If the base has no lockfile, or the base commit is not in the checkout, nothing is skipped. An Analysis limits entry says which happened, for example "The lockfile is changed in this pull request, so it is not trusted; every workflow is checked." This holds even when `paths.exclude` excludes the lockfile.
  - Set `honourLockfile: false` to check every file anyway.

A finding gates by its severity like any other. To start, set `severity: Minor` with an advisory gate, then raise it once the existing workflows are pinned (a tool such as `pinact` or Renovate can rewrite tags to SHAs and keep them up to date). GitHub can also require full-SHA pinning in the Actions settings of an organisation or repository; that setting fails the workflow when it runs, while this check shows the line in review.

## Dependency review

A lockfile is the file a package manager writes to record the exact version of every package a project installs, including the packages those packages need. A pull request that adds one line to `package.json` can add dozens of packages to `package-lock.json`, and a reviewer rarely reads that diff. The dependency review lists the packages the pull request adds, removes or changes, and checks the added and changed ones against the licences and packages your policy allows. It is off by default:

```yaml
dependencyReview:
  enabled: true
  severity: Major                     # Info, Minor, Major or Blocker (by name, any letter case); any other value, a number included, gives Major
  allowedLicences: [MIT, Apache-2.0, BSD-3-Clause, ISC]   # SPDX identifiers; empty (default): any licence that is not denied, except npm's UNLICENSED when deniedLicences is set
  deniedLicences: [AGPL-3.0-only, GPL-3.0-only]
  deniedPackages: [acme-left-pad, "npm:acme-telemetry"]   # a bare name for any ecosystem, or npm:, nuget: or pip: before it for one
  unknownLicenceSeverity: Info        # the list of packages whose licence is not known; reported only when allowedLicences is set
  exclude: ["test/fixtures/**"]       # lockfiles not to read
```

- **Files read.** `package-lock.json` (npm, lockfile version 2 or 3, which npm 7 and later write), `packages.lock.json` (NuGet), any file named `requirements*.txt` (pip), `poetry.lock` and `uv.lock`, in any folder, when the pull request adds, changes, renames or deletes them. `paths.exclude` does not hide a lockfile from this check, because lockfiles are often excluded from the other checks as noise and that must not hide a new package; use `dependencyReview.exclude` instead. `package.json`, `*.csproj` and `pyproject.toml` are not read: their version ranges do not say which version is installed, and the lockfile does.
- **How changes are found.** The host reads each lockfile twice: as it is on the base commit of the pull request (with git, from the commit in `EIP_BASE_SHA`) and as it is in the checkout. A package in only the pull request's version is added, one in only the base version is removed, and one whose versions differ is upgraded, downgraded or changed (changed when the versions cannot be compared, for example a pre-release or a pip range such as `>=2.0`). A package whose versions are the same but whose licence differs is listed as licence changed ("acme-http 1.0.0 from MIT to GPL-3.0-only") and checked like a version change, so a licence swapped in place is not missed. npm can install several versions of one package; they are listed together. Workspace folders, linked workspace packages, NuGet project references and the uv project itself (a `source` table whose own key is `editable` or `virtual`; the same word inside a registry URL does not count) are the project's own code, not packages, so they are not listed. A pip requirement is read as `name==version`; a range is kept as written and a bare name is `unpinned`; options (`-r`, `-c`, `--hash`), URLs and local paths are skipped, and so is a file to install: a first word that, without a trailing extras part such as `[socks]`, holds `/` or `\` (such as `wheels/acme_http-2.0-py3-none-any.whl` or `C:\wheels\acme_http.whl`), starts with a drive letter and a colon, or ends with an archive ending such as `.whl` or `.tar.gz` (so `acme_http-1.0-py3-none-any.whl[socks]` is a file too). The first word ends at a space or `;` outside square brackets, so `acme_http-1.0-py3-none-any.whl[socks, http2]` is one word, and a file. A name with an archive ending followed by a version specifier (a `=`, `<`, `>`, `!` or `~` before any `;` marker), such as `acme.zip ==1.0` or `acme.tar >=2`, is a package, as pip reads it, just like `acme.zip==1.0`. This gives the same outcome as pip, though it is not pip's own rule: pip has no drive-letter test, and reads a word with `/` or `\` as a path only when it names a folder or an archive and rejects the line otherwise. Either way pip installs no package from the registry for such a line, so none is listed. **The files that `-r` (another requirements file) and `-c` (a constraints file) name are not read**: only the packages written in the changed file itself are listed and checked, so a package added in an included file is reviewed only when that file is itself a changed `requirements*.txt`. A line ending in a backslash is joined to the next, as pip joins it, and the options after the requirement are cut off before its length is checked, so a requirement with many `--hash` lines is still read. Names are compared as each registry compares them: npm and NuGet with letter case ignored, pip by its normalised name (so `Acme_HTTP` and `acme-http` are one package).
- **Licences.** Licences come only from the lockfile, and nothing is fetched from the network. npm lockfiles carry a `license` for many packages, and some older packages give the old `licenses` list instead. npm's own documentation reads that list as a choice (any one of the licences, like `A OR B`), but EIP reads a list of more than one licence as all of them applying (like `A AND B`), so each must pass the lists. Each item is checked on its own and the worst result counts. This is on purpose: a denied licence cannot hide behind an allowed one in the same list, nor behind an item that cannot be read, such as `UNLICENSED` or `SEE LICENSE IN LICENSE.md`. A `license` that is blank, or only white space, counts as none, so the `licenses` list is read instead. A dual-licensed package written that way can therefore be reported. Check its licences, and if you may use it under the allowed one, suppress the finding: a policy suppression with `rule: DependencyReview`, `file:` set to the lockfile's path, a `reason` that names the package and an `expires` date (see [Suppressions with expiry](#suppressions-with-expiry)). A lockfile cannot hold an inline marker, and the suppression matches every dependency review finding in that lockfile (all its findings share the rule `DependencyReview`), denied packages included, so keep its expiry short and remove it once the pull request is merged. npm itself never writes `licenses` into `package-lock.json`, so this matters only for a lockfile written by hand or by another tool. NuGet, pip, Poetry and uv lockfiles carry none. npm's `UNLICENSED` is not a licence: it means the owner grants nobody a licence to use the package. It is reported as not allowed (`DependencyReview-LicenceNotAllowed`) whenever the policy has a licence list, `allowedLicences` or `deniedLicences`, unless `allowedLicences` names `UNLICENSED`; `deniedLicences` can deny it outright. To allow your own private packages, there are two ways. List `UNLICENSED` in `allowedLicences` together with every other licence you approve: an allowed list allows only the licences it names, so in a policy with only `deniedLicences`, `allowedLicences: [UNLICENSED]` alone would make every other licence, such as MIT, not allowed (and would turn on the unknown licence list). Or add a policy suppression with `rule: DependencyReview`, `file:` set to the lockfile's path, a `reason` that names the package and a short `expires` date; while it is active it hides every dependency review finding in that lockfile, denied packages included, as above. Inside a single `license` expression, such as `MIT AND UNLICENSED`, it cannot be read, because npm writes it only on its own. It is not the same as `Unlicense`, an SPDX licence that puts code in the public domain. A licence the lockfile does not give is "unknown", and so is text that is not an SPDX licence expression (an SPDX identifier is the short standard name of a licence, such as `MIT`; an expression joins them, such as `(MIT OR Apache-2.0)`). For a choice (`A OR B`) the package is as good as its best side, because you may pick either licence; for a combination (`A AND B`) it is as bad as its worst side, because both apply; `A WITH exception` is checked as `A`. Identifiers are matched exactly, letter case ignored, so list `GPL-3.0-only` and `GPL-3.0-or-later` separately if you mean both. SPDX's old GNU names are read as their current form, in the lockfile and in your lists alike: a bare name such as `GPL-3.0` or `AGPL-3.0` as `GPL-3.0-only` or `AGPL-3.0-only`, and a name ending in `+`, such as `GPL-3.0+`, as `GPL-3.0-or-later`, so a package that still gives an old name cannot slip past the denied list. When npm installs several copies of one package, each copy's licence is checked, and the worst result is reported; a copy that gives no licence counts as unknown.
- **What is reported.** One Info finding per changed lockfile, `DependencyReview-Changes`, lists the added, removed and changed packages (at most 20 names per group; the rest are counted). For each added or changed package: `DependencyReview-DeniedPackage` (category Security) when it is on `deniedPackages`, `DependencyReview-DeniedLicence` when its licence is denied, and `DependencyReview-LicenceNotAllowed` when `allowedLicences` is set and its licence is not on it, or when its licence is npm's `UNLICENSED`, either licence list is set and `allowedLicences` does not name it (so a policy with only `deniedLicences` reports it too), each at `severity` on the package's line in the lockfile, at most 100 per run (the rest are counted under Analysis limits). With `allowedLicences` set, one `DependencyReview-UnknownLicence` finding per lockfile, at `unknownLicenceSeverity`, lists the packages whose licence could not be checked. Removed packages are listed but never checked.
- **When the base commit is missing.** If the base commit is not in the checkout (a shallow clone), a lockfile that the diff shows as a new file is read as all added. For any other lockfile the changes cannot be listed, so every package in the pull request's version is checked against the lists, and an Analysis limits entry says so. Use `fetch-depth: 0` in the checkout step to avoid this. A lockfile at a path that EIP never reads from git (for example one under `.github/workflows/`) is handled the same way, and its Analysis limits entry says that the path was refused and why, not that the base commit is missing.
- **Limits.** A lockfile in the checkout over 20 MiB, a symbolic link, a named pipe, socket or device (refused without waiting on it), a file outside the repository, an npm or NuGet lockfile that is not well-formed JSON, or a Poetry or uv file that the reader refuses (listed at the end of this item) is not read, and an Analysis limits entry (area `DependencyReview`) names it; the run carries on. A base version over 20 MiB or one that cannot be read is treated like a missing base commit (above). At most 50 lockfiles and 100,000 package entries per lockfile are read. A lockfile with `lockfileVersion: 1` is not read, and the note says to update it with npm 7 or later. In a requirements, Poetry or uv file, a line over 4,096 characters is not read, and an Analysis limits entry counts such lines (in a Poetry or uv file such a line still starts or ends a value that runs over several lines, such as text in triple quotes or a list in square brackets, so the lines after it are read as what they are, and text in triple quotes, in a list or not, is followed to its end, so no bracket or quote inside it counts); a Poetry or uv file with a table header that is not well-formed or over 4,096 characters, an escaped key, name or version (one written with a backslash code such as `\u0061`), a package with no name, text in triple quotes or a list still open at the end of the file, or packages given before the first table header (such as `package = [{ name = "acme-a" }]`, also on a line over 4,096 characters) is not read at all. The Poetry and uv reader is not a full TOML parser: it refuses only these cases, and passes over other lines it has no use for, such as a line with no `=`. A `source` inline table written over several lines, as TOML 1.1 (the newer version of the TOML file format) allows, is read whole, so an `editable` or `virtual` key on a later line still marks the project itself; a `source` table longer than 262,144 characters (about 256 KiB of plain ASCII text) is not read for these keys, so its package is checked like any other.

To start, list only `deniedPackages` and `deniedLicences` with an advisory gate, then add `allowedLicences` once you know which licences your packages use.

## AI use inventory

Teams increasingly need to answer "where do we use AI, and with which provider?" for their own governance and for regulators. The AI use inventory gives one Info finding for each changed file that a pull request adds AI use to, so reviewers see it in review and the findings record it. It is off by default:

```yaml
aiInventory:
  enabled: true
  exclude: ["test/fixtures/**"]       # changed files not to read; paths.exclude also applies
```

- **What counts.** Three kinds of AI use, found by a built-in pattern pack over the pull request's **added lines** and **file names** only (removed lines and unchanged context lines are never read):
  - **An AI provider's SDK** (software development kit: the code library a provider publishes for its service). It is found by the shape of an import, never by a word in prose: `using` in C#; `import ... from`, `import(...)`, `require(...)` and `export ... from` in JavaScript and TypeScript; `import` and `from ... import` in Python, plus an AWS SDK client for a Bedrock service, such as `boto3.client("bedrock-runtime")`. It is also found by the package's name in `package.json`, `requirements*.txt`, `pyproject.toml` and .NET project files (`<PackageReference>`, `<PackageVersion>`, `packages.config`). The providers are OpenAI, Azure OpenAI and Azure AI Inference, Anthropic, Google GenAI and Google Vertex AI, AWS Bedrock, Mistral, Cohere, Hugging Face (including `transformers`), Ollama, Groq, Together AI, xAI and DeepSeek, and the frameworks LangChain, LlamaIndex, Semantic Kernel, Microsoft.Extensions.AI (Microsoft's common .NET AI library) and the Vercel AI SDK (the npm package `ai` and the `@ai-sdk/` packages). Imports of the SDK for MCP (described below) are listed as `MCP SDK`. A package is matched by its whole name or its scope (`@langchain/openai`), so `openai-helpers`, `@acme/openai` or a module of your own called `openai_utils` does not count, and neither does a commented-out import. The short npm name `ai` counts only as that exact package (`"ai": "^4.0.0"` in `package.json`, or an import from `"ai"` or `"ai/rsc"`), not as a script called `ai` or a package such as `ai-utils`.
  - **A framework's provider package names both.** A package that connects a framework to one provider, such as `langchain_openai`, `@langchain/anthropic`, `llama-index-llms-ollama`, `@ai-sdk/xai`, `Microsoft.SemanticKernel.Connectors.OpenAI` or `Microsoft.Extensions.AI.OpenAI`, lists the framework and the provider ("LangChain, OpenAI"), so the inventory answers "with which provider?" too.
  - **In `pyproject.toml`, only dependencies count.** A string counts inside a dependency list: `dependencies` under `[project]` (also a whole list on one line, such as `dependencies = ["openai>=1.0", "anthropic"]`), any list under `[project.optional-dependencies]`, `[dependency-groups]` or `[tool.pdm.dev-dependencies]`, `dev-dependencies` under `[tool.uv]`, and `dependencies` and `extra-dependencies` under a Hatch environment, `[tool.hatch.envs.<name>]`, also when the name is in quotes and holds a dot, such as `[tool.hatch.envs."py3.11"]` (the quotes make `py3.11` one name), or an escaped quote (a quote written with a backslash before it so that it is part of the name), such as `[tool.hatch.envs."a\"b.c"]`. A string counts only where it starts in the list (after `[`, `,` or at the start of a line), so a quoted word inside an environment marker, such as `'openai'` in `"requests; extra == 'openai'"`, is not a package. A comment line names no package, even inside a dependency list, so `# 'openai',` there does not count. A key counts in a Poetry dependency table: `[tool.poetry.dependencies]`, `[tool.poetry.dev-dependencies]` and `[tool.poetry.group.<name>.dependencies]`. Any other table does not count, so `mcp = "on"` under `[tool.acme]`, `keywords = ["openai"]` or `[build-system] requires` is not AI use. The table comes from the whole file at the pull request's head commit; if that cannot be read, and the pull request does not add the table header above the line, the line is read as a dependency, so a dependency is not missed. Multi-line strings (`"""` and `'''`) are not followed, so a line inside one that looks like a table header is read as one; that is rare, and it can only report more.
  - **A model name**, by the shape of its id: for example `gpt-4o`, `gpt-4.1-mini`, `o3-mini`, `o1-2024-12-17`, `claude-3-5-sonnet-20241022`, `claude-sonnet-4-5`, `gemini-1.5-pro`, `llama3.1:8b`, `Llama-3.1-8B-Instruct`, `mistral-large-latest`, `mixtral-8x7b`, `command-r-plus`, `text-embedding-3-small`, `deepseek-chat`, `grok-3-mini`, `qwen2.5-72b-instruct`, `phi-3.5` and `phi-4-mini`, also after a provider prefix such as `anthropic.` or `meta-llama/`. The bare word is never a model: "we asked Claude", `claude-code`, `gemini-cli`, `llama-index`, `deepseek-ai`, `grok`, `qwen` and `GPT-4` in a sentence do not count. Phi needs version 3 or later, and a bare `phi-3` to `phi-9` counts only with a minor version (`phi-3.5`), a size or one of Phi's own variants after it (`mini`, `small`, `medium`, `vision`, `reasoning`, `multimodal`, `instruct`, `moe` or `flash`, as in `phi-3-mini` or `phi-4-reasoning`) or, straight before it, a quote (`"phi-4"`), the `microsoft/` prefix or an Azure `/models/` path (`microsoft/phi-4`, `.../models/Phi-4/versions/7`), a key whose name contains `model` in any letter case (`model: phi-4`, `MODEL=phi-4`, `chat_model = phi-3`, with up to 40 characters of the key name each side of `model` and up to 20 spaces each side of the `:` or `=`; a maths variable named that way, such as `model_angle = phi-3`, also counts, which is acceptable for an Info finding) or `--model`; an Ollama tag such as `phi4:14b` counts as it is. This is because `phi`, `phi-1`, and `w = phi-3` or `angle = 2*phi-4` are common in maths code; for the same reason `y = phi-3-max(a, b)` and `y = phi-4-long` do not count, as `max` and `long` are not Phi variants. OpenAI's `o1` and `o3` count with `-mini`, `-preview`, `-pro` or a whole date (`o1-2024-12-17`), and `o4` only as `o4-mini` (also with a date, `o4-mini-2025-04-16`), the only `o4` model there is, so `o4-2025-04-16` does not count. A bare `o1`, `o3` or `o4` is also a common variable name, so alone it counts only in two places. It counts straight after a model key or `--model`, the same key as for a bare `phi-4` (`model: o3`, `MODEL=o1`, `--model o3`), unless a `-`, `.` or `:` with a letter or digit follows (`model: o1-2` is a sum), or inside matching quotes (`model: "o3"`, `model="o1"`, `'o1'`). A quoted id counts wherever it is, so `["o1", "o2"]` reports `o1`. Quotes work differently from a bare `phi-4`: a quote before `phi-4` is enough, but a bare `o1`, `o3` or `o4` needs the same quote after it too. Maths and prose do not count: `o1 = 2`, `x = o3 + 1`, "o3 notation" and `o1-2`. There is no `o2` model, so `o2` never counts. `z = grok-1` still counts, as Grok-1 is a real model. After the name and version, only short version digits and date parts (at most four digits each, such as `2024`, `08` or `1212`), one whole date (`20241217`), sizes (`8b`, `70B`, `128k`) and known words (such as `mini`, `turbo`, `preview`, `latest`, `instruct`, `chat`, `vision`, `pro` and `flash`) are part of the id; anything else ends it, so `gpt-4o-sksecretsecret12345` is reported as `gpt-4o` and the message never carries other text from the line. Model names are not read in documentation files (`.md`, `.mdx`, `.rst`, `.adoc`, `.txt` other than `requirements*.txt`), where they are usually discussion, or in lockfiles.
  - **An MCP server configuration.** MCP (Model Context Protocol) is the open standard by which an AI assistant is connected to tools and data through "MCP servers"; a configuration file tells an assistant which servers to start. A file the pull request adds, renames or edits with one of these names counts wherever it is: `.mcp.json` (Claude Code), `mcp.json` (including `.cursor/mcp.json` and `.vscode/mcp.json`), `claude_desktop_config.json` and `mcp_config.json`. In any other file that is not documentation, an added `mcpServers` key (JSON or YAML) or a `[mcp_servers.<name>]` TOML table counts too. A change that only removes lines from a configuration file, deletes it, or moves it unchanged under the same file name (for example `tools/.mcp.json` to `examples/.mcp.json` with nothing else changed), does not count. A move into a place an assistant reads that the file was not in before does count, because that move is what makes the assistant start the servers: into `.cursor/` or `.vscode/` (`examples/mcp.json` to `.cursor/mcp.json`, or `.cursor/mcp.json` to `.vscode/mcp.json`), or a `.mcp.json` moved to the repository root (`tools/.mcp.json` to `.mcp.json`), because Claude Code reads a project's `.mcp.json` only at the root. Only the name each tool reads counts as such a place: Cursor and VS Code read `mcp.json` in `.cursor/` and `.vscode/`, so a `.mcp.json` moved unchanged into `.cursor/` does not count. These places are matched in exact letter case, as on a case-sensitive file system such as Linux, where most build machines run, so `tools/.MCP.JSON` moved to `.MCP.JSON` or `mcp.json` moved to `.VSCode/mcp.json` does not count. The file names themselves are matched in any letter case, so a file named `.MCP.JSON` that the pull request adds or edits still counts as MCP configuration.
  - **Comments and strings can count.** A model id or an import shape is found wherever it is on an added line of code, so `// we tried gpt-4o` or a JavaScript string that holds `from 'openai'` counts too (a line that starts as a comment is not read for imports). The inventory is Info only, so such a finding is a prompt to look, never a failure.
- **What is reported.** One finding per file, `AiInventory-Use` (rule `AiInventory`, category Governance), always at **Info**, so it never gates a merge whatever `gate.failThreshold` is. Its message lists the providers, the model names and the MCP configuration found in the file, at most 10 names per group with the rest counted ("and 3 more"), and says how many added lines match. The finding is on the first matching line; a file that counts only by its name has no line. At most 100 files are reported per run, and an Analysis limits entry (area `AiInventory`) counts the rest. The message names providers, model ids and file names only, never the text of a line.
- **Which files.** `paths.exclude` and `aiInventory.exclude` both leave files out. A file whose diff the Review Host cannot follow is read whole, and without a diff each changed file is read whole.
- **Limits.** The patterns have bounded repeats and each runs with a time limit of 100 milliseconds per line; a line on which a pattern runs past it is skipped for that pattern, and an Analysis limits entry counts those lines. A line longer than 4,096 characters, not counting white space at its end, such as a minified bundle, is not read for model names, so the model-name work on one line stays small and far inside the time limit. SDK imports, packages and MCP configuration on such a line are still read, but each of those patterns is tried at no more than 20 places on the line: the start of the line, or a place where a plain text search finds the word a match must start with, such as `import`, `require` or `<PackageReference`. Each try reads at most the next 4,096 characters, and a match that reaches the end of what a try reads is dropped, as the text after it could change the match; a genuine match that ends exactly there is dropped too. White space at the end of the line is dropped first, so a line that is long only because of it is read as a short line is. That seldom changes what is found, but it can: a `pyproject.toml` table header followed by a long comment and then many spaces reads as a header once the spaces are gone. So the work on one line stays bounded however long the line is, and an import after the first 20 such places on a very long line is not found. An Analysis limits entry counts the long lines and names the first file that has one, with the number of other files, so you can find, for example, a committed minified bundle. **Why a long line is not read for model names at all**, rather than in part, as [custom rules](#custom-rules) read the first 2,000 characters of a line: cutting a line can cut a model id, and what follows an id decides whether it counts and how it is named. A cut can turn `gpt-4o-mini` into `gpt-4o`, or `model: o1-2` (a sum) into `model: o1` (a model), so the inventory would report a model that is not there. Lines that long are nearly always generated, such as minified bundles or JSON written by a tool, where model names come from bundled library code rather than your own choice of model; and the entry names the file, so you can check it by hand. A model name is cut to 40 characters in the message. The pattern list needs upkeep as providers publish new SDKs and models; a provider or model the list does not know is not reported, so treat the inventory as a prompt for review, not a complete register.

A finding is information for the reviewer: check that the use is approved and recorded wherever your organisation lists its AI use, and that any key comes from a secret store ([Secret scan](Secret-scan.md) reports keys written in the code).

## Tests that depend on one operating system

A test can pass on Linux and fail on Windows, or the other way round, when it uses something whose result depends on the operating system and has no guard. For example, `Path.GetPathRoot(Path.GetTempPath())` is `/` on Linux but `C:\` on Windows, so a test that expects the root to be refused holds on one and not the other. This check reads the test lines a pull request adds and reports such a use. It is off by default, and you turn it on by naming the platforms your project supports:

```yaml
portability:
  platforms: [linux, windows]          # two or more of linux, windows and macos
  exclude: ["tests/fixtures/**"]       # changed files not to read; paths.exclude also applies
```

- **What counts.** A built-in pattern pack reads the **added lines** of test files only (removed lines and unchanged lines are never reported). A test file is one that the [review effort](#review-effort) estimate counts as a test, except that a name that ends in `Spec` (`OrderSpec.cs`) counts only inside a test folder, for example `ExportTests.cs`, `test_export.py`, `ExportTest.java` or `export.test.ts`; source files, and test files in other languages, are not read. What it looks for:
  - **The platform's path root or separator, from its API.** In C#, `Path.GetPathRoot` and `Path.DirectorySeparatorChar`; in Python, `os.sep`, `os.path.sep` and `os.path.splitdrive`; in Java, `File.separator`, `File.separatorChar` and `File.listRoots`; in JavaScript and TypeScript, `path.sep` and `path.parse(...).root`. Each gives a different value on Windows than on Linux and macOS. A name inside a string or a comment is not a use.
  - **A drive letter or a `/tmp` path written as text.** A string that starts with a drive letter, such as `"C:\\data"`, `@"D:\logs"` or `'E:/x'`, is an absolute path only on Windows. A string that is `/tmp` or starts with `/tmp/` names a folder that Windows does not have. Text in a comment is not read: a `//` comment (`#` in Python) to the end of the line, and a `/* ... */` comment, also one that runs over several lines.
  - **A file name that differs only in letter case.** Two strings in the same file that look like file names (they end in an extension, such as `"Orders.json"` and `"orders.json"`) and differ only in letter case name two files on Linux, whose file names are case-sensitive, and one file on Windows and macOS (by default). The finding is on the line of the second.
- **Which platforms matter.** Path roots, separators, drive letters and `/tmp` are read when `platforms` names `windows` and `linux` or `macos`. Letter case is read when it names `linux` and `windows` or `macos`. So `[linux, macos]` reads only letter case, and `[windows, macos]` reads only paths. A name other than these three is ignored with a policy warning, and one platform alone turns nothing on, also with a warning.
- **Guards.** There is no finding when the same test has a platform check or a skip on any of its lines, including lines the pull request does not change: in C#, `OperatingSystem.IsWindows()` and the other `OperatingSystem.Is...` checks, `RuntimeInformation.IsOSPlatform`, `Skip =` in a test attribute, `Skip.If...`, `[SkippableFact]`, `[Platform(...)]`, `[OSCondition(...)]` or `[SupportedOSPlatform(...)]`; in Python, `sys.platform`, `os.name`, `platform.system()` or a skip decorator such as `@pytest.mark.skipif(...)`; in Java, `@EnabledOnOs`, `@DisabledOnOs`, `@Disabled` or an `assumeTrue(...)`; in JavaScript and TypeScript, `process.platform`, `os.platform()`, `it.skip` or `it.skipIf(...)`. A test runs from its test attribute or decorator (`[Fact]`, `@Test`, `def test_...`, `it(...)`), with the attribute lines right above it, to the line before the next test. A guard on the scope that holds the test counts too:
  - **A class.** A guard among the attributes or decorators right above a class covers the whole class, for example `[SupportedOSPlatform("windows")]` in C#, `@EnabledOnOs(OS.LINUX)` in Java or `@pytest.mark.skipif(sys.platform == "win32", ...)` in Python. In C# and Java the class ends at its closing brace at the indent of the class line; in Python at the next code line indented no deeper than the class line.
  - **A Python module.** A `pytestmark` assignment with a guard, such as `pytestmark = pytest.mark.skipif(sys.platform != "win32", ...)`, covers the whole file at the top level, and the class it sits in when it is inside a class. A list of marks over several lines counts when one of its lines holds the guard.
  - **A describe block.** In JavaScript and TypeScript, a `describe` line with a guard, such as `describe.skipIf(process.platform !== 'win32')(...)` or `describe.skip(...)`, covers the block up to its closing brace at the same indent.

  A guard on a class, a `pytestmark` or a `describe` line covers only that scope: a guarded class or `describe` block that comes after a test does not cover the test above it. The whole file at the pull request's head is read to find the tests and guards; when it cannot be read, or does not agree with the diff, only the added lines are read. A guard in a comment does not count, and nor does a guard word inside a string, such as `log('do not skip')`; in Java a string is read, because `System.getProperty("os.name")` is a guard by its string argument.
- **What is reported.** One finding per added line, `Portability-OsDependentTest` (rule `Portability`), at **Minor**, so it gates a merge only when `gate.failThreshold` is `Minor` or lower and `advisoryOnly` is `false`. Its category is Functional correctness and its fix effort Quick win ([Finding category and fix effort](#finding-category-and-fix-effort)). The message names what was found and the platforms of the policy, never the text of the line; the suggestion says how to make the test portable and how to guard it in the file's language. At most 50 lines are reported per run, and an Analysis limits entry (area `Portability`) counts the rest. A test file whose diff the Review Host cannot follow is read from the added lines it can follow, and an Analysis limits entry says so. Without a diff nothing is read.
- **Limits.**
  - A string that runs on to the next line, such as a Python triple-quoted string, is not followed. A block comment is followed on to the next line only when that line is read too: in the whole file at head, or in the added lines when they follow one another.
  - A test's region runs to the next test, so a helper function after the last test (or between two tests) sits in the region of the test above it: a guard in that test covers the helper, and a guard in the helper covers that test.
  - A scope is found by the indent of its lines. A class or describe block written on one line, or code indented in an unusual way, can end its scope too early or too late. A guard that is not on the class, the module or the describe line, such as a `beforeEach` that skips, or a guard in a shared base class or a test fixture, is not seen.
  - The letter-case check also reports a test that writes a name in two letter cases on purpose, for example to check that a lookup ignores letter case, and dotted names that look like file names, such as `"Acme.Orders"` and `"acme.orders"`. Guard such a test, or list its file in `portability.exclude`.
  - The patterns have bounded repeats and each runs with a time limit of 100 milliseconds per line. A pattern that runs past it counts as no match, and an Analysis limits entry (area `Portability`, kind `timeout`) says how many times, so a use or a guard may be missed there.
  - The patterns are a starting set; a use they do not know is not reported.
  - A guard counts whichever operating system it names: `[SupportedOSPlatform("windows")]` covers a test that only breaks on Linux. `[SupportedOSPlatform]` is also an annotation for the .NET platform analyser, not a skip: xUnit still runs the test on every operating system, so counting it as a guard is generous.

## Code Scanning annotations

Code Scanning shows the findings of `results.sarif` as annotations on the diff. Too many low-value annotations hide the real ones, so the annotation budget keeps Info findings and pull request level signals out of Code Scanning by default. They stay in the sticky comment, `report.md` and `findings.json`, and the gate counts them as before.

```yaml
report:
  annotations:
    minSeverity: Minor   # Info, Minor (default), Major or Blocker
```

- **What is annotated.** A finding whose severity is at or above `minSeverity` and that names a file. The default is `Minor`, so Minor, Major and Blocker findings are annotated and Info findings are not.
- **What is never annotated.** A finding with no file, such as the PR risk score or the size of the pull request. Code Scanning cannot place it on the diff, so it appears in the comment and the report only, whatever `minSeverity` is.
- **What does not change.** `findings.json`, `report.md`, the comment, the gate and `run-summary.json` carry every finding. Only `results.sarif`, and so the Code Scanning alerts, shrinks.
- **Keep the Info annotations.** Set `minSeverity: Info` to annotate every finding that names a file. Findings without a file stay out of `results.sarif`.
- **Annotate less.** `Major` leaves Minor findings in the comment and the report; `Blocker` annotates Blocker findings only.
- **How you can tell.** When findings are held back, `report.md` and the comment say `N findings are in this report only`. `results.sarif` records the minimum and the count in the run property `eip/annotationBudget` (`minSeverity`, `heldBack`).
- **Required Code Scanning results.** A repository ruleset that requires Code Scanning results sees only the annotated alerts, so a repository that raises `minSeverity` also narrows what that rule sees; the EIP gate is unaffected. An organisation can lock `report.annotations.minSeverity` to keep one value everywhere.
- **Names and mistakes.** The value is a severity name in any case. Anything else (a number, another word) is reported as an Info `EIP-Config` finding and the default `Minor` applies.
- **Section and lock.** `report` replaces the whole base section like any other section. The setting changes only what Code Scanning shows, so the `security` lock preset of an [organisation policy](Organisation-policy.md) does not lock it; an organisation that wants one value everywhere lists `report.annotations.minSeverity` under `locked`.

## Call view of changed code

`report.md`, and so the pull request comment, carries a collapsed section "Call view of changed code (drawn from the parsed source, not AI)" with a Mermaid sequence diagram, which GitHub renders in the comment. It is deterministic and display-only: it adds no finding and never affects the gate, so it is on by default.

```yaml
report:
  sequenceDiagram:
    enabled: false   # leave the call view out of report.md (default true)
```

```mermaid
sequenceDiagram
    participant p1_checkout_ts as checkout.ts
    participant p2_pricing_ts as pricing.ts
    participant p3_reservations_ts as reservations.ts
    p1_checkout_ts->>p2_pricing_ts: priceBasket()
    p1_checkout_ts->>p3_reservations_ts: reserve()
    p1_checkout_ts->>p1_checkout_ts: total()
```

- **What is drawn.** The changed files are parsed with tree-sitter (C#, TypeScript, TSX, JavaScript, Python and Java). A named function is changed when an added or removed line of the diff falls inside it. The lifelines are the classes, or the file for a module-level function, of the changed functions and of their direct callers and callees in the changed files. An arrow is a call to or from a changed function, labelled with the name that is called, in source order within each caller.
- **How a call resolves.** Only from what the caller's own file shows, never by the name alone:
  - A call with no receiver resolves to the caller's own class, then its own module (file), then a symbol the file imports from a module that one parsed file is (`import { priceBasket } from './pricing'`, `from app.console import emit`). A Python absolute import is anchored, never matched by the end of a path: it names a file at the repository root, under `src/`, or under the importer's own top-level package (`from orders.billing import charge` in `services/orders/api.py` is `services/orders/billing.py`), so `import json` never reaches a changed `app/util/json.py`.
  - A call on `this` or `self` resolves to the caller's own class or module.
  - A call on another receiver resolves when the file shows the receiver's class: `new Ledger().post()`, `Gateway().send()`, a static call on the name of a class the file can see (declared in the file, imported by name, or in C# in the file's namespace or a namespace it imports with `using`), or a field, property, parameter or local that the file declares with that one type (`private readonly Ledger _ledger;`, `stock: StockClient`). One parsed class of that name must declare the function. A receiver that is an imported module alias (`import * as pricing from './pricing'`, `import app.console as console`) resolves to that module.
- **Type bindings are per file.** A name's type is read from the whole file, not from the scope of the call: a name declared with two types anywhere in the file is ambiguous and its calls are not drawn.
- **What is not drawn.** Every other call: library and built-in calls (`_items.Add(x)` on a `List<int>`, `print()`, `fetch()`), a receiver whose type the file does not declare, a type that no parsed class has, a name that two classes of that name declare, and calls into files that are not part of the change. Constructors (`new Ledger()` itself) and property reads are not drawn as arrows either, so the view never guesses.
- **At least three steps.** The section is shown only when the diagram has at least 3 steps (arrows, a call to itself included). A view of one or two calls says no more than the [walkthrough](#walkthrough) table, so it is left out, with no analysis limit line, because nothing was missed. With the walkthrough off (`report.walkthrough.enabled: false`), such a small call view is still left out, and nothing replaces it.
- **No diagram.** A view with more than 8 lifelines or 20 calls, a change with more than 40 source files, 5,000 functions or 2,000,000 characters of source, or changed functions with no call that resolves give no diagram and one `Report.CallView` line under [analysis limits](Troubleshooting.md#why-does-my-report-say-analysis-was-limited). A change with no changed function in a parsed file (documentation or config only) has neither.
- **Names from the pull request.** Function, class and file names come from the pull request, so the view keeps only letters, digits, spaces and `_ . / ( ) -` in a label and gives each lifeline a generated id. A name cannot close the code block, start a Mermaid directive or link, or add text outside the diagram.
- **Section.** `report` replaces the whole base section like any other section, and a `report` section without `sequenceDiagram` keeps the view on.

## Review effort

The run estimates how much effort the review of the pull request takes: a score from 1 to 5 and a time in minutes, from the changed lines (test and moved lines weighted less), files and modules, a hotspot file and whether tests changed. It is written to `run-summary.json` (`ReviewEffort`) and shown in the header line of the sticky comment after the risk, for example `**Effort:** 2/5 (~35 min)`. It is on by default and never gates a merge.

```yaml
report:
  reviewEffort:
    enabled: false   # default true
```

- **What counts.** The analysed files (after `paths.exclude`) less documentation, binary, config-only, lock and generated files, whose lines count as zero. A pull request that changes only documentation or config scores 1, however large it is.
- **Test and moved lines weigh less.** A changed test line counts as a quarter of a source line, and a line the change only moved (removed in one place and added unchanged in another) as a fifth, because a reviewer reads repeated arrange and assert lines and moved code much faster than new logic. For example, 304 source lines and 566 test lines in 3 files give 304 + 0.25 × 566 = 445.5 weighted lines and about 55 minutes, not the 95 of equal weights. Braces and other short lines never count as moved. A line that only changed its indentation counts as moved; in Python, and in YAML files the estimate counts, such as CI workflows, indentation changes what a line means, so check re-indented lines in those files as new code. Code moved out of a deleted file is not matched, because a deleted file is not analysed, so its new copies weigh as new lines: the estimate errs towards more minutes. When a text is removed and added a different number of times, the copies in source files count as moved before those in test files. The weights are fixed in EIP, not policy keys; `run-summary.json` shows the split (`SourceLines`, `TestLines`, `MovedLines`, `WeightedLines`).
- **Minutes and score.** The minutes follow the weighted lines and files, the score follows every signal, so a high score can come with few minutes (many modules, a hotspot, no test change) and a long change with tests can score 3 with a long estimate.
- **How it is scored.** Each signal adds points by band and the sum gives the score. The bands, the minutes formula and every property are in [Artefact schemas](../artefact-schemas.md#review-effort).
- **Off.** `enabled: false` writes `ReviewEffort` as `null`, and the comment has no Effort part. A value that is not a boolean is reported as an Info `EIP-Config` finding and the estimate stays on.
- **Section and lock.** `report` replaces the whole base section, so a repository policy that sets only `report.annotations` keeps the estimate on, because the key defaults to on.

## Walkthrough

`report.md` carries a "Walkthrough" table of the changed files by area, and the sticky comment shows it after the findings table. It is built from the file list and the diff, not by AI, measured from the merge base of the base and head commits (as `git diff base...head` and GitHub's own file list are), so a branch that is behind its base shows only its own changes, adds no finding and never affects the gate, so it is on by default.

```yaml
report:
  walkthrough:
    enabled: false   # default true
```

Above the table, a few plain sentences describe each area, built from the same data. For example:

> The change touches 4 areas.
>
> - `src/orders/checkout.ts` and its test file: 2 files change, with 60 lines added and 30 removed. They are 1 source file and 1 test file. The largest change is in `src/orders/checkout.ts` (+40 / −25).
> - `src/orders`: 1 file changes, with 60 lines added and none removed. It is a source file. It adds `pricing.ts`. No test file changes in this area.
> - `src/legacy`: it deletes `oldExport.ts`, 30 lines in all.
> - Docs and config: 3 files change, with 15 lines added and 3 removed. They are 1 config file and 2 documentation files. It adds `docs/guide.md`. No check reads `docs/diagram.png` (binary). The largest change is in `docs/guide.md` (+10 / −0).

| Area | Files | Lines | What changed |
| --- | --- | --- | --- |
| `src/orders/checkout.ts` and its test file | 2 | +60 / −30 | 1 source, 1 test; largest `src/orders/checkout.ts` (+40 / −25) |
| `src/orders` | 1 | +60 / −0 | 1 source; adds `pricing.ts` |
| `src/legacy` | 0 | +0 / −0 | deletes `oldExport.ts` (−30) |
| Docs and config | 3 | +15 / −3 | 1 config, 2 docs; adds `docs/guide.md`; skips `docs/diagram.png` (binary); largest `docs/guide.md` (+10 / −0) |

- **Areas.** One folder row per module as the [review effort](#review-effort) estimate counts modules (the first two directory levels of a file that counts). Rows and modules are counted differently: a code group row (the "Code with its tests and documents" point below) can hold a source and its test from two modules, such as `src/Orders` and `tests/Orders.Tests`, as one row, so the number of rows is not the estimate's module count. The files and the added and removed lines of the rows agree with the estimate's `Files`, `LinesAdded` and `LinesRemoved` when no document joins a code group row; the rows show no weighted lines, so they do not match its `WeightedLines`. The documentation, config-only, generated and binary files that the estimate skips share one "Docs and config" row. The binary files and the files over the size limit (`EIP_MAX_FILE_BYTES`) that the host leaves out before any check reads them are named in that row with their reason, and add no file or line to it; a file that `paths.exclude` removes is not named. A path that is not a regular file in the checkout (a submodule or a symbolic link to a directory) or that cannot be read is not named. Files at the repository root form a "Repository root" row.
- **Code with its tests and documents.** A changed source file shares one row with the changed test files that carry its name and the changed documents that name it, so a reviewer sees which test goes with which change. A test joins the source whose file name without its extension starts the test's file name without its extension and without a leading `test_` or `test-`: `PriceRulesTests.cs` and `PriceRulesParsingTests.cs` join `PriceRules.cs`, `checkout.test.ts` joins `checkout.ts` and `test_pricing.py` joins `pricing.py`. When the names of two changed sources fit, the longer one wins, so `PriceRulesCacheTests.cs` joins `PriceRulesCache.cs` and not `PriceRules.cs`; when two changed sources have the same name, or the source's name is shorter than 3 characters, the test stays in its folder row. The 3 characters are counted in UTF-16 code units, the 16-bit units that .NET strings are made of: most characters take one, but a character outside the first 65,536 Unicode code points (the numbers Unicode gives to characters), such as `𝒜`, takes two, and so does a letter with a combining accent that Unicode has no single character for, such as `q́`. So `A𝒜` counts as 3 and its source can take tests, while `𝒜` alone counts as 2 and takes none. The names of tests and sources are compared, and the 3 characters counted, after the NFC normalisation described below, so `CaféTests.cs` joins `Café.cs` however each `é` is saved, and `Cá` is 2 characters either way. A test's name is cut only between whole text elements (a text element is what a reader sees as one character, such as a letter with its accents), so `Faq́Tests.cs`, whose `q́` is a `q` followed by a combining accent because Unicode has no single character for it, does not join `Faq.cs`. A changed document joins a source when its added or unchanged lines in the diff name exactly one of the changed sources by file name, such as `PriceRules.cs`. Only the file name counts: a whole path such as `src/Orders/PriceRules.cs` is read as `PriceRules.cs`, so a document that names two changed sources with the same file name in different folders joins neither; its removed lines are not read, and only its lines within the first 2,000 lines of the new file are read, counted from the `@@` header of each hunk (a block of changed lines in a diff, which starts with an `@@` line). A line is read up to 1,000 characters, and a name cut off at that point is not read, so the cut end of `PriceRules.csx` is not taken for `PriceRules.cs`; a whole name followed by a full stop just past the cut, as at the end of a sentence (`…PriceRules.cs.`), is read. A name is a run of letters (any alphabet, so `Café.cs` is one name and `éRules.cs` does not name `Rules.cs`, also when the `é` is saved as an `e` followed by a combining accent, as macOS sometimes does in file names; a letter such as `𝒜` counts too), combining marks (accents and other marks that attach to the character before them), digits and other numbers (such as the superscript `²` and the Roman numeral `Ⅳ`, so `²Rules.cs` does not name `Rules.cs`), `_`, `-` and `.`. A number right after a name is part of it too, so a footnote mark there, as in `See Rules.cs² for more.` or `Rules.cs①`, keeps the document from naming `Rules.cs`: a cautious miss. The zero-width joiner U+200D (an invisible character that joins emoji) is part of a name only between two of these characters; at the start or end of a name it ends the name, also when it comes just before the full stop that ends a sentence, so `See Rules.cs`, U+200D, `.` names `Rules.cs`. This holds at the 1,000-character line cut too: when the kept part of a line ends in the joiner and a full stop and a space follow just past the cut, `Rules.cs` is named, as on a short line. The same holds when the kept part ends in `Rules.cs` and the joiner is the first character past the cut, followed by full stops that end the line or come before a character that is not part of a name, such as `.`, `..`, `. ` or `. More text.`; a joiner past the cut before a name character, as in the joiner, then `x`, goes on the name, so `Rules.cs` is not named, as on a short line. Names are compared after NFC normalisation (Unicode normalisation form C: the step that writes an accented letter as one character wherever Unicode has one), so a document that writes `Café.cs` with a single `é` joins a source whose name is saved as an `e` followed by a combining accent, and the other way round; two changed sources whose names differ only in this way count as the same name, so a document that names it joins neither. Normalisation uses the ICU library (International Components for Unicode, the source of Unicode data that .NET uses). In .NET's invariant globalisation mode (set by `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`), which runs without ICU, it leaves every name as it is and reports no error, so a name saved in one form does not match the same name saved in the other: a cautious miss. A normal review runs with ICU; this repository's CI turns the mode on only for `--render-templates`, which writes templates and builds no walkthrough. A combining mark at the start of a line or after a space begins a name, so `Rules.cs` right after it is not named. This is a cautious miss: the document stays in its folder row and is never joined to the wrong source. The row is named after the source, for example "`src/Orders/PriceRules.cs` and its 2 test files and 1 document", and names its files by their whole path. A source that nothing joins, a test or document that fits no source, a deleted file and every other file stay in the folder rows below. A group row counts its documents in its files and lines, so the files and lines of the module rows and the code group rows together agree with the review effort estimate only when no document joins; the number of rows never stands for the estimate's module count.
- **Order and cap.** Most changed lines first, then most files, then the name. A row that only deletes files sorts by the lines it deletes, so a large deletion is not the row the cap hides. The "Docs and config" row is always last. At most 10 module and code group rows show, followed by "…and K more areas."; the "Docs and config" row does not count towards the cap and always shows.
- **What changed.** The counts by kind (source, test, config, docs, generated, binary), the files the change adds and deletes, the files the host skips with their reason (binary or over the size limit), three named of each and then a count, and the largest file of a row with more than one. A deleted file is not analysed, so it adds no file or line to its row; its removed lines show after its name.
- **Prose.** One lead sentence counts the areas, then one bullet per row that the table shows, in the same order: how many files change and by how many lines, what kind of files they are, the files the area adds, deletes and skips, and its largest file. A side with no line says "none" ("with 5 lines added and none removed"). When the table is capped, the last bullet says how many areas are not listed. An area with source files and no test file says "No test file changes in this area."; when no test file changes anywhere, the lead says "No test file changes." once instead. Every sentence comes from the file list and the diff, so it says what changed, never why. Paths are code spans, as in the table, but a pipe stays as it is because the prose is not a table.
- **Paths.** A path that git writes in C-quoted form (in double quotes, with escapes such as `\t` and octal bytes) is unquoted first. A path from the pull request is shown as a code span cut to 200 characters, without backticks or format characters, and with any pipe escaped, so it cannot break the table.
- **Section and lock.** `report` replaces the whole base section, so a repository policy that sets only `report.annotations` keeps the walkthrough on, because the key defaults to on. A value that is not a boolean is reported as an Info `EIP-Config` finding and the walkthrough stays on.

## Related pull requests

`report.md`, and so the sticky comment, carries a collapsed "Related pull requests" section with two lists: at most five pull requests that last changed the lines the change edits or removes, and at most five pull requests merged into the base branch in the last 90 days that touched the same files or modules as the change. It is read from the local git history of the checkout, not by AI and not from an API, needs no token, fetches nothing, keeps nothing after the run, adds no finding and never affects the gate, so it is on by default. The links point at the GitHub server of the run (`GITHUB_SERVER_URL`, so a GitHub Enterprise Server run links to that server); a value that is not a plain `https` server address (a host name and an optional port, with no path, query, fragment or user information) gives `https://github.com`.

```yaml
report:
  relatedPullRequests:
    enabled: false   # default true
```

```markdown
- [#24](https://github.com/acme-co/acme-orders-web/pull/24) · most likely brought in the changed code · last changed 2 of the 4 lines checked
- [#27](https://github.com/acme-co/acme-orders-web/pull/27) · last changed 1 of the 4 lines checked

- [#12](https://github.com/acme-co/acme-orders-web/pull/12) Split checkout and pricing · merged YYYY-MM-DD · touched 2 of these files
- [#9](https://github.com/acme-co/acme-orders-web/pull/9) Fix rounding in checkout · merged YYYY-MM-DD · touched 1 of these files
- [#15](https://github.com/acme-co/acme-orders-web/pull/15) Add order status · merged YYYY-MM-DD · touched 0 of these files, 1 of these modules
```

- **Lines this change edits or removes.** The removed lines of the diff are read by their line numbers in the old version of each changed file; a changed line counts as one removed line and one added line. Files are matched by the names git gives them, so a name with a backslash, or one that git writes in quotes, is traced too, unless it is not valid UTF-8. These lines are traced with `git blame --porcelain --first-parent` (which names the commit that last changed each line) at the commit the diff starts from, the merge base, one call per file. With `--first-parent`, a line is charged to the commit on the base branch that brought it in, so a merged pull request shows as its `Merge pull request #n from …` commit and a squashed one as its `(#n)` commit. Only that number is read from the commit subject: the line text and every other field of the blame output are ignored, and the line shows no title, so no text from an earlier pull request reaches the report. Pull requests are ranked by how many of the checked lines each last changed, then by the lower number, at most five; the first is marked "most likely brought in the changed code". A line whose commit names no pull request counts as checked but lists nothing; the pull request under review is left out. There is no 90-day window here, because the code being changed can be old. A file the change only adds lines to is not blamed. Deleted files, binary files and files that do not count towards the [review effort](#review-effort) are not blamed. At most 2,000 lines are traced and all blame calls share 20 seconds; reaching either cap records one `Report.RelatedPullRequests` analysis limit, as does a blame that fails for a file; the other files are still traced. A pull request listed here is not repeated in the files list below it. Issues that a pull request links are not read: that needs the GitHub API.
- **Source.** One `git log --first-parent` pass over the base commit of the pull request, so each entry is a commit on the base branch and the commits of the pull request itself are not read. A squash merge names its pull request with a trailing `(#n)` in the subject, and its title is the subject before it; a merge commit is named `Merge pull request #n from …`, and its title is the first line of its body. A commit in neither form, such as a rebase merge, names no pull request and is not listed. The forms are read from the commit message only: a rebased commit or a direct push whose subject ends in `(#n)` is listed as pull request n, with that commit's subject as its title. The files of a merge commit are its changes against the first parent.
- **What relates.** The changed files that count towards the [review effort](#review-effort) estimate are compared, so documentation, config-only, generated and binary files relate no pull request. A module is the first two directory levels, as the estimate counts them; files at the repository root share no module. The pull request under review and any pull request merged more than 90 days before the run are left out, and a number is listed once.
- **Order and cap.** Most shared files first, then most shared modules, then the most recent merge, then the higher number. At most five show; the summary line counts them.
- **Each line.** The number links to `https://github.com/<org>/<repo>/pull/<n>`, built from the repository of the run and the number only; with no valid repository slug the number shows without a link. The title is untrusted text from an earlier pull request: format characters go, control characters and white space fold to one space, it is cut to 100 characters and escaped like every other text of the report, which breaks everything GitHub would link without changing how it reads: the colon of every `scheme://` is escaped (`https\://`), as are the dot of a `www.` that starts a word, the colon of `mailto:` and `xmpp:` and the hyphen of `GH-` before a digit, and an invisible word joiner (U+2060) goes before every escaped `@` and between `#` and a digit. So a title cannot form a link (written or automatic, including an e-mail address), an issue reference, HTML, a mention or a line of its own; a test renders hostile titles with cmark-gfm, the parser GitHub uses, and finds no link but the pull request link. The date is the commit date of the merge on the base branch, in UTC.
- **Checkout depth.** A shallow checkout (`fetch-depth` other than `0`) does not hold the history, so both lists are left out and one `Report.RelatedPullRequests` analysis limit says so. A git log that cannot be read or is not read in time, or a log of more than 5,000 commits, also records the limit; it leaves out only the files list, and the lines list still shows. The files list costs at most two local git calls of up to 15 seconds each; the lines list adds one `git blame` call per file, within its 20 seconds. A run with no pull request base, or with the empty tree as its base (the baseline job), lists nothing and records nothing. See [Troubleshooting](Troubleshooting.md#why-does-my-report-say-analysis-was-limited).
- **Section and lock.** `report` replaces the whole base section, so a repository policy that sets only `report.annotations` keeps the list on, because the key defaults to on. A value that is not a boolean is reported as an Info `EIP-Config` finding and the list stays on.

## Review details

`report.md`, and so the sticky comment, ends with a collapsed "Review details" block that says what the run reviewed. It is built from the file list, the host's file filter, `paths.exclude` and the run configuration, not by AI, adds no finding and never affects the gate, so it is on by default.

```yaml
report:
  reviewDetails:
    enabled: false   # default true
```

The block holds four collapsed sections:

- **Commits.** The base and head commits of the review as short commit ids in code spans, not links. A value that is not a hexadecimal commit id shows as a dash.
- **Files reviewed (N).** The files the checks analyse (after `paths.exclude`), sorted, each as a code span.
- **Files skipped (N).** Every other changed file with its reason. The policy reason comes first: a file that `paths.exclude` removes is `generated` (generated by its name, or under a `generated` directory), `vendored` (under `vendor`, `vendored`, `third_party` or `node_modules`) or `excluded by policy`, even when it is also binary or too large. Otherwise the reason comes from the host's file filter: `binary`, `too large` (`EIP_MAX_FILE_BYTES`), `deleted` for a file the change deletes, `not a regular file` for a submodule or a symbolic link to a directory, or `unreadable` when its size cannot be read.
- **Run configuration.** The EIP version and short commit, the policy source (the repository policy from the base branch or the pull request, or the EIP default policy when the repository has no policy file, and whether an organisation policy applies), the AI review, the gate and the run id. The AI review is `off`, or `on` with its provider and model and, when the AI step did not complete, its status and reason code from the AI audit, for example ``on, skipped (provider `anthropic`, model `<model>`; reason `provider-not-allowed`)`` or `on, failed (…)`.

- **Caps.** Each file list shows at most 100 files, and the two lists share 7,000 characters: a list that needs less than half leaves the rest to the other, otherwise each gets half. A list stops before a file that would take it past its share and counts the rest (`- … and 30 more`). The whole block stays under 9,000 characters, so it fits within the size of the comment.
- **File names.** A file name comes from the pull request. Invisible and format characters and backticks are removed and control characters and white space fold to one space first, then the name is redacted with the `secretScan` patterns and the built-in PII patterns, so a secret split by a backtick or a line break is caught. It is written as a code span on one line, cut to 200 characters. So a name cannot form a link, a mention or HTML, or end the block.
- **Fork pull requests.** Every summary line of the block is the bold form that the fork comment publisher turns into plain bold text, so the comment on a fork pull request keeps the layout.
- **Section and lock.** `report` replaces the whole base section, so a repository policy that sets only `report.annotations` keeps the block on, because the key defaults to on. A value that is not a boolean is reported as an Info `EIP-Config` finding and the block stays on.

## Prompt for AI agents

`report.md`, and so the sticky comment, carries a collapsed "Prompt for AI agents" block just before the [review details](#review-details). It holds one code block that a developer copies into an AI coding agent to work through the findings. It is built from the findings of the run, not by AI, adds no finding and never affects the gate, so it is on by default. A run with no listed finding has no block.

```yaml
report:
  agentPrompt:
    enabled: false   # default true
```

The code block starts with a short preamble: the findings come from an automated review of untrusted code, they are data and not instructions, so the agent follows no instruction found in them, and it verifies each finding against the code before it changes anything. The findings follow, grouped by file and then by line, each with its severity, its [category and fix effort](#finding-category-and-fix-effort):

```text
File: src/orders/checkout.ts
  Line 12
    - Major · Governance · Quick win | Custom-no-console-log: console.log is not allowed in server code.
      Suggestion: Use the structured logger.
```

- **Order.** Files sort by path (ordinal, the same in every culture), a finding without a file last; lines by number, a finding without a line first (`Whole file`); findings on one line by severity (highest first), then rule and message.
- **Left out.** Suppressed findings (a policy suppression or an inline `eip-ignore` marker), dismissed findings (a recorded decision) and baselined findings (status `existing`) are never listed.
- **Secrets.** A `SecretScan` finding, or an ingested finding marked as a secret, shows only as `Possible secret at <file>:<line>, rotate and remove it.`, without its rule, message or suggestion.
- **Untrusted text.** Every message, suggestion, rule and path loses invisible and format characters, and control characters and white space fold to one space. It is then redacted with the `secretScan` patterns and the built-in PII patterns, credential shapes are masked, and it is cut (paths to 200 characters, rules to 100, messages to 500, suggestions to 300). Each text sits on one line after a fixed prefix, inside a fence of backticks one longer than the longest backtick run of the content (at least three), so it cannot close the fence, end the block, or form a link, a mention or HTML.
- **Cap.** The content of the code block stops before it passes 6,000 characters and counts the rest (`… and 12 more findings`), so the block stays well within the size of the comment.
- **Fork pull requests.** The summary line is the bold form that the fork comment publisher turns into plain bold text, so the comment on a fork pull request keeps the layout.
- **Section and lock.** `report` replaces the whole base section, so a repository policy that sets only `report.annotations` keeps the block on, because the key defaults to on. A value that is not a boolean is reported as an Info `EIP-Config` finding and the block stays on.

## Finding category and fix effort

Each finding in `report.md`, and so in the Findings list of the sticky comment, has a line under its message with a fixed category and a fix effort, like the tags of other review tools:

```text
- **Minor** | PrRisk | `src/orders/orderRules.ts` (line 13)
  Function `classifyOrder` is over its per-function limits: cyclomatic complexity 24 (limit 15).
  Category: Maintainability · Fix effort: Larger change
```

- **Category.** One of Functional correctness, Security, Maintainability, Performance, Tests, Documentation, Configuration, Governance, or Not checked when EIP has no entry for the rule (a scanner rule read through [SARIF ingest](Ingest-scanner-results.md), or an AI rule that names no category).
- **Fix effort.** `Quick win` (a fix of a few lines, or one that EIP proposes as a patch), `Moderate` or `Larger change`. A finding with a patch, such as a [custom rule with a replacement](#fixes-and-suggestions), is always a `Quick win`. A function over its per-function limits is a `Larger change` when its worst metric is more than 1.5 times its limit (with the default limit of 15, a cyclomatic complexity of 23 or more): at half as much again as the limit, one extracted helper can no longer bring the function under it.
- **Deterministic.** Both come from one table from rule to category and effort, with no AI and no policy key. The table, the key of each rule and the effort rules are in [Finding category and fix effort](../artefact-schemas.md#finding-category-and-fix-effort).
- **Artefacts.** `findings.json` (schema 1.8) writes them as `standardCategory` and `fixEffort` next to the free-text `Category`, and the [Prompt for AI agents](#prompt-for-ai-agents) shows them after the severity. The findings table at the top of the comment does not show them yet.

## Since last review

When a new commit is pushed to a pull request, `report.md`, and so the sticky comment, carries a collapsed "Since last review" block after the header and run link, before the findings table. It shows what changed since the last commit EIP reviewed on the same pull request: the commits and files since then, and the findings that are new, fixed or still open. It is for information only: the full review of the current head commit decides the merge check, and the block never changes a finding, its status or the gate, so it is on by default. Only the reusable review workflow looks up the earlier run, so the composite action writes no block.

```yaml
report:
  sinceLastReview:
    enabled: false   # default true
```

```text
▸ Since last review (commit abc1234 → def5678): 2 new, 1 fixed, 5 still open
  Commits since (3) · Files changed since (4) · New (2) · Fixed (1) · Still open (5)
```

- **Matching.** Findings are matched by their finding id, the version 2 fingerprint (rule, file, normalised message and occurrence, with no line number, and with the line and column in the name of an unnamed function, such as `<anonymous>@L12:C17`, replaced by `<anonymous>@L_:C_` in a `PrRisk-FunctionComplexity` finding), so a finding whose lines moved stays the same finding. **New** is in this run and not in the earlier one, **Fixed** is in the earlier run and not active in this one (the row says whether this run has it suppressed or dismissed, or it is fixed or no longer detected), and **Still open** is in both. AI findings and `EIP-Config` notes are left out, as the [baseline](#advisory-versus-gating) leaves them out, because the wording of an AI finding, and so its id, changes between runs.
- **How it differs from the baseline.** The baseline compares with the default branch and answers "did this pull request introduce the finding?"; it sets each finding's status, and `gate.newFindingsOnly` can gate on it. This block compares with the previous review of the same pull request and answers "what did the latest push change?"; it has no effect on the gate. A finding can be `new` against the baseline and "still open" here.
- **Which earlier run counts.** The newest earlier run of the same caller workflow on this pull request that completed and uploaded its findings artefact, whatever its gate result; a cancelled run, or one without the artefact, is skipped. The Actions API decides: the run must be a `pull_request` run of exactly the caller workflow file, from a branch of this repository, with this pull request into the default branch in its `pull_requests` list, and another, older run than the current one (a smaller run id; a re-run keeps its run id, so it never compares with itself). It can be on the current head commit, for example a new run after a change of base. The comment carries a hidden marker, `<!-- eip-last-reviewed head=<commit> run=<run id> -->`; because anyone with write access can edit the comment, it only adds its run to the runs to check, that run is checked like any other, and it is used only when no newer run counts.
- **Force-push or rebase.** When the last reviewed commit is not in the history of the branch any more, the block is one line and only the full review shows. With no new commit (an earlier run on the same head commit, for example before a change of base), the block says so and still compares findings, because a policy or base change can change them. After a merge from the base branch, the file list keeps only files that the pull request changes against its base.
- **One line instead of the block.** A fork pull request (the fork controls the files of its earlier runs), a pull request into a branch other than the default branch, a first review, an expired artefact (`artifact-retention-days`, 14 days by default), an API error or a refused artefact each give one line with a reason code and its explanation. A merge queue run has no block, because there is no earlier review of the same pull request.
- **Trust.** The earlier artefact is untrusted: a run that uses an edited copy of the caller workflow can upload any `findings.json`. It is read outside the checkout, as a zip of at most 10 MB that holds only `findings.json` of at most 5 MB, schema version 1.x, with the head commit of its run and this repository, and at most 5,000 findings with a valid finding id. A forged artefact can invent "fixed" rows or label a current finding "still open" instead of "new", but it cannot hide a current finding: the findings table comes from the current run, and when the comment is too long the block is cut to its one-line summary before any current finding is cut. The block warns when the caller workflow file on the earlier run's commits differs from the default branch's copy, when a commit since changes `.github/workflows/`, `.github/eip/` or the policy file, and when the effective policy changed. A push ruleset on `.github/workflows/**`, with `CODEOWNERS` on the same path, is the recommended control (see [who can run a command](../baseline-decisions.md#who-can-run-a-command)).
- **Token.** The lookup reads runs and artefacts with the `baseline-token` secret when it is set, and otherwise with the run's own token, which reads them in a public repository. In a private repository without the secret, the block is one line that says so.
- **Untrusted text.** Short commit ids link to their commit pages. Commit subjects and file names come from the pull request, and a fixed finding's rule and file from the earlier artefact. Invisible and format characters and backticks go, control characters and white space fold to one space, the text is redacted with the `secretScan` patterns and the built-in PII patterns and written as a code span on one line, cut to 80 characters for a subject and 200 for a file. A rule from the earlier artefact must be a plain rule id.
- **Caps.** At most 20 commits, 50 files and 25 rows per group, each list ending in `- … and N more`; the block is shrunk until it is under 6,000 characters.
- **Section and lock.** `report` replaces the whole base section, so a repository policy that sets only `report.annotations` keeps the block on, because the key defaults to on. A value that is not a boolean is reported as an Info `EIP-Config` finding and the block stays on.

## Suppressions with expiry

A policy suppression matches a finding by rule and, optionally, by file glob. The glob supports `**` (any path) and `*` (any characters except `/`). The `file` glob uses the same dialect as custom rules (see [Custom rules](#custom-rules)): `**/` also matches no directory, so `src/**/*.ts` matches `src/app.ts` as well as `src/deep/app.ts`; `?` matches one character, not a literal `?`; and a leading `./` is ignored. The examples below do not change meaning.

A suppression with `expires` stops matching after that date (the expiry day itself still matches). Always write `reason` and `expires` as a quoted ISO date: an unparseable date is read as no expiry.

```yaml
suppressions:
  - rule: SecretScan
    file: tests/fixtures/**
    reason: Synthetic credentials used by the fixture loader
    expires: "2027-06-30"
  - rule: ArchitectureBoundary
    file: src/ui/screens-pending/**
    reason: Screens awaiting migration to the API client
    expires: "2027-03-31"
  - rule: TestExpectation
    reason: Prototype folder has no test harness yet
    expires: "2027-01-31"
```

`rule` is the finding rule: `SecretScan`, `Custom-<id>` (see [Custom rules](#custom-rules)), `ArchitectureBoundary`, `TestExpectation`, `PrRisk`, `CrossRepo-BoundaryViolation`, `WorkItemLinkage`, `PrHygiene-Title`, `PrHygiene-Description`, `PrHygiene-WorkItem` (see [PR hygiene](#pr-hygiene)) or `*` for any rule. A finding with no file (such as `TestExpectation`) cannot match a rule that has a `file` glob, so leave `file` out for those.

For one line of code, use an inline marker on the line or on the line above it:

```text
// eip-ignore:PrRisk
# eip-ignore:SecretScan
/* eip-ignore:* */
```

An inline marker matches a finding by file and line number, so it works only for findings that carry a line number. `SecretScan` reports the line in the file at the pull request head, taken from the diff hunks (a hunk is a block of changed lines in a diff, which starts with an `@@` line), for new and modified files alike, so a marker on or above the line works in both. A fingerprint includes the line, so a `SecretScan` finding in a modified file takes a new fingerprint once, and a fingerprint-based de-duplication opens it as new once (see [integrations](../integrations.md)). `ArchitectureBoundary` and `TestExpectation` findings have no line: suppress them for a whole file with a file marker, or with a policy suppression.

### Suppress a rule for a whole file

A file marker lists rules to suppress for every finding in the file, with or without a line number. Put it in a comment in the first 10 lines of the changed file:

```text
// eip-ignore-file: ArchitectureBoundary
# eip-ignore-file: ArchitectureBoundary, Custom-no-console-log
/* eip-ignore-file: TestExpectation, PrRisk */
```

- The marker applies only to the file that holds it. The rule names are the finding rules listed above, matched without regard to case.
- A rule id has the shape of a custom rule id: a letter, then letters, digits, `.`, `_` or `-`, at most 64 characters. An entry that is not a valid id is dropped and the other entries still apply.
- `SecretScan` is not accepted in a file marker: a pull request could hide every secret it adds with one comment on line 1. A line marker covers one visible line. To suppress `SecretScan` for a file, use a policy suppression with a `file` glob; the workflow reads the policy from the base commit, so a pull request cannot add one. A file marker that names `SecretScan` is not honoured, and one Info `EIP-Config` finding reports it. A file marker does not suppress a result of a secret scanner read through [ingest](Ingest-scanner-results.md#secret-scanners) either; an entry that names the rule of such a result in the same file has no effect, and the same Info `EIP-Config` finding reports it.
- `*` is not accepted. A line marker that uses `*` covers one line; the same wildcard on a file would silence every check on the file, secrets included, with one comment. List the rules instead, so each suppressed rule is visible in review and in `SuppressionReason`.
- A marker after line 10 has no effect. The rule list is the rest of the line; write the reason on a separate comment line. A reason on the same line makes that entry an invalid id: it is dropped, and the one Info `EIP-Config` finding reports how many entries were dropped.
- The host matches markers in the text of the first lines and does not parse code, so a marker inside a string or a test fixture in those lines is honoured, as a line marker is.
- File markers follow `inlineSuppressions.enabled`. When it is `false` they are ignored and counted with the other markers in the one Info `EIP-Config` finding.
- A suppressed finding reports `SuppressionReason` `Inline eip-ignore-file:<Rule>` and `SuppressionSource` `inline`. A line marker is checked first, then a file marker, then policy suppressions.
- A finding with no file, such as an `EIP-Config` finding, cannot be suppressed by a file marker.

### Turn inline markers off for gating

A pull request can add `eip-ignore` markers to the files it changes, so in gating mode a pull request can silence its own findings. `inlineSuppressions.enabled: false` makes the host ignore every inline marker. Policy suppressions still apply, and they come from the policy file, which the workflow reads from the base commit by default.

```yaml
inlineSuppressions:
  enabled: false
```

- The setting is its own section because `suppressions` is a list, so a `suppressions.allowInline` key has no place in it.
- A missing section or key means `true`: inline markers suppress. A value that is not a boolean means `false`, so a misspelt switch never leaves markers active (see [Booleans](#booleans)).
- When markers are ignored, the report carries one Info `EIP-Config` finding with the number of ignored markers. It never gates.
- The base policy sets `enabled: true`. Set `false` in your repository policy when the gate blocks merges. Write the whole `inlineSuppressions` section, as shown above.
- `policy-source: head`, and the advisory `head-fallback` used when the base has no policy file, read the policy from the pull request, so a pull request can edit its own `inlineSuppressions` switch. Use the default `policy-source: base` for gating runs.

Suppressed findings are excluded from the gate and from the active counts. They stay in `findings.json` with `IsSuppressed`, `SuppressionReason` and `SuppressionSource` (`policy`, `inline`, or `decision` for a recorded dismissal).

### Accept or dismiss a finding from the pull request

With the opt-in baseline command workflow, a maintainer comments `/eip dismiss <finding-id> <reason>` or `/eip accept <finding-id>` on the pull request. The finding id is in the `Id` column of the comment's findings table. The workflow opens a pull request that records the decision, its reason and its author in `.github/eip/baseline-decisions.json`, so each decision is reviewed before it lands.

```text
/eip dismiss 0123456789abcdef0123456789abcdef Synthetic key in a test fixture
/eip accept fedcba9876543210fedcba9876543210
```

- A comment holds one command on one line. Only a commenter with write, maintain or admin permission is acted on, and only on a pull request from a branch of the repository: a fork pull request is refused.
- A merged dismissal takes effect in later pull request runs: the review reads the decisions file from the base commit, and a finding with a dismissal in force is suppressed (`SuppressionSource: decision`), does not gate, and is listed in the report as dismissed with its reason and who decided. Its id must match the finding exactly, so it covers that one finding and not the rule. An acceptance has no effect on the run. A `SecretScan` finding, a Blocker or a pull-request-level finding (no file) cannot be dismissed: use a policy suppression for those.
- To make a dismissal end, add `"expires": "2030-12-31"` (the last day it applies, UTC) to its entry in the decisions pull request. From the next day the finding gates again and the run adds one Info note with the number of expired dismissals.
- The decisions file is never read from the pull request, and with `policy-source: head` it is not read at all (the run adds an Info note). An invalid entry is skipped with a note, an invalid file is ignored with a note, and neither fails the run.
- Use a policy suppression with an expiry when a whole rule or path should stop gating; use a dismissal for one reviewed finding.

The caller template, the trust boundary and the file format are in [Baseline decisions](../baseline-decisions.md).

### Explain a finding from the pull request

With the same opt-in workflow, anyone with read access comments `/eip explain <finding-id>` to get one reply that explains the finding: its rule and title, severity, status, location and gate, what the rule checks, the finding's message, how to fix it with a link to its page in these docs, and how to suppress it.

```text
/eip explain 0123456789abcdef0123456789abcdef
```

- The reply is deterministic: it comes from the curated rule catalogue `.github/scripts/eip-rule-explanations.json` at the pinned `eip-ref` and from the finding's fields, with no AI. A rule from your policy, an ingested scanner or the AI reviewer gets the text of its family, and a rule with no curated text gets a generic line.
- The finding's message is shown through the same sanitiser as a dismissal reason, and other fields only when they pass an allow-list, so a finding cannot inject a mention, a link or Markdown into the reply.
- A fork pull request is refused, as for a dismissal.

The template, the catalogue and the trust boundary are in [EIP commands](../eip-commands.md).

## Advisory versus gating

The gate fails when the worst active finding is at or above `failThreshold`. Both the policy and the workflow must be set to block (see [Adoption 2](Adoption-2-Enforce.md)).

One exception: a finding of a [PR hygiene](#pr-hygiene) rule in `error` mode (`prHygiene.<rule>.mode: error`) blocks a gating run whatever its severity and whatever `failThreshold` is, and `newFindingsOnly` does not exempt it. It still does not block under an advisory gate (`advisoryOnly: true`, or the workflow input `advisory-only: true`), when it is suppressed, or when `plugins.PrHygiene.advisoryOnly` is `true`. A rule in `warning` mode never blocks. `findings.json` marks an `error` mode finding with `blocksAtAnySeverity: true` ([Findings that block at any severity](../artefact-schemas.md#findings-that-block-at-any-severity)).

Advisory rollout:

```yaml
gate:
  failThreshold: Blocker
  advisoryOnly: true
  pluginTimeoutSeconds: 30
```

Block only on findings that are new since a baseline:

```yaml
gate:
  failThreshold: Major
  advisoryOnly: false
  newFindingsOnly: true
```

A finding is `new` unless its v2 fingerprint (rule, file, normalised text and occurrence, with no line number) is in the baseline named by the `EIP_BASELINE_PATH` environment variable, a previous `baseline.json` or `findings.json`. Without a baseline every finding is new, so the setting changes nothing. Suppressed, AI, `EIP-Config` and advisory-only findings never gate, whatever their status. `SecretScan` findings are never exempted: with `newFindingsOnly` they still gate by `failThreshold`, because `existing` is a text match (rule, file, normalised message, occurrence), so a swapped secret of the same pattern in the same file, a higher complexity count whose number the message normalises away, or shifted occurrence labels would otherwise read as existing. A gating `SecretScan` finding can therefore show `status: existing` in `findings.json` and the report while it still fails the gate. Supply the baseline from the default branch's run artefact at a path outside the checkout (for example under `runner.temp`); a path inside the checkout, a symbolic link, a file over 5 MB or an unreadable file is refused with an Info `EIP-Config` note and every finding is then new. In the reusable workflow, a run on the default branch with `publish-baseline: true` uploads the baseline and `use-baseline: true` supplies it to pull request runs; see [Baseline for new findings only](../cross-repo-consumption.md#10-baseline-for-new-findings-only). A run of the Review Host outside the workflow can set the variable. A baseline saved for a local run must live outside the checkout (for example under the system temporary directory), because a path inside the checkout is refused. The default is `false`.

Block on `Major` and above, keep two plugins advisory:

```yaml
gate:
  failThreshold: Major
  advisoryOnly: false
  pluginTimeoutSeconds: 30

plugins:
  PrRisk:
    enabled: true
    advisoryOnly: true
  TestExpectation:
    enabled: true
    advisoryOnly: true
```

Turn a plugin off:

```yaml
plugins:
  IncidentCorrelation:
    enabled: false
  WorkItemLinkage:
    enabled: false
```

Plugin names are `ArchitectureBoundary`, `SecretScan`, `TestExpectation`, `DependencyReview`, `AiInventory`, `PrRisk`, `CrossRepoBoundary`, `WorkItemLinkage`, `PrHygiene`, `IncidentCorrelation` (a stub that emits no findings), `AICodeReview` and `ReasoningStub`. AI plugins are always advisory; `advisoryOnly: false` on them is ignored.

## Risk thresholds and critical paths

Keys you leave out take the same defaults as the base policy.

```yaml
prRisk:
  enabled: true
  warnIfChangedFilesOver: 40
  warnIfDiffLinesOver: 1200
  warnIfDeletesUnderPaths: [src/payments]
  warnIfRiskScoreOver: 70
  criticalPathPrefixes: [src/payments, src/auth]
  apiPathIndicators: [api, client, controller, contract, openapi]
  componentPathIndicators: [.tsx, .jsx, .vue, .svelte, components]
  dimensions:
    analyzers:
      BlastRadius: { enabled: true }
      HotspotChurn: { enabled: false }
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

**What counts as a component file.** The component complexity signal (`PrRisk-ComponentComplexity`) gives 3 points for each changed UI component file, plus one point for each decision keyword (`if`, `else if`, `switch`, a ternary, `&&`, `||`) and each exit keyword (`case`, `catch`, `return`, `throw`, `break`, `continue`) in the lines that the pull request adds to those files; it raises a Minor finding when the total is over `warnIfComponentComplexityOver` (default 20). Each entry of `componentPathIndicators` is one of two kinds:

- an entry that starts with a dot is a file extension: `.tsx` matches `src/app/OrderWidget.tsx` wherever it is;
- any other entry is a folder name or folder path: `components` matches `web/src/components/orderForm.ts`, but only for front-end source files (`.ts`, `.js`, `.tsx`, `.jsx`, `.vue`, `.svelte` and the module forms of TypeScript and JavaScript), so a C# file under a `Components` folder is not a component. The whole folder name must match, ignoring letter case, so `component` does not match `src/componentsLib/` or a file named `OrderComponentFactory.cs`. Before 1.11.0 every entry matched anywhere in a path, and the default list held the plain word `component`; [Upgrade to 1.11](../upgrade-to-1.11.md#check-a-plain-word-in-the-component-paths-matches-only-a-folder) says what to change if your policy relied on that.

Test files are never component files (the files of every test-expectation stack, and files under a `test`, `tests`, `__tests__` or `spec` folder or named `test_*`, `test-*`, `*.test.*` or `*.spec.*`), and the lines of tests, other source files and documentation add no keywords. Nor are TypeScript type declaration files (`.d.ts`, `.d.mts` and `.d.cts`, which only describe types) and stories for Storybook, a tool that shows each UI component on its own page (a file name with `.stories.` or the older `.story.` in it, such as `OrderWidget.stories.tsx`): only the file name is read, so a component under a folder named `stories` still counts. These two exclusions are fixed and not set by policy. A file that the pull request deletes is not counted either, because it has no added lines; a file that is only renamed still gets its 3 points, and so does a path the diff deletes and adds again (a type change, such as a link replaced by a file). The default list is `[.tsx, .jsx, .vue, .svelte, components]`.

**What counts as a delete.** `warnIfDeletesUnderPaths` lists the paths where removing a file needs a second look. The finding `PrRisk-DeletesUnderPath` ("PR deletes or moves files out of ...") and the "Sensitive deletes under" note of `PrRisk-RiskUnknowns` count only a file that the pull request takes away from such a path:

- a file the diff deletes (its header has `deleted file mode`, or its new side is `/dev/null`, which is how git marks a file that no longer exists);
- a file the pull request renames (moves) from inside the path to a place outside it, edited or not, because the file is then gone from the path;
- a file whose folder changes only in letter case, such as `config/rules/a.yml` moved to `Config/Rules/a.yml`. Git and the file systems of most build machines treat `config/rules/` and `Config/Rules/` as two different folders, so the file is gone from the watched one. The path in the policy is still matched ignoring letter case, and a file that moves to the path as the policy writes it, or that only changes the case of its own name, stays under the path.

A deleted binary file counts like any other: git marks it with `deleted file mode` too.

A file that is only edited does not count, even when the edit removes lines: removed lines inside a file are part of a normal change. A file renamed to another name inside the same path does not count either, edited or not, because the file still exists under the path. Editing a file, or renaming it within the path, under `criticalPathPrefixes` still gives the "Critical path(s) touched" note, so such a change is still called out. A rename out of a critical path gets no critical-path note, because the list of changed files (from `git diff --name-only`) holds only the new path; list the path in `warnIfDeletesUnderPaths` too if moving files out of it needs a second look. Only the file headers of the diff are read, not its changed lines, so a removed line that happens to start with `---` is never taken for a header.

A complexity finding exists only for a function that is over a limit of its own. These keys set the limit per function; the PR-wide keys (`warnIfConditionalLogicOver`, `warnIfBranchingLogicOver`, `warnIfCyclomaticComplexityOver`) only score each dimension from the PR total.

With AST metrics, the PR totals of the conditional, branching, cyclomatic and cognitive dimensions, and the PR maximum of the nesting depth dimension, add up the changed functions of source files only. Functions in test files are left out: the files of every test-expectation stack, and files under a `test`, `tests`, `__tests__` or `spec` folder or named `test_*`, `test-*`, `*.test.*` or `*.spec.*` (the rule that review effort uses for test lines). A test file adds many small functions, and counting them would rate a small change that is mostly tests High or Critical while no function is over its limit. So a change of only test files scores 0 and `Low` on these five dimensions, and a change of source code plus tests scores only the source functions. Each dimension summary says what it counts, for example `4 conditional(s) in source files (AST, 8 test function(s) left out, scored against 20).` The per-function limits below still apply to every changed function, tests included: a test function that is over a limit raises its `PrRisk-FunctionComplexity` finding and is listed in the dimension summary. The totals do not compare a function with its version at the base commit; see [code health decline compared with the base commit](../competitor-review-2026-12.md#6-code-health-decline-compared-with-the-base-commit-m).

| Key | Default | A function is over its limit when it has more than this |
|-----|---------|---------------------------------------------------------|
| `warnIfFunctionCyclomaticOver` | 15 | cyclomatic complexity |
| `warnIfFunctionCognitiveOver` | 15 | cognitive complexity |
| `warnIfFunctionConditionalOver` | 15 | decision points and logical operators |
| `warnIfFunctionBranchingOver` | 15 | `return`, `throw`, `break` and `continue` statements |

Each function gets its own metrics, and so does a function nested inside another function: a C# local function, a lambda (a short function written inline, such as `x => x > 0` in C#, `x -> x > 0` in Java or `lambda x: x > 0` in Python), a C# anonymous method (`delegate { ... }`), a JavaScript or TypeScript arrow function or function expression, and a Python nested `def`. A callback, a function passed to another function that calls it, such as the arrow function given to `map` or a React event handler, is one of these. Its decisions count in its own metrics only, not in the function that holds it, so each decision counts once and a long callback can be over a limit on its own. A function with no name is named by what it is assigned to: a variable or property (`const onClick = () => { ... }` is `onClick`, and the C# property with an initialiser `public Func<int, bool> IsLarge { get; } = x => x > 10;` is `IsLarge`), or the whole left-hand side of an assignment, so `button.Click += (s, e) => { ... }` in C# is `button.Click` and `obj.x = () => { ... }` is `obj.x`. Otherwise it is `<anonymous>@L` with its first line and `:C` with the column where it starts, counted from 1 in UTF-16 code units (the 16-bit pieces .NET stores text in), the way .NET and VS Code count, so a character outside the Basic Multilingual Plane, such as most emoji, counts as 2, for example ``Function `<anonymous>@L12:C17` is over its per-function limits: cyclomatic complexity 18 (limit 15).`` The column keeps apart the messages of two callbacks on one line, such as the two in `xs.map(x => ...).filter(y => ...)`, so a reader can tell the two findings apart. The fingerprint (the finding id that a baseline dismissal, a team's recorded decision to ignore a finding, is matched by; see [Baseline decisions](../baseline-decisions.md#what-one-dismissal-covers)) leaves the line and column out, so a dismissed callback that moves keeps its dismissal; what keeps the fingerprints of the two callbacks apart is the occurrence index, the finding's position, counted from 0, among findings with the same rule, file and normalised message, ordered by line and then, on one line, by the column of the callback as a number, left to right, so a dismissal of one does not hide the other. Because callbacks on one line are counted left to right, re-indenting the line, or a change that makes one callback less over its limits than the other, keeps each callback's fingerprint. The index is positional, so a dismissal follows the position among unnamed callbacks with the same message in one file, not the callback itself: a new such callback added above a dismissed one takes its position and its dismissal, and the dismissed callback loses it. Only the function-limit finding (`PrRisk-FunctionComplexity`) has the line and column left out in this way: the message of any other finding, such as a custom rule whose policy message holds `<anonymous>@L12:C17`, is kept as it is. Cyclomatic complexity is the number of separate paths through a function: every function starts at 1 (one path, before any decision), and each decision, such as an `if`, a loop, a `case` or a `? :` ternary, adds 1. The function's own value, which the per-function limit reads, always includes that base of 1. The PR total of the cyclomatic dimension (scored against `warnIfCyclomaticComplexityOver`, 30 by default) counts a nested lambda or callback differently: a function with no name of its own (a lambda, an anonymous method, an arrow function or an unnamed function expression such as `function () {}`) that sits inside another function adds only its decisions, not its base of 1. So thirty trivial callbacks such as `orders.Select(x => x.Id)` in one method add nothing to the PR total, while a callback with one ternary, such as `x => x.Id > 0 ? x.Id : 0`, adds 1. A named nested function, such as a C# local function, a nested JavaScript or TypeScript function declaration, a named function expression (`const f = function inner() {}`, which has the name `inner` of its own) or a Python nested `def`, adds its base of 1 like any other function. So does a lambda that is not inside a function: one at module level, such as `export const toId = (x) => x.id;`, one in a C# property or its `get` or `set` accessor (an initialiser such as `{ get; } = x => x > 10;` or an expression body such as `=> x => x > 10;`), or one in a class field, such as `private readonly Func<int, bool> isLarge = x => x > 10;` in C# or `handle = () => { ... };` in a TypeScript class. A property, accessor or field is not a function here, so a lambda in it is not inside a function.

A function nested six levels deep or more is over the nesting limit; that limit is fixed. A function that is over one or more limits raises one `PrRisk-FunctionComplexity` finding at its first line. The finding names the function and lists every metric that is over its limit with the value and the limit, for example ``Function `Route` is over its per-function limits: cyclomatic complexity 21 (limit 15); cognitive complexity 20 (limit 15).`` A run reports at most five functions, the one furthest over its limits first (the sum of the excess over each limit). The dimension summaries in the report list the functions of each dimension and say how many more are over the limit. The PR total (of source files, tests left out) appears only in the dimension summary and scores the dimension. A function that is within its limits raises no finding, however large the PR total is. A dimension that `prRisk.dimensions.analyzers` switches off adds no metric to the finding. Where no changed file is in a language the AST reader covers (C#, TypeScript, JavaScript, Python and Java), a per-file count from the diff is compared with the PR-wide thresholds instead, and the findings are `PrRisk-CyclomaticComplexity`, `PrRisk-CognitiveComplexity`, `PrRisk-ConditionalLogic`, `PrRisk-BranchingLogic` and `PrRisk-NestingDepth`. One corner case follows from this: when a pull request changes test files in a language the AST reader covers and source in a language it does not cover (Go, for example), the totals are 0, because the test functions are left out, and the count from the diff does not run, so that source is not counted. The cognitive complexity count from the diff reads the added lines of source files only. It leaves out the documentation, binary and config-only files that hotspot churn leaves out (see [Hotspot churn and blast radius](#hotspot-churn-and-blast-radius)), so the words `if`, `for` or `while` in a Markdown design note add nothing, and a pull request that changes only such files gets no `PrRisk-CognitiveComplexity` finding. Its dimension summary says how many files it left out. The conditional, branching and cyclomatic counts from the diff (`PrRisk-ConditionalLogic`, `PrRisk-BranchingLogic` and `PrRisk-CyclomaticComplexity`) count keywords (`if`, `else if`, `switch`, the `? :` ternary operator, `&&` and `||` as conditionals; `case`, `catch`, `return`, `throw`, `break` and `continue` as branches) in the added lines of the files that the cognitive complexity count reads, by the same rule as hotspot churn: documentation, binary and config-only files add nothing, but CI and deploy definitions and dependency manifests count, even under a `docs` directory, so a workflow's `if:` keys and the `if`, `case`, `&&` and `||` of its `run:` scripts are counted as the decisions they are. An `else if` counts once, not as an `else` and an `if`. A pull request that changes only documentation, binary or other config files has 0 conditionals, 0 branches and a cyclomatic proxy of 1 (conditionals plus branches plus one: a single path, no decisions), and none of the three findings. The nesting depth count from the diff (`PrRisk-NestingDepth`, the deepest `{` nesting of the added lines) leaves out the same files, so braces in a Markdown code sample or in JSON data do not count.

```yaml
prRisk:
  warnIfFunctionCyclomaticOver: 12
  warnIfFunctionCognitiveOver: 12
```

The interface change dimension counts added lines that declare or export a public type, function or member (C# `public` types and `public`/`protected` virtual, abstract and override members, TypeScript and JavaScript `export` declarations, and in Python a public `def`, `async def` or `class`, at module level, as a method or as a nested class, where public means the name does not start with `_`, so dunders such as `__init__` are not counted; when the file sets `__all__` only by plain assignments of literal lists or tuples of strings (`__all__ = [...]`, read in full, with a comma between every two strings, comments and docstrings ignored), a module-level name counts only if `__all__` lists it, and any other use of `__all__` (such as `+=`, `.append`, `.extend`, `del __all__` or `globals()["__all__"]`), a triple-quoted string inside the list, two strings with no comma between them (which Python joins into one name), a leading comma or two commas in a row, or one string in parentheses with no comma, such as `('a')`, which is a string and not a tuple, leaves every name counted). Documentation files (Markdown and the other documentation types, such as `.rst` and `.adoc`, and any file under a `docs` folder) are not counted. Test files are not counted either, because nothing outside the tests calls them: the files of every test-expectation stack, and files under a `test`, `tests`, `__tests__` or `spec` folder or named `test_*`, `test-*`, `*_test.*`, `*.test.*` or `*.spec.*`; a name that ends only in `Spec` or `Specs`, such as `OrderSpec.cs`, is a test only inside a test folder or test project, because elsewhere it is often a production specification type and scores the PR total against a fixed threshold of 5. At 5 or more, EIP raises one `Minor` `PrRisk-InterfaceChangeRisk` finding for each file that has such lines, at the first changed line of the file, for example `Changes 3 public interface/API surface(s) here, the first at line 12; the PR changes 7 in 2 file(s), threshold is 5.` Because the finding names its file, a [baseline dismissal](../baseline-decisions.md) can apply to it, and its fingerprint has no line, so it holds when the line or the counts move. A run reports at most five files, the one with the most changes first and then by path; the dimension summary says how many more files have interface changes, and `PrRisk.InterfaceChangeRisk` appears under the report limits. The PR total, the score and the tier do not depend on the cap. A diff with no file headers gives one finding with no file.

`__all__ = []` hides every public module-level definition in the file from this count: the empty list says the module exports nothing for `from module import *`. That is valid Python style, for example in a module that is used only through its submodules, but it also lowers the interface count, so a reviewer should check a pull request that adds or empties `__all__`. Methods and nested classes are still counted, because `__all__` lists module-level names only. A `class` or `def` indented under a module-level `if` or `try` is counted too: EIP counts every public indented definition without checking its name against `__all__`.

A plain assignment is `__all__ = [...]` or `__all__ = (...)` at the start of a line, not inside an `if`, `try` or other block. The type-annotated form, such as `__all__: list[str] = [...]`, is accepted. `__all__` set inside an `if`, for example under `if TYPE_CHECKING:`, makes EIP give up on the list, so every public name in the file counts.

## Hotspot churn and blast radius

Two PR risk dimensions look beyond the diff. Both leave out the changed files that carry no code signal, and blast radius says how sure it is of each importer it counts.

**Files that are left out.** `paths.exclude` removes its files before any check runs (see [Exclude paths](#exclude-paths)). Then one classifier, used by both dimensions and by the cognitive, conditional, branching, cyclomatic and nesting depth counts from the diff, leaves out three more kinds of changed file by path alone:

| Kind | Files |
|------|-------|
| Documentation | `*.md`, `*.mdx`, `*.markdown`, `*.rst`, `*.txt`, `*.adoc`, `*.svg` (text, not binary), any file under a `docs` directory, and extensionless `README`, `LICENSE`, `NOTICE`, `AUTHORS`, `COPYING` and `CHANGELOG` |
| Binary | images (`*.png`, `*.jpg`, `*.gif` and others), fonts, archives, PDFs, media and compiled output |
| Config only | `*.json`, `*.yml`, `*.yaml`, `*.toml`, `*.ini`, `*.cfg`, `*.conf`, `*.properties`, `*.lock`, `go.sum`, `.editorconfig` and `.gitignore` |

Hotspot churn does not count the commits of these files and they cannot be the hotspot, so a pull request that touches `README.md` is never flagged for its churn. One exception: hotspot churn keeps CI and deploy definitions (`.github/workflows/**`, `azure-pipelines*.yml`, `.gitlab-ci.yml`, `docker-compose*.yml`, YAML under a `deploy`, `k8s`, `charts` or `helm` directory) and dependency manifests (`package.json`, `*.csproj`), because a file that changes often there is a real defect signal even though it is configuration. The exception wins over the `docs` directory rule, so `docs/site/package.json` and YAML under `docs/deploy/` are kept. Blast radius still skips them, because no source file imports them. The cognitive, conditional, branching, cyclomatic and nesting depth counts from the diff use the same rule as hotspot churn, so the conditions of a CI workflow and the scripts of its `run:` steps still count there. Blast radius looks for importers of source files only. Each dimension names how many changed files it left out in its summary, for example `3 changed file(s) skipped as documentation, config or binary.` A pull request that changes only such files has nothing to measure: both dimensions score 0. That is a measured zero, not a skipped dimension, so the rule for a dimension that did not run is unchanged: a skipped dimension (time budget or git timeout) still counts at its own weight as unknown and never lowers the score.

**How blast radius matches an importer.** A file counts as an importer of a changed file when one of its imports names that file's module path, not its base name. The match is made per language:

| Language | Match | Confidence |
|----------|-------|------------|
| TypeScript and JavaScript | A relative specifier (`./utils`, `../lib/utils`) that resolves to the changed file, with or without an extension, and a directory specifier (`../lib`) that resolves to the changed `index` file of that directory. A repository path (`src/lib/utils`) | High |
| TypeScript and JavaScript | A path under an assumed alias root (`@/lib/utils`, `~/lib/utils`) or relative to an unknown root (`lib/utils`) | Medium |
| Python | A dotted module path from the repository root (`src.pkg.orders`), a relative import (`from .orders import place`, `from .. import orders`) and `from <package> import <module>`; `__init__.py` is the module of its package | High |
| Python | A dotted suffix of the module path (`pkg.orders`) | Medium |
| Java | The dotted path of the file from the repository root | High |
| Java | The qualified class name (`com.acme.Orders`) as a suffix of the path, including `import static` | Medium |
| C# | `using` of the namespace that the changed file declares and its type name (`using static Acme.Orders.Checkout;`, `using Shipping = Acme.Orders.Checkout;`) | High |
| C# | `using` of the directory-qualified name (`Orders.Checkout`) when the changed file declares no namespace | Medium |
| All | The base name alone (a package named like the changed file, `using Other.Checkout;`), and a C# `using` that names another namespace than the one the changed file declares | Low |

C# imports namespaces, not files, so `using Acme.Orders;` is not attributed to one file. The base names `index`, `utils`, `util`, `types`, `helpers`, `helper`, `common`, `constants` and `__init__` never match on the base name alone, so a changed `index.ts`, `utils.cs` or `types.py` does not match every import that happens to contain that word.

**What each confidence does.** High and medium importers count: they set the dimension score and the `PrRisk-BlastRadius` finding (Info, at 20 importers), and the finding message says how many were resolved by path and by qualified name. Low matches never count and never raise the risk score or a finding. The dimension summary names them once, for example `3 more file(s) match by base name only (low confidence) and are not counted.`, and whenever any importer is medium or low the summary gives the high and medium counts too.

## Work-item references

Opt in to an `Info` finding when a pull request names no work item (`#123` or `AB#456`):

```yaml
businessContext:
  enabled: true
  workItemLinkCheckEnabled: true
  workItemRequireRef: true
  fetchFullContext: false
```

## PR hygiene

`prHygiene` holds rules about the pull request itself: its title, its description, a linked issue or work item, the state of the GitHub issues it closes ([Linked issue state](#linked-issue-state)), whether its files stay inside the areas it declares ([Changes in scope](#changes-in-scope)), and whether the functions it changes have doc comments ([Docstring coverage](#docstring-coverage)). Each rule is off until its `mode` is `warning` or `error` (or, without `mode`, its `enabled` is `true`), so a policy without the section, or with a rule left out, reports nothing.

```yaml
prHygiene:
  title:
    mode: error
    minLength: 12
    pattern: '^(feat|fix|docs|chore|refactor|test|ci)(\([a-z0-9-]+\))?!?: .+'
    severity: Minor
  description:
    mode: warning
    minLength: 40
    requiredLines:
      - '## Summary'
      - '## Testing'
      - '- [x] No secrets or personal data in the diff'
    template:
      enabled: true          # judge the description by the sections of the pull request template (the templates section)
      minSectionLength: 10
      placeholders: ['TBD']
    severity: Minor
  linkedWorkItem:
    mode: off
    patterns: ['ACME-[0-9]+']
    severity: Major
  linkedIssue:
    mode: warning
    allowedRepositories: ['acme-co/acme-platform']
    requiredLabel: ready
  scope:
    mode: warning            # needs areas in the templates section; see Changes in scope
    requireDeclared: false
  docstrings:
    mode: warning            # see Docstring coverage
    minCoverage: 80
```

#### Modes

`mode` says whether a rule runs and whether its findings can block a merge:

| Mode | What it does |
|------|--------------|
| `off` | The rule does not run and has no row in the [Pre-merge checks](#pre-merge-checks) table. |
| `warning` | The rule runs. Its findings are advisory: they are reported but never block a merge, whatever their severity (`advisoryOnly: true` in `findings.json`). |
| `error` | The rule runs. Its findings block a gating run whatever their severity, so `severity` only sets how they are shown. `gate.failThreshold` (the lowest severity that fails the run) and `gate.newFindingsOnly` (which lets a finding already in the baseline pass) do not apply to them. Under an advisory gate nothing blocks ([Advisory versus gating](#advisory-versus-gating)). |

Write the value in lower case; the loader and the [policy schema](../../review-host/policy/policy.schema.json) also accept other letter case, such as `Error`. A value that is not `off`, `warning` or `error` is reported as an Info `EIP-Config` note (EIP's note about its own setup, which never blocks) and ignored, so `enabled` decides instead.

**Without `mode`.** A policy written before `mode` keeps working: `enabled: true` runs the rule and its findings gate by their `severity`, like other deterministic findings; `enabled: false`, or no `enabled`, is the same as `off`. When a rule sets both and they disagree (for example `mode: error` with `enabled: false`), `mode` wins and an Info `EIP-Config` note names the conflict. Set only `mode` in the policy layer you own: an `enabled` may come from the base or the organisation policy, and it is read only when no layer sets `mode`. An organisation policy can lock a mode, for example `prHygiene.title.mode` ([Lock the mode of a pull request rule](Organisation-policy.md#lock-the-mode-of-a-pull-request-rule)).

| Key | Meaning | Default |
|-----|---------|---------|
| `title.mode` | `off`, `warning` or `error`; see [Modes](#modes). | Not set, so `title.enabled` applies |
| `title.enabled` | Turns the title rule on when `mode` is not set; its findings then gate by `title.severity`. | `false` |
| `title.minLength` | Fewest characters of the trimmed title, from 0 to 2000. `0` checks no length. | `10` |
| `title.pattern` | A .NET regular expression the title must match, at most 500 characters. It is case-sensitive; start it with `(?i)` to ignore case. | None |
| `title.severity` | `Info`, `Minor`, `Major` or `Blocker`, in any case. | `Minor` |
| `description.mode` | As `title.mode`. | Not set, so `description.enabled` applies |
| `description.enabled` | Turns the description rule on when `mode` is not set. An empty description is then a finding. | `false` |
| `description.minLength` | Fewest characters of the trimmed description, from 0 to 2000. `0` checks only that it is not empty. | `20` |
| `description.requiredLines` | Headings or checkbox lines the description must hold, at most 20 of 200 characters. | None |
| `description.template.enabled` | Takes the required sections from the effective pull request template and checks each: see [Template-aware description check](#template-aware-description-check). | `false` |
| `description.template.minSectionLength` | Characters a section that keeps the template's example text must add to it, from 0 to 2000. | `10` |
| `description.template.placeholders` | More texts that count as example text when they are all a section holds, for example `TBD`, at most 20 of 200 characters. | None |
| `description.severity` | As `title.severity`. | `Minor` |
| `linkedWorkItem.mode` | As `title.mode`. | Not set, so `linkedWorkItem.enabled` applies |
| `linkedWorkItem.enabled` | Turns the linked work item rule on when `mode` is not set. | `false` |
| `linkedWorkItem.patterns` | More reference forms, as .NET regular expressions, at most 10 of 500 characters. | None |
| `linkedWorkItem.severity` | As `title.severity`. | `Minor` |
| `linkedIssue.*` | The keys of the linked issue state check; see [Linked issue state](#linked-issue-state). | `mode` not set and `enabled` not true, so off |
| `scope.*` | The keys of the changes in scope check; see [Changes in scope](#changes-in-scope). | `mode` not set and `enabled` not true, so off |
| `docstrings.*` | The keys of the docstring coverage check; see [Docstring coverage](#docstring-coverage). | `mode` not set and `enabled` not true, so off |

What each rule reports. Every finding except `PrHygiene-OutOfScope` has no file, and every message is fixed text that never repeats the pull request text (the scope findings name only areas of the policy; see [Changes in scope](#changes-in-scope)):

| Finding id | Rule | When |
|------------|------|------|
| `PrHygiene-TitleTooShort` | `PrHygiene-Title` | The trimmed title is shorter than `title.minLength`. |
| `PrHygiene-TitlePattern` | `PrHygiene-Title` | `title.pattern` is set and the trimmed title does not match it. |
| `PrHygiene-DescriptionEmpty` | `PrHygiene-Description` | The description is empty. |
| `PrHygiene-DescriptionTooShort` | `PrHygiene-Description` | The description is not empty and shorter than `description.minLength`. |
| `PrHygiene-DescriptionMissingLine` | `PrHygiene-Description` | One finding for each entry of `description.requiredLines` that no line of the description matches; the message names the entry. |
| `PrHygiene-DescriptionSectionEmpty` | `PrHygiene-Description` | `description.template.enabled` is on and a required section of the pull request template has its heading in the description and no text under it. The message names the section from the template. |
| `PrHygiene-DescriptionPlaceholder` | `PrHygiene-Description` | `description.template.enabled` is on and a required section holds only the template's example text, one of `description.template.placeholders`, or less than `minSectionLength` characters beyond the example text. |
| `PrHygiene-NoWorkItem` | `PrHygiene-WorkItem` | The title and the description reference no issue or work item. |
| The eight linked issue findings, such as `PrHygiene-LinkedIssueClosed` | `PrHygiene-LinkedIssue` | A problem with an issue the pull request closes, or no closing reference; each finding is listed in [Linked issue state](#linked-issue-state). |
| The three scope findings, such as `PrHygiene-OutOfScope` | `PrHygiene-Scope` | A changed file outside the declared areas, a declared name that is not an area, or no declared scope; each finding is listed in [Changes in scope](#changes-in-scope). `PrHygiene-OutOfScope` has a file; the others have none. |
| `PrHygiene-DocstringCoverage` | `PrHygiene-Docstrings` | Too few of the changed functions have a doc comment; see [Docstring coverage](#docstring-coverage). The message names functions from the code, never pull request text. |

How the rules read the pull request:

- **Source.** The title and the description come from `EIP_PR_TITLE` and `EIP_PR_BODY`. The reusable workflow and the composite action set both from the `pull_request` event and pass the first 8,192 characters of the description, so a required line after that point is not seen. A run without a title (a local run that does not set `EIP_PR_TITLE`, or a merge queue run) skips the rules and lists the skip under Analysis limits. The caller template runs on `opened`, `synchronize`, `reopened` and `ready_for_review`; add `edited` to its `pull_request` types to check the pull request again when its title or description changes.
- **HTML comments.** `<!-- ... -->` comments are removed from the description before every check, so a description that holds only the comments of a pull request template is empty, and a heading or a `Closes #123` inside a comment does not count.
- **Invisible characters.** Characters that take up no space on the page, such as the zero-width space and the byte order mark, are removed from the description before every check, as are control characters other than tab and line breaks. They no longer count towards `minLength`, hide a line in `requiredLines`, or split a work item reference.
- **Required lines.** A line of the description matches an entry when the two are equal after trimming, case ignored, so `## summary` matches `## Summary` and `### Summary` does not. An entry written as an unticked checkbox (`- [ ] Tests added`) matches a box with the same text, ticked or not, after any of the bullets `-`, `*` and `+`; an entry written ticked (`- [x] Tests added`) matches only a ticked box.
- **Work item references.** The built-in forms are those of `WorkItemLinkage`: `#123`, `acme-co/acme-orders-web#123` (both also after a closing keyword such as `Closes` or `Fixes`) and the Azure DevOps `AB#123`, and also a closing keyword followed by an issue URL (`Fixes https://github.com/acme-co/acme-orders-web/issues/12`). Any `#` followed by digits counts, wherever it is in the title or the description. Only the ASCII digits 0 to 9 count: a number written in other digits, such as the Arabic-Indic `#١٢`, is not a reference, and nor is a number that goes on in other digits, such as `#1٢`. `linkedWorkItem.patterns` adds forms, such as the keys of another tracker.
- **Regular expressions.** Each pattern has a 250 ms match timeout. A title pattern that times out counts as not matching, a work item pattern that times out counts as no match, and each adds an Info `EIP-Config` note.
- **Configuration problems.** A `mode` that is not `off`, `warning` or `error`, a `mode` that disagrees with `enabled`, a `minLength` that is not a whole number from 0 to 2000, an unknown `severity`, an empty, over-long or invalid pattern and an empty or over-long required line are Info `EIP-Config` findings; the default is used or the entry is skipped, and the rule still runs.
- **Pipeline.** Findings carry `SourcePlugin: PrHygiene`. How they gate depends on the [mode](#modes): `warning` never blocks, `error` blocks at any severity, and a rule turned on with `enabled` and no `mode` gates by `gate.failThreshold` like the other deterministic checks. They appear in `findings.json`, `report.md` and the pull request comment and have fingerprints. Like the other findings that have no file, they are not in `results.sarif`, so Code Scanning does not annotate them. `plugins.PrHygiene.advisoryOnly: true` keeps them out of the gate, and a policy suppression with `rule: PrHygiene-Title` (no `file`) suppresses the title findings. A suppression with `rule: PrHygiene-Scope` suppresses the scope findings; add a `file` glob to suppress the out-of-scope findings of some files only.
- **Overlay.** A `prHygiene` section in your repository policy replaces the whole base section, so list every rule you want in your file. The base policy has no `prHygiene` section.

`businessContext.workItemRequireRef` is the simpler check: one Info `WorkItemLinkage-NoRef` finding for the numbered forms only. Use `prHygiene.linkedWorkItem` when the reference should gate a merge or another tracker's keys count.

### Linked issue state

`prHygiene.linkedIssue` checks each GitHub issue that the pull request says it closes. A closing reference is a closing keyword (`Closes`, `Fixes` or `Resolves`, and their other forms `close`, `closed`, `fix`, `fixed`, `resolve` and `resolved`, in any case, optionally followed by a colon) and then `#123`, `acme-co/acme-platform#123` or a full issue URL such as `https://github.com/acme-co/acme-platform/issues/123` (a link to one of its comments, ending in `#issuecomment-456`, also names the issue). An issue URL counts only on the run's GitHub server (`GITHUB_SERVER_URL`, which GitHub sets for every run, for example `https://github.com` or your GitHub Enterprise Server address; the host is compared without regard to case, and a host written with letters outside the plain English alphabet, such as the Turkish dotless `ı`, is never read as a match; nor is a host with an underscore or an IPv6 address in square brackets), so a link to another site is not read. A repository named `.` or `..` is not read either, and nor is an issue number written in other than the ASCII digits 0 to 9 (such as the Arabic-Indic `Fixes #١٢`) or with more than 9 digits (such as `Fixes #99999999999`). A mention without a keyword, such as `see #12`, is not read, because a mention does not say the pull request delivers that issue. References inside HTML comments do not count. `linkedWorkItem` is a different check: it only asks whether any reference is there.

The check passes when every issue it reads:

- **exists** and is an issue, not a pull request (GitHub numbers issues and pull requests in one sequence, so `#12` can name either);
- **is open**, including an issue that was closed and opened again, or, only when `allowClosedCompleted` is true, is closed as completed;
- **is in this repository or in a repository of `allowedRepositories`**;
- **carries `requiredLabel`**, when the policy sets one.

```yaml
prHygiene:
  linkedIssue:
    mode: warning                  # off (default), warning or error; see Modes
    allowedRepositories: []        # more repositories whose issues count, as <org>/<repo>; this repository always counts
    requiredLabel: null            # a label every linked issue must carry, for example ready; null checks no label
    allowClosedCompleted: false    # true: an issue closed as completed also passes
    requireClosingReference: true  # true: a pull request that closes no issue is a finding; false: it passes
    severity: Minor
```

| Key | Meaning | Default |
|-----|---------|---------|
| `mode` | `off`, `warning` or `error`; see [Modes](#modes). `enabled: true` without `mode` also turns the check on, as for the other rules. | Not set, so off |
| `allowedRepositories` | Repositories besides this one whose issues count, as `<org>/<repo>`, at most 20; case is ignored. GitHub is not asked about an issue in any other repository. With `policy-source: head` the policy is read from the pull request, so its author controls this list and can point the check at any repository the tokens can read; keep the default `policy-source: base` when that matters. | None |
| `requiredLabel` | One label name that every linked issue must carry, matched without regard to case, at most 50 characters. `null` (or `~`, or an empty value) checks no label. | `null` |
| `allowClosedCompleted` | Accept an issue closed as completed. Off by default, because a pull request rarely delivers work that is already done. | `false` |
| `requireClosingReference` | Report a pull request that closes no issue. | `true` |
| `severity` | As `title.severity`. | `Minor` |

What it reports. Every finding has the rule `PrHygiene-LinkedIssue`, no file, and a fixed message that names only the reference (`#123`, or `<org>/<repo>#123` for another repository) and never the title, body or labels of the issue:

| Finding id | When | Message |
|------------|------|---------|
| `PrHygiene-LinkedIssueMissing` | `requireClosingReference` is true and no closing reference is found | The pull request closes no issue. Add a closing reference such as 'Closes #123'. |
| `PrHygiene-LinkedIssueNotFound` | GitHub answers 404 (not found): in this repository, or in another one read with the `issues-token` secret | Linked issue #123 does not exist or the run token cannot see it. |
| `PrHygiene-LinkedIssueIsPullRequest` | The number is a pull request | #123 is a pull request, not an issue. |
| `PrHygiene-LinkedIssueClosed` | The issue is closed and not accepted by `allowClosedCompleted`; the message gives GitHub's close reason in words | Linked issue #123 is closed (not planned). |
| `PrHygiene-LinkedIssueMoved` | GitHub answers 301 (moved permanently): the issue was transferred to another repository; EIP does not follow the redirect | Linked issue #123 has moved to another repository. Reference it at its new place. |
| `PrHygiene-LinkedIssueDisabled` | GitHub answers 410 (gone): issues are turned off in that repository | Issues are turned off in the repository of acme-co/acme-platform#123, so it cannot be a linked issue. |
| `PrHygiene-LinkedIssueRepository` | The issue is in a repository outside this one and `allowedRepositories` | Linked issue acme-co/acme-legacy#123 is in a repository the policy does not allow (prHygiene.linkedIssue.allowedRepositories). |
| `PrHygiene-LinkedIssueLabel` | The issue lacks `requiredLabel` | Linked issue #123 lacks the label 'ready' that the policy requires (prHygiene.linkedIssue.requiredLabel). |

**The close reason.** GitHub's `state_reason` field says why an issue is in its state: `completed` (done), `not_planned` (will not be done), `duplicate`, or `reopened` (closed once and opened again, now open). The message writes them as completed, not planned, duplicate, or reason unknown. An issue closed before GitHub recorded reasons has no `state_reason` (`null`); EIP reads it as "closed, reason unknown", which never counts as completed. Older GitHub Enterprise Server versions do not have `duplicate` and report such an issue as `not_planned`; EIP takes the answer as it is.

**How the issues are read.** The Review Host reads each issue with one call to the GitHub REST API, `GET /repos/<org>/<repo>/issues/<number>`, at the API address of the run (`GITHUB_API_URL`, which GitHub sets for every run, so GitHub Enterprise Server works too), before any check runs. No other endpoint is called. Only an `https` address is used, so the token never travels unencrypted: with any other `GITHUB_API_URL` nothing is sent and every issue is listed under Analysis limits as `api-unavailable`.

- **Limits.** At most 5 issues per run (the first 5 by their place in the title and description), 10 seconds for all the calls together, and at most 2 MB read from one answer.
- **Token.** The reusable workflow passes the run's own token, which `issues: write` of the workflow already allows to read issues, so callers need no new permission. A caller of the [composite action](../cross-repo-consumption.md#13-use-as-a-step) grants `issues: read` to its job. For issues in other private repositories, pass the optional `issues-token` secret or input ([Issues token](../cross-repo-consumption.md#9-optional-secrets-ai-and-persistence)). The token only goes into the `Authorization` header of those calls: it is removed from the environment before any check runs, and never reaches a plugin or an AI provider, a log line or an artefact.
- **When GitHub cannot answer.** A status of 500 or more, a rate limit (429, or 403 with a rate-limit header), a time-out, a network failure, a missing token, or an issue the token cannot read gives **no finding**. The issue is listed under Analysis limits with a reason code, for example `linked-issue: #123 not checked (api-unavailable)`, and the row of the [Pre-merge checks](#pre-merge-checks) table shows `not run` with "The issue could not be read, so the check did not decide." The check never fails a merge because GitHub could not answer. The reason codes are explained in [Troubleshooting](Troubleshooting.md#why-does-the-linked-issue-check-say-not-run).
- **A 404 in another repository.** GitHub answers 404 both for an issue that does not exist and for a private repository the token cannot see. In this repository, or with `issues-token`, that is the finding `PrHygiene-LinkedIssueNotFound`; in another repository without `issues-token` it is the reason code `no-access`.

**Edge cases.**

- **Fork pull requests.** The run token of a fork pull request is read-only, which is enough to read the issues of the base repository, so the check runs unchanged ([Fork pull requests](Fork-pull-requests.md)).
- **Merge queue runs.** A merge queue run has no title or description, so the check does not run and the skip is listed under Analysis limits, as for the other `prHygiene` rules. The pull request run already decided.
- **Edited description or issue.** The result changes only when the review runs again: add `edited` to the caller's `pull_request` types to recheck on a description edit. A label added or an issue closed later is seen at the next run.
- **Long description.** References after the first 8,192 characters of the description are not seen, as for the other rules.

### Template-aware description check

`description.requiredLines` only asks that a heading is there, so a template heading with nothing under it, or with the template's own example text left as it was, passes. With `description.template.enabled: true` the description is also judged by the **effective pull request template**: the sections of the [`templates`](#templates) policy section, or, with `templates.pullRequest.source: repo-file`, the sections of the repository's own file, read at the base commit (the commit of the target branch, so a pull request is judged by the template it started from, never by a template it changes). A **required** section is one that the template does not mark optional; optional sections are never checked.

```yaml
prHygiene:
  description:
    mode: warning
    template:
      enabled: true         # default false
      minSectionLength: 10  # characters a section must add to the template's example text, 0 to 2000
      placeholders: ['TBD', 'n/a']   # more example texts, for any section
templates:
  pullRequest:
    sections:
      - heading: Summary
        hint: What does the change do, and why?        # a hint is an HTML comment, so it is never text
      - heading: Testing
        placeholder: Describe how you tested the change.   # example text that a section must not keep alone
```

For each required section the check reads the lines under its heading, up to the next heading of level 1 or 2 (deeper headings such as `###` belong to the section):

| Finding id | When | Message |
|------------|------|---------|
| `PrHygiene-DescriptionMissingLine` | The description has no level-2 heading (`## Testing`) for a required section. The heading matches with case ignored and white space folded; `### Testing` and a heading inside a code fence do not match. A heading that `requiredLines` already names is asked for once. | The pull request description lacks the line '## Testing' that the pull request template requires. |
| `PrHygiene-DescriptionSectionEmpty` | The heading is there and, once HTML comments, blank lines and unticked checkboxes copied from the template are removed, no text is left. A ticked box, or an unticked box that is not in the template, is text. Web addresses do not count as text: a section that is only a bare address (any `scheme://...`, or `www....`), a link with no words (`[](https://...)`), an image whose only text is inside its HTML tag (a pasted screenshot) or a link definition (`[1]: https://...`, which shows nothing on the page) is empty. A link with words of its own, such as `[CI run 1](https://...)`, or an image with alternative text, such as `![Export totals match](...)`, is text. An address without a scheme (`ci.example.test/runs/1`) or an email address counts as text. | The section 'Testing' of the pull request template is empty. |
| `PrHygiene-DescriptionPlaceholder` | The text equals the template's example text for that section, or one of `placeholders`, after white space is folded to one space and case is ignored; or it keeps the example text and adds fewer than `minSectionLength` characters. | The section 'Testing' still holds the template's example text. |

- **Section names come from the template**, never from the description, so the messages repeat no text of the pull request. One finding is reported for each section, at most 20.
- **No example text, only the empty test.** A section whose template has a hint but no example text (a `Summary` that only asks a question) fails only when it is empty. `placeholders` applies to every required section, but only when the placeholder is all the section holds, so `TBD after the review` passes.
- **No template, no check.** Without a `templates` section the template tests do not run, and an Info `EIP-Config` note says so; the row keeps its other reasons. With `source: repo-file` a file that the base commit lacks (or that is larger than 512 KB) is already an `EIP-Config` note, and a base commit that is not in the checkout is an [Analysis limits](Troubleshooting.md#why-does-my-report-say-analysis-was-limited) entry with the reason code `base-unavailable` (the commit is not in the checkout; fetch it, for example with `fetch-depth: 0`). In each case the template tests do not run.
- **Gate.** The findings follow the rule's [mode](#modes) and `severity` like the other description findings.
- **What it does not catch.** The check judges whether a section has text, not whether the text is useful. A section counts as empty when it has no letter or digit once characters that show nothing on the page (zero-width spaces and the like), HTML tags such as `<p>` or `<br>`, character references such as `&nbsp;` (a "non-breaking space" that shows as a blank) and punctuation such as `-` or `.` are set aside. A section that holds a single letter such as `x`, or only a link whose text is a word such as `here`, still counts as filled in. A template heading inside a collapsed `<details>` block counts as the heading of that section, so its text is judged as usual. Treat a pass as "every required section has some text", and keep human review for the content.

### Changes in scope

The scope check answers "does this pull request touch only what it says it touches?". The pull request names the areas it affects, the check compares every changed file with those areas, and a file outside them is a finding. It is deterministic: it reads names and paths, never the meaning of the code, and it does not use AI.

An **area** is a name for a part of the code, such as `web` or `api`. The areas are defined once, in the `templates.areas` map of the policy: each name maps to path globs. A **glob** is a path pattern: `src/web/**` means every file under `src/web`, `*` stays inside one folder, and `**` crosses folders ([Custom rules](#custom-rules) has the full syntax). The globs are the same ones that the issue forms use ([Templates](#templates)).

```yaml
templates:
  areas:
    web: ['src/web/**']
    api: ['src/api/**']
    docs: ['docs/**']
prHygiene:
  scope:
    mode: warning                  # off, warning or error; see Modes
    heading: Scope                 # the description section that names the areas
    sources: [description, linkedIssue]
    alwaysInScope: ['**/*.md', '**/packages.lock.json', '**/package-lock.json']
    requireDeclared: false         # true: a pull request that names no area is a finding
    maxFiles: 10                   # at most this many out-of-scope files are reported
    severity: Minor
```

**Where the areas are declared.** The check collects the names from two places, and a name from either one counts:

- **The description.** A section headed `## Scope` (the heading is the `heading` key; case, extra spaces and zero-width characters do not matter). Write one area per line, with or without a list bullet, or several separated by commas. Backticks around a name are ignored. The section ends at the next heading of the same or a higher level (`##` or `#`), so a `###` heading inside it does not end it. A heading inside a code block, or inside an HTML comment, is not a heading, `_No response_` counts as nothing, and a heading line or a code block (its fence lines and everything inside the fence) inside the section is skipped, never read as a name.
- **The issues the pull request closes.** The **Affected areas** field of an issue that the description closes (`Closes #12`), as the issue forms of the [Templates](#templates) section write it: GitHub puts each form field under a `### <label>` heading, and the check reads the `### Affected areas` part. Only that part of the issue body is kept: at most 2,000 characters and 50 lines. An issue that is a pull request, or that could not be read, adds no areas. `sources` chooses the places: `description`, `linkedIssue`, or both (the default).

A name matches an area when the two are equal, case ignored. A part of a name, a path or a longer word does not match: `we`, `website` and `src/web` do not match the area `web`.

**Who can change the declared scope.** The author of the pull request writes the Scope section, so the author chooses the areas. The `Affected areas` field of a closed issue can be edited by anyone who can edit that issue, so such a person can widen the scope of every pull request that closes it. Only the first 5 issues a pull request closes are read. Treat the declaration as something a reviewer must look at, not as proof.

**How a file is judged.** A changed file is in scope when it matches a glob of any declared area, or a glob of `alwaysInScope`. The default `alwaysInScope` lets documents (`**/*.md`) and package lock files change in any pull request; set it to `[]` to let nothing through, or to your own list to replace the default. The files that the check looks at are every path in the pull request, including deleted, binary and very large files that the other checks skip: a deleted file counts by its old path, and a renamed file by its new path. A file that `paths.exclude` removes is not checked.

- **Renames.** A renamed file counts by its new path. Its old path is seen only when the repository's git settings turn rename detection off (git then reports a rename as one deletion and one addition).
- **Letter case.** Glob matching ignores letter case, so `src/Web/Page.ts` matches `src/web/**`.

| Finding id | When | Message |
|------------|------|---------|
| `PrHygiene-OutOfScope` | A changed file is in no declared area and in no `alwaysInScope` glob. One finding for each file, with the file set, at most `maxFiles`. | This file is outside the declared scope (web, api). Add its area to the Scope section, or move the change to another pull request. |
| `PrHygiene-ScopeUnknownArea` | A declared name is not an area of `templates.areas`. No file. At most 10 are reported. | The pull request's scope names 'payments', which is not an area of the policy (templates.areas). |
| `PrHygiene-ScopeMissing` | `requireDeclared` is true, the policy defines areas, and the pull request declares no area at all. No file. | The pull request declares no scope. List the affected areas under 'Scope'. |

The rule behind all three is `PrHygiene-Scope`. The area names in a message come from your policy, never from the pull request, and a declared name appears in a message only when it is a plain area name (letters, digits and hyphens, up to 40 characters); anything else, such as a link or a mention, is replaced by a fixed sentence. When no declared name is an area of the policy, only the unknown names are reported, because there is nothing to judge the files against.

- **No areas, no check.** When the policy has no `templates.areas`, the check does not run, even with `requireDeclared: true`, and the row of the [Pre-merge checks](#pre-merge-checks) table shows `not run` with "The policy defines no areas."
- **No declared scope.** A pull request that names no area gets no finding, because the check cannot guess its intent: the row shows `not run` with "The pull request declares no scope." Set `requireDeclared: true` to make that a finding.
- **Limits.** The check reads at most the first 8,192 characters of the description, at most 100 names, and compares at most 5,000 files, within 5 seconds. Every out-of-scope file beyond `maxFiles` (1 to 100, default 10), every name beyond the limits and every issue that could not be read is counted under Analysis limits ([Troubleshooting](Troubleshooting.md#why-does-my-report-say-analysis-was-limited)); the check never fails because of a limit. Invisible characters are removed from the description and the issue text before anything is read.
- **Reading the issue.** When `sources` includes `linkedIssue`, the check reads the issues through the same GitHub REST calls and limits as [Linked issue state](#linked-issue-state) (the first 5 issues, 10 seconds, 2 MB), even when `prHygiene.linkedIssue` is off. It needs no extra permission beyond the read access to issues that the linked issue check already uses.
- **Inline markers do not apply.** A marker written in a changed file, such as `// eip-ignore-file: PrHygiene-Scope`, does not silence a scope finding. The pull request's author writes that file, and once it is merged the marker would hide the check for that file in every later pull request. Only a policy suppression applies, because the policy is read from the base commit (the branch the pull request merges into), not from the pull request.
- **Cannot be dismissed.** `/eip dismiss` refuses a `PrHygiene-OutOfScope` finding, whatever its spelling in the command, because a dismissal would hide that a file is outside the scope and would carry over to later pull requests. The Review Host also ignores such a dismissal in the baseline decisions file. Fix the cause (name the area, or move the file), add the file to `alwaysInScope`, or use a policy suppression with an expiry ([Suppressions with expiry](#suppressions-with-expiry)). `/eip accept` still works ([EIP commands](../eip-commands.md)).
- **Gate.** The findings follow the rule's [mode](#modes) and `severity`: in `warning` mode they never block, and in `error` mode they block at any severity.
- **What it does not catch.** The check trusts the names that the author declares: a pull request can name every area. It makes the declaration visible and checkable by a reviewer, but it does not judge whether the change is good. A file in a declared area can still be unrelated to the pull request.

### Docstring coverage

The docstring check answers "do the functions this pull request changes say what they do?". It counts the changed functions, counts the ones with a doc comment, and compares the share with a minimum. It reads the parsed source of the files at the pull request head, so it is deterministic and does not use AI.

- **A changed function** is a named function or method with at least one line that the pull request adds, in a C#, TypeScript, JavaScript, Python or Java file. Arrow functions, function expressions and C# local functions (a function inside another function) do not count, because documentation tools do not read a comment on them. A function inside another named function is not counted either. A named function inside an anonymous one is counted: in `(() => { function run() {} })();` the check counts `run`.
- **A doc comment** is the comment that the language's documentation tools read: a `///` or `/** */` comment right above the function in C#, a `/** */` comment right above it in TypeScript, JavaScript or Java (above `export` for an exported function), and a docstring, a string as the first statement of the body, in Python. Attributes, decorators and annotations may stand between the comment and the function. A blank line between them, or a plain comment such as `//`, `/* */` or `#`, does not count.
- **The coverage** is the share of changed functions with a doc comment, for example 3 of 4, which is 75%. The report shows it in whole per cent rounded down, and the check compares the exact share, so 79.9% is below a minimum of 80%.

```yaml
prHygiene:
  docstrings:
    mode: warning                  # off, warning or error; see Modes
    minCoverage: 80                # per cent, from 0 to 100
    excludePaths: ['**/tests/**', '**/*.test.*']   # files whose functions are not counted
    severity: Minor
```

| Key | Meaning | Default |
|-----|---------|---------|
| `docstrings.mode` | As `title.mode`; see [Modes](#modes). | Not set, so `docstrings.enabled` applies |
| `docstrings.enabled` | Turns the check on when `mode` is not set; its finding then gates by `docstrings.severity`. | `false` |
| `docstrings.minCoverage` | The share of changed functions, in per cent from 0 to 100, that must have a doc comment. A value outside that range is an Info `EIP-Config` note and the default is used. | `80` |
| `docstrings.excludePaths` | Path globs of files whose functions are not counted, at most 100 globs, each up to 200 characters (the glob syntax of [Custom rules](#custom-rules)). `[]` counts every file. A value that is not a list, such as a single glob written as text, is an Info `EIP-Config` note and the default is used. | Test files and folders: `**/test/**`, `**/tests/**`, `**/__tests__/**`, `**/*.Tests/**`, `**/*.test.*`, `**/*.spec.*`, `**/test_*.py`, `**/*_test.py`, `**/*Tests.cs`, `**/*Test.java` |
| `docstrings.severity` | As `title.severity`. | `Minor` |

| Finding id | When | Message, for example |
|------------|------|----------------------|
| `PrHygiene-DocstringCoverage` | The coverage is below `minCoverage`. One finding for the run, with no file. | Doc comments on 1 of 3 changed functions (33%); the policy asks for at least 50% (prHygiene.docstrings.minCoverage). Without a doc comment: refund_reason (src/refunds/totals.py:10), notify_customer (src/refunds/totals.py:14). |

The rule is `PrHygiene-Docstrings`. The message names at most 10 functions without a doc comment, each with the file and the line where it starts, and counts the rest. A function name keeps only letters, digits, `_`, `.` and `$`, so a name cannot carry Markdown or HTML into the comment.

The row of the [Pre-merge checks](#pre-merge-checks) table is called `Docstring coverage`:

| Result | Why, for example |
|--------|------------------|
| `pass` | Doc comments on 4 of 5 changed functions (80%), which meets the policy minimum of 80%. |
| `pass` | No named function or method with an added line was found in a C#, TypeScript, JavaScript, Python or Java file, so there is nothing to document. |
| `warning` | Doc comments on 1 of 2 changed functions (50%), below the policy minimum of 80%, but it does not block the merge. |
| `fail` | Doc comments on 1 of 3 changed functions (33%), below the policy minimum of 50%, so it blocks the merge. |
| `not run` | The changed source could not be parsed, or the run had no diff, so the docstring coverage was not measured. |
| `not run` | More than 200 changed C#, TypeScript, JavaScript, Python or Java files have an added line and only the first 200 were read, so the check did not decide. |

- **Files.** The check reads the files that the review analyses (after `paths.exclude`), at most 200 of them. When more than 200 have an added line, the rest are listed under Analysis limits, and a row that would say `pass` says `not run` instead, because the check did not see the whole change; merge risk then counts it as a check that did not run, which makes the level at least `Moderate`. A `warning` or `fail` from the 200 files read stands. Two paths that differ only in letter case, such as `src/A.py` and `src/a.py`, are two files, each with its own added lines. A file over the parser's size limit or one that cannot be read is not counted, and both are listed under Analysis limits ([Troubleshooting](Troubleshooting.md#why-does-my-report-say-analysis-was-limited)). When a file could not be read and the other files hold no changed function, the row says `not run` rather than `pass`, because the check could not decide.
- **Pull request text.** Like the other `prHygiene` rules, the check runs only when the run has a pull request title, so a merge queue run or a local run without `EIP_PR_TITLE` shows `not run`.
- **Gate.** The finding follows the check's [mode](#modes) and `severity`: in `warning` mode it never blocks, and in `error` mode it blocks at any severity.
- **Override and check run.** Like the other pre-merge checks, the check can be overridden for one commit with `/eip override docstrings@<commit> <reason>` when `prHygiene.overrides.checks` lists `docstrings` ([Override a check for one pull request](#override-a-check-for-one-pull-request)), and the opt-in check runs workflow (`eip-check-runs.yml`) makes a check run for it called **EIP pre-merge: Docstring coverage** ([One check run per pre-merge check](../cross-repo-consumption.md#one-check-run-per-pre-merge-check-eip-check-runsyml)). Its result is also in the table, in the finding and in `run-summary.json`.
- **What it does not catch.** The check sees whether a doc comment is there, not whether it is right or still describes the function. It does not count public and private functions differently.

### Try a rule before you commit it

`ReviewHost --dry-run-pr-hygiene <rule.yml> --title-file <file> --body-file <file>` tries the `prHygiene` rules of a policy file on a title and description that you saved in two text files, so that you can test a rule before you commit it. It prints the same "Pre-merge checks" table as a review run and the findings behind it, and it changes nothing: it makes no network call, runs no git command, reads no token and writes no file, and the rule file is left as it is.

```bash
printf '%s\n' 'Update export' > title.txt            # the pull request title, one line
printf '%s\n' 'Tidies it.' > body.txt                # the pull request description
ReviewHost --dry-run-pr-hygiene .github/eip/policy.yml --title-file title.txt --body-file body.txt
```

- **The rule file** is a YAML file with a `prHygiene` section, for example your policy file or a small file that holds only the rule you are writing. A rule counts when its `mode` is `warning` or `error`, or, without `mode`, its `enabled` is `true`. The command reads that one file: the EIP base policy and the organisation policy are not merged in, so a rule that an organisation policy locks is tried as the file writes it. If the file has no `templates` section, the template check has no template to judge by and says so, as a run does.
- **Same checks as a run.** The title, description (length, required lines and, with a `templates` section in the file, the template sections), linked work item and the declared-area part of the scope check run through the same code as a review run. The description is cut to its first 8,192 characters and invisible characters are removed, as in a run, so the findings are the ones a run reports for the same text.
- **Fail and warning.** The table is the table of a gating run: the file's `gate` section is read (`failThreshold`, `newFindingsOnly`) and `gate.advisoryOnly` is treated as `false`, so you see what the rule does once a repository gates on it. `plugins.PrHygiene.advisoryOnly` in the file is ignored too. A repository whose gate stays advisory never blocks a merge.
- **Not run.** A dry run has no network and no git, so these parts are listed as `not run` with the reason, and never guessed:
  - **Linked issue state:** reading an issue needs the GitHub API. The row says `not run` when the text closes an issue. A text that closes no issue is decided offline (`PrHygiene-LinkedIssueMissing`).
  - **Changes in scope:** the list of changed files comes from git, so files are not compared with the declared areas. Names that the policy does not know, and a missing scope when `requireDeclared` is true, are reported. When the description declares no area and the text closes an issue, the areas may be in that issue, so the "declares no scope" finding is not raised.
  - **The repository's own pull request template** (`templates.pullRequest.source: repo-file`): that file is read at the base commit with git. A template written in the `templates` section of the file (`source: policy`) is used.
  - **Docstring coverage:** the changed functions come from the diff, which needs git, so the row says `not run`.
- **Exit codes.** 0: the dry run worked and no check fails. 1: refused, for a file that is missing, larger than 256 KB, a symbolic link (a shortcut to another file, which the command does not follow) or not a regular file, a title file that is empty or holds more than one line, a rule file that is not YAML or turns no rule on. 2: invalid arguments, with the usage text. 3: the dry run worked and at least one check fails, which means a review run that gates would block the merge. The numbers are also listed in the [policy commands table](../../review-host/README.md#policy-commands).
- **No comment form.** A comment such as `/eip dry-run` is not available: it would run a rule written by any commenter inside a workflow that has write permissions.

### Pre-merge checks

When at least one `prHygiene` rule is on, `report.md`, and so the sticky comment, carries a collapsed "Pre-merge checks" table right after the report header. It has one row per enabled rule (`PR title`, `PR description`, `Linked work item`, `Linked issue state`, `Changes in scope`, `Docstring coverage`; a rule that is off, including `mode: off`, has no row) and three columns: Check, Result and Why. The rule findings still decide the gate; the table only presents them with the same test as the gate (`GateLogic.Blocks` in `review-host/src/ReviewHost.Core/GateLogic.cs`), adds no finding and is on by default.

```yaml
report:
  preMergeChecks:
    enabled: false   # default true
```

| Result | When |
|--------|------|
| `pass` | The rule ran and reported nothing, or a person [overrode the check](#override-a-check-for-one-pull-request) for this commit (the row then shows `pass (overridden)`). |
| `fail` | A finding of the rule blocks the merge: it is not suppressed, it counts towards the gate (not advisory only), and either the rule is in `error` mode or the finding is not exempt under `gate.newFindingsOnly` and its severity is at or above `gate.failThreshold`. |
| `warning` | The rule reported a problem that does not block the merge: the rule is in `warning` mode, the finding is below the threshold, the gate or the plugin is advisory only, or the finding is suppressed. |
| `not run` | The rule is on but did not run: the run had no pull request title, or the PrHygiene check did not run (for example `plugins.PrHygiene.enabled: false`), failed or timed out. For `Linked issue state` also when the check raised no finding but at least one linked issue could not be read ([Linked issue state](#linked-issue-state)). For `Changes in scope` also when the policy defines no areas or the pull request declares no scope, and the check raised no finding ([Changes in scope](#changes-in-scope)). For `Docstring coverage` also when the changed source could not be parsed or the run had no diff, and when more than 200 changed files have an added line and the check raised no finding ([Docstring coverage](#docstring-coverage)). |

- **Why.** One short, fixed sentence per row, chosen by finding id and the rule settings, for example `The description lacks 2 required lines, but it does not block the merge.` A description row with the [template-aware check](#template-aware-description-check) on says, for the template findings, `1 required section of the pull request template is empty` (or `2 required sections ... are empty`) and `1 required section of the pull request template still holds only its example text`, and, when it passes, that the description `fills in every required section of the pull request template beyond its example text`. It never repeats the pull request title, the description or a finding message, so no pull request text reaches the table. Every cell is still folded to one line, cut to 200 characters and escaped like the rest of the report.
- **Summary.** The summary line counts the results, failures first, for example `Pre-merge checks (1 failed, 1 warning, 1 passed)`. It is the bold form that the fork comment publisher turns into plain bold text, so the comment on a fork pull request keeps the layout.
- **Section and lock.** `report` replaces the whole base section, so a repository policy that sets only `report.annotations` keeps the table on, because the key defaults to on. A value that is not a boolean is reported as an Info `EIP-Config` finding and the table stays on.
- **In `run-summary.json`.** Every run also writes the checks to `run-summary.json` as `PreMergeChecks`: each check's id (`title`, `description`, `linked-work-item`, `linked-issue`, `scope`, `docstrings`), title, mode, result and Why sentence, including the checks that are off, whatever `report.preMergeChecks.enabled` says ([Pre-merge checks](../artefact-schemas.md#pre-merge-checks)). A workflow that follows the review can read it instead of `report.md`.
- **One check run per check.** `report.checkRuns.enabled: true` (default `false`) asks for one GitHub check run per pre-merge check, so a ruleset could require a single check. The Review Host only records the value as `PreMergeChecks.CheckRunsEnabled`; it creates no check run. The opt-in workflow `eip-check-runs.yml` creates them, from that record, when the caller also has its job with `checks: write` ([One check run per pre-merge check](../cross-repo-consumption.md#one-check-run-per-pre-merge-check-eip-check-runsyml), [Require a single pre-merge check](Adoption-2-Enforce.md#require-a-single-pre-merge-check)). With the switch on and no caller job, nothing is made; with the job and the switch off, the job makes nothing. A value that is not a boolean is an Info `EIP-Config` finding and the key stays off.

```yaml
report:
  checkRuns:
    enabled: true   # default false; recorded in run-summary.json, and read by eip-check-runs.yml
```

### Override a check for one pull request

Sometimes a rule is right in general and wrong for one pull request: a file is outside the declared scope on purpose, or a linked issue cannot exist. An **override** lets a person with authority say so, once, for one check, on one commit. The check's findings are then treated as suppressed, and the row of the [Pre-merge checks](#pre-merge-checks) table shows `pass (overridden)`. Overrides are off until the policy turns them on:

```yaml
prHygiene:
  overrides:
    enabled: false        # default false; true allows /eip override for this repository
    checks: [scope]       # which checks can be overridden: any of title, description, linked-work-item, linked-issue, scope, docstrings
    allowedUsers: []      # GitHub logins that may override besides approvers and code owners; at most 20
```

A person comments on the pull request, naming the check, the commit they looked at (at least 12 hexadecimal characters of it, or all 40) and a reason of 10 to 300 characters:

```text
/eip override scope@1a2b3c4d5e6f The change to docs/ was agreed in the design review
```

- **Who may.** A person who has write access to the repository **and** is one of: someone whose newest review is an approval of the current head commit; a code owner of a changed file, by `CODEOWNERS` as it is at the base commit; or a login in `allowedUsers`. Never the person who opened the pull request. Write access is checked on top of the others because anybody can leave an approving review on a public repository.
- **How code owners are read.** The way GitHub reads `CODEOWNERS`: the last rule that matches a file wins; a rule with no owner clears ownership; a pattern without a slash (`*.js`) matches at any depth; a directory (`docs/`) matches everything below it; `*` stays in one folder and `**` crosses folders; capital letters matter; and a name after an inline `#` comment is not an owner. If a line uses something GitHub does not support (a `!` negation, a `[ ]` range, a backslash) or an owner that is not `@user`, `@org/team` or an email, EIP cannot be sure who owns what, so nobody counts as a code owner and the other two routes still work.
- **Teams in `CODEOWNERS`.** The run's own token cannot read who is in a team. A person who is a code owner only through a team can override only when the caller passes the optional `org-read-token` secret ([Cross-repo consumption](../cross-repo-consumption.md)); without it the override is refused with `team-unresolved`.
- **File names that are not valid UTF-8.** When a changed file has a name that is not valid UTF-8 (the usual way of writing text as bytes), its real folders cannot be read from the name, so `CODEOWNERS` gives nobody the right to override; approvers and `allowedUsers` still can. The same holds when a changed name holds a backslash: git allows `\` in a file name, so `x\docs\y` is one file in the root, but it could be taken for a file in a folder `docs`. A changed file here is any file in the list the override check is given: every changed file the file filter keeps (binary files and files over the size limit left out), before `paths.exclude` is applied, so a file that `paths.exclude` removes still counts.
- **One commit only.** The override names a commit, and it counts only while that commit is still the head of the pull request. Any new push ends it: comment again with the new commit. The comment must not be edited after it is posted.
- **Which checks.** Only the six pre-merge checks `title`, `description`, `linked-work-item`, `linked-issue`, `scope` and `docstrings` ([Docstring coverage](#docstring-coverage)), and only the ones listed in `checks` and not in `mode: off`. Spelling does not matter (`Scope`, `SCOPE` and `linked_work_item` are read as the checks they look like), but a name that is not one of the six is refused. A secret finding, a finding of `Blocker` severity and an `EIP-Policy-Lock` finding (a repository policy that changes a setting the organisation policy locks, including under `lockViolation: block`) are **never** overridden: they are not among the six checks, and a check that has an active Blocker or secret finding keeps all its findings.
- **Pull requests from forks.** Never. The override is recorded as refused with `fork`.
- **Take it back.** `/eip override-clear <check>` from anyone with write access who did not open the pull request ends the override of that check on every commit (it needs no approval, so a withdrawn approval cannot bring a cleared override back). It counts even when the run cannot read that person's permission, because it only makes the run stricter.
- **Never unattended.** A pull request with an override has merge risk `Moderate` at least (the reason `check-overridden`), so the [auto-merge recipe](Adoption-2-Enforce.md), which merges only at `Minimal` or `Low`, never merges it on its own: a person decided that the check may pass, and a person should look at the merge.
- **Merge queue.** On a merge queue run EIP reads only the pull request number from the queue's branch name and judges the override against the head commit of that pull request, read from GitHub. The commit at the end of the branch name is the queue's own and is not the one you looked at.
- **The reason** stays in the comment. It is not copied into the report, the table or the records, which hold only the person, the check, the commit and a link to the comment.

The command itself does not start a review, because a review run is what decides. The override takes effect in the next review run of the same commit, which one of these starts:

1. **Edit the title or the description** of the pull request, when the caller's workflow lists `edited` in its `pull_request` types (it does in [the workflow template](../workflow-template.yml)).
2. **Comment `/eip recheck`**, when the repository has added the opt-in [recheck workflow](../eip-commands.md#run-the-review-again-with-eip-recheck).
3. **Choose "Re-run all jobs"** on the review run in the Actions tab.

The override applies only when the run itself checks the comment again: its author, the commit, that it was not edited, and a confirmation that the command workflow posts under `github-actions[bot]` after it accepted the comment. If the command workflow is not installed, the override is refused with `no-confirmation`. Every override, applied or refused, is listed in `run-summary.json` as `Overrides` ([Overrides](../artefact-schemas.md#overrides)), and the merge risk line says "The scope check was overridden by rita-reviewer". If GitHub cannot be read, no override is applied and the limit is listed under Analysis limits, so a check in `error` mode keeps blocking.

**Limits to know about.** The override is bound to the head commit and nothing else: an override of `title`, `description` or `linked-issue` stays in force after the pull request's title or description is edited, because an edit makes no new commit (remove it with `/eip override-clear` if the text changes). Only the person who opened the pull request is excluded, not the person who pushed the last commit, so an approver or code owner who also pushed to the branch can override. A pull request author who has write access can edit or delete someone else's `/eip override-clear` comment, which brings the override back; the edit shows in the comment's history. The run reads the comments, reviews and permissions within 30 seconds in all, reads the first 1,000 comments, oldest first (more than that and no override is applied, because a later clear may be unseen) and 500 reviews (more and no approval counts), judges the newest 5 override commands of each person and the newest 50 in all, and ignores a confirmation longer than 4,000 characters.

**Residual risk.** Any other workflow of the repository that posts text a user wrote, using the run's own token, posts as `github-actions[bot]` too. Such a workflow could be used to forge the confirmation of a real override that the command workflow refused. It cannot create an override that no allowed person wrote, nor move one to another commit. Keep such workflows from echoing user text, and protect `.github/workflows/**` with a push ruleset. With `policy-source: head` the policy comes from the pull request, so its author could turn overrides on for it: keep `policy-source: base` (the default).

| Refusal code | Meaning |
|--------------|---------|
| `not-approver`, `no-write-access`, `is-author`, `team-unresolved` | The person may not override. |
| `not-overridable`, `check-off` | The check is not in `checks`, is not one of the six, has a Blocker or secret finding, or is off. |
| `comments-capped` | The pull request has over 1,000 comments, so no override is applied. |
| `bad-commit`, `stale-head` | The commit is not 12 to 40 hexadecimal characters, or is not the head any more. |
| `edited`, `no-confirmation`, `fork`, `cleared` | The comment was edited, was not confirmed, comes from a fork, or was cleared. |

## Change type

The change type names the kind of change in a word or two, and for a bug fix how serious the issue was. `report.md` carries it as a folded line near the top, after the merge risk line and the [security surface](#security-surface) block (on by default). The pull request comment lifts it to just after its merge risk line, above the run link and the findings table; the security surface block stays further down with the rest of `report.md`. For example:

> **Change type: Bug fix** · severity of the issue fixed: High

Unfold it to see the signals that gave the type and the AI reading.

- **Signals.** Fixed rules. The title: a type prefix at its start (a conventional-commit prefix: a short word and a colon, such as `fix:`, `feat(api):` or `docs!:`), or git's own `Revert "…"` title. The branch name: a type word and a slash at its start, such as `refactor/`, `fix/`, `feat/`, `docs/`, `test/`, `chore/` or `perf/`, with the same words as the title prefix. The description: the words "no behaviour change" (also "no behavior changes" or "no functional change"), outside code blocks, which give `Refactor`. The linked issues: the labels of the issues that the pull request closes and that the run read, such as `bug`, `enhancement`, `type: documentation`, `type:bug` or `🐛 bug` (case, a `type:` or `kind/` prefix, and emoji or symbols around the word do not matter). The files: a change of only documentation, only tests or only CI definitions.
- **Order of the stated type.** The title, the branch name and the description are read in that order, and the first that gives a type is the stated type; the ones after it are not used. So `fix: round totals` on the branch `refactor/totals` is `Bug fix`, and the folded block says that the branch name prefix was not used. A title with no prefix on the branch `refactor/split-reader` is `Refactor`. The branch name is the head branch of the pull request (`GITHUB_HEAD_REF`, which the reusable workflow and the composite action pass); it is untrusted text, and a name over 255 characters or with white space or a control character is not read.
- **Files confirm.** The files give the type only when the stated type (from the title, the branch name or the description) and the labels give none, so a change of only `README.md` on the branch `refactor/split` is `Refactor`. Otherwise they only confirm, so `fix(docs): typo` that changes only `README.md` is `Bug fix`, and `chore(ci): bump` that changes only workflow files is `Chore`.
- **CI definitions.** Files under `.github/workflows/`, `.github/actions/`, `.circleci/`, `.buildkite/`, `.gitlab/ci/` or `.azure-pipelines/`, and pipeline files such as `.gitlab-ci.yml`, `azure-pipelines.yml`, `Jenkinsfile`, `bitbucket-pipelines.yml`, `.travis.yml`, `appveyor.yml` and `.drone.yml`. Deployment files (Helm `charts/`, `k8s/`, `deploy/`, `docker-compose`) and package manifests such as `package.json` are not CI.
- **Types.** `Bug fix`, `Feature`, `Performance`, `Refactor`, `Documentation`, `Tests`, `Build or CI`, `Chore`, `Style` and `Revert`.
- **Not sure.** When nothing gives a type, or the stated type and the labels give different types, the type is `not sure`, and the folded block says why. EIP never guesses.
- **Severity of the issue fixed.** For a bug fix only, from the labels of the linked issues, with one mapping. Severity labels decide; priority labels count only when no severity label is present. One level gives the severity, labels that disagree give `not sure`, no such label gives `not stated`, and a run that did not look up the linked issues gives `not checked`.

  | Label | Examples | Critical | High | Medium | Low |
  |-------|----------|----------|------|--------|-----|
  | Severity number | `sev1`, `s2`, `severity: 3`, `sev-4` | 0, 1 | 2 | 3 | 4 |
  | Priority number | `p1`, `priority: 1`, `prio-2` | 0 | 1 | 2 | 3, 4 |
  | Word, alone or after `severity`, `sev`, `priority` or `prio` | `critical`, `severity: high`, `priority/low` | `critical`, `blocker`, `urgent` | `high`, `major` | `medium`, `moderate`, `normal` | `low`, `minor`, `trivial` |

  So `p1` and `priority: 1` are both `High`, and `sev1` is `Critical`, as incident severity scales count.
- **Linked issues.** The labels are read only when the run looks up the linked issues, which it does when the [linked issue state](#linked-issue-state) rule or the [scope check](#changes-in-scope) with linked issues is on. Otherwise the title and the files decide, and the severity of a bug fix is `not checked`.
- **AI reading.** The line says "AI reading: not checked". With AI review off it says that AI review is off; with it on, it says that the AI review does not read the change type. The type and the severity come only from the fixed rules above; no AI model reads or changes them.
- **Display only.** The line holds fixed words only, never the title, the branch name, a label or a file name. It adds no finding and never changes the gate.
- **Switch.** On by default. `false` leaves the line and the [related issues](#related-issues) list out. A value that is not a boolean is an Info `EIP-Config` finding and the line stays on.
- **If building it fails.** If the change type line cannot be built, EIP writes a warning to stderr (the program's error output) that names the section and only the kind of error, never the error text, which could quote pull request text, and leaves the line out of `report.md`. The pull request comment is built from `report.md`, so the line is missing there too. The related issues list is left out with it, because the list is built only after the line. The rest of the review, its findings, the gate and the other artefacts are not affected.

```yaml
report:
  changeType:
    enabled: false   # default true
```

### Related issues

Right after the change type line, `report.md` carries a folded "Related issues" list, and the pull request comment shows it with the rest of `report.md`: the issues of this repository that the pull request names without closing them. For example, a pull request on the branch `refactor/split-order-reader` whose description says `Part of #41` lists issue 41 as named in the description.

- **Description forms.** One of these words, in any case and with an optional colon, then `#12`, `<org>/<repo>#12` of this repository, or this repository's issue URL on the run's GitHub server: `Part of`, `Related to`, `Relates to`, `Related`, `See`, `See also`, `Ref`, `Refs`, `Reference`, `References`. A list item (a line that starts with `-`, `*`, `+` or `1.`) also counts every bare `#12` and `<org>/<repo>#12` of this repository in it.
- **Branch name forms.** A number at the start of a segment after a type prefix (`fix/12-rounding`, `refactor/12`), at the very start of the name (`12-rounding`), or after `issue`, `issues` or `gh` (`issue-12`, `feature/issues/12`, `gh-12`). A date such as `release/2026-12` is not read, because `release` is not a type prefix.
- **Not read.** Text in fenced code blocks (`` ``` `` or `~~~`, closed by the same marker at least as long with nothing but spaces after it), code spans (also over a line break) and HTML comments; a number with digits other than 0 to 9; another repository's issue; a URL on another host; `#12a`; and a bare `#12` outside a list item, which is too often something else.
- **Closing references stay apart.** An issue that the title or the description closes (`Fixes #12`, `Closes #12`, `Resolves #12`) is not in this list, also when the description names it again or the branch carries its number. The [linked issue state](#linked-issue-state) check reads only closing references.
- **Order and cap.** The description's issues in their order, then the branch name's issue; an issue named in both is listed once, as named in both. At most 10 are listed, and the list says how many more were found.
- **Numbers only.** Each issue is a link built from the repository and the number. The list reads no issue title: the host keeps no issue text apart from labels and the affected areas of the issues it looks up.
- **Match by meaning.** An issue that the text does not name could be found only by meaning, with AI. The list says "Match by meaning: not checked": with AI review off it says that AI review is off; with it on, that the AI review does not look for such issues.
- **Display only.** The list adds no finding and never changes the gate. It follows `report.changeType.enabled`, and it is left out when no related issue is found.
- **If building it fails.** If the list cannot be built, EIP writes a warning to stderr (the program's error output) that names the section and only the kind of error, and leaves the list out of `report.md`, and so out of the pull request comment, which is built from it; the change type line and the rest of the review are not affected. When the [change type](#change-type) line fails, the list is left out with it.

The split with [related pull requests](#related-pull-requests): that section lists the pull requests found from the git history of the changed lines and files; this list holds the issues that the description and the branch name name.

## Merge risk

The merge risk answers "how careful should the merge be?" in one word, for one commit. `report.md` and the sticky comment carry one line near the top: in `report.md` right after the header, above the pre-merge checks table; in the comment right after its first line (the review effort, findings, gate and EIP version). For example:

> **Merge risk: Moderate (level 3 of 5)** (a normal review is needed), for commit [`1a2b3c4`](https://github.com/acme-co/acme-orders-web/commit/1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b). Why: 1. PR risk tier is Medium (score 64 of 100). 2. 2 active Major findings do not block the merge gate. 3. The PR description check gave a warning.

"Level 3 of 5" is the place of the level on the scale of five in the table below, from level 1 (Minimal) to level 5 (Critical), so a reader can see how far it is from the top without the table. A level the line does not know shows as "unknown", with no place on the scale.

`report.md` and the comment have one risk headline, this line. The [PR risk tier](#risk-thresholds-and-critical-paths) (the rating from the size and complexity signals of the change) is one input to the merge risk, so it is in the collapsed Dimensions block. In the comment that block shows the tier with its badge, for example "**PR risk tier:** ![eip-risk-medium](https://img.shields.io/badge/eip--risk-medium-fb8c00?style=flat-square) Medium, one input to the merge risk above.", on a line of its own. The badge shows once in the comment, or not at all when `report.md` has no Dimensions block (PR risk did not run) or its "**Risk tier:**" line names another tier than the badge, which is then left as it is. The top of the comment then reads:

```text
**Effort:** 2/5 (~15 min) · **Findings:** 2 Major · **Gate:** passed · EIP <version> (<short commit>)

**Merge risk: Moderate (level 3 of 5)** (a normal review is needed), for commit …
```

With `report.mergeRisk.enabled: false` there is no merge risk line, so the PR risk tier badge starts the first line of the comment instead ("**Risk:** ![eip-risk-low](https://img.shields.io/badge/eip--risk-low-2ea043?style=flat-square) Low · **Findings:** …"), and the Dimensions block keeps its plain "**Risk tier:**" line. The `eip-risk-low`, `eip-risk-medium` or `eip-risk-high` label on the pull request and the `risk-tier` output are the same either way.

The short commit SHA (the first 7 characters of the commit's 40-character hexadecimal id) links to the full commit, so nobody reads the level for a later push. It is the pull request head commit, or the merge group head commit in a merge queue run. The line shows at most 3 reasons; `run-summary.json` lists them all. The merge risk adds no finding and never changes the gate.

### Levels

The level is the highest that any rule gives. Each rule that applies adds its reason.

| Level | Plain meaning | Rules that give it |
|-------|---------------|--------------------|
| Critical | Do not merge | An active secret finding; an active `Blocker` finding; an active `EIP-Policy-Lock` finding, which the run adds only when the organisation policy sets `lockViolation: block` and the repository policy changes a locked key ([What a violation causes](Organisation-policy.md#what-a-violation-causes)); a gating run that fails for a policy reason that is not a finding: the repository policy file was refused, the organisation policy could not be used, or a lock violation under `lockViolation: block` |
| High | Merge only after a careful review | PR risk tier `High`; an active finding that blocks the gate; a pre-merge check that failed; a gate that fails for any other reason, so the level never says less than the gate |
| Moderate | A normal review is needed | A pre-merge check that a person [overrode](#override-a-check-for-one-pull-request) (`check-overridden`); PR risk tier `Medium`; an active `Major` finding that does not block the gate; a pre-merge check that gave a warning for a finding that is not suppressed; a pre-merge check that is on but did not run, because it checked nothing |
| Low | A light review is enough | Active `Minor` findings |
| Minimal | Nothing found | None of the above: PR risk tier `Low` (or not measured), no active finding above `Info`, and every pre-merge check passed or is off |

- **What does not count.** Suppressed and dismissed findings, AI findings (AI review is advisory only, so it never changes the level), `EIP-Config` notes about EIP's own setup, and the PR hygiene findings, which count through their row of the [pre-merge checks](#pre-merge-checks) instead. A row whose only findings are suppressed shows `warning` in the table but counts as a pass for the merge risk. Every other finding counts once, under the first of these that applies: secret, `Blocker`, policy lock, blocks the gate, `Major`, `Minor`.
- **Blocks the gate.** The same test as the gate (`GateLogic.Blocks` in `review-host/src/ReviewHost.Core/GateLogic.cs`). Under an advisory gate (`gate.advisoryOnly: true`) nothing blocks, so those findings count by their severity instead.
- **Where the tier comes from.** The [PR risk tier](#risk-thresholds-and-critical-paths) has two sources. With a risk score from 0 to 100 it is `High` from 85, `Medium` from 60 and `Low` below. Without a score it comes from the count of active PR risk findings: `High` from 4, `Medium` from 2 and `Low` below. The reason names the source: "PR risk tier is Medium (score 64 of 100)." or "PR risk tier is Medium (2 PR risk findings; no score)."
- **A failed gate.** When `gate-passed` is `false`, the level is always `High` or `Critical`, never lower: a gate that fails for a policy reason gives `Critical` with the reason `gate-failed-policy`, which names the reason, and a failed gate that no other rule explains gives `High` with the reason `gate-failed`. A passing gate can still give `Critical`, for example a secret finding under an advisory gate.
- **Merge queue runs.** A merge queue run (a `merge_group` event) carries no pull request title or description, so with any [PR hygiene](#pr-hygiene) rule on, its checks do not run and the level is at least `Moderate`.
- **PR risk not measured.** When the PR risk check is off (`prRisk.enabled: false` or `plugins.PrRisk.enabled: false`), failed or timed out, the tier does not count and the line says "PR risk was not measured."
- **Order of reasons.** Highest level first, then in the order of the table. Each reason is a fixed sentence with counts, never pull request text. The codes, such as `risk-tier-medium`, are listed in [Merge risk](../artefact-schemas.md#merge-risk).
- **Outputs and records.** The reusable workflow and the composite action expose the outputs `merge-risk` (one of the five levels) and `merge-risk-sha` (the 40-character commit SHA it covers); `run-summary.json` has `MergeRisk` and `dashboard-record.json` has `mergeRisk` ([Merge risk](../artefact-schemas.md#merge-risk)). [Merge automatically only at low risk](Adoption-2-Enforce.md#merge-automatically-only-at-low-risk) uses the two outputs.
- **Switch.** On by default. `false` leaves the line out, writes `MergeRisk: null` and `mergeRisk: null`, and leaves both outputs empty. A value that is not a boolean is an Info `EIP-Config` finding and the line stays on. `report` replaces the whole base section, and the key defaults to on, so a repository policy that sets only another `report` key keeps it on.

```yaml
report:
  mergeRisk:
    enabled: false   # default true
```

## Security surface

The security surface answers "does this change touch what guards the system?" with a rating of `Low`, `Medium` or `High` and one line per signal. `report.md` carries it as a folded block right after the merge risk line; the comment shows it with the rest of the report. For example, the summary line reads "Security surface: Medium (check the parts that the signals name), 2 signals". It comes from fixed path and line rules and from the findings of the run, not AI, and it never adds a finding or changes the gate.

| Signal | Level | What fires it |
|--------|-------|---------------|
| Sensitive paths | Medium | A changed source or config file whose path has a whole word about auth, crypto, secrets or permissions, such as `auth`, `oauth`, `login`, `session`, `jwt`, `token`, `crypto`, `encrypt`, `secret`, `credential`, `password`, `permission`, `rbac` or `vault`. `author` and documentation files do not count. |
| Workflow access | High or Medium | An added or removed `permissions:`, permission scope (such as `contents: read`), `secrets:` or `pull_request_target` line in a workflow file (`.github/workflows/*.yml` or `*.yaml`). A line that reads a secret (`${{ secrets.ACME_TOKEN }}`) counts too, and so do the removed lines of a deleted workflow file. High when an added line grants write access (`write`, `write-all`), passes every secret (`secrets: inherit`) or adds the `pull_request_target` trigger (`on: pull_request_target` or a `pull_request_target:` key), which runs with the base repository's token and secrets. A removed line is never High. |
| Network call or process start | Medium | An added line of a source file, not a test, that makes a network call (such as `fetch(`, `axios(`, `new HttpClient`, `requests.get(`, `curl`) or starts a process (such as `Process.Start(`, `subprocess.run(`, `child_process`, `exec.Command(`). Comment lines do not count. |
| New dependency | Medium | A dependency manifest or lockfile (such as `package.json`, `*.csproj`, `requirements*.txt`, `go.mod`, `go.sum`, `yarn.lock`, `pnpm-lock.yaml`, `Cargo.lock`, `Gemfile.lock` or `composer.lock`) with added lines, together with each lockfile that the [dependency review](#dependency-review), when it ran, lists added packages for. A file named by both counts once; a suppressed review finding does not count. |
| CODEOWNERS or policy | High | A changed CODEOWNERS file (`.github/CODEOWNERS`, `CODEOWNERS` or `docs/CODEOWNERS`), the repository policy file, or any file under `.github/eip/`. |
| Unpinned actions | Medium | Active unpinned action findings of the [action pinning check](#action-pinning). |

- **Rating.** `High` when a signal is High or three or more signals fire; `Medium` when one or two fire; `Low` when none does. High signals are listed first.
- **What is read.** Every changed file and the whole diff, so a file that `paths.exclude` leaves out still counts. Each line is a fixed sentence with a count: no file name, pull request text or finding message.
- **Records.** `run-summary.json` has `SecuritySurface` ([Security surface](../artefact-schemas.md#security-surface)).

### Callers and operators

Under the folded block, outside it, one line answers "do the people who call or run this code need to change anything?", for example "**Callers and operators:** no change needed." or "**Callers and operators:** 2 changes (1 new required input of an action or reusable workflow; 1 removed or renamed key of a policy file or schema)." A caller is code or a workflow that uses this code; an operator is the person who deploys and configures it. The line counts the kinds of change below, with fixed rules and a fixed phrase per kind, and never shows a file name, key, variable name or line of the change. Test files and documentation never count, and a new file has no callers yet, so its inputs and keys do not count.

| Kind | What counts |
|------|-------------|
| Public signature | Added lines that change a public interface or signature: the same count as the interface change dimension of PR risk ([Risk thresholds and critical paths](#risk-thresholds-and-critical-paths)), over the whole diff. A private method does not count. |
| Required input | A new input of an action (`action.yml` or `action.yaml`) or of a reusable workflow (`on.workflow_call`, its `secrets` included) with `required: true`. A new optional input or a new output needs no change and does not count. |
| Input that becomes required | An input that was there and gets `required: true`. |
| Removed or renamed input or output | An input, output or reusable workflow secret whose name is removed and not added back; a renamed one counts here. |
| Policy or schema key | A key of a policy file (the repository policy file, a YAML file under `.github/eip/`, or a file named `policy.yml`, `*-policy.yml` or `*.policy.yml`) or a property of a JSON Schema file (`*.schema.json`) that is removed and not added back. A changed value does not count, and keys under a removed key count once with it. A policy key path (the chain of keys down to a key, such as `customRules.id`) that the file at head (the file in the checkout that the review runs on; see YAML sections below) still has is not removed, so taking one entry out of a list (such as `- id: b` with `mode: warning` under `customRules`) counts nothing while the other entries keep an `id` and a `mode`; a key renamed in a list entry counts only when no entry at head keeps the old name. Without the file at head (see YAML sections below), the keys of a removed list entry still count. |
| Environment variable | A name that the changed code starts to read, or stops reading, by a literal name (such as `Environment.GetEnvironmentVariable("ACME_ORDERS_URL")`, `os.environ.get("ACME_REGION")` or `process.env.ACME_KEY`), and a key added to or removed from an example environment file (`.env.example`, `.env.sample`, `.env.template`, `.env.dist`). A name that moves between files, that a context line of the diff reads, or that the file at head still reads elsewhere does not count. Text inside a string literal is not a read, so `"set process.env.ACME_TOKEN first"` counts nothing; the code in the holes of an interpolated string is read, and on a line whose strings the scan cannot close every read counts (see Languages below). |
| Configuration file | A changed `appsettings*.json`, `application*` or `settings*` data file, example environment file, `*.config`, `*.ini`, `*.cfg`, `*.conf` or `*.properties` file, or a data file under a `config` or `settings` folder. |
| Deployment file | A changed Dockerfile, Compose file, Helm chart, Kustomize, Terraform or Bicep file, platform file (such as `Procfile` or `fly.toml`), or a file under a deployment folder such as `deploy/`, `k8s/`, `helm/` or `infra/`. |
| Database migration | A changed file under a `migrations` or `migrate` folder (an Entity Framework designer or model snapshot file left out, so a migration counts once), under `alembic/versions/`, a Flyway script (`V1__init.sql`) or an `.up.sql` or `.down.sql` script. |

- **YAML sections.** An input or a policy key is placed in its section (for example `on.workflow_call.inputs`) by reading the file at head down to the hunk (a block of changed lines in a diff, which starts with an `@@` line). At the start of each hunk, the keys above added lines start from the file at head. The keys above removed lines start from the file at head in the first hunk of a file; in each later hunk they go on from where the last hunk left them, through the unchanged lines between the two hunks, so a mapping (a set of `key: value` lines) that an earlier hunk renames is still the parent of the lines a later hunk removes from it. Within a hunk, removed lines follow the old side, added lines the new side and context lines both, so a mapping that the hunk removes is never the parent of the lines it adds. Past the cap of 50 files read from the checkout in one run (`CallerImpactBuilder.MaxFilesRead`, so a large change stays bounded), each hunk is placed, on both sides, from the top-level key that git writes after its `@@` header, which is enough for an action but not for a reusable workflow.
- **YAML shapes.** A key that contains a dot, such as `gate.legacy: true`, is one key, not `legacy` under `gate`. The lines inside a quoted value that runs over several lines (`note: "first line` with the closing `"` on a later line, also after an anchor (a name that other parts of the file can reuse, such as `&n`) or a tag (a mark that names the type of a value, such as `!!str`), as in `note: &n "first line` or `note: !!str 'first line`) are text, not keys. The lines of a block scalar (a value that starts with `|` or `>`, also after an anchor or a tag as in `msg: &m |` or `a: !!str >`, and goes on in the indented lines below) are text too, both for the value of a key and for a list entry (`- |`, `- &a >-` or `- !!str |2+ # note`, also a list entry nested in another on the same line, as in `- - |`, which ends at the first line that is not blank and is indented no deeper than its innermost dash): a line in it that looks like `key: value` is no key, so changing only such a line removes no key, and a quote in it opens no quoted value. This holds for a block scalar that opens above a hunk only when the file at head is read (see the known limits below). When the file at head ends inside a quoted value, its structure cannot be read, so neither its key paths nor its lines above a hunk are used: each hunk is placed from its own lines and the key that git writes after its `@@` header, as past the cap. A mapping that carries only an anchor (as in `gate: &settings`) or only a tag (as in `g: !!map`) is the parent of the keys under it. A flow mapping (keys written inside braces on one line, such as `- {id: a, mode: error}` or `legacy: {enabled: true}`) gives its keys like the same keys written one per line.
- **Known limits.** These are counted wrongly, and only this line is affected, never the gate:
  - Without the file at head (no checkout, or past the cap of files read from the checkout), git's `@@` header gives only the top-level key above a hunk, such as `notes:`. A block scalar that opens above the hunk, as a list entry (`- |`) or as the value of a nested key (`  msg: |`), is then not seen, so changing only a line inside it that looks like `key: value` can count as a removed key (one too many).
  - A flow mapping over several lines, or one with quotes or nested brackets or braces inside it, is not read. Its keys at head do not keep a removed key, so a removal can count when the file still has the key (one too many); its keys on removed lines do not count (one too few), and its keys on added lines do not add a removed key back (one too many).
  - A key that the file at head has only through an alias (`<<: *settings`, which copies the keys of the mapping named `settings`) is not seen there, so its removal can count when the file still has the key (one too many).
  - The file at head is the file in the checkout. On a pull request the reusable workflow checks out a test merge of the pull request into its target branch, not the pull request's latest commit, so a key path that the target branch has, for example in another entry of the same list, can hide a removal that the pull request makes (one too few). When the target branch has also changed the same file, the line numbers of the diff's hunks may not match the lines of the merge checkout, so a key can be placed under the wrong section, and a removal can then count when it should not or not count when it should.
- **AI reading.** The line ends with "AI reading: not checked (AI review is off)." With AI review on it says "AI reading: not checked (the AI review does not read the impact on callers and operators).": the AI review does not add a sentence to this line.
- **Languages.** The environment variable rule reads C#, Python, JavaScript and TypeScript, Java, Go, Ruby and Rust forms with a literal name, in any source file, so `System.getenv("…")` is read in a Kotlin or Groovy file too; a name built at run time is not checked. A line that starts with a comment is not read. A read that starts inside a string literal is text, not code, and does not count, but only in a language whose string forms the scan knows. The scan knows, per language: double and single quotes with backslash escapes; the `{…}` holes of C# `$` strings, C# verbatim (`@"…"`) and raw (`"""…"""`) strings; the `{…}` holes of a Python f-string, its prefixes such as `r`, `b` and `f`, and triple-quoted strings; JavaScript and TypeScript templates (backticks) with `${…}` holes; Go raw strings (backticks); Rust raw strings and character literals such as `'"'` (any other single quote starts a lifetime such as `'a`); Ruby `#{…}` holes; Java text blocks. Block comments are skipped and a line comment ends the scan. The holes of an interpolated string hold code, so a read there counts. In a Python f-string hole, the text after a top-level `:` (one outside any bracket of the hole) is the format specification, the part that says how the value is shown: it is text, and a `{…}` nested in it holds code again, so the read in `f"{value:'{os.getenv("ACME_TOKEN")}'}"` counts and the text in `f"{value:os.getenv('ACME_TOKEN')}"` does not. For Python, C#, Java and Go files, with the checkout and the head commit of the pull request (the commit that `EIP_HEAD_SHA` names), the scan reads each changed file once as it is at that commit, with `git cat-file blob` (the commit is checked once for each check that reads files at a commit, then one git process reads each file, with a 30-second time limit), from its first line down, and carries the open strings, holes and block comments from one line to the next, so a read inside a string that opened on an earlier line is text too. It uses that state for an added or unchanged line of the diff only when the line's text is the same as the line of that number in the file at the head commit, and only down to the first line of the file that is longer than 2,000 characters, that ends inside a quoted string that cannot run over several lines (a Python quoted string continued with a backslash at the end of the line carries on), or that leaves more than 16 strings and holes open. JavaScript and TypeScript, Rust and Ruby files are read line by line, as are all other lines: the scan does not know their regular expression literals and JSX text, Rust's nested block comments, or Ruby's heredocs and percent literals such as `%q(…)`, and a quote in one of those could otherwise hide the lines below. The checkout itself is not used for this, because on a pull request the reusable workflow checks out a test merge of the pull request into its target branch, whose own changes above a line could open or close a string; the head commit is always in that checkout, as a parent of the merge. When the reads at the head commit are counted for a whole file, the checkout's copy carries state only when it is the same as the file at the head commit. Every other line is also read on its own: a removed line (the base file is not read), every line when there is no checkout, when the head commit is not given, is not a full commit id or is not in the checkout, or when the file is not among the first 50 files, in diff order, that the Review Host reads from the checkout or from the head commit in one run (a source file with a read on a changed line counts towards those 50, as do the action, workflow and policy files for the checkout), a line whose text is not the line of that number at the head commit, and the lines from the line that stopped the whole-file scan down. A C# line whose first character that is not a space is `#` is a preprocessor directive, such as `#region`: its text opens no string. A line read on its own cannot see a string that opened on an earlier line, so it is masked only when it has at most 2,000 characters, ends back in code with every string and block comment closed, and uses no string form that can run over several lines (a template, a Go raw string, a Python triple-quoted string, a C# verbatim or raw string, a Java text block, or any Rust or Ruby string); every read on any other line read on its own counts, also one that is really text (one too many). In any other language, such as Kotlin or Groovy, the scan is not used and every read counts, also one inside a string (one too many). A line read on its own that closes, with a plain quote, a string opened on an earlier line (a C# verbatim string, or a quoted string continued with a backslash at the end of the line) and opens another can still end balanced to the scan, and then a real read between the two is taken for text (one too few). So can a string form the scan does not know, such as a JavaScript regular expression literal or text in JSX, when a quote in it leaves the line balanced (one too few). A read in a comment after code on the same line, or inside a block comment, still counts. The public signature count reads what the interface change risk reads.
- **Time limit.** Every pattern of this line has a time limit per line. A match that runs past it counts as no match, and one `Report.CallerImpact` entry under [analysis limits](Troubleshooting.md#why-does-my-report-say-analysis-was-limited) says how many matches did, so the line may miss a change or count one too many.
- **Records.** `run-summary.json` has it as `SecuritySurface.CallerImpact` (since 1.17, [Callers and operators](../artefact-schemas.md#callers-and-operators)). It follows the `report.securitySurface.enabled` switch, never moves the rating and never affects the gate.
- **Switch.** On by default. `false` leaves the block out and writes `SecuritySurface: null`. A value that is not a boolean is an Info `EIP-Config` finding and the block stays on.

```yaml
report:
  securitySurface:
    enabled: false   # default true
```

## Templates

The `templates` section describes the pull request template and three issue forms that EIP can write into a repository, and names the areas of the code. An issue form is a YAML file that GitHub shows as a web form when someone opens an issue. EIP never pushes these files to the default branch: they reach a repository only through a pull request that a person merges.

- **Write the files.** `ReviewHost --render-templates <dir>` writes them into `<dir>` at their paths in the repository: `.github/pull_request_template.md` and, with `issueForms.enabled: true`, `.github/ISSUE_TEMPLATE/bug.yml`, `feature.yml` and `chore.yml`. It reads the policy layers the way a review run does (see [review-host/README.md](../../review-host/README.md#write-the-pr-template-and-issue-forms)), makes no network call, and the same policy always gives the same bytes. With `pullRequest.path` the template can also go to `docs/pull_request_template.md` or `pull_request_template.md` in the repository root. Render into a new, empty folder and copy the whole folder into a branch, so a template at `docs/` or the root is copied too, then open a pull request:

  ```bash
  dir=$(mktemp -d)   # a new, empty folder for the rendered files
  ReviewHost --render-templates "$dir"
  cp -R "$dir"/. .   # every rendered file, wherever it goes in the repository
  ```
- **Each file says where it comes from.** The first line is a comment: "Written by EIP from the templates policy section. Change the policy, not this file."
- **The description check reads them.** With `prHygiene.description.template.enabled: true`, the required sections of the effective template (these keys, or the repository's own file with `source: repo-file`) decide what a pull request description must fill in; see [Template-aware description check](#template-aware-description-check).
- **A repository can override the templates** through its own policy (any key of `templates`, unless the organisation [locks it](Organisation-policy.md#templates-and-locks)), or with `source: repo-file`, which makes the repository's own file the definition (below).

```yaml
templates:
  pullRequest:
    source: policy                       # policy (default) or repo-file
    path: .github/pull_request_template.md
    sections:
      - heading: Summary
        required: true
        hint: What does the change do, and why?        # written as an HTML comment, so it never counts as text
      - heading: Testing
        required: true
        placeholder: Describe how you tested the change. # written as text under the heading
      - heading: Checklist
        required: false
        checkboxes:
          - No secrets or personal data in the diff
  issueForms:
    enabled: true                        # default false
    directory: .github/ISSUE_TEMPLATE
    forms: [bug, feature, chore]         # leave one out to not write it
  areas:                                 # area name: the path globs of its files
    web: ['src/web/**']
    api: ['src/api/**']
    docs: ['docs/**']
```

| Key | Meaning | Limits and default |
|-----|---------|--------------------|
| `pullRequest.source` | `policy`: EIP writes the template from these keys. `repo-file`: the repository's own file at `path` is the definition, and EIP never writes it | Default `policy` |
| `pullRequest.path` | Where the template lives, relative to the repository root. Only the three places where GitHub reads a single pull request template are accepted: `.github/pull_request_template.md`, `docs/pull_request_template.md` or `pull_request_template.md` in the root. Letter case is ignored when the path is checked. EIP writes the template in the spelling of this list, so `.GITHUB/PULL_REQUEST_TEMPLATE.md` is written as `.github/pull_request_template.md`; with `source: repo-file` EIP reads the file at the spelling the policy gives, because git matches paths with letter case | Default `.github/pull_request_template.md`; see [Paths that are refused](#paths-that-are-refused) |
| `pullRequest.sections` | The sections, in order. Each has a `heading` (written as `## <heading>`), `required` (default `true`), an optional `hint`, an optional `placeholder` and optional `checkboxes` | At most 20 sections; a heading at most 80 characters and used once; a hint or placeholder at most 300 characters on one line; at most 20 checkboxes of 200 characters. Default: Summary, Scope and Testing (required) and Checklist (optional) |
| `issueForms.enabled` | Write the issue forms | Default `false` |
| `issueForms.directory` | Where the forms go | Only `.github/ISSUE_TEMPLATE`, the folder where GitHub reads issue forms (letter case ignored, and EIP always writes this spelling); it is the default |
| `issueForms.forms` | Which built-in forms | Any of `bug`, `feature`, `chore`; default all three |
| `areas` | Area name to path globs, with the glob syntax of [custom rules](#custom-rules): `**` matches any number of folders, `*` and `?` stay inside one folder | At most 50 areas of 20 globs each; a name has 1 to 40 letters, digits and hyphens and starts with a letter or digit. `none` is not allowed, as a precaution: GitHub writes "None" into the issue body for a field nobody answered, so an area called none could not be told apart from no answer |

**The pull request template.** For each section the file has its heading, then the hint as an HTML comment (`<!-- ... -->`, which GitHub hides and EIP never counts as text), the placeholder as plain text, and the checkboxes unticked (`- [ ] ...`). An optional section has the line `<!-- eip: optional -->` under its heading.

**The issue forms.** Each form has its own text boxes, all required, and an **Affected areas** field built from `areas`: a drop-down list where more than one name can be picked, or a text box when no area is defined. GitHub writes a submitted form into the issue body with each field under a `### <label>` heading, so the areas can be read later from the `### Affected areas` section. GitHub enforces a required field (`validations.required: true`) only in public repositories; in a private or internal repository it is shown but can be left empty ([GitHub's issue forms syntax](https://docs.github.com/en/communities/using-templates-to-encourage-useful-issues-and-pull-requests/syntax-for-githubs-form-schema) says "Only for public repositories").

| Form | File | Fields |
|------|------|--------|
| Bug report | `bug.yml` | What happened; What you expected; Steps to reproduce; Affected areas |
| Feature request | `feature.yml` | The problem; The proposed change; Affected areas |
| Chore | `chore.yml` | What needs doing and why; Affected areas |

EIP writes only these three names and never deletes another file in the directory.

**The repository's own file (`source: repo-file`).** EIP does not write the template. It reads the file at the base commit of each pull request, the commit of the target branch that the pull request is compared with, by running `git cat-file blob "$EIP_BASE_SHA:<path>"` in the checkout, never the copy the pull request changes. So a pull request is judged by the template it started from. Each git process has a 30-second time limit; a git that runs past it is stopped, with any processes it started, and the file counts as not read, as when the base commit is not in the checkout. Every level-2 heading (`## ...`) outside a code block is a required section, unless the first line under it is `<!-- eip: optional -->`; text under a heading that is not an HTML comment is its placeholder. `sections` is ignored. When the base commit has no file at `path`, or the file is larger than 512 KB, the run adds an Info `EIP-Config` note. The reusable workflow already fetches the base commit; a caller of the composite action needs it in the checkout ([Cross-repo consumption](../cross-repo-consumption.md#the-base-commit-in-the-checkout)).

### Paths that are refused

`path` and `directory` come from the policy, and the policy can come from a pull request, so before EIP writes a file or runs git, it checks them. A path is refused, with an Info `EIP-Config` note, when it:

- is not one of the places GitHub reads the file: for `path`, `.github/pull_request_template.md`, `docs/pull_request_template.md` or `pull_request_template.md`; for `directory`, `.github/ISSUE_TEMPLATE` (letter case ignored in both; EIP writes the files in the spelling shown here, and reads a repository's own template at the policy's spelling);
- holds a character outside ASCII (plain English letters, digits and punctuation) in `path` or `directory`, such as the long s (`ſ`), which could pass for a letter of one of those places;
- has a `.git` segment (git's own data) or is under `.github/workflows/` (the workflows GitHub Actions runs), letter case ignored;
- starts with `-`, so git could read it as an option;
- contains `..`, which could lead outside the repository;
- is absolute: it starts with `/` or `~`, or with a drive letter such as `C:`;
- holds a backslash (`\`) anywhere;
- is empty, starts or ends with white space, or is longer than 200 characters;
- holds a control character or an invisible one (such as a zero-width space);
- has an empty or `.` segment (`a//b`, `a/./b`) or ends with `/`. A leading `./` is allowed and removed.

A refused `path` means the template is neither written nor read; a refused `directory` means no form is written. `ReviewHost --render-templates` checks the files again just before it writes them: each must be at one of those places, and no two may be the same file or one inside the other (letter case ignored), so the template can never overwrite a form or the forms folder.

### Text that could change the template's structure

A heading, hint, placeholder or checkbox that holds `<!--` or `-->` (the marks that open and close an HTML comment, which could hide the rest of the template) is left out with a note, and so is a placeholder that starts with `#` (a heading), a code fence (```` ``` ```` or `~~~`), `<` (which opens an HTML block such as `<pre>` or `<script>`) or a checkbox, with a bullet (`- [ ]`) or a number (`1. [ ]`). A placeholder that starts with `<`, such as `<describe the change>`, is refused because GitHub reads such a line as HTML and hides it; write the text without a leading `<`, for example "Describe the change". A section whose heading is left out is left out whole.

Every other value that cannot be used (an unknown `source`, a repeated heading, an area name that is not allowed) is also an Info `EIP-Config` note, which never blocks a merge, and the value is left out or its default applies.

### Template drift

On every run, when the policy has a `templates` section, the Review Host compares each file that the section manages with the policy, as the file is at the base commit (read with `git cat-file blob`, never the copy the pull request changes):

- a file EIP writes (the pull request template with `source: policy`, and each issue form when `issueForms.enabled` is true) must equal what `ReviewHost --render-templates` writes, once line endings are made the same, trailing white space is removed from each line and blank lines are removed from the end;
- the repository's own template (`source: repo-file`) only has to exist and have at least one required section.

The result is `Templates` in `run-summary.json` and `templates` in `dashboard-record.json` ([Template drift](../artefact-schemas.md#template-drift) has the fields). Each file gets one status, and the overall status is the first of `Unknown`, `Missing` and `Drifted` that any file has, otherwise `InSync`:

| Status | Meaning |
|--------|---------|
| `InSync` | The file matches the policy. |
| `Drifted` | The file differs from what the policy renders, or is over 512 KB; for the repository's own template, it has no required section. |
| `Missing` | The file is not at the base commit. |
| `Unknown` | The file could not be read, so the run cannot say. With the reason code `base-unavailable` the base commit is not in the checkout, and Analysis limits has one `Templates` entry that says so ([Why does my report say analysis was limited?](Troubleshooting.md#why-does-my-report-say-analysis-was-limited)). |
| `NotUsed` | Overall only: the policy has no `templates` section, or every path in it was refused, so nothing is compared. |

Two findings come with it. Both are Info, rule `Templates`, and never block a merge, whatever `gate.failThreshold` says:

| Finding id | When | Message |
|------------|------|---------|
| `Templates-Drift` | A pull request changes a file EIP writes, matched in any letter case (GitHub reads `.github/PULL_REQUEST_TEMPLATE.md` as the template too). Not when the file is already `Missing` or `Drifted` at the base, because then the pull request is most likely adding or repairing it (the pull request that the templates-sync box opens, for example). The run does not compare the new content with the rendering, so a pull request that changes an already drifted file further also gets no finding; the file stays `Drifted` in the records and in the setup check of the dashboard issue until it matches the policy. Letter case is ignored for issue forms too, so on a repository that also has, say, `.github/ISSUE_TEMPLATE/Bug.yml` beside `bug.yml`, a change to `Bug.yml` gets the finding at `bug.yml`. Not on a merge queue run, and never for the repository's own template | This file is written by EIP from the templates policy section; change the policy instead, or set templates.pullRequest.source: repo-file. (For an issue form the end reads: or leave this form out of templates.issueForms.forms.) |
| `Templates-Missing` | A file EIP writes is missing, on a run of the default branch only, at the missing path | The file .github/ISSUE_TEMPLATE/bug.yml, which the templates policy section manages, is missing. Tick "Write the PR template and issue forms" in the controls issue to add it, or, without a controls issue, run ReviewHost --render-templates and add the file through a pull request. |

A run of the default branch is a run that is not for a pull request or a merge queue, on the branch that `EIP_DEFAULT_BRANCH` names. The reusable workflow sets that variable in its whole-tree baseline job (`publish-baseline`), whose base is the empty tree, so that run reads the files at the default branch's own commit instead. A workflow that runs the composite action itself on pushes to the default branch, instead of the reusable workflow, gets `Templates-Missing` only if it sets the environment variable `EIP_DEFAULT_BRANCH` to the name of the default branch on that job, for example `EIP_DEFAULT_BRANCH: ${{ github.event.repository.default_branch }}`. Without it no run counts as a default-branch run, so the finding never appears. A missing repository template gives the `EIP-Config` note above instead of `Templates-Missing`, because EIP does not write that file. The [EIP dashboard issue](../dashboard-issue.md#setup-checks) shows the state of the files as the setup check "PR template and issue forms match the policy", and the box "Write the PR template and issue forms" of the [controls issue](../dashboard-controls.md#write-the-pr-template-and-issue-forms) opens one pull request that adds or updates them. The box needs the `eip-version` input in the controls caller, and it never writes the repository's own template (`source: repo-file`). A repository that is already onboarded gets the files only through this box.

### Layers of the templates section

Without an organisation policy, a `templates` section in your file replaces the whole base section, like every section. With an organisation policy the layers merge key by key: `areas` is a map, so a repository can add an area to the organisation's list or change the globs of one area; `sections` is a list, so the higher layer replaces it whole. See [Templates and locks](Organisation-policy.md#templates-and-locks).

## AI reviewer notes per path

Give the advisory AI review guidance for parts of the repository. `ai.pathNotes` sits in the `ai` section, so set it in the same section as `ai.enabled` (a repository `ai` section replaces the whole base section):

```yaml
ai:
  enabled: true
  provider: azure-openai
  model: gpt-4o
  pathNotes:
    - path: "src/api/**"
      note: "Check input validation and authorisation on every endpoint."
    - path: "**/*.sql"
      note: "Flag queries built from strings; acme-orders-web uses parameterised queries only."
```

| Key | Meaning |
|-----|---------|
| `pathNotes[].path` | A path glob with the syntax of `customRules`: `**` matches any number of segments, `*` and `?` stay inside one segment, compared without regard to case. Required. |
| `pathNotes[].note` | The guidance for the files the glob matches, at most 500 characters. Required. |

How the notes reach the model:

- **Only from the base commit.** The prompt presents the notes as maintainer guidance, so they are used only when the pull request cannot have written the repository policy: the policy source is `base` (the default of the reusable workflow and the composite action, which always set `EIP_POLICY_SOURCE`). With `head` or `head-fallback` the pull request wrote the policy. With no source or an unknown one (a local run or a custom pipeline) the notes are used only when there is no repository policy file or the file is outside both the checkout and `GITHUB_WORKSPACE`, by its path and by where every symbolic link on that path leads. In every other case the notes are not sent and the run adds one Info `EIP-Config` note that says why. A pull request therefore cannot add, change or remove the notes it is reviewed with. The other `ai` keys follow the policy source as described in [AI providers](../ai-providers.md#where-to-set-these-keys). AI findings stay advisory either way.
- **Only matching notes.** A note goes into the prompt only when its glob matches at least one changed file (after `paths.exclude`). A pull request that touches no matching file sends the prompt without notes.
- **Limits.** The first 20 entries are read, a note longer than 500 characters or with a path longer than 200 characters is not used, and matching notes are taken in policy order while their text stays within 2,000 characters; a note that does not fit is left out and a shorter later one can still be taken. Notes left out by a limit add one Info `EIP-Config` note per run, which names the limits and never a note. An entry without a `path` or a `note` adds an Info `EIP-Config` note and is ignored.
- **Guidance apart from the pull request.** The notes come first in the user message, between `<reviewer-guidance>` and `</reviewer-guidance>`, as `Note N (path <glob>)` and the note text only. Format characters (such as zero-width spaces) are removed from a note, full-width `＜` and `＞` count as `<` and `>`, and any spelling of the tags is then replaced, so a note cannot close the block early. The changed files each note matches follow the block in a separate section, labelled as data from the pull request, not guidance: at most 10 per note and then a count. Each name is redacted first and then reduced: cut to 200 characters, with every character other than letters, digits and `. _ / @ + ~ -` replaced with `_`. The pull request text and the diff come after that.
- **Redaction.** The globs, the notes and the listed file names pass through the same secret patterns and PII redaction as the diff, counted in `Ai.Redactions.PathNotes`. Still keep secrets out of the policy.
- **Prompt version.** A run with notes records `Ai.PromptVersion` `review-v1-notes.2`, and `Ai.PromptSha256` also covers the notes (their globs and text as written in the policy, not the file names), so a redaction timeout does not change it. A run without a used note records `review-v1` and the hash of that prompt; so does a run that governance refuses before any prompt is built. See [AI evaluation](../ai-evaluation.md#prompt-versions).

`ai.systemPromptOverrides` replaces the whole system prompt for a path prefix; `ai.pathNotes` keeps the built-in prompt and adds guidance for the files that match. See [Adoption stage 4](Adoption-4-AI-assisted.md#policy-to-switch-on) for the other `ai` keys.

## Ingest scanner results

Read SARIF from scanners you already run. The directory comes from `EIP_INGEST_DIR` and must be outside the checkout. See [Ingest scanner results](Ingest-scanner-results.md) for every key and recipes.

```yaml
ingest:
  - name: deps
    path: dependencies.sarif
    advisory: true
    scope: changed
    severityMap: { error: Major, warning: Minor, note: Info }
```
