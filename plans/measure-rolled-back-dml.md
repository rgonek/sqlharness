# Rolled-back DML benchmarks

Status: Implemented and verified on `measure-rolled-back-dml`.

## Contract

- Add an explicit SQL Server 2016+ opt-in (`--rollback-dml` / `rollbackDml`) to `measure` and `compare`. PostgreSQL rejects it before connecting. Ordinary benchmark and mutation behavior is unchanged.
- Preserve the existing SQL safety checks. Admit INSERT, UPDATE and DELETE with transactional effects under the benchmark policy. Reject caller transaction control, session SET options that can defeat the lock bounds, and persistent DDL. In this version accept one fixed scalar parameter case, without separate setup or result-set comparison. Session-local objects created inside the measured batch remain subject to the existing classifier. Reject MERGE and rowset-producing SELECT or OUTPUT.
- Require exact database confirmation and existing operator approval at the strictest tier, including under automatic DML policy. Show the execution mode, exact SQL and parameters, measured repetition count, variants and warmups to the approver. Reuse the dashboard channel. The broker grants permission for the reviewed benchmark; its existing direct mutation execution path never receives benchmark SQL. The requesting benchmark module runs with the profile writer only after the broker grants permission.
- Start a fresh harness-owned transaction before every warmup and measured execution. Confirm rollback with independent bounded cleanup after success, error, timeout and cancellation. Discard the connection and return failure when rollback cannot be confirmed. Restore the original session options before reuse. Guard the measured SQL with engine-owned INSERT EXEC. Local SQL Server demonstrated that SqlTransaction and an unpromoted ambient transaction alone allow a trigger to commit; the guard rejects a trigger's attempt to commit the outer transaction or roll it back and continue writing. Actual plans are emitted with statistics enabled inside the guarded batch. SQL Server disallows nested INSERT EXEC, so a trigger that uses it fails the benchmark.
- Reuse the actual-plan and STATISTICS collectors for per-statement logical and physical reads, CPU and elapsed. Expose observed plan reads in the statements artifact, with base and LOB counts combined when present. The LocalDB test plan includes the trigger's statements but does not identify the trigger by name. Omit trigger names because concurrent executions make a server-wide trigger counter unsuitable for attribution. Do not generate a reproduction script for this mode, where replaying the bare SQL could persist the writes.

## Operational risks

- Use a two-second lock acquisition timeout and low deadlock priority. The timeout applies to each lock acquisition. An execution can still block other sessions while it holds locks, including during rollback. Escalation can lock a whole table. Warmups and repetitions multiply exposure.
- Rollback can take as long as forward work, and large writes can grow the transaction log and tempdb. Measure elapsed as SQL Server reports it, including lock waits. Report a lock timeout as an execution failure. Do not estimate lock wait separately from elapsed.
- Triggers and called code can have effects beyond the transaction. Rolled-back inserts still consume identity and sequence values. External effects and concurrent database changes can affect subsequent repetitions. Explain these limits in tool descriptions.

## Verification

- Windows `just verify` passed on the final product tree with .NET SDK 10.0.303 and system Node 26.12.1. Build and scoped C# format checks passed. Core passed 4,946 with 11 skipped. MCP passed 563 with 4 skipped. Dashboard passed 528. The first run identified two MCP description compatibility failures and newline formatting in new files. The final run verified the corrections. A separate dashboard check with the pinned Node 24.18.0 also passed all 528 tests, type checking and lint.
- All 13 SQL Server integration tests passed on a disposable LocalDB instance, including main and trigger data checks across both benchmark tools, mid-batch failure, timeout, cancellation, and triggers attempting to end the transaction.
- Offline tests cover default rejection, opt-in, nested SQL safety, exact database confirmation, CLI and MCP mapping, and dashboard approval and denial under automatic DML policy.
- Live Azure SQL and Linux were outside the verification environment.
