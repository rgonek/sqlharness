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
