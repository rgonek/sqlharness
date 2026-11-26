# SQLHarness CLI ergonomics under AXI

The CLI should make invalid calls correctable in one turn, offer a safe way to continue reading bounded output, and expose its local state quickly.

- CLI usage errors identify an unknown option and list the selected command's options. Legacy mutation flags direct callers to the dashboard-backed mutation command. Keep strict parsing and the existing MCP stdout contract.
- Add a continuation command for paged artifact and compare-matrix results in bounded agent and TOON formats. Build it from the cursor after projection and preserve selectors, output format, and output budgets. Only suggest a larger preview for operations other than persistent mutation.
- Show executable identity, version, profile-file availability and journal configuration on the local home screen. Handle the three bare version flags before loading configuration.
- Expose TOON as an opt-in encoding of the bounded CLI envelope. Count encoded UTF-8 bytes and preserve existing output formats. MCP tooling continues to use its existing format.
- Verify offline CLI behavior, encoding and paging with focused tests, then run the Windows repository gate.

## Offline encoding acceptance

The TOON 4.4 reference decoder reconstructed the same JSON data for two SQL Server plans, one PostgreSQL plan, and a Unicode variant under Windows CP437. The comparison excluded the per-invocation operation reference. The three ordinary plans used more o200k_base tokens in TOON than in compact JSON. The Unicode variant was within a few tokens of compact JSON.

## Windows verification

`just verify -LogDirectory D:/temp/sqlharness-gate-axi-cli-utf8` exited 0 on the final working tree based on `ba658887`. Dashboard 574 passed. Core 4967 passed and 11 skipped. MCP 550 passed and 4 skipped, including both Windows single-file smoke paths among the passing tests. The build and formatting checks passed. The suite excludes live database integration tests.

## Keyed TOON tables

The CLI encoder uses a keyed TOON table when two or more object entries share a uniform schema. Decoding preserves the original map shape and keys. The experimental array-of-rows projection stays outside the CLI.

| Fixture | Compact JSON tokens | Previous TOON tokens | Keyed TOON tokens |
| --- | ---: | ---: | ---: |
| query, 1 row | 141 | 135 | 135 |
| query, 50 rows | 754 | 1017 | 1017 |
| measure, 3 tables | 215 | 268 | 244 |
| measure, 40 tables | 955 | 1267 | 836 |
| compare, 3 tables per variant | 383 | 487 | 439 |
| compare, 40 tables per variant | 1863 | 2485 | 1623 |

Counts use o200k_base. A strict TOON 4.4 decode reproduced the JSON data for all six synthetic reports and the four saved-plan fixtures. The saved plans retained the same output sizes as before the keyed-table change.

Windows `just verify -LogDirectory D:/temp/sqlharness-gate-axi-keyed` exited 0 after the keyed-table change. Dashboard 574 passed. Core 4968 passed and 11 skipped. MCP 550 passed and 4 skipped. Build and formatting passed.

## Whole-branch review corrections

- Recover paged compare-matrix results using either transport's projection, preserving the MCP target and output budgets.
- Prefer the largest fitting CLI artifact page when optional continuation help would exceed its byte budget.
- Identify an empty inline option value after `=` or `:` as a missing value.
- Reproduce all three findings with regression tests and run the Windows gate.

Windows `just verify -LogDirectory D:/temp/sqlharness-gate-axi-review-fixes-50336da5` exited 0 on the working tree based on `50336da5`. Dashboard 574 passed. Core 4978 passed and 11 skipped. MCP 561 passed and 4 skipped. Build and formatting passed. The MCP matrix fixture gained only nextCall (135 UTF-8 bytes); its result stays within 4096 bytes and the suggested call returns the requested cursor.

## Actionable argument diagnostics

- Use the CLI command declarations to diagnose missing flag values and surplus positional arguments, and identify the missing compare source.
- Use the served MCP schema to name unknown fields in closed nested SQL input objects. Preserve existing binding, policy, budgets, and credential filtering.
- Verify CLI and served MCP regressions before running the Windows gate.

Windows `just verify -LogDirectory D:/temp/sqlharness-gate-axi-input-20261126` exited 0 on the working tree based on `bab34c15`. Dashboard 574 passed. Core 4975 passed and 11 skipped. MCP 560 passed and 4 skipped. Build and formatting passed. The built CLI returned exit 2 for missing values and surplus positional arguments in agent JSON and TOON without creating a journal. Served MCP tests covered nested fields in fixed and request scope without echoing their values.

## Empty query results

- Show empty result sets, missing result sets, and wholly omitted rows explicitly in text output.
- Verify that the existing MCP result fields distinguish zero returned rows, selection of no result sets, and rows withheld by limits. Run the Windows gate.

Windows `just verify -LogDirectory D:/temp/sqlharness-gate-axi-empty-20261126` exited 0 on the working tree based on `3e48d16e`. Dashboard 574 passed. Core 4972 passed and 11 skipped. MCP 558 passed and 4 skipped. Build and formatting passed. MCP tests cover empty sets, explicit empty selection, source row limits, and projection omitting all rows of a retained set.

## Recovery for bounded output

- Identify the next artifact page from the shared projected result, using the cursor actually emitted. Preserve transport selectors and budgets.
- Add MCP next-call arguments and distinguish query row limits from output projection limits in both transports. Keep suggestions optional within the response budget and omit replay advice for mutations.
- Verify CLI and served MCP output, then run the Windows gate.

Windows `just verify -LogDirectory D:/temp/sqlharness-gate-axi-recovery-20261126-timing-retry` exited 0 on the working tree based on `3e48d16e`. Dashboard 574 passed. Core 4969 passed and 11 skipped. MCP 555 passed and 4 skipped. Build and formatting passed. The previous run failed a dashboard shutdown timing assertion, which passed in isolation and on the full retry without code changes. The served MCP workflow replayed the supplied next-call arguments to read offline artifact pages.

## Follow-up for CLI and MCP

- Use the shared dry-run validation path to tell callers how to supply missing SQL parameters while preserving the error code and names.
- Make MCP unknown-argument errors identify normal argument names and list supported fields without echoing argument values. Cover fixed-profile and request-scoped servers.
- Run focused CLI and served MCP regression tests, then the Windows gate.

Windows `just verify -LogDirectory D:/temp/sqlharness-gate-axi-shared-20261126-final` exited 0 on the follow-up working tree based on `3e48d16e`. Dashboard 574 passed. Core 4968 passed and 11 skipped. MCP 551 passed and 4 skipped. Build and formatting passed. An offline CLI smoke returned the recovery hint and exit 2 in text, agent JSON, and TOON. The MCP tests exercise both scope modes.

## Local integration

The `feat/axi-cli` branch was fast-forwarded into local `main` at `243fe44c`. Windows `just verify -LogDirectory D:/temp/sqlharness-gate-axi-main-243fe44c` exited 0 in `D:/Dev/sqlharness`. Dashboard 574 passed. Core 4978 passed and 11 skipped. MCP 561 passed and 4 skipped. Build passed. The clean checkout skipped the gate’s working-tree formatting stage. A separate `pwsh ./scripts/format-changed.ps1 -Mode branch -BaseRef ba658887` run exited 0 for all 35 changed C# files.
