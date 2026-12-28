<!-- eip-walkthrough:start -->
### Walkthrough

The change touches 4 areas.

- `src/Orders/PriceRules.cs` and its 2 test files and 1 document: 4 files change, with 40 lines added and 6 removed. They are 1 source file, 2 test files and 1 documentation file. It adds `tests/Orders.Tests/PriceRulesParsingTests.cs`. The largest change is in `tests/Orders.Tests/PriceRulesTests.cs` (+15 / −2).
- `src/Orders/PriceRulesCache.cs` and its test file: 2 files change, with 14 lines added and 1 removed. They are 1 source file and 1 test file. It adds `src/Orders/PriceRulesCache.cs`. The largest change is in `src/Orders/PriceRulesCache.cs` (+8 / −0).
- `tests/Orders.Tests`: 1 file changes, with 4 lines added and none removed. It is a test file.
- Docs and config: 1 file changes, with 1 line added and none removed. It is a documentation file.

| Area | Files | Lines | What changed |
| --- | --- | --- | --- |
| `src/Orders/PriceRules.cs` and its 2 test files and 1 document | 4 | +40 / −6 | 1 source, 2 tests, 1 doc; adds `tests/Orders.Tests/PriceRulesParsingTests.cs`; largest `tests/Orders.Tests/PriceRulesTests.cs` (+15 / −2) |
| `src/Orders/PriceRulesCache.cs` and its test file | 2 | +14 / −1 | 1 source, 1 test; adds `src/Orders/PriceRulesCache.cs`; largest `src/Orders/PriceRulesCache.cs` (+8 / −0) |
| `tests/Orders.Tests` | 1 | +4 / −0 | 1 test |
| Docs and config | 1 | +1 / −0 | 1 doc |
<!-- eip-walkthrough:end -->
