# Issue #381 — MCP authentication diagnostics and config-derived environment

**Approval:** The user approved config-derived MCP environment references and an evaluation-only environment override on 2026-12-07. The architecture is recorded in [ADR-025](adr/ADR-025-mcp-environment-references.md).

## Plan

1. Keep MCP diagnostics metadata-only and filterable to MCP events. Record only fixed status categories and numeric HTTP status where available; exclude payloads, server identity, URLs, headers, environment-variable names and values, and raw errors.
2. Before local App Server startup, discover MCP table-name candidates from Codex home and project config files. Use `codex mcp get --json` with the App Server's executable, working directory, and Codex home to resolve effective trusted configuration without initializing or probing MCP endpoints.
3. Forward only existing values referenced by enabled MCP entries (`bearer_token_env_var`, `env_http_headers`, local `env_vars`, and HTTP header-helper references), alongside the existing system environment allowlist. Keep the bounded name checks and runtime-injection exclusions.
4. Retain `CODEX_VS_MCP_ENV_ALLOWLIST` only as an evaluation override that replaces config-derived references when present, including an empty override.
5. Update the English and Japanese diagnostic guidance and retain the English-only issue form with required environment versions, the diagnostic-manual link, and an optional recommendation to attach metadata-only logs as an artifact.
6. Include the Windows system config in candidate discovery, resolve relative CODEX_HOME against the App Server working directory, and enumerate top-level inline MCP server tables in addition to table headers and dotted assignments.
7. Apply one caller-visible six-second deadline to filesystem discovery and CLI queries. Isolate potentially blocking synchronous filesystem work so it cannot hold local App Server startup past the deadline. Treat process-tree termination failures as incomplete queries while preserving caller cancellation and successful references.
8. Register exact forwarded MCP values with the secret redactor before process launch and retain leases until the process exits and stderr is drained. Apply the same fixed MCP notification classifier to JSONL and WebSocket transports. If an older CLI redacts a header-helper command without exposing its environment-variable references, mark resolution incomplete and leave unknown values to the evaluation override.

## Acceptance and verification

- The App Server receives only system variables and present values named by effective Codex MCP config or the explicit evaluation override.
- Config discovery and query output, raw errors, MCP identity, and secret values are never written to diagnostics.
- MCP-only event filtering and the optional ZIP attachment guidance remain documented.
- Redacted header-helper dependencies and filesystem or query timeouts produce an incomplete snapshot while preserving references resolved successfully.
- Opaque forwarded MCP values are redacted from stderr, and both transports record the same fixed MCP notification stages.
- Build the Release solution with zero warnings and errors. Run targeted Release Core tests for the changed paths.
