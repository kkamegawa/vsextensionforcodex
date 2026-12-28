using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task HistorySummaryCachePresentsBothScopesWhileRefreshIsPending()
    {
        using var directory = new TemporaryHistoryDirectory();
        string solution = Path.Combine(directory.Root, "sample.slnx");
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var ready = new WorkerStatus { State = WorkerConnectionState.Ready, Target = target };
        var pendingRefreshStarted = HistoryCacheCompletionSource<ListThreadsRequest>();
        var releasePendingRefresh = HistoryCacheCompletionSource<ThreadPage>();
        var finalSolutionPageReturned = HistoryCacheCompletionSource<bool>();
        int requestCount = 0;

        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ready),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "history-cache-owner" },
            ListThreadsRequestHandler = async (request, cancellationToken) =>
            {
                int requestNumber = Interlocked.Increment(ref requestCount);
                return requestNumber switch
                {
                    1 => HistoryCachePage("legacy-first-page", nextCursor: "solution-page"),
                    2 => HistoryCachePage("solution-second-page"),
                    3 => await WaitForHistoryCachePageAsync(request, pendingRefreshStarted, releasePendingRefresh.Task)
                        .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken),
                    _ => await ReturnFinalSolutionPageAsync(finalSolutionPageReturned),
                };
            },
        };

        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        vm.OriginStore.Remember("history-cache-owner", target, "solution-second-page", solution);
        vm.OriginStore.Remember("history-cache-owner", target, "solution-final-page", solution);

        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(solution, directory.Root));
        Assert.AreEqual(2, bridge.ListThreadsCallCount, "Ready should prefetch the legacy first page and the current-solution page.");
        Assert.IsNull(bridge.ThreadListRequests.ElementAt(0).Cursor);
        Assert.AreEqual("solution-page", bridge.ThreadListRequests.ElementAt(1).Cursor);
        Assert.AreEqual("solution-second-page", string.Join(",", HistoryCacheThreadIds(vm)));

        long warmOpenStart = Stopwatch.GetTimestamp();
        await RunCommandAsync(vm.ToggleHistoryCommand);
        TestContext.WriteLine($"Warm history open after Ready prefetch: {Stopwatch.GetElapsedTime(warmOpenStart).TotalMilliseconds:F1} ms");

        long allScopeStart = Stopwatch.GetTimestamp();
        await SelectHistoryScopeAndWaitAsync(vm,
            ChatViewModel.AllConversationsScopeId,
            ["legacy-first-page"]);
        await pendingRefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        TestContext.WriteLine($"Warm All scope presentation: {Stopwatch.GetElapsedTime(allScopeStart).TotalMilliseconds:F1} ms");

        long solutionScopeStart = Stopwatch.GetTimestamp();
        await SelectHistoryScopeAndWaitAsync(vm,
            ChatViewModel.CurrentSolutionScopeId,
            ["solution-second-page"]);
        TestContext.WriteLine($"Warm current-solution scope presentation during a pending refresh: {Stopwatch.GetElapsedTime(solutionScopeStart).TotalMilliseconds:F1} ms");
        Assert.AreEqual(3, bridge.ListThreadsCallCount, "Switching scope while a request is pending must not start another request immediately.");

        Task finalRowsReady = WaitForHistoryCacheThreadIdsAsync(vm, ["solution-final-page"]);
        releasePendingRefresh.SetResult(HistoryCachePage("stale-all-page"));
        await finalRowsReady;
        await finalSolutionPageReturned.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual("solution-final-page", string.Join(",", HistoryCacheThreadIds(vm)));
        Assert.IsFalse(vm.Threads.Any(thread => thread.Id == "stale-all-page"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task HistorySummaryCacheKeepsUnreadPushForUnselectedAllRowAcrossScopeSwitch(bool notifyBeforePruning)
    {
        using var directory = new TemporaryHistoryDirectory();
        const string ownerId = "history-read-cache-owner";
        const string allOnlyThreadId = "legacy-first-page";
        string solution = Path.Combine(directory.Root, "sample.slnx");
        var target = new ConnectionTargetSnapshot
        {
            Kind = ConnectionTargetKind.Local,
            Generation = 1,
            OwnerGeneration = 1,
            StatePartitionFingerprint = "history-read-cache-owner",
            ExperimentalApi = true,
        };
        var ready = new WorkerStatus { State = WorkerConnectionState.Ready, Target = target };
        var pendingRefreshStarted = HistoryCacheCompletionSource<bool>();
        var releasePendingRefresh = HistoryCacheCompletionSource<ThreadPage>();
        var pendingRefreshCompleted = HistoryCacheCompletionSource<bool>();
        var finalRefreshStarted = HistoryCacheCompletionSource<bool>();
        int requestCount = 0;

        ThreadPage ReadStatePage(string id, ThreadReadStateKind kind, string revision, string? cursor = null)
            => new()
            {
                Threads = [new ThreadSummary { Id = id }],
                NextCursor = cursor,
                ReadStatesAvailable = true,
                ReadStates = new Dictionary<string, ThreadReadStateSnapshot>(StringComparer.Ordinal)
                {
                    [id] = new() { Kind = kind, Revision = revision, TurnId = kind == ThreadReadStateKind.UnreadTurn ? "turn-2" : null },
                },
            };

        Task<ThreadPage> ReturnLatestAllPageAsync()
        {
            finalRefreshStarted.TrySetResult(true);
            return Task.FromResult(ReadStatePage(allOnlyThreadId, ThreadReadStateKind.UnreadTurn, "revision-2"));
        }

        var bridge = new FakeWorkerBridge
        {
            ExperimentalApi = true,
            ConnectHandler = () => Task.FromResult(ready),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = ownerId },
            ListThreadsRequestHandler = (request, cancellationToken) =>
            {
                int requestNumber = Interlocked.Increment(ref requestCount);
                return requestNumber switch
                {
                    1 => Task.FromResult(ReadStatePage(allOnlyThreadId, ThreadReadStateKind.Read, "revision-1", "solution-page")),
                    2 => Task.FromResult(ReadStatePage("solution-page", ThreadReadStateKind.Read, "solution-revision")),
                    3 => WaitForStaleHistoryCachePageAsync(
                            pendingRefreshStarted, releasePendingRefresh.Task, pendingRefreshCompleted)
                        .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken),
                    _ => ReturnLatestAllPageAsync(),
                };
            },
        };

        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        vm.OriginStore.Remember(ownerId, target, "solution-page", solution);

        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(solution, directory.Root));
        Assert.IsTrue(vm.IsThreadReadStateAvailable, "The test requires the negotiated experimental API on the account-scoped connection.");
        await SelectHistoryScopeAndWaitAsync(vm, ChatViewModel.AllConversationsScopeId, [allOnlyThreadId]);
        ThreadHistoryRowViewModel cachedRow = vm.ThreadRows.Single(row => row.Id == allOnlyThreadId);
        Assert.AreEqual(ThreadReadStateKind.Read, cachedRow.ReadState.Kind);

        await pendingRefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var notification = new ThreadReadStateChangedEvent
        {
            ThreadId = allOnlyThreadId,
            State = new ThreadReadStateSnapshot
            {
                Kind = ThreadReadStateKind.UnreadTurn,
                Revision = "revision-2",
                TurnId = "turn-2",
            },
        };
        if (notifyBeforePruning)
        {
            await bridge.PublishThreadReadStateChangedAsync(notification, ready);
            Assert.IsTrue(cachedRow.IsUnread);
        }

        await SelectHistoryScopeAndWaitAsync(vm, ChatViewModel.CurrentSolutionScopeId, ["solution-page"]);
        Assert.IsFalse(vm.ThreadRows.Any(row => row.Id == allOnlyThreadId));
        if (!notifyBeforePruning)
        {
            await bridge.PublishThreadReadStateChangedAsync(notification, ready);
        }

        await SelectHistoryScopeAndWaitAsync(vm, ChatViewModel.AllConversationsScopeId, [allOnlyThreadId]);
        ThreadHistoryRowViewModel restoredRow = vm.ThreadRows.Single(row => row.Id == allOnlyThreadId);
        Assert.IsTrue(restoredRow.IsUnread,
            "The event state must be restored from the bounded, account-scoped cache before the pending refresh finishes.");
        Assert.AreEqual("revision-2", restoredRow.ReadState.Revision);
        Assert.AreEqual(3, bridge.ListThreadsCallCount,
            "Switching scopes while the older refresh is pending must not require another request to show unread state.");

        releasePendingRefresh.SetResult(ReadStatePage(allOnlyThreadId, ThreadReadStateKind.Read, "revision-1"));
        await pendingRefreshCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await finalRefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForHistoryCacheThreadsAsync(
            vm,
            static () => { },
            () => vm.ThreadRows.SingleOrDefault(row => row.Id == allOnlyThreadId)?.ReadState.Revision == "revision-2");
        Assert.IsTrue(vm.ThreadRows.Single(row => row.Id == allOnlyThreadId).IsUnread);
    }

    [TestMethod]
    public async Task HistorySummaryCacheKeepsFreshAllPageAcrossResetWhileRefreshIsPending()
    {
        using var directory = new TemporaryHistoryDirectory();
        string solution = Path.Combine(directory.Root, "sample.slnx");
        string otherSolution = Path.Combine(directory.Root, "another.slnx");
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var ready = new WorkerStatus { State = WorkerConnectionState.Ready, Target = target };
        var staleRefreshStarted = HistoryCacheCompletionSource<bool>();
        var releaseStaleRefresh = HistoryCacheCompletionSource<ThreadPage>();
        var staleRefreshCompleted = HistoryCacheCompletionSource<bool>();
        var liveAllRefreshStarted = HistoryCacheCompletionSource<bool>();
        int requestCount = 0;

        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ready),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "history-reset-cache-owner" },
            ListThreadsRequestHandler = async (_, cancellationToken) =>
            {
                int requestNumber = Interlocked.Increment(ref requestCount);
                return requestNumber switch
                {
                    1 => HistoryCachePage("verified-all-page", nextCursor: "solution-page"),
                    2 => HistoryCachePage("unrelated-solution-page"),
                    3 => await WaitForStaleHistoryCachePageAsync(
                        staleRefreshStarted, releaseStaleRefresh.Task, staleRefreshCompleted)
                        .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken),
                    _ => await ReturnLiveAllRefreshPageAsync(liveAllRefreshStarted),
                };
            },
        };

        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        vm.OriginStore.Remember("history-reset-cache-owner", target, "verified-all-page", otherSolution);
        vm.OriginStore.Remember("history-reset-cache-owner", target, "unrelated-solution-page", otherSolution);

        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(solution, directory.Root));
        Assert.AreEqual(2, bridge.ListThreadsCallCount, "Ready should prefetch All and current-solution pages.");
        Assert.AreEqual(0, vm.Threads.Count,
            "The current-solution page contains only an unrelated row and must display as empty.");
        await RunCommandAsync(vm.ToggleHistoryCommand);

        long firstAllStart = Stopwatch.GetTimestamp();
        await SelectHistoryScopeAndWaitAsync(vm, ChatViewModel.AllConversationsScopeId, ["verified-all-page"]);
        await staleRefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        TestContext.WriteLine($"Warm All page before reset: {Stopwatch.GetElapsedTime(firstAllStart).TotalMilliseconds:F1} ms");

        await RunCommandAsync(vm.ResetHistoryViewCommand);
        Assert.AreEqual(ChatViewModel.CurrentSolutionScopeId, vm.SelectedThreadListScopeId);
        Assert.AreEqual(0, vm.Threads.Count, "Reset must restore the empty current-solution view.");
        await RunCommandAsync(vm.CloseHistoryCommand);
        await RunCommandAsync(vm.ToggleHistoryCommand);
        Assert.AreEqual(ChatViewModel.CurrentSolutionScopeId, vm.SelectedThreadListScopeId);
        Assert.AreEqual(0, vm.Threads.Count,
            "Reopening must not leak the cached All page into current-solution history.");

        long reopenedAllStart = Stopwatch.GetTimestamp();
        await SelectHistoryScopeAndWaitAsync(vm, ChatViewModel.AllConversationsScopeId, ["verified-all-page"]);
        TestContext.WriteLine($"Cached All page after reset while refresh is pending: {Stopwatch.GetElapsedTime(reopenedAllStart).TotalMilliseconds:F1} ms");
        Assert.AreEqual(3, bridge.ListThreadsCallCount,
            "Selecting All again should use the still-fresh page while the original refresh remains pending.");
        Assert.IsFalse(staleRefreshCompleted.Task.IsCompleted);
        Assert.IsFalse(vm.Threads.Any(thread => thread.Id == "unrelated-solution-page"));

        bool staleRowsWerePresented = false;
        NotifyCollectionChangedEventHandler collectionChanged = (_, _) =>
        {
            if (vm.Threads.Any(thread => thread.Id == "stale-all-refresh-page"))
            {
                staleRowsWerePresented = true;
            }
        };
        vm.Threads.CollectionChanged += collectionChanged;
        try
        {
            Task liveAllRowsReady = WaitForHistoryCacheThreadIdsAsync(vm, ["live-all-refresh-page"]);
            releaseStaleRefresh.SetResult(HistoryCachePage("stale-all-refresh-page"));
            await staleRefreshCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await liveAllRefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await liveAllRowsReady;
        }
        finally
        {
            vm.Threads.CollectionChanged -= collectionChanged;
        }

        Assert.IsFalse(staleRowsWerePresented,
            "The obsolete pre-reset refresh must be discarded before the queued live All refresh is applied.");
        Assert.AreEqual("live-all-refresh-page", string.Join(",", HistoryCacheThreadIds(vm)));
        Assert.AreEqual(4, bridge.ListThreadsCallCount);
    }

    [TestMethod]
    public async Task HistorySummaryCachePrefetchCoalescesRepeatedOpenAndCloseWhileReadyRequestIsPending()
    {
        using var directory = new TemporaryHistoryDirectory();
        string solution = Path.Combine(directory.Root, "sample.slnx");
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var ready = new WorkerStatus { State = WorkerConnectionState.Ready, Target = target };
        var prefetchStarted = HistoryCacheCompletionSource<bool>();
        var releasePrefetch = HistoryCacheCompletionSource<ThreadPage>();
        int requestCount = 0;
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ready),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "history-cache-owner" },
            ListThreadsRequestHandler = async (_, cancellationToken) =>
            {
                Interlocked.Increment(ref requestCount);
                prefetchStarted.TrySetResult(true);
                return await releasePrefetch.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            },
        };

        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        vm.OriginStore.Remember("history-cache-owner", target, "prefetched-thread", solution);

        Task openingWorkspace = vm.ObserveWorkspaceAsync(new WorkspaceIdentity(solution, directory.Root));
        await prefetchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsFalse(vm.IsHistoryOpen, "The first page should be prefetched before the history surface is opened.");

        long toggleStart = Stopwatch.GetTimestamp();
        for (int index = 0; index < 8; index++)
        {
            await RunCommandAsync(vm.ToggleHistoryCommand);
            await RunCommandAsync(vm.CloseHistoryCommand);
        }
        TestContext.WriteLine($"Eight warm-history open/close cycles during prefetch: {Stopwatch.GetElapsedTime(toggleStart).TotalMilliseconds:F1} ms");
        Assert.AreEqual(1, bridge.ListThreadsCallCount, "Opening and closing history must join the in-flight prefetch rather than start duplicate list requests.");

        releasePrefetch.SetResult(HistoryCachePage("prefetched-thread"));
        await openingWorkspace;
        Assert.AreEqual(1, bridge.ListThreadsCallCount);
        Assert.AreEqual("prefetched-thread", string.Join(",", HistoryCacheThreadIds(vm)));
    }

    [TestMethod]
    public async Task HistoryRefreshesLiveAfterLosingVerifiedIdentity()
    {
        using var directory = new TemporaryHistoryDirectory();
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var ready = new WorkerStatus { State = WorkerConnectionState.Ready, Target = target };
        string threadId = "verified";
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ready),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "known" },
            ListThreadsRequestHandler = (_, _) => Task.FromResult(HistoryCachePage(threadId)),
        };

        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(Path.Combine(directory.Root, "sample.slnx"), directory.Root));
        await SelectHistoryScopeAndWaitAsync(vm, ChatViewModel.AllConversationsScopeId, ["verified"]);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.Checking }, ready);
        Assert.AreEqual(0, vm.Threads.Count);

        threadId = "session-only";
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn }, ready);
        Assert.AreEqual("session-only", vm.Threads.Single().Id);
    }

    [TestMethod]
    public async Task HistorySummaryCacheRejectsResponseFromPreviousAccount()
    {
        using var directory = new TemporaryHistoryDirectory();
        string solution = Path.Combine(directory.Root, "sample.slnx");
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var ready = new WorkerStatus { State = WorkerConnectionState.Ready, Target = target };
        var staleRequestStarted = HistoryCacheCompletionSource<bool>();
        var releaseStaleRequest = HistoryCacheCompletionSource<ThreadPage>();
        var staleRequestCompleted = HistoryCacheCompletionSource<bool>();
        var replacementRequestStarted = HistoryCacheCompletionSource<bool>();
        int requestCount = 0;
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ready),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-before" },
            ListThreadsRequestHandler = async (_, cancellationToken) =>
            {
                int requestNumber = Interlocked.Increment(ref requestCount);
                return requestNumber switch
                {
                    1 => HistoryCachePage("before-account-thread"),
                    2 => await WaitForStaleHistoryCachePageAsync(staleRequestStarted, releaseStaleRequest.Task, staleRequestCompleted)
                        .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken),
                    _ => await ReturnReplacementAccountPageAsync(replacementRequestStarted),
                };
            },
        };

        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        vm.OriginStore.Remember("account-before", target, "before-account-thread", solution);
        vm.OriginStore.Remember("account-after", target, "after-account-thread", solution);

        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(solution, directory.Root));
        Assert.AreEqual("before-account-thread", vm.Threads.Single().Id);
        Task allRowsReady = SelectHistoryScopeAndWaitAsync(vm,
            ChatViewModel.AllConversationsScopeId,
            ["before-account-thread"]);
        await staleRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await allRowsReady;

        await bridge.PublishAccountAsync(new AccountStatus
        {
            State = AccountState.SignedIn,
            RecoveryOwnerIdentity = "account-after",
        }, ready);
        await replacementRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForHistoryCacheThreadIdsAsync(vm, ["after-account-thread"]);

        releaseStaleRequest.SetResult(HistoryCachePage("late-before-account-thread"));
        await staleRequestCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual("after-account-thread", vm.Threads.Single().Id);
        Assert.IsFalse(vm.Threads.Any(thread => thread.Id == "late-before-account-thread"));
    }

    [TestMethod]
    public async Task HistorySummaryCacheRejectsResponseFromPreviousSolutionInSameFolder()
    {
        using var directory = new TemporaryHistoryDirectory();
        string firstSolution = Path.Combine(directory.Root, "first.slnx");
        string secondSolution = Path.Combine(directory.Root, "second.slnx");
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var firstReady = new WorkerStatus { State = WorkerConnectionState.Ready, Target = target };
        var secondReady = new WorkerStatus { State = WorkerConnectionState.Ready, Target = target };
        var staleRequestStarted = HistoryCacheCompletionSource<bool>();
        var releaseStaleRequest = HistoryCacheCompletionSource<ThreadPage>();
        var staleRequestCompleted = HistoryCacheCompletionSource<bool>();
        var secondSolutionPageStarted = HistoryCacheCompletionSource<bool>();
        int firstBridgeCallCount = 0;
        var firstBridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(firstReady),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "same-account" },
            ListThreadsRequestHandler = async (_, cancellationToken) =>
            {
                int requestNumber = Interlocked.Increment(ref firstBridgeCallCount);
                return requestNumber == 1
                    ? HistoryCachePage("first-solution-thread")
                    : await WaitForStaleHistoryCachePageAsync(staleRequestStarted, releaseStaleRequest.Task, staleRequestCompleted)
                        .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            },
        };
        var secondBridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(secondReady),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "same-account" },
            ListThreadsRequestHandler = (_, _) =>
            {
                secondSolutionPageStarted.TrySetResult(true);
                return Task.FromResult(HistoryCachePage("second-solution-thread"));
            },
        };

        using var vm = new ChatViewModel(firstBridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()),
            bridgeFactory: () => secondBridge)
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        vm.OriginStore.Remember("same-account", target, "first-solution-thread", firstSolution);
        vm.OriginStore.Remember("same-account", target, "second-solution-thread", secondSolution);

        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(firstSolution, directory.Root));
        Assert.AreEqual("first-solution-thread", vm.Threads.Single().Id);
        Task allRowsReady = SelectHistoryScopeAndWaitAsync(vm,
            ChatViewModel.AllConversationsScopeId,
            ["first-solution-thread"]);
        await staleRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await allRowsReady;

        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(secondSolution, directory.Root));
        await secondSolutionPageStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual("second-solution-thread", string.Join(",", HistoryCacheThreadIds(vm)));

        releaseStaleRequest.SetResult(HistoryCachePage("late-first-solution-thread"));
        await staleRequestCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual("second-solution-thread", string.Join(",", HistoryCacheThreadIds(vm)));
        Assert.IsFalse(vm.Threads.Any(thread => thread.Id == "late-first-solution-thread"));
    }

    [TestMethod]
    public async Task HistorySummaryCacheDoesNotPresentDefaultPagesWithArchiveOrSectionFilters()
    {
        using var directory = new TemporaryHistoryDirectory();
        string solution = Path.Combine(directory.Root, "sample.slnx");
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var ready = new WorkerStatus { State = WorkerConnectionState.Ready, Target = target };
        var filteredScopeRefreshStarted = HistoryCacheCompletionSource<ListThreadsRequest>();
        var releaseFilteredScopeRefresh = HistoryCacheCompletionSource<ThreadPage>();
        int requestCount = 0;
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ready),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "history-cache-owner" },
            ListThreadsRequestHandler = async (request, cancellationToken) =>
            {
                int requestNumber = Interlocked.Increment(ref requestCount);
                if (requestNumber == 1)
                {
                    return HistoryCachePage("default-all-page", nextCursor: "solution-page");
                }
                if (requestNumber == 2)
                {
                    return HistoryCachePage("default-solution-page");
                }
                if (requestNumber >= 5)
                {
                    filteredScopeRefreshStarted.TrySetResult(request);
                    return await releaseFilteredScopeRefresh.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                }

                return request.Archived && request.SectionId == "selected-section"
                    ? HistoryCachePage("archived-selected-section", archived: true, sectionId: "selected-section")
                    : HistoryCachePage("archived-other-section", archived: true, sectionId: "other-section");
            },
        };

        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        vm.OriginStore.Remember("history-cache-owner", target, "default-solution-page", solution);
        vm.OriginStore.Remember("history-cache-owner", target, "archived-selected-section", solution);
        vm.OriginStore.Remember("history-cache-owner", target, "archived-other-section", solution);

        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(solution, directory.Root));
        Assert.AreEqual("default-solution-page", string.Join(",", HistoryCacheThreadIds(vm)));

        await ChangeHistoryFilterAndWaitAsync(vm,
            () => vm.ShowArchivedThreads = true,
            ["archived-other-section"]);
        await ChangeHistoryFilterAndWaitAsync(vm,
            () => vm.SelectedThreadSectionId = "selected-section",
            ["archived-selected-section"]);

        long scopeStart = Stopwatch.GetTimestamp();
        vm.SelectedThreadListScopeId = ChatViewModel.AllConversationsScopeId;
        ListThreadsRequest filteredRequest = await filteredScopeRefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        TestContext.WriteLine($"Archive/section-filtered scope presentation while refresh is pending: {Stopwatch.GetElapsedTime(scopeStart).TotalMilliseconds:F1} ms");
        Assert.IsTrue(filteredRequest.Archived);
        Assert.AreEqual("selected-section", filteredRequest.SectionId);
        Assert.IsFalse(vm.Threads.Any(thread => thread.Id is "default-all-page" or "default-solution-page"),
            "A scope change with filters active must not project an unfiltered cached page.");

        Task filteredRowsReady = WaitForHistoryCacheThreadIdsAsync(vm, ["filtered-all-scope"]);
        releaseFilteredScopeRefresh.SetResult(HistoryCachePage("filtered-all-scope", archived: true, sectionId: "selected-section"));
        await filteredRowsReady;
    }

    private static TaskCompletionSource<T> HistoryCacheCompletionSource<T>()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ThreadPage HistoryCachePage(string id, string? nextCursor = null, bool archived = false, string? sectionId = null)
        => new()
        {
            Threads = [new ThreadSummary { Id = id, Archived = archived, SectionId = sectionId }],
            NextCursor = nextCursor,
        };

    private static async Task<ThreadPage> WaitForHistoryCachePageAsync(
        ListThreadsRequest request,
        TaskCompletionSource<ListThreadsRequest> started,
        Task<ThreadPage> response)
    {
        started.TrySetResult(request);
        return await response.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task<ThreadPage> WaitForStaleHistoryCachePageAsync(
        TaskCompletionSource<bool> started,
        Task<ThreadPage> response,
        TaskCompletionSource<bool> completed)
    {
        started.TrySetResult(true);
        ThreadPage page = await response.WaitAsync(TimeSpan.FromSeconds(10));
        completed.TrySetResult(true);
        return page;
    }

    private static Task<ThreadPage> ReturnReplacementAccountPageAsync(TaskCompletionSource<bool> started)
    {
        started.TrySetResult(true);
        return Task.FromResult(HistoryCachePage("after-account-thread"));
    }

    private static Task<ThreadPage> ReturnLiveAllRefreshPageAsync(TaskCompletionSource<bool> started)
    {
        started.TrySetResult(true);
        return Task.FromResult(HistoryCachePage("live-all-refresh-page"));
    }

    private static Task<ThreadPage> ReturnFinalSolutionPageAsync(TaskCompletionSource<bool> returned)
    {
        returned.TrySetResult(true);
        return Task.FromResult(HistoryCachePage("solution-final-page"));
    }

    private static string[] HistoryCacheThreadIds(ChatViewModel vm)
        => vm.Threads.Select(thread => thread.Id).ToArray();

    private static async Task SelectHistoryScopeAndWaitAsync(
        ChatViewModel vm,
        string scopeId,
        string[] expectedThreadIds)
        => await WaitForHistoryCacheThreadsAsync(
            vm,
            () => vm.SelectedThreadListScopeId = scopeId,
            () => HistoryCacheThreadIds(vm).SequenceEqual(expectedThreadIds, StringComparer.Ordinal));

    private static async Task ChangeHistoryFilterAndWaitAsync(
        ChatViewModel vm,
        Action change,
        string[] expectedThreadIds)
        => await WaitForHistoryCacheThreadsAsync(
            vm,
            change,
            () => HistoryCacheThreadIds(vm).SequenceEqual(expectedThreadIds, StringComparer.Ordinal));

    private static async Task WaitForHistoryCacheThreadIdsAsync(ChatViewModel vm, string[] expectedThreadIds)
        => await WaitForHistoryCacheThreadsAsync(
            vm,
            static () => { },
            () => HistoryCacheThreadIds(vm).SequenceEqual(expectedThreadIds, StringComparer.Ordinal));

    private static async Task WaitForHistoryCacheThreadsAsync(ChatViewModel vm, Action action, Func<bool> completed)
    {
        using var changed = new SemaphoreSlim(0);
        NotifyCollectionChangedEventHandler handler = (_, _) => changed.Release();
        vm.Threads.CollectionChanged += handler;
        try
        {
            action();
            while (!completed())
            {
                Assert.IsTrue(await changed.WaitAsync(TimeSpan.FromSeconds(10)),
                    "The expected history rows were not presented before the test timeout.");
            }
        }
        finally
        {
            vm.Threads.CollectionChanged -= handler;
        }
    }
}
