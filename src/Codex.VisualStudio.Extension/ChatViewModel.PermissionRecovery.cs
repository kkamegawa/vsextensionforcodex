using System.Runtime.Serialization;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private object permissionRecoveryGate => threadApprovalSelectionGate;
    private PermissionRecoveryState permissionRecovery = new();
    private PermissionRecoverySnapshot? permissionRecoverySnapshot;
    private string? lastConfirmedRecoveryOwner;
    private (OwnerSnapshot Owner, string Identity)? pendingRecoveryOwner;
    private OwnerSnapshot? permissionEvidenceOwner;
    private EffectiveApprovalState? permissionEvidence;
    private bool permissionEvidenceConflict;
    private readonly Dictionary<string, PermissionEvidenceDispatchFence> permissionEvidenceDispatchFences = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PermissionEvidenceResumeGuard> permissionEvidenceResumeGuards = new(StringComparer.Ordinal);
    private long permissionEvidenceDispatchSequence;

    private sealed class PermissionEvidenceDispatchFence(OwnerSnapshot owner, long baselineRevision, long sequence)
    {
        internal OwnerSnapshot Owner { get; } = owner;

        internal long BaselineRevision { get; } = baselineRevision;

        internal long Sequence { get; } = sequence;
    }

    private sealed class PermissionEvidenceResumeGuard(OwnerSnapshot owner, long sequence, EffectiveApprovalState evidence)
    {
        internal OwnerSnapshot Owner { get; } = owner;

        internal long Sequence { get; } = sequence;

        internal EffectiveApprovalState Evidence { get; set; } = evidence;
    }

    private bool HasPermissionRecoverySnapshot
    {
        get
        {
            lock (permissionRecoveryGate)
            {
                return permissionRecoverySnapshot is not null;
            }
        }
    }

    private bool HasPermissionRecoverySnapshotOrHold(string? threadId)
    {
        lock (permissionRecoveryGate)
        {
            return permissionRecoverySnapshot is not null || permissionRecovery.IsHeld(threadId);
        }
    }

    private bool IsPermissionRecoveryHeld(string? threadId)
    {
        lock (permissionRecoveryGate)
        {
            return permissionRecovery.IsHeld(threadId);
        }
    }

    private bool HasPendingPermissionRecoveryChanges
    {
        get
        {
            lock (permissionRecoveryGate)
            {
                return permissionRecovery.HasHolds || permissionRecovery.HasPendingChanges;
            }
        }
    }

    private static bool SamePermissionEvidence(EffectiveApprovalState left, EffectiveApprovalState right)
        => left.IsConfirmed == right.IsConfirmed
            && string.Equals(left.ScopeFingerprint, right.ScopeFingerprint, StringComparison.Ordinal)
            && string.Equals(left.WorkspaceRoot, right.WorkspaceRoot, StringComparison.Ordinal)
            && left.WritableRoots.SequenceEqual(right.WritableRoots, StringComparer.Ordinal)
            && string.Equals(left.ApprovalPolicy, right.ApprovalPolicy, StringComparison.Ordinal)
            && string.Equals(left.ApprovalPolicyDetails, right.ApprovalPolicyDetails, StringComparison.Ordinal)
            && string.Equals(left.ApprovalsReviewer, right.ApprovalsReviewer, StringComparison.Ordinal)
            && string.Equals(left.SandboxMode, right.SandboxMode, StringComparison.Ordinal)
            && string.Equals(left.SandboxPolicyDetails, right.SandboxPolicyDetails, StringComparison.Ordinal)
            && string.Equals(left.ActivePermissionProfile, right.ActivePermissionProfile, StringComparison.Ordinal);

    // Resume replies and status notifications can arrive in either order. Revisions are scoped
    // to the current owner, so evidence from a retired connection cannot win this comparison.
    private void ApplyPermissionEvidence(
        ThreadSummary thread,
        EffectiveApprovalState? incoming,
        bool isResume,
        long resumeDispatchSequence = 0)
    {
        lock (permissionRecoveryGate)
        {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        bool ownerChanged = permissionEvidenceOwner != owner;
        if (ownerChanged || !string.Equals(permissionEvidence?.ThreadId, thread.Id, StringComparison.Ordinal))
        {
            if (ownerChanged)
            {
                permissionEvidenceDispatchFences.Clear();
                permissionEvidenceResumeGuards.Clear();
            }
            permissionEvidenceOwner = owner;
            permissionEvidence = null;
            permissionEvidenceConflict = false;
        }

        if (incoming is null || incoming.WritableRoots is null || !string.Equals(incoming.ThreadId, thread.Id, StringComparison.Ordinal))
        {
            if (isResume)
            {
                // A normal join may have no permission snapshot on older peers. Only an
                // existing uncertain operation needs an explicit permission review.
                if (permissionRecovery.IsHeld(thread.Id))
                {
                    permissionRecovery.Hold(thread.Id);
                }
                permissionEvidenceConflict = true;
                thread.EffectiveApprovalState = new EffectiveApprovalState { ThreadId = thread.Id };
                NotifyPermissionRecoveryChanged();
            }
            return;
        }

        if (incoming.IsDispatchFence)
        {
            if (!permissionEvidenceDispatchFences.ContainsKey(thread.Id)
                && permissionEvidenceResumeGuards.TryGetValue(thread.Id, out PermissionEvidenceResumeGuard? resumedGuard)
                && resumedGuard.Owner == owner
                && resumedGuard.Evidence.Revision > 0
                && incoming.Revision > 0
                && incoming.Revision <= resumedGuard.Evidence.Revision)
            {
                // A fence notification can be delayed behind a later, correlated resume reply.
                // Its Worker revision was assigned at dispatch, so it must not replace newer evidence.
                // Keep the current state intact, including an unknown state caused by later conflicting evidence.
                return;
            }

            if (!permissionEvidenceDispatchFences.TryGetValue(thread.Id, out PermissionEvidenceDispatchFence? dispatchFence)
                || dispatchFence.Owner != owner)
            {
                dispatchFence = new PermissionEvidenceDispatchFence(
                    owner, Math.Max(0, incoming.Revision), Interlocked.Increment(ref permissionEvidenceDispatchSequence));
                permissionEvidenceDispatchFences[thread.Id] = dispatchFence;
            }
            var unknown = new EffectiveApprovalState
            {
                ThreadId = thread.Id,
                Revision = Math.Max(dispatchFence.BaselineRevision, incoming.Revision),
                IsDispatchFence = true,
            };
            thread.EffectiveApprovalState = unknown;
            permissionEvidenceOwner = owner;
            permissionEvidence = unknown;
            permissionEvidenceConflict = false;
            NotifyPermissionRecoveryChanged();
            return;
        }

        if (!isResume
            && permissionEvidenceResumeGuards.TryGetValue(thread.Id, out PermissionEvidenceResumeGuard? confirmedResumeGuard)
            && confirmedResumeGuard.Owner == owner)
        {
            if (incoming.Revision > 0
                && confirmedResumeGuard.Evidence.Revision > 0
                && incoming.Revision < confirmedResumeGuard.Evidence.Revision)
            {
                // Older uncorrelated settings evidence cannot supersede a confirmed resume.
                return;
            }

            if (SamePermissionEvidence(confirmedResumeGuard.Evidence, incoming))
            {
                if (incoming.IsConfirmed && incoming.Revision > confirmedResumeGuard.Evidence.Revision)
                {
                    confirmedResumeGuard.Evidence = incoming;
                }
            }
            else
            {
                // An uncorrelated settings notification may have been queued before the resume and
                // delivered afterward. Do not let that notification replace confirmed resume evidence.
                var unknown = new EffectiveApprovalState
                {
                    ThreadId = thread.Id,
                    Revision = Math.Max(confirmedResumeGuard.Evidence.Revision, incoming.Revision),
                };
                thread.EffectiveApprovalState = unknown;
                permissionEvidenceOwner = owner;
                permissionEvidence = unknown;
                permissionEvidenceConflict = false;
                NotifyPermissionRecoveryChanged();
                return;
            }
        }

        long acceptedDispatchSequence = 0;
        if (permissionEvidenceDispatchFences.TryGetValue(thread.Id, out PermissionEvidenceDispatchFence? activeDispatchFence))
        {
            bool resumedAfterDispatch = incoming.IsConfirmed && isResume
                && resumeDispatchSequence == activeDispatchFence.Sequence
                && !permissionRecovery.HasPendingChanges;
            if (!resumedAfterDispatch)
            {
                var unknown = new EffectiveApprovalState
                {
                    ThreadId = thread.Id,
                    Revision = activeDispatchFence.BaselineRevision,
                };
                thread.EffectiveApprovalState = unknown;
                permissionEvidenceOwner = owner;
                permissionEvidence = unknown;
                permissionEvidenceConflict = false;
                NotifyPermissionRecoveryChanged();
                return;
            }

            acceptedDispatchSequence = activeDispatchFence.Sequence;
            permissionEvidenceDispatchFences.Remove(thread.Id);
            permissionEvidence = null;
            permissionEvidenceConflict = false;
        }

        if (isResume
            && permissionEvidenceResumeGuards.TryGetValue(thread.Id, out PermissionEvidenceResumeGuard? existingResumeGuard)
            && existingResumeGuard.Owner == owner
            && resumeDispatchSequence == existingResumeGuard.Sequence)
        {
            acceptedDispatchSequence = existingResumeGuard.Sequence;
        }

        EffectiveApprovalState? current = permissionEvidence;
        if (current is not null && incoming.Revision > 0 && current.Revision > 0
            && incoming.Revision < current.Revision)
        {
            thread.EffectiveApprovalState = permissionEvidenceConflict
                ? new EffectiveApprovalState { ThreadId = thread.Id, Revision = current.Revision }
                : current;
            return;
        }

        bool newer = current is not null && incoming.Revision > 0 && current.Revision > 0
            && incoming.Revision > current.Revision;
        bool confirmedResume = isResume && incoming.IsConfirmed
            && (current is null || newer || current.Revision == 0 || SamePermissionEvidence(current, incoming));
        if (confirmedResume)
        {
            // A fresh resume can resolve conflicting unversioned evidence.
            permissionEvidence = current is { Revision: > 0 } && incoming.Revision == 0 ? current : incoming;
            permissionEvidenceConflict = false;
            if (acceptedDispatchSequence > 0 && permissionEvidence is { IsConfirmed: true } confirmedEvidence)
            {
                permissionEvidenceResumeGuards[thread.Id] = new PermissionEvidenceResumeGuard(
                    owner, acceptedDispatchSequence, confirmedEvidence);
            }
        }

        if (!confirmedResume && current is not null && !newer && !SamePermissionEvidence(current, incoming))
        {
            permissionEvidenceConflict = true;
        }
        else if (newer)
        {
            permissionEvidenceConflict = false;
        }

        if (current is null || newer || current.Revision == 0 && incoming.Revision > 0)
        {
            permissionEvidence = incoming;
        }

        if (permissionEvidenceConflict)
        {
            permissionRecovery.Hold(thread.Id);
            thread.EffectiveApprovalState = new EffectiveApprovalState { ThreadId = thread.Id, Revision = incoming.Revision };
            NotifyPermissionRecoveryChanged();
        }
        else
        {
            thread.EffectiveApprovalState = confirmedResume ? permissionEvidence : incoming;
        }
        }
    }

    private void InvalidatePermissionEvidenceForDispatch(StartTurnRequest request)
    {
        lock (permissionRecoveryGate)
        {
            if (request.ApprovalPolicy is null && request.ApprovalsReviewer is null
                && request.SandboxMode is null && request.Permissions is null)
            {
                return;
            }

            OwnerSnapshot owner = CaptureOwnerSnapshot();
            if (permissionEvidenceOwner != owner)
            {
                permissionEvidenceDispatchFences.Clear();
                permissionEvidenceResumeGuards.Clear();
            }
            permissionEvidenceResumeGuards.Remove(request.ThreadId);
            EffectiveApprovalState? previous = GetSelectedEffectivePermissions();
            long baselineRevision = string.Equals(previous?.ThreadId, request.ThreadId, StringComparison.Ordinal)
                ? previous?.Revision ?? 0 : 0;
            var unknown = new EffectiveApprovalState { ThreadId = request.ThreadId, Revision = baselineRevision };
            var dispatchFence = new PermissionEvidenceDispatchFence(
                owner, baselineRevision, Interlocked.Increment(ref permissionEvidenceDispatchSequence));
            permissionEvidenceDispatchFences[request.ThreadId] = dispatchFence;
            permissionEvidenceOwner = owner;
            permissionEvidence = unknown;
            permissionEvidenceConflict = false;

            if (SelectedThread is { } selected && string.Equals(selected.Id, request.ThreadId, StringComparison.Ordinal))
            {
                selected.EffectiveApprovalState = unknown;
            }
            if (string.Equals(Status.ThreadId, request.ThreadId, StringComparison.Ordinal))
            {
                Status.EffectiveApprovalState = unknown;
            }

            OnPropertyChanged(nameof(EffectiveApprovalModeText));
            NotifyPermissionRecoveryChanged();
        }
    }

    private long CapturePermissionEvidenceResumeFence(string threadId)
    {
        lock (permissionRecoveryGate)
        {
            if (permissionRecovery.HasPendingChanges)
            {
                return 0;
            }

            return permissionEvidenceDispatchFences.TryGetValue(threadId, out PermissionEvidenceDispatchFence? fence)
                && fence.Owner == CaptureOwnerSnapshot()
                ? fence.Sequence
                : permissionEvidenceResumeGuards.TryGetValue(threadId, out PermissionEvidenceResumeGuard? guard)
                    && guard.Owner == CaptureOwnerSnapshot() ? guard.Sequence : 0;
        }
    }

    private bool IsPermissionEvidenceUnconfirmedAfterDispatch(string? threadId)
    {
        lock (permissionRecoveryGate)
        {
            if (threadId is null)
            {
                return false;
            }

            bool hasCurrentFence = permissionEvidenceDispatchFences.TryGetValue(threadId, out PermissionEvidenceDispatchFence? fence)
                && fence.Owner == CaptureOwnerSnapshot();
            bool hasWorkerFence = SelectedThread is { } selected
                && string.Equals(selected.Id, threadId, StringComparison.Ordinal)
                && selected.EffectiveApprovalState is { IsDispatchFence: true };
            return hasCurrentFence || hasWorkerFence;
        }
    }

    private sealed record PermissionRecoverySnapshot(
        string? Owner, string? Root, string? Profile, string? ProfileFingerprint, bool Experimental,
        PermissionRecoveryState State, IReadOnlyDictionary<string, SlashCommandInvocation[]> Queues);

    [DataMember]
    public bool HasPermissionRecoveryHold
    {
        get
        {
            lock (permissionRecoveryGate)
            {
                return permissionRecoverySnapshot is not null || permissionRecovery.IsHeld(SelectedThread?.Id);
            }
        }
    }

    [DataMember]
    public string PermissionRecoveryText
    {
        get
        {
            lock (permissionRecoveryGate)
            {
                if (permissionRecoverySnapshot is not null)
                {
                    return "Queued input is held until the original account and connection are verified and the queues can be restored. Discard held commands to continue without them.";
                }

                EffectiveApprovalState? effective = GetSelectedEffectivePermissions();
                if (!PermissionRecoveryState.IsConfirmedFor(SelectedThread?.Id ?? string.Empty, effective))
                {
                    return "Permissions could not be confirmed. Refresh permissions before continuing. Uncertain messages will not be resent.";
                }

                string root = ToSafeHeaderText(effective!.WorkspaceRoot);
                string roots = string.Join(", ", effective.WritableRoots.Select(ToSafeHeaderText));
                string details = string.IsNullOrEmpty(effective.ApprovalPolicyDetails)
                    ? string.Empty : $" ({ToSafeHeaderText(effective.ApprovalPolicyDetails)})";
                if (!string.IsNullOrEmpty(effective.SandboxPolicyDetails))
                {
                    details += $" ({ToSafeHeaderText(effective.SandboxPolicyDetails)})";
                }

                return $"Queued input is held. Reported permissions: {EffectiveApprovalModeText}{details}. "
                    + $"Workspace: {root}. Writable roots: {(roots.Length == 0 ? "none reported" : roots)}. "
                    + "Review these permissions before continuing. Uncertain messages will not be resent.";
            }
        }
    }

    [DataMember]
    public AsyncCommand UseReportedPermissionsCommand { get; private set; } = null!;

    [DataMember]
    public AsyncCommand RefreshPermissionRecoveryCommand { get; private set; } = null!;

    [DataMember]
    public AsyncCommand DiscardPermissionRecoveryCommand { get; private set; } = null!;

    private void InitializePermissionRecoveryCommands()
    {
        UseReportedPermissionsCommand = new AsyncCommand(UseReportedPermissionsAsync, CanUseReportedPermissions);
        RefreshPermissionRecoveryCommand = new AsyncCommand(RefreshPermissionRecoveryAsync, CanRefreshPermissionRecovery);
        DiscardPermissionRecoveryCommand = new AsyncCommand(DiscardPermissionRecoveryAsync, () => HasPermissionRecoveryHold);
    }

    private EffectiveApprovalState? GetSelectedEffectivePermissions()
    {
        if (SelectedThread is not { } selected)
        {
            return null;
        }

        EffectiveApprovalState? selectedPermissions = selected.EffectiveApprovalState;
        if (string.Equals(selectedPermissions?.ThreadId, selected.Id, StringComparison.Ordinal))
        {
            return selectedPermissions;
        }

        return string.Equals(Status.ThreadId, selected.Id, StringComparison.Ordinal)
            && string.Equals(Status.EffectiveApprovalState?.ThreadId, selected.Id, StringComparison.Ordinal)
            ? Status.EffectiveApprovalState
            : null;
    }

    private bool CanUseReportedPermissions()
    {
        lock (permissionRecoveryGate)
        {
            return permissionRecoverySnapshot is null && IsThreadJoined && !IsRecovering
                && !isHistoryLoading && !IsHistoryStale && Status.State == WorkerConnectionState.Ready
                && SelectedThread is { } thread && permissionRecovery.IsHeld(thread.Id)
                && PermissionRecoveryState.IsConfirmedFor(thread.Id, GetSelectedEffectivePermissions())
                && !string.IsNullOrWhiteSpace(GetSelectedEffectivePermissions()?.ScopeFingerprint);
        }
    }

    private bool CanRefreshPermissionRecovery()
    {
        lock (permissionRecoveryGate)
        {
            return permissionRecoverySnapshot is null && SelectedThread is not null && IsThreadJoined
                && Status.State == WorkerConnectionState.Ready && !IsRecovering;
        }
    }

    private bool CanSendWithRecoveredPermissions(string? threadId)
    {
        lock (permissionRecoveryGate)
        {
            if (permissionRecoverySnapshot is not null)
            {
                return false;
            }

            if (threadId is null)
            {
                return true;
            }

            bool allowed = permissionRecovery.CanSend(threadId, GetSelectedEffectivePermissions());
            if (!allowed)
            {
                NotifyPermissionRecoveryChanged();
            }

            return allowed;
        }
    }

    private bool TryBeginPermissionRecovery(Guid operationId, string threadId, StartTurnRequest request)
    {
        lock (permissionRecoveryGate)
        {
            if (permissionRecoverySnapshot is not null || !permissionRecovery.CanSend(threadId, GetSelectedEffectivePermissions()))
            {
                if (permissionRecovery.IsHeld(threadId))
                {
                    NotifyPermissionRecoveryChanged();
                }

                return false;
            }

            permissionRecovery.Begin(operationId, threadId, request, GetSelectedEffectivePermissions());
            return true;
        }
    }

    private void EndPermissionRecovery(Guid operationId, bool outcomeUnknown)
    {
        lock (permissionRecoveryGate)
        {
            permissionRecovery.End(operationId, outcomeUnknown);
        }
    }

    private async Task<bool> CanSendWithRecoveredPermissionsAsync(string? threadId)
    {
        bool allowed = false;
        await OnUiAsync(() => allowed = CanSendWithRecoveredPermissions(threadId)).ConfigureAwait(false);
        return allowed;
    }

    private sealed record ReportedPermissionConfirmation(
        string? Scope, string? Policy, string? PolicyDetails, string? Reviewer,
        string? Sandbox, string? SandboxDetails, string? Profile)
    {
        internal static ReportedPermissionConfirmation From(EffectiveApprovalState state)
            => new(state.ScopeFingerprint, state.ApprovalPolicy, state.ApprovalPolicyDetails, state.ApprovalsReviewer,
                state.SandboxMode, state.SandboxPolicyDetails, state.ActivePermissionProfile);
    }

    private static bool RequiresReportedPermissionConfirmation(EffectiveApprovalState state)
    {
        bool knownProfile = string.IsNullOrWhiteSpace(state.ActivePermissionProfile)
            || state.ActivePermissionProfile is ":workspace" or ":read-only";
        bool knownPolicy = state.ApprovalPolicy is "untrusted" or "on-request" or "never" or "granular";
        bool knownSandbox = state.SandboxMode is "readOnly" or "workspaceWrite" or "externalSandbox" or "dangerFullAccess";
        return !knownProfile || !knownPolicy || !knownSandbox
            || string.Equals(state.SandboxMode, "dangerFullAccess", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(state.SandboxMode, "externalSandbox", StringComparison.OrdinalIgnoreCase)
                && string.Equals(state.ApprovalPolicy, "never", StringComparison.OrdinalIgnoreCase));
    }

    private async Task UseReportedPermissionsAsync()
    {
        ThreadSummary? thread;
        lock (permissionRecoveryGate)
        {
            thread = SelectedThread;
            if (thread is null)
            {
                return;
            }

            EffectiveApprovalState? effective = GetSelectedEffectivePermissions();
            if (effective is null || string.IsNullOrWhiteSpace(effective.ScopeFingerprint) || !CanUseReportedPermissions())
            {
                return;
            }

            if (RequiresReportedPermissionConfirmation(effective))
            {
                threadApprovalSelectionRevision++;
                ClearApprovalModeConfirmation();
                pendingReportedPermissionConfirmation = ReportedPermissionConfirmation.From(effective);
                BeginApprovalModeConfirmation(FindApprovalMode(ApprovalModeCatalog.FullAccessId)!, startsNewThread: false);
                ApprovalModeConfirmationText = "The reported permissions may allow broad access or operations without approval prompts. Use these permissions?";
                return;
            }

            if (!permissionRecovery.UseReported(thread.Id, effective))
            {
                return;
            }
        }

        NotifyPermissionRecoveryChanged();
        await DrainSlashQueuesAsync(thread.Id).ConfigureAwait(false);
    }

    private async Task RefreshPermissionRecoveryAsync()
    {
        if (WorkspaceChanging || SelectedThread is not { } thread || !IsThreadJoined || IsRecovering
            || Status.State != WorkerConnectionState.Ready || HasPermissionRecoverySnapshot)
        {
            return;
        }

        OwnerSnapshot owner = CaptureOwnerSnapshot();
        long revision = Interlocked.Read(ref workspaceRevision);
        long selection = Interlocked.Read(ref selectedThreadGeneration);
        IWorkerBridge source = bridge;
        bool StillJoined() => IsThreadJoined && IsCurrentJoin(owner, selection, revision, thread.Id);
        long resumeDispatchSequence = CapturePermissionEvidenceResumeFence(thread.Id);
        ThreadSummary? resumed = null;
        bool refreshed = await RunTrackedMutationAsync("Refresh conversation permissions", owner, async () =>
        {
            if (!StillJoined())
            {
                return;
            }
            resumed = await source.ResumeThreadAsync(StampOwner(new ResumeThreadRequest
            {
                ThreadId = thread.Id,
                ModelProviderId = thread.ModelProviderId,
                UserConfirmed = true,
            }, owner), lifetime.Token).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (!refreshed || resumed is null || resumed.Id != thread.Id || !StillJoined())
        {
            return;
        }

        await OnUiAsync(() =>
        {
            if (StillJoined())
            {
                ApplyPermissionEvidence(thread, resumed.EffectiveApprovalState, isResume: true, resumeDispatchSequence);
            }
        }).ConfigureAwait(false);
        if (!StillJoined())
        {
            return;
        }

        await ReadSelectedThreadHistoryAsync(thread, "Conversation history reconciled.", replaceTranscript: true, ownerFence: owner).ConfigureAwait(false);
        if (StillJoined())
        {
            await OnUiAsync(() => ReconcilePermissionRecovery(thread.Id, owner)).ConfigureAwait(false);
            await DrainSlashQueuesAsync(thread.Id).ConfigureAwait(false);
        }
    }

    private Task DiscardPermissionRecoveryAsync()
    {
        lock (permissionRecoveryGate)
        {
        var discarded = new HashSet<string>(permissionRecovery.DiscardHolds(), StringComparer.Ordinal);
        if (permissionRecoverySnapshot is { } snapshot)
        {
            discarded.UnionWith(snapshot.State.DiscardHolds());
            permissionRecoverySnapshot = null;
        }

        foreach (string threadId in discarded)
        {
            slashCommandCoordinator.CancelThread(threadId);
        }

        string? evidenceThread = permissionEvidence?.ThreadId ?? SelectedThread?.Id;
        if (evidenceThread is not null && discarded.Contains(evidenceThread))
        {
            permissionEvidenceConflict = false;
            permissionEvidence = null;
            permissionEvidenceOwner = null;
        }

        NotifyPermissionRecoveryChanged();
        return Task.CompletedTask;
        }
    }

    private async Task RefreshPermissionRecoveryOwnerAsync(OwnerSnapshot owner)
    {
        long revision = Interlocked.Read(ref accountStatusUpdateRevision);
        Interlocked.Increment(ref catalogAccountReadPendingCount);
        try
        {
            AccountStatus account = await bridge.GetAccountStatusAsync(lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner) && IsConnectedState(Status.State))
                {
                    UpdateAccountIfRevision(account, revision);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Permission recovery account verification failed", ex);
        }
        finally
        {
            Interlocked.Decrement(ref catalogAccountReadPendingCount);
        }
    }

    private void CapturePermissionRecoveryOnDisconnect()
    {
        lock (permissionRecoveryGate)
        {
        pendingRecoveryOwner = null;
        permissionRecovery.Disconnected();
        if (pendingApprovalMode is not null && SelectedThread is { } selected)
        {
            permissionRecovery.Hold(selected.Id);
            ClearApprovalModeConfirmation();
        }

        if (!permissionRecovery.HasHolds || permissionRecoverySnapshot is not null)
        {
            return;
        }

        string? profileFingerprint = settings.RemoteProfiles.FirstOrDefault(profile =>
            string.Equals(profile.Name, connectedProfileName, StringComparison.Ordinal))?.ComputeFingerprint();
        permissionRecoverySnapshot = new PermissionRecoverySnapshot(
            lastConfirmedRecoveryOwner, workingDirectory, connectedProfileName, profileFingerprint,
            settings.ExperimentalApiEnabled, permissionRecovery, slashCommandCoordinator.TakeForRecovery());
        permissionRecovery = new PermissionRecoveryState();
        NotifyPermissionRecoveryChanged();
        }
    }

    private void TryRestorePermissionRecovery(AccountStatus account)
    {
        lock (permissionRecoveryGate)
        {
        if (account.State == AccountState.SignedOut)
        {
            if (permissionRecovery.HasHolds || permissionRecovery.HasPendingChanges || pendingApprovalMode is not null)
            {
                CapturePermissionRecoveryOnDisconnect();
            }
            pendingRecoveryOwner = null;
            lastConfirmedRecoveryOwner = null;
            NotifyPermissionRecoveryChanged();
            return;
        }

        if (account.State != AccountState.SignedIn)
        {
            pendingRecoveryOwner = null;
            return;
        }

        if (!IsConnectedState(Status.State))
        {
            // Account evidence must be obtained after this connection becomes ready.
            pendingRecoveryOwner = null;
            return;
        }

        if (string.IsNullOrWhiteSpace(account.RecoveryOwnerIdentity))
        {
            // A signed-in status without an owner cannot authorize replay of existing input.
            if (permissionRecovery.HasHolds || permissionRecovery.HasPendingChanges || pendingApprovalMode is not null)
            {
                CapturePermissionRecoveryOnDisconnect();
            }

            pendingRecoveryOwner = null;
            lastConfirmedRecoveryOwner = null;
            NotifyPermissionRecoveryChanged();
            return;
        }

        if (!string.Equals(lastConfirmedRecoveryOwner, account.RecoveryOwnerIdentity, StringComparison.Ordinal)
            && (permissionRecovery.HasHolds || permissionRecovery.HasPendingChanges || pendingApprovalMode is not null))
        {
            CapturePermissionRecoveryOnDisconnect();
        }

        pendingRecoveryOwner = (CaptureOwnerSnapshot(), account.RecoveryOwnerIdentity);
        lastConfirmedRecoveryOwner = account.RecoveryOwnerIdentity;
        RestorePermissionRecoveryForReadyConnection();
        }
    }

    private void RestorePermissionRecoveryForReadyConnection()
    {
        lock (permissionRecoveryGate)
        {
        if (permissionRecoverySnapshot is not { } snapshot
            || Status.State is not (WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval))
        {
            return;
        }

        bool targetMatches = IsRecoveryTargetValid(snapshot.Root ?? string.Empty, snapshot.Profile, snapshot.ProfileFingerprint, snapshot.Experimental);
        string? verifiedOwner = pendingRecoveryOwner is { } verified && IsCurrentOwner(verified.Owner)
            ? verified.Identity : null;
        if (!PermissionRecoveryState.CanRestoreOwner(snapshot.Owner, verifiedOwner, targetMatches))
        {
            // Keep unverified input quarantined until the original owner returns or it is explicitly discarded.
            NotifyPermissionRecoveryChanged();
            return;
        }

        if (!slashCommandCoordinator.TryRestoreAfterRecovery(snapshot.Queues))
        {
            NotifyPermissionRecoveryChanged();
            return;
        }

        permissionRecovery = snapshot.State;
        permissionRecoverySnapshot = null;
        NotifyPermissionRecoveryChanged();
        }
    }

    private void ReconcilePermissionRecovery(string threadId, OwnerSnapshot owner)
    {
        lock (permissionRecoveryGate)
        {
        if (!IsCurrentOwner(owner) || !string.Equals(SelectedThread?.Id, threadId, StringComparison.Ordinal)
            || IsHistoryStale || isHistoryLoading)
        {
            return;
        }

        permissionRecovery.Reconcile(threadId, GetSelectedEffectivePermissions());
        NotifyPermissionRecoveryChanged();
        }
    }

    private void NotifyPermissionRecoveryChanged()
    {
        OnPropertyChanged(nameof(HasPermissionRecoveryHold));
        OnPropertyChanged(nameof(PermissionRecoveryText));
        UseReportedPermissionsCommand?.RaiseCanExecuteChanged();
        RefreshPermissionRecoveryCommand?.RaiseCanExecuteChanged();
        DiscardPermissionRecoveryCommand?.RaiseCanExecuteChanged();
        RaiseCommandStates();
    }
}
