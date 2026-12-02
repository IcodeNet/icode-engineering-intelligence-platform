## Summary

Prepares the 1.3.0 release the way 1.2.0 was prepared (the pre-tag PR that renamed the changelog heading and updated version text).

- `CHANGELOG.md`: the `[Unreleased]` entries move under `## [1.3.0]` (no date), with an empty `## [Unreleased]` above. Entries are untouched; the Added, Changed, Security and Fixed groups were already single and tidy. The intro line also links the new upgrade page.
- `docs/upgrade-to-1.3.md`: new page. Pin the release, then a table of every change that can affect an adopter (who is affected, what to do), the optional capabilities, and a check list. Linked from the README, the wiki home and the changelog intro.
- Example pins: examples, input descriptions and the version table in `docs/releasing.md` name `v1.3.0` with the `<tag-commit-sha>` placeholder, as 1.2 did. No real SHA is needed before the tag, and `check-doc-facts.py` has no rule on release tags (it checks schema versions, inputs, reason codes, policy sections and providers).
- `tools/rollout/onboard.sh` and its test: the script uncommented the template line `# eip-version: v1.2.0` by matching that exact tag, so bumping the template broke it. It now matches any `vX.Y.Z`, so the template names the release being prepared without a script edit.

The version comes from the tag at release (`build-release.sh` passes `-p:Version` and `-p:InformationalVersion`; `Directory.Build.props` holds only a `0.0.0-dev` default), so there is no csproj bump.

Left unchanged on purpose: `docs/upgrade-to-1.2.md` (history of 1.2), the dry run's `1.2.0-dryrun` dummy version, test fixtures and script comments that use 1.2.x as a generic example, `docs/verification-status.md` (a dated live run), `docs/tracking-dismiss-accept-rate.md` (the line `for example v1.2.0` is in a page under consolidation in another PR; it can change to v1.3.0 there or in the post-tag PR), and the roadmap (organised by phase, not by release).

## Checks run locally

- `check-doc-facts.py`: 0 problems. `check-doc-links.py docs README.md`: 0 broken links.
- `extract-release-notes.sh CHANGELOG.md v1.3.0 <out> <blob base>`: 64 lines, starts at `### Added`, relative `docs/...` links rewritten to `blob/v1.3.0/...`.
- All `.github/scripts/tests/test-*.sh`, `python3 -m unittest discover -s .github/scripts/tests` (471 tests) and `reporting/tests`: pass.

## Release checklist (docs/releasing.md)

Done in this PR:
- [x] Changelog section `## [1.3.0]` with an empty `[Unreleased]` above; notes extract cleanly
- [x] Upgrade page for the release
- [x] Version text in examples and input descriptions
- [x] Docs facts and links checks pass; script tests pass
- [x] `EIP release dry run` runs on this PR (it touches `release.yml` and scripts); see the CI checks

Owner steps, after this PR merges and `EIP CI` is green on the merge commit:
- [ ] Tag ruleset for `v*` (restrict creation, update and deletion; admin bypass), if not yet created
- [ ] Release candidate on the merge commit:
  `gh api repos/IcodeNet/icode-engineering-intelligence-platform/git/refs -f ref=refs/tags/v1.3.0-rc.1 -f sha=<merge commit sha>`
- [ ] Check the pre-release: eight assets, `gh release view v1.3.0-rc.1 ...`, `gh attestation verify` for the provenance and the SBOM of both architectures
- [ ] `EIP live verify` with `-f checks=release -f tag=v1.3.0-rc.1`, and record the result in `docs/verification-status.md`
- [ ] Release: `gh api repos/IcodeNet/icode-engineering-intelligence-platform/git/refs -f ref=refs/tags/v1.3.0 -f sha=<same commit sha>`
- [ ] After the tag, read the commit of `v1.3.0` for the pin and run the rollout kit against it

Follow-up (not in this PR): a post-tag PR records the live verify run of the release and, if wanted, replaces the `<tag-commit-sha>` placeholders with the SHA of the tag in the pages that quote one.

🤖 Generated with [Claude Code](https://claude.ai/code)

https://claude.ai/code/session_01QGhPz13EmzMjsUXbnaiNVG
