# Upgrade to 1.11

This page covers the one change in 1.11.0 that can make a gate fail where it passed before: the licence check of the dependency review treats npm's `UNLICENSED` as not allowed. For every other change in 1.11.0, read the [1.11.0 changelog entry](../CHANGELOG.md#1110).

[Changelog](../CHANGELOG.md) | [Upgrade to 1.10](upgrade-to-1.10.md) | [Wiki home](wiki/Home.md) | [Cross-repo consumption](cross-repo-consumption.md)

## Private packages marked UNLICENSED

The dependency review reads the lockfiles that a pull request changes and checks the licence of each added or changed package against the lists in your policy. In an npm lockfile, `UNLICENSED` means the owner grants no licence at all. Teams often mark their own private packages this way.

**Who is affected:** a repository whose policy has `dependencyReview.enabled: true` and sets `deniedLicences` (a list of licences to block) but not `allowedLicences` (a list of the only licences to accept). Any repository with the dependency review off is not affected.

**What changes:** in 1.11.0, a package marked `UNLICENSED` is not allowed whenever the policy has a licence list, unless `allowedLicences` names it. Such a package gets a `DependencyReview-LicenceNotAllowed` finding (the finding the review gives for a licence that the policy does not accept), at the dependency review's `severity`, which is Major by default. So a pull request that adds or changes one of your private packages can fail a gate that passed on 1.10.

**What to do:** choose one of these before you move the pin.

- **Name it in an allowed list.** Add `UNLICENSED` to `allowedLicences`, together with every other licence you approve. An allowed list accepts only the licences it names, so `allowedLicences: [UNLICENSED]` on its own would make every other licence, such as MIT, not allowed.

  ```yaml
  dependencyReview:
    enabled: true
    deniedLicences: [GPL-3.0-only]
    allowedLicences: [MIT, Apache-2.0, BSD-3-Clause, ISC, UNLICENSED]
  ```

- **Suppress it for one lockfile.** Add a policy suppression with `rule: DependencyReview`, a `file` glob that matches the lockfile, a `reason` and a short `expires` date. While it is active, it hides every dependency review finding in that lockfile, denied packages included, so keep it short. See [Suppressions with expiry](wiki/Policy-cookbook.md#suppressions-with-expiry).

[Dependency review](wiki/Policy-cookbook.md#dependency-review) in the policy cookbook explains every key of the check.

## Pin the release

Move every caller to the commit of the tag `v1.11.0`: `uses:` and `eip-ref`, and `eip-version` where you use the prebuilt Review Host. [Cross-repo consumption](cross-repo-consumption.md) shows how to look up the commit of a tag.

## Check the upgrade

- The next pull request review runs and posts its comment.
- If your repository has private packages marked `UNLICENSED` and the dependency review on, a pull request that changes one of them shows no `DependencyReview-LicenceNotAllowed` finding for it, or shows one only where you meant to block it.
