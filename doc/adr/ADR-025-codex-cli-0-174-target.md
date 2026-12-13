# ADR-025: Codex CLI minimum 0.171.0 and target 0.174.0

[日本語](ADR-025-codex-cli-0-174-target_ja.md)

- Date: 2026-12-06
- Status: Accepted
- Tracking: [#357](https://github.com/kkamegawa/vsextensionforcodex/issues/357), [#358](https://github.com/kkamegawa/vsextensionforcodex/issues/358), [#363](https://github.com/kkamegawa/vsextensionforcodex/issues/363)
- Supersedes: [ADR-024](ADR-024-codex-cli-0-169-minimum.md) for current version policy

## Decision

| Role | CLI version |
| --- | --- |
| Supported minimum for local and remote app-servers | 0.171.0 |
| Compatibility exception | Stable 0.170.x, subject to required-operation compatibility |
| Pinned regression contracts | 0.171.0, 0.172.0 and 0.173.0 |
| Target, recommendation and default distribution | 0.174.0 |

The version gate runs after `initialize` and before `initialized`. Reject versions below 0.171.0 except stable 0.170.x. Accept a stable 0.170.x peer when every required operation used by the extension is compatible; add a version-specific rejection only when a required operation is demonstrably incompatible. Do not reject 0.170 solely because it is below the formal minimum. Reject all prereleases below stable 0.171.0, including 0.171.0 prereleases. Reject 0.169.x and earlier. Semantic Versioning precedence applies: build metadata does not change the boundary, and prerelease ordering does.

The extension recommends and distributes the official 0.174.0 complete package. It retains the newer-peer notice for versions above 0.174.0. Feature availability is determined from the connected peer's version, negotiated capability and returned configuration; the target version alone does not authorize an operation.

## Compatibility and verification

Pin 0.171.0 as the formal minimum and smoke-test it independently. Pin 0.170.0 as the stable compatibility fixture. Pin 0.171.0, 0.172.0 and 0.173.0 for stable and experimental regression comparisons against 0.174.0. Generate contracts from official Windows x64 assets and verify executable and complete-package hashes. Keep version-specific schema caches and method-surface checks in CI.

The compatibility suite accepts stable 0.170.0 and 0.170.0 with build metadata, and rejects prereleases below stable 0.171.0, including 0.171.0 prereleases. It rejects 0.169.x and older before `initialized`, accepts 0.171.0 including build metadata, and exercises the newer-peer notice. The current official package remains the installation source.

## Consequences

Users on 0.169.x and earlier must update the CLI before connecting. Stable 0.170.x remains usable in compatibility mode while the extension gates unsupported capabilities. The manifest owns target and compatibility release pins, both schema surfaces, and regression versions. Enterprise-only and Bedrock behavior can be accepted on implementation evidence when their real environments are unavailable; runtime behavior must remain explicitly marked unverified.

[Codex CLI 0.174.0](https://github.com/openai/codex/releases/tag/rust-v0.174.0)
