using System.IO;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public async Task HistoryPageAppearsWhileReadyUsageRequestIsPending()
    {
        using var directory = new TemporaryHistoryDirectory();
        const string ownerId = "history-prefetch-owner";
        const string threadId = "ready-history-thread";
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var workspace = new WorkspaceIdentity(Path.Combine(directory.Root, "sample.slnx"), directory.Root);
        var usageStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUsage = new TaskCompletionSource<RateLimitsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready, Target = target }),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = ownerId },
            ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
            {
                Threads = [new ThreadSummary { Id = threadId, Preview = "Ready history page" }],
            }),
            RateLimitHandler = _ =>
            {
                usageStarted.TrySetResult(true);
                return releaseUsage.Task.WaitAsync(TimeSpan.FromSeconds(10));
            },
        };
        using var viewModel = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        viewModel.OriginStore.Remember(ownerId, target, threadId, workspace.Path);

        Task workspaceLoad = viewModel.ObserveWorkspaceAsync(workspace);
        try
        {
            await usageStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitForAsync(() => viewModel.ThreadRows.Any(row => row.Id == threadId));

            Assert.IsFalse(workspaceLoad.IsCompleted, "Workspace Ready should still be waiting on the blocked usage request.");
            Assert.AreEqual(1, bridge.RateLimitCallCount);
            Assert.AreEqual(threadId, viewModel.ThreadRows.Single().Id,
                "The independently completed history page should be visible before usage returns.");
        }
        finally
        {
            releaseUsage.TrySetResult(new RateLimitsResult());
            await workspaceLoad;
        }
    }

    [TestMethod]
    public async Task HistoryResetSharesFreshFirstPageWhileSolutionScanIsPending()
    {
        using var directory = new TemporaryHistoryDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var scanStarted = HistoryCacheCompletionSource<ListThreadsRequest>();
        var releaseScan = HistoryCacheCompletionSource<ThreadPage>();
        int calls = 0;
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready, Target = target }),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "scan-owner" },
            ListThreadsRequestHandler = (request, token) => Interlocked.Increment(ref calls) switch
            {
                1 => Task.FromResult(HistoryCachePage("expired")),
                2 => Task.FromResult(HistoryCachePage("fresh-first", nextCursor: "second")),
                3 => WaitForHistoryCachePageAsync(request, scanStarted, releaseScan.Task).WaitAsync(TimeSpan.FromSeconds(10), token),
                _ => Task.FromResult(HistoryCachePage("refreshed-all")),
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()), timeProvider: clock)
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(Path.Combine(directory.Root, "sample.slnx"), directory.Root));
        await RunCommandAsync(vm.ToggleHistoryCommand);
        clock.Advance(TimeSpan.FromSeconds(31));

        Task reset = RunCommandAsync(vm.ResetHistoryViewCommand);
        try
        {
            var scan = await scanStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual("second", scan.Cursor);
            await RunCommandAsync(vm.CloseHistoryCommand);
            await RunCommandAsync(vm.ToggleHistoryCommand);
            Assert.AreEqual(ChatViewModel.CurrentSolutionScopeId, vm.SelectedThreadListScopeId);
            Assert.AreEqual(0, vm.ThreadRows.Count, "Unknown origins must stay hidden until All is selected.");

            vm.SelectedThreadListScopeId = ChatViewModel.AllConversationsScopeId;
            Assert.AreEqual("fresh-first", string.Join(",", HistoryCacheThreadIds(vm)),
                "All must reuse the new first page before the solution scan finishes.");
            Assert.AreEqual(3, bridge.ListThreadsCallCount);
        }
        finally
        {
            releaseScan.TrySetResult(HistoryCachePage("late-second"));
            await reset;
        }

        await WaitForHistoryCacheThreadIdsAsync(vm, ["refreshed-all"]);
        Assert.AreEqual(4, bridge.ListThreadsCallCount);
        Assert.IsNull(bridge.ThreadListRequests.Last().Cursor);
    }

    [TestMethod]
    public async Task OversizedSolutionPageIsNotReusedWhenSwitchingToAllConversations()
    {
        using var directory = new TemporaryHistoryDirectory();
        const string ownerId = "history-oversized-owner";
        const string legacyThreadId = "unrelated-legacy-thread";
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var workspace = new WorkspaceIdentity(Path.Combine(directory.Root, "sample.slnx"), directory.Root);
        var oversizedRows = new List<ThreadSummary>(26);
        for (int index = 0; index < 25; index++)
        {
            string id = $"solution-thread-{index}";
            oversizedRows.Add(new ThreadSummary { Id = id, Preview = id });
        }
        oversizedRows.Add(new ThreadSummary { Id = legacyThreadId, Preview = "Unrelated legacy conversation" });
        var oversizedPage = new ThreadPage { Threads = oversizedRows };

        var liveRefresh = new TaskCompletionSource<ThreadPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        int firstPageCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready, Target = target }),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = ownerId },
            ListThreadsRequestHandler = (_, cancellationToken) =>
                Interlocked.Increment(ref firstPageCalls) == 1
                    ? Task.FromResult(oversizedPage)
                    : liveRefresh.Task.WaitAsync(cancellationToken),
        };
        using var viewModel = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        for (int index = 0; index < 25; index++)
        {
            string id = $"solution-thread-{index}";
            viewModel.OriginStore.Remember(ownerId, target, id, workspace.Path);
        }

        await viewModel.ObserveWorkspaceAsync(workspace);
        Assert.AreEqual(25, viewModel.ThreadRows.Count);
        Assert.IsFalse(viewModel.ThreadRows.Any(row => row.Id == legacyThreadId));
        int startupListCalls = bridge.ListThreadsCallCount;

        ThreadListScopeOption allScope = viewModel.ThreadListScopes.Single(
            option => option.Id == ChatViewModel.AllConversationsScopeId);
        var liveRowAdded = HistoryCacheCompletionSource<bool>();
        viewModel.SelectedThreadListScopeId = allScope.Id;
        try
        {
            await WaitForAsync(() => bridge.ListThreadsCallCount == startupListCalls + 1);

            Assert.AreEqual(ChatViewModel.AllConversationsScopeId, viewModel.SelectedThreadListScopeId,
                "The test must actually switch to the All scope before inspecting the pending refresh.");
            Assert.IsFalse(liveRefresh.Task.IsCompleted, "The live All-scope request must still be pending.");
            Assert.IsFalse(viewModel.ThreadRows.Any(row => row.Id == legacyThreadId),
                "The oversized startup response must not have supplied a cached All-scope row.");
        }
        finally
        {
            viewModel.ThreadRows.CollectionChanged += (_, change) =>
            {
                if (change.NewItems is [ThreadHistoryRowViewModel { Id: legacyThreadId }])
                {
                    liveRowAdded.TrySetResult(true);
                }
            };
            liveRefresh.TrySetResult(new ThreadPage
            {
                Threads = [new ThreadSummary { Id = legacyThreadId, Preview = "Returned by the live All-scope refresh" }],
            });
        }

        await liveRowAdded.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [TestMethod]
    public async Task ReopeningExpiredHistoryAfterLoadMoreDoesNotRefreshOrDiscardLoadedRows()
    {
        using var directory = new TemporaryHistoryDirectory();
        const string ownerId = "history-expiry-owner";
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var workspace = new WorkspaceIdentity(Path.Combine(directory.Root, "sample.slnx"), directory.Root);
        ThreadSummary[] recentRows = Enumerable.Range(0, 25)
            .Select(index => new ThreadSummary { Id = $"recent-thread-{index}", Preview = $"recent-thread-{index}" })
            .ToArray();
        var firstPage = new ThreadPage { Threads = recentRows, NextCursor = "older" };
        var olderPage = new ThreadPage
        {
            Threads = [new ThreadSummary { Id = "older-thread", Preview = "Loaded from the next page" }],
        };
        int firstPageCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready, Target = target }),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = ownerId },
            ListThreadsRequestHandler = (request, _) =>
            {
                if (request.Cursor == "older")
                {
                    return Task.FromResult(olderPage);
                }

                return Interlocked.Increment(ref firstPageCalls) == 1
                    ? Task.FromResult(firstPage)
                    : Task.FromResult(new ThreadPage());
            },
        };
        using var viewModel = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()),
            timeProvider: timeProvider)
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        for (int index = 0; index < 25; index++)
        {
            string id = $"recent-thread-{index}";
            viewModel.OriginStore.Remember(ownerId, target, id, workspace.Path);
        }
        viewModel.OriginStore.Remember(ownerId, target, "older-thread", workspace.Path);

        await viewModel.ObserveWorkspaceAsync(workspace);
        Assert.AreEqual(25, viewModel.ThreadRows.Count);
        await RunCommandAsync(viewModel.LoadMoreCommand);
        Assert.AreEqual(26, viewModel.ThreadRows.Count);
        Assert.IsTrue(viewModel.ThreadRows.Any(row => row.Id == "older-thread"));

        await RunCommandAsync(viewModel.ToggleHistoryCommand);
        await RunCommandAsync(viewModel.ToggleHistoryCommand);
        timeProvider.Advance(TimeSpan.FromSeconds(31));
        await RunCommandAsync(viewModel.ToggleHistoryCommand);
        await Task.Delay(50);

        Assert.IsTrue(viewModel.IsHistoryOpen);
        Assert.AreEqual(2, bridge.ListThreadsCallCount,
            "Reopening after Load more must not issue another list refresh, even after the cached first page expires.");
        Assert.AreEqual(26, viewModel.ThreadRows.Count,
            "Reopening History must retain the loaded first and next pages.");
        Assert.IsTrue(viewModel.ThreadRows.Any(row => row.Id == "older-thread"));
    }
}