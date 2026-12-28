using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private readonly IThreadApprovalSelectionStore threadApprovalSelectionStore;
    private readonly object threadApprovalSelectionGate = new();
    private readonly Lock threadApprovalOperationGate = new();
    private readonly Dictionary<string, string> explicitThreadApprovalSelections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> lastNonFullThreadApprovalSelections = new(StringComparer.Ordinal);
    private readonly HashSet<string> cleanApprovalThreads = new(StringComparer.Ordinal);
    private readonly HashSet<string> confirmedFullApprovalThreads = new(StringComparer.Ordinal);
    private readonly HashSet<string> deletedApprovalThreads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingThreadApprovalDeletion> pendingApprovalDeletions = new(StringComparer.Ordinal);
    private Task threadApprovalOperationTail = Task.CompletedTask;
    private CancellationTokenSource threadApprovalSession = new();
    private (OwnerSnapshot Owner, string Identity)? verifiedThreadApprovalOwner;
    private OwnerSnapshot? resolvedThreadApprovalAccountOwner;
    private (OwnerSnapshot Owner, AccountStatus Account)? pendingThreadApprovalAccount;
    private (OwnerSnapshot Owner, string ThreadId, long Generation, long Revision, string? ModeId, bool FullConfirmed, bool IsNewThread)? pendingThreadApprovalBinding;
    private (OwnerSnapshot Owner, string ThreadId, long Generation, long PreviousRevision, long Revision)? completedNewThreadApprovalBinding;
    private string? lastThreadApprovalIdentity;
    private string? threadlessApprovalSelection;
    private string? threadApprovalSelectionWarning;
    private string? unresolvedThreadApprovalModeId;
    private ReportedPermissionConfirmation? pendingReportedPermissionConfirmation;
    private OwnerSnapshot? permissionProfileCatalogOwner;
    private HashSet<string>? confirmedPermissionProfileIds;
    private long permissionProfileCatalogRequestSequence;
    private long acceptedPermissionProfileCatalogSequence;
    private long threadApprovalAccountRefreshSequence;
    private long threadApprovalSelectionRevision;
    private long userThreadApprovalSelectionRevision;
    private long threadApprovalSaveSequence;
    private long? pendingThreadApprovalSave;
    private bool threadApprovalSelectionLoading;
    private bool threadApprovalSelectionRequiresChoice;
    private ThreadApprovalConfirmationFence? threadApprovalConfirmationFence;

    private sealed record ThreadApprovalConfirmationFence(
        OwnerSnapshot Owner, string? ThreadId, long ThreadGeneration, long SelectionRevision);

    private sealed record PendingThreadApprovalDeletion(
        OwnerSnapshot Owner, ThreadApprovalSelectionKey? Scope, ThreadApprovalSelectionKey? Key, string? Identity)
    {
        internal bool InFlight { get; set; }
    }

    private sealed record ThreadApprovalDispatchFence(
        OwnerSnapshot Owner, string ThreadId, long ThreadGeneration, long SelectionRevision,
        bool IsChat, bool UsesReported);

    private string CurrentApprovalThreadKey => SelectedThread?.Id ?? string.Empty;

    private ThreadApprovalSelectionKey? GetThreadApprovalSelectionKey(string threadId)
    {
        ConnectionTargetSnapshot? target = Status.Target;
        string? identity = verifiedThreadApprovalOwner is { } verified && IsCurrentOwner(verified.Owner)
            && IsConnectedState(Status.State) ? verified.Identity : null;
        return ThreadApprovalSelectionKey.TryCreate(identity, target?.Kind, target?.Fingerprint, workingDirectory, threadId);
    }

    // Keep operations ordered without waiting for filesystem locks on the UI thread.
    private void QueueThreadApprovalOperation(Func<Task> operation)
    {
        lock (threadApprovalOperationGate)
        {
            Task previous = threadApprovalOperationTail;
            threadApprovalOperationTail = Task.Run(async () =>
            {
#pragma warning disable VSTHRD003 // The preceding task is this ViewModel's own ordered operation.
                await previous.ConfigureAwait(false);
#pragma warning restore VSTHRD003
                try
                {
                    await operation().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The owner session ended before the operation completed.
                }
                catch (Exception)
                {
                    ExtensionDiagnostics.Write("Thread approval selection operation failed.");
                }
            });
        }
    }

    internal async Task WaitForThreadApprovalOperationsAsync()
    {
        while (true)
        {
            Task current;
            lock (threadApprovalOperationGate)
            {
                current = threadApprovalOperationTail;
            }
#pragma warning disable VSTHRD003 // The task is this ViewModel's own ordered operation, used only by the test drain.
            await current.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            lock (threadApprovalOperationGate)
            {
                if (ReferenceEquals(current, threadApprovalOperationTail))
                {
                    return;
                }
            }
        }
    }

    private void ResetThreadApprovalSession(bool discardPendingDeletions = false)
    {
        lock (threadApprovalSelectionGate)
        {
            ResetThreadApprovalSessionCore(discardPendingDeletions);
        }
    }

    private void ResetThreadApprovalSessionCore(bool discardPendingDeletions)
    {
        CancellationTokenSource previous;
        bool modesChanged;
        lock (approvalModesGate)
        {
            previous = threadApprovalSession;
            threadApprovalSession = new CancellationTokenSource();
            resolvedThreadApprovalAccountOwner = null;
            verifiedThreadApprovalOwner = null;
            permissionProfileCatalogOwner = null;
            confirmedPermissionProfileIds = null;
            acceptedPermissionProfileCatalogSequence = 0;
            var modes = approvalModes;
            List<ApprovalModeOption> next = modes.ToList();
            next.RemoveAll(static mode => mode.Source is "PermissionProfile" or "Loading");
            modesChanged = PublishApprovalModesLocked(modes, next);
        }
        previous.Cancel();
        bool discarded = false;
        foreach ((string threadId, PendingThreadApprovalDeletion pending) in pendingApprovalDeletions.ToArray())
        {
            // An unverified key cannot safely be recovered across a connection boundary.
            if (discardPendingDeletions || pending.Key is null || pending.Identity is null)
            {
                pendingApprovalDeletions.Remove(threadId);
                discarded = true;
            }
        }
        if (discarded)
        {
            ShowSlashStatusOnUi("A deleted conversation's permission record could not be removed. The pending cleanup was discarded after the owner changed.");
        }
        deletedApprovalThreads.Clear();
        explicitThreadApprovalSelections.Clear();
        lastNonFullThreadApprovalSelections.Clear();
        cleanApprovalThreads.Clear();
        confirmedFullApprovalThreads.Clear();
        threadlessApprovalSelection = null;
        unresolvedThreadApprovalModeId = null;
        pendingThreadApprovalAccount = null;
        pendingThreadApprovalBinding = null;
        completedNewThreadApprovalBinding = null;
        lastThreadApprovalIdentity = null;
        pendingThreadApprovalSave = null;
        threadApprovalSelectionLoading = false;
        QueueThreadApprovalOperation(() =>
        {
            threadApprovalSelectionStore.ClearSession();
            previous.Dispose();
            return Task.CompletedTask;
        });
        threadApprovalSelectionRevision++;
        ClearApprovalModeConfirmation();
        if (modesChanged)
        {
            OnPropertyChanged(nameof(ApprovalModes));
        }
    }

    private bool IsThreadApprovalAccountResolved
        => resolvedThreadApprovalAccountOwner is { } owner && IsCurrentOwner(owner);

    private void OnThreadApprovalConnectionReady()
    {
        if (pendingThreadApprovalAccount is { } pending && IsCurrentOwner(pending.Owner))
        {
            pendingThreadApprovalAccount = null;
            if (OnThreadApprovalAccountChanged(pending.Account))
            {
                RefreshOriginHistory();
            }
        }
        else if (IsThreadApprovalAccountResolved)
        {
            RetryPendingThreadApprovalDeletions();
        }
        else
        {
            pendingThreadApprovalAccount = null;
            RefreshThreadApprovalSelection();
        }

        if (IsThreadApprovalAccountResolved)
        {
            _ = PopulatePermissionProfilesAsync();
        }
        else if (!announcementAccountRefreshRequired)
        {
            _ = RefreshThreadApprovalAccountAsync(CaptureOwnerSnapshot(), bridge);
        }
    }

    private async Task RefreshThreadApprovalAfterAnnouncementAsync()
    {
        try
        {
            OwnerSnapshot owner = CaptureOwnerSnapshot();
            IWorkerBridge source = bridge;
            await RefreshWorkspaceAnnouncementAccountAsync().ConfigureAwait(false);
            bool retry = false;
            await OnUiAsync(() =>
            {
                retry = ReferenceEquals(source, bridge) && IsCurrentOwner(owner)
                    && IsConnectedState(Status.State) && !IsThreadApprovalAccountResolved;
            }).ConfigureAwait(false);
            if (retry)
            {
                await RefreshThreadApprovalAccountAsync(owner, source).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            ExtensionDiagnostics.Write("Thread approval account refresh failed.");
        }
    }

    private async Task RefreshThreadApprovalAccountAsync(OwnerSnapshot owner, IWorkerBridge source)
    {
        CancellationToken cancellationToken = lifetime.Token;
        long sequence = Interlocked.Increment(ref threadApprovalAccountRefreshSequence);
        bool lastReadSucceeded = false;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            lastReadSucceeded = false;
            try
            {
                if (attempt > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken).ConfigureAwait(false);
                }

                bool current = false;
                long revision = 0;
                await OnUiAsync(() =>
                {
                    current = sequence == Interlocked.Read(ref threadApprovalAccountRefreshSequence)
                        && ReferenceEquals(source, bridge) && IsCurrentOwner(owner)
                        && IsConnectedState(Status.State) && !IsThreadApprovalAccountResolved;
                    revision = Interlocked.Read(ref accountStatusUpdateRevision);
                }).ConfigureAwait(false);
                if (!current)
                {
                    return;
                }

                AccountStatus account;
                Interlocked.Increment(ref catalogAccountReadPendingCount);
                try
                {
                    account = await Task.Run(() => source.GetAccountStatusAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref catalogAccountReadPendingCount);
                }

                await OnUiAsync(() =>
                {
                    if (sequence == Interlocked.Read(ref threadApprovalAccountRefreshSequence)
                        && ReferenceEquals(source, bridge) && IsCurrentOwner(owner) && IsConnectedState(Status.State))
                    {
                        UpdateAccountIfRevision(account, revision);
                    }
                }).ConfigureAwait(false);
                lastReadSucceeded = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // A transient account read failure is retried while the same owner is connected.
            }
        }

        try
        {
            await OnUiAsync(() =>
            {
                if (sequence == Interlocked.Read(ref threadApprovalAccountRefreshSequence)
                    && ReferenceEquals(source, bridge) && IsCurrentOwner(owner)
                    && IsConnectedState(Status.State) && !IsThreadApprovalAccountResolved)
                {
                    if (lastReadSucceeded)
                    {
                        ShowSlashStatusOnUi("Account verification is still pending for conversation permissions. Complete sign-in or reconnect to the app-server.");
                    }
                    else
                    {
                        ExtensionDiagnostics.Write("Thread approval account verification failed.");
                        ShowSlashStatusOnUi("The account could not be verified for conversation permissions. Reconnect to the app-server to retry.");
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            ExtensionDiagnostics.Write("Thread approval account refresh failed.");
        }
    }
    private bool OnThreadApprovalAccountChanged(AccountStatus account)
    {
        string? previousIdentity = OriginIdentity;
        lock (threadApprovalSelectionGate)
        {
            OnThreadApprovalAccountChangedCore(account);
        }

        bool refreshHistory = RefreshOriginAccount(previousIdentity, account.State);
        if (previousIdentity != OriginIdentity || account.State == AccountState.SignedOut)
        {
            SetOriginConfirmation(null);
            NotifyOriginBanner();
        }
        return refreshHistory;
    }

    private void OnThreadApprovalAccountChangedCore(AccountStatus account)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        if (!IsConnectedState(Status.State))
        {
            pendingThreadApprovalAccount = account.State is AccountState.SignedIn or AccountState.SignedOut or AccountState.Unavailable
                ? (owner, account) : null;
            return;
        }

        pendingThreadApprovalAccount = null;
        if (account.State == AccountState.SigningIn)
        {
            ResetThreadApprovalSession();
            RefreshThreadApprovalSelection();
            return;
        }
        if (account.State == AccountState.Checking)
        {
            resolvedThreadApprovalAccountOwner = null;
            verifiedThreadApprovalOwner = null;
            if (pendingThreadApprovalBinding is { } checkingBinding && IsCurrentOwner(checkingBinding.Owner)
                && checkingBinding.Generation == Interlocked.Read(ref selectedThreadGeneration)
                && checkingBinding.Revision == threadApprovalSelectionRevision
                && string.Equals(checkingBinding.ThreadId, SelectedThread?.Id, StringComparison.Ordinal))
            {
                // Keep the exact pending checkingBinding through a transient account check.
                selectedApprovalMode = null;
                threadApprovalSelectionLoading = true;
                NotifyThreadApprovalPresentation();
            }
            else
            {
                RefreshThreadApprovalSelection();
            }
            return;
        }
        if (account.State == AccountState.SignedOut)
        {
            ResetThreadApprovalSession(discardPendingDeletions: true);
        }

        string? identity = account.State == AccountState.SignedIn ? account.RecoveryOwnerIdentity : null;
        if (verifiedThreadApprovalOwner is { } current && current.Owner == owner
            && string.Equals(current.Identity, identity, StringComparison.Ordinal))
        {
            RetryPendingThreadApprovalDeletions();
            return;
        }

        if (IsThreadApprovalAccountResolved && string.IsNullOrWhiteSpace(identity) && lastThreadApprovalIdentity is null)
        {
            RetryPendingThreadApprovalDeletions();
            return;
        }

        if (string.IsNullOrWhiteSpace(identity) && lastThreadApprovalIdentity is not null)
        {
            // A partial response cannot replace a previously verified owner with a session-only key.
            resolvedThreadApprovalAccountOwner = null;
            verifiedThreadApprovalOwner = null;
            RefreshThreadApprovalSelection();
            return;
        }

        if (lastThreadApprovalIdentity is not null
            && !string.Equals(lastThreadApprovalIdentity, identity, StringComparison.Ordinal))
        {
            ResetThreadApprovalSession();
        }

        lastThreadApprovalIdentity = identity;
        verifiedThreadApprovalOwner = string.IsNullOrWhiteSpace(identity) ? null : (owner, identity);
        resolvedThreadApprovalAccountOwner = owner;
        RetryPendingThreadApprovalDeletions();
        if (pendingThreadApprovalBinding is { } binding && IsCurrentOwner(binding.Owner)
            && binding.Generation == Interlocked.Read(ref selectedThreadGeneration)
            && binding.Revision == threadApprovalSelectionRevision
            && string.Equals(binding.ThreadId, SelectedThread?.Id, StringComparison.Ordinal))
        {
            pendingThreadApprovalBinding = null;
            RefreshThreadApprovalSelection(binding.ModeId, binding.FullConfirmed, isNewThread: binding.IsNewThread);
            if (binding.IsNewThread)
            {
                completedNewThreadApprovalBinding = (binding.Owner, binding.ThreadId, binding.Generation,
                    binding.Revision, threadApprovalSelectionRevision);
            }
        }
        else
        {
            pendingThreadApprovalBinding = null;
            RefreshThreadApprovalSelection();
        }
        _ = PopulatePermissionProfilesAsync();
    }

    private CreatedThreadApprovalContext? ResolveCreatedThreadApprovalContext(CreatedThreadApprovalContext context)
    {
        if (!IsCurrentOwner(context.Owner) || context.Generation != Interlocked.Read(ref selectedThreadGeneration)
            || !string.Equals(context.ThreadId, SelectedThread?.Id, StringComparison.Ordinal))
        {
            return null;
        }

        if (context.Revision == threadApprovalSelectionRevision)
        {
            return context;
        }

        if (completedNewThreadApprovalBinding is { } binding && binding.Owner == context.Owner
            && binding.ThreadId == context.ThreadId && binding.Generation == context.Generation
            && binding.PreviousRevision == context.Revision && binding.Revision == threadApprovalSelectionRevision)
        {
            return context with { Revision = binding.Revision };
        }

        return null;
    }

    private bool TryApplyRestoredThreadApprovalSelection(
        OwnerSnapshot owner,
        string threadId,
        long generation,
        long revision,
        ThreadApprovalSelectionResult result)
    {
        lock (threadApprovalSelectionGate)
        {
            if (!IsThreadApprovalContextCurrent(owner, threadId, generation, revision))
            {
                return false;
            }

            RefreshThreadApprovalSelectionCore(restored: result);
            return true;
        }
    }

    private void RefreshThreadApprovalSelection(
        string? boundModeId = null, bool boundFullConfirmed = false, ThreadApprovalSelectionResult? restored = null, bool isNewThread = false)
    {
        lock (threadApprovalSelectionGate)
        {
            RefreshThreadApprovalSelectionCore(boundModeId, boundFullConfirmed, restored, isNewThread);
        }
    }

    private void RefreshThreadApprovalSelectionCore(
        string? boundModeId = null, bool boundFullConfirmed = false, ThreadApprovalSelectionResult? restored = null, bool isNewThread = false)
    {
        threadApprovalSelectionRevision++;
        ClearApprovalModeConfirmation();
        threadApprovalSelectionWarning = null;
        threadApprovalSelectionRequiresChoice = false;
        threadApprovalSelectionLoading = false;
        pendingThreadApprovalSave = null;
        string? threadId = SelectedThread?.Id;
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        long generation = Interlocked.Read(ref selectedThreadGeneration);
        long revision = threadApprovalSelectionRevision;
        string? modeId = boundModeId;
        if (threadId is not null)
        {
            if (!IsThreadApprovalAccountResolved)
            {
                if (boundModeId is not null || isNewThread)
                {
                    pendingThreadApprovalBinding = (owner, threadId, generation, revision, boundModeId, boundFullConfirmed, isNewThread);
                }
                selectedApprovalMode = null;
                threadApprovalSelectionLoading = true;
                NotifyThreadApprovalPresentation();
                return;
            }
            if (deletedApprovalThreads.Contains(threadId))
            {
                threadApprovalSelectionRequiresChoice = true;
                threadApprovalSelectionWarning = "This conversation's permission selection was deleted.";
            }
            else if (modeId is null && restored is null && !isNewThread)
            {
                ThreadApprovalSelectionKey? key = GetThreadApprovalSelectionKey(threadId);
                if (key is null)
                {
                    threadApprovalSelectionRequiresChoice = true;
                    threadApprovalSelectionWarning = "The conversation's permission selection could not be identified. Select a mode before sending.";
                }
                else
                {
                    selectedApprovalMode = null;
                    threadApprovalSelectionLoading = true;
                    NotifyThreadApprovalPresentation();
                    CancellationToken token = threadApprovalSession.Token;
                    QueueThreadApprovalOperation(async () =>
                    {
                        bool current = false;
                        await OnUiAsync(() => current = IsThreadApprovalContextCurrent(owner, threadId, generation, revision)).ConfigureAwait(false);
                        if (token.IsCancellationRequested || !current)
                        {
                            return;
                        }
                        ThreadApprovalSelectionResult result;
                        try
                        {
                            result = await threadApprovalSelectionStore.LoadAsync(key, token).ConfigureAwait(false);
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            ExtensionDiagnostics.Write("Thread approval selection read failed.");
                            result = new(null, ThreadApprovalSelectionStatus.StorageUnavailable);
                        }
                        bool applied = false;
                        await OnUiAsync(() => applied = TryApplyRestoredThreadApprovalSelection(
                            owner, threadId, generation, revision, result)).ConfigureAwait(false);
                        if (applied)
                        {
                            _ = DrainSlashQueuesAsync(threadId);
                        }
                    });
                    return;
                }
            }
            else if (restored is not null)
            {
                modeId = restored.ApprovalModeId;
                if (restored.Status == ThreadApprovalSelectionStatus.Deleted)
                {
                    deletedApprovalThreads.Add(threadId);
                    threadApprovalSelectionRequiresChoice = true;
                    threadApprovalSelectionWarning = "This conversation's permission selection was deleted.";
                }
                else if (restored.Status is ThreadApprovalSelectionStatus.InvalidRecord
                    or ThreadApprovalSelectionStatus.StorageUnavailable or ThreadApprovalSelectionStatus.InvalidSelection)
                {
                    threadApprovalSelectionWarning = modeId is null
                        ? "The saved permission selection could not be read. Select a mode for this session."
                        : "This permission selection is available only in the current session.";
                    threadApprovalSelectionRequiresChoice = modeId is null;
                }
                if (modeId is not null)
                {
                    explicitThreadApprovalSelections[threadId] = modeId;
                }
            }
        }
        else
        {
            modeId ??= threadlessApprovalSelection;
        }

        if (!IsThreadApprovalContextCurrent(owner, threadId, generation, revision))
        {
            return;
        }

        modeId ??= settings.ApprovalModeId;
        ApprovalModeOption? option = FindOrCreateThreadApprovalOption(modeId);
        if (option is null)
        {
            threadApprovalSelectionRequiresChoice = true;
            threadApprovalSelectionWarning ??= "The saved permission profile is unavailable. Select an available permission mode.";
        }

        unresolvedThreadApprovalModeId = option is null && modeId.StartsWith("permission:", StringComparison.Ordinal)
            ? modeId : null;
        selectedApprovalMode = threadApprovalSelectionRequiresChoice ? null : option;
        string scope = threadId ?? string.Empty;
        if (boundFullConfirmed && option?.Id == ApprovalModeCatalog.FullAccessId)
        {
            confirmedFullApprovalThreads.Add(scope);
        }

        if (selectedApprovalMode is { } active)
        {
            if (active.Id != ApprovalModeCatalog.FullAccessId && active.Source != "Loading")
            {
                lastNonFullThreadApprovalSelections[scope] = active.Id;
            }
            if (active.Id == ApprovalModeCatalog.FullAccessId && !confirmedFullApprovalThreads.Contains(scope))
            {
                BeginApprovalModeConfirmation(active, startsNewThread: false);
            }
            else if (active.Id == ApprovalModeCatalog.CustomId && threadId is not null && !cleanApprovalThreads.Contains(threadId))
            {
                BeginApprovalModeConfirmation(active, startsNewThread: true);
            }
        }

        if (boundModeId is not null && threadId is not null && !threadApprovalSelectionRequiresChoice)
        {
            SaveThreadApprovalSelection(threadId, boundModeId);
        }
        if (threadApprovalSelectionWarning is not null)
        {
            ShowSlashStatusOnUi(threadApprovalSelectionWarning);
        }
        NotifyThreadApprovalPresentation();
        if (IsConnectedState(Status.State) && (unresolvedThreadApprovalModeId is not null || selectedApprovalMode?.Source == "Loading"))
        {
            _ = PopulatePermissionProfilesAsync();
        }
    }

    private ApprovalModeOption? FindOrCreateThreadApprovalOption(string? id)
    {
        ApprovalModeOption? result = null;
        UpdateApprovalModes(modes =>
        {
            ApprovalModeOption? option = modes.FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
            if (option?.Source == "PermissionProfile" && !IsCurrentPermissionProfile(option.Id))
            {
                modes.Remove(option);
                option = null;
            }
            if (option is not null || id?.StartsWith("permission:", StringComparison.Ordinal) != true)
            {
                result = option;
                return;
            }

            string profileId = id["permission:".Length..];
            if (!IsValidPermissionProfileId(profileId))
            {
                return;
            }

            if (permissionProfileCatalogOwner is { } owner && IsCurrentOwner(owner)
                && confirmedPermissionProfileIds is { } available && !available.Contains(id))
            {
                return;
            }

            string safeId = markdown.ToSafeText(profileId).Trim();
            result = new ApprovalModeOption(id, $"Permission: {safeId}", "Loading this Codex permission profile.",
                null, null, null, "Loading", profileId);
            modes.Add(result);
        });
        return result;
    }
    private bool IsCurrentPermissionProfile(string id)
        => IsThreadApprovalAccountResolved && permissionProfileCatalogOwner is { } owner && IsCurrentOwner(owner)
            && confirmedPermissionProfileIds?.Contains(id) == true;

    private bool IsThreadApprovalContextCurrent(OwnerSnapshot owner, string? threadId, long generation, long revision)
        => IsCurrentOwner(owner)
            && generation == Interlocked.Read(ref selectedThreadGeneration)
            && revision == threadApprovalSelectionRevision
            && string.Equals(threadId, SelectedThread?.Id, StringComparison.Ordinal);

    private void SaveThreadApprovalSelection(string threadId, string modeId)
    {
        ThreadApprovalSelectionKey? key = GetThreadApprovalSelectionKey(threadId);
        if (deletedApprovalThreads.Contains(threadId) || key is null)
        {
            selectedApprovalMode = null;
            threadApprovalSelectionRequiresChoice = true;
            threadApprovalSelectionWarning = "This conversation's permission selection was deleted or could not be identified.";
            ShowSlashStatusOnUi(threadApprovalSelectionWarning);
            return;
        }

        explicitThreadApprovalSelections[threadId] = modeId;
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        long generation = Interlocked.Read(ref selectedThreadGeneration);
        long sequence = ++threadApprovalSaveSequence;
        pendingThreadApprovalSave = sequence;
        CancellationToken token = threadApprovalSession.Token;
        QueueThreadApprovalOperation(async () =>
        {
            bool current = false;
            await OnUiAsync(() => current = IsCurrentOwner(owner)).ConfigureAwait(false);
            if (token.IsCancellationRequested || !current)
            {
                return;
            }
            ThreadApprovalSelectionResult result;
            try
            {
                result = await threadApprovalSelectionStore.SaveAsync(key, modeId, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ExtensionDiagnostics.Write("Thread approval selection save failed.");
                result = new(null, ThreadApprovalSelectionStatus.StorageUnavailable);
            }
            bool applied = false;
            await OnUiAsync(() =>
            {
                lock (threadApprovalSelectionGate)
                {
                    if (!IsCurrentOwner(owner) || generation != Interlocked.Read(ref selectedThreadGeneration)
                        || !string.Equals(threadId, SelectedThread?.Id, StringComparison.Ordinal)
                        || pendingThreadApprovalSave != sequence)
                    {
                        return;
                    }
                    pendingThreadApprovalSave = null;
                    if (result.Status == ThreadApprovalSelectionStatus.Deleted)
                    {
                        deletedApprovalThreads.Add(threadId);
                        explicitThreadApprovalSelections.Remove(threadId);
                        selectedApprovalMode = null;
                        threadApprovalSelectionRequiresChoice = true;
                        threadApprovalSelectionRevision++;
                        ClearApprovalModeConfirmation();
                        threadApprovalSelectionWarning = "This conversation's permission selection was deleted.";
                        ShowSlashStatusOnUi(threadApprovalSelectionWarning);
                    }
                    else if (result.Status == ThreadApprovalSelectionStatus.InvalidSelection || result.ApprovalModeId is null)
                    {
                        explicitThreadApprovalSelections.Remove(threadId);
                        selectedApprovalMode = null;
                        threadApprovalSelectionRequiresChoice = true;
                        threadApprovalSelectionRevision++;
                        ClearApprovalModeConfirmation();
                        threadApprovalSelectionWarning = result.Status == ThreadApprovalSelectionStatus.InvalidSelection
                            ? "Select a valid permission mode before sending."
                            : "The permission selection could not be verified. Select a mode to retry.";
                        ShowSlashStatusOnUi(threadApprovalSelectionWarning);
                    }
                    else if (result.Status is not (ThreadApprovalSelectionStatus.Available or ThreadApprovalSelectionStatus.SessionOnly))
                    {
                        threadApprovalSelectionWarning = "The permission selection could not be saved and will apply only in this session.";
                        ShowSlashStatusOnUi(threadApprovalSelectionWarning);
                    }
                    NotifyThreadApprovalPresentation();
                    RaiseCommandStates();
                    applied = true;
                }
            }).ConfigureAwait(false);
            if (applied)
            {
                _ = DrainSlashQueuesAsync(threadId);
            }
        });
    }

    private void NotifyThreadApprovalPresentation()
    {
        OnPropertyChanged(nameof(SelectedApprovalMode));
        OnPropertyChanged(nameof(SelectedApprovalModeId));
        OnPropertyChanged(nameof(ApprovalModeHelpText));
        OnPropertyChanged(nameof(DesiredApprovalModeText));
    }

    private bool IsThreadApprovalConfirmationCurrent()
        => threadApprovalConfirmationFence is { } fence
            && IsCurrentOwner(fence.Owner)
            && fence.ThreadGeneration == Interlocked.Read(ref selectedThreadGeneration)
            && fence.SelectionRevision == threadApprovalSelectionRevision
            && string.Equals(fence.ThreadId, SelectedThread?.Id, StringComparison.Ordinal);

    private bool CanDispatchThreadApproval(ThreadApprovalDispatchFence fence)
    {
        lock (threadApprovalSelectionGate)
        {
            return CanDispatchThreadApprovalCore(fence);
        }
    }

    private bool CanDispatchThreadApprovalCore(ThreadApprovalDispatchFence fence)
    {
        bool isChat = string.Equals(SelectedMode, "Chat", StringComparison.Ordinal);
        bool usesReported = !isChat && permissionRecovery.UsesReported(fence.ThreadId, GetSelectedEffectivePermissions());
        return IsCurrentOwner(fence.Owner)
            && fence.ThreadGeneration == Interlocked.Read(ref selectedThreadGeneration)
            && fence.SelectionRevision == threadApprovalSelectionRevision
            && string.Equals(fence.ThreadId, SelectedThread?.Id, StringComparison.Ordinal)
            && isChat == fence.IsChat
            && fence.UsesReported == usesReported
            && (isChat || (IsThreadApprovalAccountResolved && pendingApprovalMode is null
                && (usesReported || (!threadApprovalSelectionLoading && pendingThreadApprovalSave is null
                    && !threadApprovalSelectionRequiresChoice
                    && selectedApprovalMode is { Source: not "Loading" }
                    && (selectedApprovalMode.Source != "PermissionProfile" || IsCurrentPermissionProfile(selectedApprovalMode.Id))
                    && (selectedApprovalMode.Id != ApprovalModeCatalog.FullAccessId || confirmedFullApprovalThreads.Contains(fence.ThreadId))
                    && (selectedApprovalMode.Id != ApprovalModeCatalog.CustomId || cleanApprovalThreads.Contains(fence.ThreadId))))));
    }

    private ThreadApprovalDispatchFence? CaptureThreadApprovalDispatch(string threadId)
    {
        lock (threadApprovalSelectionGate)
        {
            return CaptureThreadApprovalDispatchCore(threadId);
        }
    }

    private ThreadApprovalDispatchFence? CaptureThreadApprovalDispatchCore(string threadId)
    {
        if (string.Equals(SelectedThread?.Id, threadId, StringComparison.Ordinal))
        {
            EnsureCustomThreadConfirmation();
        }
        bool isChat = string.Equals(SelectedMode, "Chat", StringComparison.Ordinal);
        bool usesReported = !isChat && permissionRecovery.UsesReported(threadId, GetSelectedEffectivePermissions());
        var fence = new ThreadApprovalDispatchFence(CaptureOwnerSnapshot(), threadId,
            Interlocked.Read(ref selectedThreadGeneration), threadApprovalSelectionRevision, isChat, usesReported);
        return CanDispatchThreadApprovalCore(fence) ? fence : null;
    }

    private void EnsureCustomThreadConfirmation()
    {
        if (IsApprovalModeEnabled && SelectedThread is { } thread && selectedApprovalMode is { } option
            && option.Id == ApprovalModeCatalog.CustomId && !cleanApprovalThreads.Contains(thread.Id)
            && !permissionRecovery.UsesReported(thread.Id, GetSelectedEffectivePermissions())
            && pendingApprovalMode is null)
        {
            BeginApprovalModeConfirmation(option, startsNewThread: true);
        }
    }

    private async Task ShowThreadApprovalDispatchBlockedAsync(OwnerSnapshot owner, string threadId)
    {
        string? reason = null;
        await OnUiAsync(() =>
        {
            if (!IsCurrentOwner(owner) || !string.Equals(SelectedThread?.Id, threadId, StringComparison.Ordinal))
            {
                return;
            }

            EnsureCustomThreadConfirmation();
            reason = pendingApprovalMode is not null
                ? "Confirm or cancel the permission selection first."
                : threadApprovalSelectionLoading || pendingThreadApprovalSave is not null
                    ? "Wait for the permission selection to finish loading or saving."
                    : threadApprovalSelectionRequiresChoice || selectedApprovalMode is null
                        ? "Select an available permission mode first."
                        : "Permission settings changed. Review the selection and try again.";
        }).ConfigureAwait(false);
        if (reason is not null)
        {
            await ShowSlashFailureAsync($"The message was not sent. {reason}").ConfigureAwait(false);
        }
    }

    private void RecordThreadApprovalDispatch(StartTurnRequest request)
    {
        // An attempted override can persist even when the delivery outcome is unknown.
        if (request.ApprovalPolicy is not null || request.ApprovalsReviewer is not null
            || request.SandboxMode is not null || request.Permissions is not null)
        {
            cleanApprovalThreads.Remove(request.ThreadId);
            InvalidatePermissionEvidenceForDispatch(request);
        }
    }

    private ThreadApprovalSelectionKey? GetThreadApprovalDeletionScope(string threadId)
        => ThreadApprovalSelectionKey.TryCreate(null, Status.Target?.Kind, Status.Target?.Fingerprint, workingDirectory, threadId);

    private void RetryPendingThreadApprovalDeletions()
    {
        if (!IsThreadApprovalAccountResolved || verifiedThreadApprovalOwner is not { } verified
            || !IsCurrentOwner(verified.Owner))
        {
            return;
        }

        foreach ((string threadId, PendingThreadApprovalDeletion pending) in pendingApprovalDeletions.ToArray())
        {
            if (pending.Identity is not null && !string.Equals(pending.Identity, verified.Identity, StringComparison.Ordinal))
            {
                pendingApprovalDeletions.Remove(threadId);
                ShowSlashStatusOnUi("A deleted conversation's pending permission cleanup was discarded after the owner changed.");
                continue;
            }
            if (pending.InFlight || (pending.Identity is null && !IsCurrentOwner(pending.Owner))
                || pending.Scope != GetThreadApprovalDeletionScope(threadId)
                || GetThreadApprovalSelectionKey(threadId) is not { IsPersistent: true } key
                || (pending.Key is not null && pending.Key != key))
            {
                continue;
            }

            // Bind an initially unverified deletion only within its original connection.
            PendingThreadApprovalDeletion attempt = pending with
            {
                Owner = verified.Owner,
                Key = key,
                Identity = verified.Identity,
            };
            attempt.InFlight = true;
            pendingApprovalDeletions[threadId] = attempt;
            deletedApprovalThreads.Add(threadId);
            QueueThreadApprovalOperation(async () =>
            {
                ThreadApprovalSelectionResult result;
                try
                {
                    // A confirmed deletion must complete even if the owner changes afterwards.
                    result = await threadApprovalSelectionStore.DeleteAsync(key).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    ExtensionDiagnostics.Write("Thread approval selection deletion failed.");
                    result = new(null, ThreadApprovalSelectionStatus.StorageUnavailable);
                }
                await OnUiAsync(() =>
                {
                    if (!pendingApprovalDeletions.TryGetValue(threadId, out PendingThreadApprovalDeletion? current)
                        || !ReferenceEquals(current, attempt))
                    {
                        return;
                    }
                    attempt.InFlight = false;
                    if (result.Status == ThreadApprovalSelectionStatus.Deleted)
                    {
                        pendingApprovalDeletions.Remove(threadId);
                    }
                    else
                    {
                        ShowSlashStatusOnUi("The deleted conversation's permission record could not be removed. Cleanup will be retried only for the same verified owner.");
                        if (!IsCurrentOwner(attempt.Owner))
                        {
                            RetryPendingThreadApprovalDeletions();
                        }
                    }
                }).ConfigureAwait(false);
            });
        }
    }

    private void RemoveThreadApprovalSelection(string threadId)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        ThreadApprovalSelectionKey? key = GetThreadApprovalSelectionKey(threadId);
        deletedApprovalThreads.Add(threadId);
        explicitThreadApprovalSelections.Remove(threadId);
        lastNonFullThreadApprovalSelections.Remove(threadId);
        cleanApprovalThreads.Remove(threadId);
        confirmedFullApprovalThreads.Remove(threadId);
        if (string.Equals(SelectedThread?.Id, threadId, StringComparison.Ordinal))
        {
            threadApprovalSelectionRevision++;
            pendingThreadApprovalSave = null;
            threadApprovalSelectionLoading = false;
            ClearApprovalModeConfirmation();
            selectedApprovalMode = null;
            threadApprovalSelectionRequiresChoice = true;
            NotifyThreadApprovalPresentation();
        }

        pendingApprovalDeletions[threadId] = new(owner, GetThreadApprovalDeletionScope(threadId),
            key is { IsPersistent: true } ? key : null,
            key is { IsPersistent: true } && verifiedThreadApprovalOwner is { } verified ? verified.Identity : null);
        RetryPendingThreadApprovalDeletions();
        if (key is not { IsPersistent: true })
        {
            ShowSlashStatusOnUi("The deleted conversation's permission record could not be removed. Cleanup will be retried only for the same verified owner.");
        }
    }
}
