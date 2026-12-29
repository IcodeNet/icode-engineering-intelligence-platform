# Upgrade to 1.11

1.11.0 adds the dependency review, a check of the licences of packages that a pull request adds or changes. It is off by default, so it changes no run until you turn it on. This page covers two behaviours to know: the dependency review's licence check treats npm's `UNLICENSED` as not allowed, and, whether or not you turn it on, a plain word in the list of component paths now matches only a folder of that name. Other 1.11.0 changes do change existing runs, such as eight more secret patterns in the secret scan and the new wording of the merge risk line; read the [1.11.0 changelog entry](../CHANGELOG.md#1110) for all of them.

[Changelog](../CHANGELOG.md) | [Upgrade to 1.10](upgrade-to-1.10.md) | [Wiki home](wiki/Home.md) | [Cross-repo consumption](cross-repo-consumption.md)

## Private packages marked UNLICENSED

The dependency review reads the lockfiles that a pull request changes and checks the licence of each added or changed package against the lists in your policy. In an npm lockfile, `UNLICENSED` means the owner grants no licence at all. Teams often mark their own private packages this way.

**Who it affects:** a repository that turns the dependency review on (`dependencyReview.enabled: true`) and sets `deniedLicences` (a list of licences to block) but not `allowedLicences` (a list of the only licences to accept). A repository that leaves the dependency review off sees no change.

**What happens:** a package marked `UNLICENSED` is not allowed whenever the policy has a licence list, unless `allowedLicences` names it. This differs from every other licence, which a list of denied licences blocks only when it names it. Such a package gets a `DependencyReview-LicenceNotAllowed` finding (the finding the review gives for a licence that the policy does not accept), at the dependency review's `severity`, which is Major by default. So with a list of denied licences alone, a pull request that adds or changes one of your private packages can fail the gate. If you do want to block such packages, put `UNLICENSED` in `deniedLicences`: they then get `DependencyReview-DeniedLicence` instead.

**What to do:** if your private packages should pass, choose one of these when you turn the dependency review on.

- **Name it in an allowed list.** Add `UNLICENSED` to `allowedLicences`, together with every other licence you approve. An allowed list accepts only the licences it names, so `allowedLicences: [UNLICENSED]` on its own would make every other licence, such as MIT, not allowed. Setting any allowed list also lists, in one finding per lockfile, the packages whose licence could not be checked, as `DependencyReview-UnknownLicence` at `unknownLicenceSeverity` (Info by default).

  ```yaml
  dependencyReview:
    enabled: true
    deniedLicences: [GPL-3.0-only]
    allowedLicences: [MIT, Apache-2.0, BSD-3-Clause, ISC, UNLICENSED]
  ```

- **Suppress it for one lockfile.** Add a policy suppression with `rule: DependencyReview`, a `file` pattern that matches the lockfile (a glob: a path pattern in which `*` matches any characters within one folder name and `**` matches any number of folders, such as `**/package-lock.json`), a `reason` and a short `expires` date. While it is active, it hides every dependency review finding in that lockfile, denied packages included, so keep it short. See [Suppressions with expiry](wiki/Policy-cookbook.md#suppressions-with-expiry).

[Dependency review](wiki/Policy-cookbook.md#dependency-review) in the policy cookbook explains every key of the check.

## Check: a plain word in the component paths matches only a folder

The component complexity signal (`PrRisk-ComponentComplexity`, one of the PR risk signals, the size and complexity checks of a pull request) gives points to each changed UI component file and to the decision and exit keywords, such as `if` and `return`, in the lines a pull request adds to those files. `prRisk.componentPathIndicators` in your policy says which files are UI components.

**Who it affects:** a repository whose policy sets `prRisk.componentPathIndicators` with a plain word (an entry with no leading dot), such as `component`, and relies on that word matching anywhere in a path. A repository that keeps the default list has nothing to do, but it can see fewer component files too: in 1.10 the default was `[component, components, .tsx, .jsx]`, and every entry, folder names included, matched any path that contained it; the 1.11 default is `[.tsx, .jsx, .vue, .svelte, components]`.

**What happens:** an entry that starts with a dot is a file extension, which must end the file name. Any other entry now matches only a front-end source file (such as a `.ts`, `.tsx`, `.js`, `.jsx`, `.vue` or `.svelte` file) under a folder whose whole name is that word, ignoring letter case. So `component` no longer matches `src/componentsLib/OrderCard.tsx` or a file named `OrderComponentFactory.cs`, and files that it matched before can stop counting as components. The component score of such a pull request can then be lower, and a `PrRisk-ComponentComplexity` finding that it raised before may not show.

**What to do:** change the word to the name of the folder that holds your components, such as `components`, or to an extension, such as `.tsx`.

```yaml
prRisk:
  componentPathIndicators: [.tsx, .vue, components]
```

[Risk thresholds and critical paths](wiki/Policy-cookbook.md#risk-thresholds-and-critical-paths) in the policy cookbook explains what counts as a component file.

## Pin the release

Move every caller to the commit of the tag `v1.11.0`: `uses:` and `eip-ref`, and `eip-version` where you use the prebuilt Review Host. [Cross-repo consumption](cross-repo-consumption.md) shows how to look up the commit of a tag.

## Check the upgrade

- The next pull request review runs and posts its comment.
- If your repository has private packages marked `UNLICENSED` and the dependency review on, a pull request that changes one of them shows no `DependencyReview-LicenceNotAllowed` finding for it. If you chose to block such packages, it shows `DependencyReview-DeniedLicence` instead.
- If you changed a plain word in `prRisk.componentPathIndicators`, a pull request that adds to or edits one of your UI components shows it in the `ComponentComplexity` row of the collapsed Dimensions block of the comment: the row's summary counts at least one component file, such as "1 component file(s), complexity signal 7." (3 points for the file and 4 keywords in its added lines).
