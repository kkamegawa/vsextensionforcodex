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
    private int historyRefreshDeferredForAccount;
    private bool historySignInPending;

    private string? OriginIdentity => verifiedThreadApprovalOwner is { } verified
        && IsCurrentOwner(verified.Owner) ? verified.Identity : null;

    private string? FindOrigin(string threadId)
        => OriginStore.Find(OriginIdentity, Status.Target, threadId)
            ?? sessionOrigins.GetValueOrDefault(threadId);

    private bool ShouldDeferReadyHistoryRefresh(bool? reloadThreads)
    {
        // Register the deferred read under the same gate as account notifications so a
        // completed check cannot race past it. An explicit History open may still read live.
        lock (accountStatusUpdateGate)
        {
            if (reloadThreads is null || Account.State is not (AccountState.Checking or AccountState.SigningIn))
            {
                return false;
            }

            originHistoryRequested = true;
            historySignInPending |= Account.State == AccountState.SigningIn;
            Interlocked.Exchange(ref historyRefreshDeferredForAccount, 1);
            ExtensionDiagnostics.WriteEvent("thread/list", "history_refresh_deferred_account_check", "local");
            return true;
        }
    }

    private bool RefreshOriginAccount(string? previousIdentity, AccountState state)
    {
        string? identity = OriginIdentity;
        historySignInPending |= state == AccountState.SigningIn;
        bool resolved = state is AccountState.SignedIn or AccountState.SignedOut or AccountState.Unavailable;
        bool completedSignIn = resolved && historySignInPending;
        if (resolved)
        {
            historySignInPending = false;
        }
        bool resumeDeferredHistoryRefresh = resolved && Interlocked.Exchange(ref historyRefreshDeferredForAccount, 0) != 0;
        // A manual read can satisfy the deferred prefetch. Preserve its cursor and loaded
        // pages only when the check finishes without changing the account boundary.
        if (resumeDeferredHistoryRefresh && !completedSignIn && previousIdentity == identity && historyHasAdditionalPages
            && state is AccountState.SignedIn or AccountState.Unavailable)
        {
            historyAccountRefreshPending = false;
            return false;
        }

        if (previousIdentity == identity && state is not (AccountState.SignedOut or AccountState.SigningIn)
            && !(state == AccountState.SignedIn && historyAccountRefreshPending)
            && !resumeDeferredHistoryRefresh && !completedSignIn)
        {
            return false;
        }

        historyAccountRefreshPending = state != AccountState.SignedIn;
        RetireHistoryRequests();
        historyHasAdditionalPages = false;
        InvalidateHistorySummaryCache();
        Interlocked.Increment(ref threadListScopeGeneration);
        Interlocked.Increment(ref historyManagementGeneration);
        ClearHistorySectionsForOriginChange();

        // Associations made before the first successful account read are local to this worker.
        if (completedSignIn || previousIdentity is not null || state is AccountState.SignedOut or AccountState.SigningIn)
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

        // The caller starts these reads after Account.Update publishes the new state and
        // workspace ID, so their cache keys cannot capture the previous account snapshot.
        return (state == AccountState.SignedIn || resumeDeferredHistoryRefresh
            || (completedSignIn && state == AccountState.Unavailable)) && IsConnectedState(Status.State);
    }

    private void RefreshOriginHistory()
    {
        // Session-only accounts can still load live data. Only cache reuse needs an identity.
        if (IsHistoryOpen)
        {
            _ = LoadThreadSectionsAsync();
        }
        if (originHistoryRequested)
        {
            _ = ReloadThreadsAsync();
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

    private sealed record HistoryRead(ThreadListRequestLease Lease, long ScopeGeneration,
        long HistoryGeneration, HistoryKey? Key, Dictionary<string, long> Watermarks);

    private bool IsCurrentHistoryRead(HistoryRead read, ThreadPage page)
        => ReferenceEquals(Volatile.Read(ref activeThreadListRequest), read.Lease)
            && IsCurrentOwner(read.Lease.Owner) && MatchesOwner(page, read.Lease.Owner)
            && read.ScopeGeneration == Interlocked.Read(ref threadListScopeGeneration)
            && read.HistoryGeneration == Interlocked.Read(ref historyManagementGeneration);

    // A page of unrelated conversations should not make the current solution look empty.
    private async Task<(ThreadPage Displayed, int FetchedCount, bool IsFirstPage)> ReadHistoryPageAsync(
        HistoryRead read, IReadOnlyList<string>? directories, string? cursor, CancellationToken cancellationToken)
    {
        originHistoryRequested = true;
        IWorkerBridge source = bridge;
        OwnerSnapshot owner = read.Lease.Owner;
        int fetchedCount = 0;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        for (int pageIndex = 0; ; pageIndex++)
        {
            ThreadPage page = await source.ListThreadsAsync(
                StampOwner(CreateManagedThreadListRequest(directories, cursor), owner), cancellationToken).ConfigureAwait(false);
            fetchedCount += page.Threads.Count;
            if (!IsSolutionScope || !IsCurrentHistoryRead(read, page)
                || page.NextCursor is not { Length: > 0 } next || pageIndex >= 9
                || !cursors.Add(next) || page.Threads.Any(BelongsToCurrentSolution))
            {
                return (page, fetchedCount, cursor is null);
            }

            // All uses the same unfiltered first request. Make its page available now,
            // even if finding a matching solution takes several more round trips.
            if (cursor is null && read.Key is not null)
            {
                lock (threadHistoryStateGate)
                {
                    if (IsCurrentHistoryRead(read, page))
                    {
                        CacheHistoryPage(read, page, isFirstPage: true, displayed: false);
                    }
                }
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
