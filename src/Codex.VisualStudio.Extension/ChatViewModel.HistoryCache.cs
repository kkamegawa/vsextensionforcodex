using System.Diagnostics;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    // Only two first pages survive a scope switch. Never retain a worker response,
    // transcript, permission state or resume settings in the display cache.
    private const int MaximumCachedHistoryRows = 25;
    private static readonly TimeSpan HistoryPageLifetime = TimeSpan.FromSeconds(30);
    private sealed record HistoryKey(OwnerSnapshot Owner, string Account, ConnectionTargetKind Kind,
        string? Target, string? Solution, long Workspace, long Epoch);
    private sealed record CachedHistoryRow(ThreadSummary Summary, long Sequence, ThreadReadStateSnapshot? ReadState);
    private sealed record CachedHistoryPage(HistoryKey Key, DateTimeOffset ExpiresAt, CachedHistoryRow[] Rows, string? NextCursor);

    private long historySummaryEpoch;
    private bool historyHasAdditionalPages;
    private CachedHistoryPage? allHistoryPage;
    private CachedHistoryPage? solutionHistoryPage;

    private void InvalidateHistorySummaryCache()
    {
        lock (threadHistoryStateGate)
        {
            Interlocked.Increment(ref historySummaryEpoch);
            allHistoryPage = null;
            solutionHistoryPage = null;
        }
    }

    private HistoryKey? CurrentHistoryOwnerKey()
    {
        if (OriginIdentity is not { Length: > 0 } identity || Status.Target is not { } target
            || (target.Kind == ConnectionTargetKind.Remote && string.IsNullOrWhiteSpace(target.Fingerprint)))
        {
            return null;
        }

        return new(CaptureOwnerSnapshot(), identity, target.Kind, target.Fingerprint, CurrentSolutionPath,
            Interlocked.Read(ref workspaceRevision), Interlocked.Read(ref historySummaryEpoch));
    }

    private HistoryKey? CurrentHistoryKey()
    {
        if (selectedThreadListScopeId is not (AllConversationsScopeId or CurrentSolutionScopeId)
            || showArchivedThreads || !string.IsNullOrWhiteSpace(selectedThreadSectionId)
            || !string.IsNullOrWhiteSpace(historySearchText) || threadListWorkingDirectories is not null)
        {
            return null;
        }

        return CurrentHistoryOwnerKey();
    }

    private static ThreadSummary CopyHistorySummary(ThreadSummary thread) => new()
    {
        Id = thread.Id,
        Name = thread.Name,
        Preview = thread.Preview,
        Cwd = thread.Cwd,
        UpdatedAt = thread.UpdatedAt,
        ModelProviderId = thread.ModelProviderId,
        ModelProviderName = thread.ModelProviderName,
        LinkedParentThreadId = thread.LinkedParentThreadId,
        ParentThreadId = thread.ParentThreadId,
        Archived = thread.Archived,
        SectionId = thread.SectionId,
        SectionName = thread.SectionName,
        Status = thread.Status,
    };

    // Called under threadHistoryStateGate. A solution scan may cache the unfiltered
    // first page without publishing its rows or advancing their read-state sequences.
    private void CacheHistoryPage(HistoryRead readRequest, ThreadPage page, bool isFirstPage, bool displayed)
    {
        if (readRequest.Key is not { } key || key != CurrentHistoryKey())
        {
            return;
        }

        CachedHistoryPage? snapshot = SnapshotHistoryPage(key, page, readRequest.Watermarks, displayed);
        if (isFirstPage)
        {
            allHistoryPage = snapshot;
        }
        if (displayed && (IsSolutionScope || (CurrentSolutionPath is not null
            && (page.NextCursor is null || page.Threads.Any(BelongsToCurrentSolution)))))
        {
            solutionHistoryPage = snapshot;
        }
    }

    private CachedHistoryPage? SnapshotHistoryPage(HistoryKey key, ThreadPage page,
        Dictionary<string, long> watermarks, bool displayed)
    {
        // Never truncate a page and thereby skip rows when following its cursor.
        if (page.Threads.Count > MaximumCachedHistoryRows)
        {
            return null;
        }

        var rows = new List<CachedHistoryRow>(page.Threads.Count);
        foreach (ThreadSummary thread in page.Threads)
        {
            long sequence = watermarks.GetValueOrDefault(thread.Id);
            ThreadReadStateSnapshot? state = null;
            if (sequence == GetThreadReadStateSequence(thread.Id))
            {
                if (page.ReadStatesAvailable && page.ReadStates.TryGetValue(thread.Id, out var read))
                {
                    state = CopyHistoryReadState(read);
                }
                if (displayed)
                {
                    sequence++;
                }
            }
            rows.Add(new(CopyHistorySummary(thread), sequence, state));
        }
        return new(key, timeProvider.GetUtcNow().Add(HistoryPageLifetime), rows.ToArray(), page.NextCursor);
    }

    private static ThreadReadStateSnapshot? CopyHistoryReadState(ThreadReadStateSnapshot? state)
        => state is null ? null : new() { Kind = state.Kind, Revision = state.Revision, TurnId = state.TurnId };

    // Called under threadHistoryStateGate. Keep newer receipts even when the row
    // has been pruned from the visible list, without extending either page's lifetime.
    private void UpdateCachedHistoryReadState(string threadId, ThreadReadStateSnapshot? state)
    {
        if ((allHistoryPage is null && solutionHistoryPage is null) || CurrentHistoryOwnerKey() is not { } key)
        {
            return;
        }

        long sequence = GetThreadReadStateSequence(threadId);
        UpdatePage(allHistoryPage);
        if (!ReferenceEquals(allHistoryPage, solutionHistoryPage))
        {
            UpdatePage(solutionHistoryPage);
        }

        void UpdatePage(CachedHistoryPage? page)
        {
            if (page is null || page.Key != key)
            {
                return;
            }

            for (int i = 0; i < page.Rows.Length; i++)
            {
                CachedHistoryRow row = page.Rows[i];
                if (row.Sequence < sequence && string.Equals(row.Summary.Id, threadId, StringComparison.Ordinal))
                {
                    page.Rows[i] = row with { Sequence = sequence, ReadState = CopyHistoryReadState(state) };
                }
            }
        }
    }

    private CachedHistoryPage? GetHistoryPage()
    {
        CachedHistoryPage? page = IsSolutionScope ? solutionHistoryPage : allHistoryPage;
        return page is not null && !WorkspaceChanging && page.Key == CurrentHistoryKey() ? page : null;
    }

    private HistoryListMetrics? PresentCachedHistory()
    {
        lock (threadHistoryStateGate)
        {
            if (GetHistoryPage() is not { } page || timeProvider.GetUtcNow() >= page.ExpiresAt)
            {
                return null;
            }

            int filtered = ReconcileHistoryRows(page.Rows.Select(row => CopyHistorySummary(row.Summary)), trackLinkedRelationships: false);
            foreach (CachedHistoryRow row in page.Rows)
            {
                if (row.Sequence == GetThreadReadStateSequence(row.Summary.Id))
                {
                    FindThreadRow(row.Summary.Id)?.UpdateReadState(row.ReadState);
                }
            }
            nextCursor = page.NextCursor;
            historyHasAdditionalPages = false;
            return new HistoryListMetrics(selectedThreadListScopeId, page.Rows.Length, filtered, ThreadRows.Count);
        }
    }

    private void LogHistoryPresentation(string stage, long start, HistoryListMetrics? cached)
        => LogHistoryTiming(stage, start, cached ?? new HistoryListMetrics(selectedThreadListScopeId, 0, 0, ThreadRows.Count),
            cached.HasValue ? "hit" : "miss");

    private static void LogHistoryTiming(string stage, long start, HistoryListMetrics? metrics, string? cacheStatus = null)
        => ExtensionDiagnostics.WriteEvent("thread/list", cacheStatus is null ? stage : $"{stage}_{cacheStatus}",
            elapsedMilliseconds: Stopwatch.GetElapsedTime(start).TotalMilliseconds, history: metrics);
}
