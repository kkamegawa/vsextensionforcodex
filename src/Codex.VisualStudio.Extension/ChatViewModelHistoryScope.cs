using System.Collections.ObjectModel;
using System.Runtime.Serialization;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

[DataContract]
public sealed class ThreadListScopeOption
{
    internal ThreadListScopeOption(string id, string displayText)
    {
        Id = id;
        DisplayText = displayText;
    }

    [DataMember]
    public string Id { get; }

    [DataMember]
    public string DisplayText { get; }
}

// The history list scope. The folders are fixed when a scope is chosen, so every page of one list
// uses the same set, and a conversation outside the scope is simply not listed.
public sealed partial class ChatViewModel
{
    internal const string AllConversationsScopeId = "all";
    internal const string CurrentSolutionScopeId = "currentSolution";
    internal const string CurrentFolderScopeId = "currentFolder";
    internal const string RepositoryWorktreesScopeId = "repositoryWorktrees";
    private const int MinimumWorktreesForScope = 2;

    private string selectedThreadListScopeId = AllConversationsScopeId;
    private ThreadListScopesResult? threadListScopes;
    private ScopeLookup? completedScopeLookup;
    private IReadOnlyList<string>? threadListWorkingDirectories;
    private long threadListScopeGeneration;
    private long threadListScopeSelectionGeneration;
    private int threadListReloadPending;

    internal bool IsSolutionScope
        => string.Equals(selectedThreadListScopeId, CurrentSolutionScopeId, StringComparison.Ordinal);

    [DataMember]
    public ObservableCollection<ThreadListScopeOption> ThreadListScopes { get; } = [];

    private void InitializeThreadListScopeOptions()
    {
        ThreadListScopes.Add(new ThreadListScopeOption(AllConversationsScopeId, IsJapaneseUi ? "すべて" : "All"));
    }

    private void SelectDefaultHistoryScope()
    {
        // Keep the built-in options alive across worker changes. Clearing ItemsSource
        // can leave the remote selector blank even after its value has been restored.
        ThreadListScopeOption? solution = ThreadListScopes.FirstOrDefault(option => option.Id == CurrentSolutionScopeId);
        if (CurrentSolutionPath is not null && solution is null)
        {
            ThreadListScopes.Insert(0, new ThreadListScopeOption(
                CurrentSolutionScopeId, IsJapaneseUi ? "現在のソリューション" : "Current solution"));
        }

        selectedThreadListScopeId = CurrentSolutionPath is null ? AllConversationsScopeId : CurrentSolutionScopeId;
        OnPropertyChanged(nameof(SelectedThreadListScopeId));
        OnPropertyChanged(nameof(ShowHistoryDetails));
        if (CurrentSolutionPath is null && solution is not null)
        {
            ThreadListScopes.Remove(solution);
        }
    }

    private bool IsInHistoryScope(ThreadSummary thread) => !IsSolutionScope || BelongsToCurrentSolution(thread);

    private void ApplySolutionHistoryBoundary()
    {
        lock (threadApprovalSelectionGate)
        {
            ClearOutOfScopePreviewUnderSelectionLock();
            lock (threadHistoryStateGate)
            {
                FilterSolutionHistoryRowsUnderLock();
            }
        }
    }

    // SelectedThread takes the selection lock before the history lock. Finish the
    // selection change before locking the rows, including when reopening History.
    private void ClearOutOfScopePreviewUnderSelectionLock()
    {
        if (!IsSolutionScope || SelectedThread is not { } preview || BelongsToCurrentSolution(preview))
        {
            return;
        }

        if (!IsThreadJoined)
        {
            SelectedThread = null;
            CanLoadOlderHistory = false;
            IsHistoryStale = false;
            HistoryStatusText = string.Empty;
        }
        ClearHistoryRowSelection();
        ClearRelatedConversationsForHistoryReset();
        ClearPendingThreadMutation();
        IsHistoryDetailsExpanded = false;
    }

    private void FilterSolutionHistoryRowsUnderLock()
    {
        if (IsSolutionScope)
        {
            if (Threads.Count > 0 && !Threads.Any(IsInHistoryScope))
            {
                Threads.Clear();
            }
            else
            {
                for (int i = Threads.Count - 1; i >= 0; i--)
                {
                    if (!IsInHistoryScope(Threads[i]))
                    {
                        Threads.RemoveAt(i);
                    }
                }
            }
        }
        OnPropertyChanged(nameof(ShowHistoryDetails));
    }

    [DataMember]
    public bool ShowHistoryDetails => SelectedThread is { } selected && IsInHistoryScope(selected);

    [DataMember]
    public string ThreadListScopeToolTipText => IsJapaneseUi ? "会話履歴の表示範囲を選択" : "Conversations to list";
    [DataMember]
    public string ThreadListScopeAutomationName => IsJapaneseUi ? "会話履歴の範囲" : "Conversation history scope";
    [DataMember]
    public string ThreadListScopeHelpText => IsJapaneseUi ? "履歴一覧に表示する会話の範囲を選択します。" : "Choose which conversations the history lists.";

    [DataMember]
    public string SelectedThreadListScopeId
    {
        get => selectedThreadListScopeId;
        set
        {
            // Remote UI can echo a deselection while it updates the available options.
            if (value == selectedThreadListScopeId)
            {
                return;
            }
            if (string.IsNullOrWhiteSpace(value) || !ThreadListScopes.Any(option => option.Id == value)
                || (value == CurrentSolutionScopeId && CurrentSolutionPath is null))
            {
                OnPropertyChanged(nameof(SelectedThreadListScopeId));
                return;
            }

            long selectionGeneration = Interlocked.Increment(ref threadListScopeSelectionGeneration);
            selectedThreadListScopeId = value;
            OnPropertyChanged(nameof(SelectedThreadListScopeId));
            _ = ApplyThreadListScopeAsync(value, selectionGeneration);
        }
    }

    private sealed record ScopeLookup(OwnerSnapshot Owner, long Revision);
    private ScopeLookup? pendingScopeLookup;

    private async Task RefreshThreadListScopesAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        var lookup = new ScopeLookup(owner, Interlocked.Read(ref workspaceRevision));
        lock (threadHistoryStateGate)
        {
            if (completedScopeLookup == lookup || pendingScopeLookup == lookup)
            {
                return;
            }
            pendingScopeLookup = lookup;
        }

        try
        {
            ThreadListScopesResult scopes = await bridge.GetThreadListScopesAsync(
                StampOwner(new GetThreadListScopesRequest(), owner), lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                if (!IsCurrentOwner(owner) || !ReferenceEquals(pendingScopeLookup, lookup)
                    || lookup.Revision != Interlocked.Read(ref workspaceRevision))
                {
                    return;
                }

                threadListScopes = scopes;
                completedScopeLookup = lookup;
                // Keep the selected built-in options alive when the server adds its folder scopes.
                for (int i = ThreadListScopes.Count - 1; i >= 0; i--)
                {
                    if (ThreadListScopes[i].Id is CurrentFolderScopeId or RepositoryWorktreesScopeId)
                    {
                        ThreadListScopes.RemoveAt(i);
                    }
                }
                if (scopes.CurrentFolder is not null)
                {
                    ThreadListScopes.Add(new ThreadListScopeOption(CurrentFolderScopeId, IsJapaneseUi ? "現在の作業フォルダー" : "Current working folder"));
                }

                if (!IsRemoteTarget && scopes.WorktreeFolders.Count >= MinimumWorktreesForScope)
                {
                    ThreadListScopes.Add(new ThreadListScopeOption(RepositoryWorktreesScopeId, IsJapaneseUi ? "同じリポジトリのワークツリー" : "Same repository worktrees"));
                }
                OnPropertyChanged(nameof(SelectedThreadListScopeId));
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // All stays available, and the next time the history opens tries again.
            ExtensionDiagnostics.Write($"History scope lookup failed ({ex.GetType().Name}).");
        }
        finally
        {
            lock (threadHistoryStateGate)
            {
                if (ReferenceEquals(pendingScopeLookup, lookup))
                {
                    pendingScopeLookup = null;
                }
            }
        }
    }

    private async Task ApplyThreadListScopeAsync(string scopeId, long selectionGeneration)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            bool applied = false;
            await OnUiAsync(() =>
            {
                if (selectionGeneration != Interlocked.Read(ref threadListScopeSelectionGeneration)
                    || !string.Equals(selectedThreadListScopeId, scopeId, StringComparison.Ordinal))
                {
                    return;
                }

                CancellationTokenSource? retiredSearch;
                lock (threadHistoryStateGate)
                {
                    lock (historySearchCancellationGate)
                    {
                        threadListWorkingDirectories = scopeId switch
                        {
                            CurrentSolutionScopeId => null,
                            CurrentFolderScopeId when threadListScopes?.CurrentFolder is { } folder => [folder],
                            RepositoryWorktreesScopeId when threadListScopes is { WorktreeFolders.Count: >= MinimumWorktreesForScope } scopes => scopes.WorktreeFolders.ToArray(),
                            _ => null,
                        };
                        Interlocked.Increment(ref threadListScopeGeneration);
                        retiredSearch = RetireHistorySearchAndAdvanceGenerationLocked();
                    }
                }
                CancelRetiredHistorySearch(retiredSearch);
                ApplySolutionHistoryBoundary();
                nextCursor = null;
                historyHasAdditionalPages = false;
                HistoryListMetrics? cached = PresentCachedHistory();
                RaiseCommandStates();
                LogHistoryPresentation("history_scope_presented", start, cached);
                applied = true;
            }).ConfigureAwait(false);

            if (!applied)
            {
                return;
            }

            if (settings.ExperimentalApiEnabled && !string.IsNullOrWhiteSpace(historySearchText))
            {
                await SearchHistoryAsync().ConfigureAwait(false);
                return;
            }

            OwnerSnapshot owner = CaptureOwnerSnapshot();
            ThreadListRefreshOutcome outcome = await RefreshCompleteThreadListAsync(
                owner,
                "Conversation list refreshed. Select one to inspect read-only history.",
                lifetime.Token).ConfigureAwait(false);
            if (outcome == ThreadListRefreshOutcome.Busy)
            {
                // Queue while holding the same gate used to retire the active lease. If it
                // finished between the Busy result and this point, start the refresh here.
                if (!QueueThreadListRefreshIfBusy(owner))
                {
                    outcome = await RefreshCompleteThreadListAsync(
                        owner,
                        "Conversation list refreshed. Select one to inspect read-only history.",
                        lifetime.Token).ConfigureAwait(false);
                    if (outcome == ThreadListRefreshOutcome.Busy && !QueueThreadListRefreshIfBusy(owner))
                    {
                        await SetThreadListFailureStatusAsync(
                            owner,
                            IsJapaneseUi ? "会話一覧の更新が混み合っています。もう一度お試しください。" : "Conversation list refresh is busy. Try again.").ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Applying the history scope failed", ex);
        }
    }

    private static void CancelRetiredHistorySearch(CancellationTokenSource? retiredSearch)
    {
        try
        {
            retiredSearch?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // A search can finish and dispose its source after retirement but before cancellation.
        }
    }

    private void ResetThreadListScope()
    {
        Interlocked.Increment(ref threadListScopeSelectionGeneration);
        threadListScopes = null;
        lock (threadHistoryStateGate)
        {
            completedScopeLookup = null;
            pendingScopeLookup = null;
            historyHasAdditionalPages = false;
        }
        InvalidateHistorySummaryCache();
        Interlocked.Exchange(ref historyRefreshDeferredForAccount, 0);
        originHistoryRequested = false;
        historyAccountRefreshPending = false;
        historySignInPending = false;
        CancellationTokenSource? retiredSearch;
        lock (threadHistoryStateGate)
        {
            lock (historySearchCancellationGate)
            {
                threadListWorkingDirectories = null;
                nextCursor = null;
                Interlocked.Increment(ref threadListScopeGeneration);
                retiredSearch = RetireHistorySearchAndAdvanceGenerationLocked();
            }
        }
        CancelRetiredHistorySearch(retiredSearch);
        RetireHistoryRequests();
        SelectDefaultHistoryScope();
        for (int i = ThreadListScopes.Count - 1; i >= 0; i--)
        {
            if (ThreadListScopes[i].Id is CurrentFolderScopeId or RepositoryWorktreesScopeId)
            {
                ThreadListScopes.RemoveAt(i);
            }
        }
    }
}
