using System.Text;

using System.Diagnostics.CodeAnalysis;

namespace Codex.VisualStudio.Worker;

internal sealed class McpToolCallProgressTracker
{
    internal const int MaximumEarlyItemsPerConnection = 50;
    internal const int MaximumCompletedTurnsPerConnection = 200;

    private readonly object gate = new();
    private readonly HashSet<TurnKey> activeTurns = [];
    private readonly HashSet<TurnKey> completedTurns = [];
    private readonly Dictionary<long, Queue<TurnKey>> completedTurnOrder = [];
    private readonly HashSet<ItemKey> startedMcpItems = [];
    private readonly HashSet<ItemKey> discardedItems = [];
    private readonly Dictionary<ItemKey, ProgressValue> latestProgress = [];
    private long sequence;

    internal bool TryRecordProgress(
        long connectionGeneration,
        long ownerGeneration,
        string? threadId,
        string? turnId,
        string? itemId,
        string? message,
        out bool shouldEmit)
    {
        shouldEmit = false;
        if (!IsValidIdentity(threadId) || !IsValidIdentity(turnId) || !IsValidIdentity(itemId)
            || string.IsNullOrWhiteSpace(message) || Encoding.UTF8.GetByteCount(message) > 4096)
        {
            return false;
        }

        var turnKey = new TurnKey(connectionGeneration, ownerGeneration, threadId, turnId);
        var itemKey = new ItemKey(turnKey, itemId);
        lock (gate)
        {
            if (!activeTurns.Contains(turnKey) || discardedItems.Contains(itemKey))
            {
                return false;
            }

            if (startedMcpItems.Contains(itemKey))
            {
                if (latestProgress.TryGetValue(itemKey, out ProgressValue? previous)
                    && previous is not null
                    && string.Equals(previous.Message, message, StringComparison.Ordinal))
                {
                    return false;
                }

                latestProgress[itemKey] = new ProgressValue(message, ++sequence);
                shouldEmit = true;
                return true;
            }

            bool duplicate = latestProgress.TryGetValue(itemKey, out ProgressValue? early)
                && early is not null
                && string.Equals(early.Message, message, StringComparison.Ordinal);
            if (duplicate)
            {
                return false;
            }

            latestProgress[itemKey] = new ProgressValue(message, ++sequence);
            TrimEarlyProgress(connectionGeneration);
            return true;
        }
    }

    internal string? OnItemStarted(
        long connectionGeneration,
        long ownerGeneration,
        string? threadId,
        string? turnId,
        string? itemId,
        string? itemType)
    {
        if (!IsValidIdentity(threadId) || !IsValidIdentity(turnId) || !IsValidIdentity(itemId))
        {
            return null;
        }

        var turnKey = new TurnKey(connectionGeneration, ownerGeneration, threadId, turnId);
        var itemKey = new ItemKey(turnKey, itemId);
        lock (gate)
        {
            if (!activeTurns.Contains(turnKey) || discardedItems.Contains(itemKey))
            {
                return null;
            }

            if (!string.Equals(itemType, "mcpToolCall", StringComparison.Ordinal))
            {
                latestProgress.Remove(itemKey);
                discardedItems.Add(itemKey);
                return null;
            }

            if (startedMcpItems.Contains(itemKey))
            {
                return null;
            }

            startedMcpItems.Add(itemKey);
            if (!latestProgress.TryGetValue(itemKey, out ProgressValue? progress) || progress is null)
            {
                return null;
            }

            return progress.Message;
        }
    }

    internal bool TryRestoreActiveMcpToolCall(
        long connectionGeneration,
        long ownerGeneration,
        string? threadId,
        string? turnId,
        string? itemId,
        out string? progressText)
    {
        progressText = null;
        if (!IsValidIdentity(threadId) || !IsValidIdentity(turnId) || !IsValidIdentity(itemId))
        {
            return false;
        }

        var turnKey = new TurnKey(connectionGeneration, ownerGeneration, threadId, turnId);
        var itemKey = new ItemKey(turnKey, itemId);
        lock (gate)
        {
            if (!activeTurns.Contains(turnKey) || discardedItems.Contains(itemKey))
            {
                return false;
            }

            startedMcpItems.Add(itemKey);
            if (latestProgress.TryGetValue(itemKey, out ProgressValue? progress) && progress is not null)
            {
                progressText = progress.Message;
            }

            return true;
        }
    }

    internal void OnItemCompleted(
        long connectionGeneration,
        long ownerGeneration,
        string? threadId,
        string? turnId,
        string? itemId)
    {
        if (!IsValidIdentity(threadId) || !IsValidIdentity(turnId) || !IsValidIdentity(itemId))
        {
            return;
        }

        var turnKey = new TurnKey(connectionGeneration, ownerGeneration, threadId, turnId);
        var itemKey = new ItemKey(turnKey, itemId);
        lock (gate)
        {
            if (!activeTurns.Contains(turnKey))
            {
                return;
            }

            latestProgress.Remove(itemKey);
            startedMcpItems.Remove(itemKey);
            discardedItems.Add(itemKey);
        }
    }

    internal void OnTurnStarted(long connectionGeneration, long ownerGeneration, string? threadId, string? turnId)
    {
        if (!IsValidIdentity(threadId) || !IsValidIdentity(turnId))
        {
            return;
        }

        var turnKey = new TurnKey(connectionGeneration, ownerGeneration, threadId, turnId);
        lock (gate)
        {
            if (completedTurns.Contains(turnKey))
            {
                return;
            }

            if (activeTurns.Contains(turnKey))
            {
                return;
            }

            activeTurns.Add(turnKey);
        }
    }

    internal void OnTurnCompleted(long connectionGeneration, long ownerGeneration, string? threadId, string? turnId)
    {
        if (!IsValidIdentity(threadId))
        {
            return;
        }

        lock (gate)
        {
            if (IsValidIdentity(turnId))
            {
                RecordCompletedTurn(new TurnKey(connectionGeneration, ownerGeneration, threadId, turnId));
            }

            TurnKey[] turnKeys = activeTurns
                .Where(key => key.ConnectionGeneration == connectionGeneration
                    && key.OwnerGeneration == ownerGeneration
                    && string.Equals(key.ThreadId, threadId, StringComparison.Ordinal)
                    && (string.IsNullOrWhiteSpace(turnId)
                        || string.Equals(key.TurnId, turnId, StringComparison.Ordinal)))
                .ToArray();
            foreach (TurnKey turnKey in turnKeys)
            {
                RecordCompletedTurn(turnKey);
                ClearTurn(turnKey);
            }
        }
    }

    internal void OnThreadClosed(long connectionGeneration, long ownerGeneration, string? threadId)
    {
        if (!IsValidIdentity(threadId))
        {
            return;
        }

        lock (gate)
        {
            TurnKey[] turnKeys = activeTurns
                .Where(key => key.ConnectionGeneration == connectionGeneration
                    && key.OwnerGeneration == ownerGeneration
                    && string.Equals(key.ThreadId, threadId, StringComparison.Ordinal))
                .ToArray();
            foreach (TurnKey turnKey in turnKeys)
            {
                ClearTurn(turnKey);
            }
        }
    }

    internal void ResetConnection(long connectionGeneration)
    {
        lock (gate)
        {
            completedTurns.RemoveWhere(key => key.ConnectionGeneration == connectionGeneration);
            completedTurnOrder.Remove(connectionGeneration);

            activeTurns.RemoveWhere(key => key.ConnectionGeneration == connectionGeneration);
            startedMcpItems.RemoveWhere(key => key.Turn.ConnectionGeneration == connectionGeneration);
            discardedItems.RemoveWhere(key => key.Turn.ConnectionGeneration == connectionGeneration);
            foreach (ItemKey key in latestProgress.Keys
                .Where(key => key.Turn.ConnectionGeneration == connectionGeneration)
                .ToArray())
            {
                latestProgress.Remove(key);
            }
        }
    }

    private static bool IsValidIdentity([NotNullWhen(true)] string? value)
        => !string.IsNullOrWhiteSpace(value) && Encoding.UTF8.GetByteCount(value) <= 256;

    private void TrimEarlyProgress(long connectionGeneration)
    {
        ItemKey[] earlyItems = latestProgress.Keys
            .Where(key => key.Turn.ConnectionGeneration == connectionGeneration
                && !startedMcpItems.Contains(key))
            .ToArray();
        while (earlyItems.Length > MaximumEarlyItemsPerConnection)
        {
            ItemKey oldest = earlyItems.MinBy(key => latestProgress[key].Sequence);
            latestProgress.Remove(oldest);
            earlyItems = earlyItems.Where(key => key != oldest).ToArray();
        }
    }

    private void TrimCompletedTurns(long connectionGeneration)
    {
        if (!completedTurnOrder.TryGetValue(connectionGeneration, out Queue<TurnKey>? order))
        {
            return;
        }

        while (completedTurns.Count(key => key.ConnectionGeneration == connectionGeneration) > MaximumCompletedTurnsPerConnection)
        {
            completedTurns.Remove(order.Dequeue());
        }

        if (order.Count == 0)
        {
            completedTurnOrder.Remove(connectionGeneration);
        }
    }

    private void RecordCompletedTurn(TurnKey turnKey)
    {
        if (completedTurns.Contains(turnKey))
        {
            return;
        }

        if (!completedTurnOrder.TryGetValue(turnKey.ConnectionGeneration, out Queue<TurnKey>? order))
        {
            order = new Queue<TurnKey>();
            completedTurnOrder.Add(turnKey.ConnectionGeneration, order);
        }

        completedTurns.Add(turnKey);
        order.Enqueue(turnKey);
        TrimCompletedTurns(turnKey.ConnectionGeneration);
    }

    private void ClearTurn(TurnKey turnKey)
    {
        activeTurns.Remove(turnKey);
        startedMcpItems.RemoveWhere(key => key.Turn == turnKey);
        discardedItems.RemoveWhere(key => key.Turn == turnKey);
        foreach (ItemKey key in latestProgress.Keys.Where(key => key.Turn == turnKey).ToArray())
        {
            latestProgress.Remove(key);
        }
    }

    private readonly record struct TurnKey(long ConnectionGeneration, long OwnerGeneration, string ThreadId, string TurnId);
    private readonly record struct ItemKey(TurnKey Turn, string ItemId);
    private sealed record ProgressValue(string Message, long Sequence);
}
