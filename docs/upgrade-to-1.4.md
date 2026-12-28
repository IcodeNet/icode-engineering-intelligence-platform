# Upgrade to 1.4

1.4.0 adds a security fix for the composite action, the `engine` input of the reusable workflow and two optional inputs for mirrors and forks. Most callers of the reusable workflow that already pin a release change only the pin. Callers of the composite action are unaffected by the `engine` change, because the action has no `engine` input. For them the move is a pin change only. This page lists who must act and what to do.

[Changelog](../CHANGELOG.md) | [Upgrade to 1.3](upgrade-to-1.3.md) | [Wiki home](wiki/Home.md) | [Cross-repo consumption](cross-repo-consumption.md)

## Who must act

| Change | Who is affected | What to do |
|--------|-----------------|------------|
| **Attestation verification cannot be switched off from the caller job.** The download steps set `EIP_VERIFY_ATTESTATION=true` and `EIP_LOCAL_ASSET_DIR=''` in their own environment, so a variable of the caller job or of `GITHUB_ENV` cannot skip the build provenance check or point the download at a local archive. v1.2.0 and v1.3.0 are affected. | Callers of the composite action that set `eip-version`: the action step inherits the environment of the caller job. Callers of the reusable workflow are not exposed, because a caller cannot set the environment of the called workflow's jobs; its download steps set the same values as a safeguard. | Move the action pin to v1.4.0 (see [Pin the release](#pin-the-release)). |
| **The reusable workflow runs the Review Host by default.** The new `engine` input defaults to `reviewhost`, which needs `eip-ref`. A caller with an empty `eip-ref` fails in the `Validate engine` step. | Callers of the reusable workflow that leave `eip-ref` empty and rely on the bootstrap engine by default. | Set `eip-ref` and `eip-version` to a release (recommended), or set `engine: bootstrap`, which runs only with `advisory-only: true`. The bootstrap engine is deprecated; see [Deprecated bootstrap engine](cross-repo-consumption.md#deprecated-bootstrap-engine-and-its-inputs). |

Everything else in 1.4.0 is optional: the `eip-repository` and `eip-signer-repository` inputs for [mirrors and forks](cross-repo-consumption.md#mirrors-and-forks), and the live AI scorecard in the job log. The [changelog](../CHANGELOG.md) lists every change.

## Pin the release

Find the commit of the tag `v1.4.0`:

```bash
gh api repos/IcodeNet/icode-engineering-intelligence-platform/git/ref/tags/v1.4.0 --jq '.object | "\(.type) \(.sha) \(.url)"'
```

If the type is `commit`, the SHA is the commit of the tag. If it is `tag` (an annotated tag), request the printed URL with `gh api <url> --jq .object.sha` to get the commit SHA. For the reusable workflow, set `uses:` and `eip-ref` to the full 40-character commit SHA and `eip-version` to the tag:

```yaml
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<tag-commit-sha>  # v1.4.0
    with:
      eip-ref: <tag-commit-sha>
      eip-version: v1.4.0
```

For the composite action, pin the step the same way:

```yaml
      - uses: IcodeNet/icode-engineering-intelligence-platform@<tag-commit-sha>  # v1.4.0
        with:
          eip-version: v1.4.0
```

The [rollout kit](wiki/Organisation-policy.md#rollout-kit) writes this pin for you. Details are in [Pin a release and run the prebuilt binary](cross-repo-consumption.md#pin-a-release-and-run-the-prebuilt-binary).

## Check the upgrade

1. Update `uses:` (and, for the reusable workflow, `eip-ref`) and `eip-version` to the release.
2. Open a pull request and check that the review run passes the `Validate engine` step of the reusable workflow, or the `Download and verify prebuilt Review Host` step of the composite action, and uploads its artefacts. For the composite action, artefacts upload when `upload-artifacts` is `true`, the default.
