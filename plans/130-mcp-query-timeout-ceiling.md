# MCP query timeout ceiling

## Scope

Enable operators to raise the SQL command timeout ceiling for MCP query,
measure, and compare. Keep the 300-second default ceiling and the configured
fallback timeout. The effective process ceiling cannot exceed the operation
budget. The caller may lower the operation budget, which further narrows the
accepted timeout range and caps the fallback for that call.

## Implementation and verification

1. Add a startup flag and carry the effective ceiling through both MCP scope modes.
2. Enforce the call-specific bound and apply the process ceiling in Core.
3. Advertise the process ceiling in tools/list and capabilities, and document the
   relationship between command and operation deadlines.
4. Verify the served schema, capabilities, accepted and rejected calls, and
   the command timeout observed by synthetic SQL sessions. Run `just verify`
   against the local working tree.

### Local evidence

- Working tree based on `256c7882`.
- Nine timeout-focused tests passed. The full standalone MCP suite passed
  576 tests with 4 skipped.
- Built CLI processes reported the operator ceiling and accepted
  `timeout: 750` for a dry-run query in both scope modes.
- Changed C# files passed the formatter check.
- Windows `just verify` passed all five stages. Dashboard passed 575 tests,
  Core passed 4985 with 11 skipped, and MCP passed 576 with 4 skipped.
  A dashboard shutdown test failed in the standalone Core run, then passed
  in isolation and in the full gate.

### CLI follow-up

Allow explicit timeouts of 1..900 seconds for CLI query, measure, and compare.
Use the same ceiling in CLI dispatch, Core validation and CLI capabilities.
Verify all three commands through the real CLI entry point before the local
publication.

The working tree based on `3dc39d5d` passed Windows `just verify`.
All three CLI commands accepted 600 and 900 seconds and rejected 901 seconds
in offline process tests. The full gate passed 575 dashboard tests, 4988 Core
tests with 11 skipped, and 576 MCP tests with 4 skipped.
The local single-file installation matched the publish artifact by SHA-256.
The installed executable passed the same dry-run boundaries for all three
commands, and its help and capabilities reported 1..900 seconds.
