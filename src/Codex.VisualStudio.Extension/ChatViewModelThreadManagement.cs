using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using Codex.VisualStudio.Contracts;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Shell;

namespace Codex.VisualStudio.Extension;

/// <summary>Presentation state and commands for the conversation history management surface.</summary>
public sealed partial class ChatViewModel
{
    private const int MaximumThreadMutationMessageLength = 512;
    private static readonly TimeSpan HistorySectionCacheLifetime = TimeSpan.FromSeconds(30);

    private readonly object historySectionCacheGate = new();
    private HistorySectionCacheEntry? historySectionCache;
    private HistorySectionLoad? historySectionLoad;
    private long historySectionCacheRevision;

    private readonly record struct HistorySectionCacheKey(
        OwnerSnapshot Owner,
        long WorkspaceRevision,
        AccountState AccountState,
        string? AccountWorkspaceId,
        string? OriginIdentity,
        long CacheRevision);

    private sealed record HistorySectionCacheEntry(
        HistorySectionCacheKey Key,
        DateTimeOffset ExpiresAt,
        IReadOnlyList<ThreadSectionInfo> Sections);

    private sealed record HistorySectionLoad(
        HistorySectionCacheKey Key,
        Task<IReadOnlyList<ThreadSectionInfo>?> Task);

    private enum ThreadDeletePromptChoice
    {
        Delete,
        Cancel,
    }

    internal long ThreadListScopeGeneration => Interlocked.Read(ref threadListScopeGeneration);

    private bool showArchivedThreads;
    private string historySearchText = string.Empty;
    private string selectedThreadSectionId = string.Empty;
    private bool isHistoryDetailsExpanded;
    private string? selectedRevertTurnId;
    private string? pendingThreadMutation;
    private string? pendingMutationThreadId;
    private string? pendingMutationThreadTitle;
    private string? pendingMutationBeforeTurnId;
    private Guid? pendingDeletePromptId;
    private string? activeThreadSearchRequestId;
    private HashSet<string>? activeSearchEligibleThreads;
    private long activeHistorySearchScopeGeneration = -1;
    private readonly List<ThreadSearchHit> accumulatedHistorySearchHits = [];
    private readonly HashSet<string> accumulatedHistorySearchIds = new(StringComparer.Ordinal);
    private IReadOnlyList<ThreadSearchHit> activeHistorySearchPartialHits = Array.Empty<ThreadSearchHit>();
    private readonly Dictionary<string, string> linkedForkParentByChildId = new(StringComparer.Ordinal);
    private readonly object linkedForkIndexStateGate = new();
    private OwnerSnapshot? linkedForkIndexOwner;
    private OwnerSnapshot? threadManagementOwner;
    private string? selectedDeleteForkCheckThreadId;
    private bool? selectedDeleteForkCheckHasChildren;
    private bool selectedDeleteForkCheckPending;
    private bool selectedDeleteForkCheckFailed;
    private long selectedDeleteForkCheckGeneration;
    private bool threadManagementOwnerDataRefreshPending;
    private OwnerSnapshot? pendingMutationOwner;
    private bool useThreadListTitleSearchFallback;
    private string historyManagementStatusText = string.Empty;
    private long historyManagementGeneration;
    private CancellationTokenSource? historySearchCancellation;
    private readonly object historySearchCancellationGate = new();
    private IReadOnlyList<ThreadSectionInfo> threadSections = Array.Empty<ThreadSectionInfo>();
    private readonly bool isJapaneseUi = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ja", StringComparison.OrdinalIgnoreCase);

    [DataMember]
    public ObservableCollection<ThreadSectionOption> ThreadSections { get; } = [];

    [DataMember]
    public bool ShowArchivedThreads
    {
        get => showArchivedThreads;
        set
        {
            if (SetProperty(ref showArchivedThreads, value))
            {
                InvalidateHistorySummaryCache();
                OnPropertyChanged(nameof(ThreadArchiveActionText));
                _ = RefreshManagedThreadListAsync();
            }
        }
    }

    [DataMember]
    public string HistorySearchText
    {
        get => historySearchText;
        set
        {
            string normalized = value ?? string.Empty;
            if (SetProperty(ref historySearchText, normalized))
            {
                InvalidateHistorySummaryCache();
                useThreadListTitleSearchFallback = false;
                SearchHistoryCommand.RaiseCanExecuteChanged();
                if (string.IsNullOrWhiteSpace(normalized))
                {
                    CancelHistorySearch();
                    _ = RefreshManagedThreadListAsync();
                }
            }
        }
    }

    [DataMember]
    public string? SelectedThreadSectionId
    {
        get => selectedThreadSectionId;
        set
        {
            // A selector can temporarily lose selection while Remote UI reconciles its items.
            if (value is null && ThreadSections.Any(option => option.Id == selectedThreadSectionId))
            {
                OnPropertyChanged(nameof(SelectedThreadSectionId));
                return;
            }

            if (SetProperty(ref selectedThreadSectionId, value ?? string.Empty))
            {
                InvalidateHistorySummaryCache();
                _ = RefreshManagedThreadListAsync();
            }
        }
    }

    [DataMember]
    public bool IsHistoryDetailsExpanded
    {
        get => isHistoryDetailsExpanded;
        set => SetProperty(ref isHistoryDetailsExpanded, value);
    }

    [DataMember]
    public string? SelectedRevertTurnId
    {
        get => selectedRevertTurnId;
        set
        {
            if (SetProperty(ref selectedRevertTurnId, value))
            {
                RevertThreadCommand.RaiseCanExecuteChanged();
            }
        }
    }

    [DataMember]
    public bool IsThreadMutationConfirmationOpen => pendingThreadMutation == "revert";

    [DataMember]
    public string ThreadMutationConfirmationText => pendingThreadMutation switch
    {
        "delete" => IsJapaneseUi
            ? $"「{pendingMutationThreadTitle ?? SafeThreadTitle(pendingMutationThreadId)}」を完全に削除します。この操作は取り消せません。ローカルファイルの変更は保持されます。"
            : $"Permanently delete “{pendingMutationThreadTitle ?? SafeThreadTitle(pendingMutationThreadId)}”? This cannot be undone. Local file changes are preserved.",
        "revert" => IsJapaneseUi
            ? $"「{pendingMutationThreadTitle ?? SafeThreadTitle(pendingMutationThreadId)}」の選択したターンとそれ以降を会話履歴から削除します。ローカルファイルの変更は元に戻りません。"
            : $"Revert “{pendingMutationThreadTitle ?? SafeThreadTitle(pendingMutationThreadId)}” to before the selected turn? This turn and every later turn will be removed from conversation history. Local file changes will not be reverted.",
        _ => string.Empty,
    };

    [DataMember]
    public string ThreadManagementStatusText => LimitThreadManagementStatusText(markdown.ToSafeText(historyManagementStatusText));

    [DataMember]
    public string ThreadArchiveActionText => SelectedThread?.Archived == true
        ? (IsJapaneseUi ? "アーカイブ解除" : "Unarchive")
        : (IsJapaneseUi ? "アーカイブ" : "Archive");

    [DataMember] public string ArchivedToggleText => IsJapaneseUi ? "アーカイブ済みの会話を表示" : "Show archived conversations";
    [DataMember] public string HistoryHeaderText => IsJapaneseUi ? "会話履歴" : "Conversation history";
    [DataMember] public string HistoryCloseButtonText => IsJapaneseUi ? "閉じる" : "Close history";
    [DataMember] public string HistoryListAutomationName => IsJapaneseUi ? "会話履歴一覧" : "Conversation history list";
    [DataMember] public string HistoryViewResetButtonText => IsJapaneseUi ? "初期状態に戻す" : "Reset";
    [DataMember] public string HistoryViewResetAutomationName => IsJapaneseUi ? "会話履歴を初期状態に戻す" : "Reset conversation history view";
    [DataMember] public string HistoryViewResetHelpText => IsJapaneseUi
        ? "検索と絞り込み、履歴の選択、関連会話を解除して、すべての未アーカイブ会話を表示します。現在の会話はそのままです。"
        : "Clears the search, filters, history selection, and related conversations, then shows all unarchived conversations. The active conversation stays open.";
    [DataMember] public string HistoryDetailsHeaderText => IsJapaneseUi ? "現在の会話と操作" : "Current conversation and actions";
    [DataMember] public string HistorySearchToolTipText => IsJapaneseUi ? "会話のタイトルとメッセージを検索" : "Search conversation titles and messages";
    [DataMember] public string SectionFilterToolTipText => IsJapaneseUi ? "セクションで会話を絞り込む" : "Filter conversations by section";
    [DataMember] public string ThreadMutationConfirmHeading => pendingThreadMutation switch { "delete" => IsJapaneseUi ? "会話の削除を確認" : "Confirm conversation deletion", "revert" => IsJapaneseUi ? "会話を戻すことを確認" : "Confirm conversation revert", _ => IsJapaneseUi ? "会話の変更を確認" : "Confirm conversation change" };
    [DataMember] public string ThreadMutationConfirmButtonText => pendingThreadMutation switch { "delete" => IsJapaneseUi ? "完全に削除" : "Delete permanently", "revert" => IsJapaneseUi ? "この位置に戻す" : "Revert to this turn", _ => IsJapaneseUi ? "確認" : "Confirm" };
    [DataMember] public string ThreadMutationCancelButtonText => IsJapaneseUi ? "キャンセル" : "Cancel";
    [DataMember] public string ThreadDeleteButtonText => IsJapaneseUi ? "会話を削除" : "Delete conversation";
    [DataMember] public string ThreadArchiveAutomationName => IsJapaneseUi ? "選択した会話をアーカイブまたは解除" : "Archive or unarchive selected conversation";
    [DataMember] public string ArchivedToggleAutomationName => ArchivedToggleText;
    [DataMember] public string ThreadSectionsAutomationName => IsJapaneseUi ? "会話のセクションで絞り込む" : "Filter conversations by section";
    [DataMember] public string HistorySearchAutomationName => IsJapaneseUi ? "会話履歴を検索" : "Search conversation history";
    [DataMember] public string ThreadDeleteAutomationName => IsJapaneseUi ? "選択した会話を削除" : "Delete selected conversation";
    [DataMember] public string ThreadMutationConfirmAutomationName => pendingThreadMutation == "delete" ? (IsJapaneseUi ? "削除を確定" : "Confirm deletion") : (IsJapaneseUi ? "戻す操作を確定" : "Confirm revert");
    [DataMember] public string ThreadMutationCancelAutomationName => IsJapaneseUi ? "操作をキャンセル" : "Cancel conversation change";
    [DataMember] public string ThreadRevertButtonText => IsJapaneseUi ? "選択したターンの前に戻す" : "Revert before turn";
    [DataMember] public string ThreadRevertTurnSelectorToolTip => IsJapaneseUi ? "選択したターンとそれ以降を削除します" : "Remove the selected turn and all following turns";
    [DataMember] public string ThreadRevertTurnSelectorAutomationName => IsJapaneseUi ? "会話履歴を戻すターンを選択" : "Select the turn to revert the conversation to";
    [DataMember] public string ThreadRevertButtonAutomationName => IsJapaneseUi ? "選択したターンの前に会話を戻す" : "Revert conversation before selected turn";

    [DataMember]
    public bool HasThreadManagementStatus => !string.IsNullOrWhiteSpace(historyManagementStatusText);

    [DataMember]
    public bool CanDeleteSelectedThread
    {
        get
        {
            lock (linkedForkIndexStateGate)
            {
                EnsureLinkedForkStateOwner();
                return SelectedThread is { } thread
                    && !IsThreadRunning(thread.Id)
                    && string.Equals(selectedDeleteForkCheckThreadId, thread.Id, StringComparison.Ordinal)
                    && (selectedDeleteForkCheckHasChildren == false || selectedDeleteForkCheckFailed)
                    && !selectedDeleteForkCheckPending
                    && Status.State == WorkerConnectionState.Ready;
            }
        }
    }

    [DataMember]
    public bool CanRevertSelectedThread => SelectedThread is { } thread
        && IsThreadJoined
        && Status.TurnId is null
        && ThreadTurns.Count > 0
        && !string.IsNullOrWhiteSpace(SelectedRevertTurnId)
        && Status.State == WorkerConnectionState.Ready;

    [DataMember]
    public string ThreadManagementDeleteUnavailableText
    {
        get
        {
            if (SelectedThread is not { } thread)
            {
                return string.Empty;
            }

            if (Status.State != WorkerConnectionState.Ready)
            {
                return IsJapaneseUi
                    ? "アプリサーバーがReady状態ではないため、会話を削除できません。"
                    : "The conversation cannot be deleted while the app server is not ready.";
            }

            if (IsThreadRunning(thread.Id))
            {
                return IsJapaneseUi
                    ? "この会話のターン実行中は削除できません。"
                    : "This conversation cannot be deleted while a turn is running.";
            }

            lock (linkedForkIndexStateGate)
            {
                EnsureLinkedForkStateOwner();
                if (!string.Equals(selectedDeleteForkCheckThreadId, thread.Id, StringComparison.Ordinal)
                    || selectedDeleteForkCheckPending
                    || selectedDeleteForkCheckHasChildren is null && !selectedDeleteForkCheckFailed)
                {
                    return IsJapaneseUi
                        ? "選択した会話のフォーク関係を確認中のため、削除できません。"
                        : "The selected conversation's linked conversations are being checked.";
                }

                if (selectedDeleteForkCheckFailed)
                {
                    return IsJapaneseUi
                        ? "選択した会話のフォーク関係を確認できませんでした。削除を選ぶと確認を再試行します。"
                        : "The selected conversation's linked conversations could not be verified. Choose Delete to retry the check; deletion remains blocked until it succeeds.";
                }

                if (selectedDeleteForkCheckHasChildren == true)
                {
                    return IsJapaneseUi
                        ? "リンクされた子会話が残っている親会話は削除できません。"
                        : "A parent conversation cannot be deleted while linked child conversations remain.";
                }
            }

            return string.Empty;
        }
    }

    [DataMember]
    public bool ShowThreadManagementDeleteUnavailable
        => SelectedThread is not null && (!CanDeleteSelectedThread || IsSelectedDeleteForkCheckFailed);

    private bool IsSelectedDeleteForkCheckFailed
    {
        get
        {
            lock (linkedForkIndexStateGate)
            {
                EnsureLinkedForkStateOwner();
                return SelectedThread is { } thread
                    && string.Equals(selectedDeleteForkCheckThreadId, thread.Id, StringComparison.Ordinal)
                    && selectedDeleteForkCheckFailed;
            }
        }
    }

    [DataMember]
    public bool ShowThreadRevertControls => SelectedThread is not null && IsThreadJoined;

    [DataMember]
    public bool HasSelectedThread => SelectedThread is not null;

    private AsyncCommand? searchHistoryCommand;
    private AsyncCommand? resetHistoryViewCommand;
    private AsyncCommand? archiveThreadCommand;
    private AsyncCommand? deleteThreadCommand;
    private AsyncCommand? revertThreadCommand;
    private AsyncCommand? confirmThreadMutationCommand;
    private AsyncCommand? cancelThreadMutationCommand;

    [DataMember] public AsyncCommand SearchHistoryCommand => searchHistoryCommand ??= new AsyncCommand(parameter =>
    {
        string searchText = parameter as string ?? HistorySearchText;
        HistorySearchText = searchText;

        return string.IsNullOrWhiteSpace(searchText) ? Task.CompletedTask : SearchHistoryAsync();
    });
    [DataMember] public AsyncCommand ResetHistoryViewCommand => resetHistoryViewCommand ??= new AsyncCommand(ResetHistoryViewAsync);
    [DataMember] public AsyncCommand ArchiveThreadCommand => archiveThreadCommand ??= new AsyncCommand(ArchiveSelectedThreadAsync, () => SelectedThread is { } t && !IsThreadRunning(t.Id) && Status.State == WorkerConnectionState.Ready);
    [DataMember] public AsyncCommand DeleteThreadCommand => deleteThreadCommand ??= new AsyncCommand(RequestDeleteSelectedThreadAsync, () => CanDeleteSelectedThread && pendingThreadMutation is null);
    [DataMember] public AsyncCommand RevertThreadCommand => revertThreadCommand ??= new AsyncCommand(RequestRevertSelectedThreadAsync, () => CanRevertSelectedThread && pendingThreadMutation is null);
    [DataMember] public AsyncCommand ConfirmThreadMutationCommand => confirmThreadMutationCommand ??= new AsyncCommand(() => ConfirmThreadMutationAsync(), () => IsThreadMutationConfirmationOpen);
    [DataMember] public AsyncCommand CancelThreadMutationCommand => cancelThreadMutationCommand ??= new AsyncCommand(CancelThreadMutationAsync, () => IsThreadMutationConfirmationOpen);

    private bool IsJapaneseUi => isJapaneseUi;

    private string SafeThreadTitle(string? threadId, string? fallbackTitle = null)
    {
        string? title = ThreadRows.FirstOrDefault(row => row.Id == threadId)?.Preview;
        if (string.IsNullOrWhiteSpace(title))
        {
            title = Threads.FirstOrDefault(thread => thread.Id == threadId)?.Preview;
        }
        if (string.IsNullOrWhiteSpace(title))
        {
            title = fallbackTitle;
        }
        if (string.IsNullOrWhiteSpace(title) && SelectedThread is { } selected && selected.Id == threadId)
        {
            title = selected.Preview;
        }
        if (string.IsNullOrWhiteSpace(title))
        {
            return IsJapaneseUi ? "タイトルなしの会話" : "Untitled conversation";
        }

        return SafeMarkdownService.ToSafeLiteralText(title);
    }

    private bool IsThreadRunning(string threadId)
        => Status.TurnId is not null && string.Equals(Status.ThreadId, threadId, StringComparison.Ordinal);

    internal void TrackLinkedForkRelationship(ThreadSummary thread)
    {
        bool selectedParentHasChild = false;
        lock (linkedForkIndexStateGate)
        {
            EnsureLinkedForkStateOwner();
            if (string.IsNullOrWhiteSpace(thread.LinkedParentThreadId))
            {
                // A summary may omit its parent relationship. Only an explicit deletion
                // notification can safely remove a previously observed fork link.
                return;
            }

            linkedForkParentByChildId[thread.Id] = thread.LinkedParentThreadId;
            if (string.Equals(SelectedThread?.Id, thread.LinkedParentThreadId, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref selectedDeleteForkCheckGeneration);
                selectedDeleteForkCheckThreadId = thread.LinkedParentThreadId;
                selectedDeleteForkCheckHasChildren = true;
                selectedDeleteForkCheckPending = false;
                selectedDeleteForkCheckFailed = false;
                selectedParentHasChild = true;
            }
        }

        if (selectedParentHasChild)
        {
            NotifyThreadManagementCanExecuteChanged();
        }
    }

    private void EnsureSelectedDeleteForkCheckStarted()
    {
        if (Status.State != WorkerConnectionState.Ready || SelectedThread is not { } thread)
        {
            return;
        }

        OwnerSnapshot owner = CaptureOwnerSnapshot();
        lock (linkedForkIndexStateGate)
        {
            EnsureLinkedForkStateOwner();
            if (string.Equals(selectedDeleteForkCheckThreadId, thread.Id, StringComparison.Ordinal)
                && (selectedDeleteForkCheckPending
                    || selectedDeleteForkCheckHasChildren is not null
                    || selectedDeleteForkCheckFailed))
            {
                return;
            }
        }

        _ = RefreshSelectedDeleteForkCheckAsync(owner, thread.Id, lifetime.Token);
    }

    private async Task<bool?> RefreshSelectedDeleteForkCheckAsync(
        OwnerSnapshot owner,
        string threadId,
        CancellationToken cancellationToken)
    {
        long generation = Interlocked.Increment(ref selectedDeleteForkCheckGeneration);
        bool started = false;
        await OnUiAsync(() =>
        {
            if (generation != Interlocked.Read(ref selectedDeleteForkCheckGeneration)
                || !IsCurrentOwner(owner)
                || !string.Equals(SelectedThread?.Id, threadId, StringComparison.Ordinal))
            {
                return;
            }

            lock (linkedForkIndexStateGate)
            {
                selectedDeleteForkCheckThreadId = threadId;
                selectedDeleteForkCheckHasChildren = null;
                selectedDeleteForkCheckPending = true;
                selectedDeleteForkCheckFailed = false;
            }
            started = true;
            NotifyThreadManagementCanExecuteChanged();
        }).ConfigureAwait(false);
        if (!started)
        {
            return null;
        }

        bool? hasChildren = null;
        bool failed = false;
        try
        {
            hasChildren = await ReadSelectedThreadHasLinkedChildrenAsync(owner, threadId, generation, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception)
        {
            ExtensionDiagnostics.Write("Selected conversation linked-fork check failed", exception);
            failed = true;
        }

        bool applied = false;
        await OnUiAsync(() =>
        {
            if (!IsCurrentSelectedDeleteForkCheck(owner, threadId, generation))
            {
                return;
            }

            lock (linkedForkIndexStateGate)
            {
                selectedDeleteForkCheckThreadId = threadId;
                selectedDeleteForkCheckHasChildren = hasChildren;
                selectedDeleteForkCheckPending = false;
                selectedDeleteForkCheckFailed = failed;
            }
            applied = true;
            NotifyThreadManagementCanExecuteChanged();
        }).ConfigureAwait(false);

        return applied ? hasChildren : null;
    }

    private async Task<bool?> ReadSelectedThreadHasLinkedChildrenAsync(
        OwnerSnapshot owner,
        string threadId,
        long generation,
        CancellationToken cancellationToken)
    {
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (int pageNumber = 0; pageNumber < 100; pageNumber++)
        {
            ForkThreadResult page = await bridge.ForkThreadAsync(StampOwner(new ForkThreadRequest
            {
                ThreadId = threadId,
                ListLinkedForks = true,
                Cursor = cursor,
            }, owner), cancellationToken).ConfigureAwait(false);
            if (!IsCurrentSelectedDeleteForkCheck(owner, threadId, generation))
            {
                return null;
            }

            if (!page.IsSupported)
            {
                throw new InvalidOperationException(page.UnavailableReason ?? "Linked-fork discovery is unavailable.");
            }

            if (page.RelatedThreads.Count > 0)
            {
                return true;
            }

            cursor = page.NextCursor;
            if (string.IsNullOrWhiteSpace(cursor))
            {
                return false;
            }

            if (!seenCursors.Add(cursor) || pageNumber == 99)
            {
                throw new InvalidDataException("Linked-fork discovery did not terminate within its paging bounds.");
            }
        }

        throw new InvalidDataException("Linked-fork discovery did not terminate within its paging bounds.");
    }

    private bool IsCurrentSelectedDeleteForkCheck(OwnerSnapshot owner, string threadId, long generation)
    {
        if (lifetime.IsCancellationRequested
            || generation != Interlocked.Read(ref selectedDeleteForkCheckGeneration)
            || !IsCurrentOwner(owner))
        {
            return false;
        }

        lock (linkedForkIndexStateGate)
        {
            return string.Equals(selectedDeleteForkCheckThreadId, threadId, StringComparison.Ordinal);
        }
    }

    private void EnsureLinkedForkStateOwner()
    {
        lock (linkedForkIndexStateGate)
        {
            OwnerSnapshot owner = CaptureOwnerSnapshot();
            if (linkedForkIndexOwner is OwnerSnapshot current && current == owner)
            {
                return;
            }

            linkedForkParentByChildId.Clear();
            linkedForkIndexOwner = owner;
            Interlocked.Increment(ref selectedDeleteForkCheckGeneration);
            selectedDeleteForkCheckThreadId = null;
            selectedDeleteForkCheckHasChildren = null;
            selectedDeleteForkCheckPending = false;
            selectedDeleteForkCheckFailed = false;
        }
    }

    private async Task RefreshManagedThreadListAsync()
    {
        ExtensionDiagnostics.WriteEvent("thread/list", "history_refresh_started", "local");
        CancelHistorySearchAndAdvanceGeneration();
        SelectedRevertTurnId = null;
        long historyGeneration = Interlocked.Read(ref historyManagementGeneration);
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        if (lifetime.IsCancellationRequested
            || historyGeneration != Interlocked.Read(ref historyManagementGeneration)
            || !IsCurrentOwner(owner))
        {
            return;
        }

        bool useTitleSearchFallback = !settings.ExperimentalApiEnabled;
        await OnUiAsync(() =>
        {
            if (!lifetime.IsCancellationRequested
                && historyGeneration == Interlocked.Read(ref historyManagementGeneration)
                && IsCurrentOwner(owner))
            {
                useThreadListTitleSearchFallback = useTitleSearchFallback;
            }
        }).ConfigureAwait(false);
        if (lifetime.IsCancellationRequested
            || historyGeneration != Interlocked.Read(ref historyManagementGeneration)
            || !IsCurrentOwner(owner))
        {
            return;
        }

        if (settings.ExperimentalApiEnabled && !string.IsNullOrWhiteSpace(historySearchText))
        {
            await SearchHistoryAsync().ConfigureAwait(false);
            return;
        }

        if (IsHistoryOpen)
        {
            _ = LoadThreadSectionsAsync();
        }

        await RefreshManagedListForCurrentViewAsync(
            owner,
            IsJapaneseUi ? "会話一覧を更新しました。" : "Conversation list refreshed.",
            lifetime.Token).ConfigureAwait(false);
        ExtensionDiagnostics.WriteEvent("thread/list", "history_refresh_returned", "local");
    }

    private async Task ResetHistoryViewAsync()
    {
        // Reset changes the view, not the account or its conversations. Keep the verified
        // default pages available for scope switches while the live refresh is pending.
        InvalidateHistorySectionCache();
        CancellationTokenSource? retiredSearch = null;
        await OnUiAsync(() =>
        {
            // Invalidate an already queued scope selection before applying the reset defaults.
            Interlocked.Increment(ref threadListScopeSelectionGeneration);
            SelectDefaultHistoryScope();
            SetOriginConfirmation(null);
            ApplySolutionHistoryBoundary();

            if (showArchivedThreads)
            {
                showArchivedThreads = false;
                OnPropertyChanged(nameof(ShowArchivedThreads));
                OnPropertyChanged(nameof(ThreadArchiveActionText));
            }

            if (!string.Equals(selectedThreadSectionId, string.Empty, StringComparison.Ordinal))
            {
                selectedThreadSectionId = string.Empty;
                OnPropertyChanged(nameof(SelectedThreadSectionId));
            }

            if (historySearchText.Length > 0)
            {
                historySearchText = string.Empty;
                OnPropertyChanged(nameof(HistorySearchText));
            }

            useThreadListTitleSearchFallback = false;
            nextCursor = null;
            historyHasAdditionalPages = false;
            ClearHistoryRowSelection();
            SelectedRevertTurnId = null;
            ClearRelatedConversationsForHistoryReset();
            ClearPendingThreadMutation();
            IsHistoryDetailsExpanded = false;

            if (historyManagementStatusText.Length > 0)
            {
                historyManagementStatusText = string.Empty;
                OnPropertyChanged(nameof(ThreadManagementStatusText));
                OnPropertyChanged(nameof(HasThreadManagementStatus));
            }

            // Publish the new view state before advancing its generations. A concurrent
            // search either retires with the old generation or observes the complete defaults.
            lock (threadHistoryStateGate)
            {
                lock (historySearchCancellationGate)
                {
                    threadListWorkingDirectories = null;
                    accumulatedHistorySearchHits.Clear();
                    accumulatedHistorySearchIds.Clear();
                    activeHistorySearchPartialHits = Array.Empty<ThreadSearchHit>();
                    activeSearchEligibleThreads = null;
                    Interlocked.Increment(ref threadListScopeGeneration);
                    retiredSearch = RetireHistorySearchAndAdvanceGenerationLocked();
                }
            }

            SearchHistoryCommand.RaiseCanExecuteChanged();
            NotifyThreadManagementCanExecuteChanged();
        }).ConfigureAwait(false);

        retiredSearch?.Cancel();
        await RefreshManagedThreadListAsync().ConfigureAwait(false);
    }

    private ListThreadsRequest CreateManagedThreadListRequest(IReadOnlyList<string>? workingDirectories, string? cursor = null)
        => new()
        {
            Cursor = cursor,
            WorkingDirectories = workingDirectories,
            Archived = showArchivedThreads,
            SectionId = string.IsNullOrWhiteSpace(selectedThreadSectionId) ? null : selectedThreadSectionId,
            SearchTerm = (!settings.ExperimentalApiEnabled || useThreadListTitleSearchFallback)
                && !string.IsNullOrWhiteSpace(historySearchText)
                    ? historySearchText.Trim()
                    : null,
        };

    private async Task LoadThreadSectionsAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        HistorySectionCacheKey key;
        TaskCompletionSource<IReadOnlyList<ThreadSectionInfo>?>? completion = null;
        Task<IReadOnlyList<ThreadSectionInfo>?> loadTask;
        IReadOnlyList<ThreadSectionInfo>? cachedSections = null;
        lock (historySectionCacheGate)
        {
            key = new HistorySectionCacheKey(
                owner,
                Interlocked.Read(ref workspaceRevision),
                Account.State,
                Account.WorkspaceId,
                OriginIdentity,
                historySectionCacheRevision);
            DateTimeOffset now = timeProvider.GetUtcNow();
            if (historySectionCache is { } cache
                && cache.Key == key
                && now < cache.ExpiresAt)
            {
                cachedSections = cache.Sections;
                loadTask = Task.FromResult<IReadOnlyList<ThreadSectionInfo>?>(cachedSections);
            }
            else if (historySectionLoad is { } existing && existing.Key == key)
            {
                loadTask = existing.Task;
            }
            else
            {
                completion = new TaskCompletionSource<IReadOnlyList<ThreadSectionInfo>?>(TaskCreationOptions.RunContinuationsAsynchronously);
                loadTask = completion.Task;
                historySectionLoad = new HistorySectionLoad(key, loadTask);
            }
        }

        if (completion is not null)
        {
            _ = FetchThreadSectionsAsync(key, owner, completion);
        }

        try
        {
            IReadOnlyList<ThreadSectionInfo>? sections = await loadTask.ConfigureAwait(false);
            if (sections is null || !IsCurrentHistorySectionCacheKey(key))
            {
                return;
            }

            await OnUiAsync(() =>
            {
                if (!IsCurrentOwner(owner)
                    || !IsCurrentHistorySectionCacheKey(key))
                {
                    return;
                }

                threadSections = sections;
                ReconcileThreadSectionOptions(sections);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write($"Thread section list failed ({ex.GetType().Name}).");
        }
    }

    private async Task FetchThreadSectionsAsync(
        HistorySectionCacheKey key,
        OwnerSnapshot owner,
        TaskCompletionSource<IReadOnlyList<ThreadSectionInfo>?> completion)
    {
        try
        {
            ThreadSectionsResult result = await bridge.ListThreadSectionsAsync(
                StampOwner(new GetThreadListScopesRequest(), owner), lifetime.Token).ConfigureAwait(false);
            if (!MatchesOwner(result, owner) || !IsCurrentHistorySectionCacheKey(key))
            {
                completion.TrySetResult(null);
                return;
            }

            IReadOnlyList<ThreadSectionInfo> sections = result.Sections.ToArray();
            lock (historySectionCacheGate)
            {
                if (IsCurrentHistorySectionCacheKey(key))
                {
                    historySectionCache = new HistorySectionCacheEntry(
                        key,
                        timeProvider.GetUtcNow().Add(HistorySectionCacheLifetime),
                        sections);
                }
            }
            completion.TrySetResult(sections);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            completion.TrySetResult(null);
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write($"Thread section list failed ({ex.GetType().Name}).");
            completion.TrySetResult(null);
        }
        finally
        {
            lock (historySectionCacheGate)
            {
                if (historySectionLoad is { } current && current.Key == key && ReferenceEquals(current.Task, completion.Task))
                {
                    historySectionLoad = null;
                }
            }
        }
    }

    private bool IsCurrentHistorySectionCacheKey(HistorySectionCacheKey key)
        => key.Owner == CaptureOwnerSnapshot()
            && key.WorkspaceRevision == Interlocked.Read(ref workspaceRevision)
            && key.AccountState == Account.State
            && string.Equals(key.AccountWorkspaceId, Account.WorkspaceId, StringComparison.Ordinal)
            && string.Equals(key.OriginIdentity, OriginIdentity, StringComparison.Ordinal)
            && key.CacheRevision == Interlocked.Read(ref historySectionCacheRevision);

    private void InvalidateHistorySectionCache()
    {
        lock (historySectionCacheGate)
        {
            Interlocked.Increment(ref historySectionCacheRevision);
            historySectionCache = null;
        }
    }

    private void ClearHistorySectionsForOriginChange()
    {
        InvalidateHistorySectionCache();
        threadSections = Array.Empty<ThreadSectionInfo>();
        ResetThreadSectionOptions();
    }

    private ThreadSectionOption CreateAllSectionsOption()
        => new(string.Empty, IsJapaneseUi ? "すべてのセクション" : "All sections");

    private void ResetThreadSectionOptions()
    {
        // Keep the default option alive so the host always has a matching selection.
        selectedThreadSectionId = string.Empty;
        while (ThreadSections.Count > 1)
        {
            ThreadSections.RemoveAt(ThreadSections.Count - 1);
        }
        OnPropertyChanged(nameof(SelectedThreadSectionId));
    }

    private void ReconcileThreadSectionOptions(IReadOnlyList<ThreadSectionInfo> sections)
    {
        var desired = new List<ThreadSectionOption>(sections.Count + 1)
        {
            CreateAllSectionsOption(),
        };
        desired.AddRange(sections.Select(section => new ThreadSectionOption(
            section.Id,
            SafeMarkdownService.ToSafeLiteralText(section.Name))));

        for (int index = 0; index < desired.Count; index++)
        {
            ThreadSectionOption option = desired[index];
            if (index < ThreadSections.Count && string.Equals(ThreadSections[index].Id, option.Id, StringComparison.Ordinal))
            {
                if (!string.Equals(ThreadSections[index].Name, option.Name, StringComparison.Ordinal))
                {
                    ThreadSections[index] = option;
                }
                continue;
            }

            int existingIndex = -1;
            for (int candidateIndex = index + 1; candidateIndex < ThreadSections.Count; candidateIndex++)
            {
                if (string.Equals(ThreadSections[candidateIndex].Id, option.Id, StringComparison.Ordinal))
                {
                    existingIndex = candidateIndex;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                ThreadSections.Move(existingIndex, index);
                if (!string.Equals(ThreadSections[index].Name, option.Name, StringComparison.Ordinal))
                {
                    ThreadSections[index] = option;
                }
            }
            else
            {
                ThreadSections.Insert(index, option);
            }
        }

        while (ThreadSections.Count > desired.Count)
        {
            ThreadSections.RemoveAt(ThreadSections.Count - 1);
        }

        if (!string.IsNullOrWhiteSpace(selectedThreadSectionId)
            && !desired.Any(option => string.Equals(option.Id, selectedThreadSectionId, StringComparison.Ordinal)))
        {
            SelectedThreadSectionId = string.Empty;
        }
    }

    internal async Task SearchHistoryAsync()
    {
        string term = HistorySearchText.Trim();
        if (term.Length == 0)
        {
            await RefreshManagedThreadListAsync().ConfigureAwait(false);
            return;
        }

        useThreadListTitleSearchFallback = !settings.ExperimentalApiEnabled;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        CancellationToken cancellationToken = cancellation.Token;
        long scopeGeneration;
        IReadOnlyList<string>? workingDirectories;
        long requestGeneration;
        CancellationTokenSource? previousSearch;
        lock (threadHistoryStateGate)
        {
            lock (historySearchCancellationGate)
            {
                scopeGeneration = Interlocked.Read(ref threadListScopeGeneration);
                workingDirectories = threadListWorkingDirectories?.ToArray();
                activeThreadSearchRequestId = null;
                activeSearchEligibleThreads = null;
                previousSearch = historySearchCancellation;
                historySearchCancellation = cancellation;
                requestGeneration = Interlocked.Increment(ref historyManagementGeneration);
                Interlocked.Exchange(ref activeHistorySearchScopeGeneration, scopeGeneration);
            }
        }
        previousSearch?.Cancel();
        lock (threadHistoryStateGate)
        {
            accumulatedHistorySearchHits.Clear();
            accumulatedHistorySearchIds.Clear();
            activeHistorySearchPartialHits = Array.Empty<ThreadSearchHit>();
        }

        bool useExperimentalSearchResults = settings.ExperimentalApiEnabled;
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        try
        {
            if (cancellationToken.IsCancellationRequested
                || requestGeneration != Interlocked.Read(ref historyManagementGeneration)
                || scopeGeneration != Interlocked.Read(ref threadListScopeGeneration)
                || !IsCurrentOwner(owner))
            {
                return;
            }

            if (settings.ExperimentalApiEnabled)
            {
                HashSet<string>? eligibleThreads = await LoadEligibleSearchThreadIdsAsync(
                    owner, workingDirectories, scopeGeneration, cancellationToken).ConfigureAwait(false);
                lock (historySearchCancellationGate)
                {
                    if (cancellationToken.IsCancellationRequested
                        || requestGeneration != Interlocked.Read(ref historyManagementGeneration)
                        || scopeGeneration != Interlocked.Read(ref threadListScopeGeneration)
                        || !IsCurrentOwner(owner))
                    {
                        return;
                    }

                    activeSearchEligibleThreads = eligibleThreads;
                }

                var seenCursors = new HashSet<string>(StringComparer.Ordinal);
                string? cursor = null;
                bool finalSearchPageSeen = false;
                for (int pageNumber = 0; pageNumber < 100; pageNumber++)
                {
                    string requestId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
                    lock (historySearchCancellationGate)
                    {
                        if (cancellationToken.IsCancellationRequested
                            || requestGeneration != Interlocked.Read(ref historyManagementGeneration)
                            || scopeGeneration != Interlocked.Read(ref threadListScopeGeneration)
                            || !IsCurrentOwner(owner))
                        {
                            return;
                        }

                        activeThreadSearchRequestId = requestId;
                    }

                    await OnUiAsync(() =>
                    {
                        lock (threadHistoryStateGate)
                        {
                            if (!cancellationToken.IsCancellationRequested
                                && requestGeneration == Interlocked.Read(ref historyManagementGeneration)
                                && scopeGeneration == Interlocked.Read(ref threadListScopeGeneration)
                                && IsCurrentOwner(owner)
                                && string.Equals(activeThreadSearchRequestId, requestId, StringComparison.Ordinal))
                            {
                                activeHistorySearchPartialHits = Array.Empty<ThreadSearchHit>();
                                ApplyThreadSearchHits(FilterEligibleSearchHits(accumulatedHistorySearchHits, eligibleThreads));
                            }
                        }
                    }).ConfigureAwait(false);

                    ThreadSearchResult result = await bridge.SearchThreadsAsync(
                        StampOwner(new ThreadSearchRequest
                        {
                            SearchTerm = term,
                            Archived = showArchivedThreads,
                            Cursor = cursor,
                            RequestId = requestId,
                        }, owner),
                        cancellationToken).ConfigureAwait(false);
                    if (cancellationToken.IsCancellationRequested
                        || requestGeneration != Interlocked.Read(ref historyManagementGeneration)
                        || scopeGeneration != Interlocked.Read(ref threadListScopeGeneration)
                        || !IsCurrentOwner(owner))
                    {
                        return;
                    }

                    if (!result.IsSupported)
                    {
                        if (cursor is not null)
                        {
                            throw new InvalidDataException("Thread search became unsupported after returning a cursor.");
                        }

                        useThreadListTitleSearchFallback = true;
                        useExperimentalSearchResults = false;
                        await RefreshManagedListForCurrentViewAsync(
                            owner,
                            IsJapaneseUi ? "タイトルの検索結果を表示しています。" : "Showing title search results.",
                            cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (!MatchesOwner(result, owner))
                    {
                        return;
                    }

                    bool complete = string.IsNullOrWhiteSpace(result.NextCursor);
                    cursor = result.NextCursor;
                    if (cursor is not null && !seenCursors.Add(cursor))
                    {
                        throw new InvalidDataException("Thread search repeated a page cursor.");
                    }
                    bool pageLimitReached = !complete && pageNumber == 99;

                    await OnUiAsync(() =>
                    {
                        lock (threadHistoryStateGate)
                        {
                            if (cancellation.IsCancellationRequested
                                || requestGeneration != Interlocked.Read(ref historyManagementGeneration)
                                || scopeGeneration != Interlocked.Read(ref threadListScopeGeneration)
                                || !IsCurrentOwner(owner)
                                || !string.Equals(activeThreadSearchRequestId, requestId, StringComparison.Ordinal))
                            {
                                return;
                            }

                            if (!finalSearchPageSeen)
                            {
                                accumulatedHistorySearchHits.Clear();
                                accumulatedHistorySearchIds.Clear();
                                finalSearchPageSeen = true;
                            }

                            MergeHistorySearchHits(result.Results);
                            activeHistorySearchPartialHits = Array.Empty<ThreadSearchHit>();
                            activeThreadSearchRequestId = null;
                            ApplyThreadSearchHits(FilterEligibleSearchHits(accumulatedHistorySearchHits, eligibleThreads));
                            HistoryStatusText = complete
                                ? (IsJapaneseUi ? "検索結果を表示しています。" : "Showing search results.")
                                : pageLimitReached
                                    ? (IsJapaneseUi ? "検索を100ページで停止し、取得済みの結果を表示しています。" : "Search stopped at the 100-page limit. Showing results retrieved so far.")
                                    : (IsJapaneseUi ? "検索を続けています…" : "Searching more results…");
                            nextCursor = null;
                            historyHasAdditionalPages = false;
                            OnPropertyChanged(nameof(ThreadRows));
                        }
                    }).ConfigureAwait(false);

                    if (complete || pageLimitReached)
                    {
                        break;
                    }
                }
            }
            else
            {
                // The stable thread/list title filter remains available when experimental APIs are off.
                await RefreshManagedListForCurrentViewAsync(owner,
                    IsJapaneseUi ? "タイトルの検索結果を表示しています。" : "Showing title search results.",
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write($"Thread search failed ({ex.GetType().Name}).");
            await OnUiAsync(() =>
            {
                if (!cancellationToken.IsCancellationRequested
                    && requestGeneration == Interlocked.Read(ref historyManagementGeneration)
                    && scopeGeneration == Interlocked.Read(ref threadListScopeGeneration)
                    && IsCurrentOwner(owner))
                {
                    historyManagementStatusText = IsJapaneseUi ? "検索できませんでした。再試行してください。" : "Search failed. Try again.";
                    OnPropertyChanged(nameof(ThreadManagementStatusText));
                    OnPropertyChanged(nameof(HasThreadManagementStatus));
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            bool currentSearch = false;
            HashSet<string>? eligibleThreadsForCleanup = null;
            lock (historySearchCancellationGate)
            {
                currentSearch = requestGeneration == Interlocked.Read(ref historyManagementGeneration)
                    && scopeGeneration == Interlocked.Read(ref threadListScopeGeneration)
                    && IsCurrentOwner(owner);
                if (currentSearch)
                {
                    activeThreadSearchRequestId = null;
                    eligibleThreadsForCleanup = activeSearchEligibleThreads;
                }

                if (ReferenceEquals(historySearchCancellation, cancellation))
                {
                    historySearchCancellation = null;
                }

                cancellation.Dispose();
            }

            if (currentSearch)
            {
                await OnUiAsync(() =>
                {
                    if (requestGeneration != Interlocked.Read(ref historyManagementGeneration)
                        || scopeGeneration != Interlocked.Read(ref threadListScopeGeneration)
                        || !IsCurrentOwner(owner))
                    {
                        return;
                    }

                    lock (threadHistoryStateGate)
                    {
                        activeHistorySearchPartialHits = Array.Empty<ThreadSearchHit>();
                        if (useExperimentalSearchResults
                            && string.Equals(historySearchText.Trim(), term, StringComparison.Ordinal))
                        {
                            ApplyThreadSearchHits(FilterEligibleSearchHits(
                                accumulatedHistorySearchHits,
                                eligibleThreadsForCleanup));
                        }
                    }
                }).ConfigureAwait(false);

                lock (historySearchCancellationGate)
                {
                    if (requestGeneration == Interlocked.Read(ref historyManagementGeneration)
                        && scopeGeneration == Interlocked.Read(ref threadListScopeGeneration)
                        && IsCurrentOwner(owner))
                    {
                        activeSearchEligibleThreads = null;
                    }
                }
            }
        }
    }

    private async Task RefreshManagedListForCurrentViewAsync(
        OwnerSnapshot owner,
        string successMessage,
        CancellationToken cancellationToken)
    {
        ThreadListRefreshOutcome outcome = await RefreshCompleteThreadListAsync(
            owner,
            successMessage,
            cancellationToken).ConfigureAwait(false);
        if (outcome == ThreadListRefreshOutcome.Busy && !QueueThreadListRefreshIfBusy(owner))
        {
            outcome = await RefreshCompleteThreadListAsync(owner, successMessage, cancellationToken).ConfigureAwait(false);
            if (outcome == ThreadListRefreshOutcome.Busy && !QueueThreadListRefreshIfBusy(owner))
            {
                await SetThreadListFailureStatusAsync(
                    owner,
                    IsJapaneseUi ? "会話一覧の更新が混み合っています。もう一度お試しください。" : "Conversation list refresh is busy. Try again.").ConfigureAwait(false);
            }
        }
    }

    private void CancelHistorySearch()
    {
        lock (historySearchCancellationGate)
        {
            activeThreadSearchRequestId = null;
            CancellationTokenSource? previous = historySearchCancellation;
            historySearchCancellation = null;
            previous?.Cancel();
        }
    }

    private void CancelHistorySearchAndAdvanceGeneration()
    {
        CancellationTokenSource? previousSearch;
        lock (historySearchCancellationGate)
        {
            previousSearch = RetireHistorySearchAndAdvanceGenerationLocked();
        }
        previousSearch?.Cancel();
    }

    // Caller holds historySearchCancellationGate. Scope changes use this while also holding
    // threadHistoryStateGate so a new search cannot capture the new scope before cancellation.
    private CancellationTokenSource? RetireHistorySearchAndAdvanceGenerationLocked()
    {
        activeThreadSearchRequestId = null;
        CancellationTokenSource? previousSearch = historySearchCancellation;
        historySearchCancellation = null;
        Interlocked.Increment(ref historyManagementGeneration);
        return previousSearch;
    }

    private Task OnThreadSearchPartialAsync(WorkerNotification<ThreadSearchPartialEvent> notification)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        if (notification.OwnerGeneration != owner.OwnerGeneration
            || notification.ConnectionGeneration != owner.ConnectionGeneration
            || !string.Equals(notification.StatePartitionFingerprint, owner.StatePartitionFingerprint, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        string? expectedRequestId = activeThreadSearchRequestId;
        if (expectedRequestId is null || !string.Equals(notification.Value.RequestId, expectedRequestId, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        long expectedGeneration = Interlocked.Read(ref historyManagementGeneration);
        long expectedScopeGeneration = Interlocked.Read(ref threadListScopeGeneration);
        _ = OnUiAsync(() =>
        {
            lock (threadHistoryStateGate)
            {
                if (expectedGeneration == Interlocked.Read(ref historyManagementGeneration)
                    && expectedScopeGeneration == Interlocked.Read(ref threadListScopeGeneration)
                    && expectedScopeGeneration == Interlocked.Read(ref activeHistorySearchScopeGeneration)
                    && IsCurrentOwner(owner)
                    && !string.IsNullOrWhiteSpace(activeThreadSearchRequestId)
                    && string.Equals(notification.Value.RequestId, activeThreadSearchRequestId, StringComparison.Ordinal))
                {
                    activeHistorySearchPartialHits = notification.Value.Results;
                    ApplyThreadSearchHits(FilterEligibleSearchHits(GetDisplayedHistorySearchHits(), activeSearchEligibleThreads));
                    HistoryStatusText = IsJapaneseUi ? "検索中…" : "Searching…";
                }
            }
        });
        return Task.CompletedTask;
    }

    private List<ThreadSearchHit> GetDisplayedHistorySearchHits()
    {
        var hits = accumulatedHistorySearchHits.ToList();
        var indicesByThreadId = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int index = 0; index < hits.Count; index++)
        {
            indicesByThreadId[hits[index].Thread.Id] = index;
        }

        foreach (ThreadSearchHit partialHit in activeHistorySearchPartialHits)
        {
            if (indicesByThreadId.TryGetValue(partialHit.Thread.Id, out int existingIndex))
            {
                hits[existingIndex] = partialHit;
            }
            else
            {
                indicesByThreadId[partialHit.Thread.Id] = hits.Count;
                hits.Add(partialHit);
            }
        }

        return hits;
    }

    private void MergeHistorySearchHits(IEnumerable<ThreadSearchHit> hits)
    {
        foreach (ThreadSearchHit hit in hits)
        {
            if (accumulatedHistorySearchIds.Add(hit.Thread.Id))
            {
                accumulatedHistorySearchHits.Add(hit);
                continue;
            }

            int existingIndex = accumulatedHistorySearchHits.FindIndex(existing =>
                string.Equals(existing.Thread.Id, hit.Thread.Id, StringComparison.Ordinal));
            if (existingIndex >= 0)
            {
                accumulatedHistorySearchHits[existingIndex] = hit;
            }
        }
    }

    private void ApplyThreadSearchHits(IEnumerable<ThreadSearchHit> hits)
    {
        var displayThreads = new List<ThreadSummary>();
        foreach (ThreadSearchHit hit in hits)
        {
            ThreadSummary source = hit.Thread;
            displayThreads.Add(new ThreadSummary
            {
                Id = source.Id,
                Name = source.Name,
                Preview = source.Preview,
                Cwd = source.Cwd,
                UpdatedAt = source.UpdatedAt,
                EffectiveApprovalState = source.EffectiveApprovalState,
                EffectiveReasoningEffort = source.EffectiveReasoningEffort,
                EffectiveServiceTier = source.EffectiveServiceTier,
                EffectiveModelId = source.EffectiveModelId,
                LinkedParentThreadId = source.LinkedParentThreadId,
                Archived = source.Archived,
                SectionId = source.SectionId,
                SectionName = source.SectionName,
                SearchSnippet = hit.Snippet,
                Status = source.Status,
                HasAuthoritativeTurnSettings = source.HasAuthoritativeTurnSettings,
                DisabledPluginIds = source.DisabledPluginIds,
            });
        }

        ReconcileHistoryRows(displayThreads, trackLinkedRelationships: false);
    }

    internal async Task<HashSet<string>?> LoadEligibleSearchThreadIdsAsync(
        OwnerSnapshot owner,
        IReadOnlyList<string>? workingDirectories,
        long expectedScopeGeneration,
        CancellationToken cancellationToken)
    {
        long historyGeneration = Interlocked.Read(ref historyManagementGeneration);
        long scopeGeneration = expectedScopeGeneration;
        IReadOnlyList<string>? workingDirectorySnapshot = workingDirectories?.ToArray();
        if (scopeGeneration != Interlocked.Read(ref threadListScopeGeneration))
        {
            return [];
        }
        if (!showArchivedThreads && string.IsNullOrWhiteSpace(selectedThreadSectionId) && workingDirectorySnapshot is null)
        {
            return null;
        }

        var allowed = new HashSet<string>(StringComparer.Ordinal);
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (int pageNumber = 0; pageNumber < 100; pageNumber++)
        {
            ThreadPage page = await bridge.ListThreadsAsync(StampOwner(new ListThreadsRequest
            {
                Cursor = cursor,
                Archived = showArchivedThreads,
                SectionId = string.IsNullOrWhiteSpace(selectedThreadSectionId) ? null : selectedThreadSectionId,
                WorkingDirectories = workingDirectorySnapshot,
            }, owner), cancellationToken).ConfigureAwait(false);
            if (!IsCurrentOwner(owner)
                || historyGeneration != Interlocked.Read(ref historyManagementGeneration)
                || scopeGeneration != Interlocked.Read(ref threadListScopeGeneration)
                || !MatchesOwner(page, owner))
            {
                return [];
            }

            foreach (ThreadSummary thread in page.Threads)
            {
                allowed.Add(thread.Id);
            }

            cursor = page.NextCursor;
            if (string.IsNullOrWhiteSpace(cursor))
            {
                if (scopeGeneration != Interlocked.Read(ref threadListScopeGeneration))
                {
                    return [];
                }

                return allowed;
            }

            if (!seenCursors.Add(cursor))
            {
                throw new InvalidDataException("The thread list returned a repeated cursor.");
            }
        }

        throw new InvalidDataException("The thread list exceeded the maximum page count.");
    }

    private IEnumerable<ThreadSearchHit> FilterEligibleSearchHits(IEnumerable<ThreadSearchHit> hits, HashSet<string>? eligible)
        => (eligible is null ? hits : hits.Where(hit => eligible.Contains(hit.Thread.Id)))
            .Where(hit => !IsSolutionScope || BelongsToCurrentSolution(hit.Thread));

    private async Task ArchiveSelectedThreadAsync()
    {
        if (SelectedThread is not { } thread || IsThreadRunning(thread.Id))
        {
            return;
        }

        OwnerSnapshot owner = CaptureOwnerSnapshot();
        bool unarchive = thread.Archived;
        var request = StampOwner(new ThreadMutationRequest { ThreadId = thread.Id }, owner);
        ThreadMutationResult result;
        try
        {
            result = unarchive
                ? await bridge.UnarchiveThreadAsync(request, lifetime.Token).ConfigureAwait(false)
                : await bridge.ArchiveThreadAsync(request, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (WorkerRpcUnavailableException exception)
        {
            result = new ThreadMutationResult { Message = exception.Message };
        }
        catch (StreamJsonRpc.RemoteInvocationException exception)
        {
            result = CreateThreadMutationFailureResult(exception);
        }
        catch (Exception)
        {
            result = new ThreadMutationResult { OutcomeUnknown = true };
        }

        await OnUiAsync(() =>
        {
            if (!IsCurrentOwner(owner))
            {
                return;
            }

            if (result.Succeeded)
            {
                InvalidateHistorySummaryCache();
                InvalidateHistorySectionCache();
            }

            historyManagementStatusText = MutationStatusMessage(result, unarchive ? "unarchive" : "archive");
            OnPropertyChanged(nameof(ThreadManagementStatusText));
            OnPropertyChanged(nameof(HasThreadManagementStatus));
            if (result.Succeeded && SelectedThread?.Id == thread.Id)
            {
                thread.Archived = !unarchive;
                OnPropertyChanged(nameof(ThreadArchiveActionText));
            }
        }).ConfigureAwait(false);
        if (IsCurrentOwner(owner))
        {
            await RefreshManagedThreadListAsync().ConfigureAwait(false);
        }
    }

    private static ThreadMutationResult CreateThreadMutationFailureResult(StreamJsonRpc.RemoteInvocationException exception)
        => new()
        {
            // Only Worker-side rejections known to happen before dispatch are definite failures.
            // Upstream and unknown RPC errors may have arrived after the mutation was sent.
            OutcomeUnknown = exception.ErrorCode is not (WorkerErrorCodes.ConnectionOperationRejected or WorkerErrorCodes.PreDispatchRejected),
            Message = exception.Message,
        };

    private string MutationStatusMessage(ThreadMutationResult result, string action)
    {
        if (result.OutcomeUnknown)
        {
            return IsJapaneseUi
                ? "操作の結果を確認できませんでした。会話一覧を更新してください。"
                : "The operation outcome is unknown. Refresh the conversation list to check its status.";
        }

        string fallback = result.Succeeded
            ? action switch
            {
                "archive" => IsJapaneseUi ? "会話をアーカイブしました。" : "Conversation archived.",
                "unarchive" => IsJapaneseUi ? "会話のアーカイブを解除しました。" : "Conversation unarchived.",
                "delete" => IsJapaneseUi ? "会話を削除しました。" : "Conversation deleted.",
                "revert" => IsJapaneseUi ? "会話を選択したターンの前に戻しました。" : "Conversation reverted to the selected turn.",
                _ => IsJapaneseUi ? "操作が完了しました。" : "Operation completed.",
            }
            : IsJapaneseUi ? "操作を完了できませんでした。" : "The operation could not be completed.";
        return SafeThreadMutationMessage(result.Message, fallback);
    }

    private string SafeThreadMutationMessage(string? message, string fallback)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return fallback;
        }

        const int maximumInputLength = 4096;
        string boundedMessage = TruncateUtf16AtCodePointBoundary(message, maximumInputLength);
        string safeMessage = markdown.ToSafeText(boundedMessage).Trim();
        if (safeMessage.Length == 0)
        {
            return fallback;
        }

        return safeMessage.Length > MaximumThreadMutationMessageLength
            ? string.Concat(TruncateUtf16AtCodePointBoundary(safeMessage, MaximumThreadMutationMessageLength - 1), "…")
            : safeMessage;
    }

    private static string TruncateUtf16AtCodePointBoundary(string value, int maximumLength)
    {
        if (value.Length <= maximumLength)
        {
            return value;
        }

        int length = maximumLength;
        if (length > 0 && char.IsHighSurrogate(value[length - 1]) && char.IsLowSurrogate(value[length]))
        {
            length--;
        }

        return value[..length];
    }

    private static string LimitThreadManagementStatusText(string value)
    {
        return value.Length > MaximumThreadMutationMessageLength
            ? string.Concat(TruncateUtf16AtCodePointBoundary(value, MaximumThreadMutationMessageLength - 1), "…")
            : value;
    }

    private async Task RequestDeleteSelectedThreadAsync()
    {
        if (!CanDeleteSelectedThread || SelectedThread is not { } thread)
        {
            ExtensionDiagnostics.WriteEvent("thread/delete", "confirmation_rejected", "local", outcome: "failed");
            return;
        }

        pendingThreadMutation = "delete";
        pendingMutationOwner = CaptureOwnerSnapshot();
        pendingMutationThreadId = thread.Id;
        string threadTitle = SafeThreadTitle(thread.Id, thread.Preview);
        pendingMutationThreadTitle = threadTitle;
        pendingMutationBeforeTurnId = null;
        Guid promptId = Guid.NewGuid();
        pendingDeletePromptId = promptId;
        NotifyThreadMutationConfirmationChanged();
        ExtensionDiagnostics.WriteEvent("thread/delete", "confirmation_prompt_opened", "local");

        string message = IsJapaneseUi
            ? $"「{threadTitle}」を完全に削除します。この操作は取り消せません。ローカルファイルの変更は保持されます。"
            : $"Permanently delete “{threadTitle}”? This cannot be undone. Local file changes are preserved.";
        bool confirmed;
        try
        {
            confirmed = await ConfirmDeleteWithVisualStudioPromptAsync(message).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await ClearDeletePromptIfCurrentAsync(promptId).ConfigureAwait(false);
            return;
        }
        catch (Exception)
        {
            if (await ClearDeletePromptIfCurrentAsync(promptId).ConfigureAwait(false))
            {
                await OnUiAsync(() =>
                {
                    historyManagementStatusText = IsJapaneseUi
                        ? "削除確認ダイアログを表示できませんでした。もう一度お試しください。"
                        : "The delete confirmation prompt could not be displayed. Try again.";
                    OnPropertyChanged(nameof(ThreadManagementStatusText));
                    OnPropertyChanged(nameof(HasThreadManagementStatus));
                }).ConfigureAwait(false);
            }

            return;
        }

        if (!confirmed)
        {
            ExtensionDiagnostics.WriteEvent("thread/delete", "confirmation_cancelled", "local", outcome: "cancelled");
            await ClearDeletePromptIfCurrentAsync(promptId).ConfigureAwait(false);
            return;
        }

        ExtensionDiagnostics.WriteEvent("thread/delete", "confirmation_accepted", "local", outcome: "success");
        await ConfirmThreadMutationAsync(promptId).ConfigureAwait(false);
    }

    private async Task<bool> ConfirmDeleteWithVisualStudioPromptAsync(string message)
    {
        if (deleteThreadConfirmationPrompt is not null)
        {
            return await deleteThreadConfirmationPrompt(message, lifetime.Token).ConfigureAwait(false);
        }

        if (extensibility is null)
        {
            throw new InvalidOperationException("The Visual Studio prompt service is unavailable.");
        }

        ThreadDeletePromptChoice choice = await extensibility.Shell().ShowPromptAsync(
            message,
            new PromptOptions<ThreadDeletePromptChoice>
            {
                Choices =
                {
                    { IsJapaneseUi ? "完全に削除" : "Delete permanently", ThreadDeletePromptChoice.Delete },
                    { IsJapaneseUi ? "キャンセル" : "Cancel", ThreadDeletePromptChoice.Cancel },
                },
                DefaultChoiceIndex = 1,
                DismissedReturns = ThreadDeletePromptChoice.Cancel,
                Title = IsJapaneseUi ? "会話の削除を確認" : "Confirm conversation deletion",
            },
            lifetime.Token).ConfigureAwait(false);
        return choice == ThreadDeletePromptChoice.Delete;
    }

    private Task RequestRevertSelectedThreadAsync()
    {
        if (!CanRevertSelectedThread || SelectedThread is not { } thread || string.IsNullOrWhiteSpace(SelectedRevertTurnId))
        {
            return Task.CompletedTask;
        }

        pendingThreadMutation = "revert";
        pendingMutationOwner = CaptureOwnerSnapshot();
        pendingMutationThreadId = thread.Id;
        pendingMutationThreadTitle = SafeThreadTitle(thread.Id, thread.Preview);
        pendingMutationBeforeTurnId = SelectedRevertTurnId;
        IsHistoryDetailsExpanded = false;
        NotifyThreadMutationConfirmationChanged();
        return Task.CompletedTask;
    }

    private Task CancelThreadMutationAsync()
    {
        ClearPendingThreadMutation();
        return Task.CompletedTask;
    }

    private async Task<bool> ClearDeletePromptIfCurrentAsync(Guid promptId)
    {
        bool cleared = false;
        await OnUiAsync(() =>
        {
            if (pendingThreadMutation == "delete" && pendingDeletePromptId == promptId)
            {
                ClearPendingThreadMutation();
                cleared = true;
            }
        }).ConfigureAwait(false);
        return cleared;
    }

    private void ClearPendingThreadMutation()
    {
        pendingThreadMutation = null;
        pendingMutationOwner = null;
        pendingMutationThreadId = null;
        pendingMutationThreadTitle = null;
        pendingMutationBeforeTurnId = null;
        pendingDeletePromptId = null;
        NotifyThreadMutationConfirmationChanged();
    }

    private async Task ConfirmThreadMutationAsync(Guid? expectedDeletePromptId = null)
    {
        if (expectedDeletePromptId is Guid expectedPromptId && pendingDeletePromptId != expectedPromptId)
        {
            ExtensionDiagnostics.WriteEvent("thread/delete", "confirmation_became_stale", "local", outcome: "failed");
            await OnUiAsync(() =>
            {
                historyManagementStatusText = IsJapaneseUi
                    ? "確認中に会話の状態が変わったため削除しませんでした。会話は削除されていません。"
                    : "The conversation changed while the confirmation was open. Nothing was deleted.";
                OnPropertyChanged(nameof(ThreadManagementStatusText));
                OnPropertyChanged(nameof(HasThreadManagementStatus));
            }).ConfigureAwait(false);
            return;
        }

        string? mutation = pendingThreadMutation;
        string? threadId = pendingMutationThreadId;
        string? beforeTurnId = pendingMutationBeforeTurnId;
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        if (mutation == "delete")
        {
            ExtensionDiagnostics.WriteEvent("thread/delete", "ui_validation_started", "local");
        }

        if (pendingMutationOwner is not OwnerSnapshot confirmationOwner
            || confirmationOwner != owner
            || mutation is null
            || threadId is null
            || SelectedThread?.Id != threadId
            || (mutation == "delete" && !CanDeleteSelectedThread)
            || (mutation == "revert" && (!CanRevertSelectedThread || beforeTurnId != SelectedRevertTurnId)))
        {
            if (mutation == "delete")
            {
                ExtensionDiagnostics.WriteEvent("thread/delete", "ui_validation_rejected", "local", outcome: "failed");
            }

            if (expectedDeletePromptId is Guid expectedId)
            {
                await ClearDeletePromptIfCurrentAsync(expectedId).ConfigureAwait(false);
            }
            else
            {
                await CancelThreadMutationAsync().ConfigureAwait(false);
            }

            return;
        }

        if (mutation == "delete")
        {
            bool? hasLinkedChildren = await RefreshSelectedDeleteForkCheckAsync(owner, threadId, lifetime.Token)
                .ConfigureAwait(false);
            if (lifetime.IsCancellationRequested)
            {
                ExtensionDiagnostics.WriteEvent("thread/delete", "fork_check_cancelled", "local", outcome: "cancelled");
                return;
            }

            bool selectionStillMatches = false;
            await OnUiAsync(() => selectionStillMatches = SelectedThread?.Id == threadId).ConfigureAwait(false);
            if (!IsCurrentOwner(owner) || !selectionStillMatches)
            {
                ExtensionDiagnostics.WriteEvent("thread/delete", "selection_changed_before_dispatch", "local", outcome: "failed");
                if (expectedDeletePromptId is Guid expectedId)
                {
                    await ClearDeletePromptIfCurrentAsync(expectedId).ConfigureAwait(false);
                }
                else
                {
                    await CancelThreadMutationAsync().ConfigureAwait(false);
                }

                return;
            }

            if (hasLinkedChildren is null)
            {
                lock (linkedForkIndexStateGate)
                {
                    if (string.Equals(selectedDeleteForkCheckThreadId, threadId, StringComparison.Ordinal)
                        && !selectedDeleteForkCheckPending
                        && !selectedDeleteForkCheckFailed)
                    {
                        hasLinkedChildren = selectedDeleteForkCheckHasChildren;
                    }
                }
            }

            if (hasLinkedChildren != false)
            {
                await OnUiAsync(() =>
                {
                    historyManagementStatusText = hasLinkedChildren == true
                        ? (IsJapaneseUi
                            ? "リンクされた子会話が残っているため、親会話を削除できません。"
                            : "The parent conversation cannot be deleted while linked child conversations remain.")
                        : (IsJapaneseUi
                            ? "選択した会話のフォーク関係を確認できないため、削除できません。"
                            : "The selected conversation cannot be deleted because its linked conversations could not be verified.");
                    OnPropertyChanged(nameof(ThreadManagementStatusText));
                    OnPropertyChanged(nameof(HasThreadManagementStatus));
                }).ConfigureAwait(false);
                if (expectedDeletePromptId is Guid expectedId)
                {
                    await ClearDeletePromptIfCurrentAsync(expectedId).ConfigureAwait(false);
                }
                else
                {
                    await CancelThreadMutationAsync().ConfigureAwait(false);
                }

                return;
            }
        }

        if (expectedDeletePromptId is Guid confirmedPromptId)
        {
            if (!await ClearDeletePromptIfCurrentAsync(confirmedPromptId).ConfigureAwait(false))
            {
                return;
            }
        }
        else
        {
            await CancelThreadMutationAsync().ConfigureAwait(false);
        }

        var request = StampOwner(new ThreadMutationRequest
        {
            ThreadId = threadId,
            BeforeTurnId = beforeTurnId,
            UserConfirmed = true,
        }, owner);
        ThreadMutationResult result;
        try
        {
            if (mutation == "delete")
            {
                Task<ThreadMutationResult>? deleteTask = null;
                bool selectedStillCurrentAtDispatch;
                bool hasChildrenAtDispatch;
                bool checkPendingAtDispatch;
                bool workerReadyAtDispatch;
                bool threadRunningAtDispatch;
                lock (linkedForkIndexStateGate)
                {
                    EnsureLinkedForkStateOwner();
                    selectedStillCurrentAtDispatch = IsCurrentOwner(owner)
                        && string.Equals(selectedDeleteForkCheckThreadId, threadId, StringComparison.Ordinal);
                    hasChildrenAtDispatch = selectedDeleteForkCheckHasChildren == true;
                    checkPendingAtDispatch = selectedDeleteForkCheckPending;
                    workerReadyAtDispatch = Status.State == WorkerConnectionState.Ready;
                    threadRunningAtDispatch = IsThreadRunning(threadId);
                    bool checkStillProvesNoChildren = selectedStillCurrentAtDispatch
                        && selectedDeleteForkCheckHasChildren == false
                        && !selectedDeleteForkCheckPending
                        && !selectedDeleteForkCheckFailed
                        && workerReadyAtDispatch
                        && !threadRunningAtDispatch;
                    if (checkStillProvesNoChildren)
                    {
                        // Start the RPC before releasing the relationship lock so a child
                        // discovered locally cannot slip between this check and dispatch.
                        ExtensionDiagnostics.WriteEvent("thread/delete", "ui_dispatch_started", "outbound");
                        deleteTask = bridge.DeleteThreadAsync(request, lifetime.Token);
                    }
                }

                if (deleteTask is null)
                {
                    ExtensionDiagnostics.WriteEvent("thread/delete", "ui_dispatch_blocked", "local", outcome: "failed");
                    if (!selectedStillCurrentAtDispatch || !IsCurrentOwner(owner))
                    {
                        return;
                    }

                    await OnUiAsync(() =>
                    {
                        if (!IsCurrentOwner(owner) || SelectedThread?.Id != threadId)
                        {
                            return;
                        }

                        historyManagementStatusText = !workerReadyAtDispatch
                            ? (IsJapaneseUi
                                ? "アプリサーバーがReady状態ではないため、会話を削除できません。"
                                : "The conversation cannot be deleted while the app server is not ready.")
                            : threadRunningAtDispatch
                                ? (IsJapaneseUi
                                    ? "この会話のターン実行中は削除できません。"
                                    : "This conversation cannot be deleted while a turn is running.")
                                : hasChildrenAtDispatch
                                    ? (IsJapaneseUi
                                        ? "リンクされた子会話が残っているため、親会話を削除できません。"
                                        : "The parent conversation cannot be deleted while linked child conversations remain.")
                                    : (IsJapaneseUi
                                        ? "選択した会話のフォーク関係を確認できないため、削除できません。"
                                        : "The selected conversation cannot be deleted because its linked conversations could not be verified.");
                        OnPropertyChanged(nameof(ThreadManagementStatusText));
                        OnPropertyChanged(nameof(HasThreadManagementStatus));
                    }).ConfigureAwait(false);
                    return;
                }

                result = await deleteTask.ConfigureAwait(false);
            }
            else
            {
                result = await bridge.RevertThreadAsync(request, lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            if (mutation == "delete")
            {
                ExtensionDiagnostics.WriteEvent("thread/delete", "worker_request_cancelled", "local", outcome: "cancelled");
            }

            return;
        }
        catch (WorkerRpcUnavailableException exception)
        {
            result = new ThreadMutationResult { Message = exception.Message };
        }
        catch (StreamJsonRpc.RemoteInvocationException exception)
        {
            result = CreateThreadMutationFailureResult(exception);
        }
        catch (Exception)
        {
            result = new ThreadMutationResult { OutcomeUnknown = true };
        }

        if (mutation == "delete")
        {
            ExtensionDiagnostics.WriteEvent(
                "thread/delete",
                "ui_result_received",
                "local",
                outcome: result.OutcomeUnknown ? "unknown" : result.Succeeded ? "success" : "failed");
        }

        bool refresh = false;
        bool reloadTranscript = false;
        await OnUiAsync(() =>
        {
            if (!IsCurrentOwner(owner))
            {
                return;
            }

            historyManagementStatusText = MutationStatusMessage(result, mutation);
            OnPropertyChanged(nameof(ThreadManagementStatusText));
            OnPropertyChanged(nameof(HasThreadManagementStatus));
            if (result.Succeeded && mutation == "delete")
            {
                InvalidateHistorySummaryCache();
                InvalidateHistorySectionCache();
                RemoveThreadApprovalSelection(threadId);
                if (SelectedThread?.Id == threadId)
                {
                    SelectedThread = null;
                }
            }

            refresh = true;
            reloadTranscript = (result.Succeeded || result.OutcomeUnknown)
                && mutation == "revert"
                && SelectedThread?.Id == threadId;
            if (reloadTranscript)
            {
                lock (threadHistoryStateGate)
                {
                    selectedThreadGeneration++;
                }
            }
        }).ConfigureAwait(false);

        if (refresh && IsCurrentOwner(owner))
        {
            if (mutation == "delete")
            {
                ExtensionDiagnostics.WriteEvent("thread/delete", "history_refresh_started", "local");
            }

            await RefreshManagedThreadListAsync().ConfigureAwait(false);
            if (mutation == "delete")
            {
                ExtensionDiagnostics.WriteEvent("thread/delete", "history_refresh_returned", "local");
            }

            if (reloadTranscript && SelectedThread is { } selected && selected.Id == threadId && IsCurrentOwner(owner))
            {
                await ReadSelectedThreadHistoryAsync(selected, replaceTranscript: true, ownerFence: owner).ConfigureAwait(false);
            }
        }
    }

    private void NotifyThreadMutationConfirmationChanged()
    {
        OnPropertyChanged(nameof(IsThreadMutationConfirmationOpen));
        OnPropertyChanged(nameof(ThreadMutationConfirmationText));
        OnPropertyChanged(nameof(ThreadMutationConfirmHeading));
        OnPropertyChanged(nameof(ThreadMutationConfirmButtonText));
        OnPropertyChanged(nameof(ThreadMutationConfirmAutomationName));
        ConfirmThreadMutationCommand.RaiseCanExecuteChanged();
        CancelThreadMutationCommand.RaiseCanExecuteChanged();
        DeleteThreadCommand.RaiseCanExecuteChanged();
        RevertThreadCommand.RaiseCanExecuteChanged();
    }

    private void NotifyThreadManagementCanExecuteChanged()
    {
        EnsureSelectedDeleteForkCheckStarted();
        ArchiveThreadCommand.RaiseCanExecuteChanged();
        DeleteThreadCommand.RaiseCanExecuteChanged();
        RevertThreadCommand.RaiseCanExecuteChanged();
        SearchHistoryCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanDeleteSelectedThread));
        OnPropertyChanged(nameof(CanRevertSelectedThread));
        OnPropertyChanged(nameof(ThreadManagementDeleteUnavailableText));
        OnPropertyChanged(nameof(ShowThreadManagementDeleteUnavailable));
        OnPropertyChanged(nameof(HasSelectedThread));
        OnPropertyChanged(nameof(ShowHistoryDetails));
        OnPropertyChanged(nameof(ShowThreadRevertControls));
        OnPropertyChanged(nameof(ThreadArchiveActionText));
    }

    private void OnThreadManagementHistoryOpened()
    {
        OnPropertyChanged(nameof(SelectedThreadListScopeId));
        _ = LoadThreadSectionsAsync();
    }

    private void OnManagedSelectedThreadChanged()
    {
        Interlocked.Increment(ref selectedDeleteForkCheckGeneration);
        lock (linkedForkIndexStateGate)
        {
            selectedDeleteForkCheckThreadId = SelectedThread?.Id;
            selectedDeleteForkCheckHasChildren = null;
            selectedDeleteForkCheckPending = false;
            selectedDeleteForkCheckFailed = false;
        }

        if (SelectedThread is { } selected)
        {
            TrackLinkedForkRelationship(selected);
        }

        OnPropertyChanged(nameof(HasSelectedThread));
        OnPropertyChanged(nameof(ShowHistoryDetails));
        OnPropertyChanged(nameof(ShowThreadRevertControls));
        OnPropertyChanged(nameof(ThreadArchiveActionText));
        SelectedRevertTurnId = null;
        pendingThreadMutation = null;
        pendingMutationOwner = null;
        pendingMutationThreadId = null;
        pendingMutationThreadTitle = null;
        pendingMutationBeforeTurnId = null;
        pendingDeletePromptId = null;
        NotifyThreadMutationConfirmationChanged();
        NotifyThreadManagementCanExecuteChanged();
    }

    private bool OnThreadManagementOwnerChanged()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        if (threadManagementOwner is OwnerSnapshot previous && previous == owner)
        {
            EnsureLinkedForkStateOwner();
            return false;
        }

        threadManagementOwner = owner;
        InvalidateHistorySummaryCache();
        InvalidateHistorySectionCache();
        threadManagementOwnerDataRefreshPending = true;
        CancelHistorySearchAndAdvanceGeneration();
        useThreadListTitleSearchFallback = false;
        EnsureLinkedForkStateOwner();
        lock (threadHistoryStateGate)
        {
            accumulatedHistorySearchHits.Clear();
            accumulatedHistorySearchIds.Clear();
            activeHistorySearchPartialHits = Array.Empty<ThreadSearchHit>();
            activeSearchEligibleThreads = null;
            Threads.Clear();
        }
        ResetThreadListScope();
        threadSections = Array.Empty<ThreadSectionInfo>();
        ResetThreadSectionOptions();
        Interlocked.Increment(ref linkedForkRequestGeneration);
        RelatedConversations.Clear();
        relatedConversationsParentId = null;
        relatedConversationsNextCursor = null;
        LinkedForkStatusText = string.Empty;
        OnPropertyChanged(nameof(HasRelatedConversations));
        OnPropertyChanged(nameof(HasMoreRelatedConversations));
        historyManagementStatusText = string.Empty;
        OnPropertyChanged(nameof(ThreadManagementStatusText));
        OnPropertyChanged(nameof(HasThreadManagementStatus));
        if (historySearchText.Length > 0)
        {
            historySearchText = string.Empty;
            OnPropertyChanged(nameof(HistorySearchText));
            SearchHistoryCommand.RaiseCanExecuteChanged();
        }
        nextCursor = null;
        SelectedThread = null;
        HistoryStatusText = string.Empty;
        if (pendingMutationOwner is OwnerSnapshot pendingOwner && pendingOwner != owner)
        {
            ClearPendingThreadMutation();
        }

        return true;
    }

    private async Task RefreshThreadManagementOwnerDataAsync()
    {
        await LoadThreadSectionsAsync().ConfigureAwait(false);
    }

    private async Task OnThreadHistoryChangedAsync(WorkerNotification<ThreadHistoryChangedEvent> notification)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        if (notification.OwnerGeneration != owner.OwnerGeneration
            || notification.ConnectionGeneration != owner.ConnectionGeneration
            || !string.Equals(notification.StatePartitionFingerprint, owner.StatePartitionFingerprint, StringComparison.Ordinal))
        {
            return;
        }

        ThreadHistoryChangedEvent change = notification.Value;
        bool refreshHistory = false;
        bool refreshSections = false;
        bool replaceSelectedTranscript = false;
        bool refreshSelectedDeleteForkCheck = false;
        string? selectedThreadIdAfterChange = null;
        ThreadSummary? selectedTranscriptForReplacement = null;
        await OnUiAsync(() =>
        {
            if (!IsCurrentOwner(owner))
            {
                return;
            }

            InvalidateHistorySummaryCache();
            if (change.ChangeKind is "thread/section/changed" or "thread/created" or "thread/deleted" or "thread/archived" or "thread/unarchived")
            {
                InvalidateHistorySectionCache();
            }
            lock (linkedForkIndexStateGate)
            {
                EnsureLinkedForkStateOwner();
            }
            refreshSections = IsHistoryOpen && change.ChangeKind == "thread/section/changed";
            bool removedLinkedChild;
            lock (linkedForkIndexStateGate)
            {
                removedLinkedChild = change.ChangeKind == "thread/deleted"
                    && linkedForkParentByChildId.Remove(change.ThreadId);
            }
            if (removedLinkedChild)
            {
                NotifyThreadManagementCanExecuteChanged();
            }

            if (change.ChangeKind == "thread/deleted" && SelectedThread?.Id == change.ThreadId)
            {
                SelectedThread = null;
            }

            if (change.ChangeKind == "thread/reverted"
                && SelectedThread is { } selectedForRevert
                && string.Equals(selectedForRevert.Id, change.ThreadId, StringComparison.Ordinal))
            {
                replaceSelectedTranscript = true;
                selectedTranscriptForReplacement = selectedForRevert;
                lock (threadHistoryStateGate)
                {
                    // Invalidate any pre-revert read that could finish after this replacement.
                    selectedThreadGeneration++;
                }
            }

            bool affectsForkIndex;
            lock (linkedForkIndexStateGate)
            {
                affectsForkIndex = linkedForkParentByChildId.ContainsKey(change.ThreadId)
                    || linkedForkParentByChildId.Values.Contains(change.ThreadId, StringComparer.Ordinal);
                selectedThreadIdAfterChange = SelectedThread?.Id;
                refreshSelectedDeleteForkCheck = change.ChangeKind == "thread/deleted"
                    && selectedThreadIdAfterChange is not null
                    && string.Equals(selectedDeleteForkCheckThreadId, selectedThreadIdAfterChange, StringComparison.Ordinal)
                    && (selectedDeleteForkCheckPending || selectedDeleteForkCheckHasChildren == true);
                if (refreshSelectedDeleteForkCheck)
                {
                    Interlocked.Increment(ref selectedDeleteForkCheckGeneration);
                }
            }
            bool membershipChange = change.ChangeKind is "thread/archived" or "thread/unarchived" or "thread/section/changed";
            bool affectsDisplayedHistory = Threads.Any(thread => thread.Id == change.ThreadId)
                || ThreadRows.Any(row => row.Id == change.ThreadId)
                || affectsForkIndex;
            refreshHistory = IsHistoryOpen
                && (removedLinkedChild || membershipChange || affectsDisplayedHistory);
        }).ConfigureAwait(false);

        if (refreshSelectedDeleteForkCheck
            && selectedThreadIdAfterChange is { } selectedThreadId
            && !string.Equals(selectedThreadId, change.ThreadId, StringComparison.Ordinal))
        {
            _ = RefreshSelectedDeleteForkCheckAsync(owner, selectedThreadId, lifetime.Token);
        }

        if (refreshSections)
        {
            await LoadThreadSectionsAsync().ConfigureAwait(false);
        }

        if (replaceSelectedTranscript && selectedTranscriptForReplacement is { } selected)
        {
            await ReadSelectedThreadHistoryAsync(selected, replaceTranscript: true, ownerFence: owner).ConfigureAwait(false);
        }

        if (refreshHistory)
        {
            await RefreshManagedThreadListAsync().ConfigureAwait(false);
        }
    }
}

[DataContract]
public sealed class ThreadSectionOption
{
    public ThreadSectionOption(string id, string name)
    {
        Id = id;
        Name = name;
    }

    [DataMember] public string Id { get; }
    [DataMember] public string Name { get; }
}
