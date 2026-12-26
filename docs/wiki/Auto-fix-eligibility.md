# Auto-fix eligibility

This page sets out which EIP findings an automatic fixer may take, and why. It is a rule written before any code: **EIP has no auto-fix mode today**, and this rule must be in force before one is built. It is deliberately narrow and is widened only on evidence.

The same rule is kept as data in [`review-host/policy/auto-fix-eligibility.json`](../../review-host/policy/auto-fix-eligibility.json), so that a host can read it later. A test (`AutoFixEligibilityTests`) checks that this page and that file agree. Nothing reads the file at run time yet.

## Terms

| Term | Meaning |
|------|---------|
| **Auto-fix** | A program (the fixer) that changes code in answer to a finding and pushes the change without a person writing it. A software factory or an autonomous engineering agent fed with EIP findings would be one. |
| **Lockfile** | A file a package manager writes to record the exact version of every dependency, such as `package-lock.json` or `poetry.lock`. People do not edit it by hand; the package manager rewrites it. |
| **Vendored code** | A copy of another project's code kept inside the repository, usually under `vendor` or `node_modules`. It belongs to that other project, so a change to it is lost at the next update. |
| **Generated file** | A file a tool writes from another source, such as `Form1.Designer.cs` or `api.g.cs`. The next run of the tool overwrites any edit. |
| **Migration** | A script that changes the structure or data of a database, run once in order, such as a file under `Migrations`. A wrong change can lose data and cannot simply be undone. |

## What exists today

- The [AI fix command](../fix-command.md) (`/eip fix`) asks an AI model to propose fixes and posts the ones that pass EIP's checks as **suggestions** on the pull request. A person reads each one and decides whether to commit it. It pushes nothing. Its own limits are in [Never in scope](../design/ai-autofix.md#never-in-scope).
- No part of EIP changes code, pushes a commit or merges on its own. The planned `apply` job of the [AI autofix design](../design/ai-autofix.md#rollout-steps) and any outside fixer that reads EIP's `findings.json` must meet this rule first.

## The rule

A finding may go to an automatic fixer only when **every** line below holds. Anything else goes to a person.

### 1. Severity: Info and Minor only, with a file and a line

Allowed severities: `Info` and `Minor`. The finding must name a file and a line (`requiresFileAndLine`).

*Why:* the two lowest severities are the cheapest to get wrong. A `Major` or `Blocker` finding usually means the design or the behaviour is wrong, which needs a person's judgement. Without a precise file and line a fixer has to guess where to change, and a guess spreads the change beyond the finding.

### 2. Rules: style or hygiene only

Only these finding ids are allowed (the `Id` of the finding in `findings.json`):

| Finding id | Why it counts as hygiene |
|------------|-------------------------|
| `PrHygiene-TitleTooShort` | It is about the form of the pull request title, not about the code's safety or design |
| `PrHygiene-TitlePattern` | It checks the title against the team's naming pattern, a matter of form |
| `PrHygiene-DescriptionEmpty` | It checks that the description has any text, a matter of form |
| `PrHygiene-DescriptionTooShort` | It checks the length of the description, a matter of form |
| `PrHygiene-DescriptionMissingLine` | It checks that a required line is in the description, a matter of form |
| `PrHygiene-DescriptionSectionEmpty` | It checks that each required section of the template has text, a matter of form |
| `PrHygiene-DescriptionPlaceholder` | It checks that the template's example text was replaced, a matter of form |

Every other id is refused, so an id that is new or unknown is refused too. Not on the list, and why:

- the work item and linked issue ids (`PrHygiene-NoWorkItem` and the `PrHygiene-LinkedIssue*` ids), because only a person knows which piece of work a change belongs to;
- the scope ids (`PrHygiene-OutOfScope` and the other `PrHygiene-Scope*` ids), because whether a change is in scope is a decision, not a matter of form;
- PR risk, test expectation and coverage findings, because their fix is a refactor or a new test, not a style change.

**Today no EIP finding passes lines 1 and 2 together.** Every `PrHygiene` finding is about the pull request's title or description, so it has no file and no line. That is the intended starting point: the rule admits nothing until a style or hygiene rule that reports a file and a line exists, and the list is widened only when that rule's findings have shown that a fix is safe.

These families are always refused, whatever their severity. A finding is in a family when its `Id` starts with one of the prefixes or its `Category` is one of the categories:

| Family | Prefixes | Categories | Why |
|--------|----------|------------|-----|
| `security` | `ActionPinning` | `Security` | A wrong security fix can open a hole while looking finished |
| `secrets` | `SecretScan` | | A leaked secret must be revoked by a person; editing the line does not undo the leak |
| `licence` | `DependencyReview-DeniedLicence`, `DependencyReview-LicenceNotAllowed`, `DependencyReview-UnknownLicence` | | A licence question is a legal decision |
| `dependency` | `DependencyReview` | | Changing a dependency changes what runs in production |
| `architecture` | `ArchitectureBoundary`, `CrossRepo` | `Architecture` | A boundary breach needs a design decision, not a local edit |
| `ai-inventory` | `AiInventory` | | Recording AI use is a governance step a person owns |
| `policy` | `EIP-Config`, `EIP-Policy-Lock`, `Templates` | | Policy and the templates it manages decide what EIP checks; a fixer must not change its own rules |
| `ingested` | `SarifIngest-` | | Another scanner's rules can be about anything, security included |
| `ai-review` | `AICodeReview-`, `AI-` | | A model fixing a model's finding is not yet shown to be reliable |
| `custom` | `Custom-` | `CustomRule` | A repository's own rule can be about anything; custom rules are left out until there is a way to mark one as style only |

### 3. Files: never generated, locked, vendored or migration files

A finding in any of these paths is refused. Paths are compared in any letter case.

| Kind | Denied globs or folders |
|------|------------------------|
| Generated files | `**/*.g.cs`, `**/*.g.i.cs`, `**/*.designer.cs`, `**/*.generated.*`, `**/*.min.js`, `**/*.min.css`, `**/*_pb2.py`, `**/*.pb.go`, and anything under a `generated` folder |
| Lockfiles | `**/package-lock.json`, `**/npm-shrinkwrap.json`, `**/yarn.lock`, `**/pnpm-lock.yaml`, `**/packages.lock.json`, `**/poetry.lock`, `**/uv.lock`, `**/Pipfile.lock`, `**/Cargo.lock`, `**/Gemfile.lock`, `**/composer.lock`, `**/go.sum`, `**/*.lock` |
| Vendored code | anything under a `node_modules` or `vendor` folder |
| Database migrations | anything under a `migrations` folder |
| Workflows and EIP's own settings | anything under a `.github` folder |

*Why:* a change to a generated file or a lockfile is overwritten by the tool that owns it, so it either vanishes or hides a real difference. Vendored code belongs to another project. A migration runs once against real data, and a mistake there can lose it. Files under `.github` run with the repository's tokens, so the AI fix command already refuses them, and so does this rule.

### 4. People-only paths

A finding in a file whose path has a folder or file name containing `auth`, `security`, `crypto` or `secrets` (in any letter case) goes to a person, never to a fixer.

*Why:* code in these places guards sign-in, permissions, encryption and credentials. A small wrong change there can let the wrong person in. The match is on part of a name, so `oauth` and `authors.md` go to a person too; refusing too much is the safe side.

### 5. The fixer is never the tester

- The build and the tests run in an **isolated copy** of the repository (`isolatedCopy`), apart from the fixer, and must both pass (`buildMustPass`, `testsMustPass`) before anything is pushed.
- The job that checks the fix is not the job that wrote it (`testerIsNotFixer`).
- Nothing is ever **merged** automatically (`autoMerge` is `false`). The fix arrives as a new commit or pull request, EIP reviews it like any other change, and a person merges it.

*Why:* a fixer that judges its own work can declare success on a change that breaks the build. Keeping the test apart, and a person at the merge, means a bad fix is caught before it reaches the default branch.

## Widening the rule

Widen the rule only on evidence: for example, a record of fixes that a person reviewed and accepted for one rule, with no fix reverted. Change this page and the data file in the same pull request; the test fails when they disagree. Narrowing the rule needs no evidence.
