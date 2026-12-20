# Thread approval selection

[日本語](thread-approval-selection-design_ja.md)

## Scope

Issue #421 defines the approval selection contract implemented by #422. The history projection fix in #420 is independent. This design covers the Agent permission picker and the policy sent to the app-server. The Chat preset and server-confirmed effective permissions remain separate.

## Ownership and defaults

An explicit selection belongs to a thread, within the confirmed account, connection target and local workspace. The existing global approval setting remains the default for new threads and for existing threads without an explicit selection. Switching threads restores the owning thread’s selection and uses it for subsequent Agent turns. Changing one thread must not change another thread’s selection. The picker displays the requested selection, while the effective permissions display reports server-confirmed state.

Use the Worker’s non-secret recovery owner identity, target kind, lowercase remote profile fingerprint when applicable, local workspace and exact thread ID. Parse the workspace with LocalPath.TryCreate and use IdentityValue. It normalizes Windows drive and UNC paths lexically with backslash separators and ToUpperInvariant, and preserves POSIX case. Reject invalid paths and root escapes. Do not resolve links. Preserve owner and thread ID case. Hash the fields in the order specified below. Do not persist credentials or use the per-Worker state partition as a durable identity.

When a stable owner, target or workspace cannot be established, keep the selection only for the current owner session. Clear this state on owner change or disconnect. A late read, confirmation or creation result must match the captured owner and thread selection generation before it can update the picker or policy.

## Persistence and lifecycle

Store each explicit selection in its own versioned file under the existing local extension settings area. Serialize read, validation, replacement and deletion for the same key across processes. Atomically replace the validated file, leaving unrelated records untouched. Validate IDs and the 4096-byte record limit before use. Preserve corrupt or future-version records without applying or overwriting them. A new selection for such a key remains session-only with a warning, and no alternate file is written. If storage is unavailable, keep the current owner selection in memory and report that it cannot be saved.

Keep records for archived threads. The key uses the existing Worker recovery owner identity, target kind and remote fingerprint when applicable, normalized workspace and exact thread ID. Hash the domain `Codex.VisualStudio.ThreadApprovalSelection/v1`, owner, target kind, remote fingerprint, workspace and thread ID in that order with SHA-256. Encode each field with strict UTF-8 and a signed 32-bit little-endian byte length, with -1 for null. Keep the key domain stable across record versions. Any future key migration must check old deletion markers before using a new key.

After confirmed permanent deletion, atomically create an empty `<hash>.deleted` marker under the same key lock before removing `<hash>.json`, regardless of the selection file format. Marker existence alone blocks every read and write, including unknown marker contents. This prevents delayed or other-instance saves from recreating the selection. Clear in-memory selections and invalidate pending operations for the key. If marker creation fails, leave the selection file intact, suppress it locally, report the failure and retry only when the same owner and key can be verified. If identity is unavailable, keep a pending deletion for the current connection and target, and reconcile only if the same owner becomes verified. If that connection ends first, discard the pending action with a warning and never guess another owner’s key.

Retain markers and other records without time-based eviction. Empty markers have bounded content, but their file count grows with confirmed deletions. Retaining them prevents stale processes from restoring deleted selections. Hashes cannot identify orphaned threads, so do not attempt automatic cleanup based on an incomplete server listing. A selection for an unavailable permission profile must not silently become a different policy. Refresh the profile catalog and require a valid selection before sending.

## Confirmation and turn policy

Full access requires explicit confirmation when selected, restored, or inherited from the global default. Prompt when the mode becomes active and block sending until confirmed. Confirmation applies to the exact owner session, thread and selection; switching away and back within that session does not repeat an unchanged confirmation. Invalidate it on owner change, disconnect or selection change. A threadless selection is bound to the newly created thread only after creation succeeds for the same owner and selection generation. Cancelling restores the last confirmed non-Full selection for that thread, if available. Otherwise require an explicit new selection before sending. Do not overwrite the saved Full selection on cancellation.

Custom omits per-turn overrides. Omitting an override cannot reset a previously applied override. Track whether an override was dispatched for each thread in the current owner session, marking it before dispatch even if delivery is uncertain. An existing thread with unknown provenance is treated as possibly overridden. This applies when selecting, restoring or inheriting Custom, including after restart or reconnect. Block a Custom turn for such a thread and offer to create a new thread with explicit confirmation. A newly created thread is known clean only in the current owner session until an override is dispatched. Do not infer reset from matching effective permissions. Apply Custom only after creation succeeds and the captured owner and selection are still current. Failure, cancellation or a thread switch must leave the original selection unchanged.

Resolve the policy, reviewer, sandbox and permission profile together for the target thread. Track the actual outgoing overrides from every path, including permission recovery, before dispatch. Preserve the existing permission recovery flow. Explicitly accepted server-reported permissions remain scoped to the matching thread and confirmed scope while unchanged. Recovery does not change or save the picker selection. Never adopt wider permissions automatically. Full access still requires explicit confirmation. Recheck ownership and selection before dispatch. Chat retains its read-only preset.

## Verification

Cover switching Ask and Custom in both directions and assert the next turn’s full permission tuple. Verify new and unrecorded threads, restart and reconnect, owner and target changes, lexical path normalization, missing identity, concurrent writers, corrupt and future records, archive and confirmed deletion. Exercise Full access confirmation, cancellation, unavailable profiles, failed creation and stale asynchronous results. Check the picker and next-turn policy in Visual Studio.
