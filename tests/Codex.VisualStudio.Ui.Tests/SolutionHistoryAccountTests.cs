using System.IO;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public async Task SolutionHistoryDefersFirstPageUntilAccountIsVerified()
    {
        using var directory = new TemporaryHistoryDirectory();
        string solution = Path.Combine(directory.Root, "example.slnx");
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var ready = new WorkerStatus { State = WorkerConnectionState.Ready, Target = target };
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ready),
            AccountStatusResult = new AccountStatus { State = AccountState.Checking },
            ListThreadsHandler = (cursor, _) => Task.FromResult(cursor is null
                ? new ThreadPage { Threads = [new ThreadSummary { Id = "legacy" }], NextCursor = "more" }
                : new ThreadPage { Threads = [new ThreadSummary { Id = "saved" }] }),
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        viewModel.OriginStore.Remember("verified", target, "saved", solution);
        await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(solution, directory.Root));
        Assert.AreEqual(0, viewModel.Threads.Count);
        Assert.AreEqual(0, bridge.ListThreadsCallCount,
            "The initial Ready refresh should wait for the account owner before paging solution history.");

        await viewModel.RefreshReadyStateAsync(reloadThreads: false);
        Assert.AreEqual(0, bridge.ListThreadsCallCount,
            "A Ready Load more request should also wait for account verification.");

        await bridge.PublishAccountAsync(new AccountStatus
        {
            State = AccountState.SignedIn,
            RecoveryOwnerIdentity = "verified",
        }, ready);

        await WaitForAsync(() => viewModel.Threads.Any(thread => thread.Id == "saved"));
        Assert.AreEqual(2, bridge.ListThreadsCallCount,
            "Account verification should resume one solution refresh across its two needed pages.");
        Assert.IsNull(bridge.ThreadListRequests.First().Cursor);
        Assert.AreEqual("more", bridge.ThreadListRequests.Last().Cursor);
        Assert.AreEqual("saved", viewModel.Threads.Single().Id);
        Assert.AreEqual("example.slnx", viewModel.ThreadRows.Single().OriginLabel);
    }

    [TestMethod]
    [DataRow(AccountState.SignedIn)]
    [DataRow(AccountState.Unavailable)]
    public async Task SessionOnlyAccountCheckPreservesManuallyLoadedHistoryPages(AccountState state)
    {
        using var directory = new TemporaryHistoryDirectory();
        var ready = new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            Target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local },
        };
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ready),
            AccountStatusResult = new AccountStatus { State = AccountState.Checking },
            ListThreadsHandler = (cursor, _) => Task.FromResult(cursor is null
                ? new ThreadPage { Threads = [new ThreadSummary { Id = "recent" }], NextCursor = "more" }
                : new ThreadPage { Threads = [new ThreadSummary { Id = "older" }] }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(directory.Root, directory.Root));
        await RunCommandAsync(vm.ToggleHistoryCommand);
        await RunCommandAsync(vm.LoadMoreCommand);
        Assert.AreEqual(2, vm.ThreadRows.Count);

        await bridge.PublishAccountAsync(new AccountStatus { State = state }, ready);
        Assert.AreEqual(2, bridge.ListThreadsCallCount);
        Assert.AreEqual("recent,older", string.Join(",", vm.ThreadRows.Select(row => row.Id)));
    }

    [TestMethod]
    public async Task UnavailableAfterInteractiveSignInRefreshesOpenHistoryWithoutDeferredPrefetch()
    {
        using var directory = new TemporaryHistoryDirectory();
        var ready = new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            Target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local },
        };
        string id = "previous";
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ready),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn },
            ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage { Threads = [new ThreadSummary { Id = id }] }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(directory.Root, directory.Root));
        await RunCommandAsync(vm.ToggleHistoryCommand);
        Assert.AreEqual("previous", vm.ThreadRows.Single().Id);

        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SigningIn }, ready);
        Assert.AreEqual(0, vm.ThreadRows.Count);
        id = "refreshed";
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.Unavailable }, ready);
        await WaitForAsync(() => vm.ThreadRows.Any(row => row.Id == "refreshed"));
        Assert.AreEqual("refreshed", vm.ThreadRows.Single().Id);
    }

    [TestMethod]
    public async Task SessionOnlySignInDiscardsPagesLoadedBeforeSignInCompletes()
    {
        using var directory = new TemporaryHistoryDirectory();
        var ready = new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            Target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local },
        };
        bool signedIn = false;
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ready),
            AccountStatusResult = new AccountStatus { State = AccountState.SigningIn },
            ListThreadsHandler = (cursor, _) => Task.FromResult(signedIn
                ? new ThreadPage { Threads = [new ThreadSummary { Id = "new-account" }] }
                : cursor is null
                    ? new ThreadPage { Threads = [new ThreadSummary { Id = "recent" }], NextCursor = "more" }
                    : new ThreadPage { Threads = [new ThreadSummary { Id = "older" }] }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(directory.Root, directory.Root));
        await RunCommandAsync(vm.ToggleHistoryCommand);
        await RunCommandAsync(vm.LoadMoreCommand);
        Assert.AreEqual(2, vm.ThreadRows.Count);

        signedIn = true;
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn }, ready);
        await WaitForAsync(() => vm.ThreadRows.Any(row => row.Id == "new-account"));
        Assert.AreEqual("new-account", vm.ThreadRows.Single().Id);
        Assert.IsNull(bridge.ThreadListRequests.Last().Cursor);
    }

    [TestMethod]
    public async Task OpeningHistoryWhileAccountCheckIsPendingStartsAnUncachedLiveRead()
    {
        using var directory = new TemporaryHistoryDirectory();
        string solution = Path.Combine(directory.Root, "example.slnx");
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready, Target = target }),
            AccountStatusResult = new AccountStatus { State = AccountState.Checking },
            ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
            {
                Threads = [new ThreadSummary { Id = "unknown-while-checking" }],
            }),
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };

        await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(solution, directory.Root));
        Assert.AreEqual(0, bridge.ListThreadsCallCount);
        await RunCommandAsync(viewModel.ToggleHistoryCommand);
        await WaitForAsync(() => bridge.ListThreadsCallCount > 0);

        Assert.IsTrue(viewModel.IsHistoryOpen);
        Assert.AreEqual(1, bridge.ListThreadsCallCount,
            "Opening History explicitly should fetch a live page even while account verification is unresolved.");
        Assert.AreEqual(0, viewModel.ThreadRows.Count,
            "The current-solution scope should keep rows with unknown origins hidden.");
    }

    [TestMethod]
    public async Task SolutionHistorySearchIntersectsOriginArchiveAndSection()
    {
        using var directory = new TemporaryHistoryDirectory();
        string solution = Path.Combine(directory.Root, "current.slnx");
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready, Target = target }),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "owner" },
            ListThreadsRequestHandler = (request, _) => Task.FromResult(new ThreadPage
            {
                Threads = request.Archived && request.SectionId == "selected"
                    ? [new ThreadSummary { Id = "match" }, new ThreadSummary { Id = "legacy" }] : [],
            }),
            SearchThreadsHandler = (_, _) => Task.FromResult(new ThreadSearchResult
            {
                Results = [
                    new ThreadSearchHit { Thread = new ThreadSummary { Id = "outside-section" } },
                    new ThreadSearchHit { Thread = new ThreadSummary { Id = "legacy" } },
                    new ThreadSearchHit { Thread = new ThreadSummary { Id = "match" } },
                ],
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        vm.OriginStore.Remember("owner", target, "match", solution);
        vm.OriginStore.Remember("owner", target, "outside-section", solution);
        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(solution, directory.Root));
        vm.ShowArchivedThreads = true;
        vm.SelectedThreadSectionId = "selected";
        vm.HistorySearchText = "needle";
        await RunCommandAsync(vm.SearchHistoryCommand);
        Assert.AreEqual("match", vm.Threads.Single().Id);
        vm.SelectedThreadListScopeId = ChatViewModel.AllConversationsScopeId;
        Assert.AreEqual(2, vm.Threads.Count);
        vm.SelectedThreadListScopeId = ChatViewModel.CurrentSolutionScopeId;
        Assert.AreEqual("match", vm.Threads.Single().Id);
        Assert.AreEqual("needle", vm.HistorySearchText);
        Assert.IsTrue(vm.ShowArchivedThreads);
        Assert.AreEqual("selected", vm.SelectedThreadSectionId);
    }

    [TestMethod]
    public async Task SolutionHistoryKeepsNewThreadWithItsOriginalSolutionAcrossSwitches()
    {
        using var directory = new TemporaryHistoryDirectory();
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        FakeWorkerBridge CreateBridge() => new()
        {
            ConnectHandler = () => Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready, Target = target }),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "owner" },
            ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
            {
                Threads = [
                    new ThreadSummary { Id = "thread-1", Cwd = directory.Root },
                    new ThreadSummary { Id = "legacy", Cwd = directory.Root },
                ],
                ReadStatesAvailable = true,
                ReadStates = new Dictionary<string, ThreadReadStateSnapshot>(StringComparer.Ordinal)
                {
                    ["thread-1"] = new() { Kind = ThreadReadStateKind.UnreadTurn, Revision = "unread" },
                },
            }),
        };
        using var vm = new ChatViewModel(CreateBridge(), autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()), bridgeFactory: CreateBridge)
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        var sample = new WorkspaceIdentity(Path.Combine(directory.Root, "sample.slnx"), directory.Root);
        await vm.ObserveWorkspaceAsync(sample);
        await RunCommandAsync(vm.NewThreadCommand);
        Assert.AreEqual(sample.Path, new ThreadOriginStore(directory.Root).Find("owner", target, "thread-1"));
        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(Path.Combine(directory.Root, "another.slnx"), directory.Root));
        Assert.AreEqual(ChatViewModel.CurrentSolutionScopeId, vm.SelectedThreadListScopeId);
        Assert.AreEqual(0, vm.Threads.Count);
        vm.SelectedThreadListScopeId = ChatViewModel.AllConversationsScopeId;
        Assert.AreEqual("sample.slnx", vm.ThreadRows.Single(row => row.Id == "thread-1").OriginLabel);
        Assert.IsTrue(vm.ThreadRows.Single(row => row.Id == "legacy").HasOriginLabel);
        Assert.IsTrue(vm.ThreadRows.Single(row => row.Id == "thread-1").IsUnread);

        await vm.ObserveWorkspaceAsync(sample);
        Assert.AreEqual("thread-1", vm.Threads.Single().Id);
        Assert.IsTrue(vm.ThreadRows.Single().IsUnread);
    }

    [TestMethod]
    public async Task SolutionScopeAndResetDismissFilteredPreviewBeforeRefreshCompletes()
    {
        using var directory = new TemporaryHistoryDirectory();
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var solution = new WorkspaceIdentity(Path.Combine(directory.Root, "current.slnx"), directory.Root);
        var page = new ThreadPage
        {
            Threads = [
                new ThreadSummary { Id = "current", Cwd = directory.Root },
                new ThreadSummary { Id = "other", Cwd = Path.Combine(directory.Root, "elsewhere") },
            ],
        };
        bool failRefresh = false;
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready, Target = target }),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "owner" },
            ListThreadsHandler = (_, _) => failRefresh
                ? Task.FromException<ThreadPage>(new IOException("History unavailable"))
                : Task.FromResult(page),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        vm.OriginStore.Remember("owner", target, "current", solution.Path);
        ThreadListScopeOption all = vm.ThreadListScopes.Single();
        await vm.ObserveWorkspaceAsync(solution);
        await RunCommandAsync(vm.ToggleHistoryCommand);
        Assert.AreEqual(ChatViewModel.CurrentSolutionScopeId, vm.SelectedThreadListScopeId);
        Assert.AreSame(all, vm.ThreadListScopes.Single(option => option.Id == ChatViewModel.AllConversationsScopeId));
        foreach (bool reset in new[] { false, true })
        {
            vm.SelectedThreadListScopeId = ChatViewModel.AllConversationsScopeId;
            ThreadHistoryRowViewModel stale = vm.ThreadRows.Single(row => row.Id == "other");
            vm.SelectedThreadRow = stale;
            vm.IsHistoryDetailsExpanded = true;
            Assert.IsTrue(vm.ShowHistoryDetails);
            await RunCommandAsync(vm.JoinThreadCommand);
            Assert.IsTrue(vm.HasOriginConfirmation);
            string prompt = vm.OriginConfirmationId;
            failRefresh = true;
            if (reset)
            {
                await RunCommandAsync(vm.ResetHistoryViewCommand);
            }
            else
            {
                vm.SelectedThreadListScopeId = ChatViewModel.CurrentSolutionScopeId;
            }
            failRefresh = false;
            vm.SelectedThreadListScopeId = null!;
            vm.SelectedThreadRow = stale;
            await RunCommandAsync(vm.OriginJoinCommand, prompt);
            Assert.AreEqual(ChatViewModel.CurrentSolutionScopeId, vm.SelectedThreadListScopeId);
            Assert.AreEqual("current", vm.ThreadRows.Single().Id);
            Assert.IsNull(vm.SelectedThread);
            Assert.IsNull(vm.SelectedThreadRow);
            Assert.IsFalse(vm.HasOriginConfirmation);
            Assert.IsFalse(vm.IsHistoryDetailsExpanded);
            Assert.IsFalse(vm.ShowHistoryDetails);
            Assert.IsNull(bridge.LastResumedThreadId);
        }

        vm.SelectedThreadListScopeId = ChatViewModel.AllConversationsScopeId;
        vm.SelectedThreadRow = vm.ThreadRows.Single(row => row.Id == "other");
        await RunCommandAsync(vm.JoinThreadCommand);
        await RunCommandAsync(vm.OriginJoinCommand, vm.OriginConfirmationId);
        await RunCommandAsync(vm.ResetHistoryViewCommand);
        Assert.IsTrue(vm.IsThreadJoined);
        Assert.IsTrue(vm.HasOriginBanner);
        Assert.IsFalse(vm.ShowHistoryDetails);
        Assert.AreEqual("current", vm.ThreadRows.Single().Id);
        Assert.AreEqual(ChatViewModel.CurrentSolutionScopeId, vm.SelectedThreadListScopeId);
    }

    [TestMethod]
    public void RememberDoesNotCreateMissingLeafUnderRedirectedAncestor()
    {
        using var directory = new TemporaryHistoryDirectory();
        string target = Path.Combine(directory.Root, "outside");
        string link = Path.Combine(directory.Root, "redirected");
        Directory.CreateDirectory(target);
        CreateDirectoryLink(link, target);

        try
        {
            var store = new ThreadOriginStore(Path.Combine(link, "missing", "ThreadOrigins"));
            store.Remember("account-a", new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local }, "thread-a", Path.Combine(Path.GetTempPath(), "Repo", "sample.slnx"));

            Assert.IsFalse(Directory.Exists(Path.Combine(target, "missing")),
                "A missing storage leaf must not be created through a redirected ancestor.");
        }
        finally
        {
            if (Directory.Exists(link))
            {
                Directory.Delete(link);
            }
        }
    }

    private sealed class TemporaryHistoryDirectory : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("codex-account-history-").FullName;
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
