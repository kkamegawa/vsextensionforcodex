# Codex CLI 0.180.0 app-server integration

[日本語](app-server-0-180-design_ja.md)

Design for #427 and #428 · 2026-12-27 · Owner `kkamegawa`

The [compatibility decision](adr/ADR-027-codex-cli-0-180-target.md) builds on [0.179.0](app-server-0-179-design.md) and [thread approval selection](thread-approval-selection-design.md). The following requirements describe the target behavior. Acceptance evidence belongs to #437.

## Background and scope

Visual Studio communicates with a local or remote app-server through the Worker. The seven changes below build on the 0.179.0 work in #399 and per-thread approval in #419. The CLI owns task polling, policy decisions and file storage. Visual Studio owns presentation, safe navigation and user choices. Forced login methods, terminal-only options and new scheduling controls are out of scope.

## Components and data flow

### Contract and rollout

Keep the minimum at `0.171.0`, the existing stable `0.170.x` compatibility policy and the current recommendation of `0.177.3`. Set `app-server-contract.json`, release validation, schema caches and the upper CI endpoint to `0.180.0`. Pin the official Windows x64 and Arm64 packages and executables by SHA-256. Generate both stable and experimental schemas at the two endpoints. Classify each consumed difference without enabling experimental APIs. Intermediate versions have no systematic CI coverage.

Use the connected app-server version, including for remote sessions. Omit new requests and optional arguments on older or unknown servers. Treat missing response fields as unavailable. Fall back on an explicit unsupported-method or unsupported-parameter error only for safe reads. Never replay a write or a turn automatically. Keep dynamic text inert through `SafeMarkdownService`, redact diagnostics with `ISecretRedactor` and retain `IApprovalPolicyEngine` for destructive operations.

### 1. Approval reviewer

Keep the global default and explicit per-thread choices. Chat remains read-only with user review. Ask sends `user`, Auto sends `auto_review` and Full access still requires confirmation. Custom omits the override tuple on a clean thread. If previous overrides may persist, follow the confirmed new-thread flow in #422. Omitting a field cannot reset prior overrides.

On eligible `workspace-write` sessions, the server may select automatic review when the reviewer is unset. Leave provider, Guardian and managed-policy checks to the server. The picker shows the requested mode. The existing effective-permissions view shows the confirmed `approvalsReviewer` from the matching thread or an unknown state. Reject stale updates after a switch, reconnect or account change. Never convert a reported default into a saved choice or reuse a grant for a separate approval callback.

Read the confirmed reviewer from `thread/start` or `thread/resume`. As soon as an approval override is dispatched, invalidate the prior value, even if delivery is uncertain. Show “Unconfirmed” until newer evidence for the same owner, connection, thread and policy revision arrives. Accept `thread/settings/updated` only if already negotiated and demonstrably current. Do not enable that experimental notification or infer success from `turn/start`. Test a fresh Custom thread separately from switching a previously overridden Ask thread to Custom.

### 2. Long-running MCP calls

Process `item/mcpToolCall/progress` identically on all supported versions, including older peers that already emit it. The CLI polls the task. Route by the tuple of state partition, owner generation, connection generation, thread, turn and item. Require nonblank `threadId`, `turnId` and `itemId` of at most 256 UTF-8 bytes each and a nonblank `message` of at most 4,096 UTF-8 bytes. Drop invalid events. Update only the matching MCP card, without a second entry in the notices panel.

For a known active turn, buffer only the latest early message per unseen item, up to 50 pending keys across the connection. Evict the least recently updated key on overflow. On `item/started`, consume it once for an MCP call or discard it for other types. Drop unmatched entries on turn end. Ignore duplicate text, unknown turns and late updates to completed items. Clear progress on `item/completed`, interruption, `turn/completed`, disconnect or owner change. Preserve results and isolate inactive threads. Waiting text never creates a button. Only an elicitation request can ask for input.

### 3. File citations

In 0.180.0, `message_file_environment` captures a remote executor. The app-server connection itself may be local or remote. Preserve `agentMessage.fileEnvironment` on start, completion and history replay. Keep streaming links inert until completion or a complete history item. If metadata is absent, use the existing source-thread resolver. With metadata, resolve relative paths against the recorded `cwd`, or a single unambiguous recorded root if `cwd` is absent. Reject malformed or conflicting snapshots, root escapes and ambiguous bases. Never use the newly selected directory as a fallback.

Stable APIs expose no authoritative current executor ID. Compare `environmentId` exactly only where independent, trusted identity is already available. A known mismatch disables navigation. Never infer identity from an MCP registration or enable experimental APIs. Without a reference ID, require an unambiguous existing mapping from the source server root to the current trusted workspace. A remote executor path cannot use local identity mapping. Equal paths in different executors can still be indistinguishable. The action opens the mapped local file, with no claim of verified executor identity.

At click time revalidate the owner, profile, `RemotePathMapper`, file type, line and physical path under `LocalPathBoundary`. Neither `cwd` nor `workspaceRoots` grants access. A prior directory inside the trusted mapping may open at the cited line. Outside it, or after a junction escape, profile change or mapping failure, leave the citation as text.

### 4. Gateway announcements

Retain #404 and its local hashes for `configRequirements/read`. Read `account/workspaceMessages/read` asynchronously on owner changes and at most once a minute during periodic refresh while visible. Require `featureEnabled`, a non-null gateway and a nonblank `scopeId`. Accept only unarchived (`archivedAt` null) `announcement` entries. Ignore `headline` and unknown types. Expect zero or one active announcement before filtering `dismissedMessageId`. Treat multiple active entries or a blank ID or body as an invalid read. Never pick one by list order. Keep the existing text-only panel and stale-data policy, isolated by source and owner.

On Dismiss, validate owner, scope and publication again. Send the displayed `scopeId` and `messageId` to `account/organizationMessages/dismiss`. Success commits the local dismissal in the server’s `CODEX_HOME`. Hide immediately and suppress that exact publication even if a subsequent read fails or an older response arrives. Refresh opportunistically. A failed write leaves a retry action without automatic replay. Another client sharing the home and scope observes dismissal on refresh. A new publication ID appears again. Never log notice text or edit server files directly.

### 5. Delegated and scheduled prompts

Use one display projection for the transcript, turn summaries, thread previews, search indexing and snippets. Honor explicit `functionCallOutput.kind`. Only when it is missing or null, recognize legacy automation from `agent/automation_run` or `codex_app/automation_update` and legacy delegation from `codex_app` or `codex_tui` with `create_thread` or `send_message_to_thread`. Keep `toolResult` and unknown kinds on their ordinary paths. Never treat labels as authorization.

- **Cron** — Require four consecutive lines beginning with `Automation: `, `Automation ID: `, `Automation memory: ` and `Last run: ` in that order, followed by a blank line. Preserve the remaining instructions. Reject a second memory and last-run header pair in the body.
- **Heartbeat** — Require a complete `<heartbeat>` wrapper with optional `<automation_id>`, required `<current_time_iso>` and final `<instructions>` in order. Extract only the instruction text, removing wrapper-only lines while preserving indentation. Do not evaluate markup or external entities.
- **Delegation** — For a recognized `<codex_delegation>` wrapper with a source thread ID, extract `<input>` and decode the three upstream escapes once. Keep plain delegated text literal. If the content starts with a delegation envelope but lacks its source thread ID, input or closing tag, display the source label alone and exclude the raw envelope from previews, summaries, export and local search.

For empty, malformed, unfamiliar or non-text scheduled content, show only the localized source label in the transcript. Omit the body from every surface, including search. Never substitute raw history or summary output. Use a safe preview once, suppress duplicates by thread, turn and item, and keep `isSteer` inside the active turn without starting its summary. Pin positive and negative fixtures to the tagged upstream decoder and its tests.

### 6. Generated images

The CLI controls `tools.image_generation.storage`. The default is `codex_home`. For `workspace`, the default executor writes under `generated_images` in its working directory, which may differ from the thread directory. Apply the following rules to the reported `savedPath` without guessing a location.

| Connection | Storage | Permitted path | Preview | Open / Reveal |
|---|---|---|---|---|
| Local | `workspace` | Inside the current trusted workspace | Valid image | Valid file |
| Local | `codex_home` | Only if already inside that workspace | Valid image | Valid file |
| Remote | `workspace` | Server root mapped into the trusted local root | Valid local image | Valid local file |
| Remote | `codex_home` | Only within the same explicit mapping | Valid local image | Valid local file |

The local rows assume a local save. When a remote origin is known, require an explicit mapping even through a local app-server. The stable image item carries no executor identity. An unrelated assistant message cannot establish it. Without independent evidence, identical paths on different machines can remain indistinguishable.

Recheck the owner, mapping, physical boundary, existence and type before every action. A rejected path or denied save gives no file actions. A `fileId` alone is display-only. Without a usable file, allow Preview alone for a valid inline result. For both saved and inline previews, check the PNG or JPEG MIME and signature, a 10 MiB byte limit (after Base64 decoding for inline content), a 4,096 pixel limit per side and a 16,000,000 pixel limit in total before rendering. Bound file reads and check dimensions before full image decoding. A preview size limit does not disable Open or Reveal for an otherwise validated image file. Otherwise show the unavailable state. Retain the isolated temporary preview cache. Do not retry a save, grant access to the home directory or create a persistent fallback copy.

### 7. Configuration reads

For supporting servers, use `config/read` with `excludeOrigins` only where reasoning summary and Windows sandbox diagnostics consume effective values. Keep layered preset reads unchanged. With the same inputs, require identical effective values and preset order with no additional requests on the normal path. Record response bytes as evidence without a size threshold. On explicit rejection allow one safe retry without the parameter, cache that decision for the connection and measure this exceptional request separately. Never log raw configuration.

## Ownership and failure handling

The Worker validates protocol payloads before sending typed events to the extension. Associate each operation with its state partition, owner and connection generation. Check them at receipt and again before applying an asynchronous result. Changes of account or target invalidate outstanding UI actions. A failed optional read must leave the composer and approval prompts usable.

Two cases illustrate the trust boundary. A reply with a remote working directory but no independent executor ID can open only an existing file under one trusted mapping. With no mapping, a same-named local file stays inaccessible. A scheduled run with a missing blank separator or a second memory header pair produces a label only. Its memory path cannot reach previews, summaries, snippets or the search index.

## Verification and recommendation

**Automated.** Verify official hashes, schema generation, four Windows sandbox startup configurations, a warning-free Release build and the Core and UI suites. Use the fake server for identity changes, interrupted calls, incomplete history, stale dismissals, denied paths and protocol fallback. Check links and version claims in both languages.

**Manual.** In a Visual Studio 2026 Experimental Instance, test local and remote connections, reconnects and thread changes. Check reviewer selection, concurrent MCP cards, exact file lines, shared and separate homes, history labels, saved and unsaved images and configuration parity. Capture sanitized Light, Dark and narrow-width screenshots for UI changes. Check keyboard access, focus and wrapping.

**Prerequisites.** Prepare local and mapped remote sessions, a task-capable MCP server, an enrolled gateway with a second client and separate homes, delegated threads, Desktop cron and heartbeat samples, and writable and denied image destinations. Record the revision, CLI, VSIX, architecture, connection and result for each case.

**Completion and release.** Distinguish passed, failed, simulated and unavailable checks. Only a missing external prerequisite qualifies for deferral. Keep the original check unchecked. Record the blocker, owner, reproduction steps and expected result in #437 and link it from the feature. After all available checks pass and the layer merges, a documented handoff satisfies that layer’s tracking obligation. To complete #437 and #427 with outstanding cases, first transfer them to an agreed open follow-up Issue and verify links in both directions. Without that transfer they remain open. A failed test cannot be deferred this way. Keep `0.177.3` recommended until all required automated and live checks pass, including deferred cases.

## Protocol references

Checked against `openai/codex` tag `rust-v0.180.0` on 2026-12-27. Paths are relative to `codex-rs`.

- `app-server/README.md` defines progress cleanup, delivered prompts and gateway read and dismissal semantics.
- `core/src/environment_selection.rs` identifies when a reply carries a remote file environment.
- `state/src/delivered_prompt.rs` and `state/src/delivered_prompt_tests.rs` define the prompt extraction fixtures.
- `app-server/src/request_processors/account_processor/organization_messages.rs` limits active announcements to one.
- `app-server-protocol/schema/typescript/v2/ConfigReadParams.ts` defines the optional origin suppression flag.
