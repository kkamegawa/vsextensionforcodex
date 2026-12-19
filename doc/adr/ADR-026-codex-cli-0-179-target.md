# ADR-026: Codex CLI 0.179.0 contract and compatibility

[日本語](ADR-026-codex-cli-0-179-target_ja.md)

- Date: 2026-12-19
- Status: Accepted
- Tracking: [#399](https://github.com/kkamegawa/vsextensionforcodex/issues/399), [#400](https://github.com/kkamegawa/vsextensionforcodex/issues/400)

## Decision

Keep the formal minimum at 0.171.0 and the stable 0.170.x compatibility exception. Set the contract and CI maximum to 0.179.0. Keep the recommendation at 0.177.3 until required verification passes. Enable features using the connected peer's capabilities and responses.

Individual command approvals cannot reuse session grants. Keep stdin grants separate and use unique interaction IDs across connection generations. Scope MCP authentication and managed notices to their owner.

## Consequences

CI does not systematically evaluate intermediate versions. The prior 0.177.3 recommendation has a limited Windows x64 Astra smoke check. Full live approval, permission and connection evidence remains necessary for 0.179.0. Warn when offering grants to older peers because retry reapproval cannot be guaranteed. The [design](../app-server-0-179-design.md) defines behavior and verification.
