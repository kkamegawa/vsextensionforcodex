# Codex App Server 0.174 support design

[日本語](app-server-0-174-design_ja.md)

[ADR-025](adr/ADR-025-codex-cli-0-174-target.md) defines the supported minimum, stable 0.170 compatibility exception, target and regression pins. The approved feature plan and issue hierarchy are tracked by [#357](https://github.com/kkamegawa/vsextensionforcodex/issues/357) and its children [#358–#363](https://github.com/kkamegawa/vsextensionforcodex/issues/358).

## Version and contract policy

| Role | Version | Behavior |
| --- | --- | --- |
| Compatibility fixture | Stable 0.170.0 | Accept when required operations are compatible; retain existing feature gates |
| Formal minimum | 0.171.0 | Supported local and remote app-server baseline |
| Regression pins | 0.171.0, 0.172.0, 0.173.0 | Compare stable and experimental schemas to the target |
| Target and recommendation | 0.174.0 | Default official Windows x64 distribution and schema target |

The gate runs after `initialize` and before `initialized`. It rejects versions below stable 0.171.0, including 0.171.0 prereleases. Stable 0.170.x is the compatibility exception; it is not rejected merely for being below the formal minimum. Reject an affected stable 0.170.x peer only after demonstrating that a required operation is incompatible. 0.170 prereleases remain rejected. Build metadata does not affect the version boundary. Capability and configuration checks use the connected app-server.

The 0.174.0 stable schemas add one file and change 34 files relative to 0.171.0, add one and change 29 relative to 0.172.0, and change 26 relative to 0.173.0. The experimental surface adds four and changes 48 relative to 0.171.0, adds four and changes 37 relative to 0.172.0, and adds three and changes 34 relative to 0.173.0. These are generated-schema file counts, not RPC method counts. CI verifies every pinned method surface and both contract surfaces.

The model catalog carries server-resolved `availableAccessPrograms.daybreakAvailability` and model metadata such as `inputModalities`, `multiAgentVersion`, `serviceTiers` and the default service tier. Experimental thread contracts add the saved `daybreakEnabled` choice and `daybreakProgramPropagationEnrolled`; the experimental realtime timeline adds a `sessionInputSaved` item containing accepted user input. These are schema-only in this extension release: the extension does not select Daybreak or add realtime controls. It continues to show the active provider's server-returned model catalog and tolerates unknown values and variants.

## Consumed behavior

| Area | Extension behavior |
| --- | --- |
| Turn errors and retry | Distinguish API key, project and organization spend limits from session budget limits. Show `willRetry` promptly, keep the matching turn busy, update the same error row on success or terminal failure, and scope history by thread, turn, owner and provider. Redact and bound server text. |
| Status | Present server-confirmed effective permissions, approval policy and reviewer when available. Show usage and rate limits only for the active provider; label unavailable values and provide redacted copy. |
| Thread and citation links | Turn validated `codex://threads/<id>` targets in allowed Markdown and search/history content into internal actions. Resolve nested agents through the owning thread, preserve the draft on lookup failure, and open archived threads read-only. For `file.cs:42-44` and `file.cs#L42-L44`, validate the path, owner and physical containment before selecting the whole range in the editor. Suppressed content remains inert. |
| Slash argument completion | Use session-valid choices for `/goal`, `/review`, `/model`, `/reasoning` and `/permissions`, including aliases. Replace only the active argument token; preserve trailing text, never submit on acceptance, and keep normal Tab navigation when the list is closed. |
| Reasoning summary | Offer Auto, Concise, Detailed and None for new conversations, independently of reasoning effort. Read the CLI effective setting and inherit it until the user explicitly chooses a supported override. |
| MCP startup | Keep optional stdio servers idle while their cached tools are available. Start on first use; do not make status reads start a server. Display optional `durationMs` only for its server, environment and thread, and clear it when stale. Honor required startup, failure, shared connections and server-owned per-tool reviewer settings. |
| Providers | Use the configured provider and its returned model catalog, including Bedrock Mantle or Runtime, Vertex AI and HTTPS gateways. Do not duplicate provider setup, credentials, policy or default changes in the extension. |
| Managed sign-in | For a local managed configuration-server login, use the CLI's dedicated startup OAuth flow. Require an explicit user action before opening a validated HTTPS URL, support cancellation and a bounded wait, re-read requirements in the same preflight process, and only then launch the normal app-server. Never start a local helper for a remote endpoint. The CLI owns credentials and policy. |
| Remote paths and resume | Keep working directories, workspace roots and sandbox writable roots server-native. Map paths only for a local file action, then revalidate owner, mapping and containment. Reconcile paged history and late items before releasing queued input after reconnect; repeated read-only resumes do not grant mutation access. |
| Generated image metadata | Treat `imageMetadata` as optional and backend-selected. Image rendering uses recognized image content and references independently of metadata; unknown or malformed metadata cannot suppress an image. Keep suppressed assistant content out of display, copy and export. |

The contract also records schema-only model/provider fields, experimental propagation, realtime saved-input variants and other unconsumed variants. The Worker must tolerate additions it does not consume and must not call a method solely because it appears in a newer schema.

## Acceptance

Automated acceptance validates official asset and package hashes, generates stable and experimental schemas, compares the three regression pins, verifies method surfaces and schema-cache use, and exercises the 0.171.0 stable minimum, rejection of 0.171.0 prereleases, stable 0.170.x compatibility, rejection of 0.170 prereleases, build metadata and newer-peer notice. It also smoke-tests 0.171.0 independently and extracts and starts the packaged CLI. Fake coverage verifies the feature behavior and failure boundaries above. Release build and Core/UI suites run with warnings treated as errors.

Visual Studio acceptance uses CLI 0.174.0 in the VS 2026 Experimental Instance. Capture Light and Dark screenshots for spend-limit/retry presentation, permission and provider-scoped usage status, reasoning-summary settings, conversation and cited-range navigation, and slash argument completion. Verify keyboard focus, no accidental command submission, multiline paste, draft preservation after failures and stale lookups, archived read-only navigation, terminal retry failure and recovery, settings persistence and owner changes. Verify that an optional MCP server remains idle during status reads and starts on first use. Record Windows-to-Linux resume and contained file actions, repeated read-only resume and history catch-up separately from Fake evidence. Keep Issue #363 open until every applicable check is recorded; the only approved environment-evaluation waivers are Bedrock and Enterprise.

Bedrock and Enterprise environment evaluation are waived for this release when implementation is complete. Their real-service behavior remains unverified and must not be described as runtime-validated. Ordinary Visual Studio, remote-path and MCP acceptance remains in scope.
