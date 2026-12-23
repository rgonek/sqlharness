---
name: sqlharness
description: "Use when collecting SQL Server, Azure SQL or PostgreSQL query and benchmark evidence through SQLHarness CLI or MCP."
---

# SQLHarness

## Prepare

Every call names one complete target address such as `uat/tenant/pl/acme`; its first segment is the environment. List targets before the first use with MCP `sqlharness_capabilities` or CLI `sqlharness targets list --json`, fill in every `{variable}`, and use only an operation listed in the target's `can`. Keep the requested environment and variable values; changing either needs a new user request. After an unknown-target error, correct the address within the same environment or ask.

Read `engineGuidance` before writing platform-specific SQL or setup: pass `target` to MCP capabilities, or the address to the CLI command below. Discover arguments through installed tool schemas or CLI help.

<!-- docs-sync:example -->
```powershell
sqlharness capabilities <target> --json
```

Execute once the target and required inputs are resolved, check that the `target` echoed in the MCP result is the one you meant, using parameters and query shapes that match the application. Pass application TVPs and lists as typed parameters instead of filling inline table variables in the measured batch; check capabilities and tool schemas for supported kinds and limits.

## Read evidence

Start with compact output. Check execution status, errors, omitted cases and clipped cells. Retrieve the pages or artifact sections needed for the question. Plan pages fit the response byte budget, so node counts can vary; follow each continuation to cover the saved plan. Each case supporting a conclusion needs reviewed evidence or an explicit gap.

Report execution status, result equivalence and performance verdict separately. A `pass` means the configured regression condition was not met; it does not mean the candidate improved. Observed equivalence follows the selected ordering, duplicate and nullability rules; it does not establish equivalence in the application's domain. Validate domain meaning with two-direction EXCEPT or duplicate-aware grouped counts when needed. Report inconclusive verdicts as inconclusive. A query's elapsed duration is not benchmark evidence. Where plan fields are present, `estimatedRows` is the optimizer estimate, `actualRows` is observed runtime rows and `executions` is the operator execution count; consider them together when evaluating estimate accuracy and repeated work.

## Optimization

Before changing SQL, measure the baseline on representative cases: common and rare values, ordering ties, boundary dates and empty results. Keep dependent work sequential, benchmarks free of competing work and shared caches intact.

Compare repeated measurements and variability on matching targets and conditions. Inspect plan details to explain measured results. On a SQL Server missing-index hint, follow `overlap.verdict` from the artifact `plan` section:

- `covered`: do not propose a new index; look at why the plan did not use the existing one.
- `include-gap`: extend the named index's INCLUDE.
- `partial-key`: compare the hint with the named index before proposing a new one.
- `new-shape`: treat a new index as a hypothesis and prove it with `compare` after approved DDL.
- When `overlap` is absent: read `evidenceGaps`, then fall back to a scoped catalog `query`.

Creating or altering an index is a persistent mutation and needs approval. Label every other unmeasured proposal as a hypothesis.

## Finish

Answer the user's question with the target, covered cases, verdict and relevant evidence. Account for every requested case as reviewed or unresolved, naming missing data and limits on the conclusion.

## Boundaries

Stop and report tool unavailability, authentication/access failure, target mismatch, `target_changed`, `target_policy_denied`, invalid operator files or SQL safety rejection. On `busy` for a read or benchmark, wait for running work and retry. Read error details; retry only a clear SQL/argument error corrected within the same read-only scope. Ambiguous rejections, timeouts and cancellations require a report before further execution. Keep rejected work stopped rather than switching transports or creating persistent helpers.

For persistent writes, use `mutation` in the CLI or `sqlharness_mutation` in MCP. The dashboard broker's policy decides whether to reject, request operator approval, or run eligible DML. When approval is required, a form-capable MCP client prompts the operator; otherwise use the dashboard prompt. Only the operator supplies the decision. If the mutation result is anything other than `success`, stop and report its status; do not retry it or switch transports. Session-local preparation needs no persistent-write approval.

Keep secrets in configured environment variables. Obtain user review before publishing results or artifacts. Leave the operator's dashboard and API alone.
