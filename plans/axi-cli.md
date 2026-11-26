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
