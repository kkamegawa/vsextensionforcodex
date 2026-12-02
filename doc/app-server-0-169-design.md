# Codex App Server 0.169.0 Support Design

[日本語](app-server-0-169-design_ja.md)

Tracking: [Issue #268](https://github.com/kkamegawa/vsextensionforcodex/issues/268) and child Issues [#273](https://github.com/kkamegawa/vsextensionforcodex/issues/273), [#274](https://github.com/kkamegawa/vsextensionforcodex/issues/274), [#275](https://github.com/kkamegawa/vsextensionforcodex/issues/275), [#276](https://github.com/kkamegawa/vsextensionforcodex/issues/276). Implementation: [#269](https://github.com/kkamegawa/vsextensionforcodex/issues/269) (platform), [#270](https://github.com/kkamegawa/vsextensionforcodex/issues/270) (contract), [#271](https://github.com/kkamegawa/vsextensionforcodex/issues/271) (.NET 10 and C# 14), [#272](https://github.com/kkamegawa/vsextensionforcodex/issues/272) (features). Approved on 2026-11-16.

> Historical design for the original Phase 4 in #272, approved on 2026-11-16. The version policy and feature tiers below record the target at that time and do not define current CLI support. Current policy is in [ADR-024](adr/ADR-024-codex-cli-0-169-minimum.md) and [the 0.171 design](app-server-0-171-design.md). The feature requirements remain tracked by #272 and #302–#305.

## Purpose

Support Codex App Server 0.167.0 through 0.169.0 on the Visual Studio 2026 and .NET 10 platform, and add four groups of features from those releases: configured model provider behavior, approval UI improvements, thread management, and diagnostics and status display.

Decisions are recorded in [ADR-022](adr/ADR-022-visual-studio-2026-dotnet-10.md), [ADR-023](adr/ADR-023-codex-cli-0-167-minimum.md), and the ADR-011 amendment of 2026-11-16. Primary sources are the upstream releases `rust-v0.167.0` through `rust-v0.169.0` and the stable and experimental schemas generated from the pinned executables.

Every app-server method and field named in this document exists in the generated 0.169.0 schema. Names that the schema does not type, such as keys inside an untyped `_meta` object, configuration keys, and provider error codes, are named with the upstream change that defines them.

## 1. Version policy

| Role | Versions |
| --- | --- |
| Minimum (local and remote) | 0.167.0 |
| Target and recommended | 0.169.0 |
| Regression | 0.168.0, 0.167.2 |
| Unsupported | Anything below 0.167.0 |

Only the latest patch release of each minor series is pinned and verified. Every 0.167.x release may connect by policy. The stable and experimental schemas generated from 0.167.0, 0.167.1, and 0.167.2 are identical apart from the generator metadata, so the three releases expose the same protocol surface. Runtime behavior is verified only on 0.167.2; 0.167.0 and 0.167.1 are not pinned and their runtime behavior is unverified.

| Version | Release tag | `codex-x86_64-pc-windows-msvc.exe` SHA-256 | `codex-package-x86_64-pc-windows-msvc.tar.gz` SHA-256 |
| --- | --- | --- | --- |
| 0.167.2 | `rust-v0.167.2` | `6f65c42e3769209976cce097a400720b5d877e1d24ec8bb6272bf0f02d5e0fd7` | `20b0f94105f40b617bf209b1679b8674ab6d3d8f303e767ae43cf1860a8705da` |
| 0.168.0 | `rust-v0.168.0` | `ad8296f7d95eea56bc4bab33cef025eb000340a7252ddb83dd41041ebcc65d0b` | `f6757eb2a4daaad569b01b3ea519c9009d38d0bac5fc4082ff02517e00537797` |
| 0.169.0 | `rust-v0.169.0` | `ce1945eb440b5481ed1233ebaf32b7056ee7e4e452fa62ffe1cbfb26103cdee0` | `456db280d16f4393cd99a398f11b4a14a3ede68b6bd31610ce41fb10d6b65737` |

### Contract manifest

- `minimumVersion` is the lowest accepted version. `releases` lists only the pinned versions.
- `scripts/validate-contract-manifest.ps1` requires `minimumVersion` to be in the same minor series as the oldest pinned release and not above it. It no longer requires `minimumVersion` to be a regression version or a pinned release.
- `regressionVersions` is 0.167.2 and 0.168.0. `knownDifferences` records the file-level differences from each regression version to 0.169.0 for both surfaces, as produced by `scripts/compare-schemas.ps1`.
- `methodsByVersion` records the methods the extension uses with their introduction tier.

### Feature tiers

| Tier | Condition | Features |
| --- | --- | --- |
| `Unsupported` | Unknown, invalid, `0.0.0`, or below 0.167.0 | The connection is rejected after `initialize` and before `initialized` |
| `Baseline` | 0.167.0 or later | Every existing feature, thread management, section display, approval UI improvements, MCP diagnostics, terminal error messages |
| `Tier168` | 0.168.0 or later | Assistant token counts |
| `Tier169` | 0.169.0 or later | Configured model provider behavior, account security reminder, `inferenceHookDenied` |

`GetFeatureTier` compares with each tier's introduction version and never with the target version. A version newer than the target uses `Tier169`. The comparison uses Semantic Versioning precedence: build metadata is ignored and a prerelease sorts below its release, so `0.167.0-alpha.1` is `Unsupported`. An experimental feature requires both its tier and the negotiated `experimentalApi` capability. The experimental API stays disabled by default.

The gates for 0.163, 0.164, 0.165, and 0.166 are removed. Every feature they guarded is part of `Baseline`, and the fallbacks for older servers are removed with them.

### Worker runtime

The Worker is framework-dependent and targets `net10.0`. `WorkerBridge` starts `Worker/Codex.VisualStudio.Worker.dll` with the `dotnet.exe` that hosts the Extension's own .NET runtime, so the Worker always runs on the runtime that Visual Studio provides. The Worker keeps the default `RollForward` policy, `Minor`: it runs on the newest installed .NET 10 patch and never on a different major version. A future Visual Studio that provides only a newer major version requires a retargeted Extension and Worker together. When that host is unavailable, the packaged apphost uses the machine-wide .NET 10 runtime under the same policy.

## 2. Protocol surface from 0.166.0 to 0.169.0

### Methods

| Introduced | Kind | Method | Surface |
| --- | --- | --- | --- |
| 0.167 | Server notification | `thread/section/changed` | Stable |
| 0.167 | Client request | `thread/guardianReview` | Experimental |
| 0.168 | Client request | `modelProvider/list` | Stable |
| 0.168 | Client request | `modelProvider/config/write` | Stable |
| 0.169 | Client request | `account/securitySetup/read` | Stable |
| 0.169 | Client request | `thread/prepareApprovedPlan` | Experimental |

No method is removed. No server request or client notification is added or removed.

### Shape changes

| Introduced | Type | Change | Surface |
| --- | --- | --- | --- |
| 0.167 | `CommandExecutionApprovalKind` | Adds `humanCommand` | Stable |
| 0.167 | `InitializeCapabilities` | Adds `requiredHumanApproval` | Stable |
| 0.167 | `OtelRequirements` | Adds `log_sse_deltas` | Stable |
| 0.167 | `ThreadSampleParams` | Adds `interruptOnCancel` | Experimental |
| 0.168 | `ItemCompletedNotification` | Adds `contentTokenCount` | Stable |
| 0.168 | `ThreadListParams`, `ThreadSearchParams` | Add `currentAccountOnly` | Stable, experimental |
| 0.168 | `ThreadItemsListParams` | Adds `deferOutput` | Stable |
| 0.168 | `ThreadItemEntry` | Adds `outputDeferred` | Experimental |
| 0.168 | `McpResourceReadParams` | Adds `_meta` | Stable |
| 0.168 | `Config` | Adds `client_search_provider` | Stable |
| 0.169 | `CodexErrorInfo` | Adds `inferenceHookDenied` | Stable |
| 0.169 | `ModelListParams` | Adds `modelProvider` | Stable |
| 0.169 | `GetAccountResponse` | Adds `userId` | Stable |
| 0.169 | `account/gatewayOAuth/read`, `account/gatewayOAuth/login` | Params change from `null` to optional `GatewayOAuthReadParams` and `GatewayOAuthLoginParams` with `modelProvider` | Stable |
| 0.169 | `GatewayOAuthLoginResponse`, `GatewayOAuthReadResponse`, `GatewayOAuthChangedNotification` | Add `prompt`, `supportsDeviceAuth`, `loginId` | Stable |
| 0.169 | `ThreadItem` `agentMessage` | Adds `moderation` | Stable |
| 0.169 | `Thread` | Adds `attachedToThreadId` | Experimental |
| 0.169 | `ThreadListParams`, `ThreadSearchParams` | Add `includeAttachedThreads` | Experimental |
| 0.169 | `ThreadSettings`, `ThreadSettingsUpdateParams`, `TurnSettingsUpdateParams` | Add `environments` | Experimental |
| 0.169 | `QueuedSubmission`, `ThreadQueueAddParams`, `ThreadQueueUpdateParams` | Add `responsesapiClientMetadata` | Experimental |
| 0.169 | `ThreadSampleParams` | Adds `allowInProgressTurn` | Experimental |
| 0.169 | `UserInput` `audio`, `ContentItem` and `FunctionCallOutputContentItem` `input_audio` | URL field changes | Stable |

The responses of `thread/start`, `thread/resume`, and `thread/fork` have the same shape on 0.166.0 and 0.169.0.

### Schema-to-parser mapping

The Worker reads payloads as JSON elements, so each changed shape that the Worker sends or reads has an explicit parser decision. Tests cover each row against the Fake app-server or a real CLI.

| Wire item | Worker code | Decision |
| --- | --- | --- |
| `initialize` `capabilities.requiredHumanApproval` | `CodexSessionService.CreateClientCapabilities` | Sent as `true` only when `experimentalApi` is sent |
| `item/commandExecution/requestApproval` `kind` | `CodexSessionService.CreateApprovalRequest`, `OfferedCommandChoiceSet` | Read. `command` keeps the existing card. `writeStdin` shows the card as input to a running terminal. `humanCommand` shows the organization checkpoint in section 4. An unknown value shows the ordinary card without persistent grants or policy-amendment choices |
| `mcpServer/elicitation/request` `_meta` | `McpElicitationFormParser` | Read `tool_name` and `tool_annotations` as described in section 4 |
| `item/completed` `contentTokenCount` | `CodexSessionService.DispatchNotificationAsync` | Read on `Tier168` for `agentMessage` items |
| `codexErrorInfo` `inferenceHookDenied`, `sessionBudgetExceeded` in live and replayed turns | `CodexSessionService.ReadTurnErrorReason` and live/replay turn readers | Recognized; raw payload text is redacted and display uses a safe static description; the turn is never resent automatically |
| `model/list` `modelProvider` | `CodexSessionService.ListModelsAsync` | Omitted for new conversations so the app-server uses its effective Codex configuration; sent for a saved conversation with its stored provider on `Tier169` |
| `thread/start` `modelProvider` | `CodexSessionService.StartThreadAsync` | Omitted for new conversations so the app-server uses its effective Codex configuration |
| `thread/resume` `modelProvider` | `CodexSessionService.ResumeThreadAsync` | Not sent on the wire; the app-server resumes the saved thread with its stored provider. The extension uses that provider for Gateway OAuth preflight when joining the conversation |
| `account/read` `userId` | `CodexSessionService.ReadAccountStatus` | Read on `Tier169` to bind the security reminder |
| `account/gatewayOAuth/read`, `account/gatewayOAuth/login` `modelProvider` | Gateway OAuth operations | Sent on `Tier169` for the effective configured provider or the saved conversation provider. `deviceAuth` is not sent, so `prompt` stays `null` and is ignored |
| `account/gatewayOAuth/changed` `loginId` | Gateway OAuth notification handler | Ignored; completion is matched by `providerId` |
| `thread/section/changed` | New notification handler | Updates the section of a listed thread |
| `ThreadItem` `agentMessage.moderation` | Typed item reader | Ignored; the extension does not apply `AgentMessageDisplay` actions |
| `thread/start`, `thread/resume`, `turn/start` `personality` | `CodexSessionService` thread and turn request builders | Never serialized; `/personality` and draft state are removed |
| `thread/rollback` and replayed rolled-back history | `ReadThread` and turn-history readers | The method is never requested; existing history still loads; `threadRollbackFailed` remains an ordinary error |
| `thread/start`, `thread/resume`, `thread/settings/updated` permission fields | `ReadThread`, `ReadEffectiveThreadPermissions`, and settings notification handler | Project `activePermissionProfile` and `sandbox` into the effective approval mode; retain schema-defined filesystem `read`/`write` forms |
| Preset `config/batchWrite` | `WritePresetAsync` | Writes preset keys only; never writes `features.multi_agent` or `agents.enabled` |
| Every other row in the shape change table | — | Not sent and not read |

## 3. Required protocol follow-ups

- **`personality`.** `Personality` values are never serialized in thread or turn requests. The `/personality` slash command, `StartTurnRequest.Personality`, draft state, and the read of `supportsPersonality` are removed.
- **`thread/rollback`.** The method is absent from every supported schema, so the extension never requests it. Existing history that contains rolled-back turns still loads. `threadRollbackFailed` is handled as an ordinary error.
- **Default thread permissions.** A thread created with default permissions stores its permissions as a permission profile (openai/codex#60472). The Worker reads `activePermissionProfile` and `sandbox` and projects them into the effective approval mode. It also reads the schema-defined filesystem permission `read` and `write` forms.
- **`features.multi_agent`.** The flag is deprecated in favour of `agents.enabled` (openai/codex#59479), and the CLI writes a warning to stderr when it is configured. Preset `config/batchWrite` writes preset keys only and never writes either `features.multi_agent` or `agents.enabled`. The warning is diagnostic output under the existing stderr rules and is not a connection failure.
- **Terminal errors.** A provider `budget_reached` error arrives as `sessionBudgetExceeded` (openai/codex#59228). The live notification and replay readers recognize `sessionBudgetExceeded` and `inferenceHookDenied` and show safe static descriptions without exposing raw payload text (openai/codex#60511). Access program and workspace denials are handled through existing error values and redacted messages (openai/codex#60476, #60480). The extension never resends the turn automatically.

## 4. Features

Each group reuses the existing request helpers, notification dispatch, Worker contract records, and display classes. Dynamic strings pass through `SafeMarkdownService`, log text through `ISecretRedactor`, and destructive operations through `IApprovalPolicyEngine`. Each group adds tests showing that these paths cannot be bypassed.

### 4.1 Configured model provider behavior

**Availability:** `Tier169`, stable surface.

- **Protocol:** `modelProvider/list` returns `data` (`ModelProviderSummary` with `id`, `name`, `baseUrl`, `canEdit`, and `settings`), `defaultProviderId`, and `canChangeDefault`. For a new conversation, omit `modelProvider` from `model/list` and `thread/start`; the app-server uses its loaded Codex configuration. For a saved conversation, send its stored provider on `model/list`; `thread/resume` has no provider override and the app-server resumes the thread with its stored provider. The extension uses that saved provider for Gateway OAuth preflight when joining the conversation.
- **Provider display:** Show the effective configured provider's name in the chat header for new conversations. When a newly started thread omits its provider ID, retain the configured-default provider snapshot associated with that start and resolve its name when the catalog arrives; do not infer a provider for providerless historical threads. When a saved conversation is selected, show its stored provider name there, resolving a missing name from the provider catalog and displaying the localized unknown-provider text if it is unavailable. Keep the label read-only. The provider catalog supplies the configured default for header display, Gateway OAuth, and provider guidance. The extension refreshes this catalog when its app-server owner/connection changes; it does not read or watch `config.toml` itself.
- **Configuration:** The app-server effective configuration is authoritative for new conversations. For ordinary user configuration, `model_provider` in Codex `config.toml` supplies the default; managed settings or startup overrides can take precedence. The extension does not read, write, or watch `config.toml`. New requests use the configuration loaded by the app-server; after an external edit, restart the local Codex app-server to guarantee that new conversations and the provider catalog use the updated value. Reconnecting the extension refreshes its catalog but does not guarantee that the app-server reloads the file.
- **Gateway sign-in:** `account/gatewayOAuth/read` and `account/gatewayOAuth/login` use `modelProvider` for the effective configured provider or the saved conversation provider. The authorization URL opens only through the safe browser path.
- **Errors:** JSON-RPC error `data.type` values `modelProviderNotConfigured`, `modelProviderPolicyConflict`, and `modelProviderMismatch` are read on `thread/start`, `thread/resume`, and `model/list`. Each shows guidance: configure the provider in Codex configuration, follow the organization policy, or open the conversation with its saved provider. An unknown value shows the redacted server message.
- **Not adopted:** `modelProvider/config/write`. Creating or editing providers, gateways, Bedrock, and Google Cloud settings stays in Codex configuration files.

### 4.2 Approval UI improvements

**Availability:** `Baseline`. Organization checkpoints require `experimentalApi`.

- **MCP tool approvals:** an `mcpServer/elicitation/request` for an MCP tool call carries `_meta.tool_name` and `_meta.tool_annotations` (openai/codex#58161). `tool_annotations` may contain the booleans `readOnlyHint`, `destructiveHint`, `idempotentHint`, and `openWorldHint`; absent hints are unknown. The card shows the server name and the tool name as its title. Read-only, Destructive, and Idempotent badges appear only for a `true` hint; `destructiveHint: true` adds the warning glyph and emphasizes the badge with a thicker border using Visual Studio theme resources. For `openWorldHint`, `true` shows Accesses external systems and `false` shows the explicitly server-reported label Declared closed interaction domain. False or absent read-only, destructive, and idempotent hints do not produce badges. These server-declared hints are untrusted context: they never change the available decisions, enable automatic approval, or bypass `IApprovalPolicyEngine`. A missing, non-string, or oversized `tool_name` falls back to the existing card.
- **Organization checkpoints:** with `experimentalApi` negotiated, `initialize` declares `requiredHumanApproval`. A command approval with `kind: "humanCommand"` is a checkpoint required by the organization's managed policy. The card is titled Approval required by your organization, shows the command and reason, and offers only the offered one-time choices from Approve, Decline, and Cancel. The request is rejected before a card is published unless Cancel is offered, so the timeout response is always one of the server's choices. Nonempty permission changes that the card cannot show are declined before a card is published, and a redacted diagnostic is recorded; empty permission containers do not block the checkpoint. The checkpoint never uses session grants, `acceptForSession`, execution policy amendments, local policy automation, or automatic approval, and the timeout sends `cancel`. Without `experimentalApi`, the capability is not declared and the server applies its own behavior.

### 4.3 Thread management

**Availability:** `Baseline`. `thread/search` requires `experimentalApi`.

- **Archive:** the history list offers Archive and, in the Archived view, Unarchive, through `thread/archive` and `thread/unarchive`. The Archived view uses `thread/list` with `archived: true` and requests the `cli`, `vscode`, `appServer`, and `unknown` source kinds on every page. Including `unknown` keeps saved conversations with unclassified source metadata discoverable. The unarchived view requests `cli`, `vscode`, and `appServer`. `thread/archived` and `thread/unarchived` notifications update the list.
- **Delete:** Delete permanently removes a conversation with `thread/delete`. Before dispatch, the extension uses Visual Studio's standard modal confirmation prompt through `VisualStudioExtensibility.Shell().ShowPromptAsync`. The prompt names the conversation, states that deletion cannot be undone and local file changes are preserved, and offers OK/Cancel with Cancel as the default. Cancel, Escape, or dismissing the prompt sends no mutation. OK continues only after the extension rechecks the owner, selected thread, app-server readiness, running-turn state, and linked children. The operation passes through `IApprovalPolicyEngine`; `thread/deleted` removes the conversation from the list.
- **Revert:** Revert to before this turn is offered on a turn in a joined conversation with paginated history. A confirmation dialog states that the turn and every later turn are removed from the conversation history, and that local file changes are not reverted. The operation passes through `IApprovalPolicyEngine` and sends `thread/revert` with `threadId` and `beforeTurnId`. The transcript then reloads through `thread/turns/list` and `thread/items/list` with the returned cursors. It is unavailable during a running turn.
- **Search:** with `experimentalApi`, the history list search box calls `thread/search` with `searchTerm` and shows each result's thread with its `snippet`. Without it, the existing title filter through `thread/list.searchTerm` stays. Snippets pass through `SafeMarkdownService.ToSafeLiteralText`.
- **Sections:** the history list shows each conversation's section from `Thread.section` and filters by section with `thread/list.sectionId`. The filter lists every section from `threadSection/list`, showing each section's `name`. `thread/section/changed` updates the listed conversation. The extension does not create, rename, delete, or move sections.
- **History surface and reset:** the history panel is a child of the Visual Studio tool-window view, layered over its flexible transcript viewport and clipped to that view. It does not use WPF `Popup`, which renders content in a separate floating window ([Microsoft Learn](https://learn.microsoft.com/dotnet/desktop/wpf/controls/popup)). The virtualized conversation list occupies the flexible area, with its pagination control directly below the list and available without opening details. Header and details content have bounded internal scrolling so they do not consume the transcript viewport; selected-conversation details, related conversations, and management actions are in a collapsed, bounded expander. Delete uses a standard Visual Studio modal prompt through `ShowPromptAsync`, with Cancel as the default; Cancel, Escape, or dismissal sends no mutation, and OK revalidates the operation context before dispatch. Revert confirmation remains in a dedicated area above the list, outside both the details expander and its scroll region, and collapses the details controls until it is confirmed or cancelled. **Reset** returns to All conversations, unarchived, all sections, and no search; cancels any active search and discards stale results; clears the history-row selection, related-conversation state, selected revert turn, expanded details, and pending revert confirmation; and refreshes the list. Reset keeps the active conversation and transcript, and sends no server mutation.
- **Not adopted:** `currentAccountOnly`, `includeAttachedThreads`, and section management.

### 4.4 Diagnostics and status display

- **MCP startup** (`Baseline`): `mcpServer/startupStatus/updated` carries `name`, `status` (`starting`, `ready`, `failed`, `cancelled`), `error`, and `failureReason`. A `failed` server shows its redacted `error`, limited to 2,048 characters, in the MCP details, and `reauthenticationRequired` keeps the existing sign-in path. A server returned by `mcpServerStatus/list` without a startup status shows as Not started, because a server with deferred startup starts on first use. The composer never waits for a server that has not reported a status.
- **Terminal errors** (`Baseline`, `inferenceHookDenied` on `Tier169`): `sessionBudgetExceeded` shows that the session budget is reached and that a new conversation or a larger budget is needed. `tooManyDenials` keeps its existing message. `inferenceHookDenied` shows that the organization's inference hook denied the request. Each message includes the redacted server message and offers no automatic retry.
- **Assistant token counts** (`Tier168`): the item details of an assistant message show `contentTokenCount` when it is present. A missing or `null` value is not shown and never appears as zero.
- **Account security reminder** (`Tier169`): after sign-in and after an account change, the Worker calls `account/securitySetup/read`. A `notice` is shown only when its `accountId` matches the current account and its `userId` matches `account/read.userId`. The account area shows `title` and `description` as plain text through `SafeMarkdownService` and offers `action.label` as a button. The button opens `action.url` only through the safe browser path, which accepts `https` only. The reminder can be dismissed for the session. A change of account discards a pending or shown reminder. A `null` notice shows nothing.

### Not adopted

- Cloud connection.
- Audio attachments and realtime audio.
- Terminal-only features: workspace side chats, the agent command center, report editor, and terminal notifications.
- Vertex AI and Bedrock setup wizards, `account/bedrock/*`, `account/gcp/setup`, and `modelProvider/config/write`.
- Message-board APIs.
- `userVerification/*`.
- Animated image generation.
- `thread/guardianReview` and `thread/prepareApprovedPlan`.
- Deferred output in history (`deferOutput`, `outputDeferred`). History requests never send `deferOutput`, so every output stays inline.
- `agentMessage.moderation` display actions.

## 5. Worker contract

The Worker contract takes the next unused version and adds:

- Provider catalog access, config-default model listing and new conversations, saved-conversation provider scoping, and Gateway OAuth.
- The command approval kind and the MCP tool name and annotation hints.
- Archive, unarchive, delete, revert, search, section list, and section change records.
- MCP startup error text, the token count, the new error reasons, and the security notice.

`StartTurnRequest.Personality` is removed.

### Retry policy

| Method | Surface | Retry policy |
| --- | --- | --- |
| `modelProvider/list` | Stable | Added to `ReadOnlyRequestAllowlist` |
| `account/securitySetup/read` | Stable | Added to `ReadOnlyRequestAllowlist` |
| `thread/search` | Experimental | Added to `ReadOnlyRequestAllowlist` |
| `threadSection/list` | Stable | Added to `ReadOnlyRequestAllowlist` |
| `config/value/write` | Stable | Not retried |
| `thread/archive`, `thread/unarchive` | Stable | Not retried |
| `thread/delete` | Stable | Not retried |
| `thread/revert` | Stable | Not retried |

A disconnect during a mutation is an unknown outcome. The extension reloads the affected list and never resends the mutation.

## 6. Verification

The checks follow [ADR-021](adr/ADR-021-validation-policy.md).

- **Contract:** `scripts/validate-contract-manifest.ps1`, `scripts/verify-contract-surface.ps1`, and `scripts/smoke-app-server.ps1` against real CLI 0.167.2 and 0.169.0. A real CLI 0.166.0 is rejected. Version boundary tests cover 0.166.x, 0.167.0, 0.167.2, 0.168.0, 0.169.0, prerelease and build-metadata versions, and a version newer than the target.
- **Parsers:** each row of the schema-to-parser mapping has a Fake app-server or real CLI test.
- **Security:** tests show that MCP hints never enable automatic approval, that `humanCommand` never uses session grants, that delete and revert pass through `IApprovalPolicyEngine`, that snippets, notices, and errors pass through `SafeMarkdownService` and `ISecretRedactor`, and that the security reminder URL opens only through the safe browser path.
- **UI:** each feature group is exercised in Visual Studio 2026 with real CLI 0.169.0, with Light and Dark theme screenshots and a recorded verdict. The history-panel criterion below is the exception for this change and needs one screenshot in the theme used for that acceptance.
- **History-panel UI:** in the Visual Studio 2026 Experimental Instance with CLI 0.169.0, verify that the panel stays inside the tool window; compact heights keep the header and details scrollable while the list uses the flexible viewport; list pagination is available directly below the list without opening details; and details start collapsed. Verify that Delete opens the standard Visual Studio modal prompt with Cancel as the default, Cancel/Escape/dismissal sends no mutation, and OK dispatches one delete only after owner, selection, readiness, running-turn, and linked-child checks are revalidated. Verify that a successful delete removes the row after refresh and Revert confirmation remains in-panel. Exercise Reset from filtered, archived, searched, and selected states; confirm that the list returns to All/unarchived/all-sections/no-search, the active conversation stays open, and Reset sends no mutation. Retain one screenshot in the accepted theme.
- **Quality:** Release build with zero warnings and all Core and UI tests passing.

## Change history

| Date | Previous decision | Current decision | Reason, evidence, and approval |
|---|---|---|---|
| 2026-11-30 | Delete and Revert confirmation used an in-panel confirmation row. | Delete uses Visual Studio's standard modal ShowPromptAsync prompt with Cancel as the default; Revert remains in-panel. | The user could not find the Delete confirmation in the history panel. The standard prompt is immediately visible and blocks accidental confirmation by default. Approved in this conversation on 2026-11-30. Guidance: [Microsoft Learn: User prompts](https://learn.microsoft.com/en-us/visualstudio/extensibility/visualstudio-extensibility/recipes/prompts/user-prompts?view=visualstudio). |
