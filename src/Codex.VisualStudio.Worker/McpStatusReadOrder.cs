using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

/// <summary>Orders status snapshots and notifications for one connection.</summary>
internal sealed class McpStatusReadOrder
{
    internal const int MaximumEntries = 10000;
    private const int MaximumQueries = 1024;
    private readonly Lock gate = new();
    private readonly Dictionary<CodexSessionService.McpRegistrationKey, Entry> entries = [];
    private readonly LinkedList<CodexSessionService.McpRegistrationKey> leastRecentlyUsed = new();
    private readonly List<Query> queries = [];
    private long revision;
    private DateTimeOffset? evictedFollowUpsBlockedUntil;

    internal long CurrentRevision
    {
        get
        {
            lock (gate)
            {
                return revision;
            }
        }
    }

    internal sealed class Query(long revision, Func<CodexSessionService.McpRegistrationKey, bool> matches)
    {
        public long Revision { get; } = revision;
        public Func<CodexSessionService.McpRegistrationKey, bool> Matches { get; } = matches;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Invalidated { get; set; }
    }

    private sealed class Entry(CodexSessionService.McpRegistrationKey key)
    {
        public LinkedListNode<CodexSessionService.McpRegistrationKey> Node { get; } = new(key);
        public long Revision;
        public long? UncertainRevision;
        public bool Pending;
        public bool Scheduled;
        public DateTimeOffset? LastFollowUp;
        public McpRuntimeStatus? Status;
        public long? Duration;
    }

    internal Query Begin(Func<CodexSessionService.McpRegistrationKey, bool> matches)
    {
        lock (gate)
        {
            // Retain live queries and completed newer queries needed to fence older responses.
            // Reject excess dispatches instead of dropping a fence.
            if (queries.Count >= MaximumQueries)
            {
                throw new InvalidOperationException("Too many MCP status queries are outstanding.");
            }

            var query = new Query(++revision, matches);
            queries.Add(query);
            foreach (var pair in entries)
            {
                if (matches(pair.Key))
                {
                    pair.Value.Revision = query.Revision;
                    pair.Value.UncertainRevision = null;
                    pair.Value.Pending = false;
                }
            }

            return query;
        }
    }

    // Returns true when the notification needs a single background reconciliation.
    internal bool Observe(CodexSessionService.McpRegistrationKey key, McpRuntimeStatus status, long? duration)
    {
        lock (gate)
        {
            Entry entry = GetEntry(key);
            entry.Revision = ++revision;
            entry.UncertainRevision = null;
            entry.Status = status;
            entry.Duration = duration;
            if (!queries.Any(query => !query.Completion.Task.IsCompleted && query.Matches(key)))
            {
                return false;
            }

            entry.Pending = true;
            if (entry.Scheduled)
            {
                return false;
            }

            entry.Scheduled = true;
            return true;
        }
    }

    // A completed login supersedes earlier status reads without proving a live connection.
    internal void FenceLoginCompletion(CodexSessionService.McpRegistrationKey key)
    {
        lock (gate)
        {
            Entry entry = GetEntry(key);
            entry.Revision = ++revision;
            entry.UncertainRevision = null;
            entry.Pending = false;
            entry.Status = null;
            entry.Duration = null;
        }
    }

    // Check staged pages without changing the state before the complete inventory is available.
    internal bool IsCurrent(Query query, CodexSessionService.McpRegistrationKey key)
    {
        lock (gate)
        {
            return IsCurrentCore(query, key);
        }
    }

    internal bool TryApply(Query query, CodexSessionService.McpRegistrationKey key, McpRuntimeStatus? status, long? duration)
    {
        lock (gate)
        {
            if (!IsCurrentCore(query, key))
            {
                return false;
            }

            Entry entry = GetEntry(key);
            // Creating an entry can evict a registration and invalidate this query.
            if (!IsCurrentCore(query, key))
            {
                return false;
            }

            entry.Revision = query.Revision;
            entry.UncertainRevision = null;
            if (status is not null)
            {
                entry.Status = status;
                entry.Duration = duration ?? entry.Duration;
            }

            return true;
        }
    }

    internal bool IsLatestObservation(CodexSessionService.McpRegistrationKey key, long revision)
    {
        lock (gate)
        {
            return revision > 0 && entries.TryGetValue(key, out Entry? entry) && entry.Revision == revision;
        }
    }

    internal (McpRuntimeStatus? Status, long? Duration) Latest(CodexSessionService.McpRegistrationKey key)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(key, out Entry? entry))
            {
                return (null, null);
            }

            Touch(entry);
            return (entry.Status, entry.Duration);
        }
    }

    // Apply only the uncertainty reserved by the last follow-up, if no newer event intervened.
    internal bool MarkUncertain(CodexSessionService.McpRegistrationKey key)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(key, out Entry? entry)
                || entry.UncertainRevision is not long expected
                || entry.Revision != expected)
            {
                return false;
            }

            entry.Revision = ++revision;
            entry.UncertainRevision = null;
            entry.Status = McpRuntimeStatus.Unknown;
            entry.Duration = null;
            return true;
        }
    }

    internal bool TryMarkQueryUncertain(Query query, CodexSessionService.McpRegistrationKey key)
    {
        lock (gate)
        {
            if (!IsCurrentCore(query, key))
            {
                return false;
            }

            Entry entry = GetEntry(key);
            if (!IsCurrentCore(query, key))
            {
                return false;
            }

            entry.Revision = ++revision;
            entry.UncertainRevision = null;
            entry.Status = McpRuntimeStatus.Unknown;
            entry.Duration = null;
            return true;
        }
    }

    internal void Complete(Query query)
    {
        lock (gate)
        {
            // Keep newer dispatches until every older outstanding query has finished.
            query.Completion.TrySetResult();
            long oldest = queries.Where(item => !item.Completion.Task.IsCompleted)
                .Select(item => item.Revision).DefaultIfEmpty(long.MaxValue).Min();
            queries.RemoveAll(item => item.Completion.Task.IsCompleted && item.Revision < oldest);
        }
    }

    internal (Task? Wait, bool Read, bool Uncertain) ReserveFollowUp(
        CodexSessionService.McpRegistrationKey key, DateTimeOffset now)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(key, out Entry? entry))
            {
                return (null, false, false);
            }

            Touch(entry);
            if (!entry.Pending)
            {
                entry.Scheduled = false;
                return (null, false, false);
            }

            Task[] active = queries.Where(query => !query.Completion.Task.IsCompleted && query.Matches(key))
                .Select(query => query.Completion.Task).ToArray();
            if (active.Length != 0)
            {
                return (Task.WhenAll(active), false, false);
            }

            entry.Pending = false;
            entry.Scheduled = false;
            if ((entry.LastFollowUp is DateTimeOffset last && now - last < TimeSpan.FromSeconds(30))
                || (entry.LastFollowUp is null && evictedFollowUpsBlockedUntil is DateTimeOffset until && now < until))
            {
                entry.UncertainRevision = entry.Revision;
                return (null, false, true);
            }

            entry.LastFollowUp = now;
            return (null, true, false);
        }
    }

    private bool IsCurrentCore(Query query, CodexSessionService.McpRegistrationKey key)
        => !query.Invalidated
            && !query.Completion.Task.IsCompleted
            && queries.Contains(query)
            && query.Matches(key)
            && (!entries.TryGetValue(key, out Entry? entry) || entry.Revision <= query.Revision)
            && !queries.Any(other => other.Revision > query.Revision && other.Matches(key));

    private Entry GetEntry(CodexSessionService.McpRegistrationKey key)
    {
        if (entries.TryGetValue(key, out Entry? entry))
        {
            Touch(entry);
            return entry;
        }

        if (entries.Count >= MaximumEntries)
        {
            LinkedListNode<CodexSessionService.McpRegistrationKey> oldest = leastRecentlyUsed.First!;
            Entry evicted = entries[oldest.Value];
            if (evicted.LastFollowUp is DateTimeOffset lastFollowUp)
            {
                DateTimeOffset until = lastFollowUp.AddSeconds(30);
                if (evictedFollowUpsBlockedUntil is null || until > evictedFollowUpsBlockedUntil)
                {
                    // A forgotten registration must not bypass the follow-up limit.
                    evictedFollowUpsBlockedUntil = until;
                }
            }

            entries.Remove(oldest.Value);
            leastRecentlyUsed.RemoveFirst();
            // An evicted observation may have superseded any matching in-flight response.
            // Invalidate those queries before forgetting the observation.
            foreach (Query query in queries)
            {
                if (query.Matches(oldest.Value))
                {
                    query.Invalidated = true;
                }
            }
        }

        entry = new Entry(key);
        entries.Add(key, entry);
        leastRecentlyUsed.AddLast(entry.Node);
        return entry;
    }

    private void Touch(Entry entry)
    {
        leastRecentlyUsed.Remove(entry.Node);
        leastRecentlyUsed.AddLast(entry.Node);
    }
}
