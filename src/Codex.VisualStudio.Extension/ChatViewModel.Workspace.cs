using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private IDisposable? workspaceSubscription;
    private WorkspaceIdentity? observedWorkspace;
    private long workspaceRevision;
    private long appliedWorkspaceRevision;
    private long lastWorkspaceClose;
    private readonly object workspaceNoticeGate = new();
    private string? announcedWorkspacePath;
    private long announcedAt;

    private bool WorkspaceChanging => Interlocked.Read(ref workspaceRevision) != Interlocked.Read(ref appliedWorkspaceRevision);

    private void StartWorkspaceWatch()
    {
        try
        {
            CancellationToken token = lifetime.Token;
            workspaceSubscription = workspaceDirectoryResolver.WatchWorkspace(path => OnWorkspaceChanged(path, token));
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Workspace notifications unavailable, using workspace queries", ex);
        }
        _ = WatchWorkspaceAsync(lifetime.Token);
    }

    private void OnWorkspaceChanged(string? path, CancellationToken token)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        path = string.IsNullOrWhiteSpace(path) ? null : path;
        // Only a close followed by reopening the same path starts a new session.
        // Ignore duplicate notifications before they can interrupt an in-flight send.
        long revision;
        lock (workspaceNoticeGate)
        {
            if (IsDuplicateWorkspace(path))
            {
                return;
            }
            revision = BeginWorkspaceChange(path);
        }
        _ = RefreshWorkspaceAsync(revision, path is null, token);
    }

    // Compare against the pending announcement so duplicate opens cannot restart
    // the refresh or its discovery timeout. A close still separates two opens.
    private bool IsDuplicateWorkspace(string? path)
        => path is not null && string.Equals(
            path, WorkspaceChanging ? announcedWorkspacePath : observedWorkspace?.Path, StringComparison.OrdinalIgnoreCase);

    private long BeginWorkspaceChange(string? path)
    {
        // Callers hold workspaceNoticeGate so the duplicate check and revision advance are atomic.
        long revision = Interlocked.Increment(ref workspaceRevision);
        announcedWorkspacePath = path;
        announcedAt = Environment.TickCount64;
        if (path is null)
        {
            lastWorkspaceClose = revision;
        }
        return revision;
    }

    private static bool IsSolutionFile(string path)
        => path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase);

    private async Task WatchWorkspaceAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            long revision = Interlocked.Read(ref workspaceRevision);
            WorkspaceIdentity? current = observedWorkspace;
            if (workspaceSubscription is null || current is null || WorkspaceChanging || !IsSolutionFile(current.Path))
            {
                await RefreshWorkspaceAsync(revision, false, token).ConfigureAwait(false);
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task RefreshWorkspaceAsync(long revision, bool closing, CancellationToken token)
    {
        try
        {
            await profileOperationGate.ExecuteAsync(async () =>
            {
                if (revision != Interlocked.Read(ref workspaceRevision))
                {
                    return;
                }

                WorkspaceIdentity? workspace = closing ? null
                    : await workspaceDirectoryResolver.GetWorkspaceIdentityAsync(
                        token, WorkspaceChanging ? announcedWorkspacePath : observedWorkspace?.Path).ConfigureAwait(false);
                if (revision != Interlocked.Read(ref workspaceRevision))
                {
                    return;
                }

                if (!closing && WorkspaceChanging && !string.IsNullOrWhiteSpace(announcedWorkspacePath)
                    && !string.Equals(announcedWorkspacePath, workspace?.Path, StringComparison.OrdinalIgnoreCase))
                {
                    // During load the query service can still return the preceding workspace.
                    // A cancelled open may never produce a matching event. Detach the old
                    // session before allowing fresh discovery, never reuse its conversation.
                    if (Environment.TickCount64 - Interlocked.Read(ref announcedAt) < 10000)
                    {
                        return;
                    }
                    workspace = null;
                }

                await ApplyWorkspaceUnderGateAsync(workspace, revision).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Workspace change could not be applied", ex);
        }
    }

    internal async Task ObserveWorkspaceAsync(WorkspaceIdentity? workspace, long? expectedRevision = null)
    {
        long revision;
        lock (workspaceNoticeGate)
        {
            if (IsDuplicateWorkspace(workspace?.Path) || (expectedRevision is not null && expectedRevision != workspaceRevision))
            {
                return;
            }
            revision = BeginWorkspaceChange(workspace?.Path);
        }
        await profileOperationGate.ExecuteAsync(
            () => ApplyWorkspaceUnderGateAsync(workspace, revision), lifetime.Token).ConfigureAwait(false);
    }

    private async Task ApplyWorkspaceUnderGateAsync(WorkspaceIdentity? workspace, long revision)
    {
        if (revision != Interlocked.Read(ref workspaceRevision))
        {
            return;
        }

        bool changed = !string.Equals(workspace?.Path, observedWorkspace?.Path, StringComparison.OrdinalIgnoreCase)
            || Interlocked.Read(ref lastWorkspaceClose) > Interlocked.Read(ref appliedWorkspaceRevision);
        if (changed)
        {
            if (!WorkspaceChanging)
            {
                // Discovery by polling must also fence sends made during the reconnect.
                lock (workspaceNoticeGate)
                {
                    if (revision != workspaceRevision)
                    {
                        return;
                    }
                    revision = BeginWorkspaceChange(workspace?.Path);
                }
            }
            if (observedWorkspace is not null || workingDirectory is not null || Status.State != WorkerConnectionState.Disconnected)
            {
                IWorkerBridge previous = bridge;
                await OnUiAsync(() =>
                {
                    recoveryCancellation?.Cancel();
                    IsRecovering = false;
                    UnsubscribeBridge(previous);
                    bridge = bridgeFactory();
                    SubscribeBridge(bridge);
                    workingDirectory = null;
                    // Status clears the transcript itself when the worker had an owner.
                    bool ownerWillChange = observedStatePartitionFingerprint is not null || observedOwnerGeneration != 0;
                    Status = new WorkerStatus { State = WorkerConnectionState.Disconnected };
                    if (!ownerWillChange)
                    {
                        ClearOwnerScopedState();
                    }

                    // This is a new workspace, not recovery of the retired connection.
                    // Its queued commands must neither replay nor hold the next workspace.
                    lock (permissionRecoveryGate)
                    {
                        permissionRecoverySnapshot = null;
                        pendingRecoveryOwner = null;
                        lastConfirmedRecoveryOwner = null;
                        permissionEvidence = null;
                        permissionEvidenceOwner = null;
                        permissionEvidenceConflict = false;
                        permissionEvidenceDispatchFences.Clear();
                        permissionEvidenceResumeGuards.Clear();
                        NotifyPermissionRecoveryChanged();
                    }
                }).ConfigureAwait(false);
                await ObserveBridgeDisposalAsync(previous.DisposeAsync()).ConfigureAwait(false);
            }

            observedWorkspace = null;
            // Connect loads the first history page before the workspace can be adopted.
            await OnUiAsync(() =>
            {
                CurrentSolutionPath = workspace is not null
                    && !string.Equals(workspace.Path, workspace.Directory, StringComparison.OrdinalIgnoreCase)
                        ? workspace.Path : null;
                ResetThreadListScope();
            }).ConfigureAwait(false);
            if (workspace is not null && revision == Interlocked.Read(ref workspaceRevision))
            {
                await ConnectWithDirectoryUnderGateAsync(workspace.Directory, reloadThreads: true).ConfigureAwait(false);
                observedWorkspace = workspace;
            }
        }

        if (revision == Interlocked.Read(ref workspaceRevision) && WorkspaceChanging)
        {
            Interlocked.Exchange(ref appliedWorkspaceRevision, revision);
            await OnUiAsync(RaiseCommandStates).ConfigureAwait(false);
            if (IsHistoryOpen && IsConnectedState(Status.State) && !WorkspaceChanging)
            {
                // Reuse Ready lookups, or replace an in-flight lookup retired by the switch.
                _ = RefreshThreadListScopesAsync();
                _ = LoadThreadSectionsAsync();
            }
        }
    }

    private async Task<bool> VerifyWorkspaceForSendAsync()
    {
        long revision = Interlocked.Read(ref workspaceRevision);
        if (WorkspaceChanging)
        {
            return false;
        }
        if (extensibility is null)
        {
            return true;
        }

        try
        {
            WorkspaceIdentity? current = await workspaceDirectoryResolver.GetWorkspaceIdentityAsync(
                lifetime.Token, observedWorkspace?.Path).ConfigureAwait(false);
            if (revision != Interlocked.Read(ref workspaceRevision))
            {
                return false;
            }
            if (string.Equals(current?.Path, observedWorkspace?.Path, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // A project can open before the shell delivers its workspace notification.
            bool firstConnection = revision == 0 && workingDirectory is null && SelectedThread is null;
            await ObserveWorkspaceAsync(current, revision).ConfigureAwait(false);
            if (firstConnection && !WorkspaceChanging && current == observedWorkspace && Status.State == WorkerConnectionState.Ready)
            {
                return true;
            }
            await ShowSlashStatusAsync("The workspace changed. Review the new conversation before sending.").ConfigureAwait(false);
        }
        catch (Exception ex) when (!lifetime.IsCancellationRequested)
        {
            ExtensionDiagnostics.Write("Cannot verify the current workspace before sending", ex);
            await ShowSlashFailureAsync("The workspace could not be verified. Try again after loading finishes.").ConfigureAwait(false);
        }
        return false;
    }
}
