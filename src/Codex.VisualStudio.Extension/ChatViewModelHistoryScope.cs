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
    private OwnerSnapshot? threadListScopesOwner;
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

    private void AddCurrentSolutionScopeOption()
    {
        if (string.IsNullOrWhiteSpace(CurrentSolutionPath))
        {
            for (int index = ThreadListScopes.Count - 1; index >= 0; index--)
            {
                if (string.Equals(ThreadListScopes[index].Id, CurrentSolutionScopeId, StringComparison.Ordinal))
                {
                    ThreadListScopes.RemoveAt(index);
                }
            }
            return;
        }

        if (!ThreadListScopes.Any(option => string.Equals(option.Id, CurrentSolutionScopeId, StringComparison.Ordinal)))
        {
            ThreadListScopes.Insert(1, new ThreadListScopeOption(
                CurrentSolutionScopeId,
                IsJapaneseUi ? "現在のソリューション" : "Current solution"));
        }
    }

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
            if (value is not null && (value != CurrentSolutionScopeId || CurrentSolutionPath is not null)
                && SetProperty(ref selectedThreadListScopeId, value))
            {
                long selectionGeneration = Interlocked.Increment(ref threadListScopeSelectionGeneration);
                _ = ApplyThreadListScopeAsync(value, selectionGeneration);
            }
        }
    }

    private async Task RefreshThreadListScopesAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        if (threadListScopesOwner == owner)
        {
            return;
        }

        try
        {
            ThreadListScopesResult scopes = await bridge.GetThreadListScopesAsync(
                StampOwner(new GetThreadListScopesRequest(), owner), lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                if (!IsCurrentOwner(owner))
                {
                    return;
                }

                threadListScopes = scopes;
                threadListScopesOwner = owner;
                // Keep the selected built-in options alive when the server adds its folder scopes.
                for (int i = ThreadListScopes.Count - 1; i >= 0; i--)
                {
                    if (ThreadListScopes[i].Id is CurrentFolderScopeId or RepositoryWorktreesScopeId)
                    {
                        ThreadListScopes.RemoveAt(i);
                    }
                }
                AddCurrentSolutionScopeOption();
                if (scopes.CurrentFolder is not null)
                {
                    ThreadListScopes.Add(new ThreadListScopeOption(CurrentFolderScopeId, IsJapaneseUi ? "現在の作業フォルダー" : "Current working folder"));
                }

                if (!IsRemoteTarget && scopes.WorktreeFolders.Count >= MinimumWorktreesForScope)
                {
                    ThreadListScopes.Add(new ThreadListScopeOption(RepositoryWorktreesScopeId, IsJapaneseUi ? "同じリポジトリのワークツリー" : "Same repository worktrees"));
                }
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
    }

    private async Task ApplyThreadListScopeAsync(string scopeId, long selectionGeneration)
    {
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
                nextCursor = null;
                RaiseCommandStates();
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

    private async Task ReloadPendingThreadListAsync()
    {
        if (Interlocked.Exchange(ref threadListReloadPending, 0) != 0)
        {
            await ReloadThreadsAsync().ConfigureAwait(false);
        }
    }

    // Folder scopes pin the active conversation. The exact solution filter hides outside
    // rows without closing the conversation or changing its join state.
    private void KeepSelectedThreadRow()
    {
        bool selectedIsInScope = IsSolutionScope
            ? selectedThread is { } selectedSolutionThread && BelongsToCurrentSolution(selectedSolutionThread)
            : threadListWorkingDirectories is not null;
        if (selectedIsInScope
            && selectedThread is { } selected
            && string.IsNullOrWhiteSpace(selected.LinkedParentThreadId)
            && !Threads.Any(thread => string.Equals(thread.Id, selected.Id, StringComparison.Ordinal)))
        {
            Threads.Insert(0, selected);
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
        threadListScopesOwner = null;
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
        Volatile.Write(ref threadListReloadPending, 0);
        ThreadListScopes.Clear();
        ThreadListScopes.Add(new ThreadListScopeOption(AllConversationsScopeId, IsJapaneseUi ? "すべて" : "All"));
        AddCurrentSolutionScopeOption();
        selectedThreadListScopeId = string.IsNullOrWhiteSpace(CurrentSolutionPath)
            ? AllConversationsScopeId
            : CurrentSolutionScopeId;
        OnPropertyChanged(nameof(SelectedThreadListScopeId));
    }
}
