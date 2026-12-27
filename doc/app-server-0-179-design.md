# Codex CLI 0.179.0 Design

[日本語](app-server-0-179-design_ja.md)

The Visual Studio extension uses the connected app-server for permissions and authentication in local and remote sessions. The extension owns individual approval prompts, connection status, argument completion and the presentation of managed announcements.

## 1. Contract and compatibility

| Setting | Decision |
| --- | --- |
| Formal minimum | Keep 0.171.0, the existing stable 0.170.x exception and prerelease rules |
| Contract and schemas | Move from 0.175.0 to 0.179.0. Maintain the target independently of the recommended version |
| CI and recommendation | #401 raises the CI maximum to 0.179.0. CI evaluates only 0.171.0 and 0.179.0. Intermediate versions have no systematic CI evaluation. Keep recommending 0.177.3 until #406 verifies required evidence and publishes 0.179.0 guidance. |
| Runtime capabilities | Use the connected peer’s initialization result, negotiated capabilities and actual responses. A local installation cannot establish a remote peer’s version |

Use `app-server-contract.json` to align version checks, schema generation and verification, official Windows x64 and Arm64 package and executable SHA-256 pins, CI, release settings and setup guidance. Keep older feature gates and recognize 0.179.0 as a known target. Do not enable new experimental APIs.

The Worker validates app-server JSON and sends typed data for the current connection and authenticated owner. Clear the previous owner’s presentation on connection or account changes. Check ownership at receipt and again when applying asynchronous results to the UI. Pass dynamic display text through SafeMarkdownService and logs through ISecretRedactor.

## 2. Command reapproval

### Identity and policy

Group command history by `itemId`. Route each answer by the existing pair of connection generation and JSON-RPC request ID. Bind each UI action to its own pending interaction. Keep `approvalId` as an opaque callback identifier in the Worker. Never infer privileges from its prefix or a localized reason.

| Incoming request | Worker behavior |
| --- | --- |
| Blocked by policy | Honor IApprovalPolicyEngine before looking up a grant |
| Ordinary command with absent or null approvalId | Preserve the existing checks for grant scope, additional permissions and offered decisions |
| Ordinary command with non-null approvalId | Require a separate decision even when the first request was never observed. Do not reuse a grant or create a persistent one |
| writeStdin with any valid or absent ID | Preserve stdin-only session reuse subject to existing checks, including for distinct callback IDs. Never share command grants. |
| humanCommand or unknown kind with any ID | Never reuse or store grants. Keep existing restrictions. |
| Invalid callback ID or unsafe decision | Decline once under the response rules below. Never store a grant. |

Validate first. Reject non-string, empty or whitespace IDs except null or omission. Classify kind before callback ID. Ordinary means command, null or omitted kind. Use one classifier for request creation, grant lookup, choices and storage. Recheck the original pending parameters on reply. For ordinary commands with a distinct ID, including subcommands, reject acceptForSession even if forged, never create grants of any scope, and allow only offered one-time approval, decline or cancel. Restrict protocol defaults identically when choices are absent.
For a routable request with an invalid callback ID or a forged decision on a live card, return `decline` once if offered or allowed by protocol defaults. Otherwise use an offered `cancel`. If neither refusal is legal, return JSON-RPC `-32602`. Close only the matching interaction. Ignore stale UI replies. An invalid JSON-RPC envelope follows transport error handling.

### Approval UI and completion

- Use interactionId alone as the Remote UI card key. Group by command for display only. Keep each callback independently actionable with its own five-minute deadline. Show “Additional approval required” and the redacted command and reason. Only describe escalation as confirmed when explicitly identified by the protocol. Within each thread and turn, group callbacks by itemId. Expand only the oldest pending card per group by default. Show the remaining count and allow direct selection. Never batch decisions or transfer focus to the next approval button. A queued card’s deadline starts on receipt. Warn when less than one minute remains. On expiry, return `cancel` for that command approval and ignore late replies.
- Resolve each card once. A late reply, timeout or action after disconnection cannot resolve another card. Keep the existing five-minute timeout. Finalize the history item on the server completion event. Never reconstruct suppressed output after denial.
- With no callback ID, use the ordinary checks in the table. Earlier peers may omit a retry prompt or provide no way to distinguish it. Starting in #401, before offering command session reuse on pre-0.179.0 or unknown peers, warn that retries may execute without a separate prompt. Repeat the limitation in #406. A supplied ID always follows the kind-specific rules above.

## 3. Recovery and permissions

See [Thread approval selection](thread-approval-selection-design.md) for the per-thread selection and persistence contract.

| Scenario | Expected behavior |
| --- | --- |
| Transient HTTP failure during MCP startup | The CLI retries on a subsequent turn. Apply the newest status for the same registration and clear old failure details on ready. Use the existing status query when notifications are inconclusive |
| Authentication failure | Exclude 401 from transient retries. Follow the server authentication state for reauthentication prompts. Never open a browser automatically |
| Switch, resume or fork a thread | Apply the server-confirmed workspace roots, permissions and approval policy to the matching thread only |
| Disconnect during a permission change | Reconcile history and effective permissions on reconnect. Hold queued input when the change is unconfirmed or inconsistent and show the effective permissions for user review. Never replay a message of uncertain delivery |

Match MCP registrations by connection generation, environment, thread and server identity. Leave retry of HTTP 408, 429, 500, 502, 503 and 504 to the CLI. Add no retry timer. Status checks and completion leave lazy servers idle. The CLI owns Windows network filters and OAuth listener ports. The extension adds no exceptions. For each generation and registration, advance a local revision on query dispatch and notification receipt. Apply only the latest revision on a serialized consumer. Discard stale owners and reconcile ambiguous event order by a fresh status read. Coalesce ambiguous events per registration into one in-flight read and at most one follow-up per 30 seconds. A stale result never triggers another read. After the limit, indicate uncertainty until a definitive event or manual refresh.

### MCP inventory startup and incomplete results

Only the /mcp display request sets the inventory display flag and receives a five-minute total deadline across all pages. Pass the remaining budget to each RPC. Login candidate discovery, authentication checks and internal status reads keep their strict 30-second deadline. The display flag defaults to false.

Before each page RPC, check app-server credential readiness sequentially. At the start of that check, limit it to the smaller of 30 seconds and the remaining request budget. Recalculate the remaining budget after the check before sending the page RPC. When the remaining budget is zero or less, do not start the check. When the remaining budget is equal to or smaller than 30 seconds, its timeout is the total deadline. Give cancellation and owner changes highest priority and discard all results. Next, apply the total deadline and return partial results only for display. Otherwise, a readiness failure or its own timeout ends the request without partial results. Discard previously retrieved pages and report the readiness error or timeout without suggesting that no servers are configured. An authentication timeout leaves eligibility unconfirmed and prevents login.

On an inventory timeout, return only validated pages and startup statuses observed for the current connection, thread and environment. Apply the same owner and latest-revision checks to partial observations. Keep the latest startup notification received during the display request until it ends, even after the shared cache expires. Use it only for display. Merge identical registrations across pages and keep their details. If their contents conflict, show one unconfirmed entry without details. Report credential readiness failures and timeouts separately, with recovery steps and no raw server errors. Missing entries cannot be detected from an incomplete inventory. Mark entries with uncertain ordering as unconfirmed. Show that the inventory timed out and that unconfirmed entries may change. If no information is available, show the timeout without claiming there are no servers. Partial results never establish authentication eligibility or remove registrations. A successful complete read remains the authority for updating the inventory.

Keep pagination limits and cursor validation. Cancel outstanding inventory RPCs on deadline and discard all late responses, even for the same owner. Discard responses after ownership changes. The extension sends no start request for inventory display. It waits for servers already starting for other reasons. Do not retry the display automatically or open an authentication browser.

## 4. MCP login completion

| Input | Behavior |
| --- | --- |
| `/mcp` | Preserve the current status view, including during an active turn |
| `/mcp login` | Show eligible registrations in MCP details. Wait for a selection before starting authentication |
| `/mcp login <server>` | Revalidate the registration on explicit submission. Invoke the existing OAuth flow only for one eligible match |

Extend the slash parser and argument completion. Disambiguate registrations by environment and thread. Direct ambiguous input to MCP details. Show sanitized names and only the environment information needed to distinguish entries. Keep registration identity separate from display text. Quote names containing spaces and escape quotes and backslashes for round trips. Offer the details UI for names that cannot be inserted safely after redaction.

Classify status and login separately before completion and queuing. Suppress login suggestions and reject login during turns. Serialize the Worker turn check and registration reservation with turn start. Reject duplicates while reserved. Wait for network responses outside the lock.

Use one ten-minute deadline from reservation for the operation and its reservation. On success, failure, Cancel sign-in, expiry, disconnect or owner change, invalidate the local action and remove both mappings atomically. The five-minute retention of early completion events is only a cache limit. Purge correlated events on release. Match owner, registration and operation ID. Reconcile ambiguous callbacks through status only.

Cancel sign-in stops local waiting only. Never claim that the CLI listener stopped. Before an explicit retry, refresh status and skip login if already authenticated. If status is uncertain, offer refresh. If the CLI reports a busy listener, release the new reservation, explain that the prior attempt may still be active and allow manual retry later. Never kill the listener or retry automatically.

Accepting a suggestion replaces only the active argument. Tab completion and paste must never execute the command. Restore normal Tab traversal when the list closes. Discard lookups after a draft, owner, environment or thread change or dismissal. Preserve the draft on invalid arguments, disconnect, duplicate login or no candidates. Never send these inputs as prompts or queue them. Preserve explicit opening and validation of the authorization link.

## 5. Managed workspace announcements

Share the existing `configRequirements/read` result after normal connection initialization and on configuration reload. Fetch independently of the diagnostics view and coalesce concurrent reads. Use the current ten-second timeout and keep announcement processing off the connection readiness path. Advance a read generation on connection readiness and successful configuration reload. Coalesce changes during a read into one follow-up. Apply only the latest generation for the same owner. Timeouts and failures leave readiness unchanged. Exclude preflight OAuth processes from publication. Also invalidate the read generation on sign-in, sign-out, account or workspace changes. Clear the previous view immediately and fetch again when the new owner is ready.

- Preserve requirements.workspaceAnnouncements order. Missing, null or empty clears the list. Require nonblank ID and message. Count Unicode scalar values and reject malformed Unicode. Skip messages over 500 scalars without truncation. Keep the first valid instance per ID. Use a localized heading for missing, blank, invalid or over-100-scalar titles. Ignore buttonLabel and always use the localized Dismiss action. Notice errors cannot change managed policy.
- Show one notice between connection status and conversation history. Include a count when multiple notices remain and advance on dismissal. Wrap text and keep the controls reachable at narrow widths. Render inert text, disable link activation and restrict the button to local dismissal. Preserve composer focus.
- Store only hashes derived from endpoint, account, workspace, announcement ID and displayed content in the existing local settings area. Changed content under the same ID reappears. Keep dismissal in memory for the current connection when stable identity or storage is unavailable. Retain the last same-owner snapshot on read failure and never carry it to another owner. Mark retained notices as stale and remove them after three consecutive failed reads or 15 minutes from the first failure, whichever is earlier. The connection-scoped Worker store owns the expiry timer and publishes removal even if no further read occurs. Reset on success. Never mark expired notices as dismissed.
- Serialize all Remote UI properties and actions. The Worker binds an opaque dismissal token to the owner session, notice ID and displayed content hash. Keep it stable across identical reloads and invalidate it on removal, replacement or owner change. Read generations filter incoming snapshots only. If a stale action arrives, refresh the visible card without dismissing its replacement.

## 6. Monthly spending and Persistent mode investigation

Limit both features to research. Do not parse terminal output or inject control strings into a conversation.

| Feature | Verify against official contracts and a running peer | Adoption criteria |
| --- | --- | --- |
| Monthly spending | Amount, limit, units, period, provider scope, updates and ownership of 70% and 85% warnings | Only values with confirmed scope and units qualify for the existing status UI. Avoid percentages without a limit and duplicate warnings |
| Persistent mode | Read and write APIs, scope, resume behavior, stop, goal pause and interrupt interactions | Confirm effective state and deactivation through the server. Preserve Goal Stop behavior and prevent unintended continuation on reconnect |

For both endpoints, record methods, fields, stable or experimental designation, required settings, sanitized observations and reasons for adoption or deferral. Preserve the existing UI for terminal-only, experimental-only or unverified behavior.

## 7. Verification and release criteria

### Automated acceptance

| Area | Pass condition |
| --- | --- |
| Contract | Compare stable and experimental schemas and used methods at both endpoints. Account for consumed changes. Verify asset hashes, version gates, startup in all four Windows sandbox configurations, Release build and Core and UI suites with zero warnings |
| Approvals | A Fake session grant followed by the same item and a separate callback produces a fresh card. Cover an unseen first request, late replies, double actions, denial, disconnect, timeout, subcommands, stdin and policy blocks |
| Recovery | Exercise transient failure, 401, reauthentication, duplicate names, stale events, lazy startup, switch, resume, fork and permission uncertainty. Verify isolation and no duplicate sends |
| Completion | Exercise quoting, spaces, duplicate names, no candidates, draft changes, owner changes, Esc, Tab and multiline paste. Verify no unintended send or login |
| Announcements | Cover absent and invalid values, multiple notices, edits, storage failure, restart, account changes, stale dismissal, sanitization and serialization. Exclude notice text and credentials from logs |
| Additional regressions | Test legacy retries without IDs, malformed IDs, simultaneous subcommands, forged session grants and later ordinary requests. Race queries, turn start, login expiry and dismissal. Test IPv4, IPv6 and explicit-port OAuth fixtures, serialized cards, candidates and held input, stale actions, spoofed labels, supplementary and combining characters at 500/501 and 100/101. Compare bilingual headings, tables and terms. |
| Boundary tests | Assert exact refusal responses, distinct-ID stdin reuse, grouped deadlines and legacy warnings. Replace OAuth replacement expectations with duplicate rejection, independent cache expiry, cancel/retry and busy-listener cases. Test refresh limits, notice expiry and dismissal during identical and changed reloads. Verify published language links and consistent terms for Dismiss, announcement and Persistent mode. |

### Manual acceptance

- Verify the packages on Windows x64 and Arm64. Test clean sandbox setup separately from an upgrade. Check offline loopback blocking, allowed proxy traffic and normal development workflows.
- Inspect actual server reapproval requests, offered decisions and completion after denial. Verify recovery on the next turn after HTTP 503, the 401 authentication prompt and OAuth callbacks over IPv4, IPv6 and explicit ports. Separately verify permissions and server-native workspace roots on remote sessions.
- Use the VS 2026 Experimental Instance. Capture Light, Dark and narrow-width evidence for additional approvals, login suggestions, notices and held input. Judge keyboard behavior, focus, wrapping and control reachability. Separate simulated and live evidence.

The recommendation remains 0.177.3 until the live approval, permission and connection checks below pass on 0.179.0. The prior 0.177.3 recommendation includes a limited Windows x64 Astra smoke check. It does not establish full compatibility or replace the CI endpoint checks.

- **Approval** — A distinct callback presents a fresh decision after session approval. Denial stops the requested action. Older peers show the retry warning.
- **Permissions** — Local and remote switch, resume and fork use the matching server-reported roots and policy. A disconnected, unconfirmed change holds input without duplicate delivery.
- **Connection** — Verify the Windows x64 and Arm64 packages and sandbox startup, the next-turn recovery after HTTP 503, the 401 prompt, OAuth callbacks on IPv4, IPv6 and explicit ports, and remote server-native roots. Each scenario must complete with the expected status and no automatic sign-in or replay.

After design approval, order dependent changes as design and ADR, contract and approval code with tests, recovery and permission code with tests, completion, managed notices and user documentation. Run both investigations independently. Hold the recommendation change until required approval, permission and connection checks pass. Keep unexecuted scenarios explicitly unverified.

**References** — openai/codex rust-v0.179.0, changes #67933, #67948, #68345, #68346, #67641, #68311 and #68341, and rust-v0.178.0 spending, persistence and permissions behavior.
