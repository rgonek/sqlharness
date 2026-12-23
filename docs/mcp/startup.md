# MCP startup

## Start

One process serves one local stdio client. It can expose any number of configured targets on SQL Server, Microsoft Fabric and PostgreSQL:

```powershell
sqlharness mcp serve --targets "uat/**" --targets "prod/logs" --input-root C:\work\sqlharness-inputs
```

- `--targets` is required and repeatable. Each value is an exact address or a glob over address segments: `*` matches one segment and `**` matches the rest. The first segment is the environment and must be literal, so a pattern cannot span environments. A pattern that matches no configured target stops startup with exit 2.
- `--input-root` is repeatable and takes an absolute directory that allows file inputs. By default no input roots are configured, which means no file inputs are admitted at all.
- `--max-result-bytes` sets the process response ceiling in bytes: default 262144, accepted range 4096..1048576. Each call defaults to a 65536-byte budget and may raise or lower that budget up to the process ceiling.
- `--max-operation-seconds` sets the process database time budget in seconds: default 900, accepted range 1..86400. A target policy or a single tool call may only lower it.
- `--max-query-timeout-seconds` sets the SQL command timeout ceiling for `query`, `measure`, and `compare`. It accepts 1..86400 seconds, defaults to 300, and is capped by `--max-operation-seconds` and by the target policy. For example, start with `--max-query-timeout-seconds 750 --max-operation-seconds 1800` to allow a 750-second baseline and give the entire comparison up to 30 minutes.
- Optional `journal.operationAnnotations: true` in `~/.sqlharness/config.json` enables agent labels, keep state, and operation references. It requires `journal.enabled: true`; the setting is read at startup, so restart the MCP server and reconnect the client after changing it. With the switch off (the default), the annotation tool, arguments, references, capability member, and annotation wording are omitted.
- `--unsafe-direct` is blocked for `mcp serve` and rejected with exit 2. Direct server/database targets are not available on this path.

Startup does not connect to a database or perform interactive login. The server sends short instructions at connect time: the exposed environments with their protection class, some of their targets, and the request to call `sqlharness_capabilities` before the first use.

## Client configuration

SQLHarness never installs or edits a client configuration automatically. To register the server, paste an entry manually into the MCP client configuration file. Neutral shape (field names vary by client):

```json
{
  "command": "sqlharness",
  "args": ["mcp", "serve", "--targets", "uat/**", "--targets", "prod/logs", "--input-root", "C:\\work\\sqlharness-inputs"],
  "env": {}
}
```

Version 1 entries used a profile argument with `--var`, or `--request-scope --allow-profile`. Those forms are removed. Convert the profile file once with `sqlharness targets migrate`, then replace the arguments with `--targets`. See [Targets](../../README.md#targets).

## Protect local agent configuration

`~/.sqlharness/dashboard.json` and `~/.sqlharness/dashboard-token` contain a live dashboard access token. Do not print, paste, or expose those files. Avoid broad reads such as `cat ~/.sqlharness/*.json`; name `targets.json` explicitly when you need to inspect targets. On Windows, the corresponding dashboard path is `%USERPROFILE%\.sqlharness\dashboard.json` (and `dashboard-token` beside it).

The sample hooks in [`scripts/hooks`](../../scripts/hooks) block common Claude Code and Codex shell reads of `dashboard.json` and `~/.sqlharness/*.json`, while allowing an explicit `targets.json` read. They are optional guardrails for shell commands, not a filesystem access boundary. Review and merge the relevant example into your existing client hook configuration; do not replace other settings. Claude Code hooks use the repo-local script path in `claude-settings.example.json`. For Codex, copy `protect_sqlharness_config.py` to `~/.codex/hooks/` and merge `codex-hooks.example.json` into `~/.codex/hooks.json`; review and trust the hook when Codex prompts.

Connection secrets stay in the process environment, and `targets.json` names only the environment variable. Tool arguments carry a target address and never a raw server or database, auth, engine, `unsafeDirect`, `allowMutation`, `confirmDatabase`, or password field. Unknown argument keys are rejected before execution.

## Scope lifetime

`query`, `mutation`, `measure`, `compare`, `watch`, `snapshot`, and `artifact` require one string argument, `target`: a complete address such as `uat/tenant/pl/acme`. There is no default target and no remembered selection. `plan` and `sqlharness_annotate` take no target, and `sqlharness_capabilities` accepts one optionally. Matrix and parameter-set values are execution parameters and cannot change the target.

What the process keeps from startup, and what it reads again:

| Frozen until restart | Read for every call |
| --- | --- |
| `--targets` allowlist, input roots, process limits, `compare.*`, `journal.*` | `targets.json` (connections, environments, targets, policy) and the `mutations`, `connection`, `execution` and `concurrency` settings in `config.json` |

- A new target becomes usable without a restart when the allowlist already covers its address.
- An unreadable or invalid `targets.json` refuses every target call with `targets_invalid`, and an invalid `config.json` refuses it with `config_invalid`. The server never falls back to an earlier version. Calls work again as soon as the operator repairs the file.
- An address keeps the server, database, platform, authentication and mutation writer of its first use in the process. If an edit changes one of them, calls to that address stop with `target_changed` until the client reconnects. Other targets are unaffected.
- A target outside the allowlist gets the same `unknown_target` answer as one that does not exist. Close matches are suggested from exposed targets of the same environment only.
- An operation that the target does not allow is refused with `target_policy_denied` before connecting.

For `sqlharness_compare`, `scope` is the textual optimization fragment and `subject` names the SQL being optimized. With the default `compare.requireContext: true`, both string fields appear in the compare schema and are required. Use stable short ASCII labels, and use exactly `whole` for a direct whole-query comparison. When the setting is false, the compare schema hides and rejects both fields. Other tools, except `sqlharness_measure`, accept neither.

```json
{
  "target": "uat/tenant/pl/acme",
  "subject": "orders-report",
  "scope": "whole",
  "baseline": { "sql": "SELECT ..." },
  "candidate": { "sql": "SELECT ..." }
}
```

The dashboard groups comparisons by `(sessionId, subject, scope)` and assigns SQL-content versions from hashes in first-seen order. `v0`, `v1`, and later labels are local to that group; they do not select a winner or establish a relationship between a fragment and the whole query. Numbering uses the full retained journal history before pagination. Journal retention can remove earlier observations and change version numbers; the dashboard presents retained history only.

`--targets` permits using the listed targets. It does not approve a write: mutation execution still follows the target's mutation policy and the dashboard's approval. A dry run stays offline and does not prove live identity, object existence, or database permissions. On a successful connection, the server name/address is reported as observed context; TLS certificate validation authenticates the endpoint (`trustServerCertificate: false` for SQL Server, `sslMode: verify-full` for PostgreSQL). Exit 4 means the connected database differs from the resolved database using exact ordinal comparison.

Each call has an artifact owner: `{ target, platform, server, database }`, where `target` is the canonical address. The owner holds no auth material and no secrets. Matching is exact, ordinal and fails closed; malformed or older metadata simply does not match and never throws. The owner is persisted in the artifact, so a new process that resolves the same address to the same platform, server and database matches again without any in-memory state.

## Versions

- MCP SDK: `ModelContextProtocol` 2.2.0 (`ModelContextProtocol.Core` 2.2.0), pinned in `Directory.Packages.props`.
- Offered protocol revisions: `2025-06-18`, `2025-11-25`, `2026-07-28`. The server negotiates: an `initialize` for `2025-06-18` or `2025-11-25` gets that revision; an `initialize` for an older revision gets `2025-11-25`; a `2026-07-28` client uses `server/discover` and per-request `_meta`.
- The server version travels in the `initialize` result's `serverInfo` (or `server/discover`); `sqlharness_capabilities` reports runtime configuration only.
- Real-client check before release: `pwsh ./scripts/mcp-client-acceptance.ps1 -Sqlharness <worktree build>` (manual; covers Claude Code, Codex, Copilot CLI, opencode and Grok Build, each skippable with `-Skip<Client>`; `-OpencodeModel` picks a free opencode model when the default hits a usage limit; the Grok run trusts its scratch folder in `~/.grok/trusted_folders.toml` for the duration and restores the file byte for byte).
