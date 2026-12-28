using System.Collections.Concurrent;
using System.IO;
using System.Runtime.Serialization;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    internal ThreadOriginStore OriginStore { get; set; } = new();

    // Without a verified account, keep only this worker's in-memory associations.
    private readonly ConcurrentDictionary<string, string> sessionOrigins = new(StringComparer.Ordinal);

    private string? CurrentSolutionPath { get; set; }
    private bool originHistoryRequested;
    private bool historyAccountRefreshPending;

    private string? OriginIdentity => verifiedThreadApprovalOwner is { } verified
        && IsCurrentOwner(verified.Owner) ? verified.Identity : null;

    private string? FindOrigin(string threadId)
        => OriginStore.Find(OriginIdentity, Status.Target, threadId)
            ?? sessionOrigins.GetValueOrDefault(threadId);

    private void RefreshOriginAccount(string? previousIdentity, AccountState state)
    {
        string? identity = OriginIdentity;
        if (previousIdentity == identity && state is not (AccountState.SignedOut or AccountState.SigningIn)
            && !(state == AccountState.SignedIn && historyAccountRefreshPending))
        {
            return;
        }

        historyAccountRefreshPending = state != AccountState.SignedIn;
        RetireHistoryRequests();
        historyHasAdditionalPages = false;
        InvalidateHistorySummaryCache();
        Interlocked.Increment(ref threadListScopeGeneration);
        Interlocked.Increment(ref historyManagementGeneration);
        ClearHistorySectionsForOriginChange();

        // Associations made before the first successful account read are local to this worker.
        if (previousIdentity is not null || state is AccountState.SignedOut or AccountState.SigningIn)
        {
            sessionOrigins.Clear();
            lock (threadHistoryStateGate)
            {
                Threads.Clear();
                nextCursor = null;
                ClearHistoryRowSelection();
            }
            if (!IsThreadJoined)
            {
                SelectedThread = null;
            }
        }

        lock (threadHistoryStateGate)
        {
            foreach (ThreadHistoryRowViewModel row in threadRowsById.Values)
            {
                row.OriginLabel = GetOriginLabel(row.Thread);
            }
        }

        // Session-only accounts can still load live data. Only cache reuse needs an identity.
        if (state == AccountState.SignedIn && IsConnectedState(Status.State))
        {
            if (IsHistoryOpen)
            {
                _ = LoadThreadSectionsAsync();
            }
            if (originHistoryRequested)
            {
                _ = ReloadThreadsAsync();
            }
        }
    }

    // A derived conversation carries its source's context, even when joined from another solution.
    private void RememberOrigin(string threadId, string? sourceId = null)
    {
        string? path = sourceId is null ? CurrentSolutionPath : FindOrigin(sourceId);
        if (path is null || WorkspaceChanging || string.IsNullOrWhiteSpace(threadId))
        {
            return;
        }

        InvalidateHistorySummaryCache();
        OriginStore.Remember(OriginIdentity, Status.Target, threadId, path);
        sessionOrigins.TryAdd(threadId, path);
    }

    private static bool SameLocalPath(string? left, string? right)
        => LocalPath.TryCreate(left, out LocalPath first) && LocalPath.TryCreate(right, out LocalPath second)
            && first.Equals(second);

    private bool BelongsToCurrentSolution(ThreadSummary thread)
        => SameLocalPath(CurrentSolutionPath, FindOrigin(thread.Id));

    private string GetOriginLabel(ThreadSummary thread)
    {
        if (CurrentSolutionPath is null)
        {
            return string.Empty;
        }

        if (FindOrigin(thread.Id) is not { } path)
        {
            return IsJapaneseUi ? "所属不明" : "Unknown origin";
        }

        return SafeMarkdownService.ToSafeLiteralText(Path.GetFileName(path));
    }

    // A page of unrelated conversations should not make the current solution look empty.
    private async Task<(ThreadPage First, ThreadPage Displayed)> ReadHistoryPageAsync(
        OwnerSnapshot owner, IReadOnlyList<string>? directories, string? cursor,
        long scopeGeneration, long historyGeneration, CancellationToken cancellationToken)
    {
        originHistoryRequested = true;
        IWorkerBridge source = bridge;
        ThreadPage? first = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        for (int pageIndex = 0; ; pageIndex++)
        {
            ThreadPage page = await source.ListThreadsAsync(
                StampOwner(CreateManagedThreadListRequest(directories, cursor), owner), cancellationToken).ConfigureAwait(false);
            first ??= page;
            if (!IsSolutionScope || !IsCurrentOwner(owner) || !MatchesOwner(page, owner)
                || scopeGeneration != Interlocked.Read(ref threadListScopeGeneration)
                || historyGeneration != Interlocked.Read(ref historyManagementGeneration)
                || page.NextCursor is not { Length: > 0 } next || pageIndex >= 9
                || !cursors.Add(next) || page.Threads.Any(BelongsToCurrentSolution))
            {
                return (first, page);
            }
            cursor = next;
        }
    }
}

public sealed partial class ThreadHistoryRowViewModel
{
    [DataMember]
    public string OriginLabel
    {
        get;
        internal set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasOriginLabel));
            }
        }
    } = string.Empty;

    [DataMember]
    public bool HasOriginLabel => OriginLabel.Length > 0;
}
