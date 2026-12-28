<!-- eip-walkthrough:start -->
### Walkthrough

The change touches 5 areas.

- `src/orders`: 3 files change, with 120 lines added and 30 removed. They are 2 source files and 1 test file. It adds `pricing.ts`. The largest change is in `checkout.ts` (+40 / −25).
- `src/legacy`: it deletes `oldExport.ts`, 30 lines in all.
- `src/billing`: 1 file changes, with 12 lines added and 3 removed. It is a source file. No test file changes in this area.
- `.github/workflows`: 1 file changes, with 4 lines added and 1 removed. It is a config file.
- Docs and config: 3 files change, with 15 lines added and 3 removed. They are 1 config file and 2 documentation files. It adds `docs/guide.md`. No check reads `data/seed.sql` (over the size limit) and `docs/diagram.png` (binary). The largest change is in `docs/guide.md` (+10 / −0).

| Area | Files | Lines | What changed |
| --- | --- | --- | --- |
| `src/orders` | 3 | +120 / −30 | 2 source, 1 test; adds `pricing.ts`; largest `checkout.ts` (+40 / −25) |
| `src/legacy` | 0 | +0 / −0 | deletes `oldExport.ts` (−30) |
| `src/billing` | 1 | +12 / −3 | 1 source |
| `.github/workflows` | 1 | +4 / −1 | 1 config |
| Docs and config | 3 | +15 / −3 | 1 config, 2 docs; adds `docs/guide.md`; skips `data/seed.sql` (over the size limit) and `docs/diagram.png` (binary); largest `docs/guide.md` (+10 / −0) |
<!-- eip-walkthrough:end -->
