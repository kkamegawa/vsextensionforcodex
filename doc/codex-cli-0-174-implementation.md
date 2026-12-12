# Codex CLI 0.174.0 implementation handoff

Date: 2026-12-06
Branch: `codex/357-cli-0174-support`
Tracking: parent Issue #357 and work items #358–#363.

## Version policy

- Target and recommended stable CLI: 0.174.0.
- Formal minimum: 0.171.0 for local and remote app-servers.
- Stable 0.170.x remains admitted through compatibility mode unless a required operation is proven incompatible. Stable 0.170.0 is represented in contract metadata and compatibility tests.
- Regression contract coverage includes 0.171.0, 0.172.0 and 0.173.0. Reject 0.169.x and earlier, and any prerelease below stable 0.171.0 (including 0.170.x and 0.171.0 prereleases) before `initialized`. Stable 0.170.x remains the sole below-minimum compatibility exception.

## Implemented scope

- Updated CLI version contracts, distribution pins, CI and installer metadata, stable and experimental schema surfaces, and setup guidance for 0.174.0.
- Added scoped spend-limit errors, retry-aware error presentation, provider-scoped usage and effective permission summaries.
- Added internal conversation and nested-agent navigation, editor navigation for cited line ranges, and argument completion for supported slash commands. Composer changes preserve multiline content and do not submit a turn.
- Added reasoning-summary selection and MCP startup duration presentation.
- Added configured-provider handling for Bedrock and Enterprise, managed startup OAuth for local configuration-server sign-in, server-native remote path handling, and lazy optional stdio MCP behavior.
- Added Fake and regression coverage for the consumed protocol variants and state transitions.

## Verification

- Release solution build: 0 warnings, 0 errors.
- Release Core suite: 900 passed, 7 skipped, 0 failed (907 total).
- Release UI suite: 820 passed, 3 skipped, 0 failed (823 total).
- Focused stale slash-completion and traversal-path regressions: 2/2 passed.
- Contract manifest validation passed with minimum 0.171.0 and target 0.174.0.
- Used-method surface checks passed for stable and experimental schemas at 0.170.0 through 0.174.0.
- Schema comparisons from 0.171.0, 0.172.0 and 0.173.0 to 0.174.0 passed for both stable and experimental surfaces.

## Remaining acceptance gaps

- Bedrock behavior is unverified because no Bedrock environment is available; its implementation is complete and runtime evaluation is waived by the approved plan.
- Enterprise runtime behavior is unverified; implementation is complete and live Enterprise evaluation is waived by the approved plan.
- Visual Studio Experimental Instance acceptance remains outstanding: Light/Dark screenshots for error/retry, permissions/status/provider usage, reasoning settings, thread/citation navigation and slash completion; keyboard focus; no accidental submission; draft preservation; and read-only archived navigation.
- Protocol and platform acceptance remains outstanding: a standalone 0.171.0 minimum-version smoke check; stable 0.170.0 connection compatibility; real Windows-to-Linux resume and contained file actions; repeated read-only resume and history catch-up; first-use optional MCP startup and failure behavior; multiline paste through the UI; and packaged CLI tarball extraction/smoke run. Keep Issue #363 open until these are recorded or explicitly waived. Bedrock and Enterprise live evaluations are already waived and must remain labeled unverified.
- The changes are uncommitted in the local shared worktree `worktrees/codex-0174-support` on the branch above; no commit or PR is published. A later session should resume that worktree rather than fetch the local-only branch. A candidate revision SHA does not exist until a commit is created.

## Next handoff

Continue in the existing shared worktree and use Issue #363 to record remaining IDE, minimum-version, package and cross-platform evidence. Record a candidate revision only after a commit exists. Do not mark Bedrock or Enterprise runtime evaluations as passed; their approved status is implementation complete and environment evaluation waived.
