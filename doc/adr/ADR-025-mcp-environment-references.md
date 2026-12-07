# ADR-025: Resolve MCP environment references from Codex configuration

- Date: 2026-12-07
- Task: GitHub Issue #381, MCP authentication diagnostics
- Status: Accepted

## Context

The Worker starts Codex App Server with a curated child-process environment. That protects unrelated secrets, but it also omits custom environment variables referenced by MCP server configuration. HTTP MCP authentication can use `bearer_token_env_var` and `env_http_headers`; stdio MCP configuration can request local variables through `env_vars`.

The App Server reads those values from its own process environment. Reading its effective configuration after startup is too late to supply the values before MCP initialization. Bootstrapping a second App Server or using `codex mcp list` can initialize or probe MCP servers, so neither is suitable as a config-only preflight.

## Decision

- Before starting the local App Server, discover MCP server table names from the active Codex home `config.toml` and project `.codex/config.toml` files in the working-directory ancestry. Pass each candidate to the Codex CLI `mcp get --json` command with the same Codex executable, `CODEX_HOME`, and working directory so Codex remains responsible for effective configuration and project-trust resolution.
- Extract only environment-variable references from enabled server entries: `bearer_token_env_var`, the values of `env_http_headers`, local `env_vars` (including entries whose source is omitted), and HTTP header-helper environment references. Ignore literal `env` values and remote-only references.
- Forward only existing values for those references, in addition to the existing fixed system-variable allowlist. Retain the existing 32-variable limit and reject extension-control and selected runtime-injection names.
- Treat `CODEX_VS_MCP_ENV_ALLOWLIST` as an evaluation-only override. If it is set, including to an empty value, it replaces config-derived references. Normal use requires no environment-variable override.
- Keep the config query output, MCP names, environment-variable names and values, and query errors out of diagnostics. The MCP event log records fixed outcome stages only. Do not start an App Server or contact MCP endpoints to discover configuration.
- Bound config-file size, candidate count, query output, query concurrency, and query time. If the config resolver is incomplete, forward only references it resolved and report a fixed incomplete stage; always retain the fixed system-variable environment.

## Consequences

- MCP authentication follows Codex's own effective settings for the selected executable, Codex home, working directory, and trusted project configuration.
- Startup performs short, read-only `mcp get --json` queries for candidate entries. It does not use the command that computes MCP auth status or start configured MCP processes.
- If config discovery or a query fails, the event diagnostics can identify an incomplete config read without exposing names or error text. No unresolved custom environment values are forwarded.
- `CODEX_VS_MCP_ENV_ALLOWLIST` remains useful for controlled evaluation but no longer defines normal user configuration.
