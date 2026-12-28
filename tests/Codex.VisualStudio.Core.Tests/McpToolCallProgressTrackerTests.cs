using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed class McpToolCallProgressTrackerTests
{
    [TestMethod]
    public void ProgressRoutesBySeparateIdentityFieldsAndSuppressesDuplicates()
    {
        var tracker = new McpToolCallProgressTracker();
        tracker.OnTurnStarted(1, 2, "thread:alpha", "turn:one");
        tracker.OnTurnStarted(1, 2, "thread", "alpha:turn:one");

        Assert.IsNull(tracker.OnItemStarted(1, 2, "thread:alpha", "turn:one", "item:one", "mcpToolCall"));
        Assert.IsNull(tracker.OnItemStarted(1, 2, "thread", "alpha:turn:one", "item:one", "mcpToolCall"));

        Assert.IsTrue(tracker.TryRecordProgress(1, 2, "thread:alpha", "turn:one", "item:one", "one", out bool firstShouldEmit));
        Assert.IsTrue(firstShouldEmit);
        Assert.IsFalse(tracker.TryRecordProgress(1, 2, "thread:alpha", "turn:one", "item:one", "one", out bool duplicateShouldEmit));
        Assert.IsFalse(duplicateShouldEmit);
        Assert.IsTrue(tracker.TryRecordProgress(1, 2, "thread", "alpha:turn:one", "item:one", "two", out bool secondShouldEmit));
        Assert.IsTrue(secondShouldEmit);
    }

    [TestMethod]
    public void EarlyProgressKeepsLatestMessageAndNonMcpStartDiscardsIt()
    {
        var tracker = new McpToolCallProgressTracker();
        tracker.OnTurnStarted(1, 2, "thread", "turn");

        Assert.IsTrue(tracker.TryRecordProgress(1, 2, "thread", "turn", "mcp-item", "first", out bool shouldEmitFirst));
        Assert.IsFalse(shouldEmitFirst);
        Assert.IsTrue(tracker.TryRecordProgress(1, 2, "thread", "turn", "mcp-item", "latest", out bool shouldEmitLatest));
        Assert.IsFalse(shouldEmitLatest);
        Assert.AreEqual("latest", tracker.OnItemStarted(1, 2, "thread", "turn", "mcp-item", "mcpToolCall"));

        Assert.IsTrue(tracker.TryRecordProgress(1, 2, "thread", "turn", "other-item", "waiting text", out bool shouldEmitOther));
        Assert.IsFalse(shouldEmitOther);
        Assert.IsNull(tracker.OnItemStarted(1, 2, "thread", "turn", "other-item", "commandExecution"));
        Assert.IsFalse(tracker.TryRecordProgress(1, 2, "thread", "turn", "other-item", "late text", out _));
    }

    [TestMethod]
    public void DuplicateLifecycleEventsDoNotResetActiveProgressState()
    {
        var tracker = new McpToolCallProgressTracker();
        tracker.OnItemCompleted(1, 2, "thread", "turn", "item");
        tracker.OnTurnStarted(1, 2, "thread", "turn");
        Assert.IsTrue(tracker.TryRecordProgress(1, 2, "thread", "turn", "item", "early", out _));

        tracker.OnTurnStarted(1, 2, "thread", "turn");
        Assert.AreEqual("early", tracker.OnItemStarted(1, 2, "thread", "turn", "item", "mcpToolCall"));
        Assert.IsNull(tracker.OnItemStarted(1, 2, "thread", "turn", "item", "mcpToolCall"));
        Assert.IsFalse(tracker.TryRecordProgress(1, 2, "thread", "turn", "item", "early", out _));
        Assert.IsTrue(tracker.TryRecordProgress(1, 2, "thread", "turn", "item", "running", out bool shouldEmit));
        Assert.IsTrue(shouldEmit);
    }

    [TestMethod]
    public void EarlyProgressEvictsLeastRecentlyUpdatedKeyAtFiftyOne()
    {
        var tracker = new McpToolCallProgressTracker();
        tracker.OnTurnStarted(3, 4, "thread", "turn");
        for (int index = 0; index < McpToolCallProgressTracker.MaximumEarlyItemsPerConnection; index++)
        {
            Assert.IsTrue(tracker.TryRecordProgress(3, 4, "thread", "turn", $"item-{index}", $"value-{index}", out _));
        }

        Assert.IsTrue(tracker.TryRecordProgress(3, 4, "thread", "turn", "item-0", "newest-zero", out _));
        Assert.IsTrue(tracker.TryRecordProgress(3, 4, "thread", "turn", "item-50", "value-50", out _));

        Assert.IsNull(tracker.OnItemStarted(3, 4, "thread", "turn", "item-1", "mcpToolCall"));
        Assert.AreEqual("newest-zero", tracker.OnItemStarted(3, 4, "thread", "turn", "item-0", "mcpToolCall"));
        Assert.AreEqual("value-50", tracker.OnItemStarted(3, 4, "thread", "turn", "item-50", "mcpToolCall"));
    }

    [TestMethod]
    public void EarlyProgressBoundIsPerConnectionAcrossOwnerGenerations()
    {
        var tracker = new McpToolCallProgressTracker();
        tracker.OnTurnStarted(3, 4, "thread", "turn-a");
        for (int index = 0; index < McpToolCallProgressTracker.MaximumEarlyItemsPerConnection; index++)
        {
            Assert.IsTrue(tracker.TryRecordProgress(3, 4, "thread", "turn-a", $"item-{index}", $"value-{index}", out _));
        }

        tracker.OnTurnStarted(3, 5, "thread", "turn-b");
        Assert.IsTrue(tracker.TryRecordProgress(3, 5, "thread", "turn-b", "item-50", "value-50", out _));

        Assert.IsNull(tracker.OnItemStarted(3, 4, "thread", "turn-a", "item-0", "mcpToolCall"));
        Assert.AreEqual("value-50", tracker.OnItemStarted(3, 5, "thread", "turn-b", "item-50", "mcpToolCall"));
    }

    [TestMethod]
    public void InvalidBoundsUnknownTurnsAndLateCompletedItemsAreIgnored()
    {
        var tracker = new McpToolCallProgressTracker();

        Assert.IsFalse(tracker.TryRecordProgress(1, 2, "thread", "unknown", "item", "message", out _));
        tracker.OnTurnStarted(1, 2, "thread", "turn");
        Assert.IsFalse(tracker.TryRecordProgress(1, 2, "", "turn", "item", "message", out _));
        Assert.IsFalse(tracker.TryRecordProgress(1, 2, "thread", "turn", "item", " ", out _));
        Assert.IsFalse(tracker.TryRecordProgress(1, 2, new string('a', 257), "turn", "item", "message", out _));
        Assert.IsFalse(tracker.TryRecordProgress(1, 2, "thread", "turn", new string('界', 86), "message", out _));
        Assert.IsTrue(tracker.TryRecordProgress(1, 2, "thread", "turn", new string('界', 85), new string('x', 4096), out bool shouldEmit));
        Assert.IsFalse(shouldEmit);
        Assert.IsFalse(tracker.TryRecordProgress(1, 2, "thread", "turn", "other", new string('界', 1366), out _));

        tracker.OnItemCompleted(1, 2, "thread", "turn", new string('界', 85));
        Assert.IsNull(tracker.OnItemStarted(1, 2, "thread", "turn", new string('界', 85), "mcpToolCall"));
        Assert.IsFalse(tracker.TryRecordProgress(1, 2, "thread", "turn", new string('界', 85), "late", out _));
        Assert.IsNull(tracker.OnItemStarted(1, 2, "thread", "turn", "other", "mcpToolCall"));

        tracker.OnTurnCompleted(1, 2, "thread", "turn");
        Assert.IsFalse(tracker.TryRecordProgress(1, 2, "thread", "turn", "new-item", "after completion", out _));
    }

    [TestMethod]
    public void RestoreActiveMcpCallReturnsBufferedProgressAndCompletionBlocksLateUpdates()
    {
        var tracker = new McpToolCallProgressTracker();
        tracker.OnTurnStarted(2, 3, "thread", "turn");
        Assert.IsTrue(tracker.TryRecordProgress(2, 3, "thread", "turn", "item", "Recorded before restore.", out bool shouldEmit));
        Assert.IsFalse(shouldEmit);

        Assert.IsTrue(tracker.TryRestoreActiveMcpToolCall(2, 3, "thread", "turn", "item", out string? restoredProgress));
        Assert.AreEqual("Recorded before restore.", restoredProgress);
        Assert.IsTrue(tracker.TryRestoreActiveMcpToolCall(2, 3, "thread", "turn", "item", out restoredProgress));
        Assert.AreEqual("Recorded before restore.", restoredProgress);

        tracker.OnItemCompleted(2, 3, "thread", "turn", "item");
        Assert.IsFalse(tracker.TryRestoreActiveMcpToolCall(2, 3, "thread", "turn", "item", out _));
        Assert.IsFalse(tracker.TryRecordProgress(2, 3, "thread", "turn", "item", "Late replay.", out _));
    }

    [TestMethod]
    public void ResetConnectionPreventsReusedIdentifiersFromReceivingOldProgress()
    {
        var tracker = new McpToolCallProgressTracker();
        tracker.OnTurnStarted(5, 6, "thread", "turn");
        Assert.IsTrue(tracker.TryRecordProgress(5, 6, "thread", "turn", "item", "old connection", out _));

        tracker.ResetConnection(5);
        tracker.OnTurnStarted(7, 6, "thread", "turn");

        Assert.IsFalse(tracker.TryRecordProgress(5, 6, "thread", "turn", "item", "late old connection", out _));
        Assert.IsNull(tracker.OnItemStarted(7, 6, "thread", "turn", "item", "mcpToolCall"));
        Assert.IsTrue(tracker.TryRecordProgress(7, 6, "thread", "turn", "item", "new connection", out bool shouldEmit));
        Assert.IsTrue(shouldEmit);
    }

    [TestMethod]
    public void CompletedTurnCannotBeReactivatedByStaleInProgressSnapshot()
    {
        var tracker = new McpToolCallProgressTracker();
        tracker.OnTurnStarted(1, 2, "thread", "turn");
        Assert.IsTrue(tracker.TryRecordProgress(1, 2, "thread", "turn", "item", "Running", out bool shouldEmit));
        Assert.IsFalse(shouldEmit);

        tracker.OnTurnCompleted(1, 2, "thread", "turn");
        tracker.OnTurnStarted(1, 2, "thread", "turn");

        Assert.IsFalse(tracker.TryRecordProgress(1, 2, "thread", "turn", "item", "Stale snapshot", out _));
        Assert.IsFalse(tracker.TryRestoreActiveMcpToolCall(1, 2, "thread", "turn", "item", out _));
    }

    [TestMethod]
    public void CompletedTurnTombstonesAreBoundedPerConnectionAndResettable()
    {
        var tracker = new McpToolCallProgressTracker();
        tracker.OnTurnCompleted(1, 2, "thread", "turn-a");
        tracker.OnTurnCompleted(3, 4, "thread", "turn-other-connection");
        for (int index = 0; index < McpToolCallProgressTracker.MaximumCompletedTurnsPerConnection; index++)
        {
            tracker.OnTurnCompleted(1, 2, "thread", $"turn-{index}");
        }

        tracker.OnTurnStarted(1, 2, "thread", "turn-a");
        Assert.IsTrue(tracker.TryRecordProgress(1, 2, "thread", "turn-a", "item", "eligible after bounded eviction", out _));
        Assert.IsFalse(tracker.TryRecordProgress(3, 4, "thread", "turn-other-connection", "item", "still tombstoned", out _));
        tracker.ResetConnection(3);
        tracker.OnTurnStarted(3, 4, "thread", "turn-other-connection");
        Assert.IsTrue(tracker.TryRecordProgress(3, 4, "thread", "turn-other-connection", "item", "new connection", out _));
    }

    [TestMethod]
    public void CompletionWithoutTurnIdTombstonesEveryClearedTurn()
    {
        foreach (string? completionTurnId in new string?[] { null, string.Empty })
        {
            var tracker = new McpToolCallProgressTracker();
            tracker.OnTurnStarted(1, 2, "thread", "turn-a");
            tracker.OnTurnStarted(1, 2, "thread", "turn-b");

            tracker.OnTurnCompleted(1, 2, "thread", completionTurnId);
            tracker.OnTurnStarted(1, 2, "thread", "turn-a");
            tracker.OnTurnStarted(1, 2, "thread", "turn-b");

            Assert.IsFalse(tracker.TryRecordProgress(1, 2, "thread", "turn-a", "item", "stale", out _));
            Assert.IsFalse(tracker.TryRecordProgress(1, 2, "thread", "turn-b", "item", "stale", out _));
        }

        var invalidIdTracker = new McpToolCallProgressTracker();
        invalidIdTracker.OnTurnStarted(1, 2, "thread", "turn");
        invalidIdTracker.OnTurnCompleted(1, 2, "thread", new string('x', 257));
        invalidIdTracker.OnTurnStarted(1, 2, "thread", "turn");
        Assert.IsTrue(invalidIdTracker.TryRecordProgress(1, 2, "thread", "turn", "item", "valid turn remains active", out _));
    }
}
