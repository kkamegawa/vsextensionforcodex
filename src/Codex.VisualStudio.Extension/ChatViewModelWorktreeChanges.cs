using System.Collections.ObjectModel;
using System.Runtime.Serialization;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private AsyncCommand? toggleWorktreeChangesCommand;
    private AsyncCommand? closeWorktreeChangesCommand;
    private AsyncCommand? refreshWorktreeChangesCommand;
    private readonly object worktreeChangesRequestGate = new();
    private CancellationTokenSource? worktreeChangesRequestCancellation;
    private int worktreeChangesRequestGeneration;
    private bool isWorktreeChangesOpen;
    private bool worktreeChangesWasConnected;

    [DataMember]
    public WorktreeChangesPresentation WorktreeChanges { get; } = new();

    [DataMember]
    public bool IsWorktreeChangesOpen
    {
        get => isWorktreeChangesOpen;
        set
        {
            if (SetProperty(ref isWorktreeChangesOpen, value))
            {
                if (value)
                {
                    CloseOtherFlyouts(nameof(IsWorktreeChangesOpen));
                }
                else
                {
                    InvalidateWorktreeChangesRequest();
                }
            }
        }
    }

    [DataMember]
    public AsyncCommand ToggleWorktreeChangesCommand
        => toggleWorktreeChangesCommand ??= new AsyncCommand(ToggleWorktreeChangesAsync, CanReadWorktreeChanges);

    [DataMember]
    public AsyncCommand CloseWorktreeChangesCommand
        => closeWorktreeChangesCommand ??= new AsyncCommand(() =>
        {
            IsWorktreeChangesOpen = false;
            return Task.CompletedTask;
        });

    [DataMember]
    public AsyncCommand RefreshWorktreeChangesCommand
        => refreshWorktreeChangesCommand ??= new AsyncCommand(RefreshWorktreeChangesAsync, CanReadWorktreeChanges);

    private bool CanReadWorktreeChanges()
        => IsConnectedState(Status.State) && Volatile.Read(ref disposed) == 0;

    private async Task ToggleWorktreeChangesAsync()
    {
        bool open = !IsWorktreeChangesOpen;
        IsWorktreeChangesOpen = open;
        if (open)
        {
            await RefreshWorktreeChangesAsync().ConfigureAwait(false);
        }
    }

    private async Task RefreshWorktreeChangesAsync()
    {
        if (!CanReadWorktreeChanges())
        {
            await OnUiAsync(() =>
            {
                lock (worktreeChangesRequestGate)
                {
                    if (!CanReadWorktreeChanges())
                    {
                        WorktreeChanges.ShowUnavailable(
                            IsJapaneseUi ? "接続中のセッションでのみ変更を表示できます。" : "Worktree changes require a connected session.",
                            markdown);
                    }
                }
            }).ConfigureAwait(false);
            return;
        }

        string loadingStatus = IsJapaneseUi ? "変更を確認しています…" : "Checking worktree changes...";
        if (!TryBeginWorktreeChangesRequest(
                out OwnerSnapshot owner,
                out string? threadId,
                out int generation,
                out CancellationTokenSource requestCancellation))
        {
            return;
        }

        await ReadWorktreeChangesAsync(
            owner,
            generation,
            threadId,
            category: null,
            relativePath: null,
            requestCancellation,
            loadingStatus).ConfigureAwait(false);
    }

    private async Task SelectWorktreeChangeAsync(WorktreeChangePresentationItem item)
    {
        if (!CanReadWorktreeChanges())
        {
            return;
        }

        string loadingStatus = IsJapaneseUi ? "差分を読み取っています…" : "Reading the selected diff...";
        if (!TryBeginWorktreeChangesRequest(
                out OwnerSnapshot owner,
                out string? threadId,
                out int generation,
                out CancellationTokenSource requestCancellation))
        {
            return;
        }

        await ReadWorktreeChangesAsync(
            owner,
            generation,
            threadId,
            item.Category,
            item.RelativePath,
            requestCancellation,
            loadingStatus).ConfigureAwait(false);
    }

    private async Task ReadWorktreeChangesAsync(
        OwnerSnapshot owner,
        int generation,
        string? threadId,
        WorktreeChangeCategory? category,
        string? relativePath,
        CancellationTokenSource requestCancellation,
        string loadingStatus)
    {
        try
        {
            await OnUiAsync(() =>
            {
                lock (worktreeChangesRequestGate)
                {
                    if (IsCurrentWorktreeChangesRequest(owner, threadId, generation))
                    {
                        WorktreeChanges.BeginLoading(loadingStatus);
                    }
                }
            }).ConfigureAwait(false);

            lock (worktreeChangesRequestGate)
            {
                if (!IsCurrentWorktreeChangesRequest(owner, threadId, generation)
                    || requestCancellation.IsCancellationRequested)
                {
                    return;
                }
            }

            WorktreeChangesResult result = await bridge.GetWorktreeChangesAsync(
                StampOwner(new GetWorktreeChangesRequest
                {
                    ThreadId = threadId,
                    Category = category,
                    RelativePath = relativePath,
                }, owner),
                requestCancellation.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                lock (worktreeChangesRequestGate)
                {
                    if (!IsCurrentWorktreeChangesRequest(owner, threadId, generation))
                    {
                        return;
                    }

                    WorktreeChanges.Apply(result, markdown, IsJapaneseUi, SelectWorktreeChangeAsync);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write($"Worktree changes lookup failed ({ex.GetType().Name}).");
            await OnUiAsync(() =>
            {
                lock (worktreeChangesRequestGate)
                {
                    if (IsCurrentWorktreeChangesRequest(owner, threadId, generation))
                    {
                        WorktreeChanges.ShowUnavailable(
                            IsJapaneseUi ? "Git の変更を読み取れませんでした。" : "Git could not read the worktree changes.",
                            markdown);
                    }
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            CompleteWorktreeChangesRequest(requestCancellation);
        }
    }

    private int InvalidateWorktreeChangesRequest()
    {
        CancellationTokenSource? previous;
        int generation;
        lock (worktreeChangesRequestGate)
        {
            previous = InvalidateWorktreeChangesRequestCore(out generation);
        }

        CancelWorktreeChangesRequest(previous);
        return generation;
    }

    private CancellationTokenSource? InvalidateWorktreeChangesRequestCore(out int generation)
    {
        generation = Interlocked.Increment(ref worktreeChangesRequestGeneration);
        CancellationTokenSource? previous = worktreeChangesRequestCancellation;
        worktreeChangesRequestCancellation = null;
        return previous;
    }

    private CancellationTokenSource? InvalidateWorktreeChangesForThreadChangeCore()
    {
        // Callers hold worktreeChangesRequestGate while changing the selected thread. This makes
        // the scope change, request invalidation, and visible reset one transition: an older result
        // cannot pass its freshness check between the selection update and the reset.
        CancellationTokenSource? previous = InvalidateWorktreeChangesRequestCore(out _);
        WorktreeChanges.Clear(IsJapaneseUi ? "変更はまだ確認されていません。" : "Worktree changes have not been checked.");
        return previous;
    }

    internal bool TryBeginWorktreeChangesRequest(out int generation, out CancellationTokenSource cancellation)
        => TryBeginWorktreeChangesRequest(
            captureScope: false,
            out _,
            out _,
            out generation,
            out cancellation);

    private bool TryBeginWorktreeChangesRequest(
        out OwnerSnapshot owner,
        out string? threadId,
        out int generation,
        out CancellationTokenSource cancellation)
        => TryBeginWorktreeChangesRequest(
            captureScope: true,
            out owner,
            out threadId,
            out generation,
            out cancellation);

    private bool TryBeginWorktreeChangesRequest(
        bool captureScope,
        out OwnerSnapshot owner,
        out string? threadId,
        out int generation,
        out CancellationTokenSource cancellation)
    {
        owner = default;
        threadId = null;
        generation = 0;
        cancellation = null!;
        CancellationTokenSource? previous;
        lock (worktreeChangesRequestGate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return false;
            }

            if (captureScope)
            {
                owner = CaptureOwnerSnapshot();
                threadId = SelectedThread?.Id;
            }

            CancellationTokenSource requestCancellation;
            try
            {
                requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            generation = Interlocked.Increment(ref worktreeChangesRequestGeneration);
            previous = worktreeChangesRequestCancellation;
            worktreeChangesRequestCancellation = requestCancellation;
            cancellation = requestCancellation;
        }

        CancelWorktreeChangesRequest(previous);
        return true;
    }

    internal void CompleteWorktreeChangesRequest(CancellationTokenSource requestCancellation)
    {
        lock (worktreeChangesRequestGate)
        {
            if (ReferenceEquals(worktreeChangesRequestCancellation, requestCancellation))
            {
                worktreeChangesRequestCancellation = null;
            }
        }

        requestCancellation.Dispose();
    }

    private bool IsCurrentWorktreeChangesRequest(OwnerSnapshot owner, string? threadId, int generation)
        => generation == Volatile.Read(ref worktreeChangesRequestGeneration)
            && IsWorktreeChangesOpen
            && IsCurrentOwner(owner)
            && string.Equals(SelectedThread?.Id, threadId, StringComparison.Ordinal)
            && CanReadWorktreeChanges();

    private static void CancelWorktreeChangesRequest(CancellationTokenSource? requestCancellation)
    {
        if (requestCancellation is null)
        {
            return;
        }

        try
        {
            requestCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The request can finish and dispose its source as another request replaces it.
        }
        catch (AggregateException ex)
        {
            ExtensionDiagnostics.Write($"Worktree changes cancellation callback failed ({ex.GetType().Name}).");
        }
    }

    internal void ResetWorktreeChanges()
    {
        int generation = InvalidateWorktreeChangesRequest();
        _ = ClearWorktreeChangesOnUiAsync(generation);
    }

    private async Task ClearWorktreeChangesOnUiAsync(int generation)
    {
        try
        {
            await OnUiAsync(() =>
            {
                lock (worktreeChangesRequestGate)
                {
                    if (generation == Volatile.Read(ref worktreeChangesRequestGeneration))
                    {
                        WorktreeChanges.Clear(IsJapaneseUi ? "変更はまだ確認されていません。" : "Worktree changes have not been checked.");
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write($"Worktree changes reset could not update the UI ({ex.GetType().Name}).");
        }
    }

    private void OnWorktreeChangesStatusChanged(WorkerConnectionState state, bool ownerChanged)
    {
        if (worktreeChangesWasConnected != IsConnectedState(state))
        {
            toggleWorktreeChangesCommand?.RaiseCanExecuteChanged();
            refreshWorktreeChangesCommand?.RaiseCanExecuteChanged();
        }

        if (ownerChanged)
        {
            worktreeChangesWasConnected = false;
            ResetWorktreeChanges();
        }

        if (!IsConnectedState(state))
        {
            worktreeChangesWasConnected = false;
            ResetWorktreeChanges();
            return;
        }

        if (!worktreeChangesWasConnected)
        {
            worktreeChangesWasConnected = true;
            if (IsWorktreeChangesOpen)
            {
                _ = RefreshWorktreeChangesFromStatusAsync();
            }
        }
    }

    private async Task RefreshWorktreeChangesFromStatusAsync()
    {
        try
        {
            await RefreshWorktreeChangesAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write($"Worktree changes refresh could not start ({ex.GetType().Name}).");
        }
    }
}

[DataContract]
public sealed class WorktreeChangesPresentation : ObservableObject
{
    [DataMember]
    public ObservableCollection<WorktreeChangePresentationItem> Staged { get; } = [];

    [DataMember]
    public ObservableCollection<WorktreeChangePresentationItem> Unstaged { get; } = [];

    [DataMember]
    public ObservableCollection<WorktreeChangePresentationItem> Untracked { get; } = [];

    [DataMember]
    public string StatusText
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = "Worktree changes have not been checked.";

    [DataMember]
    public string SelectedPathText
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    [DataMember]
    public string SelectedDiffText
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasSelectedDiff));
            }
        }
    } = string.Empty;

    [DataMember]
    public bool IsLoading
    {
        get => field;
        private set => SetProperty(ref field, value);
    }

    [DataMember]
    public bool HasStaged => Staged.Count > 0;

    [DataMember]
    public bool HasUnstaged => Unstaged.Count > 0;

    [DataMember]
    public bool HasUntracked => Untracked.Count > 0;

    [DataMember]
    public bool HasSelectedDiff => SelectedDiffText.Length > 0;

    internal void BeginLoading(string status)
    {
        IsLoading = true;
        StatusText = status;
        SelectedPathText = string.Empty;
        SelectedDiffText = string.Empty;
    }

    internal void Apply(
        WorktreeChangesResult result,
        SafeMarkdownService markdown,
        bool japanese,
        Func<WorktreeChangePresentationItem, Task> select)
    {
        if (result.Availability == WorktreeChangesAvailability.Unavailable)
        {
            ShowUnavailable(result.UnavailableReason ?? (japanese ? "Worktree の変更を利用できません。" : "Worktree changes are unavailable."), markdown);
            return;
        }

        ReplaceGroup(Staged, result.Changes.Where(change => change.Category == WorktreeChangeCategory.Staged), markdown, select, japanese);
        ReplaceGroup(Unstaged, result.Changes.Where(change => change.Category == WorktreeChangeCategory.Unstaged), markdown, select, japanese);
        ReplaceGroup(Untracked, result.Changes.Where(change => change.Category == WorktreeChangeCategory.Untracked), markdown, select, japanese);

        string count = result.Changes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        StatusText = result.Availability == WorktreeChangesAvailability.Empty
            ? japanese ? "Worktree に未コミットの変更はありません。" : "There are no worktree changes."
            : japanese ? $"{count} 件の変更" : $"{count} worktree changes.";
        if (result.HasMoreChanges)
        {
            StatusText = japanese
                ? $"{result.TotalCount} 件以上の変更があります（先頭 {count} 件を表示）"
                : $"At least {result.TotalCount} changes; showing the first {count}.";
        }
        else if (result.TotalCount > result.Changes.Count)
        {
            StatusText = japanese
                ? $"{result.TotalCount} 件の変更のうち先頭 {count} 件を表示"
                : $"Showing the first {count} of {result.TotalCount} changes.";
        }

        bool hasSelectedPath = result.SelectedRelativePath is not null;
        SelectedPathText = hasSelectedPath ? SafeMarkdownService.ToSafeLiteralText(result.SelectedRelativePath!) : string.Empty;
        SelectedDiffText = !hasSelectedPath
            ? string.Empty
            : string.IsNullOrWhiteSpace(result.SelectedDiff)
                ? japanese ? "この変更にはテキスト差分がありません。" : "No text diff is available for this change."
                : SafeMarkdownService.ToSafeLiteralText(result.SelectedDiff!);
        IsLoading = false;

        OnPropertyChanged(nameof(HasStaged));
        OnPropertyChanged(nameof(HasUnstaged));
        OnPropertyChanged(nameof(HasUntracked));
    }

    internal void ShowUnavailable(string message, SafeMarkdownService markdown)
    {
        ClearGroups();
        StatusText = markdown.ToSafeText(message).Trim();
        SelectedPathText = string.Empty;
        SelectedDiffText = string.Empty;
        IsLoading = false;
        OnPropertyChanged(nameof(HasStaged));
        OnPropertyChanged(nameof(HasUnstaged));
        OnPropertyChanged(nameof(HasUntracked));
    }

    internal void Clear(string status)
    {
        ClearGroups();
        StatusText = status;
        SelectedPathText = string.Empty;
        SelectedDiffText = string.Empty;
        IsLoading = false;
        OnPropertyChanged(nameof(HasStaged));
        OnPropertyChanged(nameof(HasUnstaged));
        OnPropertyChanged(nameof(HasUntracked));
    }

    private void ClearGroups()
    {
        Staged.Clear();
        Unstaged.Clear();
        Untracked.Clear();
    }

    private static void ReplaceGroup(
        ObservableCollection<WorktreeChangePresentationItem> target,
        IEnumerable<WorktreeChangeItem> changes,
        SafeMarkdownService markdown,
        Func<WorktreeChangePresentationItem, Task> select,
        bool japanese)
    {
        WorktreeChangeItem[] items = changes.ToArray();
        bool unchanged = target.Count == items.Length;
        for (int index = 0; unchanged && index < items.Length; index++)
        {
            WorktreeChangePresentationItem current = target[index];
            WorktreeChangeItem next = items[index];
            unchanged = current.Category == next.Category
                && current.RelativePath == next.RelativePath
                && current.PreviousRelativePath == next.PreviousRelativePath
                && current.ChangeText == markdown.ToSafeText(next.ChangeKind).Trim();
        }

        if (unchanged)
        {
            return;
        }

        target.Clear();
        foreach (WorktreeChangeItem item in items)
        {
            target.Add(new WorktreeChangePresentationItem(item, markdown, select, japanese));
        }
    }

    private ObservableCollection<WorktreeChangePresentationItem> CollectionFor(WorktreeChangeCategory category)
        => category switch
        {
            WorktreeChangeCategory.Staged => Staged,
            WorktreeChangeCategory.Unstaged => Unstaged,
            WorktreeChangeCategory.Untracked => Untracked,
            _ => throw new ArgumentOutOfRangeException(nameof(category)),
        };
}

[DataContract]
public sealed class WorktreeChangePresentationItem
{
    private readonly Func<WorktreeChangePresentationItem, Task> select;

    internal WorktreeChangePresentationItem(
        WorktreeChangeItem item,
        SafeMarkdownService markdown,
        Func<WorktreeChangePresentationItem, Task> select,
        bool japanese)
    {
        Category = item.Category;
        RelativePath = item.RelativePath;
        PreviousRelativePath = item.PreviousRelativePath;
        string path = SafeMarkdownService.ToSafeLiteralText(item.RelativePath);
        string previousPath = SafeMarkdownService.ToSafeLiteralText(item.PreviousRelativePath ?? string.Empty);
        string location = previousPath.Length > 0 ? $"{previousPath} → {path}" : path;
        ChangeText = markdown.ToSafeText(item.ChangeKind).Trim();
        DisplayText = $"{ChangeText}: {location}";
        AutomationName = $"{(japanese ? CategoryNameJapanese(Category) : Category.ToString())}: {DisplayText}";
        this.select = select;
        SelectCommand = new AsyncCommand(SelectAsync);
    }

    [DataMember]
    public WorktreeChangeCategory Category { get; }

    [DataMember]
    public string RelativePath { get; }

    internal string? PreviousRelativePath { get; }

    [DataMember]
    public string ChangeText { get; }

    [DataMember]
    public string DisplayText { get; }

    [DataMember]
    public string AutomationName { get; }

    [DataMember]
    public AsyncCommand SelectCommand { get; }

    private Task SelectAsync() => select(this);

    private static string CategoryNameJapanese(WorktreeChangeCategory category)
        => category switch
        {
            WorktreeChangeCategory.Staged => "ステージ済み",
            WorktreeChangeCategory.Unstaged => "未ステージ",
            WorktreeChangeCategory.Untracked => "未追跡",
            _ => "変更",
        };
}
