# MCP Mutation Elicitation Implementation Plan

> **For agentic workers:** Use `superpowers:subagent-driven-development` or `superpowers:executing-plans` to implement this plan task by task.

**Goal:** Accept operator decisions through capable MCP clients and keep dashboard approval available for CLI and other clients.

**Architecture:** The dashboard broker owns admission, pending state, decisions, revalidation and execution. The authenticated local broker client relays MCP decisions. Each MCP connection owns its continuations.

**Tech stack:** .NET, C# MCP SDK 2.2, ASP.NET Core, xUnit.

**Spec:** [Mutation approval through MCP elicitation](../specs/2026-11-25-mcp-mutation-elicitation-design.md)

## Constraints

Choose the channel automatically when approval is required. Honor policy denials and existing immediate-execution paths. Keep dry runs offline. Never accept approvals as tool arguments. Preserve local stdio, existing target resolution, approval deadlines, result envelopes and unknown-outcome rules.

## Review focus

- A dashboard decision and an MCP decision compete for a single pending request. Only its assigned channel can decide.
- Replayed continuations and simultaneous accepts produce at most one execution.
- A continuation from another connection or one carrying changed arguments cannot decide the original request.
- Dismissal, timeout and disconnection before approval release the pending request without execution.
- Policy changes during approval are applied by the existing execution-time recheck.

## Task 1 — Broker decision channel

Files: `src/SqlHarness.Dashboard/Mutations/MutationBroker.cs`, `MutationEndpoints.cs`, `HttpMutationBrokerClient.cs`, and the existing broker tests and contracts.

- [x] Add broker tests that reserve an MCP request, reject a dashboard decision against it, race two MCP decisions, and observe one execution. Add timeout, denial and policy recheck cases with a fake executor.
- [x] Run the broker tests and confirm the new cases fail before implementation.
- [x] Add explicit dashboard and MCP channel values to broker pending state. Expose authenticated begin and decide operations for the MCP channel. Begin uses existing admission and returns either a terminal outcome or a handle with the broker-owned review payload and deadline. Decide validates the handle, channel and deadline under the same lock as the state transition. Reuse the existing executor and audit the channel. Preserve the existing submission API for dashboard callers.
- [x] Run the broker and endpoint tests. Verify dashboard submission and decisions retain their existing behavior.

## Task 2 — MCP tool interaction

Files: `src/SqlHarness.Mcp/Tools/McpToolCatalog.cs`, existing MCP host wiring, and `tests/SqlHarness.Mcp.Tests/`.

- [x] Add stdio cases for `2026-07-28` with `input_required`, the handshake revisions with `elicitation/create`, and clients without form capability. Exercise accept, deny, dismissal, changed arguments, foreign continuation, simultaneous replay and EOF using a synthetic broker. Assert dry run submits nothing, rejection never switches channel, and acceptance returns the existing terminal result envelope.
- [x] Run the focused MCP cases and confirm the new cases fail before implementation.
- [x] Call the existing broker submission path for clients without form support. For form-capable requests, present the admitted broker payload with approve and deny choices. For MRTR, validate the originating connection, request arguments and single-use opaque continuation before forwarding the decision. Keep the pending state bound to the original deadline and host lifetime. Ensure shutdown can cancel pending requests and preserve the journal reference and result across the continuation.
- [x] Run MCP and broker tests. Exercise the form end to end in a real client on a synthetic target and record client version, negotiated protocol, visible prompt, decision and execution count.

## Task 3 — Contracts and final verification

- [x] Update `AGENTS.md`, `docs/mcp.md`, `docs/mcp/tools.md`, `docs/mcp/runtime.md`, mutation tool descriptions and capabilities, and affected README and skill guidance. Explain the automatic channel rule, accepted decision source and terminal outcomes. Align audit presentation with the broker channel value.
- [x] Run `pwsh ./scripts/format-changed.ps1 -Mode branch -BaseRef main`, `git diff --check`, and Windows `just verify`. Record the revision and exit codes. Check the plan index when work lands.

## Verification

The feature branch passed the Terra high implementation and Sol low task and whole-branch review workflow. The final checked product revision was `8f4a8b26`.

- Windows `just verify` exited 0 in an isolated checkout. UI passed 574 tests, Core passed 4955 with 11 skipped, and MCP passed 550 with 4 skipped, including the Windows published single-file smoke. Vitest ran with two workers.
- Branch formatting against `6b690315` passed for all 19 changed C# files. `git diff --check` exited 0.
- Codex CLI 0.172.0 negotiated `2025-06-18` in the interactive synthetic check and displayed the exact approval request. Approval produced one simulated execution, no dashboard submissions, and a v3 success result. The newer protocol was exercised through stdio tests.

Integrated into main by fast-forward at `41a9c114`. Windows `just verify` exited 0 again in the main checkout.

## Follow-up: dashboard handoff

When an MCP client declines a form without supplying a decision, transfer the existing broker reservation to the dashboard. Preserve the request and deadline, revoke MCP decision authority, and wait for the dashboard outcome. Keep explicit Deny and protocol cancellation terminal. Cover both MCP wire paths and dashboard approval, denial, disconnect and expiry with synthetic tests.
