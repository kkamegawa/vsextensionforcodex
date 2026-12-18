using System.Runtime.Serialization;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private PermissionRecoveryState permissionRecovery = new();
    private PermissionRecoverySnapshot? permissionRecoverySnapshot;
    private string? lastConfirmedRecoveryOwner;
    private (OwnerSnapshot Owner, string Identity)? pendingRecoveryOwner;
    private OwnerSnapshot? permissionEvidenceOwner;
    private EffectiveApprovalState? permissionEvidence;
    private bool permissionEvidenceConflict;
    private bool permissionEvidenceMissing;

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
    private void ApplyPermissionEvidence(ThreadSummary thread, EffectiveApprovalState? incoming, bool isResume)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        if (permissionEvidenceOwner != owner || !string.Equals(permissionEvidence?.ThreadId, thread.Id, StringComparison.Ordinal))
        {
            permissionEvidenceOwner = owner;
            permissionEvidence = null;
            permissionEvidenceConflict = false;
            permissionEvidenceMissing = false;
        }

        if (incoming is null || !string.Equals(incoming.ThreadId, thread.Id, StringComparison.Ordinal))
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
                permissionEvidenceMissing = true;
                thread.EffectiveApprovalState = new EffectiveApprovalState { ThreadId = thread.Id };
                NotifyPermissionRecoveryChanged();
            }
            return;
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
        if (isResume && permissionEvidenceMissing && incoming.IsConfirmed
            && (current is null || newer || SamePermissionEvidence(current, incoming)))
        {
            permissionEvidenceConflict = false;
            permissionEvidenceMissing = false;
        }

        if (current is not null && !newer && !SamePermissionEvidence(current, incoming))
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
            thread.EffectiveApprovalState = incoming;
        }
    }

    private sealed record PermissionRecoverySnapshot(
        string? Owner, string? Root, string? Profile, string? ProfileFingerprint, bool Experimental,
        PermissionRecoveryState State, IReadOnlyDictionary<string, SlashCommandInvocation[]> Queues);

    [DataMember]
    public bool HasPermissionRecoveryHold
        => permissionRecoverySnapshot is not null || permissionRecovery.IsHeld(SelectedThread?.Id);

    [DataMember]
    public string PermissionRecoveryText
    {
        get
        {
            if (permissionRecoverySnapshot is not null)
            {
                return "Queued input is held until the original account and connection are verified. Discard held commands to continue with a different account or workspace.";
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

    [DataMember]
    public AsyncCommand UseReportedPermissionsCommand { get; private set; } = null!;

    [DataMember]
    public AsyncCommand RefreshPermissionRecoveryCommand { get; private set; } = null!;

    [DataMember]
    public AsyncCommand DiscardPermissionRecoveryCommand { get; private set; } = null!;

    private void InitializePermissionRecoveryCommands()
    {
        UseReportedPermissionsCommand = new AsyncCommand(UseReportedPermissionsAsync, CanUseReportedPermissions);
        RefreshPermissionRecoveryCommand = new AsyncCommand(RefreshPermissionRecoveryAsync,
            () => permissionRecoverySnapshot is null && SelectedThread is not null && IsThreadJoined
                && Status.State == WorkerConnectionState.Ready && !IsRecovering);
        DiscardPermissionRecoveryCommand = new AsyncCommand(DiscardPermissionRecoveryAsync, () => HasPermissionRecoveryHold);
    }

    private EffectiveApprovalState? GetSelectedEffectivePermissions()
    {
        if (SelectedThread is not { } selected)
        {
            return null;
        }

        EffectiveApprovalState? selectedPermissions = selected.EffectiveApprovalState;
        return string.Equals(selectedPermissions?.ThreadId, selected.Id, StringComparison.Ordinal)
            ? selectedPermissions : Status.EffectiveApprovalState;
    }

    private bool CanUseReportedPermissions()
        => permissionRecoverySnapshot is null && IsThreadJoined && !IsRecovering
            && !isHistoryLoading && !IsHistoryStale && Status.State == WorkerConnectionState.Ready
            && SelectedThread is { } thread && permissionRecovery.IsHeld(thread.Id)
            && PermissionRecoveryState.IsConfirmedFor(thread.Id, GetSelectedEffectivePermissions())
            && !string.IsNullOrWhiteSpace(GetSelectedEffectivePermissions()?.ScopeFingerprint);

    private bool CanSendWithRecoveredPermissions(string? threadId)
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

    private async Task<bool> CanSendWithRecoveredPermissionsAsync(string? threadId)
    {
        bool allowed = false;
        await OnUiAsync(() => allowed = CanSendWithRecoveredPermissions(threadId)).ConfigureAwait(false);
        return allowed;
    }

    private async Task UseReportedPermissionsAsync()
    {
        if (!CanUseReportedPermissions() || SelectedThread is not { } thread
            || !permissionRecovery.UseReported(thread.Id, GetSelectedEffectivePermissions()))
        {
            return;
        }

        NotifyPermissionRecoveryChanged();
        await DrainSlashQueuesAsync(thread.Id).ConfigureAwait(false);
    }

    private async Task RefreshPermissionRecoveryAsync()
    {
        if (SelectedThread is not { } thread || !IsThreadJoined || IsRecovering
            || Status.State != WorkerConnectionState.Ready || permissionRecoverySnapshot is not null)
        {
            return;
        }

        OwnerSnapshot owner = CaptureOwnerSnapshot();
        ThreadSummary? resumed = null;
        bool refreshed = await RunTrackedMutationAsync("Refresh conversation permissions", owner, async () =>
        {
            resumed = await bridge.ResumeThreadAsync(StampOwner(new ResumeThreadRequest
            {
                ThreadId = thread.Id,
                ModelProviderId = thread.ModelProviderId,
                UserConfirmed = true,
            }, owner), lifetime.Token).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (!refreshed || resumed is null || !IsCurrentOwner(owner)
            || !string.Equals(SelectedThread?.Id, thread.Id, StringComparison.Ordinal))
        {
            return;
        }

        await OnUiAsync(() =>
        {
            if (IsCurrentOwner(owner) && string.Equals(SelectedThread?.Id, thread.Id, StringComparison.Ordinal))
            {
                ApplyPermissionEvidence(thread, resumed.EffectiveApprovalState, isResume: true);
            }
        }).ConfigureAwait(false);
        await ReadSelectedThreadHistoryAsync(thread, "Conversation history reconciled.", replaceTranscript: true, ownerFence: owner).ConfigureAwait(false);
        await OnUiAsync(() => ReconcilePermissionRecovery(thread.Id, owner)).ConfigureAwait(false);
        await DrainSlashQueuesAsync(thread.Id).ConfigureAwait(false);
    }

    private Task DiscardPermissionRecoveryAsync()
    {
        permissionRecoverySnapshot = null;
        permissionRecovery = new PermissionRecoveryState();
        slashCommandCoordinator.CancelAll();
        NotifyPermissionRecoveryChanged();
        return Task.CompletedTask;
    }

    private void CapturePermissionRecoveryOnDisconnect()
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

    private void TryRestorePermissionRecovery(AccountStatus account)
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
            // A delayed account event from the retired connection cannot authorize recovery.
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

    private void RestorePermissionRecoveryForReadyConnection()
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

        permissionRecovery = snapshot.State;
        slashCommandCoordinator.RestoreAfterRecovery(snapshot.Queues);
        permissionRecoverySnapshot = null;
        NotifyPermissionRecoveryChanged();
    }

    private void ReconcilePermissionRecovery(string threadId, OwnerSnapshot owner)
    {
        if (!IsCurrentOwner(owner) || !string.Equals(SelectedThread?.Id, threadId, StringComparison.Ordinal)
            || IsHistoryStale || isHistoryLoading)
        {
            return;
        }

        permissionRecovery.Reconcile(threadId, GetSelectedEffectivePermissions());
        NotifyPermissionRecoveryChanged();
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
