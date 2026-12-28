# ADR-027 — Codex CLI 0.180.0 capabilities and rollout

[日本語](ADR-027-codex-cli-0-180-target_ja.md)

- Accepted 2026-12-27 by the implementation request for #427 and #428
- Owner `kkamegawa`
- [Integration design](../app-server-0-180-design.md) · [Previous contract](ADR-026-codex-cli-0-179-target.md)

## Context

Version 0.180.0 adds optional metadata to replies and history. It can select an automatic reviewer on eligible threads. The extension talks to a local or remote app-server, so the installed CLI version alone cannot establish the behavior of the connected peer. The 0.179.0 baseline already supports scoped approval choices, managed notices and progress notifications.

## Decision

Keep the minimum at 0.171.0 and the existing stable 0.170.x compatibility exception. Set the contract, schema cache target and upper CI endpoint to 0.180.0. Retain the 0.177.3 recommendation until the integrated automated and live checks in #437 pass. The minimum protects supported installations, the target determines which payloads and binaries CI verifies, and the recommendation depends on observed behavior in Visual Studio.

Gate the gateway operations and reduced configuration reads on the connected peer. Accept valid progress notifications from earlier peers. Treat optional display metadata as untrusted data. It cannot authorize file access, establish an approval grant or trigger a scheduled run. Keep existing explicit choices and let the server determine the effective reviewer for Custom.

## Alternatives and consequences

| Option | Benefit | Cost |
|---|---|---|
| Require 0.180.0 | Fewer request variants | Excludes working older installations without a demonstrated need |
| Keep the 0.179.0 contract | Avoids new schema pins | Leaves new request shapes and fallback behavior unverified |
| Verify both endpoints and gate optional operations | Preserves the minimum and exercises new contracts | Requires fallback tests and separate live acceptance |

CI covers the two endpoints. Intermediate releases do not have systematic coverage. Revisit the minimum if a required operation loses its safe fallback. Reassess remote citations if stable APIs expose a trusted executor identity. Keep any unverified live cases visible in #437 and its linked acceptance records.

## Evidence

Checked on 2026-12-27 against `openai/codex` tag `rust-v0.180.0`. The release notes and upstream change #68884 describe automatic review eligibility. The app-server protocol types and README define the progress and announcement contracts. The [integration design](../app-server-0-180-design.md#protocol-references) identifies the exact upstream source files. The starting revision is `d551cd4`.
