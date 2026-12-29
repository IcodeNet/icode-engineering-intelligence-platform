# Releasing

How a release of the Review Host is built, checked and published. A release is a version tag; the release workflow does the rest. Releases are immutable once published, so every check that can run before the tag runs in pull requests.

## What a release contains

A release carries the same four assets for each of two architectures, `linux-x64` and `linux-arm64`, so eight assets in all (`<rid>` stands for the architecture):

- `eip-review-host-<rid>.tar.gz`: one entry, the self-contained single-file `ReviewHost` executable (the tree-sitter native libraries are bundled in it).
- `eip-review-host-<rid>.tar.gz.sha256`: the SHA-256 checksum of the archive.
- A build provenance attestation for each archive, bound to the tag.
- `eip-review-host-<rid>.cdx.json`: a CycloneDX software bill of materials (JSON) for the Review Host of that architecture, with `eip-review-host-<rid>.cdx.json.sha256`, its SHA-256 checksum. It is a separate asset; the archive keeps its one entry. It lists the NuGet packages that `ReviewHost` and its project references resolve, with `ReviewHost` at the release version as `metadata.component`. The .NET runtime that the single-file binary bundles is not a NuGet package of the project and is not listed.
- An SBOM attestation per architecture: the archive of that architecture is the subject and its SBOM is the predicate (predicate type `https://cyclonedx.org/bom`), signed by the release workflow and bound to the tag like the provenance attestation.
- Release notes: the tag's section of `CHANGELOG.md` when it has one, else generated notes.

A tag with a suffix after the version (`v1.11.0-rc.1`) is published as a pre-release. A tag without one is a full release.

### The architectures

The `linux-arm64` binary is built on a GitHub-hosted arm64 runner (`ubuntu-24.04-arm`, available for public repositories), so its smoke test runs the binary natively; the `linux-x64` binary is built and tested on `ubuntu-latest`. A consumer picks the archive by the architecture of its runner: `fetch-review-host.sh` reads `RUNNER_ARCH` (`X64` selects `linux-x64`, `ARM64` selects `linux-arm64`, any other value is an error) and verifies the attestation of the archive it downloaded. A release without the `linux-arm64` assets fails an arm64 consumer with a message that suggests building from source (`eip-ref`).

Each architecture has its own SBOM. The SBOM is generated from the restore of one runtime identifier and attested to the archive of that architecture, so every archive and its SBOM are bound one to one, the existing `linux-x64` asset names do not change, and nothing asserts that the two package graphs are equal. The two SBOMs list the same components (the NuGet packages of the project are the same for both runtime identifiers); a runtime-specific package shows in the SBOM of its architecture only.

## The SBOM

`EIP_RID=<rid> .github/scripts/generate-sbom.sh <version> <out-dir>` generates the SBOM with the [CycloneDX .NET tool](https://github.com/CycloneDX/cyclonedx-dotnet) (the NuGet package `CycloneDX`, command `dotnet-CycloneDX`), pinned to an exact version in the script and installed into a temporary directory. The tool reads the project, not the binary. The script restores the project with `dotnet restore -p:RuntimeIdentifier=<rid> --locked-mode` (`<rid>` is `EIP_RID`: `linux-x64` by default, or `linux-arm64`), the restore that `build-release.sh` publishes from, and the tool reads that assets file (`--disable-package-restore`), so no second restore runs inside the tool. The SBOM is generated from the same commit and project as the binary, in a separate job, and both restores read the same `packages.lock.json` files, so the SBOM and the binary resolve the same packages (see [NuGet lock files](#nuget-lock-files)). It writes `eip-review-host-<rid>.cdx.json` and its checksum. `.github/scripts/validate-sbom.sh <version> <sbom-file>` checks the document as data: it is at most 5 MB, parses as JSON without duplicate keys or `NaN` and `Infinity`, is a CycloneDX document with a `specVersion` from 1.4 to 1.7, names `ReviewHost` at the release version as `metadata.component`, and lists at least one named component. `generate-sbom.sh` runs it and leaves no file when it fails. It is a shape check: it does not vouch for the content of fields it does not read.

### Jobs and permissions

`release.yml` has four jobs and grants no permission at the top level. `build`, `sbom` and `attest` run once per architecture (a matrix over `linux-x64` and `linux-arm64`, `fail-fast: false`); `upload` runs once and attaches the assets of both. Each architecture has its own artefacts, digest outputs and attestations, and the permissions of a job are the same for every leg.

| Job | Needs | Permissions | What it does |
|-----|-------|-------------|--------------|
| `build` (per architecture; `ubuntu-latest` for `linux-x64`, `ubuntu-24.04-arm` for `linux-arm64`) | none | `contents: read` | Validates the tag, builds with `build-release.sh` (`EIP_RID`), smoke-tests the archive on its own architecture, records the SHA-256 of the archive (`archive-sha256-linux-x64` or `archive-sha256-linux-arm64`) and of `release-notes.md` (`notes-sha256`, or `none` when the tag has no changelog section) as job outputs, checks that the output holds exactly its files and uploads the archive artefact (`eip-review-host-<rid>`). |
| `sbom` (per architecture) | `build` | `contents: read` | Checks out the tag commit afresh, runs `generate-sbom.sh` (restore for the architecture, the pinned CycloneDX tool, validation), records the SBOM's SHA-256 as the job output `sbom-sha256-<rid>` and uploads the SBOM artefact (`eip-review-host-<rid>-sbom`). It never sees the archive. |
| `attest` (per architecture) | `build`, `sbom` | `contents: read`, `id-token: write`, `attestations: write` | Checks out the scripts, downloads the artefacts of its architecture into a directory of their own (`dist` and `sbom-dist`), checks that each holds exactly its files (`check-artefact-files.sh`), checks the archive and the SBOM against their recorded digests (`check-archive-digest.sh`), validates the SBOM as data (`validate-sbom.sh`), then attests the provenance and the SBOM, both with `subject-digest` bound to the archive digest of that architecture (`needs.build.outputs[format('archive-sha256-{0}', matrix.rid)]`). It runs no third-party tool apart from the pinned actions. |
| `upload` | `build`, `sbom`, `attest` | `contents: write` | Checks that the checkout is the tag commit, downloads the four artefacts into directories of their own (`dist-<rid>` and `sbom-dist-<rid>`), checks the files, the four digests (two archives, two SBOMs) and the release notes against the recorded values again, then creates or reuses the draft release, attaches the eight assets and publishes. |

The CycloneDX tool is code fetched from nuget.org. It runs in the `sbom` job, which can read the repository and nothing else: it has no signing token, cannot store an attestation and cannot write the release. A tool that rewrote the archive does not reach it, because the archive is not in that job. What the tool writes is limited to what the job uploads, and the job's artefact must hold exactly the SBOM and its checksum: it is downloaded into `sbom-dist`, apart from the build output in `dist`, so it cannot add or replace the archive, its checksum or `release-notes.md`. The data check and the digest check in the `attest` job show that the SBOM is well formed and arrived unchanged; they do not show that the tool listed the right packages. A compromised tool decides what the signed SBOM says, and the attestation binds that document to the archive digest; the build provenance is independent of it. The digests travel as job outputs, apart from the artefacts, so an artefact that differs from what its job recorded fails the `attest` job (nothing is signed) or the `upload` job (nothing is published; a published release is immutable and its tag cannot be reused). Only the `attest` job holds `id-token` and `attestations`, and the `upload` job writes `contents` only. The dry run (`eip-release-dry-run.yml`) has the same build and SBOM jobs, checks the build output's files, runs the data check and the digest check on the SBOM and does not attest.

### NuGet lock files

Every project under `review-host/` has a `packages.lock.json` beside its project file (seven files: the six projects of `ReviewHost.slnx` and `tools/BootstrapGolden`). `review-host/Directory.Build.props` sets `RestorePackagesWithLockFile` and `RuntimeIdentifiers` (`linux-x64;linux-arm64`), so each lock file holds three targets: the plain `net10.0` target of a build or a test run, and `net10.0/linux-x64` and `net10.0/linux-arm64`, which the release publish and the SBOM restore of each architecture use. One lock file therefore covers every restore this repository runs.

Every restore of the repository runs in locked mode: a restore fails when a lock file is missing or differs from what the project files ask for.

| Where | How locked mode is set |
|-------|------------------------|
| `ci.yml` (build and test job) | `dotnet restore ... --locked-mode` for the solution and for `BootstrapGolden`; the build and the golden check then run with `--no-restore` |
| `build-release.sh` (used by `release.yml` and the release dry run) | `-p:RestoreLockedMode=true` on `dotnet publish -r <rid>` (`linux-x64` or `linux-arm64`), with `-p:EnableSingleFileAnalyzer=false`: the single-file analyzer makes the SDK add the implicit `Microsoft.NET.ILLink.Tasks` package, which no lock file holds and which changes with the SDK version |
| `generate-sbom.sh` (used by the `sbom` job of `release.yml` and the dry run) | `dotnet restore -p:RuntimeIdentifier=<rid> --locked-mode`. The restore never uses `dotnet restore -r`: that option replaces the `RuntimeIdentifiers` list with one identifier, which does not match the lock files (NU1004). |
| `eip-pr-review.yml` and `action.yml` (build from source) | `-p:RestoreLockedMode=true` on `dotnet build` and `dotnet publish` |
| `eip-ai-eval.yml` | `-p:RestoreLockedMode=true` on `dotnet build` |

The build job and the `sbom` job still restore separately, on separate runners, but both read the same lock files from the same commit, and a restore that resolves a package other than the locked one fails the job. The SBOM and the binary therefore resolve from the same lock file. A structure test (`.github/scripts/tests/test_nuget_lock_files.py`) checks that every project has a lock file and that every `dotnet` command that restores in a workflow or script is in locked mode.

Local development is not forced into locked mode: `dotnet restore` on a developer machine updates the lock files when a project file changes.

#### Changing a package

No automated dependency update tool runs in this repository, so a package version changes by hand:

1. Edit the version in the project file.
2. Run `dotnet restore review-host/ReviewHost.slnx` and `dotnet restore review-host/tools/BootstrapGolden/BootstrapGolden.csproj` (not in locked mode). The restore rewrites the `packages.lock.json` files.
3. Commit the project file and every changed `packages.lock.json` together.

A pull request that changes a project file without the matching lock files fails the locked restore in CI. A new project needs the same restore, so that its `packages.lock.json` exists before the pull request.

To check a downloaded release, verify the archive as before, then verify the SBOM attestation for the same archive and the checksum of the SBOM file. The commands name the `linux-x64` assets; for the arm64 binary replace `linux-x64` with `linux-arm64` throughout, because each architecture's archive has its own attestations and SBOM:

```bash
gh attestation verify eip-review-host-linux-x64.tar.gz --repo IcodeNet/icode-engineering-intelligence-platform \
  --predicate-type https://cyclonedx.org/bom \
  --signer-workflow IcodeNet/icode-engineering-intelligence-platform/.github/workflows/release.yml \
  --source-ref refs/tags/v<x.y.z>
sha256sum -c eip-review-host-linux-x64.cdx.json.sha256
```

`sha256sum -c` shows that the two SBOM assets agree with each other. To show that the attested SBOM is the attached file, compare them as JSON (the statement is not byte for byte the file):

```bash
diff <(gh attestation verify eip-review-host-linux-x64.tar.gz --repo IcodeNet/icode-engineering-intelligence-platform \
    --predicate-type https://cyclonedx.org/bom \
    --signer-workflow IcodeNet/icode-engineering-intelligence-platform/.github/workflows/release.yml \
    --source-ref refs/tags/v<x.y.z> --format json | jq -S '.[0].verificationResult.statement.predicate') \
  <(jq -S . eip-review-host-linux-x64.cdx.json) && echo "the attested SBOM is the attached file"
```

## Versions

The tag names the version, and the binary reports it.

| Where | Value for the tag `v1.11.0` |
|-------|----------------------------|
| `ReviewHost --version` | `EIP Review Host 1.11.0+<first 12 characters of the tag commit>` |
| Run banner | `EIP Review Host (1.11.0+<commit>): wrote findings.json, ...` |
| `results.sarif`, `runs[0].tool.driver.version` | `1.11.0` |
| `findings.json` `eip.version` and `run-summary.json` `Eip.Version` | `1.11.0+<commit>` |

`EipVersion` (in `ReviewHost.Core`) reads the informational version of its assembly: `Current` is the version without the `+<commit>` metadata, `Build` is the metadata and `Informational` is the whole string. A build without a version reports `0.0.0-dev`. A build from source in the reusable workflow or the composite action (`eip-ref`) reports `0.0.0-dev+<first 12 characters of the EIP commit>`. `review-host/Directory.Build.props` sets the default `Version`, and `.github/scripts/build-release.sh` passes `-p:Version` and `-p:InformationalVersion` for a release.

## Checks before a tag

- The `EIP CI` workflow runs the .NET tests (including `EipVersionTests`, which compares the SARIF driver version with `EipVersion.Current`), the shell tests for `build-release.sh`, `generate-sbom.sh`, `validate-sbom.sh`, `check-archive-digest.sh`, `extract-release-notes.sh` and `check-release-binary.sh`, and a structure test for `release.yml` and the dry run (trigger, job graph, permissions per job, step order, digest checks, pre-release and notes logic).
- The release workflow itself runs the same fixture check (`check-release-binary.sh`) on the built archive before it attests and publishes, so a binary that fails to start, reports the wrong version or loses its AST analysis is never released. The fixture policy also turns the "Pre-merge checks" block of `report.md` off (`report.preMergeChecks.enabled: false`), and the check requires `run-summary.json` to carry [`PreMergeChecks`](artefact-schemas.md#pre-merge-checks) all the same: the result of each pre-merge check (title, description, linked work item, linked issue and scope). The Review Host writes it on every run, whatever that setting says, because the opt-in check runs workflow ([`eip-check-runs.yml`](../.github/workflows/eip-check-runs.yml)) turns it into one GitHub check run per check.
- The `EIP release dry run` workflow runs on a pull request that touches the release build, the Review Host source or the scripts it uses, and on request (`workflow_dispatch`). It builds the single-file binary for `linux-x64` (on `ubuntu-latest`) and for `linux-arm64` (on `ubuntu-24.04-arm`) with `build-release.sh` and the dummy version `1.2.0-dryrun`, extracts each with `fetch-review-host.sh` (the asset of the runner's architecture; checksum and archive shape, no attestation), runs `--version`, and reviews a small synthetic repository with `check-release-binary.sh`. The check requires the version in the banner, in `results.sarif` and in the run stamp, and an AST finding (a `PrRisk-*` finding with a line that names a function), which exists only when the tree-sitter libraries load from the single-file binary. A second dry-run job, once per architecture, does what the release's `sbom` job does: a fresh checkout, `generate-sbom.sh` with the same restore and pinned tool, then `validate-sbom.sh` and the digest check on the result (non-empty, components, `ReviewHost` as the metadata component), and it prints the component count; it does not attest it. An `outputs` job (`contents: read`) then checks the per-architecture digest outputs of the build and SBOM jobs, which are gated on the matrix leg as in `release.yml`: each is 64 hexadecimal characters, the two architectures differ, and each equals the SHA-256 of the matching file. The dry run keeps its files as workflow artefacts for one day, attests nothing, publishes nothing and creates no release.

After each release candidate tag, run the `EIP live verify` workflow with `-f checks=release -f tag=<tag>` and record the result as described in [Verification status](verification-status.md#running-the-live-checks). Its runs are check runs on the release commit, so a failed run blocks the cut of the release until it is re-run green (see [Cut a release](#cut-a-release)).

The same holds for every workflow that runs on the release commit, not only the checks above. The checks of [Cut a release](#cut-a-release) (`cut-release-checks.sh`) refuse a commit when any of its check runs (the results that GitHub shows beside a commit) has not completed with success or skipped. One that catches owners out is `EIP wiki publish` ([`eip-wiki-publish.yml`](../.github/workflows/eip-wiki-publish.yml)), which runs on a merge to `master` that changes `docs/wiki` or the workflow file itself, as a release commit does when it updates wiki pages. It fails until the wiki's first page exists, because GitHub creates the wiki's own git repository only when that page is saved. Before you merge the release commit, open the Wiki tab once, click "Create the first page" and save any text; see [Where these pages come from](wiki/Home.md#where-these-pages-come-from). If the run has already failed, create the page and re-run the failed run before you start the cut. A re-run publishes the wiki pages of the release commit, so if later merges to `master` changed `docs/wiki`, run `EIP wiki publish` by hand on `master` afterwards to put the newest pages back.

## Changelog

`CHANGELOG.md` lists changes by release. For the tag `vX.Y.Z` the release workflow picks the notes in this order:

1. The section whose heading starts with the version (`## [X.Y.Z]`, `## [X.Y.Z] - <date>`, `## X.Y.Z` or `## vX.Y.Z`), up to the next level-two heading.
2. The `## [Unreleased]` section, only when it says it becomes that version (a sentence such as `This section becomes X.Y.Z.`, which is left out of the notes).
3. Generated notes, when the changelog is missing or neither section applies.

A pre-release tag (`vX.Y.Z-rc.1`) uses its own section, or an `[Unreleased]` section that names that exact version; otherwise it gets generated notes. The release commit renames the `[Unreleased]` heading to `## [X.Y.Z]` (without a date), drops the "becomes" sentence and adds an empty `[Unreleased]` section above it. The release candidate and the release are both tagged on that commit, so the release candidate has no section of its own and gets generated notes. Relative `docs/...` links in the notes are rewritten to absolute links at the tag, so they resolve on the release page.

The release commit also removes every note that says a part "needs the first release after" the previous release, because the release it makes contains that part. Reword each note to name the new release, for example "needs X.Y.Z or later", or drop it where every supported release has the part. With 1.9.0 as the previous release, this lists the notes (replace `1\.9\.0` with the previous release):

```bash
grep -rnE "first (EIP )?release after 1\.9\.0" --include='*.md' --include='*.yml' --include='*.py' --exclude=CHANGELOG.md .
```

The release commit is ready when the command prints nothing.

## Cut a release

The `EIP cut release` workflow (`.github/workflows/cut-release.yml`) creates a version tag on a commit of `master` once the owner approves it. The tag push starts the release workflow. An agent or a person starts it from `master` with the tag and the full commit SHA:

```bash
gh workflow run cut-release.yml --repo IcodeNet/icode-engineering-intelligence-platform --ref master \
  -f tag=v<x.y.z>-rc.1 -f sha=<commit sha>
```

The run is named `Cut <tag> on <sha>`. It has two jobs, and the workflow grants no permission at the top level. Neither job's `GITHUB_TOKEN` can write.

| Job | Permissions | What it does |
|-----|-------------|--------------|
| `preflight` | `contents: read`, `checks: read` | Runs `.github/scripts/cut-release-checks.sh`, so a request that fails a check never reaches the owner. |
| `tag` (environment `release`) | `contents: read`, `checks: read` | Waits for a required reviewer of the `release` environment to approve, then runs the same checks again. It checks that the environment holds the secrets `RELEASE_APP_CLIENT_ID` and `RELEASE_APP_PRIVATE_KEY` and fails without them. It mints a token of the release GitHub App with `actions/create-github-app-token`, for this repository only and with Contents write only, and creates the tag with that token through the REST API (`POST git/refs`). The token is used in that one step and is revoked when the job ends. |

The tag ruleset lets only the repository admin role and the release App create `v*` tags. The workflows' `GITHUB_TOKEN` is not on its bypass list, so no other workflow, on any branch, can create a release tag. A tag created with an App token fires the `push` event, so `release.yml` starts through its tag trigger and runs all its own checks. The secrets are environment secrets of `release`, never repository secrets, so only a job that runs in `release` after an approval can read them. A missing environment, or one that GitHub creates on first use without the secrets, cannot tag.

`cut-release-checks.sh` fails with a message that names the failed check when:

- the tag does not match the pattern `release.yml` accepts (`v1.2.3` or `v1.2.3-rc.1`), or the SHA is not 40 lower-case hexadecimal characters;
- the workflow does not run from `refs/heads/master`;
- the commit is not on `master` (the compare API reports it neither identical to nor behind the branch head);
- the tag exists;
- the version is not greater than the latest existing release tag, by semantic version precedence (a release candidate counts below its release: `v1.5.0-rc.2` < `v1.5.0` < `v1.5.1-rc.1`), so a patch for an older minor cannot be cut once a newer version is tagged;
- for a release (a tag without a suffix): no release candidate tag `v<x.y.z>-rc.N` points at the same commit, or `CHANGELOG.md` at that commit has no non-empty `## [X.Y.Z]` section;
- a check run on the commit has not completed with `success` or `skipped`, or one of the `EIP CI` jobs (`Build and test (.NET)`, `Reporting module tests (Python)` and `Script tests (shell)`, the default of `EIP_REQUIRED_CHECKS`) is not there with `success`. The runs of the cut release workflow itself, whose job names start with `Cut release`, are not counted.

The release runs of the release candidate are check runs on the same commit. A failed or unfinished release run of `v<x.y.z>-rc.N` therefore blocks the cut of `v<x.y.z>` until it is re-run green (`gh workflow run release.yml --ref <rc tag> -f tag=<rc tag>`). The same holds for an `EIP live verify` run started from `master` while the release commit is its head: a failed run blocks the cut of `v<x.y.z>` until it is re-run green.

The flow is the one in [Owner steps](#owner-steps): cut `v<x.y.z>-rc.1` on the release commit, verify the pre-release, then cut `v<x.y.z>` on the same commit.

### Set up the release App and environment

These steps are owner settings, run once, in this order.

1. **Create the GitHub App.** Open github.com, **Settings → Developer settings → GitHub Apps → New GitHub App** (`https://github.com/settings/apps/new`). Give it a name such as `eip-release-tagger` and any homepage URL. Clear **Webhook → Active**. Under **Repository permissions**, set **Contents** to **Read and write** and leave every other permission at **No access**. Under **Where can this GitHub App be installed?**, choose **Only on this account**. Create the App, then note its **App ID** and **Client ID**. Under **Private keys**, choose **Generate a private key**, which downloads a `.pem` file. Then **Install App** (the App's page also shows the install link `https://github.com/apps/<app-slug>/installations/new`), choose **Only select repositories** and pick this repository.
2. **Create the `release` environment**, with the owner as required reviewer, deployment branches limited to `master`, `prevent_self_review` off, so the owner can approve a run that the owner's own token started, and `can_admins_bypass` off, so no admin can skip the required approval:

   ```bash
   gh api -X PUT repos/<owner>/<repo>/environments/release --input - <<'JSON'
   {"reviewers":[{"type":"User","id":<owner user id>}],"prevent_self_review":false,"can_admins_bypass":false,"deployment_branch_policy":{"protected_branches":false,"custom_branch_policies":true}}
   JSON
   gh api -X POST repos/<owner>/<repo>/environments/release/deployment-branch-policies -f name=master -f type=branch
   ```

3. **Set the two environment secrets.** Set them on the `release` environment (`--env release`), never as repository secrets. Read the key from its file:

   ```bash
   gh secret set RELEASE_APP_CLIENT_ID --env release --repo <owner>/<repo> --body '<client id>'
   gh secret set RELEASE_APP_PRIVATE_KEY --env release --repo <owner>/<repo> < <path to the .pem file>
   ```

   Then delete the `.pem` file.

4. **Add the App to the bypass list of the tag ruleset**, keeping the repository admin role (`RepositoryRole` 5). `<app id>` is the App ID from step 1. The App must be installed on this repository before this update, otherwise GitHub rejects the bypass actor with "must be part of the ruleset source or owner organization":

   ```bash
   gh api -X PUT repos/<owner>/<repo>/rulesets/<ruleset id> --input - <<'JSON'
   {
     "name": "Release tags",
     "target": "tag",
     "enforcement": "active",
     "conditions": {"ref_name": {"include": ["refs/tags/v*"], "exclude": []}},
     "rules": [{"type": "creation"}, {"type": "update"}, {"type": "deletion"}, {"type": "non_fast_forward"}],
     "bypass_actors": [
       {"actor_id": 5, "actor_type": "RepositoryRole", "bypass_mode": "always"},
       {"actor_id": <app id>, "actor_type": "Integration", "bypass_mode": "always"}
     ]
   }
   JSON
   ```

## Owner steps

These steps need repository settings or an approval in the `release` environment, which only the owner can give.

1. **Tag ruleset.** Create a ruleset for the tag pattern `v*` that restricts creation, update and deletion, with the repository admin role on the bypass list. A pushed version tag then cannot be moved or deleted.
   For [Cut a release](#cut-a-release), the release App is on the bypass list too; see [Set up the release App and environment](#set-up-the-release-app-and-environment).
2. **Release candidate.** Choose the release commit on the default branch (the one that carries the `## [X.Y.Z]` heading and no "needs the first release after" note; see [Changelog](#changelog)) whose `EIP CI` run and every other check run are green (see [Checks before a tag](#checks-before-a-tag)), start [Cut a release](#cut-a-release) for a tag with a suffix on it, and approve the run in the `release` environment:

   ```bash
   gh workflow run cut-release.yml --repo IcodeNet/icode-engineering-intelligence-platform --ref master \
     -f tag=v<x.y.z>-rc.1 -f sha=<commit sha>
   ```

   The `EIP release` workflow builds, attests, attaches the assets to a draft and publishes it as a pre-release. Check that the release lists the eight assets (an archive, an SBOM and their checksums for each of `linux-x64` and `linux-arm64`) and that the attestations of each archive verify (shown for `linux-x64`; repeat with `eip-review-host-linux-arm64.tar.gz`):

   ```bash
   gh release view v<x.y.z>-rc.1 --repo IcodeNet/icode-engineering-intelligence-platform --json assets,isDraft,isPrerelease
   gh attestation verify eip-review-host-linux-x64.tar.gz --repo IcodeNet/icode-engineering-intelligence-platform \
     --signer-workflow IcodeNet/icode-engineering-intelligence-platform/.github/workflows/release.yml \
     --source-ref refs/tags/v<x.y.z>-rc.1
   gh attestation verify eip-review-host-linux-x64.tar.gz --repo IcodeNet/icode-engineering-intelligence-platform \
     --predicate-type https://cyclonedx.org/bom \
     --signer-workflow IcodeNet/icode-engineering-intelligence-platform/.github/workflows/release.yml \
     --source-ref refs/tags/v<x.y.z>-rc.1
   ```
3. **Release.** Cut `v<x.y.z>` on that same release commit the same way. The workflow publishes a full release. A release cannot be changed after it is published: a fix needs a new tag.
4. **Bump the self-review pin.** Open a pull request that moves `.github/workflows/eip-review.yml` to the new release; see [EIP reviews itself with its newest release](#eip-reviews-itself-with-its-newest-release).

A failed run before the publish step leaves at most a draft release. Run the workflow again for the same tag (`gh workflow run release.yml --ref <tag> -f tag=<tag>`); it reuses the draft and replaces its assets. When the `attest` job succeeded and the `upload` job failed, the attestations of that run stay in place for an archive that is not published; the new run attests its own archive.

## EIP reviews itself with its newest release

Every pull request of this repository is reviewed twice:

| Workflow | Which EIP runs | Sticky comment marker |
|----------|----------------|-----------------------|
| `EIP review (released)` (`.github/workflows/eip-review.yml`) | The newest release: the prebuilt Review Host of the pinned tag, its checksum and build provenance verified | `<!-- REVIEW_HOST_REPORT -->` (the default) |
| `EIP reusable workflow self-test` (`.github/workflows/eip-self-test.yml`) | The pull request's own code, built from its head commit | None: `post-comment: false`. The body, with the marker `<!-- REVIEW_HOST_REPORT:self-test -->` (`comment-key: self-test`), is in the job summary and the `eip-self-test-comment` artefact |

The self-test shows that the changed workflow and Review Host still work end to end. It cannot judge the change fairly, because a change that weakens a check also weakens the self-test of that change. The released review is a caller exactly like [the workflow template](workflow-template.yml): it runs on every pull request to `master` (no path filter) and in the merge queue, is advisory only, skips Dependabot pull requests (their read-only token would make the release's comment step fail), uploads its artefacts as `eip-released-*` and reads EIP's own policy, `.github/eip/policy.yml`, from the base commit, so a pull request cannot change the release or the policy it is reviewed by without that change showing in the diff. A pull request has one EIP comment, the released review's, with the default marker. The self-test posts none (`post-comment: false`): its report is in the job summary and the `eip-self-test-comment` artefact, which its `assert` job checks, and its run deletes a self-test comment left by an earlier run. From 1.8.0 a review edits or deletes only a comment that the github-actions app wrote and whose first line is its own marker (a review without a key also adopts an old-layout github-actions comment that has "EIP Review Report" and no marker at all), so neither review touches the other's comment or a person's comment that quotes a marker. The self-test also uploads SARIF (the results file format that GitHub Code Scanning reads, shown as annotations on the diff) in its own categories (`sarif-category: eip-self-test` and `eip-self-test-shallow`) and applies no risk label (`risk-label: false`), so the released review's `eip-review` annotations and its `eip-risk-*` label stand.

AI review is on for EIP's own pull requests and stays advisory: it runs once the repository secret `ANTHROPIC_API_KEY` exists, sends the redacted diff to Anthropic only (model `claude-haiku-5-5`), and makes no call that would take one pull request run over 0.25 USD. Until the secret exists, the AI step is skipped with an Info note in the report and the run stays green. To switch AI review off, set `ai.enabled: false` in `.github/eip/policy.yml`; the review reads that file from the base commit, so the change applies to every review that runs after it merges. The limits and the planning rates behind the cap are in that file; see [AI providers](ai-providers.md#cost-cap). With these rates, the second "repair" request (sent once when the model's first reply is not valid JSON) is refused by the 0.25 USD cap when the prompt is longer than somewhere between about 4,500 and 15,000 tokens (a token is roughly four characters), depending on how long the first reply was; that is safe, and the report shows it as a `cost-cap` note.

### The differential signal

The released review guards the changing one. On each pull request that runs the self-test, its `differential` job compares the findings of the two versions and writes the result to the job summary of the self-test run, under "EIP differential signal". It posts no comment, uploads no SARIF and applies no label, and it never fails the run.

For a fair comparison both versions review the pull request with the same policy. The self-test reviews use the fixture policy `.github/eip-self-test/policy.yml` and an organisation policy, which turn on other checks and exclude other paths than EIP's own policy, so comparing them with the released review would mostly show policy differences. The job therefore runs the pull request's own code once more, through the composite action (`uses: ./`, built from the head commit), with the released review's policy `.github/eip/policy.yml` read from the base commit, and uploads its artefacts as `eip-differential-*`. It then waits up to 20 minutes for the `EIP review (released)` run of the same head commit, downloads its `eip-released-findings` artefact and compares the two `findings.json` files with `.github/scripts/eip-differential.py`. The released run is found the way `/eip dismiss` finds a review run: exact workflow path, event `pull_request`, the head commit, a branch of this repository and this pull request with the default branch as base, and only when `.github/workflows/eip-review.yml` is the same file on the head commit as on the default branch.

Findings are matched by their version 2 fingerprint (`fingerprintV2`), the finding id that stays the same when lines move; suppressed findings are left out, and so are AI review findings (source plugin `AICodeReview` or `ReasoningStub`, or a rule id that starts with `AI-`) and EIP configuration notes (rule id `EIP-Config`, for example "ANTHROPIC_API_KEY not set"), as the baseline leaves them out. AI findings come from a model and change from run to run, and configuration notes describe each run's setup: only the released review gets the AI key. The summary says "AI review findings and EIP configuration notes are not compared". The summary names both sides: the release version and commit, read from the released `findings.json` (for example "the released version 1.7.0 (commit `ee6d29104b66`)"), and the pull request's head commit. It counts the findings of each side and those that both report, and lists, at most 25 each (the `eip-differential-summary` artefact holds a JSON copy with at most 100 each):

| Section | What it means | What to do |
|---------|---------------|------------|
| No longer reported since the release | The released version reports the finding and the pull request's version does not | Check whether the code the finding points at is fixed; if it is not, a check changed since the release misses it |
| New since the release | Only the pull request's version reports the finding | Expected when a check is added or sharpened since the release; otherwise a changed check reports something it should not |

The pull request's version is the default branch plus the pull request, so the differences include every change to the checks that the default branch holds and the pinned release does not, not only the pull request's own. A difference comes from the pull request only when the pull request changes the check that reports the rule (its plugin under `review-host/src/`, or the default policy); the same difference on another open pull request points at the default branch. Right after the pin moves to a new release, the unreleased changes are few and nearly every difference is the pull request's own.

Each entry names the rule id with its title and a link to its description from the rule catalogue of `/eip explain`, the severity in words and the file and line; no finding message is copied. Findings without a version 2 fingerprint are counted as not compared.

The summary says "Not compared" and why when the released findings are not available: no completed released run before the wait ran out, a released run without a findings artefact (the run was skipped, as on a draft pull request, or was cancelled or failed), a pull request that changes `.github/workflows/eip-review.yml`, which includes the pin bump after each release, or a findings file that is missing, larger than 20 MiB or not readable. A pull request that touches none of the self-test's paths runs no self-test, so it has no differential signal. The self-test does not run when a draft is marked ready for review, so a draft pull request shows "Not compared" (the released review skips drafts) until its next push.

The `fetch` and `compare` steps run `.github/scripts/eip-differential.py` from the pull request's own checkout, so a pull request can change its own signal. That is acceptable for an advisory check; the released review's own comment and artefacts are what a pull request cannot change.

### Bump the pin after a release

The pin is moved by hand, in a pull request after each full release (step 4 of [Owner steps](#owner-steps)). Pre-releases (`v<x.y.z>-rc.N`) are not pinned. In `.github/workflows/eip-review.yml`:

1. Look up the commit of the tag: `gh api repos/IcodeNet/icode-engineering-intelligence-platform/git/ref/tags/v<x.y.z> --jq .object.sha` (a lightweight tag points at the commit itself).
2. Set that full 40-character SHA in `uses: ...eip-pr-review.yml@<sha> # v<x.y.z>` and in `eip-ref`, and the tag in `eip-version` and in the version comment.
3. In the same pull request, set the default of the `eip-version` input of `.github/workflows/eip-fix-self-test.yml` (the [live self-test of the AI fix command](fix-command.md#live-self-test)) to the same tag. `test_fix_self_test_workflow.py` fails while the two differ.

A guard test (`.github/scripts/tests/test_eip_review_workflow.py`) fails when the `uses:` pin is not a full SHA with a `# v<x.y.z>` comment, when that version has no `## [X.Y.Z]` section in `CHANGELOG.md`, or when `eip-ref` and `eip-version` disagree with the pin. It does not demand the newest release, because the release commit carries the new `## [X.Y.Z]` section before its tag exists.

### Protect the reviewer

A pull request runs its own copy of `.github/workflows/eip-review.yml`, so it can move the pin to another commit or remove the review. This repository protects it with `.github/CODEOWNERS` (the owner owns `.github/workflows/`, `.github/eip/` and the code owners file itself) and a default-branch ruleset, "Protect workflows and policy", that requires a pull request and code owner review; the repository admin role may bypass it only through a pull request. A pull request from anyone else that changes the reviewer, the policy or the code owners file then needs the owner's review before it merges.

## Verify a published release

Run this sequence after the release candidate and again after the release, with `T` set to the tag and `SHA` to the release commit. It checks both architectures. `EIP live verify` also downloads and verifies the `linux-x64` and `linux-arm64` archives (checksum and provenance with `fetch-review-host.sh`, SBOM checksum and attestation) and runs `--version` for the binary of the runner's architecture only, because an x64 runner cannot execute the arm64 binary; the commands below are the manual check of the same assets.

```bash
R=IcodeNet/icode-engineering-intelligence-platform; T=v<x.y.z>-rc.1; SHA=<release commit sha>
gh release view $T --repo $R --json assets,isDraft,isPrerelease \
  --jq '{isDraft,isPrerelease,count:(.assets|length),names:[.assets[].name]|sort}'   # count 8, isDraft false; isPrerelease true for a candidate
mkdir $T && cd $T && gh release download $T --repo $R && sha256sum -c *.sha256      # four OK lines
for rid in linux-x64 linux-arm64; do
  gh attestation verify eip-review-host-$rid.tar.gz --repo $R \
    --signer-workflow $R/.github/workflows/release.yml \
    --source-ref refs/tags/$T --source-digest $SHA --deny-self-hosted-runners
  gh attestation verify eip-review-host-$rid.tar.gz --repo $R \
    --predicate-type https://cyclonedx.org/bom \
    --signer-workflow $R/.github/workflows/release.yml --source-ref refs/tags/$T
  diff <(gh attestation verify eip-review-host-$rid.tar.gz --repo $R \
      --predicate-type https://cyclonedx.org/bom \
      --signer-workflow $R/.github/workflows/release.yml --source-ref refs/tags/$T \
      --format json | jq -S '.[0].verificationResult.statement.predicate') \
    <(jq -S . eip-review-host-$rid.cdx.json) && echo "$rid: the attested SBOM is the attached file"
done
gh workflow run eip-live-verify.yml --repo $R -f checks=release -f tag=$T
```

For the release, set `T=v<x.y.z>` on the same `SHA`; `isPrerelease` is then false. The provenance flags are the ones `fetch-review-host.sh` uses.
