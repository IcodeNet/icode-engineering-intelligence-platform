# EIP Review Report

**Schema version:** 1.5
**Findings count:** 2
**Suppressed findings:** 1

**Run ID:** 555
**Repository:** acme-co/acme-orders-web
**PR:** #7

<details>
<summary><strong>Dimensions</strong></summary>

**Risk tier:** Medium
**Risk score:** 41/100

| Dimension | Score | Level | Summary |
|-----------|-------|-------|---------|
| Diff size | 0.40 | ![Medium](https://img.shields.io/badge/eip-Medium-e67700?style=flat-square) | 12 files changed &amp; 300 lines |

</details>

## Analysis limits

The analysis was limited in 1 place(s), so the results may be incomplete there (Troubleshooting: "Why does my report say analysis was limited?").

- **HotspotChurn** (cap): history read for 20000 commits

<details>
<summary><strong>Findings (2)</strong></summary>

- **High** | Secret-Pattern | [`src/Config.cs` (line 12)](https://github.com/acme-co/acme-orders-web/blob/aaaaaaaa/src/Config.cs#L12)
  A value that looks like a token was added; contact &#64;acme-co/security if it is real.
  Docs: [Rule documentation](https://example.test/rules/secret)

- **Low** | Arch-Boundary | [`src/Ui.cs` (line 3)](https://github.com/acme-co/acme-orders-web/blob/aaaaaaaa/src/Ui.cs#L3)
  Import of &lt;Data&gt; from the UI layer.

</details>
