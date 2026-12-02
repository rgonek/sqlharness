# Mutation approval through MCP elicitation

## Operator experience

For a mutation that requires operator approval, SQLHarness automatically uses form elicitation when the connected MCP client advertises it. The CLI and MCP clients without form support use the dashboard. The existing mutation policy controls whether approval is required. Dry runs, policy denials and policy-authorized immediate execution follow their existing paths.

The prompt identifies the profile, resolved database, risk tier, SQL and bound parameters for the exact pending request. It offers approve and deny. The MCP client is trusted to present the prompt and return the operator's decision. Dashboard history identifies the approval channel.

## Approval ownership

The dashboard broker owns the pending request, deadline, policy recheck, audit trail and execution. It assigns one approval channel per request. A decision is bound to that pending request and can be consumed once. The MCP adapter relays the decision through the broker's local authenticated channel. Public mutation arguments cannot carry approvals. The operator contract and served documentation will describe both approval channels.

For `2026-07-28`, the MCP adapter returns `input_required` with an opaque continuation bound to the originating connection and exact broker request. On continuation it checks the binding and consumes the response against that request. Duplicate, expired, altered or foreign continuations cannot start another mutation. Older supported revisions use `elicitation/create` on the originating call. A protocol decline without a form decision transfers the pending request to the dashboard for operator review. The handoff preserves the request and its deadline and revokes MCP decision authority. An explicit Deny in the form, cancellation, expiry and transport failure end pending approval. A disconnect after execution begins follows the existing unknown-outcome rules.

## Approaches

- **Broker-owned approval with two channels.** Reuses the existing policy, pending state and single execution path. The MCP adapter handles client interaction. This is the selected approach.
- **MCP approval before submission to the broker.** The adapter would need a separate way to bind and expire the decision and the broker would still need to validate it against the submitted mutation. The operator prompt would occur before the broker admitted the request.

## Acceptance

- Exercise legacy MCP, current MCP, CLI and MCP without elicitation against a synthetic target. Check channel selection and confirm that approving once produces one execution and one terminal audit outcome.
- Exercise decline, dismissal, expiry, disconnect, concurrent or repeated responses, altered input, and policy change while approval is pending. Verify the resulting broker state and execution count.
- Verify that dry runs stay offline and existing policy rules still govern every risk tier. Verify the actual prompt and decision flow on a supported real client using a synthetic target.
