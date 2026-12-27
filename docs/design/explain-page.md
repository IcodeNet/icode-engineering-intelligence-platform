# An explain page for a pull request (design note)

> **Status: plan.** Nothing on this page is built. It is the design note that feature 26 of the [CodeRabbit parity list](../competitor-review-2026-12.md#coderabbit-parity-ranked) asks for before any code. The Review Host writes no HTML today, and no `report.explainPage` key exists; the policy validator (`review-host/src/ReviewHost.Core/PolicyValidator.cs`) reports such a key as unknown and ignores it.

The explain page would be one self-contained HTML file, uploaded as a run artefact, that walks a reviewer through the change area by area in a suggested order, with each hunk of the diff and the findings on it side by side. It needs no hosted service, no script and no network: a reviewer downloads the artefact and opens the file.

It is not the existing `/eip explain <finding-id>` command ([EIP commands](../eip-commands.md)), which replies in the pull request with an explanation of one finding from the rule catalogue. The page covers the whole pull request, so its artefact and policy key say "explain page" to keep the two apart.

## Problem and user value

The sticky comment and `report.md` list findings and areas, but a reviewer still opens the diff in another tab and finds each finding's line by hand. On a large pull request the order of reading matters too. A single page that puts the walkthrough, the order and the findings next to the code shortens the review and makes the report easier to act on.

## What CodeRabbit does

From search results, not read: CodeRabbit Explain, formerly Change Stack, presents a pull request as layers in a reading order, with pages on navigation, findings and reading diffs [CR1, CR2]. It is a hosted view; how it orders the layers was not confirmed.

## What EIP has today

| Existing part | What the page takes from it |
|---------------|-----------------------------|
| The walkthrough (`ChangeWalkthrough` and `WalkthroughMarkdown` in `review-host/src/ReviewHost.Core/ChangeWalkthrough.cs`) | The areas, their files, kinds and line counts, and the prose sentences (`AreaProse`). `WalkthroughMarkdown.Order` sorts areas by changed lines, then files, then name, with the combined docs and config row last |
| The recommended review order (feature 11 of the [competitor review](../competitor-review-2026-12.md)) | Planned, not built. Until it is, the page uses `WalkthroughMarkdown.Order` and says so |
| The change call view (`ChangeCallViewBuilder`, `CallViewMermaid` in `review-host/src/ReviewHost.Core/CallViewDiagram.cs`) | The diagram's participants and calls, at most 8 participants and 20 messages, shown only from 3 steps (`MinSteps`) |
| `findings.json` and `report.md` | The findings with file, line, severity, rule, message and status, and the merge risk, security surface and change type lines |
| `UnifiedDiffLines` (`review-host/src/ReviewHost.Core/UnifiedDiffLines.cs`) and the diff the host already reads | The hunks to show, without reading any extra file |
| The upload steps of `eip-pr-review.yml` | One artefact per output, named `<artifact-prefix>-<name>` |

## Design

**Layout.** One `explain.html` with:

1. A header: the merge risk line, the change type and the security surface rating, copied from the report, and the head commit.
2. A contents list of the areas in reading order, each with its file and finding counts.
3. Per area, the prose sentences, then each file's hunks as a table of old line, new line and text, with the findings on that line in a column beside it (severity, rule, message, finding id, and a link to the rule's description).
4. The call view as a plain list of calls ("`A` calls `B`"), because a Mermaid drawing needs a script. The page says "drawn from the parsed source, not AI", as the report does.
5. Findings without a line, and the analysis limits, at the end.

**No script.** The file carries a Content Security Policy `meta` tag of `default-src 'none'; style-src 'unsafe-inline'`, inline CSS only, no form, no remote image, font or link other than plain links to the repository's pages. Folding uses `<details>`.

**Order.** Areas follow the review order once feature 11 is built; files within an area follow most changed lines first. The contents list says which order was used.

## Safety and trust boundaries

- **Everything shown is untrusted:** file names, code lines, commit subjects and finding messages. Every text is HTML-escaped by one function with tests, never inserted as markup, and invisible and control characters are removed as Review details removes them from file names.
- **Secrets:** a line that a secret finding flags, and the lines next to it, are shown as `[REDACTED]`, using the same `secretScan.patterns` and `FixGuard`-style secret line test the suggestion paths use.
- **Size caps:** at most 200 files, 400 diff lines per file and 3 MB in all; past a cap the page says what was left out, and a limit entry is added to `report.md`.
- **Never from the pull request branch:** the page template is compiled into the Review Host, and the policy is the one the run already uses. Nothing in the checkout is run.
- **No effect on the gate**, no merge, and no write to GitHub beyond the artefact upload.

## When AI is off

The page is fully deterministic, so it is built the same way with AI off. Any AI part (the AI review findings, and the AI-written paragraph of feature 17, [Walkthrough in prose](../competitor-review-2026-12.md#coderabbit-parity-ranked), once it exists) shows "not checked (AI review is off)" in its place.

## Configuration

```yaml
report:
  explainPage:
    enabled: false      # off by default in the first release
    maxFiles: 200       # 1 to 500
```

The keys follow the existing `report` layering: read from the base commit by default, and an organisation can lock them. A value that cannot be used is an Info `EIP-Config` finding and the default applies.

## Artefacts and schema impact

- A new artefact `<artifact-prefix>-explain` holding only `explain.html`.
- `run-summary.json` gains `ExplainPage` (`Status`, `Reason`, `Bytes`, `Sha256`, `Order`: `review-order` or `walkthrough`), which raises its minor version in `schemas/`, with tests and an entry in `review-host/VERIFICATION.md`.
- No change to `findings.json`. The comment gains one line that names the artefact.

## Workflow changes (needs owner approval)

- An upload step for `<artifact-prefix>-explain` in `eip-pr-review.yml`, and the same in the composite action (`action.yml` and its scripts in `.github/scripts/`).
- The self-test in `eip-self-test.yml` asserts that the artefact is uploaded and holds exactly one file (the same kind of check that `check-artefact-files.sh` makes on release artefacts in `release.yml`).
- `check-doc-facts.py` updates if the new reason codes of `ExplainPage` are listed in the docs.
- A line in the comment step that links to the run's artefacts.

## Test plan

- **Golden cases:** an HTML golden file per existing golden case under `review-host/src/ReviewHost.Tests/Golden/Cases`, checked by the golden drift check; the bootstrap tool writes them.
- **Planted bugs:** a file named `"><img src=x onerror=alert(1)>.cs`; a code line holding `</td></table><script>`; a finding message with `&lt;` and a right-to-left override character; a secret on a changed line; a diff over every cap; a binary file and a symbolic link in the diff; a pull request with no findings and one with only file-level findings.
- **Checks on the output:** the page parses as HTML, holds no `<script`, `on…=` attribute or remote URL other than repository links, and the CSP tag is the first element of the head.

## Pull request slices

1. This note.
2. The HTML writer and escaping function, with unit tests, behind `report.explainPage.enabled`.
3. Golden HTML files and the drift check.
4. The `ExplainPage` record and schema.
5. The upload step, the comment line and the self-test (needs owner approval).
6. The review order of feature 11, when built, replaces the walkthrough order.

## Open questions

| Question | Recommended default |
|----------|---------------------|
| Publish the page to GitHub Pages? | No: a hosted copy of pull request code would outlive the artefact's retention |
| Show unchanged context beyond the hunk? | No; it would mean reading files beyond the diff |
| Build it for merge queue runs? | No; nobody reviews a merge queue run, and it carries no pull request title or description |

## Out of scope

Chat on the page, review actions from the page, a hosted viewer, a drawn diagram, and any AI-written order.

## Sources

From search results, not read:

- [CR1] CodeRabbit Explain: <https://docs.coderabbit.ai/explain>, with its navigation and findings pages <https://docs.coderabbit.ai/explain/navigation> and <https://docs.coderabbit.ai/explain/findings>
- [CR2] CodeRabbit Change Stack: <https://docs.coderabbit.ai/pr-reviews/change-stack>
